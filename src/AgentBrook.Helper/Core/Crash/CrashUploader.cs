using System.Net.Http;
using System.Text;
using System.Text.Json;
using AgentBrook.Helper.Support;
using AgentBrook.Helper.Update;

namespace AgentBrook.Helper.Core.Crash;

/// <summary>
/// 崩溃反馈上报：把脱敏后的崩溃记录提交到后台 Service（POST /api/crash/report）。
/// 上报失败不影响本地留存；下次启动时按 reports/ 里未上报的记录补报。
/// </summary>
internal static class CrashUploader
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    /// <summary>上报用的 JSON 载荷（字段名与后台接口约定一致；内部可单测）。</summary>
    internal static object BuildPayload(CrashReport report)
    {
        var (fingerprint, hostname, _) = ClientFingerprint.Get();
        return new
        {
            report_id = report.Id,
            fingerprint,
            hostname,
            app_version = report.AppVersion,
            os = report.Os,
            arch = report.Arch,
            runtime = report.Runtime,
            occurred_at = report.OccurredAt,
            crash_type = report.CrashType,
            category = report.Category,
            cause_title = report.CauseTitle,
            cause_detail = report.CauseDetail,
            exception_type = report.ExceptionType,
            exception_message = report.ExceptionMessage,
            stack_trace = report.StackTrace,
            signal = report.Signal,
            termination = report.Termination,
            top_frames = report.TopFrames.Select(f => new
            {
                image = f.Image,
                symbol = f.Symbol,
                offset = f.Offset,
            }).ToArray(),
            log_tail = report.LogTail,
            source_file = report.SourceFile,
        };
    }

    /// <summary>上报单条崩溃记录并更新本地状态（uploaded/failed）。返回是否成功。</summary>
    public static async Task<bool> UploadAndSaveAsync(CrashReport report, string? root = null)
    {
        root ??= CrashRuntime.Root;
        if (string.Equals(report.SubmitState, "uploaded", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (string.IsNullOrWhiteSpace(report.Category))
        {
            var diag = CrashAnalyzer.Analyze(report);
            report.Category = diag.Category;
            report.CauseTitle = diag.TitleKey;
            report.CauseDetail = diag.Evidence;
        }
        try
        {
            var url = ResolveServiceUrl().TrimEnd('/') + "/api/crash/report";
            var json = JsonSerializer.Serialize(BuildPayload(report));
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var resp = await Http.PostAsync(url, content).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            var ok = false;
            string? serverId = null;
            try
            {
                using var doc = JsonDocument.Parse(body);
                var rootEl = doc.RootElement;
                if (rootEl.ValueKind == JsonValueKind.Object
                    && rootEl.TryGetProperty("code", out var code) && code.TryGetInt32(out var codeValue))
                {
                    ok = codeValue == 0;
                    if (rootEl.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
                        && data.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
                    {
                        serverId = idEl.GetString();
                    }
                    if (!ok && rootEl.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.String)
                    {
                        Console.Error.WriteLine($"[crash] upload rejected: {msg.GetString()}");
                    }
                }
            }
            catch
            {
                ok = false;   // 非 JSON 响应不当作成功
            }
            ok = ok && resp.IsSuccessStatusCode;
            if (ok)
            {
                report.SubmitState = "uploaded";
                report.ServerId = serverId ?? report.Id;
                report.UploadedAt = DateTimeOffset.Now.ToString("O");
                PersistUploadState(root, report);
                return true;
            }
            Console.Error.WriteLine($"[crash] upload failed http={(int)resp.StatusCode} body={Truncate(body, 200)}");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[crash] upload error: {ex.Message}");
        }
        report.SubmitState = "failed";
        PersistUploadState(root, report);
        return false;
    }

    /// <summary>把上报状态合并回磁盘记录（不覆盖用户已做的忽略/修复操作）。</summary>
    private static void PersistUploadState(string root, CrashReport report)
    {
        if (string.IsNullOrEmpty(root))
        {
            return;
        }
        try
        {
            var path = CrashStorage.ReportPath(root, report.Id);
            var disk = CrashStorage.LoadReportFile(path);
            if (disk is null)
            {
                CrashStorage.SaveReport(root, report);
                return;
            }
            disk.SubmitState = report.SubmitState;
            disk.ServerId = report.ServerId;
            disk.UploadedAt = report.UploadedAt;
            if (string.IsNullOrWhiteSpace(disk.Category) && !string.IsNullOrWhiteSpace(report.Category))
            {
                disk.Category = report.Category;
                disk.CauseTitle = report.CauseTitle;
                disk.CauseDetail = report.CauseDetail;
            }
            CrashStorage.SaveReport(root, disk);
        }
        catch
        {
            CrashStorage.SaveReport(root, report);
        }
    }

    /// <summary>补报此前失败/未提交的记录（启动时后台静默执行；不抛异常）。</summary>
    public static async Task RetryPendingAsync(string? root = null)
    {
        try
        {
            root ??= CrashRuntime.Root;
            if (string.IsNullOrEmpty(root))
            {
                return;
            }
            var reports = CrashStorage.LoadReports(root)
                .Where(r => !string.Equals(r.SubmitState, "uploaded", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(r => r.OccurredAt, StringComparer.Ordinal)
                .Take(10)
                .ToList();
            foreach (var report in reports)
            {
                await UploadAndSaveAsync(report, root).ConfigureAwait(false);
            }
        }
        catch
        {
            // 补报失败静默，下次启动再试
        }
    }

    /// <summary>后台服务地址：优先沿用更新服务地址（自建/测试环境一致），默认官方 Service。</summary>
    internal static string ResolveServiceUrl()
    {
        try
        {
            var saved = UiPrefs.Load<string>("update-service-url.json");
            if (!string.IsNullOrWhiteSpace(saved) && !AutoUpdater.IsLegacyDefaultServiceUrl(saved))
            {
                var url = saved.Trim().TrimEnd('/');
                const string suffix = "/api/update/version";
                if (url.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    url = url[..^suffix.Length].TrimEnd('/');
                }
                return url;
            }
        }
        catch
        {
            // 读取偏好失败回退官方地址
        }
        return AutoUpdater.DefaultServiceUrl;
    }

    private static string Truncate(string? s, int max) =>
        string.IsNullOrEmpty(s) ? "" : (s.Length > max ? s[..max] + "…" : s);
}
