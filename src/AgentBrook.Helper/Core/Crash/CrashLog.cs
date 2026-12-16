using System.Text;

namespace AgentBrook.Helper.Core.Crash;

/// <summary>
/// 运行日志旁路：把 Console.Error/Out 同步落盘（helper.log），并保留最近若干行的内存环形缓冲。
/// 原生崩溃（如 Avalonia 渲染线程 SIGSEGV）在进程内无法捕获，下一次启动靠这份日志 + 系统崩溃报告还原现场。
/// </summary>
internal static class CrashLog
{
    private static readonly object Gate = new();
    private static readonly Queue<string> Recent = new();
    private static StreamWriter? _writer;
    private static string _path = "";
    private static bool _installed;
    private static TextWriter? _originalError;
    private static TextWriter? _originalOut;

    private const int KeepLines = 120;
    private const int MaxEachLine = 2000;
    private const long MaxFileBytes = 2 * 1024 * 1024;

    /// <summary>安装日志旁路（只装一次）。失败不影响原 Console 输出。</summary>
    public static void Install(string logPath)
    {
        lock (Gate)
        {
            if (_installed)
            {
                return;
            }
            _installed = true;
            try
            {
                var dir = Path.GetDirectoryName(logPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                _path = logPath;
                _writer = new StreamWriter(new FileStream(logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                {
                    AutoFlush = true,
                };
                _originalError = Console.Error;
                _originalOut = Console.Out;
                Console.SetError(new TeeWriter(Console.Error));
                Console.SetOut(new TeeWriter(Console.Out));
            }
            catch
            {
                // 日志落盘失败（磁盘只读等）不阻断主流程
                _writer = null;
            }
        }
    }

    /// <summary>测试复位移除旁路并恢复 Console 输出（运行时不会调用）。</summary>
    internal static void ResetForTests()
    {
        lock (Gate)
        {
            try { _writer?.Dispose(); } catch { }
            _writer = null;
            _path = "";
            Recent.Clear();
            if (_originalError is not null)
            {
                try { Console.SetError(_originalError); } catch { }
                _originalError = null;
            }
            if (_originalOut is not null)
            {
                try { Console.SetOut(_originalOut); } catch { }
                _originalOut = null;
            }
            _installed = false;
        }
    }

    /// <summary>追加一行日志（自动加时间戳，写盘 + 内存缓冲）。线程安全，异常吞掉。</summary>
    public static void WriteLine(string? line)
    {
        if (line is null)
        {
            return;
        }
        if (line.Length > MaxEachLine)
        {
            line = line[..MaxEachLine] + "…";
        }
        var stamped = $"{DateTime.Now:HH:mm:ss.fff} {line}";
        lock (Gate)
        {
            Recent.Enqueue(stamped);
            while (Recent.Count > KeepLines)
            {
                Recent.Dequeue();
            }
            try
            {
                _writer?.WriteLine(stamped);
                if (_writer is not null && _writer.BaseStream.Length > MaxFileBytes)
                {
                    // 超限转存为 .1 后重新开始，保留最近一段（不删除历史）
                    _writer.Flush();
                    _writer.Dispose();
                    _writer = null;
                    if (!string.IsNullOrEmpty(_path))
                    {
                        try { File.Move(_path, _path + ".1", overwrite: true); } catch { }
                        _writer = new StreamWriter(new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                        {
                            AutoFlush = true,
                        };
                    }
                }
            }
            catch
            {
                // 忽略写盘失败
            }
        }
    }

    /// <summary>当前进程内存中最近的日志行（崩溃捕获时用，不依赖磁盘可写）。</summary>
    public static string CurrentTail(int maxLines = 80, int maxChars = 8000)
    {
        lock (Gate)
        {
            return JoinTail(Recent, maxLines, maxChars);
        }
    }

    /// <summary>读取日志文件末尾若干行（读取启动前上一次运行的 helper.log）。</summary>
    public static string ReadTail(string path, int maxLines = 80, int maxChars = 8000)
    {
        try
        {
            if (!File.Exists(path))
            {
                return "";
            }
            // 只读文件尾部，避免大文件整读
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var take = (int)Math.Min(fs.Length, 256 * 1024);
            fs.Seek(-take, SeekOrigin.End);
            using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var text = reader.ReadToEnd();
            var lines = text.Replace("\r\n", "\n").Split('\n').ToList();
            while (lines.Count > 0 && lines[^1].Length == 0)
            {
                lines.RemoveAt(lines.Count - 1);   // 文件末尾换行不算一行
            }
            if (lines.Count > maxLines)
            {
                lines = lines.Skip(lines.Count - maxLines).ToList();
            }
            return JoinTail(lines, maxLines, maxChars);
        }
        catch
        {
            return "";
        }
    }

    private static string JoinTail(IEnumerable<string> lines, int maxLines, int maxChars)
    {
        var list = lines.ToList();
        if (list.Count > maxLines)
        {
            list = list.Skip(list.Count - maxLines).ToList();
        }
        var text = string.Join("\n", list).TrimEnd();
        if (text.Length > maxChars)
        {
            text = text[^maxChars..];
        }
        return text;
    }

    /// <summary>把字符流按行切分后同时写原输出与日志文件（不改变终端输出行为）。</summary>
    private sealed class TeeWriter : TextWriter
    {
        private readonly TextWriter _inner;
        private readonly StringBuilder _line = new();

        public TeeWriter(TextWriter inner) => _inner = inner;

        public override Encoding Encoding => _inner.Encoding;

        public override void Write(char value)
        {
            try { _inner.Write(value); } catch { }
            lock (_line)
            {
                if (value == '\n')
                {
                    FlushLineLocked();
                }
                else if (value != '\r')
                {
                    _line.Append(value);
                    if (_line.Length > 8000)
                    {
                        FlushLineLocked();
                    }
                }
            }
        }

        public override void Write(string? value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return;
            }
            try { _inner.Write(value); } catch { }
            lock (_line)
            {
                foreach (var ch in value)
                {
                    if (ch == '\n')
                    {
                        FlushLineLocked();
                    }
                    else if (ch != '\r')
                    {
                        _line.Append(ch);
                    }
                }
                if (_line.Length > 8000)
                {
                    FlushLineLocked();
                }
            }
        }

        public override void WriteLine(string? value)
        {
            Write(value);
            Write('\n');
        }

        public override void Flush()
        {
            try { _inner.Flush(); } catch { }
        }

        private void FlushLineLocked()
        {
            if (_line.Length == 0)
            {
                return;
            }
            var line = _line.ToString();
            _line.Clear();
            CrashLog.WriteLine(line);
        }
    }
}
