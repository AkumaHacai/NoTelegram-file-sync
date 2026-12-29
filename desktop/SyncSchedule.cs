using Microsoft.UI.Xaml.Controls;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private const string SyncRuleError="Не удалось прочитать или сохранить подключения папок.";
    private const string ReviewSchedule="Проверьте папку и чат в разделе «Мои папки».";
    private readonly Dictionary<long,SyncRule> _syncRules=[];
    private readonly Dictionary<long,JobReason> _pausedSyncReasons=[];
    private const string SkippedRules="Пропущено подключений из-за ошибок или повторов {0}. Подключите эти папки заново.";
    private SyncRuleStore? _syncStore;
    // Only failed login bindings qualify. A later manual disconnect, mass edit
    // or failed upload must never be treated as a cold chat directory.
    private readonly HashSet<long> _awaitingDirectory=[];

    private async Task LoadSyncRules()
    {
        if(App.Smoke || App.Preview) return;
        var store=new SyncRuleStore(PreferencesDirectory,Profile);
        try
        {
            foreach(var rule in await store.Read()) _syncRules.Add(rule.Target.Id,rule);
            _syncStore=store;
        }
        catch { Notify(SyncRuleError,InfoBarSeverity.Warning); return; }
        // A missing chat or drive can postpone the folder for a long time.
        await HoldOldPauses();
        if(_syncRules.Keys.Any(id=>id<0) && !Client.DirectoryLoaded) await WarmDirectory(Client);
        bool paused=false;
        foreach(var rule in _syncRules.Values.ToArray())
            paused|=!await TryRestoreRule(rule);
        UpdateAccount();
        UpdateSyncTimer(catchUp:true);
        UpdateScheduleClock();
        if(store.Skipped>0) Notify(T(SkippedRules,store.Skipped),InfoBarSeverity.Warning);
        else if(paused) Notify(ReviewSchedule,InfoBarSeverity.Warning);
    }

    // The first reply after wake can be incomplete. A later successful refresh
    // must reattach saved folders even if there is no further network event.
    private async Task RestoreAvailableRules(DriveClient owner,List<Target> available)
    {
        bool attached=false;
        foreach(var id in _awaitingDirectory.ToArray())
        {
            if(_transfers.Blocked) break; // Resume triggers its own reconciliation.
            if(_busy) { Wake(false); break; }
            if(!_syncRules.TryGetValue(id,out var rule) ||
                rule.Target.TopicId==0 && !available.Any(t=>t.CanWrite && t.SameDestination(rule.Target))) continue;
            attached|=await TryRestoreRule(rule,waking:true);
            if(owner!=_client || _session==null || _stopping || _quitting) return;
            if(_busy && _awaitingDirectory.Contains(id)) Wake(false);
        }
        UpdateAccount();
        // An incomplete list shouldn't postpone the periodic scan of another folder.
        if(attached) UpdateSyncTimer(catchUp:true);
        UpdateScheduleClock();
    }

    private async Task<bool> TryRestoreRule(SyncRule rule,bool waking=false)
    {
        long id=rule.Target.Id;
        var owner=_client;
        try
        {
            await RestoreScheduledFolder(rule,waking);
            // An attached folder awaiting its old confirmation has a
            // dedicated notice. Don't replace it with a connection error.
            return true;
        }
        catch(OperationCanceledException) { return false; }
        catch(Exception ex)
        {
            if(owner!=_client || _stopping || _quitting || !ReferenceEquals(_syncRules.GetValueOrDefault(id),rule))
                return false;
            var reason=JobFailure(ex);
            _pausedSyncReasons[id]=reason;
            if(id<0 && !_folders.ContainsKey(id) && !_spaces.ContainsKey(id) && !_pendingSpaces.ContainsKey(id) &&
                (reason==JobReason.Offline || ex.Message==AccessChanged))
                _awaitingDirectory.Add(id);
            else _awaitingDirectory.Remove(id);
            PlanRecovery();
            RefreshTray();
            return false;
        }
    }

    private async Task RestoreScheduledFolder(SyncRule rule,bool waking=false)
    {
        long id=rule.Target.Id;
        string path=rule.Source;
        var owner=Client;
        void RequireCurrent()
        {
            if(owner!=_client || _session==null || _stopping || _quitting ||
                !ReferenceEquals(_syncRules.GetValueOrDefault(id),rule) ||
                waking && (_busy || _transfers.Blocked || !_awaitingDirectory.Contains(id)))
                throw new OperationCanceledException();
        }
        RequireCurrent();
        if(rule.Target.TopicId>0)
        {
            var topic=await owner.CheckWriteTargetAsync(rule.Target);
            RequireCurrent();
            UpdateTarget(topic);
        }
        var target=_targets.FirstOrDefault(t=>t.CanWrite && t.SameDestination(rule.Target));
        if(target==null || _spaces.ContainsKey(id) || _pendingSpaces.ContainsKey(id) || _folders.ContainsKey(id))
            throw new InvalidOperationException(AccessChanged);
        if(!ExplorerIntegration.LocalPath(path) || Overlap(SpaceRoot,path) ||
            CloudRoots().Concat(_folders.Values).Any(root=>Overlap(root,path)))
            throw new InvalidOperationException(ReviewSchedule);
        // Check the root on login. Walk its descendants only at the scheduled time.
        await Task.Run(()=>
        {
            if(rule.ReceiveSaved) FolderSafety.Require(path);
            else FolderSafety.RequireSource(path);
            using var pin=CloudNative.LockRoot(path);
            if(CloudNative.RootIdentity(pin)!=rule.Identity || CloudNative.IsCloudPath(path))
                throw new InvalidOperationException("Папка была заменена. Подключите её заново.");
        });
        RequireCurrent();
        if(_folders.ContainsKey(id) || _spaces.ContainsKey(id) || _pendingSpaces.ContainsKey(id) ||
            !_targets.Any(t=>t.CanWrite && t.SameDestination(rule.Target))) throw new OperationCanceledException();
        owner.ApproveSource(path,rule.Identity,id);
        _awaitingDirectory.Remove(id);
        _connections[id]=(rule.Identity,rule.Rules,rule.ReceiveSaved);
        _folders.Add(id,path);
        if(NeedsMassReview(rule)) await HoldForReview(rule);
        else _pausedSyncReasons.Remove(id);
        PlanRecovery();
        RefreshTray();
        if(_destination.Id==id)
        {
            _comparisonFolder=path;
            if(MassPaused(id)) ShowFolderDecision();
        }
        // A legacy schedule must wait for its original time slot.
        if(rule.OnChange && !MassPaused(id)) AttachWaits(target,path,null);
    }

    private bool NeedsMassReview(SyncRule rule)=>rule.MassReviewRequired ||
        Binding(new(rule.Target,rule.Source,rule)) is {} binding &&
        _history?.Last(binding.Key) is {Reason:JobReason.MassEdit} pause && pause.Id!=rule.ReviewedMassEdit;

    // Copy an old pause into the rule, so only an explicit approval can release
    // the folder. Until that is on disk, the history keeps its own entry.
    private async Task<bool> HoldForReview(SyncRule rule)
    {
        long id=rule.Target.Id;
        if(_folders.GetValueOrDefault(id)==rule.Source) _pausedSyncReasons[id]=JobReason.MassEdit;
        if(rule.MassReviewRequired) return true;
        bool waiting=_awaitingDirectory.Contains(id);
        try { await SaveSyncRule(id,rule with {MassReviewRequired=true}); }
        catch(InvalidOperationException) { Notify(SyncRuleError,InfoBarSeverity.Warning); return false; }
        // Saving the pause must not cancel the reconnection of a missing chat.
        if(waiting && !_folders.ContainsKey(id)) { _awaitingDirectory.Add(id); PlanRecovery(); }
        return true;
    }

    // The history can become readable after the folders are already attached,
    // and an earlier save could have failed.
    private async Task HoldOldPauses()
    {
        var held=_syncRules.Values.Where(NeedsMassReview).ToArray();
        // Stop every attached folder before the first save can yield.
        foreach(var rule in held)
            if(_folders.GetValueOrDefault(rule.Target.Id)==rule.Source) _pausedSyncReasons[rule.Target.Id]=JobReason.MassEdit;
        UpdateSyncTimer();
        UpdateAccount();
        foreach(var rule in held)
            if(ReferenceEquals(_syncRules.GetValueOrDefault(rule.Target.Id),rule) && !await HoldForReview(rule)) break;
    }

    // Rules that could not be read may still depend on their history entry.
    private bool PauseSettled(JobRun run)=>_syncStore is {Skipped:0} && !_syncRules.Values.Any(rule=>
        !rule.MassReviewRequired && NeedsMassReview(rule) && Binding(new(rule.Target,rule.Source,rule))?.Key==run.Binding.Key);

    private async Task ClearJobHistory(JobHistory history)
    {
        await HoldOldPauses();
        await history.Clear(PauseSettled);
    }

    private async Task SaveSyncRule(long chat,SyncRule? replacement)
    {
        if(_syncStore==null || replacement!=null && (!replacement.Valid || replacement.Target.Id!=chat))
            throw new InvalidOperationException(SyncRuleError);
        var old=_syncRules.GetValueOrDefault(chat);
        var changed=old?.OnChange!=replacement?.OnChange || old?.Calendar!=replacement?.Calendar || old?.ReceiveSaved!=replacement?.ReceiveSaved ||
            old?.Rules!=replacement?.Rules;
        // An unreadable history can hold an old pause under the current revision.
        if(changed && old!=null && replacement?.Source==old.Source && _history is {Ready:false}) throw new JobHistoryException();
        if(replacement!=null)
            replacement=replacement with {Revision=changed?Guid.NewGuid():old?.Revision};
        var updated=_syncRules.Values.Where(r=>r.Target.Id!=chat).ToList();
        if(replacement!=null) updated.Add(replacement);
        try { await _syncStore.Save(updated.ToArray()); }
        catch { throw new InvalidOperationException(SyncRuleError); }
        _awaitingDirectory.Remove(chat);
        PlanRecovery();
        if(replacement==null) { _syncRules.Remove(chat); _pausedSyncReasons.Remove(chat); }
        else
        {
            _syncRules[chat]=replacement;
            if(_connections.TryGetValue(chat,out var active) && active.Identity==replacement.Identity)
                _connections[chat]=(active.Identity,replacement.Rules,replacement.ReceiveSaved);
        }
        UpdateScheduleClock();
        // Only a committed change supersedes the older retry. Advancing a
        // slot preserves its revision, including rules written by older builds.
        if(changed && (old??replacement) is {} rule)
            await RetireRetry(JobBinding.Sync(rule.Target,rule.Source,rule.Identity,rule.Rules,old?.Revision));
    }

    private async Task RemoveScheduledSync(long id)
    {
        await SaveSyncRule(id,null);
        if(_folders.ContainsKey(id)) DisconnectSync(id);
        else if(_unmounted.RemoveAll(file=>!file.Cloud && file.Chat==id)>0) WaitsChanged();
        UpdateAccount();
        Filter();
        Notify("Синхронизация остановлена.");
    }
}
