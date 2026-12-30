using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Windowing;
using System.Runtime.InteropServices;
using Windows.System;
using Windows.Foundation;
using Windows.Graphics;

namespace TfsDesktop;

public sealed partial class TrayMenu
{
    // Run in the isolated lifetime test, including hosts without a notification area.
    internal static async Task CheckMenu()
    {
        if(!App.Smoke) throw new InvalidOperationException();
        var icon=new TrayHost.IconRect {Left=-88,Top=812,Right=-56,Bottom=844};
        if(icon.Anchor(new(940,500),out bool keyboard).X!=-72 || !keyboard ||
           icon.Anchor(new(-63,815),out keyboard).X!=-63 || keyboard ||
           icon.Anchor(null,out keyboard).Y!=828 || !keyboard)
            throw new InvalidDataException("Tray pointer or keyboard anchor");
        foreach(var work in new RectInt32[]{new(0,0,1920,1032),new(-1440,-200,1440,900),new(60,40,208,108)})
        foreach(int percent in new[]{100,125,150,175,200})
        foreach(int x in new[]{work.X-1,work.X+work.Width/2,work.X+work.Width+1})
        foreach(int y in new[]{work.Y-1,work.Y+work.Height/2,work.Y+work.Height+1})
        {
            var r=BoundsAt(new(x,y),work,256*percent/100,137*percent/100);
            if(r.X<work.X || r.Y<work.Y || r.X+r.Width>work.X+work.Width || r.Y+r.Height>work.Y+work.Height ||
               r.Width!=Math.Min(work.Width,256*percent/100) || r.Height!=Math.Min(work.Height,137*percent/100))
                throw new InvalidDataException("Tray menu extends outside the work area");
        }
        int original=Locale.Current;
        var menu=new TrayMenu();
        bool detached=false;
        menu.Closed+=(_,_)=>detached=!menu.Surface.IsLoaded && menu.Content==null;
        try { await menu.CheckContents(); }
        finally { menu.Shutdown(); Locale.Set(original,false); }
        if(!detached) throw new InvalidDataException("Tray XAML still attached when its window closed");
        App.Record("Tray XAML detached before window close");
        App.Record("Tray menu placement, localized states and commands passed");
    }

    private async Task CheckLargeText(TrayStatus status,CancellationToken token)
    {
        TextBlock[] labels=[OpenText,StatusText,QueueText,OfflineText,NoticeText,PauseText,QuitText];
        var sizes=labels.Select(t=>t.FontSize).ToArray();
        try
        {
            for(int language=0;language<Locale.Codes.Length;language++)
            foreach(double factor in new[]{1.5,2,2.25})
            {
                Locale.Set(language,false);
                SetStatus(status with {Notice=Locale.T("Требуется решение")});
                for(int i=0;i<labels.Length;i++) labels[i].FontSize=sizes[i]*factor;
                double width=MenuWidth(700,factor);
                double height=MeasureHeight(width);
                double scale=Surface.XamlRoot.RasterizationScale;
                AppWindow.Resize(new((int)Math.Ceiling(width*scale),(int)Math.Ceiling(height*scale)));
                while(Math.Abs(Surface.ActualWidth-width)>1 || Math.Abs(Surface.ActualHeight-height)>1)
                    await Task.Delay(20,token);
                Surface.UpdateLayout();
                var last=QuitApp.TransformToVisual(Surface).TransformPoint(new(0,QuitApp.ActualHeight));
                if(MenuWidth(192,factor)>192 || StatusText.ActualHeight>2*StatusText.FontSize ||
                   QueueText.ActualHeight>2*QueueText.FontSize || last.Y>height+1)
                    throw new InvalidDataException($"Clipped tray text in {Surface.Language} at {factor}");
            }
            App.Record("Tray text at 150%, 200% and 225% passed");
        }
        finally
        {
            for(int i=0;i<labels.Length;i++) labels[i].FontSize=sizes[i];
        }
    }

    private async Task CheckContents()
    {
        var idle=new TrayStatus(0,false,false,false,null);
        var actions=new List<int>();
        Chosen+=actions.Add;
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var display=DisplayArea.Primary;
        var work=display.WorkArea;
        var anchor=new PointInt32(display.OuterBounds.X+work.X+work.Width-1,
            display.OuterBounds.Y+work.Y+work.Height-1);
        ShowAt(anchor,idle);
        while(!OpenWindow.IsLoaded) await Task.Delay(20,limit.Token);
        await CheckPlaced(idle);
        if(!MoveFocus(VirtualKey.Down) || OpenWindow.FocusState!=FocusState.Keyboard ||
           !MoveFocus(VirtualKey.Down) || PauseJobs.FocusState!=FocusState.Keyboard ||
           !MoveFocus(VirtualKey.Up) || OpenWindow.FocusState!=FocusState.Keyboard ||
           !MoveFocus(VirtualKey.Up) || QuitApp.FocusState!=FocusState.Keyboard)
            throw new InvalidDataException("Pointer to keyboard tray navigation");
        var expanded=idle with {Paused=true,Waiting=12345678,Offline=true,Notice=Locale.T("Требуется решение")};
        Refresh(expanded);
        await CheckPlaced(expanded);
        Refresh(idle);
        await CheckPlaced(idle);
        Dismiss();
        Refresh(expanded);
        if(AppWindow.IsVisible || _status!=idle) throw new InvalidDataException("Hidden tray refreshed");
        ShowAt(anchor,idle,keyboard:true);
        await CheckPlaced(idle);
        if(!MoveFocus(VirtualKey.Down) || PauseJobs.FocusState!=FocusState.Keyboard)
            throw new InvalidDataException("Keyboard tray navigation");
        if(!MoveFocus(VirtualKey.End) || QuitApp.FocusState!=FocusState.Keyboard ||
           !MoveFocus(VirtualKey.Home) || OpenWindow.FocusState!=FocusState.Keyboard)
            throw new InvalidDataException("End and Home in the tray menu");
        // Walk the actual WinUI tab order, including both ends of the cycle.
        var options=new FindNextElementOptions{SearchRoot=Surface};
        foreach(var direction in new[]{FocusNavigationDirection.Next,FocusNavigationDirection.Previous})
        {
            var stops=direction==FocusNavigationDirection.Next
                ? new[]{PauseJobs,QuitApp,OpenWindow} : new[]{QuitApp,PauseJobs,OpenWindow};
            foreach(var stop in stops)
                if(!FocusManager.TryMoveFocus(direction,options) ||
                   !ReferenceEquals(FocusManager.GetFocusedElement(Surface.XamlRoot),stop))
                    throw new InvalidDataException($"Tray tab order at {stop.Name}");
        }
        App.Record("Tray Home, End and tab order in both directions passed");
        App.Record("First tray show, refresh, anchoring and arrow navigation passed");
        Dismiss();
        AppWindow.MoveAndResize(new(-30000,-30000,256,256));
        AppWindow.Show(false);
        if(!_commands.Select(AutomationProperties.GetAutomationId)
           .SequenceEqual(["TrayOpen","TrayPause","TrayQuit"])) throw new InvalidDataException("Invalid tray commands");

        foreach(var theme in new[]{ElementTheme.Light,ElementTheme.Dark})
        for(int language=0;language<Locale.Codes.Length;language++)
        {
            Locale.Set(language,false);
            Surface.RequestedTheme=theme;
            var attention=Locale.T("Требуется решение");
            foreach(var status in new[]{
                idle, idle with {Running=true,Waiting=3},idle with {Paused=true},
                idle with {Paused=true,Waiting=12345678,Offline=true,Notice=attention},
                idle with {Notice=Locale.T("Не удалось выполнить операцию. Повторите попытку.")},
                idle with {Offline=true},idle})
            {
                SetStatus(status);
                double height=MeasureHeight(256);
                double scale=Surface.XamlRoot.RasterizationScale;
                AppWindow.Resize(new((int)Math.Ceiling(256*scale),(int)Math.Ceiling(height*scale)));
                while(Math.Abs(Surface.ActualWidth-256)>1 || Math.Abs(Surface.ActualHeight-height)>1)
                    await Task.Delay(16,limit.Token);
                Surface.UpdateLayout();
                var open=Bounds(OpenWindow);
                var pause=Bounds(PauseJobs);
                var quit=Bounds(QuitApp);
                if(open.Height<40 || open.Bottom>pause.Top+1 || pause.Bottom>quit.Top+1 || quit.Bottom>height+1 ||
                   Math.Abs(open.Left-pause.Left)>1 || Math.Abs(open.Right-quit.Right)>1 || PauseText.Text!=status.PauseCommand ||
                   PauseIcon.Glyph!=(status.Paused?"\uE768":"\uE769") || OpenText.Text!=Locale.T("Открыть NoTFS") ||
                   QuitText.Text!=Locale.T("Завершить работу") || _commands.Any(b=>string.IsNullOrEmpty(AutomationProperties.GetName(b))) ||
                   (Surface.FlowDirection==FlowDirection.RightToLeft)!=(language==2))
                    throw new InvalidDataException($"Tray commands in {Surface.Language} {theme} {status} " +
                        $"open={open}, pause={pause}, quit={quit}, height={height}");
                var help=AutomationProperties.GetHelpText(OpenWindow);
                if(status==idle && help!=Locale.T("Очередь пуста") ||
                   status.Waiting>0 && !help.Contains(status.Queue) ||
                   status.Running && !help.Contains(Locale.T("Идёт передача")) ||
                   status.Offline!=help.Contains(Locale.T("Нет подключения к Telegram")) ||
                   status.Notice!=null && !help.Contains(status.Notice) ||
                   status.Waiting>1000 && language==0 && Bounds(QueueText).Top+1<Bounds(StatusText).Bottom)
                    throw new InvalidDataException($"Tray status in {Surface.Language} {theme}: {help}");
            }
            Mark.CheckAppearance(theme,28);
        }

        await CheckLargeText(expanded,limit.Token);

        foreach(var command in _commands)
        {
            _canChoose=true;
            AppWindow.Show(false);
            if(FrameworkElementAutomationPeer.CreatePeerForElement(command)?.GetPattern(PatternInterface.Invoke)
                is not IInvokeProvider action) throw new InvalidDataException("Tray action missing");
            int expected=actions.Count+1;
            action.Invoke();
            if(command==PauseJobs) HideMenu(); // focus loss during an accessibility invocation
            while(actions.Count<expected) await Task.Delay(20,limit.Token);
            CommandClicked(command,null!);
            if(AppWindow.IsVisible || actions.Count!=expected || actions[^1]!=expected)
                throw new InvalidDataException("Tray action did not dismiss and dispatch once");
        }
        _canChoose=true;
        AppWindow.Show(false);
        Dismiss();
        CommandClicked(QuitApp,null!);
        if(AppWindow.IsVisible || !actions.SequenceEqual([1,2,3])) throw new InvalidDataException("Tray dismiss executed a command");

        async Task CheckPlaced(TrayStatus expected)
        {
            // Inspect the actual window before any test-driven measure or resize.
            await Task.Delay(80,limit.Token);
            Surface.UpdateLayout();
            var size=AppWindow.Size;
            double scale=Surface.XamlRoot.RasterizationScale;
            if(!AppWindow.IsVisible || _status!=expected || Math.Abs(size.Height-Surface.DesiredSize.Height*scale)>2 ||
               Bounds(QuitApp).Bottom>Surface.ActualHeight+1 || AppWindow.Position.Y+size.Height!=anchor.Y)
                throw new InvalidDataException($"Tray height {size.Height}, expected {Surface.DesiredSize.Height*scale}, " +
                    $"bottom {AppWindow.Position.Y+size.Height}, anchor {anchor.Y}, visible {AppWindow.IsVisible}");
        }

        Rect Bounds(FrameworkElement element)=>element.TransformToVisual(Surface)
            .TransformBounds(new Rect(0,0,element.ActualWidth,element.ActualHeight));
    }
}

internal sealed partial class TrayHost
{
    internal bool HasMenuForTest=>App.Smoke && _menu!=null;
    internal bool MenuOpenForTest=>App.Smoke && _menu?.AppWindow.IsVisible==true;

    internal void CheckIconRecovery()
    {
        if(!App.Smoke || !Visible) throw new InvalidOperationException();
        // Enter the failed-update path with a real icon still owned by Explorer.
        RestoreIcon();
        if(!Visible || !Shell_NotifyIcon(1,ref icon))
            throw new InvalidDataException("A transient modify failure stranded the existing tray icon");
        // The opposite case: Explorer really did discard our registration.
        if(!Shell_NotifyIcon(2,ref icon)) throw new InvalidDataException("Unable to remove the test icon");
        RestoreIcon();
        if(!Visible || !Shell_NotifyIcon(1,ref icon))
            throw new InvalidDataException("Did not restore a missing tray icon");
    }

    [DllImport("user32.dll")] private static extern int GetMenuItemCount(nint menu);
    [DllImport("user32.dll")] private static extern uint GetMenuItemID(nint menu,int position);

    internal static void CheckFallback(nint owner)
    {
        if(!App.Smoke) throw new InvalidOperationException();
        using var host=new TrayHost(owner,()=>false);
        var status=new TrayStatus(3,true,false,true,null);
        var actions=new List<int>();
        host.Command+=actions.Add;
        host.ShowMenu(status,()=>throw new COMException("fixture"),Inspect);
        Exception? markup=null;
        try { Microsoft.UI.Xaml.Markup.XamlReader.Load("<NoTFSInvalidXml"); }
        catch(Exception ex) when(MenuUnavailable(ex)) { markup=ex; }
        if(markup==null) throw new InvalidDataException("Malformed XAML accepted");
        host.ShowMenu(status,()=>throw markup,Inspect);
        if(!actions.SequenceEqual([2,2]) || MenuUnavailable(new OutOfMemoryException()))
            throw new InvalidDataException("Tray fallback dispatch or fatal exception filter");
        App.Record("Native fallback menu handles COM and markup errors");

        int Inspect(nint menu,PointInt32 point)
        {
            int count=GetMenuItemCount(menu);
            if(count!=status.Lines().Count()+4 || GetMenuItemID(menu,count-3)!=1 ||
               GetMenuItemID(menu,count-2)!=2 || GetMenuItemID(menu,count-1)!=3)
                throw new InvalidDataException("Invalid Win32 fallback menu");
            return 2;
        }
    }
}
