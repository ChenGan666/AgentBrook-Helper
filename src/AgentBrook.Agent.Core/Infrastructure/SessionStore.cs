using System.Text.Json;

namespace AgentBrook.Agent.Infrastructure;

/// <summary>一条会话元数据。</summary>
public sealed record SessionMeta(string Id, string Title, DateTime CreatedAt, DateTime UpdatedAt)
{
    public bool Pinned { get; init; }
    public bool Archived { get; init; }
}

/// <summary>
/// 多会话存储：workspace/sessions/&lt;id&gt;/（session.json + session-summary.txt 成对）+ index.json 元数据。
/// 首次初始化时自动把旧版单会话文件（workspace/session.json）迁移为第一个会话条目。
/// S7 加固（implementation-plan §11.1）：内部锁串行化读改写；索引 tmp+rename 原子写且失败上抛；
/// 新增 <see cref="Create(string, string)"/> 支持 IM 管道预分配会话 id（§11.2 创建意图）。
/// </summary>
public sealed class SessionStore
{
    private readonly object _gate = new();
    private readonly string _dir;
    private readonly string _indexFile;
    private readonly string _legacySessionFile;
    private readonly string _legacySummaryFile;
    private List<SessionMeta> _index;
    private bool _indexUnavailable;

    private static bool MetadataUnavailable(Exception ex)
    {
        if (ex is not (IOException or UnauthorizedAccessException)) return false;
        Console.Error.WriteLine($"[history] metadata: {ex.Message}");
        return true;
    }

    public SessionStore(string sessionsDir, string legacySessionFile, string legacySummaryFile)
    {
        _dir = sessionsDir;
        Directory.CreateDirectory(_dir);
        _indexFile = Path.Combine(_dir, "index.json");
        _legacySessionFile = legacySessionFile;
        _legacySummaryFile = legacySummaryFile;
        try { _index = LoadIndex(); }
        catch (Exception ex) when (MetadataUnavailable(ex))
        {
            // 不用部分读取的结果覆盖旧索引。新会话仍写独立元数据，下次启动从目录补回。
            _indexUnavailable = true;
            _index = [];
        }
        if (!_indexUnavailable) MigrateLegacy();
        PruneOrphans();
    }

    /// <summary>清洗：目录已丢失的幽灵条目（历史中断/多实例遗留）直接移除，避免选中后保存失败。</summary>
    private void PruneOrphans()
    {
        var before = _index.Count;
        _index.RemoveAll(m =>
        {
            try { return !Directory.Exists(SessionDir(m.Id)); }
            catch (ArgumentException) { return true; }
            catch (Exception ex) when (MetadataUnavailable(ex)) { _indexUnavailable = true; return true; }
        });
        if (_index.Count != before)
        {
            SaveIndex();
        }
    }

    /// <summary>按最近使用排序的会话清单。</summary>
    public List<SessionMeta> Listed
    {
        get { lock (_gate) return [.. _index.OrderByDescending(m => m.UpdatedAt)]; }
    }

    public SessionMeta? Active
    {
        get
        {
            var path = Path.Combine(_dir, "active.txt");
            try { if (File.Exists(path) && Get(File.ReadAllText(path).Trim()) is { } active) return active; }
            catch (Exception ex) when (MetadataUnavailable(ex)) { }
            return Listed.FirstOrDefault(x => !x.Archived);
        }
    }

    public int ReadPosition(string id)
    {
        var file = Path.Combine(SessionDir(id), "reading.txt");
        try { return File.Exists(file) && int.TryParse(File.ReadAllText(file), out var n) ? n : -1; }
        catch (Exception ex) when (MetadataUnavailable(ex)) { return -1; }
    }

    public void SavePosition(string id, int position)
    {
        lock (_gate)
        {
            if (Get(id) != null) DurableFile.Write(Path.Combine(SessionDir(id), "reading.txt"), position.ToString());
        }
    }

    public void Activate(string id)
    {
        lock (_gate)
        {
            if (Get(id) is null) throw new InvalidOperationException("会话不存在");
            try { DurableFile.Write(Path.Combine(_dir, "active.txt"), id); }
            catch (Exception ex) when (MetadataUnavailable(ex)) { }
        }
    }

    public void SetFlags(string id, bool pinned, bool archived)
    {
        lock (_gate)
        {
            var i = _index.FindIndex(m => m.Id == id);
            if (i < 0) return;
            _index[i] = _index[i] with { Pinned = pinned, Archived = archived };
            SaveIndex(_index[i]);
        }
    }

    public SessionMeta? Get(string id)
    {
        lock (_gate) return _index.FirstOrDefault(m => m.Id == id);
    }

    /// <summary>新建会话条目（含目录），返回元数据。</summary>
    public SessionMeta Create(string title) => Create(NewId(), title);

    /// <summary>
    /// 以预分配 id 新建会话条目（IM 管道创建意图 §11.2：id 先落库再创建）。
    /// id 已存在时返回既有条目（幂等），不抛错——创建意图重放安全。
    /// </summary>
    public SessionMeta Create(string id, string title)
    {
        lock (_gate)
        {
            var existing = _index.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.Ordinal));
            if (existing is not null)
            {
                return existing;
            }
            var meta = new SessionMeta(id, title, DateTime.Now, DateTime.Now);
            Directory.CreateDirectory(SessionDir(meta.Id));
            _index.Add(meta);
            SaveIndex(meta);
            return meta;
        }
    }

    public void Touch(string id)
    {
        lock (_gate)
        {
            var i = _index.FindIndex(m => m.Id == id);
            if (i < 0) return;
            _index[i] = _index[i] with { UpdatedAt = DateTime.Now };
            SaveIndex(_index[i]);
        }
    }

    public void SetTitle(string id, string title)
    {
        lock (_gate)
        {
            var i = _index.FindIndex(m => m.Id == id);
            if (i < 0) return;
            _index[i] = _index[i] with { Title = title, UpdatedAt = DateTime.Now };
            SaveIndex(_index[i]);
        }
    }

    // IM 删除协议会移除版本目录，提前保留本地原始消息及其附件，回收站不参与检索。
    internal void PreserveImTranscript(string id)
    {
        lock (_gate)
        {
            var dir = SessionDir(id);
            if (!File.Exists(Path.Combine(dir, "transcript.jsonl"))) return;
            var trash = Directory.CreateDirectory(Path.Combine(_dir, ".trash", id + "-" + Guid.NewGuid().ToString("N")));
            foreach (var file in Directory.EnumerateFiles(dir))
                if (Path.GetFileName(file) is "transcript.jsonl" or "meta.local.json" or "working.md" or "notes.md"
                    || file.EndsWith(".contents.json", StringComparison.Ordinal))
                    File.Copy(file, Path.Combine(trash.FullName, Path.GetFileName(file)));
        }
    }

    /// <summary>移到回收站，目标不存在时静默返回。</summary>
    public void Remove(string id)
    {
        lock (_gate)
        {
            if (Get(id) is null) return;
            var dir = SessionDir(id);
            if (Directory.Exists(dir))
            {
                var trash = Directory.CreateDirectory(Path.Combine(_dir, ".trash"));
                Directory.Move(dir, Path.Combine(trash.FullName, id + "-" + Guid.NewGuid().ToString("N")));
            }
            _index.RemoveAll(m => m.Id == id);
            SaveIndex();
        }
    }

    public string SessionFile(string id) => Path.Combine(SessionDir(id), "session.json");
    public string SummaryFile(string id) => Path.Combine(SessionDir(id), "session-summary.txt");

    private string SessionDir(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.StartsWith('.') || id.Any(c => Path.GetInvalidPathChars().Contains(c) || c == '/' || c == '\\'))
        {
            throw new ArgumentException("非法会话 ID");
        }
        var path = Path.Combine(_dir, id);
        if (Directory.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new ArgumentException("会话目录不能是链接");
        return path;
    }

    private static string NewId() =>
        $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..4]}";

    private List<SessionMeta> LoadIndex()
    {
        var restored = new List<SessionMeta>();
        if (File.Exists(_indexFile))
        {
            try
            {
                var rows = JsonSerializer.Deserialize<List<SessionMeta>>(File.ReadAllText(_indexFile));
                if (rows is null || rows.Any(x => x == null || string.IsNullOrWhiteSpace(x.Id)
                    || x.Id.StartsWith('.') || x.Id.IndexOfAny(['/', '\\']) >= 0 || x.Title == null))
                    throw new JsonException();
                restored.AddRange(rows.DistinctBy(x => x.Id));
            }
            catch (JsonException)
            {
                try { File.Copy(_indexFile, _indexFile + ".corrupt-" + Guid.NewGuid().ToString("N")); }
                catch (Exception ex) when (MetadataUnavailable(ex)) { _indexUnavailable = true; }
            }
            catch (Exception ex) when (MetadataUnavailable(ex)) { _indexUnavailable = true; }
        }
        // 仅恢复真实会话目录，绝不复活回收站或跟随链接。
        var existing = restored.Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var d in new DirectoryInfo(_dir).EnumerateDirectories())
        {
            if (existing.Contains(d.Name) || d.Name.StartsWith('.') || d.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            var path = Path.Combine(d.FullName, "meta.local.json");
            SessionMeta? m = null;
            if (File.Exists(path))
            {
                try { m = JsonSerializer.Deserialize<SessionMeta>(File.ReadAllText(path)); }
                catch (JsonException) { }
                catch (Exception ex) when (MetadataUnavailable(ex)) { }
            }
            if (m?.Id == d.Name && m.Title != null) restored.Add(m);
            else if (new[] { "session.json", "CURRENT", "transcript.jsonl" }.Any(f => File.Exists(Path.Combine(d.FullName, f))))
                restored.Add(new SessionMeta(d.Name, d.Name, d.CreationTime, d.LastWriteTime));
        }
        if (!_indexUnavailable && restored.Count > existing.Count)
        {
            try { DurableFile.Write(_indexFile, JsonSerializer.Serialize(restored)); }
            catch (Exception ex) when (MetadataUnavailable(ex)) { _indexUnavailable = true; }
        }
        return restored;
    }

    private void SaveIndex(SessionMeta? changed = null)
    {
        if (changed != null)
            DurableFile.Write(Path.Combine(SessionDir(changed.Id), "meta.local.json"), JsonSerializer.Serialize(changed));
        if (!_indexUnavailable) DurableFile.Write(_indexFile, JsonSerializer.Serialize(_index), backup: true);
    }

    /// <summary>旧版单会话文件 → 第一个会话条目（只迁移一次；索引已存在则跳过）。</summary>
    private void MigrateLegacy()
    {
        if (_index.Count > 0 || !File.Exists(_legacySessionFile))
        {
            return;
        }
        var created = File.GetLastWriteTime(_legacySessionFile);
        var meta = new SessionMeta(NewId(), "上次会话", created, created);
        Directory.CreateDirectory(SessionDir(meta.Id));
        try
        {
            File.Move(_legacySessionFile, SessionFile(meta.Id));
            if (File.Exists(_legacySummaryFile))
            {
                File.Move(_legacySummaryFile, SummaryFile(meta.Id));
            }
            _index.Add(meta);
            SaveIndex(meta);
        }
        catch
        {
            // 迁移失败保留原文件，走新会话
        }
    }
}
