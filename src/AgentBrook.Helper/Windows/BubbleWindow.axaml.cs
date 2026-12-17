using AgentBrook.Helper.Support;
using AgentBrook.Helper.Core;
using AgentBrook.Helper.Views;
using AgentBrook.Agent;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Controls.Shapes;
using Avalonia.Threading;
using Avalonia.Platform.Storage;

namespace AgentBrook.Helper.Windows;

/// <summary>
/// Siri 式悬浮气泡（应用默认形态）：
/// · 按住拖动 → 移动气泡位置（系统级原生拖拽，与光标严格 1:1）
/// · 双击 → 打开对话窗体
/// · 右键 → 菜单（打开对话 / 切换模型 / 退出）
///
/// 功能区拆分（同为 partial BubbleWindow，私有成员跨文件共享）：
///   BubbleWindow.Orbit.cs       工具/子Agent 轨道图标
///   BubbleWindow.Feed.cs        过程说明滚动卡（主窗口非活动时显示模型的说明/反馈文本）
///   BubbleWindow.Toast.cs       提示卡（问候/审批/提问）
///   BubbleWindow.Positioning.cs 布局常量、位置持久化、macOS 紧凑模式、圆心换算
///   BubbleWindow.Dock.cs        磁吸贴边半隐 / 悬停滑出
///   BubbleWindow.Visual.cs      状态→外观、齿轮自转、路径旋转
///   BubbleWindow.Init.cs        启动初始化等待环（绕圆进度/悬停提示/交互门卫）
///   BubbleWindow.Peers.cs       伙伴气泡桥接（圆心/展开边界/交互区）
///   BubbleWindow.HitRegion.cs   Windows 透明区域点击穿透（P/Invoke）
/// </summary>
public partial class BubbleWindow : Window
{
    private readonly AssistantController _controller;
    private readonly Ellipse _glowOuter;
    private readonly Ellipse _body;
    private readonly Ellipse _workOverlay;
    // 中心图标用 Path（形状）：PathIcon 在 Avalonia 12 下无视旋转中心（实测绕 0,0 转），齿轮自转会偏轴
    private readonly Avalonia.Controls.Shapes.Path _bubbleIcon;
    private readonly Canvas _orbitLayer;
    private readonly StackPanel _toastPanel;
    private readonly StackPanel _bottomStack;   // 气泡下方内容栈（过程滚动卡 + 提示卡），偏移/命中区以它为准
    private DateTime _lastPressTime = DateTime.MinValue;

    /// <summary>伙伴气泡：局域网在线已配对 Helper 头像（状态/布局/动画见 LanPeerBubbles.cs）。</summary>
    private readonly LanPeerBubbleController _peerBubbles;
    private readonly Canvas _peerLayer;

    public BubbleWindow()
    {
        InitializeComponent();
        _controller = App.Controller;

        // 统一用 FindControl 获取控件（不依赖 x:Name 生成字段）
        _glowOuter = this.FindControl<Ellipse>("GlowOuter")!;
        _body = this.FindControl<Ellipse>("Body")!;
        _workOverlay = this.FindControl<Ellipse>("WorkOverlay")!;
        _bubbleIcon = this.FindControl<Avalonia.Controls.Shapes.Path>("BubbleIcon")!;
        _orbitLayer = this.FindControl<Canvas>("OrbitLayer")!;
        _toastPanel = this.FindControl<StackPanel>("ToastPanel")!;
        _bottomStack = this.FindControl<StackPanel>("BottomStack")!;
        _root = this.FindControl<Panel>("Root")!;   // 语音长按判定（Voice partial）与拖拽共用
        var root = _root;
        _peerLayer = this.FindControl<Canvas>("PeerLayer")!;
        _peerLayer.RenderTransform = _peerShift;

        // 磁吸贴边：把 XAML 的纯缩放变换升级为「缩放+平移」组合，平移量由贴边逻辑驱动
        // （Root 与 OrbitLayer 必须同步平移，轨道图标才能跟着气泡一起半隐/滑出；
        //   Root 缩放 0.72=本体缩小20%，轨道图标维持 0.9）
        root.RenderTransform = new TransformGroup
        {
            Children = { new ScaleTransform(0.72, 0.72), _rootShift },
        };
        _orbitLayer.RenderTransform = new TransformGroup
        {
            Children = { new ScaleTransform(0.9, 0.9), _orbitShift },
        };

        // 不抢占焦点：气泡被点击时不会把其他应用切到后台
        ShowActivated = false;

        // 拖入文件到气泡 → 自动打开对话窗并加入附件
        DragDrop.SetAllowDrop(this, true);
        DragDrop.AddDragOverHandler(this, OnDragOver);
        DragDrop.AddDropHandler(this, OnDrop);

        _controller.StateChanged += OnStateChanged;
        _controller.RemoteStateChanged += (state, detail) => Dispatcher.UIThread.Post(() => SetState(state, detail));
        _controller.RemoteEventRaised += OnControllerEvent;   // 远程工具调用同样进轨道图标
        _controller.ReadyChanged += () => Dispatcher.UIThread.Post(
            () => SetState(BrookRunState.Idle, null));
        _controller.EventRaised += OnControllerEvent;   // 工具/子Agent 轨道图标的数据源

        Opened += (_, _) =>
        {
            PlaceBubble();
            ApplyIdentityUi();
            Dispatcher.UIThread.Post(() =>
            {
                UpdateWindowLayoutMode();
                UpdateClickThroughRegion();
            }, DispatcherPriority.Background);
        }; 
        RefreshPluginOrbit();   // 窗口打开（布局尺寸就绪）后重算上半圈图标位置  // Opened 在 Show 后确定触发

        ScalingChanged += (_, _) =>
            Dispatcher.UIThread.Post(UpdateClickThroughRegion, DispatcherPriority.Background);

        root.PointerEntered += (_, _) =>
        {
            _collapseTimer?.Stop();   // 再次进入：取消待执行的收回
            SetDockExpanded(true);    // 磁吸贴边：鼠标滑过滑入屏内全部可见
        };
        root.PointerExited += (_, _) => ScheduleDockCollapse();

        // 伙伴气泡：主球与头像区域视为同一交互区，在两者间移动不会误收拢
        _peerBubbles = new LanPeerBubbleController(_peerLayer, PeerCenter, PeerExpandBounds,
            IsPointerInPeerZone, App.A2A.Controller);
        _peerBubbles.FootprintChanged += () =>
        {
            UpdateToastOffset();
            EnsureAutoHeight();
            UpdateWindowLayoutMode();
            UpdateClickThroughRegion();
        };
        _peerBubbles.PeerClicked += nodeId => App.ShowA2AWindow(nodeId);
        root.PointerEntered += (_, _) => RefreshPluginOrbit();   // 进入气泡刷新（启停/装卸后同步）
        RefreshPluginOrbit();   // 上半圈：已启用插件图标（启动即刷新）
        _peerBubbles.MoreClicked += () => App.ShowA2AWindow();
        _peerBubbles.DragRequested += e =>
        {
            try
            {
                StartBubbleDrag(e);
            }
            catch
            {
                // 拖动不可用时忽略，不影响头像交互
            }
        };
        root.PointerEntered += (_, _) => _peerBubbles.OnPointerEntered(false, false);
        root.PointerExited += (_, _) => _peerBubbles.OnPointerExited();
        _peerLayer.PointerEntered += (_, e) =>
        {
            _collapseTimer?.Stop();
            _peerBubbles.OnPointerEntered(true, e.GetCurrentPoint(_peerLayer).Properties.IsLeftButtonPressed);
        };
        _peerLayer.PointerExited += (_, _) =>
        {
            _peerBubbles.OnPointerExited();
            ScheduleDockCollapse();
        };
        Closed += (_, _) => _peerBubbles.Dispose();

        // 气泡下方内容（过程卡/提示卡）加入后 Bounds 才在布局完成时生效；逐次布局监听，尺寸变化即刷新命中区
        // （否则 Windows 上 SetWindowRgn 会把新卡片裁成只剩一条边框）
        _bottomStack.LayoutUpdated += (_, _) =>
        {
            if (_bottomStack.Bounds != _lastBottomBounds)
            {
                _lastBottomBounds = _bottomStack.Bounds;
                UpdateClickThroughRegion();
            }
        };

        root.ContextRequested += (_, e) =>
        {
            if (_initializing)
            {
                e.Handled = true;   // 初始化中右键菜单不可用（Init.cs 门卫）
                return;
            }
            var openItem = new MenuItem { Header = I18n.T("ui.open.chat") };
            var modelItem = new MenuItem { Header = I18n.T("ui.switch.model") };
            var settingsItem = new MenuItem { Header = I18n.T("ui.open.settings") };
            var exitItem = new MenuItem { Header = I18n.T("ui.quit.value", AssistantIdentity.Current) };

            openItem.Click += (_, _) => _controller.ShowConversation();
            modelItem.Click += (_, _) => _controller.CycleModel();
            settingsItem.Click += (_, _) =>
            {
                SettingsWindow.ShowSingle();
            };
            exitItem.Click += (_, _) => _controller.Shutdown();

            var appearance = new MenuItem { Header = I18n.T("wardrobe.title") };
            appearance.Click += (_, _) => SettingsWindow.ShowSingle().OpenWardrobe();
            var menu = new ContextMenu
            {
                Items = { openItem, modelItem, appearance, settingsItem, new Separator(), exitItem },
            };
            menu.Open(this);
            e.Handled = true;
        };

        InitStartupGate();   // 初始化等待环订阅 + 交互门卫状态（见 BubbleWindow.Init.cs）
        InitMascot();
        InitFeed();          // 处理过程滚动卡（见 BubbleWindow.Feed.cs）
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    // ───────────────────────── 按住拖动 / 双击开窗 / 长按语音（doc/Voice/06） ─────────────────────────
    private PixelPoint? _dragStart;

    private void StartBubbleDrag(PointerPressedEventArgs e)
    {
        _dragStart = Position;
        StopDockSlide();
        BeginMoveDrag(e);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        _dragStart = null;
        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        var now = DateTime.Now;
        var isDouble = e.ClickCount >= 2 || (now - _lastPressTime).TotalMilliseconds < 350;
        _lastPressTime = now;

        if (isDouble && !_initializing)
        {
            // 双击：打开对话窗体（不启动拖拽）；初始化期间屏蔽（Init.cs）——落回下方拖拽路径，移动仍可拖动
            _controller.ShowConversation();
            VoicePressEnded();   // 清理挂起的长按判定
            return;
        }

        // 气泡主体按下：先挂 450ms 长按判定——立即移动=拖拽气泡，按住未动=进入语音
        if (VoicePressOnBody(e))
        {
            VoicePressStarted(e, point.Position);
            return;
        }

        // 非本体（插件图标/伙伴层等）：保留旧的立即原生拖拽行为
        StartBubbleDrag(e);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (VoiceRelease(e))
        {
            return;   // 录音收尾：转写填输入框，不做磁吸/存位
        }
        VoicePressEnded();         // 未进语音：清理挂起的长按判定
        var start = _dragStart;
        _dragStart = null;
        if (start is null || start.Value == Position) return;
        ApplyEdgeMagnet();
        EnsureAutoHeight();        // 拖动结束：拖动期间若高度被固定则恢复自适应
        _peerBubbles.Relayout();   // 位置变化后按新屏幕边界重算展开布局
        SavePosition();      // 拖动结束：记录贴边后的位置
    }

    private void OnMenuOpenChat(object? sender, RoutedEventArgs e) => _controller.ShowConversation();
    private void OnMenuCycleModel(object? sender, RoutedEventArgs e) => _controller.CycleModel();
    private void OnMenuExit(object? sender, RoutedEventArgs e) => _controller.Shutdown();

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        if (_initializing)
        {
            e.DragEffects = DragDropEffects.None;   // 初始化中文件拖入无效（落盘会开对话窗，未就绪）
            return;
        }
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
        if (_initializing || !e.DataTransfer.Formats.Contains(DataFormat.File))
        {
            return;
        }
        var files = e.DataTransfer.TryGetFiles();
        if (files is null)
        {
            return;
        }
        var paths = files.OfType<IStorageFile>().Select(f => f.Path.LocalPath).ToList();
        if (paths.Count == 0)
        {
            return;
        }
        _controller.ShowConversation();
        _controller.ConversationWindow?.AddAttachmentFromDrop(paths);
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        // 气泡窗口不允许被关闭（退出走右键菜单）；系统退出请求（关机/Cmd+Q，App 已判定空闲）放行
        SavePosition();   // 退出前记录位置
        if (App.IsQuitting)
        {
            base.OnClosing(e);
            return;
        }
        e.Cancel = true;
        base.OnClosing(e);
    }

    /// <summary>把个性化设置（名字/图标）应用到气泡。</summary>
    public void ApplyIdentityUi()
    {
        Title = AssistantIdentity.Current;   // 气泡标题=助手名
        if (this.TryFindResource(AssistantIdentity.BubbleIcon, out var geo) && geo is StreamGeometry g)
        {
            _bubbleIcon.Data = g;
        }
    }
}
