using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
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
        try { await menu.CheckContents(); }
        finally { menu.Shutdown(); Locale.Set(original,false); }
        App.Record("Tray menu placement, localized states and commands passed");
    }

    private async Task CheckContents()
    {
        var idle=new TrayStatus(0,false,false,false,null);
        var actions=new List<int>();
        Chosen+=actions.Add;
        AppWindow.MoveAndResize(new(-30000,-30000,256,256));
        AppWindow.Show(false);
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while(!OpenWindow.IsLoaded) await Task.Delay(20,limit.Token);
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

        Rect Bounds(FrameworkElement element)=>element.TransformToVisual(Surface)
            .TransformBounds(new Rect(0,0,element.ActualWidth,element.ActualHeight));
    }
}
