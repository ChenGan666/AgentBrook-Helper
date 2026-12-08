using System.Text;

namespace AgentBrook.Agent.Infrastructure;

/// <summary>
/// 进程输出的流式捕获（doc/Capability/01 §3.6）：只保留开头与结尾，中间丢弃并计数。
/// 逐块经同一个 StreamReader 解码，多字节字符不会跨块被拆开；未超上限时结果与 ReadToEndAsync 逐字一致。
/// </summary>
public sealed class OutputCapture
{
    /// <summary>开头缓冲（字符）。</summary>
    public const int DefaultHeadChars = 256 * 1024;

    /// <summary>结尾缓冲（字符）。tail_lines 上限 5,000 行，按每行 100–500 字符需要 0.5–2.5 MB，取 4 MB 留余量。</summary>
    public const int DefaultTailChars = 4 * 1024 * 1024;

    private const int ChunkChars = 32 * 1024;

    private readonly int _headLimit;
    private readonly int _tailLimit;
    private readonly StringBuilder _head = new();
    private readonly LinkedList<string> _tail = new();
    private long _total;
    private long _tailChars;
    private Exception? _fault;
    private volatile bool _reading;
    private bool _aligned;
    private long _gap;                 // 读完并对齐后的未捕获字符数
    private bool _headCut;             // 开头缓冲里连一个换行都没有：末尾是半行
    private bool _tailCut;             // 结尾缓冲里连一个换行都没有：开头是半行

    public OutputCapture(int headLimit = DefaultHeadChars, int tailLimit = DefaultTailChars)
    {
        _headLimit = Math.Max(0, headLimit);
        _tailLimit = Math.Max(0, tailLimit);
    }

    /// <summary>输出总字符数（含未捕获部分）。</summary>
    public long TotalChars => Volatile.Read(ref _total);

    /// <summary>
    /// 开头与结尾缓冲都没装下的字符数（含为了让两段都对齐到整行而丢掉的残行）。
    /// 调用方把这个数字写进输出头。
    /// </summary>
    public long UncapturedChars
    {
        get
        {
            lock (_tail)
            {
                AlignBuffers();
                return _gap;
            }
        }
    }

    /// <summary>读到底或被取消；读取异常先记下，由调用方在正常路径上决定是否抛出。</summary>
    public static async Task<OutputCapture> ReadAsync(StreamReader reader, int headLimit, int tailLimit,
        CancellationToken cancellationToken)
    {
        var capture = new OutputCapture(headLimit, tailLimit);
        capture._reading = true;
        var buffer = new char[ChunkChars];
        try
        {
            while (true)
            {
                var n = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (n <= 0)
                {
                    break;
                }
                capture.Append(buffer.AsMemory(0, n));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 超时终止路径：已捕获部分保留，不再读
        }
        catch (Exception ex)
        {
            capture._fault = ex;
        }
        finally
        {
            capture._reading = false;
        }
        return capture;
    }

    /// <summary>读取过程中发生的异常（被取消除外）；调用方在需要时重抛。</summary>
    public void ThrowIfFaulted()
    {
        if (_fault is not null)
        {
            throw _fault;
        }
    }

    public void Append(ReadOnlyMemory<char> chunk)
    {
        Interlocked.Add(ref _total, chunk.Length);
        var headRoom = _headLimit - _head.Length;
        if (headRoom > 0)
        {
            lock (_tail)
            {
                _head.Append(chunk.Span[..Math.Min(chunk.Length, headRoom)]);
            }
        }
        // 尾部按块入队，总量超限时从队头裁剪
        var text = chunk.ToString();
        lock (_tail)
        {
            _tail.AddLast(text);
            _tailChars += text.Length;
            while (_tailChars > _tailLimit && _tail.First is { } first)
            {
                var over = _tailChars - _tailLimit;
                if (first.Value.Length <= over)
                {
                    _tailChars -= first.Value.Length;
                    _tail.RemoveFirst();
                }
                else
                {
                    first.Value = first.Value[(int)over..];
                    _tailChars -= over;
                }
            }
        }
    }

    /// <summary>
    /// 读完之后调用一次：输出没有完整捕获时，把开头缓冲裁到最后一个换行、结尾缓冲裁到第一个换行，
    /// 两段都以整行开始和结束（整段都没有换行时在切口处标"…"，不让半行冒充整行）。
    /// </summary>
    private void AlignBuffers()
    {
        if (_aligned || _reading || _total <= _headLimit || _total <= _tailLimit)
        {
            return;   // 完整捕获：不需要对齐
        }
        _aligned = true;

        long headSource;
        var headText = _head.ToString();
        var lastNl = headText.LastIndexOf('\n');
        if (lastNl >= 0)
        {
            _head.Length = lastNl + 1;
            headSource = lastNl + 1;
        }
        else
        {
            headSource = headText.Length;   // 首行比开头缓冲还长：保留，但标出切口
            _headCut = true;
        }

        if (_tail.First is { } first)
        {
            var nl = first.Value.IndexOf('\n');
            if (nl >= 0)
            {
                if (nl + 1 >= first.Value.Length)
                {
                    _tail.RemoveFirst();
                }
                else
                {
                    first.Value = first.Value[(nl + 1)..];
                }
                _tailChars -= nl + 1;
            }
            else
            {
                _tailCut = true;           // 结尾缓冲里没有换行：开头是半行
            }
        }

        _gap = Math.Max(0, _total - headSource - _tailChars);
    }

    /// <summary>
    /// 捕获到的文本：完整输出，或"开头 + 结尾"两段（都以整行为边界）。
    /// 不在流内插说明行：未捕获量由调用方写进输出头，文本保持纯净，行号与 tail_lines 不受干扰。
    /// </summary>
    public string ToText()
    {
        lock (_tail)
        {
            if (_total <= _headLimit)
            {
                return _head.ToString();
            }
            var tail = string.Concat(_tail);
            if (_total <= _tailLimit)
            {
                return tail;
            }
            AlignBuffers();
            tail = string.Concat(_tail);
            var head = _head.ToString();
            if (_headCut)
            {
                head += '…';
            }
            if (head.Length > 0 && head[^1] != '\n')
            {
                head += '\n';
            }
            if (_tailCut)
            {
                tail = "…" + tail;
            }
            return head + tail;
        }
    }
}
