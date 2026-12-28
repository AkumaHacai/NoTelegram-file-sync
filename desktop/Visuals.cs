using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI.ViewManagement;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private readonly UISettings _motionSettings = new();
    private readonly List<(UIElement Element, KeyFrameAnimation Animation)> _motion = [];
    private bool _windowActive;
    private bool _visualsClosed;

    private void SetupVisuals()
    {
        SetupWindowSize();

        Activated += (_, args) =>
        {
            _windowActive = args.WindowActivationState != WindowActivationState.Deactivated;
            UpdateMotion();
            QuestionVisibilityChanged();
        };
        AppWindow.Changed += (_, args) =>
        {
            if (args.DidVisibilityChange || args.DidPresenterChange)
            {
                UpdateMotion();
                QuestionVisibilityChanged();
            }
        };
        Welcome.Loaded += (_, _) => UpdateMotion();
        Welcome.Unloaded += (_, _) => StopMotion();
        Welcome.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => UpdateMotion());
        Viewport.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => UpdateMotion());
        _motionSettings.AnimationsEnabledChanged += AnimationPreferenceChanged;
        Closed += (_, _) =>
        {
            _visualsClosed = true;
            _motionSettings.AnimationsEnabledChanged -= AnimationPreferenceChanged;
            StopMotion();
        };
    }

    private void AnimationPreferenceChanged(UISettings sender, UISettingsAnimationsEnabledChangedEventArgs args) =>
        DispatcherQueue.TryEnqueue(UpdateMotion);

    private void UpdateMotion()
    {
        if (_visualsClosed || !_windowActive || !Welcome.IsLoaded || !AppWindow.IsVisible ||
            Welcome.Visibility != Visibility.Visible || Viewport.Visibility != Visibility.Visible ||
            AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } ||
            !_motionSettings.AnimationsEnabled)
        {
            StopMotion();
            return;
        }
        if (_motion.Count != 0) return;

        // Only the artwork moves. The compositor owns all curves, so no frame
        // timer, XAML layout work or repeated allocation on the UI thread.
        var compositor = CompositionTarget.GetCompositorForCurrentThread();
        var gentle = compositor.CreateCubicBezierEasingFunction(new(.42f, 0), new(.58f, 1));
        void Track(UIElement element, KeyFrameAnimation animation, string target, double seconds)
        {
            animation.Target = target;
            animation.Duration = TimeSpan.FromSeconds(seconds);
            animation.IterationBehavior = AnimationIterationBehavior.Forever;
            animation.StopBehavior = AnimationStopBehavior.SetToInitialValue;
            element.StartAnimation(animation);
            _motion.Add((element, animation));
        }

        // The sheet peeks out just after the pocket rises and slips behind it.
        void Lift(UIElement layer, float distance, float peak)
        {
            var move = compositor.CreateVector3KeyFrameAnimation();
            move.InsertKeyFrame(0, Vector3.Zero);
            move.InsertKeyFrame(peak, new Vector3(0, -distance, 0), gentle);
            move.InsertKeyFrame(1, Vector3.Zero, gentle);
            Track(layer, move, "Translation", 5.6);
        }
        Lift(FolderLayer, 6, .46f);
        Lift(DocumentLayer, 8, .57f);
    }

    private void StopMotion()
    {
        foreach (var (element, animation) in _motion)
        {
            element.StopAnimation(animation);
            element.Translation = Vector3.Zero;
            element.Opacity = 1;
            animation.Dispose();
        }
        _motion.Clear();
    }
}
