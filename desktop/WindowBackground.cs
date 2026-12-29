using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI.Composition;
using Windows.UI.Composition.Desktop;
using WinRT;
using WinRT.Interop;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    // The Windows compositor resizes the frame before WinUI presents its next
    // frame. Keep a solid visual behind XAML, sized by Windows even during a drag.
    [ComImport,Guid("29E691FA-4567-4DCA-B319-D0F207EB6807"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICompositorDesktopInterop
    {
        void CreateDesktopWindowTarget(nint window,[MarshalAs(UnmanagedType.Bool)] bool topmost,out nint target);
    }

    private Compositor? _frameCompositor;
    private DesktopWindowTarget? _frameTarget;
    private CompositionColorBrush? _frameBrush;
    private long? _backgroundToken;

    private void AttachWindowBackground(object sender,RoutedEventArgs args)
    {
        PageRoot.Loaded-=AttachWindowBackground;
        if(PageRoot.Background is not SolidColorBrush page) return;
        try
        {
            DispatcherQueue.EnsureSystemDispatcherQueue();
            _frameCompositor=new Compositor();
            var desktop=_frameCompositor.As<ICompositorDesktopInterop>();
            desktop.CreateDesktopWindowTarget(WindowNative.GetWindowHandle(this),false,out var pointer);
            try { _frameTarget=MarshalInterface<DesktopWindowTarget>.FromAbi(pointer); }
            finally { Marshal.Release(pointer); }
            var fill=_frameCompositor.CreateSpriteVisual();
            fill.RelativeSizeAdjustment=Vector2.One;
            _frameBrush=_frameCompositor.CreateColorBrush(page.Color);
            fill.Brush=_frameBrush;
            _frameTarget.Root=fill;
            _backgroundToken=PageRoot.RegisterPropertyChangedCallback(Panel.BackgroundProperty,(_,_)=>{
                if(PageRoot.Background is SolidColorBrush brush) _frameBrush.Color=brush.Color;
            });
            App.Record("Resize background attached");
        }
        catch(Exception ex) when(ex is COMException or InvalidCastException or InvalidOperationException or
            UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            // A host can already own this composition target. Leave WinUI in control.
            DetachWindowBackground();
            App.Record($"Resize background unavailable ({ex.HResult:X8})");
        }
    }

    private void DetachWindowBackground()
    {
        if(_backgroundToken is long token) PageRoot.UnregisterPropertyChangedCallback(Panel.BackgroundProperty,token);
        _backgroundToken=null;
        _frameTarget?.Dispose();
        _frameCompositor?.Dispose();
        _frameTarget=null;
        _frameBrush=null;
        _frameCompositor=null;
    }
}
