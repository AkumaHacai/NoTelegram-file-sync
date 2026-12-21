using System.Text.Json;
using TfsDesktop;

internal static class RecoveryTest
{
    private static void Require(bool ok)
    {
        if(!ok) throw new InvalidDataException("Recovery invariant failed.");
    }

    internal static async Task Run()
    {
        var item=new TreeItem(8,10,"file.txt",1,1000,"Home/A/file.txt",10,0,new string('a',64),new string('b',64));
        var edit=item with {Tree=null,Id=11,Parent=10,Token=new string('d',64)};
        var other=item with {Tree="Work/B/file.txt",Id=12,Root=12,Token=new string('c',64)};
        var plan=TreePlan.Build(-4,[item,edit,other]).Single();
        var roots=RecoveryFolder.List(plan);
        Require(roots.Length==2 && RecoveryFolder.Estimate(roots)==3 && RecoveryFolder.Estimate([])==0);
        var selected=RecoveryFolder.Select(plan,[roots.First(r=>r.Name=="Home")]);
        Require(selected.Files.Length==1 && selected.Files[0].Id==11 && selected.Files[0].Tree==item.Tree);

        var tmp=Directory.CreateTempSubdirectory("notfs-recovery-test-");
        try
        {
            var folder=tmp.CreateSubdirectory("chosen").FullName;
            var prefs=tmp.CreateSubdirectory("prefs").FullName;
            var dest=new RecoveryDestination(folder,"id");
            string scope=dest.Scope(selected,"user");
            Require(scope!=selected.Scope("user") && scope!=(dest with {Identity="different"}).Scope(selected,"user"));
            var index=new RecoveryMount(dest,scope,"root").Index(prefs,"user");
            File.WriteAllText(index,JsonSerializer.Serialize(selected));
            Require(RecoveryTree.Load(index,"user",dest).Files.Single().Tree==item.Tree);
            try { RecoveryTree.Load(index,"user",dest with {Folder=prefs}); throw new Exception("Retargeted recovery"); }
            catch(InvalidDataException){}
            var legacy=Path.Combine(prefs,selected.Scope("user")+".json");
            File.WriteAllText(legacy,JsonSerializer.Serialize(selected));
            Require(RecoveryTree.Load(legacy,"user").Files.Single().Id==edit.Id);
            var log=new StringWriter();
            using var client=new DriveClient(new StringReader("""
                {"event":"treeEntry","index":0}
                {"event":"treeProgress","done":1}
                {"ok":true,"copied":1,"same":0,"conflicts":0,"examples":[]}
                """),log);
            int done=0;
            var result=await client.CopyTree(selected,folder,false,n=>done=n,default);
            var lines=log.ToString().Split('\n',StringSplitOptions.RemoveEmptyEntries)
                .Select(s=>JsonSerializer.Deserialize<JsonElement>(s)).ToArray();
            Require(lines.Length==2 && lines[0].GetProperty("folder").GetString()==folder &&
                lines[0].GetProperty("count").GetInt32()==1 && lines[0].GetProperty("op").GetString()=="treecopy" &&
                !lines[0].GetProperty("allow_restricted").GetBoolean() && lines[1].GetProperty("id").GetInt64()==11 &&
                lines[1].GetProperty("tree").GetString()==item.Tree && done==1 && result.Copied==1);
            Require(!log.ToString().Contains("Work",StringComparison.Ordinal));

            // Decline a bad manifest request, drain its acknowledgement, and
            // make sure the next command still reads its own terminal reply.
            var cancelled=new StringWriter();
            using var interrupted=new DriveClient(new StringReader("""
                {"event":"treeEntry","index":1}
                {"ok":false,"cancelled":true}
                {"event":"treeEntry","index":0}
                {"ok":true,"copied":0,"same":1,"conflicts":0,"examples":[]}
                """),cancelled);
            try { await interrupted.CopyTree(selected,folder,false,_=>{},default); throw new Exception("Invalid index accepted"); }
            catch(OperationCanceledException){}
            Require((await interrupted.CopyTree(selected,folder,false,_=>{},default)).Same==1);
            Require(cancelled.ToString().Split('\n')[1].Trim()=="null");

            var dir=Directory.CreateDirectory(Path.Combine(folder,"cloud-test"));
            var part=Path.Combine(dir.FullName,item.Name);
            File.WriteAllBytes(part,[42]);
            var ok=JsonSerializer.Serialize(new{ok=true,path=part,token=item.Token});
            var reads=new StringWriter();
            using var reader=new DriveClient(new StringReader(ok+"\n{\"ok\":true}\n"),reads);
            var used=false;
            await reader.ReadTreeFile(-4,item,source=>{used=source==part;return Task.CompletedTask;},default,folder,false);
            var requests=reads.ToString().Split('\n',StringSplitOptions.RemoveEmptyEntries)
                .Select(s=>JsonSerializer.Deserialize<JsonElement>(s)).ToArray();
            Require(used && requests.Length==2 && requests[0].GetProperty("folder").GetString()==folder &&
                requests[1].GetProperty("op").GetString()=="treerelease" && requests[1].GetProperty("path").GetString()==part);
            try { DriveClient.CheckedTemporaryPath(part,prefs,"cloud-"); throw new Exception("Wrong cache accepted"); }
            catch(InvalidDataException){}
            var invalid=new StringWriter();
            using var misplaced=new DriveClient(new StringReader(ok+"\n{\"ok\":true}\n"),invalid);
            try
            {
                await misplaced.ReadTreeFile(-4,item,_=>throw new Exception("Unexpected cache used"),default,prefs,false);
                throw new Exception("Wrong cache accepted");
            }
            catch(InvalidDataException){}
            Require(invalid.ToString().Contains("treerelease",StringComparison.Ordinal));
#if WINDOWS
            const string external=@"D:\Мои файлы\Перенос";
            var file=Path.Combine(external,"cloud-test","one.txt");
            Require(DriveClient.CheckedTemporaryPath(@"\\?\"+file,external,"cloud-")==file);
            try { DriveClient.CheckedTemporaryPath("C"+file[1..],external,"cloud-"); throw new Exception("Other drive accepted"); }
            catch(InvalidDataException){}
            var captured=RecoveryDestination.Capture(folder);
            using(captured.Lock()){}
            var journal=new WorkJournal<RecoveryDestination>(prefs,"account","recovery-last");
            await journal.Save([captured]);
            Require((await journal.Read()).Single()==captured);
            Require((await new WorkJournal<RecoveryDestination>(prefs,"other","recovery-last").Read()).Length==0);
            Directory.Move(folder,Path.Combine(tmp.FullName,"old"));
            Directory.CreateDirectory(folder);
            try { using var swapped=captured.Lock(); throw new Exception("Replacement accepted"); }
            catch(InvalidOperationException){}
#endif
            Console.WriteLine("Passed: independent recovery selection, local copy protocol, on-demand staging, legacy index and disk replacement.");
        }
        finally {tmp.Delete(true);}
    }
}
