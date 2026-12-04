using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Microsoft.Agents.AI;

namespace AgentBrook.Agent.Team;

/// <summary>
/// 单个工作 Agent 的后台执行机（doc/Team/01 §6）：
/// 任务队列（单飞串行）+ 生命周期状态机 + 会话持久化 + 结果落盘 + 事件外发。
/// 主 Agent 的工具只做入队/控制（非阻塞），执行在本类后台循环推进；
/// 任务完成经 OnSteering 回注主回合（进行中下轮注入，回合外留队下回合注入）。
/// 会话（AgentSession）仅由本类循环线程访问；外部仅经公开控制方法交互。
/// </summary>
public sealed class WorkerRuntime
{
    private readonly object _gate = new();
    private readonly ConcurrentQueue<WorkerTaskItem> _queue = new();
    private readonly SemaphoreSlim _wake = new(0);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly List<TaskRecord> _history = [];
    private int _seq;

    private WorkerState _state = WorkerState.Idle;
    private WorkerTaskItem? _current;
    private Task? _loop;

    public string Name { get; }
    public string WorkerDir { get; }
    public string TasksDir { get; }
    public AIAgent Agent { get; }
    public AgentSession Session { get; }
    public WorkerCaps? Caps { get; }

    /// <summary>任务执行器（晚绑定：构造后、Start 前赋值——闭包需引用本实例做暂停检查）。</summary>
    public Func<WorkerTaskItem, string, AgentSession, CancellationToken, Task<WorkerRunResult>>? TaskRunner { get; set; }

    /// <summary>worker 过程事件（WorkerToolStarted/Completed/StateChanged），宿主执行面板据此渲染。</summary>
    public Action<BrookEvent>? OnEvent { get; init; }

    /// <summary>状态行通知（宿主状态条）。</summary>
    public Action<string>? OnNotify { get; init; }

    /// <summary>完成回注：文本会经主 Agent 的 EnqueueSteering 注入主回合。</summary>
    public Action<string>? OnSteering { get; init; }

    /// <summary>取走本 worker 收件箱（任务开始时并入任务文本）。</summary>
    public Func<IReadOnlyList<(string From, string Text, string Time)>>? TakeInbox { get; init; }

    /// <summary>取走协调者（orchestrator）收件箱（任务完成时随回注带给主 Agent）。</summary>
    public Func<IReadOnlyList<(string From, string Text, string Time)>>? TakeOrchestratorInbox { get; init; }

    /// <summary>会话压缩器参数：阈值（字符，0 关闭）与摘要回调（轻量模型）。</summary>
    public long CompactChars { get; init; }
    public Func<string, CancellationToken, Task<string?>>? Summarize { get; init; }

    public WorkerRuntime(string name, string workerDir, AIAgent agent, AgentSession session, WorkerCaps? caps)
    {
        Name = name;
        WorkerDir = workerDir;
        TasksDir = Path.Combine(workerDir, "tasks");
        Agent = agent;
        Session = session;
        Caps = caps;
        Directory.CreateDirectory(TasksDir);
    }

    public WorkerState State { get { lock (_gate) return _state; } }

    /// <summary>暂停请求标志（执行器在检查点轮询）。</summary>
    public bool PauseRequested { get { lock (_gate) return _state == WorkerState.Paused; } }

    /// <summary>是否有在途/排队工作（宿主退出忙判定用）。</summary>
    public bool IsActive { get { lock (_gate) return _state is WorkerState.Queued or WorkerState.Running; } }

    public int QueuedCount { get { lock (_gate) return _queue.Count; } }

    public IReadOnlyList<TaskRecord> History { get { lock (_gate) return _history.ToList(); } }

    public TaskRecord? CurrentRecord => _current?.Record;

    /// <summary>启动后台循环。</summary>
    public void Start()
    {
        if (_loop is not null)
        {
            return;
        }
        _loop = Task.Run(RunLoopAsync);
    }

    /// <summary>排队一个任务，返回任务号。</summary>
    public string Enqueue(string description)
    {
        TaskRecord rec;
        WorkerState emitState;
        bool wake;
        lock (_gate)
        {
            if (_state == WorkerState.Stopped)
            {
                throw new InvalidOperationException($"工作 Agent {Name} 已停止（可重新 spawn 同名 worker 恢复工作区）");
            }
            rec = new TaskRecord
            {
                Id = $"{Name}-{Interlocked.Increment(ref _seq):D3}",
                Description = description,
                State = WorkerTaskState.Queued,
            };
            _history.Add(rec);
            _queue.Enqueue(new WorkerTaskItem(rec));
            wake = _state is not WorkerState.Paused;
            if (wake && _state != WorkerState.Running)
            {
                _state = WorkerState.Queued;   // 执行中入队保持 Running（队列计数在 QueuedCount 单独反映）
            }
            emitState = _state;
        }
        AppendIndex();
        if (wake)
        {
            _wake.Release();
        }
        EmitState(emitState, Truncate(description, 80));
        return rec.Id;
    }

    /// <summary>暂停：正在执行的任务在下一个检查点以部分结果收尾，队列冻结。</summary>
    public void Pause()
    {
        lock (_gate)
        {
            if (_state is WorkerState.Stopped or WorkerState.Paused or WorkerState.Idle)
            {
                return;
            }
            _state = WorkerState.Paused;
        }
        EmitState(WorkerState.Paused, null);
        OnNotify?.Invoke($"{Name} 已请求暂停（当前任务将在检查点收尾）");
    }

    /// <summary>恢复：队列继续。</summary>
    public void Resume()
    {
        lock (_gate)
        {
            if (_state != WorkerState.Paused)
            {
                return;
            }
            _state = _queue.IsEmpty ? WorkerState.Idle : WorkerState.Queued;
        }
        EmitState(State, null);
        if (State == WorkerState.Queued)
        {
            _wake.Release();
        }
        OnNotify?.Invoke($"{Name} 已恢复");
    }

    /// <summary>停止：取消当前任务、清空队列、会话落盘（终态，工作区文件保留）。</summary>
    public async Task StopAsync()
    {
        WorkerTaskItem? current;
        lock (_gate)
        {
            if (_state == WorkerState.Stopped)
            {
                return;
            }
            _state = WorkerState.Stopped;
            current = _current;
            while (_queue.TryDequeue(out var q))
            {
                q.Record.State = WorkerTaskState.Cancelled;
                q.Record.FinishedAt = DateTime.Now;
            }
        }
        _wake.Release();
        try { current?.Cts?.Cancel(); } catch { }
        AppendIndex();
        EmitState(WorkerState.Stopped, null);
        OnNotify?.Invoke($"{Name} 已停止");
        await PersistSessionAsync();
    }

    /// <summary>进程退出：取消循环并落盘。</summary>
    public async Task ShutdownAsync()
    {
        try { _lifetime.Cancel(); } catch { }
        _wake.Release();
        await PersistSessionAsync();
        if (_loop is not null)
        {
            try { await _loop.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        }
    }

    /// <summary>会话落盘（原子写）。</summary>
    public async Task PersistSessionAsync()
    {
        try
        {
            var json = await Agent.SerializeSessionAsync(Session);
            var file = Path.Combine(WorkerDir, "session.json");
            var tmp = file + ".tmp";
            await File.WriteAllTextAsync(tmp, json.GetRawText());
            File.Move(tmp, file, true);
        }
        catch (Exception ex)
        {
            OnNotify?.Invoke($"会话落盘失败（{Name}）：{ex.Message}");
        }
    }

    /// <summary>spawn 时恢复会话：存在 session.json 则反序列化（失败降级新会话）。</summary>
    public static async Task<(AgentSession Session, bool Restored)> RestoreOrCreateSessionAsync(AIAgent agent, string workerDir)
    {
        var file = Path.Combine(workerDir, "session.json");
        if (File.Exists(file))
        {
            try
            {
                var json = await File.ReadAllTextAsync(file);
                using var doc = JsonDocument.Parse(json);
                var session = await agent.DeserializeSessionAsync(doc.RootElement);
                return (session, true);
            }
            catch
            {
                // 会话文件损坏：降级新会话（产出文件仍在）
            }
        }
        return (await agent.CreateSessionAsync(), false);
    }

    private async Task RunLoopAsync()
    {
        try
        {
            while (true)
            {
                await _wake.WaitAsync(_lifetime.Token);
                while (true)
                {
                    WorkerTaskItem? item;
                    lock (_gate)
                    {
                        if (_state == WorkerState.Stopped)
                        {
                            return;
                        }
                        if (_state == WorkerState.Paused)
                        {
                            break;   // 队列冻结，等待 resume
                        }
                        if (_queue.TryDequeue(out item))
                        {
                            _current = item;
                            item.Record.State = WorkerTaskState.Running;
                            _state = WorkerState.Running;
                        }
                        else
                        {
                            _state = WorkerState.Idle;
                        }
                    }
                    if (item is null)
                    {
                        EmitState(WorkerState.Idle, null);
                        break;
                    }
                    await RunOneAsync(item);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 进程退出/关停：循环结束
        }
    }

    private async Task RunOneAsync(WorkerTaskItem item)
    {
        EmitState(WorkerState.Running, Truncate(item.Record.Description, 120));
        OnNotify?.Invoke($"{Name} 开始执行任务…");
        WorkerRunResult? result = null;
        try
        {
            if (TaskRunner is null)
            {
                throw new InvalidOperationException("TaskRunner 未接线");
            }
            var enriched = item.Record.Description;
            var pending = TakeInbox?.Invoke() ?? [];
            if (pending.Count > 0)
            {
                enriched += "\n\n[其他成员的留言]\n" + string.Join("\n", pending.Select(m => $"- {m.From}: {m.Text}"));
            }
            item.Cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            result = await TaskRunner(item, enriched, Session, item.Cts.Token);
        }
        catch (OperationCanceledException)
        {
            result = WorkerRunResult.Partial(null, "（任务被中止，部分成果可能已写入工作目录）");
        }
        catch (Exception ex)
        {
            result = WorkerRunResult.Partial(null, "任务执行异常：" + ex.Message);
            item.Record.State = WorkerTaskState.Failed;
        }
        try { item.Cts?.Dispose(); } catch { }

        if (item.Record.State != WorkerTaskState.Failed)
        {
            lock (_gate)
            {
                item.Record.State = result!.Completed
                    ? WorkerTaskState.Done
                    : _state == WorkerState.Stopped ? WorkerTaskState.Cancelled : WorkerTaskState.Partial;
            }
        }
        item.Record.FinishedAt = DateTime.Now;
        item.Record.ResultFile = await WriteResultAsync(item, result!);
        AppendIndex();
        lock (_gate)
        {
            _current = null;
        }

        // 协调者留言 + 完成回注主回合
        var notes = TakeOrchestratorInbox?.Invoke() ?? [];
        var noteText = notes.Count > 0
            ? "\n[成员留言]\n" + string.Join("\n", notes.Select(m => $"[{m.From}] {m.Text}"))
            : "";
        var body = result!.Text ?? result.Note ?? "";
        var steering = item.Record.State switch
        {
            WorkerTaskState.Done => $"子代理 {Name} 已完成任务：{Truncate(body, 160)}",
            WorkerTaskState.Partial => $"子代理 {Name} 任务部分完成（{result.Note ?? "已收尾"}）：{Truncate(body, 160)}",
            WorkerTaskState.Cancelled => $"子代理 {Name} 的任务已被停止",
            _ => $"子代理 {Name} 任务失败：{Truncate(body, 160)}",
        };
        OnSteering?.Invoke(steering + noteText);

        await PersistSessionAsync();

        // 会话压缩（任务边界执行，阈值内不动作）
        if (CompactChars > 0 && Summarize is not null)
        {
            await WorkerSessionCompactor.CompactIfNeededAsync(Agent, Session, CompactChars, Summarize, OnNotify);
        }
    }

    private async Task<string?> WriteResultAsync(WorkerTaskItem item, WorkerRunResult result)
    {
        try
        {
            var rel = Path.Combine("tasks", $"{item.Record.Id}-result.md");
            var full = Path.Combine(WorkerDir, rel);
            var sb = new StringBuilder();
            sb.AppendLine($"# 任务结果 {item.Record.Id}");
            sb.AppendLine();
            sb.AppendLine($"- 任务：{item.Record.Description}");
            sb.AppendLine($"- 状态：{item.Record.State}");
            sb.AppendLine($"- 完成时间：{item.Record.FinishedAt:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine();
            sb.AppendLine(result.Text ?? result.Note ?? "（无文字产出）");
            await File.WriteAllTextAsync(full, sb.ToString());
            return rel;
        }
        catch (Exception ex)
        {
            OnNotify?.Invoke($"结果落盘失败（{Name}）：{ex.Message}");
            return null;
        }
    }

    private void AppendIndex()
    {
        try
        {
            var indexFile = Path.Combine(TasksDir, "index.jsonl");
            List<TaskRecord> snapshot;
            lock (_gate)
            {
                snapshot = [.. _history];
            }
            var lines = snapshot.Select(r => JsonSerializer.Serialize(new
            {
                r.Id,
                r.Description,
                State = r.State.ToString(),
                r.ResultFile,
                CreatedAt = r.CreatedAt.ToString("yyyy-MM-dd HH:mm:ss"),
                FinishedAt = r.FinishedAt?.ToString("yyyy-MM-dd HH:mm:ss"),
            }));
            File.WriteAllText(indexFile, string.Join("\n", lines));
        }
        catch
        {
            // 索引落盘失败不影响主流程
        }
    }

    private void EmitState(WorkerState state, string? detail) =>
        OnEvent?.Invoke(new BrookEvent.WorkerStateChanged(Name, state.ToString(), detail));

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..max] + "…";
}
