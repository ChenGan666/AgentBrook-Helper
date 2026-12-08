using System.ComponentModel;
using System.Text;
using AgentBrook.Agent.Infrastructure;

namespace AgentBrook.Agent.Tools;

/// <summary>
/// 工作区沙箱内的文件读写工具（所有路径都被限制在 workspace 根目录内）。
/// <paramref name="writtenNote"/>：写入后按路径追加一句提示（宿主用它提醒"交付文件请登记"，本类不认识交付目录）；
/// <paramref name="imageHint"/>：读到图片时的提示语（挂了 vision_check 的 Agent 指向它，其余沿用默认）。
/// </summary>
public sealed class FileTools(Workspace workspace, int maxOutputChars, Action<string>? onWrite = null,
    Func<string, string?>? writtenNote = null, string? imageHint = null)
{
    private readonly Workspace _workspace = workspace;
    private readonly int _maxOutputChars = maxOutputChars;
    private readonly Action<string>? _onWrite = onWrite;   // 产物采集：每次落盘登记绝对路径
    private readonly Func<string, string?>? _writtenNote = writtenNote;
    private readonly string? _imageHint = imageHint;

    /// <summary>默认的图片提示（工具面里没有视觉能力时）。</summary>
    public const string DefaultImageHint =
        "这是图片（二进制），文本工具无法读取其内容。当前模型不支持视觉输入——请告知用户：图片已妥善保存，如需查看图片请使用支持视觉的模型，或由用户描述图片内容。";

    /// <summary>主 Agent 的图片提示（doc/Capability/01 §6.3）：把模型引到 vision_check。</summary>
    public const string VisionImageHint = "这是图片，无法以文本读取。需要了解图片内容时调用 vision_check(path, question)。";

    [Description("列出工作区内目录的内容。path 相对工作区根目录，默认列出根目录。条目很多时只保留开头与结尾。")]
    public string list_dir([Description("目录相对路径，如 notes 或 .")] string path = ".")
    {
        var dir = _workspace.ResolveInside(path);
        if (!Directory.Exists(dir))
        {
            return $"目录不存在：{path}";
        }

        var sb = new StringBuilder();
        var entries = 0;
        foreach (var d in Directory.GetDirectories(dir).Order(StringComparer.OrdinalIgnoreCase))
        {
            sb.AppendLine($"[目录] {Path.GetFileName(d)}/");
            entries++;
        }
        foreach (var f in Directory.GetFiles(dir).Order(StringComparer.OrdinalIgnoreCase))
        {
            var size = new FileInfo(f).Length;
            sb.AppendLine($"[文件] {Path.GetFileName(f)}  ({size:N0} B)");
            entries++;
        }
        var text = sb.Length == 0 ? $"（{path} 为空目录）" : sb.ToString().TrimEnd();
        if (text.Length > _maxOutputChars)
        {
            // 构建输出目录、node_modules 这类目录动辄上万项：保头保尾，并交代总数
            text = OutputTruncator.HeadTail(text, _maxOutputChars, headRatio: 0.5, errorBoost: false,
                hint: $"；目录共 {entries:N0} 项，可换更具体的子目录");
        }
        return text;
    }

    // 已知二进制/媒体扩展名：读入会变成乱码洪水（曾把会话上下文撑爆到数百万 token），必须拒读
    private static readonly HashSet<string> BinaryExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".ico", ".tiff",
        ".pdf", ".zip", ".gz", ".tar", ".rar", ".7z", ".dmg",
        ".mp3", ".mp4", ".mov", ".wav", ".aac", ".flac",
        ".docx", ".xlsx", ".pptx", ".exe", ".dll", ".dylib", ".so", ".bin", ".woff", ".woff2",
    };

    /// <summary>检测文件是否疑似二进制（前 512 字节出现 NUL 字节即判定）。</summary>
    private static bool LooksLikeBinary(string path)
    {
        using var fs = File.OpenRead(path);
        var buf = new byte[512];
        var read = fs.Read(buf, 0, buf.Length);
        return buf.Take(read).Any(b => b == 0);
    }

    /// <summary>超过该大小的文本文件拒读：整块读进内存会把进程撑爆（tail_lines / grep / offset 会让模型更大胆地读大文件）。</summary>
    public const long MaxTextFileBytes = 32L * 1024 * 1024;

    /// <summary>read_file 单次读取的默认字符数。</summary>
    public const int DefaultMaxChars = 20_000;

    [Description("读取工作区内的文本文件。超出长度上限时分段返回，截断提示里给出继续读取的 offset。图片等二进制文件无法读取。")]
    public async Task<string> read_file(
        [Description("文件相对路径，如 notes/todo.md")] string path,
        [Description("本次最多读取的字符数，默认 20000")] int max_chars = 20000,
        [Description("从全文第几个字符开始读（默认 0）。上一次返回的截断提示里会给出下一段的 offset")] int offset = 0)
    {
        var full = _workspace.ResolveInside(path);
        if (!File.Exists(full))
        {
            return $"文件不存在：{path}";
        }

        if (BinaryExtensions.Contains(Path.GetExtension(full)))
        {
            var size = new FileInfo(full).Length;
            var hint = Path.GetExtension(full).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp"
                ? _imageHint ?? DefaultImageHint
                : "这是二进制文件，文本工具无法读取其内容。";
            return $"（无法以文本读取：{path}，{size:N0} 字节。{hint}请勿再次尝试读取。）";
        }

        if (LooksLikeBinary(full))
        {
            return $"（无法以文本读取：{path} 是二进制文件。请勿再次尝试读取。）";
        }

        var info = new FileInfo(full);
        if (info.Length > MaxTextFileBytes)
        {
            return $"（文件过大，无法整体读取：{path}，{info.Length:N0} 字节，上限 {MaxTextFileBytes / (1024 * 1024)} MB。" +
                    "请改用 run_command 配合 tail_lines 或 grep，只取需要的部分。）";
        }

        var content = await File.ReadAllTextAsync(full);
        return Slice(content, offset, max_chars <= 0 ? DefaultMaxChars : max_chars);
    }

    /// <summary>
    /// 分段读取（doc/Capability/01 §3.5）：不截头；没读完时在提示里给出下一段与"读结尾"的 offset，
    /// 读结尾不需要单独的参数。纯函数，供 read_file 与 memory_read 共用。
    /// </summary>
    public static string Slice(string content, int offset, int maxChars)
    {
        if (content.Length == 0)
        {
            return "";
        }
        offset = Math.Max(0, offset);
        if (offset >= content.Length)
        {
            return $"（offset 超出文件末尾：全文 {content.Length:N0} 字符，本次从 offset={offset:N0} 开始读，没有可显示的内容。）";
        }
        if (maxChars <= 0)
        {
            maxChars = DefaultMaxChars;
        }
        var end = Math.Min(content.Length, offset + (long)maxChars);
        var segment = content[offset..(int)end];
        if (end >= content.Length)
        {
            return segment;
        }
        var tailStart = Math.Max(0, content.Length - maxChars);
        return segment + $"\n\n…（全文 {content.Length:N0} 字符，本次显示 [{offset:N0}, {end:N0})；" +
                           $"继续读下一段 offset={end:N0}；读结尾 offset={tailStart:N0}）";
    }

    [Description("写入（或创建）工作区内的文本文件。目录不存在时自动创建；同名文件会被覆盖。")]
    public async Task<string> write_file(
        [Description("文件相对路径，如 notes/todo.md")] string path,
        [Description("要写入的完整文本内容")] string content)
    {
        var full = _workspace.ResolveInside(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        await File.WriteAllTextAsync(full, content, Encoding.UTF8);
        _onWrite?.Invoke(full);
        var note = _writtenNote?.Invoke(full);
        return $"已写入 {Path.GetRelativePath(_workspace.Root, full)}（{content.Length:N0} 字符）。"
               + (string.IsNullOrWhiteSpace(note) ? "" : "\n" + note.Trim());
    }

    [Description("在指定文件末尾追加文本（文件不存在时创建）。适合追加日志或要点。")]
    public async Task<string> append_file(
        [Description("文件相对路径")] string path,
        [Description("要追加的文本")] string content)
    {
        var full = _workspace.ResolveInside(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        await File.AppendAllTextAsync(full, content);
        _onWrite?.Invoke(full);
        return $"已追加 {content.Length:N0} 字符到 {Path.GetRelativePath(_workspace.Root, full)}。";
    }
}
