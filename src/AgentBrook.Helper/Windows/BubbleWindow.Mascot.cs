using AgentBrook.Agent;
using AgentBrook.Helper.Support;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using MascotLab;
using Edge = MascotLab.Edge;

namespace AgentBrook.Helper.Windows;

public partial class BubbleWindow
{
    private const string AppearanceFile = "bubble-mascot-v1.json";
    internal sealed record Appearance(bool Enabled, Outfit Look, bool Still);
    private Appearance _appearance = new(false, new Outfit(), false);
    private BrookRunState _mascotState = BrookRunState.Idle;
    private readonly MascotView _mascot = new() { IsVisible = false };
    private (Edge Side, bool Expanded)? _lastPose;
    internal Appearance CurrentAppearance => _appearance;

    internal bool TryApplyMascot(Appearance appearance)
    {
        if (_voiceRecording || _voiceVisualActive) return false;
        _appearance = appearance;
        ApplyAppearance();
        UiPrefs.Save(AppearanceFile, appearance);
        return true;
    }

    private void InitMascot()
    {
        // Keep the existing startup ring, voice wave and pointer handlers above the new layer.
        _root.Children.Insert(_root.Children.IndexOf(_body) + 1, _mascot);
        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty && _appearance.Enabled) UpdateMascot();
        };
        Opened += (_, _) => { if (_appearance.Enabled) UpdateMascot(); };
        if (UiPrefs.Load<Appearance>(AppearanceFile) is
            { Look: { Body: >= 0 and < 5, Hat: >= 0 and < 4, Coat: >= 0 and < 4 } } saved)
        {
            _appearance = saved;
            if (saved.Enabled) ApplyAppearance();
        }
    }

    private void ApplyAppearance()
    {
        var enabled = _appearance.Enabled;
        StopGearSpin();
        _lastVisualState = null;
        _mascot.IsVisible = enabled;
        _root.Background = enabled ? Brushes.Transparent : null;
        _body.IsVisible = _glowOuter.IsVisible = _bubbleIcon.IsVisible = !enabled;
        _workOverlay.IsVisible = false;
        if (_root.RenderTransform is TransformGroup transforms && transforms.Children[0] is ScaleTransform scale)
        {
            scale.ScaleX = scale.ScaleY = enabled ? 0.95 : 0.72;
        }
        if (enabled)
        {
            _lastPose = null;
            SyncMascotPose();
            UpdateMascot();
        }
        else
        {
            _mascot.Apply(_appearance.Look, ActivityMode.Idle, true);
            SetState(_mascotState, null);
            if (_mascotState == BrookRunState.Idle) ApplyIdentityUi();
        }
        UpdateClickThroughRegion();
    }

    private void UpdateMascot()
    {
        var motion = _voiceVisualActive || _voiceRecording ? ActivityMode.Listen : _mascotState switch
        {
            BrookRunState.Thinking => ActivityMode.Think,
            BrookRunState.CallingTool => ActivityMode.Tool,
            BrookRunState.AwaitingApproval or BrookRunState.AwaitingUserAnswer => ActivityMode.Ask,
            _ => ActivityMode.Idle
        };
        _mascot.Apply(_appearance.Look, motion, _appearance.Still || !IsVisible);
    }

    private void SyncMascotPose()
    {
        if (!_appearance.Enabled) return;
        var side = _dockEdge switch
        {
            DockEdge.Left => Edge.Left,
            DockEdge.Right => Edge.Right,
            DockEdge.Top => Edge.Top,
            _ => Edge.Free
        };
        if (_lastPose == (side, _dockExpanded)) return;
        _lastPose = (side, _dockExpanded);
        _mascot.Dock(side, _dockExpanded);
    }
}
