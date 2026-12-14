namespace AgentBrook.Helper.Windows;

/// <summary>
/// B6：面板像素 → 页面 CSS 坐标映射（06 §3）。面板与图片同一局部 DIP，禁止重复乘 DPR；
/// 留白与非 [0,1) 命中一律丢弃，不夹到页面边缘。
/// </summary>
public static class BrowserViewportMapper
{
    /// <summary>映射指针位置；返回 false 表示落在留白/尺寸无效，应丢弃，不转发给页面。</summary>
    public static bool TryMap(double panelWidth, double panelHeight, int jpegWidth, int jpegHeight,
        int viewportWidth, int viewportHeight, double x, double y, out double cssX, out double cssY)
    {
        cssX = cssY = 0;
        if (panelWidth <= 0 || panelHeight <= 0 || jpegWidth <= 0 || jpegHeight <= 0
            || viewportWidth <= 0 || viewportHeight <= 0)
        {
            return false;
        }
        var scale = Math.Min(panelWidth / jpegWidth, panelHeight / jpegHeight);
        var left = (panelWidth - jpegWidth * scale) / 2;
        var top = (panelHeight - jpegHeight * scale) / 2;
        var u = (x - left) / (jpegWidth * scale);
        var v = (y - top) / (jpegHeight * scale);
        if (u < 0 || u >= 1 || v < 0 || v >= 1) return false;
        cssX = u * viewportWidth;
        cssY = v * viewportHeight;
        return true;
    }
}
