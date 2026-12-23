namespace AgentBrook.Helper.Support;

/// <summary>
/// 消耗速率刻度（纯函数）：把模型单价映射到 0~1 的位置，供下拉行内小条与悬浮信息卡的大条共用。
/// 刻度固定为 0.1~100 点积分/Token（数值 = 美元/百万 Token）的对数刻度，共 3 个数量级：
/// 同一个模型每次都在同一位置，增减模型不会让别的模型的条跳动；超出范围的两端钳制。
/// </summary>
internal static class ModelCostScale
{
    internal const decimal Min = 0.1m;
    internal const decimal Max = 100m;

    /// <summary>
    /// 渐变段的最短长度（占条宽度的比例）：输入、输出价相同或很接近时也看得见。
    /// 行内小条上白点直径约占 0.15，取 0.26 是为了保证白点两侧各露出约 2.7px 颜色（否则最便宜的模型只剩一个白点、看不出档位）。
    /// </summary>
    internal const double MinSpan = 0.26;

    private static readonly double LogMin = Math.Log10((double)Min);
    private static readonly double LogRange = Math.Log10((double)Max) - LogMin;

    /// <summary>小条上的三要素（都是 0~1 的比例）。IsFree = 输入、输出都不计费：只有左端一小段，Marker 为 -1（不画白点）。</summary>
    internal readonly record struct Span(double Start, double End, double Marker, bool IsFree);

    /// <summary>单价在刻度上的位置；≤0 记 0。</summary>
    internal static double Position(decimal pricePerToken)
    {
        if (pricePerToken <= 0) return 0;
        var price = (double)pricePerToken;
        if (price <= (double)Min) return 0;
        if (price >= (double)Max) return 1;
        return (Math.Log10(price) - LogMin) / LogRange;
    }

    /// <summary>按输入、输出单价定位：渐变段 = 两端价之间（输出更便宜时互换），白点在段的中点（即几何均值所在位置）。</summary>
    internal static Span Locate(decimal inputPerToken, decimal outputPerToken)
    {
        if (inputPerToken <= 0 && outputPerToken <= 0) return new Span(0, MinSpan, -1, IsFree: true);

        var start = Position(inputPerToken);
        var end = Position(outputPerToken);
        if (end < start) (start, end) = (end, start);
        if (end - start < MinSpan)
        {
            // 以中点为中心撑到最短长度，再钳回刻度内
            var mid = (start + end) / 2;
            start = mid - MinSpan / 2;
            end = mid + MinSpan / 2;
            if (start < 0) (start, end) = (0, MinSpan);
            if (end > 1) (start, end) = (1 - MinSpan, 1);
        }
        return new Span(start, end, (start + end) / 2, IsFree: false);
    }
}
