using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;
using Avalonia.Threading;
using AgentBrook.Helper.Support;

namespace AgentBrook.Helper.Views;

/// <summary>
/// 子代理身份图标（用户提供 SVG：显示器机器人 + 动态双眼）：
/// 白色机器人画在子代理专属色圆底上，双眼状态动画随 worker 状态变化——
/// 思考=眨眼（每 ~2.7s）/ 执行=左右扫视+眨眼 / 等待=半闭琥珀色 / 完成=绿色弹跳。
/// 气泡轨道芯片与主会话子代理执行区块共用本控件：状态与微动画天然同步。
/// 动画全部走「属性置终态 + DoubleTransition 平滑」的稳定路径（Avalonia 12），定时器只打节拍。
/// 眼位按 1024 viewBox 外形包围盒（x∈[0,1024]、y≈[146.4,843.4]）等比换算到芯片内。
/// </summary>
public sealed class WorkerAgentGlyph : Border
{
    public enum GlyphState
    {
        Thinking,
        Working,
        Waiting,
        Done,
    }

    /// <summary>默认芯片直径（比普通工具芯片 20 略大，机器人双眼状态才可辨）。</summary>
    public const double DefaultChipSize = 26;

    private const double BaseChipSize = 26;              // 下面眼位常数按 26 直径标定
    private const double BodyWidthAtBase = 18;           // 外形在 26 芯片内的宽度
    private const double BodyAspect = 1024d / 697d;      // 包围盒宽高比
    private const double EyeX1 = 0.3734;                 // 左眼中心（相对外形包围盒）
    private const double EyeX2 = 0.6266;                 // 右眼中心
    private const double EyeY1 = 0.5826;                 // 眼中心 Y（右眼略低 0.005）
    private const double EyeY2 = 0.5876;
    private const double EyeDiameterFactor = 0.145;      // 眼直径 / 外形宽度（≥ SVG 原始比例，保证可辨）

    private static readonly Color EyeBase = UiTheme.C(ThemeToken.OnAccent);   // 思考/执行：白瞳（显示器镂空屏上清晰可辨）
    private static readonly Color EyeWaiting = UiTheme.C(ThemeToken.EyeWaiting);
    private static readonly Color EyeDone = UiTheme.C(ThemeToken.Green);

    private readonly Ellipse _eyeL = new();
    private readonly Ellipse _eyeR = new();
    private readonly double _eyeSize;
    private readonly double _homeX1;
    private readonly double _homeX2;
    private readonly double _homeY1;
    private readonly double _homeY2;
    private readonly DispatcherTimer _tickTimer;
    private int _tick;
    private GlyphState _state = GlyphState.Thinking;

    public WorkerAgentGlyph(Color workerColor, double chipSize = DefaultChipSize)
    {
        Width = chipSize;
        Height = chipSize;
        CornerRadius = new CornerRadius(chipSize / 2);
        Background = new SolidColorBrush(workerColor);
        BorderBrush = UiTheme.B(ThemeToken.OnAccent);
        BorderThickness = new Thickness(1.2);

        // 白色机器人外形（Icon.WorkerRobot），居中摆放
        var bodyWidth = BodyWidthAtBase * chipSize / BaseChipSize;
        var bodyHeight = bodyWidth / BodyAspect;
        var bx = (chipSize - bodyWidth) / 2;
        var by = (chipSize - bodyHeight) / 2;
        var body = new PathIcon
        {
            Width = bodyWidth,
            Height = bodyHeight,
            Foreground = UiTheme.B(ThemeToken.OnAccent),
            IsHitTestVisible = false,
        };
        if (Application.Current?.TryFindResource("Icon.WorkerRobot", out var res) == true
            && res is StreamGeometry g)
        {
            body.Data = g;
        }

        // 双眼：椭圆形，Canvas 定位 + 属性过渡动画
        _eyeSize = EyeDiameterFactor * bodyWidth;
        _homeX1 = bx + EyeX1 * bodyWidth - _eyeSize / 2;
        _homeX2 = bx + EyeX2 * bodyWidth - _eyeSize / 2;
        _homeY1 = by + EyeY1 * bodyHeight - _eyeSize / 2;
        _homeY2 = by + EyeY2 * bodyHeight - _eyeSize / 2;

        var canvas = new Canvas { Width = chipSize, Height = chipSize };
        Canvas.SetLeft(body, bx);
        Canvas.SetTop(body, by);
        canvas.Children.Add(body);

        var transitions = new Transitions
        {
            new DoubleTransition { Property = Canvas.LeftProperty, Duration = TimeSpan.FromMilliseconds(160) },
            new DoubleTransition { Property = Canvas.TopProperty, Duration = TimeSpan.FromMilliseconds(160) },
            new DoubleTransition { Property = HeightProperty, Duration = TimeSpan.FromMilliseconds(90) },
            new DoubleTransition { Property = WidthProperty, Duration = TimeSpan.FromMilliseconds(180) },
        };
        foreach (var eye in new[] { _eyeL, _eyeR })
        {
            eye.Width = _eyeSize;
            eye.Height = _eyeSize;
            eye.Fill = new SolidColorBrush(EyeBase);
            eye.Transitions = transitions;
            canvas.Children.Add(eye);
        }
        Canvas.SetLeft(_eyeL, _homeX1);
        Canvas.SetTop(_eyeL, _homeY1);
        Canvas.SetLeft(_eyeR, _homeX2);
        Canvas.SetTop(_eyeR, _homeY2);
        Child = canvas;

        _tickTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _tickTimer.Tick += (_, _) => OnTick();
        _tickTimer.Start();
    }

    /// <summary>切换状态形态；等待/完成为静态形态（完成触发一次弹跳），思考/执行才需要动画节拍。</summary>
    public void SetState(GlyphState state)
    {
        _state = state;
        _tick = 0;
        // 先复位基线，再应用状态形态
        _eyeL.Width = _eyeSize;
        _eyeR.Width = _eyeSize;
        _eyeL.Height = _eyeSize;
        _eyeR.Height = _eyeSize;
        Canvas.SetLeft(_eyeL, _homeX1);
        Canvas.SetLeft(_eyeR, _homeX2);
        switch (state)
        {
            case GlyphState.Waiting:
                _eyeL.Height = _eyeSize * 0.42;   // 半闭
                _eyeR.Height = _eyeSize * 0.42;
                SetFill(EyeWaiting);
                _tickTimer.Stop();
                break;
            case GlyphState.Done:
                SetFill(EyeDone);
                _tickTimer.Stop();
                Bounce();
                break;
            default:   // Thinking / Working
                SetFill(EyeBase);
                if (!_tickTimer.IsEnabled)
                {
                    _tickTimer.Start();
                }
                break;
        }
    }

    /// <summary>停止动画节拍（卡片移除/整卡收起时调用，防后台定时器空转）：动态状态停在基线形态。</summary>
    public void Stop()
    {
        _tickTimer.Stop();
        if (_state is GlyphState.Thinking or GlyphState.Working)
        {
            _eyeL.Height = _eyeSize;
            _eyeR.Height = _eyeSize;
            Canvas.SetLeft(_eyeL, _homeX1);
            Canvas.SetLeft(_eyeR, _homeX2);
        }
    }

    private void SetFill(Color color)
    {
        _eyeL.Fill = new SolidColorBrush(color);
        _eyeR.Fill = new SolidColorBrush(color);
    }

    private void OnTick()
    {
        _tick++;
        switch (_state)
        {
            case GlyphState.Thinking:
                if (_tick % 9 == 0)
                {
                    Blink();   // 每 ~2.7s 眨眼一次
                }
                break;
            case GlyphState.Working:
                var phase = _tick % 10;
                if (phase == 0)
                {
                    Canvas.SetLeft(_eyeL, _homeX1 - 0.9);
                    Canvas.SetLeft(_eyeR, _homeX2 - 0.9);
                }
                else if (phase == 4)
                {
                    Canvas.SetLeft(_eyeL, _homeX1);
                    Canvas.SetLeft(_eyeR, _homeX2);
                }
                else if (phase == 5)
                {
                    Canvas.SetLeft(_eyeL, _homeX1 + 0.9);
                    Canvas.SetLeft(_eyeR, _homeX2 + 0.9);
                }
                else if (phase == 9)
                {
                    Canvas.SetLeft(_eyeL, _homeX1);
                    Canvas.SetLeft(_eyeR, _homeX2);
                }
                if (_tick % 12 == 0)
                {
                    Blink();
                }
                break;
            default:
                break;   // 等待/完成：静态形态（完成态由 SetState 触发弹跳）
        }
    }

    private void Blink()
    {
        _eyeL.Height = _eyeSize * 0.15;
        _eyeR.Height = _eyeSize * 0.15;
        DispatcherTimer.RunOnce(() =>
        {
            if (_state is GlyphState.Thinking or GlyphState.Working)
            {
                _eyeL.Height = _eyeSize;
                _eyeR.Height = _eyeSize;
            }
        }, TimeSpan.FromMilliseconds(110));
    }

    private void Bounce()
    {
        _eyeL.Width = _eyeSize * 1.45;
        _eyeR.Width = _eyeSize * 1.45;
        _eyeL.Height = _eyeSize * 1.45;
        _eyeR.Height = _eyeSize * 1.45;
        DispatcherTimer.RunOnce(() =>
        {
            if (_state != GlyphState.Done)
            {
                return;
            }
            _eyeL.Width = _eyeSize;
            _eyeR.Width = _eyeSize;
            _eyeL.Height = _eyeSize;
            _eyeR.Height = _eyeSize;
        }, TimeSpan.FromMilliseconds(200));
    }
}
