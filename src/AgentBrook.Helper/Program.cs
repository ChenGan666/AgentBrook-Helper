using AgentBrook.Helper.Support;
using AgentBrook.Helper.Windows;
using AgentBrook.Helper.Core;
using AgentBrook.Helper.Core.Crash;
using AgentBrook.Helper.Views;
using Avalonia;
using System;

namespace AgentBrook.Helper;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        if (args.Contains("--mdtest"))
        {
            RunMarkdownSelfTest();
            return;
        }

        // 单实例约束：命名 Mutex 跨平台生效；已有实例则请其窗口前置后退出
        using var instanceMutex = new Mutex(true, @"Global\AgentBrook.Helper.Singleton", out var createdNew);
        if (!createdNew)
        {
            try
            {
                using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(2) };
                http.PostAsync("http://127.0.0.1:47852/focus", null).Wait(2000);
            }
            catch { /* 已运行实例未监听回环接口也直接退出 */ }
            return;
        }

        // 崩溃捕获：单实例抢占成功后尽早安装（会话哨兵 + 日志旁路 + 未处理异常捕获 + 上次崩溃检测）
        CrashRuntime.Initialize();
        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            CrashRuntime.CaptureManaged(ex, CrashReport.TypeStartup);
            throw;
        }
    }

    /// <summary>Markdown 渲染自检：统计控件树规模并输出到 /tmp/mdtest_result.txt。</summary>
    private static void RunMarkdownSelfTest()
    {
        var md = "## 标题\n\n段落一 **粗体** 与 `code`。\n\n- 项目 A\n- 项目 B\n\n| 列1 | 列2 |\n|---|---|\n| a | b |\n\n```\ncode block\n```\n";
        var control = MarkdownView.Render(md);
        var sb = new System.Text.StringBuilder();
        void Dump(Avalonia.LogicalTree.ILogical node, int depth)
        {
            sb.AppendLine(new string(' ', depth) + node.GetType().Name);
            foreach (var child in node.LogicalChildren) { Dump(child, depth + 1); }
        }
        Dump((Avalonia.LogicalTree.ILogical)control, 0);
        System.IO.File.WriteAllText("/tmp/mdtest_result.txt",
            $"顶层子控件数={(control is Avalonia.Controls.Panel p ? p.Children.Count : -1)}\n" + sb);
        Console.WriteLine("mdtest done → /tmp/mdtest_result.txt");
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new Avalonia.AvaloniaNativePlatformOptions
            {
                // 避开 macOS RenderTimerLoop → AvnSoftwareRenderTarget::SetFrame 的原生崩溃路径。
                RenderingMode = new[] { AvaloniaNativeRenderingMode.Metal, AvaloniaNativeRenderingMode.OpenGl,
                    AvaloniaNativeRenderingMode.Software },
            })
            .LogToTrace();
}
