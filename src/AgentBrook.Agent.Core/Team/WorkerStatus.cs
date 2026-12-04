namespace AgentBrook.Agent.Team;

/// <summary>
/// 工作 Agent 生命周期状态（主 Agent 经控制工具迁移）：
/// Idle（空闲）→ Queued（队列有任务）→ Running（执行中）→ Paused（暂停，队列冻结）/ Stopped（终态）。
/// </summary>
public enum WorkerState
{
    Idle,
    Queued,
    Running,
    Paused,
    Stopped,
}

/// <summary>单个任务条目在其生命周期内的状态。</summary>
public enum WorkerTaskState
{
    Queued,
    Running,
    /// <summary>正常完成。</summary>
    Done,
    /// <summary>超时/暂停/停止时以部分结果收尾（成果文件仍保留）。</summary>
    Partial,
    Failed,
    /// <summary>被 stop 取消。</summary>
    Cancelled,
}

/// <summary>任务记录（内存与 tasks/index.jsonl 共用形态）。</summary>
public sealed class TaskRecord
{
    public required string Id { get; init; }
    public required string Description { get; init; }
    public WorkerTaskState State { get; set; }
    public string? ResultFile { get; set; }
    public DateTime CreatedAt { get; init; } = DateTime.Now;
    public DateTime? FinishedAt { get; set; }

    /// <summary>结果文件的相对路径（相对 workers/&lt;名&gt;/，供 read_shared/read_file 取回）。</summary>
    public string? ResultRel => ResultFile;
}

/// <summary>队列中的任务条目（附带执行期取消令牌）。</summary>
public sealed class WorkerTaskItem(TaskRecord record)
{
    public TaskRecord Record { get; } = record;
    public CancellationTokenSource? Cts { get; set; }
}

/// <summary>一次任务执行的结果（文本 + 是否自然完成 + 备注）。</summary>
public sealed record WorkerRunResult(string? Text, bool Completed, string? Note)
{
    public static WorkerRunResult Partial(string? text, string note) => new(text, false, note);
}
