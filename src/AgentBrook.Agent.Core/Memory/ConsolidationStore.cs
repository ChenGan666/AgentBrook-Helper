using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentBrook.Agent.Infrastructure;
using Microsoft.Data.Sqlite;

namespace AgentBrook.Agent.Memory;

public sealed record OrganizeOptions(
    bool Enabled = false, bool Paused = false, int Minutes = 60, int Threshold = 20,
    bool Continuous = false, bool BySession = false, int QuietSeconds = 30,
    string Provider = "", string Model = "", string Endpoint = "", bool Animate = true,
    int DailyInput = 50000, int DailyOutput = 5000, int BatchSize = 10,
    string[]? Excluded = null, long Since = 0, bool ProjectRecall = false,
    bool AllowSharedInference = false, int StartHour = 0, int EndHour = 24, int DailyPoints = 0, bool ExpandTerms = false);

public sealed record MemoryHit(string Id, string Session, long Sequence, string Role, string Scope,
    string Quote, string State, string Batch, long At, int Offset);
internal sealed record SourceSlice(string Key, string Session, string Turn, long Seq, string Role,
    long Pos, int Size, string Hash, int Start, int Count, long At);
internal sealed record Extraction(int Index, string Scope, string Quote);
internal sealed record Work(SourceSlice Slice, string Text);

// The only source handles opened by this component are FileAccess.Read.
// SQLite owns the cursor, queue and derived material. It never writes to the session store.
internal sealed partial class ConsolidationStore(Workspace workspace, SessionStore sessions, ConversationMemory notes)
{
    internal string PathName => Path.Combine(workspace.MemoryDir, "consolidation.sqlite");
    internal static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    internal static string Digest(string s) => Hash(Encoding.UTF8.GetBytes(s));

    internal SqliteConnection Open(bool readOnly = false, bool create = false)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = PathName,
            Pooling = false,
            DefaultTimeout = 1,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : create ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWrite
        }.ToString());
        try { db.Open(); return db; }
        catch { db.Dispose(); throw; }
    }

    internal static SqliteCommand Cmd(SqliteConnection db, string sql, params object[] args)
    {
        var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        for (var i = 0; i < args.Length; i++) cmd.Parameters.AddWithValue("$" + i, args[i]);
        return cmd;
    }

    internal static void Exec(SqliteConnection db, string sql, params object[] args)
    {
        using var cmd = Cmd(db, sql, args);
        cmd.ExecuteNonQuery();
    }

    internal static long Number(SqliteConnection db, string sql, params object[] args)
    {
        using var cmd = Cmd(db, sql, args);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    internal static void Atomic(SqliteConnection db, Action write)
    {
        Exec(db, "BEGIN IMMEDIATE");
        try { write(); Exec(db, "COMMIT"); }
        catch { Exec(db, "ROLLBACK"); throw; }
    }

    internal void Init()
    {
        var marker = PathName + ".initialized";
        var exists = File.Exists(marker);
        using var db = Open(create: !exists);
        if (exists && (Number(db, "PRAGMA user_version") != 1 ||
            Number(db, "SELECT count(*) FROM sqlite_master WHERE type='table' AND name IN ('meta','part','item','suppressed','cursor','budget','stale','completed')") != 8))
            throw new InvalidDataException("整理库不完整，禁止自动重新发送");
        Exec(db, """
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=FULL;
            CREATE TABLE IF NOT EXISTS cursor(s TEXT PRIMARY KEY,pos INTEGER,seq INTEGER,mtime INTEGER,boundary TEXT,gaps INTEGER,project TEXT);
            CREATE TABLE IF NOT EXISTS part(k TEXT PRIMARY KEY,s TEXT,t TEXT,src TEXT,status INTEGER);
            CREATE INDEX IF NOT EXISTS queue ON part(status,s,t);
            CREATE INDEX IF NOT EXISTS turns ON part(s,t);
            CREATE TABLE IF NOT EXISTS stale(k TEXT PRIMARY KEY,s TEXT);
            CREATE INDEX IF NOT EXISTS stale_session ON stale(s);
            CREATE TABLE IF NOT EXISTS item(id TEXT UNIQUE,k TEXT,s TEXT,scope TEXT,quote TEXT,state TEXT,batch TEXT,at INTEGER,off INTEGER);
            CREATE INDEX IF NOT EXISTS newest ON item(at DESC);
            CREATE INDEX IF NOT EXISTS bysource ON item(k);
            CREATE INDEX IF NOT EXISTS visible ON item(s,state,at);
            CREATE VIRTUAL TABLE IF NOT EXISTS terms USING fts5(quote,content='item',content_rowid='rowid',tokenize='trigram');
            CREATE TRIGGER IF NOT EXISTS add_term AFTER INSERT ON item BEGIN
              INSERT INTO terms(rowid,quote) VALUES(new.rowid,new.quote);
            END;
            CREATE TRIGGER IF NOT EXISTS drop_term AFTER DELETE ON item BEGIN
              INSERT INTO terms(terms,rowid,quote) VALUES('delete',old.rowid,old.quote);
            END;
            CREATE TABLE IF NOT EXISTS suppressed(id TEXT PRIMARY KEY);
            CREATE TABLE IF NOT EXISTS budget(day TEXT PRIMARY KEY,input INTEGER,output INTEGER);
            CREATE TABLE IF NOT EXISTS meta(k TEXT PRIMARY KEY,v INTEGER);
            CREATE TABLE IF NOT EXISTS completed(k TEXT PRIMARY KEY);
            PRAGMA user_version=1;
            """);
        RestoreSuppressions(db);
        if (!exists) DurableFile.Write(marker, "1");
    }

    private string FileOf(string id) => Path.Combine(workspace.SessionsDir, id, "transcript.jsonl");
    internal bool Allowed(string id, OrganizeOptions opt) =>
        opt.Enabled && Regex.IsMatch(id, @"\A[0-9]{8}-[0-9]{6}-[a-f0-9]{4}\z") &&
        !(opt.Excluded?.Contains(id) ?? false) && sessions.Get(id) is { Archived: false } &&
        new DirectoryInfo(Path.Combine(workspace.SessionsDir, id)).LinkTarget == null &&
        new FileInfo(FileOf(id)) is { Exists: true, LinkTarget: null };

    internal string Project(string id) => Digest(notes.Project(id));
    private FileStream Input(string id) => new(FileOf(id), FileMode.Open, FileAccess.Read,
        FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan);
    private static string Boundary(FileStream file, long end)
    {
        file.Position = Math.Max(0, end - 256);
        Span<byte> bytes = stackalloc byte[(int)(end - file.Position)];
        file.ReadExactly(bytes);
        return Hash(bytes);
    }

    private static string Body(JsonElement e) =>
        (e.TryGetProperty("original", out var raw) && raw.ValueKind == JsonValueKind.String
            ? raw.GetString() : e.GetProperty("text").GetString()) ?? "";

    internal string Read(SourceSlice part)
    {
        if (part.Size is < 0 or > 16777216) throw new InvalidDataException();
        using var file = Input(part.Session);
        file.Position = part.Pos;
        var data = new byte[part.Size];
        file.ReadExactly(data);
        if (Hash(data) != part.Hash) throw new InvalidDataException("来源已变化");
        using var row = JsonDocument.Parse(data);
        var text = Body(row.RootElement);
        return part.Count == int.MaxValue ? text : text.Substring(part.Start, part.Count);
    }

    private static void Remove(SqliteConnection db, string id) => Exec(db,
        "DELETE FROM item WHERE s=$0; DELETE FROM part WHERE s=$0; DELETE FROM cursor WHERE s=$0; DELETE FROM stale WHERE s=$0", id);

    // Only newline-terminated events count. Process bounded chunks to avoid monopolising the writer.
    internal bool Scan(OrganizeOptions opt, CancellationToken ct)
    {
        using var db = Open();
        var ids = sessions.Listed.Select(x => x.Id).Where(id => Allowed(id, opt)).ToHashSet();
        var obsolete = new List<string>();
        using (var cmd = Cmd(db, "SELECT s FROM cursor"))
        using (var reader = cmd.ExecuteReader())
            while (reader.Read()) if (!ids.Contains(reader.GetString(0))) obsolete.Add(reader.GetString(0));
        foreach (var id in obsolete) Atomic(db, () => Remove(db, id));
        var more = false;
        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            var info = new FileInfo(FileOf(id));
            var project = Project(id);
            long pos = 0, seq = 0, gaps = 0;
            var boundary = "";
            var reset = false;
            using (var cmd = Cmd(db, "SELECT pos,seq,mtime,boundary,gaps,project FROM cursor WHERE s=$0", id))
            using (var r = cmd.ExecuteReader())
            {
                if (r.Read())
                {
                    pos = r.GetInt64(0); seq = r.GetInt64(1); gaps = r.GetInt64(4);
                    boundary = r.GetString(3);
                    if (project != r.GetString(5))
                    {
                        // Project membership is not permission to promote old evidence to a new project.
                        Exec(db, "UPDATE item SET state='hidden' WHERE s=$0 AND scope='project'; UPDATE cursor SET project=$1 WHERE s=$0", id, project);
                    }
                    if (pos == info.Length && info.LastWriteTimeUtc.Ticks == r.GetInt64(2)) continue;
                    reset = pos >= info.Length || r.GetInt64(2) < 0;
                }
            }
            using var file = Input(id);
            if (reset || pos > 0 && Boundary(file, pos) != boundary)
            {
                reset = true;
                pos = seq = gaps = 0;
            }
            var parts = new List<SourceSlice>();
            var finished = new HashSet<string>();
            file.Position = pos;
            var end = info.Length;
            using var line = new MemoryStream();
            var buf = new byte[65536];
            var initial = pos;
            while (file.Position < end)
            {
                ct.ThrowIfCancellationRequested();
                int n = file.Read(buf, 0, (int)Math.Min(buf.Length, end - file.Position));
                if (n == 0) break;
                int from = 0;
                while (from < n)
                {
                    var newline = Array.IndexOf(buf, (byte)10, from, n - from);
                    var len = (newline < 0 ? n : newline) - from;
                    if (line.Length <= 16777216) line.Write(buf, from, len);
                    if (newline < 0) break;
                    var start = pos;
                    var bytes = line.Length <= 16777216 ? line.ToArray() : null;
                    pos = file.Position - n + newline + 1;
                    seq++;
                    line.SetLength(0);
                    from = newline + 1;
                    if (bytes == null) { gaps++; continue; }
                    try
                    {
                        using var doc = JsonDocument.Parse(bytes);
                        var e = doc.RootElement;
                        var role = e.GetProperty("role").GetString();
                        if (role is not ("user" or "assistant")) continue;
                        var turn = e.GetProperty("turnId").GetString();
                        if (string.IsNullOrEmpty(turn) || turn == "migration") continue;
                        var at = e.GetProperty("timestamp").GetDateTimeOffset().ToUnixTimeMilliseconds();
                        if (at < opt.Since) continue;
                        var text = Body(e);
                        var hash = Hash(bytes);
                        var msg = e.GetProperty("messageId").GetString();
                        if (string.IsNullOrEmpty(msg)) continue;
                        var tagged = e.TryGetProperty("final", out var final);
                        if (role == "assistant" && tagged && !final.GetBoolean()) continue;
                        if (role == "assistant") finished.Add(turn);
                        // Screen the whole message before splitting. Never send a secret split across chunks.
                        if (IdleMemory.Sensitive.IsMatch(text)) continue;
                        for (var i = 0; i < text.Length;)
                        {
                            var size = Math.Min(1500, text.Length - i);
                            if (char.IsHighSurrogate(text[i + size - 1]) && size > 1) size--;
                            parts.Add(new(Digest($"{id}/{msg}/{hash}/{i}"), id, turn, seq, role, start,
                                bytes.Length, hash, i, size, at));
                            i += size;
                        }
                    }
                    catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
                    { gaps++; }
                }
                if (parts.Count >= 500 || pos - initial >= 2097152) { more |= file.Position < end; break; }
            }
            var reachedEnd = file.Position == end;
            var mark = Boundary(file, pos);
            if (file.Length != end || File.GetLastWriteTimeUtc(info.FullName).Ticks != info.LastWriteTimeUtc.Ticks)
                throw new IOException("来源正在更新");
            ct.ThrowIfCancellationRequested();
            Atomic(db, () =>
            {
                // On a rewrite keep stable event IDs and their completed jobs, even after a restart
                // halfway through revalidation. Sweep only references not seen again.
                if (reset) Exec(db, "INSERT OR IGNORE INTO stale SELECT k,s FROM part WHERE s=$0", id);
                foreach (var part in parts)
                {
                    ct.ThrowIfCancellationRequested();
                    Exec(db, """
                        INSERT INTO part VALUES($0,$1,$2,$3,CASE WHEN EXISTS(SELECT 1 FROM completed WHERE k=$0) THEN 2 ELSE -1 END)
                        ON CONFLICT(k) DO UPDATE SET src=excluded.src;
                        DELETE FROM stale WHERE k=$0
                        """, part.Key, id, part.Turn, JsonSerializer.Serialize(part));
                }
                if (reachedEnd && Number(db, "SELECT EXISTS(SELECT 1 FROM stale WHERE s=$0)", id) > 0)
                    Exec(db, """
                        DELETE FROM item WHERE k IN (SELECT k FROM stale WHERE s=$0);
                        DELETE FROM part WHERE k IN (SELECT k FROM stale WHERE s=$0);
                        DELETE FROM stale WHERE s=$0
                        """, id);
                foreach (var turn in finished)
                    Exec(db, """
                        UPDATE part SET status=0 WHERE s=$0 AND t=$1 AND status=-1
                        AND EXISTS(SELECT 1 FROM part WHERE s=$0 AND t=$1 AND json_extract(src,'$.Role')='user')
                        """, id, turn);
                Exec(db, "INSERT OR REPLACE INTO cursor VALUES($0,$1,$2,$3,$4,$5,$6)", id, pos, seq, info.LastWriteTimeUtc.Ticks, mark, gaps, project);
            });
        }
        return more;
    }

    internal void RebuildTerms()
    {
        using var db = Open();
        Exec(db, "INSERT INTO terms(terms) VALUES('rebuild')");
    }

    internal List<Work> Take(SqliteConnection db, OrganizeOptions opt, CancellationToken ct)
    {
        using var cmd = Cmd(db, "SELECT src FROM part WHERE status=1 ORDER BY s,t,rowid LIMIT $0", opt.BatchSize);
        using var r = cmd.ExecuteReader();
        var work = new List<Work>();
        int bytes = 0;
        while (r.Read())
        {
            ct.ThrowIfCancellationRequested();
            var part = JsonSerializer.Deserialize<SourceSlice>(r.GetString(0))!;
            if (work.Count > 0 && part.Session != work[0].Slice.Session) break;
            if (!Allowed(part.Session, opt)) throw new InvalidDataException();
            var text = Read(part);
            bytes += Encoding.UTF8.GetByteCount(text);
            if (bytes > 6800 && work.Count > 0) break;
            work.Add(new(part, text));
        }
        return work;
    }

    internal void Commit(SqliteConnection db, List<Work> work, IEnumerable<Extraction> results,
        OrganizeOptions opt, CancellationToken ct)
    {
        var batch = Guid.NewGuid().ToString("N");
        var session = work[0].Slice.Session;
        using var check = Cmd(db, "SELECT project FROM cursor WHERE s=$0", session);
        if (!Allowed(session, opt) || (string?)check.ExecuteScalar() != Project(session)) throw new InvalidDataException();
        foreach (var w in work)
        {
            ct.ThrowIfCancellationRequested();
            if (Read(w.Slice) != w.Text) throw new InvalidDataException();
        }
        Atomic(db, () =>
        {
            foreach (var e in results)
            {
                if (e.Index < 0 || e.Index >= work.Count || e.Scope is not ("working" or "session" or "project" or "user")
                    || string.IsNullOrWhiteSpace(e.Quote) || e.Quote.Length > 400) throw new InvalidDataException();
                var w = work[e.Index];
                int offset = w.Text.IndexOf(e.Quote, StringComparison.Ordinal);
                if (offset < 0) throw new InvalidDataException("引文无法核实");
                if (e.Scope != "session" && w.Slice.Role != "user") continue;
                if (e.Scope == "project" && string.IsNullOrWhiteSpace(notes.Project(session))) continue;
                var id = Digest(w.Slice.Key + "/" + e.Scope + "/" + e.Quote);
                Exec(db, """
                    INSERT OR IGNORE INTO item SELECT $0,$1,$2,$3,$4,$5,$6,$7,$8
                    WHERE NOT EXISTS(SELECT 1 FROM suppressed WHERE id=$0)
                    """, id, w.Slice.Key, session, e.Scope, e.Quote,
                    e.Scope is "project" or "user" ? "review" : "active", batch, w.Slice.At, offset);
            }
            // A fingerprint survives removal of derived text when a session is excluded or archived.
            foreach (var w in work)
                Exec(db, "UPDATE part SET status=2 WHERE k=$0; INSERT OR IGNORE INTO completed VALUES($0)", w.Slice.Key);
            Exec(db, "INSERT OR REPLACE INTO meta VALUES('last',$0)", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            ct.ThrowIfCancellationRequested();
        });
    }
}
