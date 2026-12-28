using Microsoft.UI.Xaml;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private bool _windowActive;
    private bool _visualsClosed;

    private void SetupVisuals()
    {
        SetupWindowSize();
        Activated+=TrackWindowActivation;
        AppWindow.Changed+=(_,args)=>
        {
            if(args.DidVisibilityChange || args.DidPresenterChange)
                QuestionVisibilityChanged();
        };
        Closed+=(_,_)=>_visualsClosed=true;
    }

    private void TrackWindowActivation(object sender,WindowActivatedEventArgs args)
    {
        _windowActive=args.WindowActivationState!=WindowActivationState.Deactivated;
        QuestionVisibilityChanged();
    }
}
