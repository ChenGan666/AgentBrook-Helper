using System.Text;
using System.ComponentModel;
using System.Text.Json;
using AgentBrook.Agent.Configuration;
using Microsoft.Extensions.AI;

namespace AgentBrook.Agent.Team;

/// <summary>
/// 主 Agent 的项目团队工具（doc/Team/01）：
/// 分解目标 → 征询用户 → 派生工作 Agent（后台执行机）→ 分派任务（异步排队）→ 控制（暂停/恢复/停止/关闭）→ 汇总交付。
/// start_project 前其他团队工具不可用（未激活会给出引导）。
/// spawn_worker 可按需授予 shell / MCP 能力：受配置天花板约束，且每次授予需用户批准；
/// worker 运行中的敏感操作经升级审批链（WorkerTaskRunner → WorkerApprovalRouter）逐次询问用户。
/// 子代理执行过程经 workerEvent 外发（宿主执行面板按署名渲染）。
/// </summary>
public sealed class TeamTools
{
    private TeamManager? _team;
    private readonly string _projectsRoot;
    private readonly string _capabilityCeiling;
    private readonly List<string> _mcpServers;
    private readonly IBrookInteraction _interaction;
    private readonly Func<string, string, string, string, WorkerCaps?, Microsoft.Agents.AI.AIAgent> _workerFactory;
    private readonly Action<string> _notify;
    private readonly Action<string> _steering;
    private readonly Func<bool> _hasPendingSteering;
    private readonly Action<BrookEvent>? _workerEvent;
    private readonly Func<string, string>? _restore;
    private readonly int _taskTimeoutSeconds;
    private readonly int _resultMaxChars;
    private readonly string _approvalMode;
    private readonly int _maxRounds;
    private readonly long _compactChars;
    private readonly Func<string, CancellationToken, Task<string?>>? _summarize;

    public TeamTools(string workspaceRoot,
        AppConfig config,
        IBrookInteraction interaction,
        Func<string, string, string, string, WorkerCaps?, Microsoft.Agents.AI.AIAgent> workerFactory,
        Action<string> notify,
        Action<string> steering,
        Func<bool> hasPendingSteering,
        Action<BrookEvent>? workerEvent = null,
        Func<string, string>? restore = null,
        Func<string, CancellationToken, Task<string?>>? summarize = null)
    {
        _projectsRoot = Path.Combine(workspaceRoot, "projects");
        _capabilityCeiling = config.Agent.WorkerCapabilityCeiling;
        _mcpServers = config.MCP.Servers.Select(s => s.Name).ToList();
        _interaction = interaction;
        _workerFactory = workerFactory;
        _notify = notify;
        _steering = steering;
        _hasPendingSteering = hasPendingSteering;
        _workerEvent = workerEvent;
        _restore = restore;
        _taskTimeoutSeconds = config.Agent.WorkerTaskTimeoutSeconds;
        _resultMaxChars = config.Agent.WorkerResultMaxChars;
        _approvalMode = config.Agent.WorkerApprovalMode;
        _maxRounds = config.Agent.WorkerMaxRounds;
        _compactChars = config.Agent.WorkerCompactChars;
        _summarize = summarize;
    }

    /// <summary>是否有在途/排队的 worker 任务（宿主退出忙判定用）。</summary>
    public bool HasActiveTasks => _team is not null && _team.WorkerNames.Any(n => _team.GetWorker(n)?.Runtime.IsActive == true);

    /// <summary>进程退出：停止全部 worker 并落盘（不置空 _team，进程将结束）。</summary>
    public async Task StopAllWorkersAsync()
    {
        if (_team is null)
        {
            return;
        }
        await _team.CloseProjectAsync();
    }

    [Description("开启一个项目：为当前工作目标创建项目目录（含各成员工作区与共享区）。接到复杂目标、预计需要多角色协作时，先分解目标并与用户确认派生方案，再调用此工具。")]
    public string start_project(
        [Description("项目简称（小写英文连字符，如 market-research）")] string projectId,
        [Description("一句话工作目标")] string goal)
    {
        if (_team is not null)
        {
            return $"已有进行中的项目（{_team.Goal}）。请先完成或用 close_project 收尾后再开启新项目。";
        }
        var slug = new string(projectId.Trim().ToLowerInvariant().Replace(' ', '-').Select(c =>
            char.IsLetterOrDigit(c) || c == '-' ? c : '-').ToArray()).Trim('-');
        if (slug.Length < 2)
        {
            return "projectId 无效（至少 2 个有效字符）";
        }
        var root = Path.Combine(_projectsRoot, $"{DateTime.Now:yyyyMMdd-HHmmss}-{slug}");
        _team = new TeamManager(root, goal, m => _notify(m));
        return $"✔ 项目已开启：{root}\n目标：{goal}\n现在可以用 spawn_worker 派生工作 Agent。";
    }

    [Description("派生一个工作 Agent：为其分配专属工作区、角色与指令。派生前应已通过 ask_user 与用户确认派生方案。" +
        "capabilities 非空时（授予 shell/MCP）需要用户批准该次能力授予。" +
        "子代理拥有与主 Agent 相同的工具面（文件/记忆/清单/技能/ask_user/多媒体），其敏感操作运行中会升级给你经用户批准。")]
    public async Task<string> spawn_worker(
        [Description("工作 Agent 名（小写英文连字符，如 researcher-a）")] string name,
        [Description("角色定位，如：市场调研员")] string role,
        [Description("该 Agent 的详细工作指令：职责、产出要求、注意事项")] string instructions,
        [Description("授予的额外能力列表，可含 \"shell\"（执行命令）、\"mcp\"（全部已配置 MCP 服务器）、\"mcp:服务器名\"（指定服务器，可多个）。留空 = 无需批准。")] string[]? capabilities = null,
        CancellationToken cancellationToken = default)
    {
        if (_team is null)
        {
            return "尚未开启项目：请先 start_project。";
        }

        var (caps, capsError) = WorkerCaps.Parse(capabilities, _capabilityCeiling, _mcpServers);
        if (capsError is not null)
        {
            return $"派生被拒绝：{capsError}";
        }

        try
        {
            if (caps is { Any: true })
            {
                // 能力授予需用户批准（完全访问模式自动通过；后台场景弹气泡快捷卡并响提示音）
                var grantJson = JsonSerializer.Serialize(new
                {
                    name = name.Trim(),
                    capabilities = caps.Describe(),
                });
                var decision = await _interaction.GetApprovalAsync("spawn_worker", grantJson, cancellationToken);
                if (!decision.Approved)
                {
                    return $"派生「{name.Trim()}」被拒绝：{decision.Reason ?? "用户未批准能力授予"}。可去掉 capabilities 重新派生（无需批准）。";
                }
            }

            var workerName = name.Trim();
            var agent = _workerFactory(_team.ProjectRoot, workerName, role.Trim(), instructions.Trim(), caps);
            var workerDir = _team.EnsureWorkerDirectory(workerName);
            var (session, restored) = await WorkerRuntime.RestoreOrCreateSessionAsync(agent, workerDir);

            var runtime = new WorkerRuntime(workerName, workerDir, agent, session, caps)
            {
                OnEvent = _workerEvent,
                OnNotify = _notify,
                OnSteering = _steering,
                TakeInbox = () => _team.TakeMessages(workerName),
                TakeOrchestratorInbox = () => _team.TakeMessages("orchestrator"),
                CompactChars = _compactChars,
                Summarize = _summarize,
            };
            runtime.TaskRunner = (item, enriched, sess, ct) => new WorkerTaskRunner(
                workerName, caps, _approvalMode, _maxRounds,
                TimeSpan.FromSeconds(_taskTimeoutSeconds), _resultMaxChars,
                _interaction, _team.EscalationGate,
                pauseRequested: () => runtime.PauseRequested,
                onEvent: _workerEvent,
                onAudit: _team.Audit,
                restore: _restore)
                .RunAsync(enriched, agent, sess, ct);
            runtime.Start();

            _team.Register(new WorkerHandle
            {
                Name = workerName,
                Role = role.Trim(),
                WorkerDirectory = workerDir,
                Runtime = runtime,
                Caps = caps,
            });

            var granted = caps is { Any: true } ? $"\n已授予能力：{caps!.Describe()}（已记录审计日志）" : "";
            return $"✔ 已派生「{workerName}」（{role.Trim()}），工作区 workers/{workerName}/。" +
                $"{(restored ? "（已恢复上次会话上下文）" : "")}" +
                $"用 assign_task 分派任务（立即返回任务号、后台执行，可连续派发并行推进）。{granted}";
        }
        catch (Exception ex)
        {
            return $"派生失败：{ex.Message}";
        }
    }

    [Description("把一项具体任务分派给某个工作 Agent：立即返回任务号，子代理在后台执行（不阻塞你）。" +
        "任务应清晰、可独立完成；其产出在 workers/<名字>/ 或 shared/ 中。连续调用可为多个子代理并行派发；" +
        "随后用 wait_workers 等待完成、list_tasks 查看进度、project_report 汇总成果。")]
    public string assign_task(
        [Description("工作 Agent 名")] string workerName,
        [Description("要完成的任务描述，尽量具体（含期望产出与验收标准）")] string task)
    {
        var runtime = GetRuntime(workerName, out var err);
        if (runtime is null)
        {
            return err;
        }
        try
        {
            var id = runtime.Enqueue(task);
            return $"已排队任务 {id} 给「{workerName}」（状态 {runtime.State}）。后台执行中——可继续派发其他任务；用 wait_workers 等待完成。";
        }
        catch (InvalidOperationException ex)
        {
            return ex.Message;
        }
    }

    [Description("等待全部或指定工作 Agent 完成当前队列（阻塞直到完成/超时/被打断）。收到用户新指令时会提前返回（后台任务继续执行）。" +
        "返回各 worker 最近任务的结果摘要与结果文件位置。")]
    public async Task<string> wait_workers(
        [Description("要等待的工作 Agent 名，多个用逗号分隔；留空等待全部")] string? workers = null,
        [Description("最长等待秒数，留空为一直等待（可被用户新指令打断）")] int? timeoutSeconds = null,
        CancellationToken cancellationToken = default)
    {
        if (_team is null)
        {
            return "尚未开启项目。";
        }
        var names = (workers ?? "").Split([',', '，', ' ', '\n', ';', '；'],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        if (names.Count == 0)
        {
            names = _team.WorkerNames.ToList();
        }
        if (names.Count == 0)
        {
            return "尚无工作 Agent。";
        }
        var deadline = timeoutSeconds is > 0 ? DateTime.UtcNow.AddSeconds(timeoutSeconds.Value) : (DateTime?)null;
        while (true)
        {
            if (_hasPendingSteering())
            {
                return "等待被打断（收到用户新指令）：后台任务继续执行，请先回应新指令，稍后用 list_tasks 查看进度。";
            }
            cancellationToken.ThrowIfCancellationRequested();
            var pending = names.Where(n => _team.GetWorker(n)?.Runtime.IsActive == true).ToList();
            if (pending.Count == 0)
            {
                return BuildCompletionSummary(names);
            }
            if (deadline is { } d && DateTime.UtcNow > d)
            {
                return $"等待超时，仍在进行：{string.Join("、", pending)}。可用 list_tasks 查看进度后再等待。";
            }
            await Task.Delay(1000, cancellationToken);
        }
    }

    [Description("查看某个或全部工作 Agent 的任务队列与历史（状态、任务号、结果文件位置）。")]
    public string list_tasks([Description("工作 Agent 名，留空查看全部")] string? workerName = null)
    {
        if (_team is null)
        {
            return "尚未开启项目。接到复杂目标时可先 start_project 并派生团队。";
        }
        var sb = new StringBuilder($"项目目标：{_team.Goal}\n");
        var names = workerName is null ? _team.WorkerNames : [workerName];
        foreach (var n in names)
        {
            var rt = _team.GetWorker(n)?.Runtime;
            if (rt is null)
            {
                sb.AppendLine($"- {n}：不存在。现有：{string.Join("、", _team.WorkerNames)}");
                continue;
            }
            sb.AppendLine($"- {n}（{_team.GetWorker(n)!.Role}）：状态 {StateText(rt.State)}，排队 {rt.QueuedCount} 项");
            foreach (var rec in rt.History.TakeLast(5))
            {
                sb.AppendLine($"  · {rec.Id} [{StateText(rec.State)}] {Truncate(rec.Description, 60)}" +
                    (rec.ResultFile is null ? "" : $" → workers/{n}/{rec.ResultFile}"));
            }
        }
        return sb.ToString();
    }

    [Description("暂停某个工作 Agent：正在执行的任务将在下一个检查点收尾（部分成果保留），其后任务冻结。resume_worker 恢复。")]
    public string pause_worker([Description("工作 Agent 名")] string workerName)
    {
        var runtime = GetRuntime(workerName, out var err);
        if (runtime is null)
        {
            return err;
        }
        if (runtime.State == WorkerState.Stopped)
        {
            return $"「{workerName}」已停止，无需暂停。";
        }
        runtime.Pause();
        return $"已请求暂停「{workerName}」：正在执行的任务将在检查点收尾（部分成果保留），队列冻结；resume_worker 恢复。";
    }

    [Description("恢复某个被暂停的工作 Agent，其队列继续执行。")]
    public string resume_worker([Description("工作 Agent 名")] string workerName)
    {
        var runtime = GetRuntime(workerName, out var err);
        if (runtime is null)
        {
            return err;
        }
        if (runtime.State != WorkerState.Paused)
        {
            return $"「{workerName}」不在暂停状态（当前 {StateText(runtime.State)}）。";
        }
        runtime.Resume();
        return $"已恢复「{workerName}」。";
    }

    [Description("停止某个工作 Agent：取消当前任务、清空其队列、会话落盘（工作区文件保留，可重新 spawn 同名 worker 恢复会话）。")]
    public async Task<string> stop_worker(
        [Description("工作 Agent 名")] string workerName,
        CancellationToken cancellationToken = default)
    {
        var runtime = GetRuntime(workerName, out var err);
        if (runtime is null)
        {
            return err;
        }
        await runtime.StopAsync();
        return $"已停止「{workerName}」：当前任务取消、队列清空、会话已落盘。工作区文件保留。";
    }

    [Description("收尾当前项目：停止全部工作 Agent 并落盘会话，生成收尾摘要 project-final.md。之后可开启新项目。")]
    public async Task<string> close_project(CancellationToken cancellationToken = default)
    {
        if (_team is null)
        {
            return "尚未开启项目。";
        }
        var root = _team.ProjectRoot;
        await _team.CloseProjectAsync();
        _team = null;
        return $"✔ 项目已收尾：全部子代理停止并落盘，收尾摘要见 {root} 的 project-final.md。可开启新项目。";
    }

    [Description("汇总当前项目全部工作 Agent 的已完成任务成果（一份精炼报告，避免逐个读取结果文件）。")]
    public string project_report()
    {
        if (_team is null)
        {
            return "尚未开启项目。";
        }
        var sb = new StringBuilder($"# 项目报告\n目标：{_team.Goal}\n");
        foreach (var n in _team.WorkerNames)
        {
            var handle = _team.GetWorker(n)!;
            var rt = handle.Runtime;
            sb.AppendLine($"\n## {n}（{handle.Role}）");
            foreach (var rec in rt.History.Where(r => r.State is WorkerTaskState.Done or WorkerTaskState.Partial))
            {
                sb.AppendLine($"### {rec.Id} [{StateText(rec.State)}] {rec.Description}");
                if (rec.ResultFile is not null)
                {
                    var full = Path.Combine(rt.WorkerDir, rec.ResultFile);
                    if (File.Exists(full))
                    {
                        try
                        {
                            sb.AppendLine(Truncate(StripResultHeader(File.ReadAllText(full)), 1200));
                        }
                        catch { }
                    }
                }
            }
        }
        return Truncate(sb.ToString(), 8000);
    }

    [Description("向某个工作 Agent 发送实时消息（补充信息、变更要求、成员间协作）：排队到其当前任务之后处理，处理结果会以通知形式回给你。")]
    public string send_to_worker(
        [Description("目标工作 Agent 名")] string workerName,
        [Description("消息内容")] string message)
    {
        var runtime = GetRuntime(workerName, out var err);
        if (runtime is null)
        {
            return err;
        }
        try
        {
            var id = runtime.Enqueue($"[来自协调者的消息] {message}");
            return $"已送达「{workerName}」（任务 {id}，在其当前任务完成后处理）。处理结果会以通知形式返回。";
        }
        catch (InvalidOperationException ex)
        {
            return ex.Message;
        }
    }

    [Description("向所有工作 Agent 广播同一条消息（如目标变更、新的共享资料位置）：各成员在当前任务后处理。")]
    public string broadcast_to_workers(
        [Description("广播内容")] string message)
    {
        if (_team is null || _team.WorkerNames.Count == 0)
        {
            return "尚未开启项目或尚无工作 Agent。";
        }
        var ids = new List<string>();
        foreach (var name in _team.WorkerNames)
        {
            var rt = _team.GetWorker(name)!.Runtime;
            try
            {
                ids.Add(rt.Enqueue($"[广播] {message}"));
            }
            catch (InvalidOperationException)
            {
                // 已停止的 worker 跳过
            }
        }
        return $"已广播给 {ids.Count} 个成员（任务 {string.Join("、", ids)}）。";
    }

    [Description("查看当前项目的团队成员与状态。")]
    public string list_workers()
    {
        if (_team is null)
        {
            return "尚未开启项目。接到复杂目标时可先 start_project 并派生团队。";
        }
        var sb = new StringBuilder($"项目目标：{_team.Goal}\n项目目录：{_team.ProjectRoot}\n成员：");
        foreach (var name in _team.WorkerNames)
        {
            var w = _team.GetWorker(name)!;
            sb.Append($"\n- {name}（{w.Role}）状态 {StateText(w.Runtime.State)}，历史任务 {w.Runtime.History.Count} 项");
            if (w.Caps is { Any: true })
            {
                sb.Append($"｜能力：{w.Caps.Describe()}");
            }
        }
        return sb.ToString();
    }

    [Description("读取共享区文件清单或指定文件内容（shared/ 为团队共享交付区）。path 留空列出清单。")]
    public string read_shared([Description("相对 shared/ 的文件路径，留空列目录")] string? path = null)
    {
        if (_team is null)
        {
            return "尚未开启项目。";
        }
        var shared = _team.SharedDir;
        if (string.IsNullOrWhiteSpace(path))
        {
            var files = Directory.EnumerateFiles(shared, "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(shared, f)).ToList();
            return files.Count == 0 ? "（shared/ 为空）" : "shared/ 文件：\n" + string.Join("\n", files);
        }
        var full = Path.GetFullPath(Path.Combine(shared, path));
        if (!full.StartsWith(Path.GetFullPath(shared), StringComparison.Ordinal) || !File.Exists(full))
        {
            return $"文件不存在：{path}";
        }
        return File.ReadAllText(full);
    }

    private WorkerRuntime? GetRuntime(string workerName, out string error)
    {
        error = "";
        if (_team is null)
        {
            error = "尚未开启项目：请先 start_project。";
            return null;
        }
        var worker = _team.GetWorker(workerName.Trim());
        if (worker is null)
        {
            error = $"工作 Agent {workerName} 不存在。现有：{string.Join("、", _team.WorkerNames)}";
            return null;
        }
        return worker.Runtime;
    }

    private string BuildCompletionSummary(List<string> names)
    {
        var sb = new StringBuilder("【全部等待的成员已完成】\n");
        foreach (var n in names)
        {
            var rt = _team!.GetWorker(n)?.Runtime;
            if (rt is null)
            {
                continue;
            }
            var last = rt.History.LastOrDefault();
            if (last is null)
            {
                sb.AppendLine($"- {n}：无任务记录");
                continue;
            }
            sb.AppendLine($"- {n}：最近任务 {last.Id} [{StateText(last.State)}]");
            if (last.ResultFile is not null)
            {
                var full = Path.Combine(rt.WorkerDir, last.ResultFile);
                if (File.Exists(full))
                {
                    try
                    {
                        sb.AppendLine("  " + Truncate(StripResultHeader(File.ReadAllText(full)), 500).Replace("\n", "\n  "));
                    }
                    catch { }
                }
            }
        }
        return sb.ToString();
    }

    /// <summary>去掉结果文件的 markdown 头部（标题/任务/状态/时间四行 + 空行）。</summary>
    private static string StripResultHeader(string text)
    {
        var lines = text.Split('\n');
        var sb = new StringBuilder();
        var inBody = false;
        foreach (var line in lines)
        {
            if (!inBody && line.StartsWith("- ", StringComparison.Ordinal))
            {
                continue;   // 头部键值行
            }
            if (!inBody && line.StartsWith("# ", StringComparison.Ordinal))
            {
                continue;   // 标题行
            }
            if (!inBody && line.Trim().Length == 0)
            {
                continue;
            }
            inBody = true;
            sb.AppendLine(line);
        }
        return sb.ToString();
    }

    private static string StateText(WorkerState s) => s switch
    {
        WorkerState.Idle => "空闲",
        WorkerState.Queued => "排队中",
        WorkerState.Running => "执行中",
        WorkerState.Paused => "已暂停",
        WorkerState.Stopped => "已停止",
        _ => s.ToString(),
    };

    private static string StateText(WorkerTaskState s) => s switch
    {
        WorkerTaskState.Queued => "排队",
        WorkerTaskState.Running => "进行中",
        WorkerTaskState.Done => "完成",
        WorkerTaskState.Partial => "部分完成",
        WorkerTaskState.Failed => "失败",
        WorkerTaskState.Cancelled => "已取消",
        _ => s.ToString(),
    };

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}
