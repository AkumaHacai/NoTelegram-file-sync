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
            plan with {transferBytes=0L},plan with {parts=0},plan with {token="invalid"}})
        {
            using var client=Fake(new StringWriter(),invalid);
            await Invalid(()=>client.CheckBackupAsync(101,key,dest,topic,_=>{}));
        }
        foreach(var invalid in new[]{done with {status="restored"},done with {declined=2},done with {status="partsAvailable"}})
        {
            using var client=Fake(new StringWriter(),invalid);
            await Invalid(()=>client.RestoreBackupAsync(101,key,dest,topic,_=>{}));
        }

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
            }
        }
        Console.WriteLine("Passed: backup preflight, resume, disk deficits and confirmation boundaries.");
    }
}
