using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace AgentBrook.Helper.Support;

/// <summary>主题设置值（持久化于 settings.json 的 UiTheme 字段）：跟随系统 / 深色 / 浅色。</summary>
internal static class ThemeSetting
{
    public const string System = "system";
    public const string Dark = "dark";
    public const string Light = "light";

    /// <summary>缺省值＝深色：与加入主题功能之前的界面一致，旧配置文件没有该字段时也落在这里。</summary>
    public const string Default = Dark;

    public static bool IsValid(string? value) => value is System or Dark or Light;

    public static string Normalize(string? value) => IsValid(value) ? value! : Default;
}

/// <summary>
/// 语义色令牌：界面里的每一处颜色都对应一个令牌，深/浅两套取值见 UiTheme.Palette。
/// 深色值即原有硬编码色值（原样保留），浅色值为新配色。
/// </summary>
public enum ThemeToken
{
        // ── 背景与区块 ──
        BgWindow,
        BgWindowAbout,
        BgWindowA2a,
        BgA2aCenter,
        BgSidebar,
        BgA2aPanel,
        BgBar,
        BgCard,
        BgA2aBar,
        BgCardHilite,
        BgCardInteraction,
        BgInputCard,
        BgField,
        BgGhostButton,
        BgMediaCard,
        BgMediaOpen,
        BgMediaButton,
        BgAssistantBubble,
        BgUserBubble,
        BgControl,
        BgChip,
        BgHover,
        BgHoverIcon,
        BgHoverStrong,
        BgHoverA2a,
        BgGhostHover,
        BgPressedGhost,
        BgNavChecked,
        BgNavHover,
        BgAmberHover,
        BgDanger,
        BgVoiceOverlay,
        BgErrorBubble,
        BgErrorBox,
        BgToast,
        BgMenuSelected,
        BgMenuHover,
        BgNotice,
        // ── 线条与描边 ──
        Line,
        LineThematic,
        LineA2a,
        LineA2aBar,
        LineCard,
        LineMenu,
        LineHoverCard,
        LineControl,
        LineHilite,
        LineDanger,
        LineAmber,
        LineQuote,
        // ── 文字 ──
        TextTitle,
        TextMain,
        TextMainAlt,
        TextNearMain,
        TextStrong,
        TextBody,
        TextBodyAlt,
        TextListItem,
        TextPeerName,
        TextTableHead,
        TextOption,
        TextChoice,
        TextSecondary,
        TextTertiary,
        TextFaint,
        TextFaintA2a,
        TextFaintBlue,
        TextFaintDim,
        TextMutedBlue,
        TextDone,
        TextMuted,
        TextMessage,
        TextHoverCard,
        TextIconA2a,
        TextWhite,
        TextErrorBubble,
        // ── 代码块 ──
        CodeBg,
        CodeText,
        InlineCode,
        // ── 强调色 ──
        Accent,
        AccentHover,
        AccentPressed,
        AccentPlugin,
        AccentFill,
        AccentText,
        AccentTextSoft,
        AccentTextPale,
        LinkText,
        LinkTextSoft,
        LinkTextHover,
        TtsBar,
        DotHover,
        DotActive,
        DotDim,
        Update,
        UpdateHover,
        UpdatePressed,
        SendBg,
        SendBgHover,
        SendBgPressed,
        SendIcon,
        IconOnLight,
        OnAccent,
        // ── 状态色 ──
        Green,
        GreenTextIm,
        GreenTextPlugin,
        GreenTextSoft,
        DotOk,
        DotOkIm,
        Red,
        RedText,
        RedTextIm,
        RedTextSoft,
        RedTextPale,
        RedTextDanger,
        RedDot,
        Amber,
        AmberBrightText,
        AmberText,
        AmberTextIm,
        AmberTextIm2,
        DotWarning,
        Purple,
        Cyan,
        GrayStatus,
        // ── 消耗速率刻度（模型单价：下拉行内小条 / 悬浮信息卡） ──
        CostGreen,
        CostYellow,
        CostOrange,
        CostRed,
        CostPurple,
        CostTrack,
        // ── 桌面浮动气泡（品牌元素，两套相同） ──
        BubbleTop,
        BubbleAmberTop,
        Orange,
        BubbleRecTop,
        RedRecording,
        RedRecordingDark,
        BubbleTrack,
        BubbleRing,
        BubbleWorkOverlay,
        BubbleWave,
        PeerMoreBg,
        EyeWaiting,
        RobotChip,
}

/// <summary>
/// 界面主题资源层（深色 / 浅色，支持运行时热切换）。
/// <para>机制：每个令牌对应一个进程内共享的 <see cref="SolidColorBrush"/>——C# 侧用 <see cref="B"/> 取同一个实例，
/// XAML 侧用 {DynamicResource AbBrush.令牌名} 取到同一个实例；切换主题时只原地改这些画刷的颜色，
/// 所有已渲染的控件（含运行时动态构建的聊天卡片、设置页列表）由渲染器自动重绘，无需重建界面树。</para>
/// <para>内置 Fluent 控件（文本框、下拉、滚动条、菜单等）随 <see cref="Application.RequestedThemeVariant"/> 自动换肤。</para>
/// </summary>
internal static class UiTheme
{
    /// <summary>XAML 取画刷的资源键前缀：<c>{DynamicResource AbBrush.TextMain}</c>。</summary>
    public const string BrushKeyPrefix = "AbBrush.";
    /// <summary>XAML 取颜色值（渐变色等非画刷属性）的资源键前缀：<c>{DynamicResource AbColor.BubbleTop}</c>。</summary>
    public const string ColorKeyPrefix = "AbColor.";
    /// <summary>下拉弹层阴影的资源键（BoxShadows 是值类型，切换主题时整体替换）。</summary>
    public const string ShadowPopupKey = "AbShadow.Popup";

    /// <summary>两套色板：令牌 →（深色，浅色）。改配色只改这张表。</summary>
    private static readonly Dictionary<ThemeToken, (string Dark, string Light)> Palette = new()
    {
            // ── 背景与区块 ──
            [ThemeToken.BgWindow         ] = ("#1f1f1f", "#f4f4f6"),   // 主窗口/设置/引导/头像制作/插件设置窗背景，产物卡背景
            [ThemeToken.BgWindowAbout    ] = ("#1e1e1e", "#f4f4f6"),   // 「关于」窗口背景
            [ThemeToken.BgWindowA2a      ] = ("#181818", "#f4f4f6"),   // A2A 会话中心背景
            [ThemeToken.BgA2aCenter      ] = ("#191919", "#f4f4f6"),   // A2A 会话中心中栏背景
            [ThemeToken.BgSidebar        ] = ("#232323", "#ebebee"),   // 设置左侧导航栏、任务产物面板背景
            [ThemeToken.BgA2aPanel       ] = ("#202020", "#ebebee"),   // A2A 左右栏与标题条背景
            [ThemeToken.BgBar            ] = ("#252525", "#fafafb"),   // 主窗口顶栏/底栏背景
            [ThemeToken.BgCard           ] = ("#252525", "#ffffff"),   // 设置页内容容器、插件/IM 卡片、A2A 事件卡背景
            [ThemeToken.BgA2aBar         ] = ("#242424", "#fafafb"),   // A2A 顶栏/底栏背景
            [ThemeToken.BgCardHilite     ] = ("#262626", "#ffffff"),   // 审批/提问卡（HITL）背景
            [ThemeToken.BgCardInteraction] = ("#242424", "#ffffff"),   // 执行过程折叠卡内容区背景
            [ThemeToken.BgInputCard      ] = ("#292929", "#ececef"),   // 输入卡片、模型配置卡、插件卡、A2A 收件卡背景
            [ThemeToken.BgField          ] = ("#303030", "#ffffff"),   // 引导页/A2A 的文本框背景
            [ThemeToken.BgGhostButton    ] = ("#303030", "#e6e6ea"),   // 次级（幽灵）按钮背景
            [ThemeToken.BgMediaCard      ] = ("#242a33", "#eef1f5"),   // 多媒体文件卡背景
            [ThemeToken.BgMediaOpen      ] = ("#3a6ea5", "#3a6ea5"),   // 多媒体卡「打开」按钮（两套相同）
            [ThemeToken.BgMediaButton    ] = ("#3d3d3d", "#dfe2e8"),   // 多媒体卡「另存为」按钮背景
            [ThemeToken.BgAssistantBubble] = ("#2b2b2b", "#ececef"),   // 助手消息区块背景
            [ThemeToken.BgUserBubble     ] = ("#393939", "#dfe2e8"),   // 用户消息气泡背景
            [ThemeToken.BgControl        ] = ("#2b2b2b", "#ffffff"),   // 次级按钮/选项芯片/技能卡/下拉弹层背景
            [ThemeToken.BgChip           ] = ("#333333", "#e4e4e8"),   // 附件芯片、引导页图标按钮、对话框按钮、原始指令块背景
            [ThemeToken.BgHover          ] = ("#333333", "#e4e4e8"),   // 图标按钮/工具芯片悬停与点亮背景
            [ThemeToken.BgHoverIcon      ] = ("#3f3f3f", "#d6d6dc"),   // 引导页图标按钮悬停背景
            [ThemeToken.BgHoverStrong    ] = ("#383838", "#dcdce1"),   // 次级按钮/菜单项悬停背景
            [ThemeToken.BgHoverA2a       ] = ("#353535", "#dcdce1"),   // A2A 行内图标按钮悬停背景
            [ThemeToken.BgGhostHover     ] = ("#3d3d3d", "#d6d6dc"),   // 幽灵按钮悬停背景
            [ThemeToken.BgPressedGhost   ] = ("#2a2a2a", "#d0d0d6"),   // 幽灵/图标按钮按下背景
            [ThemeToken.BgNavChecked     ] = ("#3a3a3a", "#ffffff"),   // 设置导航选中项背景
            [ThemeToken.BgNavHover       ] = ("#2e2e2e", "#e0e0e5"),   // 设置导航悬停背景
            [ThemeToken.BgAmberHover     ] = ("#3a3220", "#f5ead0"),   // 「高级授权」按钮悬停背景（琥珀底纹）
            [ThemeToken.BgDanger         ] = ("#5a2a2a", "#fde8e8"),   // 危险操作按钮背景
            [ThemeToken.BgVoiceOverlay   ] = ("#cc202020", "#ccfbfbfd"),   // 输入区录音覆盖层
            [ThemeToken.BgErrorBubble    ] = ("#ffe9e7", "#ffe9e7"),   // 错误气泡背景（两套相同）
            [ThemeToken.BgErrorBox       ] = ("#33231f", "#fdeceb"),   // 错误提示框背景
            [ThemeToken.BgToast          ] = ("#ee2a2a2a", "#f2ffffff"),   // 气泡提示卡背景
            [ThemeToken.BgMenuSelected   ] = ("#3d6bb9ff", "#332f7bff"),   // @ 提及列表选中行背景
            [ThemeToken.BgMenuHover      ] = ("#26ffffff", "#14000000"),   // @ 提及列表悬停行背景
            [ThemeToken.BgNotice         ] = ("#000000", "#ffffff"),   // A2A 提示对话框背景
            // ── 线条与描边 ──
            [ThemeToken.Line         ] = ("#333333", "#dedee3"),   // 分隔线与容器描边
            [ThemeToken.LineThematic ] = ("#444444", "#d6d8dd"),   // Markdown 水平分隔线
            [ThemeToken.LineA2a      ] = ("#343434", "#dcdce2"),   // A2A 面板描边
            [ThemeToken.LineA2aBar   ] = ("#353535", "#dcdce2"),   // A2A 顶栏描边
            [ThemeToken.LineCard     ] = ("#3a3a3a", "#dcdce2"),   // 输入卡/插件卡/折叠卡/产物卡描边
            [ThemeToken.LineMenu     ] = ("#3f3f3f", "#d4d4da"),   // 下拉弹层描边、菜单内分隔线
            [ThemeToken.LineHoverCard] = ("#3d3d3d", "#d4d4da"),   // 阶段悬停摘要卡描边
            [ThemeToken.LineControl  ] = ("#4a4a4a", "#cfcfd6"),   // 按钮/芯片描边、Markdown 表格线
            [ThemeToken.LineHilite   ] = ("#5a5a5a", "#c4c4cc"),   // 审批/提问卡描边
            [ThemeToken.LineDanger   ] = ("#6b3a35", "#e0a9a3"),   // 危险按钮描边
            [ThemeToken.LineAmber    ] = ("#8a6d1d", "#c79a2e"),   // 提问卡/高级授权琥珀描边
            [ThemeToken.LineQuote    ] = ("#4a6785", "#9db4cc"),   // Markdown 引用竖线
            // ── 文字 ──
            [ThemeToken.TextTitle      ] = ("#f0f0f0", "#111111"),   // 页面标题、加亮文字
            [ThemeToken.TextMain       ] = ("#e6e6e6", "#1f1f1f"),   // 正文主文字
            [ThemeToken.TextMainAlt    ] = ("#e8e8e8", "#1f1f1f"),   // 正文主文字（插件/设置卡片）
            [ThemeToken.TextNearMain   ] = ("#e5e5e5", "#1f1f1f"),   // 正文主文字
            [ThemeToken.TextStrong     ] = ("#eeeeee", "#141414"),   // A2A 本机名/收件标题
            [ThemeToken.TextBody       ] = ("#dddddd", "#2a2a2f"),   // A2A 标题/次级按钮、引导页幽灵按钮文字
            [ThemeToken.TextBodyAlt    ] = ("#e2e2e2", "#26262b"),   // A2A 事件正文/群摘要
            [ThemeToken.TextListItem   ] = ("#dedede", "#2c2c32"),   // A2A 会话列表摘要
            [ThemeToken.TextPeerName   ] = ("#e8eef5", "#18222e"),   // A2A 伙伴/成员名
            [ThemeToken.TextTableHead  ] = ("#cdd9e5", "#1e2c3c"),   // Markdown 表头文字
            [ThemeToken.TextOption     ] = ("#c8c8c8", "#3c3c42"),   // 菜单项/未选中选项文字、说明正文
            [ThemeToken.TextChoice     ] = ("#d5d5d5", "#2c2c32"),   // 选项芯片文字
            [ThemeToken.TextSecondary  ] = ("#8a8a8a", "#62626a"),   // 次要文字（提示、标签、过程行）
            [ThemeToken.TextTertiary   ] = ("#9a9a9a", "#686870"),   // 说明文字
            [ThemeToken.TextFaint      ] = ("#7a7a7a", "#77777f"),   // 弱化/停用文字
            [ThemeToken.TextFaintA2a   ] = ("#777777", "#77777f"),   // A2A 时间/节点号
            [ThemeToken.TextFaintBlue  ] = ("#6f7b88", "#5f6b78"),   // 冷灰蓝小字（表单标签、短 ID）
            [ThemeToken.TextFaintDim   ] = ("#6f6f6f", "#88888f"),   // 极弱文字
            [ThemeToken.TextMutedBlue  ] = ("#8d9bad", "#5d6b7d"),   // A2A 分组标题/摘要
            [ThemeToken.TextDone       ] = ("#6a6a6a", "#8a8a92"),   // 计划已完成行
            [ThemeToken.TextMuted      ] = ("#b0b8c4", "#556070"),   // 引用文字、图标按钮中性色
            [ThemeToken.TextMessage    ] = ("#b0b0b0", "#5c5c64"),   // 环境检测详情
            [ThemeToken.TextHoverCard  ] = ("#b8b8b8", "#55555d"),   // 阶段悬停卡正文
            [ThemeToken.TextIconA2a    ] = ("#aaaaaa", "#66666e"),   // A2A 行内图标/详情文字
            [ThemeToken.TextWhite      ] = ("#ffffff", "#1f1f1f"),   // 深底上的纯白文字（提示卡正文等）
            [ThemeToken.TextErrorBubble] = ("#b3261e", "#b3261e"),   // 错误气泡文字（两套相同）
            // ── 代码块 ──
            [ThemeToken.CodeBg    ] = ("#1a1a1a", "#e3e5ea"),   // Markdown 代码块背景
            [ThemeToken.CodeText  ] = ("#9cdcfe", "#1f2328"),   // 代码块文字
            [ThemeToken.InlineCode] = ("#9cdcfe", "#0b6a77"),   // 行内代码文字
            // ── 强调色 ──
            [ThemeToken.Accent        ] = ("#2f7bff", "#2f7bff"),   // 主色（主按钮、选中态、光标）（两套相同）
            [ThemeToken.AccentHover   ] = ("#4a8cff", "#4a8cff"),   // 主按钮悬停（两套相同）
            [ThemeToken.AccentPressed ] = ("#1f66e0", "#1f66e0"),   // 主按钮按下（两套相同）
            [ThemeToken.AccentPlugin  ] = ("#2f6fdb", "#2f6fdb"),   // 插件页主按钮（两套相同）
            [ThemeToken.AccentFill    ] = ("#4a9eff", "#4a9eff"),   // 强调色作装饰填充（气泡光晕、轨道默认芯片）（两套相同）
            [ThemeToken.AccentText    ] = ("#4a9eff", "#1b5fd4"),   // 强调色作文字/图标（选中项、进行中）
            [ThemeToken.AccentTextSoft] = ("#78b7ff", "#1b5fd4"),   // 强调色作小字（步骤、类型标签）
            [ThemeToken.AccentTextPale] = ("#9cc4ff", "#1b5fd4"),   // 强调色作链接式文字
            [ThemeToken.LinkText      ] = ("#6cb6ff", "#1b5fd4"),   // 链接文字
            [ThemeToken.LinkTextSoft  ] = ("#9ecbff", "#1b5fd4"),   // 链接式文字（A2A 发送者/附件名）
            [ThemeToken.LinkTextHover ] = ("#9cd2ff", "#1752b8"),   // 链接悬停
            [ThemeToken.TtsBar        ] = ("#7cc4ff", "#2f7bff"),   // 语音播报波形条
            [ThemeToken.DotHover      ] = ("#9ec3ff", "#2f7bff"),   // 阶段圆点悬停
            [ThemeToken.DotActive     ] = ("#c8c8c8", "#3a3a40"),   // 阶段圆点激活
            [ThemeToken.DotDim        ] = ("#555555", "#c0c0c8"),   // 阶段圆点未激活
            [ThemeToken.Update        ] = ("#13d2b5", "#13d2b5"),   // 顶栏更新按钮（两套相同）
            [ThemeToken.UpdateHover   ] = ("#2fe3c7", "#2fe3c7"),   // 更新按钮悬停（两套相同）
            [ThemeToken.UpdatePressed ] = ("#0fbf9f", "#0fbf9f"),   // 更新按钮按下（两套相同）
            [ThemeToken.SendBg        ] = ("#f0f0f0", "#2f7bff"),   // 发送按钮底色
            [ThemeToken.SendBgHover   ] = ("#ffffff", "#4a8cff"),   // 发送按钮悬停
            [ThemeToken.SendBgPressed ] = ("#d8d8d8", "#1f66e0"),   // 发送按钮按下
            [ThemeToken.SendIcon      ] = ("#111111", "#ffffff"),   // 发送按钮图标
            [ThemeToken.IconOnLight   ] = ("#111111", "#111111"),   // 亮底按钮上的图标（更新按钮）（两套相同）
            [ThemeToken.OnAccent      ] = ("#ffffff", "#ffffff"),   // 强调色/彩色底上的白字与白图标（两套相同）
            // ── 状态色 ──
            [ThemeToken.Green          ] = ("#34c759", "#34c759"),   // 在线/成功圆点与提示卡强调色（两套相同）
            [ThemeToken.GreenTextIm    ] = ("#7ec97e", "#1b7038"),   // IM 状态成功文字
            [ThemeToken.GreenTextPlugin] = ("#7bd97b", "#1b7038"),   // 插件设置状态成功文字
            [ThemeToken.GreenTextSoft  ] = ("#7fbf7f", "#1b7038"),   // 成功文字
            [ThemeToken.DotOk          ] = ("#4cc38a", "#4cc38a"),   // 检测通过/已配置圆点（两套相同）
            [ThemeToken.DotOkIm        ] = ("#2dc100", "#2dc100"),   // IM 已连接圆点（两套相同）
            [ThemeToken.Red            ] = ("#ff6b6b", "#b32f27"),   // 错误圆点/余额文字/删除图标
            [ThemeToken.RedText        ] = ("#ff8a80", "#b32f27"),   // 错误文字
            [ThemeToken.RedTextIm      ] = ("#e08080", "#b32f27"),   // IM 状态失败文字
            [ThemeToken.RedTextSoft    ] = ("#d08080", "#b32f27"),   // 产物缺失文字
            [ThemeToken.RedTextPale    ] = ("#f0b0b0", "#b3261e"),   // 危险按钮文字/服务不可达文字
            [ThemeToken.RedTextDanger  ] = ("#ff7a70", "#b32f27"),   // 危险按钮文字
            [ThemeToken.RedDot         ] = ("#ff453a", "#ff453a"),   // MCP 未连接圆点（两套相同）
            [ThemeToken.Amber          ] = ("#ffb340", "#ffb340"),   // 待处理提示卡强调色、气泡光晕（两套相同）
            [ThemeToken.AmberBrightText] = ("#ffb340", "#8a5800"),   // 占用页高亮数字
            [ThemeToken.AmberText      ] = ("#d29922", "#8a5800"),   // 待处理/完全访问/计划提示文字
            [ThemeToken.AmberTextIm    ] = ("#e0b060", "#8a5800"),   // IM 状态提示文字
            [ThemeToken.AmberTextIm2   ] = ("#e0a060", "#8a5800"),   // IM 状态提示文字
            [ThemeToken.DotWarning     ] = ("#e0a030", "#e0a030"),   // 检测警告/未配置圆点（两套相同）
            [ThemeToken.Purple         ] = ("#af52de", "#af52de"),   // 「@全部」/记忆芯片（两套相同）
            [ThemeToken.Cyan           ] = ("#5ac8fa", "#5ac8fa"),   // 群组/技能芯片（两套相同）
            [ThemeToken.GrayStatus     ] = ("#8e8e93", "#8e8e93"),   // 离线/停用状态（两套相同）
            // ── 消耗速率刻度（对数价格刻度 0.1~100 点积分/Token，越靠右越贵；渐变色两套相同） ──
            [ThemeToken.CostGreen      ] = ("#34c759", "#34c759"),   // 最便宜端，约 0.1 点积分/Token（两套相同）
            [ThemeToken.CostYellow     ] = ("#ffcc00", "#ffcc00"),   // 约 1（两套相同）
            [ThemeToken.CostOrange     ] = ("#ff9500", "#ff9500"),   // 约 5（两套相同）
            [ThemeToken.CostRed        ] = ("#ff2d55", "#ff2d55"),   // 约 20（两套相同）
            [ThemeToken.CostPurple     ] = ("#af52de", "#af52de"),   // 最贵端，100（两套相同）
            [ThemeToken.CostTrack      ] = ("#3a3a3a", "#dcdce1"),   // 下拉行内小条的轨道
            // ── 桌面浮动气泡（品牌元素，两套相同） ──
            [ThemeToken.BubbleTop        ] = ("#6bb9ff", "#6bb9ff"),   // 气泡主体渐变上端（两套相同）
            [ThemeToken.BubbleAmberTop   ] = ("#ffd27a", "#ffd27a"),   // 气泡待处理渐变上端（两套相同）
            [ThemeToken.Orange           ] = ("#ff9500", "#ff9500"),   // 气泡待处理渐变下端、命令芯片（两套相同）
            [ThemeToken.BubbleRecTop     ] = ("#ff8a80", "#ff8a80"),   // 气泡录音渐变上端（两套相同）
            [ThemeToken.RedRecording     ] = ("#ff5f57", "#ff5f57"),   // 录音光晕/提示卡强调色（两套相同）
            [ThemeToken.RedRecordingDark ] = ("#e53935", "#e53935"),   // 气泡录音渐变下端（两套相同）
            [ThemeToken.BubbleTrack      ] = ("#26ffffff", "#26ffffff"),   // 初始化等待环轨道（两套相同）
            [ThemeToken.BubbleRing       ] = ("#eaf6ff", "#eaf6ff"),   // 初始化等待环弧段（两套相同）
            [ThemeToken.BubbleWorkOverlay] = ("#40ffffff", "#40ffffff"),   // 工作呼吸膜（两套相同）
            [ThemeToken.BubbleWave       ] = ("#ddffffff", "#ddffffff"),   // 语音波形条（两套相同）
            [ThemeToken.PeerMoreBg       ] = ("#6f8fb8", "#6f8fb8"),   // 「+N」伙伴头像底色（两套相同）
            [ThemeToken.EyeWaiting       ] = ("#ffcc00", "#ffcc00"),   // 子代理等待态瞳色（两套相同）
            [ThemeToken.RobotChip        ] = ("#ff2d55", "#ff2d55"),   // 子代理工具芯片（两套相同）
    };

    private static readonly Dictionary<ThemeToken, SolidColorBrush> _brushes = new();
    private static readonly ResourceDictionary _resources = new();
    // PaletteColor is also used by non-UI callers. Bind the brush to the thread that
    // actually initializes the UI, never to the first thread that reads the palette.
    private static readonly Lazy<LinearGradientBrush> ShimmerBrush = new(CreateShimmer);
    private static bool _resourcesAttached;
    private static bool _recolorRaised;

    /// <summary>当前主题设置值（system / dark / light）。</summary>
    public static string Setting { get; private set; } = ThemeSetting.Default;

    /// <summary>当前实际生效的是否为浅色（跟随系统时取决于系统外观）。</summary>
    public static bool IsLight { get; private set; }

    /// <summary>实际生效的主题发生深浅切换后触发（需要按颜色值重绘的自绘控件订阅）。</summary>
    public static event Action? Changed;

    /// <summary>「执行中」流光带：深色下为白色高光、浅色下为黑色高光（共享实例，切换时原地改色）。</summary>
    public static IBrush Shimmer => ShimmerBrush.Value;

    /// <summary>桌面伙伴头像的投影（画在桌面上，两套主题相同）。</summary>
    public static BoxShadows PeerShadow { get; } = BoxShadows.Parse("0 1 3 0 #40000000");

    /// <summary>
    /// 初始化：建画刷、把资源字典挂到应用上、订阅系统外观变化。幂等；<c>App.Initialize</c> 里调用一次。
    /// </summary>
    public static void Init()
    {
        EnsureBrushes();
        var app = Application.Current;
        if (app is null || _resourcesAttached)
        {
            Recolor();
            return;
        }
        app.Resources.MergedDictionaries.Add(_resources);
        app.ActualThemeVariantChanged += (_, _) => Recolor();
        _resourcesAttached = true;
        Recolor();
    }

    /// <summary>应用主题设置（跟随系统 / 深色 / 浅色）：立即生效，无需重启。</summary>
    public static void Apply(string? setting)
    {
        Setting = ThemeSetting.Normalize(setting);
        Init();
        var variant = Setting switch
        {
            ThemeSetting.Light => ThemeVariant.Light,
            ThemeSetting.Dark => ThemeVariant.Dark,
            _ => ThemeVariant.Default,
        };
        var app = Application.Current;
        if (app is not null)
        {
            app.RequestedThemeVariant = variant;   // 内置 Fluent 控件随 ActualThemeVariant 换肤
        }
        Recolor();
    }

    /// <summary>取令牌对应的共享画刷（切换主题时颜色原地变化，持有该实例的控件自动跟着变）。</summary>
    public static IBrush B(ThemeToken token)
    {
        EnsureBrushes();
        return _brushes[token];
    }

    /// <summary>取令牌当前的颜色值。</summary>
    public static Color C(ThemeToken token)
    {
        EnsureBrushes();
        return _brushes[token].Color;
    }

    /// <summary>取令牌在某套色板里的取值（与当前生效主题无关）。</summary>
    internal static Color PaletteColor(ThemeToken token, bool light)
    {
        var (dark, lightHex) = Palette[token];
        return Color.Parse(light ? lightHex : dark);
    }

    private static void EnsureBrushes()
    {
        if (_brushes.Count > 0)
        {
            return;
        }
        foreach (var (token, _) in Palette)
        {
            var brush = new SolidColorBrush(ColorOf(token));
            _brushes[token] = brush;
            _resources[BrushKeyPrefix + token] = brush;
        }
    }

    private static Color ColorOf(ThemeToken token) => PaletteColor(token, IsLight);

    private static void Recolor()
    {
        // 显式深/浅以设置值为准（启动时 Init 先于 Apply 执行，不能被系统外观带偏）；
        // 只有「跟随系统」才看实际生效的变体（＝系统外观），没有应用实例（单测）时按深色解析
        var wasLight = IsLight;
        IsLight = Setting switch
        {
            ThemeSetting.Light => true,
            ThemeSetting.Dark => false,
            _ => Application.Current is { } app && app.ActualThemeVariant == ThemeVariant.Light,
        };
        foreach (var (token, brush) in _brushes)
        {
            brush.Color = ColorOf(token);
            _resources[ColorKeyPrefix + token] = brush.Color;   // 值类型资源：整体替换，DynamicResource 自动跟进
        }
        _resources[ShadowPopupKey] = BoxShadows.Parse(IsLight ? "0 6 18 #2a000000" : "0 6 18 #55000000");
        var highlight = IsLight ? Colors.Black : Colors.White;
        foreach (var stop in ShimmerBrush.Value.GradientStops)
        {
            stop.Color = Color.FromArgb(stop.Color.A, highlight.R, highlight.G, highlight.B);
        }
        if (wasLight != IsLight || !_recolorRaised)
        {
            _recolorRaised = true;
            Changed?.Invoke();
        }
    }

    private static LinearGradientBrush CreateShimmer() => new()
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
        GradientStops =
        {
            new GradientStop(Color.FromArgb(0, 255, 255, 255), 0),
            new GradientStop(Color.FromArgb(14, 255, 255, 255), 0.22),
            new GradientStop(Color.FromArgb(44, 255, 255, 255), 0.5),    // 波峰
            new GradientStop(Color.FromArgb(14, 255, 255, 255), 0.78),
            new GradientStop(Color.FromArgb(0, 255, 255, 255), 1),
        },
    };
}
