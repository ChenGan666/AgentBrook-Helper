using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using MascotLab;

namespace AgentBrook.Helper.Views;

// One shared binding source per node, including previously loaded messages.
public sealed class A2AAvatar : INotifyPropertyChanged, IDisposable
{
    public Outfit Look { get; private set; } = Wardrobe.Preset(0);
    public event PropertyChangedEventHandler? PropertyChanged;

    private MascotPortrait? _source;
    public Bitmap? Portrait { get; private set; }

    internal void Update(Outfit next, MascotPortrait? source = null)
    {
        if (_source != source)
        {
            _source = source;
            var previous = Portrait;
            Portrait = source?.Decode();
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Portrait)));
            previous?.Dispose();
        }
        SetLook(next);
    }

    public void Dispose() => Update(Wardrobe.Preset(0));

    internal void SetLook(Outfit next)
    {
        if (Look == next) return;
        Look = next;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Look)));
    }
}

// Fixed-size portrait. Share the desktop bitmap cache without creating clocks or
// animation timers per message. Leave space for tall hats and wide scarves.
public sealed class A2AAvatarView : Control
{
    public static readonly StyledProperty<Outfit?> LookProperty =
        AvaloniaProperty.Register<A2AAvatarView, Outfit?>(nameof(Look));

    public Outfit? Look
    {
        get => GetValue(LookProperty);
        set => SetValue(LookProperty, value);
    }

    public static readonly StyledProperty<Bitmap?> PortraitProperty =
        AvaloniaProperty.Register<A2AAvatarView, Bitmap?>(nameof(Portrait));

    public Bitmap? Portrait
    {
        get => GetValue(PortraitProperty);
        set => SetValue(PortraitProperty, value);
    }

    static A2AAvatarView() => AffectsRender<A2AAvatarView>(LookProperty, PortraitProperty);

    public A2AAvatarView() => RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.HighQuality);

    public override void Render(DrawingContext context)
    {
        if (Portrait is { } image)
        {
            context.DrawImage(image, new Rect(Bounds.Size));
            return;
        }
        var look = Look is { } value && Wardrobe.Valid(value) ? value : Wardrobe.Preset(0);
        DrawOutfit(context, look, Bounds.Size);
    }

    internal static void DrawOutfit(DrawingContext context, Outfit look, Size bounds)
    {
        var size = Math.Min(bounds.Width, bounds.Height);
        if (size <= 0) return;
        var scale = size / (look.Hat == 0 ? 250 : 280);
        var area = new Rect(bounds.Width / 2 - 150 * scale,
            bounds.Height / 2 - (look.Hat == 0 ? 167 : 140) * scale, 300 * scale, 300 * scale);
        void Layer(string key) => context.DrawImage(MascotView.Get(key), area);
        Layer($"b{look.Body}");
        if (look.Coat != 0) Layer($"c{look.Coat}");
        Layer("eyes");
        if (look.Hat != 0) Layer($"h{look.Hat}");
    }
}
