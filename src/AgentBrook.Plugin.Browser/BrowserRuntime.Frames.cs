using AgentBrook.Plugin.Abstractions;
using Microsoft.Playwright;

namespace AgentBrook.Plugin.Browser;

/// <summary>B2.4：帧流与两类接管。官方 page.Screencast 收到即 ACK（B0.2 实测优先路径）；
/// 插件只发布不可变最新帧，宿主按序号拉取；切页/关闭/原生接管时清槽，迟到帧按代际与文档版本丢弃。</summary>
internal sealed partial class BrowserRuntime
{
    private IAsyncDisposable? _screencast;
    private CancellationTokenSource? _fallbackCts;
    private Task? _fallbackLoop;
    private long _frameSequence;
    private BrowserFrame? _latestFrame;
    private int _frameGeneration;
    private long _lastInputSequence;

    public BrowserFrame? LatestFrame => _latestFrame;

    private async Task StartFramesAsync(IPage page, BrowserSession session, int viewportWidth, int viewportHeight,
        CancellationToken token = default)
    {
        await StopFramesAsync();
        _frameGeneration = session.Generation;
        try
        {
            _screencast = await page.Screencast.StartAsync(new ScreencastStartOptions
            {
                Quality = 55,
                Size = new ScreencastSize { Width = viewportWidth, Height = viewportHeight },
                OnFrame = frame =>
                {
                    PublishFrame(page, frame.Data);
                    return Task.CompletedTask;   // 不在回调里做重活；ACK 由 SDK 在回调后执行
                },
            });
            _host.Log("[browser] 帧流已启动（screencast）");
        }
        catch (Exception exception)
        {
            // CDP 明确异常才降级为截图轮询（B0：官方路径优先，截图只作降级）
            _host.Log($"[browser] screencast 不可用，降级为截图轮询：{exception.Message}");
            _fallbackCts = new CancellationTokenSource();
            var profile = session;
            _fallbackLoop = Task.Run(async () =>
            {
                var fallbackToken = _fallbackCts.Token;
                while (!fallbackToken.IsCancellationRequested)
                {
                    try
                    {
                        var bytes = await page.ScreenshotAsync(new PageScreenshotOptions { Type = ScreenshotType.Jpeg, Quality = 55 });
                        PublishFrame(page, bytes);
                    }
                    catch { break; }
                    try { await Task.Delay(500, fallbackToken); } catch { break; }
                }
            });
        }
    }

    private void PublishFrame(IPage page, byte[] jpeg)
    {
        var session = _session;
        if (session is null || !ReferenceEquals(page, _page)) return;
        if (session.Generation != _frameGeneration) return;   // 迟到帧不覆盖新代际（导航/重绘按当前状态打标）
        var (width, height) = JpegSize(jpeg);
        var frame = new BrowserFrame
        {
            SessionId = session.SessionId,
            Generation = session.Generation,
            PageId = session.ActivePageId,
            DocumentVersion = session.DocumentVersion,
            Sequence = Interlocked.Increment(ref _frameSequence),
            CapturedAt = DateTimeOffset.UtcNow,
            Jpeg = jpeg,
            JpegWidth = width,
            JpegHeight = height,
            ViewportWidth = session.Options.ViewportWidth,
            ViewportHeight = session.Options.ViewportHeight,
        };
        Interlocked.Exchange(ref _latestFrame, frame);   // 只保留最新一帧，不排队
    }

    private async Task StopFramesAsync()
    {
        _latestFrame = null;
        if (_screencast is not null)
        {
            try { await _screencast.DisposeAsync(); } catch { /* 已断开的页面 */ }
            _screencast = null;
        }
        if (_fallbackCts is not null)
        {
            _fallbackCts.Cancel();
            if (_fallbackLoop is not null) await Task.WhenAny(_fallbackLoop, Task.Delay(1000));
            _fallbackCts.Dispose();
            _fallbackCts = null;
            _fallbackLoop = null;
        }
    }

    /// <summary>JPEG 像素尺寸：从 SOF 段读（官方帧对象不带尺寸，B0 实测）。</summary>
    internal static (int Width, int Height) JpegSize(byte[] jpeg)
    {
        for (var index = 2; index + 9 < jpeg.Length;)
        {
            if (jpeg[index] != 0xFF) { index++; continue; }
            var marker = jpeg[index + 1];
            if (marker is 0xC0 or 0xC1 or 0xC2 or 0xC3 or 0xC5 or 0xC6 or 0xC7 or 0xC9 or 0xCA or 0xCB or 0xCD or 0xCE or 0xCF)
            {
                var height = (jpeg[index + 5] << 8) | jpeg[index + 6];
                var width = (jpeg[index + 7] << 8) | jpeg[index + 8];
                return (width, height);
            }
            var length = (jpeg[index + 2] << 8) | jpeg[index + 3];
            index += 2 + Math.Max(length, 2);
        }
        return (0, 0);
    }

    // ── 接管 ────────────────────────────────────────────────────────────

    public async Task<BrowserOpResult> RequestUserTakeOverAsync(BrowserInvocationContext context, BrowserTakeOverMode mode,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (Reject(context) is { } rejection) return rejection;
            if (_session!.Phase != BrowserSessionPhase.Running)
                return Error(BrowserErrorCodes.SessionBusy, retryable: true);
            _epoch++;                                   // 撤销后续 Agent 动作
            _session.ControlOwner = mode == BrowserTakeOverMode.Native
                ? BrowserControlOwner.Native
                : BrowserControlOwner.Panel;
            if (mode == BrowserTakeOverMode.Native)
            {
                await StopFramesAsync();                // 原生接管期间不推流、清槽
                InvalidatePageWork();
            }
            else
            {
                _snapshot = null;                       // 面板接管：交还后要重新核实页面
                _lastInputSequence = 0;                 // 新一次接管：宿主的输入序号从头算
                await RefreshFrameAsync(_page, _session, cancellationToken);   // 见方法说明：静态页必须补一帧
            }
            RaiseStateChanged();
            _host.Log($"[browser] 进入{(mode == BrowserTakeOverMode.Native ? "原生" : "面板")}接管");
            return Succeeded(session: _session.Snapshot());
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 面板接管时补一帧当前画面。screencast 只在画面变化时出帧，静态页在「交还→再接管」之间不会有新帧；
    /// 若面板继续用旧帧，它的输入事件带的是旧 DocumentVersion，会被输入校验全部拒绝
    /// （2026-12-14 用户实测：再接管后点击/滚动全部失效）。
    /// </summary>
    private async Task RefreshFrameAsync(IPage? page, BrowserSession session, CancellationToken token = default)
    {
        if (page is null || page.IsClosed) return;
        try
        {
            var bytes = await page.ScreenshotAsync(new PageScreenshotOptions
            {
                Type = ScreenshotType.Jpeg,
                Quality = 55,
            }).WaitAsync(token);
            PublishFrame(page, bytes);
        }
        catch (Exception exception)
        {
            _host.Log($"[browser] 接管补帧失败：{exception.Message}");
        }
    }

    public async Task<BrowserOpResult> FinishUserTakeOverAsync(BrowserInvocationContext context,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (Reject(context) is { } rejection) return rejection;
            var session = _session!;
            if (session.ControlOwner is not (BrowserControlOwner.Panel or BrowserControlOwner.Native))
                return Error(BrowserErrorCodes.SessionBusy, retryable: true);
            var wasNative = session.ControlOwner == BrowserControlOwner.Native;
            session.ControlOwner = BrowserControlOwner.Paused;   // 交还先暂停，显式继续才恢复 Agent
            InvalidatePageWork();
            if (wasNative) await StartFramesAsync(_page!, session, session.Options.ViewportWidth, session.Options.ViewportHeight);
            RaiseStateChanged();
            _host.Log("[browser] 已交还人工控制（暂停中）");
            return new BrowserOpResult
            {
                Ok = true,
                Outcome = BrowserOutcome.Succeeded,
                SnapshotRequired = true,
                Session = session.Snapshot(),
            };
        }
        finally
        {
            _gate.Release();
        }
    }

    // ── 面板输入（仅本地面板接管态） ──────────────────────────────────

    public async Task<BrowserOpResult> InputAsync(BrowserInvocationContext context, BrowserInputEvent input,
        CancellationToken cancellationToken = default)
    {
        IPage? page;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (Reject(context) is { } rejection) return rejection;
            var session = _session!;
            if (session.ControlOwner != BrowserControlOwner.Panel)
                return Error(BrowserErrorCodes.UserInControl, retryable: false);
            if (session.Generation != input.Generation || session.ActivePageId != input.PageId || _page is null)
                return Error(BrowserErrorCodes.PageChanged, retryable: true);
            // DocumentVersion 只作提示、不再严格比较：交还/换页记账会递增版本，而静态页不出新帧，
            // 严格相等会把面板里后续的点击/滚轮全部丢成 PAGE_CHANGED（2026-12-14 实测）。
            // 代际与页仍是硬条件，足以排除「输入发给了别的页」。
            if (input.Sequence > 0 && input.Sequence <= _lastInputSequence) return Succeeded();   // 过期事件按序丢弃
            if (input.Sequence > 0) _lastInputSequence = input.Sequence;
            page = _page;
        }
        finally
        {
            _gate.Release();
        }

        try
        {
            switch (input.Kind)
            {
                case BrowserInputKind.PointerDown:
                    // Playwright 的按下用的是当前鼠标位置：必须先按坐标移动，否则永远落在 (0,0)
                    await page.Mouse.MoveAsync((float)input.X, (float)input.Y);
                    await page.Mouse.DownAsync(new() { Button = ToButton(input.Button) });
                    break;
                case BrowserInputKind.PointerMove:
                    await page.Mouse.MoveAsync((float)input.X, (float)input.Y);
                    break;
                case BrowserInputKind.PointerUp:
                    await page.Mouse.MoveAsync((float)input.X, (float)input.Y);
                    await page.Mouse.UpAsync(new() { Button = ToButton(input.Button) });
                    break;
                case BrowserInputKind.Click:
                    await page.Mouse.ClickAsync((float)input.X, (float)input.Y, new() { Button = ToButton(input.Button) });
                    break;
                case BrowserInputKind.Wheel:
                    // 滚轮落在指针所在元素上：先把指针移到面板指向的位置，
                    // 否则会用上一次留下的鼠标位置（可能是固定头部/侧栏），滚动看起来没反应。
                    await page.Mouse.MoveAsync((float)input.X, (float)input.Y);
                    await page.Mouse.WheelAsync(0, (float)input.DeltaY);
                    break;
                case BrowserInputKind.KeyDown when input.Key is { Length: > 0 } down:
                    await page.Keyboard.DownAsync(down);
                    break;
                case BrowserInputKind.KeyUp when input.Key is { Length: > 0 } up:
                    await page.Keyboard.UpAsync(up);
                    break;
                case BrowserInputKind.Text when input.Text is { Length: > 0 } text:
                    await page.Keyboard.InsertTextAsync(text);   // 走输入通道，不模拟逐键
                    break;
                case BrowserInputKind.Focus or BrowserInputKind.Blur:
                    break;   // 焦点由宿主窗口管理，页面侧无动作
                default:
                    return Error(BrowserErrorCodes.SessionBusy, retryable: false);
            }
            Touch();
            return new BrowserOpResult
            {
                Ok = true,
                Outcome = BrowserOutcome.Succeeded,
                Session = _session?.Snapshot(),
            };
        }
        catch (OperationCanceledException)
        {
            return Cancelled();
        }
        catch (PlaywrightException exception)
        {
            return PageFailure(exception);
        }
    }

    private static MouseButton ToButton(BrowserMouseButton button) => button switch
    {
        BrowserMouseButton.Middle => MouseButton.Middle,
        BrowserMouseButton.Right => MouseButton.Right,
        _ => MouseButton.Left,
    };
}
