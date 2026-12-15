using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace AgentBrook.Agent.Infrastructure;

/// <summary>
/// DeepSeek（V3.2/V4 系列）在流式对话里偶发把工具调用语法（DSML 标记）直接输出在正文 content 里，
/// 而不是走结构化 tool_calls：官方 API 也会发生（哨兵 token 被分片切断、长上下文格式漂移）。
/// 不处理的话：一方面原始标记会原样显示在界面/转写里（用户看到 funcalling 信息），
/// 另一方面工具根本没被调用、回合卡死在叙述文本。本类负责：
/// · 从文本里识别并剥离这些标记（展示/转写用，绝不给用户看原始标记）；
/// · 把其中的 invoke/parameter 解析回 FunctionCallContent，交回工具执行链路继续跑。
/// 兼容全角/半角竖线、单/双竖线与空隙变体：&lt;｜DSML｜…&gt;、&lt;｜｜DSML｜｜ calls&gt;、
/// &lt;DSML｜tool_calls&gt;、&lt; | DSML | function_calls&gt;。
/// </summary>
public static class LeakedToolCallMarkup
{
    // 标签里的 DSML 记号：DSML 两侧一个或多个竖线（全角 ｜ 或半角 |，可能带空格）
    private const string Bars = @"(?:[|｜]\s*)";

    /// <summary>任意 DSML 标签（开/闭）：<｜DSML｜ calls>、</｜DSML｜ parameter> 等。
    /// 注意：观测到的真实泄漏里竖线还会成对出现（&lt;｜｜DSML｜｜ calls&gt;），所以两侧都是零个或多个。</summary>
    private static readonly Regex DsmlTagRx = new(
        $@"<\s*(?<close>/\s*)?{Bars}*DSML\s*{Bars}+(?<name>[A-Za-z_]+)?\s*>",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex InvokeBlockRx = new(
        $@"<\s*{Bars}*DSML\s*{Bars}*\s*invoke\s+name\s*=\s*""(?<name>[^""]+)""\s*>(?<body>.*?)<\s*/\s*{Bars}*DSML\s*{Bars}*\s*invoke\s*>",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Singleline);

    private static readonly Regex InvokeOpenRx = new(
        $@"<\s*{Bars}*DSML\s*{Bars}*\s*invoke\s+name\s*=\s*""(?<name>[^""]+)""\s*>",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Singleline);

    private static readonly Regex ParameterBlockRx = new(
        $@"<\s*{Bars}*DSML\s*{Bars}*\s*parameter\s+(?<attrs>[^>]*)>(?<value>.*?)<\s*/\s*{Bars}*DSML\s*{Bars}*\s*parameter\s*>",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Singleline);

    private static readonly Regex ParameterNameRx = new(
        @"name\s*=\s*""(?<name>[^""]+)""", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ParameterStringRx = new(
        @"string\s*=\s*""(?<str>true|false)""", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>流式切分时，末尾这段可能是 DSML 标签刚开头的部分（如 "&lt;"、"&lt;｜"、"&lt;｜｜DS"、"&lt;｜｜DSML｜｜ c"）。</summary>
    private static readonly Regex PartialTagRx = new(
        $@"(?:^<\s*/?\s*{Bars}*(?:D(?:S(?:M(?:L)?)?)?)?\s*{Bars}*$)|(?:^<\s*/?\s*{Bars}*DSML\s*{Bars}+[A-Za-z_]*\s*$)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>文本里是否夹带了 DSML 工具调用标记。</summary>
    public static bool ContainsMarkup(string? text) =>
        !string.IsNullOrEmpty(text) && text.Contains("DSML", StringComparison.Ordinal) && DsmlTagRx.IsMatch(text);

    /// <summary>展示/转写用：剥离全部 DSML 标记块（保留叙述正文）。无标记时原样返回。</summary>
    public static string StripForDisplay(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        if (!text.Contains("DSML", StringComparison.Ordinal)) return text;
        return Extract(text).Text;
    }

    /// <summary>把一段文本拆成「可见正文」与「从泄漏标记里解析出的工具调用」。</summary>
    public static (string Text, List<FunctionCallContent> Calls) Extract(string text)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains("DSML", StringComparison.Ordinal))
        {
            return (text, []);
        }
        var calls = new List<FunctionCallContent>();
        var visible = new StringBuilder();
        var pos = 0;
        while (pos < text.Length)
        {
            var open = DsmlTagRx.Match(text, pos);
            if (!open.Success)
            {
                visible.Append(text, pos, text.Length - pos);
                break;
            }
            visible.Append(text, pos, open.Index - pos);
            if (open.Groups["close"].Success)
            {
                // 孤立闭合标签：丢弃不显示
                pos = open.Index + open.Length;
                continue;
            }
            var name = open.Groups["name"].Success ? open.Groups["name"].Value : null;
            var close = BuildCloseRx(name).Match(text, open.Index + open.Length);
            if (close.Success)
            {
                var end = close.Index + close.Length;
                calls.AddRange(ParseToolCalls(text[open.Index..end]));
                pos = end;
            }
            else
            {
                // 未闭合（流被截断或模型说了一半）：吃掉从这里到结尾的全部标记，尽力解析已有 invoke
                calls.AddRange(ParseToolCalls(text[open.Index..]));
                pos = text.Length;
            }
        }
        var visibleText = visible.ToString();
        if (visibleText.Length != text.Length)
        {
            visibleText = visibleText.TrimEnd();
        }
        return (visibleText, calls);
    }

    /// <summary>从标记块里解析 invoke/parameter 为 FunctionCallContent（拿不到 invoke 返回空）。</summary>
    public static List<FunctionCallContent> ParseToolCalls(string block)
    {
        var calls = new List<FunctionCallContent>();
        if (string.IsNullOrEmpty(block)) return calls;
        foreach (Match invoke in InvokeBlockRx.Matches(block))
        {
            var name = invoke.Groups["name"].Value.Trim();
            if (name.Length == 0) continue;
            calls.Add(new FunctionCallContent(NewCallId(), name, ParseArguments(invoke.Groups["body"].Value)));
        }
        if (calls.Count == 0)
        {
            // 容错：invoke 的闭合标签没吐全（流被截断）——取第一个 open 到块尾，参数能解析多少算多少
            var open = InvokeOpenRx.Match(block);
            if (open.Success)
            {
                var name = open.Groups["name"].Value.Trim();
                if (name.Length > 0)
                {
                    var body = block[(open.Index + open.Length)..];
                    calls.Add(new FunctionCallContent(NewCallId(), name, ParseArguments(body)));
                }
            }
        }
        return calls;
    }

    /// <summary>解析 invoke 体：parameter 标签优先（string="true" 原样文本、string="false" 按 JSON 解析），否则试直接 JSON 对象体。</summary>
    private static Dictionary<string, object?> ParseArguments(string body)
    {
        var args = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(body)) return args;
        var matched = false;
        foreach (Match pm in ParameterBlockRx.Matches(body))
        {
            var attrs = pm.Groups["attrs"].Value;
            var nameMatch = ParameterNameRx.Match(attrs);
            if (!nameMatch.Success) continue;
            var name = nameMatch.Groups["name"].Value;
            var raw = pm.Groups["value"].Value;
            var strMatch = ParameterStringRx.Match(attrs);
            var asString = !strMatch.Success
                           || string.Equals(strMatch.Groups["str"].Value, "true", StringComparison.OrdinalIgnoreCase);
            args[name] = asString ? raw : ParseJsonValue(raw);
            matched = true;
        }
        if (matched) return args;
        // 少数变体把参数体直接写成 JSON 对象
        var trimmed = body.Trim();
        if (trimmed.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var property in doc.RootElement.EnumerateObject())
                    {
                        args[property.Name] = ToClrValue(property.Value);
                    }
                }
            }
            catch (JsonException)
            {
                // 不是合法 JSON：当作无参数
            }
        }
        return args;
    }

    private static object? ParseJsonValue(string raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw.Trim());
            return ToClrValue(doc.RootElement);
        }
        catch (JsonException)
        {
            return raw;
        }
    }

    private static object? ToClrValue(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null => null,
        JsonValueKind.Number => element.TryGetInt64(out var l) ? (object)l : element.GetDouble(),
        _ => element.Clone(),
    };

    private static string NewCallId() => "call_dsml_" + Guid.NewGuid().ToString("N")[..12];

    // ── 流式过滤器的内部判定 ──────────────────────────────────────────────

    internal readonly record struct TagMatch(int Index, int Length, string? Name, bool IsClose);

    /// <summary>找第一个完整的 DSML 标签（开/闭）。</summary>
    internal static TagMatch? FindTag(string text)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains("DSML", StringComparison.Ordinal)) return null;
        var match = DsmlTagRx.Match(text);
        if (!match.Success) return null;
        return new TagMatch(match.Index, match.Length,
            match.Groups["name"].Success ? match.Groups["name"].Value : null,
            match.Groups["close"].Success);
    }

    /// <summary>尾部可能是一个尚未吐完的 DSML 开标签前缀的长度（0 表示可以整段放行）。</summary>
    internal static int PotentialMarkerPrefixLength(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var lt = text.LastIndexOf('<');
        if (lt < 0) return 0;
        var tail = text[lt..];
        if (tail.Length > 160) return 0;
        return PartialTagRx.IsMatch(tail) ? tail.Length : 0;
    }

    /// <summary>匹配闭合包络标签（如 &lt;/｜DSML｜ calls&gt;）；包络名未知时接受任意标签名。</summary>
    internal static Regex BuildCloseRx(string? name)
    {
        var namePart = string.IsNullOrEmpty(name) ? @"[A-Za-z_]*" : Regex.Escape(name);
        return new Regex($@"<\s*/\s*{Bars}*DSML\s*{Bars}*\s*{namePart}\s*>",
            RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Singleline);
    }
}

/// <summary>
/// 流式文本过滤器（每次模型响应一个实例，非线程安全）：
/// 普通文本立即放行；疑似 DSML 标签前缀先压住，确认标签后进入「标记块」收集态，
/// 直到闭合包络标签出现——整块不显示给用户，只把解析出的 FunctionCallContent 交给上层执行。
/// 流结束时仍未闭合的标记块尽力解析 invoke 后丢弃文本（绝不把原始标记显示出来）。
/// </summary>
public sealed class LeakedToolCallMarkupStreamFilter
{
    private readonly StringBuilder _pending = new();   // 正常态下未决文本（尾部可能是标记前缀）
    private readonly StringBuilder _markup = new();    // 正在收集的标记块
    private bool _inMarkup;
    private Regex? _closeRx;

    /// <summary>当前是否正在收集一个尚未闭合的 DSML 标记块。</summary>
    public bool InMarkup => _inMarkup;

    /// <summary>喂入一段文本增量，返回可公开的内容（TextContent / FunctionCallContent，按顺序）。</summary>
    public List<AIContent> Feed(string? chunk)
    {
        var output = new List<AIContent>();
        if (string.IsNullOrEmpty(chunk)) return output;
        if (_inMarkup)
        {
            _markup.Append(chunk);
        }
        else
        {
            _pending.Append(chunk);
        }
        Pump(output);
        return output;
    }

    /// <summary>遇到非文本内容前，把正常态下压住的尾部文本放行（不在标记块内才放）。</summary>
    public List<AIContent> FlushNormalPending()
    {
        var output = new List<AIContent>();
        if (_inMarkup || _pending.Length == 0) return output;
        output.Add(new TextContent(_pending.ToString()));
        _pending.Clear();
        return output;
    }

    /// <summary>流结束：放行未决文本；未闭合的标记块尽力解析工具调用后丢弃标记文本。</summary>
    public List<AIContent> Finish()
    {
        var output = new List<AIContent>();
        if (_inMarkup)
        {
            var calls = LeakedToolCallMarkup.ParseToolCalls(_markup.ToString());
            output.AddRange(calls);
            _markup.Clear();
            _inMarkup = false;
            _closeRx = null;
        }
        if (_pending.Length > 0)
        {
            output.Add(new TextContent(_pending.ToString()));
            _pending.Clear();
        }
        return output;
    }

    private void Pump(List<AIContent> output)
    {
        while (true)
        {
            if (_inMarkup)
            {
                var text = _markup.ToString();
                _closeRx ??= LeakedToolCallMarkup.BuildCloseRx(null);
                var close = _closeRx.Match(text);
                if (!close.Success) return;
                var end = close.Index + close.Length;
                output.AddRange(LeakedToolCallMarkup.ParseToolCalls(text[..end]));
                var rest = text[end..];
                _markup.Clear();
                _inMarkup = false;
                _closeRx = null;
                _pending.Clear();
                _pending.Append(rest);
                continue;
            }

            var pending = _pending.ToString();
            if (pending.Length == 0) return;
            var tag = LeakedToolCallMarkup.FindTag(pending);
            if (tag is { } t)
            {
                if (t.Index > 0) output.Add(new TextContent(pending[..t.Index]));
                var tagText = pending.Substring(t.Index, t.Length);
                var rest = pending[(t.Index + t.Length)..];
                _pending.Clear();
                _pending.Append(rest);
                if (t.IsClose)
                {
                    continue;   // 孤立闭合标签：丢弃不显示，继续扫剩余文本
                }
                _inMarkup = true;
                _markup.Clear();
                _markup.Append(tagText);
                _markup.Append(_pending.ToString());   // 开标签之后的文本一并进入标记块等待闭合
                _pending.Clear();
                _closeRx = LeakedToolCallMarkup.BuildCloseRx(t.Name);
                continue;
            }

            var hold = LeakedToolCallMarkup.PotentialMarkerPrefixLength(pending);
            var emitLength = pending.Length - hold;
            if (emitLength > 0)
            {
                output.Add(new TextContent(pending[..emitLength]));
                _pending.Clear();
                if (hold > 0) _pending.Append(pending[^hold..]);
            }
            return;
        }
    }
}
