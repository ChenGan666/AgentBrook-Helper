namespace AgentBrook.Agent.Configuration;

/// <summary>appsettings.json 的顶层配置模型。</summary>
public sealed class AppConfig
{
    public LlmOptions LLM { get; set; } = new();
    public AgentOptions Agent { get; set; } = new();
    public McpOptions MCP { get; set; } = new();

    /// <summary>插件系统配置。</summary>
    public PluginsOptions Plugins { get; set; } = new();
}

/// <summary>模型接入参数（OpenAI 兼容端点）。</summary>
public sealed class LlmOptions
{
    public string BaseUrl { get; set; } = "https://api.deepseek.com/v1";

    /// <summary>留空时优先取环境变量 DEEPSEEK_API_KEY。</summary>
    public string ApiKey { get; set; } = "";

    public string DefaultModel { get; set; } = "deepseek-flash";

    /// <summary>/model 命令可切换的模型清单（默认值由 appsettings.json 提供）。</summary>
    public List<string> Models { get; set; } = [];

    /// <summary>
    /// 推理力度：none / low / medium / high / extrahigh；留空使用模型默认。
    /// DeepSeek 思考模型要求把 reasoning_content 回传给 API，而审批续跑等场景无法保证，
    /// 因此 DeepSeek 下建议设为 none 关闭思考模式。
    /// </summary>
    public string? ReasoningEffort { get; set; }
}

/// <summary>智能体自身参数与工具约束。</summary>
public sealed class AgentOptions
{
    public string Id { get; set; } = "brook-main";

    public string Name { get; set; } = "brook";

    public string Description { get; set; } = "AgentBrook 通用智能体：具备 Markdown 记忆、技能、文件读写、命令行与 MCP 工具。";

    public string Instructions { get; set; } = "You are a helpful assistant.";

    /// <summary>工作区根目录（相对路径基于应用根目录解析）。</summary>
    public string WorkspaceRoot { get; set; } = "workspace";

    /// <summary>Shell 命令默认超时（秒）。</summary>
    public int ShellTimeoutSeconds { get; set; } = 120;

    /// <summary>工具输出截断阈值（字符），超出部分丢弃并附加说明。</summary>
    public int MaxToolOutputChars { get; set; } = 24_000;

    /// <summary>单轮注入记忆的总字符上限。</summary>
    public int MaxMemoryChars { get; set; } = 24_000;

    /// <summary>
    /// 记忆注入模式：full（全部记忆文件全文注入，默认）/ index（MEMORY.md 全文常驻，
    /// 其他文件只注入文件名+首行摘要，模型需要细节时用 memory_read 按需取回，显著降低每轮输入）。
    /// </summary>
    public string MemoryInjectMode { get; set; } = "full";

    /// <summary>
    /// 需要人工审批（HITL）才能执行的工具名列表，如 ["run_command"]。
    /// MCP 工具写带前缀的全名，如 "mcp_filesystem_write_file"。
    /// </summary>
    public List<string> RequireApprovalTools { get; set; } = [];

    /// <summary>
    /// 项目团队 worker 的能力天花板：none（仅文件工具）/ shell / mcp / all（默认）。
    /// spawn_worker 请求超出天花板的能力时直接拒绝。
    /// </summary>
    public string WorkerCapabilityCeiling { get; set; } = "all";

    /// <summary>worker 单任务超时（秒）：超时后当前任务以部分结果收尾，队列继续。</summary>
    public int WorkerTaskTimeoutSeconds { get; set; } = 600;

    /// <summary>worker 任务结果回传主 Agent 的字符截断上限。</summary>
    public int WorkerResultMaxChars { get; set; } = 6000;

    /// <summary>
    /// worker 升级审批模式：ask（逐次经用户批准，默认）/ deny（fail-closed 一律拒绝）。
    /// 会话级"完全访问"（宿主 FullAccess）语义自动生效于两种模式之上。
    /// </summary>
    public string WorkerApprovalMode { get; set; } = "ask";

    /// <summary>worker 单任务最大审批轮数（防审批死循环）。</summary>
    public int WorkerMaxRounds { get; set; } = 12;

    /// <summary>worker 会话压缩阈值（字符），超过后用轻量模型浓缩为摘要注入会话头。0 表示关闭。</summary>
    public long WorkerCompactChars { get; set; } = 60_000;

    /// <summary>技能市场索引 URL（JSON：{"skills":[{"name","description","url"}]}）。留空表示未启用。</summary>
    public string? SkillMarketUrl { get; set; }

    /// <summary>
    /// 子 Agent（delegate_task 委派）使用的模型名；留空取模型清单首个（约定为轻量模型）。
    /// </summary>
    public string? SubAgentModel { get; set; }

    /// <summary>
    /// 会话摘要压缩使用的模型名；留空取模型清单首个（约定为轻量模型）。
    /// </summary>
    public string? SummarizeModel { get; set; }

    /// <summary>
    /// 视觉验收（vision_check）使用的模型名，须在当前供应商的模型清单里；留空、或不在清单里时用当前对话模型
    /// （doc/Capability/01 §6.2 / §14 决策 3）。注意不回退到清单首个模型——那个位置约定是轻量文本模型。
    /// </summary>
    public string? VisionModel { get; set; }

    /// <summary>
    /// 滚动摘要（上下文压缩的产出）的字符上限，超出按行裁剪。
    /// 原为常量 1,600 且从尾部硬截，会把排在最后的【待办】切掉。
    /// </summary>
    public int SummaryMaxChars { get; set; } = 4_000;

    /// <summary>
    /// 收尾门卫的自动续跑模式（doc/Capability/01 §7.3）：
    /// smart（默认）= 正则初筛出"计划句"后先做一次语义复核，判定已完成则放行；
    /// on = 只用正则（复核关闭）；off = 关闭自动续跑。
    /// </summary>
    public string AutoContinueMode { get; set; } = "smart";

    /// <summary>
    /// 历史字符总量超过该预算时触发自动压缩（摘要+裁剪）。
    /// 12 万字符 ≈ 6 万 token：超过后推理模型的思考延迟会明显上升，
    /// 在延迟与记忆之间取平衡；需要更长记忆可在 appsettings 调大。
    /// </summary>
    public long ContextBudgetChars { get; set; } = 120_000;
    /// <summary>模型名 → 上下文窗口（token）。未配置时使用字符预算。</summary>
    public Dictionary<string, int> ModelContextTokens { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 工具结果老化折叠：超过该数量的用户回合之前的工具输出（FunctionResultContent），
    /// 全文转存到 ContextArchiveDir 下的文本文件，历史中原位替换为可恢复的占位符。
    /// 0 表示关闭。占位符中注明存档路径，模型需要时可用 read_file 取回原文。
    /// </summary>
    public int ToolResultAgeTurns { get; set; } = 2;

    /// <summary>折叠占位符中保留的结果摘要字符数；同时作为折叠阈值（结果 &gt; 2 倍该值才折叠）。</summary>
    public int ToolResultFoldKeepChars { get; set; } = 300;

    /// <summary>工具结果存档目录（相对工作区根目录），按会话 ID 分子目录存放。</summary>
    public string ContextArchiveDir { get; set; } = ".ctx-archive";

    /// <summary>
    /// 版本化会话每个会话保留的版本快照数（CURRENT 与它之前最近的 N 个；另加未被未完成提交引用的保护）。
    /// 更早的版本在启动后后台回收（doc/Capability/01 §8.1）。小于 1 按 1 处理：至少保留 CURRENT 与前一个。
    /// </summary>
    public int SessionVersionKeep { get; set; } = 10;

    /// <summary>
    /// 模型回复语言（zh/en）。由设置界面保存、ApplyAssistantSettingsAsync 写回，
    /// AgentFactory 会把它作为系统提示词的最后一条最高优先级指令块注入。
    /// </summary>
    public string ReplyLanguage { get; set; } = "zh";
}

/// <summary>MCP 服务器接入配置（stdio 传输）。</summary>
/// <summary>插件系统配置（doc/18）。</summary>
public sealed class PluginsOptions
{
    /// <summary>插件索引地址（index.json）；空 = 用代码内生产默认；本地测试指向 AgentBrook.Service /updated/plugin/。</summary>
    public string IndexUrl { get; set; } = "";
}

public sealed class McpOptions
{
    public List<McpServerConfig> Servers { get; set; } = [];
}

public sealed class McpServerConfig
{
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public string Command { get; set; } = "";
    public List<string> Args { get; set; } = [];

    /// <summary>追加到子进程的环境变量；值中的 {WORKSPACE} 会被替换为工作区绝对路径。</summary>
    public Dictionary<string, string> Env { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>工作目录；留空使用工作区根目录。支持 {WORKSPACE} 占位符。</summary>
    public string? WorkingDirectory { get; set; }

    /// <summary>
    /// 卸载墓碑（仅 mcp-user.json 有意义）：设置页"卸载"应用级（appsettings.json，只读不写）条目时，
    /// 在用户级写入同名 Removed=true 条目；启动合并时据此删除应用级条目，墓碑自身不入列表。
    /// 序列化定向省略 false（不能用全局 WhenWritingDefault——会把 Enabled=false 也省掉，
    /// 而 Enabled 默认 true，重载后停用状态会被静默翻转回启用）。
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Removed { get; set; }
}
