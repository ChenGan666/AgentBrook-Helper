using System.Text.Json;
using AgentBrook.Helper.Support;

namespace AgentBrook.Helper.Core.Crash;

/// <summary>崩溃数据落盘位置：优先工作区 crash/（主 Agent 可直接读报告修复），不可写时回退用户数据目录。</summary>
internal static class CrashPaths
{
    public static string ResolveRoot()
    {
        try
        {
            var ws = UiPrefs.WorkspaceDir();
            var dir = Path.Combine(ws, "crash");
            Directory.CreateDirectory(dir);
            var probe = Path.Combine(dir, ".write-probe");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return dir;
        }
        catch
        {
            // 工作区不可写（权限/磁盘）时回退：崩溃捕获本身不能因此失效
        }
        try
        {
            var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(baseDir))
            {
                baseDir = Path.GetTempPath();
            }
            var dir = Path.Combine(baseDir, "AgentBrook", "crash");
            Directory.CreateDirectory(dir);
            return dir;
        }
        catch
        {
            return Path.Combine(Path.GetTempPath(), "AgentBrook-crash");
        }
    }
}

/// <summary>崩溃记录/会话哨兵的本地读写（原子写，损坏时静默回退）。</summary>
internal static class CrashStorage
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    public static string ReportsDir(string root) => Path.Combine(root, "reports");
    public static string PendingDir(string root) => Path.Combine(root, "pending");
    public static string ReportPath(string root, string id) => Path.Combine(ReportsDir(root), id + ".json");
    public static string LogPath(string root) => Path.Combine(root, "helper.log");
    public static string SessionPath(string root) => Path.Combine(root, "session.json");

    public static CrashSessionInfo? ReadSession(string root)
    {
        try
        {
            var path = SessionPath(root);
            if (!File.Exists(path))
            {
                return null;
            }
            return JsonSerializer.Deserialize<CrashSessionInfo>(File.ReadAllText(path), JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    public static void WriteSession(string root, CrashSessionInfo info) =>
        WriteJsonAtomic(SessionPath(root), info);

    public static void ClearSession(string root)
    {
        try
        {
            var path = SessionPath(root);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // 清理失败不影响流程（下次启动按异常退出处理，无证据时不会打扰用户）
        }
    }

    /// <summary>临时文件 + 原子替换：崩溃时写一半的文件不会污染记录。</summary>
    public static bool WriteJsonAtomic<T>(string path, T value)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(stream, value, JsonOptions);
                    stream.Flush(flushToDisk: true);
                }
                File.Move(tmp, path, overwrite: true);
            }
            finally { if (File.Exists(tmp)) File.Delete(tmp); }
            return true;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[crash] write failed {Path.GetFileName(path)}: {ex.GetType().Name}");
            return false;
        }
    }

    internal static readonly object ReportGate = new();
    public static bool SaveReport(string root, CrashReport report)
    {
        lock (ReportGate) return WriteJsonAtomic(ReportPath(root, report.Id), report);
    }

    public static CrashReport? LoadReportFile(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }
            var report = JsonSerializer.Deserialize<CrashReport>(File.ReadAllText(path), JsonOptions);
            if (report == null || string.IsNullOrWhiteSpace(report.Id) || report.Id.Length > 64 ||
                report.Id.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch != '-' && ch != '_')) return null;
            report.TopFrames ??= [];
            report.TopFrames.RemoveAll(f => f == null);
            return report;
        }
        catch
        {
            return null;
        }
    }

    public static List<CrashReport> LoadReports(string root)
    {
        var list = new List<CrashReport>();
        try
        {
            var dir = ReportsDir(root);
            if (!Directory.Exists(dir))
            {
                return list;
            }
            foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
            {
                var report = LoadReportFile(file);
                if (report is not null)
                {
                    list.Add(report);
                }
            }
        }
        catch
        {
            // 忽略不可读目录
        }
        return list;
    }
}
