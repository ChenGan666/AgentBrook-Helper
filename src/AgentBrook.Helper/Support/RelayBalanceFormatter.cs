using System.Globalization;
using System.Text.Json;

namespace AgentBrook.Helper.Support;

/// <summary>
/// 中转余额接口（DeepSeek /user/balance 结构）的展示文本。
/// 响应带点积分字段（AgentBrook 中转：credits，计费主单位，1 USD = 1,000,000 点积分）→ 按点积分显示；
/// 否则沿用原逻辑（CNY → ¥金额，其余 → 币种代码 + 金额）——DeepSeek 及旧版中转仍走此分支。
/// </summary>
internal static class RelayBalanceFormatter
{
    /// <summary>1 USD = 1,000,000 点积分</summary>
    private const decimal CreditsPerUsd = 1_000_000m;

    /// <summary>生成展示文本；返回 false 表示响应结构不认识（调用方按获取失败处理）</summary>
    public static bool TryFormat(JsonElement balanceInfo, out string text)
    {
        text = "";
        if (balanceInfo.ValueKind != JsonValueKind.Object) return false;

        if (TryReadInt64(balanceInfo, "credits", out var credits))
        {
            text = I18n.T("ui.models.balance.credits", FormatCredits(credits), FormatUsd(credits));
            return true;
        }

        if (!balanceInfo.TryGetProperty("total_balance", out var totalElement)) return false;
        var total = totalElement.GetString() ?? "0";
        var currency = balanceInfo.TryGetProperty("currency", out var cur) ? cur.GetString() ?? "" : "";
        var shown = currency.Equals("CNY", StringComparison.OrdinalIgnoreCase) ? "¥" + total
            : string.IsNullOrEmpty(currency) ? total : currency + " " + total;
        text = I18n.T("ui.models.balance", shown);
        return true;
    }

    /// <summary>点积分千分位：12345678 → "12,345,678"</summary>
    internal static string FormatCredits(long credits) => credits.ToString("N0", CultureInfo.InvariantCulture);

    /// <summary>美元等值（四舍五入到 2 位小数）：12345678 → "12.35"；-3200 → "0"</summary>
    internal static string FormatUsd(long credits)
    {
        // 先舍入再格式化：后结算扣成负数时，-3,200 点（-$0.0032）不会显示成「-0」
        var usd = decimal.Round(credits / CreditsPerUsd, 2, MidpointRounding.AwayFromZero);
        return usd.ToString("0.##", CultureInfo.InvariantCulture);
    }

    private static bool TryReadInt64(JsonElement obj, string name, out long value)
    {
        value = 0;
        if (!obj.TryGetProperty(name, out var element)) return false;
        if (element.ValueKind == JsonValueKind.Number) return element.TryGetInt64(out value);
        return element.ValueKind == JsonValueKind.String
            && long.TryParse(element.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }
}
