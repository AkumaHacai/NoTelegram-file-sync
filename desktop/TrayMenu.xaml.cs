using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using System.Runtime.InteropServices;
using Windows.Graphics;
using Windows.System;
using WinRT.Interop;

namespace TfsDesktop;

// Share the same snapshot with the tooltip and the native fallback menu.
// Only localized status text and counts belong on this surface.
internal readonly record struct TrayStatus(int Waiting,bool Paused,bool Running,bool Offline,string? Notice)
{
    internal string Queue=>Locale.T("В очереди {0}",Waiting);
    internal string PauseCommand=>Locale.T(Paused?"Продолжить задания":"Приостановить задания");
    internal string? Activity=>Paused?Locale.T("Задания приостановлены"):Running?Locale.T("Идёт передача"):null;

    internal IEnumerable<string> Lines()
    {
        yield return "NoTFS";
        yield return Queue;
        if(Activity is {} activity) yield return activity;
        if(Offline) yield return Locale.T("Нет подключения к Telegram");
        if(Notice!=null) yield return Notice;
    }
}

// A flyout attached to the main XamlRoot would disappear with the main window.
// Keep one transient window on the same dispatcher as the notification icon.
public sealed partial class TrayMenu : Window
{
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint hwnd,int attribute,in int value,int size);

    private readonly Windows.UI.ViewManagement.UISettings _settings=new();
    private readonly nint _handle;
    private readonly Button[] _commands;
    private PointInt32 _anchor;
    private FocusState _initialFocus=FocusState.Programmatic;
    private bool _closing,_canChoose;
    private TrayStatus _status;
    internal event Action<int>? Chosen;

    public TrayMenu()
    {
        try
        {
            InitializeComponent();
            _commands=[OpenWindow,PauseJobs,QuitApp];
            _handle=WindowNative.GetWindowHandle(this);
            var menu=OverlappedPresenter.CreateForContextMenu();
            menu.SetBorderAndTitleBar(false,false);
            menu.IsAlwaysOnTop=true;
            AppWindow.SetPresenter(menu);
            // A desktop without Explorer can have no task switcher at all.
            try
            {
                AppWindow.IsShownInSwitchers=false;
                if(App.Smoke && AppWindow.IsShownInSwitchers)
                    throw new InvalidDataException("Tray menu visible in the task switcher");
            }
            catch(NotImplementedException) { App.Record("Tray desktop has no task switcher"); }
            // Windows owns the outside edge and clips the HWND to the rounded corners.
            DwmSetWindowAttribute(_handle,33,2,sizeof(int));
            // UI Automation can move focus before WinUI dispatches Click. Hide immediately
            // on focus loss, but let an already requested command finish exactly once.
            Activated+=(_,e)=>
            {
                if(e.WindowActivationState==WindowActivationState.Deactivated) HideMenu();
            };
            Surface.Loaded+=(_,_)=>
            {
                // Template, font and scale are final only once the XAML tree has loaded.
                if(_closing || !AppWindow.IsVisible) return;
                Place();
                FocusFirst();
            };
            AppWindow.Closing+=(_,e)=>{ if(!_closing) { e.Cancel=true; Dismiss(); } };
        }
        catch { Close(); throw; }
    }

    internal void ShowAt(PointInt32 anchor,TrayStatus status,bool keyboard=false)
    {
        _anchor=anchor;
        _initialFocus=keyboard ? FocusState.Keyboard : FocusState.Pointer;
        SetStatus(status);
        Place();
        _canChoose=true;
        Activate();
        TrayHost.SetForegroundWindow(_handle);
        FocusFirst();
    }

    private void FocusFirst()
    {
        if(!_closing && AppWindow.IsVisible && OpenWindow.IsLoaded) OpenWindow.Focus(_initialFocus);
    }

    internal void Refresh(TrayStatus status)
    {
        if(!AppWindow.IsVisible || (_status==status && Surface.Language==Locale.Codes[Locale.Current])) return;
        SetStatus(status);
        Place();
    }

    private void SetStatus(TrayStatus status)
    {
        _status=status;
        Surface.Language=Locale.Codes[Locale.Current];
        Surface.FlowDirection=Locale.Current==2 ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        OpenText.Text=Locale.T("Открыть NoTFS");
        PauseText.Text=status.PauseCommand;
        PauseIcon.Glyph=status.Paused?"\uE768":"\uE769";
        QuitText.Text=Locale.T("Завершить работу");
        string? activity=status.Paused?Locale.T("Приостановлено"):status.Activity;
        string? summary=activity ?? (status.Waiting>0 ? status.Queue :
            status.Offline || status.Notice!=null ? null : Locale.T("Очередь пуста"));
        StatusText.Text=summary??"";
        StatusLine.Visibility=summary==null ? Visibility.Collapsed : Visibility.Visible;
        SetLine(QueueText,activity!=null && status.Waiting>0 ? status.Queue : null);
        SetLine(OfflineText,status.Offline ? Locale.T("Нет подключения к Telegram") : null);
        SetLine(NoticeText,status.Notice);
        AutomationProperties.SetName(OpenWindow,OpenText.Text);
        AutomationProperties.SetHelpText(OpenWindow,string.Join("\n",new[]{StatusText,QueueText,OfflineText,NoticeText}
            .Select(t=>t.Text).Where(s=>s.Length>0)));
        AutomationProperties.SetName(PauseJobs,PauseText.Text);
        AutomationProperties.SetName(QuitApp,Locale.T("Завершить работу NoTFS"));

        static void SetLine(TextBlock line,string? text)
        {
            line.Text=text??"";
            line.Visibility=text==null?Visibility.Collapsed:Visibility.Visible;
        }
    }

    internal static RectInt32 BoundsAt(PointInt32 point,RectInt32 work,int width,int height)
    {
        width=Math.Min(width,work.Width);
        height=Math.Min(height,work.Height);
        int x=point.X-width>=work.X?point.X-width:point.X;
        int y=point.Y-height>=work.Y?point.Y-height:point.Y;
        return new(Math.Clamp(x,work.X,work.X+work.Width-width),
            Math.Clamp(y,work.Y,work.Y+work.Height-height),width,height);
    }

    private double MeasureHeight(double width)
    {
        if(QueueText.Visibility==Visibility.Visible)
        {
            // Move the count to its own line before a long number or larger text splits a word.
            Grid.SetRow(QueueText,0);
            Grid.SetColumn(QueueText,1);
            Grid.SetColumnSpan(QueueText,1);
            Surface.Measure(new(double.PositiveInfinity,double.PositiveInfinity));
            if(Surface.DesiredSize.Width>width)
            {
                Grid.SetRow(QueueText,1);
                Grid.SetColumn(QueueText,0);
                Grid.SetColumnSpan(QueueText,2);
            }
        }
        Surface.Measure(new(width,double.PositiveInfinity));
        return Surface.DesiredSize.Height;
    }

    // The icons keep their size. Give just the label column more room when
    // Windows accessibility settings enlarge text independently of monitor DPI.
    private static double MenuWidth(double available,double textScale) =>
        Math.Min(available,64+192*Math.Clamp(textScale,1,2.25));

    private void Place()
    {
        var display=DisplayArea.GetFromPoint(_anchor,DisplayAreaFallback.Nearest);
        // WorkArea is display-relative. The cursor and AppWindow use screen coordinates.
        var work=display.WorkArea;
        work.X+=display.OuterBounds.X;
        work.Y+=display.OuterBounds.Y;
        if(!AppWindow.IsVisible) AppWindow.MoveAndResize(BoundsAt(_anchor,work,256,140));
        double scale=Math.Max(1,GetDpiForWindow(_handle)/96d);
        double width=MenuWidth(work.Width/scale,_settings.TextScaleFactor);
        double height=MeasureHeight(width);
        AppWindow.MoveAndResize(BoundsAt(_anchor,work,(int)Math.Ceiling(width*scale),
            (int)Math.Ceiling(height*scale)));
    }

    private void MenuKey(object sender,KeyRoutedEventArgs args)
    {
        if(args.Key==VirtualKey.Escape) { args.Handled=true; Dismiss(); return; }
        if(MoveFocus(args.Key)) args.Handled=true;
    }

    private bool MoveFocus(VirtualKey key)
    {
        // Pointer focus is invisible. The first arrow should reveal the first/last item.
        int current=Array.FindIndex(_commands,b=>b.FocusState==FocusState.Keyboard);
        int next=key switch {
            VirtualKey.Down=>(current+1)%_commands.Length,
            VirtualKey.Up=>current<=0 ? _commands.Length-1 : current-1,
            VirtualKey.Home=>0,
            VirtualKey.End=>_commands.Length-1,
            _=>-1
        };
        return next>=0 && _commands[next].Focus(FocusState.Keyboard);
    }

    private void CommandClicked(object sender,RoutedEventArgs args)
    {
        if(!_canChoose || _closing || sender is not Button button) return;
        int index=Array.IndexOf(_commands,button);
        if(index<0) return;
        Dismiss();
        Chosen?.Invoke(index+1);
    }

    private void HideMenu()
    {
        if(!_closing && AppWindow.IsVisible) AppWindow.Hide();
    }

    internal void Dismiss()
    {
        _canChoose=false;
        HideMenu();
    }

    internal void Shutdown()
    {
        // Detach the focused XAML tree while both windows and the UI thread
        // are still alive. Otherwise WinRT may release it during app teardown.
        try
        {
            Dismiss();
            Content=null;
        }
        finally
        {
            _closing=true;
            Close();
        }
    }
}
