using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace AgentBrook.Helper.Core.Crash;

/// <summary>
/// 下次启动时检测上一次会话的崩溃证据，优先级：
/// ① 托管异常捕获器留下的 pending 文件（有完整异常/堆栈）
/// ② 系统崩溃报告（macOS DiagnosticReports .ips / Windows 事件日志：原生信号崩溃在进程内无法捕获）
/// ③ 无报告但日志尾部有致命痕迹 → 异常退出记录
/// 无任何证据（强制结束/重启/升级等）不打扰用户。
/// </summary>
internal static class CrashDetector
{
    private static readonly Regex FatalLogRe = new(
        @"(?i)(\[fatal\]|unhandled exception|fatal error|stack overflow|outofmemoryexception|accessviolationexception|sigsegv|sigabrt|sigbus|segmentation fault|segmentation fault: 11)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static CrashReport? DetectPrevious(string root, CrashSessionInfo prev, string prevLogTail,
        DateTime? nowLocal = null, bool scanOsReports = true, IEnumerable<string>? macReportDirs = null)
    {
        var now = nowLocal ?? DateTime.Now;
        var started = ParseLocal(prev.StartedAt) ?? now.AddMinutes(-1);

        // ① 托管未处理异常（捕获器同步写盘的 pending 文件）
        var managed = TakeLatestPending(root, prev, prevLogTail);
        if (managed is not null)
        {
            return managed;
        }

        // ② 系统级崩溃报告
        if (scanOsReports)
        {
            CrashReport? osReport = null;
            try
            {
                if (OperatingSystem.IsMacOS())
                {
                    osReport = FindMacCrashReport(macReportDirs ?? DefaultMacReportDirs(), started, now, prevLogTail, prev);
                }
                else if (OperatingSystem.IsWindows())
                {
                    osReport = WindowsCrashParser.TryFind(started, now, prevLogTail, prev);
                }
            }
            catch
            {
                osReport = null;
            }
            if (osReport is not null)
            {
                CrashSanitizer.SanitizeReport(osReport);
                ApplyAnalysis(osReport);
                CrashStorage.SaveReport(root, osReport);
                return osReport;
            }
        }

        // ③ 日志里的致命痕迹（异常退出兜底）
        var fatalLine = FindFatalLogLine(prevLogTail);
        if (fatalLine is not null)
        {
            var report = NewReport(CrashReport.TypeAbnormal, prev, prevLogTail);
            report.ExceptionMessage = fatalLine.Length > 500 ? fatalLine[..500] : fatalLine;
            report.SourceFile = "helper.log";
            CrashSanitizer.SanitizeReport(report);
            ApplyAnalysis(report);
            CrashStorage.SaveReport(root, report);
            return report;
        }

        return null;
    }

    /// <summary>把分析结果写回报告（category + 证据）并落盘。</summary>
    public static CrashDiagnosis ApplyAnalysis(CrashReport report)
    {
        var diag = CrashAnalyzer.Analyze(report);
        report.Category = diag.Category;
        report.CauseTitle = diag.TitleKey;
        report.CauseDetail = diag.Evidence;
        return diag;
    }

    private static CrashReport? TakeLatestPending(string root, CrashSessionInfo prev, string prevLogTail)
    {
        var dir = CrashStorage.PendingDir(root);
        if (!Directory.Exists(dir))
        {
            return null;
        }
        CrashReport? latest = null;
        DateTime latestTime = DateTime.MinValue;
        foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
        {
            var report = CrashStorage.LoadReportFile(file);
            if (report is null)
            {
                continue;
            }
            try { File.Delete(file); } catch { }
            if (string.IsNullOrWhiteSpace(report.SessionStartedAt))
            {
                report.SessionStartedAt = prev.StartedAt;
            }
            if (string.IsNullOrWhiteSpace(report.LogTail))
            {
                report.LogTail = prevLogTail;
            }
            CrashSanitizer.SanitizeReport(report);
            ApplyAnalysis(report);
            CrashStorage.SaveReport(root, report);
            var occurred = ParseLocal(report.OccurredAt) ?? DateTime.MinValue;
            if (latest is null || occurred > latestTime)
            {
                latest = report;
                latestTime = occurred;
            }
        }
        return latest;
    }

    private static CrashReport NewReport(string crashType, CrashSessionInfo prev, string logTail)
    {
        var report = new CrashReport
        {
            CrashType = crashType,
            AppVersion = prev.AppVersion,
            Os = prev.Os,
            Arch = prev.Arch,
            Runtime = RuntimeInformation.FrameworkDescription,
            SessionStartedAt = prev.StartedAt,
            LogTail = logTail,
        };
        return report;
    }

    private static string? FindFatalLogLine(string? logTail)
    {
        if (string.IsNullOrWhiteSpace(logTail))
        {
            return null;
        }
        string? hit = null;
        foreach (var line in logTail.Split('\n'))
        {
            if (line.Contains("[ui-unhandled]", StringComparison.OrdinalIgnoreCase))
            {
                continue;   // UI 线程已拦截处理的异常，进程没崩
            }
            if (FatalLogRe.IsMatch(line))
            {
                hit = line.Trim();
            }
        }
        return hit;
    }

    internal static DateTime? ParseLocal(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeLocal, out var dto))
        {
            return dto.LocalDateTime;
        }
        return DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var dt)
            ? dt
            : null;
    }

    private static IEnumerable<string> DefaultMacReportDirs()
    {
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Library", "Logs", "DiagnosticReports");
        yield return "/Library/Logs/DiagnosticReports";
    }

    private static CrashReport? FindMacCrashReport(IEnumerable<string> dirs, DateTime started, DateTime now,
        string prevLogTail, CrashSessionInfo prev)
    {
        CrashReport? best = null;
        var bestTime = DateTime.MinValue;
        foreach (var dir in dirs)
        {
            if (!Directory.Exists(dir))
            {
                continue;
            }
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir, "*.ips"); }
            catch { continue; }
            foreach (var file in files)
            {
                var name = Path.GetFileName(file);
                if (name.IndexOf("AgentBrook.Helper", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }
                DateTime mtime;
                try { mtime = File.GetLastWriteTime(file); }
                catch { continue; }
                // 只认上一次会话期间产生的报告（留时钟容差；系统写报告可能延迟几秒）
                if (mtime < started.AddSeconds(-10) || mtime > now.AddMinutes(2))
                {
                    continue;
                }
                var report = MacCrashReportParser.Parse(file, prevLogTail, prev, mtime);
                if (report is not null && mtime > bestTime)
                {
                    best = report;
                    bestTime = mtime;
                }
            }
        }
        return best;
    }

    public static void FinalizeReport(CrashReport report)
    {
        CrashSanitizer.SanitizeReport(report);
        ApplyAnalysis(report);
    }
}

/// <summary>macOS .ips 崩溃报告解析（首行 JSON 头 + 余下 JSON 体）。</summary>
internal static class MacCrashReportParser
{
    public static CrashReport? Parse(string path, string fallbackLogTail, CrashSessionInfo prev, DateTime fallbackTime)
    {
        try
        {
            var text = File.ReadAllText(path);
            return ParseText(text, path, fallbackLogTail, prev, fallbackTime);
        }
        catch
        {
            return null;
        }
    }

    internal static CrashReport? ParseText(string text, string sourcePath, string fallbackLogTail,
        CrashSessionInfo? prev, DateTime fallbackTime)
    {
        try
        {
            var idx = text.IndexOf('\n');
            if (idx <= 0)
            {
                return null;
            }
            var headerText = text[..idx].Trim();
            var bodyText = text[(idx + 1)..];
            using var headerDoc = JsonDocument.Parse(headerText);
            var header = headerDoc.RootElement;
            var appName = GetString(header, "app_name") ?? GetString(header, "name") ?? "";
            var bundleId = GetString(header, "bundleID") ?? "";
            if (!IsHelperApp(appName, bundleId, sourcePath))
            {
                return null;
            }

            using var bodyDoc = JsonDocument.Parse(bodyText);
            var root = bodyDoc.RootElement;
            var occurred = ParseTimestamp(GetString(header, "timestamp")) ?? fallbackTime;
            var report = new CrashReport
            {
                CrashType = CrashReport.TypeNative,
                SourceFile = sourcePath,
                OccurredAt = new DateTimeOffset(occurred, TimeZoneInfo.Local.GetUtcOffset(occurred)).ToString("O"),
                AppVersion = GetString(header, "app_version")
                    ?? GetString(header, "build_version")
                    ?? prev?.AppVersion
                    ?? "",
                Os = GetString(header, "os_version") ?? prev?.Os ?? RuntimeInformation.OSDescription,
                Arch = prev?.Arch ?? RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
                Runtime = RuntimeInformation.FrameworkDescription,
                SessionStartedAt = prev?.StartedAt ?? "",
                LogTail = fallbackLogTail,
            };
            if (root.TryGetProperty("pid", out var pid) && pid.TryGetInt32(out var pidValue))
            {
                report.Pid = pidValue;
            }

            if (root.TryGetProperty("exception", out var ex) && ex.ValueKind == JsonValueKind.Object)
            {
                var type = GetString(ex, "type") ?? "";
                var signal = GetString(ex, "signal") ?? "";
                var subtype = GetString(ex, "subtype") ?? "";
                report.ExceptionType = type;
                report.Signal = signal;
                report.ExceptionMessage = string.Join(" ", new[] { type, signal, subtype }
                    .Where(s => !string.IsNullOrWhiteSpace(s)));
            }
            if (root.TryGetProperty("termination", out var term) && term.ValueKind == JsonValueKind.Object)
            {
                report.Termination = GetString(term, "indicator")
                    ?? GetString(term, "namespace")
                    ?? "";
            }

            var images = ReadImages(root);
            var frames = new List<string>();
            var faulting = root.TryGetProperty("faultingThread", out var ft) && ft.TryGetInt32(out var fi) ? fi : 0;
            if (root.TryGetProperty("threads", out var threads) && threads.ValueKind == JsonValueKind.Array
                && faulting >= 0 && faulting < threads.GetArrayLength())
            {
                var thread = threads[faulting];
                if (thread.TryGetProperty("frames", out var frameArr) && frameArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var frame in frameArr.EnumerateArray().Take(15))
                    {
                        var image = "unknown";
                        if (frame.TryGetProperty("imageIndex", out var ii) && ii.TryGetInt32(out var index)
                            && index >= 0 && index < images.Count)
                        {
                            image = images[index];
                        }
                        var symbol = GetString(frame, "symbol") ?? "";
                        var offset = "";
                        if (frame.TryGetProperty("imageOffset", out var off) && off.ValueKind == JsonValueKind.Number)
                        {
                            offset = off.GetInt64().ToString();
                            if (frame.TryGetProperty("symbolLocation", out var sl) && sl.TryGetInt32(out var loc))
                            {
                                offset += "+" + loc;
                            }
                        }
                        report.TopFrames.Add(new CrashFrame { Image = image, Symbol = symbol, Offset = offset });
                        frames.Add(string.IsNullOrWhiteSpace(symbol)
                            ? $"{image} + {offset}"
                            : $"{image}: {symbol} + {offset}");
                    }
                }
            }
            report.StackTrace = string.Join("\n", frames);
            return report;
        }
        catch
        {
            return null;
        }
    }

    private static List<string> ReadImages(JsonElement root)
    {
        var images = new List<string>();
        if (root.TryGetProperty("usedImages", out var used) && used.ValueKind == JsonValueKind.Array)
        {
            foreach (var img in used.EnumerateArray())
            {
                var name = img.ValueKind == JsonValueKind.Object
                    ? (GetString(img, "name") ?? Path.GetFileName(GetString(img, "path") ?? ""))
                    : "";
                images.Add(string.IsNullOrWhiteSpace(name) ? "unknown" : name);
            }
        }
        return images;
    }

    private static bool IsHelperApp(string appName, string bundleId, string sourcePath)
    {
        static bool ContainsHelper(string s) =>
            s.Contains("AgentBrook.Helper", StringComparison.OrdinalIgnoreCase)
            || s.Contains("AgentBrook-Helper", StringComparison.OrdinalIgnoreCase)
            || s.Contains("agentbrook.helper", StringComparison.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(appName))
        {
            return ContainsHelper(appName);
        }
        return ContainsHelper(bundleId) || ContainsHelper(Path.GetFileName(sourcePath));
    }

    private static DateTime? ParseTimestamp(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var dto))
        {
            return dto.LocalDateTime;
        }
        return null;
    }

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

/// <summary>Windows 事件日志解析（Application Error 1000 / .NET Runtime 1026；wevtutil 查询，失败静默）。</summary>
internal static class WindowsCrashParser
{
    public static CrashReport? TryFind(DateTime started, DateTime now, string prevLogTail, CrashSessionInfo prev)
    {
        var xml = QueryApplicationEvents();
        if (string.IsNullOrWhiteSpace(xml))
        {
            return null;
        }
        try
        {
            // wevtutil 输出在不同系统上可能是 UTF-8 或 UTF-16：去掉可能的 NUL/BOM 后仍可解析
            xml = xml.Replace("\0", "").TrimStart('\uFEFF');
            var start = xml.IndexOf('<');
            if (start > 0)
            {
                xml = xml[start..];
            }
            var doc = XDocument.Parse(xml);
            foreach (var ev in doc.Descendants().Where(e => e.Name.LocalName == "Event"))
            {
                var eventId = ev.Descendants().FirstOrDefault(e => e.Name.LocalName == "EventID")?.Value ?? "";
                if (eventId != "1000" && eventId != "1026")
                {
                    continue;
                }
                var timeText = ev.Descendants().FirstOrDefault(e => e.Name.LocalName == "TimeCreated")
                    ?.Attribute("SystemTime")?.Value;
                if (!DateTimeOffset.TryParse(timeText, CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto))
                {
                    continue;
                }
                var local = dto.ToLocalTime().DateTime;
                if (local < started.AddSeconds(-10) || local > now.AddMinutes(2))
                {
                    continue;
                }
                var data = ev.Descendants()
                    .Where(e => e.Name.LocalName == "Data")
                    .Select(e => (Name: e.Attribute("Name")?.Value ?? "", Value: e.Value ?? ""))
                    .ToList();
                var allText = string.Join("\n", data.Select(d => d.Value));
                if (allText.IndexOf("AgentBrook.Helper", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }

                var report = new CrashReport
                {
                    CrashType = eventId == "1026" ? CrashReport.TypeManaged : CrashReport.TypeNative,
                    SourceFile = "Windows Event Log",
                    OccurredAt = new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local)).ToString("O"),
                    AppVersion = prev.AppVersion,
                    Os = prev.Os,
                    Arch = prev.Arch,
                    Runtime = RuntimeInformation.FrameworkDescription,
                    SessionStartedAt = prev.StartedAt,
                    LogTail = prevLogTail,
                };
                if (eventId == "1000")
                {
                    string DataOf(string key, int fallbackIndex)
                    {
                        var byName = data.FirstOrDefault(d =>
                            string.Equals(d.Name, key, StringComparison.OrdinalIgnoreCase)).Value;
                        if (!string.IsNullOrWhiteSpace(byName))
                        {
                            return byName!;
                        }
                        // 本地化系统里 Data@Name 可能不是英文键：按事件 1000 固定字段顺序兜底
                        return fallbackIndex >= 0 && fallbackIndex < data.Count ? data[fallbackIndex].Value : "";
                    }
                    var appName = DataOf("AppName", 0);
                    var modName = DataOf("ModName", 3);
                    var exceptionCode = DataOf("ExceptionCode", 6);
                    var faultOffset = DataOf("ExceptionOffset", 7);
                    report.ExceptionType = string.IsNullOrWhiteSpace(exceptionCode) ? "Application Error" : exceptionCode;
                    report.ExceptionMessage = string.Join(" ",
                        new[]
                        {
                            string.IsNullOrWhiteSpace(appName) ? "AgentBrook.Helper" : appName,
                            string.IsNullOrWhiteSpace(modName) ? "" : "faulting module " + modName,
                        }.Where(s => s.Length > 0));
                    if (!string.IsNullOrWhiteSpace(modName))
                    {
                        report.TopFrames.Add(new CrashFrame
                        {
                            Image = modName,
                            Symbol = faultOffset,
                        });
                    }
                    report.Signal = exceptionCode;
                }
                else
                {
                    // 1026: Data 通常为多段文本（Application / Exception Info / Stack）
                    var exceptionType = ExtractLabeledLine(allText, "Exception Type:");
                    var message = ExtractLabeledLine(allText, "Message:");
                    var stackIdx = allText.IndexOf("Stack:", StringComparison.OrdinalIgnoreCase);
                    report.ExceptionType = exceptionType ?? ".NET Runtime";
                    report.ExceptionMessage = message ?? FirstNonEmptyLine(allText);
                    if (stackIdx >= 0)
                    {
                        report.StackTrace = allText[(stackIdx + 6)..].Trim();
                    }
                }
                return report;
            }
        }
        catch
        {
            // 事件日志格式异常：忽略，走日志兜底
        }
        return null;
    }

    private static string? QueryApplicationEvents()
    {
        try
        {
            var psi = new ProcessStartInfo("wevtutil")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
            };
            psi.ArgumentList.Add("qe");
            psi.ArgumentList.Add("Application");
            psi.ArgumentList.Add("/q:*[System[(EventID=1000 or EventID=1026)]]");
            psi.ArgumentList.Add("/c:15");
            psi.ArgumentList.Add("/rd:true");
            psi.ArgumentList.Add("/f:xml");
            using var p = Process.Start(psi);
            if (p is null)
            {
                return null;
            }
            var output = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(4000))
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                return null;
            }
            return p.ExitCode == 0 ? output : null;
        }
        catch
        {
            return null;
        }
    }

    private static string? ExtractLabeledLine(string text, string label)
    {
        var idx = text.IndexOf(label, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
        {
            return null;
        }
        var rest = text[(idx + label.Length)..];
        var end = rest.IndexOf('\n');
        return (end >= 0 ? rest[..end] : rest).Trim();
    }

    private static string? FirstNonEmptyLine(string text) =>
        text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
}
