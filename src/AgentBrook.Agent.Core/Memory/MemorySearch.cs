using System.Text;

namespace AgentBrook.Agent.Memory;

/// <summary>
/// 记忆检索的打分（doc/Capability/01 §4.5）：按词重叠打分，纯函数。
/// 分词：连续的 ASCII 字母 / 数字串（≥ 2 字符）+ 中文 2-gram（孤立的单词按单字）。
/// score = 3 × |查询词 ∩ 标题词| + |查询词 ∩ 正文词|；并列时取时间更新的。
/// </summary>
public static class MemorySearch
{
    /// <summary>默认返回条数与上限。</summary>
    public const int DefaultLimit = 5;
    public const int MaxLimit = 20;

    /// <summary>一次检索返回的总字符上限：单条不截断，放不下的条目不返回并注明。</summary>
    public const int MaxResultChars = 24_000;

    public sealed record Hit(MemoryEntry Entry, int Score);

    /// <summary>分词：ASCII 词小写去重；中文等连续的非 ASCII 字符取 2-gram。</summary>
    public static HashSet<string> Tokenize(string? text)
    {
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(text))
        {
            return tokens;
        }
        var ascii = new StringBuilder();
        var cjk = new StringBuilder();

        void Flush()
        {
            if (ascii.Length >= 2)
            {
                tokens.Add(ascii.ToString().ToLowerInvariant());
            }
            ascii.Clear();
            if (cjk.Length >= 2)
            {
                var run = cjk.ToString();
                for (var i = 0; i + 1 < run.Length; i++)
                {
                    tokens.Add(run.Substring(i, 2));
                }
            }
            else if (cjk.Length == 1)
            {
                tokens.Add(cjk.ToString());   // 孤立的单个汉字
            }
            cjk.Clear();
        }

        foreach (var ch in text)
        {
            if (ch < 0x80)
            {
                if (char.IsLetterOrDigit(ch))
                {
                    ascii.Append(ch);
                    continue;
                }
                Flush();   // 标点、空白：分隔
            }
            else if (char.IsLetterOrDigit(ch))
            {
                if (ascii.Length > 0)
                {
                    Flush();
                }
                cjk.Append(ch);
            }
            else
            {
                Flush();   // 全角标点、空格：分隔
            }
        }
        Flush();
        return tokens;
    }

    /// <summary>给条目打分并排序（只返回有命中的；并列取序号更大即更新的）。</summary>
    public static List<Hit> Rank(IEnumerable<MemoryEntry> entries, string query)
    {
        var q = Tokenize(query);
        if (q.Count == 0)
        {
            return [];
        }
        var hits = new List<Hit>();
        foreach (var e in entries)
        {
            var title = Tokenize(e.Title);
            var body = Tokenize(e.Body);
            var inTitle = q.Count(t => title.Contains(t));
            var inBody = q.Count(t => body.Contains(t));
            var score = 3 * inTitle + inBody;
            if (score > 0)
            {
                hits.Add(new Hit(e, score));
            }
        }
        return hits
            .OrderByDescending(h => h.Score)
            .ThenByDescending(h => h.Entry.Seq)
            .ToList();
    }

    /// <summary>查询词在一段自由文本里的命中个数（其他记忆文件的整体命中判断）。</summary>
    public static int CountHits(string? text, string query)
    {
        var q = Tokenize(query);
        if (q.Count == 0 || string.IsNullOrEmpty(text))
        {
            return 0;
        }
        var tokens = Tokenize(text);
        return q.Count(tokens.Contains);
    }
}
