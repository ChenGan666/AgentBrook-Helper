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
            var before = await page.EvaluateAsync<double>("() => window.scrollY").WaitAsync(token);
            if (request.Target is { } target)
            {
                var locator = await ResolveLocatorAsync(page, target, session, token);
                if (locator is null) return Error(BrowserErrorCodes.StaleElementRef, retryable: true, nextAction: "browser_snapshot");
                await locator.ScrollIntoViewIfNeededAsync().WaitAsync(token);
            }
            else
            {
                await page.Mouse.WheelAsync(0, (float)request.DeltaY).WaitAsync(token);
            }
            await Task.Delay(200, token);
            var after = await page.EvaluateAsync<double>("() => window.scrollY").WaitAsync(token);
            Touch();
            return new BrowserOpResult
            {
                Ok = true,
                Outcome = BrowserOutcome.Succeeded,
                PageChanged = Math.Abs(after - before) > 0.5,
                Session = session.Snapshot(),
            };
        }, cancellationToken);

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
            if (click)
            {
                if (target.X is { } x && target.Y is { } y) await page.Mouse.ClickAsync((float)x, (float)y).WaitAsync(token);
                else await locator.ClickAsync(new() { Timeout = 15_000 }).WaitAsync(token);
            }
            else if (target.X is { } x && target.Y is { } y)
            {
                await page.Mouse.ClickAsync((float)x, (float)y).WaitAsync(token);
                if (clear) await page.Keyboard.PressAsync("Control+A").WaitAsync(token);
                await page.Keyboard.TypeAsync(value ?? "").WaitAsync(token);
            }
            else
            {
                if (clear) await locator!.FillAsync("").WaitAsync(token);
                await locator!.FillAsync(value ?? "").WaitAsync(token);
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
            // 点击/填写已发出但没拿到结果：不重放（T09 的判定依据）
            return ClassifyDispatchFailure(mayHaveExecuted: true);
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
