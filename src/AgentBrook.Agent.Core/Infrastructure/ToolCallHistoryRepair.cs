using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace AgentBrook.Agent.Infrastructure;

/// <summary>
/// 修复会话历史里未配对的工具调用（OpenAI 兼容接口对 assistant tool_calls 要求紧跟每个
/// tool_call_id 对应的 tool 消息，否则 400 invalid_request_error）：
/// · 单次请求的工具调用轮次达到 FunctionInvokingChatClient 上限（默认 40）时，MAF 会把最后一批
///   FunctionCallContent 原样退回给调用方（informationalOnly=false），assistant 消息已写入历史但没有
///   对应的 tool 结果；若直接自动续跑/重试，请求会一直 400，用户点重试也无法恢复；
/// · 回合被中途取消/异常也可能留下同构的孤立调用。
/// 处理：把没有紧随其后的 tool 结果的 functionCall 从 assistant 消息里移除；移除没有归属的
/// functionResult；清掉因此变空的消息。让后续请求保持合法，模型可从干净历史继续。
/// </summary>
public static class ToolCallHistoryRepair
{
    /// <summary>对 AgentSession 的内存历史做修复；返回修复处数（无历史/失败返回 0）。</summary>
    public static int Repair(AgentSession session)
    {
        try
        {
            if (!session.TryGetInMemoryChatHistory(out var history, null, null) || history is null)
            {
                return 0;
            }
            var fixes = Repair(history);
            if (fixes > 0)
            {
                session.SetInMemoryChatHistory(history, null, null);
            }
            return fixes;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>原地修复消息列表；返回修复处数。</summary>
    public static int Repair(List<ChatMessage> history)
    {
        var fixes = 0;

        // 1) assistant 的工具调用必须由紧随其后的 tool 消息回应（每个 CallId 都要有 Result）
        for (var i = 0; i < history.Count; i++)
        {
            var msg = history[i];
            if (msg.Role != ChatRole.Assistant)
            {
                continue;
            }
            var callIds = msg.Contents.OfType<FunctionCallContent>()
                .Select(c => c.CallId)
                .Where(id => !string.IsNullOrEmpty(id))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (callIds.Count == 0)
            {
                continue;
            }
            var answered = new HashSet<string>(StringComparer.Ordinal);
            for (var j = i + 1; j < history.Count && history[j].Role == ChatRole.Tool; j++)
            {
                foreach (var result in history[j].Contents.OfType<FunctionResultContent>())
                {
                    if (!string.IsNullOrEmpty(result.CallId))
                    {
                        answered.Add(result.CallId!);
                    }
                }
            }
            var missing = callIds.Where(id => !answered.Contains(id!)).ToHashSet(StringComparer.Ordinal);
            if (missing.Count == 0)
            {
                continue;
            }
            for (var k = msg.Contents.Count - 1; k >= 0; k--)
            {
                if (msg.Contents[k] is FunctionCallContent call
                    && !string.IsNullOrEmpty(call.CallId) && missing.Contains(call.CallId!))
                {
                    msg.Contents.RemoveAt(k);
                    fixes++;
                }
            }
        }

        // 2) 没有对应 assistant 调用的孤儿 tool 结果一并清掉（防反向报错）
        for (var i = 0; i < history.Count; i++)
        {
            var msg = history[i];
            if (msg.Role != ChatRole.Tool)
            {
                continue;
            }
            var blockStart = i;
            while (blockStart > 0 && history[blockStart - 1].Role == ChatRole.Tool)
            {
                blockStart--;
            }
            var ownerCallIds = new HashSet<string>(StringComparer.Ordinal);
            if (blockStart > 0 && history[blockStart - 1].Role == ChatRole.Assistant)
            {
                foreach (var call in history[blockStart - 1].Contents.OfType<FunctionCallContent>())
                {
                    if (!string.IsNullOrEmpty(call.CallId))
                    {
                        ownerCallIds.Add(call.CallId!);
                    }
                }
            }
            for (var k = msg.Contents.Count - 1; k >= 0; k--)
            {
                if (msg.Contents[k] is FunctionResultContent result
                    && (string.IsNullOrEmpty(result.CallId) || !ownerCallIds.Contains(result.CallId!)))
                {
                    msg.Contents.RemoveAt(k);
                    fixes++;
                }
            }
        }

        // 3) 移除修复后变成空壳的 assistant/tool 消息（OpenAI 不接受空内容消息）
        for (var i = history.Count - 1; i >= 0; i--)
        {
            var msg = history[i];
            if (msg.Role != ChatRole.Assistant && msg.Role != ChatRole.Tool)
            {
                continue;
            }
            var hasContent = msg.Contents.Any(c => c is not TextContent text || !string.IsNullOrWhiteSpace(text.Text));
            if (!hasContent)
            {
                history.RemoveAt(i);
                fixes++;
            }
        }
        return fixes;
    }
}
