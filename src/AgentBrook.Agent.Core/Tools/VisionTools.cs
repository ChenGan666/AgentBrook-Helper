using System.ComponentModel;
using AgentBrook.Agent.Infrastructure;
using Microsoft.Extensions.AI;

namespace AgentBrook.Agent.Tools;

/// <summary>
/// 视觉验收（doc/Capability/01 §6.2）：把工作区里的一张图片交给视觉模型提问。
/// <para>旁路调用——图片不进入对话上下文，只有文字回答回到主回合。模型解析见 <see cref="ModelRouter.ResolveVision"/>：
/// Agent:VisionModel，为空则用当前对话模型（不回退到清单首个模型，那个位置约定是轻量文本模型）。</para>
/// <para>所有失败都以文本返回（不抛异常）：模型不支持图片输入、文件问题、调用异常、超时，各带下一步。</para>
/// </summary>
public sealed class VisionTools(
    Workspace workspace,
    Func<(string Model, IChatClient Client)> resolveVision,
    Func<string, string> restoreText,
    Func<string, string?>? inputTypesOf = null,
    Action<string>? log = null)
{
    private readonly Workspace _workspace = workspace;
    private readonly Func<(string Model, IChatClient Client)> _resolveVision = resolveVision;
    private readonly Func<string, string> _restoreText = restoreText;
    private readonly Func<string, string?>? _inputTypesOf = inputTypesOf;   // 模型名 → 输入类型记录（没有记录返回 null）
    private readonly Action<string>? _log = log;

    /// <summary>图片大小上限：再大的图先压缩（请求体与供应商限制都吃紧）。</summary>
    public const long MaxImageBytes = 20L * 1024 * 1024;

    /// <summary>单次检查的总超时（图片请求比文本慢，但不能挂住回合）。</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>回答的字符上限（回答进对话上下文，超长取头尾）。</summary>
    public const int MaxAnswerChars = 4_000;

    /// <summary>支持的图片格式 → MIME（与主窗口附件同一套）。</summary>
    public static readonly IReadOnlyDictionary<string, string> ImageMimeTypes =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [".png"] = "image/png",
            [".jpg"] = "image/jpeg",
            [".jpeg"] = "image/jpeg",
            [".webp"] = "image/webp",
            [".gif"] = "image/gif",
            [".bmp"] = "image/bmp",
        };

    /// <summary>该模型是否明确不支持图片输入（输入类型有记录且不含 image）。没有记录时按"未知，试了再说"。</summary>
    public static bool DeclaresNoImageInput(string? inputTypes) =>
        !string.IsNullOrWhiteSpace(inputTypes)
        && !inputTypes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(t => string.Equals(t, "image", StringComparison.OrdinalIgnoreCase));

    /// <summary>看不了图时的引导：写明图片在哪、为什么看不了、下一步怎么做。</summary>
    public static string CannotViewGuidance(string path, string model, string reason) =>
        $"未执行检查：{reason}。下一步：告知用户图片已保存到 {path}，模型 {model} 看不了图片；"
        + "需要核对内容时请用户自行查看，或在设置里换用支持图片输入的模型（也可以在 appsettings 里配置 Agent:VisionModel 指定看图的模型）；"
        + "交付说明里如实注明「这张图没有经过模型核对」。";

    [Description("把一张图片（png/jpg/jpeg/webp/gif/bmp，不超过 20MB）交给视觉模型并回答关于它的问题——交付前用它确认截图、渲染图、长图的内容与预期一致。图片只送给视觉模型、不进入对话上下文，只返回文字回答。PDF 请先转成 PNG。")]
    public async Task<string> vision_check(
        [Description("图片相对工作区根目录的路径，如 tasks/xxx/deliverables/poster.png")] string path,
        [Description("要确认的事情，一次问清楚。例：这是后台管理界面还是手机客户端界面？页面标题写了什么？图里有没有错位的元素？")] string question,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(question))
        {
            return "请给出要确认的问题，例如：这是后台管理界面还是客户端界面？";
        }
        string full;
        try
        {
            full = _workspace.ResolveInside(path);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return $"路径不可用：{path}（{ex.Message}）";
        }
        if (!File.Exists(full))
        {
            return $"图片不存在：{path}。请先用 list_dir 确认文件位置。";
        }

        var ext = Path.GetExtension(full);
        if (string.Equals(ext, ".pdf", StringComparison.OrdinalIgnoreCase))
        {
            return $"vision_check 暂不支持 PDF：{path}。请先把要检查的那一页转成 PNG（例如用 run_command 执行 pdftoppm 或 PyMuPDF），再对 PNG 调用 vision_check。";
        }
        if (!ImageMimeTypes.TryGetValue(ext, out var mime))
        {
            return $"vision_check 只支持图片（{string.Join(" / ", ImageMimeTypes.Keys)}）：{path} 是 {(ext.Length == 0 ? "无扩展名" : ext)} 文件。";
        }
        long size;
        try
        {
            size = new FileInfo(full).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"读取图片失败：{path}（{ex.Message}）";
        }
        if (size > MaxImageBytes)
        {
            return $"图片过大：{path} 有 {size / 1024.0 / 1024.0:F1} MB，上限 {MaxImageBytes / 1024 / 1024} MB。请先压缩或缩小尺寸后再检查。";
        }

        var (model, client) = _resolveVision();
        var inputTypes = _inputTypesOf?.Invoke(model);
        if (DeclaresNoImageInput(inputTypes))
        {
            return CannotViewGuidance(path, model, $"模型 {model} 不支持图片输入（{inputTypes}）");
        }

        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(full, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return $"读取图片失败：{path}（{ex.Message}）";
        }

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(Timeout);
            // 与主窗口附件同一请求形态：一条 User 消息 = 图片数据 + 文字问题
            var response = await client.GetResponseAsync(
                [
                    new ChatMessage(ChatRole.User, [new DataContent(bytes, mime), new TextContent(question)]),
                ],
                new ChatOptions { ModelId = model },
                cts.Token).ConfigureAwait(false);
            var answer = _restoreText((response.Text ?? "").Trim());
            if (string.IsNullOrWhiteSpace(answer))
            {
                _log?.Invoke($"[vision_check] 模型 {model} 没有返回内容：{path}");
                return CannotViewGuidance(path, model, $"模型 {model} 没有返回任何内容（可能不支持图片输入）");
            }
            return $"vision_check（{path}，模型 {model}）：\n"
                   + OutputTruncator.HeadTail(answer, MaxAnswerChars, headRatio: 0.5, errorBoost: false,
                       hint: "；回答过长已截取头尾");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _log?.Invoke($"[vision_check] 超时（{Timeout.TotalSeconds:F0} 秒）：{path}");
            return $"检查超时：模型 {model} 在 {Timeout.TotalSeconds:F0} 秒内没有返回（{path}）。可以重试一次；"
                   + "仍不行就按「检查不了」处理，在交付说明里如实注明这张图没有经过模型核对。";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log?.Invoke($"[vision_check] 调用失败：{ex.GetType().Name}: {ex.Message}");
            return CannotViewGuidance(path, model, $"调用失败（{ex.GetType().Name}: {ex.Message}），模型可能不支持图片输入");
        }
    }
}
