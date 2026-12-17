using AgentBrook.Helper.Support;
using AgentBrook.Helper.Core;
using AgentBrook.Helper.Views;
using AgentBrook.Helper;
using AgentBrook.Agent;
using AgentBrook.Agent.Configuration;
using AgentBrook.Agent.Infrastructure;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.AI;

namespace AgentBrook.Helper.Windows;

public enum MentionItemKind
{
    Peer,   // 单个 Helper（@触发）
    All,    // @全部
    Group   // 群组（#触发）
}

/// <summary>提记弹层条目：InsertText 是写进输入框、供大模型识别路由的文本（@名称 / #群名）。</summary>
public sealed record MentionItem(string Display, string InsertText, string Icon, MentionItemKind Kind, bool Online, string StatusText, A2AAvatar? Avatar = null)
{
    public bool IsPeer => Kind == MentionItemKind.Peer;
    public IBrush StatusBrush => Kind switch
    {
        MentionItemKind.All => AllBrush,
        MentionItemKind.Group => GroupBrush,
        _ => Online ? OnlineBrush : OfflineBrush
    };
    private static readonly IBrush OnlineBrush = UiTheme.B(ThemeToken.Green);
    private static readonly IBrush OfflineBrush = UiTheme.B(ThemeToken.GrayStatus);
    private static readonly IBrush AllBrush = UiTheme.B(ThemeToken.Purple);
    private static readonly IBrush GroupBrush = UiTheme.B(ThemeToken.Cyan);
}

/// <summary>
/// 对话窗体（默认隐藏，点击气泡打开；点关闭=隐藏）：
/// 纯渲染层 —— 聊天流（含思考动态指示、Token 用量）、状态条与 HITL 卡片；
/// 回合执行与状态由 AssistantController 驱动。
/// </summary>
public partial class MainWindow : Window
{
    private readonly AssistantController _controller;
    private Border? _modelConfigurationCard;
    private StackPanel? _chatPanel;
    private ScrollViewer? _chatScroll;

    // ── 阶段导航（左侧游标圆点列 + 悬停摘要卡）──
    private StackPanel? _stageRail;
    private Border? _stageCard;
    private TextBlock? _stageCardTitle, _stageCardMeta, _stageCardText;
    private readonly Dictionary<int, Control> _stageAnchors = new();   // 阶段Id → 对话区锚点控件
    private readonly Dictionary<int, Avalonia.Controls.Shapes.Ellipse> _stageDots = new();   // 阶段Id → 圆点
    private int _activeStageId;      // 当前定位/阅读阶段
    private int _hoverStageId;       // 鼠标悬停阶段（优先于 _activeStageId 显示）
    private DispatcherTimer? _stageHideTimer;   // 悬停卡延时收起（圆点→卡片移动不闪）
    // ── 历史滚动加载：会话记录可视光标（从末尾计数已渲染条数）与加载状态 ──
    private int _visibleFromEnd;        // 已可见的记录条数（从末尾计；含底部直播渲染与顶部滚动加载）
    private int _lastKnownTotal;        // 上次对账时的记录总数
    private bool _historyExhausted;     // 记录已全部加载到顶
    private bool _loadingOlderHistory;  // 插入历史期间忽略 ScrollChanged，防重入
    private TextBlock? _statusText;
    private Border? _statusPill;
    private TextBox? _inputBox;
    private Button? _sendBtn;
    private TextBlock? _tokenText;
    private Button? _updateBtn;   // 顶栏「有新版本」按钮（仅检测到新版本时显示）

    // 输入框 @ 提记弹层：@ 后呼出已配对 Helper 列表（含 @全部），选中插入 LLM 可识别的 @名称
    private Popup? _mentionPopup;
    private ListBox? _mentionList;
    private int _mentionStart = -1;     // 活跃 @ 记号在文本中的起点；-1 = 弹层未激活
    private bool _suppressMentionUpdate; // 程序化改写输入框时暂停重算，避免闪烁

    private (long In, long Out, long Total)? _lastTurnUsage;
    private long _cumTokens;
    private DateTime _lastPasteAttempt = DateTime.MinValue;
    private ChatMessage? _lastUserMessage;

    // 统一交互容器类型图标
    private const string IconTerminal = "M4 5h16v14H4V5zm2 3v2l2 2-2 2v2l4-4-4-4zm7 7h4v2h-4v-2z";
    private const string IconShield = "M12 2l8 3v6c0 5-3.5 9.5-8 11-4.5-1.5-8-6-8-11V5l8-3z";
    private const string IconQuestion = "M12 2a10 10 0 1 0 0 20 10 10 0 0 0 0-20zm-1.2 15.2v-2.4h2.4v2.4h-2.4zm.3-10.9a3.9 3.9 0 0 1 4 3.9c0 1.7-1.1 2.4-2 3-.6.4-1 .7-1 1.5h-2.2c0-1.6.9-2.3 1.8-2.9.7-.5 1.2-.9 1.2-1.6a1.9 1.9 0 0 0-3.8 0H7.2a3.9 3.9 0 0 1 3.9-3.9z";
    private const string IconPlan = "M3 5h2v2H3V5zm4 0h14v2H7V5zM3 11h2v2H3v-2zm4 0h14v2H7v-2zM3 17h2v2H3v-2zm4 0h14v2H7v-2z";

    // 执行过程：同一回合的工具调用/结果收进统一交互容器（终端类型）
    private InteractionCard? _execCard;
    private StackPanel? _execContent;
    private string? _execLastLine;
    /// <summary>子代理独立卡片：聊天流外层，每个子代理一张（跨回合保留，清屏时失效）。</summary>
    private readonly Dictionary<string, WorkerCard> _workerCards = new(StringComparer.Ordinal);

    /// <summary>子代理卡：机器人身份图标 + 专属色标题 + 独立过程内容；状态与气泡轨道芯片联动。</summary>
    private sealed class WorkerCard
    {
        public required InteractionCard Card { get; init; }
        public required StackPanel Content { get; init; }
        public required WorkerAgentGlyph Glyph { get; init; }
        public required IBrush LineBrush { get; init; }
        /// <summary>当前头部业务状态/状态文案（相同则跳过 SetState，避免频繁工具事件反复重启流光动画）。</summary>
        public InteractionState CardState { get; set; } = InteractionState.Running;
        public string? StatusText { get; set; }
    }

    // 回合外诊断日志（启动期 MCP 连接失败等）：静态失败卡，不启动流光/计时器
    private InteractionCard? _startupLogCard;
    private StackPanel? _startupLogContent;

    public MainWindow()
    {
        InitializeComponent();
        _controller = App.Controller;
        StartUiStallWatchdog();

        _chatPanel = this.FindControl<StackPanel>("ChatPanel");
        _chatScroll = this.FindControl<ScrollViewer>("ChatScroll");
        _stageRail = this.FindControl<StackPanel>("StageRail");
        _stageCard = this.FindControl<Border>("StageHoverCard");
        _stageCardTitle = this.FindControl<TextBlock>("StageCardTitle");
        _stageCardMeta = this.FindControl<TextBlock>("StageCardMeta");
        _stageCardText = this.FindControl<TextBlock>("StageCardText");
        if (_stageCard is not null)
        {
            // 悬停卡保持：从圆点移上卡片时不收起
            _stageCard.PointerEntered += (_, _) => _stageHideTimer?.Stop();
            _stageCard.PointerExited += (_, _) => HideStageCard();
        }
        _chatScroll!.ScrollChanged += OnChatScrollChanged;   // 滚动到顶 → 增量加载更早的历史记录
        _statusText = this.FindControl<TextBlock>("StatusText");
        _statusPill = this.FindControl<Border>("StatusPill");
        _inputBox = this.FindControl<TextBox>("InputBox");
        InitInputVoice();   // 输入框按住说话（doc/Voice/03/06，复用气泡语音采集/转写管线）
        InitArtifactsPanel();   // 右侧「任务产物」面板（纯新增分区，见 MainWindow.Artifacts.cs）
        InitBrowserPanel();     // 浏览器镜像面板入口（纯新增，见 MainWindow.Browser.cs）
        _sendBtn = this.FindControl<Button>("SendBtn");
        _tokenText = this.FindControl<TextBlock>("TokenText");

        var newBtn = this.FindControl<Button>("NewBtn");
        var a2aBtn = this.FindControl<Button>("A2ABtn");
        if (a2aBtn is not null) a2aBtn.Click += (_, _) => App.ShowA2AWindow();
        var settingsBtn = this.FindControl<Button>("SettingsBtn");
        if (settingsBtn is not null) settingsBtn.Click += (_, _) => SettingsWindow.ShowSingle();
        // 顶栏「有新版本」按钮：与气泡「立即更新」同一条流程（打开设置窗口并自动开始更新）
        _updateBtn = this.FindControl<Button>("UpdateBtn");
        if (_updateBtn is not null)
        {
            _updateBtn.Click += (_, _) =>
            {
                if (_controller.Availability.Info is { } info)
                {
                    _controller.OpenSettingsForUpdate(info, autoStart: true);
                }
            };
        }
        _controller.Availability.Changed += () => Dispatcher.UIThread.Post(RefreshUpdateButton);
        RefreshUpdateButton();
        var plusBtn = this.FindControl<Button>("PlusBtn");
        var fullAccessBtn = this.FindControl<Button>("FullAccessBtn");
        var modelChip = this.FindControl<Button>("ModelChip");
        WireTtsChip();
        if (newBtn is not null)
        {
            newBtn.Click += async (_, _) =>
            {
                await _controller.NewSessionAsync();   // 旧会话归档保留，开启新会话（清屏由 __clear__ 事件处理）
                UpdateSessionTitle();
            };
        }
        var sessionBtn = this.FindControl<Button>("SessionBtn");
        if (sessionBtn is not null)
        {
            sessionBtn.Click += (_, _) => ShowSessionMenu(sessionBtn);
        }
        _controller.SessionsChanged += () => Dispatcher.UIThread.Post(UpdateSessionTitle);
        if (_sendBtn is not null)
        {
            // 双态按钮：空闲=发送，忙碌=停止当前任务
            _sendBtn.Click += async (_, _) =>
            {
                if (_controller.Busy)
                {
                    StopTurn();
                }
                else
                {
                    await SendInputAsync();
                }
            };
        }
        if (plusBtn is not null)
        {
            plusBtn.Click += async (_, _) => await PickFilesAsync();
        }
        if (fullAccessBtn is not null)
        {
            fullAccessBtn.Click += (_, _) =>
            {
                var panel = new StackPanel { Margin = new Thickness(4) };
                void AddItem(string label, bool checkedState, Action onPick)
                {
                    var b = new Button
                    {
                        Classes = { "menuItem" },
                        Content = checkedState ? "✓  " + label : "      " + label,
                        // 选中项高亮蓝色，未选中灰色，一眼可辨当前模式
                        Foreground = (checkedState ? UiTheme.B(ThemeToken.AccentText) : UiTheme.B(ThemeToken.TextOption)),
                    };
                    b.Click += (_, _) =>
                    {
                        onPick();
                        _fullPopup?.IsOpen = false;
                    };
                    panel.Children.Add(b);
                }
                AddItem(I18n.T("ui.ask.every.time.safer"), !_controller.FullAccess,
                    () => { _controller.FullAccess = false; UpdateFullAccessVisual(); });
                AddItem(I18n.T("ui.full.access.auto.approve.resets.on.restart"), _controller.FullAccess,
                    () => { _controller.FullAccess = true; UpdateFullAccessVisual(); });
                ShowDropdown(fullAccessBtn, panel, ref _fullPopup);
            };
        }
        if (modelChip is not null)
        {
            modelChip.Click += (_, _) =>
            {
                var panel = new StackPanel { Margin = new Thickness(4) };
                var providers = _controller.Providers;
                var currentModel = _controller.Ready ? _controller.Agent!.CurrentModel : "";
                var currentProvider = _controller.CurrentProvider;
                if (providers.Count == 0)
                {
                    panel.Children.Add(new TextBlock
                    {
                        Text = I18n.T("ui.starting"),
                        Foreground = UiTheme.B(ThemeToken.TextTertiary),
                        FontSize = 13.5,
                        Margin = new Thickness(12, 8),
                    });
                }
                else
                {
                    foreach (var provider in providers)
                    {
                        if (provider.Models.Count == 0)
                        {
                            continue;
                        }
                        // 组头：供应商名
                        panel.Children.Add(new TextBlock
                        {
                            Text = provider.Name,
                            FontSize = 11.5,
                            Foreground = UiTheme.B(ThemeToken.TextSecondary),
                            Margin = new Thickness(12, 8, 12, 2),
                        });
                        // 对话模型组（type<4）：点选切换主模型
                        foreach (var m in provider.Models.Where(m => provider.IsChatModel(m) && m != provider.ActiveAsrModel))
                        {
                            var isActive = m == currentModel && provider.Name == currentProvider;
                            var model = m;
                            var label = provider.DisplayNameOf(model);   // 只显示显示名，不括注接口名
                            var b = new Button
                            {
                                Classes = { "menuItem" },
                                Content = isActive ? "✓  " + label : "      " + label,
                                Foreground = (isActive ? UiTheme.B(ThemeToken.AccentText) : UiTheme.B(ThemeToken.TextOption)),
                            };
                            b.Click += (_, _) =>
                            {
                                if (provider.Name != currentProvider)
                                {
                                    _ = SafeSwitchProviderAsync(provider.Name);
                                }
                                else if (_controller.Agent is { } agent)
                                {
                                    agent.SetModel(model);
                                }
                                else
                                {
                                    AddErrorBubble(I18n.T("ui.agent.is.not.ready.yet.please.try.again.later"));
                                }
                                UpdateModelChip();
                                _modelPopup?.IsOpen = false;
                            };
                            panel.Children.Add(b);
                        }
                    }
                    panel.Children.Add(new Separator
                    {
                        Margin = new Thickness(8, 6),
                        Background = UiTheme.B(ThemeToken.LineMenu),
                    });
                    var manage = new Button { Classes = { "menuItem" }, Content = I18n.T("ui.manage.models") };
                    manage.Click += (_, _) =>
                    {
                        _modelPopup?.IsOpen = false;
                        SettingsWindow.ShowSingle();
                    };
                    panel.Children.Add(manage);
                }
                ShowDropdown(modelChip, panel, ref _modelPopup);
            };
        }

        // 多模态独立下拉：只列 type≥4 模型 + “无”，点选即生效 ActiveMediaModel
        var mediaChip = this.FindControl<Button>("MediaChip");
        if (mediaChip is not null)
        {
            mediaChip.Click += (_, _) =>
            {
                var panel = new StackPanel { Margin = new Thickness(4) };
                var providers = _controller.Providers;
                var currentProvider = _controller.CurrentProvider;
                var any = false;
                foreach (var provider in providers)
                {
                    var mmModels = provider.Models.Where(m => provider.TypeOf(m) is >= 4 and <= 7).ToList();   // B5：仅图像/视频；≥8 转写模型不入生成下拉
                    if (mmModels.Count == 0) continue;
                    any = true;
                    panel.Children.Add(new TextBlock
                    {
                        Text = provider.Name,
                        FontSize = 11.5,
                        Foreground = UiTheme.B(ThemeToken.TextSecondary),
                        Margin = new Thickness(12, 8, 12, 2),
                    });
                    // “无”项：不启用多模态子能力
                    var noneActive = provider.Name == currentProvider && string.IsNullOrEmpty(provider.ActiveMediaModel);
                    var noneBtn = new Button
                    {
                        Classes = { "menuItem" },
                        Content = (noneActive ? "✓  " : "      ") + I18n.T("ui.none"),
                        Foreground = (noneActive ? UiTheme.B(ThemeToken.AccentText) : UiTheme.B(ThemeToken.TextOption)),
                    };
                    noneBtn.Click += (_, _) =>
                    {
                        SelectMediaModel(provider, "");
                        _mediaPopup?.IsOpen = false;
                    };
                    panel.Children.Add(noneBtn);
                    foreach (var m in mmModels)
                    {
                        var isActive = provider.Name == currentProvider && provider.ActiveMediaModel == m;
                        var mm = m;
                        var label = provider.DisplayNameOf(mm);
                        var typeTag = provider.TypeOf(mm) is >= 6 ? I18n.T("ui.media.type.video") : I18n.T("ui.media.type.image");
                        var mb = new Button
                        {
                            Classes = { "menuItem" },
                            Content = (isActive ? "✓  " : "      ") + label + $"〔{typeTag}〕",
                            Foreground = (isActive ? UiTheme.B(ThemeToken.AmberText) : UiTheme.B(ThemeToken.TextOption)),
                        };
                        mb.Click += (_, _) =>
                        {
                            provider.ActiveMediaModel = mm;
                            _ = PersistProvidersAsync();
                            UpdateMediaChip();
                            _mediaPopup?.IsOpen = false;
                        };
                        panel.Children.Add(mb);
                    }
                }
                if (!any)
                {
                    panel.Children.Add(new TextBlock
                    {
                        Text = I18n.T("ui.no.multimodal.models.fetch.in.model.settings"),
                        Foreground = UiTheme.B(ThemeToken.TextTertiary),
                        FontSize = 13.5,
                        Margin = new Thickness(12, 8),
                    });
                }
                ShowDropdown(mediaChip, panel, ref _mediaPopup);
            };
        }

        // 拖入文件到附件
        DragDrop.SetAllowDrop(this, true);
        DragDrop.AddDragOverHandler(this, OnDragOver);
        DragDrop.AddDropHandler(this, OnDrop);

        // 事件订阅：控制器 → UI（缺失会导致状态/消息/审批全部失联）
        _controller.EventRaised -= OnControllerEvent;
        _controller.EventRaised += OnControllerEvent;
        _controller.StateChanged -= OnStateChanged;
        _controller.StateChanged += OnStateChanged;
        _controller.ModelsChanged -= OnModelsChanged;
        _controller.ModelsChanged += OnModelsChanged;
        _controller.StateChanged += (_, _) => Dispatcher.UIThread.Post(SyncHistoryCursor);   // 回合结束对账记录增量（滚动加载历史的游标）
        _controller.QueueChanged += n =>
        {
            _queuedHintCount = n;
            // 排队条按钮为逐条动态创建（见 UpdateQueueBar），无静态按钮需接线
            Dispatcher.UIThread.Post(UpdateQueueBar);
        };
        _controller.UserSaid += text =>
        {
            _lastRenderedAnswer = null;   // 新回合：允许渲染相同回答
            _streamViewer = null;         // 新回合：流式气泡重建（异常终止残留防御）
            var atts = _bubbleAttachments;
            _bubbleAttachments = new List<SentAttachment>();
            Dispatcher.UIThread.Post(() => AddUserBubble(text, atts));
        };
        // IM 后台回合落盘后同步：正被查看的 IM 会话重放 transcript（手机新消息 + IM 回复全部可见）。
        // 审批待决时跳过——清屏会抹掉待决审批卡（用户无法批准 → 回合挂到超时）；决议后由回合提交的重放统一补齐。
        _controller.SessionReloaded += () =>
        {
            if (_controller.HasPendingApproval) return;
            Dispatcher.UIThread.Post(() => ClearChatForSessionSwitch(_controller.CurrentSessionTitle));
        };
        _controller.ToolFeedback += text => Dispatcher.UIThread.Post(() =>
        {
            // todo_* 由计划卡展示，终端卡不重复刷完成行
            if (!text.StartsWith("todo_write") && !text.StartsWith("todo_list"))
            {
                AppendToolLine("✔ " + (text.Length > 160 ? text[..160] + "…" : text));
            }
        });

        // 启动过程（连接 MCP/恢复会话/就绪）改在顶栏状态胶囊展示，不进对话流
        _controller.ModelConfigurationChanged += () => Dispatcher.UIThread.Post(UpdateModelConfigurationCard);
        _controller.StartupStatus += line => Dispatcher.UIThread.Post(() => ShowStartupStatus(line));
        _controller.ReadyChanged += () => Dispatcher.UIThread.Post(OnReadyForHistory);   // 就绪后标题取真实值；并回放当前会话最近记录

        I18n.LanguageChanged += () => Dispatcher.UIThread.Post(() =>
        {
            ApplyStaticTexts();
            UpdateModelConfigurationCard();
            SetStatus(_lastState, _lastDetail, _lastWithModel);
        });

        // 全局粘贴拦截：隧道阶段抢在输入框之前处理 Ctrl/Cmd+V，
        // 剪贴板含图片/文件时转成附件；纯文本时仍放行给输入框默认粘贴。
        // 注册在 InputBox 上而不是 Window 上：更接近事件源，兼容 macOS/Windows 的事件路由差异。
        if (_inputBox is not null)
        {
            _inputBox.AddHandler(InputElement.KeyDownEvent, OnInputKeyDownTunnel,
                RoutingStrategies.Tunnel, handledEventsToo: true);

            // @ 提记：文本/光标变化时重算弹层（输入、删改、光标移出记号都会收起）
            _mentionPopup = this.FindControl<Popup>("MentionPopup");
            if (_mentionPopup is not null)
                _mentionPopup.Closed += (_, _) =>
                {
                    foreach (var avatar in _mentionAvatars.Values) avatar.Dispose();
                    _mentionAvatars.Clear();
                };
            _mentionList = this.FindControl<ListBox>("MentionList");
            if (_mentionList is not null)
            {
                _mentionList.AddHandler(TappedEvent, OnMentionListTapped, RoutingStrategies.Bubble);
            }
            _inputBox.PropertyChanged += (_, e) =>
            {
                if (!_suppressMentionUpdate &&
                    (e.Property == TextBox.TextProperty || e.Property == TextBox.CaretIndexProperty))
                {
                    UpdateMentionPopup();
                }
            };
        }

        // 会话窗不做位置记忆（只记气泡位置）：每次打开按黄金分割高度居中（见 ShowFromBubble）；清理旧版遗留的位置偏好
        UiPrefs.Delete("conv-win.json");

        Opened += (_, _) =>
        {
            if (!_everShown)
            {
                _everShown = true;
                CenterOnScreen();   // 首次显示后句柄已建立，兜底校正确保落在屏幕正中
            }
            ApplyStaticTexts();
            SetStatus(BrookRunState.Idle, null, withModel: true);
            UpdateModelChip();
            UpdateFullAccessVisual();
            ApplyIdentityUi();
            UpdateSessionTitle();
            if (_chatPanel!.Children.Count == 0)
            {
                var name = AssistantIdentity.Current;
                AddAssistantBubble(I18n.T("ui.value.n", name));
            }
        };
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    // ── UI 线程卡顿看门狗（诊断） ───────────────────────────────────────
    private DispatcherTimer? _uiStallTimer;
    private Stopwatch _uiStallWatch = new();
    private long _uiStallReporting;

    /// <summary>
    /// UI 线程卡顿看门狗：1s 心跳；相邻 tick 间隔 &gt;3s 即判定 UI 线程被同步阻塞，
    /// 把阻塞时长 + UI 线程托管堆栈打到 stderr（"卡死/卡顿"归因用，发布版可关）。
    /// </summary>
    private void StartUiStallWatchdog()
    {
        _uiStallWatch.Start();
        _uiStallTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _uiStallTimer.Tick += (_, _) =>
        {
            var elapsed = _uiStallWatch.ElapsedMilliseconds;
            _uiStallWatch.Restart();
            if (elapsed <= 3000)
            {
                return;
            }
            if (Interlocked.Exchange(ref _uiStallReporting, 1) == 1)
            {
                return;
            }
            Task.Run(() =>
            {
                try
                {
                    // .NET Core 拿不到其他线程的托管堆栈——时长 + 时间戳与 [turn]/[privacy] 日志对时归因；
                    // 需要堆栈时在 VS 里卡住时暂停调试器即可
                    Console.Error.WriteLine(
                        $"[ui-stall] {DateTime.Now:HH:mm:ss.fff} UI 线程阻塞 {elapsed / 1000.0:F1}s（上一次心跳距今）");
                }
                finally
                {
                    Interlocked.Exchange(ref _uiStallReporting, 0);
                }
            });
        };
        _uiStallTimer.Start();
    }

    /// <summary>按回合状态切换发送按钮形态：空闲=发送↑，忙碌=停止■。</summary>
    private void UpdateSendStopVisual(BrookRunState state)
    {
        var busy = state is BrookRunState.Thinking or BrookRunState.CallingTool
            or BrookRunState.AwaitingApproval or BrookRunState.AwaitingUserAnswer;
        var sendIcon = this.FindControl<PathIcon>("SendIcon");
        var stopIcon = this.FindControl<PathIcon>("StopIcon");
        if (sendIcon is not null) sendIcon.IsVisible = !busy;
        if (stopIcon is not null) stopIcon.IsVisible = busy;
        var sendBtn = this.FindControl<Button>("SendBtn");
        if (sendBtn is not null)
        {
            ToolTip.SetTip(sendBtn, busy ? I18n.T("ui.stop.the.current.task") : I18n.T("ui.send"));
        }
    }

    /// <summary>打断当前回合（停止模型流，已完成部分保留）。</summary>
    private void StopTurn()
    {
        _controller.CancelTurn();
    }

    private Popup? _sessionPopup;
    private Popup? _mediaPopup;

    /// <summary>会话切换下拉：最近会话（当前✓蓝高亮）＋ 开启新对话 ＋ 沉淀当前会话为技能。</summary>
    private void ShowSessionMenu(Button anchor)
    {
        var panel = new StackPanel { Margin = new Thickness(4), MinWidth = 260 };
        if (_controller.Busy)
        {
            panel.Children.Add(new TextBlock
            {
                Text = I18n.T("ui.busy.switch.sessions.after.the.current.task"),
                Foreground = UiTheme.B(ThemeToken.TextTertiary),
                FontSize = 13,
                Margin = new Thickness(12, 8),
            });
        }
        else
        {
            var listPanel = new StackPanel { Spacing = 0 };
            var sessions = _controller.Sessions;
            var currentId = _controller.Ready ? _controller.Agent!.CurrentSessionId : "";
            foreach (var m in sessions.Take(30))
            {
                var isCurrent = m.Id == currentId;
                var meta = m;
                var label = meta.Title.Length > 20 ? meta.Title[..20] + "…" : meta.Title;
                var when = meta.UpdatedAt switch
                {
                    var d when (DateTime.Now - d).TotalDays >= 1 => $"{(int)(DateTime.Now - d).TotalDays} 天前",
                    var d when (DateTime.Now - d).TotalHours >= 1 => $"{(int)(DateTime.Now - d).TotalHours} 小时前",
                    _ => "刚刚",
                };
                var b = new Button
                {
                    Classes = { "menuItem" },
                    Content = (isCurrent ? "✓  " : "      ") + label + "   ",
                    Foreground = (isCurrent ? UiTheme.B(ThemeToken.AccentText) : UiTheme.B(ThemeToken.TextOption)),
                };
                b.Click += async (_, _) =>
                {
                    _sessionPopup?.IsOpen = false;
                    var ok = await _controller.SwitchSessionAsync(meta.Id);
                    if (ok)
                    {
                        ClearChatForSessionSwitch(meta.Title);
                    }
                };
                // 行内布局：标题 / 时间 / 删除图标
                var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
                grid.Children.Add(b);
                var timeText = new TextBlock
                {
                    Text = when,
                    FontSize = 11,
                    Foreground = UiTheme.B(ThemeToken.TextFaint),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 8, 0),
                };
                Grid.SetColumn(timeText, 1);
                grid.Children.Add(timeText);

                // 删除：首次点击进入确认态（图标变红），再次点击执行；重开菜单自动复位
                var delBtn = new Button
                {
                    Background = Brushes.Transparent,
                    Padding = new Thickness(4, 2),
                    MinWidth = 30,
                    MinHeight = 30,
                    CornerRadius = new CornerRadius(6),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 8, 0),   // 让开滚动条，热区更大
                    Tag = "idle",
                    Content = new PathIcon
                    {
                        Data = (StreamGeometry)Application.Current!.Resources["Icon.Close"]!,
                        Width = 14, Height = 14,
                        Foreground = UiTheme.B(ThemeToken.TextFaint),
                    },
                };
                ToolTip.SetTip(delBtn, I18n.T("ui.message.4"));
                Grid.SetColumn(delBtn, 2);
                grid.Children.Add(delBtn);
                delBtn.Click += async (_, _) =>
                {
                    if ((string)delBtn.Tag! != "armed")
                    {
                        delBtn.Tag = "armed";
                        ((PathIcon)delBtn.Content!).Foreground = UiTheme.B(ThemeToken.Red);
                        ToolTip.SetTip(delBtn, I18n.T("ui.message.7"));
                        return;
                    }
                    _sessionPopup?.IsOpen = false;
                    var wasCurrent = meta.Id == _controller.Agent?.CurrentSessionId;
                    await _controller.DeleteSessionAsync(meta.Id);
                    if (wasCurrent)
                    {
                        ClearChatForSessionSwitch(_controller.CurrentSessionTitle);   // 删的是当前会话：回放新当前会话
                    }
                };
                listPanel.Children.Add(new Border { Child = grid });
            }
            if (sessions.Count == 0)
            {
                listPanel.Children.Add(new TextBlock
                {
                    Text = I18n.T("ui.no.archived.sessions.yet"),
                    Foreground = UiTheme.B(ThemeToken.TextTertiary),
                    FontSize = 13,
                    Margin = new Thickness(12, 8),
                });
            }
            // 会话可能很多：限制高度，超出滚动
            panel.Children.Add(new ScrollViewer
            {
                MaxHeight = 300,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = listPanel,
            });
            panel.Children.Add(new Separator { Margin = new Thickness(8, 6), Background = UiTheme.B(ThemeToken.LineMenu) });

            var newItem = new Button
            {
                Classes = { "menuItem" },
                Content = "＋  " + I18n.T("ui.new.chat"),
                Foreground = UiTheme.B(ThemeToken.TextOption),
            };
            newItem.Click += async (_, _) =>
            {
                _sessionPopup?.IsOpen = false;
                await _controller.NewSessionAsync();   // __clear__ 事件负责清屏
                UpdateSessionTitle();
            };
            panel.Children.Add(newItem);

            var distillItem = new Button
            {
                Classes = { "menuItem" },
                Padding = new Thickness(10, 6),
                Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 },
                Foreground = UiTheme.B(ThemeToken.TextOption),
            };
            ((StackPanel)distillItem.Content!).Children.Add(new PathIcon
            {
                Data = (StreamGeometry)Application.Current!.Resources["Icon.Save"]!,
                Width = 14, Height = 14,
                Foreground = UiTheme.B(ThemeToken.TextOption),
            });
            ((StackPanel)distillItem.Content!).Children.Add(new TextBlock
            {
                Text = I18n.T("ui.distill.this.session.into.a.skill"),
                VerticalAlignment = VerticalAlignment.Center,
            });
            distillItem.Click += (_, _) =>
            {
                _sessionPopup?.IsOpen = false;
                var (name, error) = _controller.DistillSessionToSkill();
                AddAssistantBubble(error is null
                    ? I18n.T("ui.session.distilled.into.skill.value.in.any.other.session.just.ask.me.to.load.skill.it", name)
                    : I18n.T("ui.distill.failed.value", error));
            };
            panel.Children.Add(distillItem);
        }
        ShowDropdown(anchor, panel, ref _sessionPopup);
    }

    private void UpdateModelConfigurationCard()
    {
        if (_chatPanel is null) return;
        if (_modelConfigurationCard is not null)
            _chatPanel.Children.Remove(_modelConfigurationCard);
        _modelConfigurationCard = null;
        if (!_controller.ModelConfigurationRequired) return;
        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(new TextBlock
        {
            Text = I18n.T("ui.model.configuration.required"),
            TextWrapping = TextWrapping.Wrap,
            Foreground = UiTheme.B(ThemeToken.TextNearMain),
        });
        var button = new Button { Content = I18n.T("ui.model.configuration.open.wizard") };
        button.Click += (_, _) => OnboardingWindow.ShowSingle();
        content.Children.Add(button);
        _modelConfigurationCard = new Border
        {
            Child = content,
            Padding = new Thickness(16),
            Margin = new Thickness(0, 12),
            CornerRadius = new CornerRadius(10),
            Background = UiTheme.B(ThemeToken.BgInputCard),
        };
        _chatPanel.Children.Insert(0, _modelConfigurationCard);
    }

    private bool _startupReplayed;

    /// <summary>就绪后回放当前会话最近记录：启动时聊天区为空没有滚动空间，滚动加载需要初始内容；
    /// 只在首次就绪执行一次（后续就绪/重连由会话切换流程负责重建）。</summary>
    private void OnReadyForHistory()
    {
        UpdateSessionTitle();
        if (_startupReplayed || !_controller.Ready)
        {
            return;
        }
        _startupReplayed = true;
        var transcript = _controller.GetTranscript();
        RebuildStageRail();   // 启动自动加载：阶段轨随回放重建（锚点经 StartHint 匹配补登）
        if (transcript.Count == 0)
        {
            return;   // 全新会话：保持问候引导
        }
        foreach (var (role, text, artifacts) in transcript)
        {
            _chatPanel!.Children.Add(BuildTranscriptItem(role, text, artifacts));
        }
        _lastKnownTotal = _controller.TranscriptCount;
        _visibleFromEnd = transcript.Count;
        ScrollToEnd();
    }

    /// <summary>切换/新建会话后清空聊天区并回放历史（历史在会话存档中，不丢）。</summary>
    private void ClearChatForSessionSwitch(string title)
    {
        _chatPanel!.Children.Clear();
        _stageAnchors.Clear();
        _lastRenderedAnswer = null;
        _streamViewer = null;
        // 面板已清空：执行卡/启动日志卡的引用一并失效（计时器必须停，避免后台空转）
        _execTimer?.Stop();
        _execTimer = null;
        _execCard = null;
        _execContent = null;
        _execLastLine = null;
        ResetWorkerCards();   // 子代理外层卡片随面板清空（图标动画节拍一并停止）
        _startupLogCard = null;
        _startupLogContent = null;
        UpdateSessionTitle();

        // 回放历史消息（最近 40 条，assistant 走 Markdown 渲染）；光标对账供后续滚动加载
        var transcript = _controller.GetTranscript();
        foreach (var (role, text, artifacts) in transcript)
        {
            _chatPanel!.Children.Add(BuildTranscriptItem(role, text, artifacts));
        }
        _lastKnownTotal = _controller.TranscriptCount;
        _visibleFromEnd = transcript.Count;
        _historyExhausted = false;
        RebuildStageRail();   // 阶段清单随会话切换重建（锚点由 BuildTranscriptItem 的 StartHint 匹配补登）
        ScrollToEnd();
    }

    /// <summary>刷新顶栏会话标题。</summary>
    private void UpdateSessionTitle()
    {
        var t = this.FindControl<TextBlock>("SessionTitleText");
        if (t is null) return;
        var title = _controller.CurrentSessionTitle;
        t.Text = title;   // 助手名已移至窗口标题，此处只显示会话标题
    }

    /// <summary>
    /// 顶栏「有新版本」按钮：检测到新版本时显示，悬停提示版本号与更新说明，点击打开设置并自动更新；
    /// 无新版本（或用户关闭了每日自动检查）时隐藏。
    /// </summary>
    private void RefreshUpdateButton()
    {
        if (_updateBtn is null) return;
        var info = _controller.Availability.Info;
        _updateBtn.IsVisible = info is not null;
        if (info is null) return;
        ToolTip.SetTip(_updateBtn, UpdateNotice.Tooltip(info));
    }

    /// <summary>排队列表：一条消息一个块；块随输入卡拉伸（Grid *列自动省略），逐条可"立即执行"或删除。</summary>
    private void UpdateQueueBar()
    {
        var list = this.FindControl<StackPanel>("QueueList");
        if (list is null) return;

        var items = _controller.QueuedInputs;
        list.IsVisible = items.Count > 0;
        list.Children.Clear();
        for (var i = 0; i < items.Count; i++)
        {
            var idx = i;
            var preview = (items[i].Text ?? "").Trim().Replace("\n", " ").Replace("\r", "");
            var chip = new Border { Classes = { "attachChip" } };
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 8 };
            var t = new TextBlock
            {
                Text = preview,
                FontSize = 12,
                Foreground = UiTheme.B(ThemeToken.AmberText),
                VerticalAlignment = VerticalAlignment.Center,
                MaxLines = 1,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            ToolTip.SetTip(t, items[i].Text);
            var runBtn = new Button
            {
                Background = Brushes.Transparent, Padding = new Thickness(2),
                VerticalAlignment = VerticalAlignment.Center,
                Content = new PathIcon
                {
                    Data = (StreamGeometry)Application.Current!.Resources["Icon.RunNow"]!,
                    Width = 13, Height = 13,
                    Foreground = UiTheme.B(ThemeToken.AmberText),
                },
            };
            ToolTip.SetTip(runBtn, I18n.T("ui.queue.run.now"));
            runBtn.Click += (_, _) => _controller.RunQueuedAt(idx);
            var delBtn = new Button
            {
                Background = Brushes.Transparent, Padding = new Thickness(2),
                VerticalAlignment = VerticalAlignment.Center,
                Content = new PathIcon
                {
                    Data = (StreamGeometry)Application.Current!.Resources["Icon.Close"]!,
                    Width = 12, Height = 12,
                    Foreground = UiTheme.B(ThemeToken.AmberText),
                },
            };
            ToolTip.SetTip(delBtn, I18n.T("ui.queue.remove"));
            delBtn.Click += (_, _) => _controller.RemoveQueuedAt(idx);
            grid.Children.Add(t);
            Grid.SetColumn(runBtn, 1); grid.Children.Add(runBtn);
            Grid.SetColumn(delBtn, 2); grid.Children.Add(delBtn);
            chip.Child = grid;
            list.Children.Add(chip);
        }
    }
    private int _queuedHintCount;

    /// <summary>把个性化设置（名字）应用到窗口标题与顶栏。</summary>
    public void ApplyStaticTexts()
    {
        var input = this.FindControl<TextBox>("InputBox");
        if (input is not null)
        {
            var watermarkKey = OperatingSystem.IsMacOS()
                ? "输入消息，Cmd+Enter 发送"
                : "输入消息，Ctrl+Enter 发送";
            input.Watermark = I18n.T(watermarkKey);
        }
        var fullText = this.FindControl<TextBlock>("FullAccessText");
        if (fullText is not null)
        {
            fullText.Text = _controller.FullAccess ? I18n.T("ui.full.access") : I18n.T("ui.ask.every.time");
        }
        var send = this.FindControl<Button>("SendBtn");
        if (send is not null)
        {
            ToolTip.SetTip(send, I18n.T("ui.send"));
        }
        var plus = this.FindControl<Button>("PlusBtn");
        if (plus is not null)
        {
            ToolTip.SetTip(plus, I18n.T("ui.add.attachment.or.paste.image"));
        }
        var modelChip = this.FindControl<Button>("ModelChip");
        if (modelChip is not null)
        {
            ToolTip.SetTip(modelChip, I18n.T("ui.switch.model"));
        }
        var fullAccessBtn = this.FindControl<Button>("FullAccessBtn");
        if (fullAccessBtn is not null)
        {
            ToolTip.SetTip(fullAccessBtn, _controller.FullAccess
                ? I18n.T("ui.full.access.auto.approve.resets.on.restart.2")
                : I18n.T("ui.ask.every.time.confirm.before.running"));
        }
        var newBtn = this.FindControl<Button>("NewBtn");
        if (newBtn is not null)
        {
            ToolTip.SetTip(newBtn, I18n.T("ui.new.chat"));
        }
    }

    /// <summary>把个性化设置（名字）应用到窗口标题与顶栏。</summary>
    public void ApplyIdentityUi()
    {
        UpdateWindowTitle(_statusText?.Text ?? "");
        var t = this.FindControl<TextBlock>("AgentNameText");
        if (t is not null)
        {
            t.Text = AssistantIdentity.Current;
        }
    }

    /// <summary>窗口标题 = 「助手名 助手 · 当前状态」。</summary>
    private void UpdateWindowTitle(string statusText)
    {
        Title = $"{I18n.T("ui.value.assistant", AssistantIdentity.Current)} · {statusText}";
    }

    private async Task SafeSwitchProviderAsync(string providerName)
    {
        try
        {
            await _controller.SetProviderAsync(providerName);
            UpdateModelChip();
        }
        catch (Exception ex)
        {
            AddErrorBubble(I18n.T("ui.provider.switch.failed.value", ex.Message));
        }
    }

    /// <summary>测试入口：模拟粘贴（读取当前剪贴板为附件）。</summary>
    public async Task DebugPasteAsync() => await TryAttachFromClipboardAsync();

    private bool _everShown;    // 窗口实例全程复用（关闭=隐藏），只在首次显示时居中定位一次

    /// <summary>供气泡打开对话窗。</summary>
    public void ShowFromBubble()
    {
        if (!_everShown)
        {
            ApplyGoldenHeightAndCenter();   // 首次打开按黄金分割高度居中；此后保留用户拖动的位置
        }
        Show();
        Activate();
        _inputBox?.Focus();
    }

    /// <summary>创建默认布局：窗高 = 工作区高度 / φ（黄金分割 ≈0.618），上下各留约 19% 边距，水平垂直居中。</summary>
    private void ApplyGoldenHeightAndCenter()
    {
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (screen is null)
        {
            return;
        }
        const double phi = 1.618033988749895;
        var workDip = screen.WorkingArea.Height / screen.Scaling;
        EnsureToolbarWidth();                  // 工具行内容宽度先纳入：需要时加宽并抬高 MinWidth
        Width = Math.Max(Width, MinWidth);
        Height = Math.Clamp(workDip / phi, MinHeight, workDip);
        CenterOnScreen();                      // 居中按加宽后的尺寸计算
    }

    /// <summary>在所在/主屏工作区内水平垂直居中（WorkingArea 为物理像素，需按缩放换算 DIP 尺寸）。</summary>
    private void CenterOnScreen()
    {
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (screen is null)
        {
            return;
        }
        var scale = screen.Scaling;
        var width = ClientSize.Width > 0 ? ClientSize.Width * scale : Width * scale;
        var height = ClientSize.Height > 0 ? ClientSize.Height * scale : Height * scale;
        var x = screen.WorkingArea.X + (screen.WorkingArea.Width - width) / 2;
        var y = screen.WorkingArea.Y + (screen.WorkingArea.Height - height) / 2;
        Position = new PixelPoint((int)x, (int)y);
    }

    // ───────────────────────── 控制器事件 → 渲染 ─────────────────────────

    private void OnControllerEvent(BrookEvent e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                RenderControllerEvent(e);
            }
            catch (Exception ex)
            {
                AddErrorBubble(I18n.T("ui.ui.render.error.intercepted.value", ex.Message));
            }
        });
    }

    private void RenderControllerEvent(BrookEvent e)
    {
        switch (e)
        {
            case BrookEvent.ToolStarted tool:
                StopThinkLine();
                if (tool.Name == "__clear__")
                {
                    _chatPanel!.Children.Clear();
                    _stageAnchors.Clear();
                    RebuildStageRail();   // 新会话：阶段轨清空
                    _streamViewer = null;
                    _lastRenderedAnswer = null;
                    _execCard = null;
                    _execContent = null;
                    _execLastLine = null;
                    ResetWorkerCards();   // 子代理外层卡片随会话清空
                    _startupLogCard = null;
                    _startupLogContent = null;
                    _lastKnownTotal = 0;   // 新会话：历史光标归零
                    _visibleFromEnd = 0;
                    _historyExhausted = false;
                    AddUserBubble(I18n.T("ui.new.conversation.started"));
                    return;
                }
                if (tool.Name.StartsWith("log:", StringComparison.Ordinal))
                {
                    AppendLogLine(tool.Name["log:".Length..]);
                    return;
                }
                if (tool.Name is "ask_user" or "todo_write" or "todo_list")
                {
                    // ask_user 走提问卡；todo_* 由计划卡展示，避免终端卡重复刷屏
                }
                else
                {
                    AppendToolLine($"工具 · {tool.Name} …");
                }
                break;
            case BrookEvent.WorkerToolStarted wts:
                AppendWorkerToolLine(wts.Worker, $"工具 · {wts.Tool} …", WorkerAgentGlyph.GlyphState.Working);
                break;
            case BrookEvent.WorkerToolCompleted wtc:
                AppendWorkerToolLine(wtc.Worker,
                    $"✔ {wtc.Tool}：{(string.IsNullOrEmpty(wtc.ResultPreview) ? "完成" : wtc.ResultPreview)}",
                    WorkerAgentGlyph.GlyphState.Thinking);
                break;
            case BrookEvent.WorkerStateChanged wsc:
                UpdateWorkerState(wsc.Worker, wsc.State, wsc.Detail);
                break;
            case BrookEvent.PlanChanged plan:
                UpsertPlanCard(plan.PlanText);   // todo_write 完成 → 计划卡原地刷新
                break;
            case BrookEvent.StageStarted st:
                AnchorLatestUserBubble(st.Id);   // 新阶段：把刚发出的用户气泡登记为定位锚点
                RebuildStageRail();
                break;
            case BrookEvent.TextDelta:
                UpdateStreamText();   // 流式：把控制器全量答案覆盖到当前气泡（幂等）
                break;
            case BrookEvent.Usage u:
                _lastTurnUsage = (u.TurnInput, u.TurnOutput, u.TurnTotal);
                _cumTokens = u.CumTotal;
                UpdateTokenHeader();
                break;
            case BrookEvent.Failed fail:
                StopThinkLine();
                StopStreamTimer();
                RemoveStreamBubble();   // 流中断时流泡内可能残留未还原的脱敏标记，必须先撤下
                AddErrorBubble(fail.Message, allowRetry: true);   // 回合失败（含流中断）：错误气泡带"重试"
                break;
            case BrookEvent.MaskingBadge badge:
                RenderMaskingBadge(badge);
                break;
            case BrookEvent.ArtifactsReady ar:
                _pendingTurnArtifacts = ar.Artifacts;   // 暂存：TurnCompleted 时随最终回答渲染
                break;
            case BrookEvent.TurnCompleted:
                StopThinkLine();
                StopStreamTimer();
                CollapseExecGroup();   // 完成后收起执行过程，保持主内容清爽
                RemoveStreamBubble();  // 流式纯文本让位给 Markdown 渲染
                ShowFinalAnswer();
                AppendArtifactsCard();   // 产物卡：正文之后、token 统计行之上
                AppendUsageLine();
                AppendTurnElapsed();   // 本轮总耗时（秒/分钟/小时/天 自适应）
                RebuildStageRail();   // 阶段摘要/关闭状态可能已更新
                break;
        }
    }

    private void OnModelsChanged() => UpdateModelChip();

    private void OnStateChanged(BrookRunState state, string? detail)
    {
        Dispatcher.UIThread.Post(() =>
        {
            SetStatus(state, detail);

            if (state == BrookRunState.Thinking)
            {
                StartThinkLine();   // 「思考 · 持续了 N 秒」实时行
            }
            else if (state != BrookRunState.CallingTool)
            {
                StopThinkLine();
            }

            var busy = state is BrookRunState.Thinking or BrookRunState.CallingTool
                or BrookRunState.AwaitingApproval or BrookRunState.AwaitingUserAnswer;
            if (busy)
            {
                _turnStart ??= DateTime.Now;   // 本轮计时起点：首次进入忙碌
            }
            _inputBox!.IsEnabled = true;   // 忙碌时仍可输入补充信息（自动排队）
        });
    }

    private DateTime _lastSendRequest = DateTime.MinValue;
    private BrookRunState _lastState = BrookRunState.Idle;
    private string? _lastDetail;
    private bool _lastWithModel;

    /// <summary>从外部（如设置窗）向对话输入并发送一条消息。</summary>
    public async Task SendMessageAsync(string text)
    {
        if (_inputBox is null) return;
        _inputBox.Text = text;
        await SendInputAsync();
    }

    /// <summary>语音识别结果追加到输入框草稿（doc/Voice/06 决策2）：只填不发送，空格衔接已有内容，光标移到末尾。</summary>
    public void AppendInputDraft(string text)
    {
        if (_inputBox is null || string.IsNullOrWhiteSpace(text)) return;
        _inputBox.Text = Helper.Core.Voice.VoiceInput.MergeDraft(_inputBox.Text, text);
        _inputBox.CaretIndex = _inputBox.Text?.Length ?? 0;
    }

    private async Task SendInputAsync()
    {
        var text = _inputBox?.Text?.Trim() ?? "";
        if (text.Length == 0 && _attachments.Count == 0)
        {
            return;
        }
        if (!_controller.Ready)
        {
            return;
        }

        // 附件：复制进工作区，图片同时作为 DataContent 直接送进模型视觉输入
        var attachments = _attachments.Count > 0 ? SaveAttachmentsToWorkspace() : new List<SentAttachment>();
        var message = BuildUserMessage(text, attachments);

        // 忙碌中：输入自动排队（补充信息），回合结束后逐条发送
        if (_controller.Busy)
        {
            _inputBox!.Text = "";
            _controller.EnqueueInput(message);
            UpdateQueueBar();
            return;
        }
        var now = DateTime.Now;
        if ((now - _lastSendRequest).TotalMilliseconds < 300)
        {
            return;   // 双触发过滤：输入法/按键重复
        }
        _lastSendRequest = now;
        _inputBox!.Text = "";

        if (attachments.Count > 0)
        {
            _bubbleAttachments = attachments;
        }
        _lastUserMessage = message;
        await _controller.SendAsync(message);
    }

    /// <summary>构造用户消息：文本 + 非图片文件说明 + 图片 DataContent（多模态输入）。</summary>
    private ChatMessage BuildUserMessage(string text, List<SentAttachment> attachments)
    {
        var imageAttachments = attachments.Where(a => a.IsImage).ToList();
        var fileAttachments = attachments.Where(a => !a.IsImage).ToList();

        var sb = new StringBuilder(text);
        if (fileAttachments.Count > 0)
        {
            sb.Append("\n\n【用户附加了以下文件，已保存到工作区】\n");
            foreach (var a in fileAttachments)
            {
                sb.AppendLine($"- {a.RelPath}");
            }
        }
        if (imageAttachments.Count > 0)
        {
            sb.Append($"\n\n【用户附加了 {imageAttachments.Count} 张图片，已作为视觉输入一并提供】");
        }

        var contents = new List<AIContent> { new TextContent(sb.ToString()) };
        foreach (var img in imageAttachments)
        {
            try
            {
                var bytes = File.ReadAllBytes(img.AbsPath);
                var mime = GetMimeType(img.AbsPath);
                contents.Add(new DataContent(bytes, mime));
                Console.Error.WriteLine($"[send] 附加图片 {img.RelPath} ({bytes.Length}B, {mime})");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[send] ✖ 读取图片失败 {img.AbsPath}: {ex.Message}");
            }
        }

        return new ChatMessage(ChatRole.User, contents);
    }

    private static string GetMimeType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".bmp" => "image/bmp",
        _ => "application/octet-stream",
    };

    // ───────────────────────── HITL 卡片（由控制器在 UI 线程调用）─────────────────────────
    /// <summary>审批提要的公开入口：气泡快捷卡复用同一套「人话翻译」规则。</summary>
    public string SummarizeApprovalPublic(string tool, string? argsJson) => SummarizeApproval(tool, argsJson);

    /// <summary>把工具调用翻译成用户看得懂的一句话提要（本地规则，无需模型参与）。</summary>
    /// <summary>spawn_worker 审批提要：带能力授予时展示所授能力（用户批准的关注点）。</summary>
    private static string SpawnWorkerSummary(string? name, string? argsJson)
    {
        var baseText = string.IsNullOrEmpty(name) ? I18n.T("ui.spawn.a.worker.agent") : I18n.T("ui.spawn.worker.value", Cut(name));
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(argsJson ?? "{}");
            if (doc.RootElement.TryGetProperty("capabilities", out var capsEl)
                && capsEl.ValueKind == System.Text.Json.JsonValueKind.String
                && capsEl.GetString() is { Length: > 0 } capsDesc)
            {
                baseText += I18n.T("ui.value", capsDesc);
            }
        }
        catch { }
        return baseText;
    }

    private static string SummarizeApproval(string tool, string? argsJson)
    {
        var primary = FirstStringArg(argsJson);
        return tool switch
        {
            "run_command" => DescribeCommand(primary),
            "read_file" => string.IsNullOrEmpty(primary) ? I18n.T("ui.view.a.workspace.file") : I18n.T("ui.view.contents.of.value", Cut(primary)),
            "append_file" => string.IsNullOrEmpty(primary) ? I18n.T("ui.append.to.a.workspace.file") : I18n.T("ui.append.to.value", Cut(primary)),
            "write_file" => string.IsNullOrEmpty(primary) ? I18n.T("ui.write.a.workspace.file") : I18n.T("ui.write.file.value", Cut(primary)),
            "list_dir" => string.IsNullOrEmpty(primary) || primary == "." ? I18n.T("ui.list.the.workspace.directory") : I18n.T("ui.list.directory.value.2", Cut(primary)),
            "memory_read" => I18n.T("ui.read.value.s.long.term.memory", AssistantIdentity.Current),
            "memory_write" or "memory_append" => I18n.T("ui.update.value.s.long.term.memory", AssistantIdentity.Current),
            "create_skill" => string.IsNullOrEmpty(primary) ? I18n.T("ui.create.a.new.skill") : I18n.T("ui.create.skill.value", Cut(primary)),
            "install_skill" or "skill_market" => string.IsNullOrEmpty(primary) ? I18n.T("ui.install.a.skill.from.the.market") : I18n.T("ui.install.skill.value", Cut(primary)),
            "load_skill" or "list_skills" => I18n.T("ui.load.list.available.skills"),
            "mcp_add_server" => string.IsNullOrEmpty(primary) ? I18n.T("ui.add.an.mcp.plugin") : I18n.T("ui.add.mcp.plugin.value", Cut(primary)),
            "mcp_list_servers" => I18n.T("ui.list.installed.mcp.plugins"),
            "spawn_worker" => SpawnWorkerSummary(primary, argsJson),
            "assign_task" => I18n.T("ui.assign.a.task.to.a.worker"),
            "send_message" or "send_to_worker" => I18n.T("ui.message.a.worker"),
            "broadcast_to_workers" => I18n.T("ui.broadcast.to.all.workers"),
            "check_messages" or "read_shared" or "start_project" or "list_workers" => I18n.T("ui.check.team.status"),
            "open_url" => string.IsNullOrEmpty(primary) ? I18n.T("ui.open.a.web.page") : I18n.T("ui.open.web.page.value", Cut(primary, 60)),
            "ask_user" => I18n.T("ui.ask.you.a.question"),
            _ => string.IsNullOrEmpty(primary) ? I18n.T("ui.invoke.value", tool) : I18n.T("ui.invoke.value.value", tool, Cut(primary, 40)),
        };
    }

    /// <summary>把 shell 命令翻译成人话；识别不了就显示命令本身（截断）。</summary>
    private static string DescribeCommand(string cmd)
    {
        var c = (cmd ?? "").Trim();
        if (c.Length == 0)
        {
            return I18n.T("ui.run.a.terminal.command");
        }
        // 多段命令（&& / ;）：只翻译第一段，并提示后面还有步骤
        var segments = System.Text.RegularExpressions.Regex.Split(c, @"\s*(?:&&|\|\||;)\s*");
        var seg = segments.FirstOrDefault(x => x.Trim().Length > 0)?.Trim() ?? c;
        var more = seg != c;
        var parts = seg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var verb = parts.FirstOrDefault()?.ToLowerInvariant() ?? "";
        var arg = parts.Skip(1).FirstOrDefault(a => !a.StartsWith('-')) ?? "";
        string? body = verb switch
        {
            "open" => I18n.T("ui.open.value", Cut(arg)),
            "ls" => I18n.T("ui.list.directory.value", Cut(arg)),
            "cat" or "head" or "tail" or "less" or "more" => I18n.T("ui.view.file.value", Cut(arg)),
            "mkdir" => I18n.T("ui.create.folder.value", Cut(arg)),
            "touch" => I18n.T("ui.create.file.value", Cut(arg)),
            "rm" => I18n.T("ui.delete.value", Cut(arg)),
            "mv" => I18n.T("ui.move.rename.value", Cut(arg)),
            "cp" => I18n.T("ui.copy.value", Cut(arg)),
            "date" => I18n.T("ui.check.the.current.time"),
            "pwd" => I18n.T("ui.show.current.directory"),
            "echo" => I18n.T("ui.print.a.piece.of.text"),
            "curl" or "wget" => I18n.T("ui.fetch.from.the.web.value", Cut(arg, 50)),
            "git" => I18n.T("ui.run.git.value", parts.Skip(1).FirstOrDefault() ?? I18n.T("ui.action")),
            "python" or "python3" or "node" => I18n.T("ui.run.script.value", Cut(arg)),
            "dotnet" => $"运行 dotnet {parts.Skip(1).FirstOrDefault() ?? ""}",
            "grep" or "rg" => I18n.T("ui.search.for.value", Cut(arg)),
            "cd" => I18n.T("ui.change.directory.to.value", Cut(arg)),
            "chmod" => I18n.T("ui.change.permissions.of.value", Cut(arg)),
            _ => null,
        };
        if (body is null)
        {
            return I18n.T("ui.in.terminal.value", Cut(c, 70));
        }
        return more
            ? I18n.T("ui.in.terminal.starting.with.value.more.steps.follow", body)
            : I18n.T("ui.in.terminal.value", body);
    }

    /// <summary>从参数 JSON 里取第一个字符串值（通常是主参数：路径/命令/问题等）。</summary>
    private static string FirstStringArg(string? argsJson)
    {
        if (string.IsNullOrEmpty(argsJson))
        {
            return "";
        }
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(argsJson);
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    var v = prop.Value.GetString();
                    if (!string.IsNullOrEmpty(v))
                    {
                        return v;
                    }
                }
            }
            return "";
        }
        catch
        {
            return argsJson;
        }
    }

    /// <summary>原始指令展示：解析成「参数名 = 值」逐行（自动解码 \uXXXX 转义），失败则原样显示。</summary>
    private static string FormatArgsForApproval(string argsJson)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(argsJson);
            var sb = new System.Text.StringBuilder();
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                sb.AppendLine($"{prop.Name} = {prop.Value.ToString()}");
            }
            return sb.ToString().TrimEnd();
        }
        catch
        {
            return argsJson;
        }
    }

    private static string Cut(string? s, int max = 50)
    {
        var t = (s ?? "").Trim();
        return t.Length <= max ? t : t[..max] + "…";
    }

    // 选项编号统一由界面渲染；模型若自带前缀（1.、A、（2）、B 空格、① 等）在此剥离
    private static readonly System.Text.RegularExpressions.Regex ChoiceNumberingPrefix =
        new(@"^(?:[(（][0-9０-９]{1,2}[)）]|[(（][A-Za-z][)）]|[0-9０-９]{1,2}[.．、:：)）]|[A-Za-z][.．、:：)）]|[A-Za-z](?=\s[\p{IsCJKUnifiedIdeographs}0-9０-９])|[①②③④⑤⑥⑦⑧⑨⑩])\s*",
            System.Text.RegularExpressions.RegexOptions.Compiled);

    private static string StripChoiceNumbering(string choice) => ChoiceNumberingPrefix.Replace(choice, "");

    /// <summary>决议完成：交互卡状态落定，内容区替换为单行结果并默认外层折叠。</summary>
    private static void ResolveCard(InteractionCard card, string line, InteractionState state)
    {
        card.SetState(state);
        card.SetSummary(line);   // 折叠后头部仍可看到结果摘要
        card.Collapse();
        card.SetContent(new TextBlock
        {
            Classes = { "procLine" },
            Text = line,
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.9,
        });
    }

    public void AddApprovalCard(string tool, string? argsJson, TaskCompletionSource<ApprovalDecision> tcs)
    {
        InteractionCard card = null!;   // 内容装配完成后在底部构造；回调均在决议时触发
        var stack = new StackPanel { Spacing = 8 };
        stack.Children.Add(new TextBlock
        {
            Text = $"{AssistantIdentity.Current} {I18n.T("ui.wants.to.perform.an.action.and.needs.your.approval")}",
            FontWeight = FontWeight.SemiBold,
            FontSize = 14,
            Foreground = UiTheme.B(ThemeToken.TextTertiary),
        });
        // 提要：用户看得懂的一句人话（本地规则翻译，详见 SummarizeApproval）
        var summary = SummarizeApproval(tool, argsJson);
        stack.Children.Add(new TextBlock
        {
            Text = summary,
            FontSize = 16,
            FontWeight = FontWeight.Medium,
            TextWrapping = TextWrapping.Wrap,
            Foreground = UiTheme.B(ThemeToken.TextTitle),
        });
        stack.Children.Add(new TextBlock
        {
            Text = I18n.T("ui.action.type.value", tool),
            FontSize = 12,
            Foreground = UiTheme.B(ThemeToken.TextSecondary),
        });
        // 原始指令默认折叠：想看细节的用户再展开
        Expander? argsExpander = null;
        if (!string.IsNullOrEmpty(argsJson))
        {
            argsExpander = new Expander
            {
                Classes = { "execGroup" },
                Header = new TextBlock { Text = I18n.T("ui.view.raw.command"), FontSize = 12.5, Foreground = UiTheme.B(ThemeToken.TextTertiary) },
                Content = new Border
                {
                    Background = UiTheme.B(ThemeToken.BgChip),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(8, 6),
                    Child = new SelectableTextBlock
                    {
                        Text = FormatArgsForApproval(argsJson),
                        FontSize = 12,
                        TextWrapping = TextWrapping.Wrap,
                        FontFamily = new FontFamily("Menlo, monospace"),
                        Foreground = UiTheme.B(ThemeToken.TextOption),
                    },
                },
                IsExpanded = false,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(0, 2),
            };
            stack.Children.Add(argsExpander);
        }

        // 固定宽度自动换行：拒绝原因可能很长，单行横向滚动看不全，宽度受卡片约束、长文自动折行增高
        var reasonBox = new TextBox
        {
            Watermark = I18n.T("ui.reason.for.rejection.optional"),
            FontSize = 13.5,
            TextWrapping = TextWrapping.Wrap,
        };
        var ok = new Button { Content = I18n.T("ui.approve"), Classes = { "actionOk" } };
        var full = new Button { Content = I18n.T("ui.full.access"), Classes = { "actionFull" } };
        var no = new Button { Content = I18n.T("ui.reject"), Classes = { "actionNo" } };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        row.Children.Add(ok);
        row.Children.Add(full);
        row.Children.Add(no);
        var hint = new TextBlock
        {
            Text = I18n.T("ui.value.will.only.run.this.after.your.approval", AssistantIdentity.Current),
            FontSize = 12,
            Foreground = UiTheme.B(ThemeToken.TextSecondary),
        };

        ok.Click += (_, _) =>
        {
            ResolveCard(card, $"{summary} {I18n.T("ui.approved")}", InteractionState.Done);
            tcs.TrySetResult(ApprovalDecision.Approve());
        };
        full.Click += (_, _) =>
        {
            ResolveCard(card, $"{summary} {I18n.T("ui.approved.2")} · {I18n.T("ui.full.access")}", InteractionState.Done);
            _controller.FullAccess = true;
            UpdateFullAccessVisual();   // 芯片与 tooltip 同步
            tcs.TrySetResult(ApprovalDecision.Approve());
        };
        no.Click += (_, _) =>
        {
            var reason = reasonBox.Text?.Trim();
            ResolveCard(card, $"{summary} {I18n.T("ui.value.2", string.IsNullOrEmpty(reason) ? "" : $"：{reason}")}", InteractionState.Rejected);
            tcs.TrySetResult(ApprovalDecision.Reject(reason));
        };
        // 回合被用户停止时：卡片作废标注（TrySetCanceled 由控制器触发）
        tcs.Task.ContinueWith(t =>
        {
            if (!t.IsCanceled) return;
            Dispatcher.UIThread.Post(() =>
                ResolveCard(card, $"{summary} {I18n.T("ui.message.2")}", InteractionState.Cancelled));
        }, TaskScheduler.Default);
        // 在气泡快捷卡上被决议（外部 TrySetResult）时：同步折叠本卡为单行结果
        tcs.Task.ContinueWith(t =>
        {
            if (t.Status != TaskStatus.RanToCompletion) return;
            var d = t.Result;
            Dispatcher.UIThread.Post(() =>
                ResolveCard(card, d.Approved
                    ? $"{summary} {I18n.T("ui.approved")}"
                    : $"{summary} {I18n.T("ui.value.2", string.IsNullOrEmpty(d.Reason) ? "" : $"：{d.Reason}")}",
                    d.Approved ? InteractionState.Done : InteractionState.Rejected));
        }, TaskScheduler.Default);

        stack.Children.Add(reasonBox);
        stack.Children.Add(row);
        stack.Children.Add(hint);
        card = new InteractionCard(I18n.T("ui.card.authorization"), stack,
            InteractionState.Pending, I18n.T("ui.state.waitauth"), IconShield);
        _chatPanel!.Children.Add(card);
        ScrollToEnd();
    }

    public void AddAskCard(string question, string? choices, TaskCompletionSource<string> tcs)
    {


        InteractionCard card = null!;   // 内容装配完成后在底部构造
        var stack = new StackPanel { Spacing = 8 };
        stack.Children.Add(new TextBlock
        {
            Text = $"{AssistantIdentity.Current} {I18n.T("ui.has.a.question.for.you")}",
            FontWeight = FontWeight.SemiBold,
            FontSize = 14,
            Foreground = UiTheme.B(ThemeToken.AmberText),
        });
        stack.Children.Add(new TextBlock
        {
            Text = question,
            FontSize = 16,
            FontWeight = FontWeight.Medium,
            TextWrapping = TextWrapping.Wrap,
            Foreground = UiTheme.B(ThemeToken.TextTitle),
        });

        // 固定宽度自动换行：长回答自动折行增高，不横向溢出
        var answerBox = new TextBox
        {
            Watermark = I18n.T("ui.type.your.answer"),
            FontSize = 15,
            TextWrapping = TextWrapping.Wrap,
        };
        var answerBtn = new Button { Content = I18n.T("ui.answer"), Classes = { "actionOk" } };
        var choicesRow = new WrapPanel { Orientation = Orientation.Horizontal };

        var prefix = string.IsNullOrWhiteSpace(choices)
            ? I18n.T("ui.needs.your.input")
            : I18n.T("ui.needs.your.choice");
        void Submit(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return;
            }
            ResolveCard(card, $"{prefix}：{Cut(question, 60)} → {Cut(text, 60)}", InteractionState.Done);
            tcs.TrySetResult(text);
        }

        if (!string.IsNullOrWhiteSpace(choices))
        {
            var items = choices.Split('|', StringSplitOptions.TrimEntries)
                .Where(c => c.Length > 0)
                .Select(StripChoiceNumbering)
                .ToList();
            for (var i = 0; i < items.Count; i++)
            {
                var text = items[i];
                var chip = new Button { Content = $"{i + 1}. {text}", Classes = { "choiceChip" }, Margin = new Thickness(0, 0, 8, 8) };
                chip.Click += (_, _) => Submit(text);
                choicesRow.Children.Add(chip);
            }
        }

        answerBtn.Click += (_, _) => Submit(answerBox.Text ?? "");
        answerBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                Submit(answerBox.Text ?? "");
            }
        };

        stack.Children.Add(choicesRow);
        // 输入框占满剩余宽度（横排 StackPanel 给子项无限宽度，长输入会把行撑出卡片边界）
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        answerBtn.Margin = new Thickness(10, 0, 0, 0);
        answerBtn.VerticalAlignment = VerticalAlignment.Top;
        Grid.SetColumn(answerBox, 0);
        Grid.SetColumn(answerBtn, 1);
        row.Children.Add(answerBox);
        row.Children.Add(answerBtn);
        stack.Children.Add(row);
        var hasChoices = !string.IsNullOrWhiteSpace(choices);
        card = new InteractionCard(
            I18n.T(hasChoices ? "ui.card.selection" : "ui.card.answer"), stack,
            InteractionState.Pending,
            I18n.T(hasChoices ? "ui.state.waitselect" : "ui.state.waitanswer"),
            IconQuestion);
        _chatPanel!.Children.Add(card);
        ScrollToEnd();
    }

    /// <summary>测试钩子：向审批/提问卡的补充输入框灌入超长文本（验证固定宽度自动换行不横向溢出）。</summary>
    public void DebugSeedCardInputs()
    {
        var longText = "这是一段超长的补充说明，验证输入框在固定宽度下自动换行：用户可能输入很长的拒绝原因或回答，" +
                       "例如 /very/long/path/reports/gold/gold-report-20260930-临时备份目录/segment_without_spaces " +
                       "这类中英混合的长路径也必须折行显示，而不是横向撑出卡片边界。";
        var boxes = _chatPanel!.GetVisualDescendants().OfType<Avalonia.Controls.TextBox>()
            .Where(b => b.Name != "InputBox").ToList();
        if (boxes.Count > 0) boxes[0].Text = longText;
        if (boxes.Count > 1) boxes[1].Text = longText;
    }

    // ───────────────────────── 思考动态指示（ZCode 风格）─────────────────────────
    private TextBlock? _thinkLine;
    private DispatcherTimer? _thinkTimer;
    private DateTime _thinkStart;
    private DateTime? _turnStart;      // 本轮开始时刻（首个 busy 状态），TurnCompleted 出“本轮共耗时”行
    private DateTime _execStart;       // 终端卡开始时刻
    private DispatcherTimer? _execTimer;

    /// <summary>耗时格式化：秒常驻，达到阈值逐级前置大单位——
    /// &lt;1min「N 秒」；&lt;1h「N 分钟 N 秒」；&lt;1d「N 小时 N 分钟 N 秒」；否则「N 天 N 小时 N 分钟 N 秒」。</summary>
    private static string FmtElapsed(TimeSpan t)
    {
        var s = Math.Max(0, (int)t.TotalSeconds);
        var sec = I18n.T("ui.dur.seconds.value", s % 60);
        if (s < 60)
        {
            return I18n.T("ui.dur.seconds.value", Math.Max(1, s));
        }
        var min = I18n.T("ui.dur.minutes.value", s % 3600 / 60);
        if (s < 3600)
        {
            return $"{min} {sec}";
        }
        var hr = I18n.T("ui.dur.hours.value", s % 86400 / 3600);
        if (s < 86400)
        {
            return $"{hr} {min} {sec}";
        }
        return $"{I18n.T("ui.dur.days.value", s / 86400)} {hr} {min} {sec}";
    }

    /// <summary>显示「思考 · 持续了 N 秒」行，随时间实时更新；工具开始或回合结束时定格。</summary>
    private void StartThinkLine()
    {
        if (_thinkLine is not null)
        {
            return;
        }
        _thinkStart = DateTime.Now;
        _thinkLine = new TextBlock
        {
            Classes = { "procLine" },
            Text = I18n.T("ui.thinking"),
        };
        _chatPanel!.Children.Add(_thinkLine);
        ScrollToEnd();

        _thinkTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _thinkTimer.Tick += (_, _) =>
        {
            var secs = (int)(DateTime.Now - _thinkStart).TotalSeconds;
            _thinkLine!.Text = I18n.T("ui.thinking.values", secs);
        };
        _thinkTimer.Start();
    }

    /// <summary>定格思考行（保留在历史中，弱化灰显示）。</summary>
    private void StopThinkLine()
    {
        _thinkTimer?.Stop();
        _thinkTimer = null;
        if (_thinkLine is not null && _thinkLine.Text.StartsWith(I18n.T("ui.thinking"), StringComparison.Ordinal))
        {
            var secs = (int)(DateTime.Now - _thinkStart).TotalSeconds;
            _thinkLine.Text = I18n.T("ui.thinking.values", secs);
        }
        _thinkLine = null;
    }

    private void UpdateTokenHeader()
    {
        if (_tokenText is not null)
        {
            _tokenText.Text = $"Ⓣ {_cumTokens:N0}";
            _tokenText.IsVisible = false;   // 顶栏不再显示，会话内已有明细
        }
    }

    private void AppendUsageLine()
    {
        if (_lastTurnUsage is not { } u)
        {
            return;
        }
        var line = new TextBlock
        {
            Classes = { "procLine" },
            Text = I18n.T("ui.tokens.this.turn.in.value.out.value.total.value.app.total.value",
                u.In.ToString("N0"), u.Out.ToString("N0"), u.Total.ToString("N0"), _cumTokens.ToString("N0")),
        };
        _chatPanel!.Children.Add(line);
        ScrollToEnd();
        _lastTurnUsage = null;
    }

    private AgentBrook.Agent.Infrastructure.TaskArtifacts? _pendingTurnArtifacts;

    /// <summary>取出本回合暂存产物并构建卡片（一次性消费）；无产物返回 null。</summary>
    private Control? TakePendingArtifactsCard()
    {
        var artifacts = _pendingTurnArtifacts;
        _pendingTurnArtifacts = null;
        return artifacts is null ? null : Views.ArtifactPanel.Build(artifacts);
    }

    /// <summary>回合末追加「本轮 · 共耗时 X」行；只在记录到起点时输出，随后复位供下轮。</summary>
    private void AppendTurnElapsed()
    {
        if (_turnStart is not { } start)
        {
            return;
        }
        _turnStart = null;
        _chatPanel!.Children.Add(new TextBlock
        {
            Classes = { "procLine" },
            Text = I18n.T("ui.turn.elapsed.value", FmtElapsed(DateTime.Now - start)),
        });
        ScrollToEnd();
    }

    /// <summary>无正文回合兜底：产物卡独立追加（仍在 token 统计行之前）。</summary>
    private void AppendArtifactsCard()
    {
        if (TakePendingArtifactsCard() is { } card)
        {
            _chatPanel!.Children.Add(card);
            ScrollToEnd();
        }
    }

    // ───────────────────────── 聊天流渲染 ─────────────────────────
    private void AddUserBubble(string text) => AddUserBubble(text, null);

    private void AddUserBubble(string text, List<SentAttachment>? attachments)
    {
        CollapseExecGroup();   // 新回合开始，收起上一组执行过程
        var stack = new StackPanel { Spacing = 6 };
        if (attachments is { Count: > 0 })
        {
            foreach (var a in attachments)
            {
                if (a.IsImage && File.Exists(a.AbsPath))
                {
                    try
                    {
                        stack.Children.Add(new Border
                        {
                            CornerRadius = new CornerRadius(8),
                            ClipToBounds = true,
                            MaxHeight = 140,
                            HorizontalAlignment = HorizontalAlignment.Right,
                            Child = new Image { Source = new Bitmap(a.AbsPath), MaxHeight = 140 },
                        });
                    }
                    catch { }
                }
                else
                {
                    stack.Children.Add(new TextBlock
                    {
                        Text = I18n.T("ui.attachment.value", a.Name),
                        FontSize = 12.5,
                        Foreground = UiTheme.B(ThemeToken.TextTertiary),
                    });
                }
            }
        }
        if (text.Length > 0)
        {
            stack.Children.Add(MarkdownView.Selectable(new SelectableTextBlock { Text = text, TextWrapping = TextWrapping.Wrap }));
        }
        var border = new Border { Classes = { "userBubble" }, Child = stack, Tag = "msg" };
        _chatPanel!.Children.Add(border);
        _lastUserBubbleStack = stack;   // T5.3 脱敏徽标挂点
        ScrollToEnd();
    }

    private StackPanel? _lastUserBubbleStack;

    private Control AddAssistantBubble(string? initialText = null)
    {
        // 流式期间用纯文本（高频更新稳定），回合完成后替换为 Markdown 渲染
        Control viewer = MarkdownView.Selectable(new SelectableTextBlock
        {
            Text = initialText ?? "",
            TextWrapping = TextWrapping.Wrap,
            Foreground = UiTheme.B(ThemeToken.TextMain),
        });
        var border = new Border
        {
            Classes = { "assistantBubble" },
            Child = viewer,
        };
        _chatPanel!.Children.Add(border);
        ScrollToEnd();
        return viewer;
    }

    private Control? _streamViewer;
    // 流式渲染节流：TextDelta 每 chunk 全量赋文本 + ScrollToEnd 是 O(n)/chunk（长回复 O(n²)），
    // 长且占位符密集的回复会拖死 UI 线程——合并为 ~10Hz 重绘
    private DispatcherTimer? _streamRenderTimer;
    private bool _streamPending;

    /// <summary>流式期间：把控制器维护的当前回合全量答案覆盖到流式气泡（幂等，重复事件无副作用）。</summary>
    /// <summary>T5.3：用户气泡旁的脱敏徽标；悬停显示模型实际收到的脱敏后文本（可复制）。</summary>
    private void RenderMaskingBadge(BrookEvent.MaskingBadge badge)
    {
        if (_lastUserBubbleStack is null)
        {
            return;
        }
        var chipStack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        if (!string.IsNullOrEmpty(badge.IconPath) && File.Exists(badge.IconPath))
        {
            try
            {
                chipStack.Children.Add(new Image
                {
                    Source = new Bitmap(badge.IconPath),
                    Width = 14, Height = 14,
                    VerticalAlignment = VerticalAlignment.Center,
                });
            }
            catch { }
        }
        // 无 icon.png → 不显示图标（用户规则：有图用图，无图不显示 emoji）
        chipStack.Children.Add(new TextBlock
        {
            Text = I18n.T("ui.privacy.badge", badge.MaskedCount)
                + (badge.ImagesPresent ? " " + I18n.T("ui.privacy.badge.images") : ""),
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = UiTheme.B(ThemeToken.GreenTextSoft),
        });
        var chip = new Border { Child = chipStack, VerticalAlignment = VerticalAlignment.Center };
        if (!string.IsNullOrEmpty(badge.MaskedPreview))
        {
            var tip = new StackPanel { Spacing = 4, MaxWidth = 460 };
            tip.Children.Add(new TextBlock
            {
                Text = I18n.T("ui.privacy.badge.hover"),
                FontWeight = FontWeight.Medium,
                Foreground = UiTheme.B(ThemeToken.TextOption),
            });
            tip.Children.Add(MarkdownView.Selectable(new SelectableTextBlock
            {
                Text = badge.MaskedPreview,
                TextWrapping = TextWrapping.Wrap,
            }));
            ToolTip.SetTip(chip, tip);
        }
        _lastUserBubbleStack.Children.Add(chip);
    }

    private void UpdateStreamText()
    {
        var text = _controller.FinalAnswer;
        if (string.IsNullOrEmpty(text))
        {
            return;
        }
        if (_streamViewer is null)
        {
            _streamViewer = AddAssistantBubble();
            if (_streamViewer.Parent is Border bb)
            {
                bb.Tag = "stream";
            }
        }
        if (_streamViewer is SelectableTextBlock tb)
        {
            _streamPending = true;
            if (_streamRenderTimer is null)
            {
                _streamRenderTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
                _streamRenderTimer.Tick += (_, _) =>
                {
                    _streamRenderTimer.Stop();
                    if (_streamPending && _streamViewer is SelectableTextBlock view)
                    {
                        _streamPending = false;
                        // TurnAnswer 在工具调用边界会清空（只保留最新一轮反馈）：清空瞬间不要抹掉气泡里的上一段叙述，
                        // 等下一轮文本（或最终回答）到达再替换
                        var latest = _controller.FinalAnswer;
                        if (!string.IsNullOrEmpty(latest))
                        {
                            view.Text = latest;
                            ScrollToEnd();
                        }
                    }
                };
            }
            if (!_streamRenderTimer.IsEnabled)
            {
                _streamRenderTimer.Start();
            }
        }
    }

    /// <summary>回合结束：停止节流定时器并丢弃未渲染的中间态（最终 Markdown 渲染接管）。</summary>
    private void StopStreamTimer()
    {
        _streamRenderTimer?.Stop();
        _streamPending = false;
    }

    /// <summary>回合完成：移除全部流式纯文本气泡，位置让给最终 Markdown 渲染。</summary>
    private void RemoveStreamBubble()
    {
        for (int i = _chatPanel!.Children.Count - 1; i >= 0; i--)
        {
            if (_chatPanel.Children[i] is Border { Tag: "stream" })
            {
                _chatPanel.Children.RemoveAt(i);
            }
        }
        _streamViewer = null;
    }

    /// <summary>回合完成：以 Markdown 渲染最终回答。按内容指纹去重（同一回答只渲染一次）。</summary>
    private string? _lastRenderedAnswer;

    private void ShowFinalAnswer()
    {
        var answer = _controller.FinalAnswer;
        if (string.IsNullOrWhiteSpace(answer))
        {
            AppendArtifactsCard();   // 无正文（如纯文件产出）：产物卡独立占位
            return;
        }
        if (answer == _lastRenderedAnswer)
        {
            return;   // 同一回答已渲染过，忽略重复的完成事件
        }
        _lastRenderedAnswer = answer;

        Control render;
        try
        {
            render = MarkdownView.Render(RewriteWorkspaceImages(answer));
        }
        catch
        {
            render = new SelectableTextBlock
            {
                Text = answer,
                TextWrapping = TextWrapping.Wrap,
                Foreground = UiTheme.B(ThemeToken.TextMain),
            };
        }
        // 跨块多行复制：最终回答由多个文本块组成（选择无法跨块），每个块的右键菜单
        // 追加"复制全文"——一键复制整条回答的纯文本（保留多行结构）
        foreach (var block in render.GetVisualDescendants().OfType<SelectableTextBlock>())
        {
            MarkdownView.AppendMenuItem(block, "复制全文", () => MarkdownView.ToPlainText(answer));
        }
        if (render is SelectableTextBlock direct)
        {
            MarkdownView.AppendMenuItem(direct, "复制全文", () => MarkdownView.ToPlainText(answer));
        }

        // 操作按钮：复制全文、重试/重新生成
        var buttonRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 6, 0, 2),
        };
        var copyBtn = CreateIconButton("Icon.Copy", I18n.T("ui.copy"));
        copyBtn.Click += async (_, _) =>
        {
            var clip = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clip is null) return;
            await clip.SetTextAsync(MarkdownView.ToPlainText(answer));
        };
        var retryBtn = CreateIconButton("Icon.Refresh", I18n.T("ui.retry"));
        retryBtn.Click += async (_, _) =>
        {
            if (_controller.Busy || _lastUserMessage is null) return;
            await _controller.SendAsync(_lastUserMessage);
        };
        buttonRow.Children.Add(copyBtn);
        buttonRow.Children.Add(retryBtn);

        var wrapper = new StackPanel { Spacing = 2, Tag = "msg" };
        wrapper.Children.Add(render);
        wrapper.Children.Add(buttonRow);
        _chatPanel!.Children.Add(wrapper);
        ScrollToEnd();
    }

    /// <summary>构造一个带矢量图标和文字的轻量按钮；图标与文字统一使用同一套中性色，hover 变白。</summary>
    private static Button CreateIconButton(string iconKey, string label)
    {
        var iconBrush = UiTheme.B(ThemeToken.TextMuted);
        var icon = new PathIcon
        {
            Data = (StreamGeometry)Application.Current!.Resources[iconKey]!,
            Width = 14,
            Height = 14,
            Foreground = iconBrush,
        };
        var text = new TextBlock
        {
            Text = label,
            FontSize = 12,
            Foreground = iconBrush,
        };
        var stack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(icon);
        stack.Children.Add(text);
        var btn = new Button
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(4, 2),
            Cursor = new Cursor(StandardCursorType.Hand),
            Content = stack,
        };
        btn.PointerEntered += (_, _) =>
        {
            var hover = UiTheme.B(ThemeToken.TextMain);
            icon.Foreground = hover;
            text.Foreground = hover;
        };
        btn.PointerExited += (_, _) =>
        {
            icon.Foreground = iconBrush;
            text.Foreground = iconBrush;
        };
        return btn;
    }


    /// <summary>把 Markdown 图片里的工作区相对路径改写为绝对 file URI，让本地图片可渲染。</summary>
    private string RewriteWorkspaceImages(string markdown)
    {
        var root = _controller.Agent?.WorkspaceRoot;
        if (string.IsNullOrEmpty(root))
        {
            return markdown;
        }
        return System.Text.RegularExpressions.Regex.Replace(
            markdown,
            @"!\[([^\]]*)\]\((?!https?://|file:///|data:)([^)]+)\)",
            m =>
            {
                var src = m.Groups[2].Value.Trim().Replace(" ", "%20");
                return $"![{m.Groups[1].Value}](file://{root}/{src})";
            });
    }

    private void AddErrorBubble(string message, bool allowRetry = false)
    {
        var border = new Border
        {
            Background = UiTheme.B(ThemeToken.BgErrorBubble),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(12, 8),
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        Control content = new TextBlock
        {
            Text = I18n.T("ui.error.value", WindowBase.IsBillingError(message) ? WindowBase.FriendlyRelayError(message) : message),
            FontSize = 13.5,
            Foreground = UiTheme.B(ThemeToken.TextErrorBubble),
            TextWrapping = TextWrapping.Wrap,
        };
        if (WindowBase.IsBillingError(message))
        {
            // 余额不足/卡失效：错误下方直接给充值入口（AgentBrook 卡自动带上当前 Key）；可重试时充值旁带"重试"（充值后直接重发）
            var stack = new StackPanel { Spacing = 8 };
            stack.Children.Add(content);
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var rechargeBtn = new Button
            {
                Content = I18n.T("ui.token.recharge.btn"),
                Classes = { "actionOk" },
                FontSize = 13,
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            rechargeBtn.Click += (_, _) => OpenTokenRechargePage();
            actions.Children.Add(rechargeBtn);
            if (allowRetry)
            {
                actions.Children.Add(BuildErrorRetryButton(border));
            }
            stack.Children.Add(actions);
            content = stack;
        }
        else if (allowRetry)
        {
            // 回合失败（网络中断/流断开/服务端错误等）：错误下方给"重试"，复用最后一条用户消息重发
            var stack = new StackPanel { Spacing = 8 };
            stack.Children.Add(content);
            stack.Children.Add(BuildErrorRetryButton(border));
            content = stack;
        }
        border.Child = content;
        _chatPanel!.Children.Add(border);
        ScrollToEnd();
    }

    /// <summary>错误气泡的"重试"按钮：点击移除该气泡并复用最后一条用户消息重发（标签复用三语键 ui.retry，与回答卡"重新生成"一致）。</summary>
    private Button BuildErrorRetryButton(Border bubble)
    {
        var retryBtn = new Button
        {
            Content = I18n.T("ui.retry"),
            Classes = { "actionOk" },
            FontSize = 13,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        retryBtn.Click += async (_, _) =>
        {
            if (_controller.Busy || _lastUserMessage is null) return;
            _chatPanel!.Children.Remove(bubble);
            await _controller.SendAsync(_lastUserMessage);
        };
        return retryBtn;
    }

    /// <summary>打开 AgentBrook Token卡充值页：当前供应商为 AgentBrook 时自动预填卡 Key。</summary>
    private void OpenTokenRechargePage()
    {
        try
        {
            var url = WindowBase.TokenPurchaseUrl;
            var p = _controller.Providers.FirstOrDefault(x => x.Name == _controller.CurrentProvider);
            if (p?.Name == "AgentBrook" && !string.IsNullOrWhiteSpace(p.ApiKey))
            {
                url += "?mode=2&key=" + Uri.EscapeDataString(p.ApiKey);
            }
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[recharge] ✖ 打开充值页失败：{ex.Message}");
        }
    }

    /// <summary>诊断日志行（log: 伪事件）。
    /// 回合内/已有执行卡：收进终端执行卡（与工具行同形态）；
    /// 回合外（启动期 MCP 连接失败、初始化失败）：独立静态卡——**不启动流光动画与计时器**，
    /// 失败直接定格「失败」，避免卡片一直显示「执行中 · N 秒」。</summary>
    private void AppendLogLine(string text)
    {
        if (_controller.Busy || _execCard is not null)
        {
            AppendToolLine(text);
            return;
        }

        var failed = text.Contains('✖') || text.Contains("失败")
                     || text.Contains("failed", StringComparison.OrdinalIgnoreCase);
        if (_startupLogCard is null)
        {
            _startupLogContent = new StackPanel { Spacing = 3 };
            _startupLogCard = new InteractionCard(I18n.T("ui.terminal"), _startupLogContent,
                failed ? InteractionState.Failed : InteractionState.Done,
                iconData: IconTerminal, collapsed: true, collapsible: true);
            _chatPanel!.Children.Add(_startupLogCard);
        }
        _startupLogCard.SetState(failed ? InteractionState.Failed : InteractionState.Done);

        var line = new TextBlock
        {
            Text = text.Length > 160 ? text[..160] + "…" : text,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12.5,
            Foreground = UiTheme.B(ThemeToken.TextTertiary),
            Opacity = 0.85,
        };
        _startupLogContent!.Children.Add(line);
        _startupLogCard.SetSummary(Cut(line.Text, 60));
        ScrollToEnd();
    }

    /// <summary>执行过程行：收进当前回合的终端交互卡（无卡则先创建）。</summary>
    private void AppendToolLine(string text)
    {
        BeginExecGroupIfNeeded();

        var line = new TextBlock
        {
            Text = text.Length > 160 ? text[..160] + "…" : text,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12.5,
            Foreground = UiTheme.B(ThemeToken.TextTertiary),
            Opacity = 0.85,
        };
        _execLastLine = line.Text;
        _execCard!.SetSummary(Cut(line.Text, 60));
        _execContent!.Children.Add(line);
        ScrollToEnd();
    }

    /// <summary>worker 状态文案键（I18n 三语）。</summary>
    private static string WorkerStateKey(string state) => state switch
    {
        "Idle" => "ui.worker.state.idle",
        "Queued" => "ui.worker.state.queued",
        "Running" => "ui.worker.state.running",
        "Awaiting" => "ui.worker.state.awaiting",
        "Paused" => "ui.worker.state.paused",
        "Stopped" => "ui.worker.state.stopped",
        _ => "ui.worker.state.running",
    };

    /// <summary>
    /// 子代理过程行：写入该子代理自己的独立卡片（聊天流外层，与主 Agent 的「终端」执行卡平级、互不混排）。
    /// 卡片头部 = 机器人身份图标 + 名字 + 最新摘要 + 状态；默认折叠，点开看全过程。
    /// </summary>
    private void AppendWorkerToolLine(string worker, string text, WorkerAgentGlyph.GlyphState state)
    {
        var card = EnsureWorkerCard(worker);
        card.Glyph.SetState(state);
        SetWorkerCardState(card, InteractionState.Running, I18n.T("ui.worker.state.running"));
        var display = text.Length > 240 ? text[..240] + "…" : text;   // 比主 Agent 行(160)放宽：结果预览需更多空间
        card.Content.Children.Add(new TextBlock
        {
            Text = display,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12.5,
            Foreground = card.LineBrush,
        });
        card.Card.SetSummary(display);
        ScrollToEnd();
    }

    /// <summary>更新卡片头部业务状态/文案（仅变化时写，避免频繁重复启动流光）。</summary>
    private static void SetWorkerCardState(WorkerCard card, InteractionState state, string status)
    {
        if (card.CardState == state && card.StatusText == status)
        {
            return;
        }
        card.CardState = state;
        card.StatusText = status;
        card.Card.SetState(state, status);
    }

    /// <summary>取得（或按需创建）该子代理的独立外层卡片；跨回合复用同一张（一个子代理一个显示区域）。</summary>
    private WorkerCard EnsureWorkerCard(string worker)
    {
        if (_workerCards.TryGetValue(worker, out var card))
        {
            return card;
        }
        var accent = WorkerColors.For(worker);
        var glyph = new WorkerAgentGlyph(accent);
        var content = new StackPanel { Spacing = 2 };
        var interaction = new InteractionCard(worker, content, InteractionState.Running,
            iconControl: glyph,
            titleBrush: new SolidColorBrush(accent),
            collapsed: true, collapsible: true);   // 默认折叠：头部显示最新一行与状态，点开看全过程
        _chatPanel!.Children.Add(interaction);
        card = new WorkerCard
        {
            Card = interaction,
            Content = content,
            Glyph = glyph,
            LineBrush = new SolidColorBrush(accent),
        };
        _workerCards[worker] = card;
        ScrollToEnd();
        return card;
    }

    /// <summary>
    /// 子代理状态 → 卡片状态（与气泡轨道芯片同一套映射与微动画：执行=扫视/思考=眨眼/等待=半闭琥珀/结束=绿色弹跳）。
    /// 只更新既有卡片的图标与状态文案，不再往过程流里刷状态行。
    /// </summary>
    private void UpdateWorkerState(string worker, string state, string? detail)
    {
        var terminal = state is "Idle" or "Stopped";
        if (!_workerCards.TryGetValue(worker, out var card))
        {
            if (terminal)
            {
                return;   // 空闲/停止不是「执行过程」：没有既有卡片就不新建（与气泡芯片 ensureChip:false 一致）
            }
            card = EnsureWorkerCard(worker);
        }

        var glyphState = state switch
        {
            "Running" => WorkerAgentGlyph.GlyphState.Thinking,
            "Queued" or "Paused" or "Awaiting" => WorkerAgentGlyph.GlyphState.Waiting,
            "Idle" or "Stopped" => WorkerAgentGlyph.GlyphState.Done,
            _ => WorkerAgentGlyph.GlyphState.Thinking,
        };
        card.Glyph.SetState(glyphState);
        var status = I18n.T(WorkerStateKey(state)) + (string.IsNullOrEmpty(detail) ? "" : $" · {detail}");
        SetWorkerCardState(card, glyphState switch
        {
            WorkerAgentGlyph.GlyphState.Done => InteractionState.Done,
            WorkerAgentGlyph.GlyphState.Waiting => InteractionState.Pending,
            _ => InteractionState.Running,
        }, status);
        if (!string.IsNullOrEmpty(detail))
        {
            card.Card.SetSummary(detail);
        }
        ScrollToEnd();
    }

    /// <summary>清屏时释放子代理卡引用并停掉图标动画节拍（防后台定时器空转）；跨回合不清。</summary>
    private void ResetWorkerCards()
    {
        foreach (var card in _workerCards.Values)
        {
            card.Glyph.Stop();
        }
        _workerCards.Clear();
    }

    private void BeginExecGroupIfNeeded()
    {
        if (_execCard is not null)
        {
            return;
        }
        _execContent = new StackPanel { Spacing = 3 };
        _execCard = new InteractionCard(I18n.T("ui.terminal"), _execContent,
            InteractionState.Running, iconData: IconTerminal, collapsed: true, collapsible: true);
        _chatPanel!.Children.Add(_execCard);
        _execStart = DateTime.Now;
        _execTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _execTimer.Tick += (_, _) =>
            _execCard?.SetState(InteractionState.Running, I18n.T("ui.exec.running.elapsed.value", FmtElapsed(DateTime.Now - _execStart)));
        _execTimer.Start();
        ScrollToEnd();
    }

    private void CollapseExecGroup()
    {
        // 回合结束：状态定格为“已完成 · 耗时”并外层折叠，保持主内容清爽
        _execTimer?.Stop();
        _execTimer = null;
        if (_execCard is not null && _execStart > DateTime.MinValue)
        {
            _execCard.SetState(InteractionState.Done, I18n.T("ui.exec.done.elapsed.value", FmtElapsed(DateTime.Now - _execStart)));
        }
        else
        {
            _execCard?.SetState(InteractionState.Done);
        }
        _execCard?.Collapse();
        _execCard = null;
        _execContent = null;
        _execLastLine = null;
        // 子代理卡片是聊天流外层独立卡片：不随回合执行卡收起/失效，跨回合持续更新
        _planCard?.Collapse();   // 计划卡同收（卡片保留，下轮 todo_write 原地更新）
        if (_planCard is not null && _planDone == _planTotal && _planTotal > 0)
        {
            _planCard.SetState(InteractionState.Done, $"{_planDone}/{_planTotal}");
        }
        else
        {
            _planCard?.SetState(InteractionState.Done);
        }
    }

    // ───────────────────────── 计划卡（todo_write → PlanChanged 驱动） ─────────────────────────
    private InteractionCard? _planCard;
    private StackPanel? _planContent;
    private int _planDone, _planTotal;

    /// <summary>渲染计划文本（todo_write 结果：头行 + 「N.[✓/▸/ ] 标题」行 + 「进度：x/y 完成」尾行）。</summary>
    private void UpsertPlanCard(string planText)
    {
        var lines = planText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var items = lines.Where(l => l.Contains(".[")).ToList();
        var progressLine = lines.FirstOrDefault(l => l.StartsWith("进度"));
        _planDone = 0;
        _planTotal = items.Count;
        foreach (var l in items)
        {
            if (l.Contains("[✓]"))
            {
                _planDone++;
            }
        }

        if (_planCard is null)
        {
            _planContent = new StackPanel { Spacing = 3 };
            _planCard = new InteractionCard(I18n.T("ui.plan"), _planContent,
                InteractionState.Running, iconData: IconPlan, collapsible: true);
            _chatPanel!.Children.Add(_planCard);
        }
        _planContent!.Children.Clear();
        foreach (var l in items)
        {
            var mark = l.Contains("[✓]") ? "done" : l.Contains("[▸]") ? "doing" : "pending";
            _planContent.Children.Add(new TextBlock
            {
                Text = l,
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = mark switch
                {
                    "done" => UiTheme.B(ThemeToken.TextDone),
                    "doing" => UiTheme.B(ThemeToken.AccentText),
                    _ => UiTheme.B(ThemeToken.TextOption),
                },
                Opacity = mark == "done" ? 0.75 : 1,
            });
        }
        _planCard.SetSummary(progressLine ?? "");
        _planCard.SetState(InteractionState.Running, $"{_planDone}/{_planTotal}");
        ScrollToEnd();
    }

    // ───────────────────────── 阶段导航：左侧游标圆点 + 悬停摘要卡 + 点击定位 ─────────────────────────
    private static readonly IBrush StageDotDim = UiTheme.B(ThemeToken.DotDim);
    private static readonly IBrush StageDotActive = UiTheme.B(ThemeToken.DotActive);
    private static readonly IBrush StageDotHover = UiTheme.B(ThemeToken.DotHover);

    private const double StagePitchBase = 23;   // 常规点距（14 命中区 + 9 间距）
    private const double StageDotBase = 5;      // 常规圆点直径
    private double _dotPitch = StagePitchBase;  // 自适应后的实际点距（溢出时缩小）
    private double _dotBase = StageDotBase;     // 自适应后的基础直径
    private readonly Dictionary<int, double> _dotScale = new();      // 当前缩放（动画帧值）
    private readonly Dictionary<int, double> _dotScaleTarget = new();// 目标缩放
    private DispatcherTimer? _dotAnim;          // 挤压/放大弹性动画
    private Control? _railGrid;                 // 轨道外层 Grid（测高算点距）

    /// <summary>按 _controller.SessionStages 重建圆点列（阶段新增/摘要更新/会话切换后调用）。</summary>
    private void RebuildStageRail()
    {
        if (_stageRail is null)
        {
            return;
        }
        if (_railGrid is null && _stageRail.Parent is Control g)
        {
            _railGrid = g;
            g.SizeChanged += (_, _) => RebuildStageRail();   // 高度变化 → 重算点距（自适应缩放）
        }
        var stages = _controller.SessionStages;
        // 自适应：点距 = min(常规, 可用高/阶段数)，点数撑爆高度时整体等比缩小（不设下限）
        var avail = _railGrid?.Bounds.Height ?? 0;
        _dotPitch = avail > 0 && stages.Count > 0
            ? Math.Min(StagePitchBase, avail / stages.Count)
            : StagePitchBase;
        _dotBase = Math.Max(1, Math.Min(StageDotBase, _dotPitch * 0.45));

        _stageRail.Children.Clear();
        _stageDots.Clear();
        _dotScale.Clear();
        _dotScaleTarget.Clear();
        foreach (var st in stages)
        {
            var id = st.Id;
            var dot = new Avalonia.Controls.Shapes.Ellipse
            {
                Width = _dotBase,
                Height = _dotBase,
                Fill = StageDotDim,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var hit = new Border   // 命中区=点距（挤压后仍整列可点）
            {
                Height = _dotPitch,
                Width = 14,
                Background = Brushes.Transparent,
                Child = dot,
                Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
                Tag = id,
            };
            hit.PointerEntered += (_, _) => OnStageDotEnter(id);
            hit.PointerExited += (_, _) => OnStageDotExit();
            hit.PointerPressed += (_, e) =>
            {
                NavigateToStage(id);
                e.Handled = true;
            };
            _stageRail.Children.Add(hit);
            _stageDots[id] = dot;
            _dotScale[id] = 1;
            _dotScaleTarget[id] = 1;
        }
        UpdateStageDots();
    }

    /// <summary>
    /// 圆点视觉：默认 dim；当前定位 ×1.6 主色；悬停 ×1.9 亮色并挤压相邻点
    /// （±1 位 ×0.7、±2 位 ×0.85）。尺寸走短动画，颜色即时。
    /// </summary>
    private void UpdateStageDots()
    {
        var ordered = _stageDots.Keys.OrderBy(k => k).ToList();
        foreach (var (id, dot) in _stageDots)
        {
            var scale = 1.0;
            var brush = StageDotDim;
            if (id == _activeStageId)
            {
                scale = 1.6;
                brush = StageDotActive;
            }
            if (_hoverStageId != 0)
            {
                var dist = Math.Abs(ordered.IndexOf(id) - ordered.IndexOf(_hoverStageId));
                if (id == _hoverStageId)
                {
                    scale = 1.9;
                    brush = StageDotHover;
                }
                else if (dist == 1)
                {
                    scale = 0.7;   // 紧邻点被挤压
                }
                else if (dist == 2)
                {
                    scale = 0.85;
                }
            }
            _dotScaleTarget[id] = scale;
            dot.Fill = brush;
        }
        // 尺寸趋近动画：~16ms 步进、0.35 插值系数（≈150ms 收敛的弹性感）
        _dotAnim ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _dotAnim.Tick -= DotAnimTick;
        _dotAnim.Tick += DotAnimTick;
        _dotAnim.Start();
    }

    private void DotAnimTick(object? sender, EventArgs e)
    {
        var settled = true;
        foreach (var (id, dot) in _stageDots)
        {
            var target = _dotScaleTarget.GetValueOrDefault(id, 1);
            var cur = _dotScale.GetValueOrDefault(id, 1);
            if (Math.Abs(target - cur) > 0.02)
            {
                settled = false;
                cur += (target - cur) * 0.35;
            }
            else
            {
                cur = target;
            }
            _dotScale[id] = cur;
            dot.Width = dot.Height = Math.Max(0.5, _dotBase * cur);
        }
        if (settled)
        {
            _dotAnim!.Stop();
        }
    }

    private void OnStageDotEnter(int id)
    {
        _hoverStageId = id;
        _stageHideTimer?.Stop();
        UpdateStageDots();
        var stage = _controller.SessionStages.FirstOrDefault(s => s.Id == id);
        if (stage is not null)
        {
            ShowStageCard(stage, id);
        }
    }

    private void OnStageDotExit()
    {
        _hoverStageId = 0;
        UpdateStageDots();
        // 延时收起：用户从圆点滑向摘要卡时不闪收
        _stageHideTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        _stageHideTimer.Tick -= StageHideTick;
        _stageHideTimer.Tick += StageHideTick;
        _stageHideTimer.Stop();
        _stageHideTimer.Start();
    }

    private void StageHideTick(object? sender, EventArgs e)
    {
        _stageHideTimer!.Stop();
        HideStageCard();
    }

    private void HideStageCard()
    {
        if (_stageCard is not null)
        {
            _stageCard.IsVisible = false;
        }
    }

    /// <summary>在圆点右侧弹出阶段摘要卡（深色圆角卡片，y 随圆点位置，夹取在可视区内）。</summary>
    private void ShowStageCard(AgentBrook.Agent.Infrastructure.SessionStage stage, int id)
    {
        if (_stageCard is null || _stageCardTitle is null || _stageCardMeta is null || _stageCardText is null)
        {
            return;
        }
        _stageCardTitle.Text = stage.Title;
        _stageCardMeta.Text = stage.Closed ? $"阶段 {stage.Id}" : $"阶段 {stage.Id} · 进行中";
        _stageCardText.Text = stage.Closed && !string.IsNullOrWhiteSpace(stage.Summary)
            ? stage.Summary
            : "进行中（本阶段结束后自动生成摘要）";

        // 定位：圆点在外层 Grid 中的 Y 减去微偏，夹到 [4, Grid高-卡高-8]
        var railGrid = _stageRail?.Parent as Control;
        var hit = _stageRail?.Children.FirstOrDefault(c => c.Tag is int t && t == id);
        double y = 20;
        if (railGrid is not null && hit is not null)
        {
            var pt = hit.TranslatePoint(new Point(0, 0), railGrid);
            if (pt is { } p)
            {
                y = p.Y - 10;
            }
            var maxY = Math.Max(4, railGrid.Bounds.Height - 140);
            y = Math.Clamp(y, 4, maxY);
        }
        _stageCard.Margin = new Thickness(26, y, 0, 0);
        _stageCard.IsVisible = true;
    }

    /// <summary>最近一条用户气泡登记为阶段锚点（StageStarted 事件时刚发的那条即阶段起始消息）。</summary>
    private void AnchorLatestUserBubble(int stageId)
    {
        for (var i = _chatPanel!.Children.Count - 1; i >= 0; i--)
        {
            if (_chatPanel.Children[i] is Border b && b.Tag as string == "msg")
            {
                _stageAnchors[stageId] = b;
                return;
            }
        }
    }

    /// <summary>点击圆点：滚动到该阶段起始消息（顶部留 10dip 余量），并设为当前定位阶段。</summary>
    private void NavigateToStage(int stageId)
    {
        _activeStageId = stageId;
        UpdateStageDots();
        if (_stageAnchors.TryGetValue(stageId, out var anchor) && _chatPanel is not null && _chatScroll is not null)
        {
            var pt = anchor.TranslatePoint(new Point(0, 0), _chatPanel);
            if (pt is { } p)
            {
                _chatScroll.Offset = new Vector(0, Math.Max(0, p.Y - 10));
            }
        }
        // 锚点缺失（历史未回放/被裁剪）：仅更新定位态，不报错
    }

    /// <summary>手动滚动联动：取「顶部仍在屏上（或刚过顶 60dip 内）」的最靠后阶段锚点为当前阅读阶段。</summary>
    private void UpdateActiveStageFromScroll()
    {
        if (_stageAnchors.Count == 0 || _chatPanel is null || _chatScroll is null)
        {
            return;
        }
        var edge = _chatScroll.Offset.Y + 60;
        var best = 0;
        foreach (var (id, anchor) in _stageAnchors)
        {
            var pt = anchor.TranslatePoint(new Point(0, 0), _chatPanel);
            if (pt is { } p && p.Y <= edge && id > best)
            {
                best = id;
            }
        }
        if (best == 0 && _stageAnchors.Count > 0)
        {
            best = _stageAnchors.Keys.Min();   // 全部锚点都在顶上方：保持第一个阶段
        }
        if (best != 0 && best != _activeStageId)
        {
            _activeStageId = best;
            UpdateStageDots();
        }
    }

    private void ScrollToEnd()
    {
        TrimChatHistory();
        Dispatcher.UIThread.Post(() => _chatScroll?.ScrollToEnd(), DispatcherPriority.Background);
    }

    /// <summary>按角色构造对话记录条目（回放/滚动加载共用）：user 气泡、assistant 走 Markdown 渲染。
    /// 统一标记 Tag="history"：不计入直播裁剪上限（总量受会话记录窗口约束，有界）。</summary>
    private static bool IsImageFileType(string? fileType) =>
        fileType is not null && (fileType == "png" || fileType == "jpg" || fileType == "jpeg"
            || fileType == "gif" || fileType == "webp" || fileType == "bmp");

    /// <summary>附件文件行（图标 + 文件名；点击用系统默认程序打开）。</summary>
    private Control BuildAttachmentFileRow(string fileName, string filePath)
    {
        var row = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 6 };
        row.Children.Add(new TextBlock { Text = "📄", FontSize = 14 });
        var link = new Button
        {
            Content = fileName.Length > 40 ? fileName[..40] + "…" : fileName,
            FontSize = 12.5,
            Padding = new Thickness(4, 2),
            Background = Brushes.Transparent,
            Foreground = UiTheme.B(ThemeToken.AccentTextPale),
        };
        link.Click += (_, _) =>
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(filePath) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[ui] 打开附件失败：{ex.Message}");
            }
        };
        row.Children.Add(link);
        return row;
    }

    private Control BuildTranscriptItem(string role, string text, AgentBrook.Agent.Infrastructure.TaskArtifacts? artifacts = null)
    {
        if (role == "user")
        {
            var stack = new StackPanel { Spacing = 6 };
            // IM 附件（随 user 事件 artifacts 落 transcript）：图片自适应宽高内嵌，文件显示图标行
            if (artifacts is { Files.Count: > 0 } userFiles)
            {
                foreach (var f in userFiles.Files)
                {
                    if (IsImageFileType(f.FileType) && File.Exists(f.FilePath))
                    {
                        try
                        {
                            // 圆角用 Border 包裹（Image 无 CornerRadius 属性）
                            var image = new Border
                            {
                                Child = new Image
                                {
                                    Source = new Bitmap(f.FilePath),
                                    MaxWidth = 360, MaxHeight = 420,   // 自适应：等比缩放，不撑破气泡
                                    Stretch = Stretch.Uniform,
                                    HorizontalAlignment = HorizontalAlignment.Right,
                                },
                                CornerRadius = new CornerRadius(8),
                                ClipToBounds = true,
                                HorizontalAlignment = HorizontalAlignment.Right,
                            };
                            stack.Children.Add(image);
                            continue;
                        }
                        catch { /* 图片加载失败降级为文件行 */ }
                    }
                    stack.Children.Add(BuildAttachmentFileRow(f.FileName, f.FilePath));
                }
            }
            if (!string.IsNullOrWhiteSpace(text))
                stack.Children.Add(MarkdownView.Selectable(new SelectableTextBlock { Text = text, TextWrapping = TextWrapping.Wrap }));
            var item = new Border { Classes = { "userBubble" }, Child = stack, Tag = "history" };
            // 阶段锚点匹配：StartHint（开启该阶段的用户消息开头）对得上就登记定位锚点
            if (text.Trim() is { } t && t.Length > 0)
            {
                var stage = _controller.SessionStages
                    .FirstOrDefault(s => s.StartHint.Length > 0 && !_stageAnchors.ContainsKey(s.Id)
                        && t.StartsWith(s.StartHint, StringComparison.Ordinal));
                if (stage is not null)
                {
                    _stageAnchors[stage.Id] = item;
                }
            }
            return item;
        }
        Control render;
        try { render = MarkdownView.Render(text); }
        catch { render = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = UiTheme.B(ThemeToken.TextMain) }; }
        // 历史产物：assistant 气泡内追加同一产物卡（与实时展示同构）
        if (Views.ArtifactPanel.Build(artifacts) is { } card)
        {
            var stack = new StackPanel { Spacing = 2 };
            stack.Children.Add(render);
            stack.Children.Add(card);
            return new Border { Classes = { "assistantBubble" }, Child = stack, Tag = "history" };
        }
        return new Border { Classes = { "assistantBubble" }, Child = render, Tag = "history" };
    }

    /// <summary>回合结束时对账：会话记录新增的条数计入可视光标（新增条目都已在底部直播渲染）。</summary>
    private void SyncHistoryCursor()
    {
        if (!_controller.Ready)
        {
            return;
        }
        var total = _controller.TranscriptCount;
        if (total > _lastKnownTotal)
        {
            _visibleFromEnd += total - _lastKnownTotal;
            _lastKnownTotal = total;
            _historyExhausted = false;
        }
        else if (total < _lastKnownTotal)
        {
            // 总量回退（会话切换/清空兜底）：以新总数为基线，可见数收敛到不越界
            _lastKnownTotal = total;
            _visibleFromEnd = Math.Min(_visibleFromEnd, total);
        }
    }

    /// <summary>滚动到顶（留 24dip 余量）时增量加载更早的历史记录。</summary>
    private void OnChatScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        var sv = _chatScroll!;
        UpdateActiveStageFromScroll();   // 阶段游标跟随阅读位置（开销极小：锚点数量≈阶段数）
        if (_loadingOlderHistory || _historyExhausted)
        {
            return;
        }
        if (sv.Extent.Height <= sv.Viewport.Height)
        {
            return;   // 内容不足一屏，无滚动空间
        }
        if (sv.Offset.Y > 24)
        {
            return;
        }
        LoadOlderHistory();
    }

    /// <summary>向上滚动加载：取可视光标之前的一批记录插入聊天区顶部，并补偿滚动偏移保持视口不跳。</summary>
    private void LoadOlderHistory()
    {
        var total = _controller.TranscriptCount;
        var end = total - _visibleFromEnd;   // 最早一条未渲染记录的位置（从末尾计）
        if (end <= 0)
        {
            _historyExhausted = true;
            return;
        }
        var batch = _controller.GetTranscriptRange(_visibleFromEnd, Math.Min(40, end));
        if (batch.Count == 0)
        {
            _historyExhausted = true;
            return;
        }
        _loadingOlderHistory = true;
        try
        {
            var prevExtent = _chatScroll!.Extent.Height;
            for (var i = 0; i < batch.Count; i++)
            {
                _chatPanel!.Children.Insert(i, BuildTranscriptItem(batch[i].Role, batch[i].Text, batch[i].Artifacts));
            }
            _visibleFromEnd += batch.Count;
            if (end - batch.Count <= 0)
            {
                _historyExhausted = true;
                _chatPanel!.Children.Insert(0, new TextBlock
                {
                    Text = I18n.T("ui.history.all.loaded"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    FontSize = 12,
                    Margin = new Thickness(0, 4),
                    Foreground = UiTheme.B(ThemeToken.TextFaintDim),
                    Tag = "history",
                });
            }
            // 插入在顶部会把内容整体下推：把高度增量补偿进滚动偏移，视口停留在原内容上
            Dispatcher.UIThread.Post(() =>
            {
                var grew = _chatScroll!.Extent.Height - prevExtent;
                if (grew > 0)
                {
                    _chatScroll.Offset = _chatScroll.Offset.WithY(_chatScroll.Offset.Y + grew);
                }
                _loadingOlderHistory = false;
            }, DispatcherPriority.Background);
        }
        catch
        {
            _loadingOlderHistory = false;
        }
    }

    /// <summary>聊天历史裁剪：直播区控件树只进不出会让长会话/长驻进程累积大量视觉对象；
    /// 直播子节点超过上限时从最旧端移除（被裁的记录条目回到"未渲染"，滚动到顶可重新加载）；
    /// 回放/滚动加载的历史条目（Tag="history"）不计入、不裁剪；未决议卡片与活动思考行保留。</summary>
    private void TrimChatHistory()
    {
        const int MaxLiveChildren = 300;
        var children = _chatPanel!.Children;
        var liveCount = 0;
        foreach (var child in children)
        {
            if (child.Tag as string != "history")
            {
                liveCount++;
            }
        }
        var allowed = liveCount - MaxLiveChildren;
        if (allowed <= 0)
        {
            return;
        }
        List<Control>? remove = null;
        foreach (var child in children)
        {
            if (remove is not null && remove.Count >= allowed)
            {
                break;
            }
            if (child.Tag as string == "history")
            {
                continue;   // 历史条目保留
            }
            if (child is Border { Classes: var cls } && cls.Contains("card") && !cls.Contains("resolved"))
            {
                continue;   // 未决议卡片保留
            }
            if (ReferenceEquals(child, _thinkLine))
            {
                continue;   // 活动中的思考行保留
            }
            (remove ??= new List<Control>()).Add(child);
        }
        if (remove is not null)
        {
            foreach (var c in remove)
            {
                children.Remove(c);
                if (c.Tag as string == "msg")
                {
                    _visibleFromEnd = Math.Max(0, _visibleFromEnd - 1);
                }
            }
        }
    }

    // ───────────────────────── 状态条 ─────────────────────────
    private Popup? _modelPopup;
    private Popup? _fullPopup;

    /// <summary>在目标按钮下方弹出手写下拉面板；点外部自动关闭。</summary>
    private void ShowDropdown(Button target, StackPanel panel, ref Popup? store)
    {
        store?.IsOpen = false;
        var popup = new Popup
        {
            Placement = PlacementMode.BottomEdgeAlignedLeft,
            PlacementTarget = target,
            Child = new Border
            {
                Background = UiTheme.B(ThemeToken.BgControl),
                BorderBrush = UiTheme.B(ThemeToken.LineControl),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(4),
                MinWidth = 200,
                Child = panel,
            },
            IsLightDismissEnabled = true,
        };
        ((Panel)Content!).Children.Add(popup);
        store = popup;
        popup.IsOpen = true;
    }

    /// <summary>持久化供应商配置（多模态选择等即时生效，Agent.Core 侧 SaveProvidersAsync 负责写盘+热应用）。</summary>
    private async Task PersistProvidersAsync(string? activeProvider = null)
    {
        try
        {
            if (_controller.Ready)
                await _controller.SaveProvidersAsync(
                    _controller.Providers.ToList(), activeProvider ?? _controller.CurrentProvider);
        }
        catch { /* 持久化失败不阻断 UI 选择 */ }
    }

    /// <summary>选择多模态模型（空串=无）；与对话模型供应商无关，可跨供应商自由组合；全局唯一，清除其他供应商的选择。</summary>
    private void SelectMediaModel(AgentBrook.Agent.Infrastructure.ProviderConfig provider, string mediaModel)
    {
        foreach (var p in _controller.Providers)
        {
            p.ActiveMediaModel = p.Name == provider.Name ? mediaModel : "";
        }
        _ = PersistProvidersAsync();   // 激活供应商不变
        UpdateMediaChip();
    }

    /// <summary>同步输入区模型标签文字（Agent 未就绪时保持占位）。</summary>
    private void UpdateModelChip()
    {
        var chip = this.FindControl<TextBlock>("ModelChipText");
        if (chip is null)
        {
            return;
        }
        try
        {
            var model = _controller.Ready ? _controller.Agent!.CurrentModel : "";
            var provider = _controller.Providers.FirstOrDefault(p => p.Name == _controller.CurrentProvider);
            chip.Text = model.Length == 0
                ? I18n.T("ui.model")
                : provider?.DisplayNameOf(model) ?? model;
            // 显示名≠接口名时 tooltip 标注真实模型名（参数用）
            if (provider != null && provider.DisplayNameOf(model) != model)
            {
                ToolTip.SetTip(chip.Parent as Control, $"model = {model}");
            }
        }
        catch
        {
            chip.Text = I18n.T("ui.model");
        }
        UpdateMediaChip();
    }

    /// <summary>同步多模态芯片：显示已选 media_generate 模型（未选显示“🎬无”，无多模态模型时隐藏）。</summary>
    private void UpdateMediaChip()
    {
        var chip = this.FindControl<TextBlock>("MediaChipText");
        if (chip is null) return;
        try
        {
            var provider = _controller.Providers.FirstOrDefault(p => !string.IsNullOrEmpty(p.ActiveMediaModel));
            var mm = provider?.ActiveMediaModel ?? "";
            chip.Text = mm.Length == 0
                ? "多媒体: 无"
                : $"多媒体: {provider!.DisplayNameOf(mm)}";
            var hasAny = _controller.Providers.Any(p => p.Models.Any(m => !p.IsChatModel(m)));
            (chip.Parent?.Parent as Control)?.IsVisible = hasAny;
        }
        catch
        {
            chip.Text = "多媒体: 无";
        }
        ScheduleToolbarWidth();
    }

    /// <summary>
    /// 工具行宽度自适应：按内容测量所需宽度，超出当前窗口时自动加宽窗口
    /// （模型名/多模态文案过长时发送按钮不被挤出；缩窄下限由 Window.MinWidth 约束）。
    /// </summary>
    private void EnsureToolbarWidth()
    {
        var row = this.FindControl<Grid>("InputToolRow");
        var card = this.FindControl<Border>("InputCardBorder");
        if (row is null || card is null) return;
        row.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var chrome = Width - ClientSize.Width;   // 窗口非客户区（标题栏+边框）宽度
        var need = row.DesiredSize.Width
            + card.Padding.Left + card.Padding.Right   // 输入卡内边距 14+10
            + 24 + chrome;                             // 外层底栏边距 12×2 + 边框余量
        // 动态最小宽度：窗口不可缩到工具行内容以下（发送按钮不再被裁切）
        var screenCap = Screens.Primary?.WorkingArea.Width ?? 1920;
        var newMin = Math.Max(560, Math.Min(Math.Ceiling(need), screenCap));
        // 2px 死区：临界 1px 变化不改 MinWidth/Width，避免模型切换时的窗口抖动
        if (Math.Abs(newMin - MinWidth) > 2)
        {
            MinWidth = newMin;
        }
        if (need > Width + 2)
        {
            Width = Math.Ceiling(need);
        }
    }

    private DispatcherTimer? _toolbarWidthTimer;

    /// <summary>去抖重算工具行宽度：文案多次联动刷新（模型切换等）只触发一次测量/重排。</summary>
    private void ScheduleToolbarWidth()
    {
        if (_toolbarWidthTimer is null)
        {
            _toolbarWidthTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
            _toolbarWidthTimer.Tick += (_, _) =>
            {
                _toolbarWidthTimer.Stop();
                EnsureToolbarWidth();
            };
        }
        _toolbarWidthTimer.Stop();
        _toolbarWidthTimer.Start();
    }

    // ── 语音播报芯片（doc/Voice/07）：开关 + 状态 + 播报中五柱波形（气泡录音同款视觉语言）──

    private DispatcherTimer? _ttsWaveTimer;
    private Avalonia.Controls.Shapes.Rectangle[]? _ttsWaveBars;
    private int _ttsWaveTick;

    private void WireTtsChip()
    {
        var chip = this.FindControl<Button>("TtsChip");
        if (chip is null) return;
        chip.Click += (_, _) => OnTtsChipClick();
        _controller.Announcer.AnnounceActiveChanged += _ => Dispatcher.UIThread.Post(UpdateTtsChip);
        _controller.ReadyChanged += () => Dispatcher.UIThread.Post(UpdateTtsChip);
        UpdateTtsChip();
    }

    /// <summary>芯片状态刷新（纯图标）：插件未装→整颗隐藏；未装模型→半透明+光秃喇叭（点击=打开插件设置）；
    /// 开=喇叭+声波；关=光秃喇叭；播报链进行中→五柱波形动画。状态详情在 tooltip。</summary>
    private void UpdateTtsChip()
    {
        var chip = this.FindControl<Button>("TtsChip");
        if (chip is null) return;
        var state = _controller.Announcer.GetChipState(_controller.Agent);
        if (state is null)
        {
            chip.IsVisible = false;
            TtsWaveStop();
            return;
        }
        chip.IsVisible = true;
        var (ready, enabled) = state.Value;
        var active = _controller.Announcer.AnnounceActive;
        var iconOn = this.FindControl<PathIcon>("TtsIconOn");
        var iconOff = this.FindControl<PathIcon>("TtsIconOff");
        var bars = this.FindControl<StackPanel>("TtsBars");
        if (iconOn is not null) iconOn.IsVisible = !active && ready && enabled;
        if (iconOff is not null) iconOff.IsVisible = !active && (!ready || !enabled);
        if (bars is not null) bars.IsVisible = active;
        if (active) TtsWaveStart(); else TtsWaveStop();
        chip.Opacity = ready ? 1.0 : 0.55;
        ToolTip.SetTip(chip, active ? I18n.T("ui.tts.chip.playing")
            : !ready ? I18n.T("ui.tts.chip.tip.nomodel")
            : enabled ? I18n.T("ui.tts.chip.tip.on")
            : I18n.T("ui.tts.chip.tip.off"));
    }

    private PluginSettingsDialog? _ttsSettingsDialog;

    private void OnTtsChipClick()
    {
        var agent = _controller.Agent;
        if (agent is null) return;
        var state = _controller.Announcer.GetChipState(agent);
        if (state is null || !state.Value.Ready)
        {
            OpenTtsPluginSettings();   // 未装模型：点击 = 打开语音播报插件设置（引导安装）
            return;
        }
        var target = !state.Value.Enabled;
        agent.PluginManager?.TrySetPluginSetting("tts", "tts.auto_announce",
            System.Text.Json.JsonSerializer.SerializeToElement(target));
        UpdateTtsChip();
    }

    /// <summary>打开 tts 插件设置对话框（模态于主窗口；BubbleWindow.Plugins 同款模式）。</summary>
    private void OpenTtsPluginSettings()
    {
        var pm = _controller.Agent?.PluginManager;
        var contributor = pm?.GetSettingsContributor("tts");
        if (contributor is null) return;
        _ttsSettingsDialog?.Close();
        var dialog = new PluginSettingsDialog("tts", "tts", contributor, pm?.GetIconPath("tts"));
        dialog.Build();
        dialog.Closed += (_, _) => { if (_ttsSettingsDialog == dialog) _ttsSettingsDialog = null; };
        _ttsSettingsDialog = dialog;
        _ = dialog.ShowDialog(this);
    }

    /// <summary>播报中五柱动画：合成/播放无麦克风电平，用双频正弦自驱（气泡录音同款视觉语言）。</summary>
    private void TtsWaveStart()
    {
        if (_ttsWaveTimer is not null && _ttsWaveTimer.IsEnabled) return;
        _ttsWaveBars ??= this.FindControl<StackPanel>("TtsBars")?.Children.OfType<Avalonia.Controls.Shapes.Rectangle>().ToArray();
        if (_ttsWaveBars is null || _ttsWaveBars.Length == 0) return;
        foreach (var bar in _ttsWaveBars) bar.Height = 3;
        _ttsWaveTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _ttsWaveTick = 0;
        _ttsWaveTimer.Tick -= TtsWaveTick;
        _ttsWaveTimer.Tick += TtsWaveTick;
        _ttsWaveTimer.Start();
    }

    private void TtsWaveStop()
    {
        _ttsWaveTimer?.Stop();
        if (_ttsWaveBars is not null)
        {
            foreach (var bar in _ttsWaveBars) bar.Height = 3;
        }
    }

    private void TtsWaveTick(object? sender, EventArgs e)
    {
        if (_ttsWaveBars is null) return;
        _ttsWaveTick++;
        for (var i = 0; i < _ttsWaveBars.Length; i++)
        {
            // 双频叠加逐柱相位差：整排起伏+错落，模拟语音节奏（纯合成动画，无电平输入）
            var wave = Math.Sin(_ttsWaveTick * 0.35 + i * 1.7) * 0.55
                     + Math.Sin(_ttsWaveTick * 0.13 + i * 2.9) * 0.45;
            var mix = Math.Clamp(wave * 0.5 + 0.5, 0, 1);
            _ttsWaveBars[i].Height = 3 + 11 * mix;
        }
    }

    /// <summary>同步完全访问开关的琥珀/灰色视觉。</summary>
    /// <summary>刷新完全访问芯片：文字、颜色与 tooltip 随模式联动（所有切换入口都走这里）。</summary>
    public void UpdateFullAccessVisual()
    {
        var on = _controller.FullAccess;
        var brush = on ? UiTheme.B(ThemeToken.AmberText) : UiTheme.B(ThemeToken.TextTertiary);
        var text = this.FindControl<TextBlock>("FullAccessText");
        var icon = this.FindControl<PathIcon>("FullAccessIcon");
        if (text is not null)
        {
            text.Text = on ? I18n.T("ui.full.access") : I18n.T("ui.ask.every.time");   // 胶囊显示当前选中的模式
            text.Foreground = brush;
        }
        if (icon is not null)
        {
            icon.Foreground = brush;
        }
        var btn = this.FindControl<Button>("FullAccessBtn");
        if (btn is not null)
        {
            ToolTip.SetTip(btn, on
                ? I18n.T("ui.full.access.auto.approve.resets.on.restart.2")
                : I18n.T("ui.ask.every.time.confirm.before.running"));
        }
        ScheduleToolbarWidth();   // 模式文案长短不同，跟随自适应窗口宽度（去抖）
    }

    // 启动状态胶囊覆盖：显示「启动中 · …」/「就绪 · N 工具」，到期自动回落到回合状态
    private string? _pillOverride;
    private DispatcherTimer? _pillOverrideTimer;

    /// <summary>把启动日志行翻译成状态胶囊短文案（对话区不出现）。</summary>
    private void ShowStartupStatus(string line)
    {
        if (line.Contains('✖') || line.Contains("失败"))
        {
            return;   // 失败行由对话流展示，胶囊维持原状
        }
        if (line.StartsWith("就绪", StringComparison.Ordinal) || line.StartsWith("Ready", StringComparison.Ordinal))
        {
            var count = System.Text.RegularExpressions.Regex.Match(line, @"工具 (\d+)");
            ShowPillOverride(count.Success
                ? I18n.T("ui.ready.value.tools", count.Groups[1].Value)
                : I18n.T("ui.ready"), autoClearSeconds: 6);
        }
        else if (line.Contains("连接 MCP"))
        {
            ShowPillOverride(I18n.T("ui.starting.connecting.mcp"));
        }
        else if (line.Contains("恢复上次会话"))
        {
            ShowPillOverride(I18n.T("ui.starting.restoring.session"));
        }
        // 其余行（MCP 已连接、工具清单等）太细碎，不占用胶囊
    }

    private void ShowPillOverride(string text, int autoClearSeconds = 0)
    {
        _pillOverride = text;
        _pillOverrideTimer?.Stop();
        if (autoClearSeconds > 0)
        {
            _pillOverrideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(autoClearSeconds) };
            _pillOverrideTimer.Tick += (_, _) =>
            {
                _pillOverrideTimer!.Stop();
                _pillOverrideTimer = null;
                _pillOverride = null;
                SetStatus(_lastState, _lastDetail, _lastWithModel);   // 回落到回合状态
            };
            _pillOverrideTimer.Start();
        }
        SetStatus(_lastState, _lastDetail, _lastWithModel);
    }

    private void SetStatus(BrookRunState state, string? detail, bool withModel = false)
    {
        _lastState = state;
        _lastDetail = detail;
        _lastWithModel = withModel;
        UpdateSendStopVisual(state);
        var text = state switch
        {
            BrookRunState.Idle => withModel && _controller.Ready
                ? I18n.T("ui.idle.value", _controller.Agent!.CurrentModel)
                : _controller.Ready ? I18n.T("ui.idle") : I18n.T("ui.starting.2"),
            BrookRunState.Thinking => I18n.T("ui.thinking.2"),
            BrookRunState.CallingTool => I18n.T("ui.working"),
            BrookRunState.AwaitingApproval => I18n.T("ui.awaiting.approval"),
            BrookRunState.AwaitingUserAnswer => I18n.T("ui.awaiting.your.answer"),
            _ => I18n.T("ui.idle"),
        };
        if (_pillOverride is not null)
        {
            text = _pillOverride;   // 启动状态覆盖（如「就绪 · 26 工具」），到期自动恢复
        }
        _statusText!.Text = text;
        // 状态同步进窗口标题（如「Win-Brook 助手 · 干活中」）；空闲态标题不带模型名
        var titleText = _pillOverride ?? (state == BrookRunState.Idle
            ? (_controller.Ready ? I18n.T("ui.idle") : I18n.T("ui.starting.2"))
            : text);
        UpdateWindowTitle(titleText);
        UpdateModelChip();
        _statusPill!.Classes.Remove("pillBusy");
        _statusPill.Classes.Remove("pillWait");
        if (state is BrookRunState.Thinking or BrookRunState.CallingTool)
        {
            _statusPill.Classes.Add("pillBusy");
        }
        else if (state is BrookRunState.AwaitingApproval or BrookRunState.AwaitingUserAnswer)
        {
            _statusPill.Classes.Add("pillWait");
        }
    }

    private void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta)))
        {
            e.Handled = true;
            _ = SendInputAsync();
        }
        else if (e.Key == Key.Escape && _controller.Busy)
        {
            e.Handled = true;
            StopTurn();   // Esc 快捷打断当前回合
        }
        else if (IsPasteCombo(e) && TryMarkPasteAttempt())
        {
            // 兜底：如果隧道阶段被输入框默认粘贴吞掉，直接阶段再试一次。
            // 200ms 防抖避免隧道与直接阶段重复附加同一张图片（跨平台兼容）。
            Console.Error.WriteLine("[paste-direct] 在输入框直接阶段兜底粘贴");
            _ = TryAttachFromClipboardAsync();
        }
    }

    /// <summary>测试钩子：模拟一次 Ctrl/Cmd+V 按键路由事件（tunnel + handledEventsToo 全链路）。</summary>
    public void RaisePasteKeyEvent()
    {
        var args = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.V, KeyModifiers = KeyModifiers.Control };
        Console.Error.WriteLine("[paste-tunnel] 模拟按键路由事件");
        RaiseEvent(args);
    }

    /// <summary>
    /// 隧道阶段拦截 Ctrl/Cmd+V 与 Ctrl/Cmd+Enter：必须用 Tunnel——输入框的类处理（粘贴/回车换行）
    /// 会把按键标记为已处理，冒泡阶段到达窗口时事件已被吞掉（图片粘贴和 Ctrl+Enter 发送失效的根因）。
    /// 剪贴板有图片/文件时异步转附件；纯文本时不做任何事，输入框默认粘贴不受影响。
    /// </summary>
    private void OnInputKeyDownTunnel(object? sender, KeyEventArgs e)
    {
        // @ 提记弹层打开时优先消费导航/选中键（隧道阶段拦截，避免被输入框类处理如回车换行抢走）
        if (_mentionPopup is { IsOpen: true } && HandleMentionKey(e))
        {
            e.Handled = true;
            return;
        }
        if (IsPasteCombo(e) && TryMarkPasteAttempt())
        {
            Console.Error.WriteLine("[paste-tunnel] 拦截到 Ctrl/Cmd+V");
            _ = TryAttachFromClipboardAsync();
        }
        else if (e.Key == Key.Enter && (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta)))
        {
            e.Handled = true;
            _ = SendInputAsync();
        }
    }

    private static bool IsPasteCombo(KeyEventArgs e)
        => e.Key == Key.V && (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta));

    private bool TryMarkPasteAttempt()
    {
        var now = DateTime.Now;
        if ((now - _lastPasteAttempt).TotalMilliseconds < 200)
        {
            return false;
        }
        _lastPasteAttempt = now;
        return true;
    }

    private readonly Dictionary<string, A2AAvatar> _mentionAvatars = new(StringComparer.Ordinal);

    private A2AAvatar MentionAvatar(LanPeerInfo peer)
    {
        if (!_mentionAvatars.TryGetValue(peer.NodeId, out var avatar))
            _mentionAvatars[peer.NodeId] = avatar = new A2AAvatar();
        avatar.Update(peer.Look, peer.Portrait);
        return avatar;
    }

    // ───────────────────────── 输入框 @ 提记（呼出已配对 Helper） ─────────────────────────
    /// <summary>文本/光标变化后重算提记弹层：光标处于活跃 @/# 记号中则按触发符构建列表（@=Helper、#=群组）并弹出，否则收起。</summary>
    private void UpdateMentionPopup()
    {
        if (_inputBox is null || _mentionPopup is null || _mentionList is null)
        {
            return;
        }
        var text = _inputBox.Text ?? "";
        var caret = _inputBox.CaretIndex;
        var start = FindMentionStart(text, caret);
        if (start < 0)
        {
            CloseMentionPopup();
            return;
        }

        var filter = text[(start + 1)..caret];
        var items = new List<MentionItem>();
        switch (text[start])
        {
            case '@':
                if (filter.Length == 0 || "全部".StartsWith(filter, StringComparison.OrdinalIgnoreCase))
                {
                    items.Add(new MentionItem("@全部", "@全部", "📣", MentionItemKind.All, Online: true, "所有 Helper"));
                }
                items.AddRange(A2AAgentTools.GetMentionablePeers()
                    .Where(p => p.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(p => p.Online)
                    .Select(p => new MentionItem($"@{p.Name}", $"@{p.Name}", "", MentionItemKind.Peer, p.Online, p.Online ? "在线" : "离线", MentionAvatar(p.Info))));
                break;

            case '#':
                items.AddRange(A2AAgentTools.GetGroups()
                    .Where(g => g.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                    .Select(g => new MentionItem($"#{g.Name}", $"#{g.Name}", "👥", MentionItemKind.Group, Online: true, $"{g.MemberCount} 人")));
                break;
        }
        if (items.Count == 0)
        {
            CloseMentionPopup();
            return;
        }

        _mentionStart = start;
        _mentionList.ItemsSource = items;
        _mentionList.SelectedIndex = 0;
        if (!_mentionPopup.IsOpen)
        {
            _mentionPopup.Open();
        }
    }

    /// <summary>从光标向前找活跃记号起点：@ 或 # 与光标之间无空白（限 25 字符）即有效，
    /// 允许直接跟在文字后（如「你好@」）；找不到返回 -1。</summary>
    private static int FindMentionStart(string text, int caret)
    {
        var end = Math.Min(caret, text.Length);
        for (var i = end - 1; i >= 0; i--)
        {
            var ch = text[i];
            if (ch is '@' or '#')
            {
                return end - i <= 25 ? i : -1;
            }
            if (char.IsWhiteSpace(ch))
            {
                return -1;
            }
        }
        return -1;
    }

    /// <summary>弹层打开时的按键路由：↑↓ 选择、Enter/空格/Tab 选中插入、Esc 关闭。返回 true 表示已消费该键。</summary>
    private bool HandleMentionKey(KeyEventArgs e)
    {
        if (_mentionList is null)
        {
            return false;
        }
        switch (e.Key)
        {
            case Key.Up:
                MoveMentionSelection(-1);
                return true;
            case Key.Down:
                MoveMentionSelection(1);
                return true;
            case Key.Enter when !e.KeyModifiers.HasFlag(KeyModifiers.Control)
                             && !e.KeyModifiers.HasFlag(KeyModifiers.Meta):
                AcceptMention();   // Ctrl/Cmd+Enter 不拦截：照常走发送
                return true;
            case Key.Space or Key.Tab:
                AcceptMention();
                return true;
            case Key.Escape:
                CloseMentionPopup();
                return true;
            default:
                return false;
        }
    }

    private void MoveMentionSelection(int delta)
    {
        if (_mentionList is null || _mentionList.ItemCount == 0)
        {
            return;
        }
        var next = Math.Max(0, Math.Min(_mentionList.ItemCount - 1, _mentionList.SelectedIndex + delta));
        _mentionList.SelectedIndex = next;
        _mentionList.ScrollIntoView(next);
    }

    /// <summary>选中项写回输入框：替换活跃 @ 记号段为「@名称 」，光标落在其后，弹层收起。
    /// 「@名称」正是系统提示词约定的大模型路由指令（a2a_send_message / a2a_send_all）。</summary>
    private void AcceptMention()
    {
        if (_inputBox is null || _mentionList?.SelectedItem is not MentionItem item || _mentionStart < 0)
        {
            return;
        }
        var text = _inputBox.Text ?? "";
        var caret = Math.Min(_inputBox.CaretIndex, text.Length);
        var head = text[.._mentionStart] + item.InsertText + " ";
        var tail = text[caret..];
        _suppressMentionUpdate = true;
        try
        {
            _inputBox.Text = head + tail;
            _inputBox.CaretIndex = head.Length;
        }
        finally
        {
            _suppressMentionUpdate = false;
        }
        CloseMentionPopup();
    }

    private void CloseMentionPopup()
    {
        _mentionStart = -1;
        if (_mentionPopup is { IsOpen: true })
        {
            _mentionPopup.Close();
        }
    }

    /// <summary>点击弹层项直接选中并插入。</summary>
    private void OnMentionListTapped(object? sender, TappedEventArgs e)
    {
        if (_mentionList is null || e.Source is not Visual visual)
        {
            return;
        }
        var el = visual;
        while (el is not null && el is not ListBoxItem)
        {
            el = el.GetVisualParent();
        }
        if (el is ListBoxItem { DataContext: MentionItem item })
        {
            if (_mentionList.SelectedItem != item)
            {
                _mentionList.SelectedItem = item;
            }
            AcceptMention();
        }
    }

    // ───────────────────────── 附件 ─────────────────────────
    private sealed record PendingAttachment(string SourcePath, string DisplayName, bool IsImage);
    private sealed record SentAttachment(string AbsPath, string RelPath, bool IsImage, string Name);
    private readonly List<PendingAttachment> _attachments = new();
    private List<SentAttachment> _bubbleAttachments = new();

    private static bool IsImageFile(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp";

    /// <summary>剪贴板转附件：优先文件（Finder 复制），其次图片位图（多格式回退 + 平台兜底）。</summary>
    private async Task TryAttachFromClipboardAsync()
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null)
            {
                Console.Error.WriteLine("[paste] ✖ Clipboard 为空");
                return;
            }
            var files = await clipboard.TryGetFilesAsync();
            Console.Error.WriteLine($"[paste] TryGetFilesAsync → {(files is null ? "null" : files.Count() + " 个文件")}");
            if (files is not null)
            {
                var added = false;
                foreach (var f in files)
                {
                    var p = f.Path.LocalPath;
                    if (File.Exists(p))
                    {
                        Console.Error.WriteLine($"[paste] 添加文件附件：{p}");
                        AddAttachment(p);
                        added = true;
                    }
                }
                if (added)
                {
                    return;
                }
            }
            var bmp = await clipboard.TryGetBitmapAsync();
            Console.Error.WriteLine($"[paste] TryGetBitmapAsync → {(bmp is not null ? "已读到位图" : "null")}");
            if (bmp is not null)
            {
                var tmp = Path.Combine(Path.GetTempPath(), $"clip-{DateTime.Now:yyyyMMdd-HHmmss}.png");
                try
                {
                    bmp.Save(tmp);
                    Console.Error.WriteLine($"[paste] 已保存 {tmp} ({new FileInfo(tmp).Length}B)");
                }
                catch (Exception saveEx)
                {
                    Console.Error.WriteLine($"[paste] ✖ Save 失败：{saveEx.Message}");
                }
                AddAttachment(tmp);
                return;
            }
            else
            {
                // 剪贴板含文本时直接交给输入框默认粘贴：
                // 平台兜底要起子进程（PowerShell/osascript），纯文本场景绝不能走到，否则 UI 卡 1~4 秒
                var clipText = await clipboard.TryGetTextAsync();
                if (!string.IsNullOrEmpty(clipText))
                {
                    return;
                }
                // 平台兜底：TryGetBitmapAsync 读不到的剪贴板位图（截图工具/聊天软件只放 DIB/TIFF/PNGf 的场景），
                // macOS 经 osascript 写出 PNGf；Windows 经 PowerShell 读位图。
                // 子进程在线程池等待，不阻塞 UI 线程。
                Console.Error.WriteLine("[paste] 进入平台兜底读取剪贴板图片");
                var tmp = Path.Combine(Path.GetTempPath(), $"clip-{Guid.NewGuid():N}.png");
                await Task.Run(() =>
                {
                    if (OperatingSystem.IsMacOS())
                    {
                        var script =
                            "set pngData to (the clipboard as «class PNGf»)\n" +
                            $"set f to open for access POSIX file \"{tmp}\" with write permission\n" +
                            "set eof f to 0\n" +
                            "write pngData to f\n" +
                            "close access f";
                        var psi = new System.Diagnostics.ProcessStartInfo("/usr/bin/osascript", $"-e \"{script.Replace("\"", "\\\"")}\"")
                        {
                            CreateNoWindow = true,
                            UseShellExecute = false,
                        };
                        using var p = System.Diagnostics.Process.Start(psi);
                        p?.WaitForExit(4000);
                    }
                    else if (OperatingSystem.IsWindows())
                    {
                        var script =
                            "Add-Type -AssemblyName System.Windows.Forms; " +
                            "Add-Type -AssemblyName System.Drawing; " +
                            "$i = [System.Windows.Forms.Clipboard]::GetImage(); " +
                            "$i.Save('" + tmp + "', [System.Drawing.Imaging.ImageFormat]::Png)";
                        var psi = new System.Diagnostics.ProcessStartInfo("powershell", "-NoProfile -ExecutionPolicy Bypass -Command \"" + script + "\"")
                        {
                            CreateNoWindow = true,
                            UseShellExecute = false,
                        };
                        using var p = System.Diagnostics.Process.Start(psi);
                        p?.WaitForExit(4000);
                    }
                });
                if (File.Exists(tmp) && new FileInfo(tmp).Length > 0)
                {
                    Console.Error.WriteLine("[paste] 平台兜底已读取图片");
                    AddAttachment(tmp);
                }
                else
                {
                    Console.Error.WriteLine("[paste] 平台兜底未读到图片");
                    try { File.Delete(tmp); } catch { }
                }
            }
        }
        catch (Exception ex)
        {
            // 剪贴板读取失败时静默：不影响默认粘贴行为
            Console.Error.WriteLine($"[paste] ✖ 剪贴板读取异常：{ex.Message}");
        }
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        if (e.DataTransfer.Formats.Contains(DataFormat.File))
        {
            e.DragEffects = DragDropEffects.Copy;
        }
        else
        {
            e.DragEffects = DragDropEffects.None;
        }
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        if (!e.DataTransfer.Formats.Contains(DataFormat.File))
        {
            return;
        }
        var files = e.DataTransfer.TryGetFiles();
        if (files is null)
        {
            return;
        }
        foreach (var file in files.OfType<Avalonia.Platform.Storage.IStorageFile>())
        {
            AddAttachment(file.Path.LocalPath);
        }
    }

    /// <summary>文件选择器添加附件。</summary>
    private async Task PickFilesAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = I18n.T("ui.add.attachments"),
            AllowMultiple = true,
        });
        foreach (var f in files)
        {
            AddAttachment(f.Path.LocalPath);
        }
    }

    private void AddAttachment(string path)
    {
        if (_attachments.Count >= 8 || !File.Exists(path))
        {
            return;
        }
        _attachments.Add(new PendingAttachment(path, Path.GetFileName(path), IsImageFile(path)));
        RenderAttachmentBar();
    }

    /// <summary>由气泡拖入文件时调用：确保窗口可见并批量加入附件。</summary>
    public void AddAttachmentFromDrop(IEnumerable<string> paths)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsVisible)
            {
                Show();
            }
            Activate();
            foreach (var path in paths)
            {
                AddAttachment(path);
            }
        });
    }

    /// <summary>重建附件预览条（图片缩略 + 名称 + 移除）。</summary>
    private void RenderAttachmentBar()
    {
        var bar = this.FindControl<WrapPanel>("AttachmentBar");
        if (bar is null)
        {
            return;
        }
        bar.Children.Clear();
        bar.IsVisible = _attachments.Count > 0;
        foreach (var att in _attachments)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            if (att.IsImage && File.Exists(att.SourcePath))
            {
                try
                {
                    row.Children.Add(new Image
                    {
                        Source = new Bitmap(att.SourcePath),
                        Width = 32,
                        Height = 32,
                    });
                }
                catch { }
            }
            row.Children.Add(new TextBlock
            {
                Text = Cut(att.DisplayName, 20),
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 12.5,
                Foreground = UiTheme.B(ThemeToken.TextChoice),
            });
            var close = new Button
            {
                Content = "×",
                Classes = { "toolChip" },
                Padding = new Thickness(4, 0),
                FontSize = 13,
                Foreground = UiTheme.B(ThemeToken.TextTertiary),
            };
            var attRef = att;
            close.Click += (_, _) =>
            {
                _attachments.Remove(attRef);
                RenderAttachmentBar();
            };
            row.Children.Add(close);
            // WrapPanel 无 Spacing：右/下 6px Margin 模拟原间距（换行后行距同样成立）
            bar.Children.Add(new Border { Classes = { "attachChip" }, Child = row, Margin = new Thickness(0, 0, 6, 6) });
        }
    }

    /// <summary>把待发附件复制到工作区 attachments/，返回引用信息并清空待发列表。</summary>
    private List<SentAttachment> SaveAttachmentsToWorkspace()
    {
        var result = new List<SentAttachment>();
        var wsRoot = _controller.Agent?.WorkspaceRoot;
        if (string.IsNullOrEmpty(wsRoot))
        {
            _attachments.Clear();
            RenderAttachmentBar();
            return result;
        }
        var dir = Path.Combine(wsRoot, "attachments");
        Directory.CreateDirectory(dir);
        foreach (var a in _attachments)
        {
            try
            {
                var stored = $"{DateTime.Now:MMdd-HHmmss}-{a.DisplayName}";
                var dest = Path.Combine(dir, stored);
                File.Copy(a.SourcePath, dest, true);
                result.Add(new SentAttachment(dest, $"attachments/{stored}", a.IsImage, a.DisplayName));
            }
            catch { }
        }
        _attachments.Clear();
        RenderAttachmentBar();
        return result;
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        // 点关闭 = 隐藏（气泡仍常驻；退出走气泡右键菜单）；系统退出请求（App 已判定空闲）放行真正关闭
        if (App.IsQuitting)
        {
            base.OnClosing(e);
            return;
        }
        e.Cancel = true;
        Hide();
        base.OnClosing(e);
    }
}
