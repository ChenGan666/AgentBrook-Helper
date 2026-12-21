using AgentBrook.Messaging.Abstractions;
using AgentBrook.Runtime;
using AgentBrook.Runtime.Abstractions;

namespace AgentBrook.Messaging;

/// <summary>
/// IM 领域服务组合（设计 §3/§15）：准入 Sink + 唤醒循环 + 出站调度 + 控制通道。
/// 恢复顺序（启动对账）：领域恢复（取消意图优先）→ Inbox 补扫 → Runtime 恢复对账 → 正常泵。
/// </summary>
public sealed class MessagingService : IAsyncDisposable
{
    private readonly ImDatabase _db;
    private readonly SessionFileSystem _fs;
    private readonly CommitJournal _journal;
    private readonly DeleteProtocol _delete;
    private readonly RecoveryService _runtimeRecovery;
    private readonly MessagingStore _store;

    // Store 已是 public 属性（:26）——语音回复编排直接使用
    private readonly IdentitiesStore _identities;
    private readonly ExecutionQuotas _quotas = new();
    private readonly CancellationTokenSource _cts = new();

    public MessagingStore Store => _store;
    public IdentitiesStore Identities => _identities;
    public ExecutionQuotas Quotas => _quotas;
    public ISessionFactory Sessions { get; }
    public Func<TurnExecutionContext, ITurnExecutor> ExecutorFactory { get; }
    public IApprovalPort Approvals { get; }
    public ImChannelCapabilities Capabilities { get; }
    public DisclosurePolicy Disclosure { get; } = new();

    private readonly Dictionary<string, IImChannel> _channels = [];
    private readonly Dictionary<string, ImEndpointIdentity> _identitiesByNs = [];
    private readonly Dictionary<string, IImInboundSink> _sinks = [];

    public TurnDispatcher Dispatcher { get; }
    public OutboxDispatcher Outbox { get; }
    public ControlCommands Control { get; }
    private readonly List<Task> _loops = [];

    public MessagingService(
        ImDatabase db,
        ISessionFactory sessions,
        Func<TurnExecutionContext, ITurnExecutor> executorFactory,
        IApprovalPort approvals,
        ImChannelCapabilities capabilities,
        string? workspaceRootOverride = null)
    {
        _db = db;
        // 会话文件根：默认=db 所在目录（S2～S6 测试形态：root/im.db + root/sessions）；
        // Helper 组合传 workspaceRoot（root/im/im.db + root/sessions——设计 §12 布局）
        _fs = new SessionFileSystem(workspaceRootOverride ?? db.RootPath);
        _journal = new CommitJournal(db, _fs);
        _delete = new DeleteProtocol(db, _fs, _journal);
        _runtimeRecovery = new RecoveryService(db, _fs, _journal, _delete);
        _store = new MessagingStore(db);
        _identities = new IdentitiesStore(db);
        _store.EnsureSchema();
        Sessions = sessions;
        ExecutorFactory = executorFactory;
        Approvals = approvals;
        Capabilities = capabilities;

        Dispatcher = new TurnDispatcher(_store, new SessionExecutionCoordinator(_fs), _journal,
            sessions, executorFactory, approvals, Disclosure, Capabilities, _quotas, _cts.Token);
        Outbox = new OutboxDispatcher(_store, ResolveChannel, ResolveIdentity, new OutboxOptions(), _cts.Token);
        Control = new ControlCommands(_store, new SessionExecutionCoordinator(_fs), _identities);
    }

    // ── 通道注册（实例绑定 Sink：宿主按实例创建句柄，§4.1）──

    /// <summary>
    /// 绑定通道实例。interactionInterceptor（可选）：IM 对话确认的回复截获钩子——
    /// 身份准入通过后、入 inbox 前调用；返回 true 表示该消息已被交互消费（不产生新回合）。
    /// 钩子必须是同步、非阻塞的（准入持有 DB 门）。
    /// </summary>
    public IImInboundSink BindChannel(string channelId, string instanceId, long accountEpoch, IImChannel channel,
        bool autoPairPrivateChats = false,
        Func<PairedIdentity, ImInboundMessage, bool>? interactionInterceptor = null)
    {
        var identity = new ImEndpointIdentity(channelId, instanceId, accountEpoch);
        var sink = new InboundPipeline(_store, _identities, identity, new InboundQuotas(MaxPerMinute: 100000),
            onAccepted: _ => Dispatcher.Wake(), autoPairPrivateChats: autoPairPrivateChats,
            interactionInterceptor: interactionInterceptor);
        _channels[$"{channelId}+{instanceId}"] = channel;
        _identitiesByNs[$"{channelId}+{instanceId}"] = identity;
        _sinks[$"{channelId}+{instanceId}"] = sink;
        return sink;
    }

    /// <summary>
    /// 通道账号迁移（重新扫码后 bot 账号变化）：把这通道的配对身份与路由的 account_id 改写到新账号。
    /// 目的：换号不应让用户"重新配对 + 丢会话映射"；不迁移则准入的 AccountChanged 会拒收全部入站。
    /// 返回受影响行数（identities + routes）。
    /// </summary>
    public async Task<int> MigrateChannelAccountAsync(string channelId, string instanceId, string newAccountId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(newAccountId)) return 0;
        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var a = _store.Db.Execute(
                "UPDATE identities SET account_id=$new WHERE channel_id=$ch AND instance_id=$inst AND account_id<>$new",
                ("$new", newAccountId), ("$ch", channelId), ("$inst", instanceId));
            var b = _store.Db.Execute(
                "UPDATE routes SET account_id=$new WHERE channel_id=$ch AND instance_id=$inst AND account_id<>$new",
                ("$new", newAccountId), ("$ch", channelId), ("$inst", instanceId));
            return a + b;
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    /// <summary>解除通道绑定（重新绑定/卸载前调用）：移除 Sink/通道/身份，旧句柄后续投递即拒。
    /// 不删除路由与 inbox（历史与幂等键保留）。</summary>
    public void UnbindChannel(string channelId, string instanceId)
    {
        var ns = $"{channelId}+{instanceId}";
        _sinks.Remove(ns);
        _channels.Remove(ns);
        _identitiesByNs.Remove(ns);
    }

    public IImInboundSink? GetSink(string channelId, string instanceId) =>
        _sinks.GetValueOrDefault($"{channelId}+{instanceId}");

    /// <summary>通道实例（附件物化 §8.1：统一管道下由通道插件实现下载/格式处理）。</summary>
    public IImChannel? GetChannel(string channelId, string instanceId) =>
        _channels.GetValueOrDefault($"{channelId}+{instanceId}");

    /// <summary>
    /// 删除 IM 会话（删除协议全量：墓碑落库 + 版本目录清理 + 路由解绑）。
    /// UI 删除 IM 会话必须走这里——只删 legacy 目录会让路由悬空：墓碑缺失时同 chat 新消息
    /// 会按"路由丢失"复活旧 id（且工厂幂等跳过种子化 → 回合失败无回复）。
    /// </summary>
    public async Task DeleteSessionAsync(string sessionId, Func<Task>? waitForInFlightAsync = null)
    {
        // 与投递、提交共用同一个连接，删除事务必须串行。等待在飞回合时释放门，允许其完成。
        async Task WaitOutsideGate()
        {
            _db.Gate.Release();
            try { await waitForInFlightAsync!().ConfigureAwait(false); }
            finally { await _db.Gate.WaitAsync().ConfigureAwait(false); }
        }

        await _db.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await _delete.DeleteSessionAsync(sessionId, waitForInFlightAsync == null ? null : WaitOutsideGate)
                .ConfigureAwait(false);
            _store.DeleteRoute(sessionId);
        }
        finally { _db.Gate.Release(); }
    }

    /// <summary>
    /// 主窗口 IM 会话发起的回复入队（双向闭环：用户在主界面 IM 会话中输入 → 结果送达该 IM）。
    /// 路由缺失（非 IM 会话）或通道未绑定（避免永久 Pending）返回 false；文本走同一披露分片策略。
    /// 回合内即时提示（授权/提问）也走这里——必须持 DB 门（共享 SqliteConnection 非线程安全，
    /// 出站泵在另一线程并发读写）。
    /// </summary>
    public bool EnqueueOutbound(string sessionId, string text)
        => EnqueueOutboundReceipt(sessionId, text) is not null;

    /// <summary>出站入队收据（doc/Voice/08 ——语音追加等场景需要稳定的逻辑回合标识与 deliveryIds）。</summary>
    public sealed record OutboundReceipt(
        string LogicTurnId, string Namespace, long AccountEpoch,
        string AccountId, string ChatId, IReadOnlyList<string> DeliveryIds);

    /// <summary>
    /// 收据式入队：所有分片在同一数据库事务内原子入队（半途失败整体回滚，
    /// 绝不出现部分分片入队但调用方拿不到收据）。返回 null = 未入队（文本空/route 缺失/
    /// 通道未绑定/零分片）。共享 logicTurnId 作为全部分片的 turn_id（语音追加按它关联）。
    /// </summary>
    public OutboundReceipt? EnqueueOutboundReceipt(string sessionId, string text, string? logicTurnId = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        _db.Gate.Wait();
        try
        {
            var route = _store.GetRoute(sessionId);
            if (route is null) return null;
            var ns = $"{route.ChannelId}+{route.InstanceId}";
            if (!_sinks.ContainsKey(ns)) return null;
            var fragments = Disclosure.PlanOutbound(route.PrincipalId, text, Capabilities);
            if (fragments.Count == 0) return null;
            var turnId = logicTurnId ?? $"local-{Guid.NewGuid():N}"[0..14];
            var now = DateTimeOffset.UtcNow.ToString("O");
            var rows = new List<OutboxRow>(fragments.Count);
            var deliveryIds = new List<string>(fragments.Count);
            foreach (var fragment in fragments)
            {
                var deliveryId = $"ob-{Guid.NewGuid():N}"[0..16];
                deliveryIds.Add(deliveryId);
                rows.Add(new OutboxRow(
                    deliveryId, ns, sessionId, turnId,
                    1, route.AccountId, route.ChatId, fragment, null, $"idem-{deliveryId}", null,
                    "Pending", 0, null, false, null, null, now, now, now));
            }
            _store.InsertOutboxRange(rows);
            return new OutboundReceipt(turnId, ns, 1, route.AccountId, route.ChatId, deliveryIds);
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    private IImChannel? ResolveChannel(string ns) => _channels.GetValueOrDefault(ns);

    private ImEndpointIdentity? ResolveIdentity(string ns) => _identitiesByNs.GetValueOrDefault(ns);

    // ── 生命周期 ──

    /// <summary>启动：恢复（取消优先）→ 泵循环。</summary>
    public async Task StartAsync()
    {
        // ① 领域恢复：取消意图优先（v4.3 恢复顺序），再查询回填
        await Outbox.RecoverAsync().ConfigureAwait(false);

        // ② Inbox 补扫：Processing → Pending（F02 唤醒丢失恢复）
        _store.RescheduleInterruptedInbox();

        // ③ Runtime 恢复对账（删除优先→补提交→Running 矩阵）
        await _runtimeRecovery.RecoverAsync().ConfigureAwait(false);

        // ④ 泵循环
        _loops.Add(Task.Run(() => Dispatcher.RunAsync()));
        _loops.Add(Task.Run(DeliveryLoopAsync));
        Dispatcher.Wake();
    }

    private async Task DeliveryLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await Outbox.PumpAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception) { /* 单轮失败不终止服务（下轮重试） */ }
            try { await Task.Delay(200, _cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>停止：停通道收发 → 停泵 → 保留持久任务状态。</summary>
    public async Task StopAsync(TimeSpan gracePeriod)
    {
        foreach (var channel in _channels.Values)
            await channel.StopAsync(gracePeriod).ConfigureAwait(false);
        _cts.Cancel();
        try { await Task.WhenAll(_loops).ConfigureAwait(false); }
        catch { /* 循环取消/单轮异常已隔离 */ }
        _quotas.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _quotas.Dispose();
        _cts.Dispose();
        await _db.DisposeAsync().ConfigureAwait(false);
    }
}
