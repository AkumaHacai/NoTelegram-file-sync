using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private WorkJournal<BackupRule>? _ruleStore;
    private readonly List<BackupRule> _rules=[];
    private DispatcherQueueTimer? _scheduleClock;
    private readonly HashSet<Guid> _pausedBackups=[];
    private readonly HashSet<long> _waitingForAccess=[];
    private const string AllBusy="Все файлы заняты. Закройте программы, которые их используют, и повторите попытку.";
    private const string RetryCopy="Повторить полный бэкап, если файлы заняты";
    private const string RuleError="Не удалось сохранить или загрузить задания резервного копирования.";
    private const string SecretNote="Для автоматических копий пароль будет сохранён под защитой Windows в вашей учётной записи. Сохраните его отдельно для восстановления.";

    private async Task LoadBackupRules()
    {
        if(App.Smoke || App.Preview) return;
        var store=new WorkJournal<BackupRule>(PreferencesDirectory,Profile,"backups");
        try
        {
            var rules=await store.Read();
            if(rules.Any(r=>!r.Target.Allowed || r.Id==Guid.Empty || !r.ValidSchedule ||
                r.Rules?.Valid(true)!=true) || rules.DistinctBy(r=>r.Id).Count()!=rules.Length) throw new InvalidDataException();
            _rules.AddRange(rules);
            _ruleStore=store;
            UpdateScheduleClock();
        }
        catch { Notify(RuleError,InfoBarSeverity.Warning); }
    }

    private void UpdateScheduleClock()
    {
        bool regular=_rules.Count>0 || _syncRules.Values.Any(r=>!r.OnChange);
        if(_stopping || _history is {Ready:false} || !regular && (_folders.Count==0 ||
            _history?.Items.Any(job=>job.RetryAt!=null && CurrentJob(job)!=null)!=true))
        {
            _scheduleClock?.Stop();
            return;
        }
        if(_scheduleClock==null)
        {
            _scheduleClock=DispatcherQueue.CreateTimer();
            _scheduleClock.Interval=TimeSpan.FromSeconds(15);
            _scheduleClock.Tick+=CheckSchedules;
        }
        if(!_scheduleClock.IsRunning) _scheduleClock.Start();
    }

    private async Task SaveRule(Guid id,BackupRule? replacement)
    {
        if(_ruleStore==null) throw new InvalidOperationException(RuleError);
        if(replacement!=null && (!replacement.ValidSchedule || replacement.Id!=id)) throw new InvalidOperationException(RuleError);
        var updated=_rules.Where(r=>r.Id!=id).ToList();
        if(replacement!=null) updated.Add(replacement);
        try { await _ruleStore.Save(updated.ToArray()); }
        catch { _pausedBackups.Add(id); throw new InvalidOperationException(RuleError); }
        _pausedBackups.Remove(id);
        _rules.Clear();
        _rules.AddRange(updated);
        UpdateAccount();
        UpdateScheduleClock();
    }

    private void CheckSchedules(DispatcherQueueTimer timer,object args)
    {
        if(_transfers.Blocked) { RefreshTray(); return; }
        if(_busy || _stopping || _session==null || _transfers.Active || _history is {Ready:false}) return;
        var now=DateTimeOffset.UtcNow;
        var rule=_rules.Where(r=>!_pausedBackups.Contains(r.Id) && !_waitingForAccess.Contains(r.Target.Id) && r.DueAt<=now).MinBy(r=>r.DueAt);
        // A limit during the access check leaves the calendar slot unclaimed.
        // A wake or restart may clear the access wait, but not the saved deadline.
        var sync=_syncRules.Values.Where(r=>!r.OnChange && !_waitingForAccess.Contains(r.Target.Id) &&
            !MassPaused(r.Target.Id) && _folders.GetValueOrDefault(r.Target.Id)==r.Source && r.DueAt<=now &&
            Binding(new(r.Target,r.Source,r)) is {} binding && !(_history?.Last(binding.Key)?.RetryAt>now))
            .MinBy(r=>r.DueAt);
        if(RetryDue(now,rule==null || sync!=null && sync.DueAt<rule.DueAt ? sync?.DueAt : rule.DueAt)) return;
        if(sync!=null && (rule==null || sync.DueAt<rule.DueAt))
        {
            // The chat picker is a partial view, never an access decision.
            QueueSync(sync.Target,sync.Source,false,scheduled:sync);
            return;
        }
        if(rule!=null) QueueBackup(rule);
    }

    private async Task CheckScheduledAccess(Target target,bool due)
    {
        try
        {
            var live=await Client.CheckWriteTargetAsync(target);
            if(_folders.ContainsKey(live.Id)) UpdateTarget(live);
        }
        catch(TemporaryDriveException) when(due && !_stopping && !_quitting)
        {
            // No slot has been claimed. Leave the persisted deadline intact,
            // including for one-off backups, until the recovery timer fires.
            _waitingForAccess.Add(target.Id);
            PlanRecovery();
            throw;
        }
    }

    private void QueueBackup(BackupRule rule,JobRun? previous=null)
    {
        Schedule(rule.Target,T("Резервная копия «{0}»",DriveClient.Display(rule.Database?.Label??Path.GetFileName(rule.Source))),async job=>
        {
            if(!_rules.Contains(rule)) return;
            var start=rule.Attempts>0?JobStart.BusyFiles:rule.Calendar!=null?JobStart.Calendar:JobStart.Interval;
            await TrackJob(job,JobBinding.Backup(rule.Target,rule.Source,rule),start,rule.DueAt,
                rule.Recurring && rule.Database==null,previous,trace=>Execute(job,trace));
        });

        async Task Execute(TransferJob job,JobAttempt? trace)
        {
            job.Token.ThrowIfCancellationRequested();
            try
            {
                try { await CheckScheduledAccess(rule.Target,previous==null); }
                catch(Exception ex) when(previous==null && ex is not (TemporaryDriveException or OperationCanceledException))
                {
                    _pausedBackups.Add(rule.Id);
                    RefreshTray();
                    throw;
                }
                // Claim once after authorization and before publishing. Retries
                // of a previously claimed slot never advance the next one.
                if(previous==null)
                {
                    job.Token.ThrowIfCancellationRequested();
                    if(!_rules.Contains(rule)) throw new OperationCanceledException();
                    await SaveRule(rule.Id,rule.Next(DateTimeOffset.UtcNow));
                }
                job.Token.ThrowIfCancellationRequested();
                using var root=rule.Database==null?CloudNative.LockRoot(rule.Source):null;
                using var keys=rule.Mode=="local"?CloudNative.LockRoot(rule.Keys):null;
                var key=rule.NewKey(trace?.Run.Receipt is {} state?BackupCheckpoint.KeyId(state):null);
                if(rule.Database==null && CloudRoots().Any(r=>Overlap(r,rule.Source)) ||
                    key!="" && (rule.Database==null && Inside(rule.Source,key) || CloudRoots().Concat(_folders.Values).Any(r=>Inside(r,key))))
                    throw new InvalidOperationException("Выберите место вне синхронизируемой папки.");
                if(rule.Database is {} db)
                {
                    using var stage=new BackupStage(CloudRoots().Concat(_folders.Values));
                    job.Report(T(DatabaseTitle));
                    await db.Export(stage.Path,job.Token);
                    var dump=await Client.PlanBackupAsync(stage.Path,rule.Target.Id);
                    await SendBackup(job,stage.Path,rule.Target,dump,key,rule.Mode,rule.Secret,false,rule,rule.Verify,trace);
                    return;
                }
                Client.ApproveSource(rule.Source,rule.Identity,rule.Target.Id,SelectionMode.Backup);
                if(await Task.Run(rule.StillLocked))
                {
                    trace?.Summary(new(Skipped:rule.Waiting?.Length??0),
                        (rule.Waiting??[]).Select(name=>new BackupExclusion(name,false,"busy")),JobReason.Busy);
                    job.Warning=await RetryBackup(rule,rule.Waiting);
                    return;
                }
                var plan=await Client.PlanBackupAsync(rule.Source,rule.Target.Id,rule.LiveSqlite,rule.Rules);
                if(plan.Server) throw new InvalidOperationException("Для папки серверной базы используйте экспорт базы данных.");
                await SendBackup(job,rule.Source,rule.Target,plan,key,rule.Mode,rule.Secret,rule.LiveSqlite,rule,rule.Verify,trace);
            }
            catch(InvalidOperationException ex) when(rule.RetryBusy && ex.Message==AllBusy)
            {
                await RetryBackup(rule,rule.Waiting);
                throw;
            }
        }
    }

    private async Task<string> RetryBackup(BackupRule rule,string[]? paths,bool notify=true)
    {
        var next=rule.Retry(DateTimeOffset.UtcNow,paths);
        await SaveRule(rule.Id,next);
        string notice=next==null ? T("Повторы исчерпаны. Проверьте копию и запустите бэкап вручную.") :
            T("Следующая попытка в {0}.",DisplayTime.Clock(next.Due));
        if(notify) Notify(notice,InfoBarSeverity.Warning,TargetLabel(rule.Target));
        return notice;
    }

    private async Task SendBackup(TransferJob job,string source,Target target,BackupPlan plan,string key,string mode,
        string password,bool liveSqlite,BackupRule? rule,bool verify,JobAttempt? trace)
    {
        long chat=target.Id;
        _creatingBackup=chat;
        RebuildSidebar();
        try
        {
            if(CloudRoots().Any(root=>Overlap(root,source))) throw new InvalidOperationException(CloudFolder.LocalOnly);
            await Task.Run(()=>CloudFolder.RequireLocalSource(source));
            var result=await Client.BackupAsync(source,key,chat,plan.Token,p=>ShowBackupProgress(job,p,plan.Bytes),mode,password,liveSqlite,verify,plan.PreSkipped,plan.Rules,trace?.Checkpoint);
            trace?.Backup(result,plan,verify);
            if(result.File is {} catalog) Published(target,catalog);
            string retry="";
            if(rule!=null)
            {
                if(result.Busy is {Length:>0} && rule.RetryBusy) retry=await RetryBackup(rule,result.Busy,false)+" ";
                else if(!rule.Recurring && _rules.Any(r=>r.Id==rule.Id)) await SaveRule(rule.Id,null);
            }
            var failed=verify && result.Verified!=true;
            var checkedText=!verify?"":T(failed?"Восстановление не подтверждено. Сохраните ключ и проверьте копию вручную.":"Данные архива проверены.")+" ";
            if(failed || result.Skipped>0)
                job.Warning=checkedText+retry+T("Всего файлов {0}, пропущено {1}.",result.Files,result.Skipped);
            Notify(checkedText+retry+T("Всего файлов {0}, пропущено {1}.",result.Files,result.Skipped)+" "+
                T("Частей отправлено {0}. Каталог опубликован последним.",result.Parts)+" "+
                T("Исходный размер {0}, размер архива с каталогом {1}.",DriveFile.Bytes(result.Bytes),DriveFile.Bytes(result.Stored))+
                " "+T("Ключ ({0})",mode=="local"?key:ModeText(mode)),
                failed || result.Skipped>0?InfoBarSeverity.Warning:InfoBarSeverity.Success,
                T(failed?"Копия отправлена без подтверждения":result.Skipped>0?"Копия с пропусками":"Копия отправлена")+$" ({TargetLabel(target)})");
            if(result.Busy is {Length:>0} || plan.Exclusions is {Length:>0})
                Status.ActionButton=SkippedFiles(plan.Exclusions??[],result.Busy??[]);
        }
        finally { _creatingBackup=null; RebuildSidebar(); }
    }

}
