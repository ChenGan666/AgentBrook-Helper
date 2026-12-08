namespace AgentBrook.Runtime;

/// <summary>
/// 单个会话的回收明细：候选版本与字节数；被跳过时 <see cref="SkippedReason"/> 说明原因
/// （非版本化会话 / 租约被占用 / CURRENT 异常）。
/// </summary>
public sealed record SessionGcEntry(
    string SessionId,
    long? Current,
    IReadOnlyList<long> Candidates,
    long CandidateBytes,
    bool Deleted,
    string? SkippedReason = null);

/// <summary>一次回收（或预览）的报告。</summary>
public sealed record SessionGcReport(bool DryRun, int Keep, IReadOnlyList<SessionGcEntry> Sessions)
{
    /// <summary>被回收（预览时：待回收）的版本数。</summary>
    public int Versions => Sessions.Sum(s => s.Candidates.Count);

    /// <summary>被回收（预览时：待回收）的字节数。</summary>
    public long Bytes => Sessions.Sum(s => s.CandidateBytes);

    /// <summary>有版本被回收的会话数。</summary>
    public int CollectedSessions => Sessions.Count(s => s.Deleted);

    /// <summary>因故跳过的会话数（不含非版本化会话）。</summary>
    public int SkippedSessions => Sessions.Count(s => s.SkippedReason is { } r && !r.StartsWith("非版本化", StringComparison.Ordinal));
}

/// <summary>
/// 版本快照回收（doc/Capability/01 §8.1；IM 设计 §11.5 版本清理约束与实施计划未执行的 D08）。
/// 版本化工作区每次保存都写一个不可变的 versions/&lt;rev&gt;/，从来没有回收——旧版本除下面三类外无人读取：
/// <list type="bullet">
/// <item>CURRENT 与它的前一个版本；</item>
/// <item>CURRENT 之前最近的 <c>keep</c> 个版本（默认 10）；</item>
/// <item>提交记录里 state = Pending 的行所指向的版本（未完成提交 / 待恢复）。</item>
/// </list>
/// 其余版本号小于 CURRENT 的目录都是候选。只删目录，不动提交记录（审计保留）。
/// <para>并发安全：逐会话取协调器租约（同会话的回合执行与提交互斥），没拿到就跳过；租约内再读 CURRENT 与
/// Pending 提交，看到的都是该会话的稳定状态。在途提交写的版本号必然 ≥ CURRENT + 1，不在候选集里。</para>
/// </summary>
public sealed class SessionGarbageCollector(
    SessionFileSystem fs,
    SessionExecutionCoordinator coordinator,
    CommitJournal journal)
{
    public const int DefaultKeep = 10;

    /// <summary>取租约的等待上限：会话正在执行回合时直接跳过，不与回合争抢。</summary>
    public TimeSpan LeaseTimeout { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// 候选版本（纯函数）：版本号 &lt; CURRENT − keep 且不被 Pending 提交引用的版本。
    /// CURRENT 自身与至少前 1 个永远保留（keep ≤ 1 时只保留这两个）。
    /// </summary>
    public static IReadOnlyList<long> CandidateVersions(
        long current, IReadOnlyCollection<long> versions, IReadOnlyCollection<long> pendingRevisions, int keep)
    {
        var floor = current - Math.Max(1, keep);
        return [.. versions.Where(v => v < floor && !pendingRevisions.Contains(v)).Order()];
    }

    /// <summary>
    /// 扫描全部会话。<paramref name="dryRun"/> 为真时只出报告、磁盘不变。
    /// 单个会话的异常不中断整体：记为跳过并带上原因。
    /// </summary>
    public async Task<SessionGcReport> RunAsync(bool dryRun = false, int keep = DefaultKeep, CancellationToken cancellationToken = default)
    {
        keep = Math.Max(0, keep);
        var entries = new List<SessionGcEntry>();
        if (!Directory.Exists(fs.SessionsRoot))
        {
            return new SessionGcReport(dryRun, keep, entries);
        }

        foreach (var dir in Directory.GetDirectories(fs.SessionsRoot).Order(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            entries.Add(await CollectSessionAsync(dir, dryRun, keep, cancellationToken).ConfigureAwait(false));
        }
        return new SessionGcReport(dryRun, keep, entries);
    }

    private async Task<SessionGcEntry> CollectSessionAsync(
        string dir, bool dryRun, int keep, CancellationToken cancellationToken)
    {
        string sessionId;
        try
        {
            sessionId = SessionFileSystem.SessionDirName(Path.GetFileName(dir));
        }
        catch (RuntimePipelineException ex)
        {
            return new SessionGcEntry(Path.GetFileName(dir), null, [], 0, false, "跳过：会话目录名不合法（" + ex.Message + "）");
        }

        // 非版本化会话（无 CURRENT）：没有版本目录可回收
        if (!File.Exists(Path.Combine(dir, "CURRENT")))
        {
            return new SessionGcEntry(sessionId, null, [], 0, false, "非版本化会话");
        }

        // 先在租约外验 CURRENT：它坏了的话取租约本身会抛异常（并且那个信号量不会释放），不能让回收去踩
        long current;
        try
        {
            current = (fs.ReadCurrent(sessionId) ?? throw new InvalidOperationException("CURRENT 不存在")).Revision;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new SessionGcEntry(sessionId, null, [], 0, false, "跳过：CURRENT 异常（" + ex.Message + "）");
        }

        SessionLease lease;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(LeaseTimeout);
            lease = await coordinator.AcquireAsync(sessionId, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new SessionGcEntry(sessionId, current, [], 0, false, "跳过：会话正在执行回合（租约被占用）");
        }

        await using (lease.ConfigureAwait(false))
        {
            try
            {
                // 租约内重读：拿到租约之前该会话可能刚提交过
                var versions = fs.ListVersions(sessionId);
                var pending = (await journal.ListCommitsAsync("Pending").ConfigureAwait(false))
                    .Where(c => c.SessionId == sessionId)
                    .Select(c => c.Revision)
                    .ToHashSet();
                var candidates = CandidateVersions(lease.Grant.Revision, versions, pending, keep);
                var bytes = candidates.Sum(v => DirectorySize(fs.SessionDir(sessionId), v));
                if (!dryRun)
                {
                    foreach (var revision in candidates)
                    {
                        fs.DeleteVersion(sessionId, revision);
                    }
                }
                return new SessionGcEntry(sessionId, lease.Grant.Revision, candidates, bytes, !dryRun && candidates.Count > 0);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new SessionGcEntry(sessionId, lease.Grant.Revision, [], 0, false, "跳过：" + ex.Message);
            }
        }
    }

    /// <summary>版本目录的字节数（目录不存在时为 0）。</summary>
    public static long DirectorySize(string sessionDir, long revision)
    {
        var dir = Path.Combine(sessionDir, "versions",
            revision.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (!Directory.Exists(dir))
        {
            return 0;
        }
        long total = 0;
        foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            try
            {
                total += new FileInfo(file).Length;
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
        return total;
    }
}
