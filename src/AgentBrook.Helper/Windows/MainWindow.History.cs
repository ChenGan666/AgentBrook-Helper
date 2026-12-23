using AgentBrook.Helper.Support;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using static AgentBrook.Agent.Infrastructure.CoreStrings;

namespace AgentBrook.Helper.Windows;

public partial class MainWindow
{
    private const int PageSize = 40;
    private readonly Dictionary<string, CancellationTokenSource> _bookmarkWrites = [];
    private bool _scrolledAwayFromTop;

    internal async Task<bool> OpenEvidenceAsync(AgentBrook.Agent.Memory.MemoryHit hit)
    {
        if (_controller.Agent is not { Organizer: { } service } agent || _controller.Busy ||
            await Task.Run(() => service.Preview(hit.Id)) == null ||
            !await _controller.SwitchSessionAsync(hit.Session)) return false;
        ClearChatForSessionSwitch(agent.CurrentSessionTitle);
        var index = agent.TranscriptPosition(hit.Sequence);
        if (index < 0 || agent.CurrentSessionId != hit.Session) return false;
        DisplayPage(index);
        return true;
    }

    private void RestoreHistorySafely()
    {
        try { RebuildStageRail(); }
        catch (Exception ex) { Console.Error.WriteLine($"[history] stages: {ex}"); }
        try { RestorePage(); }
        catch (Exception ex)
        {
            _loadingOlderHistory = false;
            Console.Error.WriteLine($"[history] replay: {ex}");
            ShowHistoryRecovery(_controller.Agent!.CurrentSessionId);
        }
    }

    private void ShowHistoryRecovery(string sessionId)
    {
        var retry = new Button
        {
            Content = L("恢复上次会话", "Restore previous session", "Pulihkan sesi sebelumnya"),
            HorizontalAlignment = HorizontalAlignment.Center
        };
        var status = new TextBlock
        {
            Text = L("已跳过历史回放，原始记录已保留。", "History replay skipped. Original messages are preserved.",
                "Riwayat dilewati. Pesan asli tetap tersimpan."),
            TextWrapping = Avalonia.Media.TextWrapping.Wrap
        };
        _chatPanel!.Children.Add(status);
        _chatPanel.Children.Add(retry);

        retry.Click += async (_, _) =>
        {
            if (_controller.Busy || _controller.Agent == null) return;
            retry.IsEnabled = false;
            try
            {
                if (await _controller.SwitchSessionAsync(sessionId))
                    ClearChatForSessionSwitch(_controller.CurrentSessionTitle);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[history] recovery: {ex}");
                status.Text = L("恢复失败，请稍后重试。", "Restore failed. Try again later.", "Gagal memulihkan. Coba lagi nanti.");
            }
            finally { retry.IsEnabled = true; }
        };
    }

    private void RestorePage()
    {
        var total = _controller.TranscriptCount;
        var agent = _controller.Agent!;
        var mark = agent.LegacySessions.ReadPosition(agent.CurrentSessionId);
        if (mark >= 0 && mark < total) DisplayPage(mark);
        else DisplayPage(Math.Max(0, total - PageSize), tail: true);
    }

    private Button PageButton(string text, string tag, Action action)
    {
        var button = new Button { Content = text, Tag = tag, HorizontalAlignment = HorizontalAlignment.Center };
        button.Click += (_, _) => action();
        return button;
    }

    private void UpdatePageButtons()
    {
        var children = _chatPanel!.Children;
        foreach (var button in children.Where(c => c.Tag as string is "older" or "newer").ToList())
            children.Remove(button);
        if (_historyStart > 0)
            children.Insert(0, PageButton(L("↑ 加载更早消息", "↑ Earlier messages", "↑ Pesan sebelumnya"),
                "older", LoadOlderHistory));
        if (_historyEnd < _controller.TranscriptCount)
        {
            var actions = new StackPanel { Tag = "newer", Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center, Spacing = 8 };
            actions.Children.Add(PageButton(L("下一页", "Next page", "Berikutnya"), "next", () =>
                DisplayPage(_historyEnd)));
            actions.Children.Add(PageButton(L("回到最新", "Latest", "Terbaru"), "latest", () =>
                DisplayPage(Math.Max(0, _controller.TranscriptCount - PageSize), tail: true)));
            children.Add(actions);
        }
    }

    private void DisplayPage(int start, bool tail = false)
    {
        if (_controller.HasPendingApproval) return;
        var generation = ++_pageGeneration;
        _loadingOlderHistory = true;
        _scrolledAwayFromTop = false;
        var total = _controller.TranscriptCount;
        _historyStart = Math.Clamp(start, 0, total);
        _historyEnd = Math.Min(total, _historyStart + PageSize);
        var batch = _controller.GetTranscriptRange(total - _historyEnd, _historyEnd - _historyStart);
        var panel = _chatPanel!;
        foreach (var child in panel.Children.Where(c => c.Tag as string is "history" or "msg").ToList())
            panel.Children.Remove(child);
        _stageAnchors.Clear();
        foreach (var item in batch)
            panel.Children.Add(BuildTranscriptItem(item.Role, item.Text, item.Artifacts));
        UpdatePageButtons();
        Dispatcher.UIThread.Post(() =>
        {
            if (generation != _pageGeneration) return;
            if (tail)
            {
                _chatScroll!.ScrollToEnd();
                _scrolledAwayFromTop = _chatScroll.Offset.Y > 24;
            }
            else _chatScroll!.ScrollToHome();
            _loadingOlderHistory = false;
        }, DispatcherPriority.Background);
    }

    private void SyncHistoryCursor()
    {
        if (!_controller.Ready || _chatPanel!.Children.Any(c => c.Tag as string == "newer")) return;
        _historyEnd = _controller.TranscriptCount;
        if (!_controller.Busy) TrimChatHistory();
    }

    private void OnChatScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        UpdateActiveStageFromScroll();
        if (_loadingOlderHistory || _controller.Agent is not { } agent) return;
        var sv = _chatScroll!;
        if (sv.Extent.Height <= sv.Viewport.Height) return;
        if (sv.Offset.Y > 24) _scrolledAwayFromTop = true;
        if (_scrolledAwayFromTop && sv.Offset.Y <= 24 && e.OffsetDelta.Y < 0 && _historyStart > 0)
        {
            LoadOlderHistory();
            return;
        }
        var anchor = _historyStart;
        foreach (var child in _chatPanel!.Children)
        {
            if (child.Tag as string is not ("history" or "msg")) continue;
            if (child.Bounds.Bottom > sv.Offset.Y) break;
            anchor++;
        }
        if (sv.Offset.Y + sv.Viewport.Height >= sv.Extent.Height - 8 && _historyEnd >= _controller.TranscriptCount)
            anchor = -1;
        SavePositionLater(agent.LegacySessions, agent.CurrentSessionId, anchor);
    }

    private async void SavePositionLater(AgentBrook.Agent.Infrastructure.SessionStore store, string id, int anchor)
    {
        if (_bookmarkWrites.TryGetValue(id, out var pending)) pending.Cancel();
        using var cts = new CancellationTokenSource();
        _bookmarkWrites[id] = cts;
        try
        {
            await Task.Delay(200, cts.Token);
            store.SavePosition(id, anchor);
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { Console.Error.WriteLine($"[position] {e.Message}"); }
        finally { if (_bookmarkWrites.GetValueOrDefault(id) == cts) _bookmarkWrites.Remove(id); }
    }

    private void LoadOlderHistory()
    {
        if (_loadingOlderHistory || _historyStart <= 0 || _controller.HasPendingApproval) return;
        var start = Math.Max(0, _historyStart - PageSize);
        if (_historyEnd - start > PageSize * 3)
        {
            if (!_controller.Busy) DisplayPage(start);
            return;
        }
        var batch = _controller.GetTranscriptRange(_controller.TranscriptCount - _historyStart, _historyStart - start);
        if (batch.Count == 0) return;
        var generation = ++_pageGeneration;
        _loadingOlderHistory = true;
        var height = _chatScroll!.Extent.Height;
        var offset = _chatScroll.Offset.Y;
        for (int i = 0; i < batch.Count; i++)
            _chatPanel!.Children.Insert(i, BuildTranscriptItem(batch[i].Role, batch[i].Text, batch[i].Artifacts));
        _historyStart -= batch.Count;
        UpdatePageButtons();
        Dispatcher.UIThread.Post(() =>
        {
            if (generation != _pageGeneration) return;
            _chatScroll.Offset = new Vector(0, Math.Max(0, offset + _chatScroll.Extent.Height - height));
            _loadingOlderHistory = false;
        }, DispatcherPriority.Background);
    }

    // 不能从历史和直播的接缝处移除气泡，否则向上翻页会跳过中间的消息。
    private void TrimChatHistory()
    {
        var children = _chatPanel!.Children;
        if (children.Count <= 300 || _controller.HasPendingApproval || _controller.Busy) return;
        foreach (var child in children.ToList())
        {
            if (child is Border { Classes: var cls } && cls.Contains("card") && !cls.Contains("resolved")) continue;
            if (!ReferenceEquals(child, _thinkLine) && !ReferenceEquals(child, _modelConfigurationCard))
                children.Remove(child);
        }
        DisplayPage(Math.Max(0, _controller.TranscriptCount - PageSize), tail: true);
    }
}
