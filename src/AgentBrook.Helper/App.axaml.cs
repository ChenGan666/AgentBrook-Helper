using AgentBrook.Helper.Support;
using AgentBrook.Helper.Windows;
using AgentBrook.Helper.Core;
using AgentBrook.Helper.Core.Crash;
using AgentBrook.Helper.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;


namespace AgentBrook.Helper;

public partial class App : Application
{
    /// <summary>全局共享的智能体控制器（气泡与对话窗共用）。</summary>
    public static AssistantController Controller { get; private set; } = null!;
    public static A2AExtensionHost A2A { get; private set; } = null!;
    private static A2ASessionWindow? _a2aWindow;

    /// <summary>是否正在处理请求（本地回合、A2A 远程消息或后台子代理任务）：系统退出请求据此决定放行或阻止。</summary>
    public static bool IsProcessing => Controller.Busy || A2A.Controller.IsRemoteBusy || Controller.WorkerBusy;

    /// <summary>空闲时收到系统退出请求即置位；气泡/对话窗 OnClosing 据此放行真正关闭。</summary>
    public static bool IsQuitting { get; private set; }

    /// <param name="focusNodeId">可选：按伙伴 NodeId 选中与其已有的 Peer 会话（伙伴气泡点击入口）。</param>
    public static void ShowA2AWindow(string? focusNodeId = null)
    {
        try
        {
            if (_a2aWindow is null)
            {
                _a2aWindow = new A2ASessionWindow();
                _a2aWindow.Closed += (_, _) => _a2aWindow = null;
            }

            if (!_a2aWindow.IsVisible)
            {
                _a2aWindow.Show();
            }

            _a2aWindow.Activate();
            _a2aWindow.Focus();
            if (!string.IsNullOrWhiteSpace(focusNodeId))
            {
                _a2aWindow.FocusPeer(focusNodeId);
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[a2a] ShowA2AWindow failed: {ex}");
        }
    }

    public override void Initialize()
    {
        // UI 线程未处理异常兜底：记录日志并拦截，避免整个应用崩溃
        Avalonia.Threading.Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            e.Handled = true;
            Console.Error.WriteLine($"[ui-unhandled] {e.Exception}");
        };
        // AppDomain 未处理异常（致命崩溃）由 CrashRuntime（Program.Main 已安装）持久化保存，
        // 这里不再重复订阅，避免同一崩溃写两份记录。
        AvaloniaXamlLoader.Load(this);
        UiTheme.Init();   // 主题资源层：注册共享画刷并订阅系统外观（切主题见 AssistantIdentity.SaveTheme）
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // 气泡常驻；只有气泡右键菜单“退出”才会结束应用
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;

            // 在后台组件有机会写入默认模型之前，检查上一次启动留下的配置。
            var showWizard = desktop.Args?.Contains("--onboarding") == true || OnboardingWindow.IsNeeded();
            AssistantIdentity.Load();
            Controller = new AssistantController();
            WorkspaceVersionGc.Init(Controller);   // 版本快照回收：启动终态后在后台跑一次（独立模块，见 Core/WorkspaceVersionGc.cs）
            A2A = new A2AExtensionHost(Controller);
            desktop.Exit += async (_, _) =>
            {
                Controller.Agent?.Organizer?.Dispose();
                try { CrashRuntime.MarkCleanExit(); }
                catch { }
                try { await A2A.DisposeAsync(); }
                catch (Exception ex) { Console.Error.WriteLine($"[a2a] shutdown failed: {ex}"); }
            };
            _ = A2A.StartAsync();

            // 未观察的后台任务异常：只记录（插件/通道后台循环的取消与偶发失败不应弹框打断用户）
            TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                Console.Error.WriteLine($"[app] 后台任务异常（已观察处理）：{e.Exception.GetBaseException().Message}");
                e.SetObserved();
            };

            // 本机回环 API（127.0.0.1）：收银台「自动回填」写入模型配置并打开设置窗
            LocalApiServer.Start();

            // IM 管道组合（S8）：受 workspace/im/config.json → ImEnabled 开关控制，默认关闭零副作用；
            // 启用时网关路由挂本监听器（不新增第二个监听）、通道插件包加载、版本化持久化附加 BrookAgent
            var imGateway = new Core.Im.ImGateway();
            LocalApiServer.Gateway = imGateway;
            // 工作区与 Controller 完全一致（env 覆盖优先——否则 IM 与主会话分处两个工作区）
            var imWorkspace = Environment.GetEnvironmentVariable("AGENTBROOK_Agent__WorkspaceRoot")
                ?? Support.UiPrefs.WorkspaceDir();
            // IM 回合 UI 桥：气泡显示 IM 执行活动；选中该 IM 会话时主窗口实时流式（IM 侧只收最终结果）
            Core.Im.ImComposition.TurnUiHook = (sessionId, kind, payload) =>
            {
                var ctl = Controller;
                if (ctl?.Agent is null) return;
                var detail = Core.Im.ImComposition.Instance?.BoundInternal is { Count: > 0 } bound
                    ? $"IM·{bound[0].ChannelId}" : "IM";
                switch (kind)
                {
                    case Core.Im.ImTurnUiKind.Started:
                        ctl.PublishImTurnStarted(sessionId, $"IM·{detail}");
                        break;
                    // Delta 不再注入 UI：流式增量会与"提交后重载"重复渲染（无回合开头的增量各起一条气泡）。
                    // 内容显示只走 TurnCommittedHook → 重载重放一条路（完整消息一次性出现）。
                    case Core.Im.ImTurnUiKind.Delta:
                        break;
                    case Core.Im.ImTurnUiKind.Completed:
                        ctl.PublishImTurnEnded();
                        break;
                    case Core.Im.ImTurnUiKind.Failed:
                        ctl.PublishImTurnEnded();
                        break;
                }
            };
            // 提交完成后重载（CURRENT 已切换；TurnUiHook 的 Completed 在提交前——重载挂这里才拿得到新内容）
            Core.Im.ImComposition.TurnCommittedHook = (sessionId, completed, error) =>
            {
                var ctl = Controller;
                if (ctl?.Agent is null) return;
                ctl.RefreshSessionList();   // 列表时间戳已变（排序/相对时间刷新）
                if (ctl.HasPendingApproval) return;   // 审批待决：不清屏重放（抹卡片），决议后回合提交再重放
                if (ctl.Agent.CurrentSessionId != sessionId) return;
                _ = ctl.ReloadCurrentSessionAsync();
            };
            // IM 会话删除 → IM 领域（墓碑+路由解绑）：之后同 chat 新消息开全新会话
            AgentBrook.Agent.BrookAgent.DeleteImSessionHook = id =>
                Core.Im.ImComposition.DeleteImSessionDataAsync(id);
            _ = Core.Im.ImComposition.StartAsync(imWorkspace, () => Controller.Agent, imGateway);

            // 系统关机/注销/Cmd+Q：空闲则置 IsQuitting 放行窗口真正关闭、正常退出；
            // 正在处理请求则取消退出，让 macOS 弹「中断了关机」提示，回合不被打断
            desktop.ShutdownRequested += (_, e) =>
            {
                if (IsProcessing)
                {
                    e.Cancel = true;
                    Controller.Bubble?.ShowToast(I18n.T("ui.shutdown.busy"), ThemeToken.Amber, TimeSpan.FromSeconds(5));
                }
                else
                {
                    IsQuitting = true;
                    // 退出若被外部中止（其他应用阻止关机等），旗标不能永久残留——
                    // 否则之后关闭对话窗会被误放行成真正关闭/退出。10 秒后自动复位。
                    var resetTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
                    resetTimer.Tick += (_, _) =>
                    {
                        resetTimer.Stop();
                        IsQuitting = false;
                    };
                    resetTimer.Start();
                }
            };

            var conversation = new MainWindow();
            Controller.AttachConversation(conversation);
            Controller.AttachLifetime(desktop);
            var bubble = new BubbleWindow();
            Controller.AttachBubble(bubble);
            desktop.MainWindow = bubble;

            // 上次崩溃恢复：气泡显示原因/是否自动修复，后台补报崩溃反馈到后台 API
            CrashRecoveryFlow.Start(Controller);

            // 每日首次启动检查更新（发现新版本时气泡提醒，可一键转设置自动更新）
            _ = Controller.CheckUpdateOnStartupAsync();

            // 首次启动初始化向导（新安装弹出；已配置模型的旧安装自动跳过）
            if (showWizard)
            {
                // 主气泡也是置顶窗口，等它显示后再激活向导。
                bubble.Opened += ShowWizardOnce;
                void ShowWizardOnce(object? sender, EventArgs args)
                {
                    bubble.Opened -= ShowWizardOnce;
                    Dispatcher.UIThread.Post(() => OnboardingWindow.ShowSingle());
                }
            }

            // --fullaccess：完全访问模式启动（审批自动通过，测试钩子）
            if (desktop.Args is not null && desktop.Args.Contains("--fullaccess"))
            {
                Controller.FullAccess = true;
            }

            // --settings：就绪后自动打开设置窗口（端到端测试钩子）
            if (desktop.Args is not null && desktop.Args.Contains("--settings"))
            {
                var stTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                stTimer.Tick += (_, _) =>
                {
                    if (!Controller.Ready)
                    {
                        return;
                    }
                    stTimer.Stop();
                    SettingsWindow.ShowSingle();
                };
                stTimer.Start();
            }
            // --show：启动即打开对话窗（免找气泡，也便于自动化自测）
            if (desktop.Args is not null && desktop.Args.Contains("--show"))
            {
                conversation.ShowFromBubble();
            }
            if (desktop.Args is not null && desktop.Args.Contains("--a2a-show"))
            {
                ShowA2AWindow();
            }
            if (desktop.Args is not null && desktop.Args.Contains("--langtest"))
            {
                var lt = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                lt.Tick += async (_, _) =>
                {
                    lt.Stop();
                    if (!App.Controller.Ready)
                    {
                        lt.Start();
                        return;
                    }
                    System.Console.Error.WriteLine("[langtest] ready, applying en settings");
                    await App.Controller.ApplyAssistantSettingsAsync("HiBrook", "en", "");
                    System.Console.Error.WriteLine("[langtest] applied, sending hello");
                    await App.Controller.SendAsync("hello");
                };
                lt.Start();
            }
            if (desktop.Args is not null && desktop.Args.Contains("--uilang-en"))
            {
                var ul = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
                ul.Tick += (_, _) =>
                {
                    ul.Stop();
                    var win = SettingsWindow.ShowSingle();
                    win.DebugSelectUiLanguage("en");
                };
                ul.Start();
            }
            if (desktop.Args is not null && desktop.Args.Contains("--pastetest"))
            {
                var pasteTimer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
                pasteTimer.Tick += (_, _) =>
                {
                    pasteTimer.Stop();
                    _ = conversation.DebugPasteAsync();
                };
                pasteTimer.Start();
            }
            if (desktop.Args is not null && desktop.Args.Contains("--cardtest"))
            {
                // 审批卡视觉验证：用样例数据直接构造（真实 JSON，含 \uXXXX 转义）
                var timer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                timer.Tick += (_, _) =>
                {
                    timer.Stop();
                    conversation.AddApprovalCard("run_command",
                        "{\"command\":\"open reports/gold/gold-report-20260930.html \\u0026\\u0026 echo \\u0022已用系统默认浏览器打开\\u0022\"}",
                        new System.Threading.Tasks.TaskCompletionSource<AgentBrook.Agent.ApprovalDecision>());
                    conversation.AddAskCard("文件想放在哪里？",
                        "重新复制到桌面|就放工作区|放到其他目录",
                        new System.Threading.Tasks.TaskCompletionSource<string>());
                    conversation.DebugSeedCardInputs();   // 灌入超长文本验证输入框固定宽度自动换行
                };
                timer.Start();
            }
            // --say "文本"：就绪后自动发送一条消息（端到端测试钩子，模拟用户输入）
            if (desktop.Args is not null)
            {
                var sayIdx = Array.FindIndex(desktop.Args, a => a == "--say");
                if (sayIdx >= 0 && sayIdx + 1 < desktop.Args.Length)
                {
                    var sayText = desktop.Args[sayIdx + 1];
                    var sayTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                    sayTimer.Tick += async (_, _) =>
                    {
                        if (!Controller.Ready)
                        {
                            return;   // 未就绪：定时器继续等待
                        }
                        sayTimer.Stop();
                        Console.Error.WriteLine($"[say] 发送测试消息：{sayText}");
                        await Controller.SendAsync(sayText);
                    };
                    sayTimer.Start();
                }
            }
            // --fakepaste：就绪后模拟一次 Ctrl/Cmd+V 按键路由事件（粘贴链路的端到端测试钩子）
            if (desktop.Args is not null && desktop.Args.Contains("--fakepaste"))
            {
                var fpTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
                fpTimer.Tick += (_, _) =>
                {
                    fpTimer.Stop();
                    if (App.Controller.ConversationWindow is MainWindow mw)
                    {
                        mw.RaisePasteKeyEvent();
                    }
                };
                fpTimer.Start();
            }
            _ = Controller.InitializeAsync();
        }
        base.OnFrameworkInitializationCompleted();
    }

    private void OnAboutClick(object? sender, System.EventArgs e)
    {
        var about = new AboutWindow();
        about.Show();
    }
}
