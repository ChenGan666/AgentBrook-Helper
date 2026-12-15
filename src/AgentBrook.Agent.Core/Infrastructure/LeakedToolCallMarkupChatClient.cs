using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace AgentBrook.Agent.Infrastructure;

/// <summary>
/// 聊天客户端装饰器：修复模型把工具调用语法（DSML 标记）当普通文本吐出来（2026-12-14 实测
/// DeepSeek-V4.1-Flash 在长回合偶发 &lt;｜｜DSML｜｜ calls&gt; 落在 content 里）：
/// · 流式把标记文本剥离，不让它进入「思考/正文/转写」；
/// · 把标记解析成 FunctionCallContent 放回流里——MAF 的自动工具调用会照常执行并继续下一轮，
///   回合不会卡在「说了要调工具但什么都没发生」；
/// · 请求侧顺手清掉历史里此前残留的标记文本（旧会话回放续聊时模型不会再照着复读）。
/// 位置在 FunctionInvokingChatClient 内层（ModelRouter / ChatClientAgent 之间的 IChatClient）。
/// 没有标记的普通更新原样透传。
/// </summary>
public sealed class LeakedToolCallMarkupChatClient(IChatClient inner) : DelegatingChatClient(inner)
{
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var filter = new LeakedToolCallMarkupStreamFilter();
        var lastRole = ChatRole.Assistant;

        await foreach (var update in base.GetStreamingResponseAsync(SanitizeHistory(messages), options, cancellationToken))
        {
            if (update.Role is { } role) lastRole = role;
            if (update.Contents.Count == 0)
            {
                yield return update;
                continue;
            }

            var contents = new List<AIContent>(update.Contents.Count);
            var changed = false;
            foreach (var content in update.Contents)
            {
                if (content is TextContent text && !string.IsNullOrEmpty(text.Text))
                {
                    var fed = filter.Feed(text.Text);
                    if (fed.Count == 1 && fed[0] is TextContent unchanged && unchanged.Text == text.Text)
                    {
                        contents.Add(text);
                        continue;
                    }
                    changed = true;
                    contents.AddRange(fed);
                }
                else
                {
                    var flushed = filter.FlushNormalPending();
                    if (flushed.Count > 0)
                    {
                        changed = true;
                        contents.AddRange(flushed);
                    }
                    contents.Add(content);
                }
            }

            if (!changed)
            {
                yield return update;
                continue;
            }
            if (contents.Count > 0)
            {
                yield return Clone(update, contents);
            }
            else if (update.FinishReason is not null)
            {
                yield return Clone(update, []);   // 文本整段被吞掉时保留结束原因等元数据
            }
        }

        var tail = filter.Finish();
        if (tail.Count > 0)
        {
            yield return new ChatResponseUpdate(lastRole, tail);
        }
    }

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var response = await base.GetResponseAsync(SanitizeHistory(messages), options, cancellationToken);
        List<ChatMessage>? cleaned = null;
        for (var index = 0; index < response.Messages.Count; index++)
        {
            var message = response.Messages[index];
            if (message.Role != ChatRole.Assistant) continue;
            if (!message.Contents.Any(content => content is TextContent text && LeakedToolCallMarkup.ContainsMarkup(text.Text)))
            {
                continue;
            }
            cleaned ??= response.Messages.ToList();
            cleaned[index] = CleanAssistantMessage(message, extractCalls: true);
        }
        if (cleaned is null) return response;
        return new ChatResponse(cleaned)
        {
            ResponseId = response.ResponseId,
            ConversationId = response.ConversationId,
            ModelId = response.ModelId,
            CreatedAt = response.CreatedAt,
            FinishReason = response.FinishReason,
            Usage = response.Usage,
            ContinuationToken = response.ContinuationToken,
            RawRepresentation = response.RawRepresentation,
            AdditionalProperties = response.AdditionalProperties,
        };
    }

    private static ChatResponseUpdate Clone(ChatResponseUpdate update, IList<AIContent> contents) =>
        new(update.Role, contents)
        {
            AuthorName = update.AuthorName,
            ResponseId = update.ResponseId,
            MessageId = update.MessageId,
            ConversationId = update.ConversationId,
            CreatedAt = update.CreatedAt,
            FinishReason = update.FinishReason,
            ModelId = update.ModelId,
            ContinuationToken = update.ContinuationToken,
            RawRepresentation = update.RawRepresentation,
            AdditionalProperties = update.AdditionalProperties,
        };

    /// <summary>请求侧历史清理：助手消息里残留的 DSML 标记剥掉（整条只剩标记就丢掉）。</summary>
    private static IEnumerable<ChatMessage> SanitizeHistory(IEnumerable<ChatMessage> messages)
    {
        var list = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();
        List<ChatMessage>? cleaned = null;
        for (var index = 0; index < list.Count; index++)
        {
            var message = list[index];
            if (message.Role != ChatRole.Assistant) continue;
            if (!message.Contents.Any(content => content is TextContent text && LeakedToolCallMarkup.ContainsMarkup(text.Text)))
            {
                continue;
            }
            cleaned ??= list.ToList();
            cleaned[index] = CleanAssistantMessage(message, extractCalls: false);
        }
        if (cleaned is null) return list;
        // 纯标记消息清理后没有可发内容：去掉它（OpenAI 兼容接口不接受空 assistant 消息）
        cleaned.RemoveAll(message => message.Contents.Count == 0);
        return cleaned;
    }

    private static ChatMessage CleanAssistantMessage(ChatMessage message, bool extractCalls)
    {
        var contents = new List<AIContent>(message.Contents.Count);
        foreach (var content in message.Contents)
        {
            if (content is TextContent text && LeakedToolCallMarkup.ContainsMarkup(text.Text))
            {
                var (visible, calls) = LeakedToolCallMarkup.Extract(text.Text);
                if (visible.Length > 0) contents.Add(new TextContent(visible));
                if (extractCalls) contents.AddRange(calls);
                continue;
            }
            contents.Add(content);
        }
        return new ChatMessage(message.Role, contents)
        {
            AuthorName = message.AuthorName,
            MessageId = message.MessageId,
            CreatedAt = message.CreatedAt,
            RawRepresentation = message.RawRepresentation,
            AdditionalProperties = message.AdditionalProperties,
        };
    }
}
