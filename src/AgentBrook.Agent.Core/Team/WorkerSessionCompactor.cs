using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace AgentBrook.Agent.Team;

/// <summary>
/// worker 会话压缩器（doc/Team/01 §7.5）：会话字符量超过阈值时，
/// 从最早端按 user 消息边界裁剪对话块（保留最近 2 条 + 头部摘要），
/// 被裁内容经轻量模型浓缩为「前情摘要」注入会话头——跨任务长项目不再无限膨胀。
/// 仅在任务边界调用（全部审批已闭环）；裁剪后清理孤儿审批请求，防止续跑报错。
/// </summary>
public static class WorkerSessionCompactor
{
    private const string SummaryTag = "【前情摘要】（更早的工作记录已压缩为以下要点）";
    private const int SummaryMaxChars = 800;

    public static async Task<bool> CompactIfNeededAsync(
        AIAgent agent, AgentSession session, long thresholdChars,
        Func<string, CancellationToken, Task<string?>> summarize,
        Action<string>? notify = null)
    {
        try
        {
            if (!session.TryGetInMemoryChatHistory(out var history, null, null) || history is null || history.Count < 4)
            {
                return false;
            }
            var totalChars = history.Sum(CharsOf);
            if (totalChars <= thresholdChars)
            {
                return false;
            }

            // 从最早端裁剪，直到剩余量落在阈值六成内（在 user 消息边界切，保证结构完整）
            long kept = 0;
            var start = history.Count;
            for (var i = history.Count - 1; i >= 0; i--)
            {
                kept += CharsOf(history[i]);
                start = i;
                if (kept >= thresholdChars * 6 / 10 && history[i].Role == ChatRole.User)
                {
                    break;
                }
            }
            start = Math.Min(start, history.Count - 2);   // 至少保留最近 2 条
            if (start > 0 && IsSummaryMessage(history[0]))
            {
                start = Math.Max(start, 1);   // 摘要消息永远保留在头部
            }
            if (start <= 0)
            {
                return false;
            }

            var dropped = BuildTranscript(history, start);
            history.RemoveRange(0, start);
            SanitizeOrphanApprovals(history);

            var summary = await summarize(dropped, CancellationToken.None);
            if (!string.IsNullOrWhiteSpace(summary))
            {
                history.Insert(0, new ChatMessage(ChatRole.System, SummaryTag + "\n" + summary.Trim()));
            }
            session.SetInMemoryChatHistory(history, null, null);
            notify?.Invoke($"会话已压缩：{start} 条早期记录浓缩为摘要");
            return true;
        }
        catch
        {
            return false;   // 压缩失败不影响任务执行
        }
    }

    /// <summary>同 BrookAgent 的裁剪原则：按内容类型精确计量字符数（工具内容 ToString 近乎为空）。</summary>
    private static long CharsOf(ChatMessage m)
    {
        long n = m.Text?.Length ?? 0;
        foreach (var c in m.Contents)
        {
            n += c switch
            {
                TextContent t => t.Text?.Length ?? 0,
                FunctionCallContent f => (f.Name?.Length ?? 0) + (f.Arguments?.Count ?? 0) * 16,
                FunctionResultContent r => r.Result?.ToString()?.Length ?? 0,
                _ => 32,
            };
        }
        return n;
    }

    private static bool IsSummaryMessage(ChatMessage m) =>
        m.Role == ChatRole.System && m.Text?.Contains(SummaryTag, StringComparison.Ordinal) == true;

    private static string BuildTranscript(List<ChatMessage> history, int end)
    {
        var sb = new System.Text.StringBuilder();
        for (var i = 0; i < end && i < history.Count; i++)
        {
            var m = history[i];
            var prefix = m.Role == ChatRole.User ? "用户" : m.Role == ChatRole.Assistant ? "助手" : "系统";
            sb.AppendLine($"[{prefix}] {m.Text}");
            foreach (var c in m.Contents)
            {
                if (c is FunctionCallContent f)
                {
                    sb.AppendLine($"[工具调用 {f.Name}]");
                }
                else if (c is FunctionResultContent r)
                {
                    var t = r.Result?.ToString();
                    if (!string.IsNullOrEmpty(t))
                    {
                        sb.AppendLine($"[工具结果] {Truncate(t, 400)}");
                    }
                }
            }
        }
        return sb.ToString();
    }

    /// <summary>清理无应答的孤儿审批请求（防 MAF 续跑报"no matching ToolApprovalResponseContent"）。</summary>
    private static void SanitizeOrphanApprovals(List<ChatMessage> history)
    {
        var answered = new HashSet<string>(StringComparer.Ordinal);
        foreach (var msg in history)
        {
            foreach (var content in msg.Contents)
            {
                if (content is ToolApprovalResponseContent { ToolCall.CallId: { } rid } && !string.IsNullOrEmpty(rid))
                {
                    answered.Add(rid);
                }
            }
        }
        var removed = false;
        foreach (var msg in history)
        {
            for (var i = msg.Contents.Count - 1; i >= 0; i--)
            {
                if (msg.Contents[i] is ToolApprovalRequestContent { ToolCall.CallId: { } cid }
                    && !string.IsNullOrEmpty(cid)
                    && !answered.Contains(cid))
                {
                    msg.Contents.RemoveAt(i);
                    removed = true;
                }
            }
        }
        _ = removed;
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}
