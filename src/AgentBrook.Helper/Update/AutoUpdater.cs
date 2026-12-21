using AgentBrook.Helper.Support;
using AgentBrook.Helper.Windows;
using AgentBrook.Helper.Core;
using AgentBrook.Helper.Views;
using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace AgentBrook.Helper.Update;

internal static class AutoUpdater
{
    // 下载统一走宿主共享客户端（ResourceDownloader：插件包/模型/升级包同源，30 分钟超时集中维护）
    private static readonly HttpClient Http = AgentBrook.Agent.Plugins.ResourceDownloader.SharedClient;
    private static readonly HttpClient DownloadHttp = AgentBrook.Agent.Plugins.ResourceDownloader.SharedClient;

    public static (string Os, string Arch) CurrentPlatform
    {
        get
        {
            var os = OperatingSystem.IsWindows() ? "win"
                : OperatingSystem.IsMacOS() || OperatingSystem.IsIOS() ? "osx"
                : "linux";
            var arch = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.Arm64 => "arm64",
                Architecture.X64 => "x64",
                Architecture.X86 => "x86",
                _ => "arm64"
            };
            return (os, arch);
        }
    }

    /// <summary>官方更新服务。走 HTTPS：下载下来的是要直接运行的安装程序，通道不能是明文。</summary>
    internal const string DefaultServiceUrl = "https://helper.agentbrook.com";

    private const string OfficialHost = "helper.agentbrook.com";

    /// <summary>老配置里存的是 http 的官方地址（无端口、无路径）：读到时按现在的官方地址处理。</summary>
    internal static bool IsLegacyDefaultServiceUrl(string? url) =>
        Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var u)
        && u.Scheme == Uri.UriSchemeHttp
        && u.IsDefaultPort
        && u.Host.Equals(OfficialHost, StringComparison.OrdinalIgnoreCase)
        && u.PathAndQuery is "/" or "";

    /// <summary>
    /// 下载地址不降级：版本查询走的是 HTTPS 时，服务端回的同主机 http 下载地址一律按 https 下载
    /// （反向代理没把协议头传给后端时，服务端会照着 http 拼下载地址）。
    /// </summary>
    internal static Uri KeepChannelScheme(Uri versionUri, Uri downloadUri)
    {
        if (versionUri.Scheme == Uri.UriSchemeHttps
            && downloadUri.Scheme == Uri.UriSchemeHttp
            && downloadUri.IsDefaultPort
            && string.Equals(versionUri.Host, downloadUri.Host, StringComparison.OrdinalIgnoreCase))
        {
            return new UriBuilder(downloadUri) { Scheme = Uri.UriSchemeHttps, Port = -1 }.Uri;
        }
        return downloadUri;
    }

    /// <summary>
    /// 更新包类型。Windows 的自动更新只走安装包：向更新服务要 exe（type=exe 时服务端优先返回 .exe 安装包），
    /// 校验后直接运行安装程序——不写批处理、不由脚本覆盖程序文件
    /// （部分客户机禁用了命令行，杀毒软件也会把"脚本自替换 exe"当成恶意行为拦掉）。
    /// macOS 没有安装包，沿用 zip 整包替换。
    /// </summary>
    internal static string PackageType(bool isWindows) => isWindows ? "exe" : "zip";

    /// <summary>静默安装参数里告诉安装程序"结束后重新拉起谁"的自定义参数（见 installer/setup.iss 的 [Code]）。</summary>
    internal const string RelaunchParam = "AGENTBROOK_RESTART";

    /// <summary>安装程序启动后的观察窗口（见 <see cref="WaitForInstallerStartAsync"/>）。</summary>
    internal static TimeSpan InstallerStartGrace { get; set; } = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan InstallerPollInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>Win32 ERROR_ELEVATION_REQUIRED：安装程序把活儿转交给提权后的实例时，原进程带着它退出。</summary>
    private const int ErrorElevationRequired = 740;

    private static string DefaultVersionUrl =>
        BuildVersionUrl(null, CurrentPlatform, OperatingSystem.IsWindows());

    /// <summary>拼更新服务的版本查询地址（baseUrl 为空取官方地址；结尾带 /api/update/version 的也认）。</summary>
    internal static string BuildVersionUrl(string? baseUrl, (string Os, string Arch) platform, bool isWindows)
    {
        var url = string.IsNullOrWhiteSpace(baseUrl) ? DefaultServiceUrl : baseUrl.Trim().TrimEnd('/');
        if (url.EndsWith("/api/update/version", StringComparison.OrdinalIgnoreCase))
        {
            url = url[..^"/api/update/version".Length].TrimEnd('/');
        }
        return $"{url}/api/update/version{Query(platform, isWindows)}";
    }

    /// <summary>更新服务没给下载地址时的默认下载路径（相对版本查询地址）。</summary>
    private static string DownloadPath((string Os, string Arch) platform, bool isWindows) =>
        $"/api/update/download{Query(platform, isWindows)}";

    private static string Query((string Os, string Arch) platform, bool isWindows) =>
        $"?os={platform.Os}&arch={platform.Arch}&type={PackageType(isWindows)}";

    public static Version CurrentVersion =>
        Assembly.GetEntryAssembly()?.GetName().Version ?? new Version(1, 0, 0, 0);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    public static async Task<UpdateInfo?> CheckAsync(string? versionUrl = null)
    {
        var requestUrl = string.IsNullOrWhiteSpace(versionUrl) ? DefaultVersionUrl : versionUrl;
        try
        {
            // 附加一次性参数避开网关/nginx 的 GET 缓存（缓存键含 query）
            var bustUrl = requestUrl + (requestUrl.Contains('?') ? "&" : "?")
                + "_=" + DateTimeOffset.Now.ToUnixTimeMilliseconds();
            var dto = await Http.GetFromJsonAsync<VersionDto>(bustUrl, JsonOptions).ConfigureAwait(false);
            if (dto?.Version is null || !Version.TryParse(dto.Version, out var latest))
            {
                return null;
            }

            var downloadUrl = ResolveDownloadUrl(requestUrl, dto.DownloadUrl);
            Console.Error.WriteLine($"[update] resolved download url: {downloadUrl}");

            return new UpdateInfo(
                latest,
                downloadUrl,
                dto.FileName ?? "update.zip",
                dto.ReleaseNotes ?? "",
                dto.Hash ?? "",
                dto.HashAlgorithm ?? "SHA256",
                dto.Size ?? 0,
                dto.Platform ?? $"{CurrentPlatform.Os}-{CurrentPlatform.Arch}");
        }
        catch
        {
            return null;
        }
    }

    /// <summary>定下实际使用的下载地址：优先用服务端给的，没给（或给的是 file:// 这类用不了的）再用默认路径。</summary>
    internal static string ResolveDownloadUrl(string versionUrl, string? candidate)
    {
        var versionUri = new Uri(versionUrl);
        var defaultAbsolute = new Uri(versionUri, DownloadPath(CurrentPlatform, OperatingSystem.IsWindows())).AbsoluteUri;

        if (string.IsNullOrWhiteSpace(candidate))
        {
            return defaultAbsolute;
        }

        if (Uri.TryCreate(candidate, UriKind.Absolute, out var absolute))
        {
            // 服务器误返回 file:// 等本地协议时无法下载，回退到默认地址
            if (absolute.Scheme == Uri.UriSchemeFile)
            {
                Console.Error.WriteLine($"[update] server returned file:// URL, falling back to {defaultAbsolute}");
                return defaultAbsolute;
            }
            return KeepChannelScheme(versionUri, absolute).AbsoluteUri;
        }

        if (Uri.TryCreate(versionUri, candidate, out var combined))
        {
            return combined.AbsoluteUri;
        }

        return defaultAbsolute;
    }

    public static bool IsNewer(Version latest) => latest > CurrentVersion;

    public static async Task<string?> UpgradeAsync(UpdateInfo info, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        try
        {
            return OperatingSystem.IsWindows()
                ? await RunInstallerAsync(info, progress, ct).ConfigureAwait(false)
                : await ReplaceWithScriptAsync(info, progress, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    /// <summary>
    /// Windows：下载安装包 → 校验 SHA256 → 直接运行安装程序（静默、就地升级、结束后重新拉起 Helper）。
    /// 返回 null 表示安装程序已经在跑，调用方随后退出 Helper，把程序文件让给它覆盖。
    /// </summary>
    internal static async Task<string?> RunInstallerAsync(UpdateInfo info, IProgress<double>? progress, CancellationToken ct)
    {
        var error = InstallerPreflight(info);
        if (error is not null)
        {
            return error;
        }

        var tempRoot = Path.Combine(Path.GetTempPath(), "AgentBrookUpdate", info.Version.ToString());
        Directory.CreateDirectory(tempRoot);
        var installerPath = Path.Combine(tempRoot, Path.GetFileName(info.FileName));

        error = await DownloadPackageAsync(info, installerPath, progress, ct).ConfigureAwait(false);
        if (error is not null)
        {
            return error;
        }

        error = await VerifyHashAsync(installerPath, info.Hash, ct).ConfigureAwait(false);
        if (error is not null)
        {
            return error;
        }

        var currentExe = CurrentExecutablePath();
        var startInfo = InstallerStartInfo(
            installerPath,
            Path.GetDirectoryName(currentExe),
            Path.Combine(tempRoot, "install.log"),
            currentExe);
        Console.Error.WriteLine($"[update] launching installer: {startInfo.Arguments}");

        Process installer;
        try
        {
            installer = Process.Start(startInfo) ?? throw new InvalidOperationException("Process.Start 没有返回进程");
        }
        catch (Win32Exception ex)
        {
            // 被策略或安全软件拦下时拿到的是系统错误码（5 = 拒绝访问，193 = 不是有效的 Win32 程序）；
            // 异常自带的英文文本带着完整路径，不适合直接给用户看
            return I18n.T("ui.update.installer.failed.to.start", $"0x{ex.NativeErrorCode:X8}");
        }
        catch (Exception ex) when (ex is InvalidOperationException or FileNotFoundException)
        {
            return I18n.T("ui.update.installer.failed.to.start", ex.Message);
        }

        using (installer)
        {
            return await WaitForInstallerStartAsync(installer, InstallerStartGrace).ConfigureAwait(false);
        }
    }

    /// <summary>运行安装程序之前的硬性检查：必须是安装包、必须带校验值（要直接运行的可执行文件，不校验不运行）、地址必须是 http(s)。返回 null 表示可以继续。</summary>
    internal static string? InstallerPreflight(UpdateInfo info)
    {
        if (!IsInstaller(info.FileName))
        {
            return I18n.T("ui.update.no.installer");
        }
        if (string.IsNullOrWhiteSpace(info.Hash))
        {
            return I18n.T("ui.update.installer.unverified");
        }
        return ValidateDownloadUrl(info.DownloadUrl);
    }

    /// <summary>更新包是不是安装程序。服务端 type=exe 时优先给 .exe；该版本没发安装包会退回 .zip。</summary>
    internal static bool IsInstaller(string? fileName) =>
        !string.IsNullOrWhiteSpace(fileName) && fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

    /// <summary>下载地址必须是绝对的 http(s) 地址。返回 null 表示可用。</summary>
    internal static string? ValidateDownloadUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.IsWellFormedUriString(url, UriKind.Absolute))
        {
            return $"下载地址无效：{url}";
        }
        var scheme = new Uri(url).Scheme;
        if (scheme != Uri.UriSchemeHttp && scheme != Uri.UriSchemeHttps)
        {
            return $"下载地址使用了不支持的 {scheme} 协议：{url}";
        }
        return null;
    }

    /// <summary>
    /// 安装程序启动后的观察窗口：grace 之内就退出的，说明它没跑起来（典型是被安全软件当场结束，或与已在运行的安装冲突），
    /// 返回错误让界面保留手动下载入口；仍在运行返回 null，由调用方退出 Helper。
    /// 退出码 0（已顺利跑完）与 740（已转交给提权后的实例继续）不算失败。
    /// 状态读不到时按已启动处理——安装程序可能正在运行，这时不能把 Helper 留在原地占着程序文件。
    /// </summary>
    internal static async Task<string?> WaitForInstallerStartAsync(Process installer, TimeSpan grace)
    {
        try
        {
            var deadline = DateTime.UtcNow + grace;
            while (DateTime.UtcNow < deadline)
            {
                if (installer.HasExited)
                {
                    return InstallerExitIsFailure(installer.ExitCode)
                        ? I18n.T("ui.update.installer.failed.to.start", $"0x{unchecked((uint)installer.ExitCode):X8}")
                        : null;
                }
                await Task.Delay(InstallerPollInterval).ConfigureAwait(false);
            }
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.Error.WriteLine($"[update] 读不到安装程序状态，按已启动处理：{ex.Message}");
            return null;
        }
    }

    /// <summary>观察窗口内就退出，算不算没跑起来：退出码 0（已顺利跑完）与 740（已转交给提权后的实例继续）不算。</summary>
    internal static bool InstallerExitIsFailure(int exitCode) =>
        exitCode != 0 && exitCode != ErrorElevationRequired;

    /// <summary>
    /// Inno Setup 静默安装的启动信息（参数含义见 installer/setup.iss）：
    /// /SP- 关掉"即将安装"确认框（静默模式下它默认仍会弹）；/SILENT 不显示向导、只显示进度；/NOCANCEL 不让中途取消；
    /// /NORESTART 不重启系统；/CLOSEAPPLICATIONS 有进程占着待更新文件时先关闭；/DIR 就地升级到当前目录；
    /// /LOG 留一份安装日志便于排查；/AGENTBROOK_RESTART 告诉安装程序结束后重新拉起哪个程序。
    /// </summary>
    internal static ProcessStartInfo InstallerStartInfo(string installerPath, string? appDir, string logPath, string relaunchExe)
    {
        var args = new List<string> { "/SP-", "/SILENT", "/NOCANCEL", "/NORESTART", "/CLOSEAPPLICATIONS" };
        var dir = InPlaceInstallDir(appDir);
        if (dir is not null)
        {
            args.Add($"/DIR=\"{dir}\"");
        }
        args.Add($"/LOG=\"{logPath}\"");
        args.Add($"/{RelaunchParam}=\"{relaunchExe}\"");
        return new ProcessStartInfo(installerPath)
        {
            UseShellExecute = true,
            WorkingDirectory = Path.GetDirectoryName(installerPath)!,
            Arguments = string.Join(' ', args),
        };
    }

    /// <summary>
    /// /DIR 的值：去掉结尾的路径分隔符（它紧跟在引号前会被当成转义）。
    /// 根目录或空值不传，交给安装程序按注册表里记着的旧安装位置处理。
    /// </summary>
    internal static string? InPlaceInstallDir(string? appDir)
    {
        if (string.IsNullOrWhiteSpace(appDir))
        {
            return null;
        }
        var dir = appDir.TrimEnd('\\', '/');
        var isDriveRoot = dir.Length == 2 && dir[1] == ':';
        return dir.Length == 0 || isDriveRoot ? null : dir;
    }

    // 固定延时无法保证旧进程已释放渲染线程与单实例锁；取消退出时不动正在运行的应用。
    internal static string MacWaitForExit(int pid) => $$"""
        for ((n=0; n<60; n++)); do
            kill -0 {{pid}} 2>/dev/null || break
            sleep 1
        done
        if kill -0 {{pid}} 2>/dev/null; then
            echo "Helper 仍在运行，已取消更新" >&2
            exit 1
        fi
        """;

    // 保持 TCC 所见的应用身份。旧临时签名可以迁移到正式版，正式版必须满足旧版的指定要求。
    internal const string MacVerifyBundle = """
        set -eu
        old="$1"
        new="$2"
        plist="$new/Contents/Info.plist"
        [[ -x "$new/Contents/MacOS/AgentBrook.Helper" ]] || exit 10
        [[ "$(/usr/libexec/PlistBuddy -c 'Print :CFBundleIdentifier' "$plist")" == com.agentbrook.helper ]] || exit 10
        [[ "$(/usr/libexec/PlistBuddy -c 'Print :CFBundleExecutable' "$plist")" == AgentBrook.Helper ]] || exit 10
        details=$(/usr/bin/codesign -dv "$old" 2>&1) || exit 11
        if /usr/bin/grep -qx "Signature=adhoc" <<< "$details"; then
            /usr/bin/codesign --verify --deep --strict "$new" || exit 12
        else
            requirement=$(/usr/bin/codesign -dr - "$old" 2>&1 | /usr/bin/sed -n 's/^designated => //p')
            [[ -n "$requirement" ]] || exit 11
            /usr/bin/codesign --verify --deep --strict -R="$requirement" "$new" || exit 12
        fi
        """;

    internal static string MacInstallScript(int pid) => $$"""
        set -eu
        bundle="$1"
        staged="$2"
        backup="$3"
        {{MacWaitForExit(pid)}}
        {{MacVerifyBundle}}
        /bin/mv "$bundle" "$backup"
        if ! /bin/mv "$staged" "$bundle"; then
            /bin/mv "$backup" "$bundle"
            /usr/bin/open "$bundle"
            exit 1
        fi
        if ! /usr/bin/open "$bundle"; then
            /bin/mv "$bundle" "$staged"
            /bin/mv "$backup" "$bundle"
            /usr/bin/open "$bundle"
            exit 1
        fi
        /bin/rm -rf "$backup"
        /bin/rmdir "$(/usr/bin/dirname "$staged")" || true
        """;

    private static async Task<string?> ReplaceWithScriptAsync(UpdateInfo info, IProgress<double>? progress, CancellationToken ct)
    {
        var error = ValidateDownloadUrl(info.DownloadUrl);
        if (error is not null) return error;
        if (!OperatingSystem.IsMacOS()) return "此平台暂不支持自动更新。";
        var bundle = Directory.GetParent(CurrentExecutablePath())?.Parent?.Parent;
        if (bundle?.Parent == null || !bundle.Name.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
            return "请先安装完整的 AgentBrook.Helper.app，再使用自动更新。";

        var temp = Directory.CreateTempSubdirectory("AgentBrookUpdate-");
        var stage = Path.Combine(bundle.Parent.FullName, $".AgentBrook-update-{Guid.NewGuid():N}");
        var handedOff = false;
        try
        {
            var zipPath = Path.Combine(temp.FullName, "update.zip");
            error = await DownloadPackageAsync(info, zipPath, progress, ct).ConfigureAwait(false);
            if (error is not null) return error;
            if (!string.IsNullOrWhiteSpace(info.Hash))
            {
                error = await VerifyHashAsync(zipPath, info.Hash, ct).ConfigureAwait(false);
                if (error is not null) return error;
            }

            // 在安装目录内暂存，退出前发现目录无权写入、散文件包或签名不匹配。
            Directory.CreateDirectory(stage, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            if (!await ExtractMacPackageAsync(zipPath, stage, ct).ConfigureAwait(false))
                return "更新包解压失败，已保留当前版本。";
            var app = Path.Combine(stage, "AgentBrook.Helper.app");
            if (!Directory.Exists(app) || Directory.EnumerateFileSystemEntries(stage).Skip(1).Any())
                return "更新包必须仅包含完整的 AgentBrook.Helper.app，已保留当前版本。";

            ProcessStartInfo Script(string script) => new("/bin/bash")
            {
                UseShellExecute = false,
                WorkingDirectory = bundle.Parent.FullName,
                ArgumentList = { "-c", script, "AgentBrookUpdate", bundle.FullName, app, Path.Combine(stage, "previous.app") }
            };
            using var check = Process.Start(Script(MacVerifyBundle));
            if (check == null) return "无法启动更新包签名校验。";
            await check.WaitForExitAsync(ct).ConfigureAwait(false);
            if (check.ExitCode != 0)
                return "更新包损坏或签名身份不匹配，已保留当前版本。请使用同一开发者签名的官方安装包。";
            ct.ThrowIfCancellationRequested();
            using var installer = Process.Start(Script(MacInstallScript(Environment.ProcessId)));
            handedOff = installer != null;
            return handedOff ? null : "无法启动更新程序。";
        }
        catch (UnauthorizedAccessException)
        {
            return "没有权限暂存更新包，请检查安装目录的写入权限和系统设置中的 App 管理权限。";
        }
        finally
        {
            try { temp.Delete(true); } catch { }
            if (!handedOff)
            {
                try { Directory.Delete(stage, true); } catch { }
            }
        }
    }

    // 包内 .NET 程序集在 macOS 27 上带 codesign 分离签名（扩展属性），ditto 打包时存成 __MACOSX/._*；
    // 用 ditto 解包才能还原扩展属性。ZipFile 解包会丢掉它们，后续签名校验必然失败。
    internal static async Task<bool> ExtractMacPackageAsync(string zipPath, string destination, CancellationToken ct)
    {
        var start = new ProcessStartInfo("/usr/bin/ditto")
        {
            UseShellExecute = false,
            ArgumentList = { "-x", "-k", zipPath, destination }
        };
        using var extract = Process.Start(start);
        if (extract == null) return false;
        await extract.WaitForExitAsync(ct).ConfigureAwait(false);
        return extract.ExitCode == 0;
    }

    /// <summary>下载更新包到 targetPath（带进度）：大小已知走分块下载，否则整包读取。返回 null 表示成功。</summary>
    internal static async Task<string?> DownloadPackageAsync(UpdateInfo info, string targetPath, IProgress<double>? progress, CancellationToken ct)
    {
        if (info.Size > 0)
        {
            return await DownloadWithProgressAsync(info.DownloadUrl, info.Size, targetPath, progress, ct).ConfigureAwait(false);
        }

        var bytes = await Http.GetByteArrayAsync(info.DownloadUrl, ct).ConfigureAwait(false);
        await File.WriteAllBytesAsync(targetPath, bytes, ct).ConfigureAwait(false);
        return null;
    }

    /// <summary>流式计算 SHA256 并与 expected 比较；返回 null 表示一致。安装包有几十上百 MB，不整块读进内存。</summary>
    internal static async Task<string?> VerifyHashAsync(string path, string expected, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var actualHash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false)).ToLowerInvariant();
        return string.Equals(actualHash, expected.Trim(), StringComparison.OrdinalIgnoreCase)
            ? null
            : $"文件校验失败（SHA256 不匹配）。预期：{expected}，实际：{actualHash}";
    }

    /// <summary>当前进程的可执行文件完整路径；取不到时按平台惯例拼。</summary>
    private static string CurrentExecutablePath()
    {
        var currentExe = Process.GetCurrentProcess().MainModule?.FileName;
        if (string.IsNullOrWhiteSpace(currentExe) || !File.Exists(currentExe))
        {
            currentExe = OperatingSystem.IsWindows()
                ? Path.Combine(AppContext.BaseDirectory, "AgentBrook.Helper.exe")
                : Path.Combine(AppContext.BaseDirectory, "AgentBrook.Helper");
        }
        return currentExe;
    }

    private static async Task<string?> DownloadWithProgressAsync(
        string url,
        long totalSize,
        string destination,
        IProgress<double>? progress,
        CancellationToken ct,
        int chunkCount = 4)
    {
        if (totalSize <= 0)
        {
            return "无效的文件大小，无法分块下载。";
        }
        if (string.IsNullOrWhiteSpace(url) || !Uri.IsWellFormedUriString(url, UriKind.Absolute))
        {
            return $"下载地址无效：{url}";
        }

        try
        {
            var supportsRange = await SupportsRangeAsync(url, ct).ConfigureAwait(false);
            if (!supportsRange)
            {
                await SingleDownloadWithProgressAsync(url, destination, totalSize, progress, ct).ConfigureAwait(false);
                return null;
            }

            const long minChunkSize = 256 * 1024; // 256 KB
            long chunkSize = totalSize / chunkCount;
            if (chunkSize < minChunkSize)
            {
                chunkCount = Math.Max(1, (int)(totalSize / minChunkSize));
                chunkSize = totalSize / chunkCount;
            }

            // 预分配目标文件，避免临时分块文件和合并步骤
            using (var fs = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.ReadWrite, 81920, true))
            {
                fs.SetLength(totalSize);
            }

            var totalDownloaded = 0L;
            var tasks = new Task[chunkCount];

            for (int i = 0; i < chunkCount; i++)
            {
                long from = i * chunkSize;
                long to = (i == chunkCount - 1) ? totalSize - 1 : ((i + 1) * chunkSize) - 1;
                var chunkFrom = from;
                var chunkTo = to;

                tasks[i] = Task.Run(async () =>
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(chunkFrom, chunkTo);
                    using var response = await DownloadHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();

                    await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    await using var fs = new FileStream(destination, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, 81920, true);
                    fs.Seek(chunkFrom, SeekOrigin.Begin);

                    var buffer = new byte[8192];
                    int read;
                    while ((read = await stream.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false)) > 0)
                    {
                        await fs.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        Interlocked.Add(ref totalDownloaded, read);
                        progress?.Report(totalDownloaded / (double)totalSize);
                    }
                }, ct);
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);
            progress?.Report(1.0);
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return $"下载失败：{ex.Message}";
        }
    }

    private static async Task<bool> SupportsRangeAsync(string url, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
            using var response = await DownloadHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            return (int)response.StatusCode == 206;
        }
        catch
        {
            return false;
        }
    }

    private static async Task SingleDownloadWithProgressAsync(
        string url,
        string destination,
        long totalSize,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        using var response = await DownloadHttp.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var fs = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);

        var buffer = new byte[8192];
        long downloaded = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false)) > 0)
        {
            await fs.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            downloaded += read;
            progress?.Report(downloaded / (double)totalSize);
        }

        progress?.Report(1.0);
    }

    private sealed record VersionDto(
        string? Version,
        string? DownloadUrl,
        string? FileName,
        string? ReleaseNotes,
        string? Hash,
        string? HashAlgorithm,
        long? Size,
        string? Platform);
}

internal sealed record UpdateInfo(
    Version Version,
    string DownloadUrl,
    string FileName,
    string ReleaseNotes,
    string Hash,
    string HashAlgorithm,
    long Size,
    string Platform);
