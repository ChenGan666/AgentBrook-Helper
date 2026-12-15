using System.Text.RegularExpressions;
using AgentBrook.Plugin.Abstractions;
using Microsoft.Playwright;

namespace AgentBrook.Plugin.Browser;

/// <summary>B2.3：页面操作——无障碍快照与引用、点击/填写/提交、提取、滚动、切页、操作确认。
/// 引用 = Ai 模式快照的 `aria-ref`（B0.7 实测），按快照 id + 文档版本校验；失效先快速拒绝，不白等 SDK 超时。</summary>
internal sealed partial class BrowserRuntime
{
    private static readonly Regex RefLine = new(
        @"^\s*-\s+(?<role>[A-Za-z][\w-]*)(?:\s+""(?<name>[^""]*)""(?:\s+\[[^\]]*\])?)?.*?\[ref=(?<ref>[^\]]+)\]",
        RegexOptions.Compiled);

    private sealed record SnapshotRecord(string SnapshotId, string PageId, int Generation, long DocumentVersion, HashSet<string> Refs);

    private SnapshotRecord? _snapshot;
    private PendingBrowserAction? _pending;
    private readonly Dictionary<IPage, string> _pageIds = [];
    private int _pageSeq;

    private void AttachPageTracking(IBrowserContext context)
    {
        foreach (var page in context.Pages) RegisterPage(page);
        context.Page += (_, page) => RegisterPage(page);
    }

    private void RegisterPage(IPage page)
    {
        if (_pageIds.ContainsKey(page)) return;
        _pageIds[page] = $"page-{++_pageSeq}";
        page.Close += (_, _) =>
        {
            _pageIds.Remove(page);
            if (!ReferenceEquals(page, _page)) return;
            var fallback = _engine.Context?.Pages.FirstOrDefault(candidate => !candidate.IsClosed);
            if (fallback is null) return;
            _page = fallback;
            if (_session is not null) _session.ActivePageId = _pageIds.TryGetValue(fallback, out var id) ? id : "page-1";
            InvalidatePageWork();
            RaiseStateChanged();
        };
    }

    private void InvalidatePageWork()
    {
        _snapshot = null;
        _pending = null;
        if (_session is not null) _session.DocumentVersion++;
    }

    public Task<BrowserOpResult> SnapshotAsync(BrowserInvocationContext context, BrowserSnapshotRequest request,
        CancellationToken cancellationToken = default) =>
        SubmitAsync(context, async token =>
        {
            var session = _session;
            var page = _page;
            if (session is null || page is null) return Cancelled();
            var target = request.Scope is null ? null : await ResolveLocatorAsync(page, request.Scope, session, token);
            if (request.Scope is not null && target is null) return Error(BrowserErrorCodes.StaleElementRef, retryable: true, nextAction: "browser_snapshot");
            var root = target ?? page.Locator("body");
            var text = await root.AriaSnapshotAsync(new() { Mode = AriaSnapshotMode.Ai, Timeout = 15_000 }).WaitAsync(token);
            var elements = new List<BrowserElementRef>();
            var refs = new HashSet<string>(StringComparer.Ordinal);
            foreach (var line in text.Split('\n'))
            {
                var match = RefLine.Match(line);
                if (!match.Success) continue;
                var refId = match.Groups["ref"].Value;
                refs.Add(refId);
                elements.Add(new BrowserElementRef
                {
                    RefId = refId,
                    SnapshotId = "",   // 下面统一填
                    Role = match.Groups["role"].Value,
                    Name = match.Groups["name"].Value,
                });
            }
            var snapshotId = Guid.NewGuid().ToString("N")[..10];
            for (var index = 0; index < elements.Count; index++)
            {
                elements[index] = new BrowserElementRef
                {
                    RefId = elements[index].RefId,
                    SnapshotId = snapshotId,
                    Role = elements[index].Role,
                    Name = elements[index].Name,
                };
            }
            _snapshot = new SnapshotRecord(snapshotId, session.ActivePageId, session.Generation, session.DocumentVersion, refs);
            return new BrowserOpResult
            {
                Ok = true,
                Outcome = BrowserOutcome.Succeeded,
                Session = session.Snapshot(),
                Title = await SafeTitleAsync(page),
                Url = page.Url,
                Snapshot = new BrowserSnapshotResult
                {
                    SnapshotId = snapshotId,
                    PageId = session.ActivePageId,
                    DocumentVersion = session.DocumentVersion,
                    Title = await SafeTitleAsync(page),
                    Url = page.Url,
                    Elements = elements,
                    Truncated = false,
                },
            };
        }, cancellationToken);

    public Task<BrowserOpResult> ClickAsync(BrowserInvocationContext context, BrowserTargetRequest target,
        CancellationToken cancellationToken = default) =>
        SubmitAsync(context, token => ExecuteTargetAsync(target, click: true, value: null, clear: false, token), cancellationToken);

    public Task<BrowserOpResult> FillAsync(BrowserInvocationContext context, BrowserFillRequest request,
        CancellationToken cancellationToken = default) =>
        SubmitAsync(context, token => ExecuteTargetAsync(request.Target, click: false, request.Value, request.Clear, token),
            cancellationToken);

    /// <summary>提交：先产出待确认动作（CONFIRMATION_REQUIRED），宿主确认后由 ResolvePendingActionAsync 消费一次。</summary>
    public Task<BrowserOpResult> SubmitAsync(BrowserInvocationContext context, BrowserTargetRequest target,
        CancellationToken cancellationToken = default) =>
        SubmitAsync(context, token =>
        {
            var session = _session;
            if (session is null) return Task.FromResult(Cancelled());
            if (token.IsCancellationRequested) return Task.FromResult(Cancelled());
            var pending = new PendingBrowserAction
            {
                ActionId = Guid.NewGuid().ToString("N")[..10],
                SessionId = session.SessionId,
                Generation = session.Generation,
                PageId = session.ActivePageId,
                DocumentVersion = session.DocumentVersion,
                OperationId = context.OperationId,
                OperationKind = BrowserOperationKind.Submit,
                UserVisibleSummary = "提交页面表单",
                CreatedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(2),
            };
            _pending = pending;
            _pendingTarget = target;
            return Task.FromResult(new BrowserOpResult
            {
                Ok = false,
                Code = BrowserErrorCodes.ConfirmationRequired,
                Outcome = BrowserOutcome.NotExecuted,
                Retryable = false,
                SnapshotRequired = true,
                Session = session.Snapshot(),
                Pending = pending,
            });
        }, cancellationToken);

    private BrowserTargetRequest? _pendingTarget;

    public Task<BrowserOpResult> ResolvePendingActionAsync(BrowserInvocationContext context, string actionId, bool approve,
        CancellationToken cancellationToken = default) =>
        SubmitAsync(context, async token =>
        {
            var session = _session;
            var pending = _pending;
            if (session is null || pending is null || pending.ActionId != actionId
                || pending.SessionId != session.SessionId || pending.Generation != session.Generation
                || DateTimeOffset.UtcNow > pending.ExpiresAt || _pendingTarget is null)
            {
                _pending = null;
                _pendingTarget = null;
                return Error(BrowserErrorCodes.OperationCancelled, retryable: false);
            }
            var target = _pendingTarget;
            _pending = null;
            _pendingTarget = null;
            if (!approve) return Error(BrowserErrorCodes.UserRejected, retryable: false);
            return await ExecuteTargetAsync(target, click: true, value: null, clear: false, token);
        }, cancellationToken);

    public Task<BrowserOpResult> ExtractAsync(BrowserInvocationContext context, BrowserExtractRequest request,
        CancellationToken cancellationToken = default) =>
        SubmitAsync(context, async token =>
        {
            var session = _session;
            var page = _page;
            if (session is null || page is null) return Cancelled();
            var locator = request.Target is null ? page.Locator("body") : await ResolveLocatorAsync(page, request.Target, session, token);
            if (locator is null) return Error(BrowserErrorCodes.StaleElementRef, retryable: true, nextAction: "browser_snapshot");
            string text = request.Attribute is { Length: > 0 }
                ? await locator.GetAttributeAsync(request.Attribute).WaitAsync(token) ?? ""
                : await locator.InnerTextAsync().WaitAsync(token);
            var limit = request.MaxChars > 0 ? Math.Min(request.MaxChars, 20_000) : 4_000;
            var truncated = text.Length > limit;
            if (truncated) text = text[..limit];
            return new BrowserOpResult
            {
                Ok = true,
                Outcome = BrowserOutcome.Succeeded,
                Session = session.Snapshot(),
                Extract = new BrowserExtractResult { Text = text.Trim(), Truncated = truncated },
            };
        }, cancellationToken);

    public Task<BrowserOpResult> ScrollAsync(BrowserInvocationContext context, BrowserScrollRequest request,
        CancellationToken cancellationToken = default) =>
        SubmitAsync(context, async token =>
        {
            var session = _session;
            var page = _page;
            if (session is null || page is null) return Cancelled();
            var target = request.Target;
            if (target is not null)
            {
                var locator = await ResolveLocatorAsync(page, target, session, token);
                if (locator is null) return Error(BrowserErrorCodes.StaleElementRef, retryable: true, nextAction: "browser_snapshot");
                var beforeTarget = await ReadScrollMetricsAsync(page, session).WaitAsync(token);
                await locator.ScrollIntoViewIfNeededAsync().WaitAsync(token);
                await Task.Delay(150, token);
                var afterTarget = await ReadScrollMetricsAsync(page, session).WaitAsync(token);
                Touch();
                return Scrolled(afterTarget.MovedFrom(beforeTarget), session);
            }

            var before = await ReadScrollMetricsAsync(page, session).WaitAsync(token);
            // 先把指针移到视口中心：滚轮作用于指针下面的元素。上次操作留下的鼠标位置可能压在固定头部/侧栏上，
            // 那里滚不动，看起来就是「滚动失效」。
            await page.Mouse.MoveAsync(session.Options.ViewportWidth / 2f, session.Options.ViewportHeight / 2f)
                .WaitAsync(token);
            await page.Mouse.WheelAsync(0, (float)request.DeltaY).WaitAsync(token);
            await Task.Delay(180, token);
            var after = await ReadScrollMetricsAsync(page, session).WaitAsync(token);
            if (!after.MovedFrom(before))
            {
                // 指针下面没有可滚动容器（或容器已到底）：退回用脚本滚动主文档，保证 deltaY 有去处。
                await page.EvaluateAsync("delta => { const el = document.scrollingElement || document.documentElement; " +
                                         "if (el) el.scrollTop += delta; else window.scrollBy(0, delta); }",
                        request.DeltaY).WaitAsync(token);
                await Task.Delay(120, token);
                after = await ReadScrollMetricsAsync(page, session).WaitAsync(token);
            }
            Touch();
            return Scrolled(after.MovedFrom(before), session);
        }, cancellationToken);

    private static BrowserOpResult Scrolled(bool moved, BrowserSession session) => new()
    {
        Ok = true,
        Outcome = BrowserOutcome.Succeeded,
        PageChanged = moved,
        Session = session.Snapshot(),
        Detail = moved ? "已滚动" : "没有滚动（已在边缘或指针下没有可滚动的容器）",
    };

    private readonly record struct ScrollMetrics(double WindowY, double ContainerY)
    {
        public bool MovedFrom(ScrollMetrics other) =>
            Math.Abs(WindowY - other.WindowY) > 0.5 || Math.Abs(ContainerY - other.ContainerY) > 0.5;
    }

    /// <summary>当前主文档与指针中心处最近的可滚动容器的滚动位置。</summary>
    private static async Task<ScrollMetrics> ReadScrollMetricsAsync(IPage page, BrowserSession session)
    {
        var values = await page.EvaluateAsync<double[]>(ScrollMetricsScript,
            new[] { session.Options.ViewportWidth / 2.0, session.Options.ViewportHeight / 2.0 });
        return values is { Length: 2 } ? new ScrollMetrics(values[0], values[1]) : new ScrollMetrics(0, 0);
    }

    private const string ScrollMetricsScript = """
        ([cx, cy]) => {
          const winY = window.scrollY || (document.scrollingElement ? document.scrollingElement.scrollTop : 0);
          let node = document.elementFromPoint(cx, cy), top = 0;
          while (node && node !== document.documentElement && node !== document.body) {
            if (node.scrollHeight > node.clientHeight + 1) { top = node.scrollTop; break; }
            node = node.parentElement;
          }
          return [winY, top];
        }
        """;

    public Task<BrowserOpResult> DragAsync(BrowserInvocationContext context, BrowserDragRequest request,
        CancellationToken cancellationToken = default) =>
        SubmitAsync(context, token => ExecuteDragAsync(request, token), cancellationToken);

    private async Task<BrowserOpResult> ExecuteDragAsync(BrowserDragRequest request, CancellationToken token)
    {
        var session = _session;
        var page = _page;
        if (session is null || page is null) return Cancelled();
        var from = await ResolvePointAsync(page, request.Source, session, token);
        if (from is null)
            return Error(BrowserErrorCodes.StaleElementRef, retryable: true, nextAction: "browser_snapshot");
        var to = await ResolvePointAsync(page, request.Target, session, token);
        if (to is null)
            return Error(BrowserErrorCodes.StaleElementRef, retryable: true, nextAction: "browser_snapshot");

        var start = from.Value;
        var end = to.Value;
        var steps = Math.Clamp(request.Steps, 1, 50);
        var button = ToButton(request.Button);
        var pressed = false;
        try
        {
            await page.Mouse.MoveAsync((float)start.X, (float)start.Y).WaitAsync(token);
            await page.Mouse.DownAsync(new() { Button = button }).WaitAsync(token);
            pressed = true;
            await Task.Delay(60, token);                 // 让页面先收到 pointerdown/dragstart
            for (var step = 1; step <= steps; step++)
            {
                var t = (double)step / steps;
                await page.Mouse.MoveAsync((float)(start.X + (end.X - start.X) * t),
                    (float)(start.Y + (end.Y - start.Y) * t)).WaitAsync(token);
                await Task.Delay(15, token);
            }
            await Task.Delay(60, token);
            await page.Mouse.UpAsync(new() { Button = button }).WaitAsync(CancellationToken.None);
            pressed = false;
            Touch();
            return new BrowserOpResult
            {
                Ok = true,
                Outcome = BrowserOutcome.Succeeded,
                PageChanged = true,
                SnapshotRequired = true,
                Session = session.Snapshot(),
                Title = await SafeTitleAsync(page),
                Url = page.Url,
                Detail = $"拖动 ({start.X:F0},{start.Y:F0}) → ({end.X:F0},{end.Y:F0})",
            };
        }
        catch (OperationCanceledException)
        {
            return Cancelled();
        }
        catch (PlaywrightException exception) when (exception.Message.Contains("Timeout", StringComparison.OrdinalIgnoreCase))
        {
            return Error(BrowserErrorCodes.OperationTimeout, retryable: true);
        }
        catch (PlaywrightException)
        {
            return ClassifyDispatchFailure(mayHaveExecuted: true);
        }
        finally
        {
            if (pressed)
            {
                // 取消/异常中途退出：必须补一次抬起，否则鼠标在页面里一直按着
                try { await page.Mouse.UpAsync(new() { Button = button }); } catch { /* 页面已关 */ }
            }
        }
    }

    /// <summary>把目标解析成一个可点击/可按下的视口坐标点：坐标直用；引用/选择器先算可命中点。</summary>
    private async Task<ViewPoint?> ResolvePointAsync(IPage page, BrowserTargetRequest target, BrowserSession session,
        CancellationToken token)
    {
        if (target.X is { } x && target.Y is { } y) return new ViewPoint(x, y);
        var locator = await ResolveLocatorAsync(page, target, session, token);
        if (locator is null) return null;
        await TryScrollIntoViewAsync(locator, token);
        return await PickPointAsync(locator, token);
    }

    private readonly record struct ViewPoint(double X, double Y);

    private static async Task TryScrollIntoViewAsync(ILocator locator, CancellationToken token)
    {
        try { await locator.ScrollIntoViewIfNeededAsync(new() { Timeout = 3_000 }).WaitAsync(token); }
        catch (PlaywrightException) { /* 元素可能不可见/已脱离：交给后面的命中检测或脚本兜底 */ }
    }

    /// <summary>
    /// 选一个真正能把点击送到控件上的点。中心点被兄弟元素盖住（图标旁角标、贴边浮层等）时
    /// 原生 ClickAsync 会判定被拦截而超时，force 点击又会点在遮罩上「成功但没效果」；
    /// 这里按 5×5 候选点命中检测，要求落点元素在控件（最近的交互祖先）内部。
    /// 返回 null 表示没有可用点（零尺寸、完全被盖、跨文档），由调用方走脚本兜底。
    /// </summary>
    private static async Task<ViewPoint?> PickPointAsync(ILocator locator, CancellationToken token)
    {
        var found = await locator.EvaluateAsync<double[]?>(PickPointScript).WaitAsync(token);
        return found is { Length: 2 } ? new ViewPoint(found[0], found[1]) : null;
    }

    /// <summary>元素在子框架里：主页面鼠标坐标要跨帧换算，命中检测也不在同一文档。</summary>
    private static bool IsInSubFrame(ViewPoint point) => point.X < 0 && point.Y < 0;

    private const string PickPointScript = """
        (el) => {
          if (!el || !el.isConnected) return null;
          if (window !== window.top) return [-1, -1];   // 子框架：坐标要跨帧换算，交给 Playwright / 脚本兜底
          const doc = el.ownerDocument;
          if (doc !== document) return null;
          const container = el.closest('a,button,[role=button],label,[onclick],[tabindex],input,select,textarea,summary') || el;
          const box = container.getBoundingClientRect();
          if (!(box.width > 0 && box.height > 0)) return null;
          const deepHit = (x, y) => {
            let node = doc.elementFromPoint(x, y);
            while (node && node.shadowRoot) {
              const inner = node.shadowRoot.elementFromPoint(x, y);
              if (!inner || inner === node) break;
              node = inner;
            }
            return node;
          };
          const inside = (hit) => {
            if (!hit) return false;
            if (hit === container || container.contains(hit)) return true;
            const root = hit.getRootNode ? hit.getRootNode() : null;
            return !!(root && root.host && (root.host === container || container.contains(root.host)));
          };
          const fractions = [0.5, 0.25, 0.75, 0.15, 0.85];
          const seen = new Set();
          for (const fy of fractions) {
            for (const fx of fractions) {
              const x = box.left + box.width * fx;
              const y = box.top + box.height * fy;
              const key = Math.round(x) + ',' + Math.round(y);
              if (seen.has(key)) continue;
              seen.add(key);
              if (x < 0 || y < 0 || x >= window.innerWidth || y >= window.innerHeight) continue;
              if (inside(deepHit(x, y))) return [x, y];
            }
          }
          return null;
        }
        """;

    /// <summary>脚本兜底点击：真实鼠标点不到（零尺寸/被完全覆盖/跨文档）时用元素自身 click()，
    /// 事件仍会冒泡到框架的委托处理器（React 等），但 isTrusted=false，个别站点可能不认。</summary>
    private static async Task DomClickAsync(ILocator locator, CancellationToken token) =>
        await locator.EvaluateAsync("el => (el.closest('a,button,[role=button],label,[onclick],[tabindex]') || el).click()")
            .WaitAsync(token);


    public Task<BrowserOpResult> SwitchPageAsync(BrowserInvocationContext context, string pageId,
        CancellationToken cancellationToken = default) =>
        SubmitAsync(context, async token =>
        {
            var session = _session;
            if (session is null) return Cancelled();
            var target = _pageIds.FirstOrDefault(pair => pair.Value == pageId);
            if (target.Key is null || target.Key.IsClosed)
                return Error(BrowserErrorCodes.SessionNotFound, retryable: true, nextAction: "browser_list_pages");
            _page = target.Key;
            session.ActivePageId = pageId;
            InvalidatePageWork();
            await StopFramesAsync();
            await StartFramesAsync(target.Key, session, session.Options.ViewportWidth, session.Options.ViewportHeight);
            Touch();
            RaiseStateChanged();
            return new BrowserOpResult
            {
                Ok = true,
                Outcome = BrowserOutcome.Succeeded,
                PageChanged = true,
                SnapshotRequired = true,
                Session = session.Snapshot(),
                Url = target.Key.Url,
            };
        }, cancellationToken);

    // ── 定位与执行 ──────────────────────────────────────────────────────

    private async Task<BrowserOpResult> ExecuteTargetAsync(BrowserTargetRequest target, bool click, string? value,
        bool clear, CancellationToken token)
    {
        var session = _session;
        var page = _page;
        if (session is null || page is null) return Cancelled();
        var byPoint = target.X is not null && target.Y is not null;
        var locator = byPoint ? null : await ResolveLocatorAsync(page, target, session, token);
        if (!byPoint && locator is null)
            return Error(BrowserErrorCodes.StaleElementRef, retryable: true, nextAction: "browser_snapshot");
        try
        {
            string detail;
            if (click)
            {
                detail = await ClickTargetAsync(page, target, locator, token);
            }
            else if (target.X is { } x && target.Y is { } y)
            {
                await ClickAtAsync(page, new ViewPoint(x, y), token);
                if (clear) await page.Keyboard.PressAsync(SelectAllKeys).WaitAsync(token);
                await page.Keyboard.TypeAsync(value ?? "").WaitAsync(token);
                detail = $"坐标输入 ({x:F0},{y:F0})";
            }
            else
            {
                if (clear) await locator!.FillAsync("").WaitAsync(token);
                await locator!.FillAsync(value ?? "").WaitAsync(token);
                detail = "已填写";
            }
            Touch();
            return new BrowserOpResult
            {
                Ok = true,
                Outcome = BrowserOutcome.Succeeded,
                PageChanged = true,
                SnapshotRequired = true,
                Session = session.Snapshot(),
                Title = await SafeTitleAsync(page),
                Url = page.Url,
                Detail = detail,
            };
        }
        catch (OperationCanceledException)
        {
            return Cancelled();
        }
        catch (BrowserTargetHiddenException)
        {
            return Error(BrowserErrorCodes.ElementNotFound, retryable: true, nextAction: "browser_snapshot");
        }
        catch (PlaywrightException exception) when (exception.Message.Contains("Timeout", StringComparison.OrdinalIgnoreCase))
        {
            return Error(BrowserErrorCodes.OperationTimeout, retryable: true);
        }
        catch (PlaywrightException)
        {
            // 点击/填写已发出但没拿到结果：不重放（T09 的判定依据）
            return ClassifyDispatchFailure(mayHaveExecuted: true);
        }
    }

    /// <summary>目标不可见（display:none / visibility:hidden / 没有任何客户端矩形）：不能当成点击成功。</summary>
    private sealed class BrowserTargetHiddenException : Exception;

    private static async Task<bool> IsHiddenAsync(ILocator locator, CancellationToken token) =>
        await locator.EvaluateAsync<bool>("""
            (el) => {
              const cs = getComputedStyle(el);
              if (cs.display === 'none' || cs.visibility === 'hidden') return true;
              if (el.getClientRects().length) return false;
              const children = el.querySelectorAll('*');
              for (const child of children) if (child.getClientRects().length) return false;
              return true;
            }
            """).WaitAsync(token);

    private static string SelectAllKeys => OperatingSystem.IsMacOS() ? "Meta+A" : "Control+A";

    /// <summary>
    /// 点击目标：优先真鼠标事件（按下/抬起前先定位到可命中点），点不到再脚本兜底。
    /// 不再直接用 locator.ClickAsync：元素中心被兄弟节点盖住时它会判定拦截并空等 15 秒，
    /// force 模式又会点在遮罩上「成功但没效果」（2026-12-14 用真实 Chromium 复现）。
    /// </summary>
    private async Task<string> ClickTargetAsync(IPage page, BrowserTargetRequest target, ILocator? locator,
        CancellationToken token)
    {
        ViewPoint point;
        if (target.X is { } x && target.Y is { } y)
        {
            point = new ViewPoint(x, y);
        }
        else
        {
            await TryScrollIntoViewAsync(locator!, token);
            var picked = await PickPointAsync(locator!, token);
            if (picked is { } inFrame && IsInSubFrame(inFrame))
            {
                // 子框架：坐标换算与命中检测交给 Playwright（它能跨帧映射），失败再脚本兜底
                try
                {
                    await locator!.ClickAsync(new() { Timeout = 5_000 }).WaitAsync(token);
                    return "鼠标点击（子框架内，坐标由 Playwright 换算）";
                }
                catch (PlaywrightException)
                {
                    await DomClickAsync(locator!, token);
                    return "脚本点击（子框架内没有可命中的点，改用 element.click()）";
                }
            }
            if (picked is null)
            {
                if (await IsHiddenAsync(locator!, token))   // 不可见不等于点不到：明确报错，不假装点过
                    throw new BrowserTargetHiddenException();
                await DomClickAsync(locator!, token);
                return "脚本点击（没有可命中的点：零尺寸/被完全覆盖/跨文档，改用 element.click()）";
            }
            point = picked.Value;
        }
        await ClickAtAsync(page, point, token);
        return $"鼠标点击 ({point.X:F0},{point.Y:F0})";
    }

    /// <summary>按下后无论成败都要抬起，避免异常/取消把鼠标留在按下状态。</summary>
    private static async Task ClickAtAsync(IPage page, ViewPoint point, CancellationToken token)
    {
        await page.Mouse.MoveAsync((float)point.X, (float)point.Y).WaitAsync(token);
        await page.Mouse.DownAsync().WaitAsync(token);
        var pressed = true;
        try
        {
            await Task.Delay(15, token);
            await page.Mouse.UpAsync().WaitAsync(token);
            pressed = false;
        }
        finally
        {
            if (pressed)
            {
                try { await page.Mouse.UpAsync(); } catch { /* 页面已关 */ }
            }
        }
    }

    /// <summary>引用/快照校验：快照 id、页、代际、文档版本与编号集合都要对上，否则快速拒绝。</summary>
    private async Task<ILocator?> ResolveLocatorAsync(IPage page, BrowserTargetRequest target, BrowserSession session,
        CancellationToken token)
    {
        if (target.RefId is { Length: > 0 } refId)
        {
            var snapshot = _snapshot;
            if (snapshot is null || snapshot.Generation != session.Generation
                || snapshot.DocumentVersion != session.DocumentVersion
                || snapshot.PageId != session.ActivePageId
                || (target.SnapshotId is { Length: > 0 } wanted && wanted != snapshot.SnapshotId)
                || !snapshot.Refs.Contains(refId))
            {
                return null;
            }
            return page.Locator($"aria-ref={refId}");
        }
        if (target.Selector is { Length: > 0 } selector)
        {
            var locator = page.Locator(selector);
            var count = await locator.CountAsync().WaitAsync(token);
            return count == 1 ? locator : null;   // 目标不唯一：要求重新定位，不猜第一个
        }
        return null;   // 坐标点击在 ExecuteTargetAsync 里直接走鼠标
    }
}
