using AgentBrook.Agent.Infrastructure;
using Avalonia.Controls;

namespace AgentBrook.Helper.Support;

/// <summary>
/// 模型下拉里「行 → 供应商 / 模型」的对应关系（纯函数，doc/22）。
/// 下拉是手写的 StackPanel：供应商名 TextBlock → 若干 menuItem Button（内容为 "✓  显示名" 或 "      显示名"）
/// → Separator → 「管理模型」。这里不改下拉的构建代码，只沿孩子顺序把目标供应商组的行认出来；
/// 结构对不上就返回空列表，下拉回到没有小条的样子。
/// </summary>
internal static class ModelMenuMap
{
    /// <summary>下拉行的前缀：选中项打勾，未选中项用等宽空格占位（须与 MainWindow 构建下拉的写法一致）。</summary>
    internal const string ActivePrefix = "✓  ";
    internal const string InactivePrefix = "      ";

    /// <summary>一个模型行：在下拉面板里的孩子下标，及其对应的供应商与模型 ID。</summary>
    internal sealed record RowRef(int ChildIndex, ProviderConfig Provider, string Model);

    internal static List<RowRef> Map(IEnumerable<Control> children, IReadOnlyList<ProviderConfig> providers, string providerName)
    {
        var result = new List<RowRef>();
        ProviderConfig? provider = null;
        string[] chatModels = [];
        var cursor = 0;
        var index = -1;
        foreach (var child in children)
        {
            index++;
            switch (child)
            {
                case Separator:
                    return result;   // 分隔线之后是「管理模型」，不是模型行
                case TextBlock header:   // 供应商组头
                    provider = providers.FirstOrDefault(p => p.Name == header.Text);
                    cursor = 0;
                    chatModels = provider is { } p
                        ? p.Models.Where(m => p.IsChatModel(m) && m != p.ActiveAsrModel).ToArray()   // 与构建下拉的筛选条件相同
                        : [];
                    break;
                case Button { Content: string text } when provider is not null && provider.Name == providerName && chatModels.Length > 0:
                    var model = Match(provider, chatModels, ref cursor, text);
                    if (model is not null) result.Add(new RowRef(index, provider, model));
                    break;
            }
        }
        return result;
    }

    /// <summary>这一行是否为当前使用的模型（构建下拉时给选中项打了勾）。</summary>
    internal static bool IsActive(string rowText) => rowText.StartsWith(ActivePrefix, StringComparison.Ordinal);

    /// <summary>
    /// 从游标起找显示名与这一行文字相符的模型。行与模型各按自己的顺序出现，游标只前进：
    /// 显示名相同的两个模型按出现顺序一一对应，不会串行。
    /// </summary>
    private static string? Match(ProviderConfig provider, string[] chatModels, ref int cursor, string text)
    {
        for (var i = cursor; i < chatModels.Length; i++)
        {
            var label = provider.DisplayNameOf(chatModels[i]);
            if (text == ActivePrefix + label || text == InactivePrefix + label)
            {
                cursor = i + 1;
                return chatModels[i];
            }
        }
        return null;
    }
}
