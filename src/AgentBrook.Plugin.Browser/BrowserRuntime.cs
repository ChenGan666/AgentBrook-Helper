using System.Threading.Channels;
using AgentBrook.Plugin.Abstractions;
using Microsoft.Playwright;

namespace AgentBrook.Plugin.Browser;

/// <summary>会话状态机的内部记录（只由 BrowserRuntime 写入）。</summary>
internal sealed class BrowserSession
{
    public required string SessionId { get; init; }

    public required int Generation { get; set; }

    public required string OwnerSessionId { get; init; }

    public required DateTimeOffset StartedAt { get; init; }

    public DateTimeOffset LastActivityAt { get; set; }

    public required BrowserStartOptions Options { get; init; }

    public BrowserSessionPhase Phase { get; set; } = BrowserSessionPhase.Starting;

    public BrowserControlOwner ControlOwner { get; set; } = BrowserControlOwner.Agent;

    public string ActivePageId { get; set; } = "page-1";

    public long DocumentVersion { get; set; } = 1;

    public string? CurrentTaskId { get; set; }

    public BrowserSessionState Snapshot() => new()
    {
        SessionId = SessionId,
        Generation = Generation,
        OwnerSessionId = OwnerSessionId,
        ActivePageId = ActivePageId,
        DocumentVersion = DocumentVersion,
        SessionState = Phase,
        ControlOwner = ControlOwner,
        CurrentTaskId = CurrentTaskId,
        StartedAt = StartedAt,
        LastActivityAt = LastActivityAt,
    };
}

/// <summary>队列里的一条页面命令：带上入队时的代际与控制权轮次，出队时复核。</summary>
internal sealed record QueuedCommand(
    BrowserInvocationContext Context,
    string SessionId,
    int Generation,
    int Epoch,
    Func<CancellationToken, Task<BrowserOpResult>> Execute,
    TaskCompletionSource<BrowserOpResult> Completion);

/// <summary>
/// 会话与调度（B2.1 + B2.2）：启动/复用/关闭、Profile 独占、空闲关闭、断连恢复一次；
/// 页面命令走有界单消费者队列（入队快速检查、出队复核代际/归属/控制权），
/// 控制入口（暂停/继续/取消/关闭）独立于队列；等待在队列外，可被取消且只完成一次。
/// 页面操作与帧流分别在 B2.3、B2.4 实装，未实装能力返回插件内部占位码。
/// </summary>
internal sealed partial class BrowserRuntime : IAsyncDisposable
{
    private const string NotImplementedCode = "NOT_IMPLEMENTED";
    private const int QueueCapacity = 64;

    private readonly IPluginHostContext _host;
    private readonly BrowserEngine _engine;
    private readonly string _profileDir;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Timer _idleTimer;

    private volatile BrowserSession? _session;
    private IPage? _page;
    private Channel<QueuedCommand>? _queue;
    private CancellationTokenSource? _sessionCts;
    private Task? _queueLoop;
    private CancellationTokenSource? _currentOpCts;
    private CancellationTokenSource? _taskCts;
    private volatile int _epoch;
    private int _generation;
    private bool _recoveredOnce;
    private bool _disposed;

    public BrowserRuntime(IPluginHostContext host, string pluginDir)
    {
        _host = host;
        _engine = new BrowserEngine(pluginDir, host.Log);
        _engine.ClosedUnexpectedly += OnEngineClosed;
        _profileDir = Path.Combine(host.WorkspaceRoot, "browser", "profiles", "default");
        _idleTimer = new Timer(_ => _ = CheckIdleSafeAsync(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
    }

    public event Action? StateChanged;

    public event Action<BrowserStep>? StepReported;

    public BrowserEngineState EngineState => _engine.State;

    public BrowserSessionState? Current => _session?.Snapshot();

    /// <summary>测试与排查用：当前引擎上下文（模拟断连、核对页面）。</summary>
    internal Microsoft.Playwright.IBrowserContext? EngineContextForTests => _engine.Context;

    /// <summary>测试与排查用：模拟「本机没有引擎制品」。</summary>
    internal void MarkEngineMissingForTests() => _engine.State = BrowserEngineState.NotInstalled;

    /// <summary>引擎安装完成后重新定位（下一次 Start 使用新制品，不动现有会话）。</summary>
    public void RefreshEngine() => _engine.Refresh();

    /// <summary>空闲超时（设置页可配；默认 10 分钟）。取帧与读状态不续期。</summary>
    public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromMinutes(10);

    // ── 生命周期 ────────────────────────────────────────────────────────

    public async Task<BrowserOpResult> StartAsync(BrowserInvocationContext context, BrowserStartOptions options,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_session is not null)
            {
                return _session.OwnerSessionId == context.AgentSessionId
                    ? Succeeded(session: _session.Snapshot())
                    : Error(BrowserErrorCodes.SessionOwnerMismatch, retryable: false);
            }
            if (_engine.State == BrowserEngineState.NotInstalled)
            {
                return Error(BrowserErrorCodes.EngineNotReady, retryable: true, nextAction: "install-browser");
            }

            var session = new BrowserSession
            {
                SessionId = Guid.NewGuid().ToString("N")[..12],
                Generation = ++_generation,
                OwnerSessionId = context.AgentSessionId,
                StartedAt = DateTimeOffset.UtcNow,
                LastActivityAt = DateTimeOffset.UtcNow,
                Options = options,
            };
            _session = session;
            _recoveredOnce = false;
            _epoch = 0;
            RaiseStateChanged();
            EmitStep(context, session, BrowserOperationKind.Open, BrowserStepStatus.Started, "打开浏览器");

            try
            {
                var browserContext = await _engine.LaunchAsync(_profileDir, options, cancellationToken);
                AttachPageTracking(browserContext);
                _page = browserContext.Pages.FirstOrDefault() ?? await browserContext.NewPageAsync();
                session.ActivePageId = _pageIds.TryGetValue(_page, out var pageId) ? pageId : "page-1";
                await StartFramesAsync(_page, session, options.ViewportWidth, options.ViewportHeight);
                StartQueue(session);
                session.Phase = BrowserSessionPhase.Running;
                session.LastActivityAt = DateTimeOffset.UtcNow;
                EmitStep(context, session, BrowserOperationKind.Open, BrowserStepStatus.Succeeded, "浏览器已就绪");
                RaiseStateChanged();
                _host.Log($"[browser] 会话 {session.SessionId} 已打开（代际 {session.Generation}，{(options.Headless ? "无头" : "可见窗口")}）");
                return Succeeded(session: session.Snapshot());
            }
            catch (BrowserProfileBusyException)
            {
                _session = null;
                RaiseStateChanged();
                _host.Log("[browser] Profile 正被其他进程占用，本次不启动（不清理占用方）");
                return Error(BrowserErrorCodes.SessionBusy, retryable: true);
            }
            catch (BrowserEngineUnavailableException exception)
            {
                _session = null;
                RaiseStateChanged();
                _host.Log($"[browser] 引擎不可用：{exception.Message}");
                return Error(BrowserErrorCodes.EngineNotReady, retryable: true, nextAction: "install-browser");
            }
            catch (Exception exception)
            {
                _session = null;
                _engine.State = BrowserEngineState.Faulted;
                RaiseStateChanged();
                EmitStep(context, session, BrowserOperationKind.Open, BrowserStepStatus.Failed, "启动失败");
                _host.Log($"[browser] 启动失败：{exception.Message}");
                return Error(BrowserErrorCodes.BrowserDisconnected, retryable: true);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<BrowserOpResult> StopAsync(BrowserInvocationContext context, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            // browser_close 对无会话幂等；有会话时先判归属
            if (_session is not null && _session.OwnerSessionId != context.AgentSessionId)
                return Error(BrowserErrorCodes.SessionOwnerMismatch, retryable: false);
            await StopSessionAsync("用户关闭", context);
            return Succeeded();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<BrowserOpResult> CancelTaskAsync(BrowserInvocationContext context, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_session is null) return Succeeded();
            if (_session.OwnerSessionId != context.AgentSessionId)
                return Error(BrowserErrorCodes.SessionOwnerMismatch, retryable: false);
            _epoch++;                       // 撤销排队中的动作
            _currentOpCts?.Cancel();        // 通知在途动作取消（结果按代际丢弃）
            _taskCts?.Cancel();             // 解除队列外的独立等待
            _taskCts = new CancellationTokenSource();
            _session.CurrentTaskId = null;
            RaiseStateChanged();
            return Succeeded(session: _session.Snapshot());
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<BrowserOpResult> PauseAsync(BrowserInvocationContext context, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_session is null) return Error(BrowserErrorCodes.SessionNotFound, retryable: true, nextAction: "browser_open");
            if (_session.OwnerSessionId != context.AgentSessionId)
                return Error(BrowserErrorCodes.SessionOwnerMismatch, retryable: false);
            if (_session.Phase != BrowserSessionPhase.Running)
                return Error(BrowserErrorCodes.SessionBusy, retryable: true);
            if (_session.ControlOwner == BrowserControlOwner.Agent)
            {
                _session.ControlOwner = BrowserControlOwner.Paused;
                _epoch++;                   // 撤销后续动作
                _taskCts?.Cancel();         // 解除等待，避免暂停后仍有工具在等
                _taskCts = new CancellationTokenSource();
                RaiseStateChanged();
            }
            return Succeeded(session: _session.Snapshot());
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<BrowserOpResult> ResumeAsync(BrowserInvocationContext context, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_session is null) return Error(BrowserErrorCodes.SessionNotFound, retryable: true, nextAction: "browser_open");
            if (_session.OwnerSessionId != context.AgentSessionId)
                return Error(BrowserErrorCodes.SessionOwnerMismatch, retryable: false);
            if (_session.Phase != BrowserSessionPhase.Running)
                return Error(BrowserErrorCodes.SessionBusy, retryable: true);
            _session.ControlOwner = BrowserControlOwner.Agent;
            _session.LastActivityAt = DateTimeOffset.UtcNow;
            RaiseStateChanged();
            return Succeeded(session: _session.Snapshot());
        }
        finally
        {
            _gate.Release();
        }
    }

    // ── 页面命令（队列） ─────────────────────────────────────────────────

    public Task<BrowserOpResult> NavigateAsync(BrowserInvocationContext context, string url,
        CancellationToken cancellationToken = default) =>
        SubmitAsync(context, async token =>
        {
            var session = _session;
            if (_page is null || session is null) return Cancelled();
            await _page.GotoAsync(url, new() { Timeout = 30_000 }).WaitAsync(token);
            session.DocumentVersion++;
            Touch();
            return new BrowserOpResult
            {
                Ok = true,
                Outcome = BrowserOutcome.Succeeded,
                PageChanged = true,
                SnapshotRequired = true,
                Session = session.Snapshot(),
                Title = await SafeTitleAsync(_page),
                Url = _page.Url,
            };
        }, cancellationToken);

    public Task<BrowserOpResult> BackAsync(BrowserInvocationContext context, CancellationToken cancellationToken = default) =>
        SubmitAsync(context, async token =>
        {
            var session = _session;
            if (_page is null || session is null) return Cancelled();
            var response = await _page.GoBackAsync(new() { Timeout = 30_000 }).WaitAsync(token);
            if (response is null) return Succeeded(session: session.Snapshot());   // 已在最早页面：明确告知无变化
            session.DocumentVersion++;
            Touch();
            return new BrowserOpResult
            {
                Ok = true,
                Outcome = BrowserOutcome.Succeeded,
                PageChanged = true,
                SnapshotRequired = true,
                Session = session.Snapshot(),
                Title = await SafeTitleAsync(_page),
                Url = _page.Url,
            };
        }, cancellationToken);

    public Task<BrowserOpResult> ListPagesAsync(BrowserInvocationContext context, CancellationToken cancellationToken = default) =>
        SubmitAsync(context, async token =>
        {
            var session = _session;
            if (session is null) return Cancelled();
            var pages = _engine.Context?.Pages ?? [];
            var list = new List<BrowserPageInfo>(pages.Count);
            for (var index = 0; index < pages.Count; index++)
            {
                var page = pages[index];
                list.Add(new BrowserPageInfo
                {
                    PageId = index == 0 ? session.ActivePageId : $"page-{index + 1}",
                    Url = page.Url,
                    Title = await SafeTitleAsync(page),
                    IsActive = ReferenceEquals(page, _page),
                });
                token.ThrowIfCancellationRequested();
            }
            // 读状态不续期空闲计时（04 §3）
            return new BrowserOpResult
            {
                Ok = true,
                Outcome = BrowserOutcome.Succeeded,
                Session = session.Snapshot(),
                Pages = list,
            };
        }, cancellationToken);

    // ── 独立等待（队列外，可取消、只完成一次） ─────────────────────────

    public async Task<BrowserOpResult> WaitAsync(BrowserInvocationContext context, BrowserWaitRequest request,
        CancellationToken cancellationToken = default)
    {
        CancellationToken sessionToken, taskToken;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (Reject(context) is { } rejection) return rejection;
            if (ControlRejection() is { } control) return control;
            sessionToken = _sessionCts?.Token ?? CancellationToken.None;
            taskToken = _taskCts?.Token ?? CancellationToken.None;
        }
        finally
        {
            _gate.Release();
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(sessionToken, taskToken, cancellationToken);
        try
        {
            var page = _page;
            if (page is null) return Error(BrowserErrorCodes.SessionNotFound, retryable: true, nextAction: "browser_open");
            var selector = request.Target?.Selector;
            if (request.Condition == BrowserWaitCondition.TextContains)
            {
                var deadline = DateTimeOffset.UtcNow.AddMilliseconds(request.TimeoutMs);
                while (DateTimeOffset.UtcNow < deadline)
                {
                    var text = await page.InnerTextAsync(selector ?? "body").WaitAsync(linked.Token);
                    if (request.Text is not null && text.Contains(request.Text, StringComparison.Ordinal)) return Waited("文本已出现");
                    await Task.Delay(200, linked.Token);
                }
                return Error(BrowserErrorCodes.OperationTimeout, retryable: true);
            }
            if (string.IsNullOrWhiteSpace(selector))
                return Error(BrowserErrorCodes.ElementNotFound, retryable: false);
            var state = request.Condition switch
            {
                BrowserWaitCondition.Hidden => WaitForSelectorState.Hidden,
                BrowserWaitCondition.Exists => WaitForSelectorState.Attached,
                _ => WaitForSelectorState.Visible,
            };
            await page.WaitForSelectorAsync(selector, new() { State = state, Timeout = request.TimeoutMs })
                .WaitAsync(linked.Token);
            return Waited("条件已满足");
        }
        catch (OperationCanceledException)
        {
            return Cancelled();
        }
        catch (TimeoutException)
        {
            return Error(BrowserErrorCodes.OperationTimeout, retryable: true);
        }
        catch (PlaywrightException exception)
        {
            return PageFailure(exception);
        }
    }

    private BrowserOpResult Waited(string description)
    {
        Touch();
        return new BrowserOpResult
        {
            Ok = true,
            Outcome = BrowserOutcome.Succeeded,
            Session = _session?.Snapshot(),
        };
    }

    // ── 未实装能力（B2.3–B2.4） ─────────────────────────────────────────

    public Task<BrowserOpResult> NotImplementedAsync() =>
        Task.FromResult(new BrowserOpResult
        {
            Ok = false,
            Code = NotImplementedCode,
            Outcome = BrowserOutcome.NotExecuted,
            Retryable = false,
        });

    /// <summary>已发出但无法确认结果的副作用动作 → RESULT_UNKNOWN（不重放）；未发出则按断连处理。</summary>
    internal static BrowserOpResult ClassifyDispatchFailure(bool mayHaveExecuted) => mayHaveExecuted
        ? new BrowserOpResult
        {
            Ok = false,
            Code = BrowserErrorCodes.ResultUnknown,
            Outcome = BrowserOutcome.Unknown,
            Retryable = false,
        }
        : new BrowserOpResult
        {
            Ok = false,
            Code = BrowserErrorCodes.BrowserDisconnected,
            Outcome = BrowserOutcome.Failed,
            Retryable = true,
        };

    // ── 队列 ────────────────────────────────────────────────────────────

    private void StartQueue(BrowserSession session)
    {
        var queue = Channel.CreateBounded<QueuedCommand>(new BoundedChannelOptions(QueueCapacity)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait,
        });
        var cts = new CancellationTokenSource();
        _queue = queue;
        _sessionCts = cts;
        _taskCts = new CancellationTokenSource();
        _queueLoop = Task.Run(() => RunQueueAsync(queue, cts.Token));
    }

    private async Task RunQueueAsync(Channel<QueuedCommand> queue, CancellationToken token)
    {
        await foreach (var item in queue.Reader.ReadAllAsync())
        {
            // 出队复核不拿 _gate：关闭会话时要能在持锁状态下等队列排空，两边互等会假死
            BrowserOpResult result;
            BrowserOpResult? rejection;
            var session = _session;
            if (token.IsCancellationRequested
                || session is null
                || session.SessionId != item.SessionId
                || session.Generation != item.Generation
                || _epoch != item.Epoch)
            {
                rejection = Cancelled();
            }
            else
            {
                rejection = ControlRejection(session);
            }

            if (rejection is not null)
            {
                result = rejection;
            }
            else
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
                _currentOpCts = linked;
                try
                {
                    result = await item.Execute(linked.Token);
                }
                catch (OperationCanceledException)
                {
                    result = Cancelled();
                }
                catch (PlaywrightException exception)
                {
                    result = PageFailure(exception);
                }
                catch (Exception exception)
                {
                    _host.Log($"[browser] 命令执行异常：{exception.Message}");
                    result = Error(BrowserErrorCodes.BrowserDisconnected, retryable: true);
                }
                finally
                {
                    _currentOpCts = null;
                }
            }
            item.Completion.TrySetResult(result);   // 每次只完成一次
        }
    }

    /// <summary>入队（快速检查）+ 等待完成；控制权/代际在出队时复核。</summary>
    private async Task<BrowserOpResult> SubmitAsync(BrowserInvocationContext context,
        Func<CancellationToken, Task<BrowserOpResult>> execute, CancellationToken cancellationToken)
    {
        QueuedCommand item;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (Reject(context) is { } rejection) return rejection;
            if (ControlRejection() is { } control) return control;
            if (_queue is null || _session is null) return Cancelled();
            item = new QueuedCommand(context, _session.SessionId, _session.Generation, _epoch, execute,
                new TaskCompletionSource<BrowserOpResult>(TaskCreationOptions.RunContinuationsAsynchronously));
        }
        finally
        {
            _gate.Release();
        }

        try
        {
            await _queue!.Writer.WriteAsync(item, cancellationToken);
        }
        catch (Exception)
        {
            return Cancelled();
        }
        return await item.Completion.Task.WaitAsync(cancellationToken);
    }

    private async Task StopSessionAsync(string reason, BrowserInvocationContext? context)
    {
        var session = _session;
        if (session is null)
        {
            await _engine.StopAsync();
            return;
        }
        session.Phase = BrowserSessionPhase.Stopping;
        _epoch++;                               // 撤销排队动作
        await StopFramesAsync();
        RaiseStateChanged();
        EmitStep(context ?? PlaceholderContext(session.OwnerSessionId), session, BrowserOperationKind.Close,
            BrowserStepStatus.Started, "关闭浏览器");
        await TeardownQueueAsync();
        await _engine.StopAsync();
        _session = null;
        _page = null;
        _snapshot = null;
        _pending = null;
        _pendingTarget = null;
        RaiseStateChanged();
        _host.Log($"[browser] 会话 {session.SessionId} 已关闭（{reason}）");
    }

    private async Task TeardownQueueAsync()
    {
        _queue?.Writer.TryComplete();
        _sessionCts?.Cancel();
        if (_queueLoop is not null)
        {
            await Task.WhenAny(_queueLoop, Task.Delay(2000));   // 在途调用随上下文关闭释放
        }
        _queue = null;
        _queueLoop = null;
        _sessionCts?.Dispose();
        _sessionCts = null;
        _taskCts?.Cancel();
        _taskCts?.Dispose();
        _taskCts = null;
    }

    // ── 空闲与恢复 ──────────────────────────────────────────────────────

    private async Task CheckIdleSafeAsync()
    {
        try { await CheckIdleAsync(DateTimeOffset.UtcNow); }
        catch (Exception exception) { _host.Log($"[browser] 空闲检查异常：{exception.Message}"); }
    }

    /// <summary>空闲检查（测试直接传入时间）。人工接管/暂停期间不计时。</summary>
    internal async Task CheckIdleAsync(DateTimeOffset now)
    {
        await _gate.WaitAsync();
        try
        {
            if (_session is null || _session.ControlOwner != BrowserControlOwner.Agent) return;
            if (now - _session.LastActivityAt < IdleTimeout) return;
            _host.Log($"[browser] 空闲超过 {IdleTimeout.TotalMinutes:F0} 分钟，关闭会话");
            await StopSessionAsync("空闲超时", null);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void OnEngineClosed()
    {
        if (_disposed) return;
        _ = Task.Run(RecoverAsync);
    }

    /// <summary>断连恢复：最多一次；恢复后进入新代际、不重放原任务。</summary>
    private async Task RecoverAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_session is null || _disposed) return;
            if (_recoveredOnce)
            {
                _host.Log("[browser] 浏览器再次断开，已用完一次恢复机会，会话结束");
                _session.Phase = BrowserSessionPhase.Faulted;
                RaiseStateChanged();
                await StopFramesAsync();
                await TeardownQueueAsync();
                await _engine.StopAsync();
                _session = null;
                _page = null;
                RaiseStateChanged();
                return;
            }
            _recoveredOnce = true;
            var owner = _session;
            var options = owner.Options;
            owner.Phase = BrowserSessionPhase.Recovering;
            _epoch++;
            RaiseStateChanged();
            _host.Log("[browser] 浏览器意外断开，尝试恢复一次");
            await TeardownQueueAsync();
            await _engine.StopAsync();
            try
            {
                var browserContext = await _engine.LaunchAsync(_profileDir, options, CancellationToken.None);
                AttachPageTracking(browserContext);
                _page = browserContext.Pages.FirstOrDefault() ?? await browserContext.NewPageAsync();
                owner.ActivePageId = _pageIds.TryGetValue(_page, out var recoveredPageId) ? recoveredPageId : "page-1";
                owner.Generation = ++_generation;
                owner.DocumentVersion = 1;
                owner.ControlOwner = BrowserControlOwner.Agent;
                owner.LastActivityAt = DateTimeOffset.UtcNow;
                owner.Phase = BrowserSessionPhase.Running;
                await StartFramesAsync(_page, owner, owner.Options.ViewportWidth, owner.Options.ViewportHeight);
                StartQueue(owner);
                RaiseStateChanged();
                _host.Log($"[browser] 已恢复（代际 {owner.Generation}）：{_page.Url}；原任务不重放");
            }
            catch (Exception exception)
            {
                _engine.State = BrowserEngineState.Faulted;
                _session = null;
                _page = null;
                RaiseStateChanged();
                _host.Log($"[browser] 恢复失败：{exception.Message}");
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    // ── 内部 ────────────────────────────────────────────────────────────

    private static BrowserInvocationContext PlaceholderContext(string owner) => new()
    {
        Channel = BrowserChannel.Local,
        AgentSessionId = owner,
        OperationId = "internal",
        IsInteractive = false,
    };

    private void Touch()
    {
        if (_session is not null) _session.LastActivityAt = DateTimeOffset.UtcNow;
    }

    private BrowserOpResult? Reject(BrowserInvocationContext context)
    {
        if (_session is null)
        {
            return Error(BrowserErrorCodes.SessionNotFound, retryable: true, nextAction: "browser_open");
        }
        return _session.OwnerSessionId == context.AgentSessionId
            ? null
            : Error(BrowserErrorCodes.SessionOwnerMismatch, retryable: false);
    }

    /// <summary>页面命令的前置条件：运行中且控制权在 Agent（非运行/暂停为忙，人工接管为用户在手）。</summary>
    private BrowserOpResult? ControlRejection() => ControlRejection(_session);

    private static BrowserOpResult? ControlRejection(BrowserSession? session)
    {
        if (session is null)
            return Error(BrowserErrorCodes.SessionNotFound, retryable: true, nextAction: "browser_open");
        if (session.Phase != BrowserSessionPhase.Running)
            return Error(BrowserErrorCodes.SessionBusy, retryable: true);
        return session.ControlOwner switch
        {
            BrowserControlOwner.Agent => null,
            BrowserControlOwner.Panel or BrowserControlOwner.Native or BrowserControlOwner.AwaitingConfirmation =>
                Error(BrowserErrorCodes.UserInControl, retryable: true),
            _ => Error(BrowserErrorCodes.SessionBusy, retryable: true),
        };
    }

    private BrowserOpResult PageFailure(PlaywrightException exception)
    {
        if (exception.Message.Contains("Timeout", StringComparison.OrdinalIgnoreCase))
        {
            return Error(BrowserErrorCodes.OperationTimeout, retryable: true);
        }
        _host.Log($"[browser] 页面操作失败：{exception.Message}");
        return Error(BrowserErrorCodes.BrowserDisconnected, retryable: true);
    }

    private void RaiseStateChanged() => StateChanged?.Invoke();

    private void EmitStep(BrowserInvocationContext context, BrowserSession session, BrowserOperationKind kind,
        BrowserStepStatus status, string description) => StepReported?.Invoke(new BrowserStep
    {
        OperationId = context.OperationId,
        TaskId = context.TaskId,
        PageId = session.ActivePageId,
        OperationSource = BrowserOperationSource.Agent,
        Kind = kind,
        Status = status,
        Description = description,
        At = DateTimeOffset.UtcNow,
    });

    private static async Task<string> SafeTitleAsync(IPage page)
    {
        try { return await page.TitleAsync(); }
        catch { return ""; }
    }

    private static BrowserOpResult Cancelled() => new()
    {
        Ok = false,
        Code = BrowserErrorCodes.OperationCancelled,
        Outcome = BrowserOutcome.NotExecuted,
        Retryable = false,
    };

    private static BrowserOpResult Succeeded(BrowserSessionState? session = null) => new()
    {
        Ok = true,
        Outcome = BrowserOutcome.Succeeded,
        Session = session,
    };

    private static BrowserOpResult Error(string code, bool retryable, string? nextAction = null) => new()
    {
        Ok = false,
        Code = code,
        Outcome = BrowserOutcome.NotExecuted,
        Retryable = retryable,
        NextAction = nextAction,
    };

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _idleTimer.DisposeAsync();
        await _gate.WaitAsync();
        try
        {
            _epoch++;
            await StopFramesAsync();
            await TeardownQueueAsync();
            await _engine.StopAsync();
            _session = null;
            _page = null;
        }
        finally
        {
            _gate.Release();
            _gate.Dispose();
        }
    }
}
