using Microsoft.Win32;
using System.Diagnostics;
using System.Runtime.InteropServices;
using WinRT.Interop;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    [DllImport("user32.dll")] private static extern bool PostMessageW(nint window,uint message,nuint wp,nint lp);

    // Explicit Windows integration test. Never use the production activation
    // channel, startup registration, preferences or Telegram transport.
    internal async Task CheckLifetime()
    {
        if(!App.Smoke || _client!=null || _session!=null) throw new InvalidOperationException();
        static void Check(bool ok,string step)
        {
            if(!ok) throw new InvalidOperationException(step);
            App.Record(step);
        }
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
        StartLifetime(false,synthetic:true);
        try
        {
            using var user=Registry.CurrentUser.CreateSubKey(sandbox,true,RegistryOptions.Volatile);
            _startup=new(user,Environment.ProcessPath!,RegistryOptions.Volatile);
            Check(!_startup.SignIn && !_startup.Background,"clean opt-in defaults");
            ApplyStartup(true,true);
            Check(_startup.SignIn && _tray?.Visible==true,"registered isolated login and shell icon");
            ApplyStartup(false,true);
            Check(!_startup.SignIn && _startup.Background,"login disabled independently");
            TrayCommand(2);
            int runs=0;
            var work=_transfers.Enqueue(1,"fixture","pending",_=>{ runs++;return Task.CompletedTask; });
            _transfers.SetAvailability(true,true);
            _transfers.SetAvailability(true,false);
            Check(PostMessageW(WindowNative.GetWindowHandle(this),0x10,0,0),"WM_CLOSE posted");
            await Task.Delay(250);
            Check(!AppWindow.IsVisible && work.State==TransferState.Queued,"close hides while paused");
            var start=new ProcessStartInfo(Environment.ProcessPath!){UseShellExecute=false,CreateNoWindow=true};
            start.ArgumentList.Add("--smoke-test");
            start.ArgumentList.Add("--forward-fixture");
            start.ArgumentList.Add(channel.ToString("N"));
            using var other=Process.Start(start)!;
            await other.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));
            await received.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Check(other.ExitCode==0 && deliveries==1 && AppWindow.IsVisible && runs==0,"second process reopened one owner");
            TrayCommand(2);
            Check(runs==1 && work.State==TransferState.Succeeded,"resumed once");
            TrayCommand(2);
            ApplyStartup(false,false);
            Check(!_transfers.Paused && _tray?.Visible==false && !_startup.Background,"disable removes tray and releases pause");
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
        await QuitOwner();
    }
}
