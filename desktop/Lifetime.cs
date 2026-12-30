using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Win32;
using System.Net.NetworkInformation;
using WinRT.Interop;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private StartupOptions? _startup;
    internal event Action? QuitStarted;
    private TrayHost? _tray;
    private bool _background,_signIn,_quitting,_confirming,_resumeLogin;
    // Never put file names, chat names or exception text in the notification
    // area. A command in another chat cannot acknowledge this one.
    private readonly HashSet<(long Chat,string Command)> _noticeErrors=[];
    private (long Chat,string Command)? _shownError;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _wakeTimer;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _recoveryTimer;
    private int _recoveryStep;
    private bool _directoryUnavailable;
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
            _tray=new(WindowNative.GetWindowHandle(this),()=>_background && !_quitting);
            _tray.Command+=action=>DispatcherQueue.TryEnqueue(()=>TrayCommand(action));
            _tray.Lost+=()=>DispatcherQueue.TryEnqueue(()=>ReceivePath(ExplorerRequest.Show));
            _tray.Changed+=scan=>DispatcherQueue.TryEnqueue(()=>Wake(scan));
            _transfers.Changed+=RefreshTray;
            // Explorer may not have a notification area yet at sign-in.
            // Keep the saved opt-in but show the window until an icon exists.
            if(_background) _tray.Show(true);
        }
        catch(Exception ex)
        {
            if(App.Smoke) App.Record($"Tray initialization failed: {ex.GetType().Name} (0x{ex.HResult:X8})");
            _background=false;
        }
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
            _recoveryTimer?.Stop();
            _transfers.Changed-=RefreshTray;
            _tray?.Dispose();
            _tray=null;
        };
        RefreshTray();
        return login && _background && _signIn && _tray?.Visible==true;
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
    private TrayStatus CurrentTrayStatus()
    {
        string? notice=null;
        if(_session!=null && (_resumeWaitPrompt || _pendingTrees.Count!=0 || _pendingFiles.Values.Any(NeedsChoice) ||
            _spaces.Values.Any(space=>space.NeedsAttention) || _pausedSyncReasons.ContainsValue(JobReason.MassEdit)))
            notice=T("Требуется решение");
        else if(_pausedSyncReasons.Count!=0 || _pausedBackups.Count!=0 || _directoryUnavailable ||
            _session!=null && SpaceRecoveryNeeded ||
            _history is {Ready:false} || _syncStore?.Skipped>0 ||
            _explorerReady && (_history==null || _ruleStore==null || _syncStore==null || _waitJournal==null))
            notice=T("Требуется внимание");
        else if(_noticeErrors.Count!=0 || _transfers.HasFailure)
            notice=T("Не удалось выполнить операцию. Повторите попытку.");
        else if(_session==null && !_transfers.Offline) notice=T("Сначала войдите в Telegram.");
        return new(WaitingCount,_transfers.Paused,_transfers.Jobs.Any(j=>j.State==TransferState.Running),
            _transfers.Offline,notice);
    }

    private IEnumerable<string> TrayLines()=>CurrentTrayStatus().Lines();

    private void AcknowledgeNotice()
    {
        if(_shownError is {} key && _noticeErrors.Remove(key)) RefreshTray();
        _shownError=null;
    }

    private void RefreshTray()
    {
        if(_tray==null || !_background) return;
        _tray.Update(CurrentTrayStatus());
    }

    private async void TrayCommand(int action)
    {
        if(_tray==null || _quitting || _confirming) return;
        if(action==0) { _tray.Menu(CurrentTrayStatus()); return; }
        if(action==1) ReceivePath(ExplorerRequest.Show);
        if(action==2) SetPaused(!_transfers.Paused);
        if(action==3) await QuitFromTray();
    }

    private void SetPaused(bool paused)
    {
        if(_transfers.Paused==paused) return;
        AvailabilityChanged(paused,_transfers.Offline);
        PlanRecovery();
        if(!paused) Wake(true);
    }

    private void AvailabilityChanged(bool paused,bool offline)
    {
        foreach(var space in _spaces.Values) space.SuspendMonitoring(paused || offline);
        _transfers.SetAvailability(paused,offline);
        QuestionVisibilityChanged();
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

    // Network notifications are hints. A late proxy or TDLib directory can
    // recover without any new Windows event. Keep exactly one retry pending.
    private bool RecoveryNeeded => _session==null ? _resumeLogin :
        !_stopping && (_awaitingDirectory.Count!=0 || _directoryUnavailable || _waitingForAccess.Count!=0 || SpaceRecoveryNeeded);

    private void PlanRecovery()
    {
        if(!RecoveryNeeded || _quitting || _visualsClosed || _transfers.Paused)
        {
            _recoveryTimer?.Stop();
            _recoveryStep=0;
            return;
        }
        if(_recoveryTimer==null)
        {
            _recoveryTimer=DispatcherQueue.CreateTimer();
            _recoveryTimer.IsRepeating=false;
            _recoveryTimer.Tick+=async (_,_)=>await RetryRecovery(ResumeOnLaunch);
        }
        if(_recoveryTimer.IsRunning) return;
        _recoveryTimer.Interval=TimeSpan.FromMinutes(_recoveryStep switch {0=>1,1=>5,_=>15});
        _recoveryTimer.Start();
    }

    private async Task RetryRecovery(Action resumeLogin)
    {
        _recoveryTimer?.Stop();
        if(!RecoveryNeeded || _quitting || _visualsClosed || _transfers.Paused) return;
        _recoveryStep=Math.Min(2,_recoveryStep+1);
        // A directory or permission retry is not a network wake. Preserve
        // real wake requests without turning other folders' edits into scans.
        await Recheck(resumeLogin);
        PlanRecovery();
    }

    private void LoginFailed(Exception error,bool prompted)
    {
        _resumeLogin=_resumeLogin && !_cancelled && !prompted && !_quitting &&
            (error is TemporaryDriveException ||
                error is InvalidDataException {Message:ProxyProfile.TgWsMissing or ProxyProfile.SystemMissing});
        PlanRecovery();
    }

    private bool _refreshingDirectory;
    private Task Recheck()=>Recheck(ResumeOnLaunch);
    private async Task Recheck(Action resumeLogin,Func<CloudBindings.Binding,Target,Task>? mount=null)
    {
        if(_quitting || _visualsClosed) return;
        if(!App.Smoke) AvailabilityChanged(_transfers.Paused,!Online());
        if(_transfers.Blocked) return;
        if(_busy || _confirming || OpenDialog || _refreshingDirectory) { Wake(_reconcile); return; }
        if(_resumeLogin && _session==null) { resumeLogin(); return; }
        if(_stopping || _session==null) return;
        _waitingForAccess.Clear();
        bool refreshDirectory=_directoryUnavailable || _awaitingDirectory.Count!=0 ||
            _pendingSpaces.Keys.Any(id=>id<0 && !_targets.Any(t=>t.Id==id));
        if(_reconcile)
        {
            _reconcile=false;
            foreach(var watch in _watches.Values) watch.Changes.Record(null,Environment.TickCount64);
            foreach(var space in _spaces.Values) space.RequestScan();
            refreshDirectory|=_syncRules.Keys.Any(id=>id<0);
        }
        if(refreshDirectory || SpaceRecoveryNeeded)
        {
            _refreshingDirectory=true;
            var owner=Client;
            try
            {
                if(refreshDirectory) await WarmDirectory(owner);
                if(owner!=_client || _session==null || _stopping || _quitting) return;
                if(SpaceRecoveryNeeded && !App.Preview && (!App.Smoke || mount!=null))
                    await RetrySpaces(owner,mount??((b,target)=>ConnectSpace(b.Selected ? b.Root : null,b,target)));
                if(owner!=_client || _session==null || _stopping || _quitting) return;
                PlanRecovery();
            }
            finally { _refreshingDirectory=false; }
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

    private const string QuitTransferWarning="Передачи остановятся. Разовые операции придётся запустить заново.";
    private const string QuitCloudWarning="Файлы, доступные только в облаке, откроются после запуска NoTFS.";

    private ContentDialog? QuitDialog(bool transfers,bool cloud)
    {
        if(!transfers && !cloud) return null;
        var panel=new StackPanel{Spacing=12,Width=Math.Clamp(PageRoot.ActualWidth-110,250,370)};
        if(transfers) panel.Children.Add(DialogRow("\uE895",T(QuitTransferWarning),bold:false));
        if(cloud) panel.Children.Add(DialogRow("\uE753",T(QuitCloudWarning),bold:false));
        var dialog=FolderDialog("Завершить работу NoTFS?",panel,"Завершить работу");
        ((ScrollViewer)dialog.Content).Padding=new Thickness(0);
        dialog.RequestedTheme=PageRoot.RequestedTheme;
        dialog.DefaultButton=ContentDialogButton.Close;
        return dialog;
    }

    private async Task QuitFromTray()
    {
        if(_confirming || _quitting) return;
        if(OpenDialog) { ReceivePath(ExplorerRequest.Show); return; }
        _confirming=true;
        try
        {
            bool transfers=_transfers.Active || WaitingCount>0;
            bool cloud=await CloudOnly();
            if(OpenDialog) { ReceivePath(ExplorerRequest.Show); return; }
            transfers|=_transfers.Active || WaitingCount>0;
            if(QuitDialog(transfers,cloud) is {} dialog)
            {
                bool hidden=!AppWindow.IsVisible;
                ReceivePath(ExplorerRequest.Show);
                if(await dialog.ShowAsync()!=ContentDialogResult.Primary)
                {
                    if(hidden && _background && _tray?.Visible==true) AppWindow.Hide();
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
        finally { _confirming=false; TryResumeWaits(); }
    }

    private void BeginClosing()
    {
        if(_quitting) return;
        QuitStarted?.Invoke();
        _quitting=_stopping=true;
        // Close the secondary XAML window while the main dispatcher still runs.
        // Doing it inside the owner's Closed event can race WinRT finalizers.
        _tray?.ReleaseMenu();
        _wakeTimer?.Stop();
        _recoveryTimer?.Stop();
        _pendingTimer?.Stop();
        _scheduleClock?.Stop();
        _updateLifetime.Cancel();
    }

    private async Task QuitOwner()
    {
        if(_quitting) return;
        BeginClosing();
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
