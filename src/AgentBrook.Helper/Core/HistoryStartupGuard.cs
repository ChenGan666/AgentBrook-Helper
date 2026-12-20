namespace AgentBrook.Helper.Core;

// 只记录从加载会话到界面回放完成之间的未完成启动。标记不含会话内容。
internal sealed class HistoryStartupGuard(string workspace)
{
    private readonly string _path = Path.Combine(workspace, ".history-startup");

    public bool Begin()
    {
        try
        {
            var failures = File.Exists(_path) && int.TryParse(File.ReadAllText(_path), out var n)
                ? Math.Clamp(n, 0, 2) : 0;
            File.WriteAllText(_path, (failures + 1).ToString());
            return failures >= 2;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"[history] startup marker: {ex.Message}");
            return false;
        }
    }

    public void Complete()
    {
        try { File.Delete(_path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Console.Error.WriteLine($"[history] startup marker: {ex.Message}"); }
    }
}
