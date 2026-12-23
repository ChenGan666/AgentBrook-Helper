using AgentBrook.Agent.Infrastructure;
using AgentBrook.Helper.Support;
using AgentBrook.Helper.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace AgentBrook.Helper.Windows;

/// <summary>
/// 模型下拉的「消耗速率」与悬浮信息卡（纯新增 partial，doc/22）。
/// 不改下拉的构建代码：下拉每次点击都由既有代码新建，这里在 ModelChip.Click 上追加一个订阅
/// （<see cref="InitModelInfo"/> 在既有订阅之后调用，所以排在既有处理器后面），给刚建好的 AgentBrook 组的行贴小条、挂悬停。
/// 悬浮信息卡是锚在被悬停行上的独立弹层：下拉关闭时行脱离视觉树，弹层随之自动关闭。
/// </summary>
public partial class MainWindow
{
    private sealed record ModelRowDecor(ProviderConfig Provider, string Model, bool IsCurrent, ModelCostBar Bar);

    private Popup? _modelInfoPopup;
    private readonly Dictionary<Button, ModelRowDecor> _modelInfoRows = new();
    private Button? _modelInfoHoverRow;      // 指针最近进入的行
    private Button? _modelInfoPendingRow;    // 正在等出卡延迟的行
    private Button? _modelInfoShownRow;      // 卡片当前对应的行
    private bool _modelInfoPointerOnCard;
    private DispatcherTimer? _modelInfoShowTimer;
    private DispatcherTimer? _modelInfoHideTimer;

    private void InitModelInfo()
    {
        if (this.FindControl<Button>("ModelChip") is not { } chip) return;
        chip.Click += OnModelChipClickForInfo;

        // 卡片弹层：挂在主窗口根面板上，锚点临时指向被悬停的行（行在模型下拉的弹层里）
        _modelInfoPopup = new Popup
        {
            Placement = PlacementMode.RightEdgeAlignedTop,
            HorizontalOffset = 16,             // 与下拉右缘留约 7px
            IsLightDismissEnabled = false,
            TakesFocusFromNativeControl = false,   // 下拉打开时焦点已被拿走一次，卡片不再让焦点跳
        };
        ((Panel)Content!).Children.Add(_modelInfoPopup);

        _controller.ModelsChanged += () => ModelPricingCatalog.Invalidate(ProviderSettings.DefaultProviderName);
        ModelPricingCatalog.Changed += () => Dispatcher.UIThread.Post(OnModelPricingChanged);
        I18n.LanguageChanged += HideModelInfoCard;   // 文案变了：先收卡，下次悬停按新语言重建
    }

    private void OnModelChipClickForInfo(object? sender, RoutedEventArgs e)
    {
        HideModelInfoCard();
        _modelInfoRows.Clear();

        // 既有处理器先执行、已建好并打开新弹层；顺序不对时这里看到的不是打开状态，什么都不做
        if (_modelPopup is not { IsOpen: true, Child: Border { Child: StackPanel panel } } popup) return;
        popup.Closed += (_, _) => HideModelInfoCard();   // 弹层每次点击都新建，不会重复订阅

        var providers = _controller.Providers;
        foreach (var row in ModelMenuMap.Map(panel.Children, providers, ProviderSettings.DefaultProviderName))
        {
            if (panel.Children[row.ChildIndex] is not Button { Content: string text } button) continue;
            DecorateModelRow(button, row.Provider, row.Model, text);
        }
        if (providers.FirstOrDefault(p => p.Name == ProviderSettings.DefaultProviderName) is { } agentBrook)
            _ = ModelPricingCatalog.EnsureFreshAsync(agentBrook);   // 过期则在后台重取；到了会重新贴小条
    }

    private void DecorateModelRow(Button row, ProviderConfig provider, string model, string text)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        // 文字原样保留（含 ✓ 前缀）；前景显式取按钮自己的画刷，不靠继承
        grid.Children.Add(new TextBlock { Text = text, Foreground = row.Foreground ?? UiTheme.B(ThemeToken.TextOption) });
        var bar = new ModelCostBar(ModelCostBar.BarMode.Mini)
        {
            Margin = new Thickness(10, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        Grid.SetColumn(bar, 1);
        grid.Children.Add(bar);
        // 既有 menuItem 样式把内容水平对齐设为 Left（内容只占文字宽度，小条会紧贴名称）：本行改成撑满，小条统一贴齐行右缘
        row.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        row.Content = grid;
        row.PointerEntered += OnModelRowPointerEntered;
        row.PointerExited += OnModelRowPointerExited;

        var decor = new ModelRowDecor(provider, model, ModelMenuMap.IsActive(text), bar);
        _modelInfoRows[row] = decor;
        UpdateModelRowBar(decor);
    }

    private static void UpdateModelRowBar(ModelRowDecor decor)
    {
        if (ModelPricingCatalog.TryFind(decor.Provider.Name, decor.Model, out var entry))
        {
            var price = ModelPricingCatalog.Resolve(entry!.Price, DateTime.UtcNow);
            decor.Bar.SetSpan(ModelCostScale.Locate(price.Input, price.Output));
            decor.Bar.IsVisible = true;
        }
        else
        {
            decor.Bar.IsVisible = false;   // 没有价格数据：不占位，这一行与改动前一致
        }
    }

    // ───────────────────────── 悬停：出卡 / 收卡 ─────────────────────────

    private void OnModelRowPointerEntered(object? sender, PointerEventArgs e)
    {
        if (sender is not Button row || !_modelInfoRows.ContainsKey(row)) return;
        _modelInfoHideTimer?.Stop();
        _modelInfoHoverRow = row;
        if (_modelInfoPopup is { IsOpen: true })
        {
            ShowModelInfoCard(row);   // 卡片已经开着：换行直接换内容
        }
        else
        {
            // 还没开：停留一会儿再出，快速划过不闪
            _modelInfoShowTimer ??= NewModelInfoTimer(TimeSpan.FromMilliseconds(220), () =>
            {
                if (_modelInfoHoverRow is { } hovered) ShowModelInfoCard(hovered);
            });
            _modelInfoPendingRow = row;
            _modelInfoShowTimer.Stop();
            _modelInfoShowTimer.Start();
        }
    }

    private void OnModelRowPointerExited(object? sender, PointerEventArgs e)
    {
        // 只有「正等着出卡的那一行」离开才取消出卡——指针从甲行直接到乙行时，进出事件的先后不保证
        if (ReferenceEquals(_modelInfoPendingRow, sender))
        {
            _modelInfoPendingRow = null;
            _modelInfoShowTimer?.Stop();
        }
        if (ReferenceEquals(_modelInfoHoverRow, sender)) _modelInfoHoverRow = null;
        // 指针已在另一行上（先进后出的顺序）时不排收卡：那一行会自己接管
        if (_modelInfoHoverRow is null && !_modelInfoPointerOnCard) ScheduleModelInfoHide();
    }

    private void ShowModelInfoCard(Button row)
    {
        _modelInfoShowTimer?.Stop();
        _modelInfoPendingRow = null;
        if (_modelInfoPopup is null || !_modelInfoRows.TryGetValue(row, out var decor)) return;
        if (_modelPopup is not { IsOpen: true }) return;   // 下拉已关

        var card = ModelInfoCard.Build(decor.Provider, decor.Model, decor.IsCurrent, DateTime.UtcNow);
        card.PointerEntered += (_, _) =>
        {
            _modelInfoPointerOnCard = true;
            _modelInfoHideTimer?.Stop();
        };
        card.PointerExited += (_, _) =>
        {
            if (!ReferenceEquals(_modelInfoPopup?.Child, card)) return;   // 已被换掉的旧卡片
            _modelInfoPointerOnCard = false;
            if (_modelInfoHoverRow is null) ScheduleModelInfoHide();
        };

        // 已打开的弹层不会跟着 Child 换内容：换内容前先关
        if (_modelInfoPopup.IsOpen) _modelInfoPopup.IsOpen = false;
        _modelInfoPopup.Child = card;
        _modelInfoPopup.PlacementTarget = row;
        _modelInfoShownRow = row;
        _modelInfoPopup.IsOpen = true;
    }

    private void ScheduleModelInfoHide()
    {
        _modelInfoHideTimer ??= NewModelInfoTimer(TimeSpan.FromMilliseconds(160), HideModelInfoCard);   // 宽限：指针从行挪到卡上不收
        _modelInfoHideTimer.Stop();
        _modelInfoHideTimer.Start();
    }

    private void HideModelInfoCard()
    {
        _modelInfoShowTimer?.Stop();
        _modelInfoHideTimer?.Stop();
        _modelInfoPendingRow = null;
        _modelInfoHoverRow = null;
        _modelInfoShownRow = null;
        _modelInfoPointerOnCard = false;
        if (_modelInfoPopup is { IsOpen: true }) _modelInfoPopup.IsOpen = false;
    }

    private static DispatcherTimer NewModelInfoTimer(TimeSpan interval, Action tick)
    {
        var timer = new DispatcherTimer { Interval = interval };
        timer.Tick += (_, _) => { timer.Stop(); tick(); };   // 一次性
        return timer;
    }

    /// <summary>价格数据到了 / 变了：下拉开着就现画小条，卡片开着就按新数据重建。</summary>
    private void OnModelPricingChanged()
    {
        if (_modelPopup is not { IsOpen: true }) return;   // 下拉没开：下次打开时现画
        foreach (var decor in _modelInfoRows.Values) UpdateModelRowBar(decor);
        if (_modelInfoShownRow is { } shown && _modelInfoRows.ContainsKey(shown)) ShowModelInfoCard(shown);
    }
}
