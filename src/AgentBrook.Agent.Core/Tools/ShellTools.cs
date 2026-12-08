using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using AgentBrook.Agent.Infrastructure;

namespace AgentBrook.Agent.Tools;

/// <summary>
/// 命令行执行工具：在工作区目录内运行 shell 命令，带超时与输出截断。
/// 跨平台：Windows 使用 cmd.exe，macOS/Linux 依次回退 zsh → bash → sh。
/// 可选 audit 回调：每条命令执行后回传摘要（团队 worker 场景写入项目审计日志）。
/// 注意：该工具具备真实系统操作能力，指令中已要求模型对破坏性操作保持谨慎。
/// </summary>
public sealed class ShellTools(Workspace workspace, int defaultTimeoutSeconds, int maxOutputChars, Action<string>? audit = null)
{
    // 极高危模式直接拒绝执行（无法穷举，仅作最后防线；主要安全边界仍是运行环境本身）。
    private static readonly string[] DenyPatterns =
    [
        "rm -rf /", "rm -rf ~", "rm -rf /*",
        "mkfs", "diskutil eraseDisk", "> /dev/sda",
        "shutdown", "reboot",
    ];

    // 中文/非西文 Windows 的控制台程序默认输出 OEM 代码页（如简中 936/GBK），需按其解码避免乱码。
    private static readonly Encoding? WindowsOemEncoding = TryGetOemEncoding();

    /// <summary>
    /// 取回办法：写进截断提示行末尾。输出先流式捕获（只留开头与结尾），过滤在进程内做。
    /// </summary>
    public const string RetrievalHint = "；需要中间内容时用 tail_lines 或 grep 重新执行";

    [Description("在工作区目录内执行一条 shell 命令，返回退出码与标准输出/错误。适合 git、构建、查询系统信息等操作。" +
        "输出很长时保留开头与结尾；只要末尾若干行用 tail_lines，只要某些行用 grep（正则，只保留命中的行）。" +
        "破坏性操作请先向用户确认。")]
    public async Task<string> run_command(
        [Description("要执行的命令，如 git status 或 dotnet build")] string command,
        [Description("超时秒数，0 表示使用默认超时")] int timeout_seconds = 0,
        [Description("只保留每个输出流的最后 N 行（0 = 不裁，上限 5000）。看构建或测试结果时很省上下文")] int tail_lines = 0,
        [Description("正则表达式（忽略大小写）：只保留命中的行。非法正则不会执行命令")] string? grep = null)
    {
        var trimmed = command.Trim();
        if (trimmed.Length == 0)
        {
            return "（空命令）";
        }
        if (DenyPatterns.Any(p => trimmed.Contains(p, StringComparison.OrdinalIgnoreCase)))
        {
            return $"已拒绝执行高危命令：{trimmed}";
        }

        // 过滤参数先校验：非法正则不能让命令先跑起来再报错
        var filter = OutputFilters.CompileGrep(grep, out var grepError);
        if (grepError is not null)
        {
            return grepError;
        }
        var tail = OutputFilters.NormalizeTailLines(tail_lines);

        var timeout = timeout_seconds > 0 ? TimeSpan.FromSeconds(timeout_seconds) : TimeSpan.FromSeconds(defaultTimeoutSeconds);
        using var cts = new CancellationTokenSource(timeout);

        var psi = CreateStartInfo(trimmed);

        Process process;
        try
        {
            process = Process.Start(psi)!;
        }
        catch (Exception ex)
        {
            // shell 不存在、工作区目录失效等启动期失败，作为工具结果返回而非抛异常，避免模型误判工具不可用。
            return $"命令启动失败（shell: {psi.FileName}）：{ex.Message}";
        }

        // 两个流并发读取：只留开头 256 KB 与结尾 4 MB，中间丢弃并计数（内存不随输出量增长）
        var stdoutTask = OutputCapture.ReadAsync(process.StandardOutput, OutputCapture.DefaultHeadChars, OutputCapture.DefaultTailChars, cts.Token);
        var stderrTask = OutputCapture.ReadAsync(process.StandardError, OutputCapture.DefaultHeadChars, OutputCapture.DefaultTailChars, cts.Token);

        try
        {
            await process.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* 进程可能已退出 */ }
            audit?.Invoke($"超时终止（>{timeout.TotalSeconds:N0}s）:: {trimmed}");
            return $"命令超时（>{timeout.TotalSeconds:N0}s），已终止：{trimmed}";
        }

        var stdoutCap = await stdoutTask;
        var stderrCap = await stderrTask;
        stdoutCap.ThrowIfFaulted();
        stderrCap.ThrowIfFaulted();
        audit?.Invoke($"exit={process.ExitCode} :: {trimmed}");

        var stdoutText = stdoutCap.ToText();
        var stderrText = stderrCap.ToText();
        OutputFilterResult filtered;
        var filterError = "";
        try
        {
            filtered = OutputFilters.Apply(stdoutText, stderrText, filter, tail);
        }
        catch (OutputFilterTimeoutException ex)
        {
            // 正则卡住：命令已经跑完，把未过滤的输出交出去，别让模型白跑一趟
            filterError = $"（grep 过滤已中止：{ex.Message}。以下为未过滤的输出；请简化正则（避免嵌套量词），或改用 tail_lines。）\n";
            filtered = new OutputFilterResult(stdoutText, stderrText, "", "");
        }

        var sb = new StringBuilder();
        if (filterError.Length > 0)
        {
            sb.AppendLine(filterError);
        }
        sb.AppendLine($"exit_code: {process.ExitCode}");
        AppendStream(sb, "stdout", filtered.Stdout, filtered.StdoutNote, stdoutCap, grepUsed: filter is not null);
        if (!string.IsNullOrWhiteSpace(filtered.Stderr) || filtered.StderrNote.Length > 0)
        {
            AppendStream(sb, "stderr", filtered.Stderr, filtered.StderrNote, stderrCap, grepUsed: filter is not null);
        }
        if (process.ExitCode != 0)
        {
            // 失败时的行为引导：小参数模型容易连续失败两次就「宣布换方案」收尾，把这句随结果注入对抗该倾向
            sb.AppendLine("（命令执行失败。请根据上方输出定位原因并修正重试；该路径确实不可行时换其他方法继续完成任务，不要只宣布计划就结束。）");
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// 一个输出流：头部分注明实际生效的过滤与未捕获的字符数，正文头尾保留（结论在尾部，尾部占 70%）。
    /// </summary>
    private void AppendStream(StringBuilder sb, string label, string text, string note, OutputCapture capture, bool grepUsed)
    {
        var notes = new List<string>();
        if (note.Length > 0)
        {
            notes.Add(note);
        }
        if (capture.UncapturedChars > 0)
        {
            var uncaptured = $"共 {capture.TotalChars:N0} 字符，中间 {capture.UncapturedChars:N0} 字符未捕获";
            if (grepUsed)
            {
                uncaptured += "，grep 只覆盖已捕获的部分";
            }
            notes.Add(uncaptured);
        }
        sb.AppendLine(notes.Count == 0 ? $"--- {label} ---" : $"--- {label}（{string.Join("；", notes)}）---");
        if (text.Length == 0 && note.Length > 0)
        {
            sb.AppendLine("（没有可显示的行）");
            return;
        }
        // 尾部占七成：构建结果、日志末尾、traceback 都在尾部
        sb.AppendLine(OutputTruncator.HeadTail(text.TrimEnd(), maxOutputChars, headRatio: 0.3,
            errorBoost: true, hint: RetrievalHint));
    }

    /// <summary>按平台选择 shell 并组装启动参数：Windows 用 ComSpec（cmd.exe），类 Unix 依次回退 zsh → bash → sh。</summary>
    private ProcessStartInfo CreateStartInfo(string command)
    {
        var psi = new ProcessStartInfo
        {
            WorkingDirectory = workspace.Root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            // Windows 下 GUI 宿主启动控制台程序默认会弹出新的控制台窗口，须显式抑制（Unix 上此属性无效）
            CreateNoWindow = true,
        };
        // PATH 增强：GUI/"应用程序"启动的进程只有系统 PATH，补齐 Homebrew/nvm 等目录，
        // 否则模型执行的 git/node 等命令会"找不到命令"
        psi.EnvironmentVariables["PATH"] = Infrastructure.CommandPathResolver.AugmentedPath();

        if (OperatingSystem.IsWindows())
        {
            psi.FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
            // cmd 不遵循 MSVCRT 引号转义规则，ArgumentList 会把命令内的引号写成 \" 而破坏命令；
            // 因此直接拼 Arguments，由 /s 让 cmd 把首尾引号视为包裹、内部引号原样保留。
            psi.Arguments = $"/d /s /c \"{command}\"";
            if (WindowsOemEncoding is { } oem)
            {
                psi.StandardOutputEncoding = oem;
                psi.StandardErrorEncoding = oem;
            }
        }
        else
        {
            psi.FileName = ResolveUnixShell();
            // 用 ArgumentList 把整条命令作为单个参数交给 shell -c，避免 .NET 参数解析拆坏引号。
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(command);
        }

        return psi;
    }

    private static string ResolveUnixShell()
    {
        foreach (var shell in (string[])["/bin/zsh", "/bin/bash", "/bin/sh"])
        {
            if (File.Exists(shell))
            {
                return shell;
            }
        }
        return "/bin/sh";
    }

    private static Encoding? TryGetOemEncoding()
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
        }
        catch
        {
            return null;   // 拿不到 OEM 代码页时退回默认解码
        }
    }
}
