using AgentBrook.Helper.Support;
using AgentBrook.Helper.Core;
using AgentBrook.Helper.Views;
using System.Runtime.InteropServices;

namespace AgentBrook.Helper.Windows;

// Windows 透明区域点击穿透：命中区限定为气泡本体（含光晕/轨道/伙伴头像）与提示卡区域。
public partial class BubbleWindow
{
    /// <summary>
    /// 将气泡窗口的命中区域限定为可见的气泡本体（含光晕/轨道）和提示卡区域，
    /// 其余透明区域不再拦截鼠标，使气泡下方的桌面程序可被正常点击。
    /// 仅在 Windows 生效；macOS 的透明窗口默认已可穿透。
    /// </summary>
    private void UpdateClickThroughRegion()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        var handle = TryGetPlatformHandle()?.Handle;
        if (handle is not { } hwnd || hwnd == IntPtr.Zero)
        {
            return;
        }
        try
        {
            var scale = RenderScaling;
            // Keep room for the largest orbit chip even before it appears.
            var cxd = WindowWidth / 2 + _rootShift.X;
            var cyd = BubbleOffsetY + BubbleHalf + _rootShift.Y;
            IntPtr Circle(double x, double y, double radius) => CreateEllipticRgn(
                (int)Math.Floor((x - radius) * scale), (int)Math.Floor((y - radius) * scale),
                (int)Math.Ceiling((x + radius) * scale), (int)Math.Ceiling((y + radius) * scale));
            var hRgn = Circle(cxd, cyd, 54);
            void Include(IntPtr part)
            {
                CombineRgn(hRgn, hRgn, part, RGN_OR);
                DeleteObject(part);
            }
            foreach (var (_, x, y) in _pluginIconHosts)
                Include(Circle(x + 13, y + 13, 18));

            // 气泡下方内容栈（过程滚动卡 + 提示卡）：居中 228 宽，从容器顶部偏移开始
            // （气泡缩小后上贴；有伙伴头像时下移），高度取实际渲染高度
            var bottomHeight = _bottomStack.Bounds.Height;
            if (bottomHeight > 0)
            {
                const double bottomWidth = 228;
                var bottomTopDip = _bottomStack.Margin.Top;
                const double bottomLeftDip = (WindowWidth - bottomWidth) / 2.0;
                var bottomLeft = (int)Math.Round(bottomLeftDip * scale);
                var bottomTop = (int)Math.Round(bottomTopDip * scale);
                var bottomRight = (int)Math.Round((bottomLeftDip + bottomWidth) * scale);
                var bottomBottom = (int)Math.Round((bottomTopDip + bottomHeight) * scale);
                var hRect = CreateRectRgn(bottomLeft, bottomTop, bottomRight, bottomBottom);
                CombineRgn(hRgn, hRgn, hRect, RGN_OR);
                DeleteObject(hRect);
            }

            if (_peerBubbles is { } peers && _peerLayer.IsVisible)
            {
                var px = WindowWidth / 2 + _peerShift.X;
                var py = BubbleOffsetY + BubbleHalf + _peerShift.Y;
                if (peers.HitRadius > 0)
                    Include(Circle(px, py, peers.HitRadius));
                else
                    foreach (var (x, y, radius) in peers.VisibleSlots())
                        Include(Circle(px + x, py + y, radius));
            }

            // SetWindowRgn causes a native position/paint cycle even for equal regions.
            // Keep ownership until Windows has actually accepted a different region.
            var current = CreateRectRgn(0, 0, 0, 0);
            try
            {
                if (GetWindowRgn(hwnd, current) != 0 && EqualRgn(current, hRgn)) return;
                if (SetWindowRgn(hwnd, hRgn, true) != 0) hRgn = IntPtr.Zero;
            }
            finally
            {
                DeleteObject(current);
                if (hRgn != IntPtr.Zero) DeleteObject(hRgn);
            }
        }
        catch
        {
            // 平台 API 失败时回退到原始矩形窗口，不阻断主流程
        }
    }

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateEllipticRgn(int nLeftRect, int nTopRect, int nRightRect, int nBottomRect);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRectRgn(int nLeftRect, int nTopRect, int nRightRect, int nBottomRect);

    [DllImport("gdi32.dll")]
    private static extern int CombineRgn(IntPtr hrgnDest, IntPtr hrgnSrc1, IntPtr hrgnSrc2, int fnCombineMode);

    [DllImport("gdi32.dll")]
    private static extern int DeleteObject(IntPtr hObject);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, [MarshalAs(UnmanagedType.Bool)] bool bRedraw);

    [DllImport("user32.dll")]
    private static extern int GetWindowRgn(IntPtr hWnd, IntPtr hRgn);

    [DllImport("gdi32.dll")]
    private static extern bool EqualRgn(IntPtr a, IntPtr b);

    private const int RGN_OR = 2;
}
