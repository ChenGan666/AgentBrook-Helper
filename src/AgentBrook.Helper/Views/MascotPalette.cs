using Avalonia.Media;

namespace MascotLab;

/// <summary>
/// 试衣间水滴的固定配色：身体色板与绘制用色，跟随装扮素材、不随界面深浅主题变化
/// （与 WorkerColors 同属数据表；集中在此以通过 NoHardcodedColourTests 守卫）。
/// </summary>
internal static class MascotPalette
{
    public static readonly string[] BodyHex = ["#F3F2FC", "#86D8FF", "#94EACC", "#FFB4D5", "#FFDF84"];
    public static readonly IBrush Accent = new SolidColorBrush(Color.Parse("#7164EA"));
    public static readonly IBrush Shade = new SolidColorBrush(Color.Parse("#21403976"));
    public static readonly IBrush EyeHighlight = Brushes.White;

    public static Color BodyColor(int index) => Color.Parse(BodyHex[index]);
}
