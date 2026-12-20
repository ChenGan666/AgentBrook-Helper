using AgentBrook.Helper.Support;
using AgentBrook.Helper.Windows;
using Avalonia.Controls;
using Avalonia.Threading;

namespace AgentBrook.Helper.Core.Crash;

/// <summary>
/// 启动后的崩溃恢复流程：
/// 1) 后台补报未上传的崩溃反馈到后台 API；
/// 2) 等界面就绪后，在气泡上显示上次崩溃原因并询问是否自动修复；
/// 3) 用户确认「自动修复」→ 打开对话窗，把崩溃原因与报告路径交给主 Agent 诊断修复。
/// </summary>
internal static class CrashRecoveryFlow
{
    /// <summary>在 App.OnFrameworkInitializationCompleted 中调用（气泡已挂载、初始化开始前）。</summary>
    public static void Start(AssistantController controller)
    {
        _ = Task.Run(() => CrashCollector.RunAsync(controller));
        if (CrashRuntime.PendingReport is { } report && CrashRuntime.PendingDiagnosis is { } diag)
            Notify(controller, report, diag);
    }

    internal static void Notify(AssistantController controller, CrashReport report, CrashDiagnosis diag)
    {
        // 在调用线程同步订阅启动终态（InitializeAsync 紧接着才启动，避免错过快速失败的 StartupFinished）
        var reached = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Done() => reached.TrySetResult(true);
        if (controller.Ready || controller.ModelConfigurationRequired)
        {
            Done();
        }
        else
        {
            controller.StartupFinished += Done;
        }
        _ = Task.Run(async () =>
        {
            // 最长等 60 秒（模型配置/插件启动慢时也不能永远等）；随后与启动问候/初始化特效错开
            await Task.WhenAny(reached.Task, Task.Delay(TimeSpan.FromSeconds(60))).ConfigureAwait(false);
            controller.StartupFinished -= Done;
            await Task.Delay(1800).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() => ShowCrashToast(controller, report, diag));
        });
    }

    private static void ShowCrashToast(AssistantController controller, CrashReport report, CrashDiagnosis diag)
    {
        var bubble = controller.Bubble;
        if (bubble is null)
        {
            return;
        }
        var title = I18n.T(diag.TitleKey);
        var message = I18n.T("ui.crash.detected", title);
        if (!string.IsNullOrWhiteSpace(diag.Evidence))
        {
            message += "\n" + I18n.T("ui.crash.detail.short", Shorten(diag.Evidence, 120));
        }
        bubble.ShowToast(message, ThemeToken.Amber, autoClose: null,
            actions: new[]
            {
                (I18n.T("ui.crash.fix"), (Action)(() => RequestRepair(controller, report, diag))),
                (I18n.T("ui.crash.ignore"), (Action)(() => SaveReportState(report, r =>
                {
                    r.UserAction = "ignored";
                }))),
            },
            openConversationOnClick: false);
        SaveReportState(report, r =>
        {
            if (string.IsNullOrWhiteSpace(r.PromptedAt))
            {
                r.PromptedAt = DateTimeOffset.Now.ToString("O");
            }
        });
    }

    /// <summary>用户确认修复：打开对话窗并让主 Agent 按崩溃报告进行诊断与修复。</summary>
    internal static void RequestRepair(AssistantController controller, CrashReport report, CrashDiagnosis diag)
    {
        SaveReportState(report, r => r.UserAction = "repair_requested");
        var bubble = controller.Bubble;
        if (!controller.Ready)
        {
            // 模型尚未配置/启动失败：主 Agent 还不可用，提示并给出设置入口
            bubble?.ShowToast(I18n.T("ui.crash.agent.not.ready"), ThemeToken.Amber, TimeSpan.FromSeconds(8),
                actions: new[]
                {
                    (I18n.T("ui.open.settings"), (Action)(() => SettingsWindow.ShowSingle())),
                });
            return;
        }
        var main = controller.ConversationWindow;
        if (main is null)
        {
            return;
        }
        var prompt = BuildRepairPrompt(report, diag, ReportPathForAgent(report));
        _ = ShowConversationAndSendAsync(main, prompt);
    }

    internal static string BuildRepairPrompt(CrashReport report, CrashDiagnosis diag, string reportPath)
    {
        var cause = I18n.T(diag.TitleKey);
        var evidence = string.IsNullOrWhiteSpace(diag.Evidence) ? "-" : Shorten(diag.Evidence, 200);
        return I18n.T("ui.crash.repair.prompt", cause, evidence, reportPath);
    }

    /// <summary>报告给主 Agent 的路径：在工作区内给相对路径，回退目录时给绝对路径。</summary>
    internal static string ReportPathForAgent(CrashReport report, string? rootOverride = null)
    {
        var root = rootOverride ?? CrashRuntime.Root;
        var abs = string.IsNullOrEmpty(root)
            ? $"crash/reports/{report.Id}.json"
            : CrashStorage.ReportPath(root, report.Id);
        try
        {
            var ws = UiPrefs.WorkspaceDir();
            if (!string.IsNullOrWhiteSpace(ws))
            {
                var wsFull = Path.GetFullPath(ws).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;
                var full = Path.GetFullPath(abs);
                if (full.StartsWith(wsFull,
                        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                {
                    return Path.GetRelativePath(ws, full).Replace('\\', '/');
                }
            }
        }
        catch
        {
            // 路径解析失败返回绝对路径
        }
        return abs;
    }

    private static void SaveReportState(CrashReport report, Action<CrashReport> mutate)
    {
        var root = CrashRuntime.Root;
        if (string.IsNullOrEmpty(root))
        {
            mutate(report);
            return;
        }
        lock (CrashStorage.ReportGate)
        {
            var disk = CrashStorage.LoadReportFile(CrashStorage.ReportPath(root, report.Id));
            mutate(report);
            if (disk != null) mutate(disk);
            CrashStorage.SaveReport(root, disk ?? report);
        }
    }

    private static async Task ShowConversationAndSendAsync(MainWindow main, string prompt)
    {
        try
        {
            if (!main.IsVisible)
            {
                main.ShowFromBubble();
            }
            else
            {
                main.Activate();
                main.WindowState = WindowState.Normal;
            }
            await main.SendMessageAsync(prompt);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[crash] 提交修复任务失败：{ex.Message}");
        }
    }

    private static string Shorten(string text, int max)
    {
        text = text.Replace("\r", "").Replace("\n", " ").Trim();
        return text.Length <= max ? text : text[..max] + "…";
    }
}
