using AgentBrook.Agent.Memory;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using static AgentBrook.Agent.Infrastructure.CoreStrings;

namespace AgentBrook.Helper.Windows;

public partial class SettingsWindow
{
    private readonly DispatcherTimer _organizeTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly TextBlock _progress = new() { TextWrapping = TextWrapping.Wrap };

    internal void ShowOrganizer() => NavOrganize.IsChecked = true;

    private void InitOrganizeSection()
    {
        NavOrganizeText.Text = L("记忆整理", "Memory organization", "Pengaturan memori");
        NavOrganize.IsCheckedChanged += (_, _) =>
        {
            _organizeTimer.Stop();
            if (NavOrganize.IsChecked != true) return;
            ShowPage(PageOrganize);
            SettingsContentScroll.Offset = default;
            BuildOrganizer();
        };
        _organizeTimer.Tick += (_, _) => UpdateProgress();
        Closed += (_, _) => _organizeTimer.Stop();
    }

    private void UpdateProgress()
    {
        if (App.Controller.Agent?.Organizer is not { } service) return;
        var s = service.Status;
        var o = service.Options;
        var last = s.LastSuccess > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(s.LastSuccess).LocalDateTime.ToString("g") : "—";
        _progress.Text = $"{s.Message}   ·   待处理 {s.Pending} {(o.BySession ? "个会话" : "轮")}   ·   空闲 {s.IdleSeconds / 60} 分钟\n" +
            $"最近提交 {last}   ·   跳过异常行 {s.Gaps}   ·   今日预留 {s.Input:N0} / {s.Output:N0} tokens";
    }

    private void BuildOrganizer()
    {
        var view = PageOrganize.Children;
        view.Clear();
        void Label(string text, int size = 13) => view.Add(new TextBlock { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap });
        Label(NavOrganizeText.Text!, 21);
        if (App.Controller.Agent is not { Organizer: { } service } agent)
        {
            Label("助手尚未就绪，请稍后重新打开。");
            return;
        }
        view.Add(_progress);
        _organizeTimer.Start();
        UpdateProgress();
        var o = service.Options;
        CheckBox Toggle(string text, bool value)
        {
            var box = new CheckBox { Content = text, IsChecked = value };
            view.Add(box);
            return box;
        }
        NumericUpDown Number(string text, int value, int min, int max)
        {
            var row = new DockPanel();
            var num = new NumericUpDown { Minimum = min, Maximum = max, Value = value, Width = 132, FormatString = "0" };
            DockPanel.SetDock(num, Dock.Right);
            row.Children.Add(num);
            row.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
            view.Add(row);
            return num;
        }
        var enabled = Toggle("启用增量整理 · 仅处理本工作区的本地对话", o.Enabled);
        var animation = Toggle("小布整理记忆时显示动作", o.Animate);
        Label("整理模型", 16);
        var models = new List<(string Name, string Model, string Endpoint)> { ("", "", "") };
        foreach (var p in agent.Providers)
            models.AddRange(p.Models.Where(p.IsChatModel).Select(model => (p.Name, model, p.BaseUrl)));
        var selected = models.FindIndex(x => x.Name == o.Provider && x.Model == o.Model && (x.Model == "" || IdleMemory.EndpointId(x.Endpoint) == o.Endpoint));
        if (selected < 0)
        {
            Label("原模型或地址已失效，已暂停提炼。请重新选择并确认后保存。");
            selected = 0;
        }
        var picker = new ComboBox
        {
            ItemsSource = models.Select(x => x.Model.Length == 0 ? "仅本地摘录 · 不调用模型" :
                $"{x.Name} / {x.Model} · {(Uri.TryCreate(x.Endpoint, UriKind.Absolute, out var u) ? u.Host : "无效地址")}").ToList(),
            SelectedIndex = selected,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        view.Add(picker);
        Label("选择模型会把符合条件的对话文本发送给对应服务商，可能产生费用。自动筛查无法识别所有隐私，请先排除敏感会话。");
        var consent = Toggle("同意向所选模型发送文本，已确认本地模型可并发或独立运行", o.AllowSharedInference && selected > 0);
        picker.SelectionChanged += (_, _) => consent.IsChecked = false;
        Label("仅本地摘录只限制后台整理。聊天时，当前对话模型可按需检索本会话摘录和已确认的共享条目，历史原文不会自动加入系统提示。");
        var expand = Toggle("本地同义词扩展 · 费用、审批、截止日期等", o.ExpandTerms);
        var cross = Toggle("允许读取同项目其他会话中已确认项目条目的来源消息", o.ProjectRecall);
        Label("触发条件 · 满足任意一项即排队，设为 0 可单独关闭", 16);
        var minutes = Number("空闲周期（分钟）", o.Minutes, 0, 1440);
        var continuous = Toggle("只计算连续空闲时间", o.Continuous);
        var threshold = Number("新增对话阈值", o.Threshold, 0, 500);
        var sessions = Toggle("按有新增内容的会话数统计，默认按轮次", o.BySession);
        var quiet = Number("前台安静时间（秒）", o.QuietSeconds, 1, 300);
        var start = Number("允许时段 · 开始小时", o.StartHour, 0, 23);
        var end = Number("允许时段 · 结束小时（不含）", o.EndHour, 1, 24);
        var batch = Number("单批消息片段上限", o.BatchSize, 1, 50);
        var input = Number("每日输入预算（按 UTF-8 字节估算，UTC）", o.DailyInput, 0, 10000000);
        var output = Number("每日输出预算（每次预留 800）", o.DailyOutput, 0, 10000000);
        var points = Number("每日积分估算上限（0 不限，未知价格时暂停）", o.DailyPoints, 0, 100000000);
        Label("数据范围", 16);
        var history = new ComboBox
        {
            ItemsSource = new[] { "保持起点 · 首次仅处理启用后新增内容", "回填最近 7 天", "回填最近 30 天", "回填全部可识别的本地轮次" },
            SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        view.Add(history);
        Label("回填只扩大范围，不会缩小已有范围，可能产生费用。排除会话 ID 以逗号分隔。移除或归档会话会清除其整理条目，恢复后不会重发旧内容。");
        if (o.Since > 0)
            Label(o.Since == 1 ? "当前范围 · 全部可识别的本地轮次" :
                $"当前起点 · {DateTimeOffset.FromUnixTimeMilliseconds(o.Since).LocalDateTime:g}");
        var excluded = new TextBox { Text = string.Join(",", o.Excluded ?? []), PlaceholderText = "排除会话 ID" };
        view.Add(excluded);
        var buttons = new WrapPanel();
        view.Add(buttons);
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        view.Add(status);
        var list = new StackPanel { Spacing = 8 };
        static void ButtonIn(Panel row, string label, Func<Task> action, TextBlock info)
        {
            var b = new Button { Content = label, Margin = new Avalonia.Thickness(0, 0, 6, 6) };
            b.Click += async (_, _) =>
            {
                b.IsEnabled = false;
                try { await action(); }
                catch (Exception ex) { info.Text = "操作未完成 · " + ex.GetType().Name; }
                finally { b.IsEnabled = true; }
            };
            row.Children.Add(b);
        }
        ButtonIn(buttons, "排除当前会话", () =>
        {
            excluded.Text = string.Join(",", (excluded.Text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Append(agent.CurrentSessionId).Distinct());
            return Task.CompletedTask;
        }, status);
        static int N(NumericUpDown field) => (int)(field.Value ?? throw new ArgumentException());
        ButtonIn(buttons, "保存设置", async () =>
        {
            var choice = models[picker.SelectedIndex];
            if (enabled.IsChecked == true && choice.Model != "" && consent.IsChecked != true)
            { status.Text = "请先确认数据发送范围，或选择仅本地摘录。"; return; }
            var next = o with
            {
                Enabled = enabled.IsChecked == true,
                Paused = service.Options.Paused,
                Animate = animation.IsChecked == true,
                Minutes = N(minutes),
                Threshold = N(threshold),
                QuietSeconds = N(quiet),
                BatchSize = N(batch),
                Provider = choice.Name,
                Model = choice.Model,
                Endpoint = IdleMemory.EndpointId(choice.Endpoint),
                DailyPoints = N(points),
                ExpandTerms = expand.IsChecked == true,
                DailyInput = N(input),
                DailyOutput = N(output),
                ProjectRecall = cross.IsChecked == true,
                Excluded = (excluded.Text ?? "").Split([',', '，'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries),
                Continuous = continuous.IsChecked == true,
                BySession = sessions.IsChecked == true,
                StartHour = N(start),
                EndHour = N(end),
                AllowSharedInference = consent.IsChecked == true
            };
            await service.ConfigureAsync(next, history.SelectedIndex switch { 1 => 7, 2 => 30, 3 => 0, _ => (int?)null });
            history.SelectedIndex = 0;
            list.Children.Clear();
            status.Text = "已保存";
        }, status);
        ButtonIn(buttons, "立即整理增量", () =>
        {
            if (service.Options is not { Enabled: true, Paused: false }) status.Text = "请启用并保存设置，或继续整理。";
            else { service.RunNow(); status.Text = "已排队，使用已保存设置。"; }
            return Task.CompletedTask;
        }, status);
        ButtonIn(buttons, "暂停", () => service.ConfigureAsync(service.Options with { Paused = true }), status);
        ButtonIn(buttons, "继续", () => service.ConfigureAsync(service.Options with { Paused = false }), status);

        ButtonIn(buttons, "重建本地检索索引", async () =>
        {
            await Task.Run(service.RebuildTerms);
            status.Text = "索引已重建，未调用模型。";
        }, status);
        Label("自动整理与待确认", 16);
        Label("项目和用户候选需确认。撤销整批会停用该批所有自动条目，不改动对话或手写笔记。");
        var pages = new WrapPanel();
        view.Add(pages);
        view.Add(list);
        int page = 0;
        async Task Refresh(int index)
        {
            var items = await Task.Run(() => service.Review(index));
            list.Children.Clear();
            page = index;
            status.Text = $"第 {index + 1} 页 · {items.Count} 项";
            foreach (var hit in items)
            {
                var heading = $"{(hit.State == "review" ? "待确认" : "已生效")} · {hit.Scope} · {hit.Role} · {hit.Session} #{hit.Sequence}";
                list.Children.Add(new TextBlock { Text = heading, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.SemiBold });
                var text = new TextBlock { Text = hit.Quote, TextWrapping = TextWrapping.Wrap };
                list.Children.Add(text);
                var row = new WrapPanel();
                list.Children.Add(row);
                ButtonIn(row, "查看原文", async () =>
                {
                    var raw = await Task.Run(() => service.Preview(hit.Id));
                    if (raw == null) { status.Text = "来源已失效"; return; }
                    var start = Math.Max(0, hit.Offset - 300);
                    text.Text = (start > 0 ? "…" : "") + raw.Substring(start, Math.Min(2000, raw.Length - start)) +
                        (raw.Length - start > 2000 ? "…" : "");
                }, status);
                ButtonIn(row, "定位对话", async () =>
                {
                    if (App.Controller.ConversationWindow is not { } main ||
                        !await main.OpenEvidenceAsync(hit)) { status.Text = "来源已变更或会话正忙"; return; }
                    App.Controller.ShowConversation();
                }, status);
                async Task Change(bool accept, bool undo = false)
                {
                    await Task.Run(() => service.Decide(undo ? hit.Batch : hit.Id, accept, undo));
                    await Refresh(page);
                }
                if (hit.State == "review") ButtonIn(row, "确认", () => Change(true), status);
                ButtonIn(row, hit.State == "review" ? "拒绝" : "停用", () => Change(false), status);
                ButtonIn(row, "撤销整批", () => Change(false, true), status);
            }
        }
        ButtonIn(pages, "查看 / 刷新", () => Refresh(0), status);
        ButtonIn(pages, "上一页", () => Refresh(Math.Max(0, page - 1)), status);
        ButtonIn(pages, "下一页", () => Refresh(page + 1), status);
    }
}
