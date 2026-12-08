using System.ComponentModel;
using AgentBrook.Agent.Infrastructure;

namespace AgentBrook.Agent.Tools;

/// <summary>产物登记工具：Agent 把最终交付文件放入任务目录 deliverables/ 后调用，登记文件与用途说明。</summary>
public sealed class ArtifactTools(Workspace workspace, ArtifactCollector collector)
{
    private readonly Workspace _workspace = workspace;
    private readonly ArtifactCollector _collector = collector;

    private const string DescriptionExamples =
        "例如：合同扫描件、第三季度销售数据汇总（按地区）、产品首页设计稿 v2。";

    [Description("登记一个最终交付产物文件（path 相对工作区根，通常位于 tasks/<任务目录>/deliverables/ 下；description 为一句话用途说明）。每个交付文件都应调用一次。description 必须写明这个文件具体是什么：留空、或只写「文档」「图片」这类泛称不会被登记。")]
    public string register_artifact(
        [Description("交付文件相对路径，如 tasks/xxx/deliverables/report.docx")] string path,
        [Description("文件用途的一句话说明，展示给用户。要具体，如「合同扫描件」「第三季度销售数据汇总（按地区）」")] string description = "")
    {
        try
        {
            // 描述校验（doc/Capability/01 §6.4）：界面按文件类型本来就会给出泛称，模型再写一遍等于没登记
            var desc = (description ?? "").Trim();
            if (desc.Length == 0)
            {
                return "未登记：description 不能为空。请写明这个文件对用户的用途（一句话），" + DescriptionExamples;
            }
            if (ArtifactCollector.IsGenericDescription(desc))
            {
                return $"未登记：「{desc}」是按文件类型自动给出的说法，等于没有说明。请写明这个文件具体是什么，" + DescriptionExamples;
            }

            var full = _workspace.ResolveInside(path);
            if (!File.Exists(full))
            {
                return $"文件不存在：{path}。请确认交付文件已生成后再登记。";
            }
            _collector.RegisterArtifact(full, description);
            return $"已登记产物：{Path.GetFileName(full)}";
        }
        catch (Exception ex)
        {
            return $"登记失败：{ex.Message}";
        }
    }
}
