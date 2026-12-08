namespace AgentBrook.Agent.Infrastructure;

/// <summary>一个目录（或一类目录合计）的体积。Key 为分类键，RelativePath 为相对工作区根的路径。</summary>
public sealed record UsageItem(string Key, string RelativePath, long Bytes);

/// <summary>
/// 可清理中间产物的任务目录（doc/Capability/01 §8.2）：有 deliverables/，且交付文件超过
/// <see cref="WorkspaceUsage.CleanableAge"/> 没有改动，并且 deliverables/ 之外还有东西。
/// 只做检测与提示，是否删除由用户在面板里确认。
/// </summary>
public sealed record CleanableTask(
    string Name,
    string Path,
    long TotalBytes,
    long DeliverableBytes,
    long IntermediateBytes,
    DateTime DeliverablesLastWriteUtc,
    int DeliverableFiles);

/// <summary>一次工作区体积扫描的结果。</summary>
public sealed record WorkspaceUsageReport(
    string Root,
    long TotalBytes,
    IReadOnlyList<UsageItem> Categories,
    IReadOnlyList<UsageItem> LargeOthers,
    IReadOnlyList<CleanableTask> CleanableTasks,
    DateTime ScannedAtUtc)
{
    /// <summary>四栏固定顺序：会话 / 任务 / 存档 / 记忆。没有对应目录的分类为 0 字节。</summary>
    public static readonly string[] CategoryOrder = ["sessions", "tasks", "archive", "memory"];

    /// <summary>可清理任务目录的中间产物合计。</summary>
    public long CleanableBytes => CleanableTasks.Sum(t => t.IntermediateBytes);
}

/// <summary>
/// 工作区占用统计（doc/Capability/01 §8.2）：目录体积统计与分类、可清理任务目录的判定、中间产物清理。纯函数，不依赖 UI。
/// <para>
/// 口径：递归求和文件逻辑长度，不跟随符号链接。四栏 = sessions / tasks / 存档（.ctx-archive 与 context-archive）/
/// memory；其余一级目录里超过 <see cref="OtherThreshold"/> 的列为「其他大目录」（attachments、models 等都在这里）。
/// </para>
/// </summary>
public static class WorkspaceUsage
{
    /// <summary>单项超过这个体积在面板里高亮。</summary>
    public const long HighlightBytes = 500L * 1024 * 1024;

    /// <summary>「其他大目录」的门槛。</summary>
    public const long OtherThreshold = 50L * 1024 * 1024;

    /// <summary>交付文件超过这个时长没有改动，任务目录算作可清理候选。</summary>
    public static readonly TimeSpan CleanableAge = TimeSpan.FromDays(30);

    private static readonly Dictionary<string, string> CategoryByDirectory = new(StringComparer.OrdinalIgnoreCase)
    {
        ["sessions"] = "sessions",
        ["tasks"] = "tasks",
        [".ctx-archive"] = "archive",
        ["context-archive"] = "archive",
        ["memory"] = "memory",
    };

    /// <summary>扫描工作区（目录不存在时各项为 0）。</summary>
    public static WorkspaceUsageReport Scan(string root, TimeProvider? time = null)
    {
        var now = (time ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        var categoryBytes = WorkspaceUsageReport.CategoryOrder.ToDictionary(c => c, _ => 0L, StringComparer.Ordinal);
        var others = new List<UsageItem>();
        long total = 0;

        if (Directory.Exists(root))
        {
            foreach (var file in EnumerateFiles(root, topOnly: true))
            {
                total += SafeLength(file);
            }
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                var name = Path.GetFileName(dir);
                if (IsReparsePoint(dir))
                {
                    continue;   // 符号链接不计入，也不跟随
                }
                var bytes = DirectoryBytes(dir);
                total += bytes;
                if (CategoryByDirectory.TryGetValue(name, out var category))
                {
                    categoryBytes[category] += bytes;
                }
                else if (bytes >= OtherThreshold)
                {
                    others.Add(new UsageItem("other", name, bytes));
                }
            }
        }

        var categories = WorkspaceUsageReport.CategoryOrder
            .Select(c => new UsageItem(c, CategoryPath(c), categoryBytes[c]))
            .ToList();

        var cleanable = new List<CleanableTask>();
        var tasksRoot = Path.Combine(root, "tasks");
        if (Directory.Exists(tasksRoot))
        {
            foreach (var task in Directory.EnumerateDirectories(tasksRoot))
            {
                if (IsReparsePoint(task))
                {
                    continue;
                }
                var info = InspectTask(task, now);
                if (info is not null && info.IntermediateBytes > 0)   // 没有东西可清理的任务不出现在清单里
                {
                    cleanable.Add(info);
                }
            }
        }

        return new WorkspaceUsageReport(root, total, categories,
            [.. others.OrderByDescending(o => o.Bytes)], [.. cleanable.OrderByDescending(t => t.IntermediateBytes)], now);
    }

    private static string CategoryPath(string category) => category switch
    {
        "archive" => ".ctx-archive",
        _ => category,
    };

    /// <summary>
    /// 任务目录体检：没有 deliverables/ 的不算候选（中间产物里可能有用户的源素材，没有交付区就没有"只留交付"这回事）；
    /// 交付文件最近改动时间在 <see cref="CleanableAge"/> 之内的也不算。
    /// </summary>
    public static CleanableTask? InspectTask(string taskDir, DateTime nowUtc)
    {
        var deliverables = Path.Combine(taskDir, "deliverables");
        if (!Directory.Exists(deliverables) || IsReparsePoint(deliverables))
        {
            return null;
        }
        long deliverableBytes = 0;
        var files = 0;
        var lastWrite = DateTime.MinValue;
        foreach (var file in EnumerateFiles(deliverables, topOnly: false))
        {
            deliverableBytes += SafeLength(file);
            files++;
            try
            {
                var t = File.GetLastWriteTimeUtc(file);
                if (t > lastWrite)
                {
                    lastWrite = t;
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
        // 交付区是空的也不算：那等于把整个任务目录删光
        if (files == 0)
        {
            return null;
        }
        var total = DirectoryBytes(taskDir);
        var task = new CleanableTask(Path.GetFileName(taskDir), taskDir, total, deliverableBytes,
            Math.Max(0, total - deliverableBytes), lastWrite, files);
        return IsCleanable(hasDeliverables: true, lastWrite, nowUtc) ? task : null;
    }

    /// <summary>判定规则（纯函数）：有交付文件，且它们最后一次改动早于 nowUtc − <see cref="CleanableAge"/>。</summary>
    public static bool IsCleanable(bool hasDeliverables, DateTime deliverablesLastWriteUtc, DateTime nowUtc) =>
        hasDeliverables && deliverablesLastWriteUtc < nowUtc - CleanableAge;

    /// <summary>
    /// 清理中间产物：删除任务目录下 deliverables/ 之外的全部内容（不跟随符号链接）。返回释放的字节数。
    /// 只接受 tasks/ 下的目录，且 deliverables/ 必须存在——不满足就什么都不删。
    /// </summary>
    public static long CleanIntermediate(string workspaceRoot, string taskDir)
    {
        var full = Path.GetFullPath(taskDir);
        var tasksRoot = Path.GetFullPath(Path.Combine(workspaceRoot, "tasks"))
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var parent = Path.GetDirectoryName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (!string.Equals(parent, tasksRoot, StringComparison.Ordinal)
            || !Directory.Exists(full)
            || IsReparsePoint(full)
            || !Directory.Exists(Path.Combine(full, "deliverables")))
        {
            return 0;
        }

        long freed = 0;
        foreach (var entry in Directory.EnumerateFileSystemEntries(full))
        {
            var name = Path.GetFileName(entry);
            if (string.Equals(name, "deliverables", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            try
            {
                if (IsReparsePoint(entry))
                {
                    // 符号链接：只删链接本身，不动它指向的内容
                    if (Directory.Exists(entry)) Directory.Delete(entry, recursive: false);
                    else File.Delete(entry);
                    continue;
                }
                freed += Directory.Exists(entry) ? DirectoryBytes(entry) : SafeLength(entry);
                if (Directory.Exists(entry))
                {
                    Directory.Delete(entry, recursive: true);
                }
                else
                {
                    File.Delete(entry);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
        return freed;
    }

    /// <summary>递归求和文件逻辑长度（不跟随符号链接；读不到的文件按 0）。</summary>
    public static long DirectoryBytes(string dir)
    {
        long total = 0;
        foreach (var file in EnumerateFiles(dir, topOnly: false))
        {
            total += SafeLength(file);
        }
        return total;
    }

    private static IEnumerable<string> EnumerateFiles(string dir, bool topOnly)
    {
        var pending = new Stack<string>();
        pending.Push(dir);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            string[] files, dirs;
            try
            {
                files = Directory.GetFiles(current);
                dirs = topOnly ? [] : Directory.GetDirectories(current);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            foreach (var f in files)
            {
                yield return f;
            }
            foreach (var d in dirs)
            {
                if (!IsReparsePoint(d))
                {
                    pending.Push(d);
                }
            }
        }
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;   // 读不到属性：当作不可碰
        }
    }

    private static long SafeLength(string file)
    {
        try
        {
            return new FileInfo(file).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>体积显示：1024 进制，保留一位小数（面板与日志共用）。</summary>
    public static string FormatSize(long bytes)
    {
        const double K = 1024;
        if (bytes >= K * K * K)
        {
            return (bytes / (K * K * K)).ToString("0.00") + " GB";
        }
        if (bytes >= K * K)
        {
            return (bytes / (K * K)).ToString("0.0") + " MB";
        }
        if (bytes >= K)
        {
            return (bytes / K).ToString("0") + " KB";
        }
        return bytes.ToString() + " B";
    }
}
