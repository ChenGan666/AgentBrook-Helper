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
    internal sealed record Appearance(bool Enabled, Outfit Look, bool Still, bool Share = true);
    private Appearance _appearance = new(true, Wardrobe.Preset(0), false);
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
        _motionDelay.Tick += (_, _) =>
        {
            _motionDelay.Stop();
            if (_appearance.Enabled) UpdateMascot();
        };
        Closed += (_, _) => _motionDelay.Stop();
        // Keep the existing startup ring, voice wave and pointer handlers above the new layer.
        _root.Children.Insert(_root.Children.IndexOf(_body) + 1, _mascot);
        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty && _appearance.Enabled) UpdateMascot();
        };
        Opened += (_, _) => { if (_appearance.Enabled) UpdateMascot(); };
        if (UiPrefs.Load<Appearance>(AppearanceFile) is
            { } saved && Wardrobe.Valid(saved.Look))
        {
            _appearance = saved;
        }
        else if (!UiPrefs.Exists(AppearanceFile))
        {
            // Pick a dressed preset once per workspace. Never reroll a saved classic or custom look.
            _appearance = new(true, Wardrobe.Preset(Random.Shared.Next(1, Wardrobe.Count)), false);
            UiPrefs.Save(AppearanceFile, _appearance);
        }
        ApplyAppearance();
    }

    private void ApplyAppearance()
    {
        _motionDelay.Stop();
        var enabled = _appearance.Enabled;
        App.A2A.Controller.PublishMascot(enabled ? _appearance.Look : null, _appearance.Share);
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
        UpdateWindowLayoutMode();
        UpdateClickThroughRegion();
    }

    private readonly Avalonia.Threading.DispatcherTimer _motionDelay = new()
    {
        Interval = TimeSpan.FromMilliseconds(100)
    };

    private void QueueTaskMotion(BrookRunState state)
    {
        if (_mascotState == state) return;
        var previous = _mascotState;
        _mascotState = state;
        _motionDelay.Stop();
        if (_voiceRecording || _voiceVisualActive) return;
        // Short tool calls should not whip the whole body back and forth.
        if (previous is BrookRunState.Thinking or BrookRunState.CallingTool &&
            state is BrookRunState.Thinking or BrookRunState.CallingTool)
            _motionDelay.Start();
        else
            UpdateMascot();
    }

    private bool _organizing;
    internal void Organizing(bool active)
    {
        _organizing = active && _controller.Agent?.Organizer?.Status.Running == true;
        if (_appearance.Enabled) UpdateMascot();
    }

    private void UpdateMascot()
    {
        var motion = _voiceVisualActive || _voiceRecording ? ActivityMode.Listen : _mascotState switch
        {
            BrookRunState.Thinking => ActivityMode.Think,
            BrookRunState.CallingTool => ActivityMode.Tool,
            BrookRunState.AwaitingApproval or BrookRunState.AwaitingUserAnswer => ActivityMode.Ask,
            BrookRunState.Idle when _organizing => ActivityMode.Organize,
            _ => ActivityMode.Idle
        };
        if (motion == ActivityMode.Organize) SyncMascotPose();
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
        if (_organizing)
        {
            var center = GetBubbleCenter();
            _mascot.NearBottom = ScreenOf(center) is { } screen &&
                center.Y >= screen.WorkingArea.Bottom - DesktopPixels(BubbleHalf + DockSnapSlack);
        }
        if (_lastPose == (side, _dockExpanded)) return;
        _lastPose = (side, _dockExpanded);
        _mascot.Dock(side, _dockExpanded);
    }
}
