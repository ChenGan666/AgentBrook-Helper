using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace AgentBrook.Helper.Core.Crash;

/// <summary>托管异常及日志检测。两端系统报告由 CrashCollector 独立补采。</summary>
internal static class CrashDetector
{
    private static readonly Regex FatalLogRe = new(
        @"(?i)(\[fatal\]|unhandled exception|fatal error|stack overflow|outofmemoryexception|accessviolationexception|sigsegv|sigabrt|sigbus|segmentation fault|segmentation fault: 11)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static CrashReport? DetectPrevious(string root, CrashSessionInfo? prev, string prevLogTail)
    {
        var managed = TakeLatestPending(root, prev, prevLogTail);
        if (managed != null || prev == null) return managed;

        // 日志里的致命痕迹（异常退出兜底）
        var fatalLine = FindFatalLogLine(prevLogTail);
        if (fatalLine is not null)
        {
            var report = NewReport(CrashReport.TypeAbnormal, prev, prevLogTail);
            report.ExceptionMessage = fatalLine.Length > 500 ? fatalLine[..500] : fatalLine;
            report.SourceFile = "helper.log";
            CrashSanitizer.SanitizeReport(report);
            ApplyAnalysis(report);
            if (!CrashStorage.SaveReport(root, report))
                CrashStorage.WriteJsonAtomic(Path.Combine(CrashStorage.PendingDir(root), report.Id + ".json"), report);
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

    internal static CrashReport? TakeLatestPending(string root, CrashSessionInfo? prev, string prevLogTail)
    {
        var dir = CrashStorage.PendingDir(root);
        if (!Directory.Exists(dir))
        {
            return null;
        }
        CrashReport? latest = null;
        DateTime latestTime = DateTime.MinValue;
        string[] files;
        try { files = Directory.GetFiles(dir, "*.json"); }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            Console.Error.WriteLine($"[crash] pending directory: {e.GetType().Name}");
            return null;
        }
        foreach (var file in files)
        {
            var report = CrashStorage.LoadReportFile(file);
            if (report is null)
            {
                continue;
            }
            var matches = prev != null && (report.Pid == 0 || report.Pid == prev.Pid);
            if (matches && string.IsNullOrWhiteSpace(report.CommandContext))
                report.CommandContext = prev!.DescribeCommands();
            if (matches && string.IsNullOrWhiteSpace(report.SessionStartedAt))
                report.SessionStartedAt = prev!.StartedAt;
            if (matches && string.IsNullOrWhiteSpace(report.LogTail))
            {
                report.LogTail = prevLogTail;
            }
            CrashSanitizer.SanitizeReport(report);
            ApplyAnalysis(report);
            lock (CrashStorage.ReportGate)
            {
                var saved = CrashStorage.LoadReportFile(CrashStorage.ReportPath(root, report.Id));
                if (saved?.Id != report.Id && !CrashStorage.SaveReport(root, report)) continue;
                try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                if (saved != null) continue;
            }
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
            Pid = prev.Pid,
            AppVersion = prev.AppVersion,
            Os = prev.Os,
            Arch = prev.Arch,
            Runtime = RuntimeInformation.FrameworkDescription,
            SessionStartedAt = prev.StartedAt,
            LogTail = logTail,
            CommandContext = prev.DescribeCommands(),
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
            var occurred = ParseTimestamp(GetString(header, "timestamp")) ?? ParseTimestamp(GetString(root, "captureTime")) ?? fallbackTime;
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
            var incident = GetString(header, "incident_id") ?? GetString(root, "incident");
            report.Id = Guid.TryParse(incident, out var guid) ? guid.ToString("N")
                : CrashCollector.StableId("mac:" + text);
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
                var domain = GetString(term, "namespace");
                report.Termination = GetString(term, "indicator") ?? domain ?? "";
                if (string.Equals(domain, "TCC", StringComparison.OrdinalIgnoreCase))
                {
                    // 系统拒绝隐私访问可能直接终止进程。只保留用途键名，不复制完整系统描述。
                    var key = Regex.Match(term.GetRawText(), @"NS[A-Za-z]{1,64}UsageDescription").Value;
                    report.Termination = $"TCC {key}".Trim();
                    report.ExceptionMessage = $"macOS 隐私保护终止进程。{report.Termination}";
                }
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
            // 渲染线程故障时，主线程的退出状态可帮助区分正常运行与关闭阶段的竞争。
            if (faulting != 0 && threads.ValueKind == JsonValueKind.Array && threads.GetArrayLength() > 0
                && threads[0].ValueKind == JsonValueKind.Object
                && threads[0].TryGetProperty("frames", out var main) && main.ValueKind == JsonValueKind.Array
                && main.EnumerateArray().Any(f => f.ValueKind == JsonValueKind.Object && GetString(f, "symbol") == "Environment_Exit"))
                frames.Add("[main thread] Environment_Exit");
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

/// <summary>逐条读取 Windows Application 日志，避免多条 XML 拼接、编码和本地化问题。</summary>
internal static class WindowsCrashParser
{
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static IEnumerable<CrashReport> Read(DateTime now)
    {
        const string filter = "*[System[(EventID=1000 or EventID=1026) and TimeCreated[timediff(@SystemTime) <= 2592000000]]]";
        var query = new EventLogQuery("Application", PathType.LogName, filter) { ReverseDirection = true };
        using var reader = new EventLogReader(query);
        while (true)
        {
            using var entry = reader.ReadEvent();
            if (entry == null) yield break;
            if (entry.ProviderName is not ("Application Error" or ".NET Runtime")) continue;
            CrashReport? report;
            try { report = Parse(entry.ToXml(), now); }
            catch (Exception ex) { Console.Error.WriteLine($"[crash] event skipped: {ex.GetType().Name}"); continue; }
            if (report != null) yield return report;
        }
    }

    internal static CrashReport? Parse(string xml, DateTime now)
    {
        var ev = XElement.Parse(xml);
        var started = now.AddDays(-30);
        var eventId = ev.Descendants().FirstOrDefault(e => e.Name.LocalName == "EventID")?.Value ?? "";
        if (eventId != "1000" && eventId != "1026")
        {
            return null;
        }
        var timeText = ev.Descendants().FirstOrDefault(e => e.Name.LocalName == "TimeCreated")
            ?.Attribute("SystemTime")?.Value;
        if (!DateTimeOffset.TryParse(timeText, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto))
        {
            return null;
        }
        var local = dto.ToLocalTime().DateTime;
        if (local < started || local > now.AddMinutes(2))
        {
            return null;
        }
        var data = ev.Descendants()
            .Where(e => e.Name.LocalName == "Data")
            .Select(e => (Name: e.Attribute("Name")?.Value ?? "", Value: e.Value ?? ""))
            .ToList();
        var allText = string.Join("\n", data.Select(d => d.Value));
        var name = data.FirstOrDefault(x => x.Name == "AppName").Value ?? data.FirstOrDefault().Value ?? "";
        if (eventId == "1000"
            ? !string.Equals(name.Split('\\').Last(), "AgentBrook.Helper.exe", StringComparison.OrdinalIgnoreCase)
            : !Regex.IsMatch(FirstNonEmptyLine(allText) ?? "", @"(?:^|[\\/:：\s])AgentBrook\.Helper\.exe\s*$", RegexOptions.IgnoreCase))
        {
            return null;
        }

        var report = new CrashReport
        {
            CrashType = eventId == "1026" ? CrashReport.TypeManaged : CrashReport.TypeNative,
            SourceFile = "Windows Event Log",
            OccurredAt = new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local)).ToString("O"),
            Id = CrashCollector.StableId($"win:{eventId}:{dto.UtcTicks}:{ev.Descendants().FirstOrDefault(x => x.Name.LocalName == "EventRecordID")?.Value}"),
            Os = RuntimeInformation.OSDescription,
            Arch = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
            Runtime = RuntimeInformation.FrameworkDescription,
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
            report.AppVersion = DataOf("AppVersion", 1);
            var pid = DataOf("ProcessId", 8);
            if (pid.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) pid = pid[2..];
            if (int.TryParse(pid, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var processId))
                report.Pid = processId;
            var modName = DataOf("ModuleName", 3);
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
            var execution = ev.Descendants().FirstOrDefault(e => e.Name.LocalName == "Execution");
            if (int.TryParse(execution?.Attribute("ProcessID")?.Value, out var pid)) report.Pid = pid;
            // 1026: Data 通常为多段文本（Application / Exception Info / Stack）
            var exceptionType = ExtractLabeledLine(allText, "Exception Type:");
            var message = ExtractLabeledLine(allText, "Message:");
            var stackIdx = allText.IndexOf("Stack:", StringComparison.OrdinalIgnoreCase);
            report.ExceptionType = exceptionType ?? ".NET Runtime";
            report.ExceptionMessage = message ?? FirstNonEmptyLine(allText) ?? "";
            if (stackIdx >= 0)
            {
                report.StackTrace = allText[(stackIdx + 6)..].Trim();
            }
        }
        return report;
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
