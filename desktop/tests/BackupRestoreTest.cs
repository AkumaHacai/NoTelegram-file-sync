using System.Text.Json;
using TfsDesktop;

internal static class BackupRestoreTest
{
    private static void Check(bool value)
    {
        if(!value) throw new InvalidDataException("Restore preflight contract changed.");
    }

    private static DriveClient Fake(StringWriter sink,params object[] replies) =>
        new(new StringReader(string.Join('\n',replies.Select(r=>JsonSerializer.Serialize(r)))),sink);

    private sealed class DelayedCheck(string reply) : TextReader
    {
        internal readonly TaskCompletionSource<string?> First=new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int reads;
        public override Task<string?> ReadLineAsync()=>++reads==1 ? First.Task : Task.FromResult<string?>(reply);
    }

    private static async Task Cancelled(Task request)
    {
        try { await request.WaitAsync(TimeSpan.FromSeconds(4)); throw new Exception("Check was not cancelled."); }
        catch(OperationCanceledException) {}
    }

    private static async Task Invalid(Func<Task> call)
    {
        try { await call(); throw new Exception("Invalid restore report accepted."); }
        catch(InvalidDataException) {}
    }

    internal static async Task Run()
    {
        const string key=@"C:\Keys\local.tfskey", dest=@"D:\Copies\Restore";
        const long topic=-6000000000000000123;
        var fingerprint=new string('a',64);
        var decisionToken=new string('b',64);
        var space=new {
            ready=true,disks=new[]{
                new {role="cache",disk="C:",required=6000000000L,available=12000000000L,shortfall=0L},
                new {role="output",disk="D:",required=12000000000L,available=12000000000L,shortfall=0L}
            }
        };
        var plan=new {
            ok=true,status="partsAvailable",plan=fingerprint,files=2,parts=3,skipped=0,bytes=12000000000L,
            transferBytes=4000000000L,temporaryBytes=8000000000L,retained=new {parts=1,bytes=2000000000L},
            space,restricted=new[]{"test.js"},token=decisionToken
        };
        var done=new {ok=true,status="restoredWithSkips",files=1,parts=3,skipped=0,bytes=11999999980L,
            reused=plan.retained,catalog="Backup-demo.tfsbackup",declined=1,declinedPaths=new[]{"test.js"}};
        var sink=new StringWriter();
        using(var client=Fake(sink,plan,done))
        {
            var preview=await client.CheckBackupAsync(101,key,dest,topic,_=>{});
            Check(preview is {Parts:3,Space.Ready:true,Retained.Parts:1,TransferBytes:4000000000L});
            Check(preview.Space.Disks[1] is {Role:"output",Disk:"D:",Required:12000000000L});
            Check(sink.ToString().Trim().Split('\n').Length==1);
            int prompts=0;
            var result=await client.RestoreBackupAsync(101,key,dest,topic,_=>{},preview:preview,confirm:paths=>
            {
                prompts++;
                Check(paths is ["test.js"]);
                return Task.FromResult(false);
            });
            Check(prompts==1 && result is {Status:"restoredWithSkips",Reused.Parts:1,DeclinedPaths:["test.js"]});
        }
        var requests=sink.ToString().Trim().Split('\n').Select(x=>JsonSerializer.Deserialize<JsonElement>(x)).ToArray();
        Check(requests.Length==2 && requests.All(x=>x.GetProperty("chat").GetInt64()==topic && x.GetProperty("op").GetString()=="restorebackup"));
        Check(requests[0].GetProperty("step").GetString()=="check" && !requests[0].TryGetProperty("decision",out _));
        Check(requests[1].GetProperty("step").GetProperty("confirm").GetString()==fingerprint);
        Check(requests[1].GetProperty("decision").GetProperty("token").GetString()==decisionToken &&
            !requests[1].GetProperty("decision").GetProperty("allow").GetBoolean());

        var low=space with {ready=false,disks=[space.disks[0],space.disks[1] with {available=9000000000L,shortfall=3000000000L}]};
        sink=new StringWriter();
        using(var client=Fake(sink,plan with {space=low}))
        {
            var preview=await client.CheckBackupAsync(101,key,dest,topic,_=>{});
            Check(!preview.Space.Ready && preview.Space.Disks[1].Shortfall==3000000000L);
            await Invalid(()=>client.RestoreBackupAsync(101,key,dest,topic,_=>{},preview:preview));
            Check(sink.ToString().Trim().Split('\n').Length==1);
        }
        foreach(var invalid in new[]{plan with {plan="bad"},plan with {space=low with {ready=true}},
            plan with {transferBytes=0L},plan with {parts=0},plan with {token="invalid"},
            plan with {restricted=new[]{"../secret.js"}},plan with {restricted=new[]{@"C:\x.js"}},
            plan with {retained=new {parts=0,bytes=10L}}})
        {
            using var client=Fake(new StringWriter(),invalid);
            await Invalid(()=>client.CheckBackupAsync(101,key,dest,topic,_=>{}));
        }
        foreach(var invalid in new[]{done with {status="restored"},done with {declined=2},done with {status="partsAvailable"}})
        {
            using var client=Fake(new StringWriter(),invalid);
            await Invalid(()=>client.RestoreBackupAsync(101,key,dest,topic,_=>{}));
        }

        // Verification alone and an incomplete or unrelated receipt may not
        // be shown as a successful restore of the confirmed selection.
        var full=new {ok=true,status="restored",files=2,parts=3,skipped=0,bytes=12000000000L,
            reused=plan.retained,catalog="Backup-demo.tfsbackup"};
        foreach(var invalid in new object[]{
            new {ok=true,status="contentVerified",verified=true,files=2,parts=3,skipped=0,
                bytes=12000000000L,catalog=full.catalog,reused=plan.retained},
            full with {parts=2},full with {files=1},full with {bytes=plan.bytes-1},
            full with {reused=new {parts=2,bytes=3000000000L}},
            new {ok=true,status="restored",files=2,parts=3,skipped=0,bytes=plan.bytes,
                catalog=full.catalog,reused=plan.retained,retained=new {parts=4,bytes=100}},
            new {ok=true,status="restored",files=2,parts=3,skipped=0,bytes=plan.bytes,
                catalog=full.catalog,reused=plan.retained,retained=new {parts=1,bytes=-1}},
            done})
        {
            using var client=Fake(new StringWriter(),plan,invalid);
            var preview=await client.CheckBackupAsync(101,key,dest,topic,_=>{});
            await Invalid(()=>client.RestoreBackupAsync(101,key,dest,topic,_=>{},preview:preview,confirm:_=>Task.FromResult(true)));
        }
        foreach(var invalid in new object[]{full,done with {declinedPaths=new[]{"other.js"}},
            done with {declinedPaths=new[]{"../private.js"}},done with {declinedPaths=new[]{@"C:\x.js"}}})
        {
            using var client=Fake(new StringWriter(),plan,invalid);
            var preview=await client.CheckBackupAsync(101,key,dest,topic,_=>{});
            await Invalid(()=>client.RestoreBackupAsync(101,key,dest,topic,_=>{},preview:preview,confirm:_=>Task.FromResult(false)));
        }
        using(var client=Fake(new StringWriter(),plan,full))
        {
            var preview=await client.CheckBackupAsync(101,key,dest,topic,_=>{});
            Check((await client.RestoreBackupAsync(101,key,dest,topic,_=>{},preview:preview,
                confirm:_=>Task.FromResult(true))).Status=="restored");
        }
        // The folder is already published. An unreadable cache size is a cleanup
        // notice and must not turn the committed restore into an interruption.
        using(var client=Fake(new StringWriter(),plan,new {ok=true,status="restored",files=2,parts=3,skipped=0,bytes=plan.bytes,
            catalog=full.catalog,reused=plan.retained,retained=new {parts=1,bytes=0L}}))
        {
            var preview=await client.CheckBackupAsync(101,key,dest,topic,_=>{});
            Check((await client.RestoreBackupAsync(101,key,dest,topic,_=>{},preview:preview,
                confirm:_=>Task.FromResult(true))).Status=="restored");
        }
        Console.WriteLine("Passed: restore receipts match the confirmed plan, consent, reused volumes and actual restore status.");

        var source=new DriveFile(101,"Documents.tfsbackup",64,0);
        var parent=Path.Combine("local","copies");
        var output=Path.Combine(parent,"restore");
        using var prepared=Fake(new StringWriter(),plan);
        var checkedPlan=await prepared.CheckBackupAsync(101,key,dest,topic,_=>{});
        var restored=new BackupResult(2,plan.bytes,3,0,source.Name,Status:"restored",Reused:checkedPlan.Retained);
        var final=RestoreReport.Restored(source,output,restored);
        Check(final is {Name:"Documents",HasSkips:false,Files:2,ReusedBytes:2000000000L,CleanupPending:false}
            && final.Folder==output && final.Bytes==plan.bytes);
        var sourceExclusions=RestoreReport.Restored(source,output,restored with {Status="restoredWithSkips",Skipped=3});
        Check(sourceExclusions is {HasSkips:false,Files:2,Skipped:3,Declined.Length:0});
        Check(!checkedPlan.Accepts(restored with {Retained=new(1,-1)},true));
        Check(!checkedPlan.Accepts(restored with {Retained=new(4,0)},true));
        var partial=RestoreReport.Restored(source,output,restored with {Status="restoredWithSkips",Files=1,Skipped=2,
            Declined=1,DeclinedPaths=["dir/test.js"],Retained=new(1,20)});
        Check(partial is {HasSkips:true,Files:1,Skipped:2,Declined:[@"dir\test.js"],CleanupPending:true});
        var queue=new TransferQueue();
        var job=queue.Enqueue(topic,"chat","restore",item=>
        {
            item.Receipt=partial;
            item.Warning="partial";
            return Task.CompletedTask;
        });
        Check(job is {State:TransferState.Warning,Percent:null,Work:null,OnCancelled:null,Receipt:RestoreReport.Completed});
        for(int i=0;i<35;i++) queue.Enqueue(topic,"chat","ordinary",_=>Task.CompletedTask);
        Check(queue.Jobs.Count==31 && queue.Jobs[0]==job);
        queue.ClearFinished();
        Check(queue.Jobs.Count==0);

        foreach(string reason in new[]{"network","access","cancel","missing","space"})
        {
            using var client=Fake(new StringWriter(),new {ok=false,error="fixture",status="interrupted",
                transient=reason=="network",stop=reason=="access"?"access":null,cancelled=reason=="cancel",
                restoreFailure=reason,part=2,retained=plan.retained,retry="sameBackupAndParent",space=low,cleanupPending=true});
            try { await client.RestoreBackupAsync(101,key,dest,topic,_=>{}); throw new Exception("Expected stop"); }
            catch(Exception e) when(e is InvalidOperationException or OperationCanceledException)
            {
                var report=RestoreProblem.From(e);
                Check(report is {Part:2,Retained.Parts:1,Retry:"sameBackupAndParent",Space.Ready:false,CleanupPending:true} && report.RestoreFailure==reason);
                Check((e is TemporaryDriveException)==(reason=="network"));
                Check((e is RejectedDriveException)==(reason=="access"));
                Check((e is OperationCanceledException)==(reason=="cancel"));
                var stop=RestoreReport.Stopped(source,output,checkedPlan,e);
                Check(stop is {Saved.Parts:1,Part:2,CleanupPending:true,Parts:3} && stop.Folder==parent &&
                    stop.Reason==reason && stop.Shortages.Length==(reason=="space"?1:0));
                Check(!stop.ToString().Contains("fixture"));
            }
        }
        foreach(var stage in new[]{"catalog","key",null})
        {
            var early=new TemporaryDriveException("not a real key");
            if(stage!=null) early.Data[typeof(RestoreProblem)]=new RestoreProblem("network",null,null,null,null,null,RestoreStage:stage);
            var prior=RestoreReport.Stopped(source,output,checkedPlan,early,sameSelection:true);
            Check(prior is {Saved:null,LastChecked:1,Reason:"network",Part:null});
            Check(RestoreReport.Stopped(source,output,checkedPlan,early) is {LastChecked:null});
            foreach(var current in new[]{new RestoreProgress(0,0),new(4,4),new(1,-1)})
            {
                early.Data[typeof(RestoreProblem)]=new RestoreProblem("network",null,"interrupted",current,
                    "sameBackupAndParent",null,RestoreStage:stage);
                Check(RestoreReport.Stopped(source,output,checkedPlan,early,true) is {LastChecked:null,Saved:null});
            }
            early.Data[typeof(RestoreProblem)]=new RestoreProblem("network",2,null,null,null,null,RestoreStage:"part");
            Check(RestoreReport.Stopped(source,output,checkedPlan,early,true) is {LastChecked:null,Part:2});
        }
        Check(RestoreReport.Stopped(source,output,checkedPlan,new TemporaryDriveException(ProxyProfile.NoRoute),true) is
            {Reason:"route",LastChecked:1,Saved:null});
        Check(!(checkedPlan with {CacheReadPart=0}).Valid && !(checkedPlan with {CacheReadPart=4}).Valid);
        var unknown=new IOException("DO_NOT_KEEP_123");
        var interrupted=RestoreReport.Stopped(source,output,checkedPlan,unknown);
        Check(interrupted is {Saved:null,Part:null,Reason:"unknown"} && !interrupted.ToString().Contains("DO_NOT_KEEP_123"));
        foreach(var invalid in new[]{new RestoreProgress(4,10),new(1,-1),new(1,plan.temporaryBytes+1),new(0,0)})
        {
            unknown.Data[typeof(RestoreProblem)]=new RestoreProblem("network",4,"interrupted",invalid,"sameBackupAndParent",null);
            Check(RestoreReport.Stopped(source,output,checkedPlan,unknown) is {Saved:null,Part:null});
        }
        Console.WriteLine("Passed: restore summary, skips, cleanup, interrupted paths, bounded ordinary history, explicit clearing and redaction.");
        // A foreground dialog can wait behind a running transfer. It must signal
        // only its own request and drain its reply before the next request.
        var pipe=new DelayedCheck(JsonSerializer.Serialize(plan));
        using var signal=new EventWaitHandle(false,EventResetMode.ManualReset);
        using var checking=new CancellationTokenSource();
        using var waiting=new CancellationTokenSource();
        sink=new StringWriter();
        using(var client=new DriveClient(pipe,sink,signal))
        {
            var active=client.CheckBackupAsync(101,"",dest,topic,_=>{},"saved","offline sample",checking.Token);
            var queued=client.CheckBackupAsync(101,key,dest,topic,_=>{},cancel:waiting.Token);
            waiting.Cancel();
            await Cancelled(queued);
            Check(!signal.WaitOne(0) && !active.IsCompleted);
            checking.Cancel();
            Check(signal.WaitOne(0) && !active.IsCompleted);
            var next=client.CheckBackupAsync(101,"",dest,topic,_=>{},"chat","offline sample");
            Check(sink.ToString().Trim().Split('\n').Length==1);
            pipe.First.SetResult(JsonSerializer.Serialize(plan)); // A late reply cannot confirm a cancelled restore.
            await Cancelled(active);
            Check((await next.WaitAsync(TimeSpan.FromSeconds(4))).Valid && !signal.WaitOne(0));
            var keys=sink.ToString().Trim().Split('\n').Select(x=>JsonSerializer.Deserialize<JsonElement>(x)).ToArray();
            Check(keys.Length==2 && keys[0].GetProperty("key_mode").GetString()=="saved" &&
                keys[1].GetProperty("key_mode").GetString()=="chat" && keys.All(k=>k.GetProperty("step").GetString()=="check"));
        }
        Console.WriteLine("Passed: backup preflight, resume, disk deficits, scoped cancellation and confirmation boundaries.");
    }
}
