using System.Runtime.InteropServices;
using Avalonia.Controls;

namespace AgentBrook.Helper.Support;

/// <summary>
/// 「任务产物」面板停在主窗口下方的 macOS 原生辅助：
/// AppKit 点击窗口会把它提到最前（并成为 key），Avalonia 层的 Activate() 在 Activated 回调里同步调用
/// 会被窗口激活事务吞掉（真机 harness 实测不可靠），且会先露出一帧面板盖在主窗口上；
/// 因此用 NSWindow orderWindow:relativeTo:（NSWindowBelow + 主窗口 windowNumber）在回调里同步压回主窗口之下，
/// 调用方再异步 Activate() 把 key 还给主窗口（面板 ShowActivated=False，点击靠 acceptsFirstMouse 直通，实测点击仍生效）。
/// 非 macOS 不调用（Windows 走 Topmost 瞬时翻转，激活等点击指针抬起后再还主窗口）。
/// </summary>
internal static class ArtifactsPanelNative
{
    private const string LibObjC = "/usr/lib/libobjc.A.dylib";
    private const nint NSWindowBelow = -1;

    [DllImport(LibObjC)] private static extern IntPtr sel_registerName(string sel);
    [DllImport(LibObjC, EntryPoint = "objc_msgSend")] private static extern nint MsgSendInt(IntPtr self, IntPtr sel);
    [DllImport(LibObjC, EntryPoint = "objc_msgSend")] private static extern void MsgSendOrder(IntPtr self, IntPtr sel, nint place, nint otherWindowNumber);

    /// <summary>把面板窗口同步排到主窗口之下。句柄/窗口号不可用或调用失败时返回 false（调用方仍会 Activate 主窗口兜底）。</summary>
    public static bool OrderWindowBelow(Window panel, Window main)
    {
        if (!OperatingSystem.IsMacOS()) return false;
        try
        {
            var ph = panel.TryGetPlatformHandle();
            var mh = main.TryGetPlatformHandle();
            if (ph is null || mh is null || ph.Handle == IntPtr.Zero || mh.Handle == IntPtr.Zero) return false;
            var mainNumber = MsgSendInt(mh.Handle, sel_registerName("windowNumber"));
            if (mainNumber == 0) return false;
            MsgSendOrder(ph.Handle, sel_registerName("orderWindow:relativeTo:"), NSWindowBelow, mainNumber);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
