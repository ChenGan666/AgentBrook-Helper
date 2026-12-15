using AgentBrook.Agent;
using AgentBrook.Helper.Core;
using AgentBrook.Helper.Views;
using Avalonia.Threading;

namespace AgentBrook.Helper.Windows;

// 气泡下方「过程说明」滚动卡：显示主 Agent 边做边说的说明/反馈文本（模型自然语言），
// 只显示过程说明、不显示执行命令（工具名/参数）与工具结果，也不显示最终回答；
// 只在主窗口非活动窗口时上屏，所有任务处理结束即隐藏。
// 数据源只订阅既有公开事件（EventRaised / StateChanged），不改动主窗口与轨道的既有逻辑。
public partial class BubbleWindow
{
    /// <summary>失败/停止收尾的可读停留：这类错误行若随 Idle 立刻淡出会一闪而过。</summary>
    private static readonly TimeSpan FeedErrorLinger = TimeSpan.FromSeconds(4);

    private BubbleFeedView? _feed;
    private DispatcherTimer? _feedLinger;

    private void InitFeed()
    {
        _feed = new BubbleFeedView();
        _bottomStack.Children.Insert(0, _feed);   // 位于提示卡（审批/提问）之上、气泡之下
        _feed.Hidden += () => Dispatcher.UIThread.Post(UpdateBottomArea, DispatcherPriority.Background);
        _controller.EventRaised += OnFeedEvent;
        _controller.StateChanged += OnFeedStateChanged;

        // 过程卡只在主窗口非活动窗口下显示：主窗口激活/失活时立即同步（对话窗在气泡之前创建并挂接）
        if (_controller.ConversationWindow is { } conversation)
        {
            conversation.Activated += OnConversationActivityChanged;
            conversation.Deactivated += OnConversationActivityChanged;
            Closed += (_, _) =>
            {
                conversation.Activated -= OnConversationActivityChanged;
                conversation.Deactivated -= OnConversationActivityChanged;
            };
        }
    }

    /// <summary>主窗口当前是否处于活动窗口（是则气泡不显示过程说明——主窗口自己会展示）。</summary>
    private bool ConversationIsActive => _controller.ConversationWindow is { IsVisible: true, IsActive: true };

    private void OnConversationActivityChanged(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(SyncFeedVisibility);

    /// <summary>按主窗口活动状态同步过程卡显隐（抑制期间模型照常跟踪，失活即补显示）。</summary>
    private void SyncFeedVisibility()
    {
        if (_feed is null)
        {
            return;
        }
        _feed.SetSuppressed(ConversationIsActive);
        UpdateBottomArea();
    }

    private void OnFeedEvent(BrookEvent e) => Dispatcher.UIThread.Post(() => ApplyFeedEvent(e));

    private void ApplyFeedEvent(BrookEvent e)
    {
        if (_feed is null)
        {
            return;
        }
        if (e is not BrookEvent.TurnCompleted)
        {
            StopFeedLinger();   // 又有过程信息：取消上一轮异常收尾的停留
        }
        _feed.SetSuppressed(ConversationIsActive);   // 主窗口激活时只跟踪不上屏
        switch (e)
        {
            case BrookEvent.TextDelta delta:
                // 说明/反馈文本（模型在工具之间写给用户的叙述）：同段流式增长，工具开始即分段
                _feed.AppendStreamText(delta.Text);
                break;

            case BrookEvent.ToolStarted tool:
                if (tool.Name == "__clear__")
                {
                    _feed.ClearNow();
                    UpdateBottomArea();
                    return;
                }
                if (tool.Name.StartsWith("log:", StringComparison.Ordinal))
                {
                    var line = tool.Name["log:".Length..];
                    // 完全访问的自动批准留痕等审计日志只进主窗口执行卡，不上气泡
                    if (AssistantController.IsBubbleHiddenLog(line))
                    {
                        return;
                    }
                    // 启动期诊断日志（MCP 连接失败等）仍只进主窗口；处理中的日志才滚进气泡
                    // （按 Busy 判定而非可见性：主窗口激活期间也照常跟踪，失活后可补显示）
                    if (_controller.Busy || _feed.HasTrackedContent)
                    {
                        _feed.AppendLog(line);
                        UpdateBottomArea();
                    }
                    return;
                }
                // 工具边界：当前说明段定格（工具命令本身不上气泡），之后的叙述另起一行
                _feed.SealNarration();
                UpdateBottomArea();
                break;

            case BrookEvent.ToolCompleted:
                break;   // 工具结果不进气泡：只显示过程说明

            case BrookEvent.Failed fail:
                _feed.SealNarration();
                _feed.AppendError(fail.Message);
                UpdateBottomArea();
                break;

            case BrookEvent.TurnCompleted:
                _feed.DiscardStream();   // 未定格的最后一段是最终回答（结果），不进气泡
                FeedFinished();
                break;
        }
    }

    private void OnFeedStateChanged(BrookRunState state, string? detail) => Dispatcher.UIThread.Post(() =>
    {
        if (_feed is null)
        {
            return;
        }
        switch (state)
        {
            case BrookRunState.Thinking:
                StopFeedLinger();
                _feed.SetSuppressed(ConversationIsActive);
                _feed.BeginThinking();
                UpdateBottomArea();
                break;
            case BrookRunState.Idle:
                FeedFinished();   // 所有任务处理结束：隐藏
                break;
        }
    });

    /// <summary>回合结束：正常完成立即淡出；失败/停止收尾先留 4 秒可读再收卡。
    /// 窗口高度/命中区在淡出完成（Hidden 事件）后再收缩。</summary>
    private void FeedFinished()
    {
        if (_feed is null || _feed.IsEnding)
        {
            return;
        }
        _feed.DiscardStream();
        if (!_feed.HasTrackedContent)
        {
            _feed.End();
            Dispatcher.UIThread.Post(UpdateBottomArea, DispatcherPriority.Background);
            return;
        }
        _feedLinger?.Stop();
        // 主窗口激活时气泡本就不显示：直接收卡（无内容可读，不需要停留期）
        if (!_feed.IsSuppressed && _feed.LastLineKind is BubbleFeedLineKind.Error or BubbleFeedLineKind.Log)
        {
            _feedLinger ??= CreateFeedLingerTimer();
            _feedLinger.Stop();
            _feedLinger.Start();
            return;
        }
        _feed.End();
        Dispatcher.UIThread.Post(UpdateBottomArea, DispatcherPriority.Background);
    }

    private DispatcherTimer CreateFeedLingerTimer()
    {
        var timer = new DispatcherTimer { Interval = FeedErrorLinger };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            _feed?.End();
            Dispatcher.UIThread.Post(UpdateBottomArea, DispatcherPriority.Background);
        };
        return timer;
    }

    /// <summary>新回合开始：取消异常收尾的停留计时，避免把新过程卡收掉。</summary>
    private void StopFeedLinger() => _feedLinger?.Stop();

    /// <summary>过程卡显示/隐藏后重算窗口自动高度、紧凑模式与命中区（Windows 命中区不含卡片会被裁掉）。</summary>
    private void UpdateBottomArea()
    {
        EnsureAutoHeight();
        UpdateWindowLayoutMode();
        UpdateClickThroughRegion();
    }
}
