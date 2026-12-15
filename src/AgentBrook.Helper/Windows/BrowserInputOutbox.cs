using AgentBrook.Plugin.Abstractions;

namespace AgentBrook.Helper.Windows;

/// <summary>
/// 面板输入的串行发送队列（06 §3）：按下/移动/抬起必须按原顺序下发，否则快速点击可能变成
/// 「先抬起再按下」，拖动会丢段。连续指针移动只保留最新一条，避免队列越积越长。
/// </summary>
public sealed class BrowserInputOutbox
{
    private readonly List<BrowserInputEvent> _items = [];

    public int Count => _items.Count;

    public void Add(BrowserInputEvent input)
    {
        if (input.Kind == BrowserInputKind.PointerMove && _items.Count > 0
            && _items[^1].Kind == BrowserInputKind.PointerMove)
        {
            _items[^1] = input;
            return;
        }
        _items.Add(input);
    }

    public bool TryTake(out BrowserInputEvent input)
    {
        if (_items.Count == 0)
        {
            input = null!;
            return false;
        }
        input = _items[0];
        _items.RemoveAt(0);
        return true;
    }

    public void Clear() => _items.Clear();
}
