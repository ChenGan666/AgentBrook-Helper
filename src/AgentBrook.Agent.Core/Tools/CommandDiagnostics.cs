using System.ComponentModel;
using static AgentBrook.Agent.Infrastructure.CoreStrings;

namespace AgentBrook.Agent.Tools;

// 诊断接口只允许传递固定类别、时间和数值，禁止夹带命令、参数、路径或输出。
public enum CommandProgram { Shell, Git, Python, Node, Npm, Dotnet, AppleScript, PowerShell, Homebrew, Docker }
public enum CommandPhase { Preparing, Running, Finished }
public enum CommandIssue
{
    None, MissingTool, MissingDependency, PermissionDenied, AutomationDenied, AccessibilityDenied,
    WorkspaceUnavailable, NotExecutable, Timeout, StopFailed, ChildFault, Failed, StartFailed, OutputFailed
}

public sealed record CommandActivity(long Id, DateTimeOffset At, CommandProgram Program, CommandPhase Phase,
    CommandIssue Issue, int? Pid, int? ExitCode, int? NativeError)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string Advice => CommandDiagnostics.Advice(Issue);
}

public interface ICommandObserver
{
    void OnCommandActivity(CommandActivity activity);
}

internal static class CommandDiagnostics
{
    internal static CommandProgram ProgramOf(string command)
    {
        var end = command.IndexOfAny([' ', '\t', '\r', '\n']);
        var token = (end < 0 ? command : command[..end]).Trim('"', '\'');
        return Path.GetFileNameWithoutExtension(token).ToLowerInvariant() switch
        {
            "git" => CommandProgram.Git,
            "python" or "python3" or "pip" or "pip3" => CommandProgram.Python,
            "node" => CommandProgram.Node,
            "npm" or "npx" => CommandProgram.Npm,
            "dotnet" => CommandProgram.Dotnet,
            "osascript" => CommandProgram.AppleScript,
            "powershell" or "pwsh" => CommandProgram.PowerShell,
            "brew" => CommandProgram.Homebrew,
            "docker" => CommandProgram.Docker,
            _ => CommandProgram.Shell
        };
    }

    internal static CommandIssue FromException(Exception ex, bool running)
    {
        if (ex is UnauthorizedAccessException or System.Security.SecurityException) return CommandIssue.PermissionDenied;
        if (ex is DirectoryNotFoundException) return CommandIssue.WorkspaceUnavailable;
        if (ex is FileNotFoundException) return CommandIssue.MissingTool;
        if (ex is Win32Exception native)
        {
            var code = native.NativeErrorCode;
            if (OperatingSystem.IsWindows() ? code is 5 or 740 or 1223 : code is 1 or 13)
                return CommandIssue.PermissionDenied;
            if (code == 2) return CommandIssue.MissingTool;
            if (OperatingSystem.IsWindows() ? code is 193 or 216 : code == 8) return CommandIssue.NotExecutable;
        }
        return running ? CommandIssue.OutputFailed : CommandIssue.StartFailed;
    }

    internal static CommandIssue FromExit(int code, string stdout, string stderr)
    {
        if (code == 0) return CommandIssue.None;
        bool Has(string token) => stderr.Contains(token, StringComparison.OrdinalIgnoreCase)
            || stdout.Contains(token, StringComparison.OrdinalIgnoreCase);
        if (Has("not authorized to send apple events") || Has("(-1743)") || Has("(-1744)"))
            return CommandIssue.AutomationDenied;
        if (Has("not allowed assistive access") || Has("not allowed to send keystrokes") ||
            Has("(-25211)") || (Has("(-1719)") && Has("辅助")))
            return CommandIssue.AccessibilityDenied;
        if (Has("permission denied") || Has("operation not permitted") || Has("access is denied") ||
            Has("access denied") || Has("EACCES") || Has("EPERM") || Has("拒绝访问") || Has("权限不足") || Has("不允许的操作") ||
            Has("requires elevation") || Has("需要提升") || Has("authorization denied") || Has("sudo: a terminal is required"))
            return CommandIssue.PermissionDenied;
        if (Has("ModuleNotFoundError") || Has("no module named") || Has("cannot find module") ||
            Has("library not loaded") || Has("error while loading shared libraries") ||
            Has("you must install or update .net") || Has("no .net sdks were found") ||
            Has("bad interpreter") || Has("xcrun: error: invalid active developer path") ||
            Has("no developer tools were found") || code == unchecked((int)0xc0000135))
            return CommandIssue.MissingDependency;
        if (code is 127 or 9009 || Has("command not found") || Has("不是内部或外部命令") ||
            Has("is not recognized as") || Has("CommandNotFoundException")) return CommandIssue.MissingTool;
        if (code == 126 || Has("exec format error") || Has("bad cpu type") || Has("cannot execute binary file"))
            return CommandIssue.NotExecutable;
        if (code is 134 or 137 or 139 or unchecked((int)0xc0000005) or unchecked((int)0xc0000409))
            return CommandIssue.ChildFault;
        return CommandIssue.Failed;
    }

    internal static string Advice(CommandIssue issue) => issue switch
    {
        CommandIssue.MissingTool => L("找不到命令。请确认工具已安装且位于 PATH 中，修改后重启助手。",
            "Command not found. Check installation and PATH, then restart Helper.", "Periksa instalasi dan PATH, lalu mulai ulang Helper."),
        CommandIssue.MissingDependency => L("命令缺少运行时、模块或动态库。请检查项目环境和依赖版本。",
            "Check the project runtime, modules and library versions.", "Periksa runtime, modul dan versi pustaka proyek."),
        CommandIssue.AutomationDenied => L("自动化请求被拒绝。请在系统设置 → 隐私与安全性 → 自动化中检查目标应用的授权。",
            "Check the target app in System Settings → Privacy & Security → Automation.", "Periksa izin aplikasi di Privasi & Keamanan → Otomasi."),
        CommandIssue.AccessibilityDenied => L("辅助功能请求被拒绝。请在系统设置 → 隐私与安全性 → 辅助功能中检查授权。",
            "Check System Settings → Privacy & Security → Accessibility.", "Periksa izin Aksesibilitas di Privasi & Keamanan."),
        CommandIssue.PermissionDenied when OperatingSystem.IsMacOS() => L("命令访问受限。请检查文件权限及系统设置 → 隐私与安全性 → 文件与文件夹，仅授权所需目录。",
            "Check file permissions and Privacy & Security → Files and Folders. Grant only necessary access.", "Periksa izin file di Privasi & Keamanan → File dan Folder."),
        CommandIssue.PermissionDenied => L("命令访问受限。请检查目标文件夹、程序执行权限和系统安全策略，或选择有权访问的工作区。",
            "Check file and execution permissions and system policy, or choose an accessible workspace.", "Periksa izin eksekusi dan kebijakan sistem atau pilih ruang kerja yang dapat diakses."),
        CommandIssue.WorkspaceUnavailable => L("工作目录不可用。请检查磁盘连接，或在设置里重新选择工作区。",
            "Workspace unavailable. Check the drive or select a different workspace.", "Periksa drive atau pilih ruang kerja lain."),
        CommandIssue.NotExecutable => L("程序无法执行。请检查执行权限和处理器架构。", "Check execute permissions and CPU architecture.", "Periksa izin eksekusi dan arsitektur CPU."),
        CommandIssue.Timeout => L("命令超时，请检查是否在等待输入或授权。", "Command timed out. Check for input or permission prompts.", "Perintah kehabisan waktu. Periksa permintaan input atau izin."),
        CommandIssue.StopFailed => L("无法确认超时进程已停止，请检查系统进程后再重试。", "Check whether the timed-out process is still running before retrying.", "Periksa proses sebelum mencoba lagi."),
        CommandIssue.ChildFault => L("外部程序可能异常退出。请检查该程序的日志及内存使用。", "The external program may have terminated unexpectedly. Check its logs and memory usage.", "Periksa log dan penggunaan memori program eksternal."),
        CommandIssue.StartFailed => L("无法启动命令，请检查工作目录和系统 Shell。", "Check the working directory and system shell.", "Periksa direktori kerja dan shell sistem."),
        CommandIssue.OutputFailed => L("命令结果读取失败。请确认执行结果后再重试。", "Output unavailable. Check the result before retrying.", "Periksa hasil perintah sebelum mencoba lagi."),
        _ => ""
    };
}
