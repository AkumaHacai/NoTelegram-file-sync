using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.UI.ViewManagement;
using WinRT.Interop;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private readonly UISettings _motionSettings = new();
    private readonly List<(UIElement Element, KeyFrameAnimation Animation)> _motion = [];
    private bool _windowActive;
    private bool _visualsClosed;

    private static SolidColorBrush IconInk(Windows.UI.Color tile)
    {
        static double Linear(byte channel)
        {
            double value = channel / 255.0;
            return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        }

        double luminance = 0.2126 * Linear(tile.R) + 0.7152 * Linear(tile.G) + 0.0722 * Linear(tile.B);
        double blackContrast = (luminance + 0.05) / 0.05;
        double whiteContrast = 1.05 / (luminance + 0.05);
        return new SolidColorBrush(blackContrast >= whiteContrast ? Microsoft.UI.Colors.Black : Microsoft.UI.Colors.White);
    }

    private void SetupVisuals()
    {
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
        }
        // Keep the 820 × 610 composition intact on displays with less available
        // space. The Viewbox applies the same scale to labels and controls.
        var bounds = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        double dpiScale = GetDpiForWindow(WindowNative.GetWindowHandle(this)) / 96.0;
        double fit = Math.Min((bounds.Width - 36) / PageRoot.Width, (bounds.Height - 36) / PageRoot.Height);
        double scale = Math.Min(dpiScale, fit);
        // The title bar already belongs to our XAML surface. ResizeClient would
        // add the standard caption a second time above and below the artwork.
        AppWindow.Resize(new SizeInt32((int)Math.Round(PageRoot.Width * scale)+2,
            (int)Math.Round(PageRoot.Height * scale)+2));
        AppWindow.Move(new PointInt32(bounds.X + (bounds.Width - AppWindow.Size.Width) / 2,
            bounds.Y + (bounds.Height - AppWindow.Size.Height) / 2));

        Activated += (_, args) =>
        {
            _windowActive = args.WindowActivationState != WindowActivationState.Deactivated;
            UpdateMotion();
        };
        AppWindow.Changed += (_, args) =>
        {
            if (args.DidVisibilityChange || args.DidPresenterChange) UpdateMotion();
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
        void Track(UIElement element, KeyFrameAnimation animation, string target, double seconds, double delay = 0)
        {
            animation.Target = target;
            animation.Duration = TimeSpan.FromSeconds(seconds);
            animation.DelayTime = TimeSpan.FromSeconds(delay);
            animation.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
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

        for (int i = 0; i < Particles.Children.Count; i++)
        {
            var particle = Particles.Children[i];
            var drift = compositor.CreateVector3KeyFrameAnimation();
            float side = i % 2 == 0 ? 1 : -1;
            drift.InsertKeyFrame(0, new Vector3(-3 * side, 12, 0));
            drift.InsertKeyFrame(.52f, new Vector3(3 * side, -1, 0), gentle);
            drift.InsertKeyFrame(1, new Vector3(6 * side, -16, 0), gentle);

            var fade = compositor.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(0, 0);
            fade.InsertKeyFrame(.32f, .98f, gentle);
            fade.InsertKeyFrame(.54f, .83f, gentle);
            fade.InsertKeyFrame(.92f, 0, gentle);
            fade.InsertKeyFrame(1, 0);

            double seconds = 4.1 + (i % 3) * .68;
            double delay = i * .48;
            Track(particle, drift, "Translation", seconds, delay);
            Track(particle, fade, "Opacity", seconds, delay);
        }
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
