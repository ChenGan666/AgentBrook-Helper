using AgentBrook.Agent.Skills;

namespace AgentBrook.Agent;

/// <summary>智能体运行状态（用于宿主 UI 的状态展示）。</summary>
public enum BrookRunState
{
    Idle,
    Thinking,
    CallingTool,
    AwaitingApproval,
    AwaitingUserAnswer,
}

/// <summary>智能体对外抛出的流式事件（宿主据此渲染界面）。</summary>
public abstract record BrookEvent
{
    /// <summary>运行状态变化。</summary>
    public sealed record Status(BrookRunState State, string? Detail = null) : BrookEvent;

    /// <summary>本回合经聊天装饰链生效的插件清单（v1.1，仅装饰器型）：气泡据此显示插件图标（最少 3 秒，回合结束隐藏）。
    /// 能力型/被动插件（浏览器/语音/IM）不在其中，由宿主按实际工具/能力调用展示。</summary>
    public sealed record PluginsInvoked(IReadOnlyList<string> Ids) : BrookEvent;

    /// <summary>助手文本增量。</summary>
    public sealed record TextDelta(string Text) : BrookEvent;

    /// <summary>模型发起一次工具调用（ask_user 亦由此事件先行为宿主所知）。</summary>
    public sealed record ToolStarted(string Name, string? ArgumentsJson) : BrookEvent;

    /// <summary>一次工具调用完成（ResultPreview 为结果前若干字符，供宿主展示执行反馈）。</summary>
    public sealed record ToolCompleted(string Name, string? ResultPreview) : BrookEvent;

    /// <summary>子代理发起一次工具调用（Worker 为子代理名，delegate 子代理固定为 "delegate"）。
    /// 宿主执行面板据此渲染子代理过程行（与主 Agent 工具行区分署名）。</summary>
    public sealed record WorkerToolStarted(string Worker, string Tool, string? ArgumentsJson) : BrookEvent;

    /// <summary>子代理一次工具调用完成（ResultPreview 为结果前若干字符）。</summary>
    public sealed record WorkerToolCompleted(string Worker, string Tool, string? ResultPreview) : BrookEvent;

    /// <summary>子代理状态变化（Queued/Running/Paused/Stopped/Idle；Detail 为附加说明，如任务描述）。</summary>
    public sealed record WorkerStateChanged(string Worker, string State, string? Detail) : BrookEvent;

    /// <summary>任务清单更新（todo_write 完成后发出，PlanText 为完整渲染文本，宿主可直接展示）。</summary>
    public sealed record PlanChanged(string PlanText) : BrookEvent;

    /// <summary>新话题阶段开启（阶段摘要导航锚点：Id 阶段号、Title 标题、StartHint 起始用户消息开头）。</summary>
    public sealed record StageStarted(int Id, string Title, string StartHint) : BrookEvent;

    /// <summary>Token 用量（每回合结束发出；CumTotal 为应用累计总消耗）。</summary>
    public sealed record Usage(long TurnInput, long TurnOutput, long TurnTotal, long CumTotal) : BrookEvent;

    /// <summary>一个回合结束（最终回答已完整输出）。</summary>
    public sealed record TurnCompleted() : BrookEvent;

    /// <summary>本回合任务产物已采集完成（有产物才发出；宿主在最终回复底部渲染产物卡）。</summary>
    public sealed record ArtifactsReady(Infrastructure.TaskArtifacts Artifacts) : BrookEvent;

    /// <summary>本回合出站脱敏徽标（T5.3）：挂在用户气泡旁，悬停看模型实际收到的脱敏后文本。
    /// IconPath = 插件包内 icon.png（不存在时 UI 回退 emoji）。</summary>
    public sealed record MaskingBadge(int MaskedCount, string? MaskedPreview, bool ImagesPresent, string? IconPath) : BrookEvent;

    /// <summary>回合内发生错误。</summary>
    public sealed record Failed(string Message) : BrookEvent;
}

/// <summary>工具目录条目。</summary>
public sealed record ToolInfo(string Name, string Source);

/// <summary>智能体静态信息快照（供宿主初始化界面）。</summary>
public sealed record BrookSnapshot(
    string Name,
    string CurrentModel,
    IReadOnlyList<string> Models,
    string WorkspaceRoot,
    IReadOnlyList<string> MemoryFiles,
    IReadOnlyList<SkillInfo> Skills,
    IReadOnlyList<ToolInfo> Tools,
    IReadOnlyList<string> ApprovalTools,
    IReadOnlyList<(string Server, int Tools)> McpServers);
