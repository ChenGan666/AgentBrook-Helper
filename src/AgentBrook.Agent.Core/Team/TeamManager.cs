using System.Text.Json;

namespace AgentBrook.Agent.Team;

/// <summary>一个已派生的工作 Agent 句柄（执行体为后台 WorkerRuntime）。</summary>
public sealed class WorkerHandle
{
    public required string Name { get; init; }
    public required string Role { get; init; }
    public required string WorkerDirectory { get; init; }
    public required WorkerRuntime Runtime { get; init; }
    /// <summary>授予的额外能力（null = 无 shell/MCP）。</summary>
    public WorkerCaps? Caps { get; init; }
}

/// <summary>
/// 项目团队管理器：一个工作目标对应一个项目目录，
/// 主 Agent 可派生多个工作 Agent（各自独立工作区 + 后台执行机），并通过消息总线实时通讯。
/// 主 Agent 的绝对控制（暂停/恢复/停止/关闭）经此转发到各 WorkerRuntime。
/// </summary>
public sealed class TeamManager
{
    private readonly Dictionary<string, WorkerHandle> _workers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Action<string>? _notify;

    public TeamManager(string projectRoot, string goal, Action<string>? notify = null)
    {
        ProjectRoot = projectRoot;
        Goal = goal;
        _notify = notify;

        Directory.CreateDirectory(WorkersRoot);
        Directory.CreateDirectory(SharedDir);
        Directory.CreateDirectory(MessagesDir);

        // 项目元数据
        File.WriteAllText(Path.Combine(projectRoot, "project.json"), JsonSerializer.Serialize(new
        {
            goal,
            createdAt = DateTime.Now,
        }, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    }

    public string ProjectRoot { get; }
    public string Goal { get; }
    public string WorkersRoot => Path.Combine(ProjectRoot, "workers");
    public string SharedDir => Path.Combine(ProjectRoot, "shared");
    public string MessagesDir => Path.Combine(ProjectRoot, "messages");

    /// <summary>升级审批信号量：宿主审批 TCS 单槽 → 项目内审批提示串行化。</summary>
    public SemaphoreSlim EscalationGate { get; } = new(1, 1);

    public IReadOnlyList<string> WorkerNames => [.. _workers.Keys];

    public WorkerHandle? GetWorker(string name) =>
        _workers.TryGetValue(name, out var w) ? w : null;

    /// <summary>确保专属工作区目录存在并返回路径。</summary>
    public string EnsureWorkerDirectory(string name)
    {
        var dir = Path.Combine(WorkersRoot, name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>登记一个已构建好执行体的工作 Agent。</summary>
    public void Register(WorkerHandle handle)
    {
        if (_workers.ContainsKey(handle.Name))
        {
            throw new InvalidOperationException($"工作 Agent {handle.Name} 已存在");
        }
        _workers[handle.Name] = handle;
        if (handle.Caps is { Any: true })
        {
            Audit($"授予「{handle.Name}」能力：{handle.Caps.Describe()}");
        }
        Notify($"🧵 已派生工作 Agent「{handle.Name}」（{handle.Role}）" +
            (handle.Caps is { Any: true } ? $"，已授予：{handle.Caps.Describe()}" : "") +
            $"，工作区：workers/{handle.Name}/");
    }

    /// <summary>能力授予/审批审计（messages/audit.log）。</summary>
    public void Audit(string text)
    {
        try
        {
            File.AppendAllText(Path.Combine(MessagesDir, "audit.log"),
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {text}\n");
        }
        catch { }
    }

    /// <summary>发送消息到某成员收件箱（文件总线，接收方下次任务开始/check_messages 取件）。</summary>
    public void SendMessage(string from, string to, string text)
    {
        Directory.CreateDirectory(MessagesDir);
        var inbox = Path.Combine(MessagesDir, $"{to}.inbox.jsonl");
        var entry = JsonSerializer.Serialize(new
        {
            from,
            text,
            time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
        }, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        File.AppendAllText(inbox, entry + Environment.NewLine);
    }

    /// <summary>取出并清空某成员收件箱的全部消息。</summary>
    public IReadOnlyList<(string From, string Text, string Time)> TakeMessages(string member)
    {
        var inbox = Path.Combine(MessagesDir, $"{member}.inbox.jsonl");
        if (!File.Exists(inbox))
        {
            return [];
        }
        var list = new List<(string, string, string)>();
        foreach (var line in File.ReadAllLines(inbox))
        {
            if (line.Trim().Length == 0)
            {
                continue;
            }
            try
            {
                using var doc = JsonDocument.Parse(line);
                list.Add((
                    doc.RootElement.GetProperty("from").GetString() ?? "",
                    doc.RootElement.GetProperty("text").GetString() ?? "",
                    doc.RootElement.GetProperty("time").GetString() ?? ""));
            }
            catch { }
        }
        File.Delete(inbox);
        return list;
    }

    /// <summary>暂停指定 worker（检查点暂停，队列冻结）。</summary>
    public void PauseWorker(string name) => GetWorker(name)?.Runtime.Pause();

    /// <summary>恢复指定 worker。</summary>
    public void ResumeWorker(string name) => GetWorker(name)?.Runtime.Resume();

    /// <summary>停止指定 worker（终态，会话落盘，工作区保留）。</summary>
    public Task StopWorkerAsync(string name) =>
        GetWorker(name)?.Runtime.StopAsync() ?? Task.CompletedTask;

    /// <summary>收尾项目：全部 worker 停止并落盘，写收尾摘要。</summary>
    public async Task CloseProjectAsync()
    {
        foreach (var name in WorkerNames)
        {
            var rt = GetWorker(name)?.Runtime;
            if (rt is null)
            {
                continue;
            }
            try { await rt.StopAsync(); } catch { }
            try { await rt.PersistSessionAsync(); } catch { }
        }
        try
        {
            var sb = new System.Text.StringBuilder($"# 项目收尾摘要\n\n目标：{Goal}\n");
            foreach (var name in WorkerNames)
            {
                var rt = GetWorker(name)!.Runtime;
                sb.AppendLine($"\n## {name}");
                foreach (var rec in rt.History)
                {
                    sb.AppendLine($"- {rec.Id} [{rec.State}] {rec.Description}" +
                        (rec.ResultFile is null ? "" : $" → workers/{name}/{rec.ResultFile}"));
                }
            }
            File.WriteAllText(Path.Combine(ProjectRoot, "project-final.md"), sb.ToString());
        }
        catch { }
        _workers.Clear();
        Notify("✔ 项目已收尾：全部子代理停止并落盘");
    }

    private void Notify(string text) => _notify?.Invoke(text);
}
