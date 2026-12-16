using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using AgentBrook.Agent.Infrastructure;
using AgentBrook.Plugin.Abstractions;
using Microsoft.Extensions.AI;

namespace AgentBrook.Agent.Plugins;

/// <summary>
/// 插件系统门面（doc/18 §4）：浏览（服务端索引）/ 安装（下载+校验+入位+加载）/ 启停 / 卸载
/// / 聊天客户端装饰链聚合。状态持久化 workspace/plugins/state.json；插件目录
/// workspace/plugins/{id}/{version}/。
/// </summary>
public sealed class PluginManager
{
    private readonly string _workspaceRoot;
    private readonly string _indexUrl;
    private readonly Action<string>? _log;
    private readonly PluginStateStore _state;
    private readonly PluginCatalog _catalog;
    private readonly PluginRegistry _registry = new();
    private readonly string _language;

    public PluginManager(string workspaceRoot, string indexUrl,
        string language = "zh", Action<string>? log = null)
    {
        _workspaceRoot = workspaceRoot;
        _indexUrl = indexUrl;
        _language = language;
        _log = log;
        _state = new PluginStateStore(Path.Combine(workspaceRoot, "plugins", "state.json"));
        _catalog = new PluginCatalog(log)
        {
            IndexBase = indexUrl,
            PluginsRoot = Path.Combine(workspaceRoot, "plugins"),
        };
    }

    public PluginRegistry Registry => _registry;

    public string ModelsUrl => new Uri(new Uri(_indexUrl), "models/models.json").ToString();

    // ── 宿主直改插件设置（主界面快捷开关等，doc/Voice/07）─────────────────────

    /// <summary>
    /// 宿主 UI 直改某插件的单项设置（读-合并-写回该插件 settings 真源 state.json；
    /// 插件侧每次读设置都走真源 → 立即生效，无需重建管线）。失败返回 false（插件未装/键非法）。
    /// </summary>
    public bool TrySetPluginSetting(string pluginId, string key, JsonElement value)
    {
        try
        {
            var raw = _state.GetSettingsJson(pluginId);
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(raw) ? "{}" : raw);
            var merged = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in doc.RootElement.EnumerateObject())
                merged[p.Name] = p.Value.Clone();
            merged[key] = value.Clone();
            _state.SetSettingsJson(pluginId, JsonSerializer.Serialize(merged));
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>读某插件当前设置（JSON；未装/无设置返回 null）。</summary>
    public string? GetPluginSettingsJson(string pluginId) => _state.GetSettingsJson(pluginId);

    // ── 浏览 ─────────────────────────────────────────────────────────────

    /// <summary>拉取服务端可用插件列表。</summary>
    public async Task<IReadOnlyList<PluginIndexEntry>> FetchAvailableAsync(CancellationToken ct = default) =>
        (await _catalog.FetchAsync(new Uri(_indexUrl), ct)).Plugins;

    /// <summary>本地已装清单（快照）。</summary>
    public IReadOnlyDictionary<string, PluginStateEntry> ListInstalled() => _state.Snapshot();

    public bool IsEnabled(string id) => _state.IsEnabled(id) && _registry.IsLoaded(id);

    // ── 安装 / 卸载 / 启停 ───────────────────────────────────────────────

    /// <summary>
    /// 类别加载器（S8）：index/State 的 Category 命中已注册类别时，安装与恢复改由外部宿主加载
    /// （如 IM 通道插件经 PluginPackageLoader 进新宿主），不再走旧 IHelperPlugin 生命周期。
    /// 由 Helper 组合根注册；Agent.Core 不感知具体宿主。
    /// </summary>
    private readonly Dictionary<string, Func<string, Task>> _categoryLoaders = [];
    /// <summary>调用方对特定插件 id 的类别覆盖（服务器 index 缺 category 字段时的兜底）。</summary>
    private readonly Dictionary<string, string> _categoryOverrides = [];

    /// <summary>注册类别加载器（每类别一个；重复注册覆盖）。loader 接收安装目录。</summary>
    public void RegisterCategoryLoader(string category, Func<string, Task> loader) =>
        _categoryLoaders[category] = loader;

    /// <summary>声明指定插件 id 的类别覆盖（调用方已知它是 IM 插件——服务器 index 可能缺字段）。</summary>
    public void SetCategoryOverride(string pluginId, string category) =>
        _categoryOverrides[pluginId] = category;

    private bool TryGetCategoryLoader(string category, out Func<string, Task> loader)
    {
        return _categoryLoaders.TryGetValue(category ?? "", out loader!);
    }

    private readonly Dictionary<string, Func<string, Task>> _categoryUnloaders = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>注册类别卸载器（外部宿主提供）：卸载前释放程序集（注销工厂/停实例/卸 ALC），
    /// 否则 Windows 上 DLL 被占用导致卸载失败（"Access to the path ... is denied"）。</summary>
    public void RegisterCategoryUnloader(string category, Func<string, Task> unloader) =>
        _categoryUnloaders[category] = unloader;

    /// <summary>由外部宿主加载的类别（不适用旧 IHelperPlugin 生命周期）。</summary>
    private static bool IsExternalCategory(string? category) =>
        string.Equals(category, "im", StringComparison.OrdinalIgnoreCase);

    /// <summary>获取条目的有效类别：优先调用方覆盖，回退 index 声明。</summary>
    internal string GetEffectiveCategory(PluginIndexEntry entry)
    {
        if (_categoryOverrides.TryGetValue(entry.Id, out var overrideCat))
            return overrideCat;
        return entry.Category;
    }

    /// <summary>安装（下载+校验+入位）并加载启用；progress 回报下载/校验/解压进度。</summary>
    public async Task InstallAsync(PluginIndexEntry entry, CancellationToken ct = default,
        IProgress<PluginInstallProgress>? progress = null)
    {
        var dir = await _catalog.InstallAsync(entry, ct, progress);
        var entryDll = FindEntryDll(dir);
        // S8：类别分流——IM 通道等类别由注册的外部宿主加载（旧生命周期不适用）
        var effectiveCategory = GetEffectiveCategory(entry);
        if (TryGetCategoryLoader(effectiveCategory, out var categoryLoader))
        {
            _state.SetInstalled(entry.Id, entry.Latest, enabled: true,
                Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar)),
                string.IsNullOrEmpty(entry.Icon) ? null : entry.Icon,
                effectiveCategory);
            await categoryLoader(dir).ConfigureAwait(false);
            progress?.Report(new PluginInstallProgress(PluginInstallProgress.Done, 0, null));
            return;
        }
        if (IsExternalCategory(effectiveCategory))
        {
            // 外部宿主类别（如 im）但加载器尚未注册：绝不回落旧生命周期
            //（插件会因缺 IM 扩展契约抛 ContractVersionMissing，且能力不会被宿主注册）
            throw new InvalidOperationException(
                $"[ServiceNotGranted] IM 宿主尚未就绪，无法安装 {entry.Id}；请稍后重试（或重启 Helper）。");
        }
        progress?.Report(new PluginInstallProgress(PluginInstallProgress.Done, 0, null));
        await LoadFromDirectoryAsync(entry.Id, entry.Latest, dir, entryDll, enabled: true);
        // 实际入位目录名（热插拔下可能带 -r{n} 后缀），恢复加载时按此定位
        _state.SetInstalled(entry.Id, entry.Latest, enabled: true,
            Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar)),
            string.IsNullOrEmpty(entry.Icon) ? null : entry.Icon);
    }

    /// <summary>解析插件安装目录：优先 state.json 记录的实际目录名（热插拔下可能带 -r{n}），缺省 {version}。</summary>
    private string ResolveDir(string id, string version)
    {
        var leaf = _state.GetDirName(id) ?? version;
        return Path.Combine(Path.Combine(_workspaceRoot, "plugins"), id, leaf);
    }

    /// <summary>启用（已装未加载 → 异步加载；已加载 → 标记启用）。真异步：插件 Initialize 不阻塞调用线程。
    /// 外部宿主类别（im 等）启停分流到类别 loader/unloader：它们不在 _registry 中，
    /// 旧路径对运行态无效果（停用后通道实例仍在轮询）或会误走旧生命周期加载。</summary>
    public async Task SetEnabledAsync(string id, bool enabled)
    {
        _state.SetEnabled(id, enabled);
        var category = _state.Snapshot().TryGetValue(id, out var st) ? st.Category : "plugin";
        if (enabled)
        {
            if (TryGetCategoryLoader(category, out var categoryLoader))
            {
                var version = _state.GetVersion(id)
                    ?? throw new InvalidOperationException($"插件 {id} 未安装");
                await categoryLoader(ResolveDir(id, version)).ConfigureAwait(false);
                return;
            }
            if (IsExternalCategory(category))
            {
                throw new InvalidOperationException(
                    $"插件 {id} 属外部宿主类别（{category}），宿主未就绪，无法启用");
            }
            if (!_registry.IsLoaded(id))
            {
                var version = _state.GetVersion(id);
                if (version is null)
                {
                    throw new InvalidOperationException($"插件 {id} 未安装");
                }
                var dir = ResolveDir(id, version);
                var entryDll = FindEntryDll(dir);
                await LoadFromDirectoryAsync(id, version, dir, entryDll, enabled: true);
            }
            _registry.SetEnabled(id, true);
        }
        else
        {
            if (IsExternalCategory(category))
            {
                // 外部宿主负责释放（停实例 + 解绑通道 + 卸 ALC）；宿主未就绪时状态已记录，下次启动不加载
                if (_categoryUnloaders.TryGetValue(category, out var unloader))
                {
                    await unloader(id).ConfigureAwait(false);
                }
                return;
            }
            _registry.SetEnabled(id, false);
        }
    }

    /// <summary>卸载：停用 + 异步卸载 ALC + 删除目录 + 清状态。回收失败如实提示（目录由下次安装清扫）。</summary>
    public async Task<bool> UninstallAsync(string id)
    {
        _state.SetEnabled(id, false);
        var category = _state.Snapshot().TryGetValue(id, out var st) ? st.Category : "plugin";
        Func<string, Task>? externalUnloader = null;
        var hasUnloader = IsExternalCategory(category)
            && _categoryUnloaders.TryGetValue(category, out externalUnloader);
        bool unloaded;
        if (hasUnloader && externalUnloader is not null)
        {
            // 外部宿主负责释放（停实例→注销工厂→卸 ALC→GC）。
            // 即便宿主释放过程中抛错（旧插件在取消路径抛异常），也继续走"标记删除 + 状态清理"，
            // 不让用户卡在"卸载不掉"的死局里。
            try
            {
                await externalUnloader(id).ConfigureAwait(false);
                unloaded = true;
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[plugins] {id} 宿主释放异常（继续卸载）：{ex.Message}");
                unloaded = true;   // 已尽力释放：允许目录标记删除
            }
        }
        else
        {
            unloaded = await _registry.TryUnloadAsync(id);
        }
        var version = _state.GetVersion(id);
        if (unloaded)
        {
            // 全部署位置清扫（真机事故 2026-11-16）：只删 state 记录的版本叶子会留下
            // workspace/plugins/{id}/ 空父目录——设置页微信卡（修复前）以父目录判定"已装"，
            // 残壳让安装按钮永不出现（幽灵已装）。IM 插件另有手工布点位 workspace/im/plugins/{id}。
            SweepPluginDirectory(Path.Combine(Path.Combine(_workspaceRoot, "plugins"), id));
            SweepPluginDirectory(Path.Combine(_workspaceRoot, "im", "plugins", id));
        }
        else
        {
            _log?.Invoke($"[plugins] {id} 未能卸载（宿主未释放），目录保留：{(version is null ? "-" : ResolveDir(id, version))}");
        }
        _state.Remove(id);
        return unloaded;
    }

    /// <summary>尽力删除一个插件部署目录（{id} 父目录或手工布点位），含历次标记清理的
    /// .deleted-* 残留；程序集占用中（ALC 回收滞后）改名 .deleted-* 待下次启动清扫。不存在时静默。</summary>
    private void SweepPluginDirectory(string dir)
    {
        var parent = Path.GetDirectoryName(dir);
        var name = Path.GetFileName(dir);
        try
        {
            if (parent is not null && Directory.Exists(parent))
            {
                foreach (var trash in Directory.EnumerateDirectories(parent, name + ".deleted-*"))
                {
                    try { Directory.Delete(trash, true); } catch { /* 占用中留给启动清扫 */ }
                }
            }
        }
        catch { /* 枚举失败不阻断 */ }
        if (!Directory.Exists(dir)) return;
        try
        {
            Directory.Delete(dir, true);
        }
        catch (IOException)
        {
            var trash = dir + ".deleted-" + Guid.NewGuid().ToString("N")[..8];
            try { Directory.Move(dir, trash); } catch { /* 留着下次再试 */ }
            _log?.Invoke($"[plugins] {name} 目录占用中，已标记清理：{Path.GetFileName(trash)}");
        }
        catch (UnauthorizedAccessException)
        {
            var trash = dir + ".deleted-" + Guid.NewGuid().ToString("N")[..8];
            try { Directory.Move(dir, trash); } catch { }
            _log?.Invoke($"[plugins] {name} 目录占用中，已标记清理：{Path.GetFileName(trash)}");
        }
    }

    /// <summary>清扫历次卸载因占用而标记的 .deleted-* 残留（启动/刷新时调用；与 state 无关）。</summary>
    private void SweepDeletedTrash()
    {
        var pluginsRoot = Path.Combine(_workspaceRoot, "plugins");
        foreach (var root in new[] { pluginsRoot, Path.Combine(_workspaceRoot, "im", "plugins") })
        {
            try
            {
                if (!Directory.Exists(root)) continue;
                foreach (var trash in Directory.EnumerateDirectories(root, "*.deleted-*"))
                {
                    try { Directory.Delete(trash, true); } catch { /* 仍占用，下次再试 */ }
                }
            }
            catch { /* 枚举失败不阻断 */ }
        }
    }

    /// <summary>
    /// 孤儿状态自愈：插件目录被外部删除（或历史卸载残留）时，state.json 残留条目会让
    /// 「可用列表」被 ListInstalled 误跳过、IM 板块误判"已装"（真机两案例）。目录不存在 → 清条目。
    /// 启动恢复与插件列表刷新时调用；返回清理数。
    /// </summary>
    public int CleanupOrphanState()
    {
        SweepDeletedTrash();   // 历次卸载占用标记的 .deleted-* 残留（与 state 无关，纯磁盘清扫）
        var removed = 0;
        foreach (var (id, entry) in _state.Snapshot())
        {
            // im 类别（及任何外部宿主类别）不清理：手工布点目录（workspace/im/plugins）不在 ResolveDir 下，
            // 目录存在与否由外部宿主管理——误清会让正在使用的通道插件失效
            if (IsExternalCategory(entry.Category)) continue;
            try
            {
                if (!Directory.Exists(ResolveDir(id, entry.Version)))
                {
                    _state.Remove(id);
                    removed++;
                    _log?.Invoke($"[plugins] 孤儿状态清理：{id}（目录不存在）");
                }
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[plugins] 孤儿状态检查跳过 {id}：{ex.Message}");
            }
        }
        return removed;
    }

    // ── 装饰链 / 设置 / 生命周期 ─────────────────────────────────────────

    /// <summary>聚合已启用插件的聊天客户端装饰器；无 → null（BrookAgent 接 ModelRouter/主客户端）。</summary>
    public Func<IChatClient, IChatClient>? BuildChatClientPipeline() => _registry.BuildChatClientPipeline();

    /// <summary>本回合经装饰链生效的已启用插件 id（仅装饰器型；能力型插件由实际工具/能力事件体现）。</summary>
    public IReadOnlyList<string> EnabledDecoratorIds() => _registry.EnabledDecoratorIds();

    /// <summary>插件图标 emoji（index/contract 声明，无 icon.png 时轨道芯片回退显示）。</summary>
    public string GetPluginIcon(string id) =>
        _state.Snapshot().TryGetValue(id, out var e) ? e.Icon : "";

    /// <summary>插件图标路径：优先注册目录根的 icon.png；缺失时回退扫描同 id 的兄弟目录
    /// （重装后缀 -rN 场景：旧目录无图标、新目录有），取最新修改的一份；都没有返回 null。</summary>
    public string? GetIconPath(string id)
    {
        var version = _state.GetVersion(id);
        if (version is null)
        {
            return null;
        }
        var parent = Path.Combine(Path.Combine(_workspaceRoot, "plugins"), id);
        var registered = Path.Combine(parent, _state.Snapshot()[id].Dir ?? version);
        var registeredPath = Path.Combine(registered, "icon.png");
        if (File.Exists(registeredPath))
        {
            return registeredPath;
        }
        string? best = null;
        var bestUtc = DateTime.MinValue;
        try
        {
            if (Directory.Exists(parent))
            {
                foreach (var dir in Directory.EnumerateDirectories(parent))
                {
                    var cand = Path.Combine(dir, "icon.png");
                    if (!File.Exists(cand))
                    {
                        continue;
                    }
                    var utc = File.GetLastWriteTimeUtc(cand);
                    if (utc > bestUtc)
                    {
                        bestUtc = utc;
                        best = cand;
                    }
                }
            }
        }
        catch
        {
            // 枚举失败按无图标处理
        }
        return best;
    }

    /// <summary>显示层一次性还原（v1.0.9 修订）：回合结束后宿主对最终文本调用；无还原插件时原样返回。</summary>
    public string RestoreDisplayText(string text)
    {
        var restorer = _registry.GetCapability<IDisplayTextRestorer>();
        return restorer?.RestoreDisplayText(text) ?? text;
    }

    /// <summary>插件设置贡献者（设置页渲染/写回）。</summary>
    public ISettingsContributor? GetSettingsContributor(string id) => _registry.GetSettingsContributor(id);

    /// <summary>启动恢复：按 state.json 加载全部 enabled 插件。</summary>
    public async Task RestoreAsync()
    {
        CleanupOrphanState();
        foreach (var (id, entry) in _state.Snapshot())
        {
            if (!entry.Enabled)
            {
                continue;
            }
            try
            {
                var dir = ResolveDir(id, entry.Version);
                // S8：类别分流恢复（im 类别由外部宿主加载）
                if (TryGetCategoryLoader(entry.Category, out var categoryLoader))
                {
                    await categoryLoader(dir).ConfigureAwait(false);
                    _log?.Invoke($"[plugins] {id} {entry.Version} 已由类别宿主恢复加载（{entry.Category}）");
                    continue;
                }
                if (IsExternalCategory(entry.Category))
                {
                    // 外部宿主类别但加载器未注册（Agent 早于 IM 组合启动）：跳过旧生命周期，
                    // IM 组合启动时会自行扫描 plugins/{id}/ 加载（通道与登录能力）
                    _log?.Invoke($"[plugins] {id} 属外部宿主类别（{entry.Category}），交由 IM 宿主加载");
                    continue;
                }
                var entryDll = FindEntryDll(dir);
                await LoadFromDirectoryAsync(id, entry.Version, dir, entryDll, enabled: true);
                _log?.Invoke($"[plugins] {id} {entry.Version} 已恢复加载");
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[plugins] {id} 恢复失败：{ex.Message}");
            }
        }
        await Task.CompletedTask;
    }

    // ── 加载（ALC + 入口发现 + 宿主上下文注入） ──────────────────────────

    private string FindEntryDll(string pluginDir)
    {
        var manifest = Path.Combine(pluginDir, "manifest.json");
        if (File.Exists(manifest))
        {
            var m = System.Text.Json.JsonSerializer.Deserialize<PluginManifest>(File.ReadAllText(manifest));
            var entry = m?.Entry;
            if (!string.IsNullOrEmpty(entry) && File.Exists(Path.Combine(pluginDir, entry)))
            {
                return Path.Combine(pluginDir, entry);
            }
        }
        // 无 manifest：取目录内唯一的非 Abstractions 插件 dll（约定名 AgentBrook.Plugin.*.dll）
        var candidates = Directory.GetFiles(pluginDir, "AgentBrook.Plugin.*.dll")
            .Where(p => !Path.GetFileName(p).Contains("Abstractions", StringComparison.OrdinalIgnoreCase))
            .ToList();
        return candidates.Count == 1
            ? candidates[0]
            : throw new FileNotFoundException($"插件入口 dll 未找到：{pluginDir}");
    }

    private async Task LoadFromDirectoryAsync(string id, string version, string dir, string entryDll, bool enabled)
    {
        var context = new PluginLoadContext(entryDll);
        var assembly = context.LoadFromPlugin(entryDll);

        var entryType = assembly.GetTypes()
            .FirstOrDefault(t => t.IsClass
                && t.GetCustomAttribute<PluginEntryAttribute>() is { } attr
                && string.Equals(attr.Id, id, StringComparison.Ordinal)
                && typeof(IHelperPlugin).IsAssignableFrom(t))
            ?? throw new InvalidOperationException(
                $"插件 {id} 缺少标注 [PluginEntry(\"{id}\")] 且实现 IHelperPlugin 的类型");

        var plugin = (IHelperPlugin)Activator.CreateInstance(entryType)!;
        await plugin.InitializeAsync(new HostContext(_workspaceRoot, _language, _state, id, _log ?? (_ => { }),
            () => _registry.BumpVersion()));

        _registry.Add(plugin, context, assembly, enabled);
    }

    private sealed class HostContext(string workspaceRoot, string language,
        PluginStateStore state, string pluginId, Action<string> log,
        Action pipelineChanged) : IPluginHostContext
    {
        public string WorkspaceRoot { get; } = workspaceRoot;

        public string Language { get; } = language;

        public IPluginSettingsStore Settings { get; } = new ScopedSettingsStore(state, pluginId);

        public IPluginDownloadService Download => ResourceDownloader.Instance;

        public void Log(string message) => log($"[{pluginId}] {message}");

        public void RequestPipelineRebuild() => pipelineChanged();

        private sealed class ScopedSettingsStore(PluginStateStore state, string id) : IPluginSettingsStore
        {
            public string GetSettingsJson() => state.GetSettingsJson(id) ?? "{}";

            public void SetSettingsJson(string json) => state.SetSettingsJson(id, json);
        }
    }
}
