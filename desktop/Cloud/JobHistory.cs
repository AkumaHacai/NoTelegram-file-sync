#if WINDOWS
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace TfsDesktop;

internal enum JobKind { Sync, Backup, Export }
internal enum JobStart { Calendar, Interval, Manual, BusyFiles }
internal enum JobStatus { Running, Completed, Warning, Cancelled, Failed, Interrupted }
internal enum JobReason
{
    None, Offline, Unconfirmed, Changed, Storage, Busy, Skipped, Conflict, Verification,
    Access, Missing, Other, Stopped, Connection, Replaced, Export, Throttled, Space, MassEdit
}

// A history entry cannot supply a path or a destination for an upload. Always
// resolve its binding against the active account's approved folders and rules.
internal sealed record JobBinding(string Key,JobKind Kind,string Folder,string Destination,bool Saved)
{
    internal static JobBinding Sync(Target target,string path,string identity,FileRules rules,Guid? revision=null)=>
        Create(JobKind.Sync,target,path,identity,rules,null,revision);

    internal static JobBinding Backup(Target target,string source,BackupRule? rule,DatabaseSource? database=null)
    {
        database??=rule?.Database;
        return Create(database==null?JobKind.Backup:JobKind.Export,target,database?.Name??source,
            rule?.Identity??"",rule?.Rules,rule?.Id,rule?.Revision);
    }

    private static JobBinding Create(JobKind kind,Target target,string source,string identity,FileRules? rules,Guid? id,Guid? revision)
    {
        // Legacy rules keep their original identity until a successful edit.
        var binding=new {kind,target.Id,target.Kind,source,identity,rules,rule=id};
        var bytes=revision==null?JsonSerializer.SerializeToUtf8Bytes(binding):
            JsonSerializer.SerializeToUtf8Bytes(new {binding,revision});
        var key=Convert.ToHexString(SHA256.HashData(bytes));
        var leaf=Path.GetFileName(Path.TrimEndingDirectorySeparator(source));
        return new(key,kind,DriveClient.Display(leaf,128),target.DisplayName(128),target.Id==0);
    }
}

internal sealed record JobTotals(long Sent=0,long Downloaded=0,long Skipped=0,long Conflicts=0,long Parts=0,bool? Verified=null);

internal sealed record JobRun(Guid Id,JobBinding Binding,JobStart Start,DateTimeOffset? Due,DateTimeOffset Started,
    bool Resumable,JobStatus Status=JobStatus.Running,JobReason Reason=JobReason.None)
{
    public DateTimeOffset? Finished {get;init;}
    public DateTimeOffset? RetryAt {get;init;}
    public int Retries {get;init;}
    public JobReason Previous {get;init;}
    public JobTotals Totals {get;init;}=new();
    public BackupExclusion[] Examples {get;init;}=[];
    public string? Receipt {get;init;}
    public string? WarningKey {get;init;}
    internal bool Sweep=>Binding.Kind==JobKind.Sync && Start==JobStart.Interval && Due==null && Retries==0;

    internal const int SampleLimit=8;
    internal const int RetryLimit=3;
    internal bool Retryable=>Resumable && Status is JobStatus.Interrupted or JobStatus.Failed or JobStatus.Cancelled &&
        Reason is not (JobReason.Changed or JobReason.Replaced or JobReason.Access or JobReason.Busy or JobReason.MassEdit) &&
        (Reason!=JobReason.Throttled || Receipt!=null || Binding.Kind==JobKind.Sync);
    internal bool Valid=>Id!=Guid.Empty && Binding is {Key.Length:64,Folder.Length:>0 and <=129,Destination.Length:>0 and <=129} &&
        Binding.Key.All(char.IsAsciiHexDigit) && Enum.IsDefined(Binding.Kind) && Enum.IsDefined(Start) &&
        Enum.IsDefined(Status) && Enum.IsDefined(Reason) && Enum.IsDefined(Previous) && Started!=default &&
        (Status==JobStatus.Running)==(Finished==null) && Retries>=0 &&
        Totals is {Sent:>=0,Downloaded:>=0,Skipped:>=0,Conflicts:>=0,Parts:>=0} &&
        Examples is {Length:<=SampleLimit} && Examples.All(e=>e is {Path.Length:>0 and <=201,Reason.Length:>0 and <32}) &&
        (WarningKey==null || Sweep && WarningKey.Length==64 && WarningKey.All(char.IsAsciiHexDigit)) &&
        (Receipt==null || Binding.Kind==JobKind.Backup && Resumable && Receipt.Length is >0 and <=BackupCheckpoint.MaxBytes) &&
        (RetryAt==null || Retryable && Retries<RetryLimit && (Reconcilable(Reason) ||
            Status==JobStatus.Interrupted && Reason==JobReason.Stopped && Start!=JobStart.Manual));

    // A sync retry compares the folder with the chat first, so it is also safe
    // after a rate limit. A backup still needs an explicit retry in that case.
    private bool Reconcilable(JobReason reason)=>reason is JobReason.Offline or JobReason.Unconfirmed ||
        reason==JobReason.Throttled && Binding.Kind==JobKind.Sync;

    internal JobRun End(JobStatus status,JobReason reason,DateTimeOffset now)
    {
        var result=this with {Finished=now,Status=status,Reason=reason,RetryAt=null};
        if(!result.Retryable) return result with {Receipt=null};
        if(status!=JobStatus.Failed || !Reconcilable(reason) || Retries>=RetryLimit)
            return result;
        return result with {RetryAt=now.AddMinutes(reason==JobReason.Throttled ? 15 : Retries switch {0=>1,1=>5,_=>15})};
    }

    public override string ToString()=>$"{Binding.Kind} {Status} {Reason}";
}

internal sealed class JobHistoryException():InvalidOperationException(JobHistory.Unavailable);

internal sealed class JobHistory(string directory,string profile)
{
    internal const string Unavailable="История недоступна. Задания приостановлены. Проверьте доступ к профилю Windows и свободное место.";
    internal const int Limit=150;
    private readonly WorkJournal<JobRun> store=new(directory,profile,"job-history");
    private readonly WorkJournal<Detail> details=new(directory,profile,"job-history-detail");
    private Detail? activeDetail;
    private bool detailsMayExist;
    private readonly SemaphoreSlim writer=new(1,1);
    private volatile JobRun[] items=[];
    internal IReadOnlyList<JobRun> Items=>items;
    internal bool Ready {get;private set;}
    internal bool Incomplete {get;private set;}
    internal JobRun? Last(string key)=>Array.Find(items,r=>r.Binding.Key==key);

    internal async Task Load()
    {
        try
        {
            activeDetail=null;
            detailsMayExist=true;
            Incomplete=false;
            var rows=await store.Read();
            if(rows.Length>=Limit || rows.Any(r=>r is {Reason:JobReason.Offline,RetryAt:not null}))
            {
                // Keep the original rows for matching the companion. A malformed
                // companion cannot mask a problem in the primary journal.
                items=Prepare([..rows]);
                try
                {
                    if(await ReadDetail(rows) is {} detail)
                    {
                        items=Prepare(Merge(rows,detail));
                        activeDetail=detail;
                    }
                }
                catch(Exception ex) when(DamagedDetail(ex)) { Incomplete=true; }
            }
            else items=Prepare(rows);
            Ready=true;
        }
        catch { Ready=false; throw new JobHistoryException(); }
    }

    private static JobRun[] Prepare(JobRun[] saved)
    {
        if(saved.Any(r=>r is not {Valid:true}) || saved.DistinctBy(r=>r.Id).Count()!=saved.Length ||
            saved.Count(r=>!Held(saved,r))>Room(saved)) throw new InvalidDataException();
        var active=new HashSet<string>();
        for(int i=0;i<saved.Length;i++)
        {
            var job=saved[i];
            if(job.Receipt!=null) BackupCheckpoint.KeyId(job.Receipt);
            bool latest=active.Add(job.Binding.Key);
            // 0.9.2 never scheduled a limited sync or retired it on the next run.
            // A current run without a deadline can still be retried after three attempts.
            if(job is {Binding.Kind:JobKind.Sync,Status:JobStatus.Failed,Reason:JobReason.Throttled,
                Resumable:true,RetryAt:null} && (!latest || job.Retries<JobRun.RetryLimit))
                saved[i]=job with {Resumable=false};
            else if(!latest && (job.Status==JobStatus.Running || job.Retryable)) throw new InvalidDataException();
            // An unacknowledged shutdown needs an explicit retry.
            if(job.Status==JobStatus.Running)
                saved[i]=job.End(JobStatus.Interrupted,JobReason.Stopped,DateTimeOffset.UtcNow);
        }
        return Bound(saved);
    }

    internal async Task Reset()
    {
        if(Ready) throw new InvalidOperationException();
        // The last readable state can still hold a pause nobody approved.
        await Write(items.Where(r=>Held(items,r)).ToArray());
        await Load();
    }

    // Older builds could record a mass edit pause only here. A later run of the
    // same job needs an approval, so the latest entry is still unanswered.
    private static bool Held(JobRun[] list,JobRun run)=>run.Reason==JobReason.MassEdit &&
        Array.Find(list,r=>r.Binding.Key==run.Binding.Key)?.Id==run.Id;

    // The serial transfer queue can have one provisional sweep. Keep its
    // crash record without evicting an older job before the outcome is known.
    private static int Room(JobRun[] list)=>list.Any(r=>r.Sweep && r.Status==JobStatus.Running) ? Limit+1 : Limit;

    private static JobRun[] Bound(JobRun[] list)
    {
        while(list.Length>Limit)
        {
            int remove=Array.FindLastIndex(list,r=>r.Status!=JobStatus.Running && !r.Retryable && !Held(list,r));
            if(remove<=0) // Never the run that has just finished.
            {
                // A paused folder must not stop the jobs of other folders.
                if(list.Count(r=>!Held(list,r))<=Limit) return list;
                throw new InvalidOperationException("Сначала завершите задания, ожидающие повтора.");
            }
            if(list.Length<=Room(list)) return list;
            list=[..list[..remove],..list[(remove+1)..]];
        }
        return list;
    }

    // 0.9.2 rejects a scheduled Throttled retry or an extra pause above 150.
    // It also discards unknown JSON properties on save. Keep only the missing
    // information in a second user-protected journal, tied to the exact rows
    // it describes. A different or cleared history must never replay old work.
    private sealed record Detail(string State,Guid[] Throttled,Dictionary<int,JobRun> Overflow);

    private static string State(JobRun[] rows)
    {
        var bytes=JsonSerializer.SerializeToUtf8Bytes(rows);
        try { return Convert.ToHexString(SHA256.HashData(bytes)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    // DataProtectionProvider reports malformed ASN.1 and a bad authentication
    // tag via WinRT. Sharing violations and access failures must still stop writes.
    private static bool DamagedDetail(Exception ex)=>ex is InvalidDataException or JsonException or CryptographicException ||
        ex is COMException && ((uint)ex.HResult>>8==0x800931 || (uint)ex.HResult==0xC000A002);

    private async Task<Detail?> ReadDetail(JobRun[] rows)
    {
        var saved=await details.Read();
        if(saved.Length==0) return null;
        if(saved.Length>2 || saved.Any(d=>d is not {State.Length:64,Overflow:not null,Throttled:not null}) ||
            saved.Length==2 && saved[0].State==saved[1].State) throw new InvalidDataException();
        var state=State(rows);
        return Array.Find(saved,d=>d.State==state);
    }

    private static JobRun[] Merge(JobRun[] rows,Detail detail)
    {
        var result=rows.ToList();
        foreach(var (index,job) in detail.Overflow.OrderBy(p=>p.Key))
        {
            if(index<0 || index>result.Count || job==null) throw new InvalidDataException();
            result.Insert(index,job);
        }
        var limited=detail.Throttled.ToHashSet();
        for(int i=0;i<result.Count;i++)
        {
            var job=result[i];
            if(!limited.Remove(job.Id)) continue;
            if(job is not {Binding.Kind:JobKind.Sync,Reason:JobReason.Offline,RetryAt:not null})
                throw new InvalidDataException();
            result[i]=job with {Reason=JobReason.Throttled};
        }
        if(limited.Count!=0) throw new InvalidDataException();
        return result.ToArray();
    }

    private async Task Write(JobRun[] list,bool clear=false)
    {
        // Keep unanswered pauses, active jobs and backup checkpoints visible.
        int Priority(JobRun r)=>Held(list,r) || r.Status==JobStatus.Running || r.Receipt!=null ? 2 :
            r.Retryable ? 1 : 0;
        var limited=list.Where(r=>r is {Binding.Kind:JobKind.Sync,Reason:JobReason.Throttled,RetryAt:not null})
            .Select(r=>r.Id).ToHashSet();
        if(list.Length<=Limit && limited.Count==0)
        {
            await store.Save(list);
            // An older client can change or empty the main file and leave a
            // companion we never needed to open. Remove it on the next save.
            if(detailsMayExist || !Ready) await details.Save([]);
            detailsMayExist=false;
            activeDetail=null;
            return;
        }
        var saved=list.Select(r=>limited.Contains(r.Id)?r with {Reason=JobReason.Offline}:r).ToArray();
        var extra=Enumerable.Range(0,list.Length).Reverse().OrderBy(i=>Priority(list[i]))
            .Take(list.Length-Limit).ToDictionary(i=>i,i=>saved[i]);
        var rows=saved.Where((_,i)=>!extra.ContainsKey(i)).ToArray();
        var next=new Detail(State(rows),limited.ToArray(),extra);
        // Until the main write commits, a crash must still leave the previous
        // state readable. With identical rows the detail write is the commit.
        bool unchanged=activeDetail?.State==next.State;
        detailsMayExist=true;
        var prior=unchanged ? null : activeDetail;
        await details.Save(prior!=null ? [next,prior] : [next]);
        if(!unchanged) await store.Save(rows);
        if(clear && prior!=null) await details.Save([next]);
        activeDetail=next;
    }

    private async Task Commit(Func<JobRun[],JobRun[]> update,bool clear=false)
    {
        await writer.WaitAsync();
        try
        {
            if(!Ready) throw new JobHistoryException();
            var next=Bound(update(items));
            if(next.Any(r=>!r.Valid)) throw new InvalidDataException();
            try { await Write(next,clear); }
            catch { Ready=false; throw new JobHistoryException(); }
            items=next;
            if(clear) Incomplete=false;
        }
        finally { writer.Release(); }
    }

    // Clearing completed history never drops an in-flight checkpoint or a
    // pending retry. The user can explicitly stop retries before clearing.
    // An old pause also stays until the caller confirms that it is settled.
    internal Task Clear(Func<JobRun,bool>? settled=null)=>Commit(list=>list.Where(r=>
        r.Status==JobStatus.Running || r.Retryable || Held(list,r) && settled?.Invoke(r)!=true).ToArray(),clear:true);

    internal Task Retire(string key)=>Commit(list=>list.Select(r=>r.Binding.Key==key && r.Retryable ?
        r with {Resumable=false,Receipt=null,RetryAt=null}:r).ToArray());

    internal async Task<JobAttempt> Begin(JobBinding binding,JobStart start,DateTimeOffset? due,bool resumable,
        JobRun? retry=null)
    {
        JobRun run=new(Guid.NewGuid(),binding,start,due,DateTimeOffset.UtcNow,resumable);
        string? previousWarning=null;
        await Commit(list=>
        {
            var previous=Array.Find(list,r=>r.Binding.Key==binding.Key);
            previousWarning=previous?.WarningKey;
            if(previous?.Status==JobStatus.Running) throw new InvalidOperationException("Дождитесь окончания операции.");
            if(retry!=null)
            {
                if(previous!=retry || !retry.Retryable || !resumable) throw new InvalidOperationException("Задание уже изменилось.");
                run=run with {Id=retry.Id,Start=retry.Start,Due=retry.Due,Retries=checked(retry.Retries+1),
                    Previous=retry.Reason,Receipt=retry.Receipt,
                    Totals=new(retry.Totals.Sent,retry.Totals.Downloaded)};
            }
            var next=new List<JobRun>(list.Length+1){run};
            foreach(var old in list)
            {
                if(old.Id==run.Id) continue;
                next.Add(old.Binding.Key==binding.Key && old.Retryable?
                    old with {Resumable=false,Receipt=null,RetryAt=null}:old);
            }
            return next.ToArray();
        });
        return new(this,run,previousWarning);
    }

    internal Task Save(JobRun run,bool fold=false)=>Commit(list=>
    {
        int i=Array.FindIndex(list,r=>r.Id==run.Id && r.Retries==run.Retries && r.Status==JobStatus.Running);
        if(i<0) throw new InvalidDataException();
        if(fold)
        {
            var retained=list.Where(r=>r.Id!=run.Id).ToArray();
            int previous=Array.FindIndex(retained,r=>r.Binding.Key==run.Binding.Key);
            if(previous>=0 && run.Status==JobStatus.Completed && retained[previous].WarningKey!=null)
                retained[previous]=retained[previous] with {WarningKey=null};
            return retained;
        }
        JobRun[] next=[..list];
        next[i]=run;
        return next;
    });
}

internal sealed class JobAttempt(JobHistory history,JobRun run,string? previousWarning=null)
{
    private readonly JobTotals prior=run.Totals;
    internal bool CompletedWork {get;private set;}
    internal bool RepeatedWarning {get;private set;}
    internal JobRun Run {get;private set;}=run;
    internal BackupCheckpoint? Checkpoint=>Run is {Resumable:true,Binding.Kind:JobKind.Backup} ?
        new(Run.Receipt,async state=>
        {
            var next=Run with {Receipt=state};
            await history.Save(next);
            Run=next;
        }):null;

    internal void Summary(JobTotals totals,IEnumerable<BackupExclusion> examples,JobReason reason)
    {
        var sample=examples.Where(e=>!string.IsNullOrEmpty(e.Path) && !Path.IsPathRooted(e.Path))
            .DistinctBy(e=>e.Path,StringComparer.OrdinalIgnoreCase).Take(JobRun.SampleLimit)
            .Select(e=>new BackupExclusion(DriveClient.Display(e.Path,200),e.Directory,
                e.Reason is {Length:>0 and <32}?e.Reason:"other")).ToArray();
        Run=Run with {Totals=totals,Examples=sample,Reason=reason};
    }

    // A retry only reports newly transferred files. Keep confirmed counts from
    // prior attempts, but recompute conflicts and skipped files on every scan.
    internal void InterruptedSync(int sent,JobReason reason)
    {
        if(!CompletedWork) Summary(new(prior.Sent+sent,prior.Downloaded),[],reason);
    }

    internal void Sync(SyncResult result)
    {
        CompletedWork=true;
        var skipped=(result.Issues??[]).Select(i=>new BackupExclusion(i.Relative,false,i.Reason))
            .Concat((result.Busy??[]).Select(name=>new BackupExclusion(name,false,"busy")))
            .Concat((result.Restricted??[]).Select(name=>new BackupExclusion(name,false,"restricted")))
            .Concat(result.Exclusions??[]);
        var reason=result.Unconfirmed || result.Issues?.Any(i=>i.Reason=="pending")==true?JobReason.Unconfirmed:result.RetryConnection?JobReason.Offline:
            result.Issues?.Any(i=>i.Reason=="space")==true?JobReason.Space:
            result.Conflicts>0?JobReason.Conflict:result.Busy?.Length>0?JobReason.Busy:
            result.Skipped>0?JobReason.Skipped:JobReason.None;
        Summary(new(prior.Sent+result.Uploaded,prior.Downloaded+result.Downloaded,
            result.Skipped,result.Conflicts),skipped,reason);
        // Never silence an incomplete sample from an older adapter.
        string? warning=null;
        if(Run.Sweep && Run.Totals is {Sent:0,Downloaded:0} &&
            reason is JobReason.Skipped or JobReason.Conflict or JobReason.Busy or JobReason.Space)
        {
            warning=result.WarningKey;
            if(warning==null && result.Conflicts==0 && skipped.Count()==result.Skipped)
                warning=Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                    skipped.OrderBy(e=>e.Path,StringComparer.Ordinal).ThenBy(e=>e.Reason,StringComparer.Ordinal))));
        }
        Run=Run with {WarningKey=warning};
        RepeatedWarning=warning!=null && warning==previousWarning;
    }

    internal void Backup(BackupResult result,BackupPlan plan,bool verify)
    {
        CompletedWork=true;
        var skipped=(result.Busy??[]).Select(name=>new BackupExclusion(name,false,"busy")).Concat(plan.Exclusions??[]);
        Summary(new(result.Files,Skipped:result.Skipped,Parts:result.Parts,Verified:verify?result.Verified==true:null),skipped,
            verify && result.Verified!=true?JobReason.Verification:result.Busy?.Length>0?JobReason.Busy:
            result.Skipped>0?JobReason.Skipped:JobReason.None);
    }

    // Only an acknowledged cancellation on an orderly quit can be replayed.
    // A crash, manual cancellation or uncertain delivery still requires review.
    internal async Task Suspend()
    {
        var now=DateTimeOffset.UtcNow;
        Run=Run.End(JobStatus.Interrupted,JobReason.Stopped,now);
        if(Run.Retryable && Run.Start!=JobStart.Manual && Run.Retries<JobRun.RetryLimit)
            Run=Run with {RetryAt=now};
        await history.Save(Run);
    }

    internal async Task Finish(JobStatus status,JobReason? reason=null)
    {
        Run=Run.End(status,reason??Run.Reason,DateTimeOffset.UtcNow);
        bool fold=CompletedWork && Run.Sweep && (status==JobStatus.Completed &&
            Run.Reason==JobReason.None && Run.Totals==new JobTotals() || status==JobStatus.Warning && RepeatedWarning);
        await history.Save(Run,fold);
    }
}
#endif
