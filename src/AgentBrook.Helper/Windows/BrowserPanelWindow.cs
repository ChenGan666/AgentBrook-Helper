using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using AgentBrook.Helper.Core;
using AgentBrook.Helper.Support;
using AgentBrook.Helper.Core.Browser;
using AgentBrook.Plugin.Abstractions;

namespace AgentBrook.Helper.Windows;

/// <summary>
/// B6：浏览器镜像浮窗（插件发帧、宿主只消费）。显示侧最高约 30Hz 拉取最新帧；
/// 面板接管时把指针/键盘映射为页面 CSS 坐标转发；原生接管清空画面并拒绝输入。
/// 关闭面板只结束观察，不关闭会话（06 §1）。
/// </summary>
public sealed class BrowserPanelWindow : Window
{
    private readonly AssistantController _controller;
    private readonly Func<IBrowserAutomationCapability?> _capabilityProvider;

    private readonly Image _image = new() { Stretch = Avalonia.Media.Stretch.Uniform };
    private readonly TextBlock _status = new() { FontSize = 12, Margin = new Thickness(8, 4) };
    private readonly ListBox _steps = new() { Height = 90, Margin = new Thickness(8, 0, 8, 6) };
    private readonly ObservableCollection<string> _stepLines = [];
    private readonly DispatcherTimer _timer;
    private readonly Dictionary<string, Button> _buttons = [];

    private IBrowserAutomationCapability? _bound;
    private Bitmap? _bitmap;
    private BrowserFrame? _displayed;
    private long _lastSequence = -1;
    private bool _pressed;
    private bool _wasNative;

    public BrowserPanelWindow(AssistantController controller)
    {
        _controller = controller;
        _capabilityProvider = () => controller.Agent?.PluginManager?.Registry
            .GetCapability<IBrowserAutomationCapability>();

        Title = L("浏览器", "Browser", "Peramban");
        Width = 480;
        Height = 380;
        ShowActivated = false;                 // 浮窗默认不抢焦点（06 §1）
        Content = BuildLayout();

        _image.PointerPressed += OnPointerPressed;
        _image.PointerMoved += OnPointerMoved;
        _image.PointerReleased += OnPointerReleased;
        _image.PointerWheelChanged += OnWheel;
        KeyDown += OnKeyDown;
        KeyUp += OnKeyUp;
        TextInput += OnTextInput;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };   // 界面线程创建启停
        _timer.Tick += (_, _) => Tick();
        Opened += (_, _) =>
        {
            Rebind();
            _timer.Start();
        };
        Closed += (_, _) =>
        {
            _timer.Stop();
            Unbind();
            _bitmap?.Dispose();
            _bitmap = null;
        };
    }

    private Control BuildLayout()
    {
        var bar = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 6, Margin = new Thickness(8) };
        AddButton(bar, "pause", L("暂停", "Pause", "Jeda"), () => Call(c => c.PauseAsync(Context())));
        AddButton(bar, "resume", L("继续", "Resume", "Lanjut"), () => Call(c => c.ResumeAsync(Context())));
        AddButton(bar, "takeover", L("接管", "Take over", "Ambil alih"),
            () => Call(c => c.RequestUserTakeOverAsync(Context(), BrowserTakeOverMode.Panel)));
        AddButton(bar, "handback", L("交还", "Hand back", "Kembalikan"),
            () => Call(c => c.FinishUserTakeOverAsync(Context())));
        AddButton(bar, "stop", L("停止任务", "Stop task", "Hentikan tugas"), () => Call(c => c.CancelTaskAsync(Context())));
        AddButton(bar, "zoom", L("放大", "Zoom", "Perbesar"), ToggleZoom);
        AddButton(bar, "close", L("关闭浏览器", "Close browser", "Tutup peramban"), () => Call(c => c.StopAsync(Context())));

        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto") };
        grid.Children.Add(bar);
        Grid.SetRow(_image, 1);
        grid.Children.Add(_image);
        Grid.SetRow(_status, 2);
        grid.Children.Add(_status);
        _steps.ItemsSource = _stepLines;
        Grid.SetRow(_steps, 3);
        grid.Children.Add(_steps);
        return grid;
    }

    private void AddButton(Panel bar, string key, string text, Action action)
    {
        var button = new Button { Content = text, FontSize = 12, Padding = new Thickness(8, 3) };
        button.Click += (_, _) => action();
        _buttons[key] = button;
        bar.Children.Add(button);
    }

    private void ToggleZoom()
    {
        if (Width < 900) { Width = 1280; Height = 820; }
        else { Width = 480; Height = 380; }
    }

    private BrowserInvocationContext Context()
    {
        var session = _capabilityProvider()?.Current;
        return new BrowserInvocationContext
        {
            Channel = BrowserChannel.Local,
            AgentSessionId = session?.OwnerSessionId ?? _controller.Agent?.CurrentSessionId ?? "",
            OperationId = Guid.NewGuid().ToString("N")[..10],
            IsInteractive = true,
        };
    }

    private async void Call(Func<IBrowserAutomationCapability, Task<BrowserOpResult>> action)
    {
        var capability = _capabilityProvider();
        if (capability is null) { _status.Text = L("插件未启用", "Plugin disabled", "Plugin nonaktif"); return; }
        var result = await action(capability);
        _status.Text = result.Ok
            ? L("操作完成", "Done", "Selesai")
            : $"{result.Code ?? "failed"}";
        if (result.Code == BrowserErrorCodes.ConfirmationRequired || result.Code == BrowserErrorCodes.UserInControl)
            _status.Text = L("需要人工处理", "Manual action required", "Perlu tindakan manual");
    }

    // ── 帧拉取 ──────────────────────────────────────────────────────────

    private void Tick()
    {
        var capability = _capabilityProvider();
        if (!ReferenceEquals(capability, _bound)) Rebind();
        if (capability is null)
        {
            SetImage(null, null);
            _status.Text = L("插件未启用", "Plugin disabled", "Plugin nonaktif");
            return;
        }
        var session = capability.Current;
        if (session is null)
        {
            SetImage(null, null);
            _status.Text = L("未打开浏览器", "No session", "Belum ada sesi");
            UpdateButtons(null);
            return;
        }
        UpdateButtons(session.ControlOwner);
        if (session.ControlOwner == BrowserControlOwner.Native)
        {
            SetImage(null, null);   // 原生接管：清空画面
            _wasNative = true;
            _status.Text = L("人工操作中（画面已暂停）", "Manual control (mirror paused)", "Kontrol manual (mirror dijeda)");
            return;
        }
        _wasNative = false;
        var frame = capability.LatestFrame;
        if (frame is not null && frame.Sequence != _lastSequence)
        {
            _lastSequence = frame.Sequence;
            try { SetImage(new Bitmap(new MemoryStream(frame.Jpeg.ToArray())), frame); }
            catch { /* 单帧解码失败：保留上一帧 */ }
        }
        _status.Text = $"{session.SessionState.ToString().ToLowerInvariant()} · {session.ControlOwner.ToString().ToLowerInvariant()}"
                       + (frame is null ? "" : $" · #{frame.Sequence}");
    }

    private void SetImage(Bitmap? bitmap, BrowserFrame? frame)
    {
        if (bitmap is null && _bitmap is null) { _displayed = null; return; }
        var previous = _bitmap;
        _bitmap = bitmap;
        _displayed = frame;
        _image.Source = bitmap;
        previous?.Dispose();
        if (bitmap is null) _lastSequence = -1;
    }

    private void UpdateButtons(BrowserControlOwner? owner)
    {
        _buttons["takeover"].IsEnabled = owner == BrowserControlOwner.Agent || owner == BrowserControlOwner.Paused;
        _buttons["handback"].IsEnabled = owner is BrowserControlOwner.Panel or BrowserControlOwner.Native;
        _buttons["pause"].IsEnabled = owner == BrowserControlOwner.Agent;
        _buttons["resume"].IsEnabled = owner == BrowserControlOwner.Paused;
        _image.Cursor = owner == BrowserControlOwner.Panel ? new Cursor(StandardCursorType.Cross) : Cursor.Default;
    }

    // ── 输入 ────────────────────────────────────────────────────────────

    private bool TryInput(BrowserInputKind kind, Point position, double deltaY = 0, string? key = null, string? text = null)
    {
        var capability = _capabilityProvider();
        var session = capability?.Current;
        var frame = _displayed;
        if (capability is null || session is null || frame is null
            || session.ControlOwner != BrowserControlOwner.Panel) return false;
        var local = position;   // Image 局部坐标即控件 DIP
        if (!BrowserViewportMapper.TryMap(_image.Bounds.Width, _image.Bounds.Height, frame.JpegWidth, frame.JpegHeight,
                frame.ViewportWidth, frame.ViewportHeight, local.X, local.Y, out var cssX, out var cssY)) return false;
        _ = capability.InputAsync(Context(), new BrowserInputEvent
        {
            Generation = frame.Generation,
            PageId = frame.PageId,
            DocumentVersion = frame.DocumentVersion,
            Kind = kind,
            X = cssX,
            Y = cssY,
            DeltaY = deltaY,
            Key = key,
            Text = text,
        });
        return true;
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        Activate();   // 键盘转发前显式激活面板窗口（B0.3）
        _pressed = true;
        TryInput(BrowserInputKind.PointerDown, e.GetPosition(_image));
    }

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_pressed) TryInput(BrowserInputKind.PointerMove, e.GetPosition(_image));
    }

    private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        _pressed = false;
        TryInput(BrowserInputKind.PointerUp, e.GetPosition(_image));
    }

    private void OnWheel(object? sender, PointerWheelEventArgs e)
        => TryInput(BrowserInputKind.Wheel, e.GetPosition(_image), deltaY: e.Delta.Y * 100);

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (TryInput(BrowserInputKind.KeyDown, default, key: e.Key.ToString())) e.Handled = true;
    }

    private void OnKeyUp(object? sender, KeyEventArgs e)
    {
        if (TryInput(BrowserInputKind.KeyUp, default, key: e.Key.ToString())) e.Handled = true;
    }

    private void OnTextInput(object? sender, TextInputEventArgs e)
    {
        if (TryInput(BrowserInputKind.Text, default, text: e.Text)) e.Handled = true;
    }

    // ── 绑定与退订 ──────────────────────────────────────────────────────

    private void Rebind()
    {
        Unbind();
        _bound = _capabilityProvider();
        if (_bound is not null)
        {
            _bound.StateChanged += OnStateChanged;
            _bound.StepReported += OnStepReported;
        }
    }

    private void Unbind()
    {
        if (_bound is null) return;
        _bound.StateChanged -= OnStateChanged;
        _bound.StepReported -= OnStepReported;
        _bound = null;
    }

    private void OnStateChanged() => Dispatcher.UIThread.Post(() => { /* 下一拍 Tick 读状态 */ });

    private void OnStepReported(BrowserStep step) => Dispatcher.UIThread.Post(() =>
    {
        _stepLines.Insert(0, $"{step.Description} · {step.Status.ToString().ToLowerInvariant()}");
        while (_stepLines.Count > 30) _stepLines.RemoveAt(_stepLines.Count - 1);
    });

    private static string L(string zh, string en, string id) => I18n.Lang switch
    {
        "en" => en,
        "id" => id,
        _ => zh,
    };
}
