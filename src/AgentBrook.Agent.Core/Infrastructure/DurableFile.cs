namespace AgentBrook.Agent.Infrastructure;

internal static class DurableFile
{
    // 同目录提交；先刷盘，再原子替换。备份只保存上一次成功提交。
    internal static void Write(string path, string text, bool backup = false)
    {
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(System.Text.Encoding.UTF8.GetBytes(text));
                file.Flush(true);
            }
            if (backup && File.Exists(path))
                File.Replace(tmp, path, path + ".bak");
            else
                File.Move(tmp, path, true);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }
}
