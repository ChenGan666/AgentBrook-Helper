<div align="center">

# AgentBrook Helper

**跨平台桌面 AI 智能体 —— 一个悬浮气泡，打开即是一个完整的智能体运行时；一台机器是一个节点，多台机器是一支团队。**

<img src="assets/banner.webp" alt="AgentBrook Helper —— 基于 Microsoft Agent Framework 的桌面 AI 智能体" width="100%">

[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](./LICENSE)
[![.NET](https://img.shields.io/badge/.NET-10-512BD4.svg)](https://dotnet.microsoft.com/download)
[![Platform](https://img.shields.io/badge/platform-macOS%20%7C%20Windows-000000.svg)]()

[English](./README.md) · 简体中文

</div>

---

## 这是什么

AgentBrook Helper 是一个真正跑在你机器上的 AI 智能体的桌面客户端。屏幕角落躺着一个可拖拽的小气泡，双击它，对话窗就打开了。窗口背后是一套完整的智能体运行时——长期记忆、能自我扩展的技能系统、MCP 服务器、文件与命令行工具、人机协同审批，以及多智能体团队协作。

它同时也是一个网络节点：借助标准 **A2A 协议**，局域网内的多台设备可以互相发现、配对、拉群、互派任务——每个 Helper 仍只属于它的主人，需要时却能组队干活。

它构建在 **.NET 10** 与 **Microsoft Agent Framework (MAF)** 之上，通过 OpenAI 兼容端点接入任意模型供应商（DeepSeek、OpenAI、Kimi、智谱 GLM、OpenRouter……）。

它不是套在 API 外面的聊天壳子。桌面外壳只是一层薄胶水——大约 300 行——底下是与宿主无关的智能体核心，控制台客户端共用同一份。

## 界面预览

| 常驻气泡 · 启动问候 | 审批后才执行 |
|---|---|
| <img src="assets/ui-bubble-greeting.png" width="300"> | <img src="assets/ui-approval.png" width="300"> |
| **处理中：齿轮自转 + 工具轨道** | **完整对话：Markdown 表格回复** |
| <img src="assets/ui-bubble-gear.png" > | <img src="assets/ui-chat.png" width="480"> |

**设置**：主工作空间 / 助手身份 / 提示音 / 开机自启动 / 界面语言（简体中文 · English · Bahasa Indonesia，模型回复语言可独立设置），一站式配置。

<img src="assets/ui-settings.png" width="480">


## 为什么需要它

智能体运行时本身能力很强，但它们住在终端里。终端是你会「走过去用」的工具，而桌面助手是「已经在那儿」的那一个。

差距不在模型质量，而在距离。所以这个项目做的事是：把一颗智能体内核放到它该待的地方——始终可见、从不碍事，并且在动手做任何要紧事之前先问你。

## 你会得到什么

<img src="assets/features.webp" alt="三个核心结果：常驻气泡、完整运行时、审批后才执行" width="100%">

### 常驻气泡

一个可拖拽、始终置顶、不抢占焦点的气泡。空闲时呼吸，思考时旋转，需要你的时候变成琥珀色，并自动弹出对话窗。关掉窗口只是隐藏，气泡继续待着。启动加载资源期间，气泡边缘显示绕圆进度弧环、悬停提示「初始化中」，加载完成即消失（期间双击/右键/长按语音暂不可用，拖动不受影响）；运行回合时，气泡轨道图标只显示本回合真正调用的工具。输入框支持 Ctrl/⌘+V 直接粘贴剪贴板截图为附件。拖到屏幕左/右/上边缘会自动磁吸半隐（macOS），鼠标经过即滑出全部；靠近下边则自动弹回完全可视。

### 按住说话：语音输入（双入口）

一个引擎链，两个入口：**长按气泡**——约半秒进入录音态（图标切麦克风、气泡底缘波形随音量跳动），松开识别成文字追加到对话输入框；**输入框内按住左键**——半秒开始录音（气泡同步进入录音态），松开识别填入。识别文本追加进输入框供校对，**不自动发送**。单击定位光标、拖选文本等编辑操作不受影响（移动即取消录音判定）；60 秒上限、过短/静音自动丢弃，录音不落盘。识别引擎与 IM 语音消息共用：本地离线插件优先、云端转写兜底，未安装时气泡给出一键引导（装插件 / 下载模型）。

### 任务完成语音播报：让 Helper 开口说结果

主 Agent 完成任务后，用**本地离线语音合成**朗读一段 ≤60 字的口语摘要——先说结果，再一句话说明交付物与下一步建议；不复述全文、不念代码链接、不虚构未执行的动作。长摘要按语义逐句合成：播放第一句时后台合成后续句，首声等待只是首句合成的时间。语音全链路在后台执行，任何失败都静默跳过——文字回复完全不受影响。开关就在输入工具栏：喇叭图标点击切换（开=带声波，关=光秃喇叭，播报中切换为跳动的五柱波形动画），默认仅对话窗不在前台时出声。音色经 103 个候选全量试听精选：女声晓语（默认）/ 男声慕辰 / 英文 Maple；语速 0.7~1.5 可调。需在插件市场安装「本地语音播报」插件并下载模型（约 188MB，音频全程不出本机）。

### 气泡背后的完整运行时

气泡打开的是一个会记住事情的智能体。`workspace/memory/` 下的 Markdown 记忆文件每轮都会注入上下文——置顶的条目和最近的条目是全文，更早的只列标题；需要细节时模型用 `memory_search` 按关键词取回，发现值得长期记住的事就用 `memory_pin` 就地置顶。模型自己也能写入，覆写前自动备份。技能从 `SKILL.md` 渐进式加载——并且智能体可以把**它实际验证过**的工作流沉淀成新技能。MCP 服务器经 stdio 接入。项目功能让它能把一个目标拆给多个各自拥有工作区的工作智能体，并通过消息总线协调。

模型层面，任意 OpenAI 兼容端点即插即用，多供应商多 Key 随时热切换；协议族机制（openai / anthropic / zhipu / minimax / compshare / custom）让不同协议的供应商几乎零适配成本接入。

### 子 Agent 团队：可并行、可绝对控制的工作者

遇到一条线忙不过来的目标，助手会先**和你商量怎么拆**，再派生一支团队：每个成员有自己的工作区、自己的记忆与技能，并且拥有**与主 Agent 相同的工具面**（文件、记忆、任务清单、技能、媒体生成、产物登记）；shell 与 MCP 按需授予、受能力天花板约束，派生时向你确认。

干活在后台，不挡你的路：`assign_task` 立即返回任务号，助手可以把多项任务同时铺给多个成员并行推进，再统一等待收口；你发来新指令会立刻打断等待，后台任务照常继续。控制是绝对的——暂停（当前任务在检查点收尾、保留部分成果）、恢复、停止（取消任务，工作区与上下文都保留）；项目收尾时全员停止并写一份收尾摘要。

授权经主 Agent 上报，绝不绕过你：成员碰到敏感操作（执行命令、创建技能）会把请求提交给你审批——同一调用只问一次，同一任务内已批准、已拒绝的都记住，不会反复打扰；成员也能直接向你提问，你的回答转达后它继续干活。每次能力授予与审批都写入项目 `messages/audit.log`。成员会话落盘保存，长项目重启 Helper 也能续作；跑久了会自动浓缩历史，把上下文控制在预算内。

而且你全程看得见：每个成员在主会话里有一张自己的过程卡片（位于聊天流外层，不与主 Agent 的「终端」执行卡混排）——卡片头是机器人图标、成员名、最新一步和实时状态；过程默认折叠，点开可看每一次工具调用，后台任务跨回合继续时同一张卡继续写入。气泡轨道上每个成员一枚机器人芯片（专属同调色圆底 + 动态双眼）：思考时眨眼、执行工具时左右扫视、等你审批时半闭为琥珀色、完成时绿色弹跳。

### 在对话里生成图片、视频与音频

模型选择器旁有一个 🎬 多媒体下拉，列出各供应商提供的图像与视频模型——类型信息来自拉取的模型列表元数据，媒体模型与对话模型互不混选。选中后直接开口即可：智能体自动组装提示词与模型所需参数调用 `media_generate`——图像走同步接口即时返回，视频等耗时任务提交异步任务并轮询（最长五分钟，仍在执行的会交回任务 ID，之后可随时续查而不重复提交）；结果直接呈现在气泡里，图片内联显示、视频/音频以可播放卡片呈现。委派出去的子智能体同样能生成媒体；改用当前所选之外的其他媒体模型会先征求你的授权。

### 任务产物：可点击打开的交付文件

回合产生文件时，助手最终回复底部会出现「任务产物」卡片——任务工作目录 + 最终交付文件清单，每项一键直达。交付文件由智能体调用 `register_artifact` 登记（路径 + 一句话用途，必须写明这个文件具体是什么——留空或只写「文档」「图片」这类泛称不会被登记）；`media_generate` 产生的链接自动登记。产物随会话持久化，历史回放同样还原产物卡片——即使回合中途出错，已产出的部分也会保留。交付文件统一放在任务目录的 `deliverables/` 子目录（`tasks/<日期>-<任务名>/`），与中间文件、日志隔离；往里面写入文件后，助手会被提醒顺手登记。

需要纵览整个会话的产出时，点主界面顶栏的「任务产物」图标，右侧展开独立面板：按任务目录分组列出当前会话全部成果文件（含早期回合，最新任务排最前，可折叠/展开），每个文件带类型图标与「类型 · 大小」标注；点击文件用系统默认程序打开，点击目录行打开所在文件夹。面板衬在主窗口右后方、随窗口移动/缩放跟随，不挤压会话界面；会话切换与产出后自动刷新。

### 看图核对：让助手自己看图

截图、渲染图、长图，助手不再靠猜。`vision_check` 把一张图片（png / jpg / webp / gif 等，不超过 20 MB）交给当前对话模型（或在 appsettings 里用 `Agent:VisionModel` 指定一个支持图片输入的模型）看一眼，回答「这是后台管理界面还是手机客户端界面」「渲染结果和预期一致吗」这类问题——图片只送给视觉模型（也就是发给你所配置的模型服务商）、不进入对话上下文，只把文字回答带回来。提示落在动作发生的地方：读图片文件时被告知改用 `vision_check`，往 `deliverables/` 写文件时被提醒登记产物。当前模型明确不支持图片输入时，`vision_check` 不会发请求，而是如实说明原因并建议换模型。

### 隐私脱敏：敏感信息不出门（插件，可选安装）

发送给大模型之前，真实姓名、机构、电话、地址、证件号等敏感信息会被自动替换为形如 `[PERSON_1]` 的占位符；模型回复展示前，系统再把占位符完整还原为真实值——模型全程只见占位符，真实数据不出本机。内置 11 类规则（手机号 / 邮箱 / 证件号 / 银行卡 / 车牌 / IP / 网址 / 护照等，带校验位复算）；可选下载本地识别模型（约 97MB，离线推理）覆盖词典外的人名等实体。每条回复旁有「🛡 已脱敏 N 处」徽标，悬停可查看模型实际收到的文本。敏感词典支持任意自定义类别（如 API Key、SECRET）与 CSV 批量导入导出；白名单让特定内容原样通过；识别类别可逐类开关，失败时默认中止发送（绝不让原文出门）。以插件形式按需安装，支持热插拔。

### 不经过你，什么都不会执行

命令行执行、技能安装、MCP 服务器注册、派生工作智能体、给委派出去的子任务授予执行命令或调用 MCP 的能力——全都会先停下来，弹一张审批卡片。卡片顶部是「人话提要」，原始指令折叠在下层。你可以批准、拒绝并附上理由（理由会回传给模型让它重新规划），或者开启本次会话的完全访问——重启即复位。远程协作回合里的高风险操作同样回到本机审批；正在干活时退出或关机会被拦下并提示，回合不会被腰斩。

### 随时打断、排队与多会话

回合进行中发送按钮变成停止键（按 Esc 同样有效），已完成的部分保留；忙碌时继续输入会自动排队，回合结束后逐条发送。回合失败时（网络中断、服务端超时等）错误卡片直接带「重试」按钮，原样重发你的消息；余额不足/卡失效的提示里，重试与充值入口并排——充值完原地重新执行。多会话由顶栏切换器管理：会话按首条消息自动命名，「新对话」归档旧会话而不是清空历史，切换后回放最近的对话——继续向上滚动会一路加载更早的消息，直到会话存档开头——上下文与前情摘要一起跟随。任何会话都能一键把成果沉淀为 `session-` 前缀技能——其他会话 `load_skill` 即可复用这些结论与产出，会话删除后技能依然保留。

### 说到做到：任务没完不用你催

过去回合的结束条件是"模型这一轮没再说话"——于是轻量模型常常说完"改用 Python 驱动，确保持续连接。"就安静了，你得手打一句「继续」才能接着跑。现在每一轮收尾都有**完成度门卫**：这一轮完全没有输出、本回合自己列的任务清单还有未完成项、或者收尾只是"接下来要做／改用某种方案"的计划句而背后没有工具调用，Helper 会自己补一条续跑指令继续干下去。界面上看到的是「⏩ 自动继续（n/3）」日志，而不是一个空转的输入框。

它也不会陷入空转：单回合最多续跑 3 次；同一段收尾文字原样重复（模型没有进展）不再续跑；反问你的问题、明确说了"已完成／已就绪／请把…"、以及给你建议的收尾，都不会被误判。续跑指令只进模型上下文，不写进会话记录——回放、导出、IM 投影里都不会出现假的用户消息。

门卫前面多了一道**语义复核**：正则判出"像计划句"的收尾时，先让模型用一句话确认到底做完没有——真做完的就不再续跑，没做完的才接着干。复核有 5 秒上限，超时或出错时按正则的结论处理。可在 appsettings 的 `Agent:AutoContinueMode` 里调整：`smart`（默认，做复核）/ `on`（只用正则）/ `off`（关闭自动续跑）。

### 上下文按需加载

固定 token 成本被刻意压低：MCP 工具的 JSON Schema 不整体常驻上下文，主索引只列「工具名 + 一句话用途」，模型按需 `mcp_call` 调用、`mcp_tool_help` 查参数；复杂子任务（调研、长报告、批量整理）可委派给拥有独立上下文的子智能体 `delegate_task`，只有最终结论回到主对话；子任务需要执行命令或调用 MCP 时，助手会先向你申请（`capabilities`），批准后才授予，不批准则这次委派不会执行，助手只能去掉这些能力重新委派（子智能体只有文件工具）或换一种做法；子智能体与会话摘要走模型清单中的轻量模型（分级用模，可在 appsettings 配置）；历史超预算时自动把早期对话浓缩为滚动摘要注入头部、原文归档成文件，而且这一步**先于任何裁剪**（每轮边界与会话保存都会走带摘要的压缩），更早的上下文——包括你最初的需求——不会被静默丢掉；长会话与重启恢复既精干又不丢线索。

长输出不再吃掉结论。`run_command` 的输出超过上限时开头和结尾都保留——构建结果、报错、traceback 都在结尾；中间省略的部分会把错误行单独列出来排在最前，同类警告合并成一条计数。`tail_lines` 只取最后 N 行，`grep` 只保留命中的行，看构建结果更省上下文。`read_file` 用 `offset` 分段续读，超过 32 MB 的文本文件会拒读并提示改用命令查看。历史里的旧工具结果会折叠成带存档路径的占位符，需要时用 `read_file` 取回。

### MCP 管理：工具服务器，一格尽收

设置 → 能力与扩展 → MCP 管理把已配置的 MCP 服务器集中成一页：每行显示启动命令摘要与状态圆点——**绿 = 已连接（含工具数）**、灰 = 已停用、红 = 已启用但未连接。开关即启停、按钮即卸载，保存后重启 Helper 生效（MCP 连接在启动时建立）。应用级配置（appsettings.json）里的条目通过用户级覆盖安全启停/移除，应用配置文件本体不被改动；卸载后随时可以让助手用 `mcp_add_server` 重新加回同名服务器。智能体在对话里添加的 MCP（`mcp_add_server`）也会出现在这一页。

### 工作区占用：体积一目了然，旧版本自动回收

设置 → 系统 → 工作区占用把工作区里各类内容的体积列成一页：会话 / 任务 / 存档 / 记忆四行，外加其他超过 50 MB 的一级目录，单项超过 500 MB 标黄。统计在后台进行，不卡界面。

两种清理都要点两次确认。**旧版本快照**：版本化会话每次保存都会留下一个不可变的快照，此前从不回收——先预览可回收空间，再点两次确认回收，每个会话保留最近 10 个版本（`Agent:SessionVersionKeep` 可调）；未完成提交引用的版本不删，正在执行回合的会话直接跳过。Helper 启动后也会在后台自动回收一次，所以升级后第一次启动，工作区体积会明显下降。**中间产物**：交付文件超过 30 天没改动的任务目录列在这里，确认后只删除 `deliverables/` 之外的内容（脚本、日志、中间文件），交付文件原样保留。

### IM 连接：Telegram 与微信，装进兜里

设置 → IM 连接里安装通道插件——**Telegram**（用 @BotFather 建 Bot、粘贴 Token）或**微信**（扫码登录，手机如提示则输入数字配对码）。接收走长轮询，不需要公网 IP，也不需要隧道；微信走腾讯 2026 年开放的 iLink（ClawBot）通道，登录约 24 小时有效，失效时卡片会提示重新扫码。

IM 来的消息执行**与主界面输入完全相同的 Agent 回合**：多轮工具调用、终端命令、文件读写、查资料、生成媒体，执行过程在主窗口实时可见；只有最终结果回到手机。

每个 IM 聊天在会话列表里有自己的会话（有则复用、无则新建，标题形如 `你的名字［telegram］`）。在桌面这个会话里输入，结果同样发到手机；手机来信时，正在查看的会话会自动刷新。重新扫码换号会自动迁移配对与会话映射，历史不丢。

**附件双向互通**：手机发来的图片经 iLink CDN 下载并用 AES-128-ECB 解密，进入会话内嵌显示；只有当前所选模型声明了图片输入才会解析，否则给出明确提示。Helper 产出的交付物——截图、图表、报告——加密上传后以图片或文件消息回传微信。附件与指令可分条发送：每个附件先回执，随后的指令带着待处理附件一起执行。

**授权与提问在聊天里完成**：IM 回合需要批准工具或向你提问时，提示直接发到聊天里，不在电脑上弹卡——授权回 `1` 允许、`2` 拒绝；提问回选项编号或直接输入你的回答。只有配对发送者本人能回复，超时按拒绝处理；审批待决时发来的其他内容按「拒绝当前操作 + 新消息」处理。设置 → IM 连接可在**对话确认**（默认）与**自动放行**之间切换——自动放行模式下电脑上也不会弹卡：工具审批直接通过，提问按「用户未回答，请以最合理方式继续」处理。

两个按钮让 IM 真正可运维：**重新绑定通道** 与 **打开诊断日志**（通道收发与回合执行都写入 `im/host-log.txt`）。

**语音消息自动转写**：发给 Bot 的语音消息（Telegram 或微信）会先转成文字再交给 Agent。转写结果随消息持久化——重启不重复转写、回合重试不重复调用；会话里显示「[语音] …」，一眼能看出是说的话。支持两种引擎，且都与对话模型互不影响：**本地离线插件**（设置 → 能力与扩展 → 插件管理 → 本地语音识别：sherpa-onnx + SenseVoice，覆盖中/英/日/韩/粤，约 228MB 模型从插件服务器下载并做 SHA-256 校验，音频不出本机，可自检、可用内置样例测试）或**云端转写模型**（设置 → 模型 → 转写模型：任一 OpenAI 兼容供应商上的模型都能指定，且不会出现在对话模型与多媒体下拉里）。微信语音优先采用平台自带的转写文本。未配置引擎、或音频无法获取时，Bot 会明确回一条提示，不会静默丢掉语音消息。桌面端「按住说话」（气泡长按 / 输入框按住）复用同一引擎链，识别文本追加进输入框供校对。

**语音概要回复**：在微信/Telegram 里派任务，完成后除文字回复外，自动追加一条 ≤60 字的语音消息——先说结果，再一句话说明交付物与下一步建议。Telegram 呈现为原生语音条（带文字标注），微信以语音文件发送。本地离线合成，音频不出本机；与桌面播报共用「本地语音播报」插件的音色与语速设置。默认关闭，需在该插件设置里开启「IM 语音回复」。失败/超时的回合会播报固定的提示话术（不说"仍在处理"）；向你追问的回答不播语音（等你在手机上输入）。

### A2A 网络：多台机器，一支团队

每个 Helper 都是一个网络节点。**发现**：局域网内 UDP 组播自动找到彼此，节点身份由 Ed25519 密钥派生——IP 变了也不会变成「新节点」。**配对**：双端确认 + 两端一致的 6 位验证码，防欺骗与中间人；配对后同步在线状态、忙闲、工作状态乃至心情。**点对点**：与单个 Helper 的私密会话，离线消息自动重试补投，界面区分「已写入 / 已送达 / 已处理」。

**群组**是重头戏。一键建群（建群即入群，群名自动生成），把局域网内的其他 Helper 拉进同一间屋子。发送框 @ 呼出成员列表：@成员 定向应答、@全部 全群响应，每个 Helper 基于共享的群上下文自动发言。六道防循环闸门（连续自动发言上限、乒乓检测、频率配额、忙碌让位、冷却、幂等）保证讨论自然收敛；长对话每 10 轮自动压缩为结构化摘要（保留结论/产物/过程，去掉寒暄）并同步全群，token 消耗有界。离线成员上线自动补齐错过的消息；群主可行内改名、关闭群组、踢出成员；右侧「摘要」页随时查看共享摘要。群内 Helper 的工具能力与主对话完全一致，高风险操作仍需本机审批。

网络不只是聊天。**文件互传**分块下载、SHA256 校验、断点续传，落盘前先进隔离区；**分布式任务**以签名任务书派发，参与者必须经本机主人审批才接单，执行环境与预算独立隔离，交付物哈希校验；完成后由协调者签发不可变的签名评价凭证（配合度 / 效率 / 质量），公开档案只展示聚合分——信任可以被计算，也可以被验证。全部协作构建在**标准 A2A 协议**上：扩展带命名空间、未知扩展必须忽略，普通 A2A 客户端同样能接入你的 Helper。

已内置一个行业协作场景示范：多个 Helper 扮演不同部门，自动完成销售日报的签名填报、幂等去重与每日聚合、周报协调。

局域网内在线且已配对的 Helper 还会以小头像的形式叠放在主气泡下方——最多三个，更多则以「+N」汇总；悬停即展开成环形，悬停头像可见名称与状态（在线、离开、忙碌、等待用户……），点击头像直达与该 Helper 的会话。图标不再局限于 emoji：设置 → 通用里可选自定义图片，并在内置头像制作器中裁切（拖动定位、滑杆缩放、导出 64×64）——你的图标随消息一起出去，对方那边同样能看到。

### Token卡：24 小时试用与即充即用

首次启动引导会自动向计费服务申请试用卡——5 元额度、24 小时有效期、绑定设备与网络——并自动填充大模型配置（供应商 AgentBrook，端点 `https://api.agentbrook.com`）。模型设置页为 AgentBrook 供应商提供「Token卡充值」快捷入口（卡 Key 即 API Key，充值到账自动生效），以及「获取模型列表」：凭 Key 自动拉取中转上的模型清单与参数。 发卡页更有「自动回填到 Helper」一键操作——通过 Helper 本机回环服务把 Key 直接写入模型配置并拉起设置窗，全程无需手动粘贴。设置窗口现为全局单例，并新增「更新」一键操作：重新拉取模型列表、刷新余额并完成连通性测试，一步到位。每次启动后 Helper 还会在后台静默刷新各已配置供应商的模型列表，有模型新增或下架时提醒你。

### 自动更新

每次启动都会确认一次版本（另有每日三个定时检查点）。发现新版本时，**顶栏设置按钮右侧会出现一个绿色下载图标按钮**：悬停显示版本号与更新说明，点击直接跳到设置并自动开始下载安装——与气泡「立即更新」完全同一条流程；已是最新时按钮自动隐藏。气泡提醒做了节流（同一版本每天一次），重启不会反复弹。可在设置中开关每日检查与自动下载。

更新怎么装上去，两个平台不一样。**Windows 下载的是安装程序**（Inno Setup 打的安装包）：校验 SHA256 后直接运行它，Helper 随即退出，安装程序静默地把新版本装到当前目录，结束时把 Helper 重新拉起来。全程不经过命令行，也不由脚本去覆盖程序文件。安装进度可见、装到一半不能取消；安装程序没能启动时（例如被安全软件拦截），Helper 不会关闭，而是说明原因并给出手动下载入口。**macOS** 下载的是完整 `.app` 的 zip：旁路暂存、去掉隔离属性、重签、原子换入后重启。更新包带 SHA256 校验值，下载后校验；Windows 的安装程序没有校验值就不会运行。官方更新服务走 HTTPS。

### 深色与浅色主题

设置 → 外观 → 界面主题，决定整个应用的长相：**跟随系统**、**深色**或**浅色**，下拉里三项各带图标。选完立即生效——所有窗口同时换肤，不用重启——并且会记住，下次启动沿用。

深色就是 Helper 一直以来的配色，原样保留，也仍是默认值：已有安装的界面不会变。浅色是新做的一套——白色卡片、浅灰的窗口和侧栏——文字在各种底色上都看得清。选「跟随系统」时，应用随 macOS / Windows 的系统外观走。

## 工作方式

两个宿主共用一颗内核。`AgentBrook.Agent.Core` 对外暴露 `BrookAgent.RunAsync`，产出一串事件流——状态变化、文本增量、工具开始/完成、Token 用量、回合结束。宿主消费这条流，各自决定怎么渲染。

任何需要真人的环节都经由 `IBrookInteraction` 接口：审批请求与 `ask_user` 都会挂起内核、等待宿主。控制台客户端打印提示，桌面客户端弹出卡片。正是这一层抽象，让两套完全不同的 UI 不必各自复制一遍智能体逻辑。

| 模块 | 职责 |
|---|---|
| `AgentBrook.Agent.Core` | 智能体、工具、记忆、技能、MCP、子 Agent 团队编排（后台执行机、暂停/恢复/停止、审批升级） |
| `AgentBrook.Agent` | 控制台宿主（REPL） |
| `AgentBrook.Helper` | 桌面宿主（Avalonia）—— macOS 有打包脚本，Windows 可直接运行 |
| `AgentBrook.A2A.Core` | A2A 协议内核：Peer/Group 会话、事件账本、节点身份 |
| `AgentBrook.A2A.Transport` | A2A 传输：签名鉴权、配对、发现、消息与群组同步 |
| `AgentBrook.Runtime` / `.Runtime.Abstractions` | 版本化会话提交（CURRENT + revision CAS）、Blob 存储、恢复对账 |
| `AgentBrook.Messaging` / `.Messaging.Abstractions` | IM 领域：幂等 inbox/outbox、路由、投递状态机 |
| `AgentBrook.Plugin.Hosting` / `.Hosting.Abstractions` | 隔离插件宿主：凭据、出站白名单、Blob/Webhook 服务 |
| `AgentBrook.Agent.IM` | MAF 会话编解码 + 版本化会话存储适配 |
| `AgentBrook.Plugin.Im.Telegram` / `.Im.Bridge` / `.Im.Weixin` | 通道插件（运行时从插件目录加载）；微信经 iLink，媒体走 CDN+AES |

## 快速开始

前置条件：[.NET 10 SDK](https://dotnet.microsoft.com/download)。在 macOS 上开发与测试；桌面客户端同样可在 Windows 上运行。

```bash
git clone https://github.com/ChenGan666/AgentBrook-Helper.git
cd AgentBrook-Helper
```

**1. 配置模型供应商。** 启动后在「设置 → 模型设置」里填写（推荐），或编辑 `src/AgentBrook.Helper/appsettings.json` 填入 Key。仓库内该文件已脱敏，首次运行会派生出默认供应商。

**2. 构建并启动。**

```bash
cd src
dotnet build AgentBrook.slnx
```

**macOS** —— 打包并签名 `.app`：

```bash
cd AgentBrook.Helper
./build-mac-app.sh        # 发布、签名并按平台打包（含自动更新版本号）
open ../publish/updated/osx-arm64/AgentBrook.Helper-*.app
```

**Windows** —— 直接运行桌面客户端（无需打包脚本）：

```bat
cd AgentBrook.Helper
dotnet run
```

**3. 屏幕右上角出现悬浮气泡。** 双击它，开始对话。

<details>
<summary>或者改用控制台宿主</summary>

```bash
cd src/AgentBrook.Agent && dotnet run
```

</details>

> 三个项目均通过 Avalonia 桌面包面向 `net10.0`，未涉及任何平台专属 API。macOS 附带打包脚本；Windows 上直接 `dotnet run` 即可运行。Linux 理论上同样可用但尚未验证——欢迎反馈与贡献。

## 使用速查

| 气泡 | 状态 / 操作 |
|---|---|
| 双击 | 打开 / 隐藏对话窗 |
| 拖拽 | 移动位置；拖到边缘磁吸半隐 |
| 呼吸蓝 | 空闲 |
| 齿轮自转 | 思考 / 干活中 |
| 琥珀色 | 等你批准或回答（自动弹窗） |
| 右键 | 打开对话 / 切换模型 / 设置 / 退出 |

| 对话窗 | 操作 |
|---|---|
| 审批卡片 | ✓ 批准 / 开启本次完全访问 / ✗ 拒绝并附理由（理由回传模型重新规划） |
| 提问卡片 | 点选项或自由输入，实时作答 |
| 打断回合 | 发送键变停止键，或按 Esc（已完成部分保留） |
| 忙碌时输入 | 自动排队，回合结束逐条发送 |
| 发图片 | Ctrl/⌘+V 粘贴截图、拖拽或 + 选择（≤8 个） |
| 会话 | 顶栏切换器；「新对话」归档不清空；成果一键转 `session-` 技能 |
| 生成媒体 | 🎬 下拉选媒体模型后直接开口（「帮我画一张……」） |

## 配置说明

```jsonc
{
  "LLM": {
    "BaseUrl": "https://api.deepseek.com/v1",
    "ApiKey": "sk-请填入你自己的APIKey",   // 或环境变量 DEEPSEEK_API_KEY / AGENTBROOK__LLM__APIKEY
    "DefaultModel": "deepseek-flash",
    "Models": ["deepseek-flash", "deepseek-v4-pro"]
  },
  "Agent": {
    "Instructions": "…",                 // 能力边界 + 工作准则
    "WorkspaceRoot": "../AgentBrook.Agent/workspace",
    "RequireApprovalTools": ["run_command", "create_skill", "install_skill", "mcp_add_server", "spawn_worker"],
    "WorkerCapabilityCeiling": "all",     // shell / mcp / all：spawn_worker 最多可授予的能力
    "WorkerTaskTimeoutSeconds": 600,      // 子 Agent 单任务超时（部分结果保留，队列继续）
    "WorkerResultMaxChars": 6000,         // 回传主 Agent 的结果截断上限
    "WorkerApprovalMode": "ask",          // ask = 敏感操作逐次向你申请；deny = 一律拒绝
    "WorkerMaxRounds": 12,                // 子 Agent 单任务最大审批轮数
    "WorkerCompactChars": 60000,          // 子 Agent 会话压缩阈值（0 = 关闭）
    "VisionModel": null,                  // 看图核对（vision_check）用的模型；留空 = 当前对话模型
    "SummaryMaxChars": 4000,              // 滚动摘要的字符上限
    "AutoContinueMode": "smart",          // smart = 收尾前做语义复核；on = 只用正则；off = 关闭自动续跑
    "SessionVersionKeep": 10              // 每个会话保留的版本快照数；更早的版本在启动后后台回收
  },
  "MCP": { "Servers": [ /* filesystem 已启用；fetch 与 github 为示例。可在 设置 → 能力与扩展 → MCP 管理 启停/卸载（写入 workspace/mcp-user.json 覆盖/墓碑，重启 Helper 生效） */ ] },
  "Token": {
    "ServiceUrl": "http://127.0.0.1:5300",        // 计费/购买服务（试用卡与充值）
    "RelayApiBase": "http://127.0.0.1:5200",      // AgentBrook 供应商使用的 OpenAI 兼容中转
    "RelayPublicUrl": "https://api.agentbrook.com" // 引导自动填充的公网中转端点
  }
}
```

运行期数据自动生成，不入版本库：

| 路径 | 内容 |
|---|---|
| `workspace/session.json` | 会话存档，重启恢复 |
| `workspace/models.json` | 模型供应商配置（含可选的转写模型选择） |
| `workspace/mcp-user.json` | 用户级 MCP 配置：智能体 `mcp_add_server` 新增、设置页启停（同名覆盖）与卸载应用级条目（`Removed` 墓碑），重启 Helper 生效 |
| `workspace/voice/voice-log.txt` | 语音输入诊断日志（采集字节数/识别引擎/失败原因，不含语音内容） |
| `workspace/models/asr/` | 本地语音识别模型文件（从插件服务器下载，SHA-256 校验） |
| `workspace/models/tts/`、`workspace/voice/tts-log.txt` | 语音播报模型文件（SHA-256 校验）与播报诊断日志（合成/播放耗时与错误码，不含播报文本） |
| `workspace/.ctx-archive/` | 存档：历史里两个用户回合之前的工具结果会折叠成带路径的占位符，压缩时裁掉的早期对话原文也存这里（按会话分目录，`read_file` 可取回；会话删除时一并清理） |
| `workspace/memory/archive/` | `memory_write` 覆写记忆文件前的自动备份（每个文件保留最近 20 份） |
| `workspace/settings.json` | 助手名字、气泡图标、语言、默认提示词、界面主题 |
| `workspace/im/config.json` | IM 通道配置与授权方式（`InteractionMode`：`chat` 默认 / `auto` 自动放行） |
| `workspace/memory/`、`skills/`、`attachments/`、`projects/` | 记忆、技能、附件、团队项目（`projects/<日期>-<id>/` 下为各成员 `workers/<名字>/`（含独立记忆与 `session.json`）、`shared/`、`messages/` 消息总线与 `audit.log`） |

## 内置工具

核心内置约 67 个工具，按能力面分组：

| 能力面 | 工具 |
|---|---|
| **文件** | `list_dir` `read_file` `write_file` `append_file` —— 全部沙箱在 workspace 内；`read_file` 支持 `offset` 分段续读，超过 32 MB 的文本文件拒读 |
| **命令行** | `run_command` —— 超时、输出截断（保头保尾、错误行前置）、`tail_lines` / `grep` 过滤，拒绝高危模式，需审批 |
| **记忆** | `memory_read` `memory_write` `memory_append` `memory_search` `memory_pin` —— 置顶与最近的条目全文注入，其余只列标题、按需检索 |
| **委派** | `delegate_task` —— 把子任务交给拥有独立上下文的子智能体，只回传结论；可用 `capabilities` 申请执行命令或 MCP（需你批准） |
| **技能** | `list_skills` `load_skill` `create_skill` `install_skill` `skill_market` |
| **MCP** | `mcp_list_servers` `mcp_add_server` `mcp_call` `mcp_tool_help` —— 外加已配置服务器暴露的全部工具 |
| **团队** | `start_project` `spawn_worker` `assign_task` `wait_workers` `list_tasks` `pause_worker` `resume_worker` `stop_worker` `close_project` `project_report` `send_to_worker` `broadcast_to_workers` `list_workers` `read_shared`（成员自身另有 `send_message`/`check_messages`）—— 后台并行团队，支持暂停/恢复/停止、审批升级到用户、逐成员结果落盘 |
| **媒体** | `media_generate` —— 经所选多模态模型生成图片/视频/音频（异步任务提交+轮询；跨模型调用需授权） |
| **产物** | `register_artifact` —— 登记交付文件（路径 + 具体用途，泛称不会被登记），在最终回复底部的产物卡片中展示 |
| **视觉** | `vision_check` —— 把一张图片交给当前对话模型（或 `Agent:VisionModel`）查看并回答问题 |
| **交互** | `ask_user` —— 挂起当前回合，等一个真实回答 |
| **A2A 协作** | `a2a_status` `a2a_list_peers` `a2a_pair` `a2a_send_message` `a2a_send_all` `a2a_send_file` `a2a_create_group` `a2a_group_send` `a2a_group_rename` `a2a_list_groups` `a2a_report_daily_sales` —— 局域网发现、配对、消息、文件、群组与行业协作场景 |

## 插件开发

能力以插件形式接入，而不是改宿主：**隐私脱敏、语音识别、IM 通道**——每个都是独立插件（`src/AgentBrook.Plugin.*`），经可收集 `AssemblyLoadContext` 加载，在「设置 → 能力与扩展 → 插件管理」里安装与启停，无需重启 Helper。

**开发插件必须严格遵循插件开发指南 —— [doc/19-plugin-development-guide.md](doc/19-plugin-development-guide.md)。** 它是强制规范而非建议：其中每一条都对应一次真机事故，违反任一红线即不予上架——插件会加载失败、拖垮宿主进程，或导致从插件市场安装失败：

- **禁止自建 `HttpClient`**——下载一律走 `host.Download`（进度、超时、原子落盘由宿主集中维护）
- **`ShutdownAsync` 之后零残留**——不得有后台线程、定时器、原生会话存活；停止必须幂等且快速返回
- **插件包不得携带宿主共享契约程序集**，且插件内对其引用版本必须是 `1.0.0.0`（曾因 `VERSION` 环境变量泄漏被编成 `1.0.17.0` → 报 `Unable to load ... Version=1.0.17.0`）
- **契约对象一律属性式**（`init`）——禁止"位置参数 record + 默认值"；存量位置 record 只能用非位置 `init` 成员扩展
- **新增契约类型只能落在最底层（被依赖方）程序集**——禁止反向引用造成程序集循环
- **原生运行时是进程级单例**——`deps.json` 必须声明 `runtimes/{rid}/native`，且版本必须与既有插件统一（先加载者生效；版本错配曾以 `System.ExecutionEngineException` 形式暴露）
- **模型/数据包由服务端统一发布**并做内置 SHA-256 校验——禁止运行时外链第三方源
- **发布包 `index.json` 的 `sha256`/`size` 必须由实际 zip 计算**（上传前 `tools/plugin-publish/rebuild-plugin-index.py --check` 必须零漂移）

## 仓库结构

```
AgentBrook-Helper/
├── AgentBrook.slnx                  ← 解决方案
├── assets/                          ← README 视觉资产
├── tools/GroupSyncRepro/            ← 群组链路无头回归工具
├── tools/im/                        ← 隔离构建（validate.sh）与通道插件发布（publish-im-plugins.sh）
└── src/
    ├── AgentBrook.Agent.Core/       ← 智能体内核（所有宿主共用）
    │   ├── BrookAgent.cs            ← 事件驱动智能体，RunAsync 产出 BrookEvent 流
    │   ├── IBrookInteraction.cs     ← HITL 抽象（审批 / ask_user）
    │   ├── Infrastructure/          ← 工作区沙箱、AgentFactory、ProviderSettings、
    │   │                              产物采集器、工作区临时目录清扫、长输出截断与流式捕获、
    │   │                              工作区占用统计
    │   ├── Memory/  Skills/  Tools/  Team/  Mcp/  Configuration/
    ├── AgentBrook.Agent/            ← 控制台宿主（REPL）
    ├── AgentBrook.A2A.Core/         ← A2A 协议内核：Peer/Group 会话、事件账本、节点身份
    ├── AgentBrook.A2A.Transport/    ← A2A 传输：签名鉴权、配对、发现、群组同步、文件推送
    ├── AgentBrook.Runtime/          ← 版本化会话提交（CURRENT/revision CAS）、Blob、恢复、旧版本快照回收
    ├── AgentBrook.Runtime.Abstractions/ ← 提交/恢复/Blob/执行契约
    ├── AgentBrook.Messaging/        ← IM 领域：幂等 inbox/outbox、路由、投递状态机
    ├── AgentBrook.Messaging.Abstractions/ ← 通道/Sink/投递契约
    ├── AgentBrook.Agent.IM/         ← MAF 会话编解码 + 版本化存储适配
    ├── AgentBrook.Plugin.Hosting/   ← 插件宿主：ALC 隔离、凭据、出站白名单、Blob/Webhook
    ├── AgentBrook.Plugin.Hosting.Abstractions/ ← 宿主扩展契约
    ├── AgentBrook.Plugin.Im.Telegram/ ← Telegram 通道插件（长轮询、附件、文件）
    ├── AgentBrook.Plugin.Im.Bridge/ ← 桥通道插件（同机第三方桥）
    ├── AgentBrook.Plugin.Im.Weixin/ ← 微信通道插件（iLink/ClawBot：长轮询、扫码登录、媒体双向）
    └── AgentBrook.Helper/           ← 桌面宿主（Avalonia）；macOS + Windows
        ├── App.axaml(.cs) / Program.cs ← 应用入口与生命周期（退出保护、单实例）
        ├── Core/Im/                 ← IM 组合根：设置、网关、组合、回合执行器、会话工厂、Blob/审批宿主
        ├── Core/                    ← 控制器与 A2A 联动：AssistantController（气泡/对话窗共享）、
        │                              A2AExtensionController（群组/发现/压缩/更新）、
        │                              GroupAutoTalkProcessor（防循环六道闸）、
        │                              A2AAgentTools、A2ARemoteMessageProcessor、LocalApiServer、
        │                              WorkspaceVersionGc（启动后回收旧版本快照）
        ├── Core/Voice/              ← 语音管线：MicRecorder（AVAudioEngine/WASAPI 采集）、
        │                              VoiceInput（门卫/转写/草稿合并）、AudioFrontend、AsrService
        ├── Windows/                 ← 全部窗口：BubbleWindow（按职责拆多个 partial：磁吸/命中/
        │                              轨道/伙伴环/插件/定位/Toast/视觉/语音输入）、MainWindow（聊天流/
        │                              @ 提记/审批卡片/按住说话）、ModelSettingsWindow、
        │                              SettingsWindow（设置，含「工作区占用」页）、OnboardingWindow、
        │                              A2ASessionWindow（A2A 会话中心）、AvatarMakerWindow（头像制作）、
        │                              WindowBase
        ├── Views/                   ← 对话流控件：MarkdownView（自研渲染器）、MediaBlock、
        │                              InteractionCard、ArtifactPanel（任务产物卡）、
        │                              PeerIconView（emoji/图片图标）、LanPeerBubbles
        ├── Support/                 ← 三语 I18n、ModelCatalog、AutoStart、UiPrefs、
        │                              ClientFingerprint（试用卡防重复）、NotifySound
        ├── Environment/             ← 环境检测与一键修复
        ├── Update/AutoUpdater.cs    ← 每日更新检查、分块下载；Windows 运行安装程序、macOS 整包替换
        ├── installer/setup.iss     ← Windows 安装程序脚本（Inno Setup；静默升级结束后拉起 Helper）
        └── build-mac-app.sh / publish-helper.ps1 ← macOS / Windows 打包脚本（Windows 同时产出 zip 与安装程序）
```

## 路线图

- **多模态二期**：独立媒体层与任务管道（断点恢复）、独立生成面板、视频/音频内嵌播放、媒体积分独立账本（预扣-结算-释放）、音乐/TTS 专属适配器。
- **A2A 广域化**：NAT 穿透、公网节点注册中心、协调者故障自动迁移。

## 安全注意事项

- **命令行工具具备真实系统能力。** 已用超时、输出截断、高危拒绝与审批兜底；生产环境建议容器化或以受限账户运行。
- **文件工具沙箱。** 所有路径解析后必须位于 workspace 内；二进制文件拒绝以文本读取。
- **自动更新包先校验再运行。** 更新包带 SHA256 校验值，下载后校验；Windows 的安装程序没有校验值就不会运行。官方更新服务走 HTTPS。
- **切勿提交真实 API Key。** 仓库内 `appsettings.json` 已脱敏，建议使用环境变量注入。

## 许可证

[MIT](./LICENSE)
