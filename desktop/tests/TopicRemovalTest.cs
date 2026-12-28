using System.Text.Json;
using TfsDesktop;

internal static class TopicRemovalTest
{
    private static void Check(bool value)
    {
        if(!value) throw new InvalidDataException("Forum or removal scope changed");
    }

    private static async Task Reject(Func<Task> operation)
    {
        try {await operation();throw new Exception("Invalid destination or removal accepted");}
        catch(InvalidDataException){}
    }

    private static DriveClient Fake(StringWriter sink,params object[] replies)=>
        new(new StringReader(string.Join('\n',replies.Select(r=>JsonSerializer.Serialize(r)))),sink);

    private static async Task CheckBackupRouting(Target work,Target renamed,Target general,Target other)
    {
        var now=DateTimeOffset.UtcNow;
        var source=Path.GetFullPath("Work");
        var job=new BackupRule(Guid.NewGuid(),work,source,"test","local","","Keys","identity",false,now,Hours:6);
        var saved=JsonSerializer.Deserialize<BackupRule>(JsonSerializer.Serialize(job))!;
        var retry=saved.Retry(now,["docs/active.txt"])!;
        Check(saved.Covers(renamed,source+Path.DirectorySeparatorChar,"test") &&
            retry.Covers(work,source.ToUpperInvariant(),"test"));
        Check(!saved.Covers(general,source,"test") && !saved.Covers(other,source,"test") &&
            !saved.Covers(work,source,"replaced") && !saved.Covers(work,source+"2","test") &&
            !(saved with {Hours=0}).Covers(work,source,"test"));
        var live=SyncRule.Live(work,source,"test",FileRules.Sync,"known",false);
        Check(live.Valid && live.Matches(renamed,"test","known") && !live.Matches(other,"test","known"));
        Check(retry.ValidSchedule && retry.Attempts==1 && retry.Target.SameDestination(renamed));
        Check(retry.Next(now)!.Target==work && !retry.Target.SameDestination(general) && !retry.Target.SameDestination(other));
#if WINDOWS
        var binding=JobBinding.Backup(work,source,job);
        Check(binding.Key==JobBinding.Backup(renamed,source,retry).Key);
        Check(binding.Key!=JobBinding.Backup(general,source,retry).Key && binding.Key!=JobBinding.Backup(other,source,retry).Key);
        Check(JobBinding.Sync(work,source,"test",FileRules.Sync).Key!=JobBinding.Sync(other,source,"test",FileRules.Sync).Key);
#endif
        using var sink=new StringWriter();
        var result=new {ok=true,files=1,bytes=100L,parts=1,skipped=0,stored=120,catalog="Backup-test.tfsbackup"};
        using var client=Fake(sink,new {ok=true,files=1,bytes=100L,skipped=0,limit=1990000000,maxParts=1,token=new string('a',64)},
            result,result);
        var plan=await client.PlanBackupAsync(source,retry.Target.Id);
        var key=Path.GetFullPath("Keys/test.tfskey");
        await client.BackupAsync(source,key,retry.Target.Id,plan.Token,_=>{});
        await client.RestoreBackupAsync(101,key,Path.GetFullPath("Recovered"),renamed.Id,_=>{});
        var requests=sink.ToString().Split('\n',StringSplitOptions.RemoveEmptyEntries)
            .Select(s=>JsonSerializer.Deserialize<JsonElement>(s)).ToArray();
        Check(requests.Select(q=>q.GetProperty("op").GetString()).SequenceEqual(["backupplan","backup","restorebackup"]) &&
            requests.All(q=>q.GetProperty("chat").GetInt64()==work.Id));
        Console.WriteLine("OK scheduled backup, retry, history and restore retain exact topic across rename");
    }

    internal static async Task Run()
    {
        const long chat=-1000000000111;
        var group=new Target(chat,"backup","group",Forum:true);
        var general=new Target(-6_000_000_000_000_000_001,"backup › General","group",true,chat,1);
        var work=general with {Id=general.Id-1,TopicId=2,Title="backup › Work"};
        var other=work with {Id=work.Id-1,TopicId=3};
        var closed=work with {Closed=true};
        var renamed=work with {Title="backup › Work 2"};
        Check(group.Allowed && group.WholeForum && !group.CanWrite);
        Check(work.CanWrite && work.SameDestination(renamed) && !closed.CanWrite);
        Check(!work.SameDestination(general) && !work.SameDestination(other));
        Check(!work.Identity.Contains(work.Id.ToString()) && work.Identity.Contains("#2"));
        Check(!new Target(work.Id,work.Title,"group").Allowed);
        Check(!(work with {Forum=false}).Allowed && !(work with {GroupId=0}).Allowed);
        Check(!(group with {Kind="private_channel"}).Allowed);
        var rule=new SyncRule(work,Path.GetFullPath("Work"),"test",FileRules.Sync,new(540,127),DateTimeOffset.UtcNow,"new");
        var restored=JsonSerializer.Deserialize<SyncRule>(JsonSerializer.Serialize(rule))!;
        Check(restored.Valid && restored.Matches(renamed,"test","known"));
        Check(!restored.Matches(closed,"test","known") && !restored.Matches(other,"test","known") &&
            !restored.Matches(group,"test","known") && !restored.Matches(work,"test","removed"));
        await CheckBackupRouting(work,renamed,general,other);
        object Destination(Target t)=>new{ok=true,t.Id,t.Title,t.Kind,t.Forum,t.GroupId,t.TopicId,t.Closed};
        foreach(var unexpected in new[]{general,other,closed,group,work with {GroupId=-1}})
        {
            using var invalid=Fake(new(),Destination(unexpected));
            await Reject(()=>invalid.CheckWriteTargetAsync(work));
        }
        var probes=new StringWriter();
        using(var allowed=Fake(probes,Destination(renamed),Destination(general)))
        {
            Check(await allowed.CheckWriteTargetAsync(work)==renamed);
            Check(await allowed.CheckWriteTargetAsync(general)==general);
            await Reject(()=>allowed.CheckWriteTargetAsync(closed));
            await Reject(()=>allowed.CheckWriteTargetAsync(group));
        }
        var queried=probes.ToString().Split('\n',StringSplitOptions.RemoveEmptyEntries)
            .Select(s=>JsonSerializer.Deserialize<JsonElement>(s)).ToArray();
        Check(queried.All(q=>q.GetProperty("op").GetString()=="checktarget") &&
            queried.Select(q=>q.GetProperty("chat").GetInt64()).SequenceEqual([work.Id,general.Id]));
        var personal=new Target(0,"Saved Messages","saved");
        using(var checkSaved=Fake(new(),Destination(work),new {ok=false,transient=true,error="offline"},Destination(personal)))
        {
            await Reject(()=>checkSaved.CheckWriteTargetAsync(personal));
            try
            {
                await checkSaved.CheckWriteTargetAsync(personal);
                throw new InvalidDataException("A cold directory was accepted");
            }
            catch(TemporaryDriveException) {}
            Check(await checkSaved.CheckWriteTargetAsync(personal)==personal);
        }
        Console.WriteLine("Passed: scheduled authorization keeps exact topic IDs, including General, and refuses closed or mismatched destinations.");
        var sink=new StringWriter();
        using(var client=Fake(sink,new {ok=true,topics=new[]{general,work,other}},new {ok=true,topics=new[]{closed}},
            new {ok=true,id=renamed.Id,renamed.Title,renamed.Kind,renamed.Forum,renamed.GroupId,renamed.TopicId,renamed.Closed}))
        {
            Check((await client.ForumTopicsAsync(group)).SequenceEqual([general,work,other]));
            Check((await client.ForumTopicsAsync(group,true)).Single()==closed);
            Check(await client.VerifyTopic(work,true)==renamed);
        }
        var requests=sink.ToString().Split('\n',StringSplitOptions.RemoveEmptyEntries).Select(s=>JsonSerializer.Deserialize<JsonElement>(s)).ToArray();
        Check(requests.Length==3 && requests[0].GetProperty("op").GetString()=="forumtopics" &&
            requests[0].GetProperty("chat").GetInt64()==chat && !requests[0].GetProperty("read_only").GetBoolean() &&
            requests[1].GetProperty("read_only").GetBoolean() && requests[2].GetProperty("chat").GetInt64()==work.Id);
        foreach(var bad in new Target[][]{[work,work],[work,other with {TopicId=2}],[work with {GroupId=-1}],[group]})
        {
            using var invalid=Fake(new(),new {ok=true,topics=bad});
            await Reject(()=>invalid.ForumTopicsAsync(group));
        }
        Console.WriteLine("OK forum routing, recovery permissions, rename and saved schedules");

        const string root="Work";
        var token=new string('a',64);
        sink=new StringWriter();
        using(var client=Fake(sink,new {ok=true,roots=new[]{"Work","Work 2"},pending=false},
            new {ok=true,chat=work.Id,root,token,resuming=false,entries=3,versions=8,bytes=35_000_000_000L,parts=4,retained=1,
                examples=new[]{new {path="Work/a.txt",versions=6},new {path="Work/empty/",versions=1},new {path="Work/z",versions=1}}},
            new {@event="removal",done=8,total=12},new {@event="removal",done=12,total=12},
            new {ok=true,removed=11,retained=2}))
        {
            await Reject(()=>client.RemovalFoldersAsync(group));
            await Reject(()=>client.RemovalFoldersAsync(closed));
            await Reject(()=>client.RemovalPreviewAsync(work,"Work/sub"));
            var folders=await client.RemovalFoldersAsync(work);
            Check(!folders.Pending && folders.Roots.SequenceEqual(["Work","Work 2"]));
            var plan=await client.RemovalPreviewAsync(work,root);
            Check(plan.Bytes==35_000_000_000L && plan.Versions==8 && plan.Parts==4);
            Check(plan.Examples[0]==new RemovalExample("Work/a.txt",6) && plan.Examples[1].Path=="Work/empty/");
            foreach(var wrong in new[]{"Work 2/a.txt","Work/../Other/file","Work/empty/","Work/\u202ez.txt"})
                await Reject(()=>client.RemoveConfirmedAsync(work,plan with {Examples=[new(wrong,6),..plan.Examples.Skip(1)]}));
            await Reject(()=>client.RemoveConfirmedAsync(work,plan with {Examples=[]}));
            await Reject(()=>client.RemoveConfirmedAsync(work,plan with {Versions=7}));
            Check((plan with {Entries=0,Versions=0,Examples=[],Resuming=true}).Matches(work,root));
            await Reject(()=>client.RemoveConfirmedAsync(other,plan));
            await Reject(()=>client.RemoveConfirmedAsync(work,plan with {Token=""}));
            Check(sink.ToString().Split('\n',StringSplitOptions.RemoveEmptyEntries).Length==2);
            List<(int,int)> events=[];
            Check(await client.RemoveConfirmedAsync(renamed,plan,(done,total)=>events.Add((done,total)))==new RemovalResult(11,2));
            Check(events.SequenceEqual([(8,12),(12,12)]));

            using var quiet=Fake(new(),new {@event="removal",done=8,total=12},new {@event="removal",done=12,total=12},
                new {ok=true,removed=11,retained=2},new {ok=true,roots=new[]{"Work 2"},pending=false});
            Check(await quiet.RemoveConfirmedAsync(work,plan)==new RemovalResult(11,2));
            Check((await quiet.RemovalFoldersAsync(work)).Roots.SequenceEqual(["Work 2"]));
            using var incomplete=Fake(new(),new {@event="removal",done=8,total=12},new {ok=true,removed=8,retained=1},
                new {ok=true,roots=new[]{root},pending=true});
            await Reject(()=>incomplete.RemoveConfirmedAsync(work,plan));
            Check((await incomplete.RemovalFoldersAsync(work)).Pending);
            Console.WriteLine("OK removal without progress drains the final receipt before listing again");
        }
        var confirm=JsonSerializer.Deserialize<JsonElement>(sink.ToString().Trim().Split('\n').Last());
        Check(confirm.GetProperty("op").GetString()=="removecommit" && confirm.GetProperty("root").GetString()==root &&
            confirm.GetProperty("chat").GetInt64()==work.Id && confirm.GetProperty("token").GetString()==token &&
            !confirm.TryGetProperty("message_ids",out _));
        Check(RemovalPlan.SameRoot(Path.Combine("Parent",root),"WORK") && !RemovalPlan.SameRoot(Path.Combine("Parent","Work 2"),root));
        using(var stale=Fake(new(),new {ok=true,chat=other.Id,root,token,entries=1,versions=1,parts=0,bytes=1}))
            await Reject(()=>stale.RemovalPreviewAsync(work,root));
        using(var invalid=Fake(new(),new {ok=true,roots=new[]{root,"neighbor"},pending=true}))
            await Reject(()=>invalid.RemovalFoldersAsync(work));
        Console.WriteLine("OK explicit folder preview, stale selection and scoped removal confirmation");
    }
}
