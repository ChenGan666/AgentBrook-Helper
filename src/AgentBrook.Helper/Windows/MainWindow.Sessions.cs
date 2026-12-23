using AgentBrook.Agent.Infrastructure;
using AgentBrook.Helper.Support;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Automation;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using static AgentBrook.Agent.Infrastructure.CoreStrings;

namespace AgentBrook.Helper.Windows;

public partial class MainWindow
{
    // 24 × 24 SVG 路径，描边随主题切换。按钮保留可访问名称与键盘焦点。
    private const string PinIcon = "M15 3L21 9 M16 4L9 9 5 9 15 19 15 15 20 8 M10 14L3 21";
    private const string EditIcon = "M14 5L19 10 M4 15L16 3Q17 2 18 3L21 6Q22 7 21 8L9 20 3 21Z";
    private const string ArchiveIcon = "M3 3H21V8H3Z M5 8V21H19V8 M10 12H14";
    private const string RestoreIcon = "M3 11L12 3 21 11 M12 3V16 M3 16V21H21V16";
    private const string TrashIcon = "M3 6H21 M9 6V3H15V6 M5 6L6 21H18L19 6 M10 10V17 M14 10V17";
    private const string ConfirmIcon = "M4 12L9 17 20 6";
    private const string MemoryIcon = "M5 3H20V21H5Q3 21 3 19V5Q3 3 5 3Z M7 3V21 M11 8H16 M11 12H15";

    private static Button SessionButton(string path, string label, bool active = false)
    {
        var button = new Button
        {
            Classes = { "iconBtn" }, Width = 28, Height = 28, MinWidth = 0, MinHeight = 0,
            Padding = new Thickness(0), VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center
        };
        SetSessionIcon(button, path, label, active ? ThemeToken.AccentText : ThemeToken.TextOption);
        return button;
    }

    private static void SetSessionIcon(Button button, string path, string label, ThemeToken color)
    {
        var canvas = new Canvas { Width = 24, Height = 24 };
        canvas.Children.Add(new Avalonia.Controls.Shapes.Path
        {
            Data = StreamGeometry.Parse(path), Stroke = UiTheme.B(color), StrokeThickness = 1.8,
            StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round
        });
        button.Content = new Viewbox { Width = 18, Height = 18, Child = canvas };
        AutomationProperties.SetName(button, label);
        ToolTip.SetTip(button, label);
    }

    private sealed record SessionRow(SessionMeta Meta, HistoryMatch? Match, string Section);

    private void AddSessionBrowser(StackPanel panel)
    {
        if (_controller.Agent is not { } agent) return;
        var search = new TextBox { PlaceholderText = L("搜索会话标题和原文", "Search titles and messages", "Cari judul dan pesan") };
        var archived = new CheckBox { Content = L("显示已归档", "Show archived", "Tampilkan arsip") };
        var status = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        var list = new ListBox { MaxHeight = 320, Background = Brushes.Transparent };
        var notes = SessionButton(MemoryIcon, L("管理记忆", "Memory", "Memori"));
        notes.HorizontalAlignment = HorizontalAlignment.Right;
        var header = new DockPanel { Margin = new Thickness(0, 4) };
        DockPanel.SetDock(archived, Dock.Left);
        header.Children.Add(archived);
        header.Children.Add(notes);
        notes.Click += async (_, _) =>
        {
            _sessionPopup?.IsOpen = false;
            await ShowNotesAsync();
        };
        panel.Width = 388;
        panel.Children.Add(search);
        panel.Children.Add(header);
        panel.Children.Add(status);
        panel.Children.Add(list);
        CancellationTokenSource? pending = null;
        async void Refresh()
        {
            pending?.Cancel();
            using var request = new CancellationTokenSource();
            pending = request;
            try
            {
                var query = search.Text?.Trim() ?? "";
                var hits = new Dictionary<string, HistoryMatch>();
                if (query.Length > 0)
                {
                    await Task.Delay(220, request.Token);
                    status.Text = L("正在搜索…", "Searching…", "Mencari…");
                    hits = (await Task.Run(() => agent.SearchSessions(query, request.Token))).ToDictionary(h => h.Session);
                    request.Token.ThrowIfCancellationRequested();
                }
                var rows = new List<SessionRow>();
                var last = "";
                foreach (var m in agent.Sessions.Where(x => x.Archived == (archived.IsChecked == true))
                             .OrderByDescending(x => x.Pinned))
                {
                    hits.TryGetValue(m.Id, out var hit);
                    if (hit == null && !m.Title.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
                    var section = m.Pinned ? L("置顶", "Pinned", "Disematkan") : m.UpdatedAt.ToString("yyyy-MM-dd");
                    rows.Add(new(m, hit, section == last ? "" : section));
                    last = section;
                }
                list.ItemsSource = rows;
                status.Text = rows.Count == 0 ? I18n.T("ui.no.archived.sessions.yet") : "";
            }
            catch (OperationCanceledException) { }
            catch (Exception e) { status.Text = e.Message; }
            finally { if (pending == request) pending = null; }
        }

        // 操作图标只在鼠标经过列表项时显示，平时不占标题区域。
        list.Styles.Add(new Style(x => x.OfType<StackPanel>().Class("sessionActions"))
        {
            Setters = { new Setter(IsVisibleProperty, false) }
        });
        list.Styles.Add(new Style(x =>
            x.OfType<ListBoxItem>().Class(":pointerover").Descendant().OfType<StackPanel>().Class("sessionActions"))
        {
            Setters = { new Setter(IsVisibleProperty, true) }
        });
        // 滚动期间暂不显示悬停操作，避免快速滚过各行时反复切换布局与闪烁。
        list.Styles.Add(new Style(x =>
            x.OfType<ListBox>().Class("scrolling").Descendant().OfType<StackPanel>().Class("sessionActions"))
        {
            Setters = { new Setter(IsVisibleProperty, false) }
        });
        list.Styles.Add(new Style(x => x.OfType<StackPanel>().Class("sessionActions").Class("editing"))
        {
            Setters = { new Setter(IsVisibleProperty, true) }
        });
        var scrollIdle = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        scrollIdle.Tick += (_, _) =>
        {
            scrollIdle.Stop();
            list.Classes.Remove("scrolling");
        };
        ScrollViewer? listScroll = null;
        void OnListScroll(object? _, ScrollChangedEventArgs e)
        {
            if (Math.Abs(e.OffsetDelta.Y) < 0.01) return;
            if (!list.Classes.Contains("scrolling")) list.Classes.Add("scrolling");
            scrollIdle.Stop();
            scrollIdle.Start();
        }
        void AttachListScroll()
        {
            var sv = list.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
            if (ReferenceEquals(sv, listScroll)) return;
            if (listScroll is not null) listScroll.ScrollChanged -= OnListScroll;
            listScroll = sv;
            if (listScroll is not null) listScroll.ScrollChanged += OnListScroll;
        }
        list.AttachedToVisualTree += (_, _) => AttachListScroll();
        list.Loaded += (_, _) => AttachListScroll();
        list.ItemTemplate = new FuncDataTemplate<SessionRow>((row, _) =>
        {
            // 刷新虚拟列表时，Avalonia 会先将回收行的 DataContext 清空。
            if (row is null) return null;
            var meta = row.Meta;
            var box = new StackPanel { Spacing = 3, Width = 328 };
            if (row.Section != "") box.Children.Add(new TextBlock
                { Text = row.Section, FontSize = 11, Foreground = UiTheme.B(ThemeToken.TextFaintDim) });
            var title = new TextBox { Text = meta.Title, IsVisible = false };
            var open = new Button
            {
                Content = new TextBlock
                {
                    Text = (meta.Id == agent.CurrentSessionId ? "✓ " : "") + meta.Title,
                    TextTrimming = TextTrimming.CharacterEllipsis
                },
                HorizontalContentAlignment = HorizontalAlignment.Left, HorizontalAlignment = HorizontalAlignment.Stretch, Background = Brushes.Transparent,
                Padding = new Thickness(2), MinHeight = 24
            };
            open.Click += async (_, _) =>
            {
                try
                {
                    if (!await _controller.SwitchSessionAsync(meta.Id)) return;
                    _sessionPopup?.IsOpen = false;
                    ClearChatForSessionSwitch(meta.Title);
                    if (row.Match is { } hit) DisplayPage(Math.Max(0, agent.TranscriptPosition(hit.Sequence)));
                }
                catch (Exception e) { status.Text = e.Message; }
            };
            ToolTip.SetTip(open, meta.Title);
            // 操作图标显隐不改变行高，避免滚动经过各行时列表上下抖动。
            var line = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), MinHeight = 28 };
            line.Children.Add(open);
            line.Children.Add(title);
            box.Children.Add(line);
            if (row.Match is { } match) box.Children.Add(new TextBlock
            {
                Text = match.Preview.ReplaceLineEndings(" "), TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = UiTheme.B(ThemeToken.TextTertiary), FontSize = 12
            });
            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 1, Classes = { "sessionActions" }
            };
            void ActionButton(string path, string label, Func<Button, Task> run)
            {
                var b = SessionButton(path, label, path == PinIcon && meta.Pinned);
                b.Click += async (_, _) =>
                {
                    try { if (!_controller.Busy) await run(b); }
                    catch (Exception e) { status.Text = e.Message; }
                };
                actions.Children.Add(b);
            }
            ActionButton(PinIcon, meta.Pinned ? L("取消置顶", "Unpin", "Lepas") : L("置顶", "Pin", "Sematkan"), _ =>
            {
                agent.LegacySessions.SetFlags(meta.Id, !meta.Pinned, meta.Archived);
                Refresh();
                return Task.CompletedTask;
            });
            ActionButton(EditIcon, L("重命名", "Rename", "Ubah nama"), b =>
            {
                if (title.IsVisible)
                {
                    _controller.RenameSession(meta.Id, title.Text ?? "");
                    Refresh();
                }
                else
                {
                    actions.Classes.Add("editing");
                    open.IsVisible = false;
                    title.IsVisible = true;
                    title.Focus();
                    title.SelectAll();
                    SetSessionIcon(b, ConfirmIcon, L("保存", "Save", "Simpan"), ThemeToken.AccentText);
                }
                return Task.CompletedTask;
            });
            ActionButton(meta.Archived ? RestoreIcon : ArchiveIcon, meta.Archived ? L("恢复", "Restore", "Pulihkan") : L("归档", "Archive", "Arsipkan"), _ =>
            {
                agent.LegacySessions.SetFlags(meta.Id, meta.Pinned, !meta.Archived);
                Refresh();
                return Task.CompletedTask;
            });
            ActionButton(TrashIcon, L("移至回收站", "Move to trash", "Buang"), async b =>
            {
                if (b.Tag == null)
                {
                    b.Tag = true;
                    SetSessionIcon(b, ConfirmIcon, L("确认移除", "Confirm removal", "Konfirmasi"), ThemeToken.Red);
                    return;
                }
                var active = agent.CurrentSessionId == meta.Id;
                await _controller.DeleteSessionAsync(meta.Id);
                if (active) ClearChatForSessionSwitch(agent.CurrentSessionTitle);
                Refresh();
            });
            Grid.SetColumn(actions, 1);
            line.Children.Add(actions);
            return box;
        });
        search.TextChanged += (_, _) => Refresh();
        archived.IsCheckedChanged += (_, _) => Refresh();
        panel.DetachedFromVisualTree += (_, _) =>
        {
            pending?.Cancel();
            scrollIdle.Stop();
            list.Classes.Remove("scrolling");
            if (listScroll is not null) listScroll.ScrollChanged -= OnListScroll;
            listScroll = null;
        };
        Refresh();
    }

    private async Task ShowNotesAsync()
    {
        if (_controller.Agent is not { } agent) return;
        var id = agent.CurrentSessionId;
        var notes = agent.Notes;
        var project = new TextBox { Text = notes.Project(id), MaxLength = 64,
            PlaceholderText = L("项目名，同名会话共享项目笔记", "Project name for sharing notes", "Nama proyek untuk berbagi catatan") };
        var link = new Button { Content = L("关联项目", "Set project", "Atur proyek") };
        var header = new DockPanel();
        DockPanel.SetDock(link, Dock.Right);
        header.Children.Add(link);
        header.Children.Add(project);
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var tabs = new TabControl
        {
            ItemsPanel = new FuncTemplate<Panel>(() => new StackPanel { Orientation = Orientation.Horizontal })
        };
        var unsaved = new List<Func<bool>>();
        foreach (var (scope, label) in new[]
        {
            ("working", L("工作 · 当前任务", "Working", "Tugas")),
            ("session", L("会话笔记", "Session", "Sesi")),
            ("project", L("项目笔记", "Project", "Proyek")),
            ("user", L("用户 · MEMORY.md", "User · MEMORY.md", "Pengguna · MEMORY.md"))
        })
        {
            var box = new TextBox { Text = notes.Read(id, scope), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap };
            var savedText = box.Text ?? "";
            unsaved.Add(() => (box.Text ?? "") != savedText);
            var savedProject = notes.Project(id);
            if (scope == "project")
            {
                box.IsEnabled = savedProject.Length != 0;
                link.Click += (_, _) =>
                {
                    try
                    {
                        if ((box.Text ?? "") != savedText) { status.Text = L("请先保存项目笔记", "Save project notes first", "Simpan catatan proyek dahulu"); return; }
                        notes.SetProject(id, project.Text ?? "");
                        savedProject = notes.Project(id);
                        box.IsEnabled = savedProject.Length != 0;
                        box.Text = savedText = notes.Read(id, scope);
                        status.Text = L("已更新项目关联", "Project updated", "Proyek diperbarui");
                    }
                    catch (Exception e) { status.Text = e.Message; }
                };
            }
            var save = new Button { Content = L("保存本页", "Save this tab", "Simpan tab"), HorizontalAlignment = HorizontalAlignment.Right };
            save.Click += (_, _) =>
            {
                try
                {
                    if (!box.IsEnabled || _controller.Busy || notes.Read(id, scope) != savedText ||
                        (scope == "project" && notes.Project(id) != savedProject))
                    {
                        status.Text = L("请检查项目关联和最新内容后重试", "Check project and latest notes", "Periksa proyek dan catatan");
                        return;
                    }
                    notes.Write(id, scope, box.Text ?? "");
                    savedText = box.Text ?? "";
                    status.Text = L("已保存", "Saved", "Disimpan");
                }
                catch (Exception e) { status.Text = e.Message; }
            };
            var page = new DockPanel();
            DockPanel.SetDock(save, Dock.Bottom);
            page.Children.Add(save);
            page.Children.Add(box);
            tabs.Items.Add(new TabItem
            {
                Header = new TextBlock { Text = label, FontSize = 14, TextWrapping = TextWrapping.NoWrap },
                Padding = new Thickness(10, 8), MinWidth = 0, Content = page
            });
        }
        var content = new DockPanel { Margin = new Thickness(16) };
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(status, Dock.Bottom);
        content.Children.Add(header);
        content.Children.Add(status);
        content.Children.Add(tabs);
        var window = new Window { Title = agent.CurrentSessionTitle, Content = content, Width = 660, MinWidth = 540, Height = 510,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = UiTheme.B(ThemeToken.BgControl) };
        var organize = new Button { Content = L("记忆整理设置", "Memory organization", "Pengaturan memori") };
        organize.Click += (_, _) =>
        {
            if (unsaved.Any(changed => changed()))
            {
                status.Text = L("请先保存已修改的笔记", "Save edited notes first", "Simpan catatan terlebih dahulu");
                return;
            }
            window.Close();
            SettingsWindow.ShowSingle().ShowOrganizer();
        };
        DockPanel.SetDock(organize, Dock.Right);
        header.Children.Insert(0, organize);
        await window.ShowDialog(this);
    }
}
