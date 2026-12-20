using System.Text;
using AgentBrook.Agent.Infrastructure;

namespace AgentBrook.Agent.Memory;

/// <summary>显式可编辑的记忆与不可变的历史分开。项目由用户指定，不从对话猜测。</summary>
public sealed class ConversationMemory(Workspace workspace, SessionStore sessions)
{
    private string Folder(string id)
    {
        if (sessions.Get(id) == null) throw new InvalidOperationException("会话不存在");
        return Path.GetDirectoryName(sessions.SessionFile(id))!;
    }

    public string Project(string id) => Load(Path.Combine(Folder(id), "project.txt"));

    public void SetProject(string id, string name)
    {
        var key = name.Trim();
        if (key.Length > 64 || key.Any(char.IsControl)) throw new ArgumentException("项目名称过长或含控制字符");
        DurableFile.Write(Path.Combine(Folder(id), "project.txt"), key);
    }

    private string? Location(string id, string scope)
    {
        var dir = Folder(id);
        return scope switch
        {
            "working" => Path.Combine(dir, "working.md"),
            "session" => Path.Combine(dir, "notes.md"),
            "project" when Project(id) is { Length: > 0 } key =>
                Path.Combine(workspace.MemoryDir, "projects",
                    Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".md"),
            "project" => null,
            "user" => Path.Combine(workspace.MemoryDir, MarkdownMemoryProvider.CoreFileName),
            _ => throw new ArgumentOutOfRangeException(nameof(scope))
        };
    }

    private static string Load(string? path) => File.Exists(path) ? File.ReadAllText(path) : "";
    public string Read(string id, string scope) => Load(Location(id, scope));
    public void Write(string id, string scope, string content)
    {
        var path = Location(id, scope) ?? throw new InvalidOperationException("请先关联项目");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        DurableFile.Write(path, content, backup: true);
    }

    internal string Context(string id)
    {
        var sb = new StringBuilder();
        foreach (var scope in new[] { "working", "session", "project" })
        {
            var text = Read(id, scope);
            if (string.IsNullOrWhiteSpace(text)) continue;
            sb.AppendLine($"[{scope}]").AppendLine(BrookAgent.ClipToLineBoundary(text, 1200));
        }
        return sb.ToString();
    }
}
