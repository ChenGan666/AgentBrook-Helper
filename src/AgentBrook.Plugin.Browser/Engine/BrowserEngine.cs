using AgentBrook.Plugin.Abstractions;
using Microsoft.Playwright;

namespace AgentBrook.Plugin.Browser;

/// <summary>引擎定位：插件局部制品优先（B3 的 browsers/ 目录），其次进程环境变量，最后平台默认缓存（开发与自检）。</summary>
internal static class BrowserEngineLocator
{
    private static readonly string[] ExecutableNames = OperatingSystem.IsWindows()
        ? ["chrome.exe"]
        : OperatingSystem.IsMacOS()
            ? ["Google Chrome for Testing", "Chromium"]
            : ["chrome"];

    /// <summary>找到最新 revision 的主程序；没有返回 null（引擎未安装）。</summary>
    public static string? Resolve(string pluginDir)
    {
        foreach (var root in Roots(pluginDir))
        {
            if (!Directory.Exists(root)) continue;
            var revisions = Directory.EnumerateDirectories(root, "chromium-*")
                .OrderByDescending(RevisionOf)
                .ToList();
            foreach (var revision in revisions)
            {
                foreach (var name in ExecutableNames)
                {
                    var found = Directory.EnumerateFiles(revision, name, new EnumerationOptions
                    {
                        RecurseSubdirectories = true,
                        IgnoreInaccessible = true,
                        MaxRecursionDepth = 6,
                    }).FirstOrDefault();
                    if (found is not null) return found;
                }
            }
        }
        return null;
    }

    private static IEnumerable<string> Roots(string pluginDir)
    {
        yield return Path.Combine(pluginDir, "browsers");   // 插件局部制品优先（B3 安装位置）
        var env = Environment.GetEnvironmentVariable("PLAYWRIGHT_BROWSERS_PATH");
        if (!string.IsNullOrWhiteSpace(env) && env != "0") yield return env;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        yield return OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ms-playwright")
            : OperatingSystem.IsMacOS()
                ? Path.Combine(home, "Library", "Caches", "ms-playwright")
                : Path.Combine(home, ".cache", "ms-playwright");
    }

    private static int RevisionOf(string path)
    {
        var name = Path.GetFileName(path);
        return int.TryParse(name.AsSpan(name.LastIndexOf('-') + 1), out var revision) ? revision : 0;
    }
}

/// <summary>Profile 已被其他进程占用（不清理、不删除锁，交给用户处理）。</summary>
internal sealed class BrowserProfileBusyException : Exception
{
    public BrowserProfileBusyException()
        : base("浏览器 Profile 正被其他进程占用") { }
}

/// <summary>引擎制品缺失或无法启动（引导安装，不自动下载）。</summary>
internal sealed class BrowserEngineUnavailableException(string message) : Exception(message);

/// <summary>
/// 引擎：Playwright 驱动 + 持久化上下文 + Profile 独占锁。会话层只通过这里启动/关闭浏览器，
/// 关闭时一并释放驱动（B0 实测驱动与浏览器随宿主消失退出，无孤儿）。
/// </summary>
internal sealed class BrowserEngine(string pluginDir, Action<string> log)
{
    private IPlaywright? _playwright;
    private IBrowserContext? _context;
    private FileStream? _profileLock;
    private bool _stopping;

    /// <summary>意外断开（不是我们调的关闭）——由会话层决定是否恢复。</summary>
    public event Action? ClosedUnexpectedly;

    private string? _executablePath = BrowserEngineLocator.Resolve(pluginDir);

    public BrowserEngineState State { get; set; } =
        BrowserEngineLocator.Resolve(pluginDir) is null ? BrowserEngineState.NotInstalled : BrowserEngineState.Ready;

    public string? ExecutablePath => _executablePath;

    /// <summary>安装完成后重新定位制品（不打断现有会话）。</summary>
    public void Refresh()
    {
        _executablePath = BrowserEngineLocator.Resolve(pluginDir);
        if (_executablePath is null && State == BrowserEngineState.Ready) State = BrowserEngineState.NotInstalled;
        if (_executablePath is not null && State == BrowserEngineState.NotInstalled) State = BrowserEngineState.Ready;
    }

    public IBrowserContext? Context => _context;

    public async Task<IBrowserContext> LaunchAsync(string profileDir, BrowserStartOptions options,
        CancellationToken cancellationToken = default)
    {
        if (_context is not null) return _context;
        Directory.CreateDirectory(profileDir);
        _profileLock = AcquireProfileLock(profileDir);   // 占用时抛 BrowserProfileBusyException，不动 Profile
        _stopping = false;
        _playwright ??= await Playwright.CreateAsync();
        try
        {
            var context = await _playwright.Chromium.LaunchPersistentContextAsync(profileDir, new()
            {
                Headless = options.Headless,
                ExecutablePath = ExecutablePath,
                ViewportSize = new() { Width = options.ViewportWidth, Height = options.ViewportHeight },
            });
            context.Close += OnContextClosed;
            _context = context;
            State = BrowserEngineState.Ready;
            return context;
        }
        catch (PlaywrightException exception)
        {
            await StopAsync();
            if (exception.Message.Contains("Executable", StringComparison.OrdinalIgnoreCase)
                || exception.Message.Contains("executable", StringComparison.OrdinalIgnoreCase))
            {
                State = BrowserEngineState.NotInstalled;
                throw new BrowserEngineUnavailableException(exception.Message);
            }
            State = BrowserEngineState.Faulted;
            throw;
        }
    }

    private void OnContextClosed(object? sender, IBrowserContext context)
    {
        if (_stopping) return;
        ClosedUnexpectedly?.Invoke();
    }

    /// <summary>幂等关闭：关上下文 → 释放驱动 → 放 Profile 锁。</summary>
    public async Task StopAsync()
    {
        _stopping = true;
        var context = _context;
        _context = null;
        if (context is not null)
        {
            context.Close -= OnContextClosed;
            try { await context.CloseAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (Exception exception) { log($"[browser] 关闭上下文异常（随后释放驱动）：{exception.Message}"); }
        }
        try { _playwright?.Dispose(); }
        catch (Exception exception) { log($"[browser] 驱动释放异常：{exception.Message}"); }
        _playwright = null;
        _profileLock?.Dispose();
        _profileLock = null;
    }

    private static FileStream AcquireProfileLock(string profileDir)
    {
        var path = Path.Combine(profileDir, ".agentbrook-profile.lock");
        try
        {
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            throw new BrowserProfileBusyException();
        }
    }
}
