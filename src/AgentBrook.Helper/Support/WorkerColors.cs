using Avalonia.Media;

namespace AgentBrook.Helper.Support;

/// <summary>
/// 子代理专属配色：单一来源（气泡轨道芯片 + 主窗口执行面板行共用）。
/// 同调冷色渐变（蓝 → 天蓝 → 青 → 蓝绿 → 绿 → 黄绿），任意两色相近、不跳色；
/// 按名字哈希稳定取色（同一子代理跨会话/重启颜色不变）。
/// </summary>
public static class WorkerColors
{
    private static readonly string[] Palette =
    [
        "#3b82f6",   // 蓝
        "#0ea5e9",   // 天蓝
        "#06b6d4",   // 青
        "#14b8a6",   // 蓝绿
        "#22c55e",   // 绿
        "#84cc16",   // 黄绿
    ];

    public static Color For(string worker)
    {
        var h = 0;
        foreach (var c in worker)
        {
            h = (h * 31 + c) & 0x7fffffff;
        }
        return Color.Parse(Palette[h % Palette.Length]);
    }
}
