namespace AgentBrook.Helper.Core.Crash;

/// <summary>
/// 崩溃归类（规则分析，不依赖模型）：把异常消息/堆栈/原生帧与最近日志里的特征词归到已知原因，
/// 气泡据此提示原因；用户确认修复时把证据与报告路径交给主 Agent 进一步诊断处理。
/// </summary>
internal static class CrashAnalyzer
{
    private static readonly (string Pattern, string Category, string TitleKey)[] Rules =
    {
        // 配置/模型问题（先于权限判断：401 等认证失败容易误命中 permission 关键词）
        (@"no usable chat model|model configuration|invalid api key|api[\s_-]?key.*(invalid|missing|empty|not set)|missing api key|401 unauthorized|authenticationerror|模型.*(未配置|配置缺失|无效)|未配置模型",
            CrashCategories.Config, "ui.crash.cause.config"),
        (@"operation not permitted|permission denied|permissiondenied|unauthorizedaccess|access denied|eacces|eperm|not authorized|tcc|avauthorization|avaudio|kAudioQueueErr|屏幕录制|辅助功能|麦克风权限|权限未授权|权限被拒|拒绝.*权限|accessibility permission|screen recording|nsmicrophone",
            CrashCategories.Permission, "ui.crash.cause.permission"),
        (@"playwright|chromium|chrome-headless|chrome\.exe|browser_type|browser_navigate|browser plugin|browserplugin|plugins[/\\]browser|browser_tools|browserhost|webview2|msedge",
            CrashCategories.Browser, "ui.crash.cause.browser"),
        (@"libavalonianative|renderTimerLoop|iosurfacerendertarget|avnsoftware|avnskia|skia|opengl|metal|gpu|渲染线程|rendering",
            CrashCategories.Render, "ui.crash.cause.render"),
        (@"pluginhost|pluginregistry|pluginmanager|plugins[/\\][a-z0-9_-]+|插件.*(异常|崩溃|加载失败)|pluginexception",
            CrashCategories.Plugin, "ui.crash.cause.plugin"),
        (@"no space left|disk full|enospc|disk quota|磁盘空间不足|磁盘已满",
            CrashCategories.Disk, "ui.crash.cause.disk"),
        (@"outofmemory|out of memory|cannot allocate memory|bad_alloc|\boom\b|内存不足",
            CrashCategories.Memory, "ui.crash.cause.memory"),
    };

    public static CrashDiagnosis Analyze(CrashReport report)
    {
        if (report.ExceptionType == "UnconfirmedExit")
            return Build(CrashCategories.Unknown, "ui.crash.cause.unknown", report.ExceptionMessage);
        if (report.Termination?.StartsWith("TCC", StringComparison.OrdinalIgnoreCase) == true)
            return Build(CrashCategories.Permission, "ui.crash.cause.permission", report.ExceptionMessage);

        // 强证据（异常/原生栈帧）优先；弱证据（日志尾部）兜底
        var strong = string.Join("\n", new[]
        {
            report.ExceptionType,
            report.ExceptionMessage,
            report.StackTrace,
            report.Signal,
            report.Termination,
            string.Join("\n", report.TopFrames.Select(f => $"{f.Image} {f.Symbol}")),
        });

        if (report.StackTrace.Contains("[main thread] Environment_Exit", StringComparison.Ordinal)
            && report.TopFrames.Any(f => f.Symbol.Contains("AvnSoftwareRenderTarget::SetFrame", StringComparison.Ordinal)))
            return Build(CrashCategories.Render, "ui.crash.cause.render",
                "Environment_Exit / AvnSoftwareRenderTarget::SetFrame (macOS)");

        foreach (var rule in Rules)
        {
            var match = MatchEvidence(strong, rule.Pattern);
            if (match is not null)
            {
                return Build(rule.Category, rule.TitleKey, match);
            }
        }

        // 原生崩溃中常见的界面渲染栈帧（无显式库名时按帧名兜底）
        var frameText = string.Join(" ", report.TopFrames.Select(f => f.Image + " " + f.Symbol));
        if (frameText.Contains("Avalonia", StringComparison.OrdinalIgnoreCase)
            || frameText.Contains("RenderTimer", StringComparison.OrdinalIgnoreCase))
        {
            var firstFrame = FirstFrameText(report);
            if (!string.IsNullOrEmpty(firstFrame) && frameText.Length > 0)
            {
                return Build(CrashCategories.Render, "ui.crash.cause.render", firstFrame);
            }
        }

        foreach (var rule in Rules)
        {
            var match = MatchEvidence(report.LogTail, rule.Pattern);
            if (match is not null)
            {
                return Build(rule.Category, rule.TitleKey, match);
            }
        }

        // 兜底：尽量给出可读的异常/信号 + 首帧
        var evidence = !string.IsNullOrWhiteSpace(report.ExceptionType)
            ? $"{report.ExceptionType}: {report.ExceptionMessage}".Trim(':', ' ')
            : FirstFrameText(report);
        if (string.IsNullOrWhiteSpace(evidence) && !string.IsNullOrWhiteSpace(report.Signal))
        {
            evidence = report.Signal;
        }
        if (string.IsNullOrWhiteSpace(evidence))
        {
            evidence = CrashCategories.Unknown;
        }
        return Build(CrashCategories.Unknown, "ui.crash.cause.unknown", evidence);
    }

    private static CrashDiagnosis Build(string category, string titleKey, string evidence)
    {
        evidence = (evidence ?? "").Trim();
        if (evidence.Length > 180)
        {
            evidence = evidence[..180] + "…";
        }
        return new CrashDiagnosis
        {
            Category = category,
            TitleKey = titleKey,
            Evidence = evidence,
            CanFix = true,
        };
    }

    /// <summary>在文本中找规则匹配：优先返回命中的那一行（便于气泡/后台展示证据）。</summary>
    private static string? MatchEvidence(string? text, string pattern)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }
        try
        {
            var match = System.Text.RegularExpressions.Regex.Match(
                text, pattern,
                System.Text.RegularExpressions.RegexOptions.IgnoreCase
                | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
            if (match.Success)
            {
                // 取匹配所在行（截断到 180 字）
                var lineStart = text.LastIndexOf('\n', Math.Max(0, match.Index));
                var lineEnd = text.IndexOf('\n', match.Index);
                if (lineStart < 0) lineStart = 0; else lineStart++;
                if (lineEnd < 0) lineEnd = text.Length;
                var line = text[lineStart..lineEnd].Trim();
                if (line.Length == 0)
                {
                    line = match.Value;
                }
                return line;
            }
        }
        catch
        {
            // 规则异常不影响兜底
        }
        return null;
    }

    private static string FirstFrameText(CrashReport report)
    {
        var f = report.TopFrames.FirstOrDefault();
        if (f is null)
        {
            return "";
        }
        return string.IsNullOrWhiteSpace(f.Symbol) ? f.Image : $"{f.Image} {f.Symbol}";
    }

    /// <summary>归类对应的 I18n key（气泡展示与修复提示共用）。</summary>
    public static string TitleKeyFor(string? category) => category switch
    {
        CrashCategories.Permission => "ui.crash.cause.permission",
        CrashCategories.Browser => "ui.crash.cause.browser",
        CrashCategories.Render => "ui.crash.cause.render",
        CrashCategories.Config => "ui.crash.cause.config",
        CrashCategories.Memory => "ui.crash.cause.memory",
        CrashCategories.Plugin => "ui.crash.cause.plugin",
        CrashCategories.Disk => "ui.crash.cause.disk",
        _ => "ui.crash.cause.unknown",
    };
}
