using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace AgentBrook.Agent.Infrastructure;

/// <summary>run_command 输出过滤的结果：过滤后的文本，以及写进输出头的说明（没有生效的过滤时说明为空）。</summary>
public sealed record OutputFilterResult(string Stdout, string Stderr, string StdoutNote, string StderrNote);

/// <summary>正则过滤超出总预算或单次匹配超时（doc/Capability/01 §3.4）。</summary>
public sealed class OutputFilterTimeoutException(string message) : TimeoutException(message);

/// <summary>
/// run_command 的输出过滤：grep（只保留命中的行）→ tail_lines（只保留最后 N 行）。纯函数，可单测。
/// 过滤在进程内做，不往命令里拼 | grep：Windows 的 cmd 没有 grep，也不新增 shell 注入面。
/// </summary>
public static class OutputFilters
{
    /// <summary>tail_lines 的上限。</summary>
    public const int MaxTailLines = 5_000;

    /// <summary>每处理多少行检查一次总预算。</summary>
    public const int BudgetCheckEveryLines = 1_000;

    /// <summary>单个匹配调用的超时：兜住单行内的灾难性回溯。</summary>
    public static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(2);

    /// <summary>整次过滤的总预算。.NET 的 MatchTimeout 按单次匹配调用计时，逐行匹配时每行都会重新计时，
    /// 所以必须另设总预算，否则一个"每行要 1.9 秒"的正则乘上十万行照样卡死。</summary>
    public static readonly TimeSpan TotalBudget = TimeSpan.FromSeconds(2);

    /// <summary>编译 grep 正则（忽略大小写）。非法正则返回 null 并给出错误说明——此时不应执行命令。</summary>
    public static Regex? CompileGrep(string? pattern, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return null;
        }
        try
        {
            return new Regex(pattern.Trim(),
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout);
        }
        catch (ArgumentException ex)
        {
            error = $"grep 不是合法的正则表达式（命令未执行）：{ex.Message}";
            return null;
        }
    }

    public static int NormalizeTailLines(int tailLines) => Math.Clamp(tailLines, 0, MaxTailLines);

    /// <summary>
    /// 对两个输出流应用过滤。超预算或单次匹配超时抛 <see cref="OutputFilterTimeoutException"/>。
    /// </summary>
    /// <param name="tailLines">已经归一化的行数（0 = 不裁）。</param>
    public static OutputFilterResult Apply(string stdout, string stderr, Regex? grep, int tailLines,
        TimeSpan? totalBudget = null, TimeProvider? time = null)
    {
        var clock = time ?? TimeProvider.System;
        var budget = totalBudget ?? TotalBudget;
        var deadline = clock.GetUtcNow().Add(budget);
        long processed = 0;
        try
        {
            var (so, soNote) = FilterStream(stdout, grep, tailLines, deadline, budget, clock, ref processed);
            var (se, seNote) = FilterStream(stderr, grep, tailLines, deadline, budget, clock, ref processed);
            return new OutputFilterResult(so, se, soNote, seNote);
        }
        catch (RegexMatchTimeoutException)
        {
            throw new OutputFilterTimeoutException($"单个匹配超过 {MatchTimeout.TotalSeconds:N0} 秒");
        }
    }

    private static (string Text, string Note) FilterStream(string text, Regex? grep, int tailLines,
        DateTimeOffset deadline, TimeSpan budget, TimeProvider clock, ref long processed)
    {
        if (text.Length == 0)
        {
            return ("", "");   // 本来就没有输出：不产生"命中 0 行"这类噪音
        }
        if (grep is not null)
        {
            var kept = new Queue<(int Start, int End)>();
            long matched = 0;
            var i = 0;
            while (i < text.Length)
            {
                var nl = text.IndexOf('\n', i);
                var end = nl < 0 ? text.Length : nl + 1;
                var lineEnd = end;
                while (lineEnd > i && (text[lineEnd - 1] == '\n' || text[lineEnd - 1] == '\r'))
                {
                    lineEnd--;
                }
                // 整行作为一个独立输入去匹配：^ $ 的含义就是"行首 / 行尾"
                if (grep.IsMatch(text.AsSpan(i, lineEnd - i)))
                {
                    matched++;
                    kept.Enqueue((i, end));
                    if (tailLines > 0 && kept.Count > tailLines)
                    {
                        kept.Dequeue();
                    }
                }
                processed++;
                if (processed % BudgetCheckEveryLines == 0 && clock.GetUtcNow() > deadline)
                {
                    throw new OutputFilterTimeoutException($"逐行匹配累计超过 {budget.TotalSeconds:N0} 秒");
                }
                i = end;
            }
            var pattern = grep.ToString();
            var note = tailLines > 0 && matched > tailLines
                ? $"grep \"{pattern}\"：命中 {matched.ToString("N0", CultureInfo.InvariantCulture)} 行，只保留最后 {tailLines.ToString("N0", CultureInfo.InvariantCulture)} 行"
                : $"grep \"{pattern}\"：命中 {matched.ToString("N0", CultureInfo.InvariantCulture)} 行";
            if (matched == 0)
            {
                return ("", note);
            }
            var sb = new StringBuilder();
            foreach (var (start, end) in kept)
            {
                sb.Append(text, start, end - start);
            }
            return (sb.ToString(), note);
        }

        if (tailLines > 0)
        {
            // 末尾换行符是最后一行的结束符而不是分隔符：从它之前开始数
            var end = text.Length;
            if (end > 0 && text[end - 1] == '\n')
            {
                end--;
            }
            var idx = end;
            var seen = 0;
            while (idx > 0 && seen < tailLines)
            {
                idx--;
                if (text[idx] == '\n')
                {
                    seen++;
                }
            }
            if (seen >= tailLines)
            {
                var lines = text.AsSpan().Count('\n') + (text.Length > 0 && text[^1] != '\n' ? 1 : 0);
                return (text[(idx + 1)..],
                    $"只保留最后 {tailLines.ToString("N0", CultureInfo.InvariantCulture)} 行（共 {lines.ToString("N0", CultureInfo.InvariantCulture)} 行）");
            }
        }
        return (text, "");
    }
}
