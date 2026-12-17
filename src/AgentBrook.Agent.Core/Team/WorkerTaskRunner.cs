using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace AgentBrook.Agent.Team;

/// <summary>
/// worker 单任务的迷你审批环（镜像宿主 GroupAutoTalkProcessor 的成熟模板）：
/// 轮次上限 + 任务超时 + CallId 去重 + WorkerApprovalRouter 判断链 + CreateResponse 续跑。
/// 暂停为检查点式：每轮结束检查 pauseRequested，以部分结果收尾。
/// 内部工具调用以 WorkerToolStarted/Completed 事件外发（宿主执行面板展示，doc/Team/01 §8）。
/// </summary>
public sealed class WorkerTaskRunner
{
    private readonly string _workerName;
    private readonly WorkerCaps? _caps;
    private readonly string _approvalMode;
    private readonly int _maxRounds;
    private readonly TimeSpan _timeout;
    private readonly int _maxResultChars;
    private readonly IBrookInteraction _interaction;
    private readonly SemaphoreSlim _escalationGate;
    private readonly Func<bool>? _pauseRequested;
    private readonly Action<BrookEvent>? _onEvent;
    private readonly Action<string>? _onAudit;
    private readonly Func<string, string>? _restore;

    public WorkerTaskRunner(string workerName, WorkerCaps? caps, string approvalMode,
        int maxRounds, TimeSpan timeout, int maxResultChars,
        IBrookInteraction interaction, SemaphoreSlim escalationGate,
        Func<bool>? pauseRequested = null,
        Action<BrookEvent>? onEvent = null,
        Action<string>? onAudit = null,
        Func<string, string>? restore = null)
    {
        _workerName = workerName;
        _caps = caps;
        _approvalMode = approvalMode;
        _maxRounds = maxRounds;
        _timeout = timeout;
        _maxResultChars = maxResultChars;
        _interaction = interaction;
        _escalationGate = escalationGate;
        _pauseRequested = pauseRequested;
        _onEvent = onEvent;
        _onAudit = onAudit;
        _restore = restore;
    }

    public async Task<WorkerRunResult> RunAsync(
        string task, AIAgent agent, AgentSession session, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_timeout);
        var router = new WorkerApprovalRouter(_workerName, _caps, _approvalMode, _interaction, _escalationGate);

        List<ChatMessage>? followUp = null;
        var answer = "";
        var round = 0;
        try
        {
            while (round++ < _maxRounds)
            {
                Infrastructure.ToolCallHistoryRepair.Repair(session);   // 清理上一轮未配对的工具调用，防 400
                var approvals = new List<ToolApprovalRequestContent>();
                var seenApprovalIds = new HashSet<string>(StringComparer.Ordinal);
                var callNames = new Dictionary<string, string>();
                var updates = followUp is null
                    ? agent.RunStreamingAsync([new ChatMessage(ChatRole.User, task)], session,
                        new ChatClientAgentRunOptions(new ChatOptions()), timeoutCts.Token)
                    : agent.RunStreamingAsync(followUp, session,
                        new ChatClientAgentRunOptions(new ChatOptions()), timeoutCts.Token);
                answer = "";
                await foreach (var update in updates.WithCancellation(timeoutCts.Token))
                {
                    foreach (var content in update.Contents)
                    {
                        if (content is FunctionCallContent call)
                        {
                            callNames[call.CallId] = call.Name;
                            var argsJson = call.Arguments is { Count: > 0 } a
                                ? JsonSerializer.Serialize(a)
                                : null;
                            _onEvent?.Invoke(new BrookEvent.WorkerToolStarted(_workerName, call.Name, argsJson));
                        }
                        else if (content is FunctionResultContent result)
                        {
                            var name = callNames.GetValueOrDefault(result.CallId, result.CallId);
                            var preview = result.Exception is not null
                                ? "错误：" + result.Exception.Message
                                : TruncateForPreview(result.Result?.ToString());
                            _onEvent?.Invoke(new BrookEvent.WorkerToolCompleted(_workerName, name, preview));
                        }
                        else if (content is ToolApprovalRequestContent approval
                                 && seenApprovalIds.Add(approval.ToolCall.CallId))
                        {
                            approvals.Add(approval);   // 流式更新可能重复上报，按 CallId 去重
                        }
                    }
                    if (!string.IsNullOrEmpty(update.Text))
                    {
                        answer += update.Text;
                    }
                }

                // 暂停检查点：主 Agent 请求暂停时以部分结果收尾
                if (_pauseRequested?.Invoke() == true)
                {
                    return WorkerRunResult.Partial(answer, "已按主 Agent 请求暂停（部分成果保留）");
                }

                if (approvals.Count == 0)
                {
                    return new WorkerRunResult(Finalize(answer), true, null);
                }

                followUp = [];
                foreach (var request in approvals)
                {
                    var call = request.ToolCall as FunctionCallContent;
                    var argsJson = call?.Arguments is { Count: > 0 } a
                        ? JsonSerializer.Serialize(a)
                        : null;
                    // 轨道状态：等待用户审批（宿主机器人芯片切"等待"眼睛）
                    _onEvent?.Invoke(new BrookEvent.WorkerStateChanged(_workerName, "Awaiting", call?.Name));
                    var decision = await router.DecideAsync(
                        call?.Name ?? request.ToolCall.CallId, argsJson, timeoutCts.Token);
                    _onAudit?.Invoke(
                        $"[{_workerName}] 工具 {call?.Name ?? "?"} 审批：{(decision.Approved ? "允许" : "拒绝")}" +
                        (decision.Reason is null ? "" : $"（{decision.Reason}）"));
                    followUp.Add(new ChatMessage(ChatRole.User,
                        [request.CreateResponse(decision.Approved, decision.Reason)]));
                }
                // 审批处理完毕回到执行态（轨道眼睛复位）
                _onEvent?.Invoke(new BrookEvent.WorkerStateChanged(_workerName, "Running", null));
            }
            return WorkerRunResult.Partial(answer, $"达到最大审批轮数（{_maxRounds}），强制收尾");
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return WorkerRunResult.Partial(answer, "任务超时，已按部分结果收尾");
        }
        // 外部取消（stop_worker 等）：向上传播，由 WorkerRuntime 记录取消状态
    }

    private string Finalize(string raw)
    {
        var text = _restore?.Invoke(raw) ?? raw;   // 脱敏标记还原（结果会回注主回合）
        // 保头保尾（结论与未尽事项在末尾），不做诊断补采
        return Infrastructure.OutputTruncator.HeadTail(text, _maxResultChars, headRatio: 0.6,
            errorBoost: false, hint: "；完整成果见其工作目录");
    }

    private static string TruncateForPreview(string? s, int max = 200)
    {
        var t = s ?? "";
        return t.Length <= max ? t : t[..max] + "…";
    }
}
