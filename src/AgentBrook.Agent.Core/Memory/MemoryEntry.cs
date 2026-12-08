using System.Globalization;
using System.Text.RegularExpressions;

namespace AgentBrook.Agent.Memory;

/// <summary>
/// 一条记忆条目（doc/Capability/01 §4.3）。存量形态：<c>- [YYYY-MM-DD HH:mm] 标题（日期）：正文</c>，
/// 置顶条目在时间戳后多一个 <c>[pin]</c>。解析器兼容存量格式，升级零迁移。
/// </summary>
/// <param name="Seq">序号：从 1 起、按文件顺序。追加和置顶都不改变已有序号。</param>
/// <param name="Line">条目首行的原文（置顶改写时按它做原样替换）。</param>
/// <param name="ExtraLines">续行原文（多行条目）。</param>
public sealed record MemoryEntry(
    int Seq,
    DateTime CreatedAt,
    bool Pinned,
    string Title,
    string Body,
    string RawText,
    string Line,
    IReadOnlyList<string> ExtraLines)
{
    /// <summary>标题与正文的切点之前允许的最大长度（字符）。</summary>
    public const int TitleMaxChars = 40;

    /// <summary>没有可用标题时，取正文开头作为标题的长度。</summary>
    public const int FallbackTitleChars = 24;

    /// <summary>置顶标记。</summary>
    public const string PinMark = "[pin]";

    private static readonly Regex HeadRegex = new(
        @"^- \[(\d{4}-\d{2}-\d{2})(?: (\d{2}:\d{2}))?\][ \t]?(.*)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>注入时一条条目占用的字符数（原文 + 换行）。</summary>
    public int Size => RawText.Length + 1;

    /// <summary>这一行是否是条目的首行（"- [合法日期]" 开头）。</summary>
    public static bool IsEntryHead(string? line)
    {
        if (line is null)
        {
            return false;
        }
        var m = HeadRegex.Match(line.TrimEnd('\r'));
        return m.Success && DateTime.TryParseExact(m.Groups[1].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out _);
    }

    /// <summary>去掉时间戳与置顶标记后的内容（含续行），与 memory_append 写入的 note 对应；判重用。</summary>
    public string Note
    {
        get
        {
            var close = Line.IndexOf(']');
            var after = (close < 0 ? Line : Line[(close + 1)..]).Trim();
            if (after.StartsWith(PinMark, StringComparison.OrdinalIgnoreCase))
            {
                after = after[PinMark.Length..].TrimStart();
            }
            return ExtraLines.Count == 0 ? after : after + "\n" + string.Join('\n', ExtraLines);
        }
    }

    /// <summary>
    /// 解析整个文件。规则：带时间戳的行开启新条目；时间戳后紧跟 [pin] 为置顶；
    /// 标题是时间戳后到第一个全角冒号之间、不超过 40 字符的文本，否则取正文前 24 字符；
    /// 之后的非空行并入上一条；第一条之前的所有行是前言，原样保留。
    /// 文件开头的 BOM 由读取方去掉，这里不依赖它。
    /// </summary>
    public static IReadOnlyList<MemoryEntry> Parse(string text, out string preamble) =>
        Parse(SplitLines(text), out preamble);

    public static IReadOnlyList<MemoryEntry> Parse(IReadOnlyList<string> lines, out string preamble)
    {
        var entries = new List<MemoryEntry>();
        var pre = new List<string>();
        List<string>? extras = null;
        var headLine = "";
        var head = (Seq: 0, At: DateTime.MinValue, Pinned: false, Title: "", Body: "");

        void Flush()
        {
            if (headLine.Length == 0)
            {
                return;
            }
            var raw = extras is { Count: > 0 } ? headLine + "\n" + string.Join('\n', extras) : headLine;
            entries.Add(new MemoryEntry(head.Seq, head.At, head.Pinned, head.Title, head.Body, raw, headLine,
                extras is { Count: > 0 } ? [.. extras] : []));
            headLine = "";
            extras = null;
        }

        foreach (var raw in lines)
        {
            var line = raw.TrimEnd('\r');
            var m = HeadRegex.Match(line);
            if (m.Success
                && DateTime.TryParseExact(m.Groups[1].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var date))
            {
                Flush();
                var at = m.Groups[2].Success && TimeSpan.TryParseExact(m.Groups[2].Value, @"hh\:mm",
                    CultureInfo.InvariantCulture, out var time)
                    ? date + time
                    : date;
                var rest = m.Groups[3].Value;
                var pinned = false;
                if (rest.StartsWith(PinMark, StringComparison.OrdinalIgnoreCase))
                {
                    pinned = true;
                    rest = rest[PinMark.Length..].TrimStart();
                }
                var (title, body) = SplitTitle(rest);
                head = (entries.Count + 1, at, pinned, title, body);
                headLine = line;
            }
            else if (line.Trim().Length == 0)
            {
                if (headLine.Length == 0 && pre.Count > 0)
                {
                    pre.Add(line);   // 第一条之前的空行属于前言，原样保留；条目之间的空行只是分隔
                }
            }
            else if (headLine.Length > 0)
            {
                (extras ??= []).Add(line);
            }
            else
            {
                pre.Add(line);   // 第一条之前的行（含不像条目的行）：前言，原样保留
            }
        }
        Flush();
        preamble = string.Join('\n', pre);
        return entries;
    }

    /// <summary>标题 = 到第一个全角冒号之间且不超过 40 字符的文本；否则取正文前 24 字符。不用半角冒号，避免把网址截成标题。</summary>
    private static (string Title, string Body) SplitTitle(string rest)
    {
        var colon = rest.IndexOf('：');
        if (colon >= 0 && colon <= TitleMaxChars && rest[..colon].Trim().Length > 0)
        {
            return (rest[..colon].Trim(), rest[(colon + 1)..].TrimStart());
        }
        var body = colon == 0 ? rest[1..].TrimStart() : rest;   // 冒号前是空的：整段都算正文
        var fallback = body.Length > FallbackTitleChars ? body[..FallbackTitleChars] : body;
        return (fallback, body);
    }

    /// <summary>把首行改写成置顶 / 取消置顶后的原文（只动时间戳后面的标记，其余逐字不变）。</summary>
    public string WithPin(bool pinned)
    {
        if (pinned == Pinned)
        {
            return Line;
        }
        var close = Line.IndexOf(']');
        if (close < 0)
        {
            return Line;
        }
        if (pinned)
        {
            return Line[..(close + 1)] + " " + PinMark + " " + RestWithoutPin();
        }
        // 取消置顶：去掉 "[pin]"（含其后的一个空格）
        var after = Line[(close + 1)..];
        var mark = after.IndexOf(PinMark, StringComparison.OrdinalIgnoreCase);
        if (mark < 0)
        {
            return Line;
        }
        var tail = after[(mark + PinMark.Length)..];
        if (tail.StartsWith(' '))
        {
            tail = tail[1..];
        }
        return Line[..(close + 1)] + (after[..mark]) + tail;
    }

    /// <summary>去掉置顶标记后的首行内容（时间戳之后的部分，前面保留一个空格）。</summary>
    private string RestWithoutPin()
    {
        var after = Line[(Line.IndexOf(']') + 1)..];
        var mark = after.IndexOf(PinMark, StringComparison.OrdinalIgnoreCase);
        if (mark >= 0)
        {
            after = after[..mark] + after[(mark + PinMark.Length)..].TrimStart();
        }
        return after.TrimStart();
    }

    /// <summary>构造一条新条目的首行（memory_append 用）。</summary>
    public static string FormatLine(DateTime at, bool pinned, string note) =>
        $"- [{at:yyyy-MM-dd HH:mm}]{(pinned ? " " + PinMark : "")} {note.Trim()}";

    private static string[] SplitLines(string text) => text.Length == 0 ? [] : text.Split('\n');
}
