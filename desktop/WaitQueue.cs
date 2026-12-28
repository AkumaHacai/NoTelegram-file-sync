using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private WorkJournal<WaitingFile>? _waitJournal;
    private readonly List<WaitingFile> _unmounted=[];
    private readonly Dictionary<TransferJob,WaitingFile[]> _retrying=[];
    private bool _waitDirty;
    private bool _resumeWaitPrompt;

    private void TryResumeWaits()
    {
        if(!_resumeWaitPrompt || !_explorerReady || _pendingPath!=null || _session==null ||
            _busy || _transfers.Blocked || _transfers.Active || !CanAsk) return;
        // Run owns the dialog until the user has made a choice. Never start a
        // disconnected folder solely because its wait journal was loaded.
        _=Run("Синхронизация папки",ResumeWaits);
    }

    private void FinishWaits()
    {
        if(_retrying.Count==0) return;
        foreach(var job in _retrying.Keys.Where(j=>!j.Active).ToArray())
        {
            if(job.State==TransferState.Failed || job.StoppedByExit && job.State==TransferState.Cancelled) _unmounted.AddRange(_retrying[job]);
            _retrying.Remove(job);
            WaitsChanged();
        }
    }
    private Task? _writingWaits;
    private const string QueueFailure="Не удалось сохранить или прочитать очередь занятых файлов.";

    private void WaitsChanged()
    {
        if(_resumeWaitPrompt && !_unmounted.Any(w=>!w.Cloud)) _resumeWaitPrompt=false;
        RefreshTray();
        if(_waitJournal==null) return;
        _waitDirty=true;
        if(_writingWaits is not {IsCompleted:false}) _writingWaits=WriteWaits();
    }

    private async Task WriteWaits()
    {
        try
        {
            do
            {
                await Task.Yield(); // Coalesce all busy paths reported by one scan.
                _waitDirty=false;
                if(_waitJournal!=null)
                    await _waitJournal.Save([.._unmounted,.._retrying.Values.SelectMany(batch=>batch),.._pendingFiles.Values.Where(v=>v.Action!=BusyAction.Skip)]);
            } while(_waitDirty);
        }
        catch { Notify(QueueFailure,InfoBarSeverity.Warning); }
    }

    private async Task LoadWaits()
    {
        _unmounted.Clear();
        var journal=new WorkJournal<WaitingFile>(PreferencesDirectory,Profile,"waiting");
        try
        {
            var entries=await journal.Read();
            _unmounted.AddRange(entries.Where(e=>e.Chat<=0 && e.Matches(e.Chat,e.Root,e.Identity,e.Cloud,e.Interval)));
            _waitJournal=journal;
        }
        catch { Notify(QueueFailure,InfoBarSeverity.Warning); }
    }

    private void AttachWaits(Target target,string root,CloudFolder? folder)
    {
        if(!_unmounted.Any(r=>r.Chat==target.Id && r.Root==root)) return;
        using var pin=CloudNative.LockRoot(root);
        var identity=CloudNative.RootIdentity(pin);
        foreach(var record in _unmounted.Where(r=>r.Chat==target.Id && r.Root==root).ToArray())
        {
            _unmounted.Remove(record);
            if(!record.Matches(target.Id,root,identity,folder!=null,folder?.FreeMinutes??0) ||
                folder==null && record.Rules!=SyncRules(target.Id)) continue;
            ReportBusy(target,root,record.Name,folder,record.Eviction,record.Interval==0?null:folder?.FreeSchedule,record);
        }
        WaitsChanged();
    }

    // Ordinary sync previously stopped on exit. Restoring a wait must not silently restart uploads.
    private async Task ResumeWaits()
    {
        _resumeWaitPrompt=false;
        var roots=_unmounted.Where(w=>!w.Cloud).DistinctBy(w=>(w.Chat,w.Root)).ToArray();
        if(roots.Length==0) return;
        if(!CanAsk) { _resumeWaitPrompt=true; RefreshTray(); return; }
        RefreshTray();
        if(!Client.DirectoryLoaded) await WarmDirectory(Client);
        foreach(var entry in roots)
        {
            if(_stopping || _quitting || _session==null) return;
            if(!CanAsk) { _resumeWaitPrompt=true; RefreshTray(); return; }
            if(Connected(entry.Chat) || _targets.Find(t=>t.Id==entry.Chat) is not {} target) continue;
            try
            {
                FolderSafety.RequireSource(entry.Root);
                CheckFolder(entry.Root);
                using var pin=CloudNative.LockRoot(entry.Root);
                if(CloudNative.RootIdentity(pin)!=entry.Identity) throw new IOException();
                var panel=new StackPanel{Spacing=10};
                panel.Children.Add(Note(Destination(target),true));
                panel.Children.Add(PathText(entry.Root));
                panel.Children.Add(Note(T("В очереди остались занятые файлы. Возобновить синхронизацию всей папки с этим чатом?")));
                var receive=ReceiveOption(panel,entry.Chat,source:entry.Root);
                ShowSelection(panel,entry.Rules with {SecretPaths=null});
                panel.Children.Add(Note(SyncFrequency()));
                Progress.Visibility=Visibility.Collapsed;
                var dialog=FolderDialog("Синхронизация папки",panel,"Начать синхронизацию");
                if(await dialog.ShowAsync()!=ContentDialogResult.Primary) continue;
                if(!await ConfirmApplicationSource(entry.Root,target,SelectionMode.Sync)) continue;
                await Task.Run(()=>CloudFolder.RequireLocalSource(entry.Root));
                if(await Client.FolderStatusAsync(entry.Root,entry.Chat)!="known") throw new InvalidOperationException(AccessChanged);
                var review=await ReviewSelection(entry.Root,target,entry.Rules,false);
                if(review==null) continue;
                await CommitSelection(review);
                _connections[entry.Chat]=(entry.Identity,review.Rules,receive?.IsChecked==true);
                _folders.Add(entry.Chat,entry.Root);
                if(_destination.Id==entry.Chat) _comparisonFolder=entry.Root;
                AttachWaits(target,entry.Root,null);
                UpdateSyncTimer();
                // SyncTick defers to the retry clock while this folder has a
                // pending retry. At login the clock ran before we knew its root.
                UpdateScheduleClock();
                UpdateAccount();
            }
            catch(Exception ex) { Notify(ErrorMessage(ex),InfoBarSeverity.Warning); }
        }
    }
}
