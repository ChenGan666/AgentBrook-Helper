using AgentBrook.Agent.Infrastructure;
using AgentBrook.Helper.Core;
using AgentBrook.Helper.Support;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace AgentBrook.Helper.Windows;

/// <summary>
/// 设置窗口「工作区占用」板块（doc/Capability/01 §8.2）：四栏体积 + 其他大目录、旧版本快照回收、中间产物清理。
/// <para>接线全部在 <see cref="InitWorkspaceUsageSection"/> 里以追加订阅完成（不改既有的 ShowPage）：
/// 导航到本页时把既有页面收起、显示本页；切到别的导航项时收起本页。</para>
/// <para>统计在后台线程做，结果缓存 60 秒。两个清理动作都是不可撤销的删除：一律"点两次确认"——
/// 第一次点击只把按钮换成确认文案，10 秒内再点一次才执行。中间产物只删任务目录里 deliverables/ 之外的内容。</para>
/// </summary>
public partial class SettingsWindow
{
    private static readonly TimeSpan UsageCacheAge = TimeSpan.FromSeconds(60);
    /// <summary>第一次点击之后，这段时间内的第二次点击才算确认。</summary>
    private static readonly TimeSpan ConfirmArmWindow = TimeSpan.FromSeconds(10);
    private const string GcArmKey = "gc";

    private WorkspaceUsageReport? _usageReport;
    private DateTime _usageScannedAtUtc;
    private bool _usageBusy;

    private bool _gcPreviewValid;
    private long _gcPreviewBytes;
    private bool _gcBusy;

    /// <summary>最近一次清理 / 回收的结果文案：按当前语言现取，切换界面语言后重绘。</summary>
    private Func<string>? _cleanStatus;
    private Func<string>? _gcStatus;

    /// <summary>"点两次确认"的状态：键（回收按钮 / 任务目录）→ 第一次点击的时间。</summary>
    private readonly Dictionary<string, DateTime> _armedAtUtc = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>构造函数里调用一次。</summary>
    private void InitWorkspaceUsageSection()
    {
        NavUsage.IsCheckedChanged += (_, _) =>
        {
            if (NavUsage.IsChecked == true) ShowUsagePage();
        };
        // 切到别的导航项时收起本页：只追加订阅，不改既有的 ShowPage
        foreach (var other in new RadioButton[] { NavGeneral, NavAppearance, NavWardrobe, NavModels, NavSkills, NavEnvironment, NavPlugins, NavIm, NavMcp })
        {
            other.IsCheckedChanged += (_, _) =>
            {
                if (other.IsChecked == true) PageUsage.IsVisible = false;
            };
        }
        UsageRefreshBtn.Click += async (_, _) => await RefreshUsageAsync(force: true);
        UsageGcPreviewBtn.Click += async (_, _) => await PreviewVersionGcAsync();
        UsageGcRunBtn.Click += async (_, _) => await RunVersionGcAsync();
        I18n.LanguageChanged += OnUsageLanguageChanged;
        Closed += (_, _) => I18n.LanguageChanged -= OnUsageLanguageChanged;
        ApplyUsageLanguage();
    }

    private void OnUsageLanguageChanged() => Dispatcher.UIThread.Post(ApplyUsageLanguage);

    /// <summary>静态文案走 I18n 三语；切换界面语言后连同已缓存的数据一起重绘。</summary>
    private void ApplyUsageLanguage()
    {
        UsageTitle.Text = I18n.T("ui.usage.nav");
        NavUsageText.Text = I18n.T("ui.usage.nav");      // 既有的 ApplyWindowLanguage 只管它自己的导航项
        UsageDesc.Text = I18n.T("ui.usage.desc");
        UsageRefreshBtn.Content = I18n.T("ui.usage.refresh");
        UsageGcTitle.Text = I18n.T("ui.usage.gc.title");
        UsageGcDesc.Text = I18n.T("ui.usage.gc.desc");
        UsageGcPreviewBtn.Content = I18n.T("ui.usage.gc.preview");
        UsageGcRunBtn.Content = I18n.T("ui.usage.gc.run");
        UsageTasksTitle.Text = I18n.T("ui.usage.tasks.title");
        UsageTasksDesc.Text = I18n.T("ui.usage.tasks.desc");
        _armedAtUtc.Clear();                                   // 文案换了，确认态作废
        UsageStatusText.Text = _cleanStatus?.Invoke() ?? "";
        UsageGcStatusText.Text = _gcStatus?.Invoke() ?? "";
        if (_usageReport is not null)
        {
            RenderUsage();
        }
    }

    private void SetCleanStatus(Func<string> text)
    {
        _cleanStatus = text;
        UsageStatusText.Text = text();
    }

    private void SetGcStatus(Func<string> text)
    {
        _gcStatus = text;
        UsageGcStatusText.Text = text();
    }

    private void ShowUsagePage()
    {
        ShowPage(PageUsage);            // 既有的页面全部收起（本页不在它的清单里）
        PageUsage.IsVisible = true;
        _ = RefreshUsageAsync(force: false);
    }

    private static string UsageRoot() =>
        (App.Controller.Ready ? App.Controller.Agent?.WorkspaceRoot : null) ?? UiPrefs.WorkspaceDir();

    // ───────────── "点两次确认" ─────────────

    private bool IsArmed(string key) =>
        _armedAtUtc.TryGetValue(key, out var at) && DateTime.UtcNow - at <= ConfirmArmWindow;

    /// <summary>记下第一次点击，并安排超时恢复：确认窗口内没有第二次点击就回到普通文案。</summary>
    private void Arm(string key, Action restoreLabel)
    {
        var at = DateTime.UtcNow;
        _armedAtUtc[key] = at;
        DispatcherTimer.RunOnce(() =>
        {
            if (_armedAtUtc.TryGetValue(key, out var current) && current == at)
            {
                _armedAtUtc.Remove(key);
                restoreLabel();
            }
        }, ConfirmArmWindow);
    }

    // ───────────── 体积统计 ─────────────

    private async Task RefreshUsageAsync(bool force)
    {
        if (_usageBusy)
        {
            return;
        }
        var root = UsageRoot();
        if (!force && _usageReport is not null
            && DateTime.UtcNow - _usageScannedAtUtc < UsageCacheAge
            && string.Equals(_usageReport.Root, root, StringComparison.OrdinalIgnoreCase))
        {
            RenderUsage();
            return;
        }

        _usageBusy = true;
        UsageRefreshBtn.IsEnabled = false;
        UsageSummaryPanel.Children.Clear();
        UsageSummaryPanel.Children.Add(UsageMutedText(I18n.T("ui.usage.scanning")));
        try
        {
            var report = await Task.Run(() => WorkspaceUsage.Scan(root));   // 目录可能很大：后台线程
            _usageReport = report;
            _usageScannedAtUtc = DateTime.UtcNow;
            _gcPreviewValid = false;          // 工作区变过，之前的回收预览不算数
            UsageGcRunBtn.IsEnabled = false;
            RenderUsage();
        }
        catch (Exception ex)
        {
            SetCleanStatus(() => I18n.T("ui.usage.scan.failed", ex.Message));
        }
        finally
        {
            _usageBusy = false;
            UsageRefreshBtn.IsEnabled = true;
        }
    }

    private void RenderUsage()
    {
        var report = _usageReport;
        if (report is null)
        {
            return;
        }
        UsageSummaryPanel.Children.Clear();
        UsageSummaryPanel.Children.Add(UsageRow(I18n.T("ui.usage.total"), WorkspaceUsage.FormatSize(report.TotalBytes),
            report.TotalBytes >= WorkspaceUsage.HighlightBytes, bold: true));
        var names = new Dictionary<string, string>
        {
            ["sessions"] = I18n.T("ui.usage.cat.sessions"),
            ["tasks"] = I18n.T("ui.usage.cat.tasks"),
            ["archive"] = I18n.T("ui.usage.cat.archive"),
            ["memory"] = I18n.T("ui.usage.cat.memory"),
        };
        foreach (var c in report.Categories)
        {
            UsageSummaryPanel.Children.Add(UsageRow(names.GetValueOrDefault(c.Key, c.Key),
                WorkspaceUsage.FormatSize(c.Bytes), c.Bytes >= WorkspaceUsage.HighlightBytes));
        }
        if (report.LargeOthers.Count > 0)
        {
            UsageSummaryPanel.Children.Add(UsageMutedText(I18n.T("ui.usage.others")));
            foreach (var o in report.LargeOthers)
            {
                UsageSummaryPanel.Children.Add(UsageRow(o.RelativePath + "/", WorkspaceUsage.FormatSize(o.Bytes),
                    o.Bytes >= WorkspaceUsage.HighlightBytes));
            }
        }
        UsageUpdatedText.Text = I18n.T("ui.usage.updated", report.ScannedAtUtc.ToLocalTime().ToString("HH:mm:ss"));

        UsageTaskPanel.Children.Clear();
        if (report.CleanableTasks.Count == 0)
        {
            UsageTaskPanel.Children.Add(UsageMutedText(I18n.T("ui.usage.tasks.empty")));
        }
        foreach (var task in report.CleanableTasks)
        {
            UsageTaskPanel.Children.Add(BuildCleanableTaskRow(task, report.Root));
        }
    }

    /// <summary>一行：任务名与中间产物体积 + "清理"按钮（点两次才删）。</summary>
    private Control BuildCleanableTaskRow(CleanableTask task, string workspaceRoot)
    {
        var idleDays = (int)Math.Max(0, (DateTime.UtcNow - task.DeliverablesLastWriteUtc).TotalDays);
        var info = new StackPanel { Spacing = 3 };
        var name = new TextBlock
        {
            Text = task.Name,
            FontWeight = FontWeight.SemiBold,
            FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis,   // 任务名可能很长：省略号收尾，按钮不被挤出去
        };
        ToolTip.SetTip(name, task.Name);
        info.Children.Add(name);
        info.Children.Add(new TextBlock
        {
            Text = I18n.T("ui.usage.tasks.row", WorkspaceUsage.FormatSize(task.IntermediateBytes), task.DeliverableFiles, idleDays),
            FontSize = 11.5,
            Foreground = UiTheme.B(ThemeToken.TextSecondary),
            TextWrapping = TextWrapping.Wrap,
        });

        var cleanBtn = new Button { Content = I18n.T("ui.usage.tasks.clean") };
        cleanBtn.Classes.Add("pluginDanger");
        cleanBtn.VerticalAlignment = VerticalAlignment.Center;
        cleanBtn.Click += async (_, _) =>
        {
            var sizeText = WorkspaceUsage.FormatSize(task.IntermediateBytes);
            if (!IsArmed(task.Path))
            {
                Arm(task.Path, () => cleanBtn.Content = I18n.T("ui.usage.tasks.clean"));
                cleanBtn.Content = I18n.T("ui.usage.tasks.confirm", sizeText);   // 任务名就在同一行，这里只报体积
                return;
            }
            _armedAtUtc.Remove(task.Path);
            cleanBtn.IsEnabled = false;
            try
            {
                var freed = await Task.Run(() => WorkspaceUsage.CleanIntermediate(workspaceRoot, task.Path));
                SetCleanStatus(freed > 0
                    ? () => I18n.T("ui.usage.tasks.done", task.Name, WorkspaceUsage.FormatSize(freed))
                    : () => I18n.T("ui.usage.tasks.nothing", task.Name));
            }
            catch (Exception ex)
            {
                SetCleanStatus(() => I18n.T("ui.usage.tasks.failed", ex.Message));
            }
            await RefreshUsageAsync(force: true);
        };

        // 按钮靠右占它需要的宽度，说明部分填满剩余宽度（长任务名在说明区里省略，不会把按钮顶出卡片）
        var dock = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 4, 0, 4) };
        dock.Children.Add(cleanBtn);
        DockPanel.SetDock(cleanBtn, Dock.Right);
        dock.Children.Add(info);

        var card = new Border { Padding = new Thickness(12, 10, 12, 10), Child = dock };
        card.Classes.Add("pluginCard");
        return card;
    }

    private static TextBlock UsageMutedText(string text) => new()
    {
        Text = text,
        FontSize = 12.5,
        Foreground = UiTheme.B(ThemeToken.TextSecondary),
        TextWrapping = TextWrapping.Wrap,
    };

    private static Control UsageRow(string label, string value, bool highlight, bool bold = false)
    {
        var weight = bold ? FontWeight.SemiBold : FontWeight.Normal;
        var name = new TextBlock
        {
            Text = label,
            FontSize = 13,
            FontWeight = weight,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var size = new TextBlock
        {
            Text = value,
            FontSize = 13,
            FontWeight = weight,
            Foreground = (highlight ? UiTheme.B(ThemeToken.AmberBrightText) : UiTheme.B(ThemeToken.TextMain)),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        Grid.SetColumn(name, 0);
        Grid.SetColumn(size, 1);
        grid.Children.Add(name);
        grid.Children.Add(size);
        return grid;
    }

    // ───────────── 旧版本快照回收 ─────────────

    private async Task PreviewVersionGcAsync()
    {
        if (_gcBusy)
        {
            return;
        }
        _gcBusy = true;
        _gcPreviewValid = false;
        UsageGcPreviewBtn.IsEnabled = false;
        UsageGcRunBtn.IsEnabled = false;
        SetGcStatus(() => I18n.T("ui.usage.gc.previewing"));
        try
        {
            var preview = await WorkspaceVersionGc.RunAsync(WorkspaceVersionGc.SafeKeep(), dryRun: true);
            if (preview is null)
            {
                SetGcStatus(() => I18n.T("ui.usage.gc.preview.unavailable"));
            }
            else if (preview.Versions == 0)
            {
                SetGcStatus(() => I18n.T("ui.usage.gc.preview.none"));
            }
            else
            {
                _gcPreviewBytes = preview.Bytes;
                SetGcStatus(() => I18n.T("ui.usage.gc.preview.result", preview.Versions,
                    WorkspaceUsage.FormatSize(preview.Bytes), preview.Keep));
                _gcPreviewValid = true;
                UsageGcRunBtn.IsEnabled = true;
            }
        }
        finally
        {
            _gcBusy = false;
            UsageGcPreviewBtn.IsEnabled = true;
        }
    }

    private async Task RunVersionGcAsync()
    {
        if (_gcBusy || !_gcPreviewValid)
        {
            return;
        }
        if (!IsArmed(GcArmKey))
        {
            Arm(GcArmKey, () => UsageGcRunBtn.Content = I18n.T("ui.usage.gc.run"));
            UsageGcRunBtn.Content = I18n.T("ui.usage.gc.confirm", WorkspaceUsage.FormatSize(_gcPreviewBytes));
            return;
        }
        _armedAtUtc.Remove(GcArmKey);
        _gcBusy = true;
        UsageGcRunBtn.IsEnabled = false;
        UsageGcPreviewBtn.IsEnabled = false;
        try
        {
            var report = await WorkspaceVersionGc.RunAsync(WorkspaceVersionGc.SafeKeep(), dryRun: false);
            _gcPreviewValid = false;
            UsageGcRunBtn.Content = I18n.T("ui.usage.gc.run");
            SetGcStatus(() => report is null
                ? I18n.T("ui.usage.gc.failed", I18n.T("ui.usage.gc.preview.unavailable"))
                : report.Versions == 0
                    ? I18n.T("ui.usage.gc.preview.none")
                    : I18n.T("ui.usage.gc.done", report.Versions, WorkspaceUsage.FormatSize(report.Bytes)));
        }
        catch (Exception ex)
        {
            SetGcStatus(() => I18n.T("ui.usage.gc.failed", ex.Message));
        }
        finally
        {
            _gcBusy = false;
            UsageGcPreviewBtn.IsEnabled = true;
        }
        await RefreshUsageAsync(force: true);
    }
}
