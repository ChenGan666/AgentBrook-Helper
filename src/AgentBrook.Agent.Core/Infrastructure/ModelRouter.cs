using System.Collections.Concurrent;
using AgentBrook.Agent.Configuration;
using Microsoft.Extensions.AI;
using OpenAI;

namespace AgentBrook.Agent.Infrastructure;

/// <summary>
/// 按任务角色把工作路由到不同能力的模型（分级用模）：
/// 主对话用用户当前选中的模型；子 Agent / 摘要压缩等辅助工作默认用清单中的轻量模型，
/// 可在 appsettings.json 的 Agent:SubAgentModel / Agent:SummarizeModel 显式指定。
/// 辅助客户端按「baseUrl#model」缓存，供应商切换后调用 Reset 失效重建。
/// </summary>
public sealed class ModelRouter
{
    /// <summary>角色：子 Agent（委派任务）。</summary>
    public const string RoleSubAgent = "subagent";

    /// <summary>角色：会话摘要压缩。</summary>
    public const string RoleSummarize = "summarize";

    /// <summary>角色：视觉验收（vision_check）。走 <see cref="ResolveVision"/>，不走 <see cref="Resolve"/>。</summary>
    public const string RoleVision = "vision";

    private readonly AppConfig _config;
    private readonly Func<ProviderConfig> _activeProvider;
    private readonly Func<IChatClient, IChatClient>? _decorate;   // 隐私脱敏壳（D13 显式传入）
    private readonly ConcurrentDictionary<string, IChatClient> _clients = new(StringComparer.Ordinal);

    public ModelRouter(AppConfig config, Func<ProviderConfig> activeProvider, Func<IChatClient, IChatClient>? decorate = null)
    {
        _config = config;
        _activeProvider = activeProvider;
        _decorate = decorate;
    }

    /// <summary>解析角色应使用的模型名。角色配置为空时取供应商清单中的首个模型（约定为轻量模型）。</summary>
    public string ResolveModel(string role) => role switch
    {
        RoleSubAgent => Pick(_config.Agent.SubAgentModel),
        RoleSummarize => Pick(_config.Agent.SummarizeModel),
        _ => MainModel(),
    };

    /// <summary>
    /// 获取执行角色任务所需的 (模型, 客户端)。模型与主模型相同时返回主客户端本身（调用方传入），
    /// 避免为同一模型重复建客户端。
    /// </summary>
    public (string Model, IChatClient Client) Resolve(string role, IChatClient mainClient)
    {
        var provider = _activeProvider();
        var model = ResolveModel(role);
        if (string.Equals(model, MainModel(), StringComparison.Ordinal))
        {
            return (model, mainClient);
        }
        return (model, GetOrCreate(provider, model));
    }

    /// <summary>
    /// 视觉角色的 (模型, 客户端)。与 <see cref="Resolve"/> 不同：Agent:VisionModel 为空、或不在当前供应商的清单里时，
    /// 用**当前对话模型**——不回退到清单首个模型（那个位置约定是轻量文本模型，多半看不了图）。
    /// </summary>
    public (string Model, IChatClient Client) ResolveVision(IChatClient mainClient, Action<string>? log = null)
    {
        var provider = _activeProvider();
        var main = MainModel();
        var configured = _config.Agent.VisionModel;
        if (!string.IsNullOrWhiteSpace(configured) && provider.Models.Contains(configured, StringComparer.Ordinal))
        {
            return string.Equals(configured, main, StringComparison.Ordinal)
                ? (main, mainClient)
                : (configured, GetOrCreate(provider, configured));
        }
        if (!string.IsNullOrWhiteSpace(configured))
        {
            log?.Invoke($"⚠ 视觉模型 {configured} 不在当前供应商的清单里，vision_check 改用当前对话模型 {main}");
        }
        return (main, mainClient);
    }

    private IChatClient GetOrCreate(ProviderConfig provider, string model)
    {
        var key = $"{provider.BaseUrl}#{model}";
        return _clients.GetOrAdd(key, _ => AgentFactory.CreateChatClient(provider.BaseUrl, provider.ApiKey, model, decorate: _decorate));
    }

    /// <summary>供应商或其连接参数变化后清空辅助客户端缓存。</summary>
    public void Reset()
    {
        foreach (var kv in _clients)
        {
            try { (kv.Value as IDisposable)?.Dispose(); } catch { }
        }
        _clients.Clear();
    }

    private string MainModel()
    {
        var p = _activeProvider();
        return string.IsNullOrEmpty(p.ActiveModel) ? p.Models.FirstOrDefault() ?? "" : p.ActiveModel;
    }

    private string Pick(string? configured)
    {
        var p = _activeProvider();
        if (!string.IsNullOrWhiteSpace(configured) && p.Models.Contains(configured, StringComparer.Ordinal))
        {
            return configured;
        }
        // 未配置或不在清单：回退为清单首个模型（约定清单按能力降序，首个为轻量模型）
        return p.Models.FirstOrDefault() ?? MainModel();
    }
}
