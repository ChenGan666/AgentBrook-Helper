using System.IO;
using AgentBrook.Helper.Support;
using AgentBrook.Helper.Core;
using AgentBrook.Helper.Core.Browser;
using AgentBrook.Helper.Views;
using AgentBrook.Agent;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Threading;

namespace AgentBrook.Helper.Windows;

// 轨道图标：工具/子Agent 执行期间绕气泡外圈旋转显示，按启动顺序排布、完成渐隐收场。
public partial class BubbleWindow
{
    /// <summary>轨道图标：工具/子Agent 执行期间绕气泡外圈显示，按启动顺序排布。</summary>
    private sealed record OrbitItem(string Tool, Border Chip);
    private readonly List<OrbitItem> _orbit = new();
    private const double OrbitRadius = 42;          // 轨道半径（本体缩至 0.72 后收近：42×0.9≈38dip，贴近气泡边缘）
    private const double OrbitChipSize = 20;
    private const double OrbitPeriodSeconds = 12;   // 绕圆一圈的时长
    private double _orbitPhase;                     // 当前环相位（弧度，0 = 第一个图标在正上方）
    private DispatcherTimer? _orbitTimer;

    // ───────────────────────── F3：工具/子Agent 轨道图标 ─────────────────────────

    /// <summary>
    /// 回合轨道不展示的插件（兜底过滤）：Agent 的 PluginsInvoked 现在只含经聊天装饰链生效的插件，
    /// 但宿主侧再排除无调用语义的被动能力插件——asr（语音输入）/ tts（后台播报）/
    /// browser-automation（浏览器工具由 browser_* ToolStarted/ToolCompleted 直接驱动轨道图标，
    /// 不能因"已启用"每轮都上轨；用户预期轨道图标 =「本回合实际用到」）。
    /// 上半圈静态插件入口（Plugins.cs RefreshPluginOrbit）不受此限——那是"已启用"快捷入口，点击进设置。
    /// </summary>
    private static readonly string[] TurnOrbitHiddenPlugins = ["asr", "tts", BrowserPluginWatcher.PluginId];

    private void OnControllerEvent(BrookEvent e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            switch (e)
            {
                case BrookEvent.ToolStarted t when t.Name != "ask_user"
                    && !t.Name.StartsWith("log:") && t.Name != "__clear__":
                    if (BrowserToolsAdapter.IsBrowserToolName(t.Name))
                    {
                        // 浏览器插件不是装饰器：只有真正执行 browser_* 工具时才亮出插件图标
                        AddPluginOrbit(BrowserPluginWatcher.PluginId);
                    }
                    else
                    {
                        AddOrbit(t.Name);
                    }
                    break;
                case BrookEvent.ToolCompleted tc:
                    if (BrowserToolsAdapter.IsBrowserToolName(tc.Name))
                    {
                        RemovePluginOrbit(BrowserPluginWatcher.PluginId);
                    }
                    else
                    {
                        RemoveOrbit(tc.Name);
                    }
                    if (tc.Name == "delegate_task")
                    {
                        // delegate 子代理收尾：眼睛"完成"态停留 2.5s 后下轨
                        WorkerChipSetState("delegate", WorkerAgentGlyph.GlyphState.Done, ensureChip: false);
                        ScheduleWorkerChipRemoval("delegate");
                    }
                    break;
                case BrookEvent.WorkerStateChanged ws when ws.State == "Running":
                    WorkerChipSetState(ws.Worker, WorkerAgentGlyph.GlyphState.Thinking, ensureChip: true);
                    break;
                case BrookEvent.WorkerStateChanged ws when ws.State is "Queued" or "Paused" or "Awaiting":
                    WorkerChipSetState(ws.Worker, WorkerAgentGlyph.GlyphState.Waiting, ensureChip: true);
                    break;
                case BrookEvent.WorkerStateChanged ws when ws.State is "Idle" or "Stopped":
                    WorkerChipSetState(ws.Worker, WorkerAgentGlyph.GlyphState.Done, ensureChip: false);
                    ScheduleWorkerChipRemoval(ws.Worker);
                    break;
                case BrookEvent.WorkerToolStarted wt:
                    WorkerChipSetState(wt.Worker, WorkerAgentGlyph.GlyphState.Working, ensureChip: true);
                    break;
                case BrookEvent.WorkerToolCompleted wtc:
                    WorkerChipSetState(wtc.Worker, WorkerAgentGlyph.GlyphState.Thinking, ensureChip: false);
                    break;
                case BrookEvent.PluginsInvoked pi:
                    // v1.1：回合启用的插件 → 插件图标上轨（最少 3 秒，回合结束渐隐）；
                    // 无调用语义的被动插件（TurnOrbitHiddenPlugins）不上轨
                    foreach (var pid in pi.Ids)
                    {
                        if (!TurnOrbitHiddenPlugins.Contains(pid, StringComparer.Ordinal))
                        {
                            AddPluginOrbit(pid);
                        }
                    }
                    break;
                case BrookEvent.TurnCompleted or BrookEvent.Failed:
                    SchedulePluginOrbitClear();   // 插件图标最少展示 3 秒再渐隐（不足 3 秒的短回合也满足）
                    ClearOrbits();   // 回合兜底清理（异常路径也有 ToolCompleted 配对，这里是保险）
                    break;
            }
        });
    }

    private void AddOrbit(string tool)
    {
        if (_orbit.Any(o => o.Tool == tool))
        {
            return;   // 同名工具重复发起（理论上顺序执行不会）不叠加
        }
        var (iconKey, color) = OrbitStyle(tool);
        var chip = new Border
        {
            Width = OrbitChipSize,
            Height = OrbitChipSize,
            CornerRadius = new CornerRadius(OrbitChipSize / 2),
            Background = UiTheme.B(color),
            BorderBrush = UiTheme.B(ThemeToken.OnAccent),
            BorderThickness = new Thickness(1.2),
            Child = new PathIcon
            {
                Width = 12,
                Height = 12,
                Foreground = UiTheme.B(ThemeToken.OnAccent),
            },
            IsHitTestVisible = false,
        };
        if (this.TryFindResource(iconKey, out var res) && res is StreamGeometry geo)
        {
            ((PathIcon)chip.Child!).Data = geo;
        }
        _orbit.Add(new OrbitItem(tool, chip));
        _orbitLayer.Children.Add(chip);
        LayoutOrbit();
        UpdateWindowLayoutMode();   // 有轨道时退出紧凑模式；必须在入列之后调用——退出判定基于"轨道非空"，放前面首个图标会拿到空轨道而留在紧凑窗口，轨道图标被窗口边缘裁剪
        StartOrbitTimer();
    }

    /// <summary>
    /// 插件图标上轨（v1.1）：芯片内容 = 插件包 icon.png（回退 Icon emoji），key = "plugin:{id}"。
    /// 最少展示 3 秒：回合结束 ClearOrbits 时插件芯片改走 3 秒延迟渐隐（见 SchedulePluginOrbitClear）。
    /// </summary>
    private void AddPluginOrbit(string pluginId)
    {
        var key = "plugin:" + pluginId;
        if (_orbit.Any(o => o.Tool == key))
        {
            return;   // 同插件重复发起（多轮工具调用）不叠加
        }
        var pm = _controller.Agent?.PluginManager;
        var iconPath = pm?.GetIconPath(pluginId);
        var emoji = pm?.GetPluginIcon(pluginId) ?? "";
        if ((iconPath is null || !File.Exists(iconPath)) && string.IsNullOrEmpty(emoji))
        {
            return;   // 无图标无 emoji：芯片不可见却占轨道编队位（挤压其余图标排布），直接不上轨
        }

        // 插件芯片：透明背景、无边框、只显示图标本体（icon.png 优先，回退 emoji 元数据）；
        // 悬停放大 20%（芯片尺寸 = 图标尺寸，无内边距）
        var chip = new Border
        {
            Width = OrbitChipSize,
            Height = OrbitChipSize,
            Background = Brushes.Transparent,   // 可命中（悬停放大用）
            IsHitTestVisible = true,
        };
        if (!string.IsNullOrEmpty(iconPath) && File.Exists(iconPath))
        {
            chip.Child = new Image
            {
                Source = new Bitmap(iconPath),
                Width = OrbitChipSize,
                Height = OrbitChipSize,
            };
        }
        else if (!string.IsNullOrEmpty(emoji))
        {
            chip.Child = new TextBlock
            {
                Text = emoji,
                FontSize = 13,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
        }
        // 悬停放大 20%（20 → 24）
        chip.PointerEntered += (_, _) =>
        {
            chip.Width = OrbitChipSize * 1.2;
            chip.Height = OrbitChipSize * 1.2;
        };
        chip.PointerExited += (_, _) =>
        {
            chip.Width = OrbitChipSize;
            chip.Height = OrbitChipSize;
        };
        _orbit.Add(new OrbitItem(key, chip));
        _orbitLayer.Children.Add(chip);
        LayoutOrbit();
        UpdateWindowLayoutMode();
        StartOrbitTimer();
    }

    /// <summary>移除插件芯片（key = "plugin:{id}"）。</summary>
    private void RemovePluginOrbit(string pluginId) => RemoveOrbit("plugin:" + pluginId);

    /// <summary>子代理专属色：同调冷色渐变（WorkerColors，与执行面板行配色同源）。</summary>
    private static Color WorkerColor(string worker) => WorkerColors.For(worker);

    private readonly Dictionary<string, WorkerAgentGlyph> _workerChips = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CancellationTokenSource> _workerRemovePending = new(StringComparer.Ordinal);

    /// <summary>切换（或按需创建）子代理芯片的显示状态。</summary>
    private void WorkerChipSetState(string worker, WorkerAgentGlyph.GlyphState state, bool ensureChip)
    {
        if (_workerChips.TryGetValue(worker, out var chip))
        {
            CancelWorkerChipRemoval(worker);
            chip.SetState(state);
            return;
        }
        if (!ensureChip)
        {
            return;
        }
        AddWorkerOrbit(worker, state);
    }

    /// <summary>
    /// 子代理芯片上轨：用户提供的机器人外形（Icon.WorkerRobot）画在子代理专属色圆底上，
    /// 与主 Agent 工具芯片（彩色圆 + 工具图标）同构——「这也是一位 Agent」的身份表达。
    /// 状态以动态双眼区分：思考=眨眼 / 执行=左右扫视+眨眼 / 等待=半闭琥珀 / 完成=绿色弹跳后渐隐。
    /// 由 WorkerStateChanged/WorkerTool* 事件驱动；key = "worker:{名}"。
    /// </summary>
    private void AddWorkerOrbit(string worker, WorkerAgentGlyph.GlyphState state)
    {
        var key = "worker:" + worker;
        if (_orbit.Any(o => o.Tool == key))
        {
            return;
        }
        CancelWorkerChipRemoval(worker);

        // 芯片本体 = 共享的身份图标控件（与主会话子代理执行区块同源，状态微动画一致）
        var glyph = new WorkerAgentGlyph(WorkerColor(worker)) { IsHitTestVisible = false };
        glyph.SetState(state);
        _orbit.Add(new OrbitItem(key, glyph));
        _orbitLayer.Children.Add(glyph);
        _workerChips[worker] = glyph;
        LayoutOrbit();
        UpdateWindowLayoutMode();
        StartOrbitTimer();
    }

    /// <summary>完成/停止后停留 2.5 秒（眼睛"完成"态可见）再渐隐移除；新活动会取消挂起的移除。</summary>
    private void ScheduleWorkerChipRemoval(string worker)
    {
        CancelWorkerChipRemoval(worker);
        if (!_workerChips.ContainsKey(worker))
        {
            return;
        }
        var cts = new CancellationTokenSource();
        _workerRemovePending[worker] = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2.5), cts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            Dispatcher.UIThread.Post(() =>
            {
                _workerRemovePending.Remove(worker);
                if (_workerChips.Remove(worker, out var chip))
                {
                    chip.Stop();
                }
                RemoveOrbit("worker:" + worker);
            });
        }, cts.Token);
    }

    private void CancelWorkerChipRemoval(string worker)
    {
        if (_workerRemovePending.Remove(worker, out var cts))
        {
            try
            {
                cts.Cancel();
                cts.Dispose();
            }
            catch { }
        }
    }

    /// <summary>回合结束时插件芯片延迟 3 秒渐隐（满足"最少展示 3 秒"；期间新回合会重新上轨）。</summary>
    private void SchedulePluginOrbitClear()
    {
        var pluginKeys = _orbit.Where(o => o.Tool.StartsWith("plugin:", StringComparison.Ordinal))
            .Select(o => o.Tool).ToList();
        if (pluginKeys.Count == 0)
        {
            return;
        }
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            foreach (var key in pluginKeys)
            {
                RemoveOrbit(key.StartsWith("plugin:", StringComparison.Ordinal) ? key["plugin:".Length..] : key);
            }
        };
        timer.Start();
    }

    private void RemoveOrbit(string tool)
    {
        var item = _orbit.FirstOrDefault(o => o.Tool == tool);
        if (item is null)
        {
            return;
        }
        // 先退出编队：剩余图标立即重排、定时器可停；被移除的芯片原地渐隐后从画布删除
        _orbit.Remove(item);
        LayoutOrbit();
        StopOrbitTimerIfEmpty();
        _ = FadeOutAndRemove(item.Chip, _orbitLayer);
        UpdateWindowLayoutMode();   // 轨道清空后可回到紧凑模式
    }

    /// <summary>渐隐动画（320ms 透明度 1→0）结束后把芯片从轨道画布移除。
    /// 用 DoubleTransition + 置终态实现（KeyFrame/Setter 在 Avalonia 12 命名空间有变动，transition 方式最稳）。</summary>
    private static async Task FadeOutAndRemove(Border chip, Canvas orbitLayer)
    {
        try
        {
            chip.Transitions = new Transitions
            {
                new DoubleTransition
                {
                    Property = Visual.OpacityProperty,
                    Duration = TimeSpan.FromMilliseconds(320),
                    Easing = new SineEaseOut(),
                },
            };
            chip.Opacity = 0;
            await Task.Delay(340);   // 略长于动画时长，保证渐隐播完
        }
        catch
        {
            // 窗口关闭等场景可能中断，走 finally 兜底移除
        }
        finally
        {
            orbitLayer.Children.Remove(chip);
        }
    }

    private void ClearOrbits()
    {
        if (_orbit.Count == 0)
        {
            return;
        }
        // 后台子代理芯片跨回合保留（worker 状态机事件驱动移除；回合边界不清，执行面板已按署名展示其过程）
        var workerItems = _orbit.Where(o => o.Tool.StartsWith("worker:", StringComparison.Ordinal)).ToList();
        var chips = _orbit.Where(o => !workerItems.Contains(o)).Select(o => o.Chip).ToList();
        _orbit.Clear();
        _orbit.AddRange(workerItems);
        StopOrbitTimerIfEmpty();
        foreach (var chip in chips)
        {
            _ = FadeOutAndRemove(chip, _orbitLayer);   // 回合结束同样渐隐收场
        }
        UpdateWindowLayoutMode();   // 轨道清空后可回到紧凑模式
    }

    /// <summary>按启动顺序绕圆排布：相位 0 时第一个在正上方，后续顺时针均分。按各芯片自身尺寸居中（worker 芯片 26 略大于工具芯片 20）。</summary>
    private void LayoutOrbit()
    {
        for (var i = 0; i < _orbit.Count; i++)
        {
            var angle = -Math.PI / 2 + _orbitPhase + i * (2 * Math.PI / _orbit.Count);
            var chip = _orbit[i].Chip;
            var x = BubbleHalf + OrbitRadius * Math.Cos(angle) - chip.Width / 2;
            var y = BubbleHalf + OrbitRadius * Math.Sin(angle) - chip.Height / 2;
            Canvas.SetLeft(chip, x);
            Canvas.SetTop(chip, y);
        }
    }

    /// <summary>
    /// 绕圆动画：定时器逐帧按相位重算各图标的 DIP 坐标。
    /// 有意不用 RotateTransform——其与样式动画/Origin 的组合语义在 Avalonia 中不可靠
    /// （此前两次定位错误均源于此）；直接重算坐标在任何 DPI 下都精确。
    /// </summary>
    private void StartOrbitTimer()
    {
        if (_orbitTimer is null)
        {
            _orbitTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };   // ~30fps
            _orbitTimer.Tick += (_, _) =>
            {
                _orbitPhase = (_orbitPhase + 2 * Math.PI * 0.033 / OrbitPeriodSeconds) % (2 * Math.PI);
                LayoutOrbit();
            };
        }
        if (!_orbitTimer.IsEnabled)
        {
            _orbitTimer.Start();
        }
    }

    private void StopOrbitTimerIfEmpty()
    {
        if (_orbit.Count == 0 && _orbitTimer is { IsEnabled: true })
        {
            _orbitTimer.Stop();
        }
    }

    /// <summary>工具名 →（图标资源键， chip 底色）：一眼可辨操作类型。</summary>
    private static (string IconKey, ThemeToken Color) OrbitStyle(string tool) => tool switch
    {
        "run_command" => ("Icon.Terminal", ThemeToken.Orange),
        "list_dir" or "read_file" or "write_file" or "append_file" => ("Icon.File", ThemeToken.Green),
        "memory_read" or "memory_write" or "memory_append" => ("Icon.Memory", ThemeToken.Purple),
        "list_skills" or "load_skill" or "create_skill" or "install_skill" or "skill_market" => ("Icon.Book", ThemeToken.Cyan),
        "delegate_task" or "spawn_worker" or "assign_task" or "send_to_worker" or "broadcast" or "start_project"
            or "wait_workers" or "list_tasks" or "pause_worker" or "resume_worker" or "stop_worker"
            or "close_project" or "project_report" => ("Icon.Robot", ThemeToken.RobotChip),
        _ when tool.StartsWith("mcp_") => ("Icon.Bolt", ThemeToken.GrayStatus),
        _ => ("Icon.Settings", ThemeToken.AccentFill),
    };
}
