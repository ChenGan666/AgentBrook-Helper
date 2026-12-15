using AgentBrook.Agent.Plugins;
using AgentBrook.Plugin.Abstractions;

namespace AgentBrook.Helper.Core.Browser;

/// <summary>
/// 监听浏览器插件被停用并收尾（03 §2 / 04 §3）：停用只翻启用标记、不调 ShutdownAsync，
/// 插件实例与会话都还在；宿主必须自己先取消任务、再关闭会话，否则浏览器进程和 Profile 锁一直留着
/// （2026-12-14 用户实测：停用插件后 Chrome 窗口还在、无法正常使用）。
/// 卸载走 PluginManager.TryUnloadAsync → ShutdownAsync，由插件自己释放，这里不重复处理。
/// </summary>
public sealed class BrowserPluginWatcher
{
    public const string PluginId = "browser-automation";

    private readonly PluginRegistry _registry;
    private readonly Func<string> _fallbackSessionId;
    private readonly Action<string> _log;
    private IBrowserAutomationCapability? _lastCapability;

    public BrowserPluginWatcher(PluginRegistry registry, Func<string> fallbackSessionId, Action<string> log)
    {
        _registry = registry;
        _fallbackSessionId = fallbackSessionId;
        _log = log;
        _registry.VersionChanged += OnVersionChanged;
        OnVersionChanged();
    }

    private void OnVersionChanged()
    {
        var capability = _registry.GetCapability<IBrowserAutomationCapability>();
        if (capability is not null)
        {
            _lastCapability = capability;
            return;
        }
        var previous = _lastCapability;
        _lastCapability = null;
        if (previous is null) return;
        if (!_registry.IsLoaded(PluginId)) return;   // 卸载路径：TryUnloadAsync 已经调过 ShutdownAsync
        _ = Task.Run(() => StopAsync(previous));
    }

    private async Task StopAsync(IBrowserAutomationCapability capability)
    {
        var context = new BrowserInvocationContext
        {
            Channel = BrowserChannel.Local,
            AgentSessionId = capability.Current?.OwnerSessionId ?? _fallbackSessionId(),
            OperationId = "browser-plugin-disabled",
            IsInteractive = false,
        };
        try
        {
            await capability.CancelTaskAsync(context);
        }
        catch (Exception exception)
        {
            _log($"[browser] 停用后取消任务异常：{exception.Message}");
        }
        try
        {
            var result = await capability.StopAsync(context);
            if (!result.Ok) _log($"[browser] 停用后关闭会话未成功：{result.Code}");
        }
        catch (Exception exception)
        {
            _log($"[browser] 停用后关闭会话异常：{exception.Message}");
        }
    }
}
