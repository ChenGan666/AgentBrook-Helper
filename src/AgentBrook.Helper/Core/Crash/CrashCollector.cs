using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Threading;
using System.Net.NetworkInformation;

namespace AgentBrook.Helper.Core.Crash;

/// <summary>系统报告与会话哨兵独立采集。延迟补采不等待网络，上传请求串行执行。</summary>
internal static class CrashCollector
{
    internal static string StableId(string key) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..32];

    internal static IEnumerable<CrashReport> MacReports(IEnumerable<string> dirs, DateTime now)
    {
        foreach (var dir in dirs)
        {
            if (!Directory.Exists(dir)) continue;
            string[] files;
            try { files = Directory.GetFiles(dir, "*.ips"); }
            catch (Exception ex) { Console.Error.WriteLine($"[crash] ips directory: {ex.GetType().Name}"); continue; }
            foreach (var file in files)
            {
                var name = Path.GetFileName(file);
                if (!name.StartsWith("AgentBrook.Helper", StringComparison.OrdinalIgnoreCase)
                    && !name.StartsWith("AgentBrook-Helper", StringComparison.OrdinalIgnoreCase)) continue;
                DateTime modified;
                try { modified = File.GetLastWriteTime(file); }
                catch (IOException) { continue; }
                var report = MacCrashReportParser.Parse(file, "", new CrashSessionInfo
                {
                    Os = "macOS", Arch = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()
                }, modified);
                if (report == null) continue;
                var time = TimeOf(report);
                if (time >= now.AddDays(-30) && time <= now.AddMinutes(2)) yield return report;
            }
        }
    }

    private static DateTime TimeOf(CrashReport report) =>
        DateTimeOffset.TryParse(report.OccurredAt, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)
            ? t.LocalDateTime : DateTime.MinValue;

    private static IEnumerable<CrashReport> SystemReports(DateTime now)
    {
        if (OperatingSystem.IsWindows()) return WindowsCrashParser.Read(now);
        if (!OperatingSystem.IsMacOS()) return [];
        var user = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Library", "Logs", "DiagnosticReports");
        return MacReports([user, Path.Combine(user, "Retired"), "/Library/Logs/DiagnosticReports"], now);
    }

    internal static CrashReport? Collect(string root, IEnumerable<CrashReport> candidates,
        CrashSessionInfo? prev, string tail, DateTime startup, bool finalScan)
    {
        var known = CrashStorage.LoadReports(root);
        var started = DateTimeOffset.TryParse(prev?.StartedAt, out var start) ? start.LocalDateTime : DateTime.MaxValue;
        bool Matches(CrashReport r) => prev != null && (TimeOf(r) - started).TotalSeconds >= -10
            && TimeOf(r) <= startup.AddSeconds(10) && (r.Pid == 0 || r.Pid == prev.Pid);
        CrashReport? detected = null;
        foreach (var report in candidates)
        {
            var time = TimeOf(report);
            // 同一进程的托管异常与系统事件 1000/1026 可能相差几秒。
            if (known.Any(r => r.Id == report.Id ||
                (r.Pid > 0 && r.Pid == report.Pid && r.CrashType != CrashReport.TypeAbnormal &&
                 Math.Abs((TimeOf(r) - time).TotalSeconds) <= 10))) continue;
            var matched = Matches(report);
            if (matched)
            {
                report.SessionStartedAt = prev!.StartedAt;
                report.LogTail = tail;
                report.CommandContext = prev.DescribeCommands();
                if (!string.IsNullOrWhiteSpace(prev.Runtime)) report.Runtime = prev.Runtime;
                if (string.IsNullOrEmpty(report.AppVersion)) report.AppVersion = prev.AppVersion;
            }
            CrashDetector.FinalizeReport(report);
            if (!CrashStorage.SaveReport(root, report)) continue;
            known.Add(report);
            Console.Error.WriteLine($"[crash] collected id={report.Id} type={report.CrashType} category={report.Category}");
            if (matched && (detected == null || time > TimeOf(detected))) detected = report;
        }

        // 仅有哨兵不能断定崩溃（强制结束、断电等）。不附加对话日志，不弹修复提示。
        if (finalScan && prev != null && started < startup && !known.Any(Matches))
        {
            var report = new CrashReport
            {
                Id = StableId($"abnormal:{prev.Pid}:{prev.StartedAt}"),
                CrashType = CrashReport.TypeAbnormal, Pid = prev.Pid, AppVersion = prev.AppVersion,
                Os = prev.Os, Arch = prev.Arch, SessionStartedAt = prev.StartedAt,
                Runtime = prev.Runtime, CommandContext = prev.DescribeCommands(),
                OccurredAt = new DateTimeOffset(startup).ToString("O"), SourceFile = "session.json",
                ExceptionType = "UnconfirmedExit",
                ExceptionMessage = $"上次会话未正常结束，原因未确认。上次启动 {started:yyyy-MM-dd HH:mm:ss zzz}，记录时间为下次启动时间。"
            };
            CrashDetector.FinalizeReport(report);
            CrashStorage.SaveReport(root, report);
        }
        return detected;
    }

    public static async Task RunAsync(AssistantController controller)
    {
        var root = CrashRuntime.Root;
        if (string.IsNullOrWhiteSpace(root)) return;
        var previous = CrashRuntime.Previous;
        var tail = CrashRuntime.PreviousLog;
        var startup = DateTime.Now;
        var notified = CrashRuntime.PendingReport != null;
        using var wake = new SemaphoreSlim(0, 1);
        void Signal()
        {
            try { wake.Release(); } catch (SemaphoreFullException) { }
        }
        void NetworkChanged(object? sender, NetworkAvailabilityEventArgs e)
        {
            if (e.IsAvailable) Signal();
        }
        try { NetworkChange.NetworkAvailabilityChanged += NetworkChanged; }
        catch (Exception ex) { Console.Error.WriteLine($"[crash] network monitor: {ex.GetType().Name}"); }

        // 上传超时不能延迟系统报告补采；多个网络通知只唤醒同一个上传循环。
        async Task ScanAsync()
        {
            foreach (var delay in new[] { 0, 15, 45 })
            {
                if (delay > 0) await Task.Delay(TimeSpan.FromSeconds(delay)).ConfigureAwait(false);
                try
                {
                    var recent = Collect(root, SystemReports(DateTime.Now), previous, tail, startup, delay == 45);
                    if (!notified && recent != null)
                    {
                        notified = true;
                        Dispatcher.UIThread.Post(() => CrashRecoveryFlow.Notify(controller, recent, CrashAnalyzer.Analyze(recent)));
                    }
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[crash] scan failed: {ex.GetType().Name}");
                    if (delay == 45) Collect(root, [], previous, tail, startup, true);
                }
                Signal();
            }
        }

        var scans = ScanAsync();
        while (true)
        {
            await wake.WaitAsync(TimeSpan.FromMinutes(5)).ConfigureAwait(false);
            try
            {
                CrashDetector.TakeLatestPending(root, previous, tail);
                await CrashUploader.RetryPendingAsync(root).ConfigureAwait(false);
            }
            catch (Exception ex) { Console.Error.WriteLine($"[crash] retry failed: {ex.GetType().Name}"); }
            if (scans.IsFaulted) Console.Error.WriteLine($"[crash] collector stopped: {scans.Exception?.GetBaseException().GetType().Name}");
        }
    }
}
