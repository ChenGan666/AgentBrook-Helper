using System.Collections.Concurrent;
using System.ComponentModel;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentBrook.Agent.Configuration;
using AgentBrook.Agent.Infrastructure;
using AgentBrook.Agent.Mcp;
using AgentBrook.Agent.Memory;
using AgentBrook.Agent.Skills;
using AgentBrook.Agent.Tools;
using AgentBrook.Agent.Plugins;
using AgentBrook.Plugin.Abstractions;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace AgentBrook.Agent;

/// <summary>
/// AgentBrook 通用智能体的可复用核心：组装 MAF ChatClientAgent（模型 + 工具 + 记忆 + 技能 + MCP），
/// 以事件流方式对外提供回合运行，HITL（工具审批 / ask_user 提问）通过 <see cref="IBrookInteraction"/> 回调宿主。
/// 控制台宿主与 Web 客户端（AgentBrook.Helper）共用本核心。
/// </summary>
public sealed class BrookAgent : IAsyncDisposable
{
    private readonly AppConfig _config;
    private readonly Workspace _workspace;
    private Microsoft.Extensions.AI.IChatClient _chatClient;
    private long _totalIn;
    private long _totalOut;
    private long _totalTotal;
    private readonly IBrookInteraction _interaction;
    private readonly List<McpConnection> _mcpConnections;
    private readonly MarkdownMemoryProvider _memory;
    private readonly IReadOnlyList<SkillInfo> _skills;
    private AIAgent _agent;
    private AgentSession _session;
    private CancellationTokenSource? _turnCts;
    private IReadOnlyList<Microsoft.Extensions.AI.AITool> _tools = [];
    private string _skillInstructions = "";
    private ProviderSettings _providers = new();
    private ProviderConfig _activeProvider = new();
    private Infrastructure.ModelRouter _router = null!;
    private string _historySummary = "";   // 滚动摘要：被压缩掉的早期对话的浓缩版，注入历史头部保证连续性
    private Infrastructure.SessionStore _sessions = null!;
    private Action? _refreshMasterIndex;   // 能力变化（如会话沉淀为技能）后重建主索引
    private Skills.SkillStore _skillStore = null!;
    private string _sessionId = "";
    private string _sessionFile = "";
    private string _sessionSummaryFile = "";
    private string _sessionIndexFile = "";   // 历史档案索引持久化文件（summaryFile + ".index"）
    private SessionStageStore? _stages;      // 会话阶段摘要（session-stages.json）：话题边界 → 分阶段注入
    private readonly System.Text.StringBuilder _stageAccum = new();   // 当前阶段的素材积累（关闭时浓缩成摘要）
    /// <summary>会话持久化分流钩子（S7）：null=legacy 直写（默认，行为不变）；versioned 工作区由宿主注入。</summary>
    private Infrastructure.ISessionCommitSink? _persistence;

    /// <summary>注入持久化分流钩子（versioned 工作区由 IM 宿主调用；null/不调用=legacy 直写）。</summary>
    public void AttachSessionPersistence(Infrastructure.ISessionCommitSink? persistence) => _persistence = persistence;
    private readonly List<string> _archiveIndex = [];   // 档案索引条目：折叠的工具结果 / 被裁对话原文 → 存档路径
    private bool _titleAutoSet;   // 本会话标题是否已从首条用户消息自动生成

    // ── 会话转写（显示用全量历史）：与 LLM 上下文解耦，压缩不裁剪、只增不删 ──
    private readonly List<TranscriptEntry> _transcript = new();
    private Infrastructure.ArtifactCollector _artifacts = null!;
    /// <summary>本回合采集到的任务产物（TurnCompleted 前定稿；无产物为 null）。</summary>
    public Infrastructure.TaskArtifacts? TurnArtifacts { get; private set; }

    /// <summary>回合异常终止（取消/出错）时由宿主调用：把已产出部分定稿并挂到待落盘产物，返回产物（可能为 null）。</summary>
    public Infrastructure.TaskArtifacts? FinalizeTurnArtifacts()
    {
        TurnArtifacts ??= _artifacts.Finalize($"{_sessionId}:{DateTime.Now:yyyyMMddHHmmss}");
        _pendingArtifacts = TurnArtifacts;
        return TurnArtifacts;
    }
    private readonly object _transcriptLock = new();
    private string? _transcriptLastSig;   // 已落盘最后一条记录的指纹；null = 尚无已落盘记录

    /// <summary>会话标题自动生成/切换后触发（UI 刷新顶栏标题）。</summary>
    public event Action<string>? SessionTitleChanged;

    private BrookAgent(
        AppConfig config,
        Workspace workspace,
        Microsoft.Extensions.AI.IChatClient chatClient,
        IBrookInteraction interaction,
        List<McpConnection> mcpConnections,
        MarkdownMemoryProvider memory,
        IReadOnlyList<SkillInfo> skills,
        IReadOnlyList<ToolInfo> toolCatalog,
        AIAgent agent,
        AgentSession session)
    {
        _config = config;
        _workspace = workspace;
        _chatClient = chatClient;
        _interaction = interaction;
        _mcpConnections = mcpConnections;
        _memory = memory;
        _skills = skills;
        _agent = agent;
        _session = session;
        ToolCatalog = toolCatalog;
        CurrentModel = config.LLM.DefaultModel;
        Infrastructure.WorkspaceTempCleaner.SweepAsync(_workspace.Root, force: true);   // 启动强扫：回收遗留的 .chrome-* 等临时 profile 目录
    }

    public string Name => _config.Agent.Name;
    public string CurrentModel { get; private set; } = "";
    public string CurrentProvider => _activeProvider.Name;
    public IReadOnlyList<ProviderConfig> Providers => _providers.Providers;

    /// <summary>已连接的 MCP 服务器。</summary>
    public IReadOnlyList<Mcp.McpConnection> McpConnections => _mcpConnections;

    /// <summary>MCP 服务器配置。</summary>
    public Configuration.McpOptions McpOptions => _config.MCP;

    /// <summary>插件管理器（设置页「插件」区块用：安装/启停/设置贡献）。</summary>
    public AgentBrook.Agent.Plugins.PluginManager? PluginManager { get; private set; }

    /// <summary>
    /// 回合前置校验：活跃供应商的 Key 是否可用于发请求。
    /// 占位符 Key（含中文的"请填写"类）会导致 HTTP 头非 ASCII 的隐晦错误，这里转成可操作的明确提示。
    /// 返回 null 表示可用，否则为错误说明。
    /// </summary>
    public string? ValidateActiveProvider()
    {
        var p = _providers.Active;
        if (p is null)
        {
            return "模型供应商配置为空：请在模型设置中添加供应商。";
        }
        var key = p.ApiKey ?? "";
        Console.Error.WriteLine($"[validate] provider「{p.Name}」BaseUrl={p.BaseUrl} key 长度={key.Length} 非ASCII={key.Any(c => c > 127)}");
        if (string.IsNullOrWhiteSpace(key))
        {
            return "尚未填写 API Key：请在模型设置中填入你的 Key。";
        }
        if (key.Any(c => c > 127))
        {
            return "API Key 含非 ASCII 字符（可能是占位符）：请在模型设置中填写你的真实 Key。";
        }
        if (ProviderConfig.IsPlaceholderApiKey(key))
        {
            return "尚未填写 API Key（当前为占位符）：请在模型设置中填入你的真实 Key。";
        }
        if (string.IsNullOrWhiteSpace(p.BaseUrl))
        {
            return "模型 BaseUrl 未配置：请在模型设置中填写。";
        }
        // 模型类型校验：多模态模型（type>=4）不支持对话接口，发送前拦截避免上游 404
        var activeModel = string.IsNullOrWhiteSpace(p.ActiveModel) ? CurrentModel : p.ActiveModel;
        if (!p.IsChatModel(activeModel))
        {
            return $"模型「{activeModel}」是多模态模型（图像/视频），不支持对话接口。" +
                   "请调用 /v1/tasks/submit（异步任务）或 /v1/images/generations（同步图片）端点，" +
                   "或在模型设置中改选文本模型。";
        }
        return null;
    }
    public IReadOnlyList<string> Models => _activeProvider.Models;
    public string WorkspaceRoot => _workspace.Root;

    /// <summary>为隔离执行上下文（子 Agent / A2A 远程消息处理）解析轻量模型客户端（分级用模）。</summary>
    public (string Model, Microsoft.Extensions.AI.IChatClient Client) ResolveSubAgentClient() =>
        _router.Resolve(ModelRouter.RoleSubAgent, _chatClient);

    /// <summary>解析当前激活模型客户端：A2A 远程消息处理"等同用户下发指令"时使用主模型。</summary>
    public (string Model, Microsoft.Extensions.AI.IChatClient Client) ResolveActiveClient() =>
        (CurrentModel, _chatClient);

    /// <summary>
    /// 主对话的完整工具面（文件/shell/记忆/技能/MCP 等，已含审批包装）：
    /// A2A 远程处理"等同用户下发指令"时复用，能力与主对话完全一致。
    /// </summary>
    public IReadOnlyList<Microsoft.Extensions.AI.AITool> ToolSet => _tools;

    /// <summary>主 Agent 当前生效的基础指令（含个性化提示和回复语言规则）。</summary>
    public string Instructions => _config.Agent.Instructions;

    /// <summary>主 Agent 当前生效的能力上下文（技能摘要、MCP 目录、委派/团队/A2A 指令）。</summary>
    public string CapabilityInstructions => _skillInstructions;

    public IReadOnlyList<ToolInfo> ToolCatalog { get; }
    public IReadOnlyList<SkillInfo> Skills => _skills;
    public SkillStore SkillStore => _skillStore;
    public IReadOnlyList<string> ApprovalTools => _config.Agent.RequireApprovalTools;

    /// <summary>删除已安装技能并重建主能力索引。</summary>
    public bool DeleteSkill(string name)
    {
        if (_skillStore.DeleteSkill(name))
        {
            _refreshMasterIndex?.Invoke();
            return true;
        }
        return false;
    }

    /// <summary>启用/停用技能并重建主能力索引（停用后不再预加载，文件保留可随时恢复）。</summary>
    public bool SetSkillEnabled(string name, bool enabled)
    {
        if (_skillStore.SetEnabled(name, enabled))
        {
            _refreshMasterIndex?.Invoke();
            return true;
        }
        return false;
    }

    /// <summary>创建并初始化智能体（模型客户端、MCP、记忆、技能、会话恢复）。</summary>
    public static async Task<BrookAgent> CreateAsync(
        AppConfig config,
        string? appRootOverride = null,
        IBrookInteraction? interaction = null,
        Action<string>? log = null,
        IEnumerable<Microsoft.Extensions.AI.AITool>? additionalTools = null,
        string? additionalInstructions = null,
        Infrastructure.ISessionCommitSink? persistence = null,
        Func<string, IChatClient>? chatClientFactory = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        interaction ??= new NullInteraction();
        log ??= (_ => { });

        var appRoot = appRootOverride ?? Workspace.LocateAppRoot();
        var workspace = new Workspace(Path.Combine(appRoot, config.Agent.WorkspaceRoot));

        // 模型供应商：优先用户配置（workspace/models.json），否则从 appsettings 派生默认供应商
        var providers = ProviderSettings.Load(workspace.ProvidersFile);
        if (providers.EnsureDefaultProvider(config.LLM))
        {
            providers.Save(workspace.ProvidersFile);
        }
        var activeProvider = providers.Active
            ?? throw new InvalidOperationException("模型供应商配置为空：请在模型设置中添加供应商。");
        _ = providers;   // 传递给构造

        // P2 插件系统（doc/18）：恢复已启用插件（隐私脱敏 = 首个插件），聚合装饰器挂到主链路。
        // 失败降级 = 无插件能力（不影响其他功能）。
        // 索引地址可配置（appsettings Plugins:IndexUrl；默认生产地址；本地测试指向 AgentBrook.Service /updated/plugin/）
        // 注意 IndexUrl 默认值是空串（非 null），必须用 IsNullOrEmpty 兜底
        var pluginIndexUrl = !string.IsNullOrEmpty(config.Plugins?.IndexUrl)
            ? config.Plugins.IndexUrl
            : "https://helper.agentbrook.com/updated/plugin/index.json";
        var pluginManager = new PluginManager(workspace.Root,
            indexUrl: pluginIndexUrl,
            language: CoreStrings.Lang, log: m => Console.Error.WriteLine(m));
        await pluginManager.RestoreAsync();
        // 热插拔管线宿主：每次构建客户端栈时插入此层，按注册表版本号缓存/换链——
        // 插件安装/启停/卸载/总开关切换即时生效，无需重启（装饰链不再一次性烘焙）
        Func<IChatClient, IChatClient> pluginDecorate = inner => new PluginPipelineChatClient(inner, pluginManager.Registry);

        // chatClientFactory：仅供测试注入脚本化客户端（生产为 null → 走真实供应商客户端）。
        // 注入时仍套插件装饰链，保证测试跑的链路与生产一致。
        var activeModel = string.IsNullOrEmpty(activeProvider.ActiveModel)
            ? activeProvider.Models.FirstOrDefault() ?? ""
            : activeProvider.ActiveModel;
        IChatClient chatClient = chatClientFactory is null
            ? AgentFactory.CreateChatClient(activeProvider.BaseUrl, activeProvider.ApiKey, activeModel,
                decorate: pluginDecorate)
            : pluginDecorate(new LeakedToolCallMarkupChatClient(chatClientFactory(activeModel)));

        // 合并用户级 MCP 配置（workspace/mcp-user.json）：mcp_add_server 工具写入新条目，
        // 设置页「MCP 管理」写入同名覆盖（启停）与 Removed=true 墓碑（卸载应用级条目）
        var userServers = UserMcpConfigStore.Load(workspace.Root);
        UserMcpConfigStore.MergeInto(config.MCP.Servers, userServers);

        Console.Error.WriteLine($"[init] {DateTime.Now:HH:mm:ss.fff} mcp connecting...");
        var mcpConnections = await McpToolSource.ConnectAllAsync(config.MCP, workspace, log);
        Console.Error.WriteLine($"[init] {DateTime.Now:HH:mm:ss.fff} mcp done ({mcpConnections.Count})");

        var memory = new MarkdownMemoryProvider(workspace.MemoryDir, config.Agent.MaxMemoryChars, config.Agent.MemoryInjectMode);
        {
            // 启动即报告注入规模：记忆只注入了一部分时，从这里能看出全文与仅标题各多少
            var stats = memory.Build();
            Console.Error.WriteLine(
                $"[init] 记忆注入：全文 {stats.Full} 条 / 仅索引 {stats.TitleOnly} 条（注入块 {stats.Text.Length:N0} 字符）");
        }

        // 模型路由：子Agent/摘要等辅助角色用清单中的轻量模型（分级用模，降本提速）
        var router = new ModelRouter(config, () => providers.Active ?? activeProvider, pluginDecorate);

        var skills = SkillRegistry.Load(workspace.SkillsDir, workspace.Root);

        // 子Agent 委派（客户端延迟解析：经由 brook 实例，供应商切换后自动跟随新路由）
        BrookAgent? brookRef = null;
        Action? brookRef2SetMasterIndex = null;
        // 多模态生成：media_generate 默认用已选 ActiveMediaModel；显式 model 参数按名跨供应商解析
        // （选择切换无需重建 Agent；须先创建：子 Agent 也要挂此工具）
        var artifactCollector = new Infrastructure.ArtifactCollector(workspace);
        var mediaTools = new Tools.MediaGenerateTools(
            () => brookRef!._providers.Providers.FirstOrDefault(p => !string.IsNullOrEmpty(p.ActiveMediaModel))
                  ?? brookRef!._activeProvider,
            log,
            () => brookRef!._providers.Providers,
            onMediaUrl: url => artifactCollector.OnMediaUrl(url));

        var subAgentTools = new SubAgentTools(
            workspace.Root,
            () => brookRef!._router.Resolve(ModelRouter.RoleSubAgent, brookRef!._chatClient),
            mediaTools,
            restore: t => brookRef!.PluginManager?.RestoreDisplayText(t) ?? t,   // 子 Agent 结论文本回主回合前还原
            onEvent: e => brookRef?.RaiseWorkerActivity(e),   // 子 Agent 过程事件进执行面板（署名 delegate）
            config, interaction, mcpConnections);   // 能力申请（shell / MCP）走与 spawn_worker 相同的天花板与审批

        var fileTools = new FileTools(workspace, config.Agent.MaxToolOutputChars,
            onWrite: path => artifactCollector.OnFileWritten(path),
            // 交付目录的判定留在这里，FileTools 本身不认识 deliverables（doc/Capability/01 §6.3）
            writtenNote: path => IsDeliverablePath(workspace.Root, path)
                ? "交付文件请调用 register_artifact 登记并写明用途（description 写这个文件具体是什么）。"
                : null,
            imageHint: FileTools.VisionImageHint);
        var visionTools = new Tools.VisionTools(
            workspace,
            // 模型解析：Agent:VisionModel → 不在清单或未配置则用当前对话模型（不回退到清单首个）
            resolveVision: () => brookRef!._router.ResolveVision(brookRef!._chatClient, log),
            restoreText: t => brookRef!.PluginManager?.RestoreDisplayText(t) ?? t,
            inputTypesOf: model => (brookRef!._providers.Active ?? brookRef!._activeProvider).ModelInputTypes.GetValueOrDefault(model),
            log: log);
        var shellTools = new ShellTools(workspace, config.Agent.ShellTimeoutSeconds, config.Agent.MaxToolOutputChars);
        var memoryTools = new MemoryTools(workspace, memory);
        var skillStore = new SkillStore(workspace.SkillsDir, workspace.Root);

        // 能力变化（创建/安装技能）后重建主索引（mcpGate 稍后赋值，闭包晚绑定）
        Mcp.McpGateTools? mcpGateRef = null;
        void RefreshMasterIndex()
        {
            var fresh = SkillRegistry.Load(workspace.SkillsDir, workspace.Root);
            MasterIndex.Rebuild(workspace.SkillsDir, fresh, mcpGateRef, BuiltinToolOverview);
        }
        var skillTools = new SkillTools(skillStore, config.Agent.SkillMarketUrl ?? "",
            onCapabilitiesChanged: reason => RefreshMasterIndex(),
            sessionInfoProvider: () => (brookRef!._historySummary, brookRef!.TurnAnswer));
        brookRef2SetMasterIndex = () => RefreshMasterIndex();   // 供会话沉淀等非工具路径复用
        var mcpTools = new McpTools(workspace.Root,
            config.MCP.Servers.Select(s => s.Name).ToList());
        var userTools = new UserInteractionTools(interaction);
        var todoTools = new TodoTools(_ =>
        {
            // 清单被模型改写 → 本回合的收尾门卫才可用它判断"计划是否做完"
            if (brookRef is not null) brookRef._todoTouchedThisTurn = true;
        });   // 模型可见的任务清单（长任务计划/进度自查）

        // 项目团队：主 Agent 具备派生/指挥工作 Agent 的能力（后台并行执行 + 绝对控制，doc/Team/01）
        var teamTools = new Team.TeamTools(
            workspace.Root,
            config,
            interaction,
            (projectRoot, workerName, role, workerInstructions, caps) =>
            {
                // worker 客户端按 RoleSubAgent 轻量模型路由（与 delegate 同款接线，降本提速）
                var (_, workerClient) = brookRef!._router.Resolve(ModelRouter.RoleSubAgent, brookRef!._chatClient);
                return AgentFactory.CreateWorkerAgent(
                    config, workerClient, projectRoot, workerName, role, workerInstructions,
                    interaction, mcpConnections, mediaTools, caps);
            },
            notify: msg => log($"🧵 {msg}"),
            steering: msg => brookRef!.EnqueueSteering(new ChatMessage(ChatRole.User, [new TextContent(msg)])),
            hasPendingSteering: () => brookRef is not null && !brookRef._steeringQueue.IsEmpty,
            workerEvent: e => brookRef?.RaiseWorkerActivity(e),
            restore: t => brookRef!.PluginManager?.RestoreDisplayText(t) ?? t,
            summarize: (text, ct) => brookRef!.SummarizeWorkerTextAsync(text, ct),
            imageHint: FileTools.VisionImageHint);

        var teamInstructions = """

            # 项目团队协作（自我派生 + 后台并行）
            接到复杂目标时：先分解为若干角色化子任务 → 用 ask_user 向用户展示派生方案并征得同意 → start_project 开启项目 → spawn_worker 逐个派生（授予 shell/MCP 会向用户弹审批）→ assign_task 逐个分派（立即返回任务号、后台并行执行，可连续派发）→ wait_workers 等待完成 → list_tasks / project_report / read_shared 收集成果 → 必要时 pause_worker / resume_worker / stop_worker 控制子代理 → 全部完成后 close_project 收尾并向用户交付。
            子代理拥有与你相同的工具能力（文件/记忆/清单/技能/ask_user/多媒体），其敏感操作与提问会自动升级给你（经用户批准/回答）；子代理执行过程会显示在执行面板中（以子代理名区分）。
            工作产出统一放项目目录：workers/<名字>/（各自独立）与 shared/（共享）。
            """;

        var delegateInstructions = """

            # 子Agent 委派（上下文隔离）
            复杂子任务（文献调研、多文件梳理、长报告、批量整理）用 delegate_task 委派子Agent独立完成：中间工具输出隔离在子Agent上下文，只有最终结论回到本对话。委派的任务描述必须自包含。简单任务（一两次工具调用）直接自己做，不要委派。子任务需要执行命令时可以申请 capabilities（如 ["shell"]），会先请用户批准。
            """;

        var toolCatalog = new List<ToolInfo>();
        var tools = new List<AITool>
        {
            AIFunctionFactory.Create(fileTools.list_dir),
            AIFunctionFactory.Create(fileTools.read_file),
            AIFunctionFactory.Create(fileTools.write_file),
            AIFunctionFactory.Create(fileTools.append_file),
            AIFunctionFactory.Create(shellTools.run_command),
            AIFunctionFactory.Create(memoryTools.memory_read),
            AIFunctionFactory.Create(memoryTools.memory_write),
            AIFunctionFactory.Create(memoryTools.memory_append),
            // 记忆检索与置顶（doc/Capability/01 §4.5）：注入块里只有标题的条目用 memory_search 取全文
            AIFunctionFactory.Create(memoryTools.memory_search),
            AIFunctionFactory.Create(memoryTools.memory_pin),
            AIFunctionFactory.Create(skillTools.list_skills),
            AIFunctionFactory.Create(skillTools.load_skill),
            AIFunctionFactory.Create(skillTools.create_skill),
            AIFunctionFactory.Create(skillTools.install_skill),
            AIFunctionFactory.Create(skillTools.skill_market),
            AIFunctionFactory.Create(userTools.ask_user),
            // 任务清单（模型自管理，无需审批）
            AIFunctionFactory.Create(todoTools.todo_write),
            AIFunctionFactory.Create(todoTools.todo_list),
            // 子Agent 委派（默认只有工作区文件工具与清单，无需审批；申请 shell / MCP 能力时先请用户批准）
            AIFunctionFactory.Create(subAgentTools.delegate_task),
            // 项目团队（派生与协作）
            AIFunctionFactory.Create(teamTools.start_project),
            AIFunctionFactory.Create(teamTools.spawn_worker),
            AIFunctionFactory.Create(teamTools.assign_task),
            AIFunctionFactory.Create(teamTools.send_to_worker),
            AIFunctionFactory.Create(teamTools.broadcast_to_workers),
            AIFunctionFactory.Create(teamTools.list_workers),
            AIFunctionFactory.Create(teamTools.read_shared),
            // 团队控制与聚合（后台执行模型：等待/进度/暂停/恢复/停止/收尾/汇总，doc/Team/01）
            AIFunctionFactory.Create(teamTools.wait_workers),
            AIFunctionFactory.Create(teamTools.list_tasks),
            AIFunctionFactory.Create(teamTools.pause_worker),
            AIFunctionFactory.Create(teamTools.resume_worker),
            AIFunctionFactory.Create(teamTools.stop_worker),
            AIFunctionFactory.Create(teamTools.close_project),
            AIFunctionFactory.Create(teamTools.project_report),
            // MCP 配置管理
            AIFunctionFactory.Create(mcpTools.mcp_add_server),
            AIFunctionFactory.Create(mcpTools.mcp_list_servers),
            // 多模态生成（子Agent能力：所选多模态模型，异步任务轮询）
            AIFunctionFactory.Create(mediaTools.media_generate),
            // 任务产物登记（最终交付文件入 deliverables/ 后调用，生成产物展示区数据）
            AIFunctionFactory.Create(new Tools.ArtifactTools(workspace, artifactCollector).register_artifact),
            // 视觉验收（doc/Capability/01 §6.2）：只挂主 Agent——图片走旁路调用，不进对话上下文
            AIFunctionFactory.Create(visionTools.vision_check),
        };
        toolCatalog.AddRange(tools.Select(t => new ToolInfo(t.Name, "内置")));

        // 宿主注入的扩展工具（如 Helper 的 A2A 协作工具）：Agent.Core 不依赖扩展实现，
        // 由宿主（引用双方）在创建时传入，依赖方向保持 Helper → Agent.Core + 扩展项目。
        if (additionalTools is not null)
        {
            var extra = additionalTools.ToList();
            tools.AddRange(extra);
            toolCatalog.AddRange(extra.Select(t => new ToolInfo(t.Name, "宿主扩展")));
        }

        // MCP 按需调度（渐进披露）：schema 不进系统提示词，主索引只列工具名+一句话用途，
        // 模型按需 mcp_tool_help 查参数、mcp_call 调用——固定 token 成本大幅下降
        var mcpGate = new Mcp.McpGateTools(mcpConnections, config.Agent.MaxToolOutputChars);
        mcpGateRef = mcpGate;
        var mcpCount = mcpGate.ToolCount;
        foreach (var connection in mcpConnections)
        {
            toolCatalog.AddRange(connection.Tools.Select(t => new ToolInfo(t.Name, $"MCP:{connection.ServerName}")));
        }
        tools.Add(AIFunctionFactory.Create(mcpGate.mcp_call));
        tools.Add(AIFunctionFactory.Create(mcpGate.mcp_tool_help));
        toolCatalog.Add(new ToolInfo("mcp_call", "内置"));
        toolCatalog.Add(new ToolInfo("mcp_tool_help", "内置"));

        // 主能力索引：整合技能+MCP+内置工具为自动更新的主技能（能力变化后由对应工具触发重建）
        MasterIndex.Rebuild(workspace.SkillsDir, skills, mcpGate, BuiltinToolOverview);
        skills = SkillRegistry.Load(workspace.SkillsDir, workspace.Root);   // 重载以纳入 _master

        // HITL：对配置指定的工具包裹审批
        var approvalSet = config.Agent.RequireApprovalTools.ToHashSet(StringComparer.OrdinalIgnoreCase);
        tools = [.. tools.Select(t =>
            t is AIFunction f && approvalSet.Contains(t.Name)
                ? new ApprovalRequiredAIFunction(f)
                : t)];;
        var mediaInstructions = """

            # 多模态生成（media_generate）
            用户要求生成图片/视频/音频等媒体内容时调用 media_generate：自行组装详细的 prompt（风格/画质/镜头/时长等），并按当前已选目标模型的接口要求把必要参数写进 parameters_json（如 size/ratio/duration；参数需求以回合上下文注入的模型信息为准，不确定参数名则只传 prompt）。参数取值不确定（时长/比例/分辨率等）先用 ask_user 与用户确认再提交，一次问清，不要反复追问。未选模型时工具会返回引导错误，此时告知用户在"多媒体"下拉选择。成功后用 markdown 媒体链接呈现返回的 url（图片 ![..](url)，视频/音频 [..](url)）。
            """;

        var capabilityBlock = SkillRegistry.BuildSummary(skills) + "\n\n" + mcpGate.BuildCatalogBlock() + delegateInstructions + teamInstructions + mediaInstructions
            + (additionalInstructions is { Length: > 0 } ? "\n\n" + additionalInstructions : "");
        var agent = AgentFactory.CreateAgent(config, chatClient, tools, capabilityBlock, memory);

        // 启动即报告提示词规模（上下文效率度量：系统指令 + 工具 schema 字符数）
        var instrChars = (config.Agent.Instructions.Length + capabilityBlock.Length);
        var schemaChars = tools.OfType<AIFunction>().Sum(t => SafeSchemaLength(t));
        Console.Error.WriteLine(
            $"[init] 提示词规模：指令 {instrChars:N0} 字符（含索引/团队/委派）｜工具 schema {schemaChars:N0} 字符 × {tools.Count(t => t is AIFunction)} 个工具");

        // 多会话存储：自动迁移旧版单会话文件；以最近使用的会话为当前
        var sessions = new Infrastructure.SessionStore(
            workspace.SessionsDir, workspace.SessionFile, workspace.SessionSummaryFile);
        var current = sessions.Listed.FirstOrDefault() ?? sessions.Create("新对话");

        Console.Error.WriteLine($"[init] {DateTime.Now:HH:mm:ss.fff} session loading...");
        AgentSession session;
        if (persistence is { IsVersioned: true })
        {
            var currentSnapshot = await persistence.LoadCurrentSnapshotAsync(current.Id);
            session = currentSnapshot is null
                ? await agent.CreateSessionAsync()
                : await agent.DeserializeSessionAsync(JsonDocument.Parse(currentSnapshot).RootElement);
            SanitizeOrphanApprovals(session);
            Infrastructure.ToolCallHistoryRepair.Repair(session);
        }
        else
        {
            session = await LoadOrCreateSessionAsync(agent, sessions.SessionFile(current.Id), log);
        }
        Console.Error.WriteLine($"[init] {DateTime.Now:HH:mm:ss.fff} session ok");

        log(CoreStrings.L(
            $"就绪。直接可用工具 {tools.Count} 个，MCP {mcpCount} 个已按需调度（mcp_call 调用）｜技能 {skills.Count} 个",
            $"Ready. {tools.Count} direct tools, {mcpCount} MCP tools gated on demand (mcp_call) | skills {skills.Count}",
            $"Siap. {tools.Count} alat langsung, {mcpCount} alat MCP sesuai permintaan (mcp_call) | {skills.Count} skill"));
        var brook = new BrookAgent(config, workspace, chatClient, interaction, mcpConnections, memory, skills, toolCatalog, agent, session);
        brookRef = brook;
        brook._tools = tools;
        brook._skillInstructions = capabilityBlock;
        brook._providers = providers;
        brook._activeProvider = activeProvider;
        brook._router = router!;
        brook.PluginManager = pluginManager;
        brook._refreshMasterIndex = brookRef2SetMasterIndex;
        brook._artifacts = artifactCollector;
        brook._sessions = sessions;
        brook._skillStore = skillStore;
        brook._todoTools = todoTools;   // 回合收尾门卫：检查未完成项
        brook._teamTools = teamTools;   // 后台子代理忙闲查询/退出停worker
        brook._sessionId = current.Id;
        brook._persistence = persistence;   // S7：versioned 工作区分流钩子（null=legacy）
        brook._sessionFile = sessions.SessionFile(current.Id);
        brook._sessionSummaryFile = sessions.SummaryFile(current.Id);
        brook._sessionIndexFile = brook._sessionSummaryFile + ".index";
        brook._stages = new SessionStageStore(Path.GetDirectoryName(brook._sessionFile)!);
        brook._titleAutoSet = current.Title != "新对话" && current.Title != "上次会话";
        brook._historySummary = File.Exists(brook._sessionSummaryFile)
            ? File.ReadAllText(brook._sessionSummaryFile) : "";
        brook.LoadArchiveIndex();
        brook.ResetTranscriptForCurrentSession();   // 启动即挂载当前会话的转写（存量会话首次运行回填落盘）
        brook.CurrentModel = string.IsNullOrEmpty(activeProvider.ActiveModel)
            ? activeProvider.Models.FirstOrDefault() ?? ""
            : activeProvider.ActiveModel;
        return brook;
    }

    /// <summary>内置工具分组概览（主索引用）。</summary>
    private static string BuiltinToolOverview =>
        "- 文件：list_dir / read_file（分段 offset）/ write_file / append_file（工作区沙箱）\n" +
        "- 命令：run_command（shell，需审批；大输出用 tail_lines / grep）\n" +
        "- 记忆：memory_read / memory_search / memory_pin / memory_write / memory_append\n" +
        "- 视觉：vision_check（把图片交给视觉模型提问，交付前核对截图与渲染图）；产物：register_artifact / todo_write\n" +
        "- 技能：list_skills / load_skill / create_skill / install_skill / skill_market\n" +
        "- 交互：ask_user；委派：delegate_task；团队：start_project / spawn_worker / assign_task 等；MCP 管理：mcp_add_server / mcp_list_servers；MCP 调度：mcp_call / mcp_tool_help";

    /// <summary>路径是否落在某个 deliverables/ 目录下（任务目录的交付区，大小写不敏感）。</summary>
    internal static bool IsDeliverablePath(string workspaceRoot, string absolutePath)
    {
        string rel;
        try
        {
            rel = Path.GetRelativePath(workspaceRoot, absolutePath);
        }
        catch (Exception)
        {
            return false;
        }
        if (rel == ".." || rel.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(rel))
        {
            return false;
        }
        return rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(seg => string.Equals(seg, "deliverables", StringComparison.OrdinalIgnoreCase));
    }

    private static long SafeSchemaLength(AIFunction f)
    {
        try { return f.JsonSchema.ValueKind is System.Text.Json.JsonValueKind.Object ? f.JsonSchema.GetRawText().Length : 0; }
        catch { return 0; }
    }


    /// <summary>应用累计 Token 消耗。</summary>
    public long TotalInputTokens => _totalIn;
    public long TotalOutputTokens => _totalOut;
    public long TotalTokens => _totalTotal;

    /// <summary>最近一个回合的用量（输入, 输出, 合计）；null 表示该回合未获取到用量。</summary>
    public (long Input, long Output, long Total)? LastTurnUsage { get; private set; }

    /// <summary>最近一个回合的完整回答文本。</summary>
    public string TurnAnswer { get; private set; } = "";

    /// <summary>切换模型（校验配置清单，会话上下文保留）。</summary>
    public void SetModel(string model)
    {
        if (!_activeProvider.Models.Contains(model))
        {
            throw new InvalidOperationException($"未知模型 {model}。可用：{string.Join("、", _activeProvider.Models)}");
        }
        CurrentModel = model;
        _activeProvider.ActiveModel = model;
        _providers.Save(_workspace.ProvidersFile);
    }

    private string _identityName = "";
    private string _language = "zh";
    private string _customPrompt = "";

    /// <summary>
    /// 应用助手个性化设置（名字 / 交流语言 / 默认提示词）：改写系统指令后热重建智能体，会话上下文保留。
    /// </summary>
    public async Task ApplyAssistantSettingsAsync(string name, string language, string customPrompt)
    {
        var newName = (name ?? "").Trim();
        var newLang = language == "en" ? "en" : "zh";
        var newPrompt = (customPrompt ?? "").Trim();
        if (newName == _identityName && newLang == _language && newPrompt == _customPrompt)
        {
            return;
        }

        var instructions = _config.Agent.Instructions;

        // 1) 名字：身份句先规范化（无论之前是什么名字/变形，归一为「你是 X，」）再放入新名，
        //    避免状态残留导致的双重替换（如 HiHiBrook）
        if (newName.Length > 0)
        {
            instructions = System.Text.RegularExpressions.Regex.Replace(
                instructions, @"你是\s*\S{1,40}，", "你是 ‹NAME›，");
            instructions = instructions.Replace("你是 ‹NAME›，", $"你是 {newName}，");
            _config.Agent.Name = newName.ToLowerInvariant();
            _identityName = newName;
        }

        // 2) 交流语言：整句强制替换（清除任何历史变形，且不留"除非用户…"的跟随漏洞）
        var langRule = newLang switch
        {
            "en" => "5. Always reply in English, regardless of the language the user writes in. Do not mirror the user's language.",
            "id" => "5. Always reply in Bahasa Indonesia, regardless of the language the user writes in. Do not mirror the user's language.",
            _ => "5. 始终用中文回复，无论用户使用什么语言书写，都不要跟随用户的语言。",
        };
        instructions = System.Text.RegularExpressions.Regex.Replace(
            instructions,
            @"5\.\s*用(中文|英文)与用户交流（除非用户使用其他语言）。|5\.\s*Always reply in (English|Bahasa Indonesia)[^\n]*。",
            langRule);
        _language = newLang;
        _config.Agent.ReplyLanguage = newLang;   // 供 AgentFactory 在重建时注入末尾语言强指令

        // 3) 默认提示词：移除旧段、追加新段
        if (_customPrompt.Length > 0)
        {
            instructions = instructions.Replace("\n\n# 用户自定义指令\n" + _customPrompt, "");
        }
        if (newPrompt.Length > 0)
        {
            instructions += "\n\n# 用户自定义指令\n" + newPrompt;
        }
        _customPrompt = newPrompt;
        _config.Agent.Instructions = instructions;
        var head = instructions[..Math.Min(80, instructions.Length)].Replace("\n", " ");
        System.Console.Error.WriteLine(
            $"[apply-core] name={_identityName} lang={_language} prompt={_customPrompt} " +
            $"instrEn={instructions.Contains("Always reply in English")} instrZh={instructions.Contains("始终用中文回复")} " +
            $"instrName={instructions.Contains($"你是 {newName}，")} customSeg={instructions.Contains("# 用户自定义指令")} " +
            $"head=[{head}]");

        // 4) 重建智能体（instructions 变化），会话上下文保留
        System.Text.Json.JsonElement? carried = null;
        try
        {
            carried = await _agent.SerializeSessionAsync(_session);
        }
        catch { }
        _agent = AgentFactory.CreateAgent(_config, _chatClient, _tools, _skillInstructions, _memory);
        if (carried is not null)
        {
            try
            {
                _session = await _agent.DeserializeSessionAsync(carried.Value);
            }
            catch
            {
                _session = await _agent.CreateSessionAsync();
            }
        }
        else
        {
            _session = await _agent.CreateSessionAsync();
        }
    }

    /// <summary>
    /// 子代理活动事件（WorkerToolStarted/WorkerToolCompleted/WorkerStateChanged，doc/Team/01 §8）：
    /// worker 在后台线程执行，事件可能发生在回合进行中或回合之间；
    /// 宿主订阅后自行 marshal 到 UI 线程渲染（执行面板按子代理署名区分展示）。
    /// </summary>
    public event Action<BrookEvent>? WorkerActivity;

    /// <summary>子代理活动事件入口（TeamTools / delegate 过程事件回调接线）。</summary>
    public void RaiseWorkerActivity(BrookEvent e) => WorkerActivity?.Invoke(e);

    /// <summary>项目团队工具（CreateAsync 回填；宿主经此查询后台子代理忙闲）。</summary>
    private Team.TeamTools? _teamTools;

    /// <summary>后台子代理是否有在途/排队任务（宿主退出忙判定，doc/Team/01 §9）。</summary>
    public bool HasActiveWorkers => _teamTools?.HasActiveTasks ?? false;

    /// <summary>进程退出：停止全部后台 worker 并落盘会话。</summary>
    public Task StopAllWorkersAsync() => _teamTools?.StopAllWorkersAsync() ?? Task.CompletedTask;

    /// <summary>回合内插队消息队列：下一轮模型调用时并入会话，Agent 自行判断与当前任务的关联。</summary>
    private readonly ConcurrentQueue<ChatMessage> _steeringQueue = new();

    // ───────── 回合收尾门卫：模型"只说要做什么"就停下的自动续跑（用户不必手动发"继续"）─────────
    // 单个回合最多自动续跑次数：防止模型反复只输出计划造成死循环
    private const int MaxAutoContinues = 3;

    /// <summary>自动续跑注记前缀：只给模型看，转写/回放整条丢弃（否则 UI 会冒出假用户气泡）。</summary>
    private const string AutoContinueNotePrefix = "[系统自动续跑：上一轮你只输出了文字、没有继续执行任务，以下是系统代发的续跑指令]";

    /// <summary>
    /// 收尾复核（旁路调用）的独立超时：到期按"无法判定"处理，沿用正则结论。
    /// 与回合的取消令牌联动——用户取消时立即返回，不被这次复核拖住。
    /// </summary>
    internal TimeSpan CompletionJudgeTimeout { get; set; } = TimeSpan.FromSeconds(5);

    private bool AutoContinueEnabled =>
        !string.Equals(_config.Agent.AutoContinueMode, "off", StringComparison.OrdinalIgnoreCase);

    private bool SemanticRecheckEnabled =>
        string.Equals(_config.Agent.AutoContinueMode, "smart", StringComparison.OrdinalIgnoreCase);

    private int _autoContinues;          // 本回合已自动续跑次数（回合开始归零）
    private int _toolLimitContinues;     // 本回合因单次请求工具调用轮次达到上限而续跑的次数（回合开始归零）
    private const int MaxToolLimitContinues = 10;   // 每次续跑重置 MAF 的 40 轮上限（约 400 次工具调用/回合）
    private string _autoContinueFrom = "";   // 上一次触发续跑的收尾文字（原地重复=无进展，不再续跑）
    private bool _todoTouchedThisTurn;   // 本回合是否动过任务清单（清单跨会话常驻，只有本回合自建的计划才可作收尾依据）
    private TodoTools? _todoTools;       // 模型的任务清单（收尾时查未完成项，CreateAsync 回填）

    /// <summary>
    /// 用户在执行中插队发送消息（队列"立即执行"）：不打断当前流，下一轮模型调用时作为用户消息注入，
    /// Agent 结合上下文自行判断是补充当前任务还是独立新任务。
    /// </summary>
    public void EnqueueSteering(ChatMessage message) => _steeringQueue.Enqueue(message);

    /// <summary>取走全部插队消息：每条前置注记（让模型知道它来自执行中插队）。</summary>
    private List<ChatMessage>? DrainSteering()
    {
        if (_steeringQueue.IsEmpty) return null;
        var list = new List<ChatMessage>();
        while (_steeringQueue.TryDequeue(out var m))
        {
            var contents = m.Contents.Count > 0
                ? new List<AIContent>(m.Contents)
                : [new TextContent("")];
            contents.Insert(0, new TextContent(SteeringNotePrefix));
            list.Add(new ChatMessage(ChatRole.User, contents));
        }
        return list;
    }

    /// <summary>打断当前回合：取消模型流与审批等待，已完成部分保留在会话中。</summary>
    public void CancelTurn()
    {
        _turnCts?.Cancel();
    }

    /// <summary>本回合是否已被用户请求打断（区分用户停止与外部取消）。</summary>
    public bool TurnCancelRequested => _turnCts is { IsCancellationRequested: true };

    /// <summary>切换供应商：重建模型客户端与智能体，会话上下文迁移。</summary>
    public async Task SwitchProviderAsync(string providerName)
    {
        var target = _providers.Providers.FirstOrDefault(p => p.Name == providerName)
            ?? throw new InvalidOperationException($"未知供应商 {providerName}");
        if (!target.IsConfigured)
        {
            throw new InvalidOperationException($"供应商 {providerName} 尚未配置完整（需要 BaseUrl、ApiKey 和至少一个模型）。");
        }
        if (target.Name == _activeProvider.Name)
        {
            return;
        }
        System.Text.Json.JsonElement? carried = null;
        try
        {
            carried = await _agent.SerializeSessionAsync(_session);
        }
        catch { }
        ApplyProvider(target);
        if (carried is not null)
        {
            try
            {
                _session = await _agent.DeserializeSessionAsync(carried.Value);
                return;
            }
            catch
            {
                // 跨供应商会话迁移失败时退回新会话（历史仍保留在原供应商存档中）
            }
        }
        _session = await _agent.CreateSessionAsync();
    }

    /// <summary>保存供应商配置并热应用；激活供应商变化时重建客户端并迁移会话。</summary>
    public async Task SaveProvidersAsync(List<ProviderConfig> providers, string activeProvider)
    {
        _providers.Providers = providers;
        _providers.ActiveProvider = activeProvider;
        _providers.Save(_workspace.ProvidersFile);
        var target = _providers.Active
            ?? throw new InvalidOperationException("至少需要保留一个供应商。");
        if (!target.IsConfigured)
        {
            throw new InvalidOperationException($"供应商 {target.Name} 配置不完整（BaseUrl / ApiKey / 模型清单）。");
        }

        var switched = target.Name != _activeProvider.Name
            || target.BaseUrl != _activeProvider.BaseUrl
            || target.ApiKey != _activeProvider.ApiKey
            || target.ActiveModel != CurrentModel;
        if (switched)
        {
            System.Text.Json.JsonElement? carried = null;
            try
            {
                carried = await _agent.SerializeSessionAsync(_session);
            }
            catch { }
            ApplyProvider(target);
            if (carried is not null)
            {
                try
                {
                    _session = await _agent.DeserializeSessionAsync(carried.Value);
                }
                catch
                {
                    _session = await _agent.CreateSessionAsync();
                }
            }
            else
            {
                _session = await _agent.CreateSessionAsync();
            }
        }
        else
        {
            _activeProvider = target;
            if (!target.Models.Contains(CurrentModel, StringComparer.Ordinal))
            {
                CurrentModel = target.ActiveModel is { Length: > 0 } ? target.ActiveModel : target.Models.FirstOrDefault() ?? "";
            }
            // 同供应商细节变化（key 轮换/模型清单调整）也需要重建客户端
            if (target.BaseUrl != _activeProvider.BaseUrl || target.ApiKey != _activeProvider.ApiKey)
            {
                ApplyProvider(target);
            }
        }
    }

    private void ApplyProvider(ProviderConfig target)
    {
        _activeProvider = target;
        _chatClient = AgentFactory.CreateChatClient(
            target.BaseUrl, target.ApiKey,
            string.IsNullOrEmpty(target.ActiveModel) ? target.Models.FirstOrDefault(target.IsChatModel) ?? "" : target.ActiveModel);
        _router.Reset();   // 辅助客户端按旧供应商缓存，全部失效重建
        _agent = AgentFactory.CreateAgent(_config, _chatClient, _tools, _skillInstructions, _memory);
        CurrentModel = string.IsNullOrEmpty(target.ActiveModel)
            ? target.Models.FirstOrDefault(target.IsChatModel) ?? ""
            : target.ActiveModel;
        _providers.ActiveProvider = target.Name;
        _providers.Save(_workspace.ProvidersFile);
    }

    /// <summary>当前长期记忆内容（调试/展示用）。</summary>
    public string LoadMemory() => _memory.LoadAllMemory();

    public IReadOnlyList<string> MemoryFiles => _memory.ListFiles();

    /// <summary>开启新会话：当前会话归档进会话列表（不丢历史），切换到全新会话。</summary>
    public async Task NewSessionAsync()
    {
        try
        {
            await SaveSessionCoreAsync();      // 旧会话落盘归档；失败不阻断新建
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[session] 新建前保存当前会话失败（忽略继续）：{ex.Message}");
        }
        var meta = _sessions.Create("新对话");
        _sessionId = meta.Id;
        _sessionFile = _sessions.SessionFile(_sessionId);
        _sessionSummaryFile = _sessions.SummaryFile(_sessionId);
        _sessionIndexFile = _sessionSummaryFile + ".index";
        _stages = new SessionStageStore(Path.GetDirectoryName(_sessionFile)!);
        _stageAccum.Clear();
        _historySummary = "";
        _archiveIndex.Clear();
        _titleAutoSet = false;
        _session = await _agent.CreateSessionAsync();
        await SaveSessionCoreAsync();
        ResetTranscriptForCurrentSession();   // 全新会话：转写镜像归零（新会话尚无转写文件）
        SessionTitleChanged?.Invoke(meta.Title);
    }

    /// <summary>
    /// 导出当前会话的可读对话记录尾部（user/assistant 文本对，跳过工具中间轮），
    /// 供 UI 切换会话后回放历史。最多返回最近 limit 条。
    /// 数据源为全量转写镜像（transcript.jsonl）：与 LLM 上下文解耦，
    /// 自动压缩裁掉的早期对话仍可完整回放/滚动加载。
    /// </summary>
    public IReadOnlyList<(string Role, string Text, Infrastructure.TaskArtifacts? Artifacts)> GetTranscript(int limit = 40)
    {
        lock (_transcriptLock)
        {
            return _transcript.Skip(Math.Max(0, _transcript.Count - limit))
                .Select(e => (e.Role, e.Text, e.Artifacts)).ToList();
        }
    }

    /// <summary>当前会话可读对话记录的总条数（与 GetTranscript 同源）。</summary>
    public int TranscriptCount
    {
        get { lock (_transcriptLock) return _transcript.Count; }
    }

    /// <summary>
    /// 分页取更早的可读对话记录：skipFromEnd = 从末尾跳过的条数，take = 最多返回多少条。
    /// 供 UI 滚动到顶时增量加载历史；过滤规则与 GetTranscript 完全一致。
    /// </summary>
    public IReadOnlyList<(string Role, string Text, Infrastructure.TaskArtifacts? Artifacts)> GetTranscriptRange(int skipFromEnd, int take)
    {
        lock (_transcriptLock)
        {
            var end = Math.Max(0, _transcript.Count - Math.Max(0, skipFromEnd));
            var start = Math.Max(0, end - Math.Max(0, take));
            return _transcript.GetRange(start, end - start)
                .Select(e => (e.Role, e.Text, e.Artifacts)).ToList();
        }
    }

    /// <summary>
    /// 当前会话全量任务产物（右侧「任务产物」面板数据源）：数据源为全量转写镜像 _transcript
    /// （含自动压缩裁掉的早期回合），跨回合按工作目录聚合、同路径文件取最新记录。
    /// </summary>
    public IReadOnlyList<Infrastructure.TaskArtifacts> GetSessionArtifacts()
    {
        lock (_transcriptLock)
        {
            return Infrastructure.TaskArtifacts.Aggregate(_transcript.Select(e => e.Artifacts));
        }
    }

    /// <summary>可读对话记录（user/assistant 文本对，跳过系统摘要与无正文轮）。
    /// 仅作转写对账的数据源：从内存历史提取记录，压缩裁剪不影响已落盘部分。</summary>
    private List<(string Role, string Text)> BuildTranscriptTextList()
    {
        var list = new List<(string, string)>();
        try
        {
            if (!_session.TryGetInMemoryChatHistory(out var history, null, null) || history is null)
            {
                return list;
            }
            foreach (var m in history)
            {
                if (m.Role == ChatRole.System) continue;   // 跳过前情摘要
                var text = (m.Text ?? "").Trim();
                if (text.Length == 0) continue;            // 工具调用/结果轮无正文
                // 早期版本曾把多模态上下文注记合并进用户消息存入历史：回放时剥离该前缀
                if (m.Role == ChatRole.User && text.StartsWith("[系统上下文·不计入回复]", StringComparison.Ordinal))
                {
                    const string noteEnd = "没有该工具。";
                    var end = text.IndexOf(noteEnd, StringComparison.Ordinal);
                    text = end >= 0 ? text[(end + noteEnd.Length)..].TrimStart() : "";
                    if (text.Length == 0) continue;
                }
                // IM 图片消息：内容=DataContent 图片 + host 内部指令文本——指令不得入转写（用户侧呈现由
                // 执行器 user 事件 artifacts 负责，主窗口图片内嵌渲染）
                if (m.Role == ChatRole.User
                    && m.Contents.Any(c => c is Microsoft.Extensions.AI.DataContent dc
                        && (dc.MediaType ?? "").StartsWith("image/")))
                {
                    continue;
                }
                // 插队注记只给模型看：转写/回放剥离，显示用户原始输入
                if (m.Role == ChatRole.User && text.StartsWith(SteeringNotePrefix, StringComparison.Ordinal))
                {
                    text = text[SteeringNotePrefix.Length..].TrimStart();
                    if (text.Length == 0) continue;
                }
                // 自动续跑注记是系统代发的指令，不是用户说的话：整条不进转写（否则回放会出现假用户气泡）
                if (m.Role == ChatRole.User && text.StartsWith(AutoContinueNotePrefix, StringComparison.Ordinal))
                {
                    continue;
                }
                if (m.Role == ChatRole.User) list.Add(("user", text));
                else if (m.Role == ChatRole.Assistant)
                {
                    // 落盘/回放前一次性还原（doc/15 §7.3 v1.0.9 修订）：转录不得存占位符——
                    // 加载侧同样还原，两侧一致保证指纹对账不失配
                    var display = PluginManager?.RestoreDisplayText(text) ?? text;
                    // 模型泄漏的工具调用标记（DSML）不入转写/回放：剥离后为空的行整行跳过
                    display = Infrastructure.LeakedToolCallMarkup.StripForDisplay(display);
                    if (display.Length == 0) continue;
                    list.Add(("assistant", display));
                }
            }
        }
        catch { }
        return list;
    }

    // ── 会话转写持久层：transcript.jsonl（JSONL 追加写）+ 内存镜像 + 指纹游标对账 ──
    // 对账用"最后落盘记录指纹"从尾定位增量，不依赖条数偏移——压缩从头部裁剪会使偏移失准。

    // 回合进行中暂停转录落盘（v1.0.9 用户方案）：流式期间助手文本尚含占位符，
    // 中途落盘会把未还原内容写进 transcript——回合结束、TurnAnswer 完整还原后的一次性保存才写入
    private int _transcriptPersistSuspended;

    private const string SteeringNotePrefix = "[用户在执行过程中插队发送的这条消息——请自行判断是对当前任务的补充，还是应另行处理的新事项]";

    private static readonly System.Text.Json.JsonSerializerOptions TranscriptJsonOptions = new()
    {
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private string TranscriptFilePath => Path.Combine(Path.GetDirectoryName(_sessionFile)!, "transcript.jsonl");

    /// <summary>读取 transcript.jsonl 索引：全部行签名（role\u0001text，assistant 侧按显示还原）
    /// 与全部 assistant 文本（旧版 IM 合并投影行的拼接匹配用）。</summary>
    private (HashSet<string> Sigs, HashSet<string> AssistantTexts) ReadTranscriptFileIndex()
    {
        var sigs = new HashSet<string>(StringComparer.Ordinal);
        var assistants = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (var line in File.ReadLines(TranscriptFilePath))
            {
                var t = line.Trim();
                if (t.Length == 0) continue;
                try
                {
                    using var doc = JsonDocument.Parse(t);
                    var role = doc.RootElement.TryGetProperty("role", out var r) ? r.GetString() ?? "" : "";
                    var text = doc.RootElement.TryGetProperty("text", out var tx) ? tx.GetString() ?? "" : "";
                    if (role == "assistant")
                    {
                        text = PluginManager?.RestoreDisplayText(text) ?? text;
                        text = Infrastructure.LeakedToolCallMarkup.StripForDisplay(text);
                    }
                    sigs.Add(TranscriptSig(role, text));
                    if (role == "assistant") assistants.Add(text);
                }
                catch { }
            }
        }
        catch { }
        return (sigs, assistants);
    }

    private static string TranscriptSig(string role, string text) => $"{role}\u0001{text}";

    /// <summary>旧版 IM 投影行=同回合多轮正文**合并成一行**（MAF 每轮一条）：
    /// 最后落盘行若等于"最后一条 user 之后所有 assistant 文本拼接"，视为该回合已完整落盘。</summary>
    internal static bool TailMatchesMergedProjection(IReadOnlyList<(string Role, string Text)> list, string lastSig)
    {
        var sep = lastSig.IndexOf('\u0001');
        if (sep <= 0 || lastSig[..sep] != "assistant") return false;
        var merged = lastSig[(sep + 1)..];
        if (merged.Length == 0) return false;

        var lastUser = -1;
        for (var i = list.Count - 1; i >= 0; i--)
        {
            if (list[i].Role == "user") { lastUser = i; break; }
        }
        if (lastUser < 0 || lastUser >= list.Count - 1) return false;

        var sb = new System.Text.StringBuilder();
        for (var i = lastUser + 1; i < list.Count; i++) sb.Append(list[i].Text);
        return sb.Length > 0 && sb.ToString() == merged;
    }

    /// <summary>该 assistant 行是否已被文件中的**合并投影行**覆盖：取所在连续 assistant 段拼接，
    /// 与文件里的 assistant 文本比对（兼容旧版 IM 合并行，防止升级后整段重复追加）。</summary>
    internal static bool IsCoveredByMergedRun(IReadOnlyList<(string Role, string Text)> list, int index,
        HashSet<string>? mergedAssistantTexts)
    {
        if (mergedAssistantTexts is null || mergedAssistantTexts.Count == 0) return false;
        if (list[index].Role != "assistant") return false;

        var start = index;
        while (start > 0 && list[start - 1].Role == "assistant") start--;
        var sb = new System.Text.StringBuilder();
        for (var i = start; i < list.Count && list[i].Role == "assistant"; i++) sb.Append(list[i].Text);
        return sb.Length > 0 && mergedAssistantTexts.Contains(sb.ToString());
    }

    /// <summary>按当前 _sessionFile 重建转写镜像（会话新建/切换/启动时调用），随后对账回填存量记录。</summary>
    private void ResetTranscriptForCurrentSession()
    {
        lock (_transcriptLock)
        {
            _transcript.Clear();
            _transcriptLastSig = null;
            // 保留原始行（含 turnId/ei 等键）用于可能的原地修复重写
            var loaded = new List<(bool Keyed, string RawLine, TranscriptEntry Entry)>();
            try
            {
                foreach (var line in File.ReadLines(TranscriptFilePath))
                {
                    var t = line.Trim();
                    if (t.Length == 0) continue;
                    try
                    {
                        using var doc = JsonDocument.Parse(t);
                        var role = doc.RootElement.GetProperty("role").GetString() ?? "";
                        var text = doc.RootElement.GetProperty("text").GetString() ?? "";
                        // 加载侧同样还原（与写入侧一致，指纹对账不失配）；无映射的旧标签按原样保留
                        if (role == "assistant")
                        {
                            text = PluginManager?.RestoreDisplayText(text) ?? text;
                            var stripped = Infrastructure.LeakedToolCallMarkup.StripForDisplay(text);
                            if (stripped.Length == 0) continue;   // 旧版本落盘的纯泄漏标记行：不再展示
                            text = stripped;
                        }
                        Infrastructure.TaskArtifacts? artifacts = null;
                        if (doc.RootElement.TryGetProperty("artifacts", out var aj) && aj.ValueKind == JsonValueKind.Object)
                        {
                            try { artifacts = aj.Deserialize<Infrastructure.TaskArtifacts>(TranscriptJsonOptions); }
                            catch { artifacts = null; }   // 产物反序列化失败不丢正文
                        }
                        var keyed = doc.RootElement.TryGetProperty("turnId", out _);
                        loaded.Add((keyed, t, new TranscriptEntry(role, text, artifacts)));
                    }
                    catch { }   // 单行损坏跳过，不影响其余
                }
                // 一次性修复旧版 IM 重复写：投影合并行（keyed）后紧跟的无键 assistant 行，
                // 若拼接正文等于该合并行 → 是重载对账误追加的重复，原地删除（只删完全等价的相邻行）
                var duplicates = FindLegacyMergedDuplicates(
                    loaded.Select(x => (x.Keyed, x.Entry.Role, x.Entry.Text)).ToList());
                if (duplicates.Count > 0)
                {
                    for (var k = duplicates.Count - 1; k >= 0; k--) loaded.RemoveAt(duplicates[k]);
                    try
                    {
                        var temp = TranscriptFilePath + ".dedupe";
                        File.WriteAllLines(temp, loaded.Select(x => x.RawLine), new System.Text.UTF8Encoding(false));
                        File.Move(temp, TranscriptFilePath, overwrite: true);
                    }
                    catch { }   // 重写失败：内存仍按去重后加载（下次切换会话再试）
                }
                foreach (var item in loaded) _transcript.Add(item.Entry);
                if (_transcript.Count > 0)
                {
                    _transcriptLastSig = TranscriptSig(_transcript[^1].Role, _transcript[^1].Text);
                }
            }
            catch { }   // 转写加载失败（文件缺失/权限/损坏等）一律静默降级为空镜像：显示增强绝不阻断初始化
        }
        ReconcileTranscript();
    }

    /// <summary>找出旧版 IM 合并投影行后误追加的重复行索引（相邻、无键、拼接正文完全相等）。
    /// 返回需删除的下标（升序）；供加载修复与单测共用。</summary>
    internal static IReadOnlyList<int> FindLegacyMergedDuplicates(
        IReadOnlyList<(bool Keyed, string Role, string Text)> rows)
    {
        var remove = new List<int>();
        for (var i = 0; i < rows.Count; i++)
        {
            if (!rows[i].Keyed || rows[i].Role != "assistant") continue;
            var concat = new System.Text.StringBuilder();
            var j = i + 1;
            while (j < rows.Count && !rows[j].Keyed && rows[j].Role == "assistant")
            {
                concat.Append(rows[j].Text);
                j++;
            }
            if (j > i + 1 && concat.Length > 0 && concat.ToString() == rows[i].Text)
            {
                for (var k = i + 1; k < j; k++) remove.Add(k);
            }
            i = j - 1;
        }
        return remove;
    }

    /// <summary>对账：把内存历史中"最后落盘记录之后"的新增可读记录追加进转写文件与镜像。
    /// 指纹从尾匹配，免疫压缩裁剪（头部删除）与中断回合（残留留待下回合补齐）。
    /// 落盘成功才推进镜像与游标；失败静默，下次对账重试。</summary>
    private void ReconcileTranscript()
    {
        if (_transcriptPersistSuspended == 1)
        {
            return;   // 回合进行中：助手文本尚含占位符，落盘会污染 transcript（结束后还原再写）
        }
        if (ExternalTurnActive || AutoApproveExternalTurns)
        {
            // 外部回合（IM 同权）：转写由**提交投影独占写入**（含附件 artifacts），此处不写——
            // 双写会产生同内容两条（界面重复），且跨格式去重会误判新行
            return;
        }
        var list = BuildTranscriptTextList();
        lock (_transcriptLock)
        {
            var start = 0;
            HashSet<string>? existingFileSigs = null;
            HashSet<string>? mergedAssistantTexts = null;
            if (_transcriptLastSig is not null)
            {
                var found = -1;
                for (var i = list.Count - 1; i >= 0; i--)
                {
                    if (TranscriptSig(list[i].Role, list[i].Text) == _transcriptLastSig)
                    {
                        found = i;
                        break;
                    }
                }
                start = found + 1;
                if (found < 0)
                {
                    if (TailMatchesMergedProjection(list, _transcriptLastSig))
                    {
                        // 旧版 IM 投影行=同回合多轮正文**合并成一行**（MAF 每轮一条）：
                        // 拼接与最后落盘行一致 → 该回合已完整落盘，不重复追加
                        start = list.Count;
                    }
                    else
                    {
                        // 游标失配（IM 同权回合的投影行与 MAF 文本存在差异/转写压缩清除/旧版合并行）：
                        // 按文件已有签名去重，只追加文件中缺失的条目——防止整段对话重复落盘
                        start = 0;
                        (existingFileSigs, mergedAssistantTexts) = ReadTranscriptFileIndex();
                    }
                }
            }
            if (start >= list.Count)
            {
                return;
            }
            // 同一行在"落盘"与"内存镜像"两段循环里的跳过判定（文件已有 / 属于文件中的合并投影行）
            bool ShouldSkip(int i) =>
                existingFileSigs is not null
                && (existingFileSigs.Contains(TranscriptSig(list[i].Role, list[i].Text))
                    || IsCoveredByMergedRun(list, i, mergedAssistantTexts));
            try
            {
                var dir = Path.GetDirectoryName(_sessionFile);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);   // 目录缺失（索引/目录不同步）时自愈
                }
                var sb = new System.Text.StringBuilder();
                for (var i = start; i < list.Count; i++)
                {
                    if (ShouldSkip(i))
                    {
                        continue;   // 文件已有（IM 投影行/镜像行/合并行）——去重跳过
                    }
                    // 本回合产物只挂到最后一条 assistant 记录（与 TurnCompleted 定稿时序一致）
                    var art = i == list.Count - 1 && list[i].Role == "assistant" ? _pendingArtifacts : null;
                    sb.Append(JsonSerializer.Serialize(new TranscriptLine(list[i].Role, list[i].Text, art), TranscriptJsonOptions));
                    sb.Append('\n');
                }
                File.AppendAllText(TranscriptFilePath, sb.ToString(), new System.Text.UTF8Encoding(false));
                for (var i = start; i < list.Count; i++)
                {
                    if (ShouldSkip(i))
                    {
                        continue;   // 文件已有——内存镜像不重复加入
                    }
                    var art = i == list.Count - 1 && list[i].Role == "assistant" ? _pendingArtifacts : null;
                    _transcript.Add(new TranscriptEntry(list[i].Role, list[i].Text, art));
                }
                _pendingArtifacts = null;
                _transcriptLastSig = TranscriptSig(list[^1].Role, list[^1].Text);
            }
            catch { }   // 转写是显示增强，落盘失败不阻断回合（镜像/游标未推进，下次对账重试）
        }
    }

    private sealed record TranscriptLine(string Role, string Text, Infrastructure.TaskArtifacts? Artifacts = null);
    private sealed record TranscriptEntry(string Role, string Text, Infrastructure.TaskArtifacts? Artifacts = null);
    private Infrastructure.TaskArtifacts? _pendingArtifacts;   // 待落盘的本回合产物（回合结束定稿后由 ReconcileTranscript 挂上）

    /// <summary>当前会话 ID 与标题。</summary>
    public string CurrentSessionId => _sessionId;
    public string CurrentSessionTitle => _sessions.Get(_sessionId)?.Title ?? "新对话";
    public IReadOnlyList<SessionMeta> Sessions => _sessions.Listed;

    /// <summary>legacy 会话库（IM 会话注册/时间戳触碰用；S7 加固后的同一实例，勿另建——index.json 单写者）。</summary>
    public Infrastructure.SessionStore LegacySessions => _sessions;

    /// <summary>IM 会话删除钩子（App 组合根注入 → IM 领域墓碑+路由解绑；null=非 IM 场景）。</summary>
    public static Func<string, Task>? DeleteImSessionHook { get; set; }

    /// <summary>
    /// 已装配的 MAF Agent 实例（全工具/全指令/记忆/权限——与主界面回合同权）。
    /// IM 回合执行器复用此实例（会话状态按 session 隔离，互不干扰）；未就绪为 null。
    /// </summary>
    public Microsoft.Agents.AI.AIAgent? InnerAgent => _agent;

    private volatile bool _turnInProgress;
    /// <summary>回合执行中（IM 执行器互斥等待：与主回合共享 TurnAnswer/_turnCts 等回合态字段）。</summary>
    public bool TurnInProgress => _turnInProgress;

    /// <summary>外部回合（IM 同权）工具审批自动通过：消息来自用户本人配对通道=用户意图即授权；
    /// 每次自动批准均留日志。仅外部回合置位（互斥保证不污染主回合），UI 弹窗审批仅主回合使用。
    /// 有交互句柄（IM 对话确认）时此开关不生效——审批走句柄。</summary>
    public bool AutoApproveExternalTurns { get; set; }

    /// <summary>外部回合进行中（IM 同权）：转写对账由提交投影独占写入，此标志门控 Reconcile。
    /// 与 AutoApproveExternalTurns 解耦（后者只是审批兜底策略）。</summary>
    public bool ExternalTurnActive { get; set; }

    /// <summary>当前异步流的外部交互句柄（IM 对话确认）。AsyncLocal：只对本回合的异步流可见，
    /// 本地回合/并发回合读到 null，互不影响。</summary>
    private static readonly AsyncLocal<IBrookInteraction?> _externalInteraction = new();

    /// <summary>本回合的外部交互句柄（无外部回合为 null）。</summary>
    public IBrookInteraction? CurrentExternalInteraction => _externalInteraction.Value;

    /// <summary>为当前异步流设置外部交互句柄（IM 回合：授权/提问经 IM 对话完成）。
    /// Dispose 恢复上一级（支持嵌套/并发隔离）。</summary>
    public IDisposable BeginExternalInteraction(IBrookInteraction interaction)
    {
        var previous = _externalInteraction.Value;
        _externalInteraction.Value = interaction;
        return new ExternalInteractionScope(previous);
    }

    private sealed class ExternalInteractionScope(IBrookInteraction? previous) : IDisposable
    {
        public void Dispose() => _externalInteraction.Value = previous;
    }

    /// <summary>当前已载入的 MAF 会话（IM 执行器同权执行后据此编码快照提交）。</summary>
    public Microsoft.Agents.AI.AgentSession? InnerSession => _session;

    /// <summary>切换会话：当前会话落盘后载入目标会话（含各自的前情摘要），上下文完整跟随。</summary>
    public async Task<bool> SwitchSessionAsync(string id)
    {
        var meta = _sessions.Get(id);
        if (meta is null || id == _sessionId) return id == _sessionId;
        try
        {
            await SaveSessionCoreAsync();      // 当前会话落盘；失败不阻断切换
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[session] 切换前保存当前会话失败（忽略继续切换）：{ex.Message}");
        }
        _sessionId = id;
        _sessionFile = _sessions.SessionFile(id);
        _sessionSummaryFile = _sessions.SummaryFile(id);
        _sessionIndexFile = _sessionSummaryFile + ".index";
        _stages = new SessionStageStore(Path.GetDirectoryName(_sessionFile)!);
        _stageAccum.Clear();
        _titleAutoSet = meta.Title != "新对话";
        _historySummary = File.Exists(_sessionSummaryFile)
            ? File.ReadAllText(_sessionSummaryFile) : "";
        LoadArchiveIndex();
        try
        {
            if (_persistence is { IsVersioned: true })
            {
                // versioned：从 CURRENT 版本载入（载入前由调用方持租约并读最新 revision）
                var current = await _persistence.LoadCurrentSnapshotAsync(meta.Id);
                _session = current is null
                    ? await _agent.CreateSessionAsync()
                    : await _agent.DeserializeSessionAsync(JsonDocument.Parse(current).RootElement);
            }
            else if (File.Exists(_sessionFile))
            {
                var json = JsonDocument.Parse(File.ReadAllText(_sessionFile)).RootElement;
                _session = await _agent.DeserializeSessionAsync(json);
            }
            else
            {
                _session = await _agent.CreateSessionAsync();
            }
        }
        catch
        {
            _session = await _agent.CreateSessionAsync();
        }
        ResetTranscriptForCurrentSession();   // 载入目标会话的转写镜像（无文件则从存量内存历史回填落盘）
        SessionTitleChanged?.Invoke(meta.Title);
        return true;
    }

    public void RenameSession(string id, string title)
    {
        var t = (title ?? "").Trim();
        if (t.Length == 0) return;
        _sessions.SetTitle(id, t);
        if (id == _sessionId) SessionTitleChanged?.Invoke(t);
    }

    /// <summary>
    /// 重载当前会话（IM 后台回合落盘后 UI 同步用）：从持久化 CURRENT 重新载入内存态并重建转写镜像。
    /// 与 SwitchSessionAsync 同一载入路径，但不落盘当前内存态（磁盘已是权威且更新）。
    /// 非版本化持久化（null）时 no-op——IM 场景专属。
    /// </summary>
    public async Task<bool> ReloadCurrentSessionAsync()
    {
        if (_agent is null || _persistence is not { IsVersioned: true }) return false;
        var meta = _sessions.Get(_sessionId);
        if (meta is null) return false;
        try
        {
            var current = await _persistence.LoadCurrentSnapshotAsync(meta.Id);
            if (current is not null)
            {
                _session = await _agent.DeserializeSessionAsync(JsonDocument.Parse(current).RootElement);
            }
            ResetTranscriptForCurrentSession();
            int transcriptCount;
            lock (_transcriptLock) { transcriptCount = _transcript.Count; }
            Console.Error.WriteLine($"[session] 已重载 IM 会话 {meta.Id}：转写 {transcriptCount} 条");
            SessionTitleChanged?.Invoke(meta.Title);   // UI 借此事件重放 transcript
            return true;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[session] 重载当前会话失败：{ex.Message}");
            return false;
        }
    }

    /// <summary>删除会话；删的是当前会话时自动切到最近的会话（无则新建）。</summary>
    public async Task DeleteSessionAsync(string id)
    {
        // IM 会话删除须同步 IM 领域（墓碑+路由解绑）——只删 legacy 目录会让路由悬空：
        // 同 chat 新消息按"路由丢失"复活旧 id 且无种子（无回复）。经静态钩子解耦（Agent.Core 不引用 Helper）。
        if (id.StartsWith("im-", StringComparison.Ordinal) && DeleteImSessionHook is not null)
        {
            try { await DeleteImSessionHook(id).ConfigureAwait(false); }
            catch (Exception ex) { Console.Error.WriteLine($"[session] IM 领域删除失败（继续 legacy 清理）：{ex.Message}"); }
        }
        _sessions.Remove(id);
        try
        {
            var archiveDir = Path.Combine(_workspace.Root, _config.Agent.ContextArchiveDir, id);
            if (Directory.Exists(archiveDir))
            {
                Directory.Delete(archiveDir, recursive: true);   // 同步清理该会话的工具结果存档
            }
        }
        catch { }
        if (id != _sessionId) return;
        var next = _sessions.Listed.FirstOrDefault();
        if (next is null)
        {
            await NewSessionAsync();
        }
        else
        {
            await SwitchSessionAsync(next.Id);
        }
    }

    /// <summary>
    /// 把当前会话成果沉淀为技能（skills/session-&lt;slug&gt;/SKILL.md）：
    /// 成果要点 + 滚动摘要 + 末次回答尾部，其他会话 load_skill 即可调用。
    /// 返回（技能名, 错误）。
    /// </summary>
    public (string Name, string? Error) DistillSessionToSkill(string? slugHint = null)
    {
        var baseTitle = CurrentSessionTitle == "新对话" ? "会话成果" : CurrentSessionTitle;
        var slug = Slugify(slugHint is { Length: > 0 } ? slugHint : baseTitle);
        var name = $"session-{slug}";
        var desc = $"会话成果：{baseTitle}。需要复用该会话的结论、产出文件或上下文时加载。";
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"# 会话成果：{baseTitle}（沉淀于 {DateTime.Now:yyyy-MM-dd HH:mm}）");
        sb.AppendLine();
        if (!string.IsNullOrWhiteSpace(_historySummary))
        {
            sb.AppendLine("## 会话脉络（滚动摘要）");
            sb.AppendLine(_historySummary);
            sb.AppendLine();
        }
        if (!string.IsNullOrWhiteSpace(TurnAnswer))
        {
            var tail = TurnAnswer.Length > 3000 ? TurnAnswer[^3000..] : TurnAnswer;
            sb.AppendLine("## 末次交付（结尾部分）");
            sb.AppendLine(tail);
        }
        var content = sb.ToString();
        var error = _skillStore.CreateSkill(name, desc, content, out _);
        if (error is null)
        {
            _refreshMasterIndex?.Invoke();   // 主索引同步纳入新成果技能
        }
        return (name, error);
    }

    private static string Slugify(string text)
    {
        var raw = text.Trim().ToLowerInvariant();
        var hasCjk = raw.Any(c => c >= 0x4e00 && c <= 0x9fff);
        if (hasCjk)
        {
            // 中文标题：取时间戳短码，避免空 slug
            return $"{DateTime.Now:MMdd-HHmmss}";
        }
        var slug = new string(raw.Select(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '-').ToArray()).Trim('-');
        return slug.Length >= 2 ? slug[..Math.Min(slug.Length, 40)] : $"s{DateTime.Now:MMdd-HHmmss}";
    }

    public Task SaveSessionAsync() => SaveSessionCoreAsync();

    /// <summary>
    /// 运行一个用户回合：流式产出事件；若触发 HITL（审批）则回调
    /// <see cref="IBrookInteraction"/> 征询决定并续跑，循环直到回合完结。
    /// ask_user 的提问由工具内部回调 <see cref="IBrookInteraction.AskUserAsync"/>。
    /// </summary>
    public async IAsyncEnumerable<BrookEvent> RunAsync(
        string userText,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var e in RunAsync(new ChatMessage(ChatRole.User, userText), cancellationToken))
        {
            yield return e;
        }
    }

    /// <summary>
    /// 运行一个用户回合（多模态入口）：支持 TextContent / DataContent 等 MEAI 内容。
    /// </summary>
    public async IAsyncEnumerable<BrookEvent> RunAsync(
        ChatMessage userMessage,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        List<ChatMessage>? followUp = null;
        TurnAnswer = "";
        TurnArtifacts = null;
        _artifacts.BeginTurn();   // 产物采集：回合开始重置
        Infrastructure.WorkspaceTempCleaner.SweepAsync(_workspace.Root);   // 节流复查（15min）：回收新增临时 profile 目录
        _turnCts?.Cancel();
        _turnCts = new CancellationTokenSource();
        _turnInProgress = true;
        _autoContinues = 0;   // 收尾门卫计数：本回合的自动续跑额度
        _toolLimitContinues = 0;
        _autoContinueFrom = "";
        _todoTouchedThisTurn = false;
        try
        {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _turnCts.Token);
        var ct = linked.Token;

        // 首条用户消息自动生成会话标题（一次性）
        var messageText = userMessage.Text ?? "";
        if (!_titleAutoSet && !string.IsNullOrWhiteSpace(messageText))
        {
            var title = messageText.Trim().Replace("\n", " ");
            if (title.Length > 18) title = title[..18] + "…";
            _sessions.SetTitle(_sessionId, title);
            _titleAutoSet = true;
            SessionTitleChanged?.Invoke(title);
        }

        // 话题边界追踪：每条用户消息经轻量分类判定是否开启新阶段（失败静默继续，不影响回合）
        if (await TrackStageAsync(messageText, ct) is { } stageEvt)
        {
            yield return stageEvt;   // 新阶段开启：宿主导航锚点
        }

        // 多模态上下文：用户已选 media 模型时注入动态状态（独立 system 消息，transcript 过滤不显示），
        // 主 Agent 据此直接调用 media_generate 并自动组装参数；不再混入用户消息本体
        ChatMessage? mediaContext = null;
        var mediaProvider = _providers.Providers.FirstOrDefault(p => !string.IsNullOrEmpty(p.ActiveMediaModel));
        if (mediaProvider is not null)
        {
            var mm = mediaProvider.ActiveMediaModel;
            var typeTag = mediaProvider.TypeOf(mm) switch { 4 or 5 => "图像", 6 or 7 => "视频", _ => "媒体" };
            var eps = mediaProvider.ModelEndpoints.TryGetValue(mm, out var e) && e.Length > 0 ? e : "tasks";
            var par = mediaProvider.ModelParams.TryGetValue(mm, out var pj) && pj.Length > 0 ? $"调用参数说明：{pj}。" : "";
            var candidates = string.Join("、", _providers.Providers.SelectMany(x => x.Models
                .Where(m => x.TypeOf(m) >= 4)
                .Select(m => $"{m}@{x.Name}({x.TypeOf(m) switch { 4 or 5 => "图", 6 or 7 => "视", _ => "媒体" }})")));
            mediaContext = new ChatMessage(ChatRole.System,
                $"[系统上下文·不计入回复] 当前已启用多模态模型：{mm}（{typeTag}，endpoints={eps}，供应商={mediaProvider.Name}）。{par}" +
                $"全部候选多模态模型：{(candidates.Length > 0 ? candidates : mm)}。" +
                "生成媒体内容时调用 media_generate：默认用当前已选模型（不填 model 参数）；若任务更适合用其他候选模型，" +
                "先用 ask_user 提出选用方案（模型名+理由）取得用户授权后，再以 model 参数指定调用；用户改选其他模型时按其选择执行。" +
                "委派子Agent执行媒体生成时，在任务描述中写明已获授权的模型名。" +
                "必要参数写进 parameters_json，取值不确定（时长、比例、分辨率等）时先用 ask_user 一次问清。");
        }

        SanitizeOrphanApprovals(_session);   // 上回合中断可能留下孤儿审批请求，先清理
        var repairedHistory = Infrastructure.ToolCallHistoryRepair.Repair(_session);
        if (repairedHistory > 0)
        {
            Console.Error.WriteLine($"[turn] 🩹 已修复会话历史中未配对的工具调用：{repairedHistory} 处");
        }
        DedupeMediaContextNotes(_session);   // 多模态上下文注记每轮重发：清掉旧副本，历史里只留本回合最新一条
        var compacted = await AutoCompactContextAsync(ct); // 历史超阈值时自动压缩：早期对话转前情摘要，防上下文溢出
        if (compacted.RemovedMessages > 0)
        {
            yield return CompactNoticeEvent(compacted);
        }

        // v1.1：本回合经聊天装饰链生效的插件——气泡据此显示插件图标（最少 3 秒，回合结束隐藏）；
        // 只有装饰器型插件算"本轮被调用"（能力型/被动插件不在此列，由宿主按实际工具/能力事件展示）
        var invoked = PluginManager?.EnabledDecoratorIds();
        if (invoked is { Count: > 0 })
        {
            yield return new BrookEvent.PluginsInvoked(invoked);
        }

        yield return new BrookEvent.Status(BrookRunState.Thinking);

        while (true)
        {
            // 上一轮若因单次请求工具轮次上限把未执行的 functionCall 退回并写进历史（或用户中断残留），
            // 先修掉未配对的调用，否则下一次请求会被接口以 400 拒绝（重试也永远失败）
            if (Infrastructure.ToolCallHistoryRepair.Repair(_session) > 0)
            {
                Console.Error.WriteLine("[turn] 🩹 已清理未执行的工具调用，准备继续");
            }
            await AutoCompactContextAsync(ct);   // 审批续跑等多轮流程中每轮都保持预算内
            var approvals = new List<ToolApprovalRequestContent>();
            var roundUpdates = new List<Microsoft.Agents.AI.AgentResponseUpdate>();
            var seenCalls = new List<FunctionCallContent>();

            List<ChatMessage> outgoing = mediaContext is null ? new List<ChatMessage> { userMessage } : new List<ChatMessage> { mediaContext, userMessage };
            var updates = _agent.RunStreamingAsync(followUp ?? outgoing, _session, BuildRunOptions());

            // 每轮 stream 重置：TurnAnswer 只保留最后一轮（最终回答），不累积中间轮的过渡文本
            _transcriptPersistSuspended = 1;   // 回合进行中暂停转录落盘（结束还原后恢复）
            TurnAnswer = "";

            // callId → 工具名：ToolCompleted 事件需要真实工具名（FunctionResultContent 只带 CallId），
            // 供宿主做"哪个工具完成"的精确匹配（如气泡轨道图标的成对显隐）。
            var callNames = new Dictionary<string, string>();

            await foreach (var update in updates.WithCancellation(ct))
            {
                roundUpdates.Add(update);
                if (!string.IsNullOrEmpty(update.Text))
                {
                    TurnAnswer += update.Text;
                }
                foreach (var content in update.Contents)
                {
                    if (content is FunctionCallContent call)
                    {
                        seenCalls.Add(call);
                        // 工具调用 = 本轮叙述结束：MAF 在同一个流里自动执行工具并继续下一轮模型调用，
                        // 中间的过渡叙述（"我先查一下…"）不算最终回答，也不该在主窗口累积显示——
                        // 重置后 TurnAnswer 只保留最新一轮文本（与右侧气泡过程行一致）
                        TurnAnswer = "";
                        callNames[call.CallId] = call.Name;
                        var argsJson = call.Arguments is { Count: > 0 } args
                            ? JsonSerializer.Serialize(args)
                            : null;
                        _artifacts.ObserveToolCall(argsJson);   // 任务目录线索捕获（tasks/<dir>/）
                        yield return new BrookEvent.ToolStarted(call.Name, argsJson);
                        if (call.Name != "ask_user")
                        {
                            yield return new BrookEvent.Status(BrookRunState.CallingTool, call.Name);
                        }
                    }
                    else if (content is FunctionResultContent result)
                    {
                        // 执行反馈：把工具结果预览透出给宿主
                        var preview = result.Exception is not null
                            ? "错误：" + result.Exception.Message
                            : TruncateForPreview(result.Result?.ToString());
                        var completedName = callNames.GetValueOrDefault(result.CallId, result.CallId);
                        yield return new BrookEvent.ToolCompleted(completedName, preview);
                        if (completedName == "todo_write" && result.Exception is null)
                        {
                            // 计划更新：完整渲染文本透出给宿主计划卡（不截断）
                            yield return new BrookEvent.PlanChanged(result.Result?.ToString() ?? "");
                        }
                    }
                    if (content is ToolApprovalRequestContent approval)
                    {
                        approvals.Add(approval);
                    }
                }
                if (!string.IsNullOrEmpty(update.Text))
                {
                    yield return new BrookEvent.TextDelta(update.Text);
                }
            }

            // 聚合本轮（该轮 stream）的 Token 用量并累计
            if (roundUpdates.Count > 0)
            {
                var aggregated = Microsoft.Agents.AI.AgentResponseExtensions.ToAgentResponse(roundUpdates);
                var usage = aggregated.Usage;
                if (usage is not null)
                {
                    var input = usage.InputTokenCount ?? 0;
                    var output = usage.OutputTokenCount ?? 0;
                    var total = usage.TotalTokenCount ?? input + output;
                    _totalIn += input;
                    _totalOut += output;
                    _totalTotal += total;
                    LastTurnUsage = (input, output, total);
                    yield return new BrookEvent.Usage(input, output, total, _totalTotal);
                }
            }

            // 单次请求内工具调用轮次达到底层 FunctionInvokingChatClient 上限（默认 40）时，
            // MAF 会把最后一批未执行的 FunctionCallContent 原样退回（InformationalOnly=false）：
            // 它没有执行，历史里也没有对应的 tool 结果；不能带着它保存/续跑（否则下一次请求必 400）。
            var approvalCallIds = approvals
                .Select(a => (a.ToolCall as FunctionCallContent)?.CallId)
                .Where(id => !string.IsNullOrEmpty(id))
                .ToHashSet(StringComparer.Ordinal);
            var pendingCalls = seenCalls
                .Where(c => !c.InformationalOnly && !approvalCallIds.Contains(c.CallId ?? ""))
                .ToList();
            if (pendingCalls.Count > 0)
            {
                Console.Error.WriteLine($"[turn] ⚠ 单次请求工具调用达到上限，{pendingCalls.Count} 个未执行：" +
                    string.Join("、", pendingCalls.Select(c => c.Name)));
                foreach (var pending in pendingCalls)
                {
                    yield return new BrookEvent.ToolCompleted(pending.Name, "未执行（达到单次请求工具上限，正在继续）");
                }
            }

            Console.Error.WriteLine($"[turn] 轮次完成：审批 {approvals.Count} 项，回答累计 {TurnAnswer.Length} 字符");
            // 插队消息：无待审批且无可插队时回合结束；有插队则并入下轮调用（Agent 自行判断关联）
            var steering = DrainSteering();
            List<ChatMessage>? nextRound = steering;
            if (approvals.Count == 0 && steering is null)
            {
                if (pendingCalls.Count > 0 && _toolLimitContinues < MaxToolLimitContinues)
                {
                    _toolLimitContinues++;
                    Console.Error.WriteLine($"[turn] ⏩ 工具轮次上限续跑 {_toolLimitContinues}/{MaxToolLimitContinues}：" +
                        string.Join("、", pendingCalls.Select(c => c.Name)));
                    yield return new BrookEvent.ToolStarted(
                        "log:" + CoreStrings.L(
                            $"⏩ 单次请求工具调用达到上限（{pendingCalls.Count} 个未执行），已自动继续（第 {_toolLimitContinues} 次）",
                            $"⏩ Tool-call iteration limit reached ({pendingCalls.Count} unexecuted) — continuing automatically (attempt {_toolLimitContinues})",
                            $"⏩ Batas iterasi pemanggilan alat tercapai ({pendingCalls.Count} tidak dieksekusi) — melanjutkan otomatis (percobaan {_toolLimitContinues})"),
                        null);
                    nextRound = [new ChatMessage(ChatRole.User,
                        AutoContinueNotePrefix + "\n" + CoreStrings.L(
                            "上一次模型调用已达到单次请求的工具调用轮次上限，最后请求的工具调用没有执行（未配对的调用已自动清理）。请从中断处继续完成当前任务：需要时重新发起刚才未执行的工具调用，完成后给出完整结论。",
                            "The previous model call hit the per-request tool-call iteration limit, so the last requested tool call was not executed (the unpaired call was cleaned up). Continue from where you left off: reissue the unexecuted tool call if needed, then give the complete result.",
                            "Panggilan model sebelumnya mencapai batas iterasi pemanggilan alat per permintaan, sehingga pemanggilan alat terakhir tidak dieksekusi (pemanggilan yang tidak berpasangan telah dibersihkan). Lanjutkan dari titik terakhir: panggil ulang alat tersebut bila perlu, lalu berikan hasil lengkap."))];
                }
                else
                {
                    // 收尾门卫：回合结束 ≠ 任务完成。空回答 / 任务清单仍有未完成项 / 收尾只是"准备做某事"
                    // 这三种情况自动续跑（上限 MaxAutoContinues），不再让用户手动发"继续"。
                    // 同一段收尾文字原地重复 = 模型没有进展，不再续跑（防死循环）。
                    var incomplete = DetectIncomplete(TurnAnswer);
                    var repeated = !string.IsNullOrWhiteSpace(TurnAnswer)
                                   && string.Equals(TurnAnswer, _autoContinueFrom, StringComparison.Ordinal);
                    if (incomplete is not null && AutoContinueEnabled && _autoContinues < MaxAutoContinues && !repeated)
                    {
                        // 语义复核（doc/Capability/01 §7.2）：正则只是初筛。"计划句"是软信号——已完成的汇报里
                        // "已全部改完，现在可以重新测试"这类句子也会命中；smart 模式下先问一次轻量模型。
                        // 顺序：先过额度与原地重复（额度用尽时不白调模型），再复核；空回答 / 清单未完成是硬信号不复核。
                        if (incomplete == "plan" && SemanticRecheckEnabled
                            && await RecheckCompletionAsync(TurnAnswer, cancellationToken))
                        {
                            break;
                        }
                        _autoContinues++;
                        _autoContinueFrom = TurnAnswer;
                        Console.Error.WriteLine($"[turn] ⏩ 自动续跑 {_autoContinues}/{MaxAutoContinues}：{incomplete}");
                        yield return new BrookEvent.ToolStarted(
                            "log:" + AutoContinueLogText(incomplete, _autoContinues), null);
                        nextRound = [new ChatMessage(ChatRole.User,
                            AutoContinueNotePrefix + "\n" + AutoContinueNudge(incomplete))];
                    }
                    else
                    {
                        break;
                    }
                }
            }
            if (steering is not null)
            {
                yield return new BrookEvent.ToolStarted("log:⏩ 收到用户插队消息，已并入当前回合", null);
            }

            followUp = nextRound ?? [];
            foreach (var request in approvals)
            {
                var call = request.ToolCall as FunctionCallContent;
                var argsJson = call?.Arguments is { Count: > 0 } args
                    ? JsonSerializer.Serialize(args)
                    : null;

                ApprovalDecision decision;
                var externalInteraction = CurrentExternalInteraction;
                if (externalInteraction is not null)
                {
                    // 外部回合（IM）：审批经对话确认（手机回复），不弹本地卡片
                    yield return new BrookEvent.Status(BrookRunState.AwaitingApproval, call?.Name);
                    decision = await externalInteraction.GetApprovalAsync(
                        call?.Name ?? request.ToolCall.CallId, argsJson, ct);
                    Console.Error.WriteLine($"[approval] 外部回合对话确认：{call?.Name} → " +
                        (decision.Approved ? "允许" : $"拒绝（{decision.Reason}）"));
                }
                else if (AutoApproveExternalTurns)
                {
                    decision = ApprovalDecision.Approve();
                    Console.Error.WriteLine($"[approval] 外部回合自动批准：{call?.Name}（IM 同权——用户通道即授权）");
                }
                else
                {
                    yield return new BrookEvent.Status(BrookRunState.AwaitingApproval, call?.Name);
                    decision = await _interaction.GetApprovalAsync(call?.Name ?? request.ToolCall.CallId, argsJson, ct);
                }

                followUp.Add(new ChatMessage(ChatRole.User,
                    [request.CreateResponse(decision.Approved, decision.Reason)]));
                yield return new BrookEvent.Status(BrookRunState.Thinking);
            }

            // 保存前先做带摘要的压缩：SaveSessionCoreAsync 里的 CompactTrim 是"静默裁剪"（无摘要/无归档），
            // 若让它先跑，早期对话（含用户最初目标）会在摘要生成之前被直接丢掉——模型随即"忘了任务"提前收尾。
            var roundCompact = await AutoCompactContextAsync(ct);
            if (roundCompact.RemovedMessages > 0)
            {
                yield return CompactNoticeEvent(roundCompact);
            }
            await SaveSessionCoreAsync();
        }

        // v1.0.9 一次性还原（doc/15 §7.3 修订）：流式期间占位符原样展示，
        // 回合结束时对最终回答做一次完整还原——此后转录/阶段/UI 全部使用还原后文本
        if (!string.IsNullOrWhiteSpace(TurnAnswer))
        {
            TurnAnswer = PluginManager?.RestoreDisplayText(TurnAnswer) ?? TurnAnswer;
            TurnAnswer = Infrastructure.LeakedToolCallMarkup.StripForDisplay(TurnAnswer);
            _transcriptPersistSuspended = 0;   // 已完整还原 → 恢复转录落盘（本次保存即写入还原后文本）
            // 阶段素材积累：回合最终回答也进当前阶段（关闭时浓缩摘要用）
            _stageAccum.Append($"[助手] {(TurnAnswer.Length > 300 ? TurnAnswer[..300] + "…" : TurnAnswer)}\n");
        }
        // 产物定稿：在转录落盘前完成，产物元数据随最后一条 assistant 记录写入 transcript.jsonl
        TurnArtifacts = _artifacts.Finalize($"{_sessionId}:{DateTime.Now:yyyyMMddHHmmss}");
        _pendingArtifacts = TurnArtifacts;
        var endCompact = await AutoCompactContextAsync(ct);
        if (endCompact.RemovedMessages > 0)
        {
            yield return CompactNoticeEvent(endCompact);   // 回合末尾压缩同样走摘要路径（不留静默裁剪）
        }
        await SaveSessionCoreAsync();

        // 收尾仍无回答（模型连续空输出且续跑额度用尽）：明确告知，避免"界面停在上一轮文字"的错觉
        if (string.IsNullOrWhiteSpace(TurnAnswer))
        {
            yield return new BrookEvent.ToolStarted("log:" + CoreStrings.L(
                "⚠️ 本轮模型没有产出任何回答内容（已重试自动续跑 " + _autoContinues + " 次）。可以继续追问，或换个模型再试。",
                $"⚠️ The model produced no answer this turn (auto-continue retried {_autoContinues}×). Follow up, or switch models and try again.",
                $"⚠️ Model tidak menghasilkan jawaban pada giliran ini (auto-continue diulang {_autoContinues}×). Lanjutkan bertanya atau ganti model."), null);
        }

        // T5.3：脱敏徽标（有插件遥测且确有脱敏时）——数量 / 模型实际看到的最后一条用户文本 / 图片未脱敏提示
        var telemetry = PluginManager?.Registry.GetCapability<IPluginTurnTelemetry>();
        var stats = telemetry?.GetLastTurnStats();
        if (stats is { MaskedCount: > 0 })
        {
            var iconPath = PluginManager?.GetIconPath((telemetry as IHelperPlugin)?.Id ?? "");
            yield return new BrookEvent.MaskingBadge(stats.MaskedCount, stats.MaskedLastUserText,
                stats.ImagesPresent, iconPath);
        }

        if (TurnArtifacts is { HasFiles: true } ta)
        {
            yield return new BrookEvent.ArtifactsReady(ta);   // 有产物才发：宿主在最终回复底部渲染产物卡
        }
        yield return new BrookEvent.TurnCompleted();
        yield return new BrookEvent.Status(BrookRunState.Idle);
        }
        finally
        {
            _turnInProgress = false;   // 异常/取消路径也复位（此前ask_user崩溃曾卡死标志→后续IM回合全部降级）
        }
    }

    private static string? TruncateForPreview(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }
        text = text.Trim();
        return text.Length <= 300 ? text : text[..300] + "…";
    }

    // ───────────────────── 回合收尾门卫：判定"这一轮结束是否真的完成了任务" ─────────────────────

    /// <summary>
    /// 未完成的动作句式："意图副词/第一人称打算 + 动作动词"，只在收尾最后一句里查找。
    /// 例：现在验证…／改用 Python 驱动…／我需要确认…／所以需要提前在配置里加上…
    /// </summary>
    private static readonly Regex PlanTailRegex = new(
        @"(?:(?:接下来(?!你|您)|下一步(?!你|您)|现在|然后|最后|接着|下面|我先|我再|我来|我马上|我将|我要|我需要" +
        @"|需要提前|需要再|需要先)" +
        @"[^。！？!?\n]{0,12}?" +
        @"(?:验证|测试|实测|检查|查看|查一下|确认|排查|定位|对比|改造|改写|写|跑|执行|下载|安装|备份|保存" +
        @"|整理|清理|补充|补上|加上|加|删除|替换|更新|读取|读|看|列|搜|统计|发送|问一下|重试|试一下|试试|试|动手|开始|做)" +
        @"|(?:改用|改成|改为|换成|换用))",   // 换方案本身就是"打算去做"（后面常直接跟名词，不必再要求动词）
        RegexOptions.Compiled);

    /// <summary>明确的完成信号：出现在最后一句里则不再自动续跑（避免把正常收尾误判成未完成）。</summary>
    private static readonly Regex DoneMarkerRegex = new(
        @"(已完成|已修复|已解决|已就位|已就绪|已通过|已验证|已确认|已配置|已写入|已修改|已生成|已创建" +
        @"|已安装|已下载|已备份|已写好|已更新|已清理|已跑通|已交付|全部完成|全部通过|均已|搞定|任务完成" +
        @"|交付完成|验证通过|测试通过|综上|总结|请把|请提供|还需要你|如需|建议你|供你选择|你可以)",
        RegexOptions.Compiled);

    /// <summary>半句结尾字符：话没说完就停了（常见于上游截断或模型退化）。</summary>
    private static readonly char[] HalfSentenceTailChars = ['：', ':', '…', '、', '，', ','];

    /// <summary>句子切分标点（含冒号：结论常以"结论：xxx"给出，冒号后才是真正收尾内容）。</summary>
    private static readonly char[] SentenceSplitChars = ['。', '！', '!', '？', '?', '；', ';', '：', ':', '\n'];

    /// <summary>
    /// 回合收尾判定：返回非 null 表示"这一轮结束并不代表任务完成"，需要自动续跑。
    /// 命中任一：空回答；任务清单仍有未完成项；收尾文字只是"准备做某事"的计划句/半句。
    /// </summary>
    internal static string? DetectIncomplete(string answer, IReadOnlyList<Tools.TodoItem>? todos)
    {
        if (string.IsNullOrWhiteSpace(answer))
        {
            return "empty";   // 空回答：上游截断或模型退化 → 必须重试，不能当成"完成"
        }

        if (todos is { Count: > 0 })
        {
            var open = todos.Count(i => !string.Equals(i.Status, "done", StringComparison.OrdinalIgnoreCase));
            if (open > 0)
            {
                return "todo:" + open;   // 自己列的计划还没做完就想收尾
            }
        }

        return LooksLikePlanTail(answer) ? "plan" : null;
    }

    /// <summary>实例入口：只有本回合动过任务清单时，才把未完成项作为收尾依据（清单跨会话常驻，旧计划不能误判）。</summary>
    private string? DetectIncomplete(string answer) =>
        DetectIncomplete(answer, _todoTouchedThisTurn ? _todoTools?.Items : null);

    /// <summary>
    /// 收尾文字是否只是"我准备去做…"式计划句（且该句不含明确完成信号）。
    /// 只看**最后一句**：完成信号常出现在更早的句子（"已就位。现在验证…"），用全文判断会漏判。
    /// </summary>
    internal static bool LooksLikePlanTail(string answer)
    {
        var text = (answer ?? "").Trim();
        if (text.Length == 0)
        {
            return false;
        }
        var last = text[^1];
        if (last is '？' or '?')
        {
            return false;   // 在反问用户：等回答，不算未完成
        }
        if (HalfSentenceTailChars.Contains(last))
        {
            return true;    // 半句结尾
        }
        var tail = LastSentence(text);
        if (!PlanTailRegex.IsMatch(tail))
        {
            return false;
        }
        return !DoneMarkerRegex.IsMatch(tail);
    }

    // ───────────────────── 收尾语义复核：正则初筛之后的第二道判断 ─────────────────────

    /// <summary>复核提示词的角色名（测试夹具据此识别旁路调用）。</summary>
    internal const string CompletionJudgeMarker = "回合收尾判定器";

    /// <summary>
    /// 只问一件事。补一句判据：面向用户的建议（"现在可以…""接下来你可以…"）算已完成，
    /// 免得把正常收尾又判成"还要做"。
    /// </summary>
    internal static string CompletionJudgePrompt { get; } =
        "你是回合收尾判定器。判断「助手这条回复的结尾」是在宣告接下来还要做某事，还是在汇报已完成 / 给用户建议或提问。" +
        "已完成的工作汇报里常带「现在可以重新测试」「接下来你可以…」这类给用户的建议，这算已完成；" +
        "只有助手自己说它接下来要继续做某事、而这一轮并没有做，才算未完成。" +
        "只输出 DONE（已完成 / 在给建议或提问）或 PLAN（助手自己还要继续做）这一个词，英文大写，不要输出其他内容。";

    /// <summary>复核的输入：回复的末尾 600 字符（收尾判断只看结尾）。</summary>
    internal static string CompletionJudgeInput(string answer)
    {
        var text = (answer ?? "").Trim();
        return "助手这条回复的结尾：\n" + (text.Length > 600 ? text[^600..] : text);
    }

    /// <summary>
    /// 解析复核结论：取**最后一次**出现的 DONE / PLAN（推理模型可能先输出一段 reasoning）。
    /// 中文同义说法同样认（已完成 / 未完成）：提示词是中文，离线评测里有模型直接用中文回答，
    /// 不认的话这批复核全部作废、退回正则结论。两个都没有 → null（无法判定）。
    /// </summary>
    internal static string? ParseCompletionVerdict(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }
        var lastDone = LastIndexOfAny(text, "DONE", "已完成");
        var lastPlan = LastIndexOfAny(text, "PLAN", "未完成");
        if (lastDone < 0 && lastPlan < 0)
        {
            return null;
        }
        return lastDone > lastPlan ? "DONE" : "PLAN";
    }

    private static int LastIndexOfAny(string text, params string[] words) =>
        words.Max(w => text.LastIndexOf(w, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 收尾语义复核：返回 true = 判定已完成（放行）；false = 判定未完成，或复核失败 / 超时 / 无法解析
    /// （兜底沿用正则结论续跑，设计 §14 决策 1）。结论只写运行日志。
    /// </summary>
    private async Task<bool> RecheckCompletionAsync(string answer, CancellationToken cancellationToken)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(CompletionJudgeTimeout);
            var text = await QuickCompleteAsync(CompletionJudgePrompt, CompletionJudgeInput(answer), cts.Token);
            var verdict = ParseCompletionVerdict(text);
            Console.Error.WriteLine(verdict is null
                ? $"[turn] 收尾复核：无法解析（{TruncateForPreview(text) ?? "空"}）→ 按正则结论续跑"
                : $"[turn] 收尾复核：{verdict} → {(verdict == "DONE" ? "放行（正则初筛为计划句）" : "续跑")}");
            return verdict == "DONE";
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Console.Error.WriteLine($"[turn] 收尾复核超时（{CompletionJudgeTimeout.TotalSeconds:F0} 秒）→ 按正则结论续跑");
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.Error.WriteLine($"[turn] 收尾复核失败（{ex.GetType().Name}: {ex.Message}）→ 按正则结论续跑");
            return false;
        }
    }

    /// <summary>取最后一句（按句末标点/换行切分），过长时截取尾部窗口。</summary>
    private static string LastSentence(string text)
    {
        var parts = text.Split(SentenceSplitChars, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var tail = parts.Length > 0 ? parts[^1] : text;
        return tail.Length > 160 ? tail[^160..] : tail;
    }

    /// <summary>续跑指令（发给模型；不写入转写）。</summary>
    private static string AutoContinueNudge(string reason) => reason switch
    {
        "empty" => CoreStrings.L(
            "上一轮你没有输出任何内容。请立刻继续任务：该调用工具就直接调用，做完后给出完整结论；确实需要用户输入时调用 ask_user。",
            "Your previous round produced no output. Continue the task now — call tools as needed, then give the complete result; call ask_user only if user input is truly required.",
            "Ronde sebelumnya tidak menghasilkan keluaran. Lanjutkan tugas sekarang — panggil alat bila perlu lalu berikan hasil lengkap; panggil ask_user hanya bila memang perlu masukan pengguna."),
        var r when r.StartsWith("todo:", StringComparison.Ordinal) => CoreStrings.L(
            "任务清单里还有未完成项。若这些项其实已经做完，请立刻用 todo_write 把状态改为 done 并收尾；若确实没做完，请直接继续执行（调用工具）直到全部完成。",
            "The todo list still has open items. If they are actually finished, mark them done via todo_write and wrap up; if not, continue executing with tools until all are done.",
            "Daftar tugas masih memiliki item terbuka. Jika sebenarnya sudah selesai, tandai done lewat todo_write lalu akhiri; jika belum, lanjutkan dengan alat sampai semua selesai."),
        _ => CoreStrings.L(
            "你上一条消息只是在描述将要做什么，任务并没有完成。请立刻执行它：直接调用工具把这一步做完，不要用叙述代替执行；只有任务真正完成、或确实需要用户决定时才结束回合。",
            "Your last message only described what you were about to do — the task is not finished. Execute it now: call the tools and complete this step instead of narrating. End the turn only when the task is truly done or user input is required.",
            "Pesan terakhirmu hanya menjelaskan apa yang akan dilakukan — tugas belum selesai. Lakukan sekarang: panggil alat dan selesaikan langkah ini. Akhiri giliran hanya bila tugas benar-benar selesai atau perlu masukan pengguna."),
    };

    /// <summary>续跑日志（让用户看到"系统自动接续"，而不是界面莫名其妙卡住）。</summary>
    private static string AutoContinueLogText(string reason, int attempt) => reason switch
    {
        "empty" => CoreStrings.L(
            "⏩ 本轮模型没有输出内容，自动重试",
            "⏩ Empty model output — retrying automatically",
            "⏩ Keluaran model kosong — mencoba ulang otomatis"),
        var r when r.StartsWith("todo:", StringComparison.Ordinal) => CoreStrings.L(
            $"⏩ 任务清单还有 {r["todo:".Length..]} 项未完成，自动继续执行（第 {attempt} 次）",
            $"⏩ {r["todo:".Length..]} todo item(s) still open — continuing automatically (attempt {attempt})",
            $"⏩ {r["todo:".Length..]} item tugas belum selesai — melanjutkan otomatis (percobaan {attempt})"),
        _ => CoreStrings.L(
            $"⏩ 检测到上一轮只有计划没有执行，自动继续（第 {attempt} 次）",
            $"⏩ Last round only planned — continuing automatically (attempt {attempt})",
            $"⏩ Ronde terakhir hanya merencanakan — melanjutkan otomatis (percobaan {attempt})"),
    };

    /// <summary>上下文压缩事件（摘要成功 / 仅裁剪两种措辞）。</summary>
    private static BrookEvent CompactNoticeEvent(
        (int RemovedMessages, long EstimatedTokensBefore, long EstimatedTokensAfter, bool Summarized) r) =>
        new BrookEvent.ToolStarted(r.Summarized
            ? "log:" + CoreStrings.L(
                $"🧹 已自动压缩上下文：早期 {r.RemovedMessages} 条消息浓缩为前情摘要（估算 {r.EstimatedTokensBefore / 1000}K → {r.EstimatedTokensAfter / 1000}K tokens），会话连续性保留",
                $"🧹 Context compacted: {r.RemovedMessages} early messages summarized ({r.EstimatedTokensBefore / 1000}K → {r.EstimatedTokensAfter / 1000}K tokens), continuity kept",
                $"🧹 Konteks dipadatkan: {r.RemovedMessages} pesan awal diringkas ({r.EstimatedTokensBefore / 1000}K → {r.EstimatedTokensAfter / 1000}K token)")
            : "log:" + CoreStrings.L(
                $"🧹 已自动压缩上下文：移除最早 {r.RemovedMessages} 条消息（估算 {r.EstimatedTokensBefore / 1000}K → {r.EstimatedTokensAfter / 1000}K tokens），最近对话保留",
                $"🧹 Context compacted: oldest {r.RemovedMessages} messages dropped ({r.EstimatedTokensBefore / 1000}K → {r.EstimatedTokensAfter / 1000}K tokens), recent turns kept",
                $"🧹 Konteks dipadatkan: {r.RemovedMessages} pesan terlama dibuang ({r.EstimatedTokensBefore / 1000}K → {r.EstimatedTokensAfter / 1000}K token)"), null);

    /// <summary>
    /// 轻量一次性补全（走摘要档模型，不进会话历史）：启动问候语等旁路生成用。
    /// 失败由调用方兜底（问候语等场景静默降级）。
    /// </summary>
    public async Task<string> QuickCompleteAsync(string systemPrompt, string userPrompt,
        CancellationToken cancellationToken = default, bool useMainModel = false)
    {
        // useMainModel：阶段分类等随会话模型的调用走主客户端+当前选中模型
        // （SummarizeModel 配置可能失效，用户选中模型一定有效）；默认仍走摘要档。
        var (model, client) = useMainModel
            ? (CurrentModel, _chatClient)
            : _router.Resolve(ModelRouter.RoleSummarize, _chatClient);
        var response = await client.GetResponseAsync(
        [
            new ChatMessage(ChatRole.System, systemPrompt),
            new ChatMessage(ChatRole.User, userPrompt),
        ], new ChatOptions { ModelId = model }, cancellationToken);
        var text = (response.Text ?? "").Trim();
        // 旁路调用与主回合同走脱敏管线：出口文本必须先还原再消费
        // （阶段标题/阶段摘要/历史压缩摘要都从这里出，未还原会把占位符带进 UI 与落盘文件）
        return PluginManager?.RestoreDisplayText(text) ?? text;
    }

    private ChatClientAgentRunOptions BuildRunOptions() =>
        new(new ChatOptions { ModelId = CurrentModel });

    /// <summary>
    /// 自动压缩上下文：历史估算 token 超过阈值时，从最早端删除完整对话块（以 user 消息为边界，
    /// 不会拆散工具调用配对），被删内容经轻量模型浓缩为「前情摘要」注入历史头部，
    /// 既守住预算又保留会话连续性。触发与结果通过返回值上报。
    /// </summary>
    // 上下文预算：历史内容字符总量上限（≈11 万 token），超出即压缩/截断
    private const int MaxToolResultChars = 60_000;   // 单条工具结果在历史中的保留上限
    private const string SummaryTag = "【前情摘要】（更早的对话已压缩为以下要点）";

    /// <summary>滚动摘要的字符上限（配置项，默认 4,000；原为常量 1,600，会把排在最后的【待办】切掉）。</summary>
    private int SummaryMaxChars => Math.Max(200, _config.Agent.SummaryMaxChars);

    private long ContextBudgetChars => _config.Agent.ContextBudgetChars;

    /// <summary>按内容类型精确计量消息字符数（AIContent.ToString() 对工具调用/结果近乎为空，会严重低估）。</summary>
    private static long CharsOf(ChatMessage m)
    {
        long n = m.Text?.Length ?? 0;
        foreach (var c in m.Contents)
        {
            n += c switch
            {
                TextContent tc => tc.Text?.Length ?? 0,
                FunctionCallContent fc => 240 + JsonSerializer.Serialize(
                    fc.Arguments ?? new Dictionary<string, object?>()).Length,
                FunctionResultContent fr => 120 + (ResultText(fr)?.Length ?? 0),
                _ => 32,
            };
        }
        return n;
    }

    private static bool IsSummaryMessage(ChatMessage m) =>
        m.Role == ChatRole.System && (m.Text ?? "").StartsWith(SummaryTag, StringComparison.Ordinal);

    /// <summary>
    /// 回合入口用：预算裁剪 + 把被裁掉的早期对话摘要化（轻量模型），摘要写入历史头部。
    /// </summary>
    private async Task<(int RemovedMessages, long EstimatedTokensBefore, long EstimatedTokensAfter, bool Summarized)>
        AutoCompactContextAsync(CancellationToken cancellationToken)
    {
        var result = await Task.Run(() => CompactTrim(), cancellationToken);
        if (result.RemovedMessages > 0)
        {
            // 被裁掉的早期对话原文也存档进索引：摘要记结论、档案存原文，信息可寻址恢复
            if (_droppedTranscript is { Length: > 0 } dropped)
            {
                var archived = ArchiveToolResult($"transcript-{result.RemovedMessages}msg", dropped);
                if (archived is not null)
                {
                    AddArchiveIndexEntry($"早期对话提纲(前{result.RemovedMessages}条消息) → {archived}");
                }
            }
            var summarized = await SummarizeDroppedAsync(_droppedTranscript, cancellationToken);
            _stages?.Save();   // 压缩完成后顺手落盘阶段清单（归档目录可能随之产生）
            _droppedTranscript = null;
            InjectSummaryIntoHistory();
            if (summarized)
            {
                try { File.WriteAllText(_sessionSummaryFile, _historySummary); } catch { }
            }
        }
        else
        {
            InjectSummaryIntoHistory();   // 恢复的会话/历史重建后也保证摘要在场
        }
        PersistArchiveIndex();
        return (result.RemovedMessages, result.EstimatedTokensBefore, result.EstimatedTokensAfter, result.RemovedMessages > 0);
    }

    /// <summary>回合结束落盘用：只做预算内裁剪与巨型结果截断（不触发摘要调用）。</summary>
    private (int RemovedMessages, long EstimatedTokensBefore, long EstimatedTokensAfter) CompactTrim()
    {
        (int RemovedMessages, long EstimatedTokensBefore, long EstimatedTokensAfter) result = default;
        try
        {
            var got = _session.TryGetInMemoryChatHistory(out var history, null, null);
            if (!got || history is null || history.Count == 0)
            {
                return result;
            }

            long totalChars = history.Sum(CharsOf);
            long estBefore = totalChars / 2;
            result.EstimatedTokensBefore = estBefore;

            // 1) 头部裁剪：从最早端删完整对话块，直到剩余量落在预算内（或只剩 2 条）
            if (totalChars > ContextBudgetChars)
            {
                long kept = 0;
                var start = history.Count;
                for (var i = history.Count - 1; i >= 0; i--)
                {
                    kept += CharsOf(history[i]);
                    start = i;
                    if (kept >= ContextBudgetChars * 6 / 10 && history[i].Role == ChatRole.User)
                    {
                        break;   // 在 user 边界切，保证配对完整
                    }
                }
                start = Math.Min(start, history.Count - 2);   // 至少保留最近 2 条
                if (start > 0 && IsSummaryMessage(history[0]))
                {
                    start = Math.Max(start, 1);   // 摘要消息永远保留在头部
                }
                if (start > 0)
                {
                    _droppedTranscript = BuildTranscript(history, start);
                    history.RemoveRange(0, start);
                    result.RemovedMessages = start;
                }
            }

            // 2) 保留段内的巨型工具结果截断封顶（FunctionResult.Result 可安全替换，结构不变）
            foreach (var msg in history)
            {
                if (IsSummaryMessage(msg)) continue;
                for (var i = 0; i < msg.Contents.Count; i++)
                {
                    if (msg.Contents[i] is FunctionResultContent frc
                        && ResultText(frc) is { Length: > MaxToolResultChars } txt)
                    {
                        // 保头保尾 + 通用取回办法：这里只有结果文本，不知道原来调用的是哪个工具
                        // （结果开头保留着工具自己的返回头，模型认得出是哪个工具）
                        msg.Contents[i] = WithResult(frc,
                            OutputTruncator.HeadTail(txt, MaxToolResultChars, headRatio: 0.5, errorBoost: true,
                                hint: "；需要中间内容时重新调用原工具并分段——read_file / memory_read 用 offset，run_command 用 tail_lines 或 grep"));
                    }
                }
            }

            // 3) 工具结果老化折叠：N 个用户回合之前的工具输出全文转存工作区存档文件，
            //    历史原位替换为可恢复占位符（附存档路径，模型需要时 read_file 取回）——信息零丢失。
            FoldAgedToolResults(history);

            // 4) 完全相同的大块工具结果去重：同一文件/命令被反复调用时，旧副本替换为对新副本的引用
            DedupeToolResults(history);

            long afterChars = history.Sum(CharsOf);
            result.EstimatedTokensAfter = afterChars / 2;
            _session.SetInMemoryChatHistory(history, null, null);
        }
        catch
        {
            // 压缩失败不影响主流程
        }
        return result;
    }

    private string? _droppedTranscript;
    private int _archiveSeq;   // 本会话工具结果存档文件序号（防同名覆盖）

    /// <summary>
    /// 把"超过 ToolResultAgeTurns 个用户回合"之前的工具结果折叠为占位符：
    /// 原文写入 ContextArchiveDir/&lt;sessionId&gt;/ 存档，历史中保留 工具名+摘要+存档路径。
    /// 折叠不改变消息结构与 CallId 配对（FunctionResultContent 原样替换 Result 文本）。
    /// </summary>
    private void FoldAgedToolResults(List<ChatMessage> history)
    {
        var ageTurns = _config.Agent.ToolResultAgeTurns;
        var keepChars = Math.Max(80, _config.Agent.ToolResultFoldKeepChars);
        if (ageTurns <= 0 || history.Count < 4)
        {
            return;
        }

        // 老化边界：从末尾数第 N 条带正文的 user 消息（审批续跑的 User 消息无正文，不计回合）。
        // 边界之前的消息即 N 个用户回合之前的旧内容。
        var boundary = -1;
        var seen = 0;
        for (var i = history.Count - 1; i >= 0; i--)
        {
            if (history[i].Role == ChatRole.User && !string.IsNullOrWhiteSpace(history[i].Text) && ++seen >= ageTurns)
            {
                boundary = i;
                break;
            }
        }
        if (boundary <= 0)
        {
            return;
        }

        // callId → 工具名：占位符中注明是哪个工具的结果（与 ToolCompleted 事件同一映射思路）
        var callNames = new Dictionary<string, string>(StringComparer.Ordinal);
        // callId → 参数：档案索引条目要写出"读的是哪个文件 / 跑的哪条命令"（doc/Capability/01 §5.4）
        var callArgs = new Dictionary<string, IDictionary<string, object?>?>(StringComparer.Ordinal);
        foreach (var m in history)
        {
            foreach (var c in m.Contents)
            {
                if (c is FunctionCallContent fc && !string.IsNullOrEmpty(fc.CallId))
                {
                    callNames.TryAdd(fc.CallId, fc.Name);
                    callArgs.TryAdd(fc.CallId, fc.Arguments);
                }
            }
        }

        for (var i = 0; i < boundary; i++)
        {
            var msg = history[i];
            if (IsSummaryMessage(msg)) continue;
            for (var j = 0; j < msg.Contents.Count; j++)
            {
                if (msg.Contents[j] is FunctionResultContent frc
                    && IsFoldable(frc, callNames.GetValueOrDefault(frc.CallId ?? ""), keepChars))
                {
                    var txt = ResultText(frc)!;
                    var archived = ArchiveToolResult(frc.CallId ?? $"c{i}-{j}", txt);
                    if (archived is null)
                    {
                        continue;   // 存档失败则保留原文（宁可多耗 token 不丢信息）
                    }
                    callNames.TryGetValue(frc.CallId ?? "", out var tool);
                    callArgs.TryGetValue(frc.CallId ?? "", out var args);
                    var preview = txt[..keepChars].Replace("\r", " ").Replace("\n", " ").Trim();
                    msg.Contents[j] = WithResult(frc,
                        $"[{tool ?? "工具"} 结果已折叠（原 {txt.Length:N0} 字符）｜摘要：{preview}…｜" +
                        $"完整内容已存档至 {archived}，需要原文时用 read_file 恢复]");
                    AddArchiveIndexEntry($"{DescribeCallTarget(tool ?? "工具", args)} 结果({txt.Length:N0}字) → {archived}");
                }
            }
        }
    }

    /// <summary>
    /// 这条工具结果要不要折叠：超过阈值、不是报错、不是用户的原话（ask_user 的回答不折叠）、
    /// 也不是折叠占位符——占位符自带 keepChars 字符的预览，阈值调小时它自己也会超阈值，
    /// 不排除的话每轮压缩都会把占位符再"折叠"一次（存档与索引条目成倍增长）。
    /// </summary>
    internal static bool IsFoldable(FunctionResultContent frc, string? tool, int keepChars) =>
        frc.Exception is null && tool != "ask_user"
        && ResultText(frc) is { } txt
        && txt.Length > keepChars * 2
        && !IsFoldPlaceholder(txt);

    /// <summary>折叠占位符（<see cref="FoldAgedToolResults"/> 写入的形态）的识别。</summary>
    internal static bool IsFoldPlaceholder(string text) =>
        text.StartsWith('[')
        && text.Contains(" 结果已折叠（原 ", StringComparison.Ordinal)
        && text.EndsWith("，需要原文时用 read_file 恢复]", StringComparison.Ordinal);

    /// <summary>
    /// 大块重复工具结果去重：从最新往最旧扫描，结果文本完全相同的旧副本替换为指向新副本的短引用。
    /// 常见于同一文件被多次 read_file、同一命令重复执行——内容零变化时旧副本是纯浪费。
    /// </summary>
    private void DedupeToolResults(List<ChatMessage> history)
    {
        var seen = new Dictionary<string, string>(StringComparer.Ordinal);   // 结果文本 → 较新副本的 callId
        for (var i = history.Count - 1; i >= 0; i--)
        {
            var msg = history[i];
            if (IsSummaryMessage(msg)) continue;
            for (var j = 0; j < msg.Contents.Count; j++)
            {
                if (msg.Contents[j] is FunctionResultContent frc
                    && frc.Exception is null
                    && ResultText(frc) is { Length: > 160 } txt
                    && txt.Length > Math.Max(80, _config.Agent.ToolResultFoldKeepChars) * 2
                    && !IsFoldPlaceholder(txt))
                {
                    if (seen.TryGetValue(txt, out var newerCallId))
                    {
                        msg.Contents[j] = WithResult(frc,
                            $"[结果与较新一次调用（{newerCallId}）完全相同，已去重]");
                    }
                    else
                    {
                        seen[txt] = frc.CallId ?? "?";
                    }
                }
            }
        }
    }

    /// <summary>登记一条档案索引（折叠的工具结果 / 被裁对话原文 → 存档路径），总量封顶最近 60 条。</summary>
    private void AddArchiveIndexEntry(string entry)
    {
        _archiveIndex.Add("- " + entry);
        if (_archiveIndex.Count > 60)
        {
            _archiveIndex.RemoveRange(0, _archiveIndex.Count - 60);
        }
    }

    /// <summary>从索引文件恢复档案索引（每行一条 "- ..." 条目）。</summary>
    private void LoadArchiveIndex()
    {
        _archiveIndex.Clear();
        try
        {
            if (!string.IsNullOrEmpty(_sessionIndexFile) && File.Exists(_sessionIndexFile))
            {
                _archiveIndex.AddRange(ParseArchiveIndex(File.ReadAllLines(_sessionIndexFile)));
            }
        }
        catch { }
    }

    /// <summary>档案索引文件解析：每行一条"- …"条目；不是这个形态的行忽略（新旧格式的条目都是字符串行）。</summary>
    internal static List<string> ParseArchiveIndex(IEnumerable<string> lines) =>
        lines.Where(l => l.StartsWith("- ", StringComparison.Ordinal)).ToList();

    /// <summary>档案索引落盘（条目少，直接全量覆写）。空索引不建文件；已存在的空文件顺手清理。</summary>
    private void PersistArchiveIndex()
    {
        try
        {
            if (string.IsNullOrEmpty(_sessionIndexFile))
            {
                return;
            }
            if (_archiveIndex.Count == 0)
            {
                if (File.Exists(_sessionIndexFile))
                {
                    File.Delete(_sessionIndexFile);   // 无档案条目：删除残留的 0 字节索引
                }
                return;
            }
            File.WriteAllText(_sessionIndexFile, string.Join('\n', _archiveIndex));
        }
        catch { }
    }

    /// <summary>把工具结果原文写入工作区存档目录，返回相对工作区根目录的路径（失败返回 null）。</summary>
    private string? ArchiveToolResult(string callId, string content)
    {
        try
        {
            var relDir = Path.Combine(_config.Agent.ContextArchiveDir, _sessionId);
            var dir = Path.Combine(_workspace.Root, relDir);
            Directory.CreateDirectory(dir);
            var safe = new string((callId ?? "call").Select(ch =>
                char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '-').ToArray());
            if (safe.Length > 40)
            {
                safe = safe[..40];
            }
            var name = $"{_archiveSeq++:D3}-{safe}-{Guid.NewGuid().ToString("N")[..4]}.txt";
            File.WriteAllText(Path.Combine(dir, name), content);
            return Path.Combine(relDir, name).Replace('\\', '/');
        }
        catch
        {
            return null;
        }
    }

    // 提纲保真上限（doc/Capability/01 §5.3）：用户原文 400 → 4,000，助手 2,000，调用参数 500，工具结果 400；
    // 总长从"只留末尾 24K"改为"头尾各半、共 48K"——开头是用户最初的目标，结尾是最近的状态，两头都不能先丢
    internal const int TranscriptUserMaxChars = 4_000;
    internal const int TranscriptAssistantMaxChars = 2_000;
    internal const int TranscriptCallArgsMaxChars = 500;
    internal const int TranscriptResultMaxChars = 400;
    internal const int TranscriptHalfChars = 24_000;

    /// <summary>
    /// 把将被裁掉的消息压成提纲（供摘要器浓缩，同时存档）。是有损的：逐字原文在 transcript.jsonl。
    /// 以消息为粒度从头尾各累加到一半，不从一条消息中间切开；结果只取决于输入。
    /// </summary>
    internal static string BuildTranscript(IList<ChatMessage> history, int count)
    {
        var n = Math.Min(count, history.Count);
        if (n <= 0)
        {
            return "";
        }
        var lines = new string[n];
        long total = 0;
        for (var i = 0; i < n; i++)
        {
            lines[i] = MessageOutline(history[i]) + "\n";
            total += lines[i].Length;
        }
        if (total <= 2L * TranscriptHalfChars)
        {
            return string.Concat(lines);
        }
        if (n == 1)
        {
            return ClipToLineBoundary(lines[0], 2 * TranscriptHalfChars);
        }

        var headEnd = 0;
        long used = 0;
        while (headEnd < n && used + lines[headEnd].Length <= TranscriptHalfChars)
        {
            used += lines[headEnd].Length;
            headEnd++;
        }
        var tailStart = n;
        used = 0;
        while (tailStart > headEnd && used + lines[tailStart - 1].Length <= TranscriptHalfChars)
        {
            used += lines[tailStart - 1].Length;
            tailStart--;
        }
        // 第一条 / 最后一条消息自身就超过一半：行内截断后保留，不让开头或结尾整条消失
        if (headEnd == 0)
        {
            headEnd = 1;
            lines[0] = ClipToLineBoundary(lines[0], TranscriptHalfChars) + "\n";
        }
        if (tailStart == n)
        {
            tailStart = n - 1;
            lines[n - 1] = ClipToLineBoundary(lines[n - 1], TranscriptHalfChars) + "\n";
        }

        var sb = new System.Text.StringBuilder();
        for (var i = 0; i < headEnd; i++)
        {
            sb.Append(lines[i]);
        }
        if (tailStart > headEnd)
        {
            sb.Append($"…（中间 {tailStart - headEnd} 条消息的提纲略）\n");
        }
        for (var i = tailStart; i < n; i++)
        {
            sb.Append(lines[i]);
        }
        return sb.ToString();
    }

    /// <summary>一条消息的提纲行：角色 + 各内容块的截断预览。</summary>
    private static string MessageOutline(ChatMessage m)
    {
        var role = m.Role == ChatRole.User ? "用户" : m.Role == ChatRole.Assistant ? "助手" : m.Role == ChatRole.Tool ? "工具" : "系统";
        var textMax = m.Role == ChatRole.User ? TranscriptUserMaxChars : TranscriptAssistantMaxChars;
        var sb = new System.Text.StringBuilder($"[{role}] ");
        foreach (var c in m.Contents)
        {
            switch (c)
            {
                case TextContent tc when !string.IsNullOrWhiteSpace(tc.Text):
                    sb.Append(Preview(tc.Text, textMax));
                    break;
                case FunctionCallContent fc:
                    sb.Append($"调用 {fc.Name}(")
                      .Append(Preview(JsonSerializer.Serialize(fc.Arguments ?? new Dictionary<string, object?>()), TranscriptCallArgsMaxChars))
                      .Append(')');
                    break;
                case FunctionResultContent fr:
                    sb.Append("结果:")
                      .Append(Preview(ResultText(fr) ?? "", TranscriptResultMaxChars));
                    break;
            }
        }
        return sb.ToString();

        static string Preview(string? text, int max) =>
            string.IsNullOrWhiteSpace(text) ? "" : (text.Length > max ? text[..max] + "…" : text);
    }

    /// <summary>
    /// 工具结果的文本形态。MAF 交给会话历史的消息经过 JSON 往返，<see cref="FunctionResultContent.Result"/>
    /// 在这里是 <see cref="JsonElement"/>（字符串结果也是，ValueKind=String）：
    /// 只认 string 的判断会全部落空——工具结果老化折叠、巨型结果封顶、重复结果去重自 1.0.143 上线起从未生效
    /// （生产工作区 26 个存档全是对话提纲，没有一个是折叠的工具结果）。
    /// </summary>
    internal static string? ResultText(FunctionResultContent fr)
    {
        switch (fr.Result)
        {
            case null:
                return null;
            case string s:
                return s;
            case JsonElement { ValueKind: JsonValueKind.String } e:
                return e.GetString();
            case JsonElement e:
                return e.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
                    ? null
                    : e.GetRawText();
            default:
                return JsonSerializer.Serialize(fr.Result);
        }
    }

    /// <summary>替换工具结果文本，保持 Result 的运行时类型不变（原值是 JsonElement 就仍写 JsonElement）。</summary>
    internal static FunctionResultContent WithResult(FunctionResultContent fr, string text) =>
        new(fr.CallId, fr.Result is JsonElement ? JsonSerializer.SerializeToElement(text) : text);

    /// <summary>
    /// 档案索引条目里的"这次调用操作的是什么"（doc/Capability/01 §5.4）：读的是哪个文件、跑的哪条命令。
    /// 取不到对应参数时只给工具名。
    /// </summary>
    internal static string DescribeCallTarget(string tool, IDictionary<string, object?>? arguments)
    {
        string? Arg(string name) => arguments is not null
                                    && arguments.TryGetValue(name, out var v) && v is not null ? v.ToString() : null;
        var target = tool switch
        {
            "read_file" or "write_file" or "append_file" or "list_dir" => Arg("path"),
            "load_skill" => Arg("name"),
            "memory_read" or "memory_write" or "memory_append" => Arg("filename"),
            "run_command" => Arg("command") is { } command
                ? (command.Length > 80 ? command[..80] + "…" : command)
                : null,
            "mcp_call" => Arg("tool"),
            "delegate_task" => Arg("task") is { } task ? (task.Length > 80 ? task[..80] + "…" : task) : null,
            _ => null,
        };
        return target is null ? tool : $"{tool}({target.Replace('\n', ' ').Replace('\r', ' ')})";
    }

    /// <summary>用轻量模型把被裁掉的对话浓缩进滚动摘要；失败时保留旧摘要（不影响主流程）。</summary>
    private async Task<bool> SummarizeDroppedAsync(string? transcript, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(transcript))
        {
            return false;
        }
        try
        {
            var (model, client) = _router.Resolve(ModelRouter.RoleSummarize, _chatClient);
            var prev = string.IsNullOrWhiteSpace(_historySummary) ? "（无）" : _historySummary;
            // 摘要是旁路调用：给独立超时上限，供应商卡住时不让回合/保存一起挂住
            using var summaryCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            summaryCts.CancelAfter(TimeSpan.FromSeconds(60));
            var response = await client.GetResponseAsync(
            [
                new ChatMessage(ChatRole.System, "你是对话摘要器。把「已有摘要」与「新裁掉的对话」合并为一份连贯的滚动摘要，供助手延续工作。" +
                    "必须保留：未完成/待办事项、用户的目标与偏好、关键事实与决定、已完成的工作与产出位置。" +
                    // 【待办】排最前：万一摘要超长被裁，最先不能丢的是它
                    "按短标签组织输出，顺序固定为：【待办】【目标】【关键事实与决定】【产物与位置】（无内容的部分省略）。" +
                    $"直接输出摘要正文，不超过 {SummaryMaxChars / 2} 字，不要评论。"),
                new ChatMessage(ChatRole.User, $"=== 已有摘要 ===\n{prev}\n\n=== 新裁掉的对话 ===\n{transcript}\n\n请输出合并后的滚动摘要。"),
            ], cancellationToken: summaryCts.Token);
            var text = response.Text ?? "";
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }
            // 按行裁剪（不再从尾部硬截）：超长时丢的是整行，且【待办】已在最前面
            _historySummary = ClipToLineBoundary(text.Trim(), SummaryMaxChars);
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;   // 摘要调用超时（回合本身没被取消）：按摘要失败处理，裁剪结果照常生效
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;   // 摘要失败不影响裁剪结果
        }
    }

    /// <summary>
    /// 按行裁剪到上限（滚动摘要用）：不把最后一行从中间切断，也不切开代理对；
    /// 只有第一行自身就超长时才在行内截断并标"…"。
    /// </summary>
    internal static string ClipToLineBoundary(string text, int maxChars)
    {
        if (text.Length <= maxChars)
        {
            return text;
        }
        var cut = text.LastIndexOf('\n', maxChars - 1);
        if (cut <= 0)
        {
            cut = maxChars;
            if (cut > 0 && cut < text.Length && char.IsHighSurrogate(text[cut - 1]))
            {
                cut--;
            }
            return text[..cut] + "…";
        }
        return text[..cut].TrimEnd('\r');
    }

    /// <summary>
    /// worker 会话压缩摘要（doc/Team/01 §7.5）：轻量模型、60s 超时，返回浓缩文本；
    /// 失败返回 null，由 WorkerSessionCompactor 跳过压缩。
    /// </summary>
    public async Task<string?> SummarizeWorkerTextAsync(string text, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }
        try
        {
            var (_, client) = _router.Resolve(ModelRouter.RoleSummarize, _chatClient);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(60));
            var response = await client.GetResponseAsync(
            [
                new ChatMessage(ChatRole.System,
                    "你是工作记录摘要器。把子代理的工作记录浓缩为要点摘要，供其延续后续任务。" +
                    "必须保留：任务目标、关键事实与结论、产出文件位置、未完成/待办事项。" +
                    "直接输出摘要正文，不超过 400 字，不要评论。"),
                new ChatMessage(ChatRole.User, text),
            ], cancellationToken: cts.Token);
            var result = response.Text ?? "";
            return string.IsNullOrWhiteSpace(result) ? null : result.Trim();
        }
        catch
        {
            return null;   // 摘要失败不影响 worker 主流程
        }
    }

    // ───────────────────────── 阶段摘要：话题边界 → 分阶段注入 ─────────────────────────
    private const int StageTitleMaxChars = 30;
    private const int StageAccumMaxChars = 6_000;

    /// <summary>
    /// 每回合的用户消息做话题边界判定（A·启发式：SummarizeModel 微调用）：
    /// 新话题 → 关闭当前阶段（浓缩素材为摘要）→ 开新阶段；同一话题 → 素材继续积累。
    /// 分类/摘要任何一步失败都静默降级为"同阶段"，绝不阻塞回合。
    /// </summary>
    /// <summary>会话阶段清单（宿主阶段导航用；未初始化时为空）。</summary>
    public IReadOnlyList<SessionStage> SessionStages => _stages?.Stages ?? [];

    private async Task<BrookEvent.StageStarted?> TrackStageAsync(string userText, CancellationToken cancellationToken)
    {
        BrookEvent.StageStarted? evt = null;
        try
        {
            var snippet = userText.Trim();
            if (_stages is null || string.IsNullOrWhiteSpace(snippet))
            {
                return null;
            }
            snippet = snippet.Length > 240 ? snippet[..240] : snippet;
            var hint = snippet.Length > 40 ? snippet[..40] : snippet;
            var cur = _stages.Current;
            if (cur is null)
            {
                var st = _stages.OpenNew(ShortTitle(snippet), hint);   // 首个阶段：用消息开头当标题
                evt = new BrookEvent.StageStarted(st.Id, st.Title, st.StartHint);
            }
            else
            {
                var verdict = await QuickCompleteAsync(
                    "你是话题边界判定器。判断「用户新消息」是否开启了一个与「当前阶段」不同的新话题阶段。" +
                    "同一目标的追问、补充、修正、报错修复视为同阶段；切换到无关任务/领域视为新阶段。" +
                    "只输出 JSON：{\"new\":false} 或 {\"new\":true,\"title\":\"≤20字的新阶段短标题\"}，不要输出其他内容。",
                    $"当前阶段标题：{cur.Title}\n用户新消息：{snippet}", cancellationToken, useMainModel: true);
                var (isNew, title) = ParseStageVerdict(verdict);
                if (isNew)
                {
                    var summary = await SummarizeStageAsync(_stageAccum.ToString(), cancellationToken);
                    _stages.CloseCurrent(summary);
                    _stageAccum.Clear();
                    var st = _stages.OpenNew(string.IsNullOrWhiteSpace(title) ? ShortTitle(snippet) : title.Trim(), hint);
                    evt = new BrookEvent.StageStarted(st.Id, st.Title, st.StartHint);
                }
            }
            _stageAccum.Append($"[用户] {snippet}\n");
            if (_stageAccum.Length > StageAccumMaxChars)
            {
                // 只保留尾部素材（本阶段内越靠近现在的内容摘要价值越高）
                _stageAccum.Remove(0, _stageAccum.Length - StageAccumMaxChars / 2);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 静默：阶段追踪失败不影响回合
        }
        return evt;
    }

    private static string ShortTitle(string text)
    {
        var t = text.Trim().Replace('\n', ' ');
        return t.Length > StageTitleMaxChars ? t[..StageTitleMaxChars] + "…" : t;
    }

    /// <summary>解析分类器 JSON 回复；解析失败按"同阶段"处理。</summary>
    private static (bool IsNew, string? Title) ParseStageVerdict(string? verdict)
    {
        if (string.IsNullOrWhiteSpace(verdict))
        {
            return (false, null);
        }
        try
        {
            var start = verdict.IndexOf('{');
            var end = verdict.LastIndexOf('}');
            if (start < 0 || end <= start)
            {
                return (false, null);
            }
            using var doc = JsonDocument.Parse(verdict[start..(end + 1)]);
            var root = doc.RootElement;
            var isNew = root.TryGetProperty("new", out var nv) && nv.ValueKind == JsonValueKind.True;
            var title = root.TryGetProperty("title", out var tv) ? tv.GetString() : null;
            return (isNew, title);
        }
        catch
        {
            return (false, null);
        }
    }

    /// <summary>关闭阶段时把积累的素材浓缩为 ≤80 字阶段摘要；失败时退化为素材首部截断。</summary>
    private async Task<string> SummarizeStageAsync(string material, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(material))
        {
            return "（无记录）";
        }
        try
        {
            var text = await QuickCompleteAsync(
                "你是阶段摘要器。把「本阶段的对话素材」浓缩为一句阶段结论摘要（≤80字），" +
                "必须保留：用户目标、关键决定、产出位置、未完成事项。直接输出摘要正文，不要评论。",
                material, cancellationToken, useMainModel: true);
            if (!string.IsNullOrWhiteSpace(text))
            {
                return text.Trim().Length > 120 ? text.Trim()[..120] : text.Trim();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
        var fallback = material.Replace('\n', ' ').Trim();
        return fallback.Length > 80 ? fallback[..80] + "…" : fallback;
    }

    /// <summary>把滚动摘要（含历史档案索引）作为 System 消息注入/更新到历史头部（存在则原位替换，不存在则插入）。</summary>
    private void InjectSummaryIntoHistory()
    {
        try
        {
            var hasSummary = !string.IsNullOrWhiteSpace(_historySummary);
            var hasStages = _stages?.Closed.Count > 0;
            if (!hasSummary && _archiveIndex.Count == 0 && !hasStages)
            {
                return;
            }
            if (!_session.TryGetInMemoryChatHistory(out var history, null, null) || history is null)
            {
                return;
            }
            var sb = new System.Text.StringBuilder(SummaryTag);
            if (hasSummary)
            {
                sb.Append('\n').Append(_historySummary);
            }
            var closedStages = _stages?.Closed;
            if (closedStages is { Count: > 0 })
            {
                sb.Append("\n\n【阶段摘要】（按话题边界划分的已完成阶段概要，细节需要时用 read_file 查档案索引取回原文）\n");
                foreach (var s in closedStages)
                {
                    sb.Append($"- 阶段{s.Id}「{s.Title}」：{s.Summary}\n");
                }
            }
            if (_archiveIndex.Count > 0)
            {
                sb.Append("\n\n【历史档案索引】（早期工具结果与对话提纲已存档为文件，需要细节时用 read_file 按路径取回）\n")
                  .Append(string.Join('\n', _archiveIndex));
            }
            var text = sb.ToString();
            if (history.Count > 0 && IsSummaryMessage(history[0]))
            {
                history[0] = new ChatMessage(ChatRole.System, text);
            }
            else
            {
                history.Insert(0, new ChatMessage(ChatRole.System, text));
            }
            _session.SetInMemoryChatHistory(history, null, null);
        }
        catch
        {
            // 注入失败不影响主流程
        }
    }

    /// <summary>
    /// 清理历史中的多模态上下文注记（"[系统上下文·不计入回复]" 开头的 System 消息）。
    /// 该注记描述的是"当前已选媒体模型"这一易变状态，每轮都会随新消息重发一条；
    /// 旧副本留在历史中只会徒耗 token 且信息过期，这里统一移除（本回合的新注记随后随用户消息进入历史）。
    /// </summary>
    private static void DedupeMediaContextNotes(AgentSession session)
    {
        try
        {
            if (!session.TryGetInMemoryChatHistory(out var history, null, null) || history is null)
            {
                return;
            }
            var removed = 0;
            for (var i = history.Count - 1; i >= 0; i--)
            {
                if (history[i].Role == ChatRole.System
                    && (history[i].Text ?? "").StartsWith("[系统上下文·不计入回复]", StringComparison.Ordinal))
                {
                    history.RemoveAt(i);
                    removed++;
                }
            }
            if (removed > 0)
            {
                session.SetInMemoryChatHistory(history, null, null);
            }
        }
        catch { }
    }

    /// <summary>
    /// 清理会话历史里没有对应响应的审批请求。
    /// 回合在审批等待/流式中途被打断时，请求已入历史但响应尚未生成；
    /// 残留会让 MAF 在续跑时抛 "no matching ToolApprovalResponseContent"。
    /// 处理方式：直接移除孤儿请求（模型只会少看到一个被中断的调用）。
    /// </summary>
    private static void SanitizeOrphanApprovals(AgentSession session)
    {
        try
        {
            if (!session.TryGetInMemoryChatHistory(out var history, null, null) || history is null)
            {
                return;
            }
            var answered = new HashSet<string>(StringComparer.Ordinal);
            foreach (var msg in history)
            {
                foreach (var content in msg.Contents)
                {
                    if (content is ToolApprovalResponseContent { ToolCall.CallId: { } rid } && !string.IsNullOrEmpty(rid))
                    {
                        answered.Add(rid);
                    }
                }
            }
            var removed = 0;
            foreach (var msg in history)
            {
                for (var i = msg.Contents.Count - 1; i >= 0; i--)
                {
                    if (msg.Contents[i] is ToolApprovalRequestContent { ToolCall.CallId: { } cid }
                        && !string.IsNullOrEmpty(cid)
                        && !answered.Contains(cid))
                    {
                        msg.Contents.RemoveAt(i);
                        removed++;
                    }
                }
            }
            if (removed > 0)
            {
                session.SetInMemoryChatHistory(history, null, null);
            }
        }
        catch
        {
            // 清理失败不阻塞主流程：失败时 MAF 会给出原始错误，可再行排查
        }
    }

    private async Task SaveSessionCoreAsync()
    {
        try
        {
            ReconcileTranscript();   // 转写先落盘：显示历史比上下文快照更珍贵，序列化失败也不丢
            SanitizeOrphanApprovals(_session);
            Infrastructure.ToolCallHistoryRepair.Repair(_session);
            CompactTrim();
            PersistArchiveIndex();   // 本次裁剪/折叠若产生新索引条目，随会话一并落盘
            _stages?.Save();         // 阶段清单随会话落盘
            var serialized = await _agent.SerializeSessionAsync(_session);
            if (_persistence is { IsVersioned: true })
            {
                // versioned 工作区（IM 试点）：快照经 CURRENT 提交单元推进（CAS），不再直写 session.json
                await _persistence.CommitSnapshotAsync(_sessionId, serialized.GetRawText());
                _sessions.Touch(_sessionId);
                return;
            }
            var dir = Path.GetDirectoryName(_sessionFile);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);   // 目录缺失（索引/目录不同步）时自愈
            }
            File.WriteAllText(_sessionFile, serialized.GetRawText());
            _sessions.Touch(_sessionId);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"会话保存失败：{ex.Message}", ex);
        }
    }

    private static async Task<AgentSession> LoadOrCreateSessionAsync(AIAgent agent, string sessionFile, Action<string> log)
    {
        if (File.Exists(sessionFile))
        {
            try
            {
                var json = JsonDocument.Parse(File.ReadAllText(sessionFile)).RootElement;
                log(CoreStrings.L("已从存档恢复上次会话。", "Session restored from archive.", "Sesi dipulihkan dari arsip."));
                var restored = await agent.DeserializeSessionAsync(json);
                SanitizeOrphanApprovals(restored);
                Infrastructure.ToolCallHistoryRepair.Repair(restored);
                return restored;
            }
            catch (Exception ex)
            {
                log(CoreStrings.L($"会话存档无法恢复（{ex.Message}），已开启新会话。",
                    $"Session archive unusable ({ex.Message}); started a new session.",
                    $"Arsip sesi tidak dapat dipulihkan ({ex.Message}); sesi baru dimulai."));
            }
        }
        return await agent.CreateSessionAsync();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var connection in _mcpConnections)
        {
            await connection.DisposeAsync();
        }
    }

    /// <summary>无宿主交互时的默认实现：拒绝审批、回答“未接入交互”。仅用于测试。</summary>
    private sealed class NullInteraction : IBrookInteraction
    {
        public Task<ApprovalDecision> GetApprovalAsync(string toolName, string? argumentsJson, CancellationToken cancellationToken = default) =>
            Task.FromResult(ApprovalDecision.Reject("当前运行模式未接入交互界面"));

        public Task<string> AskUserAsync(string question, string? choices, CancellationToken cancellationToken = default) =>
            Task.FromResult("（当前运行模式未接入交互界面，请以最合理的方式自行继续）");
    }
}
