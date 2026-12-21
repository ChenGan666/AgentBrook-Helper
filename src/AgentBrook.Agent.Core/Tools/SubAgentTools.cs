using System.ComponentModel;
using System.Text.Json;
using AgentBrook.Agent.Configuration;
using AgentBrook.Agent.Infrastructure;
using AgentBrook.Agent.Mcp;
using AgentBrook.Agent.Team;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace AgentBrook.Agent.Tools;

/// <summary>
/// 轻量子 Agent 委派：把一个复杂子任务交给独立的临时 Agent 执行，
/// 中间工具输出隔离在子 Agent 上下文里，只有最终结论回到主对话——
/// 这是控制主 Agent 上下文膨胀的主要手段（参考 Claude Code 的 subagent 模式）。
/// <para>
/// 工具面（doc/Capability/01 §9.2）：默认是文件四件套 + 任务清单（+ 多媒体生成），没有需要审批的工具。
/// 需要执行命令或调用 MCP 的子任务在 capabilities 里申请：经用户批准后授予 shell（按 RequireApprovalTools
/// 名单包审批，命令记入 delegate/&lt;目录&gt;/audit.log）或白名单内的 MCP。运行循环用 WorkerTaskRunner——
/// 审批环、超时、轮次上限、过程事件与结果定稿都是现成的。
/// </para>
/// </summary>
public sealed class SubAgentTools
{
    private readonly string _workspaceRoot;
    private readonly Func<(string Model, IChatClient Client)> _resolveClient;
    private readonly MediaGenerateTools? _mediaTools;
    private readonly Func<string, string>? _restore;
    private readonly Action<BrookEvent>? _onEvent;   // 子代理过程事件（宿主执行面板展示，Worker="delegate"）
    private readonly AppConfig _config;
    private readonly IBrookInteraction _interaction;
    private readonly List<McpConnection> _mcpConnections;
    private readonly List<string> _mcpServers;
    private int _running;

    private const int MaxResultChars = 8_000;

    /// <summary>单次委派的总时限（测试可调短）。</summary>
    internal TimeSpan DelegateTimeout { get; init; } = TimeSpan.FromMinutes(8);

    public SubAgentTools(string workspaceRoot, Func<(string Model, IChatClient Client)> resolveClient,
        MediaGenerateTools? mediaTools = null, Func<string, string>? restore = null,
        Action<BrookEvent>? onEvent = null,
        AppConfig? config = null, IBrookInteraction? interaction = null,
        IReadOnlyList<McpConnection>? mcpConnections = null)
    {
        _workspaceRoot = workspaceRoot;
        _resolveClient = resolveClient;
        _mediaTools = mediaTools;
        _restore = restore;
        _onEvent = onEvent;
        _config = config ?? new AppConfig();
        _interaction = interaction ?? new UnattendedInteraction();
        _mcpConnections = [.. mcpConnections ?? []];
        _mcpServers = [.. _config.MCP.Servers.Select(s => s.Name)];
    }

    /// <summary>没有宿主交互时的行为：一律拒绝（委派能力不能在无人值守时被自授）。</summary>
    private sealed class UnattendedInteraction : IBrookInteraction
    {
        public Task<ApprovalDecision> GetApprovalAsync(string toolName, string? argumentsJson, CancellationToken cancellationToken = default) =>
            Task.FromResult(ApprovalDecision.Reject("当前运行环境没有交互通道，无法批准"));

        public Task<string> AskUserAsync(string question, string? choices, CancellationToken cancellationToken = default) =>
            Task.FromResult("当前运行环境没有交互通道，无法回答。");
    }

    [Description("把一个复杂子任务委派给子Agent独立完成（文献调研、多文件梳理、长报告撰写、批量整理等）。" +
        "子Agent拥有工作区文件读写工具与任务清单，中间过程不占用主对话上下文，只把最终结论返回。" +
        "任务描述要自包含：目标、背景事实、期望产出（写到哪里）、验收标准。" +
        "子任务需要执行命令时在 capabilities 里申请 [\"shell\"]（会先请用户批准）；需要 MCP 工具时申请 \"mcp\" 或 \"mcp:服务器名\"。" +
        "简单直接的任务（一两个工具调用就能完成）不要委派，自己做更快。")]
    public async Task<string> delegate_task(
        [Description("完整的任务描述（自包含，子Agent看不到主对话历史）")] string task,
        [Description("建议产出文件写到 delegate/ 下的哪个子目录（留空自动分配）")] string? outputDir = null,
        [Description("要授予子Agent的额外能力，可含 \"shell\"、\"mcp\"、\"mcp:服务器名\"。留空 = 只有文件工具，无需用户批准。")] string[]? capabilities = null,
        CancellationToken cancellationToken = default)
    {
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
        {
            return "已有一个子Agent在执行中，请等它完成后再委派下一个。";
        }
        try
        {
            // 能力解析：与 spawn_worker 同一套规则与天花板。超出天花板直接拒绝，不去打扰用户
            var (caps, capsError) = WorkerCaps.Parse(capabilities, _config.Agent.WorkerCapabilityCeiling, _mcpServers);
            if (capsError is not null)
            {
                return $"未委派：{capsError}。可以去掉这项能力重新委派（子Agent仍有工作区文件工具）。";
            }

            if (caps is { Any: true })
            {
                // 能力授予需用户批准（完全访问模式自动通过），与 spawn_worker 的做法一致
                var grantJson = JsonSerializer.Serialize(new { task, capabilities = caps.Describe() });
                var decision = await _interaction.GetApprovalAsync("delegate_task", grantJson, cancellationToken);
                if (!decision.Approved)
                {
                    return $"未委派：用户没有批准向子Agent授予 {caps.Describe()}"
                           + (string.IsNullOrWhiteSpace(decision.Reason) ? "" : $"（{decision.Reason}）")
                           + "。可以去掉 capabilities 重新委派（子Agent只有文件工具），或换一种不需要这些能力的做法。";
                }
            }

            var slug = Slugify(outputDir) ?? $"task-{DateTime.Now:HHmmss}";
            var dirName = $"{DateTime.Now:yyyyMMdd}-{slug}";
            var scratch = Path.Combine(_workspaceRoot, "delegate", dirName);
            Directory.CreateDirectory(scratch);
            var auditFile = Path.Combine(scratch, "audit.log");
            void Audit(string line)
            {
                try
                {
                    File.AppendAllText(auditFile, $"{DateTime.Now:HH:mm:ss} {line}\n");
                }
                catch
                {
                }
            }

            var (model, client) = _resolveClient();
            var agent = CreateDelegateAgent(client, caps, Audit);

            var prompt = $"""
                {task}

                # 工作环境
                - 你的产出目录：delegate/{dirName}/（相对工作区根，你的文件工具以工作区为沙箱）。
                - 过程文件与草稿写在产出目录；最终结论直接写在回复里。
                - 只依据工具返回的真实内容工作，不要编造；拿不到的信息如实说明。

                # 输出要求
                完成后输出精炼的最终结论（不要复述过程）：核心结果、关键数据/文件位置、未尽事项。控制在 {MaxResultChars / 2} 字符以内。
                """;

            // 审批环 / 超时 / 轮次上限 / 过程事件 / 结果定稿都在 WorkerTaskRunner 里（与项目团队的 worker 同一套）
            var runner = new WorkerTaskRunner("delegate", caps, _config.Agent.WorkerApprovalMode,
                _config.Agent.WorkerMaxRounds, DelegateTimeout, MaxResultChars,
                _interaction, new SemaphoreSlim(1, 1),
                onEvent: _onEvent,
                onAudit: Audit,
                restore: _restore);
            var session = await agent.CreateSessionAsync(cancellationToken);
            var result = await runner.RunAsync(prompt, agent, session, cancellationToken);

            var answer = (result.Completed ? result.Text : Finalize(result.Text)) ?? "";
            if (string.IsNullOrWhiteSpace(answer))
            {
                answer = "（子Agent没有留下文字结论；它已写入产出目录的文件保留在 delegate/" + dirName + "/。）";
            }
            return result.Completed
                ? $"【子Agent（{model}）完成】\n{answer}"
                : $"【子Agent（{model}）未完成：{result.Note}】\n以下是它已完成的部分：\n{answer}";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;   // 主回合被打断，向调用方传播取消
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return $"子Agent执行失败：{ex.Message}";
        }
        finally
        {
            Interlocked.Exchange(ref _running, 0);
        }
    }

    /// <summary>部分结果同样要还原脱敏标记并限长：它会回注主回合。</summary>
    private string Finalize(string? raw)
    {
        var text = _restore?.Invoke(raw ?? "") ?? (raw ?? "");
        return Infrastructure.OutputTruncator.HeadTail(text, MaxResultChars, headRatio: 0.6,
            errorBoost: false, hint: "；完整产出见其产出目录");
    }

    /// <summary>
    /// 委派 Agent：极简指令 + 文件四件套 + 任务清单（+ 多媒体生成），上下文从零开始；
    /// 按 caps 追加 shell / 白名单 MCP。RequireApprovalTools 名单里的工具包审批——
    /// 不请求能力时工具面里没有需要审批的工具。
    /// </summary>
    private ChatClientAgent CreateDelegateAgent(IChatClient client, WorkerCaps? caps, Action<string> audit)
    {
        var workspace = new Workspace(_workspaceRoot);
        var fileTools = new FileTools(workspace, _config.Agent.MaxToolOutputChars);
        var todoTools = new TodoTools();
        var tools = new List<AITool>
        {
            AIFunctionFactory.Create(fileTools.list_dir),
            AIFunctionFactory.Create(fileTools.read_file),
            AIFunctionFactory.Create(fileTools.write_file),
            AIFunctionFactory.Create(fileTools.append_file),
            AIFunctionFactory.Create(todoTools.todo_write),
            AIFunctionFactory.Create(todoTools.todo_list),
        };
        // 媒体生成能力：主 Agent 已在任务描述中写明获授权的模型名（model 参数），
        // 子 Agent 直接按指定模型调用，无需再次确认
        if (_mediaTools is not null)
        {
            tools.Add(AIFunctionFactory.Create(_mediaTools.media_generate));
        }

        var extra = "";
        if (caps is { Shell: true })
        {
            // shell 的工作目录与文件沙箱同为工作区根；所有命令记入本次委派的审计日志
            var shell = new ShellTools(workspace, _config.Agent.ShellTimeoutSeconds, _config.Agent.MaxToolOutputChars,
                cmd => audit($"[delegate] 命令：{cmd}")) { Observer = _interaction as ICommandObserver };
            tools.Add(AIFunctionFactory.Create(shell.run_command));
            extra += "\n- 你拥有 shell 工具（run_command，工作目录 = 工作区根）：可执行构建、查询、脚本等命令。所有命令会记入审计日志，破坏性操作务必谨慎。";
        }
        if (caps is { McpServers.Count: > 0 })
        {
            // 委派作用域 MCP：共享主连接，只放行被授权的服务器
            var mcp = new Mcp.McpGateTools(_mcpConnections, _config.Agent.MaxToolOutputChars, caps.McpServers);
            tools.Add(AIFunctionFactory.Create(mcp.mcp_call));
            tools.Add(AIFunctionFactory.Create(mcp.mcp_tool_help));
            extra += "\n- 你可以使用被授权的 MCP 服务器上的工具（mcp_tool_help 查参数、mcp_call 调用）：" + caps.Describe();
        }

        // 敏感工具升级审批包装：与主 Agent 同一名单（RequireApprovalTools），
        // 调用时挂起 → WorkerTaskRunner 审批环 → WorkerApprovalRouter → 用户批准
        var approvalSet = _config.Agent.RequireApprovalTools.ToHashSet(StringComparer.Ordinal);
        var wrapped = tools.Select(t =>
            t is AIFunction f && approvalSet.Contains(f.Name) ? (AITool)new ApprovalRequiredAIFunction(f) : t).ToList();

        var options = new ChatOptions
        {
            Instructions = """
                你是被主Agent委派的子Agent，独立完成一个明确的子任务。工作准则：
                1. 直接动手，用工具查证真实内容；不要寒暄。
                2. 过程产出写入指定产出目录；引用数据要注明来源文件。
                3. 只输出最终结论：结果、关键数据、文件位置、未尽事项。
                4. 若任务含媒体生成环节：用 media_generate，model 参数严格按任务描述中指定的模型名填写，不得自行更换。
                5. 需要用户批准的操作（如 shell 命令）会自动升级给用户，获批后才执行；被拒绝就换方案，不要重复请求已被拒绝的同一操作。
                """ + extra,
            Tools = wrapped,
        };
        return new ChatClientAgent(client, new ChatClientAgentOptions
        {
            Id = "brook-delegate",
            Name = "brook-delegate",
            Description = "临时子Agent：独立完成委派任务",
            ChatOptions = options,
        });
    }

    private static string? Slugify(string? name)
    {
        var slug = new string((name ?? "").Trim().ToLowerInvariant()
            .Select(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '-').ToArray()).Trim('-');
        return slug.Length >= 2 ? slug : null;
    }
}
