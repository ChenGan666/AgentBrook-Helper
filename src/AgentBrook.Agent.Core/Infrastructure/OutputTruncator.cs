using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace AgentBrook.Agent.Infrastructure;

/// <summary>
/// 模型可见输出的头尾双端截断（doc/Capability/01 §3.2）。
/// 结论通常在尾部——构建结果、日志末尾、traceback——只取头部会把它们丢掉。
/// 保头保尾；省略段内补采诊断行；末尾用提示行交代省略了什么、怎么取回。
/// 纯函数：同样的输入永远得到同样的输出，总长（含提示行）不超过上限。
/// </summary>
public static class OutputTruncator
{
    /// <summary>诊断块里最多列出的条目数：错误逐条列（取最早的），同类警告合并成一条，错误优先。</summary>
    public const int MaxDiagnosticLines = 20;

    /// <summary>单条诊断行最多保留的字符数。</summary>
    public const int DiagnosticLineChars = 300;

    /// <summary>
    /// 诊断扫描的行数预算：省略段超过这个行数时不再往后扫，计数带"+"。
    /// 已捕获的输出里省略段最多约 400 万字符，常见的几十到几百字符一行时远用不到；这个预算只拦"几百万个短行"的病态输出。
    /// </summary>
    public const int DiagnosticScanLineCap = 50_000;

    private const string ErrorKeywords =
        "errors?|fails?|failed|failure|failing|exception|exceptions|fatal|traceback|panic|denied|timeout" +
        "|not found|no such file|critical|npm err|segmentation fault|core dumped|aborted";

    private const string ChineseErrorWords = "|错误|失败|异常|未找到|不存在|拒绝";

    /// <summary>
    /// 以 Error / Exception 结尾的类型名：TypeError、KeyError、NullPointerException、IOException。
    /// 关键词匹配要求 error、exception 前面不是字母，这类名字会漏掉。限定首字母大写、只由字母数字组成，
    /// 免得把 terror、interior 这类普通单词也算进去。
    /// </summary>
    private const string ExceptionTypeName = @"|(?-i:(?<![A-Za-z0-9])[A-Z][A-Za-z0-9]{0,40}(?:Exception|Error)s?)(?![A-Za-z])";

    /// <summary>
    /// 错误模式（忽略大小写）：命中的行按"错误"处理——逐条列出，排在警告前面。
    /// 用前后环视而不是 \b：.NET 的 \b 把汉字也当作单词字符，"error的"这类中英相邻会漏判。
    /// </summary>
    public static readonly Regex ErrorPattern = new(
        @"(?<![A-Za-z])(" + ErrorKeywords + @")(?![A-Za-z])" + ChineseErrorWords + ExceptionTypeName,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(2));

    /// <summary>
    /// 诊断模式 = 错误模式，另加只带代码的行（warning CS8632、warning MSB3277）。
    /// 其他工具的"级别 + 代码"（warning NU1902、warning TS6133）由 <see cref="SeverityCodePattern"/> 认。
    /// </summary>
    public static readonly Regex DiagnosticPattern = new(
        @"(?<![A-Za-z])(" + ErrorKeywords + @"|cs\d{4,5}|msb\d{4,5})(?![A-Za-z])" + ChineseErrorWords + ExceptionTypeName,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(2));

    /// <summary>
    /// 显式的"级别 + 代码"（warning CS8632 / error CS0029 / error TS2322 / fatal error CS1001）：
    /// 级别以它为准，代码是合并同类警告的依据。
    /// </summary>
    private static readonly Regex SeverityCodePattern = new(
        @"(?<![A-Za-z])(?<sev>warning|warn|error|fatal|panic)\s*:?\s*(?<code>[A-Za-z]{1,8}\d{2,6})(?![A-Za-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(2));

    /// <summary>
    /// 两个模式里所有分支的首字符。一个都不出现的行不可能命中，不必跑正则。
    /// 大写字母全体算在内：以 Error / Exception 结尾的类型名首字母可以是任何大写字母。
    /// </summary>
    private static readonly SearchValues<char> DiagnosticFirstChars = SearchValues.Create(
        "ABCDEFGHIJKLMNOPQRSTUVWXYZeftpdcmnw错误失败异常未不拒");

    /// <summary>一条列出的诊断。<see cref="Count"/> 是它代表的诊断行数：错误逐条列为 1，合并后的同类警告是同类条数。</summary>
    private sealed record Entry(string Line, int Count);

    /// <summary>省略段里的诊断：总条数、其中错误的条数、列出的条目（错误在前）。</summary>
    private sealed record Diagnostics(int Matched, int Errors, bool Capped, IReadOnlyList<Entry> Entries);

    /// <summary>
    /// 头尾双端保留。不超过上限时原样返回；超过时取头部与尾部、中间补采诊断行，末尾附提示行。
    /// </summary>
    /// <param name="text">完整输出。</param>
    /// <param name="maxChars">输出总长上限（含提示行）。</param>
    /// <param name="headRatio">头部占余量的比例，其余归尾部。</param>
    /// <param name="errorBoost">在省略段内补采诊断行。</param>
    /// <param name="hint">追加在提示行末尾的取回办法，以"；"开头。</param>
    public static string HeadTail(string text, int maxChars, double headRatio = 0.5,
        bool errorBoost = true, string? hint = null)
    {
        if (text.Length <= maxChars)
        {
            return text;
        }
        if (maxChars <= 0)
        {
            return string.Empty;
        }
        var ratio = double.IsFinite(headRatio) ? Math.Clamp(headRatio, 0, 1) : 0.5;

        // 按行切分（行含行尾换行符，拼接后与原文逐字一致）；cum[i] = 前 i 行的字符总数
        var starts = new List<int>();
        var ends = new List<int>();
        for (var i = 0; i < text.Length;)
        {
            var nl = text.IndexOf('\n', i);
            var end = nl < 0 ? text.Length : nl + 1;
            starts.Add(i);
            ends.Add(end);
            i = end;
        }
        var n = starts.Count;
        var cum = new long[n + 1];
        for (var i = 0; i < n; i++)
        {
            cum[i + 1] = cum[i] + (ends[i] - starts[i]);
        }
        var total = text.Length;

        // 提示行按最长形态预估（行号与字符数都取最大位数、两种句式取较长者），保证实际提示行不会更长
        var limit = Math.Max(0, maxChars - Math.Max(
            BuildHint(1, n, total, hint).Length, BuildHint(n, n, total, hint).Length) - 2);

        // 选行：头部从首行向下、尾部从末行向上累加；首/末行自身超预算时行内截断
        (int H, int T, int HeadEnd, int TailStart) Pick(int room)
        {
            var headBudget = (int)Math.Round(room * ratio);
            var tailBudget = room - headBudget;
            var h = 0;
            while (h < n && cum[h + 1] <= headBudget)
            {
                h++;
            }
            var t = 0;
            while (t < n - h && total - cum[n - t - 1] <= tailBudget)
            {
                t++;
            }
            var headEnd = h > 0 ? (int)cum[h] : CutForward(text, headBudget - 1);
            var tailStart = t > 0
                ? (int)cum[n - t]
                : Math.Max(headEnd + 1, CutBackward(text, total - (tailBudget - 1)));
            return (h, t, headEnd, tailStart);
        }

        // 同一段省略段会被扫描几次（选行迭代 + 最终拼装）：只算一次
        Diagnostics? scanned = null;
        (int From, int To) scannedRange = (-1, -1);
        Diagnostics Scan(int from, int to)
        {
            if (scanned is null || scannedRange != (from, to))
            {
                scanned = ScanDiagnostics(text, starts, ends, from, to);
                scannedRange = (from, to);
            }
            return scanned;
        }

        var pick = Pick(limit);
        // 诊断行要从头尾的预算里出：按省略段里的诊断行算出预留，重选头尾，迭代到稳定
        for (var iter = 0; errorBoost && iter < 4; iter++)
        {
            var diags = Scan(pick.H, n - pick.T);
            if (diags.Entries.Count == 0)
            {
                break;
            }
            var next = Pick(Math.Max(0, limit - DiagReserve(diags)));
            if (next.H == pick.H && next.T == pick.T)
            {
                break;   // 头尾行数不变：诊断行放得进现有余量
            }
            pick = next;
        }

        string Assemble((int H, int T, int HeadEnd, int TailStart) p, bool withDiags)
        {
            var sb = new StringBuilder(Math.Min(maxChars + 64, total));
            sb.Append(text, 0, p.HeadEnd);
            if (p.H == 0 && p.HeadEnd > 0)
            {
                sb.Append('…');   // 首行在行内被截断
            }
            if (p.TailStart > p.HeadEnd)
            {
                EnsureNewline(sb);
                if (withDiags && errorBoost)
                {
                    // 诊断块只能用"余量 − 头 − 尾"之外的部分
                    AppendDiagnostics(sb, Scan(p.H, n - p.T), limit - (total - p.TailStart));
                }
                if (p.T == 0)
                {
                    sb.Append('…');   // 末行在行内被截断
                }
                sb.Append(text, p.TailStart, total - p.TailStart);
            }
            EnsureNewline(sb);
            sb.Append(BuildHint(p.H + 1, n - p.T, p.TailStart - p.HeadEnd, hint));
            return sb.ToString();
        }

        var result = Assemble(pick, withDiags: true);
        if (result.Length <= maxChars)
        {
            return result;
        }
        // 兜底（实际提示行比预估长等极端情形）：先放弃诊断行，再逐行让出尾部
        result = Assemble(pick, withDiags: false);
        var t = pick.T;
        while (result.Length > maxChars && t > 0)
        {
            t--;
            result = Assemble((pick.H, t, pick.HeadEnd, (int)cum[n - t]), withDiags: false);
        }
        return result.Length <= maxChars ? result : result[..CutForward(result, maxChars)];
    }

    /// <summary>提示行：省略了第几行到第几行、多少字符，以及取回办法。</summary>
    private static string BuildHint(int firstOmitted, int lastOmitted, long omittedChars, string? hint) =>
        firstOmitted == lastOmitted
            ? $"…（已省略第 {Line(firstOmitted)} 行的部分内容，共 {Num(omittedChars)} 字符{hint}）"
            : $"…（已省略第 {Line(firstOmitted)}~{Line(lastOmitted)} 行，共 {Num(omittedChars)} 字符{hint}）";

    private static string Num(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    /// <summary>行号用纯数字：模型要拿它去对输出里的行，不能带千分位。</summary>
    private static string Line(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static void EnsureNewline(StringBuilder sb)
    {
        if (sb.Length > 0 && sb[^1] != '\n')
        {
            sb.Append('\n');
        }
    }

    /// <summary>
    /// 省略段 [fromLine0, toLine0) 里的诊断行。错误逐条记下最早的 <see cref="MaxDiagnosticLines"/> 条；
    /// 其余诊断（警告等）按类别合并——带代码的按代码（warning CS8632），不带的按去掉数字后的行文本。
    /// 整段都扫：错误可能排在几百条警告后面，只看前几条诊断会全是警告。
    /// </summary>
    private static Diagnostics ScanDiagnostics(string text, List<int> starts, List<int> ends, int fromLine0, int toLine0)
    {
        var errors = new List<string>();
        var entries = new List<(string Line, int Count)>();   // 警告等：类别出现的先后顺序
        var indexOfKey = new Dictionary<string, int>(StringComparer.Ordinal);
        var matched = 0;
        var errorCount = 0;
        var capped = toLine0 - fromLine0 > DiagnosticScanLineCap;
        var last = Math.Min(toLine0, fromLine0 + DiagnosticScanLineCap);
        for (var i = fromLine0; i < last; i++)
        {
            if (!IsDiagnostic(text, starts, ends, i))
            {
                continue;
            }
            matched++;
            if (IsErrorLine(text, starts, ends, i))
            {
                errorCount++;
                if (errors.Count < MaxDiagnosticLines)
                {
                    errors.Add(Preview(text, starts[i], ends[i], i));
                }
            }
            else
            {
                var (start, end) = LineBounds(text, starts[i], ends[i]);
                var key = WarningKey(text, start, end);
                if (indexOfKey.TryGetValue(key, out var k))
                {
                    entries[k] = (entries[k].Line, entries[k].Count + 1);
                }
                else
                {
                    indexOfKey[key] = entries.Count;
                    entries.Add((Preview(text, starts[i], ends[i], i), 1));
                }
            }
        }

        var listed = errors.Select(e => new Entry(e, 1)).ToList();
        for (var k = 0; k < entries.Count && listed.Count < MaxDiagnosticLines; k++)
        {
            var (line, count) = entries[k];
            listed.Add(count > 1
                ? new Entry(line + $"（同类共 {Num(count)}{(capped ? "+" : "")} 条，此为首条）", count)
                : new Entry(line, 1));
        }
        return new Diagnostics(matched, errorCount, capped, listed);
    }

    /// <summary>诊断块要从余量里扣除的字符数：说明行按最长形态，各条按实际长度。</summary>
    private static int DiagReserve(Diagnostics diags) =>
        Header(diags, 0).Length + 1 + diags.Entries.Sum(e => e.Line.Length + 1);

    /// <summary>
    /// 诊断块的说明行。<paramref name="represented"/> 是实际列出的条目代表的诊断行数
    /// （合并后的同类警告按同类条数算），没列上的在说明里注明还有多少条。
    /// </summary>
    private static string Header(Diagnostics diags, int represented)
    {
        var plus = diags.Capped ? "+" : "";
        if (!diags.Capped && diags.Matched == represented && diags.Entries.All(e => e.Count == 1))
        {
            return $"…（省略段内有 {Num(diags.Matched)} 条诊断行）";
        }
        var sb = new StringBuilder("…（省略段内共 ").Append(Num(diags.Matched)).Append(plus).Append(" 条诊断行");
        if (diags.Errors > 0)
        {
            sb.Append("，其中错误 ").Append(Num(diags.Errors)).Append(plus).Append(" 条");
        }
        if (diags.Matched - represented > 0)
        {
            sb.Append("；另有 ").Append(Num(diags.Matched - represented)).Append(plus).Append(" 条未列出");
        }
        return sb.Append("）").ToString();
    }

    /// <summary>
    /// 诊断块：一行说明 + 逐条"行号: 内容"。放不下的条目不列（排在后面的先让），并在说明里注明未列出条数。
    /// ceiling 是"头 + 诊断块"允许占用的总长。
    /// </summary>
    private static void AppendDiagnostics(StringBuilder sb, Diagnostics diags, int ceiling)
    {
        if (diags.Entries.Count == 0)
        {
            return;
        }
        // 说明行按最长形态（一条都没列）预留，再从前往后保留放得下的条目
        var headerRoom = Header(diags, 0).Length + 1;
        var used = 0;
        var keep = 0;
        while (keep < diags.Entries.Count
               && used + diags.Entries[keep].Line.Length + 1 + headerRoom <= ceiling - sb.Length)
        {
            used += diags.Entries[keep].Line.Length + 1;
            keep++;
        }
        if (keep == 0)
        {
            return;
        }
        var represented = diags.Entries.Take(keep).Sum(e => e.Count);
        var header = Header(diags, represented);
        if (sb.Length + header.Length + 1 + used > ceiling)
        {
            return;
        }
        sb.Append(header).Append('\n');
        foreach (var entry in diags.Entries.Take(keep))
        {
            sb.Append(entry.Line).Append('\n');
        }
    }

    private static bool IsDiagnostic(string text, List<int> starts, List<int> ends, int line0)
    {
        var (start, end) = LineBounds(text, starts[line0], ends[line0]);
        var line = text.AsSpan(start, end - start);
        if (line.IndexOfAny(DiagnosticFirstChars) < 0)
        {
            return false;
        }
        try
        {
            return DiagnosticPattern.IsMatch(line) || SeverityCodePattern.IsMatch(line);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;   // 单行匹配超时：当作非诊断行，不因诊断补采拖住截断
        }
    }

    /// <summary>诊断行是不是错误：有显式的"级别 + 代码"时以级别为准，否则看行里有没有错误关键词。</summary>
    private static bool IsErrorLine(string text, List<int> starts, List<int> ends, int line0)
    {
        var (start, end) = LineBounds(text, starts[line0], ends[line0]);
        try
        {
            var severity = SeverityCodePattern.Match(text, start, end - start);
            if (severity.Success)
            {
                return !severity.Groups["sev"].Value.StartsWith("w", StringComparison.OrdinalIgnoreCase);
            }
            return ErrorPattern.IsMatch(text.AsSpan(start, end - start));
        }
        catch (RegexMatchTimeoutException)
        {
            return true;    // 判不出来时按错误处理：宁可多列，不漏
        }
    }

    /// <summary>合并同类警告用的类别键。</summary>
    private static string WarningKey(string text, int start, int end)
    {
        try
        {
            var severity = SeverityCodePattern.Match(text, start, end - start);
            if (severity.Success)
            {
                return "code:" + severity.Groups["code"].Value.ToUpperInvariant();
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // 退到按行文本归类
        }
        return "text:" + DigitsCollapsed(text.AsSpan(start, end - start));
    }

    /// <summary>去掉行尾换行符、把连续的数字并成一个 #、空白并成一个空格，最多取 100 个字符：只差行号、序号的行归成一类。</summary>
    private static string DigitsCollapsed(ReadOnlySpan<char> line)
    {
        var sb = new StringBuilder(Math.Min(line.Length, 112));
        var i = 0;
        while (i < line.Length && sb.Length < 100)
        {
            var c = line[i];
            if (char.IsDigit(c))
            {
                sb.Append('#');
                while (i < line.Length && char.IsDigit(line[i]))
                {
                    i++;
                }
            }
            else if (char.IsWhiteSpace(c))
            {
                sb.Append(' ');
                while (i < line.Length && char.IsWhiteSpace(line[i]))
                {
                    i++;
                }
            }
            else
            {
                sb.Append(c);
                i++;
            }
        }
        return sb.ToString();
    }

    /// <summary>去掉行尾换行符后的行范围。</summary>
    private static (int Start, int End) LineBounds(string text, int start, int end)
    {
        while (end > start && (text[end - 1] == '\n' || text[end - 1] == '\r'))
        {
            end--;
        }
        return (start, end);
    }

    /// <summary>"  L{行号}: {行内容}"，行内容最多 <see cref="DiagnosticLineChars"/> 个字符。</summary>
    private static string Preview(string text, int start, int end, int line0)
    {
        (start, end) = LineBounds(text, start, end);
        var cut = Math.Min(end, start + DiagnosticLineChars);
        string body;
        if (cut >= end)
        {
            body = text[start..end];
        }
        else
        {
            if (cut > start && char.IsHighSurrogate(text[cut - 1]))
            {
                cut--;
            }
            body = text[start..cut] + "…";
        }
        return $"  L{Line(line0 + 1)}: {body}";
    }

    /// <summary>从 start 向后截到 cut，不把代理对从中间切开。</summary>
    private static int CutForward(string text, int cut)
    {
        cut = Math.Clamp(cut, 0, text.Length);
        if (cut > 0 && cut < text.Length && char.IsHighSurrogate(text[cut - 1]))
        {
            cut--;
        }
        return cut;
    }

    /// <summary>从末尾向前保留到 start，不把代理对从中间切开。</summary>
    private static int CutBackward(string text, int start)
    {
        start = Math.Clamp(start, 0, text.Length);
        if (start > 0 && start < text.Length && char.IsLowSurrogate(text[start]))
        {
            start++;
        }
        return start;
    }
}
