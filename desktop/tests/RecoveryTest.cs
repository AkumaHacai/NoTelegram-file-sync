using System.Text.Json;
using TfsDesktop;

internal static class RecoveryTest
{
    private static void Require(bool ok)
    {
        if(!ok) throw new InvalidDataException("Recovery invariant failed.");
    }

    private static async Task CheckReload()
    {
        static DriveFile Row(int id)=>new(id,$"{id}.txt",1,1000);
        var prior=Enumerable.Range(1,48).Reverse().Select(Row).ToArray();
        var first=new Listing(Enumerable.Range(19,32).Reverse().Select(Row).ToList(),18);
        var pages=new Queue<Listing>([new([],17),new([Row(19),Row(18),..prior.Skip(31)],null)]);
        var refreshed=await Listing.Reload(first,prior,_=>Task.FromResult(pages.Dequeue()),()=>true);
        Require(refreshed.Files.Count==50 && refreshed.Files.Skip(2).SequenceEqual(prior) && refreshed.Next==null);
        Require(first.Files.Count==32 && prior.Length==48);
        var stale=await Listing.Reload(first,prior,_=>throw new Exception("Stale request"),()=>false);
        Require(stale.Files.Count==32);
        try {await Listing.Reload(first,prior,_=>Task.FromResult(first),()=>true);throw new Exception("Repeated page");}
        catch(InvalidDataException){}
        foreach(var count in new[]{0,31,32,33,48,100})
        {
            Require(Listing.CountLabel(count,count,true)=="Загружено {0}, есть ещё");
            Require(Listing.CountLabel(count,count,false)=="Всего {0}");
        }
        Require(Listing.CountLabel(2,32,true).Contains("загруженных"));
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

        var three = new[] { "Movies", "Work", "Home" }.Select((root,i) =>
            item with { Id=101+i, Root=101+i, Tree=root+"/file.txt", Size=(long)(i+1)<<33 }).ToArray();
        var all = TreePlan.Build(-4,three).Single();
        var choices = RecoveryFolder.List(all);
        Require(choices.Length==3);
        var work = RecoveryFolder.Select(all,choices.Where(c=>c.Name=="Work"));
        Require(work.Files.Length==1 && work.Files[0].Id==102 && work.Files[0].Size==17179869184L);
        var rows = three.Select(i=>new DriveFile(i.Id,i.Name,i.Size,i.Date,true)
            {Tree=i.Tree,Root=i.Id,Version="v1",Digest=i.Digest}).ToArray();
        Require(DriveFile.Latest(rows).Count()==3);
        Require(rows.All(r=>r.Nested && r.FolderLabel==r.Tree!.Split('/')[0] && r.DisplayName=="file.txt"));
        using var directory = new DriveClient(new StringReader("""
            {"ok":true,"targets":[{"id":0,"kind":"saved","title":"Saved"}]}
            {"ok":true,"targets":[{"id":0,"kind":"saved","title":"Saved"},{"id":-5,"kind":"group","title":"backup"}]}
            """),new StringWriter());
        Require((await directory.TargetsAsync()).Count==1);
        Require((await directory.TargetsAsync(refresh:false)).Count==1);
        Require((await directory.TargetsAsync(refresh:true)).Any(t=>t.Id==-5));
        var zero=item with {Size=0,Digest=DriveFile.EmptyDigest};
        var marker=zero with {Id=13,Root=13,Name=DriveFile.DirectoryMarker,Tree="Home/sub/"+DriveFile.DirectoryMarker};
        Require(!CloudFolder.Candidate(DriveFile.DirectoryMarker.ToUpperInvariant()));
        var emptyPlan=TreePlan.Build(-4,[zero,marker]).Single();
        Require(emptyPlan.Files.Count(f=>f.DirectoryEntry)==1 && RecoveryFolder.List(emptyPlan).Single() is {Bytes:0, Count:1});
        Require(!(new DriveFile(13,marker.Name,0,1000,true){Tree=marker.Tree}).Visible);
        try { TreePlan.Build(-4,[zero with {Digest=new string('d',64)}]); throw new Exception("Invalid empty digest"); }
        catch(InvalidDataException){}
        await CheckReload();
        Console.WriteLine("Passed: three roots, empty metadata, fresh targets, stable paging and partial totals.");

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
            File.WriteAllText(legacy,JsonSerializer.Serialize(selected with {Author=selected.Author+1}));
            try { RecoveryTree.Load(legacy,"user"); throw new Exception("Retargeted recovery author"); }
            catch(InvalidDataException){}
            // A registry script from a backup requires explicit consent. A
            // synchronization tree rejects this extension even before mounting.
            var registry=item with {Name="run.reg",Tree="Home/run.reg"};
            Require(registry.Restricted && !DriveLink.SafeDocument(registry.Name));
            try { TreePlan.Build(selected.Chat,[registry]); throw new Exception("Mounted a registry script"); }
            catch(InvalidDataException){}
            foreach(string name in new[]{"setup.ps1","setup.exe"})
            {
                var executable=item with {Name=name,Tree="Home/"+name};
                var snapshot=TreePlan.Build(selected.Chat,[executable]).Single();
                var stored=Path.Combine(prefs,snapshot.Scope("user")+".json");
                File.WriteAllText(stored,JsonSerializer.Serialize(snapshot));
                Require(RecoveryTree.Load(stored,"user").Files.Single().Restricted);
                File.WriteAllText(stored,JsonSerializer.Serialize(snapshot with {Files=[executable with {Token=new string('d',64)}]}));
                try { RecoveryTree.Load(stored,"user"); throw new Exception("Replaced restricted file"); }
                catch(InvalidDataException){}
            }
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
            var requested=selected.Files.Single();
            var part=Path.Combine(dir.FullName,requested.Name);
            File.WriteAllBytes(part,[42]);
            var ok=JsonSerializer.Serialize(new{ok=true,path=part,token=requested.Token});
            var reads=new StringWriter();
            using var reader=new DriveClient(new StringReader(ok+"\n{\"ok\":true}\n"),reads);
            var used=false;
            await reader.ReadTreeFile(selected.Chat,requested,source=>{used=source==part;return Task.CompletedTask;},default,folder,false);
            var requests=reads.ToString().Split('\n',StringSplitOptions.RemoveEmptyEntries)
                .Select(s=>JsonSerializer.Deserialize<JsonElement>(s)).ToArray();
            Require(used && requests.Length==2 && requests[0].GetProperty("folder").GetString()==folder &&
                requests[0].GetProperty("op").GetString()=="treeget" && requests[0].GetProperty("id").GetInt64()==11 &&
                requests[0].GetProperty("token").GetString()==edit.Token &&
                requests[1].GetProperty("op").GetString()=="treerelease" && requests[1].GetProperty("path").GetString()==part);
            try { DriveClient.CheckedTemporaryPath(part,prefs,"cloud-"); throw new Exception("Wrong cache accepted"); }
            catch(InvalidDataException){}
            var invalid=new StringWriter();
            using var misplaced=new DriveClient(new StringReader(ok+"\n{\"ok\":true}\n"),invalid);
            try
            {
                await misplaced.ReadTreeFile(selected.Chat,requested,_=>throw new Exception("Unexpected cache used"),default,prefs,false);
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
