namespace MascotLab;

// Stable indices match PNG keys and previously saved outfits.
public static class Wardrobe
{
    public const int Count = 16;
    public const int PageSize = 4;
    private static readonly int[] Bodies = [0, 0, 1, 3, 1, 4, 2, 4, 0, 2, 4, 1, 3, 0, 2, 0];
    public static Outfit Preset(int index) => new(Bodies[index], index, index);
    public static bool Valid(Outfit? look) =>
        look is { Body: >= 0 and < 5, Hat: >= 0 and < Count, Coat: >= 0 and < Count };
}
