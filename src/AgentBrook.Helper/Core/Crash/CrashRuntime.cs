using System.Reflection;
using AgentBrook.Agent.Tools;
using System.Runtime.InteropServices;

namespace AgentBrook.Helper.Core.Crash;

/// <summary>
/// 崩溃捕获运行时入口（Program.Main 里最早安装）：
/// · 启动写会话哨兵 crash/session.json，正常退出删除；残留即上次非正常退出
/// · 未处理异常同步写 pending/&lt;id&gt;.json（含堆栈与最近日志）
/// · 旁路记录 Console 日志到 crash/helper.log（原生崩溃现场的唯一线索）
/// · 启动时调用 CrashDetector 检测上次崩溃，结果挂在 PendingReport 供气泡提示与上报
/// </summary>
internal static class CrashRuntime
{
    private static readonly object Gate = new();
    private static int _captured;   // 0=正常运行，1=已捕获本轮崩溃（保证只写一份）
    private static string _root = "";
    private static string _sessionStartedAt = "";
    private static bool _initialized;
    private static CrashSessionInfo? _current;

    internal static CrashSessionInfo? Previous { get; private set; }
    internal static string PreviousLog { get; private set; } = "";

    public static bool Initialized => _initialized;
    public static string Root => _root;

    /// <summary>本次启动检测到的上次崩溃（待气泡提示/上传）。</summary>
    public static CrashReport? PendingReport { get; private set; }
    public static CrashDiagnosis? PendingDiagnosis { get; private set; }

    public static void Initialize()
    {
        lock (Gate)
        {
            if (_initialized)
            {
                return;
            }
            try
            {
                _root = CrashPaths.ResolveRoot();
                Directory.CreateDirectory(_root);
                var prev = CrashStorage.ReadSession(_root);
                var prevLog = CrashLog.ReadTail(CrashStorage.LogPath(_root));
                // 旧日志清掉，本轮重新写；上一轮的尾部已读入 prevLog 供崩溃检测使用
                try
                {
                    if (File.Exists(CrashStorage.LogPath(_root)))
                    {
                        File.Delete(CrashStorage.LogPath(_root));
                    }
                }
                catch
                {
                    // 删不掉就继续追加写
                }
                CrashLog.Install(CrashStorage.LogPath(_root));

                var now = DateTime.Now;
                _sessionStartedAt = now.ToString("O");
                var version = CurrentVersion();
                _current = new CrashSessionInfo
                {
                    Runtime = RuntimeInformation.FrameworkDescription,
                    Pid = Environment.ProcessId,
                    StartedAt = _sessionStartedAt,
                    AppVersion = version,
                    Os = RuntimeInformation.OSDescription,
                    Arch = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
                };
                CrashStorage.WriteSession(_root, _current);

                AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
                AppDomain.CurrentDomain.ProcessExit += (_, _) => MarkCleanExit();

                Previous = prev;
                PreviousLog = prev == null ? "" : prevLog;
                PendingReport = CrashDetector.DetectPrevious(_root, prev, PreviousLog);
                if (PendingReport != null) PendingDiagnosis = CrashAnalyzer.Analyze(PendingReport);
                Console.Error.WriteLine($"[crash] session start pid={Environment.ProcessId} version={version}" +
                    (PendingReport is null ? "" : $" detectedPreviousCrash={PendingReport.Id} category={PendingReport.Category}"));
                _initialized = true;
            }
            catch (Exception ex)
            {
                try { Console.Error.WriteLine($"[crash] init failed: {ex.Message}"); } catch { }
            }
        }
    }

    /// <summary>捕获托管致命异常并写 pending 记录（只写一次；崩溃路径不能抛异常/阻塞）。</summary>
    public static void CaptureManaged(Exception? exception, string crashType = CrashReport.TypeManaged)
    {
        if (Interlocked.Exchange(ref _captured, 1) != 0)
        {
            return;
        }
        try
        {
            if (string.IsNullOrEmpty(_root))
            {
                _root = CrashPaths.ResolveRoot();
            }
            var now = DateTimeOffset.Now;
            var report = new CrashReport
            {
                CrashType = crashType,
                OccurredAt = now.ToString("O"),
                AppVersion = CurrentVersion(),
                Os = RuntimeInformation.OSDescription,
                Arch = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
                Runtime = RuntimeInformation.FrameworkDescription,
                Pid = Environment.ProcessId,
                SessionStartedAt = _sessionStartedAt,
                LogTail = CrashLog.CurrentTail(),
                CommandContext = _current?.DescribeCommands() ?? "",
            };
            if (exception is not null)
            {
                report.ExceptionType = exception.GetType().FullName ?? exception.GetType().Name;
                report.ExceptionMessage = exception.Message ?? "";
                report.StackTrace = exception.ToString();
            }
            else
            {
                report.ExceptionType = "UnhandledException";
                report.ExceptionMessage = "Unknown fatal error (non-Exception object)";
            }
            CrashSanitizer.SanitizeReport(report);
            var dir = CrashStorage.PendingDir(_root);
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, report.Id + ".json");
            if (!CrashStorage.WriteJsonAtomic(path, report)) CrashStorage.SaveReport(_root, report);
            try { Console.Error.WriteLine($"[fatal] {report.ExceptionType}: {report.ExceptionMessage}"); } catch { }
        }
        catch
        {
            // 崩溃路径保持静默
        }
    }

    internal static void RecordCommand(CommandActivity activity)
    {
        lock (Gate)
        {
            if (_current == null || Volatile.Read(ref _captured) != 0) return;
            // 替换快照，致命异常处理器读取时不等待锁，也不会遍历正在修改的列表。
            _current.Commands = _current.Commands.TakeLast(11).Append(activity).ToList();
            CrashStorage.WriteSession(_root, _current);
        }
    }

    internal static HistoryStartupGuard? HistoryStartup { get; set; }

    /// <summary>正常退出：清除会话哨兵（有崩溃记录时不删，留待下次启动检测）。</summary>
    public static void MarkCleanExit()
    {
        try
        {
            if (Volatile.Read(ref _captured) != 0 || string.IsNullOrEmpty(_root))
            {
                return;
            }
            HistoryStartup?.Complete();
            lock (Gate)
            {
                _current = null;
                CrashStorage.ClearSession(_root);
            }
        }
        catch
        {
            // 忽略
        }
    }

    /// <summary>供测试复位（仅测试使用）。</summary>
    internal static void ResetForTests()
    {
        lock (Gate)
        {
            _captured = 0;
            _current = null;
            _root = "";
            _sessionStartedAt = "";
            _initialized = false;
            Previous = null;
            PreviousLog = "";
            PendingReport = null;
            PendingDiagnosis = null;
            CrashLog.ResetForTests();
        }
    }

    private static void OnUnhandledException(object? sender, UnhandledExceptionEventArgs e)
    {
        var ex = e.ExceptionObject as Exception;
        try
        {
            Console.Error.WriteLine($"[fatal] unhandled exception (terminating={e.IsTerminating}): {e.ExceptionObject}");
        }
        catch
        {
            // 忽略
        }
        CaptureManaged(ex, CrashReport.TypeManaged);
    }

    private static string CurrentVersion()
    {
        try
        {
            var v = Assembly.GetEntryAssembly()?.GetName().Version;
            return v is null ? "" : $"{v.Major}.{v.Minor}.{v.Build}";
        }
        catch
        {
            return "";
        }
    }
}
