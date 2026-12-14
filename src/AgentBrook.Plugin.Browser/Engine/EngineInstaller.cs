using AgentBrook.Plugin.Abstractions;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace AgentBrook.Plugin.Browser;

/// <summary>
/// B3：引擎制品安装（自建源）。下载 → 大小/哈希校验 → 保留权限位与符号链接解压 → 结构检查 →
/// 一次性 Profile 启动自检 → 原子激活到 `{pluginDir}/browsers/chromium-{revision}` 并记录 current.json。
/// 失败只清理本次暂存区，旧版本保持可用（07 §2）；不在 Initialize 里自动下载。
/// </summary>
internal sealed class EngineInstaller(string pluginDir, IPluginDownloadService download, Action<string> log,
    Func<string, Task> smokeTest)
{
    public const string DefaultManifestUrl =
        "https://helper.agentbrook.com/updated/plugin/browser-automation/engines.json";

    private sealed class Manifest
    {
        public int SchemaVersion { get; set; } = 1;
        public List<Engine> Engines { get; set; } = [];
    }

    private sealed class Engine
    {
        public string Revision { get; set; } = "";
        public string Version { get; set; } = "";
        public Dictionary<string, Package> Platforms { get; set; } = [];
    }

    private sealed class Package
    {
        public string Url { get; set; } = "";
        public string Sha256 { get; set; } = "";
        public long Size { get; set; }
        public string Entry { get; set; } = "";
    }

    private sealed record Record(string Revision, string Version, string Entry, DateTimeOffset ActivatedAt);

    public string ManifestUrl { get; set; } = DefaultManifestUrl;

    public string Root => Path.Combine(pluginDir, "browsers");

    public string? CurrentEntry => ReadRecord() is { } record && File.Exists(record.Entry) ? record.Entry : null;

    public string? CurrentVersion => ReadRecord()?.Version;

    /// <summary>设置页状态行用：读已安装版本（不建下载器、不出网）。</summary>
    public static string? ReadInstalledVersion(string pluginDir)
    {
        try
        {
            var path = Path.Combine(pluginDir, "browsers", "current.json");
            if (!File.Exists(path)) return null;
            var record = JsonSerializer.Deserialize<Record>(File.ReadAllText(path),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            return record is not null && File.Exists(record.Entry) ? record.Version : null;
        }
        catch { return null; }
    }

    /// <summary>当前平台取哪份制品：Windows ARM64 也用 x64（用户 2026-12-13 定）。</summary>
    internal static string PlatformKey()
    {
        if (OperatingSystem.IsWindows()) return "win-x64";
        if (OperatingSystem.IsMacOS()) return RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "osx-arm64" : "osx-x64";
        return RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "linux-arm64" : "linux-x64";
    }

    public async Task<(bool Ok, string Message)> InstallAsync(IProgress<string>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(Root);
        var token = Guid.NewGuid().ToString("N")[..8];
        var stage = Path.Combine(Root, "stage-" + token);
        var zip = Path.Combine(Root, "download-" + token + ".zip");
        try
        {
            progress?.Report("读取引擎清单…");
            var json = await download.DownloadStringAsync(ManifestUrl, ct);
            var manifest = JsonSerializer.Deserialize<Manifest>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                           ?? throw new InvalidOperationException("清单为空");
            var platform = PlatformKey();
            var engine = manifest.Engines
                .Where(candidate => candidate.Platforms.ContainsKey(platform))
                .OrderByDescending(candidate => candidate.Revision)
                .FirstOrDefault() ?? throw new InvalidOperationException($"清单里没有 {platform} 的引擎");

            var package = engine.Platforms[platform];
            progress?.Report($"下载 Chromium {engine.Version}（{package.Size / 1048576.0:F0}MB）…");
            await download.DownloadFileAsync(package.Url, zip, null, ct);

            var size = new FileInfo(zip).Length;
            if (package.Size > 0 && size != package.Size)
                throw new InvalidOperationException($"大小不符：期望 {package.Size}，实际 {size}");
            var sha = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(zip, ct)));
            if (!string.Equals(sha, package.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("SHA-256 不一致");

            progress?.Report("解压引擎…");
            ExtractKeepingUnixBits(zip, stage);
            var entry = string.IsNullOrWhiteSpace(package.Entry)
                ? FindEntry(stage) ?? throw new InvalidOperationException("解压后找不到浏览器主程序")
                : Path.Combine(stage, package.Entry.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(entry)) throw new InvalidOperationException($"主程序缺失：{package.Entry}");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(entry, File.GetUnixFileMode(entry) | UnixFileMode.UserExecute);

            progress?.Report("启动自检（一次性 Profile）…");
            await smokeTest(entry);

            progress?.Report("激活…");
            var target = Path.Combine(Root, "chromium-" + engine.Revision);
            string? backup = null;
            if (Directory.Exists(target))
            {
                backup = target + ".old-" + token;
                Directory.Move(target, backup);
            }
            try
            {
                Directory.Move(stage, target);
            }
            catch
            {
                if (backup is not null) { try { Directory.Move(backup, target); } catch { } }
                throw;
            }
            if (backup is not null) TryDelete(backup);

            var finalEntry = Path.Combine(target, Path.GetRelativePath(stage, entry));
            var record = new Record(engine.Revision, engine.Version, finalEntry, DateTimeOffset.UtcNow);
            File.WriteAllText(Path.Combine(Root, "current.json"), JsonSerializer.Serialize(record));
            TryDelete(zip);
            log($"[browser] 引擎已安装：{engine.Version}（revision {engine.Revision}）");
            return (true, $"引擎已安装：{engine.Version}");
        }
        catch (Exception exception)
        {
            log($"[browser] 引擎安装失败：{exception.Message}");
            return (false, $"安装失败：{exception.Message}");
        }
        finally
        {
            TryDelete(stage);
            TryDelete(zip);
        }
    }

    private Record? ReadRecord()
    {
        try
        {
            var path = Path.Combine(Root, "current.json");
            return File.Exists(path)
                ? JsonSerializer.Deserialize<Record>(File.ReadAllText(path), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                : null;
        }
        catch { return null; }
    }

    private static string? FindEntry(string stage)
    {
        var names = OperatingSystem.IsWindows()
            ? new[] { "chrome.exe" }
            : OperatingSystem.IsMacOS()
                ? new[] { "Google Chrome for Testing", "Chromium" }
                : new[] { "chrome" };
        foreach (var name in names)
        {
            var found = Directory.EnumerateFiles(stage, name, new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                MaxRecursionDepth = 6,
            }).FirstOrDefault();
            if (found is not null) return found;
        }
        return null;
    }

    /// <summary>保留权限位与符号链接（B0.10 验证过的方式）：普通条目先落盘，符号链接最后创建并校验范围。</summary>
    internal static void ExtractKeepingUnixBits(string zipPath, string dest)
    {
        Directory.CreateDirectory(dest);
        using var zip = ZipFile.OpenRead(zipPath);
        var root = Path.GetFullPath(dest) + Path.DirectorySeparatorChar;
        var links = new List<(string Target, string LinkPath)>();
        foreach (var entry in zip.Entries)
        {
            var target = Path.GetFullPath(Path.Combine(dest, entry.FullName));
            if (!target.StartsWith(root, StringComparison.Ordinal))
                throw new InvalidOperationException($"zip 条目路径穿越：{entry.FullName}");
            var unixBits = (entry.ExternalAttributes >> 16) & 0xFFFF;
            if ((unixBits & 0xF000) == 0xA000)
            {
                using var reader = new StreamReader(entry.Open());
                links.Add((reader.ReadToEnd(), target));
                continue;
            }
            if (entry.FullName.EndsWith('/') || entry.Length == 0) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, overwrite: true);
            if (!OperatingSystem.IsWindows() && (unixBits & 0b111_111_111) != 0)
                File.SetUnixFileMode(target, (UnixFileMode)(unixBits & 0b111_111_111));
        }
        foreach (var (linkTarget, linkPath) in links)
        {
            var resolved = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(linkPath)!, linkTarget));
            if (Path.IsPathRooted(linkTarget) || !resolved.StartsWith(root, StringComparison.Ordinal))
                throw new InvalidOperationException($"符号链接越界：{linkPath} -> {linkTarget}");
            Directory.CreateDirectory(Path.GetDirectoryName(linkPath)!);
            File.CreateSymbolicLink(linkPath, linkTarget);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
            else if (File.Exists(path)) File.Delete(path);
        }
        catch { /* 清理失败不改变结论 */ }
    }
}
