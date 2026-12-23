using System.Text.Json;
using AgentBrook.Agent.Infrastructure;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace AgentBrook.Agent;

public sealed partial class BrookAgent
{
    // 输入框原文与为模型补充的附件提示分开。元数据不随模型消息发送。
    private sealed record SourceInput(string Text, TaskArtifacts Files);
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<ChatMessage, SourceInput> _sourceInputs = new();

    public void SetOriginalInput(ChatMessage message, string text, List<ArtifactFile> files)
    {
        var attachments = new TaskArtifacts("attach-" + Guid.NewGuid().ToString("N"), "", files);
        _sourceInputs.AddOrUpdate(message, new SourceInput(text, attachments));
    }

    private long _revision;
    private int _lineNumber;
    private readonly SemaphoreSlim _sessionGate = new(1, 1);
    private sealed class SessionLease(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }
    private SessionLease? TryEnterSession() => _sessionGate.Wait(0) ? new SessionLease(_sessionGate) : null;
    private SessionLease EnterSession() => TryEnterSession() ?? throw new InvalidOperationException("会话正在使用，请稍后再试");

    // 大文件的原文仅取当前页。索引不可用时从 JSONL 直接读取，保留旧会话的兼容路径。
    private bool TryLoadCatalog()
    {
        if (new FileInfo(TranscriptFilePath).Length < 64 * 1024) return false;
        try
        {
            var entries = History.Catalog(_sessionId);
            if (entries == null || entries.Count == 0) return false;
            foreach (var (seq, role, json) in entries)
            {
                var files = ReadArtifacts(json);
                _transcript.Add(new TranscriptEntry(role, null, files, seq));
            }
            _lineNumber = entries[^1].Seq;
            return true;
        }
        catch (Exception e)
        {
            _transcript.Clear();
            Console.Error.WriteLine($"[history] {e.Message}");
            return false;
        }
    }

    // 仅清洗显示副本。旧版本可能写入空附件、缺失字段或非预期类型。
    private static TaskArtifacts? ReadArtifacts(string? json)
    {
        if (json == null) return null;
        try
        {
            var item = JsonSerializer.Deserialize<TaskArtifacts>(json, TranscriptJsonOptions);
            if (item?.Files == null) return null;
            var files = item.Files.Where(f => f != null && !string.IsNullOrWhiteSpace(f.FilePath))
                .Select(f => f with { FileName = f.FileName ?? f.FilePath, FileType = f.FileType ?? "", Kind = f.Kind ?? "file" })
                .ToList();
            return files.Count == 0 ? null : new TaskArtifacts(item.TaskId ?? "", item.WorkingDirectory ?? "", files);
        }
        catch (JsonException) { return null; }
    }

    private Dictionary<int, string> ReadDisplayPage(List<TranscriptEntry> lazy)
    {
        var first = lazy[0].Sequence;
        var last = lazy[^1].Sequence;
        var result = new Dictionary<int, string>();
        try
        {
            result = History.Display(_sessionId, first, last);
            if (lazy.All(e => result.ContainsKey(e.Sequence))) return result;
            History.Forget(_sessionId);
            result = History.Display(_sessionId, first, last);
            if (lazy.All(e => result.ContainsKey(e.Sequence))) return result;
        }
        catch (Exception e) { Console.Error.WriteLine($"[history] {e.Message}"); }
        try
        {
            var seq = first - 1;
            foreach (var line in File.ReadLines(TranscriptFilePath).Skip(first - 1).Take(last - first + 1))
            {
                seq++;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) continue;
                    if ((!root.TryGetProperty("text", out var text) || text.ValueKind != JsonValueKind.String)
                        && !root.TryGetProperty("original", out text)) continue;
                    if (text.ValueKind == JsonValueKind.String) result[seq] = text.GetString()!;
                }
                catch (JsonException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"[history] {ex.Message}");
        }
        return result;
    }

    private static string PendingFile(string path, long revision) => path + ".local-" + revision;

    private static async Task<(AgentSession, long)> LoadSnapshotAsync(AIAgent agent,
        SessionStore store, string id, ISessionCommitSink? sink)
    {
        var path = store.SessionFile(id);
        var dir = Path.GetDirectoryName(path)!;
        var current = Path.Combine(dir, "CURRENT");
        long revision = 0;
        if (File.Exists(current) && (!long.TryParse(File.ReadAllText(current), out revision) || revision <= 0))
            throw new InvalidDataException($"会话 {id} 的 CURRENT 无效");
        if (revision > 0)
        {
            var versionDir = Path.Combine(dir, "versions", revision.ToString());
            using var meta = JsonDocument.Parse(File.ReadAllText(Path.Combine(versionDir, "meta.json")));
            if (meta.RootElement.GetProperty("revision").GetInt64() != revision)
                throw new InvalidDataException($"会话 {id} 的版本 {revision} 不完整");
            var draft = PendingFile(path, revision);
            path = File.Exists(draft) ? draft : Path.Combine(versionDir, "session.json");
        }
        async Task<AgentSession> Restore(string json)
        {
            using var doc = JsonDocument.Parse(json);
            var restored = await agent.DeserializeSessionAsync(doc.RootElement);
            SanitizeOrphanApprovals(restored);
            ToolCallHistoryRepair.Repair(restored);
            return restored;
        }
        if (revision == 0 && sink is { IsVersioned: true } &&
            await sink.LoadCurrentSnapshotAsync(id) is { } snapshot)
            return (await Restore(snapshot), revision);

        // CURRENT 始终受版本协议保护，不能用 legacy 备份覆盖。
        if (revision > 0) return (await Restore(File.ReadAllText(path)), revision);
        Exception? failure = null;
        foreach (var candidate in new[] { path, path + ".bak" })
        {
            if (!File.Exists(candidate)) continue;
            AgentSession restored;
            try { restored = await Restore(File.ReadAllText(candidate)); }
            catch (Exception ex) when (ex is not IOException and not UnauthorizedAccessException and not OperationCanceledException)
            {
                failure = ex;
                continue;
            }
            if (candidate != path)
            {
                if (File.Exists(path)) File.Move(path, path + ".corrupt-" + Guid.NewGuid().ToString("N"));
                DurableFile.Write(path, File.ReadAllText(candidate));
                Console.Error.WriteLine($"[session] 从备份恢复 {id}: {failure?.Message}");
            }
            return (restored, 0);
        }

        var transcript = Path.Combine(dir, "transcript.jsonl");
        var session = await agent.CreateSessionAsync();
        if (File.Exists(transcript) && !id.StartsWith("im-", StringComparison.Ordinal))
        {
            // 只有转写时仍可继续对话。仅恢复最近文本，不伪造工具调用或审批。
            var tail = new Queue<ChatMessage>();
            foreach (var line in File.ReadLines(transcript))
            {
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var row = doc.RootElement;
                    if (row.ValueKind != JsonValueKind.Object ||
                        !row.TryGetProperty("role", out var role) || role.ValueKind != JsonValueKind.String ||
                        role.GetString() is not ("user" or "assistant") ||
                        !row.TryGetProperty("text", out var body) || body.ValueKind != JsonValueKind.String) continue;
                    tail.Enqueue(new ChatMessage(role.GetString() == "user" ? ChatRole.User : ChatRole.Assistant, body.GetString()));
                    if (tail.Count > 40) tail.Dequeue();
                }
                catch (JsonException) { }
            }
            if (tail.Count > 0)
            {
                session.SetInMemoryChatHistory(tail.ToList(), null, null);
                if (failure != null && File.Exists(path)) File.Move(path, path + ".corrupt-" + Guid.NewGuid().ToString("N"));
                return (session, 0);
            }
        }
        if (failure != null) throw new InvalidDataException($"无法恢复会话 {id}", failure);
        return (session, 0);
    }

    private void SelectSession(SessionMeta meta, AgentSession session, long revision)
    {
        var summary = _sessions.SummaryFile(meta.Id);
        var text = File.Exists(summary) ? File.ReadAllText(summary) : "";
        lock (_transcriptLock)
        {
            ApplySession(meta, session, revision, summary, text);
        }
    }

    private void ApplySession(SessionMeta meta, AgentSession session, long revision, string summary, string text)
    {
        // 手动恢复时文件可能仍被占用。读取成功后才提交活动会话和阅读状态。
        var old = (_session, _sessionId, _sessionFile, _transcript, _lineNumber);
        try
        {
            _session = session;
            _sessionId = meta.Id;
            _sessionFile = _sessions.SessionFile(meta.Id);
            _transcript = [];
            ResetTranscriptForCurrentSession();
            if (!ExternalTurnActive) _sessions.Activate(meta.Id);
        }
        catch
        {
            (_session, _sessionId, _sessionFile, _transcript, _lineNumber) = old;
            throw;
        }
        _revision = revision;
        _sessionSummaryFile = summary;
        _sessionIndexFile = summary + ".index";
        _stages = new SessionStageStore(Path.GetDirectoryName(_sessionFile)!);
        _stageAccum.Clear();
        _titleAutoSet = meta.Title != "新对话" && meta.Title != "上次会话";
        _historySummary = text;
        TurnAnswer = "";
        TurnArtifacts = null;
        LoadArchiveIndex();
    }

    // JSONL 是原始记录。消息身份来自事件，而非文本、时间或上下文长度。
    private void AppendOriginal(string role, string raw, string turnId, int ei,
        TaskArtifacts? artifacts = null, ChatMessage? message = null, bool final = false)
    {
        var text = role == "assistant"
            ? LeakedToolCallMarkup.StripForDisplay(PluginManager?.RestoreDisplayText(raw) ?? raw)
            : raw;
        var messageId = Guid.NewGuid().ToString("N");
        string? attachment = null;
        if (message?.Contents.Any(c => c is not TextContent) == true)
        {
            attachment = messageId + ".contents.json";
            DurableFile.Write(Path.Combine(Path.GetDirectoryName(_sessionFile)!, attachment),
                JsonSerializer.Serialize(message.Contents));
        }
        if (text.Length == 0 && (attachment != null || artifacts?.HasFiles == true)) text = "[附件]";
        var row = JsonSerializer.SerializeToUtf8Bytes(new
        {
            messageId, turnId, ei, sequence = _lineNumber + 1, timestamp = DateTimeOffset.UtcNow, role, text, final,
            original = raw == text ? null : raw, artifacts, attachment
        }, TranscriptJsonOptions);
        lock (_transcriptLock)
        {
            using var file = new FileStream(TranscriptFilePath, FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.Read);
            // 异常退出留下的半行或没有换行符的旧记录不能吞掉下一条。
            if (file.Length > 0)
            {
                file.Seek(-1, SeekOrigin.End);
                if (file.ReadByte() != '\n') file.WriteByte((byte)'\n');
            }
            file.Write(row);
            file.WriteByte((byte)'\n');
            file.Flush(true);
            _lineNumber++;
            if (text.Length > 0) _transcript.Add(new TranscriptEntry(role, text, artifacts, _lineNumber));
        }
    }
}
