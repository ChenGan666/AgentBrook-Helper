namespace AgentBrook.Agent.Team;

/// <summary>
/// 子代理升级审批的判断层（doc/Team/01 §5）：
/// ① 能力天花板/白名单硬校验 → ② 本任务已批缓存 → ③ 本任务拒绝缓存 → ④ WorkerApprovalMode=deny fail-closed
/// → ⑤ 经主 Agent 的 IBrookInteraction 通道逐次询问用户（带子代理署名；项目级信号量串行化，防宿主单槽审批互踩）。
/// 会话级"完全访问"由宿主交互实现内部生效（FullAccess 自动批准）。
/// </summary>
public sealed class WorkerApprovalRouter
{
    private readonly string _workerName;
    private readonly WorkerCaps? _caps;
    private readonly string _mode;
    private readonly IBrookInteraction _interaction;
    private readonly SemaphoreSlim _escalationGate;
    private readonly HashSet<string> _approved = new(StringComparer.Ordinal);
    private readonly HashSet<string> _denied = new(StringComparer.Ordinal);

    public WorkerApprovalRouter(string workerName, WorkerCaps? caps, string mode,
        IBrookInteraction interaction, SemaphoreSlim escalationGate)
    {
        _workerName = workerName;
        _caps = caps;
        _mode = mode;
        _interaction = interaction;
        _escalationGate = escalationGate;
    }

    public async Task<ApprovalDecision> DecideAsync(string toolName, string? argsJson, CancellationToken cancellationToken)
    {
        // ① 能力天花板硬校验（防御：未授予能力的工具本不该在其工具面中）
        if (toolName == "run_command" && _caps is not { Shell: true })
        {
            return ApprovalDecision.Reject("该子代理未被授予 shell 能力（spawn 时需批准 capabilities）");
        }
        if (toolName.StartsWith("mcp_", StringComparison.Ordinal) && _caps is not { McpServers.Count: > 0 })
        {
            return ApprovalDecision.Reject("该子代理未被授予 MCP 能力");
        }

        // ②③ 本任务内的批准/拒绝缓存（同 name|args 自动续批；拒绝过不再自动批）
        var key = $"{toolName}|{argsJson ?? ""}";
        if (_approved.Contains(key))
        {
            return ApprovalDecision.Approve();
        }
        if (_denied.Contains(key))
        {
            return ApprovalDecision.Reject("该操作在本任务中已被用户拒绝过");
        }

        // ④ deny 模式：fail-closed
        if (string.Equals(_mode, "deny", StringComparison.OrdinalIgnoreCase))
        {
            return ApprovalDecision.Reject("当前 WorkerApprovalMode=deny，子代理敏感操作一律拒绝");
        }

        // ⑤ 经主 Agent 交互通道逐次询问（带署名；宿主审批 TCS 单槽 → 项目级信号量串行化）
        await _escalationGate.WaitAsync(cancellationToken);
        try
        {
            var decision = await _interaction.GetApprovalAsync(
                $"worker/{_workerName}/{toolName}", argsJson, cancellationToken);
            if (decision.Approved)
            {
                _approved.Add(key);
            }
            else
            {
                _denied.Add(key);
            }
            return decision;
        }
        finally
        {
            _escalationGate.Release();
        }
    }
}
