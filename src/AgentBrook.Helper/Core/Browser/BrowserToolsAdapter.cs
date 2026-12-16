using System.Text.Json;
using AgentBrook.Agent;
using AgentBrook.Plugin.Abstractions;
using Microsoft.Extensions.AI;

namespace AgentBrook.Helper.Core.Browser;

/// <summary>
/// B5：14 个浏览器模型工具 → 能力分发。所有工具先判调用来源（BrowserTurnOrigin），再查能力；
/// 结果按白名单映射，不序列化插件 DTO；`browser_submit` 的确认走宿主 AskUserAsync，插件只消费一次。
/// 浏览器工具只给主 Agent：群聊自动交流与 A2A 远程处理构造代理时用 IsBrowserTool 过滤掉。
/// </summary>
public sealed class BrowserToolsAdapter(Func<IBrowserAutomationCapability?> capabilityProvider, IBrookInteraction interaction)
{
    private const int MaxToolOutputChars = 12_000;

    public static bool IsBrowserTool(AITool tool) => IsBrowserToolName(tool.Name);

    /// <summary>按工具名判断是否浏览器工具（类型未知时用，如气泡轨道事件里的工具名）。</summary>
    public static bool IsBrowserToolName(string? name) =>
        !string.IsNullOrEmpty(name) && name.StartsWith("browser_", StringComparison.Ordinal);

    /// <summary>外部代理的工具列表：保留既有工具，去掉浏览器工具（用户 2026-12-13 定）。</summary>
    public static List<AITool> FilterForExternalAgent(IEnumerable<AITool> tools) =>
        tools.Where(tool => !IsBrowserTool(tool)).ToList();

    public IEnumerable<AITool> BuildTools()
    {
        yield return Tool("browser_open", "打开或复用本对话的浏览器会话。url 可选（首次导航）。",
            async (string? url, CancellationToken ct) =>
            {
                if (!TryContext(ct, out var ctx, out var capability, out var error)) return error!;
                var result = await capability!.StartAsync(ctx!, new BrowserStartOptions(), ct);
                if (result.Ok && url is { Length: > 0 }) result = await capability.NavigateAsync(AfterOpen(ctx!), url, ct);
                return Map(result);
            });
        yield return Tool("browser_status", "查看当前浏览器会话状态，不启动引擎。", async (CancellationToken ct) =>
        {
            if (!TryContext(ct, out _, out var capability, out var error)) return error!;
            var current = capability!.Current;
            return Map(new BrowserOpResult
            {
                Ok = true,
                Outcome = BrowserOutcome.Succeeded,
                Session = current,
                Title = capability.EngineState.ToString(),
            });
        });
        yield return Tool("browser_close", "关闭本对话的浏览器会话（无会话幂等）。", async (CancellationToken ct) =>
        {
            if (!TryContext(ct, out var ctx, out var capability, out var error)) return error!;
            return Map(await capability!.StopAsync(ctx!, ct));
        });
        yield return Tool("browser_navigate", "在当前页面导航到 url。", async (string url, CancellationToken ct) =>
        {
            if (!TryContext(ct, out var ctx, out var capability, out var error)) return error!;
            return Map(await capability!.NavigateAsync(ctx!, url, ct));
        });
        yield return Tool("browser_back", "浏览器后退；无历史时明确告知无变化。", async (CancellationToken ct) =>
        {
            if (!TryContext(ct, out var ctx, out var capability, out var error)) return error!;
            return Map(await capability!.BackAsync(ctx!, ct));
        });
        yield return Tool("browser_snapshot", "获取页面无障碍快照与元素引用。mode=compact|scope，scope 可选 CSS 选择器。",
            async (string? mode, string? scope, CancellationToken ct) =>
            {
                if (!TryContext(ct, out var ctx, out var capability, out var error)) return error!;
                var request = new BrowserSnapshotRequest
                {
                    Mode = string.Equals(mode, "scope", StringComparison.OrdinalIgnoreCase)
                        ? BrowserSnapshotMode.Scope
                        : BrowserSnapshotMode.Compact,
                    Scope = scope is { Length: > 0 } ? new BrowserTargetRequest { Selector = scope } : null,
                };
                return Map(await capability!.SnapshotAsync(ctx!, request, ct));
            });
        yield return Tool("browser_click", "点击元素：可用 snapshotId+refId，或唯一 CSS selector，或视口坐标 x,y。",
            async (string? snapshotId, string? refId, string? selector, double? x, double? y, CancellationToken ct) =>
            {
                if (!TryContext(ct, out var ctx, out var capability, out var error)) return error!;
                return Map(await capability!.ClickAsync(ctx!, Target(snapshotId, refId, selector, x, y), ct));
            });
        yield return Tool("browser_fill", "向输入框填写文本（clear 默认 true）。目标同上。",
            async (string? snapshotId, string? refId, string? selector, string value, bool? clear, CancellationToken ct) =>
            {
                if (!TryContext(ct, out var ctx, out var capability, out var error)) return error!;
                return Map(await capability!.FillAsync(ctx!, new BrowserFillRequest
                {
                    Target = Target(snapshotId, refId, selector, null, null),
                    Value = value,
                    Clear = clear ?? true,
                }, ct));
            });
        yield return Tool("browser_submit", "提交（可能改变业务状态）：先请求用户确认，同意后只执行一次。目标同上。",
            async (string? snapshotId, string? refId, string? selector, double? x, double? y, CancellationToken ct) =>
            {
                if (!TryContext(ct, out var ctx, out var capability, out var error)) return error!;
                var result = await capability!.SubmitAsync(ctx!, Target(snapshotId, refId, selector, x, y), ct);
                if (result.Code != BrowserErrorCodes.ConfirmationRequired || result.Pending is null) return Map(result);
                var answer = await interaction.AskUserAsync(
                    result.Pending.UserVisibleSummary + "（同意 / 拒绝）", "同意|拒绝", ct);
                var approve = answer.Contains("同意", StringComparison.Ordinal)
                              || answer.Contains("yes", StringComparison.OrdinalIgnoreCase)
                              || answer.Contains("approve", StringComparison.OrdinalIgnoreCase);
                var resolved = await capability.ResolvePendingActionAsync(ctx!, result.Pending.ActionId, approve, ct);
                return Map(resolved);
            });
        yield return Tool("browser_extract", "提取区域文本或属性（attr 可选），maxChars 受宿主上限约束。",
            async (string? selector, string? attr, int? maxChars, CancellationToken ct) =>
            {
                if (!TryContext(ct, out var ctx, out var capability, out var error)) return error!;
                return Map(await capability!.ExtractAsync(ctx!, new BrowserExtractRequest
                {
                    Target = selector is { Length: > 0 } ? new BrowserTargetRequest { Selector = selector } : null,
                    Attribute = attr,
                    MaxChars = maxChars ?? 0,
                }, ct));
            });
        yield return Tool("browser_scroll", "滚动页面 deltaY 像素（正值向下）；target 选择器可选（滚到该元素）。",
            async (double deltaY, string? selector, CancellationToken ct) =>
            {
                if (!TryContext(ct, out var ctx, out var capability, out var error)) return error!;
                return Map(await capability!.ScrollAsync(ctx!, new BrowserScrollRequest
                {
                    DeltaY = deltaY,
                    Target = selector is { Length: > 0 } ? new BrowserTargetRequest { Selector = selector } : null,
                }, ct));
            });
        yield return Tool("browser_drag",
            "拖动：在起点按下、分步移动到终点后抬起（滑块、排序、画布、HTML5 拖放）。" +
            "起点和终点各用 refId、唯一 CSS selector 或视口坐标 x,y 指定；steps 默认 12。",
            async (string? fromRefId = null, string? fromSelector = null, double? fromX = null, double? fromY = null,
                string? toRefId = null, string? toSelector = null, double? toX = null, double? toY = null,
                int steps = 12, CancellationToken ct = default) =>
            {
                if (!TryContext(ct, out var ctx, out var capability, out var error)) return error!;
                if (capability is not IBrowserDragCapability drag)
                    return Fail(BrowserErrorCodes.OperationUnsupported, "当前浏览器插件版本不支持拖动，请升级插件", retryable: false);
                return Map(await drag.DragAsync(ctx!, new BrowserDragRequest
                {
                    Source = Target(null, fromRefId, fromSelector, fromX, fromY),
                    Target = Target(null, toRefId, toSelector, toX, toY),
                    Steps = steps,
                }, ct));
            });
        yield return Tool("browser_wait", "等待条件：condition=exists|visible|hidden|text，selector 必需（text 也可），timeoutMs 有限。",
            async (string condition, string? selector, string? text, int? timeoutMs, CancellationToken ct) =>
            {
                if (!TryContext(ct, out var ctx, out var capability, out var error)) return error!;
                var kind = condition.ToLowerInvariant() switch
                {
                    "exists" => BrowserWaitCondition.Exists,
                    "hidden" => BrowserWaitCondition.Hidden,
                    "text" => BrowserWaitCondition.TextContains,
                    _ => BrowserWaitCondition.Visible,
                };
                return Map(await capability!.WaitAsync(ctx!, new BrowserWaitRequest
                {
                    Condition = kind,
                    Target = selector is { Length: > 0 } ? new BrowserTargetRequest { Selector = selector } : null,
                    Text = text,
                    TimeoutMs = timeoutMs ?? 15_000,
                }, ct));
            });
        yield return Tool("browser_login", "在已有会话发起人工登录流程（等待人工完成，不占执行锁）。",
            async (string url, CancellationToken ct) =>
            {
                if (!TryContext(ct, out var ctx, out var capability, out var error)) return error!;
                return Map(await capability!.LoginAsync(ctx!, url, ct));
            });
    }

    private static BrowserInvocationContext AfterOpen(BrowserInvocationContext context) => context;

    private static BrowserTargetRequest Target(string? snapshotId, string? refId, string? selector, double? x, double? y) => new()
    {
        SnapshotId = snapshotId,
        RefId = refId,
        Selector = selector,
        X = x,
        Y = y,
    };

    /// <summary>来源与能力门卫：外部回合 CHANNEL_NOT_ALLOWED，未安装/停用 PLUGIN_DISABLED。</summary>
    private bool TryContext(CancellationToken ct, out BrowserInvocationContext? context,
        out IBrowserAutomationCapability? capability, out string? error)
    {
        context = null;
        capability = null;
        error = null;
        var turn = BrowserTurnOrigin.TryGetLocalTurn();
        if (turn is null)
        {
            error = Fail(BrowserErrorCodes.ChannelNotAllowed, "仅 Helper 本地对话可用", retryable: false);
            return false;
        }
        capability = capabilityProvider();
        if (capability is null)
        {
            error = Fail(BrowserErrorCodes.PluginDisabled, "浏览器插件未启用或未安装", retryable: false);
            return false;
        }
        context = new BrowserInvocationContext
        {
            Channel = BrowserChannel.Local,
            AgentSessionId = turn.Value.SessionId,
            TurnId = turn.Value.Turn,
            OperationId = Guid.NewGuid().ToString("N")[..12],
            IsInteractive = true,
        };
        return true;
    }

    private static string Fail(string code, string text, bool retryable) => JsonSerializer.Serialize(new
    {
        ok = false,
        code,
        outcome = "not_executed",
        retryable,
        message = text,
    });

    /// <summary>结果白名单映射：只给模型可见字段，不序列化插件 DTO；保留 false 与 0。</summary>
    internal static string Map(BrowserOpResult result)
    {
        object? elements = result.Snapshot is null
            ? null
            : result.Snapshot.Elements.Select(element => new
            {
                refId = element.RefId,
                role = element.Role,
                name = element.Name,
                state = element.State,
            }).ToArray();
        var payload = new
        {
            ok = result.Ok,
            code = result.Code,
            outcome = result.Outcome switch
            {
                BrowserOutcome.Succeeded => "succeeded",
                BrowserOutcome.Failed => "failed",
                BrowserOutcome.Unknown => "unknown",
                _ => "not_executed",
            },
            retryable = result.Retryable,
            pageChanged = result.PageChanged,
            snapshotRequired = result.SnapshotRequired,
            nextAction = result.NextAction,
            durationMs = result.DurationMs,
            detail = result.Detail,
            title = result.Title,
            url = result.Url,
            session = result.Session is null
                ? null
                : new
                {
                    sessionId = result.Session.SessionId,
                    generation = result.Session.Generation,
                    state = result.Session.SessionState.ToString().ToLowerInvariant(),
                    controlOwner = result.Session.ControlOwner.ToString().ToLowerInvariant(),
                    documentVersion = result.Session.DocumentVersion,
                    activePageId = result.Session.ActivePageId,
                },
            snapshot = result.Snapshot is null
                ? null
                : new
                {
                    snapshotId = result.Snapshot.SnapshotId,
                    pageId = result.Snapshot.PageId,
                    title = result.Snapshot.Title,
                    url = result.Snapshot.Url,
                    truncated = result.Snapshot.Truncated,
                    elements,
                },
            extract = result.Extract is null ? null : new { text = result.Extract.Text, truncated = result.Extract.Truncated },
            pages = result.Pages?.Select(page => new { pageId = page.PageId, url = page.Url, title = page.Title, active = page.IsActive }),
            pending = result.Pending?.UserVisibleSummary,
        };
        var json = JsonSerializer.Serialize(payload);
        return json.Length <= MaxToolOutputChars ? json : json[..MaxToolOutputChars];
    }

    private static AITool Tool(string name, string description, Delegate handler) =>
        AIFunctionFactory.Create(handler, name, description);
}
