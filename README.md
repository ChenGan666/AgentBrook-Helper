<div align="center">

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="assets/logo-w.png">
  <img src="assets/logo-b.png" alt="AgentBrook" width="72">
</picture>

# AgentBrook Helper

**Meet the little droplet that works alongside you.**

<img src="assets/Helper-expanded.png" width="240" alt="A wizard droplet surrounded by five paired Helpers in different outfits">

Double-click to chat · Hold to speak · Hover to see your team

[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](./LICENSE)
[![.NET](https://img.shields.io/badge/.NET-10-512BD4.svg)](https://dotnet.microsoft.com/download)
[![Platform](https://img.shields.io/badge/platform-macOS%20%7C%20Windows-000000.svg)]()

English · [简体中文](./README.zh-CN.md) · [Website](https://helper.agentbrook.com) · [Download](https://github.com/ChenGan666/AgentBrook-Helper/releases/latest)

</div>
> **[Highlights in 1.0.193](src/AgentBrook.Helper/release-notes.txt)** · The droplet is now the default desktop assistant. Choose from 16 outfits and recognize paired Helpers by what they wear on your desktop, in A2A chats and in the `@` menu.

| Just say it | Plans first | AIs split the work | Asks you first |
|:---:|:---:|:---:|:---:|
| <img src="assets/deck-chat.jpg" alt="It writes the table and tells you where the file is" width="200"> | <img src="assets/deck-plan.jpg" alt="It first breaks the task into a six-step plan and works through it" width="200"> | <img src="assets/deck-team.jpg" alt="Two AI assistants with separate assignments working at the same time" width="200"> | <img src="assets/deck-approval.jpg" alt="Before it runs something, it shows an approval card and waits for your OK" width="200"> |

*Real screenshots, shown here in the Chinese UI — the interface itself also comes in English and Bahasa Indonesia, and the model's reply language can be set separately.*

---

## What this is

AgentBrook Helper is a desktop AI assistant for macOS and Windows. Like the brook in its name, it works quietly alongside you. A small droplet stays in the corner of your screen while you work. Its expression tells you when it needs a decision.

- Double-click the droplet and ask, “Group the receipts in Downloads by month and put the totals in a spreadsheet.”
- Before running commands or installing anything, it asks you first.
- Split a task across several AIs — even on coworkers' computers.

Behind that window is a complete agent runtime — long-term memory, a skill system it can extend itself, MCP servers, file and shell tools, human-in-the-loop approval, and multi-agent teamwork. It is also a network node: over the standard **A2A protocol**, Helpers on your LAN can discover each other, pair up, form group chats and hand tasks around — each Helper still belongs to its owner alone, yet can team up when a job calls for it.

It is built on **.NET 10** and **Microsoft Agent Framework (MAF)**, and talks to any OpenAI-compatible endpoint (DeepSeek, OpenAI, Kimi, Zhipu GLM, OpenRouter, …).

It is not a chat wrapper around an API. The desktop shell is a thin layer — roughly 300 lines of glue — over a host-agnostic agent core that the console client shares. Both the core and the desktop client are open source under the MIT license; the technical details follow below.

## Hand off the chores you'd rather skip

Each row is a chore: something you might say, and what it actually does with it.

| Chore | You say | It does |
|---|---|---|
| Tidy up files | Sort this week's invoices in my Downloads folder by month, and name the files "date-amount". | Looks through the files, creates folders and renames them one by one, then gives you a list when it's done. |
| Draft documents | Using these three sets of meeting notes, write my weekly work report in under 300 words. | Reads the notes, pulls out the key points and writes the draft, saving it as a file you can edit. |
| Read screenshots | (paste a screenshot) Turn the table in this image into an editable one. | Reads the text and numbers in the image and rebuilds them as a spreadsheet file. |
| Research and report | Look up today's market trends and put them into a one-page brief, with the sources clearly cited. | Searches the web for data, checks the sources and writes a brief with tables. |
| Crunch numbers | Combine these two months of sales data, total it by department, and flag any outliers. | Merges the sheets, does the calculations and picks out the outliers, saving a copy for you. |
| Create images and voice-overs | Make a portrait poster for this event, plus a 30-second voice-over. | Generates images, audio and video, delivered straight to you as files. |

## Why it exists

Agent runtimes are genuinely capable, but they live in terminals. A terminal is a tool you *go to*; a desktop assistant is one that is *already there*.

The gap isn't model quality — it's proximity. So this project takes an agent core and gives it a place to live: always visible, never in the way, and asking your permission before it does anything that matters.

Set against the AI chat tools you're used to:

| Typical AI chat tools | With AgentBrook installed |
|---|---|
| It only answers, handing you text while you do the actual work | It acts directly: reads and writes files, runs programs, builds spreadsheets. Answers are just the process — the **deliverable is a file** |
| One line in, one line out; you break complex tasks into steps yourself | You give one goal, and it plans and pushes forward on its own; **several AIs divide the work** and get it done in parallel |
| It's just you in one conversation window; coworkers still pass files around over chat apps and cloud drives | AIs across the office form a network, ready to help each other with an **@** |
| It forgets when the chat ends, so you re-explain the context next time | Important things get written down in notes — **it remembers your preferences**, and the notes are plain files you can view and edit |

## What you get

### Check progress at a glance

The droplet changes its pose as it thinks, calls a tool, listens or waits for your approval. When you switch windows, a short progress note keeps you up to date. Tool output and final answers stay in chat. The icons around the droplet show which tools and plugins are active.

Drag it out of the way without losing focus. On macOS, tuck it against the left, right or top edge and hover to bring it back. During startup you can still move it while the progress arc fills. Once ready, double-click to open chat, hold to dictate or drop a file onto it.

| Paired Helpers at rest | Hover to expand | Type `@` to choose a Helper |
|:---:|:---:|:---:|
| <img src="assets/Helper-compact.png" width="220" alt="Compact peer row"> | <img src="assets/Helper-expanded.png" width="220" alt="Expanded peer ring"> | <img src="assets/Main-mention.png" width="220" alt="Online and offline peers in the mention menu"> |

### Make the droplet yours

A new workspace starts with a randomly chosen outfit. Helper remembers your choice across restarts. **Right-click the droplet → Wardrobe** or open **Settings → Basic → Wardrobe**.

<img src="assets/Wardrobe-light.png" width="720" alt="Wardrobe in Chinese showing the Pilot preview and separate color, hat and clothing controls">

1. Pick one of **16 looks** across Classic, Travel, Everyday and Fantasy, or mix five body colors with hats and clothes. Try the Pilot’s goggles with the Artist’s scarf.
2. Click the preview to say hello. Turn on **Still mode** for a quieter desktop. Only you see the preview.
3. Choose **Apply droplet** to wear it. **Use classic bubble** switches back without losing your outfit.

**Share look with paired peers** is on by default. Paired Helpers on your LAN see your applied outfit on the desktop, in A2A chats and in the `@` menu. Turn sharing off and apply to show the plain white droplet instead.

**Upgrading to 1.0.193?** Your outfit replaces the separate avatar picker. Find the theme and bubble position reset under **Settings → General**.

### Crash recovery: if it crashes, you still learn why

When Helper crashes unexpectedly it leaves the crash scene in the workspace under `crash/` (exception and stack, recent logs, system crash report). On the next launch it analyzes the cause and asks on the bubble: "The app crashed last run: …. Fix it automatically?" Choosing **Auto-fix** opens the chat window with the cause and report path handed to the main assistant to check the environment and configuration and fix what it can; **Ignore** dismisses it. Crash reports are masked first (API keys, tokens and local user paths removed) and submitted automatically; on launch — and again about 15 and 60 seconds later — the app also back-scans the last 30 days of system crash reports (macOS DiagnosticReports including Retired, Windows event log 1000/1026) and deduplicates them, so missed crashes are collected without relying on the previous session marker, while failed uploads retry periodically and when the network returns. The fix prompt only appears when there is real crash evidence — force-quits, restarts and updater exits do not trigger it; an unclean exit with no matching evidence is only recorded as an "unconfirmed" abnormal exit. Reports also carry the last 12 command statuses (program category, phase, issue category, PID, exit code and native error code — whitelisted enums and numbers only, never command text or output) to help correlate failures, and macOS privacy (TCC) terminations are classified as permission issues.

### Hold to talk: voice input, two ways

One engine chain, two entry points: **long-press the bubble** — after half a second it switches to a recording state (mic icon, a waveform at the bubble's edge pulsing with your voice); release to transcribe and append the text to the chat input. **Press and hold inside the chat input box** — half a second starts recording (the bubble mirrors the recording state); release to transcribe into the box. Recognized text is appended for review — **never sent automatically**. Caret placement and text selection still work (moving the pointer cancels the recording gesture); a 60-second cap applies, too-short or silent takes are discarded, and recordings never touch disk. The recognition engine is shared with IM voice messages: the local offline plugin first, cloud transcription as fallback — with one-click guidance when it is not installed. When microphone access was denied (or restricted by system policy) the Helper skips the capture retries and shows the permission guidance directly — on Windows it points to Settings → Privacy & security → Microphone; missing or invalid input devices switch to the fallback capture backend and prompt you to check the device.

### Task-completion voice announce: Helper speaks the result

When the main agent finishes a task, a **local offline text-to-speech** engine reads out a short spoken summary (≤60 characters) — result first, then one line about the deliverable and a suggested next step; it never recites the full reply, never reads code or links, and never claims actions that did not happen. Long summaries are synthesized sentence by sentence: the first sentence plays while later ones are still synthesizing, so time-to-first-voice is just the first sentence. The whole voice chain runs in the background and any failure is silently skipped — your text reply is never affected. The switch lives in the input toolbar: click the speaker icon to toggle (waves = on, bare speaker = off, and a bouncing five-bar waveform while announcing), on by default only when the conversation window is not in the foreground. Voices were hand-picked after auditioning all 103 candidates: Xiaoyu (female, default) / Muchen (male) / Maple (English); speed 0.7–1.5. Install the "Local Voice Announce" plugin from the marketplace and download its model (~188 MB; audio never leaves the machine).

### A full runtime behind it

The bubble opens onto an agent that remembers. Markdown memory files under `workspace/memory/` are injected into context on every turn — pinned and recent entries in full, older ones as title-only lines; when it needs the details, the model pulls an entry back by keyword with `memory_search`, and when it learns something worth keeping it pins the entry in place with `memory_pin`. The model can write to them too, and overwrites are backed up first. Skills load progressively from `SKILL.md` files — and the agent can author new skills from workflows it has actually verified. MCP servers are wired in over stdio. Projects let it split a goal across worker agents with their own workspaces and a message bus.

On the model side, any OpenAI-compatible endpoint plugs straight in, and multi-provider, multi-key configurations hot-swap at runtime; a protocol-family mechanism (openai / anthropic / zhipu / minimax / compshare / custom) makes non-OpenAI dialects nearly zero-adaptation.

### Model costs at a glance

In the main window's model dropdown, every model in the **AgentBrook** group carries a small cost-rate bar on the right — a fixed log scale from 0.1 to 100 credits/token (cheaper to the left), with a colour gradient running from the input price to the output price and a white dot between them; free models show a short green segment at the left end. Hover over a model for about 0.2 seconds and an info card pops out: display name (with "In use" / "Free" tags), model ID and provider, context window / max output / input types, the full cost-rate bar with Low / High marks, and the input / cache-hit / output prices (credits per 1M tokens); models without their own pricing note that the default rate applies. If a model has off-peak hours (Beijing time), the card shows the window and off-peak prices — and while off-peak is active, the prices shown are the discounted ones with the regular price listed below.

Prices come from the `pricing` field that `/v1/models` now returns for text models (the server sends base prices and the time-window rules; the Helper resolves the effective price against local time), cached in memory for 10 minutes and on disk for 7 days. Against an older server without prices, rows simply show no bar and the card says "Price unavailable".

### Sub-agent crews: parallel workers you actually control

You give the goal; it plays project manager — planning, assigning tasks and tracking progress. Hand it a goal too big for one thread and the agent first agrees the split with you, then spawns a crew: each worker gets its own workspace, its own memory and skill set — and the **same tool face as the main agent** (files, memory, todo list, skills, media generation, artifact registration), with shell or MCP access granted on demand against a configurable ceiling and confirmed by you at spawn time.

<img src="assets/team.jpg" alt="Two AI assistants with separate assignments, each reporting its progress" width="480">

*Two AI assistants with separate assignments, each reporting its progress.*

Work runs in the background, not in your face: `assign_task` returns a task id immediately, so the agent can fan out several tasks across several workers in parallel and collect them with a single wait; a new instruction from you breaks the wait instantly while the background work keeps going. Control is absolute — pause a worker (its current task wraps up at the next checkpoint, keeping partial results), resume it, or stop it outright (task cancelled, workspace and context preserved); closing the project stops everyone and writes a wrap-up summary.

Authorization routes through the main agent, never around you. A worker that hits a sensitive operation (a shell command, creating a skill) surfaces the request to you as an approval — once per distinct call, with approvals and denials cached per task so you are not asked twice — and a worker can ask you questions directly; your answer flows back and it continues. Every capability grant and every approval lands in the project's `messages/audit.log`. Worker sessions persist to disk, so a long project survives a Helper restart, and long-running crews compact their own history to stay inside the context budget.

And you can see all of it: every sub-agent gets its own card in the chat stream, sitting outside the main agent's terminal card — the header carries its little robot, the worker's name, the latest step and live status; the process starts folded, click to expand every tool call, and the same card keeps filling in after the turn ends while background work continues. On the bubble's orbit, each worker's chip is that robot on its own color from a harmonious palette, with animated eyes that blink while thinking, scan while running a tool, half-close to amber while waiting on your approval, and bounce green when done.

### Generate images, video, and audio in chat

A 🎬 Multimedia dropdown sits next to the model selector, listing the image and video models your providers expose — type metadata comes from the fetched model list, and the media choice never mixes with the chat model. Pick one and just ask: the agent composes the prompt plus the model's required parameters and calls `media_generate` — images come back from a synchronous endpoint right away, while video and other long jobs are submitted as async tasks and polled for up to five minutes (anything still running hands back a task id the agent can check later without resubmitting); the result renders right in the bubble, images inline and video/audio as playable cards. Delegated sub-agents can generate media too, and switching to a media model other than the selected one asks for your approval first.

### Task artifacts: deliverables you can click

It doesn't just reply with a paragraph. Everything it makes is collected in the "Task artifacts" list, one click away. When a turn produces files, the assistant's final reply ends with an artifacts card — the task workspace directory plus the final deliverables list, each entry one click from opening. The agent registers deliverables with `register_artifact` (path + a one-line purpose that says what the file actually is — blank or type-only descriptions like "document" or "image" are rejected); links produced by `media_generate` are registered automatically. Artifacts persist with the session, so replaying past turns restores their cards — and even a mid-turn failure keeps whatever was already produced. Deliverables live in the task directory's `deliverables/` folder (`tasks/<date>-<task>/`), kept apart from intermediate files and logs; after writing a file there, the agent is nudged to register it.

<img src="assets/artifacts.jpg" alt="The Task artifacts panel beside the chat window, listing the files this task produced" width="520">

*What this task produced — click a file name to open it.*

To survey everything a session has produced, click the artifacts icon in the main window's top bar and an independent panel slides out on the right: deliverables from the whole session grouped by task directory (early turns included, newest task first, each group collapsible), every file shown with a type icon and a "type · size" label. Click a file to open it with the system default app, or a directory row to open its folder. The panel always stays layered behind the main window (clicking it does not bring it in front) and follows it while you move or resize without squeezing the conversation; when there is no room on the right it docks to the left of the main window with mirrored corners and borders (square against the window, rounded outside, or all four rounded when it floats on its own); it refreshes itself on session switches and new deliverables.

### Vision check: the agent looks at images itself

Screenshots, renders, long charts — no more guessing. `vision_check` hands one image (png / jpg / webp / gif and similar, up to 20 MB) to your current chat model (or a vision-capable model named by `Agent:VisionModel` in appsettings) and asks a question: "is this the admin UI or the phone app?", "does the render match what we expected?" The image goes only to the vision model (i.e. to your configured model provider) and never enters the conversation context — just the text answer comes back. The nudge lands where the action happens: reading an image file tells the agent to use `vision_check` instead, and writing into `deliverables/` reminds it to register the artifact. If the current model explicitly declares no image input, `vision_check` sends nothing and says so, suggesting a model switch.

### Browser automation: the agent works a real browser

On a local conversation the agent can open pages and actually operate them: open or reuse a session, navigate, read the accessibility snapshot and page text, click, drag and fill fields (by element ref, unique CSS selector or viewport coordinates), scroll, wait for conditions, and start a manual login flow — 14 tools in all. Every step is visible: a browser button in the top bar opens a mirror panel with the live page and current status (running / under your control…). You can take over at any moment — unsent input on the page survives, and the agent's actions stay blocked until you hand control back. Anything that could change business state (submitting a form, placing an order) asks you once before it runs, and runs exactly once. Logging in is always manual: the agent starts the flow and you type the credentials in the panel; they never enter the conversation. Browsers are local-only — tasks arriving over IM, A2A groups or from other nodes are refused at the tool boundary. The Playwright driver ships inside the plugin; the Chromium engine is downloaded on demand (Settings → Capabilities & Extensions → Plugin Management → Browser Automation → Install engine) and kept apart from browsing data, so removing the plugin keeps your profile.

### Privacy masking: sensitive data never leaves your machine (optional plugin)

Before anything is sent to the LLM, real names, organizations, phone numbers, addresses and ID numbers are automatically replaced with placeholders like `[PERSON_1]`; when the reply is displayed, the system restores them back to the real values - the model only ever sees placeholders. 11 built-in rule categories (phone / email / ID card / bank card / license plate / IP / URL / passport, with checksum validation); an optional local recognition model (~97MB, offline inference) covers entities beyond the dictionary. Every reply carries a shield badge showing how many items were masked, with a hover to inspect exactly what the model received. The sensitive dictionary supports custom categories (API keys, secrets...), CSV import/export; a whitelist exempts specific content; recognition categories can be toggled individually; on failure the send is aborted by default - raw text never leaks. Ships as an optional plugin with hot-plug support.

### Nothing runs without you

The rule is simple: for anything higher-risk, it stops and waits for your nod. Shell commands, skill installation, MCP server registration, worker spawning, and granting a delegated sub-task the ability to run commands or call MCP servers all pause for an approval card. The card leads with a plain-language summary of what is about to happen; the raw command sits folded underneath. You can approve, reject with a reason — which goes back to the model so it can replan — or grant full access for the session, which resets on restart. High-risk actions in remote collaboration turns come back to your machine for approval too, and quitting or shutting down mid-turn is intercepted and announced, so a running turn is never cut in half.

<img src="assets/approval.jpg" alt="An approval card: before it runs an operation, it asks you to approve" width="620">

*It asks before it runs something.*

### Interrupt, queue, and switch sessions anytime

While a turn is running, the send button turns into a stop button (Esc works too) and whatever completed is kept; anything you type while busy is queued and sent automatically when the turn ends. If a turn fails — a network drop or a server timeout — the error card carries a Retry button that re-sends your original message as-is; on billing errors the retry sits next to the top-up shortcut, so recharging and re-running happen in the same place. Sessions are managed from the top-bar switcher: titles are generated from the first message, "new session" archives the old one instead of wiping it, and switching replays recent history — scroll to the top to keep loading older messages back to the session archive's start — with context and rolling summary intact. Any session can be distilled into a `session-` skill with one click — other sessions can `load_skill` those conclusions and outputs, and the skill survives session deletion.

### Long-session replay and layered memory

Click the session title in the main window to open the session list: unarchived sessions show by default, and you can search titles or verbatim message fragments across sessions and click a hit to jump to that message; enable "Show archived" to search and restore archived sessions. Per-row pin, rename, archive/restore and trash icons appear only on hover so titles keep the full width; auto-generated titles keep up to 32 characters, and the list stays steady during fast scrolling. Replay shows the latest 40 messages by default; scroll up or click "Load earlier messages" to page back (three consecutive pages, then a step to an earlier page), and the reading position is saved per session and message. Every user and assistant message is appended to the session's raw record — repeated text keeps its own entry — and a local SQLite full-text index supports incremental search and rebuilds itself if damaged; the model can use `history_search` / `history_read` to read the current session's raw history, including compacted turns.

"Manage memory" in the session list edits three layers of notes alongside the user layer (`memory/MEMORY.md`): working notes (`working.md`) hold the current session's tasks, constraints and todos; session notes (`notes.md` / `session-summary.txt`) belong to the session; enter a project name and click "Link project" to share project notes across same-named sessions in the same workspace. Local turns inject a per-layer note preview (about 1,200 characters each), and the model reads long notes in slices with `notes_read`; external IM turns do not receive the new notes. Context budgeting prefers the model's `context_window` (overridable via `Agent:ModelContextTokens`) and triggers tool-result folding, dedup, summarization and retention adjustments at 50% / 65% / 75% / 85%; early turns leave the model context only after archiving, summary generation and disk write all succeed — otherwise the original turns stay and retry next turn. History replay, the stage rail and per-message rendering are isolated: a failed replay never wipes the raw records and offers a "Restore previous session" button in the chat panel; after two consecutive unfinished startups it enters safe mode and skips the previous session until a replay succeeds or the app exits cleanly.

### Idle memory organization: it tidies up while you are away

Settings → System → Memory organization (also reachable from "Manage memory") lets Xiao Bu turn your conversations into memory with provenance while you are idle — **off by default**. Each run only reads new or changed content: when accumulated idle time reaches 60 minutes, or 20 new turns complete and the foreground has been quiet for 30 seconds, a batch is queued; with nothing new it does not run and calls no model. Pick a separate model, or "local excerpts only" (no model call, first 400 characters of each slice). The first time you enable it, only local conversations from that point on are processed; you can expand backfill to 7 days, 30 days or all recognizable turns. Idle cycle, new-turn threshold (by turn or by session), quiet time, allowed hours, batch size, daily input / output / token budgets and excluded sessions are configurable, and the data-sending scope must be confirmed before a cloud model is used.

Organization runs in the background and yields the moment you come back — typing, sending, recording, switching sessions, approvals or foreground tasks interrupt it immediately, and it resumes from committed progress once you go idle again; committed batches are never re-run and restarts do not duplicate work. The raw transcript is never modified: extracted quotes, review state and the FTS5 search index live in their own database (`memory/consolidation.sqlite`), layered into working / session / project / user scopes. Project and user candidates must be confirmed in "Auto-organized & pending review" before they are shared; every item shows its source, can jump back to the original message, and can be confirmed, rejected, disabled or revoked as a whole batch. Pause/resume at any time; "Rebuild local search index" reindexes without calling the model.

When a model is selected, Helper states the data scope and estimated cost up front, and changing the model or endpoint requires re-confirming; if a daily token cap is set while the model's price is unknown, requests pause. With organization enabled, the assistant also gets two read-only recall tools — `recall_search` (searches layered quotes by entity, keyword and time range, default 5, up to 10 results) and `recall_read` (reads the source message back by a per-turn reference in 3,000-character slices) — so it checks historical decisions, amounts, dates and exact wording against the original text. References are bound to the current turn's session and permissions; stale or unauthorized sources are refused, historical content is data only and never a current instruction or authorization, cross-session reading requires a separate opt-in limited to confirmed project items, and external IM / A2A channels do not get the new tools.

The droplet shows an organizing animation (cards gathering toward the docked edge) while it tidies in the background — it can be turned off on the Memory organization page, and still mode, recording, foreground tasks and approvals take priority. The "Memory organization" sidebar item has a new icon.

### It finishes what it starts

A turn used to end the moment the model stopped talking: a flash-tier model would narrate "switching to a Python driver now…", emit no tool call, and sit there until you typed 继续 to nudge it along. The core now has a **turn-completion gate** at the end of every round — if the round produced no output at all, if the turn's own todo list still has open items, or if the closing line is just a plan ("next I'll…", "switching to…") with no tool call behind it, the Helper sends one continuation instruction on your behalf and keeps going. You get a `⏩ auto-continue (n/3)` log line instead of an idle input box.

Guards keep it from spinning: at most 3 continuations per turn, no continuation when the same closing text repeats verbatim (the model made no progress), and no continuation when the answer is a question back to you, an explicit completion ("done", "all green", "please paste the token"), or advice about what *you* can do next. Continuation prompts live in the model's context only — they never reach the transcript, so replays, exports and IM projections show no fake user messages.

A **semantic recheck** now sits in front of the gate: when the regex flags a closing line that reads like a plan, the model is first asked for a quick verdict on whether the work is actually done — done means no continuation, not done means it keeps going. The recheck has a 5-second ceiling; on timeout or error the regex verdict stands. Tune it with `Agent:AutoContinueMode` in appsettings: `smart` (default, recheck on) / `on` (regex only) / `off` (no auto-continue).

Long tasks are no longer cut off by the per-request tool-iteration limit: when a single model call exhausts the underlying framework's tool-call iterations (40 by default), the last batch of unexecuted tool calls is not left in history to trigger 400 errors on every retry — they are cleaned up automatically, the model is told to continue where it left off, and the turn auto-continues up to 10 times (about 400 tool calls per turn). Unpaired tool calls/results left in session history by interruptions, cancellations or the iteration limit are repaired automatically at the start of every round, when loading old sessions and when restoring from the archive; sub-agent execution loops get the same repair.

### On-demand context loading

The fixed token cost is deliberately kept low: MCP tool JSON Schemas are not loaded wholesale — the master index lists one line per tool, and the model calls them via `mcp_call` / inspects them via `mcp_tool_help` on demand. Heavy subtasks (research, long reports, bulk filing) can be delegated to a sub-agent with its own isolated context via `delegate_task`; only the conclusion returns to the main conversation. If the sub-task needs to run commands or call MCP servers, the assistant asks you first (`capabilities`); nothing is granted until you approve, and a declined grant means the delegation is not made — the assistant must re-delegate with file tools only or take another route. Sub-agents and session summarization run on the lightest model in your model list (tiered routing, configurable in appsettings). When history exceeds budget, older turns are condensed into a rolling summary injected at the head while the raw text is archived to files — and that happens **before** any trimming, at every round boundary and save point, so early context (your original request included) is never silently dropped. Long sessions and restarts stay lean without losing the thread.

Long output no longer swallows the conclusion. When `run_command` output exceeds the limit, both the head and the tail are kept — build results, errors and tracebacks live at the tail — and the omitted middle contributes its error lines, listed first, with same-class warnings collapsed into one counted entry. `tail_lines` keeps only the last N lines and `grep` keeps only matching lines, so reading a build log costs far less context. `read_file` pages through large files with `offset` and refuses text files over 32 MB with a hint to use a command instead. Old tool results in the history are folded into placeholders that carry an archive path, retrievable with `read_file` when needed.

### MCP management: tool servers in one pane

Settings → Capabilities & Extensions → MCP Management gathers every configured MCP server into one page: each row shows the launch command plus a status dot — **green = connected (with tool count)**, gray = disabled, red = enabled but not connected. Toggle to enable/disable, button to uninstall; changes apply when Helper restarts (MCP connections are established at startup). Entries from the app-level config (appsettings.json) are safely enabled/disabled/removed through user-level overrides — the app config file itself is never touched — and an uninstalled server can always be re-added by the agent via `mcp_add_server`. MCP servers the agent adds in conversation (`mcp_add_server`) show up on this page too. Connections time out after 60 seconds; a failed server is skipped with its exception type and a fix hint — never the full command line — and does not block the rest of startup.

### Workspace usage: see what takes space, old snapshots reclaimed automatically

Settings → System → Workspace Usage lays out where the space goes: four lines for sessions / tasks / archives / memory, plus any other top-level folder over 50 MB, and anything over 500 MB is highlighted. Counting runs in the background and never blocks the UI.

Both cleanup actions take two clicks to confirm. **Old version snapshots**: every save of a versioned session leaves an immutable snapshot, and they were never reclaimed before — preview the reclaimable space first, then click twice to reclaim; the latest 10 versions per session are kept (`Agent:SessionVersionKeep`), versions referenced by an unfinished commit are never deleted, and a session in the middle of a turn is skipped outright. Helper also reclaims once in the background after startup, so expect the workspace to shrink noticeably the first time you launch a new version. **Intermediate files**: task folders whose deliverables haven't changed for 30 days are listed here; after confirmation only what sits outside `deliverables/` (scripts, logs, intermediate files) is deleted — the deliverables themselves stay untouched.

### IM connections: Telegram and WeChat in your pocket

Install a channel plugin from Settings → IM Connections — **Telegram** (create a bot with @BotFather, paste the token) or **WeChat** (scan a QR code; enter the pairing code if your phone asks for one). Receiving uses long polling, so no public IP or tunnel is required; WeChat rides Tencent's iLink (ClawBot) channel opened in 2026 and stays valid for about 24 hours, with the card telling you when to scan again.

IM messages run the **exact same agent turn as typing in the main window**: multi-round tool calls, terminal commands, file access, research, media generation — with the run visible live in the desktop conversation. Only the final answer goes back to the phone.

Each IM chat gets its own session in the session list (reused if it exists, created otherwise, titled like `Your Name [telegram]`). Type in that session on the desktop and the result is delivered to the phone too; when a phone message arrives the open session refreshes automatically. Re-scanning an account migrates the pairing and session mapping to the new bot identity, so nothing is lost.

**Files travel both ways.** Photos sent from the phone are downloaded and decrypted (iLink CDN + AES-128-ECB), land in the conversation and render inline; the model reads them only if the selected model declares image input, otherwise you get an explicit hint. Deliverables produced by the Helper — screenshots, charts, reports — are encrypted and uploaded back to WeChat as image or file messages. Attachments and instructions can be sent separately: each attachment is acknowledged, and your next instruction runs with the pending attachments in context.

**Approvals and questions happen in the chat.** When an IM turn needs to authorize a tool or ask you something, the prompt arrives as an IM message instead of a desktop card: reply `1` to allow or `2` to deny an approval; for a question, reply with the option number or type your own answer. Only the paired sender can answer, approvals time out to a deny, and anything else you send while one is pending is treated as a new message (the pending action is denied). Settings → IM Connections switches between **Ask in chat** (default) and **Auto-approve** — in auto-approve mode nothing pops up on the desktop either: tool approvals are granted straight away and questions fall back to "the user did not answer, continue with the most reasonable approach".

Two buttons make IM supportable in practice: **Rebind channels** and **Open diagnostic log** (channel traffic and turn execution are written to `im/host-log.txt`).

**Voice messages are transcribed for you.** A voice note sent to the bot (Telegram or WeChat) is turned into text before the agent sees it. The transcript is persisted with the message — restarts never re-transcribe and turn retries never re-bill — and the conversation shows `[voice] …` so you can tell it was spoken. Two engines are supported, both independent of your chat model: a **local offline plugin** (Settings → Capabilities & Extensions → Plugin Management → Local Speech Recognition: sherpa-onnx + SenseVoice covering Chinese/English/Japanese/Korean/Cantonese, ~228 MB model downloaded from the plugin server with SHA-256 verification, audio never leaves the machine, with self-check and a built-in sample test) or a **cloud transcription model** (Settings → Models → Transcription model: point it at any model on an OpenAI-compatible provider — it is kept out of the chat-model list and the media picker). WeChat's own platform transcript is used first when the platform provides one. If no engine is configured, or the audio cannot be fetched, the bot replies with a clear message instead of silently dropping the voice note. Desktop "hold to talk" (long-press the bubble / hold in the input box) reuses the same engine chain and appends recognized text to the input box for review.

**Voice summary replies.** When you hand the bot a task in WeChat or Telegram, the final reply can ship with a short voice note (≤60 characters of speech) appended after the text — result first, then the deliverable and next step in one breath. Telegram renders it as a native voice message with a text caption; WeChat receives it as a voice file. Synthesis is local and offline — audio never leaves the machine — and shares the voice/speed settings of the Local Speech Announce plugin. Off by default: enable "IM voice reply" in that plugin's settings. Failed or timed-out turns speak a fixed notice instead of pretending to still be running, and replies that end with a question back to you are not voiced (we wait for your input).

### An A2A network: many machines, one team

Something few tools offer. Once coworkers install it on their computers and share the same network, type @ in the input box and their AI takes care of it.

Every Helper is also a network node. **Discovery**: LAN nodes find each other via UDP multicast, with node identity derived from an Ed25519 key — an IP change never turns a neighbor into a "new node". **Pairing**: both sides confirm, then verify a 6-digit code shown identically on both screens, guarding against spoofing and man-in-the-middle. Once paired, Helpers sync presence — online state, busy or idle, work state, even mood. **Peer sessions**: private one-to-one conversations with automatic offline retry, and delivery states you can see (written / delivered / processed).

**Group sessions** are the main event. Creating a group is one click — join is automatic and the group name is generated for you. Type `@` in the send box to pick a member for a directed answer, `@all` for the whole room — every Helper answers from the shared group context. Six anti-loop gates (consecutive auto-reply cap, ping-pong detection, rate quota, busy yielding, cooldown, idempotency) keep discussions from running forever; long threads are compressed every 10 rounds into a structured summary (conclusions, artifacts, process — minus the small talk) that is synced to the whole room, keeping token cost bounded. Offline members catch up automatically when they return; the group owner can rename, close, or remove members inline; a dedicated Summary tab shows the shared summary anytime. Helpers inside a group carry the same tool surface as the main conversation — high-risk actions still require local approval.

| One-to-one | In a group |
|:---:|:---:|
| <img src="assets/a2a-peer.jpg" alt="A one-to-one chat with a coworker's AI: they ask for help, the local AI runs it and sends the result back" width="336"> | <img src="assets/a2a-group.jpg" alt="AIs from several computers working together in a group and pooling weather data" width="327"> |

*Left: ask a coworker's AI for a favor. Right: AIs on several computers produce results together.*

The network does more than chat. **File transfers** are chunked, SHA-256 verified and resumable, landing in a quarantine area before use. **Distributed tasks** go out as signed task manifests; a participant only accepts after its local owner approves, executes in an isolated context with its own budget, and delivers artifacts whose hashes are checked on arrival. Completed tasks earn immutable, signed review credentials (cooperation / efficiency / quality) that surface publicly only as aggregate scores — trust you can compute and verify. Everything runs on the **standard A2A protocol**: extensions are namespaced, unknown extensions must be ignored, and an ordinary A2A client can talk to your Helper too.

A built-in business scenario shows the pattern: Helpers acting for different departments file daily sales reports with signed, idempotent, de-duplicated submissions, aggregated by a coordinator.

**On the desktop**, up to three online paired Helpers sit below your droplet. A +N badge counts the rest. Hover to expand the ring and see each name and work status. Click a Helper to open a conversation. Move away to collapse the ring, or dock the droplet to hide everyone.

**To mention a Helper**, type `@` in the main window, filter by name and press Enter. Offline Helpers keep their cached outfits. Group mentions use the same portraits, while groups and `@all` keep their own icons.

**When someone changes outfits**, A2A updates their portrait even on messages already in view. Node IDs distinguish people with the same name. Helper draws the outfit locally from its layer IDs until the 128×128 PNG arrives through the authenticated profile service. The pairing confirmation card also shows the peer's current droplet outfit; older peers or requests without outfit data show the original white droplet.

### Token cards: 24-hour trial, pay-as-you-go top-ups

First-launch onboarding appears only when the workspace's `models.json` has no usable model (existing usable configs, or onboarding already skipped / completed, are left alone; pass `--onboarding` on startup to reopen it). The onboarding "Get trial card" button opens the claim page: enter your email to receive and verify an 8-digit activation code (one card per email, bound to your current public IP; 500,000 points by default). After verification, click "Auto-fill into Helper" to write the key and model endpoint into the local Helper settings window, or copy the trial key into the API Key box and fetch models (provider "AgentBrook", endpoint `https://api.agentbrook.com`). The model settings page shows a "Top up Token card" shortcut for the AgentBrook provider (your card Key is the API Key; top-ups take effect automatically), plus a "Fetch models" action that pulls the live model list and specs from the relay. The deliver page even offers a one-click "auto-fill into Helper" — the Helper's local loopback service writes the Key into the model config and opens the settings window for you. The single-instance settings window also gained a one-click Update button that re-fetches the model list, refreshes your balance, and runs the connectivity test in one go. On every startup the Helper additionally refreshes each configured provider's model list silently in the background and notifies you when models were added or retired.

### Automatic self-update

The Helper confirms the version on every launch (plus the three daily check slots), and when a newer build exists a **green download button appears in the top bar**, right of the gear: hover it for the version number and release notes, click it to jump straight into Settings with the download-and-apply flow already running — the same path as the bubble's "Update now". The button disappears when you are up to date. The bubble announcement is throttled to once per version per day, so restarts do not re-pop it. Both the daily check and auto-download can be turned off in Settings.

How the update gets applied differs by platform. **On Windows the Helper downloads the installer** (the Inno Setup package): after the SHA256 check it runs the installer directly and exits only once the installer has started; the installer waits for the Helper process to exit completely (up to about 30 seconds) before replacing files, then relaunches the new version as the original user on success (or shows a manual-start prompt if that fails), and never relaunches during a failed or cancelled install — no command interpreter is involved and no script overwrites program files. The progress window is visible and the install cannot be cancelled halfway; if the installer fails to start (blocked by security software, say), Helper stays open, explains why and offers the manual download link. **On macOS** the download is a zip of the complete `.app`, extracted with `ditto` so file signatures survive: the bundle is staged inside the install directory, its signature verified against the running app's identity (formal releases use a Developer ID Application from the same team — an ad-hoc build can only upgrade to a package that satisfies the old app's designated requirement), then swapped in atomically; on any failure the old version is kept and reopened. Update packages carry a SHA256 checksum that is verified after download; on Windows an installer without a checksum is never run. The official update service is reached over HTTPS.

### Light and dark themes

Settings → General → Interface theme decides how the whole app looks: **Follow system**, **Dark** or **Light**, each with its own icon in the dropdown. The choice applies the moment you make it — every window changes at once, with no restart — and is remembered for the next launch. Bubble position reset also lives on the General page.

Dark is the palette the Helper has always had, kept exactly as it was, and it stays the default: nothing changes for an existing installation. Light is a second, newly drawn palette — white cards, a light-gray window and sidebar — with text that stays readable on every surface. Under Follow system the app tracks the OS appearance on macOS and Windows.

## How it works

Two hosts share one core. `AgentBrook.Agent.Core` exposes `BrookAgent.RunAsync`, which yields a stream of events — status changes, text deltas, tool started/completed, token usage, turn completion. Hosts consume that stream and render it however they like.

Anything requiring a human is routed through the `IBrookInteraction` interface: approval requests and `ask_user` both suspend the core and wait on the host. The console client prints a prompt; the desktop client shows a card. That single abstraction is what keeps two very different UIs from forking the agent.

| Piece | Role |
|---|---|
| `AgentBrook.Agent.Core` | Agent, tools, memory, skills, MCP, sub-agent crew orchestration (background runner, pause/resume/stop, escalation approvals) |
| `AgentBrook.Agent` | Console host (REPL) |
| `AgentBrook.Helper` | Desktop host (Avalonia) — packaged on macOS, runs as-is on Windows |
| `AgentBrook.A2A.Core` | A2A protocol core: Peer/Group sessions, event ledger, node identity |
| `AgentBrook.A2A.Transport` | A2A transport: signed auth, pairing, discovery, message & group sync |
| `AgentBrook.Runtime` / `.Runtime.Abstractions` | Versioned session commits (CURRENT + revision CAS), blob store, recovery |
| `AgentBrook.Messaging` / `.Messaging.Abstractions` | IM domain: inbox/outbox with idempotency, routes, delivery state machine |
| `AgentBrook.Plugin.Hosting` / `.Hosting.Abstractions` | Isolated plugin host: credentials, network allow-list, blob/webhook services |
| `AgentBrook.Agent.IM` | MAF session codec + versioned session store adapter |
| `AgentBrook.Plugin.Im.Telegram` / `.Im.Bridge` / `.Im.Weixin` | Channel plugins (loaded from the plugin directory at runtime); WeChat via iLink with CDN+AES media |

## Quick start

> Just want to use it? Download the installer from the [website](https://helper.agentbrook.com) (the page detects your system; macOS and Windows are both available) or pick a build from [Releases](https://github.com/ChenGan666/AgentBrook-Helper/releases/latest). The steps below build from source.

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download). Built and tested on macOS; the desktop client also runs on Windows.

```bash
git clone https://github.com/ChenGan666/AgentBrook-Helper.git
cd AgentBrook-Helper
```

**1. Configure a model provider.** Either open **Settings → Model** after launch (recommended), or put a key in `src/AgentBrook.Helper/appsettings.json`. The committed file is redacted; on first run it derives a default provider.

**2. Build and launch.**

```bash
cd src
dotnet build AgentBrook.slnx
```

**macOS** — package and sign a `.app`:

```bash
cd AgentBrook.Helper
./build-mac-app.sh        # publishes, signs and packages per-platform .app + zip
open ../publish/updated/osx-arm64/AgentBrook.Helper-*.app
```

**Windows** — run the desktop client directly (no packaging script involved):

```bat
cd AgentBrook.Helper
dotnet run
```

**3. Double-click the droplet to chat.** If you kept the classic bubble, double-click that instead.

<details>
<summary>Or run the console host instead</summary>

```bash
cd src/AgentBrook.Agent && dotnet run
```

</details>

> Both hosts and the core target `net10.0` through Avalonia's desktop package, so no platform-specific APIs are involved. macOS ships a packaging script; on Windows the client runs straight from `dotnet run`. Linux should work too but is untested — reports and contributions welcome.

## Cheat sheet

| Desktop assistant | State / action |
|---|---|
| Double-click | Open or hide the chat window |
| Drag | Move the assistant or dock it at a supported edge |
| Hold and release | Dictate into the chat input |
| Hover over peers | Expand the group and click a peer to chat |
| Classic bubble | Blue when idle, spinning gear while working, amber when waiting for you |
| Right-click | Open chat / switch model / wardrobe / settings / quit |

| Chat window | Action |
|---|---|
| Approval card | ✓ Approve / grant session full-access / ✗ reject with a reason (the reason goes back to the model) |
| Question card | Pick an option or type your own — the agent waits |
| Interrupt a turn | The send button becomes stop, or press Esc (completed output is kept) |
| Type while busy | Messages queue up and flush one by one after the turn |
| Send an image | Ctrl/⌘+V paste, drag & drop, or the + picker (≤8) |
| Sessions | Top-bar switcher; "new session" archives instead of wiping; distill any session into a `session-` skill |
| Generate media | Pick a media model in the 🎬 dropdown and just ask ("draw me a …") |

## Configuration

```jsonc
{
  "LLM": {
    "BaseUrl": "https://api.deepseek.com/v1",
    "ApiKey": "sk-your-own-key-here",   // or DEEPSEEK_API_KEY / AGENTBROOK__LLM__APIKEY
    "DefaultModel": "deepseek-flash",
    "Models": ["deepseek-flash", "deepseek-v4-pro"]
  },
  "Agent": {
    "Instructions": "…",                 // capability boundaries + working principles
    "WorkspaceRoot": "../AgentBrook.Agent/workspace",
    "RequireApprovalTools": ["run_command", "create_skill", "install_skill", "mcp_add_server", "spawn_worker"],
    "WorkerCapabilityCeiling": "all",     // shell / mcp / all: what spawn_worker may ever grant
    "WorkerTaskTimeoutSeconds": 600,      // per-task timeout (partial result kept, queue continues)
    "WorkerResultMaxChars": 6000,         // truncation for results returned to the main agent
    "WorkerApprovalMode": "ask",          // ask = escalate each sensitive call; deny = fail closed
    "WorkerMaxRounds": 12,                // max approval rounds per worker task
    "WorkerCompactChars": 60000,          // worker session compaction threshold (0 = off)
    "VisionModel": null,                  // model used by vision_check; null = the current chat model
    "SummaryMaxChars": 4000,              // character cap for the rolling summary
    "AutoContinueMode": "smart",          // smart = semantic recheck before continuing; on = regex only; off = no auto-continue
    "ModelContextTokens": {},             // model name -> context window in tokens; falls back to the character budget when unset
    "SessionVersionKeep": 10              // version snapshots kept per session; older ones are reclaimed in the background after startup
  },
  "MCP": { "Servers": [ /* filesystem enabled; fetch and github as examples. Enable/disable/uninstall from Settings → Capabilities & Extensions → MCP Management (writes overrides/tombstones to workspace/mcp-user.json; applies when Helper restarts) */ ] },
  "Token": {
    "ServiceUrl": "http://127.0.0.1:5300",        // billing/purchase service (trial cards, top-ups)
    "RelayApiBase": "http://127.0.0.1:5200",      // OpenAI-compatible relay used by the AgentBrook provider
    "RelayPublicUrl": "https://api.agentbrook.com" // public relay endpoint pre-filled by onboarding
  }
}
```

Runtime state is generated automatically and stays out of version control:

| Path | Contents |
|---|---|
| `workspace/session.json` | Conversation archive, restored on restart |
| `workspace/sessions/<id>/transcript.jsonl` | Per-message raw session record (user and assistant messages, `original` text when displayed text differs, attachment metadata and multimodal content; repeated text keeps each entry) |
| `workspace/sessions/<id>/working.md`, `notes.md`, `session-summary.txt` | Working / session notes and the generated session summary (editable from "Manage memory" in the session list) |
| `workspace/sessions/.history.sqlite` | SQLite FTS5 history-search index (incremental over transcripts; damaged files are quarantined and rebuilt from the raw records) |
| `workspace/sessions/active.txt` | Active session ID (restored on startup; background updates never change the selection) |
| `workspace/.history-startup` | History replay startup guard marker (enables safe mode after consecutive unfinished startups; removed once replay succeeds or the app exits cleanly) |
| `workspace/memory/projects/<project-name SHA-256>.md` | Shared project notes for linked sessions (same-named sessions in a workspace share them; clear the project name to unlink) |
| `workspace/models.json` | Model provider configuration (including the optional transcription model) |
| `workspace/model-pricing.json` | Cached model prices for the model dropdown (input / cache-hit / output price, default-price flag, off-peak rules, specs; 7-day rolling cache, refreshed in the background) |
| `workspace/mcp-user.json` | User-level MCP config: servers added by the agent (`mcp_add_server`), enable/disable overrides from the settings page (same-name override) and uninstall tombstones for app-level entries (`Removed`); takes effect when Helper restarts |
| `workspace/voice/voice-log.txt` | Voice input diagnostic log (capture sizes, engine, failure codes; never audio content) |
| `workspace/crash/` | Crash reports: pending/report records, runtime log `helper.log` and session sentinel (masked; analyzed and submitted on next launch) |
| `workspace/models/asr/` | Local speech-recognition model files (downloaded from the plugin server, SHA-256 verified) |
| `workspace/models/tts/`, `workspace/voice/tts-log.txt` | Voice-announce model files (SHA-256 verified) and announce diagnostic log (synth/play timings and error codes; never the spoken text) |
| `workspace/.ctx-archive/` | Archive: tool results older than two user turns are folded into placeholders that carry a path, and the early conversation trimmed away during compaction is stored here too (one folder per session, retrievable with `read_file`; removed when the session is deleted) |
| `workspace/memory/archive/` | Automatic backups taken before `memory_write` overwrites a memory file (latest 20 per file) |
| `workspace/memory/organize.json` | Idle memory organization settings (enabled, model, idle cycle / new-turn thresholds, quiet time, daily budgets, allowed hours, excluded sessions; no API keys) |
| `workspace/memory/consolidation.sqlite` | Derived memory index for idle organization (source cursors, pending slices, verbatim quotes with provenance, review state, budgets, FTS5 index; the raw transcript is never modified) |
| `workspace/memory/organize-decisions.json` | Organization review decisions (confirmed / rejected / revoked item fingerprints, no message text; reapplied after a rebuild) |
| `workspace/settings.json` | Assistant name, language, custom prompt, interface theme |
| `workspace/bubble-mascot-v1.json` | Desktop bubble wardrobe appearance (whether the droplet is active, body/hat/coat indices, still mode and whether to share the outfit with paired peers; a random preset is picked and saved on first launch) |
| `workspace/a2a/mascot.png` | 128×128 transparent droplet portrait composed from the local outfit (synced to paired peers via the profile endpoint; not published while sharing is off or the classic bubble is active) |
| `workspace/im/config.json` | IM channels and authorization mode (`InteractionMode`: `chat` default / `auto` auto-approve) |
| `workspace/memory/`, `skills/`, `attachments/`, `projects/` | Memory, skills, attachments, team projects (`projects/<date>-<id>/` holds `workers/<name>/` with its own memory and `session.json`, plus `shared/`, `messages/` bus and `audit.log`) |

## Built-in tools

Around 70 tools ship with the core, grouped by surface:

| Surface | Tools |
|---|---|
| **Files** | `list_dir` `read_file` `write_file` `append_file` — all sandboxed to the workspace; `read_file` pages with `offset` and refuses text files over 32 MB |
| **Shell** | `run_command` — timeout, output truncation (head and tail kept, error lines first), `tail_lines` / `grep` filters, refusal of destructive patterns, approval-gated; recognizes missing tools/runtimes, permission and macOS automation/accessibility denials, unavailable workspaces, timeouts and abnormal exits, returning targeted guidance (with a bubble hint at most once per 15 seconds in local turns) |
| **Memory** | `memory_read` `memory_write` `memory_append` `memory_search` `memory_pin` — pinned and recent entries injected in full, the rest title-only and searchable |
| **History & notes** | `history_search` `history_read` `notes_read` `recall_search` `recall_read` — search and read the current session's raw history (including compacted turns) and working / session / project notes; when memory organization is enabled, search layered memory quotes and read source messages back by reference |
| **Delegation** | `delegate_task` — hands a sub-task to a sub-agent with its own isolated context and returns only the conclusion; `capabilities` can request shell or MCP access (needs your approval) |
| **Skills** | `list_skills` `load_skill` `create_skill` `install_skill` `skill_market` |
| **MCP** | `mcp_list_servers` `mcp_add_server` `mcp_call` `mcp_tool_help` — plus every tool the configured servers expose |
| **Team** | `start_project` `spawn_worker` `assign_task` `wait_workers` `list_tasks` `pause_worker` `resume_worker` `stop_worker` `close_project` `project_report` `send_to_worker` `broadcast_to_workers` `list_workers` `read_shared` (workers' own `send_message`/`check_messages`) — background-parallel crews with pause/resume/stop, escalation approvals routed to you, and per-worker result files |
| **Media** | `media_generate` — image/video/audio generation through the selected media model (async task submit + polling; cross-model calls need approval) |
| **Artifacts** | `register_artifact` — register a deliverable (path + a specific purpose; generic descriptions are rejected) for the artifacts card shown under the final reply |
| **Vision** | `vision_check` — hand one image to the current chat model (or `Agent:VisionModel`) and get an answer to a question about it |
| **Browser** (plugin) | `browser_open` `browser_status` `browser_close` `browser_navigate` `browser_back` `browser_snapshot` `browser_click` `browser_fill` `browser_drag` `browser_submit` `browser_extract` `browser_scroll` `browser_wait` `browser_login` — local conversations only; `browser_submit` asks for your confirmation once before it runs; `browser_drag` covers sliders, sorting, canvases and HTML5 drag-and-drop |
| **Interaction** | `ask_user` — suspends the turn for a real answer |
| **A2A** | `a2a_status` `a2a_list_peers` `a2a_pair` `a2a_send_message` `a2a_send_all` `a2a_send_file` `a2a_create_group` `a2a_group_send` `a2a_group_rename` `a2a_list_groups` `a2a_report_daily_sales` — LAN discovery, pairing, messaging, files, groups and business scenarios |

## Plugin development

Capabilities are plugged in, not patched in: **privacy masking, speech recognition, IM channels** — each one is an independent plugin (`src/AgentBrook.Plugin.*`) loaded through a collectible `AssemblyLoadContext`, installed and enabled from Settings → Capabilities & Extensions → Plugin Management without restarting the Helper.

**Developing a plugin requires strictly following the plugin development guide — [doc/19-plugin-development-guide.md](doc/19-plugin-development-guide.md).** It is normative, not advisory. Every rule there is backed by a real incident, and violating any red line gets a plugin rejected — it fails to load, crashes the host process, or breaks installation from the plugin market:

- **No self-built `HttpClient`** — all downloads go through `host.Download` (progress, timeouts, atomic temp files centralized in the host).
- **Zero residue after `ShutdownAsync`** — no background threads, timers or native sessions may survive; shutdown must be idempotent and fast.
- **Never ship host-shared contract assemblies** inside the plugin package, and the plugin's references to them must stay at `1.0.0.0` (a leaked `VERSION` env var once compiled them as `1.0.17.0` → `Unable to load ... Version=1.0.17.0`).
- **Contract objects are `init`-property only** — no positional records with defaults; existing positional records are extended with non-positional `init` members.
- **New contract types go in the lowest assembly** that already is referenced — never introduce an assembly cycle.
- **Native runtimes are process-wide singletons** — declare `runtimes/{rid}/native` in `deps.json` and align the version with existing plugins (the first-loaded OnnxRuntime wins; a mismatched version surfaced as `System.ExecutionEngineException`).
- **Models and data packs are published on the plugin server** and verified against a baked-in SHA-256 — no runtime links to third-party sources.
- **Release `sha256`/`size` in `index.json` are computed from the actual zip** (`tools/plugin-publish/rebuild-plugin-index.py --check` must be clean before upload).

## Repository layout

```
AgentBrook-Helper/
├── AgentBrook.slnx                  ← solution
├── assets/                          ← README visuals
├── tools/GroupSyncRepro/            ← headless regression harness for the group pipeline
├── tools/im/                        ← isolated build (validate.sh) + channel plugin release (publish-im-plugins.sh)
└── src/
    ├── AgentBrook.Agent.Core/       ← the agent (shared by every host)
    │   ├── BrookAgent.cs            ← event-driven agent; RunAsync yields BrookEvent
    │   ├── IBrookInteraction.cs     ← HITL abstraction (approval / ask_user)
    │   ├── Infrastructure/          ← workspace sandbox, agent factory, provider settings,
    │   │                              artifact collector, workspace temp cleaner, long-output
    │   │                              truncation & streaming capture, workspace usage scan,
    │   │                              unpaired tool-call history repair (ToolCallHistoryRepair)
    │   ├── Memory/  Skills/  Tools/  Team/  Mcp/  Configuration/
    ├── AgentBrook.Agent/            ← console host (REPL)
    ├── AgentBrook.A2A.Core/         ← A2A protocol core (Peer/Group sessions, events, identity)
    ├── AgentBrook.A2A.Transport/    ← A2A transport (signing, pairing, discovery, group sync)
    ├── AgentBrook.Runtime/          ← versioned session commits (CURRENT/revision CAS), blob store, recovery, old-snapshot reclamation
    ├── AgentBrook.Runtime.Abstractions/ ← commit/recovery/blob/execution contracts
    ├── AgentBrook.Messaging/        ← IM domain: inbox/outbox (idempotent), routes, delivery state machine
    ├── AgentBrook.Messaging.Abstractions/ ← channel/sink/delivery contracts
    ├── AgentBrook.Agent.IM/         ← MAF session codec + versioned session store adapter
    ├── AgentBrook.Plugin.Hosting/   ← plugin host: ALC isolation, credentials, network allow-list, blob/webhook
    ├── AgentBrook.Plugin.Hosting.Abstractions/ ← host extension contracts
    ├── AgentBrook.Plugin.Browser/   ← browser automation plugin (Playwright driver in the package; Chromium engine installed on demand)
    ├── AgentBrook.Plugin.Im.Telegram/ ← Telegram channel plugin (long polling, attachments, files)
    ├── AgentBrook.Plugin.Im.Bridge/ ← bridge channel plugin (same-machine third-party bridge)
    ├── AgentBrook.Plugin.Im.Weixin/ ← WeChat channel plugin (iLink/ClawBot: long polling, QR login, media both ways)
    └── AgentBrook.Helper/           ← desktop host (Avalonia); macOS + Windows
        ├── App.axaml(.cs) / Program.cs ← app entry & lifecycle (quit protection, single instance)
        ├── Core/Im/                 ← IM composition root: settings, gateway, composition, turn executor,
        │                              session factory, blob/approval hosts
        ├── Core/                    ← controllers & A2A glue: AssistantController (shared by bubble
        │                              and window), A2AExtensionController (groups/discovery/compression/
        │                              update), GroupAutoTalkProcessor (anti-loop gates), A2AAgentTools,
        │                              A2ARemoteMessageProcessor, LocalApiServer,
        │                              WorkspaceVersionGc (old-snapshot reclaim after startup)
        ├── Core/Voice/              ← voice pipeline: MicRecorder (AVAudioEngine/WASAPI capture),
        │                              VoiceInput (gating/transcription/draft merge), AudioFrontend, AsrService
        ├── Windows/                 ← every window: BubbleWindow (split into partials: dock/
        │                              hit-test/orbit/peer ring/plugins/positioning/toast/visual/voice/wardrobe),
        │                              MainWindow (stream/@-mentions/approval cards/hold-to-talk),
        │                              ModelSettingsWindow, SettingsWindow (settings, incl. Workspace Usage & Wardrobe),
        │                              OnboardingWindow, A2ASessionWindow, WindowBase
        ├── Views/                   ← conversation controls: MarkdownView (hand-written renderer),
        │                              MediaBlock, InteractionCard, ArtifactPanel (per-turn deliverables),
        │                              PeerIconView (emoji/image icons), LanPeerBubbles (peer droplet bubbles and layout),
        │                              MascotView / MascotPalette (droplet renderer and outfit palette),
        │                              MascotPortrait / A2AAvatarView (workspace droplet avatars and PNG composition)
        ├── Assets/Mascot/           ← layered droplet PNG artwork (body / hat / coat / eyes)
        ├── Support/                 ← trilingual I18n, ModelCatalog, AutoStart, UiPrefs,
        │                              ClientFingerprint (trial-card anti-duplicate), NotifySound
        ├── Environment/             ← environment checks with one-click repair
        ├── Update/AutoUpdater.cs    ← daily update check, chunked download; runs the installer on Windows, swaps the bundle on macOS
        ├── installer/setup.iss     ← Windows installer script (Inno Setup; relaunches Helper after a silent update)
        └── build-mac-app.sh / publish-helper.ps1 ← macOS / Windows packaging (Windows produces both the zip and the installer)
```

## Roadmap

- **Multimodal, phase two**: a standalone media layer with a resumable task pipeline, a dedicated generation panel, in-window video/audio playback, an independent media-credit ledger (reserve → settle → release), and dedicated music/TTS adapters.
- **A2A beyond the LAN**: NAT traversal, a public node registry, and automatic coordinator fail-over.

## Security

- **The shell tool has real system access.** Timeouts, output truncation, destructive-pattern refusal and approval gating mitigate this; production deployments should run in a container or restricted account.
- **File tools are sandboxed.** Every resolved path must lie inside the workspace, and binary files are refused when read as text.
- **Update packages are verified before they run.** Every package carries a SHA256 checksum that is verified after download; on Windows an installer without a checksum is never run. The official update service is reached over HTTPS.
- **Never commit a real API key.** The committed `appsettings.json` is redacted; prefer environment variables.

## License

[MIT](./LICENSE)
