using AgentBrook.Agent.Infrastructure;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace AgentBrook.Agent.Memory;

internal sealed partial class ConsolidationStore
{
    internal List<MemoryHit> Find(OrganizeOptions opt, string session, string query, string scope,
        int limit, bool review = false, string? id = null, long since = 0, long until = long.MaxValue, int page = 0)
    {
        // Creating the database file precedes schema setup. Publish it to readers only after Init succeeds.
        if (!opt.Enabled || !File.Exists(PathName + ".initialized") || !File.Exists(PathName)) return [];
        if (!review && (session.Length == 0 || sessions.Get(session) is not { Archived: false }
            || opt.Excluded?.Contains(session) == true)) return [];
        var project = review ? "" : Project(session);
        var words = query.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Take(8).Select(x => x[..Math.Min(100, x.Length)]).ToArray();
        if (opt.ExpandTerms && words.Length > 0)
        {
            // Small, offline synonym vocabulary. Literal hits always outrank expanded ones.
            string[][] aliases = [
                ["报销上限","报销限额","费用标准"], ["预算总额","总预算"], ["截止日期","截至日期","最后期限"],
                ["发票","票据"], ["升级","更新"], ["审批","审核"], ["偏好","喜好"], ["崩溃","闪退"]
            ];
            words = words.Concat(aliases.Where(group => group.Any(words.Contains)).SelectMany(x => x)).Distinct().ToArray();
        }
        // A short Chinese label must not turn a selective ticket-number lookup into a full scan.
        var indexed = words.Where(w => w.EnumerateRunes().Count() >= 3 && !w.Contains('\0')).ToArray();
        var useFts = indexed.Length > 0;
        var filter = useFts ? "i.rowid IN (SELECT rowid FROM terms WHERE terms MATCH $q)"
            : words.Length == 0 ? "1" : string.Join(" OR ", words.Select((_, i) => $"instr(lower(i.quote),lower($w{i}))>0"));
        using var db = Open(true);
        using var cmd = Cmd(db, $"""
            SELECT i.id,i.s,p.src,i.scope,i.quote,i.state,i.batch,i.at,i.off,c.project
            FROM item i JOIN part p ON i.k=p.k JOIN cursor c ON c.s=i.s
            WHERE i.state!='hidden' AND i.k NOT IN (SELECT k FROM stale) AND {(id == null ? "$0=''" : "i.id=$0")}
            AND ($1 OR (i.state='active' AND
              (i.s=$2 OR i.scope='user' OR (i.scope='project' AND c.project=$3 AND $4))))
            AND ($5='all' OR i.scope=$5) AND i.at BETWEEN $6 AND $7 AND ({filter})
            ORDER BY i.at DESC,i.rowid DESC LIMIT $8 OFFSET $9
            """, id ?? "", review, session, project, project != Digest(""), scope, since, until,
            review ? limit : 100, review ? page * limit : 0);
        if (useFts) cmd.Parameters.AddWithValue("$q", string.Join(" OR ", indexed.Select(w => "\"" + w.Replace("\"", "\"\"") + "\"")));
        else for (int i = 0; i < words.Length; i++) cmd.Parameters.AddWithValue("$w" + i, words[i]);
        using var r = cmd.ExecuteReader();
        var hits = new List<MemoryHit>();
        while (r.Read())
        {
            var source = r.GetString(1);
            var slice = JsonSerializer.Deserialize<SourceSlice>(r.GetString(2))!;
            if (slice.Session != source || !Allowed(source, opt)) continue;
            if (r.GetString(3) == "project" && (r.GetString(9) != Project(source) ||
                !review && r.GetString(9) != project)) continue;
            // Never surface stale evidence, even before the next background scan.
            try
            {
                var text = Read(slice);
                if (!text.AsSpan(r.GetInt32(8)).StartsWith(r.GetString(4), StringComparison.Ordinal)) continue;
            }
            catch (IOException) { continue; }
            catch (InvalidDataException) { continue; }
            hits.Add(new(r.GetString(0), source, slice.Seq, slice.Role, r.GetString(3), r.GetString(4),
                r.GetString(5), r.GetString(6), r.GetInt64(7), slice.Start + r.GetInt32(8)));
        }
        return hits.OrderByDescending(x => x.Quote.Contains(query, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(x => words.Count(w => x.Quote.Contains(w, StringComparison.OrdinalIgnoreCase)))
            .ThenByDescending(x => x.Role == "user").ThenByDescending(x => x.At)
            .DistinctBy(x => review ? x.Id : x.Quote).Take(limit).ToList();
    }

    internal string? Evidence(OrganizeOptions opt, string session, string id, bool review)
    {
        var hit = Find(opt, session, "", "all", 1, review, id).SingleOrDefault();
        if (hit == null || !review && session != hit.Session && (!opt.ProjectRecall ||
            hit.Scope != "project" || Project(hit.Session) != Project(session))) return null;
        using var db = Open(true);
        using var cmd = Cmd(db, "SELECT src FROM part JOIN item USING(k) WHERE id=$0", id);
        if (cmd.ExecuteScalar() is not string json) return null;
        var source = JsonSerializer.Deserialize<SourceSlice>(json)!;
        if (source.Session != hit.Session) return null;
        return Read(source with { Start = 0, Count = int.MaxValue });
    }

    // Independent backup contains only evidence IDs and decisions, never message text.
    // A restored approval is advisory. It cannot grant access in a different project.
    private string DecisionPath => Path.Combine(workspace.MemoryDir, "organize-decisions.json");

    private Dictionary<string, bool> Decisions() => File.Exists(DecisionPath)
        ? JsonSerializer.Deserialize<Dictionary<string, bool>>(File.ReadAllText(DecisionPath))
            ?? throw new InvalidDataException()
        : new();

    private void RestoreSuppressions(SqliteConnection db)
    {
        var saved = Decisions();
        if (saved.Count == 0) return;
        Atomic(db, () =>
        {
            foreach (var (id, accept) in saved)
            {
                if (!accept)
                    Exec(db, "INSERT OR IGNORE INTO suppressed VALUES($0); UPDATE item SET state='hidden' WHERE id=$0 AND state!='hidden'", id);
            }
        });
    }

    internal void Decide(string id, bool accept, bool undoBatch)
    {
        using var db = Open();
        Atomic(db, () =>
        {
            var where = undoBatch ? "batch=$0" : "id=$0";
            if (accept) where += " AND state='review'";
            var decisions = Decisions();
            using (var cmd = Cmd(db, "SELECT id FROM item WHERE " + where, id))
            using (var reader = cmd.ExecuteReader())
            {
                if (!reader.Read()) return;
                do { decisions[reader.GetString(0)] = accept; } while (reader.Read());
            }
            DurableFile.Write(DecisionPath, JsonSerializer.Serialize(decisions), backup: true);
            if (accept)
                Exec(db, "UPDATE item SET state='active' WHERE " + where, id);
            else
            {
                Exec(db, "INSERT OR IGNORE INTO suppressed SELECT id FROM item WHERE " + where, id);
                Exec(db, "UPDATE item SET state='hidden' WHERE " + where, id);
            }
        });
    }
}
