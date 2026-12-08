using System.Text;

namespace AgentBrook.Agent.Memory;

/// <summary>一次注入规划的结果：注入文本与统计（供日志与工具展示）。</summary>
/// <param name="Text">注入块（不含提供器的前导说明）。</param>
/// <param name="Total">条目总数。</param>
/// <param name="Full">全文注入的条数。</param>
/// <param name="TitleOnly">只列标题的条数（含因索引过长而未列标题的 <paramref name="HiddenTitles"/>）。</param>
/// <param name="HiddenTitles">索引过长时连标题都没列出的条数。</param>
public sealed record MemoryPlan(string Text, int Total, int Full, int TitleOnly, int HiddenTitles)
{
    public int ListedTitles => TitleOnly - HiddenTitles;
}

/// <summary>
/// 记忆注入规划（doc/Capability/01 §4.4）：置顶条目全进，其余从最新往旧整条累加，放不下的只列标题。
/// 纯函数、确定性：同样的文件内容永远得到同样的注入块——注入块在系统提示的最末尾，
/// 它一变整段历史的前缀缓存就失效，所以不能掺入任何随回合变化的东西。
/// </summary>
public static class MemoryInjection
{
    /// <summary>标题索引最多占预算的比例；超过时只列最新部分。</summary>
    public const double IndexBudgetRatio = 0.4;

    public const string IndexHeading = "#### 仅标题（需要细节时用 memory_search）";

    private const string IndexOverflowNote = "…（更早 {0} 条未列标题，请用 memory_search）";

    private const string TruncatedNote = "…（该置顶条目过长，此处截断；用 memory_read filename={0} 或 memory_search 取全文）";

    private sealed record IndexPart(int Length, int Hidden, IReadOnlyList<MemoryEntry> Listed);

    /// <summary>
    /// 规划一个核心记忆文件的注入块。
    /// </summary>
    /// <param name="entries">按文件顺序解析出的条目（序号从 1 起）。</param>
    /// <param name="preamble">第一条之前的前言，原样注入。</param>
    /// <param name="fileLabel">展示用文件名，如 memory/MEMORY.md。</param>
    /// <param name="budget">注入块的总字符预算。</param>
    public static MemoryPlan Build(IReadOnlyList<MemoryEntry> entries, string preamble, string fileLabel, int budget)
    {
        var total = entries.Count;
        if (total == 0)
        {
            return new MemoryPlan("", 0, 0, 0, 0);
        }
        budget = Math.Max(0, budget);
        var pinned = entries.Where(e => e.Pinned).ToList();                                   // 文件顺序（旧 → 新）
        var others = entries.Where(e => !e.Pinned).OrderByDescending(e => e.Seq).ToList();     // 新 → 旧
        var selected = new HashSet<int>(pinned.Select(e => e.Seq));                            // 全文注入的条目
        var cut = new Dictionary<int, string>();                                               // 被截断的置顶条目

        string Header(int full, int titleOnly) => titleOnly == 0
            ? $"### {fileLabel}（共 {total} 条，全部全文）\n"
            : $"### {fileLabel}（共 {total} 条：{full} 条全文，其余 {titleOnly} 条仅列标题）\n";

        var preambleLen = string.IsNullOrWhiteSpace(preamble) ? 0 : preamble.TrimEnd().Length + 1;

        // 标题索引：只给未入选的条目，从最新往旧列；合计超过预算 40% 时只列最新部分并注明
        IndexPart Index(HashSet<int> sel)
        {
            var rest = others.Concat(pinned).Where(e => !sel.Contains(e.Seq)).OrderByDescending(e => e.Seq).ToList();
            var cap = (int)(budget * IndexBudgetRatio);
            var used = 0;
            var listed = new List<MemoryEntry>();
            foreach (var e in rest)
            {
                var len = TitleLineLength(e);
                if (used + len > cap)
                {
                    break;
                }
                used += len;
                listed.Add(e);
            }
            var hidden = rest.Count - listed.Count;
            if (hidden > 0)
            {
                used += string.Format(IndexOverflowNote, hidden).Length + 1;
            }
            return new IndexPart(used, hidden, listed);
        }

        int Fixed(HashSet<int> sel)
        {
            var titleOnly = total - sel.Count;
            var len = Header(sel.Count, titleOnly).Length + preambleLen;
            if (titleOnly > 0)
            {
                len += IndexHeading.Length + 1 + Index(sel).Length;
            }
            return len;
        }

        int Used(HashSet<int> sel) =>
            entries.Where(e => sel.Contains(e.Seq) && !cut.ContainsKey(e.Seq)).Sum(e => e.Size);

        // 1) 置顶条目先就位；放不下时从最旧的开始让位（降为仅标题），只剩一条还放不下才截断它
        while (true)
        {
            var room = budget - Fixed(selected);
            if (Used(selected) <= room)
            {
                break;
            }
            var whole = pinned.Where(e => selected.Contains(e.Seq) && !cut.ContainsKey(e.Seq))
                .OrderBy(e => e.Seq).ToList();
            if (whole.Count == 0)
            {
                break;
            }
            if (whole.Count > 1)
            {
                selected.Remove(whole[0].Seq);
                continue;
            }
            var only = whole[0];
            var note = string.Format(TruncatedNote, fileLabel);
            var keep = Math.Max(0, room - note.Length - 2);
            if (keep >= only.RawText.Length)
            {
                break;   // 实际放得下
            }
            cut[only.Seq] = only.RawText[..Math.Min(keep, only.RawText.Length)].TrimEnd() + "\n" + note;
            break;
        }

        // 2) 其余条目从最新往旧整条累加；每多进一条全文，索引就少一行——迭代到放不下为止
        while (true)
        {
            var next = others.FirstOrDefault(e => !selected.Contains(e.Seq));
            if (next is null || Used(selected) + next.Size > budget - Fixed(selected))
            {
                break;
            }
            selected.Add(next.Seq);
        }

        // 3) 组装：节标题 → 前言 → 全文条目（按文件顺序）→ 仅标题（按文件顺序）
        var sb = new StringBuilder(Math.Min(budget + 256, 1 << 20));
        var titleOnlyCount = total - selected.Count;
        sb.Append(Header(selected.Count, titleOnlyCount));
        if (preambleLen > 0)
        {
            sb.Append(preamble.TrimEnd()).Append('\n');
        }
        foreach (var e in entries.Where(e => selected.Contains(e.Seq)))
        {
            sb.Append(cut.TryGetValue(e.Seq, out var text) ? text : e.RawText).Append('\n');
        }
        var hiddenTitles = 0;
        if (titleOnlyCount > 0)
        {
            var index = Index(selected);
            hiddenTitles = index.Hidden;
            sb.Append(IndexHeading).Append('\n');
            foreach (var e in index.Listed.OrderBy(e => e.Seq))
            {
                sb.Append('#').Append(e.Seq).Append(' ').Append(e.Title).Append('\n');
            }
            if (hiddenTitles > 0)
            {
                sb.Append(string.Format(IndexOverflowNote, hiddenTitles)).Append('\n');
            }
        }
        return new MemoryPlan(sb.ToString(), total, selected.Count, titleOnlyCount, hiddenTitles);
    }

    private static int TitleLineLength(MemoryEntry e) => "#".Length + e.Seq.ToString().Length + " ".Length + e.Title.Length + "\n".Length;
}
