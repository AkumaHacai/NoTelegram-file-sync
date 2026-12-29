using Microsoft.UI.Xaml.Controls;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private JobHistory? _history;
    private const string JobChanged="Задание уже изменилось.";
    private const string JobHistoryTitle="История заданий";

    private async Task LoadJobHistory()
    {
        if(App.Preview || App.Smoke) return;
        _history=new(PreferencesDirectory,Profile);
        try { await ReadJobHistory(_history); }
        catch(JobHistoryException) { Notify(JobHistory.Unavailable,InfoBarSeverity.Warning); }
    }

    private async Task ReadJobHistory(JobHistory history)
    {
        await history.Load();
        if(history.Incomplete) Notify("Часть истории заданий недоступна.",InfoBarSeverity.Warning);
    }

    private JobBinding? Binding(ScheduleItem item)
    {
        if(item.Backup is {} backup) return JobBinding.Backup(backup.Target,backup.Source,backup);
        if(item.Sync is {} sync) return JobBinding.Sync(item.Target,item.Source,sync.Identity,sync.Rules,sync.Revision);
        return _connections.TryGetValue(item.Target.Id,out var current) ?
            JobBinding.Sync(item.Target,item.Source,current.Identity,current.Rules,_syncRules.GetValueOrDefault(item.Target.Id)?.Revision):null;
    }

    private bool Paused(ScheduleItem item)=>item.Backup!=null ? _pausedBackups.Contains(item.Backup.Id) :
        MassPaused(item.Target.Id) || item.Sync!=null && !_folders.ContainsKey(item.Target.Id);

    private ScheduleItem? CurrentJob(JobRun run)=>Schedules().FirstOrDefault(s=>Binding(s)?.Key==run.Binding.Key);

    private async Task RetireRetry(JobBinding? binding)
    {
        if(binding!=null && _history is {Ready:true} && _history.Last(binding.Key) is {Retryable:true})
            await _history.Retire(binding.Key);
    }

    private string PauseReason(ScheduleItem item)
    {
        if(item.Backup!=null)
        {
            var reason=Binding(item) is {} binding ? _history?.Last(binding.Key)?.Reason : null;
            return ReasonText(reason is JobReason.Access or JobReason.Throttled ? reason.Value : JobReason.Storage);
        }
        return _pausedSyncReasons.TryGetValue(item.Target.Id,out var cause) && cause!=JobReason.Other ?
            ReasonText(cause) : T("Приостановлено. Проверьте задание.");
    }

    private static JobReason JobFailure(Exception ex)=>ex switch
    {
        TemporaryDriveException=>JobReason.Offline,
        RejectedDriveException rejected=>rejected.Throttled?JobReason.Throttled:JobReason.Access,
        BackupDeliveryException {Reason:"pending"}=>JobReason.Unconfirmed,
        BackupDeliveryException {Reason:"storage"} or JobHistoryException=>JobReason.Storage,
        BackupDeliveryException {Reason:"changed"}=>JobReason.Changed,
        FileNotFoundException or DirectoryNotFoundException=>JobReason.Missing,
        UnauthorizedAccessException=>JobReason.Access,
        OperationCanceledException=>JobReason.Stopped,
        {Message:AllBusy}=>JobReason.Busy,
        {Message:AccessChanged}=>JobReason.Access,
        {Message:ReviewSchedule or "Папка была заменена. Подключите её заново."}=>JobReason.Replaced,
        {Message:ProxyProfile.InvalidStore or ProxyProfile.SystemMissing or ProxyProfile.TgWsMissing or ProxyProfile.RestoreFailed}=>JobReason.Connection,
        {Message:DatabaseSource.Invalid or DatabaseSource.Failed}=>JobReason.Export,
        {Message:RuleError or SyncRuleError}=>JobReason.Storage,
        _ when ex.Message.Contains("Недостаточно места",StringComparison.OrdinalIgnoreCase)=>JobReason.Space,
        _=>JobReason.Other
    };

    private async Task TrackJob(TransferJob job,JobBinding binding,JobStart start,DateTimeOffset? due,
        bool resumable,JobRun? retry,Func<JobAttempt?,Task> work)
    {
        job.BindingKey=binding.Key;
        if(_history==null && (App.Preview || App.Smoke)) { await work(null); return; }
        var history=_history??throw new JobHistoryException();
        var trace=await history.Begin(binding,start,due,resumable,retry);
        try
        {
            job.Token.ThrowIfCancellationRequested();
            if(retry!=null)
            {
                job.Report(T("Восстанавливаем соединение с Telegram…"));
                _connectedProxy=await new ConnectionStore(PreferencesDirectory,Test).Reconnect(Client,_connectedProxy,_automatic,job.Token);
                job.Token.ThrowIfCancellationRequested();
            }
            await work(trace);
        }
        catch(Exception ex)
        {
            // An error refreshing the UI or saving the next time does not undo
            // an upload. Never offer to publish a committed backup again.
            var status=trace.CompletedWork?JobStatus.Warning:
                ex is OperationCanceledException?JobStatus.Cancelled:JobStatus.Failed;
            if(job.StoppedByExit && status==JobStatus.Cancelled)
            {
                await trace.Suspend();
                throw;
            }
            await trace.Finish(status,JobFailure(ex));
            if(trace.Run.RetryAt is {} retryAt)
            {
                job.Warning=ReasonText(trace.Run.Reason)+" "+RetryLabel(retryAt);
                Notify(job.Warning,InfoBarSeverity.Warning,job.ChatTitle);
                return;
            }
            throw;
        }
        finally { UpdateScheduleClock(); }
        var reason=trace.Run.Reason;
        bool check=reason is JobReason.Offline or JobReason.Unconfirmed or JobReason.Throttled;
        await trace.Finish(check?JobStatus.Failed:job.Warning!=null || reason!=JobReason.None ?
            JobStatus.Warning:JobStatus.Completed);
        UpdateScheduleClock();
        if(trace.Run.RetryAt is {} next)
        {
            job.Warning=ReasonText(reason)+" "+RetryLabel(next);
            Notify(job.Warning,InfoBarSeverity.Warning,job.ChatTitle);
        }
        else if(reason!=JobReason.None) job.Warning??=ReasonText(reason);
    }

    private bool CanRetry(JobRun run,ScheduleItem? item,DateTimeOffset now)=>
        _history is {Ready:true} && _history.Last(run.Binding.Key)==run && run.Retryable &&
        item!=null && !Paused(item) && (item.Due==null || item.Due>now);

    private bool RetryJob(JobRun run,DateTimeOffset now)
    {
        if(_transfers.Active || _stopping || _session==null) return false;
        var item=CurrentJob(run);
        if(item==null || !CanRetry(run,item,now)) return false;
        if(item.Backup is {} backup) QueueBackup(backup,run);
        else QueueSync(item.Target,item.Source,false,previous:run);
        return true;
    }

    private bool RetryDue(DateTimeOffset now,DateTimeOffset? regular)
    {
        if(_history is not {Ready:true}) return false;
        foreach(var run in _history.Items.Where(r=>r.RetryAt<=now && (regular==null || r.RetryAt<regular))
            .OrderBy(r=>r.RetryAt).ThenBy(r=>r.Binding.Kind==JobKind.Sync))
            if(RetryJob(run,now)) return true;
        return false;
    }
}
