using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace AgentBrook.Agent.Infrastructure;

public sealed record HistoryMatch(string Session, long Sequence, string Role, string Preview, int Offset);
public sealed record HistoryPage(long Sequence, string Role, string Text, int? NextOffset, string? Attachment);

/// <summary>可删除的派生索引。按会话、物理行号定位，保留相同内容的不同事件。</summary>
internal sealed class ConversationIndex(string directory)
{
    private readonly object _gate = new();
    private readonly string _path = Path.Combine(directory, ".history.sqlite");

    private T WithDb<T>(Func<SqliteConnection, T> query)
    {
        lock (_gate)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    using var db = new SqliteConnection(new SqliteConnectionStringBuilder
                        { DataSource = _path, Pooling = false, DefaultTimeout = 2 }.ToString());
                    db.Open();
                    using var init = db.CreateCommand();
                    init.CommandText = """
                        CREATE TABLE IF NOT EXISTS source(session TEXT PRIMARY KEY, bytes INTEGER, modified INTEGER, lines INTEGER);
                        CREATE TABLE IF NOT EXISTS coverage(session TEXT PRIMARY KEY, entries INTEGER);
                        CREATE TABLE IF NOT EXISTS message(id INTEGER PRIMARY KEY, session TEXT, seq INTEGER, role TEXT,
                            body TEXT, attachment TEXT, display TEXT, artifacts TEXT, local INTEGER, UNIQUE(session,seq));
                        CREATE VIRTUAL TABLE IF NOT EXISTS lookup USING fts5(body, content='message', content_rowid='id', tokenize='trigram');
                        CREATE TRIGGER IF NOT EXISTS add_message AFTER INSERT ON message BEGIN
                          INSERT INTO lookup(rowid,body) VALUES(new.id,new.body);
                        END;
                        CREATE TRIGGER IF NOT EXISTS remove_message AFTER DELETE ON message BEGIN
                          INSERT INTO lookup(lookup,rowid,body) VALUES('delete',old.id,old.body);
                        END;
                        """;
                    init.ExecuteNonQuery();
                    return query(db);
                }
                catch (SqliteException e) when (attempt == 0 && e.SqliteErrorCode is 11 or 26)
                {
                    File.Move(_path, _path + ".corrupt-" + Guid.NewGuid().ToString("N"));
                }
            }
        }
    }

    private static void Clear(SqliteConnection db, string id, SqliteTransaction? transaction = null)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "DELETE FROM message WHERE session=$id; DELETE FROM source WHERE session=$id; DELETE FROM coverage WHERE session=$id";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    public void Forget(string id) => WithDb(db => { Clear(db, id); return 0; });

    private void Sync(SqliteConnection db, string id, CancellationToken token, bool verify = false)
    {
        var info = new FileInfo(Path.Combine(directory, id, "transcript.jsonl"));
        if (!info.Exists) { Clear(db, id); return; }
        long offset = 0, seq = 0;
        var length = info.Length;
        var modified = info.LastWriteTimeUtc.Ticks;
        using (var state = db.CreateCommand())
        {
            state.CommandText = "SELECT bytes,modified,lines FROM source WHERE session=$id" +
                (verify ? " AND (SELECT entries FROM coverage WHERE session=$id)=(SELECT count(*) FROM message WHERE session=$id)" : "");
            state.Parameters.AddWithValue("$id", id);
            using var reader = state.ExecuteReader();
            if (reader.Read())
            {
                offset = reader.GetInt64(0);
                if (offset == length && reader.GetInt64(1) == modified) return;
                seq = reader.GetInt64(2);
                if (offset >= length) offset = 0;
            }
        }
        using var stream = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (offset > 0)
        {
            stream.Position = offset - 1;
            if (stream.ReadByte() != '\n') offset = 0;
        }
        using var tx = db.BeginTransaction();
        if (offset == 0) { Clear(db, id, tx); seq = 0; }
        stream.Position = offset;
        using var lines = new StreamReader(stream, Encoding.UTF8);
        using var insert = db.CreateCommand();
        insert.Transaction = tx;
        insert.CommandText = "INSERT INTO message(session,seq,role,body,attachment,display,artifacts,local) VALUES($id,$seq,$role,$body,$attachment,$display,$artifacts,$local)";
        insert.Parameters.AddWithValue("$id", id);
        var number = insert.Parameters.Add("$seq", SqliteType.Integer);
        var role = insert.Parameters.Add("$role", SqliteType.Text);
        var body = insert.Parameters.Add("$body", SqliteType.Text);
        var attachment = insert.Parameters.Add("$attachment", SqliteType.Text);
        var display = insert.Parameters.Add("$display", SqliteType.Text);
        var artifacts = insert.Parameters.Add("$artifacts", SqliteType.Text);
        var local = insert.Parameters.Add("$local", SqliteType.Integer);
        while (lines.ReadLine() is { } line)
        {
            token.ThrowIfCancellationRequested();
            number.Value = ++seq;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                string? Field(string key) => root.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                if (root.ValueKind != JsonValueKind.Object || Field("role") is not { } r ||
                    (Field("original") ?? Field("text")) is not { } text) continue;
                role.Value = r;
                body.Value = text;
                attachment.Value = (object?)Field("attachment") ?? DBNull.Value;
                display.Value = Field("original") == null ? DBNull.Value : (object?)Field("text") ?? DBNull.Value;
                artifacts.Value = root.TryGetProperty("artifacts", out var a) && a.ValueKind == JsonValueKind.Object
                    ? a.GetRawText() : DBNull.Value;
                local.Value = Field("messageId") != null ? 1 : 0;
                insert.ExecuteNonQuery();
            }
            catch (JsonException) { /* 保留原文件，单行损坏不影响后续记录。 */ }
        }
        if (stream.Length != length) throw new IOException("历史记录正在更新，请重试");
        using var update = db.CreateCommand();
        update.Transaction = tx;
        update.CommandText = "INSERT OR REPLACE INTO source VALUES($id,$size,$stamp,$seq); " +
            "INSERT OR REPLACE INTO coverage SELECT $id,count(*) FROM message WHERE session=$id";
        update.Parameters.AddWithValue("$id", id);
        update.Parameters.AddWithValue("$size", length);
        update.Parameters.AddWithValue("$stamp", modified);
        update.Parameters.AddWithValue("$seq", seq);
        update.ExecuteNonQuery();
        tx.Commit();
    }

    // 新版事件的显示文本在写入时已经还原。旧格式与 IM 仍需走兼容投影。
    internal List<(int Seq, string Role, string? Artifacts)>? Catalog(string session) => WithDb(db =>
    {
        Sync(db, session, default, verify: true);
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT seq,role,artifacts,local FROM message
            WHERE session=$id AND coalesce(display,body)<>'' ORDER BY seq
            """;
        cmd.Parameters.AddWithValue("$id", session);
        using var reader = cmd.ExecuteReader();
        var result = new List<(int, string, string?)>();
        while (reader.Read())
        {
            if (reader.GetInt32(3) == 0) return null;
            result.Add((reader.GetInt32(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
        }
        return result;
    });

    internal Dictionary<int, string> Display(string session, int first, int last) => WithDb(db =>
    {
        Sync(db, session, default);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT seq,coalesce(display,body) FROM message WHERE session=$id AND seq BETWEEN $first AND $last";
        cmd.Parameters.AddWithValue("$id", session);
        cmd.Parameters.AddWithValue("$first", first);
        cmd.Parameters.AddWithValue("$last", last);
        using var reader = cmd.ExecuteReader();
        var result = new Dictionary<int, string>();
        while (reader.Read()) result.Add(reader.GetInt32(0), reader.GetString(1));
        return result;
    });

    public List<HistoryMatch> Search(IEnumerable<string> sessions, string query, int limit,
        CancellationToken token = default) => WithDb(db =>
    {
        var result = new List<HistoryMatch>();
        // FTS5 trigram 支持中文子串。短词没有三元组，用同一会话内的字面匹配。
        var fts = query.EnumerateRunes().Count() >= 3 && !query.Contains('\0');
        var ids = sessions.ToArray();
        foreach (var session in ids)
        {
            token.ThrowIfCancellationRequested();
            Sync(db, session, token);
        }
        // 跨会话搜索只执行一次 MATCH，取每个会话最近命中的消息。
        var filter = fts ? "id IN (SELECT rowid FROM lookup WHERE lookup MATCH $q)"
                         : "instr(lower(body),lower($q))>0";
        using var cmd = db.CreateCommand();
        if (ids.Length == 1)
        {
            cmd.CommandText = $"""
                SELECT session,seq,role,body FROM message WHERE session=$scope AND {filter}
                ORDER BY seq DESC LIMIT $limit
                """;
            cmd.Parameters.AddWithValue("$scope", ids[0]);
        }
        else
        {
            cmd.CommandText = $"""
                WITH hits AS (
                    SELECT id,row_number() OVER(PARTITION BY session ORDER BY seq DESC) AS rank
                    FROM message WHERE session IN (SELECT value FROM json_each($scope)) AND {filter}
                )
                SELECT session,seq,role,body FROM message JOIN hits USING(id) WHERE rank <= $limit
                """;
            cmd.Parameters.AddWithValue("$scope", JsonSerializer.Serialize(ids));
        }
        cmd.Parameters.AddWithValue("$limit", limit);
        cmd.Parameters.AddWithValue("$q", fts ? "\"" + query.Replace("\"", "\"\"") + "\"" : query);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            var text = reader.GetString(3);
            var start = Math.Max(0, text.IndexOf(query, StringComparison.OrdinalIgnoreCase) - 60);
            if (start > 0 && char.IsLowSurrogate(text[start])) start--;
            var end = Math.Min(start + 200, text.Length);
            if (end < text.Length && char.IsLowSurrogate(text[end])) end--;
            result.Add(new(reader.GetString(0), reader.GetInt64(1), reader.GetString(2), text[start..end], start));
        }
        return result;
    });

    public HistoryPage? Read(string session, long sequence, int offset, int count) => WithDb(db =>
    {
        Sync(db, session, default);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT role,body,attachment FROM message WHERE session=$id AND seq=$seq";
        cmd.Parameters.AddWithValue("$id", session);
        cmd.Parameters.AddWithValue("$seq", sequence);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        var text = reader.GetString(1);
        var start = Math.Clamp(offset, 0, text.Length);
        if (start > 0 && start < text.Length && char.IsLowSurrogate(text[start])) start--;
        var end = start + Math.Min(Math.Clamp(count, 2, 8000), text.Length - start);
        if (end < text.Length && char.IsLowSurrogate(text[end])) end--;
        return new HistoryPage(sequence, reader.GetString(0), text[start..end],
            end < text.Length ? end : null, reader.IsDBNull(2) ? null : reader.GetString(2));
    });
}
