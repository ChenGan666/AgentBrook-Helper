using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using AgentBrook.Agent.Infrastructure;

namespace AgentBrook.Helper.Support;

/// <summary>一个模型的基础价（/v1/models 的 pricing）。单价单位：点积分/Token（数值 = 美元/百万 Token）。</summary>
internal sealed record ModelPrice(decimal Input, decimal Output, decimal? CacheInput, bool DefaultPriced, OffPeakPrice? OffPeak);

/// <summary>优惠时段（北京时间，可跨零点）。价格项为空 = 回退到基础价的对应项。</summary>
internal sealed record OffPeakPrice(TimeSpan Start, TimeSpan End, decimal? Input, decimal? Output, decimal? CacheInput);

/// <summary>某一时刻的生效价（点积分/Token）。</summary>
internal readonly record struct EffectivePrice(decimal Input, decimal Output, decimal CacheInput, bool InOffPeak)
{
    /// <summary>输入、输出都不计费</summary>
    internal bool IsFree => Input <= 0 && Output <= 0;
}

/// <summary>一个模型的价格数据。供应方与规格（上下文 / 最大输出）取自同一个 /v1/models 响应。</summary>
internal sealed record ModelPricingEntry(string? OwnedBy, ModelPrice Price, long? ContextWindow = null, int? MaxOutputTokens = null);

/// <summary>
/// 模型单价目录（doc/22）：从 AgentBrook 中转的 /v1/models 取 pricing，供模型下拉的消耗速率小条与悬浮信息卡使用。
/// 独立于 ModelCatalog（不改它）：自己的请求、内存缓存（<see cref="Ttl"/>）与工作区磁盘缓存（model-pricing.json）。
/// 服务端只给基础价与优惠时段规则，生效价在显示时用 <see cref="Resolve"/> 按本机时间计算。
/// </summary>
internal static class ModelPricingCatalog
{
    internal const string CacheFile = "model-pricing.json";

    /// <summary>内存缓存有效期；过期后在下一次打开下拉时后台刷新。</summary>
    internal static readonly TimeSpan Ttl = TimeSpan.FromMinutes(10);

    /// <summary>取价失败后的重试间隔：服务不可达时不至于每次打开下拉都发请求。</summary>
    internal static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(1);

    /// <summary>磁盘缓存最长沿用时间：超过后宁可显示「暂无价格信息」也不用旧价。</summary>
    internal static readonly TimeSpan DiskMaxAge = TimeSpan.FromDays(7);

    /// <summary>价格状态。</summary>
    internal enum State
    {
        /// <summary>没有这个供应商的价格数据，也没有在取。</summary>
        Unavailable,
        /// <summary>正在取价（尚无可显示的数据）。</summary>
        Loading,
        /// <summary>已有价格数据（即使正在后台刷新）。</summary>
        Ready,
    }

    /// <summary>价格数据变化后触发（取价成功 / 失败 / 失效）。可能在后台线程触发，界面侧自行切回 UI 线程。</summary>
    internal static event Action? Changed;

    private sealed record Snapshot(IReadOnlyDictionary<string, ModelPricingEntry> Models, DateTimeOffset FetchedAt,
        bool Failed, bool Unsupported);

    private static readonly object Gate = new();
    private static readonly Dictionary<string, Snapshot> Cache = new(StringComparer.Ordinal);
    private static readonly HashSet<string> InFlight = new(StringComparer.Ordinal);
    private static readonly HashSet<string> DiskLoaded = new(StringComparer.Ordinal);
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    // ───────────────────────── 查询 ─────────────────────────

    internal static bool TryFind(string providerName, string modelId, out ModelPricingEntry? entry)
    {
        lock (Gate)
        {
            entry = null;
            var snap = GetOrLoad(providerName);
            return snap is not null && snap.Models.TryGetValue(modelId, out entry) && entry is not null;
        }
    }

    internal static State StateOf(string providerName)
    {
        lock (Gate)
        {
            var snap = GetOrLoad(providerName);
            if (snap is not null && snap.Models.Count > 0) return State.Ready;
            return InFlight.Contains(providerName) ? State.Loading : State.Unavailable;
        }
    }

    /// <summary>
    /// 保证价格数据新鲜：有效期内直接返回；过期则在后台重取（不抛异常，失败保留旧数据）。
    /// 调用后同步返回时状态即已是 Loading——取价在第一个 await 之前就已登记。
    /// </summary>
    internal static async Task EnsureFreshAsync(ProviderConfig provider)
    {
        var name = provider.Name;
        if (string.IsNullOrWhiteSpace(name) || !IsFetchable(provider)) return;

        lock (Gate)
        {
            if (InFlight.Contains(name)) return;
            var snap = GetOrLoad(name);
            if (snap is not null)
            {
                var age = DateTimeOffset.Now - snap.FetchedAt;
                // 正常数据到有效期再取；旧服务端（响应里没有 pricing）按有效期重试；取价失败按重试间隔重试
                var wait = snap.Failed ? RetryDelay : Ttl;
                if (age < wait) return;
            }
            InFlight.Add(name);
        }
        try
        {
            await RefreshCoreAsync(provider);
        }
        finally
        {
            lock (Gate) InFlight.Remove(name);
        }
    }

    /// <summary>模型清单变了：丢弃该供应商的内存与磁盘缓存（下次打开下拉重取）。</summary>
    internal static void Invalidate(string providerName)
    {
        bool removed;
        lock (Gate)
        {
            DiskLoaded.Add(providerName);   // 清掉的不能又被磁盘缓存读回来
            removed = Cache.Remove(providerName);
            SaveToDiskLocked();
        }
        if (removed) RaiseChanged();
    }

    // ───────────────────────── 取价 ─────────────────────────

    private static bool IsFetchable(ProviderConfig provider) =>
        !string.IsNullOrWhiteSpace(provider.ApiKey)
        && !ProviderConfig.IsPlaceholderApiKey(provider.ApiKey);

    private static async Task RefreshCoreAsync(ProviderConfig provider)
    {
        var name = provider.Name;
        Snapshot? snapshot;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get,
                $"{ModelCatalog.EffectiveApiBase(provider)}/models?_={DateTimeOffset.Now.ToUnixTimeMilliseconds()}");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", provider.ApiKey);
            req.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
            using var resp = await Http.SendAsync(req);
            var text = await resp.Content.ReadAsStringAsync();
            if (!resp.IsSuccessStatusCode) throw new InvalidOperationException($"HTTP {(int)resp.StatusCode}");

            var models = Parse(text, out var modelCount);
            if (models.Count == 0 && modelCount > 0)
            {
                // 服务端没带 pricing（旧版 API）：不是故障，保留旧数据（若有），到期再试
                lock (Gate)
                {
                    Cache.TryGetValue(name, out var old);
                    Cache[name] = old is not null
                        ? old with { FetchedAt = DateTimeOffset.Now, Unsupported = true }
                        : new Snapshot(models, DateTimeOffset.Now, Failed: false, Unsupported: true);
                }
                Console.Error.WriteLine($"[model-pricing] {name}: /v1/models 没有 pricing 字段（服务端未更新），暂不显示价格");
            }
            else
            {
                snapshot = new Snapshot(models, DateTimeOffset.Now, Failed: false, Unsupported: false);
                lock (Gate)
                {
                    DiskLoaded.Add(name);
                    Cache[name] = snapshot;
                    SaveToDiskLocked();
                }
            }
        }
        catch (Exception ex)
        {
            // 失败保留旧数据（标 FetchedAt=now 走重试间隔）；界面按「暂无价格信息」降级
            lock (Gate)
            {
                Cache.TryGetValue(name, out var old);
                Cache[name] = old is not null
                    ? old with { FetchedAt = DateTimeOffset.Now, Failed = true }
                    : new Snapshot(new Dictionary<string, ModelPricingEntry>(), DateTimeOffset.Now, Failed: true, Unsupported: false);
            }
            Console.Error.WriteLine($"[model-pricing] {name}: 取价失败 {ex.Message}");
        }
        RaiseChanged();
    }

    private static void RaiseChanged()
    {
        try { Changed?.Invoke(); }
        catch (Exception ex) { Console.Error.WriteLine($"[model-pricing] Changed 订阅方异常：{ex.Message}"); }
    }

    // ───────────────────────── 缓存 ─────────────────────────

    /// <summary>取内存快照；该供应商还没读过磁盘缓存时先读一次（调用方持有 Gate）。</summary>
    private static Snapshot? GetOrLoad(string providerName)
    {
        if (Cache.TryGetValue(providerName, out var snap)) return snap;
        if (!DiskLoaded.Add(providerName)) return null;

        var stored = UiPrefs.Load<ModelPricingStoreFile>(CacheFile);
        if (stored?.Providers.TryGetValue(providerName, out var p) != true) return null;
        if (p.Models.Count == 0 || DateTimeOffset.Now - p.FetchedAt > DiskMaxAge) return null;

        var models = new Dictionary<string, ModelPricingEntry>(StringComparer.Ordinal);
        foreach (var (modelId, entry) in p.Models)
        {
            var off = entry.Price.OffPeak;
            OffPeakPrice? offPeak = off is not null
                && TimeSpan.TryParseExact(off.Start, @"hh\:mm", CultureInfo.InvariantCulture, out var start)
                && TimeSpan.TryParseExact(off.End, @"hh\:mm", CultureInfo.InvariantCulture, out var end)
                ? new OffPeakPrice(start, end, off.Input, off.Output, off.CacheInput)
                : null;
            models[modelId] = new ModelPricingEntry(entry.OwnedBy,
                new ModelPrice(entry.Price.Input, entry.Price.Output, entry.Price.CacheInput, entry.Price.DefaultPriced, offPeak),
                entry.ContextWindow, entry.MaxOutputTokens);
        }
        snap = new Snapshot(models, p.FetchedAt, Failed: false, Unsupported: false);
        Cache[providerName] = snap;   // 磁盘里的时间可能已过有效期 → EnsureFreshAsync 会据此重取
        return snap;
    }

    /// <summary>把内存里的快照整体写回磁盘（调用方持有 Gate；失败不影响主流程）。</summary>
    private static void SaveToDiskLocked()
    {
        var stored = new ModelPricingStoreFile(new Dictionary<string, ModelPricingStoreProvider>(StringComparer.Ordinal));
        foreach (var (name, snap) in Cache)
        {
            if (snap.Models.Count == 0 || snap.Unsupported) continue;
            var models = new Dictionary<string, ModelPricingStoreEntry>(StringComparer.Ordinal);
            foreach (var (modelId, entry) in snap.Models)
            {
                var off = entry.Price.OffPeak;
                models[modelId] = new ModelPricingStoreEntry(entry.OwnedBy, new ModelPricingStorePrice(
                    entry.Price.Input, entry.Price.Output, entry.Price.CacheInput, entry.Price.DefaultPriced,
                    off is null ? null : new ModelPricingStoreOffPeak(FormatTime(off.Start), FormatTime(off.End), off.Input, off.Output, off.CacheInput)),
                    entry.ContextWindow, entry.MaxOutputTokens);
            }
            stored.Providers[name] = new ModelPricingStoreProvider(snap.FetchedAt, models);
        }
        UiPrefs.Save(CacheFile, stored);
    }

    // ───────────────────────── 纯函数 ─────────────────────────

    /// <summary>
    /// 解析 /v1/models 响应里的 pricing。modelCount = data 里的模型条数，
    /// 用来区分「服务端没带 pricing」（条数 > 0、结果为空）与「清单本身为空」。单条损坏跳过该条。
    /// </summary>
    internal static IReadOnlyDictionary<string, ModelPricingEntry> Parse(string json, out int modelCount)
    {
        var result = new Dictionary<string, ModelPricingEntry>(StringComparer.Ordinal);
        modelCount = 0;
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object
            || !doc.RootElement.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Array) return result;

        foreach (var model in data.EnumerateArray())
        {
            if (model.ValueKind != JsonValueKind.Object) continue;
            modelCount++;
            var id = model.TryGetProperty("id", out var idElement) ? idElement.GetString() : null;
            if (string.IsNullOrWhiteSpace(id)) continue;
            var ownedBy = model.TryGetProperty("owned_by", out var owned) && owned.ValueKind == JsonValueKind.String
                ? owned.GetString() : null;
            if (model.TryGetProperty("pricing", out var pricing) && pricing.ValueKind == JsonValueKind.Object
                && TryReadPrice(pricing, out var price))
            {
                result[id] = new ModelPricingEntry(ownedBy, price,
                    ContextWindow: TryReadInt64(model, "context_window", out var context) ? context : null,
                    MaxOutputTokens: TryReadInt64(model, "max_output_tokens", out var maxOutput) && maxOutput <= int.MaxValue ? (int)maxOutput : null);
            }
        }
        return result;
    }

    private static bool TryReadInt64(JsonElement obj, string name, out long value)
    {
        value = 0;
        if (!obj.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.Number) return false;
        try { return element.TryGetInt64(out value) && value > 0; }
        catch (FormatException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private static bool TryReadPrice(JsonElement pricing, out ModelPrice price)
    {
        price = null!;
        if (!TryReadDecimal(pricing, "input", out var input) || !TryReadDecimal(pricing, "output", out var output)) return false;
        if (input < 0 || output < 0) return false;
        TryReadDecimal(pricing, "cache_input", out var cache);
        var defaultPriced = pricing.TryGetProperty("default_priced", out var flag) && flag.ValueKind == JsonValueKind.True;

        OffPeakPrice? offPeak = null;
        if (pricing.TryGetProperty("off_peak", out var off) && off.ValueKind == JsonValueKind.Object
            && TryReadTime(off, "start", out var start) && TryReadTime(off, "end", out var end))
        {
            TryReadDecimal(off, "input", out var offInput);
            TryReadDecimal(off, "output", out var offOutput);
            TryReadDecimal(off, "cache_input", out var offCache);
            offPeak = new OffPeakPrice(start, end, offInput, offOutput, offCache);
        }

        price = new ModelPrice(input!.Value, output!.Value, cache, defaultPriced, offPeak);
        return true;
    }

    private static bool TryReadDecimal(JsonElement obj, string name, out decimal? value)
    {
        value = null;
        if (!obj.TryGetProperty(name, out var element)) return false;
        try
        {
            if (element.ValueKind == JsonValueKind.Number)
            {
                value = element.GetDecimal();
                return true;
            }
            if (element.ValueKind == JsonValueKind.String
                && decimal.TryParse(element.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
            {
                value = parsed;
                return true;
            }
        }
        catch (FormatException) { }
        catch (InvalidOperationException) { }
        return false;
    }

    private static bool TryReadTime(JsonElement obj, string name, out TimeSpan value)
    {
        value = default;
        return obj.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.String
            && TimeSpan.TryParseExact(element.GetString(), @"hh\:mm", CultureInfo.InvariantCulture, out value);
    }

    /// <summary>是否处于优惠时段：按北京时间（UTC+8）判定，支持跨零点，规则与服务端 ResolvePrice 相同。</summary>
    internal static bool InOffPeakWindow(TimeSpan start, TimeSpan end, DateTime utcNow)
    {
        var time = utcNow.AddHours(8).TimeOfDay;
        // 跨零点：start<=t || t<end；普通：start<=t && t<end
        return start <= end ? time >= start && time < end : time >= start || time < end;
    }

    /// <summary>某一时刻的生效价，逐字段回退规则与服务端 ResolvePrice 相同：
    /// 命中价缺省按输入价；处于优惠时段时输入 / 输出 / 命中各自回退（优惠命中价 → 基础命中价 → 优惠输入价）。</summary>
    internal static EffectivePrice Resolve(ModelPrice price, DateTime utcNow)
    {
        var input = price.Input;
        var output = price.Output;
        var cache = price.CacheInput ?? input;

        var off = price.OffPeak;
        var inOffPeak = off is not null && InOffPeakWindow(off.Start, off.End, utcNow);
        if (inOffPeak)
        {
            input = off!.Input ?? input;
            output = off.Output ?? output;
            cache = off.CacheInput ?? price.CacheInput ?? input;
        }
        return new EffectivePrice(input, output, cache, inOffPeak);
    }

    /// <summary>单价（点积分/Token）→ 每百万 Token 的点积分数：0.15 → "150,000"。不变文化，千分位。</summary>
    internal static string FormatPerMillion(decimal pricePerToken) =>
        Math.Round(pricePerToken * 1_000_000m, MidpointRounding.AwayFromZero).ToString("N0", CultureInfo.InvariantCulture);

    /// <summary>时刻 → "22:00"（不变文化，供文案拼接）。</summary>
    internal static string FormatTime(TimeSpan time) => ((int)time.TotalHours % 24).ToString("00", CultureInfo.InvariantCulture)
        + ":" + time.Minutes.ToString("00", CultureInfo.InvariantCulture);

    /// <summary>优惠时段 → "22:00–08:00"。</summary>
    internal static string FormatWindow(TimeSpan start, TimeSpan end) => FormatTime(start) + "–" + FormatTime(end);

    /// <summary>取一个落在优惠时段内的时刻（北京时间当日时段开始后 1 分钟；跨零点时依次看昨天 / 今天 / 明天），用来算「优惠时的生效价」。</summary>
    internal static DateTime SampleUtcInWindow(TimeSpan start, TimeSpan end, DateTime utcNow)
    {
        var beijingToday = utcNow.AddHours(8).Date;
        for (var dayOffset = -1; dayOffset <= 1; dayOffset++)
        {
            var beijing = beijingToday.AddDays(dayOffset) + start + TimeSpan.FromMinutes(1);
            var utc = DateTime.SpecifyKind(beijing.AddHours(-8), DateTimeKind.Utc);
            if (InOffPeakWindow(start, end, utc)) return utc;
        }
        return utcNow;   // 空窗口（start == end）永远不命中：调用方不会走到这里
    }

    /// <summary>Token 数缩写：128000 → "128K"，1000000 → "1M"，1500 → "1.5K"，200 → "200"。</summary>
    internal static string CompactTokens(long tokens)
    {
        if (tokens >= 1_000_000) return (tokens / 1_000_000m).ToString("0.##", CultureInfo.InvariantCulture) + "M";
        if (tokens >= 1_000) return (tokens / 1_000m).ToString("0.##", CultureInfo.InvariantCulture) + "K";
        return tokens.ToString(CultureInfo.InvariantCulture);
    }

    // ───────────────────────── 磁盘缓存格式（model-pricing.json）─────────────────────────
    // 供应商 → { 取价时间, 模型 → 价格 }。时刻存 "HH:mm" 字符串（不变文化）。

    internal sealed record ModelPricingStoreFile(Dictionary<string, ModelPricingStoreProvider> Providers);
    internal sealed record ModelPricingStoreProvider(DateTimeOffset FetchedAt, Dictionary<string, ModelPricingStoreEntry> Models);
    internal sealed record ModelPricingStoreEntry(string? OwnedBy, ModelPricingStorePrice Price, long? ContextWindow = null, int? MaxOutputTokens = null);
    internal sealed record ModelPricingStorePrice(decimal Input, decimal Output, decimal? CacheInput, bool DefaultPriced, ModelPricingStoreOffPeak? OffPeak);
    internal sealed record ModelPricingStoreOffPeak(string Start, string End, decimal? Input, decimal? Output, decimal? CacheInput);
}
