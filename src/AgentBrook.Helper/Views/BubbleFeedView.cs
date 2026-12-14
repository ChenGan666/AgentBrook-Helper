using System;
using System.Collections.Generic;
using System.Text;
using AgentBrook.Helper.Support;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace AgentBrook.Helper.Views;

/// <summary>过程行类型：说明文本（模型自然语言）与思考/日志/失败，只影响颜色与换行方式。</summary>
internal enum BubbleFeedLineKind
{
    Thinking,   // 思考（按秒原地刷新，工具调用即定格）
    Narration,  // 说明/反馈文本（模型边做边说的自然语言，可多行换行）
    Log,        // 诊断日志（MCP 连接失败等，不含执行命令）
    Error,      // 回合失败
}

/// <summary>一行过程文本。</summary>
internal sealed class BubbleFeedLine
{
    public string Text { get; set; } = "";
    public BubbleFeedLineKind Kind { get; init; }
}

/// <summary>
/// 气泡过程滚动卡的行模型（无 UI 依赖，便于单测）：
/// · 只收「说明/反馈」文本，不收工具命令、工具结果与最终回答；
/// · 说明段在工具调用边界定格成行（每段一行，之后的叙述另起一行）；
/// 行数上限 <see cref="MaxLines"/> 是内存安全上限，实际高度裁剪由视图按像素做。
/// </summary>
internal sealed class BubbleFeedModel
{
    /// <summary>行数安全上限（说明段多时兜底；正常 1-3 行）。</summary>
    public const int MaxLines = 6;

    private readonly List<BubbleFeedLine> _lines = new();

    public IReadOnlyList<BubbleFeedLine> Lines => _lines;
    public bool IsThinking { get; private set; }
    public bool HasContent => _lines.Count > 0;

    /// <summary>最后一行类型：失败/停止等异常收尾时据此决定收卡前是否留出可读时间。</summary>
    public BubbleFeedLineKind? LastLineKind => _lines.Count > 0 ? _lines[^1].Kind : null;

    public void Clear()
    {
        _lines.Clear();
        IsThinking = false;
    }

    /// <summary>一次模型调用开始：追加思考行并启动秒数刷新（重复的 Thinking 通知不叠加行）。</summary>
    public void BeginThinking()
    {
        if (IsThinking)
        {
            return;
        }
        IsThinking = true;
        Append(new BubbleFeedLine
        {
            Text = I18n.T("ui.thinking.values", 0),
            Kind = BubbleFeedLineKind.Thinking,
        });
    }

    /// <summary>刷新思考行秒数；未在思考中返回 false（定时器据此停摆）。</summary>
    public bool SetThinkingSeconds(int seconds)
    {
        if (!IsThinking)
        {
            return false;
        }
        // 思考中不会有其它追加（工具边界即 EndThinking），最后一行必然是思考行
        if (_lines.Count > 0 && _lines[^1].Kind == BubbleFeedLineKind.Thinking)
        {
            _lines[^1].Text = I18n.T("ui.thinking.values", seconds);
        }
        return true;
    }

    /// <summary>定格思考行（文本保留，只停止秒数刷新）。</summary>
    public void EndThinking() => IsThinking = false;

    /// <summary>工具/失败边界：思考与本段说明都定格，之后的叙述另起一行。</summary>
    public void SealNarration() => EndThinking();

    /// <summary>追加一段说明/反馈文本（已在工具边界定格的整段叙述）。</summary>
    public void AppendNarration(string text) =>
        Append(new BubbleFeedLine { Text = text, Kind = BubbleFeedLineKind.Narration });

    public void AppendLog(string text) =>
        Append(new BubbleFeedLine { Text = text, Kind = BubbleFeedLineKind.Log });

    public void AppendError(string message) =>
        Append(new BubbleFeedLine { Text = I18n.T("ui.feed.failed.value", message), Kind = BubbleFeedLineKind.Error });

    /// <summary>高度超限时移除最旧一行（视图按像素裁剪调用）；只剩最后一行时不再移除。</summary>
    public bool RemoveOldest()
    {
        if (_lines.Count <= 1)
        {
            return false;
        }
        _lines.RemoveAt(0);
        return true;
    }

    private void Append(BubbleFeedLine line)
    {
        _lines.Add(line);
        while (_lines.Count > MaxLines)
        {
            RemoveOldest();
        }
    }
}

/// <summary>
/// 气泡下方的「过程说明」滚动卡（宽度由底部容器决定，通常 228）：
/// 显示模型边做边说的说明/反馈文本（工具调用边界定格成行、新段追加到底部、超高时旧行退出），
/// 不显示工具命令、工具结果与最终回答；整卡淡入淡出（不参与命中，不抢气泡的拖动/双击/长按）。
/// </summary>
internal sealed class BubbleFeedView : Border
{
    private static readonly TimeSpan FadeDuration = TimeSpan.FromMilliseconds(160);

    /// <summary>卡片内容区高度上限（约 8 行 12px 文本）：超出时从最旧行开始移除。</summary>
    private const double MaxContentHeight = 140;

    private const double ContentWidth = 208;   // 卡宽 228 - 左右内边距 10×2

    private readonly BubbleFeedModel _model = new();
    private readonly StackPanel _stack;
    private readonly List<TextBlock> _blocks = new();
    private readonly List<BubbleFeedLineKind> _blockKinds = new();   // 行被裁掉后索引会上移：样式必须跟随最新行的类型
    private readonly DispatcherTimer _thinkTimer;
    private readonly DispatcherTimer _hideTimer;
    private readonly StringBuilder _stream = new();   // 当前段流式文本（未定格：不显示，可能是最终回答）
    private DateTime _thinkStart;
    private bool _suppressed;   // 主窗口激活：只跟踪模型、不显示（见 SetSuppressed）

    /// <summary>淡出结束、窗口可收缩时触发（高度/命中区/紧凑模式需要重算）。</summary>
    public event Action? Hidden;

    public BubbleFeedView()
    {
        IsVisible = false;
        IsHitTestVisible = false;   // 过程信息只读：不抢气泡的拖动/双击/长按语音
        Background = UiTheme.B(ThemeToken.BgToast);
        CornerRadius = new CornerRadius(12);
        Padding = new Thickness(10, 7);
        Opacity = 0;
        Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = OpacityProperty,
                Duration = FadeDuration,
                Easing = new Avalonia.Animation.Easings.SineEaseOut(),
            },
        };
        _stack = new StackPanel { Spacing = 3 };
        Child = _stack;

        _thinkTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _thinkTimer.Tick += (_, _) =>
        {
            if (!_model.SetThinkingSeconds((int)(DateTime.Now - _thinkStart).TotalSeconds))
            {
                _thinkTimer.Stop();
                return;
            }
            Sync();
        };

        _hideTimer = new DispatcherTimer { Interval = FadeDuration };
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            IsVisible = false;
            IsEnding = false;
            _model.Clear();
            Sync();
            Hidden?.Invoke();
        };
    }

    /// <summary>卡片当前是否需要占据窗口空间（淡出过程中仍算，避免窗口提前收缩打断动画）。</summary>
    public bool IsActive => !_suppressed && (IsVisible || _model.HasContent);

    /// <summary>最后一行类型（null=无内容）：失败/日志收尾时窗口层据此延迟收卡。</summary>
    public BubbleFeedLineKind? LastLineKind => _model.LastLineKind;

    /// <summary>模型是否还有过程内容（不受抑制影响：主窗口激活时也在跟踪）。</summary>
    public bool HasTrackedContent => _model.HasContent;

    /// <summary>是否处于「主窗口激活、不上屏」的抑制态。</summary>
    public bool IsSuppressed => _suppressed;

    /// <summary>是否已进入收卡流程（TurnCompleted 与 Idle 会先后各触发一次，避免重复启动淡出）。</summary>
    public bool IsEnding { get; private set; }

    /// <summary>
    /// 主窗口激活期间不显示过程卡（过程信息只在主窗口非活动窗口下上气泡）：
    /// 抑制期间仍照常跟踪行模型，主窗口失活时立即显示当前过程；抑制时立即隐藏（不做淡出，属主动切换上下文）。
    /// </summary>
    public void SetSuppressed(bool suppressed)
    {
        if (_suppressed == suppressed)
        {
            return;
        }
        _suppressed = suppressed;
        if (suppressed)
        {
            _hideTimer.Stop();
            var wasVisible = IsVisible;
            IsVisible = false;
            Opacity = 0;
            if (wasVisible)
            {
                Hidden?.Invoke();
            }
            return;
        }
        if (_model.HasContent && !IsEnding)
        {
            Show();
        }
    }

    public void BeginThinking()
    {
        Show();
        _model.BeginThinking();
        Sync();
        _thinkStart = DateTime.Now;
        if (!_thinkTimer.IsEnabled)
        {
            _thinkTimer.Start();
        }
    }

    /// <summary>
    /// 流式文本增量：只累计，不上屏——回合最后一段是最终回答（结果），只有被工具调用边界
    /// 定格成「说明段」的内容才显示（见 <see cref="SealNarration"/>）。
    /// </summary>
    public void AppendStreamText(string delta)
    {
        if (!string.IsNullOrEmpty(delta))
        {
            _stream.Append(delta);
        }
    }

    /// <summary>工具调用边界：把累计文本定格为一段说明并上屏（空段只定格思考行）。</summary>
    public void SealNarration()
    {
        var text = _stream.ToString().Trim();
        _stream.Clear();
        _model.SealNarration();
        if (text.Length > 0)
        {
            _model.AppendNarration(text);
        }
        Sync();
    }

    /// <summary>丢弃未定格的流式文本（回合结束：最后一段是最终回答，结果不进气泡）。</summary>
    public void DiscardStream() => _stream.Clear();

    public void AppendLog(string text)
    {
        Show();
        _model.AppendLog(text);
        Sync();
    }

    public void AppendError(string message)
    {
        _thinkTimer.Stop();
        Show();
        _model.AppendError(message);
        Sync();
    }

    /// <summary>所有任务处理结束：定格并淡出隐藏（无内容时只清状态）。重复调用无副作用。</summary>
    public void End()
    {
        _thinkTimer.Stop();
        _stream.Clear();
        if (!IsVisible)
        {
            _model.Clear();
            Sync();
            return;
        }
        if (IsEnding)
        {
            return;
        }
        IsEnding = true;
        _hideTimer.Stop();
        _hideTimer.Start();
        Opacity = 0;
    }

    /// <summary>立即清空并隐藏（新会话 / 清屏事件）。</summary>
    public void ClearNow()
    {
        _thinkTimer.Stop();
        _hideTimer.Stop();
        _stream.Clear();
        var wasVisible = IsVisible;
        _model.Clear();
        Sync();
        IsVisible = false;
        Opacity = 0;
        IsEnding = false;
        if (wasVisible)
        {
            Hidden?.Invoke();
        }
    }

    private void Show()
    {
        _hideTimer.Stop();
        IsEnding = false;
        if (_suppressed)
        {
            return;   // 主窗口激活：只更新模型，不上屏（失活时 SetSuppressed(false) 会补显示）
        }
        if (!IsVisible)
        {
            IsVisible = true;
            Opacity = 0;
            Dispatcher.UIThread.Post(() => Opacity = 1, DispatcherPriority.Background);
            return;
        }
        Opacity = 1;
    }

    /// <summary>把行模型同步到控件（逐行改文本，多退少补），再按像素高度裁掉最旧行。</summary>
    private void Sync()
    {
        while (_blocks.Count > _model.Lines.Count)
        {
            _stack.Children.RemoveAt(_stack.Children.Count - 1);
            _blocks.RemoveAt(_blocks.Count - 1);
            _blockKinds.RemoveAt(_blockKinds.Count - 1);
        }
        for (var i = 0; i < _model.Lines.Count; i++)
        {
            var line = _model.Lines[i];
            var view = i >= _blocks.Count ? null : _blocks[i];
            if (view is null)
            {
                view = new TextBlock();
                _blocks.Add(view);
                _blockKinds.Add(line.Kind);
                _stack.Children.Add(view);
                ApplyKind(view, line.Kind);
            }
            else if (_blockKinds[i] != line.Kind)
            {
                // 最旧行被裁掉后文本整体上移：换行/行数/颜色按新类型重设
                _blockKinds[i] = line.Kind;
                ApplyKind(view, line.Kind);
            }
            if (view.Text != line.Text)
            {
                view.Text = line.Text;
            }
        }
        TrimToHeight();
    }

    /// <summary>内容超过高度上限时从最旧行开始移除（只剩一行时保留，超长由 TextBlock 自身截断）。</summary>
    private void TrimToHeight()
    {
        if (_model.Lines.Count <= 1)
        {
            return;
        }
        _stack.Measure(new Size(ContentWidth, double.PositiveInfinity));
        if (_stack.DesiredSize.Height <= MaxContentHeight)
        {
            return;
        }
        if (_model.RemoveOldest())
        {
            Sync();   // 移除后重新同步与测量
        }
    }

    /// <summary>按行类型设置排版（每次同步都重设：行被裁掉后索引上移，块会承接新类型的文本）。</summary>
    private static void ApplyKind(TextBlock block, BubbleFeedLineKind kind)
    {
        block.FontSize = 12;
        block.MaxLines = kind switch
        {
            BubbleFeedLineKind.Narration => 6,   // 单段说明最多 6 行，超长省略号收尾
            BubbleFeedLineKind.Error => 3,
            _ => 1,
        };
        block.TextWrapping = kind switch
        {
            BubbleFeedLineKind.Narration or BubbleFeedLineKind.Error => TextWrapping.Wrap,
            _ => TextWrapping.NoWrap,
        };
        block.TextTrimming = TextTrimming.CharacterEllipsis;
        block.Opacity = 0.95;
        block.Foreground = BrushFor(kind);
    }

    private static IBrush BrushFor(BubbleFeedLineKind kind) => UiTheme.B(kind switch
    {
        BubbleFeedLineKind.Error => ThemeToken.RedTextPale,
        BubbleFeedLineKind.Narration => ThemeToken.TextMain,      // 说明/反馈正文：可读性优先
        _ => ThemeToken.TextSecondary,                            // 思考/日志：弱化
    });
}
