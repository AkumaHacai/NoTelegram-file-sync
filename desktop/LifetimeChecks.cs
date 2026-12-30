using Microsoft.Win32;
using System.Diagnostics;
using System.Runtime.InteropServices;
using WinRT.Interop;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    [DllImport("user32.dll")] private static extern bool PostMessageW(nint window,uint message,nuint wp,nint lp);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern uint RegisterWindowMessageW(string name);

    internal async Task CheckIdle(bool hidden)
    {
        if(!App.Smoke || _client!=null || _session!=null) throw new InvalidOperationException();
        StartLifetime(false,synthetic:true);
        // Exercise the same dispatch path without suspending the host or
        // changing its time, then allow startup allocations to settle.
        for(int i=0;i<3;i++)
        {
            AppWindow.Hide();
            Wake(true);
            Wake(false);
            AppWindow.Show(false);
            await Task.Delay(1300);
        }
        if(hidden) AppWindow.Hide();
        using var process=Process.GetCurrentProcess();
        await Task.Delay(3000);
        process.Refresh();
        var cpu=process.TotalProcessorTime;
        var clock=Stopwatch.StartNew();
        for(int minute=0;minute<=10;minute++)
        {
            if(minute!=0) await Task.Delay(TimeSpan.FromMinutes(1));
            process.Refresh();
            if(AppWindow.IsVisible==hidden || _transfers.Jobs.Count!=0 || _client!=null || _watches.Count!=0)
                throw new InvalidOperationException("Unexpected idle activity");
            App.Record(FormattableString.Invariant($"minute={minute} elapsed={clock.Elapsed.TotalSeconds:F2} cpu_ms={(process.TotalProcessorTime-cpu).TotalMilliseconds:F0} working_set={process.WorkingSet64} private={process.PrivateMemorySize64} cached_pages={_recentPages.Count} jobs={_transfers.Jobs.Count} adapter=0"));
        }
        Close();
    }

    // Explicit Windows integration test. Never use the production activation
    // channel, startup registration, preferences or Telegram transport.
    internal async Task CheckLifetime()
    {
        if(!App.Smoke || _client!=null || _session!=null) throw new InvalidOperationException();
        if(Environment.GetCommandLineArgs().Contains("--background-check"))
        {
            await CheckBackgroundRegressions();
            Close();
            return;
        }
        static void Check(bool ok,string step)
        {
            if(!ok) throw new InvalidOperationException(step);
            App.Record(step);
        }
        await TrayMenu.CheckMenu();
        TrayHost.CheckFallback(WindowNative.GetWindowHandle(this));
        var channel=Guid.NewGuid();
        string sandbox=@"Software\NoTFS-Lifetime-"+channel.ToString("N");
        using var owner=new Activation(channel);
        Check(!owner.Forward(ExplorerRequest.Show),"isolated owner");
        var received=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int deliveries=0;
        var dispatcher=DispatcherQueue;
        _=owner.Listen(item=>dispatcher.TryEnqueue(()=>
        {
            deliveries++;
            ReceivePath(item);
            received.TrySetResult();
        }));
        // Observe the owner before StartLifetime runs its Closed handlers.
        // Closing the second WinUI window from those handlers is too late.
        bool menuReleasedBeforeClose=false;
        Closed+=(_,_)=>menuReleasedBeforeClose=_tray?.HasMenuForTest!=true;
        StartLifetime(false,synthetic:true);
        try
        {
            using var user=Registry.CurrentUser.CreateSubKey(sandbox,true,RegistryOptions.Volatile);
            _startup=new(user,Environment.ProcessPath!,RegistryOptions.Volatile);
            Check(!_startup.SignIn && !_startup.Background,"clean opt-in defaults");
            var shell=_tray;
            _tray=null;
            bool rejected=false;
            try { ApplyStartup(true,true); }
            catch(InvalidOperationException) { rejected=true; }
            finally { _tray=shell; }
            Check(rejected && !_background && !_startup.SignIn && !_startup.Background,
                "missing tray keeps foreground mode and both settings unchanged");
            if(Environment.GetCommandLineArgs().Contains("--expect-unavailable-tray"))
            {
                rejected=false;
                try { ApplyStartup(true,true); }
                catch(InvalidOperationException) { rejected=true; }
                Check(rejected && shell is {Visible:false} && AppWindow.IsVisible && !_background &&
                    !_startup.SignIn && !_startup.Background,"shell rejection preserves window and settings");
                ApplyStartup(true,false);
                Check(_startup.SignIn && !_startup.Background && AppWindow.IsVisible,"login works without background");
                ApplyStartup(false,false);
                Close();
                return;
            }
            ApplyStartup(true,true);
            Check(_startup.SignIn && _tray?.Visible==true,"registered isolated login and shell icon");
            ApplyStartup(false,true);
            Check(!_startup.SignIn && _startup.Background,"login disabled independently");
            var receipt=new RestoreReport.Interrupted("fixture","fixture","network",1,2,null,[],false);
            var failed=_transfers.Enqueue(1,"fixture","restore",job=>
            {
                job.Receipt=receipt;
                return Task.FromException(new IOException("fixture"));
            });
            Check(failed.State==TransferState.Failed && _transfers.HasFailure,"tray records transfer failure");
            TrayCommand(2);
            int runs=0;
            var work=_transfers.Enqueue(1,"fixture","pending",_=>{ runs++;return Task.CompletedTask; });
            _transfers.SetAvailability(true,true);
            _transfers.SetAvailability(true,false);
            Check(PostMessageW(WindowNative.GetWindowHandle(this),0x10,0,0),"WM_CLOSE posted");
            await Task.Delay(250);
            Check(!AppWindow.IsVisible && work.State==TransferState.Queued,"close hides while paused");
            CheckUpdatesWhenVisible();
            Check(_startupCheckPending,"hidden startup defers the update check");
            var handle=WindowNative.GetWindowHandle(this);
            uint created=RegisterWindowMessageW("TaskbarCreated");
            Check(created!=0 && PostMessageW(handle,created,0,0),"repeat taskbar notification posted");
            await Task.Delay(250);
            Check(_tray?.Visible==true && !AppWindow.IsVisible,"repeat taskbar notification preserves one reachable icon");
            shell!.CheckIconRecovery();
            TrayCommand(0);
            await Task.Delay(150);
            Check(shell.MenuOpenForTest && !AppWindow.IsVisible && _background,
                "tray survives a failed update and opens its menu without showing the main window");
            shell.ReleaseMenu();
            var start=new ProcessStartInfo(Environment.ProcessPath!){UseShellExecute=false,CreateNoWindow=true};
            start.ArgumentList.Add("--smoke-test");
            start.ArgumentList.Add("--forward-fixture");
            start.ArgumentList.Add(channel.ToString("N"));
            _busy=true; // simulated sign-in with an Explorer request in flight
            using var other=Process.Start(start)!;
            await other.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));
            await received.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Check(other.ExitCode==0 && deliveries==1 && AppWindow.IsVisible && runs==0,"second process reopened one owner");
            Check(!_startupCheckPending,"first visible activation consumes the deferred update check");
            Check(_pendingPath==new ExplorerRequest(ExplorerRequest.Sync,Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory)),"Explorer request retained during sign-in");
            Check(_transfers.Jobs.Single(j=>j.Receipt!=null).Receipt==receipt,"receipt retained across hide and second launch");
            _transfers.ClearFinished();
            Check(!_transfers.HasFailure && _transfers.Jobs.SequenceEqual([work]),"clear removes receipt and preserves paused work");
            _pendingPath=null;
            _busy=false;
            Check(PostMessageW(handle,0x218,18,0) && PostMessageW(handle,0x1e,0,0),"resume and clock notifications");
            await Task.Delay(1300);
            Check(_reconcile && runs==0 && _transfers.Paused,"wake preserves the pause");
            var question=FolderDialog("Синхронизация папки",new(),"Отмена");
            var shown=question.ShowAsync();
            using(var limit=new CancellationTokenSource(TimeSpan.FromSeconds(4)))
                while(!OpenDialog) await Task.Delay(20,limit.Token);
            Check(PostMessageW(handle,0x10,0,0),"close during a question");
            await Task.Delay(250);
            Check(AppWindow.IsVisible && OpenDialog,"close cannot strand a foreground prompt in the tray");
            await QuitFromTray().WaitAsync(TimeSpan.FromSeconds(2));
            Check(!_quitting && !_confirming && OpenDialog,"quit brings the existing question forward");
            question.Hide();
            await shown;
            AppWindow.Hide();
            var cancelQuit=QuitFromTray();
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(5));
            Microsoft.UI.Xaml.Controls.ContentDialog? dialog;
            while((dialog=Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(PageRoot.XamlRoot)
                .Select(p=>p.Child).OfType<Microsoft.UI.Xaml.Controls.ContentDialog>().FirstOrDefault()) is not {IsLoaded:true})
                await Task.Delay(20,timeout.Token);
            Check(dialog.DefaultButton==Microsoft.UI.Xaml.Controls.ContentDialogButton.Close,"cancel is the default");
            // Simulate the shell losing its icon while the prompt is open.
            shell!.Show(false);
            dialog.Hide();
            await cancelQuit;
            Check(!_quitting && runs==0,"cancel preserves paused queue");
            Check(AppWindow.IsVisible,"cancel stays visible when the tray disappears");
            Check(PostMessageW(handle,created,0,0),"taskbar recovery message posted");
            await Task.Delay(300);
            Check(shell.Visible && _background && AppWindow.IsVisible,"tray returns after a missed restart without hiding the window");
            TrayCommand(2);
            Check(runs==1 && work.State==TransferState.Succeeded,"resumed once");
            TrayCommand(2);
            ApplyStartup(false,false);
            Check(!_transfers.Paused && _tray?.Visible==false && !_startup.Background,"disable removes tray and releases pause");
            Check(PostMessageW(handle,created,0,0),"taskbar restart after opt-out");
            await Task.Delay(250);
            Check(!shell.Visible && !_background,"disabled tray stays disabled after shell restart");
            ApplyStartup(false,true);
            TrayCommand(0);
            await Task.Delay(150);
            Check(shell.MenuOpenForTest,"live tray menu opened before update");
            QuitStarted+=owner.BeginShutdown;
            var running=_transfers.Enqueue(1,"fixture","running",job=>Task.Delay(Timeout.Infinite,job.Token));
            var queued=_transfers.Enqueue(1,"fixture","queued",_=>throw new Exception("must not start"));
            _transfers.Changed+=()=>
            {
                if(running.State==TransferState.Cancelled && queued.State==TransferState.Cancelled)
                    App.Record("running and queued work stopped");
            };
        }
        finally
        {
            _startup=null;
            Registry.CurrentUser.DeleteSubKeyTree(sandbox,false);
        }
        // Same exit path as a verified update. The callback never starts an
        // installer and must run on Closed even with background mode active.
        var tray=_tray;
        await QuitForUpdate(()=>
        {
            Check(menuReleasedBeforeClose,"tray window released before main Closed");
            Check(tray is {Visible:false,MenuOpenForTest:false},"updater released the live tray menu");
            App.Record("update handoff reached Closed with background enabled");
        });
    }
}
