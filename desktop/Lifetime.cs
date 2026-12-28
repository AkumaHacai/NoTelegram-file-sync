using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Win32;
using System.Net.NetworkInformation;
using WinRT.Interop;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private StartupOptions? _startup;
    private TrayHost? _tray;
    private bool _background,_signIn,_quitting,_confirming,_resumeLogin;
    private string? _trayError;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _wakeTimer;
    private bool _reconcile;

    internal bool StartLifetime(bool login,bool synthetic=false)
    {
        if(!synthetic)
        {
            _startup=new(Registry.CurrentUser,Environment.ProcessPath!);
            try { _signIn=_startup.SignIn; _background=_startup.Background; }
            catch { _signIn=_background=false; }
        }
        try
        {
            _tray=new(WindowNative.GetWindowHandle(this));
            _tray.Command+=action=>DispatcherQueue.TryEnqueue(()=>TrayCommand(action));
            _tray.Lost+=()=>DispatcherQueue.TryEnqueue(()=>ReceivePath(ExplorerRequest.Show));
            _tray.Changed+=scan=>DispatcherQueue.TryEnqueue(()=>Wake(scan));
            _transfers.Changed+=RefreshTray;
            if(_background && !_tray.Show(true)) _background=false;
        }
        catch { _background=false; }
        var queue=DispatcherQueue;
        void Availability(object? sender,NetworkAvailabilityEventArgs args)=>queue.TryEnqueue(()=>Wake(true));
        void AddressChanged(object? sender,EventArgs args)=>queue.TryEnqueue(()=>Wake(true));
        if(!synthetic)
        {
            NetworkChange.NetworkAvailabilityChanged+=Availability;
            NetworkChange.NetworkAddressChanged+=AddressChanged;
            _transfers.SetAvailability(false,!Online());
        }
        Closed+=(_,_)=>{
            if(!synthetic)
            {
                NetworkChange.NetworkAvailabilityChanged-=Availability;
                NetworkChange.NetworkAddressChanged-=AddressChanged;
            }
            _wakeTimer?.Stop();
            _transfers.Changed-=RefreshTray;
            _tray?.Dispose();
            _tray=null;
        };
        RefreshTray();
        return login && _background && _signIn;
    }

    private void ApplyStartup(bool login,bool background)
    {
        if(_startup==null) return;
        if(background && _tray?.Show(true)!=true) throw new InvalidOperationException(T("Не удалось добавить значок в трей."));
        try { _startup.Save(login,background); }
        catch { _tray?.Show(_background); throw; }
        _background=background;
        _signIn=login;
        if(!App.Smoke && (login || background) && _session!=null) SaveResumeMarker();
        if(!background)
        {
            if(!AppWindow.IsVisible) ReceivePath(ExplorerRequest.Show);
            SetPaused(false);
            _tray?.Show(false);
        }
        RefreshTray();
    }

    private int WaitingCount
    {
        get
        {
            int count=_transfers.Waiting+_pendingFiles.Count+_unmounted.Count;
            if(!_transfers.Blocked || _session==null || _stopping) return count;
            var now=DateTimeOffset.UtcNow;
            bool retries=_history?.Items.Any(r=>r.RetryAt<=now)==true;
            foreach(var item in Schedules())
            {
                if(Paused(item)) continue;
                // One reconciliation covers all changed paths and any due retry.
                if(item.Due<=now || item.Backup==null && _watches.GetValueOrDefault(item.Target.Id)?.Changes.Pending==true ||
                    retries && Binding(item) is {} binding && _history?.Last(binding.Key)?.RetryAt<=now)
                    count++;
            }
            return count;
        }
    }
    private IEnumerable<string> TrayLines()
    {
        yield return "NoTFS";
        yield return T("В очереди {0}",WaitingCount);
        if(_transfers.Paused) yield return T("Задания приостановлены");
        else if(_transfers.Jobs.Any(j=>j.State==TransferState.Running)) yield return T("Идёт передача");
        if(_transfers.Offline) yield return T("Нет подключения к Telegram");
        else if(_trayError!=null)
            // Only project-owned messages are safe outside the application.
            yield return Locale.Known(_trayError) ? T(_trayError) : T("Не удалось выполнить операцию. Повторите попытку.");
        else if(_session==null) yield return T("Сначала войдите в Telegram.");
    }

    private string? _lastFailure;
    private void RefreshTray()
    {
        // The tray must never retain a cleared job and its restore receipt.
        var failure=_transfers.Jobs.LastOrDefault(j=>j.State==TransferState.Failed)?.Detail;
        if(failure!=_lastFailure)
        {
            if(failure!=null || _trayError==_lastFailure) _trayError=failure;
            _lastFailure=failure;
        }
        if(_tray?.Visible!=true) return;
        _tray.Update(string.Join("\n",TrayLines()));
    }

    private async void TrayCommand(int action)
    {
        if(_tray==null || _quitting || _confirming) return;
        if(action==0) action=_tray.Menu(TrayLines(),_transfers.Paused);
        if(action==1) ReceivePath(ExplorerRequest.Show);
        if(action==2) SetPaused(!_transfers.Paused);
        if(action==3) await QuitFromTray();
    }

    private void SetPaused(bool paused)
    {
        if(_transfers.Paused==paused) return;
        AvailabilityChanged(paused,_transfers.Offline);
        if(!paused) Wake(true);
    }

    private void AvailabilityChanged(bool paused,bool offline)
    {
        foreach(var space in _spaces.Values) space.SuspendMonitoring(paused || offline);
        _transfers.SetAvailability(paused,offline);
    }

    private static bool Online()
    {
        try { return NetworkInterface.GetIsNetworkAvailable(); }
        catch(NetworkInformationException) { return true; }
    }

    // Power and network changes often arrive in bursts. Reconcile once, using
    // current wall time and the existing per-folder journal and scheduler.
    private void Wake(bool scan)
    {
        if(_quitting || _visualsClosed) return;
        TimeZoneInfo.ClearCachedData();
        _reconcile|=scan;
        if(_wakeTimer==null)
        {
            _wakeTimer=DispatcherQueue.CreateTimer();
            _wakeTimer.IsRepeating=false;
            _wakeTimer.Interval=TimeSpan.FromSeconds(1);
            _wakeTimer.Tick+=async (_,_)=>await Recheck();
        }
        _wakeTimer.Stop();
        _wakeTimer.Start();
    }

    private bool _refreshingDirectory;
    private async Task Recheck()
    {
        if(_quitting || _visualsClosed) return;
        if(!App.Smoke) AvailabilityChanged(_transfers.Paused,!Online());
        if(_transfers.Blocked) return;
        if(_busy || _refreshingDirectory) { _wakeTimer?.Start(); return; }
        if(_resumeLogin && _session==null) { ResumeOnLaunch(); return; }
        if(_stopping || _session==null) return;
        if(_reconcile)
        {
            _reconcile=false;
            foreach(var watch in _watches.Values) watch.Changes.Record(null,Environment.TickCount64);
            foreach(var space in _spaces.Values) space.RequestScan();
            if(_syncRules.Keys.Any(id=>id<0))
            {
                _refreshingDirectory=true;
                var owner=Client;
                try
                {
                    var available=await WarmDirectory(owner);
                    if(owner!=_client || _session==null || _stopping || _quitting) return;
                    if(available!=null && _awaitingDirectory.Count!=0)
                    {
                        foreach(var id in _awaitingDirectory.ToArray())
                        {
                            if(_busy || _transfers.Blocked) { Wake(true); break; }
                            if(!_syncRules.TryGetValue(id,out var rule) ||
                                rule.Target.TopicId==0 && !available.Any(t=>t.CanWrite && t.SameDestination(rule.Target))) continue;
                            await TryRestoreRule(rule,waking:true);
                            if(owner!=_client || _session==null || _stopping || _quitting) return;
                            if(_busy && _awaitingDirectory.Contains(id)) Wake(true);
                        }
                        UpdateAccount();
                        UpdateSyncTimer(catchUp:true);
                    }
                }
                finally { _refreshingDirectory=false; }
            }
        }
        UpdateScheduleClock();
        if(_scheduleClock!=null) CheckSchedules(_scheduleClock,this);
        RefreshTray();
    }

    private async Task<bool> CloudOnly()
    {
        var spaces=_spaces.Values.Concat(_catalogs.Values.Where(t=>t.IsCompletedSuccessfully).Select(t=>t.Result)).ToArray();
        var trees=_trees.Values.ToArray();
        bool opening=_catalogs.Values.Any(t=>!t.IsCompleted);
        return opening || await Task.Run(()=>
        {
            foreach(var space in spaces) if(space.MayHaveOfflineFiles()) return true;
            return trees.Any(tree=>tree.Plan.Files.Any(file=>!file.DirectoryEntry && CloudFolder.IsOffline(Path.Combine(tree.Root,file.Tree!))));
        });
    }

    private async Task QuitFromTray()
    {
        if(_confirming || _quitting) return;
        _confirming=true;
        try
        {
            bool transfers=_transfers.Active || WaitingCount>0;
            bool cloud=await CloudOnly();
            transfers|=_transfers.Active || WaitingCount>0;
            if(transfers || cloud)
            {
                bool hidden=!AppWindow.IsVisible;
                ReceivePath(ExplorerRequest.Show);
                var panel=new StackPanel{Spacing=12};
                if(transfers) panel.Children.Add(Note(T("Передачи остановятся. Разовые операции придётся запустить заново.")));
                if(cloud) panel.Children.Add(Note(T("Файлы из облака можно будет открыть после запуска NoTFS.")));
                var dialog=FolderDialog("Выйти из NoTFS?",panel,"Выйти");
                if(Locale.Current!=0) dialog.PrimaryButtonText=T("Полностью выйти");
                dialog.DefaultButton=ContentDialogButton.Close;
                if(await dialog.ShowAsync()!=ContentDialogResult.Primary)
                {
                    if(hidden && _background) AppWindow.Hide();
                    return;
                }
            }
            await QuitOwner();
        }
        catch(Exception ex)
        {
            ReceivePath(ExplorerRequest.Show);
            Notify(ErrorMessage(ex),InfoBarSeverity.Error);
        }
        finally { _confirming=false; }
    }

    private async Task QuitOwner()
    {
        if(_quitting) return;
        _quitting=_stopping=true;
        _wakeTimer?.Stop();
        _pendingTimer?.Stop();
        _scheduleClock?.Stop();
        _updateLifetime.Cancel();
        if(_authenticating) AbortAuthentication();
        foreach(var space in _spaces.Values) space.SuspendMonitoring(true);
        _transfers.Stop();
        StopWatches();
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var force=limit.Token.Register(()=>_client?.ForceStop());
        try
        {
            while(_transfers.Active && !limit.IsCancellationRequested) await Task.Delay(40);
            await StopProviders();
        }
        finally
        {
            try { if(_client!=null) await _client.ShutdownAsync(); }
            finally { Close(); }
        }
    }
}
