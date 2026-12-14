using System.Threading;

namespace AgentBrook.Helper.Core.Browser;

/// <summary>
/// 回合级调用来源标记（05 §1）：宿主没有回合元数据，本地回合由 `UserSaid` 的同步处理器打标；
/// 标记随执行上下文流进工具调用。每回合一个新实例 + 只在回合进行中认可，防止标记泄漏到派生流程或回合结束后。
/// </summary>
public static class BrowserTurnOrigin
{
    private static readonly AsyncLocal<object?> Ambient = new();
    private static volatile object? _active;
    private static volatile string _sessionId = "";
    private static long _turn;
    private static Func<bool>? _isTurnActive;

    /// <summary>由宿主集成代码配置「回合进行中」的判据（如 AssistantController.Busy）。</summary>
    public static void Configure(Func<bool> isTurnActive) => _isTurnActive = isTurnActive;

    /// <summary>本地回合开始（只在 UserSaid 同步处理器里调用）。</summary>
    public static void Begin(string sessionId)
    {
        var mark = new object();
        _active = mark;
        Ambient.Value = mark;
        _sessionId = sessionId;
        Interlocked.Increment(ref _turn);
    }

    /// <summary>当前调用是否处于可信的本地交互回合；外部来源与回合结束后的残留都返回 null。</summary>
    public static (string SessionId, long Turn)? TryGetLocalTurn()
    {
        var mark = Ambient.Value;
        if (mark is null || !ReferenceEquals(mark, _active)) return null;
        if (_isTurnActive?.Invoke() != true) return null;
        return (_sessionId, Interlocked.Read(ref _turn));
    }
}
