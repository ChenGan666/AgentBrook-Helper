using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using System.Diagnostics;

namespace MascotLab;

public enum ActivityMode { Idle, Think, Tool, Team, Listen, Ask, Happy, Sleep, Organize }
public enum Edge { Free, Left, Right, Top, Bottom }
public record Outfit(int Body = 0, int Hat = 1, int Coat = 1);

internal static class OrganizeMotion
{
    internal static Point CardPosition(Edge side, double fraction, int card)
    {
        double inward = 112 - 60 * fraction, shift = (card - 1) * 25 * (1 - fraction);
        return side switch
        {
            Edge.Left => new Point(150 + inward, 215 + shift),
            Edge.Right => new Point(150 - inward, 215 + shift),
            Edge.Top => new Point(150 + shift, 165 + inward),
            Edge.Bottom => new Point(150 + shift, 165 - inward),
            _ => new Point(150 + inward, 222 + shift)
        };
    }
}

// BubbleWindow handles clipping and translation. Coordinates below use the shared 300-unit PNG artboard.
public sealed class MascotView : Control
{
    static readonly Dictionary<string, Bitmap> Images = new();
    internal static Bitmap Get(string key)
    {
        if (Images.TryGetValue(key, out var cached)) return cached;
        using var stream = AssetLoader.Open(new Uri($"avares://{typeof(MascotView).Assembly.GetName().Name}/Assets/Mascot/{key}.png"));
        return Images[key] = Bitmap.DecodeToWidth(stream, 320, BitmapInterpolationMode.HighQuality);
    }
    static readonly IBrush Accent = MascotPalette.Accent;
    static readonly IBrush Shade = MascotPalette.Shade;
    static readonly Pen Ring = new(Accent, 4);
    readonly DispatcherTimer timer = new();
    readonly Stopwatch clock = Stopwatch.StartNew();
    Outfit outfit = new();
    ActivityMode mode;
    Edge edge;
    internal bool NearBottom { get; set; }
    bool paused, active, hover;
    double progress, start, from, jump = -2;
    double Now => clock.Elapsed.TotalSeconds;
    public MascotView()
    {
        timer.Tick += (_, _) => Frame();
        PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty) Frame(); };
        AttachedToVisualTree += (_, _) => { active = true; Frame(); };
        DetachedFromVisualTree += (_, _) => { active = false; timer.Stop(); };
    }

    public void Apply(Outfit value, ActivityMode motion, bool still = false)
    {
        outfit = value; mode = motion; paused = still;
        if (still) jump = -2;
        Frame();
    }

    public void Dock(Edge side, bool expanded)
    {
        if (edge != side) progress = 0;
        edge = side;
        hover = expanded && side != Edge.Free;
        from = progress; start = Now;
        Frame();
    }

    public void Greet() { if (!paused) { jump = Now; Frame(); } }

    void Frame()
    {
        double s = Math.Clamp((Now - start) / .26, 0, 1);
        progress = paused ? (hover ? 1 : 0) : from + ((hover ? 1 : 0) - from) * (1 - Math.Pow(1 - s, 3));
        InvalidateVisual();
        bool moving = mode == ActivityMode.Organize || progress != (hover ? 1 : 0) || (edge == Edge.Free &&
            (mode != ActivityMode.Sleep || Now - jump < .65));
        if (!active || !IsEffectivelyVisible || paused || !moving) { timer.Stop(); return; }
        var rate = mode == ActivityMode.Organize || mode == ActivityMode.Idle && edge == Edge.Free && Now - jump > .65 ? 15 : 30;
        var interval = TimeSpan.FromMilliseconds(1000d / rate);
        if (timer.Interval != interval) timer.Interval = interval;
        if (!timer.IsEnabled) timer.Start();
    }

    static Matrix Around(double x, double y, Matrix m) =>
        Matrix.CreateTranslation(-x, -y) * m * Matrix.CreateTranslation(x, y);

    internal bool Running => timer.IsEnabled;
    public override void Render(DrawingContext dc)
    {
        var w = Bounds.Width; var h = Bounds.Height;
        if (w <= 0 || h <= 0) return;
        double unit = Math.Min(w, h) / 340, t = paused ? 0 : Now;
        double x = w / 2, y = h / 2, angle = 0, lift = 0, gaze = 0, wide = 1, tall = 1;
        var eye = "eyes";
        double beat = Math.Sin(t * Math.Tau / 3.4);
        bool dock = edge != Edge.Free;
        if (dock)
        {
            // Host translates the bubble from its centre to the edge. Keep both eyes in view.
            double inset = w / 2 + (1 - progress) * 26 * unit;
            angle = edge switch
            {
                Edge.Left => 52 - 26 * progress,
                Edge.Right => -52 + 26 * progress,
                Edge.Top => 180 - 10 * progress,
                _ => 9 * progress
            };
            if (edge == Edge.Left) x = inset;
            if (edge == Edge.Right) x = w - inset;
            if (edge == Edge.Top) y = inset;
            if (edge == Edge.Bottom) y = h - inset;
            gaze = -18 + 13 * progress;
        }
        else
        {
            tall += beat * .023;
            switch (mode)
            {
                case ActivityMode.Organize: gaze = 8; lift = 4 * Math.Sin(t * Math.Tau / 2.8); break;
                case ActivityMode.Think: angle = -9 + beat * 5; gaze = -10; break;
                case ActivityMode.Tool: tall += .045 * Math.Sin(7 * t); angle = 4 * Math.Sin(3 * t); break;
                case ActivityMode.Team: lift = -6 * (1 + beat); break;
                case ActivityMode.Listen: angle = 8 + beat * 2; break;
                case ActivityMode.Ask: wide = 1.18; gaze = -6; break;
                case ActivityMode.Happy: eye = "happy"; lift = -23 * Math.Pow(Math.Max(0, Math.Sin(5 * t)), 2); break;
                case ActivityMode.Sleep: tall = .84; eye = "sleep"; break;
            }
            if (!paused && Now - jump < .65)
            {
                double wave = Math.Sin(Math.PI * (Now - jump) / .65);
                lift = -26 * wave; angle += 8 * wave; eye = "happy";
            }
        }
        using var clip = dc.PushClip(new Rect(Bounds.Size));
        using var canvas = dc.PushTransform(Matrix.CreateTranslation(-150, -165) * Matrix.CreateScale(unit, unit) * Matrix.CreateTranslation(x, y));
        if (!dock) dc.DrawEllipse(Shade, null, new Point(150, 265), 82 + lift, 7);
        using (dc.PushTransform(Around(150, 265, Matrix.CreateScale(1, tall)) *
            Around(150, 165, Matrix.CreateRotation(angle * Math.PI / 180)) * Matrix.CreateTranslation(0, lift)))
        {
            void Layer(string name) => dc.DrawImage(Get(name), new Rect(0, 0, 300, 300));
            Layer($"b{outfit.Body}");
            if (outfit.Coat > 0) Layer($"c{outfit.Coat}");
            double blink = !dock && eye == "eyes" && t % 4.3 > 4.12 ? .08 + Math.Abs(t % 4.3 - 4.21) * 10 : 1;
            using (dc.PushTransform(Around(150, 160, Matrix.CreateScale(wide, mode == ActivityMode.Tool && !dock ? .53 : blink * wide)) * Matrix.CreateTranslation(0, gaze)))
                Layer(eye);
            if (outfit.Hat > 0)
            {
                using var sway = dc.PushTransform(Around(150, 98, Matrix.CreateRotation(dock || mode == ActivityMode.Sleep ? 0 : .04 * beat)));
                Layer($"h{outfit.Hat}");
            }
        }
        if (dock && mode != ActivityMode.Organize) return;
        if (mode == ActivityMode.Team)
        {
            for (int i = 0; i < 3; i++)
            {
                double a = t * 1.5 + i * Math.Tau / 3;
                double radius = 134 * (.65 + .35 * Math.Cos(t * 1.5));
                var tile = new Rect(150 + radius * Math.Cos(a) - 30, 140 + radius * .78 * Math.Sin(a), 60, 60);
                dc.DrawImage(Get($"b{1 + i}"), tile);
                dc.DrawImage(Get("eyes"), tile);
            }
        }
        if (mode == ActivityMode.Organize)
        {
            var side = edge == Edge.Free && NearBottom ? Edge.Bottom : edge;
            var phase = t % 2.8 / 2.8;
            for (var i = 0; i < 3; i++)
            {
                var f = paused ? .35 : Math.Clamp((phase - i * .12) / .52, 0, 1);
                var p = OrganizeMotion.CardPosition(side, f, i);
                using var fade = dc.PushOpacity(paused ? .9 : Math.Sin(Math.PI * f));
                dc.DrawRectangle(MascotPalette.EyeHighlight, Ring, new Rect(p.X - 23, p.Y - 16, 46, 32), 6, 6);
                dc.DrawLine(Ring, new Point(p.X - 13, p.Y - 4), new Point(p.X + 13, p.Y - 4));
                dc.DrawLine(Ring, new Point(p.X - 13, p.Y + 5), new Point(p.X + 4, p.Y + 5));
            }
            if (!paused && phase > .65)
                dc.DrawEllipse(Accent, null, OrganizeMotion.CardPosition(side, 1, 1), 12 * Math.Sin(Math.PI * (phase - .65) / .35), 13);
        }
        if (mode == ActivityMode.Think)
            for (int i = 0; i < 3; i++)
                dc.DrawEllipse(Accent, null, new Point(247 + i * 18, 60 - 6 * Math.Sin(5 * t - i)), 6, 6);
        if (mode == ActivityMode.Tool)
        {
            using var fade = dc.PushOpacity(1 - t % 1);
            dc.DrawEllipse(null, Ring, new Point(150, 264), 92 + t % 1 * 57, 9 + 18 * (t % 1));
        }
        if (mode == ActivityMode.Listen)
            for (int i = 0; i < 5; i++)
                dc.DrawEllipse(Accent, null, new Point(251 + i * 11, 170), 3, 7 + 14 * Math.Abs(Math.Sin(t * 6 + i)));
        if (mode == ActivityMode.Ask)
        {
            dc.DrawEllipse(Accent, null, new Point(254, 74), 21, 21);
            dc.DrawEllipse(MascotPalette.EyeHighlight, null, new Point(254, 69), 3, 9);
            dc.DrawEllipse(MascotPalette.EyeHighlight, null, new Point(254, 85), 3, 3);
        }
    }
}
