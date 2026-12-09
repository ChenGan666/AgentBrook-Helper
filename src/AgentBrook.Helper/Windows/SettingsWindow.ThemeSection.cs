using AgentBrook.Helper.Support;
using Avalonia.Controls;

namespace AgentBrook.Helper.Windows;

/// <summary>
/// 设置 → 外观 → 界面主题（跟随系统 / 深色 / 浅色）：选择即保存并热切换，无需重启。
/// 独立 partial：构造函数里一行 <see cref="InitThemeSection"/> 接线，文案刷新订阅语言切换事件。
/// </summary>
public partial class SettingsWindow
{
    private void InitThemeSection()
    {
        UiThemeBox.SelectedIndex = ThemeIndex(AssistantIdentity.Theme);
        UiThemeBox.SelectionChanged += (_, _) =>
        {
            var theme = (UiThemeBox.SelectedItem as ComboBoxItem)?.Tag?.ToString();
            if (!string.IsNullOrEmpty(theme) && theme != AssistantIdentity.Theme)
            {
                AssistantIdentity.SaveTheme(theme);
            }
        };
        ApplyThemeTexts();
        I18n.LanguageChanged += ApplyThemeTexts;
        Closed += (_, _) => I18n.LanguageChanged -= ApplyThemeTexts;
    }

    private static int ThemeIndex(string theme) => theme switch
    {
        ThemeSetting.System => 0,
        ThemeSetting.Light => 2,
        _ => 1,
    };

    private void ApplyThemeTexts()
    {
        SetT("LabelUiTheme", "ui.theme");
        SetT("UiThemeHint", "ui.theme.hint");
        SetT("ThemeSystemText", "ui.theme.system");
        SetT("ThemeDarkText", "ui.theme.dark");
        SetT("ThemeLightText", "ui.theme.light");
    }
}
