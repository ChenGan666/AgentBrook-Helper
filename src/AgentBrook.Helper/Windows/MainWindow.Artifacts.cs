using AgentBrook.Agent;
using AgentBrook.Agent.Infrastructure;
using AgentBrook.Helper.Support;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace AgentBrook.Helper.Windows;

/// <summary>
/// 右侧「任务产物」独立浮窗的宿主接线（纯新增功能，既有方法零改动）：
/// 顶栏切换按钮（ArtifactsBtn，激活态点亮）控制一个无边框独立窗口（ArtifactsPanelWindow），
/// 面板贴主窗口右缘外侧、同高跟随 —— 主窗口会话界面不挤压、布局零变化。
/// 数据源 = Controller.GetSessionArtifacts()（全量转写镜像按任务目录聚合，同路径文件取最新记录）。
/// 全部接线以追加订阅完成：ReadyChanged / SessionsChanged / SessionReloaded / EventRaised(ArtifactsReady) /
/// I18n.LanguageChanged / 本窗口 PropertyChanged+PositionChanged+ScalingChanged（跟随与显隐联动）。
/// 面板开合状态经 UiPrefs 持久化（chat-ui.json）。
/// </summary>
public partial class MainWindow
{
    private bool _artifactsPanelOpen;          // 用户期望的开合状态（默认收起，启动不恢复）
    private ArtifactsPanelWindow? _artifactsWindow;
    private Button? _artifactsBtn;
    private bool _artifactsActivationRestorePending;   // Windows：面板被点激活，等这次点击的指针抬起后再把激活还给主窗口

    /// <summary>ctor 调用：挂按钮与全部追加订阅。面板默认收起（不做开合持久化：每次启动一律收起）。</summary>
    private void InitArtifactsPanel()
    {
        _artifactsBtn = this.FindControl<Button>("ArtifactsBtn");
        if (_artifactsBtn is not null)
        {
            ToolTip.SetTip(_artifactsBtn, I18n.T("ui.artifacts.title"));
            _artifactsBtn.Click += (_, _) => SetArtifactsPanel(!_artifactsPanelOpen);
        }

        // 追加订阅（与既有订阅者并存，互不影响）
        _controller.ReadyChanged += () => Avalonia.Threading.Dispatcher.UIThread.Post(RefreshArtifactsPanel);
        _controller.SessionsChanged += () => Avalonia.Threading.Dispatcher.UIThread.Post(RefreshArtifactsPanel);
        _controller.SessionReloaded += () => Avalonia.Threading.Dispatcher.UIThread.Post(RefreshArtifactsPanel);
        _controller.EventRaised += OnArtifactsPanelEvent;   // ArtifactsReady 时转写镜像已含本回合产物（SaveSessionCoreAsync 先于事件）
        I18n.LanguageChanged += () => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (_artifactsBtn is not null)
            {
                ToolTip.SetTip(_artifactsBtn, I18n.T("ui.artifacts.title"));
            }
            RefreshArtifactsPanel();
        });

        // 主窗口显隐联动面板（关闭=隐藏、ShowFromBubble 恢复显示）：追加订阅，不触碰 OnClosing/ShowFromBubble
        this.PropertyChanged += OnArtifactsOwnerPropertyChanged;
        // 主窗口移动/缩放/跨屏缩放变化 → 面板贴边跟随
        this.PositionChanged += (_, _) => RepositionArtifactsWindow();
        this.ScalingChanged += (_, _) => RepositionArtifactsWindow();
        // z 序要求：面板恒在主窗口之下（MainWindow 压在面板上，层叠衬板效果）。
        // 点击面板会把面板激活/前置 → 面板 Activated 事件里立即把主窗口重新压回面板之上（见 RestoreMainWindowAboveArtifactsPanel）。
    }

    private void OnArtifactsPanelEvent(BrookEvent e)
    {
        if (e is not BrookEvent.ArtifactsReady) return;
        Avalonia.Threading.Dispatcher.UIThread.Post(RefreshArtifactsPanel);
    }

    /// <summary>主窗口可见性/尺寸变化（追加订阅路径）：显隐联动面板，尺寸变化时贴边重定位。</summary>
    private void OnArtifactsOwnerPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.IsVisibleProperty)
        {
            SyncArtifactsWindow();   // 主窗口隐藏 → 面板藏；主窗口显示且状态开 → 定位并显示面板
        }
        else if (e.Property == Window.WidthProperty || e.Property == Window.HeightProperty)
        {
            RepositionArtifactsWindow();
        }
    }

    /// <summary>展开/收起面板：翻按钮点亮态、显隐独立窗口；展开时定位并立即刷新内容。</summary>
    private void SetArtifactsPanel(bool open)
    {
        _artifactsPanelOpen = open;
        if (_artifactsBtn is not null)
        {
            if (open)
            {
                _artifactsBtn.Classes.Add("active");
            }
            else
            {
                _artifactsBtn.Classes.Remove("active");
            }
        }
        if (open)
        {
            SyncArtifactsWindow();
            RefreshArtifactsPanel();
        }
        else
        {
            _artifactsFirstShowTimer?.Stop();   // 收起时首显锚定不必再跑
            _artifactsActivationRestorePending = false;
            _artifactsWindow?.Hide();
        }
    }

    private Avalonia.Threading.DispatcherTimer? _artifactsFirstShowTimer;

    /// <summary>
    /// macOS 首显锚定（Windows 不受影响，多跑无害）：面板 Show 后 1 秒内每 50ms 重定位一次。
    /// 首帧布局/后续多轮布局会持续把窗口 frame 冲回默认位置（Loaded 优先级单次 Post 已实测不够）；
    /// 面板不可拖、位置只由我们控制，连续覆盖直到布局稳定后由跟随事件（PositionChanged 等）接管。
    /// </summary>
    private void StartArtifactsFirstShowAnchor()
    {
        _artifactsFirstShowTimer?.Stop();
        var ticks = 0;
        var timer = new Avalonia.Threading.DispatcherTimer(TimeSpan.FromMilliseconds(50),
            Avalonia.Threading.DispatcherPriority.Normal, (_, _) =>
            {
                RepositionArtifactsWindow();
                ticks++;
                if (ticks >= 20)   // 约 1 秒后自停
                {
                    _artifactsFirstShowTimer?.Stop();
                    _artifactsFirstShowTimer = null;
                }
            });
        _artifactsFirstShowTimer = timer;
        timer.Start();
    }

    /// <summary>面板窗口惰性创建一次，Hide/Show 全程复用（与主窗口关闭=隐藏同款模式）。</summary>
    private ArtifactsPanelWindow EnsureArtifactsWindow()
    {
        if (_artifactsWindow is null)
        {
            _artifactsWindow = new ArtifactsPanelWindow();
            _artifactsWindow.CloseRequested += () => SetArtifactsPanel(false);
            // 面板被点击/激活（macOS 点窗即前置、Windows 点窗即激活）：立刻把主窗口压回面板之上，面板只作主窗口下方的衬板
            _artifactsWindow.Activated += (_, _) => RestoreMainWindowAboveArtifactsPanel();
            if (OperatingSystem.IsWindows())
            {
                // Windows：点面板激活后不能当场把激活抢回主窗口（会打断这次按下→抬起的点击）。
                // 改为等指针抬起（Click 已派发）再把激活还给主窗口；面板被其他方式失活时清掉待还标记。
                _artifactsWindow.Deactivated += (_, _) => _artifactsActivationRestorePending = false;
                _artifactsWindow.AddHandler(InputElement.PointerReleasedEvent,
                    OnArtifactsPanelPointerReleasedTunnel,
                    RoutingStrategies.Tunnel, handledEventsToo: true);
            }
        }
        return _artifactsWindow;
    }

    /// <summary>主窗口可见性与面板开合状态对齐：主窗口隐藏 → 面板藏；主窗口显示且状态开 → 定位并显示。
    /// 该方法挂在 PropertyChanged 同步链路（主窗口 Show/Hide 都会经过），面板任何异常不得穿透打断主链路。</summary>
    private void SyncArtifactsWindow()
    {
        try
        {
            if (!IsVisible || !_artifactsPanelOpen)
            {
                _artifactsWindow?.Hide();
                return;
            }
            var panel = EnsureArtifactsWindow();   // 惰性创建（按钮点击首次从这里进）
            RepositionArtifactsWindow();
            if (!panel.IsVisible)
            {
                panel.Show();   // 普通窗口（不 owned、不 Topmost）：目标 z 序 = 面板恒在主窗口之下
                StartArtifactsFirstShowAnchor();   // macOS 首显专属：首帧后有多轮布局持续冲 frame，连续重定位兜底
            }
            if (OperatingSystem.IsMacOS())
            {
                // macOS：Topmost 仅映射 setLevel:（Floating/Normal），瞬时翻转不改变普通层内 z 序，
                // 面板 Show(orderFrontRegardless) 后会在主窗口之上；先原生同步排回主窗口下方，再 Activate() 提回主窗口。
                // 面板 ShowActivated=False 不抢 key，无焦点漂移。
                ArtifactsPanelNative.OrderWindowBelow(panel, this);
                Activate();
            }
            else
            {
                // Windows 上对已激活窗口调 Activate() 是 no-op（不重排 z 序），panel.Show() 后面板在主窗口之上；
                // Topmost 瞬时翻转把主窗口强制提回面板之前（无焦点变化、无视觉闪烁），实现「MainWindow 压在面板上」
                Topmost = true;
                Topmost = false;
            }
            RefreshArtifactsPanel();
        }
        catch (Exception ex)
        {
            // 面板是纯显示增强：脏数据/构建失败静默降级（不记疲劳日志，留 Trace 供排查）
            System.Diagnostics.Trace.WriteLine($"[ArtifactsPanel] sync failed: {ex}");
        }
    }

    /// <summary>
    /// 面板被点击/激活时把主窗口重新压回面板之上（双平台）：面板是主窗口的衬板，点击面板不得让它跑到主窗口前面。
    /// macOS：先在原始 Activated 回调里同步 orderWindow:below 立刻压回（避免先露一帧面板盖住主窗口），
    /// 再异步 Activate() 把 key 还给主窗口（同步调用会被激活事务吞掉）；点击事件靠 ShowActivated=False + 直通点击照常生效。
    /// Windows：Topmost 瞬时翻转把主窗口提回面板之前；激活态不能在这里同步抢回（会在按下→抬起中途失活，
    /// 这次点击的按钮 Click 不触发——关闭按钮点不动），改由指针抬起后再还激活（RestoreActivationAfterArtifactsClick）。
    /// 挂在面板事件链上，任何异常都不得穿透（纯显示增强静默降级）。
    /// </summary>
    private void RestoreMainWindowAboveArtifactsPanel()
    {
        try
        {
            if (!IsVisible || !_artifactsPanelOpen || _artifactsWindow is null) return;
            if (OperatingSystem.IsMacOS())
            {
                ArtifactsPanelNative.OrderWindowBelow(_artifactsWindow, this);
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    try
                    {
                        if (IsVisible) Activate();
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Trace.WriteLine($"[ArtifactsPanel] reactivate failed: {ex}");
                    }
                });
            }
            else
            {
                Topmost = true;
                Topmost = false;
                _artifactsActivationRestorePending = true;   // 等这次点击的指针抬起再把激活还给主窗口
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"[ArtifactsPanel] restore order failed: {ex}");
        }
    }

    /// <summary>
    /// Windows：面板点击的指针已抬起（本次点击的按下/抬起与按钮 Click 已走完）再把激活还给主窗口。
    /// 用 Dispatcher 异步派发，保证在当前鼠标抬起消息完整处理完之后才切换激活态；面板已收起也照样还激活。
    /// </summary>
    private void RestoreActivationAfterArtifactsClick()
    {
        if (!OperatingSystem.IsWindows() || !_artifactsActivationRestorePending) return;
        _artifactsActivationRestorePending = false;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            try
            {
                if (IsVisible) Activate();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.WriteLine($"[ArtifactsPanel] reactivate failed: {ex}");
            }
        });
    }

    /// <summary>面板指针抬起（隧道，含已处理事件）：Windows 上把面板激活还回主窗口的触发点。</summary>
    private void OnArtifactsPanelPointerReleasedTunnel(object? sender, PointerReleasedEventArgs e)
        => RestoreActivationAfterArtifactsClick();

    /// <summary>
    /// 面板贴主窗口右缘外侧、与主窗口客户区同高，随主窗口移动/缩放/跨屏跟随；
    /// 右侧越出工作区改贴主窗口左缘（镜像层叠），仍放不下则夹紧进工作区。
    /// 贴靠位置同时切换面板四角圆角/边框（右贴/左贴/独立浮窗，见 ArtifactsPanelWindow.SetDockSide）。
    /// 对齐一律用 PointToScreen（后端权威换算，内含 DPI/标题栏/Windows 不可见悬边语义）：
    /// 早期手算 Position+DIP×scaling 在 Windows 上曾致底部溢出主窗口 ~60px。
    /// </summary>
    private void RepositionArtifactsWindow()
    {
        if (_artifactsWindow is null) return;
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (screen is null) return;
        var topLeft = Avalonia.VisualExtensions.PointToScreen(this, new Point(0, 0));                             // 客户区左上（像素）
        var bottomRight = Avalonia.VisualExtensions.PointToScreen(this, new Point(Bounds.Width, Bounds.Height));   // 客户区右下（像素）
        var pw = (int)Math.Ceiling(ArtifactsPanelWindow.PanelWidth * screen.Scaling);
        var pixelH = Math.Max(1, bottomRight.Y - topLeft.Y);
        var area = screen.WorkingArea;   // 物理像素
        var overlap = (int)ArtifactsPanelWindow.OverlapPx;
        PixelPoint pos;
        ArtifactsPanelWindow.DockSide side;
        if (bottomRight.X + pw <= area.Right)
        {
            // 贴客户区右缘并向左压进 OverlapPx：面板衬在主窗口右后方，左缘被主窗口圆角压住（z 序面板 < 主窗口）
            pos = new PixelPoint(bottomRight.X - overlap, topLeft.Y);
            side = ArtifactsPanelWindow.DockSide.Right;
        }
        else if (topLeft.X - pw >= area.X)
        {
            // 右侧越界：镜像贴主窗口左缘，并向右压进 OverlapPx 衬在左后方（右侧直角、左侧圆角）
            pos = new PixelPoint(topLeft.X - pw + overlap, topLeft.Y);
            side = ArtifactsPanelWindow.DockSide.Left;
        }
        else
        {
            var x = Math.Clamp(bottomRight.X, area.X, Math.Max(area.X, area.Right - pw));
            var y = Math.Clamp(topLeft.Y, area.Y, Math.Max(area.Y, area.Bottom - pixelH));
            pos = new PixelPoint(x, y);   // 两侧都放不下：夹紧进工作区（普通浮窗：四角全圆角）
            side = ArtifactsPanelWindow.DockSide.Free;
        }
        _artifactsWindow.Position = pos;
        _artifactsWindow.Height = pixelH / screen.Scaling;   // 面板与主窗口同屏：像素高还原 DIP 等高
        _artifactsWindow.SetDockSide(side);                  // 四角圆角/边框随停靠位置自动切换
    }

    /// <summary>按当前会话聚合产物刷新面板（面板未显示时跳过：展开入口必然触发一次）。
    /// 多由异步事件（ReadyChanged/ArtifactsReady 等）驱动，防御聚合层任何数据异常。</summary>
    private void RefreshArtifactsPanel()
    {
        try
        {
            if (_artifactsWindow is null || !_artifactsPanelOpen || !_artifactsWindow.IsVisible) return;
            _artifactsWindow.Refresh(_controller.GetSessionArtifacts());
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"[ArtifactsPanel] refresh failed: {ex}");
        }
    }
}
