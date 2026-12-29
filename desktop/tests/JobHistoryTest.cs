#if WINDOWS
using System.Text;
using System.Text.Json;
using TfsDesktop;

internal static class JobHistoryTest
{
    private static void Check(bool value,string message)
    {
        if(!value) throw new Exception("Job history: "+message);
    }

    private static readonly string State=JsonSerializer.Serialize(new
    {
        tag=Guid.NewGuid().ToString("N"),envelope=(string?)null,@sealed="protected-test-receipt"
    });

    internal static async Task Run(string root,BackupRule original)
    {
        string storage=Directory.CreateDirectory(Path.Combine(root,"history-only")).FullName;
        var now=DateTimeOffset.UtcNow;
        var rule=original with {Hours=1,Target=new(-5,"History fixture","group")};
        var backup=JobBinding.Backup(rule.Target,rule.Source,rule);
        var sync=JobBinding.Sync(rule.Target,rule.Source,rule.Identity,FileRules.Sync);
        Check(sync.Key!=backup.Key,"distinct sync and backup");
        Check(sync.Key!=JobBinding.Sync(rule.Target,rule.Source,rule.Identity+"-replaced",FileRules.Sync).Key,
            "folder replacement cannot inherit pending work");
        Check(backup.Key!=JobBinding.Backup(rule.Target,rule.Source,rule with {Id=Guid.NewGuid()}).Key,
            "new schedule cannot inherit a backup");
        Check(backup.Key==JobBinding.Backup(rule.Target,rule.Source,rule.Next(now)).Key,"next slot preserves identity");
        var edit=rule with {Revision=Guid.NewGuid()};
        var edited=JobBinding.Backup(edit.Target,edit.Source,edit);
        Check(backup.Key!=edited.Key && edited.Key==JobBinding.Backup(edit.Target,edit.Source,edit.Next(now)).Key,
            "a committed edit severs the old binding, ordinary ticks keep the new one");
        Check(edited.Key!=JobBinding.Backup(edit.Target,edit.Source,edit with {Id=Guid.NewGuid()}).Key,
            "a copied rule with a different id cannot reuse an edited job");
        Check(sync.Key!=JobBinding.Sync(rule.Target,rule.Source,rule.Identity,FileRules.Sync,Guid.NewGuid()).Key,
            "an updated calendar does not inherit sync retries");

        var history=new JobHistory(storage,"one");
        await history.Load();
        var trace=await history.Begin(backup,JobStart.Calendar,now,true);
        await trace.Checkpoint!.Save(State);
        var file=Path.Combine(storage,"job-history-one.dpapi");
        var bytes=await File.ReadAllBytesAsync(file);
        foreach(var encoding in new[]{Encoding.UTF8,Encoding.Unicode})
        {
            string compact=encoding.GetString(bytes);
            Check(!compact.Contains("History fixture") && !compact.Contains("protected-test-receipt"),"protected journal");
        }
        try { await history.Begin(backup,JobStart.Manual,null,true); throw new Exception("overlapping backup"); }
        catch(InvalidOperationException) {}
        history=new JobHistory(storage,"one");
        await history.Load();
        var interrupted=history.Items.Single();
        Check(interrupted is {Status:JobStatus.Interrupted,Retryable:true,RetryAt:null} &&
            interrupted.Receipt==State,"recovered interrupted snapshot without auto-send");
        var restoredKey=rule.NewKey(BackupCheckpoint.KeyId(interrupted.Receipt!));
        Check(Path.GetFileName(restoredKey)==$"Backup-{BackupCheckpoint.KeyId(State):N}.tfskey","same local key");
        await history.Clear();
        Check(history.Items.Count==1,"clear keeps recoverable attempts");
        var retry=await history.Begin(backup,JobStart.Calendar,null,true,interrupted);
        Check(retry.Checkpoint!.State==State && retry.Run.Id==interrupted.Id && retry.Run.Retries==1,"receipt survives restart");
        retry.Backup(new(2,34,1,1,"archive",Verified:true),new(2,34,1,1024,"token",[new("file.tmp",false,"mask")]),true);
        await retry.Finish(JobStatus.Warning);
        Check(history.Items.Single() is {Status:JobStatus.Warning,Retryable:false,Receipt:null,
            Examples.Length:1,Totals:{Verified:true,Parts:1,Skipped:1}},"committed result discards recovery data");
        try { await history.Begin(backup,JobStart.Calendar,null,true,interrupted); throw new Exception("stale retry"); }
        catch(InvalidOperationException) {}

        var other=new JobHistory(storage,"two");
        await other.Load();
        Check(other.Items.Count==0,"profile separation");
        File.Copy(file,Path.Combine(storage,"job-history-two.dpapi"));
        try { await other.Load(); throw new Exception("accepted another account's journal"); }
        catch(JobHistoryException) {}
        Check(!other.Ready,"invalid journal fails closed");
        await other.Reset();
        Check(other.Ready && other.Items.Count==0,"explicit reset after corruption");

        JobRun? pending=null;
        foreach(int delay in new[]{1,5,15,0})
        {
            var attempt=await history.Begin(sync,JobStart.Calendar,now,true,pending);
            attempt.Sync(delay==1 ? new(1,0,0,1,Issues:[new("test.txt","pending")]) :
                new(1,0,0,65,Issues:[new("test.txt","read")],Unconfirmed:true));
            await attempt.Finish(JobStatus.Failed);
            pending=history.Last(sync.Key)!;
            Check(pending.Id==attempt.Run.Id && pending.Retryable &&
                pending.RetryAt==(delay==0?null:pending.Finished!.Value.AddMinutes(delay)),"bounded retry delay");
            Check(history.Items.Count==2,"retries stay with original run");
            history=new JobHistory(storage,"one");
            await history.Load();
            pending=history.Last(sync.Key)!;
        }
        await history.Retire(sync.Key);
        Check(!history.Last(sync.Key)!.Retryable,"explicitly stop retrying");
        var stopping=await history.Begin(sync,JobStart.Calendar,now,true);
        await stopping.Suspend();
        history=new JobHistory(storage,"one");
        await history.Load();
        var deferredExit=history.Last(sync.Key)!;
        Check(deferredExit is {Status:JobStatus.Interrupted,RetryAt:not null} && deferredExit.RetryAt<=DateTimeOffset.UtcNow,
            "orderly shutdown preserves scheduled work");
        var resumedExit=await history.Begin(sync,JobStart.Calendar,now,true,deferredExit);
        await resumedExit.Finish(JobStatus.Completed);
        Check(history.Last(sync.Key) is {RetryAt:null,Retryable:false} && resumedExit.Run.Id==stopping.Run.Id,
            "resume once with original identity");
        var cancelled=await history.Begin(sync,JobStart.Manual,null,true);
        await cancelled.Finish(JobStatus.Cancelled,JobReason.Stopped);
        Check(cancelled.Run is {RetryAt:null,Retryable:true},"no automatic replay of cancelled work");
        var finished=await history.Begin(sync,JobStart.Interval,null,true);
        finished.Sync(new(3,4,0,12,Busy:Enumerable.Range(0,12).Select(i=>$"test{i}.txt").ToArray()));
        await finished.Finish(JobStatus.Warning);
        Check(finished.Run.Examples.Length==JobRun.SampleLimit && finished.Run.Totals.Skipped==12 &&
            !history.Items.Single(r=>r.Id==cancelled.Run.Id).Retryable,"skip sample bounded, new run supersedes old");
        var noSpace=await history.Begin(sync,JobStart.Interval,null,true);
        noSpace.Sync(new(0,0,0,1,Issues:[new("large.bin","space")]));
        await noSpace.Finish(JobStatus.Warning);
        Check(noSpace.Run.Reason==JobReason.Space && noSpace.Run.Totals.Downloaded==0,"space warning before download");
        var single=await history.Begin(backup,JobStart.Manual,null,false);
        await single.Finish(JobStatus.Failed,JobReason.Offline);
        Check(single.Checkpoint==null && !single.Run.Retryable && single.Run.RetryAt==null,"one-off backup never retains a secret or retries");
        await history.Clear();
        Check(history.Items.Count==0 && !File.Exists(file),"explicit clear");
        var partial=await history.Begin(sync,JobStart.Interval,null,true);
        partial.InterruptedSync(2,JobReason.Offline);
        await partial.Finish(JobStatus.Failed);
        var continued=await history.Begin(sync,JobStart.Interval,null,true,partial.Run);
        continued.Sync(new(1,1,0,0));
        await continued.Finish(JobStatus.Completed);
        Check(continued.Run is {Previous:JobReason.Offline,RetryAt:null,Totals:{Sent:3,Downloaded:1}},
            "confirmed transfers survive a retry");
        var limited=await history.Begin(backup,JobStart.Calendar,now,true);
        await limited.Checkpoint!.Save(State);
        await limited.Finish(JobStatus.Failed,JobReason.Throttled);
        await history.Load();
        var deferred=history.Last(backup.Key)!;
        Check(deferred is {RetryAt:null,Retryable:true} && deferred.Receipt==State,
            "rate limit keeps prior confirmations for a manual retry only");
        var held=await history.Begin(sync,JobStart.Interval,null,true);
        held.InterruptedSync(9,JobReason.Throttled);
        await held.Finish(JobStatus.Failed);
        var reopened=new JobHistory(storage,"one");
        await reopened.Load();
        Check(reopened.Last(sync.Key) is {Retryable:true,Reason:JobReason.Throttled,Totals.Sent:9} limit &&
            limit.RetryAt-limit.Finished==TimeSpan.FromMinutes(15),"a limited folder check has one later retry");
        var legacy=await new WorkJournal<JobRun>(storage,"one","job-history").Read();
        var compatible=legacy.Single(r=>r.Id==held.Run.Id);
        Check(compatible is {Reason:JobReason.Offline,Retryable:true,Valid:true} &&
            compatible.RetryAt==held.Run.RetryAt && compatible.Totals==held.Run.Totals,
            "0.9.2 must accept the scheduled sync retry without moving it earlier");
        Check(legacy.Single(r=>r.Id==limited.Run.Id) is {Reason:JobReason.Throttled,RetryAt:null,Receipt:not null},
            "the compatibility rule never schedules a backup");
        await reopened.Load();
        var second=await reopened.Begin(sync,JobStart.Interval,null,true,reopened.Last(sync.Key));
        Check(second.Run is {Previous:JobReason.Throttled,Retries:1,RetryAt:null},"retry restores the actual reason");
        await second.Finish(JobStatus.Completed);
        await history.Load();
        await history.Retire(sync.Key);
        var resumed=await history.Begin(backup,JobStart.Calendar,now,true,deferred);
        Check(resumed.Checkpoint!.State==State,"retry carries confirmed parts");
        await resumed.Finish(JobStatus.Completed);
        foreach(var reason in new[]{JobReason.Access,JobReason.Changed,JobReason.Replaced})
        {
            var stopped=await history.Begin(backup,JobStart.Calendar,now,true);
            await stopped.Checkpoint!.Save(State);
            await stopped.Finish(JobStatus.Failed,reason);
            Check(stopped.Run is {RetryAt:null,Retryable:false,Receipt:null},"permanent refusal stops the job");
        }
        await Sweeps(storage,backup,sync,now);
        await Limit(storage,backup,now);
        await OldPauses(storage,sync,now);
        await LegacyLimits(storage,sync,now);
        await DamagedDetails(storage,sync,now);
        await Rollback(storage,sync);
        await LockedJournal(storage,backup,now);
        await Protocol();
        await Routes(storage);
        Console.WriteLine("Passed: job history, encrypted checkpoints, interrupted runs, bounded retries and proxy recovery.");
    }

    private static async Task LegacyLimits(string storage,JobBinding binding,DateTimeOffset now)
    {
        const string profile="limits-092";
        var old=new WorkJournal<JobRun>(storage,profile,"job-history");
        var history=new JobHistory(storage,profile);
        JobRun Row(JobStatus status,JobReason why)=>new JobRun(Guid.NewGuid(),binding,JobStart.Calendar,now,now,true)
            .End(status,why,now);
        // 0.9.2 never scheduled a limited sync or retired it on the next run.
        var first=Row(JobStatus.Failed,JobReason.Throttled) with {RetryAt=null};
        var second=first with {Id=Guid.NewGuid()};
        var completed=Row(JobStatus.Completed,JobReason.None);
        var pause=Row(JobStatus.Failed,JobReason.MassEdit) with {Binding=binding with {Key=new string('A',64)}};
        await old.Save([second,first,pause]);
        await history.Load();
        Check(history.Items.All(r=>!r.Retryable) && history.Items[0].Id==second.Id,
            "two legacy limits remain history instead of turning into queued retries");
        await old.Save([completed,second,first with {Retries=3},pause]);
        await history.Load();
        Check(history.Items.Count==4 && !history.Items.Any(r=>r.Retryable) && history.Items[0].Id==completed.Id,
            "0.9.2 success supersedes both ordinary and exhausted limits on upgrade");
        await history.Clear();
        await history.Load();
        Check(history.Items.Single().Id==pause.Id,"upgrading and clearing old limits keeps another folder's pause");

        await old.Save(Enumerable.Range(1,JobHistory.Limit).Select(i=>first with {
            Id=Guid.NewGuid(),Binding=binding with {Key=i.ToString("X64")}}).ToArray());
        await history.Load();
        await (await history.Begin(binding,JobStart.Manual,null,true)).Finish(JobStatus.Completed);
        Check(history.Items.Count==JobHistory.Limit && history.Items.All(r=>!r.Retryable),
            "a full 0.9.2 history still has room for a new job");

        await old.Save([first with {Retries=3}]);
        await history.Load();
        Check(history.Items.Single() is {Retryable:true,RetryAt:null},"keep an exhausted manual retry on the latest run");
        await old.Save([completed,Row(JobStatus.Failed,JobReason.Offline)]);
        try { await history.Load(); throw new Exception("accepted a conflicting live retry"); }
        catch(JobHistoryException) {}
    }

    private static async Task DamagedDetails(string storage,JobBinding binding,DateTimeOffset now)
    {
        const string profile="damaged-details";
        string file=Path.Combine(storage,$"job-history-detail-{profile}.dpapi");
        var old=new WorkJournal<JobRun>(storage,profile,"job-history");
        var history=new JobHistory(storage,profile);
        var pause=new JobRun(Guid.NewGuid(),binding,JobStart.Interval,null,now,true)
            .End(JobStatus.Failed,JobReason.MassEdit,now);
        var rows=Enumerable.Range(1,JobHistory.Limit-1).Select(i=>new JobRun(Guid.NewGuid(),
            binding with {Key=i.ToString("X64")},JobStart.Calendar,now,now,true)
            .End(JobStatus.Completed,JobReason.None,now)).Append(pause).ToArray();
        await old.Save(rows);
        await File.WriteAllBytesAsync(file,[1]);
        using(File.Open(file,FileMode.Open,FileAccess.Read,FileShare.None))
        {
            try { await history.Load(); throw new Exception("ignored a locked detail journal"); }
            catch(JobHistoryException) {}
            Check(!history.Ready,"a temporary lock must not downgrade the journal");
        }
        await history.Load();
        Check(history.Ready && history.Incomplete && history.Items.Select(r=>r.Id).SequenceEqual(rows.Select(r=>r.Id)),
            "bad details cannot hide the 150 main rows or release an old pause");
        await history.Clear();
        Check(!history.Incomplete && !File.Exists(file) && history.Items.Single().Id==pause.Id,
            "clear removes damaged details but not the pause");

        var run=await history.Begin(rows[0].Binding,JobStart.Calendar,now,true);
        await run.Finish(JobStatus.Failed,JobReason.Throttled);
        using(File.Open(file,FileMode.Open,FileAccess.Read,FileShare.None))
        {
            try { await history.Load(); throw new Exception("ignored a locked retry"); }
            catch(JobHistoryException) {}
        }
        await history.Load();
        Check(!history.Incomplete && history.Last(run.Run.Binding.Key)?.Reason==JobReason.Throttled,
            "the exact reason returns when a temporary lock is released");
        var bytes=await File.ReadAllBytesAsync(file);
        bytes[^1]^=1;
        await File.WriteAllBytesAsync(file,bytes);
        await history.Load();
        Check(history.Incomplete && history.Last(run.Run.Binding.Key) is {Reason:JobReason.Offline} retry && retry.RetryAt==run.Run.RetryAt &&
            retry.RetryAt!=null && history.Last(binding.Key)?.Id==pause.Id,
            "bad authentication of the details preserves the main retry time and pause");
        await new WorkJournal<JsonElement>(storage,profile,"job-history-detail").Save([JsonSerializer.SerializeToElement(new{bad=true})]);
        await history.Load();
        Check(history.Incomplete && history.Items.Count==2,"invalid detail schema does not invalidate the main history");
    }

    private static async Task Rollback(string storage,JobBinding binding)
    {
        const string profile="rollback";
        var old=new WorkJournal<JobRun>(storage,profile,"job-history");
        var history=new JobHistory(storage,profile);
        await history.Load();
        var run=await history.Begin(binding,JobStart.Interval,null,true);
        await run.Finish(JobStatus.Failed,JobReason.Throttled);
        var legacy=await old.Read();
        await old.Save(legacy);
        await history.Load();
        Check(history.Last(binding.Key) is {Reason:JobReason.Throttled} held && held.RetryAt==run.Run.RetryAt,
            "an older writer can save the same rows without losing the rate limit");

        var other=binding with {Key=new string('E',64)};
        using(File.Open(Path.Combine(storage,$"job-history-{profile}.dpapi"),FileMode.Open,FileAccess.Read,FileShare.Read))
        {
            try { await history.Begin(other,JobStart.Manual,null,true); throw new Exception("primary write succeeded"); }
            catch(JobHistoryException) {}
        }
        history=new JobHistory(storage,profile);
        await history.Load();
        Check(history.Items.Single() is {Reason:JobReason.Throttled} restored && restored.Id==run.Run.Id,
            "a failed second write leaves the previous retry intact");
        await old.Save([legacy.Single() with {Id=Guid.NewGuid()}]);
        await history.Load();
        Check(!history.Incomplete && history.Items.Single().Reason==JobReason.Offline,"never attach an old rate limit to other work");
        var file=Path.Combine(storage,$"job-history-detail-{profile}.dpapi");
        var stale=await File.ReadAllBytesAsync(file);
        await history.Clear();
        Check(!File.Exists(file) && history.Items.Single().Retryable,"clear removes stale details for a different queue");
        await old.Save([]);
        await File.WriteAllBytesAsync(file,stale);
        history=new JobHistory(storage,profile);
        await history.Load();
        await history.Clear();
        Check(!File.Exists(file) && history.Items.Count==0,"clear removes stale details even for an empty main journal");

        await (await history.Begin(binding,JobStart.Manual,null,true)).Finish(JobStatus.Failed,JobReason.Throttled);
        await (await history.Begin(other,JobStart.Manual,null,true)).Finish(JobStatus.Completed);
        await history.Clear();
        var details=await new WorkJournal<JsonElement>(storage,profile,"job-history-detail").Read();
        await history.Load();
        Check(details.Length==1 && history.Items.Single().Reason==JobReason.Throttled,
            "clear keeps only the current companion when a deferred retry survives");
    }

    private static async Task LockedJournal(string storage,JobBinding binding,DateTimeOffset now)
    {
        var history=new JobHistory(storage,"locked");
        await history.Load();
        var attempt=await history.Begin(binding,JobStart.Calendar,now,true);
        string file=Path.Combine(storage,"job-history-locked.dpapi");
        Task write;
        using(File.Open(file,FileMode.Open,FileAccess.Read,FileShare.Read))
        {
            write=attempt.Checkpoint!.Save(State);
            await Task.Delay(75);
            Check(attempt.Run.Receipt==null,"no acknowledgement while the journal is locked");
        }
        await write;
        Check(history.Ready && attempt.Run.Receipt==State,"brief reader released before committing receipt");
        using(File.Open(file,FileMode.Open,FileAccess.Read,FileShare.Read))
        {
            try
            {
                await attempt.Checkpoint!.Save(State.Replace("protected-test-receipt","uncommitted"));
                throw new Exception("long-held lock incorrectly acknowledged");
            }
            catch(JobHistoryException) {}
        }
        Check(!history.Ready,"stop after bounded local retries");
        await history.Load();
        Check(history.Items.Single() is {Status:JobStatus.Interrupted,RetryAt:null} &&
            history.Items.Single().Receipt==State,"last durable state survives a sustained lock");
        await history.Retire(binding.Key);
        using(File.Open(file,FileMode.Open,FileAccess.Read,FileShare.Read))
        {
            write=history.Clear();
            await Task.Delay(75);
            Check(!write.IsCompleted && history.Items.Count==1,"clear waits for a reader");
        }
        await write;
        Check(history.Ready && !File.Exists(file) && history.Items.Count==0,"clear succeeds after a short lock");
    }

    private static async Task Sweeps(string storage,JobBinding backup,JobBinding sync,DateTimeOffset now)
    {
        const string profile="sweeps";
        var history=new JobHistory(storage,profile);
        await history.Load();
        var copy=await history.Begin(backup,JobStart.Calendar,now,true);
        copy.Backup(new(2,34,1,0,"archive",Verified:true),new(2,34,0,1024,"token",[]),true);
        await copy.Finish(JobStatus.Completed);
        for(int i=0;i<200;i++)
        {
            var empty=await history.Begin(sync,JobStart.Interval,null,true);
            empty.Sync(new(0,0,0,0));
            await empty.Finish(JobStatus.Completed);
        }
        history=new JobHistory(storage,profile);
        await history.Load();
        Check(history.Items.Single().Id==copy.Run.Id,"200 idle sweeps preserve backup history across restart");
        async Task Warn(JobBinding binding,string file,string cause,bool repeat)
        {
            var item=await history.Begin(binding,JobStart.Interval,null,true);
            item.Sync(new(0,0,0,1,Issues:[new(file,cause)]));
            Check(item.RepeatedWarning==repeat,"same folder, cause and path set only");
            await item.Finish(JobStatus.Warning);
        }
        await Warn(sync,"a.bin","databaseType",false);
        history=new JobHistory(storage,profile);
        await history.Load();
        await Warn(sync,"a.bin","databaseType",true);
        Check(history.Items.Count==2,"repeated skip did not create an entry");
        await Warn(sync,"b.bin","databaseType",false);
        await Warn(sync,"b.bin","size",false);
        await Warn(sync with {Key=new string('A',64)},"b.bin","size",false);
        var clean=await history.Begin(sync,JobStart.Interval,null,true);
        clean.Sync(new(0,0,0,0));
        await clean.Finish(JobStatus.Completed);
        await Warn(sync,"b.bin","size",false);
        foreach(var start in new[]{JobStart.Manual,JobStart.Calendar})
        {
            var explicitRun=await history.Begin(sync,start,now,true);
            explicitRun.Sync(new(0,0,0,0));
            await explicitRun.Finish(JobStatus.Completed);
            Check(history.Items[0].Id==explicitRun.Run.Id,"keep requested empty runs");
        }
        var bound=new WorkJournal<JobRun>(storage,profile,"job-history");
        var full=Enumerable.Range(1,JobHistory.Limit).Select(i=>copy.Run with {
            Id=Guid.NewGuid(),Binding=backup with {Key=i.ToString("X64")}}).ToArray();
        await bound.Save(full);
        await history.Load();
        var pass=await history.Begin(sync,JobStart.Interval,null,true);
        var restarted=new JobHistory(storage,profile);
        await restarted.Load();
        Check(restarted.Last(sync.Key) is {Status:JobStatus.Interrupted,Retryable:true},
            "an active scan is recoverable even at the limit");
        pass.Sync(new(0,0,0,0));
        await pass.Finish(JobStatus.Completed);
        await history.Load();
        Check(history.Items.Select(row=>row.Id).SequenceEqual(full.Select(r=>r.Id)),"no eviction by empty scan at capacity");
        var cleared=await history.Begin(sync,JobStart.Interval,null,true);
        await history.Clear();
        cleared.Sync(new(0,0,0,0));
        await cleared.Finish(JobStatus.Completed);
        Check(history.Items.Count==0,"never restore a row that was explicitly cleared");
    }

    private static async Task Limit(string storage,JobBinding binding,DateTimeOffset now)
    {
        var store=new WorkJournal<JobRun>(storage,"bounded","job-history");
        JobRun Fixture(int id)=>new JobRun(Guid.NewGuid(),binding with {Key=id.ToString("X64")},
            JobStart.Calendar,now,now,true).End(JobStatus.Failed,JobReason.Offline,now);
        var pending=Enumerable.Range(1,JobHistory.Limit).Select(Fixture).ToArray();
        await store.Save(pending);
        var history=new JobHistory(storage,"bounded");
        await history.Load();
        try { await history.Begin(binding,JobStart.Calendar,now,true); throw new Exception("evicted pending state"); }
        catch(InvalidOperationException) {}
        await history.Retire(pending[0].Binding.Key);
        var next=await history.Begin(binding,JobStart.Interval,null,true);
        await next.Finish(JobStatus.Completed);
        await history.Load();
        Check(history.Items.Count==JobHistory.Limit && history.Last(pending[0].Binding.Key)==null &&
            history.Items.Last().Id==pending[^1].Id && history.Items.First().Id==next.Run.Id,
            "trim only finished jobs, never pending receipts");
    }

    // An old mass edit pause may exist only here. It is not a finished job, and
    // it must not use up the room of other folders either.
    private static async Task OldPauses(string storage,JobBinding binding,DateTimeOffset now)
    {
        const string profile="pauses";
        var store=new WorkJournal<JobRun>(storage,profile,"job-history");
        JobBinding Job(int id)=>binding with {Key=id.ToString("X64")};
        JobRun Fixture(int id,JobStatus status,JobReason reason)=>
            new JobRun(Guid.NewGuid(),Job(id),JobStart.Interval,null,now,true).End(status,reason,now);
        var pause=Fixture(0,JobStatus.Failed,JobReason.MassEdit);
        var history=new JobHistory(storage,profile);
        async Task Open(IEnumerable<JobRun> newer)
        {
            await store.Save([..newer,pause]);
            history=new JobHistory(storage,profile);
            await history.Load();
        }
        async Task Finish(int id)
        {
            var run=await history.Begin(Job(id),JobStart.Manual,null,true);
            await run.Finish(JobStatus.Completed);
        }
        async Task Kept(int count,string step)
        {
            var saved=new JobHistory(storage,profile);
            await saved.Load();
            Check(saved.Last(pause.Binding.Key)?.Id==pause.Id && saved.Items.Count==count,step);
        }
        await Open(Enumerable.Range(1,JobHistory.Limit-1).Select(i=>Fixture(i,JobStatus.Completed,JobReason.None)));
        await Finish(1001);
        await Finish(1002);
        await Kept(JobHistory.Limit,"run 151 evicts a finished job, not a pause");
        await history.Clear();
        await Kept(1,"clear keeps an unsettled pause");

        var retries=Enumerable.Range(1,JobHistory.Limit).Select(i=>Fixture(i,JobStatus.Failed,JobReason.Offline)).ToArray();
        await Open(retries.Skip(1));
        await Finish(1001);
        await Finish(1002);
        await Kept(JobHistory.Limit+1,"a pause does not block another folder at the limit");
        async Task CheckDowngrade()
        {
            var old=await store.Read();
            Check(old.Length<=JobHistory.Limit && old.Any(r=>r.Id==pause.Id) &&
                old.All(r=>r.Valid && !(r.Reason==JobReason.Throttled && r.RetryAt!=null)),
                "0.9.2 reads a bounded journal and sees the unanswered pause");
            await store.Save(old);
            var recovered=new JobHistory(storage,profile);
            await recovered.Load();
            Check(recovered.Items.Select(r=>r.Id).SequenceEqual(history.Items.Select(r=>r.Id)),
                "a full journal preserves order and every deferred job");
        }
        await CheckDowngrade();
        await Open(retries);
        await history.Clear();
        await CheckDowngrade();
        try { await Finish(1001); throw new Exception("evicted a pending retry"); }
        catch(InvalidOperationException) {}
        await Kept(JobHistory.Limit+1,"a refused run keeps the pause");
        await history.Clear(r=>r.Id==pause.Id);
        Check(history.Items.Count==JobHistory.Limit && history.Last(pause.Binding.Key)==null,"a settled pause can be cleared");

        await Open([]);
        string file=Path.Combine(storage,$"job-history-{profile}.dpapi");
        await File.WriteAllBytesAsync(file,[1]);
        try { await history.Load(); throw new Exception("damaged history accepted"); }
        catch(JobHistoryException) {}
        await history.Reset();
        await Kept(1,"reset keeps a pause that was already read");
        await Finish(0);
        await history.Clear();
        Check(history.Items.Count==0,"an approved run releases the old pause");
    }

    private static async Task Protocol()
    {
        string sample="{\"event\":\"backupCheckpoint\",\"state\":"+State+"}\n";
        string sent="{\"ok\":true,\"files\":1,\"parts\":1,\"bytes\":9,\"skipped\":0,\"catalog\":\"test\"}\n";
        string failed="{\"ok\":false,\"error\":\"stopped\",\"backupFailure\":\"storage\"}\n";
        const string next="{\"ok\":true,\"files\":[],\"next\":null}\n";
        var preparing=State.Insert(1,"\"preparing\":\""+new string('b',64)+"\",");
        Check(BackupCheckpoint.KeyId(preparing)==BackupCheckpoint.KeyId(State),"preserve the chosen local key name");
        foreach(string value in new[]{"{}",State.Replace("protected-test-receipt",new string('a',BackupCheckpoint.MaxBytes)),
            preparing.Replace("null","\"envelope\""), State.Insert(1,"\"preparing\":\"short\","), State.Insert(1,"\"preparing\":null,"),
            State.Replace("protected-test-receipt",""),State.Insert(1,"\"password\":\"fixture\",")})
        {
            try { BackupCheckpoint.KeyId(value); throw new Exception("malformed checkpoint accepted"); }
            catch(InvalidDataException) {}
        }
        foreach(string reason in new[]{"access","throttled"})
        {
            string stop=JsonSerializer.Serialize(new{ok=false,error="fixture",stop=reason});
            using var refused=new DriveClient(new StringReader(stop),new StringWriter());
            try { await refused.ListAsync(null); throw new Exception("refusal was ignored"); }
            catch(RejectedDriveException rejected) { Check(rejected.Throttled==(reason=="throttled"),"typed stop reason"); }
        }
        foreach(bool fail in new[]{false,true})
        {
            using var log=new StringWriter();
            using var client=new DriveClient(new StringReader(sample+(fail?failed:sent)+next),log);
            string? saved=null;
            var checkpoint=new BackupCheckpoint(State,s=>
            {
                if(fail) throw new IOException("fixture");
                saved=s;
                return Task.CompletedTask;
            });
            try
            {
                var response=await client.BackupAsync("folder","fixture.tfskey",0,"token",_=>{},checkpoint:checkpoint);
                Check(!fail && response.Files==1 && saved==State,"persist before acknowledgement");
            }
            catch(BackupDeliveryException ex) when(fail && ex.Reason=="storage") {}
            Check((await client.ListAsync(null)).Files.Count==0,"drain failure before next command");
            var lines=log.ToString().Split('\n',StringSplitOptions.RemoveEmptyEntries).Select(s=>JsonSerializer.Deserialize<JsonElement>(s)).ToArray();
            Check(lines.Length==3 && lines[0].GetProperty("resume").GetProperty("sealed").GetString()=="protected-test-receipt" &&
                lines[1].GetProperty("stored").GetBoolean()!=fail,"resume existing checkpoint and acknowledge commit");
        }
    }

    private static async Task Routes(string root)
    {
        var store=new ConnectionStore(root,false);
        var a=new ProxyProfile("socks5","127.0.0.1",1080);
        var b=new ProxyProfile("http","127.0.0.1",9090);
        const string ok="{\"ok\":true}\n";
        const string offline="{\"ok\":false,\"error\":\"offline\",\"transient\":true}\n";
        using var log=new StringWriter();
        using var client=new DriveClient(new StringReader(ok+offline+ok+ok+ok),log);
        await store.Apply(a,client,null);
        try { await store.Reconnect(client,a); throw new Exception("offline proxy continued"); }
        catch(TemporaryDriveException) {}
        Check(await store.Load()==a,"outage preserves the original choice");
        Check(await store.Apply(a,client,a)==a,"explicitly reapplying a failed route reconnects");
        await store.Apply(b,client,a);
        var reopened=new ConnectionStore(root,false);
        Check(await reopened.Reconnect(client,b)==b,"retry on new route after restart");
        await reopened.Save(ProxyProfile.Direct);
        try { await reopened.Reconnect(client,b); throw new Exception("missing profile fell back to direct"); }
        catch(InvalidDataException) {}
        var ports=log.ToString().Split('\n',StringSplitOptions.RemoveEmptyEntries)
            .Select(s=>JsonSerializer.Deserialize<JsonElement>(s).GetProperty("proxy").GetProperty("port").GetInt32());
        Check(ports.SequenceEqual([1080,1080,1080,9090,9090]),"no implicit direct connection on failure or restart");
    }
}
#endif
