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
    public ICommandObserver? Observer { get; init; }
    private static long _nextId;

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
        var trimmed = command?.Trim() ?? "";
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

        var seconds = timeout_seconds > 0 ? timeout_seconds : defaultTimeoutSeconds;
        if (seconds <= 0 || seconds > (uint.MaxValue - 1) / 1000)
            return "超时参数无效，命令未执行。";
        var id = Interlocked.Increment(ref _nextId);
        var program = CommandDiagnostics.ProgramOf(trimmed);
        int? pid = null;
        int? exit = null;
        void Notify(CommandPhase phase, CommandIssue issue = CommandIssue.None, int? native = null)
        {
            try { Observer?.OnCommandActivity(new(id, DateTimeOffset.Now, program, phase, issue, pid, exit, native)); }
            catch (Exception ex) { Console.Error.WriteLine($"[command] observer: {ex.GetType().Name}"); }
        }
        void Audit(string message)
        {
            try { audit?.Invoke(message); }
            catch (Exception ex) { Console.Error.WriteLine($"[command] audit: {ex.GetType().Name}"); }
        }

        Notify(CommandPhase.Preparing);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        using var process = new Process();
        try
        {
            try
            {
                if (!File.GetAttributes(workspace.Root).HasFlag(FileAttributes.Directory))
                    throw new DirectoryNotFoundException();
            }
            catch (FileNotFoundException) { throw new DirectoryNotFoundException(); }
            process.StartInfo = CreateStartInfo(trimmed, workspace.Root);
            if (!process.Start()) throw new InvalidOperationException("Shell 启动失败");
            pid = process.Id;
            Notify(CommandPhase.Running);
            var stdout = OutputCapture.ReadAsync(process.StandardOutput, OutputCapture.DefaultHeadChars, OutputCapture.DefaultTailChars, cts.Token);
            var stderr = OutputCapture.ReadAsync(process.StandardError, OutputCapture.DefaultHeadChars, OutputCapture.DefaultTailChars, cts.Token);
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            exit = process.ExitCode;
            var stdoutCap = await stdout.ConfigureAwait(false);
            var stderrCap = await stderr.ConfigureAwait(false);
            cts.Token.ThrowIfCancellationRequested();
            cts.CancelAfter(Timeout.Infinite);
            stdoutCap.ThrowIfFaulted();
            stderrCap.ThrowIfFaulted();
            var stdoutText = stdoutCap.ToText();
            var stderrText = stderrCap.ToText();
            // 在 grep/tail 过滤前识别诊断，保留工具真实退出码。
            var issue = CommandDiagnostics.FromExit(exit.Value, stdoutText, stderrText);
            var result = FormatResult(exit.Value, stdoutText, stderrText, stdoutCap, stderrCap, issue);
            Audit($"exit={exit} :: {trimmed}");
            Notify(CommandPhase.Finished, issue);
            return result;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            var stopped = await StopAsync(process);
            var issue = stopped ? CommandIssue.Timeout : CommandIssue.StopFailed;
            Notify(CommandPhase.Finished, issue);
            Audit($"超时{(stopped ? "终止" : "未确认停止")}（>{seconds:N0}s）:: {trimmed}");
            return $"命令超时（>{seconds:N0}s），{(stopped ? "已终止" : "未确认停止")}。{CommandDiagnostics.Advice(issue)}";
        }
        catch (Exception ex)
        {
            cts.Cancel();
            var issue = CommandDiagnostics.FromException(ex, pid.HasValue);
            if (pid.HasValue && !await StopAsync(process)) issue = CommandIssue.StopFailed;
            var native = (ex as Win32Exception)?.NativeErrorCode;
            Notify(CommandPhase.Finished, issue, native);
            Audit($"{issue} :: {trimmed}");
            return $"{(pid.HasValue ? "命令执行异常" : "命令启动失败")}（{ex.GetType().Name} {native}）。{CommandDiagnostics.Advice(issue)}";
        }

        string FormatResult(int exitCode, string stdoutText, string stderrText,
            OutputCapture stdoutCap, OutputCapture stderrCap, CommandIssue issue)
        {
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
            sb.AppendLine($"exit_code: {exitCode}");
            var advice = CommandDiagnostics.Advice(issue);
            if (advice.Length > 0) sb.AppendLine($"[{issue}] {advice}");
            AppendStream(sb, "stdout", filtered.Stdout, filtered.StdoutNote, stdoutCap, grepUsed: filter is not null);
            if (!string.IsNullOrWhiteSpace(filtered.Stderr) || filtered.StderrNote.Length > 0)
            {
                AppendStream(sb, "stderr", filtered.Stderr, filtered.StderrNote, stderrCap, grepUsed: filter is not null);
            }
            if (issue == CommandIssue.Failed)
                sb.AppendLine("（命令执行失败。请根据输出定位原因，确认安全后再重试。）");
            else if (issue != CommandIssue.None)
                sb.AppendLine("请告知用户以上原因，未经确认不要重复执行、安装依赖或提升权限。");
            return sb.ToString().TrimEnd();
        }
    }

    private static async Task<bool> StopAsync(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[command] cleanup: {ex.GetType().Name}");
            return false;
        }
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

    // 设置页与真实命令共用 shell、工作目录、PATH、编码和窗口参数。
    public static ProcessStartInfo CreateProbe(string workspaceRoot) =>
        CreateStartInfo("echo AgentBrook-Probe", workspaceRoot);

    /// <summary>按平台选择 shell 并组装启动参数：Windows 用 ComSpec（cmd.exe），类 Unix 依次回退 zsh → bash → sh。</summary>
    private static ProcessStartInfo CreateStartInfo(string command, string directory)
    {
        var psi = new ProcessStartInfo
        {
            WorkingDirectory = directory,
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
