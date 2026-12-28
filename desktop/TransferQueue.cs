namespace TfsDesktop;

internal enum TransferState { Queued, Running, Cancelling, Cancelled, Succeeded, Warning, Failed }

// The UI owns state transitions. AsyncLocal carries the job through nested
// cloud/backup calls without attaching a different job to the shared pipe.
internal sealed class TransferJob(long chat,string chatTitle,string title,Action changed)
{
    internal static readonly AsyncLocal<TransferJob?> Current=new();
    private readonly SynchronizationContext? context=SynchronizationContext.Current;
    private readonly CancellationTokenSource cancellation=new();
    internal CancellationToken Token=>cancellation.Token;
    internal long Chat {get;}=chat;
    internal string ChatTitle {get;}=chatTitle;
    internal string Title {get;}=title;
    internal string Detail {get;private set;}="";
    internal string? Warning {get;set;}
    internal RestoreReport? Receipt {get;set;}
    internal string? BindingKey {get;set;}
    internal long? RestoreMessage {get;set;}
    internal bool Resolved {get;set;}
    internal bool Resolves(TransferJob failed) => Chat==failed.Chat && (
        BindingKey!=null && BindingKey==failed.BindingKey ||
        RestoreMessage!=null && RestoreMessage==failed.RestoreMessage &&
        Receipt is RestoreReport.Completed done && failed.Receipt is RestoreReport.Interrupted stopped &&
        done.Folder==stopped.Folder);
    internal double? Percent {get;private set;}
    internal TransferState State {get;set;}=TransferState.Queued;
    internal void OnOwner(Action action)
    {
        if(context==null || context==SynchronizationContext.Current) action();
        else context.Post(_=>action(),null);
    }
    internal bool CanCancel=>State is TransferState.Queued or TransferState.Running;
    internal bool Active=>CanCancel || State==TransferState.Cancelling;
    internal Func<TransferJob,Task>? Work;
    internal Action? OnCancelled;

    internal void Report(string detail,double? percent=null)
    {
        void Apply()
        {
            if(State!=TransferState.Running) return;
            Detail=detail;
            // Bytes can arrive before validation and handoff to Windows finish.
            Percent=percent is double p ? Math.Clamp(p,0,99) : null;
            changed();
        }
        OnOwner(Apply);
    }

    internal bool StoppedByExit {get;private set;}
    internal void Cancel()=>Cancel(false);

    internal void Cancel(bool exiting)
    {
        if(!CanCancel) return;
        // A second cancellation during shutdown cannot change the first intent.
        StoppedByExit=exiting;
        var waiting=State==TransferState.Queued;
        State=TransferState.Cancelling;
        cancellation.Cancel();
        if(waiting) Finish(TransferState.Cancelled);
        else changed();
    }

    internal void Finish(TransferState state,string? detail=null)
    {
        State=state;
        Percent=state==TransferState.Succeeded ? 100 : null;
        Detail=detail ?? "";
        Work=null; // Never keep a backup password in completed history.
        if(state==TransferState.Cancelled) OnCancelled?.Invoke();
        OnCancelled=null;
        cancellation.Dispose();
        changed();
    }
}

internal sealed class TransferQueue
{
    private readonly List<TransferJob> jobs=[];
    private bool pumping;
    internal bool Paused {get;private set;}
    internal bool Offline {get;private set;}
    internal bool Stopping {get;private set;}
    internal bool Blocked=>Paused || Offline || Stopping;
    internal int Waiting=>jobs.Count(j=>j.State==TransferState.Queued);

    // Keep the user's pause independent from transient network changes.
    internal void SetAvailability(bool paused,bool offline)
    {
        if(Stopping || (paused==Paused && Offline==offline)) return;
        Paused=paused;
        Offline=offline;
        Update();
        // A paused Explorer read can resume into an offline session.
        // Wake it to report failure to Windows. Uploads stay queued.
        if(!Paused)
            foreach(var ready in providers.Values.ToArray()) ready.TrySetResult();
        if(!Blocked && !pumping) _=Pump();
    }

    internal void Stop()
    {
        Stopping=true;
        foreach(var job in jobs.ToArray()) job.Cancel(exiting:true);
        Update();
    }

    internal IReadOnlyList<TransferJob> Jobs=>jobs;
    internal bool Active=>jobs.Any(j=>j.Active);
    internal bool HasFailure=>jobs.Any(j=>j.State==TransferState.Failed && !j.Resolved);
    internal event Action? Changed;
    internal Func<Exception,string> Describe=ex=>ex.Message;

    private void Update()
    {
        // Reports remain available until explicit clear or sign-out.
        while(jobs.Count>30 && jobs.Count(j=>!j.Active && j.Receipt==null)>30)
            jobs.RemoveAt(jobs.FindIndex(j=>!j.Active && j.Receipt==null));
        Changed?.Invoke();
    }

    // Explorer callbacks may already hold a folder lock needed by a queued
    // action. They join the same pipe semaphore without waiting on the UI pump.
    private readonly Dictionary<TransferJob,TaskCompletionSource> providers=[];

    internal async Task<TransferJob> AdmitProvider(long chat,string label,string title,CancellationToken cancel,bool reading=false)
    {
        cancel.ThrowIfCancellationRequested();
        if(Stopping) throw new OperationCanceledException();
        const string noNetwork="Нет подключения к Telegram";
        if(reading && Offline && !Paused) throw new InvalidOperationException(noNetwork);
        if(!Blocked) return Observe(chat,label,title);
        var job=new TransferJob(chat,label,title,Update);
        jobs.Add(job);
        Update();
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(cancel,job.Token);
        try
        {
            while(Blocked && !Stopping)
            {
                if(reading && Offline && !Paused)
                {
                    job.Finish(TransferState.Failed,noNetwork);
                    throw new InvalidOperationException(noNetwork);
                }
                var ready=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                providers[job]=ready;
                await ready.Task.WaitAsync(linked.Token);
            }
            linked.Token.ThrowIfCancellationRequested();
            job.State=TransferState.Running;
            Update();
            return job;
        }
        catch(OperationCanceledException)
        {
            job.Cancel();
            throw;
        }
        finally { providers.Remove(job); }
    }

    internal TransferJob Observe(long chat,string chatTitle,string title)
    {
        var job=new TransferJob(chat,chatTitle,title,Update){State=TransferState.Running};
        jobs.Add(job);
        Update();
        return job;
    }

    internal TransferJob Enqueue(long chat,string chatTitle,string title,Func<TransferJob,Task> work,Action? onCancelled=null)
    {
        var job=new TransferJob(chat,chatTitle,title,Update){Work=work,OnCancelled=onCancelled};
        jobs.Add(job);
        Update();
        if(Stopping) job.Cancel();
        else if(!Blocked && !pumping) _=Pump();
        return job;
    }

    private async Task Pump()
    {
        pumping=true;
        try
        {
            while(!Blocked && jobs.FirstOrDefault(j=>j.State==TransferState.Queued && j.Work!=null) is {} job)
            {
                job.State=TransferState.Running;
                Update();
                TransferJob.Current.Value=job;
                try
                {
                    await job.Work!(job);
                    // Resolve only the matching retry. Keep the failed job and
                    // its receipt in history until the user clears them.
                    if(job.Warning==null && (job.BindingKey!=null || job.RestoreMessage!=null))
                        foreach(var prior in jobs)
                            if(prior.State==TransferState.Failed && job.Resolves(prior)) prior.Resolved=true;
                    // A committed send wins a late cancellation race.
                    job.Finish(job.Warning==null?TransferState.Succeeded:TransferState.Warning,job.Warning);
                }
                catch(OperationCanceledException) { job.Finish(TransferState.Cancelled); }
                catch(Exception ex) { job.Finish(TransferState.Failed,Describe(ex)); }
                finally { TransferJob.Current.Value=null; }
            }
        }
        finally { pumping=false; }
    }

    internal void Cancel(TransferJob job)=>job.Cancel();
    internal void ClearFinished()
    {
        jobs.RemoveAll(j=>!j.Active);
        Update();
    }
}
