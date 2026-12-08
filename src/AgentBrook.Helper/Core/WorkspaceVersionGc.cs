using AgentBrook.Runtime;
using AgentBrook.Helper.Core.Im;

namespace AgentBrook.Helper.Core;

/// <summary>
/// 版本快照回收的宿主入口（doc/Capability/01 §8.1）。回收器本身在 <see cref="SessionGarbageCollector"/>（AgentBrook.Runtime）。
/// <para>启动触发：订阅 <see cref="AssistantController.StartupFinished"/>（既有公开事件）→ 等 IM 组合启动完成
/// （版本化存储在那里装配，恢复对账在它之前跑完）→ 后台执行一次，结果写 IM 诊断日志。进程内只自动跑一次。</para>
/// <para>IM 未启用时没有版本化存储（<c>versioned.flag</c> 与 versions/ 目录都只在 IM 组合里产生），这里什么都不做。</para>
/// <para>设置页「工作区占用」的预览与手动清理也走 <see cref="RunAsync"/>。</para>
/// </summary>
internal static class WorkspaceVersionGc
{
    private static int s_autoRuns;

    /// <summary>启动终态之后等多久再回收：让启动期的会话载入、模型握手先走，回收不急。</summary>
    internal static TimeSpan StartupDelay { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>订阅启动事件（App 组合根调用一次）。</summary>
    internal static void Init(AssistantController controller)
    {
        controller.StartupFinished += () => _ = RunOnceAfterStartupAsync();
    }

    /// <summary>启动触发的回收：进程内只自动跑一次（启动事件有三个出口，模型重载等也可能再次走到终态）。</summary>
    internal static async Task RunOnceAfterStartupAsync()
    {
        if (Interlocked.Exchange(ref s_autoRuns, 1) == 1) return;
        try
        {
            var keep = SafeKeep();
            await Task.Delay(StartupDelay).ConfigureAwait(false);
            var report = await RunAsync(keep, dryRun: false).ConfigureAwait(false);
            if (report is null) return;
            ImDiag.Log($"[gc] 版本快照回收完成：{report.Versions} 个版本 / {report.Bytes / 1024.0 / 1024.0:F1} MB"
                       + $"（{report.CollectedSessions} 个会话，每会话保留 {report.Keep} 个）"
                       + (report.SkippedSessions > 0 ? $"；{report.SkippedSessions} 个会话跳过（正在执行回合或 CURRENT 异常）" : ""));
        }
        catch (Exception ex)
        {
            ImDiag.Log($"[gc] 版本快照回收失败（不影响使用）：{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// 执行回收（或预览）。IM 未启用 / 组合未就绪 / 出错 → null（调用方按"无可回收"处理）。
    /// </summary>
    internal static async Task<SessionGcReport?> RunAsync(int keep, bool dryRun)
    {
        try
        {
            var result = await ImComposition.EnsureStartedAsync().ConfigureAwait(false);
            var store = result.Enabled ? ImComposition.Instance?.VersionedStoreInternal : null;
            if (store is null) return null;
            var collector = new SessionGarbageCollector(store.FileSystem, store.Coordinator, store.Journal);
            var report = await collector.RunAsync(dryRun, Math.Max(0, keep)).ConfigureAwait(false);
            ImDiag.Log($"[gc] 版本快照{(dryRun ? "预览" : "回收")}：{report.Versions} 个版本 / {report.Bytes / 1024.0 / 1024.0:F1} MB"
                       + $"，扫描 {report.Sessions.Count} 个会话，跳过 {report.SkippedSessions} 个");
            return report;
        }
        catch (Exception ex)
        {
            ImDiag.Log($"[gc] 版本快照{(dryRun ? "预览" : "回收")}失败：{ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>启动配置里的保留数；读不到配置时用默认值（回收绝不能因为配置问题而停摆或变成"全删"）。</summary>
    internal static int SafeKeep()
    {
        try
        {
            var keep = AssistantController.LoadStartupConfig().Agent.SessionVersionKeep;
            return keep < 0 ? SessionGarbageCollector.DefaultKeep : keep;   // 负数没有意义：按默认值，不能被理解成"全删"
        }
        catch
        {
            return SessionGarbageCollector.DefaultKeep;
        }
    }

    /// <summary>测试用：清掉"进程内只跑一次"的标记。</summary>
    internal static void ResetForTests() => s_autoRuns = 0;
}
