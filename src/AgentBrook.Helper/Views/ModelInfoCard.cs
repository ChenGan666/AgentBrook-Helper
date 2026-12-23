using System.Globalization;
using AgentBrook.Agent.Infrastructure;
using AgentBrook.Helper.Support;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgentBrook.Helper.Views;

/// <summary>
/// 模型悬浮信息卡（doc/22 §6.2）：模型规格 + 消耗速率条 + 输入 / 缓存命中 / 输出单价（每百万 Token 的点积分数）。
/// 只读，没有操作。价格按显示时刻的生效价算（含优惠时段）。
/// </summary>
internal static class ModelInfoCard
{
    internal const double CardWidth = 320;

    private static IBrush B(ThemeToken token) => UiTheme.B(token);

    public static Border Build(ProviderConfig provider, string model, bool isCurrent, DateTime utcNow)
    {
        ModelPricingEntry? entry = null;
        if (ModelPricingCatalog.TryFind(provider.Name, model, out var found)) entry = found;
        EffectivePrice? price = entry is null ? null : ModelPricingCatalog.Resolve(entry.Price, utcNow);

        var stack = new StackPanel { Spacing = 8 };
        stack.Children.Add(BuildTitle(provider.DisplayNameOf(model), isCurrent, price is { IsFree: true }));
        var idLine = string.IsNullOrEmpty(entry?.OwnedBy) ? model : $"{model} · {entry.OwnedBy}";
        stack.Children.Add(Text(idLine, 11.5, ThemeToken.TextSecondary));
        if (BuildSpecs(provider, model, entry) is { } specs) stack.Children.Add(specs);
        stack.Children.Add(new Border { Height = 1, Background = B(ThemeToken.Line) });
        stack.Children.Add(BuildCost(provider.Name, entry, price, utcNow));

        var card = new Border
        {
            Width = CardWidth,
            Background = B(ThemeToken.BgControl),
            BorderBrush = B(ThemeToken.LineHoverCard),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(14),
            Child = stack,
        };
        // 阴影是随主题替换的值类型资源：每次建卡取当前值
        if (Application.Current is { } app && app.TryFindResource(UiTheme.ShadowPopupKey, out var shadow) && shadow is BoxShadows shadows)
            card.BoxShadow = shadows;
        return card;
    }

    // ───────────── 标题 / 接口 / 规格 ─────────────

    private static Grid BuildTitle(string name, bool isCurrent, bool isFree)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
        grid.Children.Add(new TextBlock
        {
            Text = name,
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            Foreground = B(ThemeToken.TextTitle),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        });
        var column = 1;
        foreach (var (text, foreground) in Tags(isCurrent, isFree))
        {
            var pill = Pill(text, foreground, leadingMargin: column == 1 ? 8 : 4);
            Grid.SetColumn(pill, column++);
            grid.Children.Add(pill);
        }
        return grid;
    }

    /// <summary>标题右侧的标签：免费 / 当前使用。</summary>
    private static IEnumerable<(string Text, ThemeToken Foreground)> Tags(bool isCurrent, bool isFree)
    {
        if (isFree) yield return (I18n.T("ui.model.info.free"), ThemeToken.GreenTextSoft);
        if (isCurrent) yield return (I18n.T("ui.model.info.current"), ThemeToken.AccentText);
    }

    private static Border Pill(string text, ThemeToken foreground, double leadingMargin) => new()
    {
        CornerRadius = new CornerRadius(6),
        Padding = new Thickness(7, 2),
        Background = B(ThemeToken.BgChip),
        Margin = new Thickness(leadingMargin, 0, 0, 0),   // 第一枚离标题 8，两枚之间 4
        VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock { Text = text, FontSize = 11, Foreground = B(foreground) },
    };

    private static TextBlock? BuildSpecs(ProviderConfig provider, string model, ModelPricingEntry? entry)
    {
        var parts = new List<string>(3);
        var context = entry?.ContextWindow
            ?? (provider.ContextWindows.TryGetValue(model, out var stored) && stored > 0 ? stored : (long?)null);
        if (context is { } tokens) parts.Add(I18n.T("ui.model.info.context", ModelPricingCatalog.CompactTokens(tokens)));
        if (entry?.MaxOutputTokens is { } maxOutput) parts.Add(I18n.T("ui.model.info.max.output", ModelPricingCatalog.CompactTokens(maxOutput)));
        if (provider.ModelInputTypes.TryGetValue(model, out var inputTypes) && !string.IsNullOrWhiteSpace(inputTypes))
            parts.Add(I18n.T("ui.model.info.input.types", string.Join(" · ", inputTypes
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(LocalizeInputType))));
        return parts.Count == 0 ? null : Text(string.Join(" · ", parts), 11.5, ThemeToken.TextTertiary, wrap: true);
    }

    private static string LocalizeInputType(string type) => type.ToLowerInvariant() switch
    {
        "text" => I18n.T("ui.model.info.input.text"),
        "image" => I18n.T("ui.model.info.input.image"),
        "video" => I18n.T("ui.model.info.input.video"),
        "pdf" => I18n.T("ui.model.info.input.pdf"),
        "audio" => I18n.T("ui.model.info.input.audio"),
        _ => type,   // 不认识的类型原样显示
    };

    // ───────────── 消耗速率 / 价格 ─────────────

    private static Control BuildCost(string providerName, ModelPricingEntry? entry, EffectivePrice? price, DateTime utcNow)
    {
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(Text(I18n.T("ui.model.info.cost"), 12.5, ThemeToken.TextMain));

        if (price is null || entry is null)
        {
            var state = ModelPricingCatalog.StateOf(providerName);
            panel.Children.Add(Text(I18n.T(state == ModelPricingCatalog.State.Loading
                ? "ui.model.info.loading" : "ui.model.info.unavailable"), 11.5, ThemeToken.TextFaint));
            return panel;
        }

        var scale = ModelCostScale.Locate(price.Value.Input, price.Value.Output);
        var bar = new ModelCostBar(ModelCostBar.BarMode.Full) { Margin = new Thickness(0, 2, 0, 0) };
        bar.SetSpan(scale);
        panel.Children.Add(bar);

        var captions = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        captions.Children.Add(Text(I18n.T("ui.model.info.cost.low"), 10.5, ThemeToken.TextFaint));
        var high = Text(I18n.T("ui.model.info.cost.high"), 10.5, ThemeToken.TextFaint);
        Grid.SetColumn(high, 1);
        captions.Children.Add(high);
        panel.Children.Add(captions);

        if (scale.IsFree)
        {
            panel.Children.Add(Text(I18n.T("ui.model.info.free"), 12, ThemeToken.GreenTextSoft, FontWeight.SemiBold));
            return panel;
        }

        var caption = Text(I18n.T("ui.model.info.price.caption"), 11, ThemeToken.TextSecondary);
        caption.Margin = new Thickness(0, 2, 0, 0);
        panel.Children.Add(caption);
        panel.Children.Add(BuildPriceCells(price.Value));

        if (entry.Price.DefaultPriced)
            panel.Children.Add(Text(I18n.T("ui.model.info.price.default"), 11, ThemeToken.TextFaint, wrap: true));

        if (entry.Price.OffPeak is { } off)
        {
            if (price.Value.InOffPeak)
            {
                // 正在优惠：三格已是优惠价，这里给平时价
                panel.Children.Add(Text(I18n.T("ui.model.info.off.peak.now"), 11, ThemeToken.AmberText, wrap: true));
                panel.Children.Add(Text(I18n.T("ui.model.info.off.peak.regular",
                    ModelPricingCatalog.FormatPerMillion(entry.Price.Input), ModelPricingCatalog.FormatPerMillion(entry.Price.Output)),
                    11, ThemeToken.AmberText, wrap: true));
            }
            else
            {
                var offPrice = ModelPricingCatalog.Resolve(entry.Price,
                    ModelPricingCatalog.SampleUtcInWindow(off.Start, off.End, utcNow));
                panel.Children.Add(Text(I18n.T("ui.model.info.off.peak", ModelPricingCatalog.FormatWindow(off.Start, off.End),
                    ModelPricingCatalog.FormatPerMillion(offPrice.Input), ModelPricingCatalog.FormatPerMillion(offPrice.Output)),
                    11, ThemeToken.AmberText, wrap: true));
            }
        }
        return panel;
    }

    private static Grid BuildPriceCells(EffectivePrice price)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*"), ColumnSpacing = 6 };
        AddCell(grid, 0, I18n.T("ui.model.info.price.input"), price.Input);
        AddCell(grid, 1, I18n.T("ui.model.info.price.cache"), price.CacheInput);
        AddCell(grid, 2, I18n.T("ui.model.info.price.output"), price.Output);
        return grid;
    }

    private static void AddCell(Grid grid, int column, string label, decimal pricePerToken)
    {
        var cell = new Border
        {
            Background = B(ThemeToken.BgChip),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 7),
            Child = new StackPanel
            {
                Spacing = 2,
                Children =
                {
                    Text(label, 11, ThemeToken.TextSecondary),
                    Text(ModelPricingCatalog.FormatPerMillion(pricePerToken), 13.5, ThemeToken.TextMain, FontWeight.SemiBold),
                },
            },
        };
        Grid.SetColumn(cell, column);
        grid.Children.Add(cell);
    }

    private static TextBlock Text(string text, double fontSize, ThemeToken foreground,
        FontWeight? weight = null, bool wrap = false) => new()
    {
        Text = text,
        FontSize = fontSize,
        FontWeight = weight ?? FontWeight.Normal,
        Foreground = B(foreground),
        TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
        TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis,
    };
}
