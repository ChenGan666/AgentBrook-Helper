using System.ComponentModel;
using System.Text.Json;

namespace AgentBrook.Agent.Team;

/// <summary>
/// 工作 Agent 的消息收发工具（文件总线：messages/&lt;to&gt;.inbox.jsonl）。
/// 构造时传入本 worker 实名：send_message 的 from=自己、check_messages 读自己的收件箱
/// （修复历史版本 from 恒为 "worker"、收件箱错读 orchestrator.inbox 的归属错位）。
/// </summary>
public sealed class TeamMessageBus(string messagesDir, string workerName)
{
    private readonly string _messagesDir = messagesDir;
    private readonly string _workerName = workerName;

    [Description("给项目中的其他成员发送消息（to 填成员名：orchestrator 或某个工作 Agent 名）。")]
    public string send_message(
        [Description("目标成员名：orchestrator 或工作 Agent 名")] string to,
        [Description("消息内容")] string text)
    {
        Directory.CreateDirectory(_messagesDir);
        var inbox = Path.Combine(_messagesDir, $"{to.Trim()}.inbox.jsonl");
        var entry = JsonSerializer.Serialize(new
        {
            from = _workerName,
            text,
            time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
        });
        File.AppendAllText(inbox, entry + Environment.NewLine);
        return $"已发送给 {to}。";
    }

    [Description("取出并清空你的收件箱消息（其他成员发来的留言）。")]
    public string check_messages()
    {
        var inbox = Path.Combine(_messagesDir, $"{_workerName}.inbox.jsonl");
        if (!File.Exists(inbox))
        {
            return "（收件箱为空）";
        }
        var lines = File.ReadAllLines(inbox).Where(l => l.Trim().Length > 0).ToList();
        File.Delete(inbox);
        return lines.Count == 0 ? "（收件箱为空）" : string.Join("\n", lines);
    }
}
