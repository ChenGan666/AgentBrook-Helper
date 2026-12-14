using AgentBrook.Helper.Support;
using AgentBrook.Plugin.Abstractions;
using Avalonia.Controls;

namespace AgentBrook.Helper.Windows;

/// <summary>B6：浏览器镜像面板入口（纯新增 partial）。插件未安装/停用时隐藏按钮。</summary>
public partial class MainWindow
{
    private BrowserPanelWindow? _browserPanel;
    private bool _browserRegistryHooked;

    private void InitBrowserPanel()
    {
        if (this.FindControl<Button>("BrowserBtn") is not { } button) return;
        button.Click += (_, _) => ToggleBrowserPanel();
        _controller.ReadyChanged += UpdateBrowserButton;
        UpdateBrowserButton();
    }

    private void UpdateBrowserButton()
    {
        var registry = _controller.Agent?.PluginManager?.Registry;
        if (registry is not null && !_browserRegistryHooked)
        {
            _browserRegistryHooked = true;
            registry.VersionChanged += () => Avalonia.Threading.Dispatcher.UIThread.Post(UpdateBrowserButton);
        }
        var installed = registry?.GetCapability<IBrowserAutomationCapability>() is not null;
        if (this.FindControl<Button>("BrowserBtn") is { } button) button.IsVisible = installed;
        if (!installed && _browserPanel is { } panel)
        {
            panel.Close();
            _browserPanel = null;
        }
    }

    private void ToggleBrowserPanel()
    {
        if (_browserPanel is { IsVisible: true })
        {
            _browserPanel.Close();   // 关闭面板只结束观察，不关闭会话
            return;
        }
        // 已关闭的窗口不能再次 Show（Avalonia 会静默/抛错），每次打开都新建实例
        var panel = new BrowserPanelWindow(_controller);
        panel.Closed += (_, _) =>
        {
            if (ReferenceEquals(_browserPanel, panel)) _browserPanel = null;
        };
        _browserPanel = panel;
        panel.Show(this);
    }
}
