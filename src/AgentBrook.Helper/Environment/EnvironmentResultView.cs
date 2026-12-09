using AgentBrook.Helper.Support;
using AgentBrook.Helper.Windows;
using AgentBrook.Helper.Core;
using AgentBrook.Helper.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace AgentBrook.Helper.EnvironmentCheck;

internal static class EnvironmentResultView
{
    internal static string Summary(IEnumerable<EnvironmentCheckResult> results, bool repaired = false)
    {
        var errors = results.Count(r => r.Status == CheckStatus.Error);
        var warnings = results.Count(r => r.Status == CheckStatus.Warning);
        return errors == 0 && warnings == 0
            ? I18n.T(repaired ? "ui.all.passed.after.repair" : "ui.all.passed")
            : I18n.T(repaired ? "ui.after.repair.value.error.s.value.warning.s" : "ui.check.complete.value.error.s.value.warning.s", errors, warnings);
    }

    internal static void Render(StackPanel list, IEnumerable<EnvironmentCheckResult> results,
        Func<EnvironmentCheckResult, Task> repair, Func<EnvironmentCheckResult, Task>? repairOther = null, bool busy = false)
    {
        list.Children.Clear();
        foreach (var result in results)
        {
            var brush = result.Status switch
            {
                CheckStatus.Ok => UiTheme.B(ThemeToken.DotOk),
                CheckStatus.Warning => UiTheme.B(ThemeToken.DotWarning),
                CheckStatus.Error => UiTheme.B(ThemeToken.Red),
                _ => UiTheme.B(ThemeToken.TextSecondary),
            };
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
            grid.Children.Add(new Border
            {
                Width = 10, Height = 10, CornerRadius = new CornerRadius(5),
                Background = brush, Margin = new Thickness(0, 0, 10, 0),
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            });
            var content = new StackPanel { Spacing = 2 };
            Grid.SetColumn(content, 1);
            content.Children.Add(new TextBlock
            {
                Text = result.Title, FontSize = 13.5, FontWeight = FontWeight.SemiBold,
                Foreground = UiTheme.B(ThemeToken.TextTitle), TextWrapping = TextWrapping.Wrap,
            });
            content.Children.Add(new TextBlock
            {
                Text = result.Message, FontSize = 12, Foreground = UiTheme.B(ThemeToken.TextMessage),
                TextWrapping = TextWrapping.Wrap,
            });
            if (!string.IsNullOrWhiteSpace(result.Solution))
                content.Children.Add(new TextBlock
                {
                    Text = I18n.T("ui.solution.value", result.Solution), FontSize = 11.5,
                    Foreground = UiTheme.B(ThemeToken.AmberText), TextWrapping = TextWrapping.Wrap,
                });
            grid.Children.Add(content);
            if (result.CanRepair || repairOther is not null && result.Status == CheckStatus.Error &&
                (result.Id.StartsWith("Mcp-", StringComparison.OrdinalIgnoreCase) || result.Id == "CommandExecution"))
            {
                var button = new Button
                {
                    Classes = { "ghostBtn" }, Content = I18n.T("ui.repair"), IsEnabled = !busy,
                    Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                };
                button.Click += async (_, _) => await (result.CanRepair ? repair(result) : repairOther!(result));
                Grid.SetColumn(button, 2);
                grid.Children.Add(button);
            }
            list.Children.Add(grid);
            list.Children.Add(new Border { Height = 1, Background = UiTheme.B(ThemeToken.Line), Margin = new Thickness(0, 6, 0, 0) });
        }
    }
}
