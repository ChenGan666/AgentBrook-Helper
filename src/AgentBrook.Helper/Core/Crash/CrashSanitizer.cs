using System.Text.RegularExpressions;

namespace AgentBrook.Helper.Core.Crash;

/// <summary>
/// 上传前的敏感信息脱敏：API Key、Bearer 令牌、密码字段与本机用户目录。
/// 崩溃日志可能带模型请求错误（含 Key 片段）或工作区绝对路径，后台不应落这些信息。
/// </summary>
internal static class CrashSanitizer
{
    private static readonly Regex BearerRe = new(
        @"(?i)(bearer\s+)[A-Za-z0-9._\-]{6,}", RegexOptions.Compiled);

    private static readonly Regex KeyValueRe = new(
        @"(?i)((?:api[_-]?key|access[_-]?token|refresh[_-]?token|token|secret|password|passwd|authorization)\s*[""']?\s*[:=]\s*[""']?)([^\s""',;}\]]{4,})",
        RegexOptions.Compiled);

    private static readonly Regex KeyPrefixRe = new(
        @"\b(sk|abk|ghp|gho|github_pat|AIza)[-_][A-Za-z0-9_-]{6,}", RegexOptions.Compiled);

    private static readonly Regex WinUserPathRe = new(
        @"(?i)([A-Z]:\\Users\\)[^\\\s]+", RegexOptions.Compiled);

    private static readonly Regex UrlCredentialRe = new(
        @"(?i)(https?://[^/\s:@]+:)[^@\s/]+@", RegexOptions.Compiled);

    public static string Sanitize(string? text, int maxChars = 0)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "";
        }
        var s = text;
        try
        {
            s = BearerRe.Replace(s, "$1***");
            s = KeyValueRe.Replace(s, "$1***");
            s = KeyPrefixRe.Replace(s, "$1-***");
            s = UrlCredentialRe.Replace(s, "$1***@");
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(home) && home.Length > 1)
            {
                s = s.Replace(home, "~", StringComparison.OrdinalIgnoreCase);
            }
            s = WinUserPathRe.Replace(s, "$1***");
        }
        catch
        {
            // 脱敏失败不阻断崩溃记录
        }
        if (maxChars > 0 && s.Length > maxChars)
        {
            s = s[..maxChars] + "…";
        }
        return s;
    }

    public static void SanitizeReport(CrashReport report)
    {
        report.ExceptionType = Sanitize(report.ExceptionType, 200);
        report.ExceptionMessage = Sanitize(report.ExceptionMessage, 2000);
        report.StackTrace = Sanitize(report.StackTrace, 12000);
        report.Signal = Sanitize(report.Signal, 200);
        report.Termination = Sanitize(report.Termination, 500);
        report.LogTail = Sanitize(report.LogTail, 8000);
        report.CauseDetail = Sanitize(report.CauseDetail, 1000);
        report.SourceFile = Sanitize(report.SourceFile, 400);
        foreach (var frame in report.TopFrames)
        {
            frame.Image = Sanitize(frame.Image, 200);
            frame.Symbol = Sanitize(frame.Symbol, 300);
            frame.Offset = Sanitize(frame.Offset, 80);
        }
    }
}
