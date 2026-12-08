using System.ComponentModel;
using System.Text;
using AgentBrook.Agent.Infrastructure;
using AgentBrook.Agent.Memory;

namespace AgentBrook.Agent.Tools;

/// <summary>
/// 模型可见的记忆维护工具：读取、检索、置顶、覆写、追加 Markdown 记忆文件。
/// 只允许操作 memory 目录下的 .md 文件。
/// 文件改写共用一把进程内的锁：同一轮里并行调用多个改写工具时不会互相覆盖。
/// </summary>
public sealed class MemoryTools
{
    /// <summary>memory_write 覆写前保留的备份份数。</summary>
    public const int MaxBackups = 20;

    private static readonly SemaphoreSlim WriteGate = new(1, 1);
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private readonly MarkdownMemoryProvider _provider;
    private readonly string _memoryDir;

    public MemoryTools(Workspace workspace, MarkdownMemoryProvider provider)
    {
        _memoryDir = workspace.MemoryDir;
        _provider = provider;
    }

    [Description("读取智能体的长期记忆。不带参数返回 MEMORY.md 全部条目的标题索引（#序号 [时间] 标题）；" +
        "指定 filename 返回该记忆文件的原文分段（截断提示里给出下一段的 offset），不截头。")]
    public async Task<string> memory_read(
        [Description("记忆文件名，如 MEMORY.md；留空返回标题索引")] string? filename = null,
        [Description("从全文第几个字符开始读（默认 0）。上一次返回的截断提示里会给出下一段的 offset")] int offset = 0,
        [Description("本次最多读取的字符数，默认 24000")] int max_chars = 24_000)
    {
        if (string.IsNullOrWhiteSpace(filename))
        {
            var entries = _provider.LoadCoreEntries();
            if (entries.Count == 0)
            {
                return "（MEMORY.md 里没有带时间戳的条目。需要原文时用 memory_read filename=MEMORY.md 分段读取。）";
            }
            var index = new StringBuilder($"MEMORY.md 共 {entries.Count} 条（#序号 [时间] 标题）。需要某条的全文时用 memory_search；读原文用 memory_read filename=MEMORY.md offset=…。\n");
            foreach (var e in entries)
            {
                index.Append('#').Append(e.Seq).Append(" [").Append(e.CreatedAt.ToString("yyyy-MM-dd HH:mm")).Append(']')
                    .Append(e.Pinned ? " [pin]" : "").Append(' ').Append(e.Title).Append('\n');
            }
            return index.ToString().TrimEnd();
        }

        var path = SafePath(filename);
        if (!File.Exists(path))
        {
            return $"记忆文件不存在：{Path.GetFileName(path)}。现有：{string.Join("、", _provider.ListFiles())}";
        }
        return FileTools.Slice(await File.ReadAllTextAsync(path), offset, max_chars);
    }

    [Description("按关键词检索长期记忆：在 MEMORY.md 的全部条目里找（包括只列了标题、没有注入全文的条目），返回匹配条目的全文。" +
        "记不清细节，或标题索引里有与当前任务相关的条目时使用。")]
    public string memory_search(
        [Description("关键词，可用空格分隔多个；中英文均可")] string query,
        [Description("最多返回几条（默认 5，上限 20）")] int limit = MemorySearch.DefaultLimit)
    {
        var q = (query ?? "").Trim();
        if (q.Length == 0)
        {
            return "请给出要检索的关键词。";
        }
        limit = Math.Clamp(limit, 1, MemorySearch.MaxLimit);
        var hits = MemorySearch.Rank(_provider.LoadCoreEntries(), q);

        var sb = new StringBuilder();
        var shown = 0;
        foreach (var hit in hits)
        {
            var line = Formatted(hit.Entry);
            if (shown >= limit || sb.Length + line.Length + 1 > MemorySearch.MaxResultChars)
            {
                break;
            }
            sb.Append(line).Append('\n');
            shown++;
        }
        var unlisted = hits.Count - shown;
        if (shown == 0)
        {
            sb.Append($"没有匹配的条目（查询：{q}）。可换关键词再试，或用 memory_read() 看全部标题。\n");
        }
        else
        {
            sb.Insert(0, $"找到 {hits.Count} 条相关记忆（查询：{q}）" + (unlisted > 0 ? $"，以下显示 {shown} 条" : "") + "：\n");
            if (unlisted > 0)
            {
                sb.Append($"（另有 {unlisted} 条未显示：换更具体的关键词，或调大 limit 可看到。）\n");
            }
        }
        AppendOtherFileHits(sb, q);
        return sb.ToString().TrimEnd();
    }

    /// <summary>其他记忆文件不是条目结构：只报"哪个文件命中了几个关键词"并给出取回办法。</summary>
    private void AppendOtherFileHits(StringBuilder sb, string query)
    {
        var mentions = new List<(string Name, int Hits)>();
        foreach (var name in _provider.ListFiles())
        {
            if (string.Equals(name, MarkdownMemoryProvider.CoreFileName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            var n = MemorySearch.CountHits(_provider.ReadFileSafe(Path.Combine(_memoryDir, name)), query);
            if (n > 0)
            {
                mentions.Add((name, n));
            }
        }
        if (mentions.Count == 0)
        {
            return;
        }
        sb.Append("其他记忆文件里也有命中：\n");
        foreach (var (name, n) in mentions.OrderByDescending(m => m.Hits))
        {
            sb.Append($"- {name}（命中 {n} 个关键词；用 memory_read filename={name} 读取）\n");
        }
    }

    private static string Formatted(MemoryEntry e) =>
        $"#{e.Seq} {(e.RawText.StartsWith("- ", StringComparison.Ordinal) ? e.RawText[2..] : e.RawText)}";

    [Description("把一条记忆置顶或取消置顶（就地改写，不改序号）。置顶条目始终全文注入，适合长期有效的硬约束与核心事实；" +
        "发现只在标题索引里的长期事实时用它置顶。同一轮可以并行置顶多条。")]
    public async Task<string> memory_pin(
        [Description("条目序号（标题索引里 # 后面的数字）")] int seq,
        [Description("true 置顶，false 取消置顶")] bool pinned = true)
    {
        var path = Path.Combine(_memoryDir, MarkdownMemoryProvider.CoreFileName);
        if (!File.Exists(path))
        {
            return "记忆文件 MEMORY.md 不存在。";
        }
        await WriteGate.WaitAsync();
        try
        {
            var text = await File.ReadAllTextAsync(path);
            var entries = MemoryEntry.Parse(text, out _);
            var entry = entries.FirstOrDefault(e => e.Seq == seq);
            if (entry is null)
            {
                return entries.Count == 0
                    ? "MEMORY.md 里没有带时间戳的条目。"
                    : $"没有序号为 {seq} 的记忆条目（共 {entries.Count} 条）。序号见 memory_read() 的标题索引。";
            }
            if (entry.Pinned == pinned)
            {
                return $"#{seq} 已经是{(pinned ? "置顶" : "未置顶")}状态，未改动。";
            }

            // 只改这一行的时间戳标记，其余逐字不变：定位第 seq 个条目行
            var lines = text.Split('\n');
            var seen = 0;
            var replaced = false;
            for (var i = 0; i < lines.Length; i++)
            {
                if (MemoryEntry.IsEntryHead(lines[i]))
                {
                    seen++;
                }
                if (seen == seq && lines[i].TrimEnd('\r') == entry.Line)
                {
                    var cr = lines[i].EndsWith('\r') ? "\r" : "";
                    lines[i] = entry.WithPin(pinned) + cr;
                    replaced = true;
                    break;
                }
            }
            if (!replaced)
            {
                return $"未能定位 #{seq} 的原文行，未改动。";
            }
            await File.WriteAllTextAsync(path, string.Join('\n', lines), Utf8NoBom);
            return (pinned ? "已置顶 " : "已取消置顶 ") + $"#{seq}（{entry.Title}）。";
        }
        finally
        {
            WriteGate.Release();
        }
    }

    [Description("覆写一个记忆文件的内容（.md 后缀自动补全）。用于整理、重写记忆。覆盖前会自动备份到 memory/archive/。")]
    public async Task<string> memory_write(
        [Description("记忆文件名，如 MEMORY.md 或 project-notes.md")] string filename,
        [Description("完整的 Markdown 内容（将整体覆盖原文件）")] string content)
    {
        var path = SafePath(filename);
        await WriteGate.WaitAsync();
        try
        {
            if (File.Exists(path))
            {
                Backup(path);
            }
            // 尾部补换行：否则下一次 memory_append 会粘连到末条上
            var text = (content ?? "").TrimEnd() + "\n";
            await File.WriteAllTextAsync(path, text, Utf8NoBom);
            return $"已写入 memory/{Path.GetFileName(path)}（{text.Length:N0} 字符）。";
        }
        finally
        {
            WriteGate.Release();
        }
    }

    [Description("向记忆文件追加一条要点（自动加时间戳）。用于记录用户偏好、项目事实、经验教训等值得长期记住的信息。" +
        "长期有效的硬约束与核心事实把 pin 设为 true（始终全文注入）。")]
    public async Task<string> memory_append(
        [Description("记忆文件名，通常为 MEMORY.md")] string filename,
        [Description("要追加的要点（写成\"标题：正文\"最便于检索；换行会被合并成空格）")] string note,
        [Description("是否置顶（默认 false）")] bool pin = false)
    {
        var path = SafePath(filename);
        // 一条一行：换行归一为空格
        var text = string.Join(' ', (note ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        if (text.Length == 0)
        {
            return "note 为空，未写入。";
        }
        await WriteGate.WaitAsync();
        try
        {
            var existing = File.Exists(path) ? await File.ReadAllTextAsync(path) : "";
            if (!string.IsNullOrWhiteSpace(existing))
            {
                // 正文完全相同的条目已存在：不重复写
                var duplicate = MemoryEntry.Parse(existing, out _)
                    .FirstOrDefault(e => string.Equals(e.Note, text, StringComparison.Ordinal));
                if (duplicate is not null)
                {
                    return $"已有完全相同的条目（#{duplicate.Seq}），未重复写入。";
                }
            }

            var sb = new StringBuilder();
            if (existing.Length > 0 && !existing.EndsWith('\n'))
            {
                sb.Append('\n');   // 旧文件没有尾换行：先补上，避免粘连到末条
            }
            sb.Append(MemoryEntry.FormatLine(DateTime.Now, pin, text)).Append('\n');
            await File.AppendAllTextAsync(path, sb.ToString(), Utf8NoBom);
            return $"已追加到 memory/{Path.GetFileName(path)}{(pin ? "（已置顶）" : "")}。";
        }
        finally
        {
            WriteGate.Release();
        }
    }

    /// <summary>覆写前备份到 memory/archive/&lt;名&gt;-&lt;时间&gt;.md，每个文件名只保留最近 <see cref="MaxBackups"/> 份。</summary>
    private void Backup(string path)
    {
        var dir = Path.Combine(_memoryDir, "archive");
        Directory.CreateDirectory(dir);
        var stem = Path.GetFileNameWithoutExtension(path);
        var backup = Path.Combine(dir, $"{stem}-{DateTime.Now:yyyyMMdd-HHmmss-fff}.md");
        File.Copy(path, backup, overwrite: true);
        var olds = Directory.GetFiles(dir, $"{stem}-*.md")
            .OrderByDescending(f => Path.GetFileName(f), StringComparer.Ordinal)
            .Skip(MaxBackups);
        foreach (var old in olds)
        {
            try { File.Delete(old); } catch { }
        }
    }

    private string SafePath(string filename)
    {
        var name = Path.GetFileName(filename.Trim());
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("文件名不能为空。");
        }
        if (!name.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
        {
            name += ".md";
        }
        return Path.Combine(_memoryDir, name);
    }
}
