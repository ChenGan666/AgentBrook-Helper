using System.Text.Json;
using AgentBrook.Plugin.Abstractions;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("AgentBrook.Plugin.Browser.Tests")]

namespace AgentBrook.Plugin.Browser;

/// <summary>
/// 浏览器自动化插件（doc/Browser v2.0）。B1 冻结契约与骨架，B2.1 起接入引擎与会话：
/// Playwright 驱动随插件包分发，浏览器制品由 B3 安装；会话状态只由 BrowserRuntime 写入。
/// 设置经 ISettingsContributor 声明式贡献（文案按 host.Language 三语），生命周期符合 doc/19：
/// ShutdownAsync 幂等释放会话与驱动，无遗留子进程（B0.9 实测）。
/// </summary>
[PluginEntry("browser-automation")]
public sealed class BrowserPlugin : IHelperPlugin, ISettingsContributor, IBrowserAutomationCapability, IBrowserDragCapability
{
    internal const string KeyEnabled = "browser.enabled";
    internal const string KeyIdleMinutes = "browser.idle_minutes";
    internal const string KeyViewport = "browser.viewport";
    internal const string KeyLaunchMode = "browser.launch_mode";

    internal static readonly string[] ViewportChoices = ["1280 × 800", "1440 × 900", "1920 × 1080"];

    /// <summary>启动模式：无头（默认）或可见窗口；存语言中立值，显示走三语文案。</summary>
    internal static readonly string[] LaunchModes = ["headless", "visible"];

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private IPluginHostContext? _host;
    private BrowserRuntime? _runtime;
    private int _shutdownCalls;

    public string Id => "browser-automation";

    public string DisplayName => "浏览器自动化";

    public string Version => "1.0.0";

    public string Icon => "🌐";

    public Task InitializeAsync(IPluginHostContext host, CancellationToken cancellationToken = default)
    {
        _host = host;

        // 设置缺省补默认值（宿主 slider 默认显示 (min+max)/2，必须显式落盘默认）
        var settings = ReadSettings();
        var changed = false;
        foreach (var (key, value) in new (string Key, object Value)[]
                 {
                     (KeyEnabled, true),
                     (KeyIdleMinutes, 10.0),
                     (KeyViewport, ViewportChoices[0]),
                     (KeyLaunchMode, LaunchModes[0]),
                 })
        {
            if (settings.ContainsKey(key)) continue;
            settings[key] = JsonSerializer.SerializeToElement(value);
            changed = true;
        }
        if (changed) host.Settings.SetSettingsJson(JsonSerializer.Serialize(settings, JsonOpts));

        var pluginDir = Path.GetDirectoryName(typeof(BrowserPlugin).Assembly.Location) ?? AppContext.BaseDirectory;
        _runtime = new BrowserRuntime(host, pluginDir)
        {
            IdleTimeout = TimeSpan.FromMinutes(IdleMinutes()),
        };

        host.Log($"[browser] 已初始化：{(_runtime.EngineState == BrowserEngineState.Ready ? "引擎已就绪" : "引擎未安装")}，" +
                 $"空闲 {IdleMinutes():F0} 分钟，视口 {ViewportText()}，Profile={Path.Combine(host.WorkspaceRoot, "browser", "profiles", "default")}");
        return Task.CompletedTask;
    }

    public async Task ShutdownAsync()
    {
        if (Interlocked.Increment(ref _shutdownCalls) > 1) return;
        try
        {
            if (_runtime is not null)
            {
                await _runtime.DisposeAsync();
                _host?.Log("[browser] 已关闭：会话与驱动已释放");
            }
        }
        catch (Exception exception)
        {
            _host?.Log($"[browser] 关闭异常：{exception.Message}");
        }
    }

    // ── 设置 ────────────────────────────────────────────────────────────

    public string SettingsSchemaJson() => JsonSerializer.Serialize(new
    {
        groups = new object[]
        {
            new
            {
                title = L("状态", "Status", "Status"),
                items = (object[])
                [
                    new { key = "browser.status", type = "note", title = StatusText() },
                ],
            },
            new
            {
                title = L("常规", "General", "Umum"),
                items = (object[])
                [
                    new
                    {
                        key = KeyEnabled, type = "toggle",
                        title = L("启用浏览器自动化", "Enable browser automation", "Aktifkan otomasi peramban"),
                    },
                    new
                    {
                        key = KeyIdleMinutes, type = "slider",
                        title = L("空闲超时（分钟）", "Idle timeout (minutes)", "Batas diam (menit)"),
                        min = 1.0, max = 30.0, step = 1.0,
                    },
                    new
                    {
                        key = KeyViewport, type = "choice",
                        title = L("浏览器视口", "Browser viewport", "Viewport peramban"),
                        choices = ViewportChoices,
                    },
                    new
                    {
                        key = KeyLaunchMode, type = "choice",
                        title = L("启动模式", "Launch mode", "Mode peluncuran"),
                        choices = new[]
                        {
                            L("无头（不弹窗口）", "Headless (no window)", "Headless (tanpa jendela)"),
                            L("可见窗口（调试/人工登录）", "Visible window (debug / manual login)", "Jendela terlihat (debug / login manual)"),
                        },
                    },
                    new
                    {
                        key = "browser.remove", type = "action", action = "remove-browser",
                        title = L("删除已下载引擎（Profile 保留）", "Remove downloaded engine (profile kept)", "Hapus mesin terunduh (profil disimpan)"),
                    },
                ],
            },
        },
    });

    public string GetSettingsJson() => JsonSerializer.Serialize(ReadSettings(), JsonOpts);

    public void SetSettingsJson(string json)
    {
        if (_host is null) return;
        var merged = ReadSettings();
        try
        {
            using var doc = JsonDocument.Parse(json);
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                merged[property.Name] = JsonSerializer.SerializeToElement(property.Value);
            }
        }
        catch (Exception exception)
        {
            _host.Log($"[browser] 设置解析失败：{exception.Message}");
            return;
        }
        _host.Settings.SetSettingsJson(JsonSerializer.Serialize(merged, JsonOpts));
        if (_runtime is not null) _runtime.IdleTimeout = TimeSpan.FromMinutes(IdleMinutes());
    }

    public IReadOnlyList<string> Actions { get; } = ["install-browser", "remove-browser"];

    public async Task<PluginActionResult> RunActionAsync(string action, string? argumentsJson = null,
        IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        if (_host is null) return new PluginActionResult(false, "plugin-not-initialized");
        var pluginDir = Path.GetDirectoryName(typeof(BrowserPlugin).Assembly.Location) ?? AppContext.BaseDirectory;
        if (action == "remove-browser")
        {
            if (_runtime?.Current is not null)
                return new PluginActionResult(false, L("会话进行中，先关闭浏览器再删除", "Close the session before removing", "Tutup sesi sebelum menghapus"));
            try
            {
                var root = Path.Combine(pluginDir, "browsers");
                if (Directory.Exists(root)) Directory.Delete(root, true);
                _runtime?.RefreshEngine();
                return new PluginActionResult(true, L("引擎已删除（Profile 保留）", "Engine removed (profile kept)", "Mesin dihapus (profil disimpan)"));
            }
            catch (Exception exception)
            {
                return new PluginActionResult(false, exception.Message);
            }
        }
        if (action != "install-browser") return new PluginActionResult(false, "unknown-action");
        var installer = new EngineInstaller(pluginDir, _host.Download, _host.Log, SelfCheckAsync);
        var (ok, message) = await installer.InstallAsync(progress, cancellationToken);
        if (ok) _runtime?.RefreshEngine();
        return new PluginActionResult(ok, message);
    }

    /// <summary>安装自检：一次性 Profile 启动并导航，不占用用户 Profile。</summary>
    private static async Task SelfCheckAsync(string executablePath)
    {
        using var playwright = await Microsoft.Playwright.Playwright.CreateAsync();
        var profile = Path.Combine(Path.GetTempPath(), "agentbrook-browser-selfcheck-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            await using var context = await playwright.Chromium.LaunchPersistentContextAsync(profile, new()
            {
                Headless = true,
                ExecutablePath = executablePath,
                Timeout = 120_000,   // 新解压制品首次启动偏慢（B0.10）
            });
            await context.Pages[0].GotoAsync("about:blank");
        }
        finally
        {
            try { Directory.Delete(profile, true); } catch { /* 自检残留不影响结论 */ }
        }
    }

    internal bool Enabled => ReadBool(KeyEnabled, true);

    internal double IdleMinutes() => ReadDouble(KeyIdleMinutes, 10.0);

    internal string ViewportText() => ReadString(KeyViewport) is { Length: > 0 } value ? value : ViewportChoices[0];

    // ── 能力（B2.1：引擎与会话） ─────────────────────────────────────────

    public BrowserEngineState EngineState => _runtime?.EngineState ?? BrowserEngineState.NotInstalled;

    public BrowserSessionState? Current => _runtime?.Current;

    public BrowserFrame? LatestFrame => _runtime?.LatestFrame;

    public event Action? StateChanged
    {
        add { if (_runtime is not null) _runtime.StateChanged += value; }
        remove { if (_runtime is not null) _runtime.StateChanged -= value; }
    }

    public event Action<BrowserStep>? StepReported
    {
        add { if (_runtime is not null) _runtime.StepReported += value; }
        remove { if (_runtime is not null) _runtime.StepReported -= value; }
    }

    public Task<BrowserOpResult> StartAsync(BrowserInvocationContext context, BrowserStartOptions options,
        CancellationToken cancellationToken = default)
    {
        if (!Enabled) return Task.FromResult(Disabled());
        return Use(runtime => runtime.StartAsync(context, EffectiveOptions(options), cancellationToken));
    }

    public Task<BrowserOpResult> StopAsync(BrowserInvocationContext context, CancellationToken cancellationToken = default) =>
        Use(runtime => runtime.StopAsync(context, cancellationToken));

    public Task<BrowserOpResult> CancelTaskAsync(BrowserInvocationContext context, CancellationToken cancellationToken = default) =>
        Use(runtime => runtime.CancelTaskAsync(context, cancellationToken));

    public Task<BrowserOpResult> PauseAsync(BrowserInvocationContext context, CancellationToken cancellationToken = default) =>
        Use(runtime => runtime.PauseAsync(context, cancellationToken));

    public Task<BrowserOpResult> ResumeAsync(BrowserInvocationContext context, CancellationToken cancellationToken = default) =>
        Use(runtime => runtime.ResumeAsync(context, cancellationToken));

    public Task<BrowserOpResult> ListPagesAsync(BrowserInvocationContext context, CancellationToken cancellationToken = default) =>
        Use(runtime => runtime.ListPagesAsync(context, cancellationToken));

    public Task<BrowserOpResult> NavigateAsync(BrowserInvocationContext context, string url,
        CancellationToken cancellationToken = default) => Use(runtime => runtime.NavigateAsync(context, url, cancellationToken));

    public Task<BrowserOpResult> BackAsync(BrowserInvocationContext context, CancellationToken cancellationToken = default) =>
        Use(runtime => runtime.BackAsync(context, cancellationToken));

    // 以下能力按计划在 B2.2–B2.4 实装；在此之前返回插件内部占位码，不写入契约。
    public Task<BrowserOpResult> RequestUserTakeOverAsync(BrowserInvocationContext context, BrowserTakeOverMode mode,
        CancellationToken cancellationToken = default) => Use(runtime => runtime.RequestUserTakeOverAsync(context, mode, cancellationToken));

    public Task<BrowserOpResult> FinishUserTakeOverAsync(BrowserInvocationContext context, CancellationToken cancellationToken = default) =>
        Use(runtime => runtime.FinishUserTakeOverAsync(context, cancellationToken));

    public Task<BrowserOpResult> InputAsync(BrowserInvocationContext context, BrowserInputEvent input,
        CancellationToken cancellationToken = default) => Use(runtime => runtime.InputAsync(context, input, cancellationToken));

    public Task<BrowserOpResult> SwitchPageAsync(BrowserInvocationContext context, string pageId,
        CancellationToken cancellationToken = default) => Use(runtime => runtime.SwitchPageAsync(context, pageId, cancellationToken));

    public Task<BrowserOpResult> SnapshotAsync(BrowserInvocationContext context, BrowserSnapshotRequest request,
        CancellationToken cancellationToken = default) => Use(runtime => runtime.SnapshotAsync(context, request, cancellationToken));

    public Task<BrowserOpResult> ClickAsync(BrowserInvocationContext context, BrowserTargetRequest target,
        CancellationToken cancellationToken = default) => Use(runtime => runtime.ClickAsync(context, target, cancellationToken));

    public Task<BrowserOpResult> FillAsync(BrowserInvocationContext context, BrowserFillRequest request,
        CancellationToken cancellationToken = default) => Use(runtime => runtime.FillAsync(context, request, cancellationToken));

    public Task<BrowserOpResult> SubmitAsync(BrowserInvocationContext context, BrowserTargetRequest target,
        CancellationToken cancellationToken = default) => Use(runtime => runtime.SubmitAsync(context, target, cancellationToken));

    public Task<BrowserOpResult> ExtractAsync(BrowserInvocationContext context, BrowserExtractRequest request,
        CancellationToken cancellationToken = default) => Use(runtime => runtime.ExtractAsync(context, request, cancellationToken));

    public Task<BrowserOpResult> ScrollAsync(BrowserInvocationContext context, BrowserScrollRequest request,
        CancellationToken cancellationToken = default) => Use(runtime => runtime.ScrollAsync(context, request, cancellationToken));

    public Task<BrowserOpResult> DragAsync(BrowserInvocationContext context, BrowserDragRequest request,
        CancellationToken cancellationToken = default) => Use(runtime => runtime.DragAsync(context, request, cancellationToken));

    public Task<BrowserOpResult> WaitAsync(BrowserInvocationContext context, BrowserWaitRequest request,
        CancellationToken cancellationToken = default) => Use(runtime => runtime.WaitAsync(context, request, cancellationToken));

    public Task<BrowserOpResult> LoginAsync(BrowserInvocationContext context, string url,
        CancellationToken cancellationToken = default) => NotImplemented();

    public Task<BrowserOpResult> ResolvePendingActionAsync(BrowserInvocationContext context, string actionId, bool approve,
        CancellationToken cancellationToken = default) => Use(runtime => runtime.ResolvePendingActionAsync(context, actionId, approve, cancellationToken));

    // ── 内部 ────────────────────────────────────────────────────────────

    /// <summary>设置页的视口与启动模式生效（工具不传这两项）。</summary>
    internal BrowserStartOptions EffectiveOptions(BrowserStartOptions requested)
    {
        var mode = ReadString(KeyLaunchMode) ?? LaunchModes[0];
        var visible = mode.Contains("visible", StringComparison.OrdinalIgnoreCase) || mode.Contains("可见");
        var viewport = ViewportText().Split('×');
        var width = viewport.Length == 2 && int.TryParse(viewport[0].Trim(), out var parsedWidth) ? parsedWidth : requested.ViewportWidth;
        var height = viewport.Length == 2 && int.TryParse(viewport[1].Trim(), out var parsedHeight) ? parsedHeight : requested.ViewportHeight;
        return new BrowserStartOptions
        {
            Headless = !visible,
            ViewportWidth = width,
            ViewportHeight = height,
        };
    }

    private Task<BrowserOpResult> Use(Func<BrowserRuntime, Task<BrowserOpResult>> action) =>
        _runtime is null ? Task.FromResult(NotReady()) : action(_runtime);

    private Task<BrowserOpResult> NotImplemented() =>
        _runtime is null ? Task.FromResult(NotReady()) : _runtime.NotImplementedAsync();

    private static BrowserOpResult NotReady() => new()
    {
        Ok = false,
        Code = BrowserErrorCodes.EngineNotReady,
        Outcome = BrowserOutcome.NotExecuted,
        Retryable = true,
        NextAction = "install-browser",
    };

    private static BrowserOpResult Disabled() => new()
    {
        Ok = false,
        Code = BrowserErrorCodes.PluginDisabled,
        Outcome = BrowserOutcome.NotExecuted,
        Retryable = false,
    };

    private string StatusText()
    {
        var installed = _host is null
            ? null
            : EngineInstaller.ReadInstalledVersion(
                Path.GetDirectoryName(typeof(BrowserPlugin).Assembly.Location) ?? AppContext.BaseDirectory);
        if (installed is not null)
            return L($"已安装 Chromium {installed}", $"Chromium {installed} installed", $"Chromium {installed} terpasang");
        return EngineState switch
        {
        BrowserEngineState.Ready => L("引擎已就绪", "Engine ready", "Mesin siap"),
        BrowserEngineState.Installing => L("正在安装引擎", "Installing engine", "Memasang mesin"),
        BrowserEngineState.Faulted => L("引擎异常，请重新安装", "Engine faulted — reinstall", "Mesin bermasalah — pasang ulang"),
            _ => L("引擎未下载——点“安装引擎”下载", "Engine not downloaded — use Install engine",
                "Mesin belum diunduh — gunakan Pasang mesin"),
        };
    }

    private Dictionary<string, JsonElement> ReadSettings()
    {
        var dict = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var raw = _host?.Settings.GetSettingsJson();
            if (!string.IsNullOrWhiteSpace(raw))
            {
                using var doc = JsonDocument.Parse(raw);
                foreach (var property in doc.RootElement.EnumerateObject())
                    dict[property.Name] = JsonSerializer.SerializeToElement(property.Value);
            }
        }
        catch { /* 损坏设置回退默认 */ }
        return dict;
    }

    private bool ReadBool(string key, bool fallback) =>
        ReadSettings().TryGetValue(key, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : fallback;

    private double ReadDouble(string key, double fallback) =>
        ReadSettings().TryGetValue(key, out var value) && value.TryGetDouble(out var number) ? number : fallback;

    private string? ReadString(string key) =>
        ReadSettings().TryGetValue(key, out var value) ? value.ToString() : null;

    private string L(string zh, string en, string id) => _host?.Language switch
    {
        "en" => en,
        "id" => id,
        _ => zh,
    };
}
