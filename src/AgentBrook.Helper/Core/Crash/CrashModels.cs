using AgentBrook.Agent.Tools;

namespace AgentBrook.Helper.Core.Crash;

/// <summary>崩溃归类（本地分析与后台展示共用；后台按 code 映射中文标题）。</summary>
internal static class CrashCategories
{
    public const string Permission = "permission";   // 系统权限未授权/被拒绝
    public const string Browser = "browser";         // 浏览器自动化运行时
    public const string Render = "render";           // 界面渲染线程（Avalonia/Skia）
    public const string Config = "config";           // 模型/配置缺失或无效
    public const string Memory = "memory";           // 内存不足
    public const string Plugin = "plugin";           // 插件运行异常
    public const string Disk = "disk";               // 磁盘空间/文件系统
    public const string Unknown = "unknown";         // 其它（保留堆栈供排查）
}

/// <summary>崩溃帧（原生崩溃报告里取顶部的若干帧）。</summary>
internal sealed class CrashFrame
{
    public string Image { get; set; } = "";
    public string Symbol { get; set; } = "";
    public string Offset { get; set; } = "";
}

/// <summary>
/// 一次崩溃的完整记录：崩溃时由捕获器写入 pending/，下次启动检测后归档到 reports/ 并补上分析结果。
/// 属性名按 snake_case 序列化（与后台 API 字段口径一致）。
/// </summary>
internal sealed class CrashReport
{
    public const string TypeManaged = "managed";     // 托管未处理异常
    public const string TypeStartup = "startup";     // 启动阶段异常
    public const string TypeNative = "native";       // 原生信号/系统崩溃报告
    public const string TypeAbnormal = "abnormal";   // 异常退出（仅日志线索）

    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary>发生时间（ISO 8601，带本地时区偏移）。</summary>
    public string OccurredAt { get; set; } = DateTimeOffset.Now.ToString("O");
    public string AppVersion { get; set; } = "";
    public string Os { get; set; } = "";
    public string Arch { get; set; } = "";
    public string Runtime { get; set; } = "";
    public string CrashType { get; set; } = TypeManaged;
    public int Pid { get; set; }
    public string ExceptionType { get; set; } = "";
    public string ExceptionMessage { get; set; } = "";
    public string StackTrace { get; set; } = "";
    public string Signal { get; set; } = "";
    public string Termination { get; set; } = "";
    public List<CrashFrame> TopFrames { get; set; } = new();
    public string LogTail { get; set; } = "";
    public string CommandContext { get; set; } = "";
    /// <summary>崩溃证据来源（系统崩溃报告路径 / pending 文件名等，已脱敏）。</summary>
    public string SourceFile { get; set; } = "";
    public string SessionStartedAt { get; set; } = "";
    /// <summary>分析归类（CrashCategories）。</summary>
    public string Category { get; set; } = "";
    /// <summary>本地存分析标题 key；上传时后台按 category 统一映射中文标题。</summary>
    public string CauseTitle { get; set; } = "";
    /// <summary>分析证据摘要（首个匹配行 / 关键栈帧）。</summary>
    public string CauseDetail { get; set; } = "";
    /// <summary>提交状态：pending / uploaded / failed。</summary>
    public string SubmitState { get; set; } = "pending";
    public int AttemptCount { get; set; }
    public string LastAttemptAt { get; set; } = "";
    public int? LastHttpStatus { get; set; }
    public string LastError { get; set; } = "";
    public string ServerId { get; set; } = "";
    public string UploadedAt { get; set; } = "";
    /// <summary>用户对气泡提示的处理：ignored / repair_requested。</summary>
    public string UserAction { get; set; } = "";
    public string PromptedAt { get; set; } = "";
}

/// <summary>运行会话哨兵（crash/session.json）：启动写入，正常退出删除；下次启动发现残留说明上次非正常退出。</summary>
internal sealed class CrashSessionInfo
{
    public string Runtime { get; set; } = "";
    public List<CommandActivity> Commands { get; set; } = [];

    // 只格式化白名单枚举及数值。这个上下文不参与崩溃原因推断。
    public string DescribeCommands()
    {
        if (Commands is not { Count: > 0 }) return "";
        var lines = Commands.Where(x => x != null).TakeLast(12).Select(x =>
            $"{x.At:O} #{x.Id} {x.Program} {x.Phase} {x.Issue}" +
            (x.Pid is int pid ? $" pid={pid}" : "") +
            (x.ExitCode is int code ? $" exit={code}" : "") +
            (x.NativeError is int native ? $" native={native}" : ""));
        return $"[run_command] Helper pid={Pid}，最近命令状态（仅供关联排查）\n" + string.Join("\n", lines);
    }

    public int Pid { get; set; }
    public string StartedAt { get; set; } = "";
    public string AppVersion { get; set; } = "";
    public string Os { get; set; } = "";
    public string Arch { get; set; } = "";
}

/// <summary>本地分析结论（展示与修复提示用；文案走 I18n.TitleKey）。</summary>
internal sealed class CrashDiagnosis
{
    public string Category { get; set; } = CrashCategories.Unknown;
    public string TitleKey { get; set; } = "ui.crash.cause.unknown";
    public string Evidence { get; set; } = "";
    public bool CanFix { get; set; } = true;
}
