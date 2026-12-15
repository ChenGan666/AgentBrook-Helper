// ── 浏览器自动化能力（additive，doc/Browser v2.0 §03）────────────────────────
// 宿主经 PluginRegistry.GetCapability<IBrowserAutomationCapability>() 发现唯一实现；
// 契约对象一律属性式（红线 4）。能力方法只接受宿主构造的可信调用上下文，
// 渠道与对话归属不从模型参数推断。帧只走 LatestFrame 拉取，不发帧事件。

namespace AgentBrook.Plugin.Abstractions;

/// <summary>引擎状态（设置页状态行与宿主引导用）。</summary>
public enum BrowserEngineState
{
    NotInstalled = 0,
    Installing = 1,
    Ready = 2,
    Faulted = 3,
}

/// <summary>会话阶段（BrowserSessionState.SessionState 的取值）。</summary>
public enum BrowserSessionPhase
{
    Stopped = 0,
    Starting = 1,
    Running = 2,
    Stopping = 3,
    Recovering = 4,
    Faulted = 5,
}

/// <summary>控制权持有人：同一时刻只有一个。</summary>
public enum BrowserControlOwner
{
    Agent = 0,
    Paused = 1,
    Panel = 2,
    Native = 3,
    AwaitingConfirmation = 4,
}

/// <summary>调用来源渠道。首版只放行 Local，其余在执行前拒绝。</summary>
public enum BrowserChannel
{
    Unknown = 0,
    Local = 1,
    Im = 2,
    A2a = 3,
    SubAgent = 4,
    Background = 5,
}

/// <summary>操作结果分类（协议字段，四个取值固定）。</summary>
public enum BrowserOutcome
{
    NotExecuted = 0,
    Succeeded = 1,
    Failed = 2,
    Unknown = 3,
}

/// <summary>接管模式：面板原地接管或原生窗口接管。</summary>
public enum BrowserTakeOverMode
{
    Panel = 0,
    Native = 1,
}

/// <summary>步骤发起方（步骤列表展示用，不含输入值）。</summary>
public enum BrowserOperationSource
{
    Agent = 0,
    User = 1,
    System = 2,
}

/// <summary>步骤状态。</summary>
public enum BrowserStepStatus
{
    Started = 0,
    Succeeded = 1,
    Failed = 2,
    Cancelled = 3,
    Unknown = 4,
}

/// <summary>操作种类（步骤与待确认动作共用）。</summary>
public enum BrowserOperationKind
{
    Status = 0,
    Open = 1,
    Close = 2,
    Pause = 3,
    Resume = 4,
    TakeOver = 5,
    HandBack = 6,
    CancelTask = 7,
    Navigate = 8,
    Back = 9,
    SwitchPage = 10,
    Snapshot = 11,
    Click = 12,
    Fill = 13,
    Submit = 14,
    Extract = 15,
    Scroll = 16,
    Wait = 17,
    Login = 18,
    Input = 19,
    Drag = 20,
}

/// <summary>面板输入事件种类（坐标一律为页面 CSS px）。</summary>
public enum BrowserInputKind
{
    PointerDown = 0,
    PointerMove = 1,
    PointerUp = 2,
    Click = 3,
    Wheel = 4,
    KeyDown = 5,
    KeyUp = 6,
    Text = 7,
    Focus = 8,
    Blur = 9,
}

/// <summary>鼠标按键。</summary>
public enum BrowserMouseButton
{
    Left = 0,
    Middle = 1,
    Right = 2,
}

/// <summary>快照模式。首版只有 compact 与 scope；full / diff 延后。</summary>
public enum BrowserSnapshotMode
{
    Compact = 0,
    Scope = 1,
}

/// <summary>等待条件。</summary>
public enum BrowserWaitCondition
{
    Exists = 0,
    Visible = 1,
    Hidden = 2,
    TextContains = 3,
}

/// <summary>稳定错误码（模型可见协议值，宿主白名单映射）。</summary>
public static class BrowserErrorCodes
{
    public const string PluginDisabled = "PLUGIN_DISABLED";
    public const string EngineNotReady = "ENGINE_NOT_READY";
    public const string ChannelNotAllowed = "CHANNEL_NOT_ALLOWED";
    public const string SessionOwnerMismatch = "SESSION_OWNER_MISMATCH";
    public const string SessionNotFound = "SESSION_NOT_FOUND";
    public const string SessionBusy = "SESSION_BUSY";
    public const string UserInControl = "USER_IN_CONTROL";
    public const string PageChanged = "PAGE_CHANGED";
    public const string StaleElementRef = "STALE_ELEMENT_REF";
    public const string ElementNotFound = "ELEMENT_NOT_FOUND";
    public const string ConfirmationRequired = "CONFIRMATION_REQUIRED";
    public const string UserRejected = "USER_REJECTED";
    public const string OperationTimeout = "OPERATION_TIMEOUT";
    public const string OperationCancelled = "OPERATION_CANCELLED";
    public const string BrowserDisconnected = "BROWSER_DISCONNECTED";
    public const string ResultUnknown = "RESULT_UNKNOWN";
    /// <summary>当前插件版本没有该能力（如未实现可选扩展接口）。</summary>
    public const string OperationUnsupported = "OPERATION_UNSUPPORTED";
}

/// <summary>宿主构造的可信调用上下文；渠道与对话归属不能由模型指定。</summary>
public sealed class BrowserInvocationContext
{
    public required BrowserChannel Channel { get; init; }

    /// <summary>发起回合所属的本机对话（Agent 会话 id）。</summary>
    public required string AgentSessionId { get; init; }

    public long TurnId { get; init; }

    /// <summary>浏览器任务 id；无任务的调用（status/close）为空。</summary>
    public string? TaskId { get; init; }

    /// <summary>本次调用 id（步骤与审计关联）。</summary>
    public required string OperationId { get; init; }

    /// <summary>是否为本地交互回合（标记来自宿主回合入口）。</summary>
    public bool IsInteractive { get; init; }
}

/// <summary>会话启动选项。首版 Profile 固定 default，不接受路径。</summary>
public sealed class BrowserStartOptions
{
    public bool Headless { get; init; } = true;

    public int ViewportWidth { get; init; } = 1280;

    public int ViewportHeight { get; init; } = 800;
}

/// <summary>会话状态快照。Generation 在重建上下文时递增，宿主据此丢弃旧事件。</summary>
public sealed class BrowserSessionState
{
    public required string SessionId { get; init; }

    public required int Generation { get; init; }

    /// <summary>所属 Agent 对话（活跃页与帧只对该对话可见）。</summary>
    public required string OwnerSessionId { get; init; }

    public string? ActivePageId { get; init; }

    public long DocumentVersion { get; init; }

    public required BrowserSessionPhase SessionState { get; init; }

    public required BrowserControlOwner ControlOwner { get; init; }

    public string? CurrentTaskId { get; init; }

    public DateTimeOffset StartedAt { get; init; }

    public DateTimeOffset LastActivityAt { get; init; }
}

/// <summary>一帧不可变画面：JPEG 字节与像素尺寸（尺寸取自 JPEG 的 SOF 段）。</summary>
public sealed class BrowserFrame
{
    public required string SessionId { get; init; }

    public required int Generation { get; init; }

    public required string PageId { get; init; }

    public required long DocumentVersion { get; init; }

    /// <summary>帧序号（同一会话内递增；宿主按序号判重）。</summary>
    public required long Sequence { get; init; }

    public DateTimeOffset CapturedAt { get; init; }

    public required ReadOnlyMemory<byte> Jpeg { get; init; }

    public int JpegWidth { get; init; }

    public int JpegHeight { get; init; }

    /// <summary>该帧对应的页面视口（CSS px），输入映射用。</summary>
    public int ViewportWidth { get; init; }

    public int ViewportHeight { get; init; }
}

/// <summary>步骤上报（宿主步骤列表按 OperationId 更新同一行；不含输入值）。</summary>
public sealed class BrowserStep
{
    public required string OperationId { get; init; }

    public string? TaskId { get; init; }

    public string? PageId { get; init; }

    public long Sequence { get; init; }

    public required BrowserOperationSource OperationSource { get; init; }

    public required BrowserOperationKind Kind { get; init; }

    public required BrowserStepStatus Status { get; init; }

    public string Description { get; init; } = "";

    public DateTimeOffset At { get; init; }

    public long DurationMs { get; init; }

    public string? ErrorCode { get; init; }

    /// <summary>可选高亮矩形（页面 CSS px）。</summary>
    public BrowserRect? Highlight { get; init; }
}

/// <summary>页面矩形（CSS px）。</summary>
public sealed class BrowserRect
{
    public required double X { get; init; }

    public required double Y { get; init; }

    public required double Width { get; init; }

    public required double Height { get; init; }
}

/// <summary>快照结果：只含精简元素与标题地址，真实定位信息留在插件内。</summary>
public sealed class BrowserSnapshotResult
{
    public required string SnapshotId { get; init; }

    public required string PageId { get; init; }

    public required long DocumentVersion { get; init; }

    public string Title { get; init; } = "";

    public string Url { get; init; } = "";

    public IReadOnlyList<BrowserElementRef> Elements { get; init; } = [];

    public bool Truncated { get; init; }
}

/// <summary>快照内的元素引用（模型只拿 RefId 与精简描述）。</summary>
public sealed class BrowserElementRef
{
    public required string RefId { get; init; }

    public required string SnapshotId { get; init; }

    /// <summary>多帧快照时的帧标识；单帧为空。</summary>
    public string? FrameId { get; init; }

    public string Role { get; init; } = "";

    public string Name { get; init; } = "";

    /// <summary>精简状态（如 enabled / checked）；不放表单值。</summary>
    public string? State { get; init; }
}

/// <summary>面板输入事件。坐标与滚轮量已由宿主按显示帧映射为页面 CSS px。</summary>
public sealed class BrowserInputEvent
{
    public required int Generation { get; init; }

    public required string PageId { get; init; }

    public required long DocumentVersion { get; init; }

    /// <summary>输入序号（宿主递增；插件按序丢弃过期事件）。</summary>
    public long Sequence { get; init; }

    public required BrowserInputKind Kind { get; init; }

    public double X { get; init; }

    public double Y { get; init; }

    public BrowserMouseButton Button { get; init; }

    /// <summary>滚轮增量（像素，正值向下）。</summary>
    public double DeltaY { get; init; }

    /// <summary>按键名（如 Enter / a）。</summary>
    public string? Key { get; init; }

    /// <summary>文本输入（走输入通道，不模拟逐键）。</summary>
    public string? Text { get; init; }
}

/// <summary>操作结果。专用数据放可选属性，不用异常文本作为协议。</summary>
public sealed class BrowserOpResult
{
    public required bool Ok { get; init; }

    /// <summary>失败时的稳定错误码（BrowserErrorCodes）；成功为 null。</summary>
    public string? Code { get; init; }

    public required BrowserOutcome Outcome { get; init; }

    /// <summary>满足下一步条件后能否重新请求（不代表自动重放）。</summary>
    public bool Retryable { get; init; }

    public bool PageChanged { get; init; }

    public bool SnapshotRequired { get; init; }

    /// <summary>建议的下一步（工具名或 install-browser 等宿主约定值）。</summary>
    public string? NextAction { get; init; }

    public long DurationMs { get; init; }

    /// <summary>当前会话状态（涉及会话的操作返回）。</summary>
    public BrowserSessionState? Session { get; init; }

    public BrowserSnapshotResult? Snapshot { get; init; }

    public BrowserExtractResult? Extract { get; init; }

    public IReadOnlyList<BrowserPageInfo>? Pages { get; init; }

    /// <summary>待确认动作（CONFIRMATION_REQUIRED 时由宿主展示并消费一次）。</summary>
    public PendingBrowserAction? Pending { get; init; }

    public string? Title { get; init; }

    public string? Url { get; init; }

    /// <summary>可公开的执行说明（如点击落点与兜底方式），供模型判断是否真的生效；不含私密输入。</summary>
    public string? Detail { get; init; }
}

/// <summary>提取结果：只含允许的正文或字段，长度受调用方与宿主双重上限约束。</summary>
public sealed class BrowserExtractResult
{
    public string Text { get; init; } = "";

    public bool Truncated { get; init; }
}

/// <summary>页面清单条目（首版只允许一个活跃页）。</summary>
public sealed class BrowserPageInfo
{
    public required string PageId { get; init; }

    public string Url { get; init; } = "";

    public string Title { get; init; } = "";

    public bool IsActive { get; init; }
}

/// <summary>待确认动作：仅宿主与插件间传递，不交给模型。</summary>
public sealed class PendingBrowserAction
{
    public required string ActionId { get; init; }

    public required string SessionId { get; init; }

    public required int Generation { get; init; }

    public required string PageId { get; init; }

    public required long DocumentVersion { get; init; }

    public required string OperationId { get; init; }

    public required BrowserOperationKind OperationKind { get; init; }

    /// <summary>给用户看的动作摘要（目标站点、动作、可读后果；不含私密输入）。</summary>
    public required string UserVisibleSummary { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset ExpiresAt { get; init; }
}

/// <summary>页面目标：同一操作只选一种定位方式（引用 / 限定选择器 / 当前视口坐标）。</summary>
public sealed class BrowserTargetRequest
{
    public string? SnapshotId { get; init; }

    public string? RefId { get; init; }

    public string? Selector { get; init; }

    /// <summary>点击时使用的当前视口 CSS 坐标。</summary>
    public double? X { get; init; }

    public double? Y { get; init; }
}

/// <summary>快照请求。</summary>
public sealed class BrowserSnapshotRequest
{
    public BrowserSnapshotMode Mode { get; init; } = BrowserSnapshotMode.Compact;

    /// <summary>限定区域（选择器或引用）。</summary>
    public BrowserTargetRequest? Scope { get; init; }
}

/// <summary>填写请求。Clear=true 时先清空再输入。</summary>
public sealed class BrowserFillRequest
{
    public required BrowserTargetRequest Target { get; init; }

    public required string Value { get; init; }

    public bool Clear { get; init; } = true;
}

/// <summary>提取请求。</summary>
public sealed class BrowserExtractRequest
{
    public BrowserTargetRequest? Target { get; init; }

    /// <summary>只取该属性（如 href）；空 = 取文本。</summary>
    public string? Attribute { get; init; }

    public int MaxChars { get; init; }
}

/// <summary>滚动请求。</summary>
public sealed class BrowserScrollRequest
{
    public required double DeltaY { get; init; }

    public BrowserTargetRequest? Target { get; init; }
}

/// <summary>拖动请求：从 Source 按下、移动 Steps 步到 Target 后抬起（真鼠标事件）。</summary>
public sealed class BrowserDragRequest
{
    public required BrowserTargetRequest Source { get; init; }

    public required BrowserTargetRequest Target { get; init; }

    /// <summary>中间移动步数（1–50）；步进间隔约 15ms，够触发拖动阈值与拖拽事件。</summary>
    public int Steps { get; init; } = 12;

    public BrowserMouseButton Button { get; init; } = BrowserMouseButton.Left;
}

/// <summary>等待请求。有限超时，控制命令可中断。</summary>
public sealed class BrowserWaitRequest
{
    public required BrowserWaitCondition Condition { get; init; }

    public BrowserTargetRequest? Target { get; init; }

    /// <summary>TextContains 时要比对的文本。</summary>
    public string? Text { get; init; }

    public int TimeoutMs { get; init; } = 15000;
}

/// <summary>
/// 浏览器自动化能力（可选能力接口，doc/Browser v2.0 §03 §2）。
/// 会话、页面与帧的状态只由插件写入；宿主只读状态、拉取最新帧、转发面板输入。
/// </summary>
public interface IBrowserAutomationCapability : IPluginCapability
{
    /// <summary>引擎状态（不启动引擎）。</summary>
    BrowserEngineState EngineState { get; }

    /// <summary>当前会话；无会话为 null。</summary>
    BrowserSessionState? Current { get; }

    /// <summary>最新可显示帧；无可显示帧为 null。只拉取，不发帧事件。</summary>
    BrowserFrame? LatestFrame { get; }

    /// <summary>状态变化通知（含会话关闭）。宿主先订阅再读 Current，按代际去重。</summary>
    event Action? StateChanged;

    /// <summary>步骤上报（按 OperationId 更新同一行）。</summary>
    event Action<BrowserStep>? StepReported;

    /// <summary>创建或复用本对话的会话。引擎未就绪返回 ENGINE_NOT_READY。</summary>
    Task<BrowserOpResult> StartAsync(BrowserInvocationContext context, BrowserStartOptions options, CancellationToken cancellationToken = default);

    /// <summary>关闭会话（无会话幂等）。</summary>
    Task<BrowserOpResult> StopAsync(BrowserInvocationContext context, CancellationToken cancellationToken = default);

    /// <summary>取消当前任务（不关闭会话）。</summary>
    Task<BrowserOpResult> CancelTaskAsync(BrowserInvocationContext context, CancellationToken cancellationToken = default);

    Task<BrowserOpResult> PauseAsync(BrowserInvocationContext context, CancellationToken cancellationToken = default);

    Task<BrowserOpResult> RequestUserTakeOverAsync(BrowserInvocationContext context, BrowserTakeOverMode mode, CancellationToken cancellationToken = default);

    Task<BrowserOpResult> FinishUserTakeOverAsync(BrowserInvocationContext context, CancellationToken cancellationToken = default);

    Task<BrowserOpResult> ResumeAsync(BrowserInvocationContext context, CancellationToken cancellationToken = default);

    /// <summary>面板输入（仅本地面板接管态；只转发实际显示帧对应的页面）。</summary>
    Task<BrowserOpResult> InputAsync(BrowserInvocationContext context, BrowserInputEvent input, CancellationToken cancellationToken = default);

    Task<BrowserOpResult> ListPagesAsync(BrowserInvocationContext context, CancellationToken cancellationToken = default);

    Task<BrowserOpResult> SwitchPageAsync(BrowserInvocationContext context, string pageId, CancellationToken cancellationToken = default);

    Task<BrowserOpResult> NavigateAsync(BrowserInvocationContext context, string url, CancellationToken cancellationToken = default);

    Task<BrowserOpResult> BackAsync(BrowserInvocationContext context, CancellationToken cancellationToken = default);

    Task<BrowserOpResult> SnapshotAsync(BrowserInvocationContext context, BrowserSnapshotRequest request, CancellationToken cancellationToken = default);

    Task<BrowserOpResult> ClickAsync(BrowserInvocationContext context, BrowserTargetRequest target, CancellationToken cancellationToken = default);

    Task<BrowserOpResult> FillAsync(BrowserInvocationContext context, BrowserFillRequest request, CancellationToken cancellationToken = default);

    Task<BrowserOpResult> SubmitAsync(BrowserInvocationContext context, BrowserTargetRequest target, CancellationToken cancellationToken = default);

    Task<BrowserOpResult> ExtractAsync(BrowserInvocationContext context, BrowserExtractRequest request, CancellationToken cancellationToken = default);

    Task<BrowserOpResult> ScrollAsync(BrowserInvocationContext context, BrowserScrollRequest request, CancellationToken cancellationToken = default);

    Task<BrowserOpResult> WaitAsync(BrowserInvocationContext context, BrowserWaitRequest request, CancellationToken cancellationToken = default);

    /// <summary>发起人工登录流程（独立等待，不占执行锁）。</summary>
    Task<BrowserOpResult> LoginAsync(BrowserInvocationContext context, string url, CancellationToken cancellationToken = default);

    /// <summary>消费待确认动作（仅宿主确认通道使用，不注册为模型工具）。</summary>
    Task<BrowserOpResult> ResolvePendingActionAsync(BrowserInvocationContext context, string actionId, bool approve, CancellationToken cancellationToken = default);
}

/// <summary>
/// 拖动能力（可选扩展接口）：2026-12-14 追加。按 03 §1 「冻结后扩展走可选能力接口」，
/// 不往 IBrowserAutomationCapability 加成员——旧插件包不实现它会 MissingMethodException。
/// 宿主用 `capability as IBrowserDragCapability` 判定，缺失时返回 OPERATION_UNSUPPORTED。
/// </summary>
public interface IBrowserDragCapability : IPluginCapability
{
    /// <summary>拖动（按住源点、分步移动、在目标点抬起）；坐标一律为页面视口 CSS px。</summary>
    Task<BrowserOpResult> DragAsync(BrowserInvocationContext context, BrowserDragRequest request, CancellationToken cancellationToken = default);
}
