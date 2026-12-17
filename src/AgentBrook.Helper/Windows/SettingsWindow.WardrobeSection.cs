using AgentBrook.Helper.Support;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using MascotLab;

namespace AgentBrook.Helper.Windows;

public partial class SettingsWindow
{
    private int _collection;
    private int PresetIndex(int slot) => _collection * Wardrobe.PageSize + slot;
    private Outfit _draftLook = new();
    private bool _updatingLook;
    private string[] _colorNames = [];
    private string? _wardrobeMessage;

    internal void OpenWardrobe()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        NavWardrobe.IsChecked = true;
        SettingsContentScroll.Offset = default;
    }

    private void InitWardrobe()
    {
        NavWardrobe.IsCheckedChanged += (_, _) =>
        {
            if (NavWardrobe.IsChecked == true) ShowPage(PageWardrobe);
        };
        var saved = App.Controller.Bubble?.CurrentAppearance;
        _draftLook = saved?.Look ?? new Outfit();
        WardrobeStill.IsChecked = saved?.Still ?? false;
        WardrobeShare.IsChecked = saved?.Share ?? true;
        for (int i = 0; i < MascotPalette.BodyHex.Length; i++)
        {
            int index = i;
            var swatch = new Button
            {
                Width = 36, Height = 36, Padding = new Thickness(3), CornerRadius = new CornerRadius(18),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch,
                BorderThickness = new Thickness(2), Background = Brushes.Transparent,
                Content = new Border
                {
                    CornerRadius = new CornerRadius(16),
                    Background = new SolidColorBrush(MascotPalette.BodyColor(i)),
                    BorderBrush = UiTheme.B(ThemeToken.Line), BorderThickness = new Thickness(1)
                }
            };
            swatch.Click += (_, _) => SelectLook(_draftLook with { Body = index });
            WardrobeColors.Children.Add(swatch);
        }
        _collection = _draftLook.Hat / Wardrobe.PageSize;
        for (int i = 0; i < Wardrobe.Count / Wardrobe.PageSize; i++)
        {
            int page = i;
            var tab = new Button { Classes = { "ghostBtn" }, Padding = new Thickness(9, 4), FontSize = 12.5 };
            tab.Click += (_, _) => { _collection = page; ShowCollection(); };
            WardrobeCategories.Children.Add(tab);
        }
        for (int i = 0; i < Wardrobe.PageSize; i++)
        {
            int slot = i;
            var miniature = new MascotView { Width = 84, Height = 82, IsHitTestVisible = false };
            var button = new Button
            {
                Classes = { "presetBtn" }, Padding = new Thickness(2,0,2,9),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                Content = new StackPanel { Children = { miniature, new TextBlock { TextAlignment = TextAlignment.Center } } }
            };
            Grid.SetColumn(button, i);
            button.Click += (_, _) => SelectLook(Wardrobe.Preset(PresetIndex(slot)));
            WardrobeSets.Children.Add(button);
        }
        WardrobeHat.SelectionChanged += (_, _) => ReadLook();
        WardrobeCoat.SelectionChanged += (_, _) => ReadLook();
        WardrobeStill.IsCheckedChanged += (_, _) => ReadLook();
        WardrobeShare.IsCheckedChanged += (_, _) => ReadLook();
        WardrobeApply.Click += (_, _) => SaveLook(true);
        WardrobeClassic.Click += (_, _) => SaveLook(false);
        WardrobePreview.PointerPressed += (_, _) => WardrobePreview.Greet();
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty || e.Property == IsVisibleProperty) RefreshWardrobePreview();
        };
        SizeChanged += (_, e) =>
        {
            bool compact = e.NewSize.Height < 640;
            PageWardrobe.Spacing = compact ? 3 : 6;
            WardrobeDesc.Margin = new Thickness(0, 2, 0, compact ? 6 : 14);
            WardrobeSetsLabel.Margin = new Thickness(0, compact ? 5 : 14, 0, 4);
            WardrobeDivider.Margin = compact ? new Thickness(0, 6) : new Thickness(0, 14, 0, 10);
            foreach (Button preset in WardrobeSets.Children)
            {
                var panel = (StackPanel)preset.Content!;
                panel.Children[0].Height = compact ? 58 : 82;
            }
        };
        TranslateWardrobe();
    }

    private void TranslateWardrobe()
    {
        NavWardrobeText.Text = WardrobeTitle.Text = I18n.T("wardrobe.title");
        WardrobeDesc.Text = I18n.T("wardrobe.desc");
        WardrobeHatLabel.Text = I18n.T("wardrobe.hat");
        WardrobeCoatLabel.Text = I18n.T("wardrobe.coat");
        WardrobeStill.Content = I18n.T("wardrobe.still");
        WardrobeShare.Content = I18n.T("wardrobe.share");
        WardrobeSetsLabel.Text = I18n.T("wardrobe.setsLabel");
        WardrobeApply.Content = I18n.T("wardrobe.apply");
        WardrobeClassic.Content = I18n.T("wardrobe.classic");
        _colorNames = I18n.T("wardrobe.colors").Split('|');
        ShowCollection();
        for (int i = 0; i < WardrobeColors.Children.Count; i++)
        {
            var swatch = WardrobeColors.Children[i];
            ToolTip.SetTip(swatch, _colorNames[i]);
            AutomationProperties.SetName(swatch, _colorNames[i]);
        }
        _updatingLook = true;
        WardrobeHat.ItemsSource = I18n.T("wardrobe.hats").Split('|');
        WardrobeCoat.ItemsSource = I18n.T("wardrobe.coats").Split('|');
        SelectLook(_draftLook);
    }

    private void ShowCollection()
    {
        var categories = I18n.T("wardrobe.categories").Split('|');
        for (int i = 0; i < WardrobeCategories.Children.Count; i++)
        {
            var tab = (Button)WardrobeCategories.Children[i];
            tab.Content = categories[i];
            tab.Background = UiTheme.B(i == _collection ? ThemeToken.BgNavChecked : ThemeToken.BgControl);
            tab.BorderBrush = UiTheme.B(i == _collection ? ThemeToken.Accent : ThemeToken.LineControl);
        }
        var names = I18n.T("wardrobe.sets").Split('|');
        for (int i = 0; i < WardrobeSets.Children.Count; i++)
        {
            var button = (Button)WardrobeSets.Children[i];
            var panel = (StackPanel)button.Content!;
            ((MascotView)panel.Children[0]).Apply(Wardrobe.Preset(PresetIndex(i)), ActivityMode.Idle, true);
            ((TextBlock)panel.Children[1]).Text = names[PresetIndex(i)];
            AutomationProperties.SetName(button, names[PresetIndex(i)]);
        }
        RefreshWardrobePreview();
    }

    private void ReadLook()
    {
        if (_updatingLook || WardrobeHat.SelectedIndex < 0 || WardrobeCoat.SelectedIndex < 0) return;
        SelectLook(new Outfit(_draftLook.Body, WardrobeHat.SelectedIndex, WardrobeCoat.SelectedIndex));
    }

    private void SelectLook(Outfit look)
    {
        _draftLook = look;
        _updatingLook = true;
        WardrobeHat.SelectedIndex = look.Hat;
        WardrobeCoat.SelectedIndex = look.Coat;
        _updatingLook = false;
        _wardrobeMessage = null;
        RefreshWardrobePreview();
    }

    private void RefreshWardrobePreview()
    {
        if (_colorNames.Length == 0) return;
        var still = WardrobeStill.IsChecked == true;
        var visible = PageWardrobe.IsVisible && IsVisible && WindowState != WindowState.Minimized;
        WardrobePreview.Apply(_draftLook, ActivityMode.Idle, still || !visible);
        if (!visible) return;
        WardrobeBodyLabel.Text = I18n.T("wardrobe.body", _colorNames[_draftLook.Body]);
        WardrobeHint.Text = I18n.T(still ? "wardrobe.stillHint" : "wardrobe.hint");
        for (int i = 0; i < WardrobeColors.Children.Count; i++)
            ((Button)WardrobeColors.Children[i]).BorderBrush = i == _draftLook.Body ? UiTheme.B(ThemeToken.Accent) : Brushes.Transparent;
        for (int i = 0; i < WardrobeSets.Children.Count; i++)
        {
            var button = (Button)WardrobeSets.Children[i];
            button.BorderBrush = UiTheme.B(_draftLook == Wardrobe.Preset(PresetIndex(i)) ? ThemeToken.Accent : ThemeToken.LineControl);
            button.Background = UiTheme.B(_draftLook == Wardrobe.Preset(PresetIndex(i)) ? ThemeToken.BgNavChecked : ThemeToken.BgControl);
        }
        var saved = App.Controller.Bubble?.CurrentAppearance;
        string status = saved == null ? "absent" :
            saved.Look != _draftLook || saved.Still != still || saved.Share != (WardrobeShare.IsChecked == true) ? "draft" : saved.Enabled ? "active" : "original";
        WardrobeStatus.Text = I18n.T("wardrobe." + (_wardrobeMessage ?? status));
    }

    private void SaveLook(bool enabled)
    {
        var bubble = App.Controller.Bubble;
        _wardrobeMessage = bubble == null ? "absent" :
            bubble.TryApplyMascot(new(enabled, _draftLook, WardrobeStill.IsChecked == true, WardrobeShare.IsChecked == true)) ? null : "busy";
        RefreshWardrobePreview();
    }
}
