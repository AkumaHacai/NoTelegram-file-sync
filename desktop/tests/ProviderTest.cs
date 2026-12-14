using TfsDesktop;
using System.Security.Cryptography;

internal sealed class ProviderTest(string temp) : ICloudStore
{
    private CloudDoc head=new(2,"Пример.txt",5,1781209599,"A",2,0,"",true);
    private string parent="nested";
    private byte[] content="hello"u8.ToArray();
    private bool corrupt,unavailable;
    private int uploads,downloads,imports,lists;
    public Task<CloudImports> Import(string folder,string[] paths,CancellationToken cancel,Action<SyncUpdate> progress)
    {
        if(paths.Length!=1 || paths[0]!=parent+"/"+head.Name) throw new Exception("unexpected import");
        progress(new SyncUpdate(paths[0],"sending"));
        imports++;
        return Task.FromResult(new CloudImports([new(paths[0],head)],0));
    }
    private Action? duringSave;
    private Func<Task>? afterSend;
    public Task<CloudPage> List(long? before)
    {
        lists++;
        return Task.FromResult(new CloudPage(
        [head,head with {Id=1,Root=1,Name="Пример.txt"},head with {Name="../outside"},head with {Name="bad.url"},
         head with {Id=999,Root=999,Name="foreign.docx",Mine=false}],null));
    }

    public async Task Read(CloudDoc doc,Func<string,Task> consume,CancellationToken token,bool fresh=true)
    {
        if(head!=doc && doc.Root!=1) throw new InvalidDataException();
        downloads++;
        if(unavailable) throw new IOException("test connection interrupted");
        var path=Path.Combine(temp,Guid.NewGuid().ToString("N"));
        File.WriteAllBytes(path,corrupt?new byte[content.Length]:content);
        try { await consume(path); }
        finally { File.Delete(path); }
    }

    public async Task<CloudDoc> Write(CloudDoc doc,Func<string,Task> produce,CancellationToken token)
    {
        if(head!=doc) throw new InvalidDataException();
        string stage=Path.Combine(temp,"stage");
        await produce(stage);
        content=File.ReadAllBytes(stage);
        File.Delete(stage);
        duringSave?.Invoke();
        uploads++;
        head=doc with { Id=doc.Id+1, Parent=doc.Id, Version="V"+uploads, Size=content.Length, Digest=new string('b',64) };
        if(afterSend!=null) await afterSend();
        return head;
    }

#if WINDOWS
    private static async Task Catalog()
    {
        var temp=Directory.CreateTempSubdirectory("tfs-catalog-");
        var root=Directory.CreateDirectory(Path.Combine(temp.FullName,"Explorer")).FullName;
        var dir=Directory.CreateDirectory(Path.Combine(root,"Group")).FullName;
        var profile=DriveLink.Scope(42,false);
        var fake=new ProviderTest(temp.FullName);
        var marker=Path.Combine(dir,"Browse.tfslink");
        File.WriteAllText(marker,System.Text.Json.JsonSerializer.Serialize(new DriveLink(profile,-5,0)));
        var pending=Path.Combine(dir,"Later.tfslink");
        File.WriteAllText(pending,System.Text.Json.JsonSerializer.Serialize(new DriveLink(profile,-5,1)));
        var path=Path.Combine(dir,fake.head.Name);
        var page=(await fake.List(null)).Files.Select(d=>new DriveFile(d.Id,d.Name,d.Size,d.Date,d.Mine)
            {Version=d.Version,Root=d.Root,Parent=d.Parent,Digest=d.Digest}).ToArray();
        var registered=new List<string>();
        try
        {
            using(var catalog=DriveLink.Connect(root,temp.FullName,profile,-5,"Group",fake,Console.WriteLine))
            {
                registered.Add(catalog.Root);
                if(catalog.Root!=dir) throw new Exception("legacy root skipped");
                await catalog.Refresh(pageFiles:[page[0]]);
                if(catalog.Count!=1 || !DriveLink.HideLegacy(root,catalog,profile,-5) || File.GetAttributes(pending).HasFlag(FileAttributes.Hidden))
                    throw new Exception("unloaded document shortcut hidden");
                await catalog.Refresh(pageFiles:page);
                if(!DriveLink.HideLegacy(root,catalog,profile,-5) || DriveLink.HideLegacy(root,catalog,profile,-5))
                    throw new Exception("legacy migration did not settle");
                if(File.GetLastWriteTimeUtc(path)!=DateTimeOffset.FromUnixTimeSeconds(fake.head.Date).UtcDateTime ||
                   !CloudNative.Inspect(path).InSync) throw new Exception($"catalog date: {File.GetLastWriteTimeUtc(path):O} expected {DateTimeOffset.FromUnixTimeSeconds(fake.head.Date):O}, {CloudNative.Inspect(path)}");
                if(!File.GetAttributes(marker).HasFlag(FileAttributes.Hidden) || !CloudNative.Inspect(path).Offline ||
                    fake.downloads!=0 || catalog.Count!=2) throw new Exception(
                        $"catalog metadata: {File.GetAttributes(dir)}, {File.GetAttributes(marker)}, {CloudNative.Inspect(path)}, reads {fake.downloads}, count {catalog.Count}");
                File.Delete(path);
                await catalog.StopAsync();
            }
            using var again=DriveLink.Connect(root,temp.FullName,profile,-5,"Renamed",fake,Console.WriteLine);
            if(again.Root!=dir || !again.Projected(fake.head.Id) || fake.lists!=1 ||
                await File.ReadAllTextAsync(path)!="hello" || fake.downloads!=1)
                throw new Exception("native document open");
            File.WriteAllText(path,"local edit");
            try { await again.Scan(); throw new Exception("catalog uploads enabled"); } catch(InvalidOperationException) {}
            await again.Refresh(pageFiles:page);
            if(fake.uploads!=0 || fake.imports!=0 || File.ReadAllText(path)!="local edit" || again.Count!=2)
                throw new Exception("local edit lost");
            var edited=Path.Combine(dir,"Edited.tfslink");
            File.WriteAllText(edited,System.Text.Json.JsonSerializer.Serialize(new DriveLink(profile,-5,2)));
            if(DriveLink.HideLegacy(root,again,profile,-5) || File.GetAttributes(edited).HasFlag(FileAttributes.Hidden))
                throw new Exception("shortcut hidden behind modified file");
            var newer=page[0] with{Id=9,Root=8,Parent=8,Digest=new string('b',64),Name="revision.txt",Version="new"};
            var older=newer with{Id=8,Parent=0,Version="old"};
            await again.Refresh(pageFiles:[newer,older,older]);
            if(again.Count!=4 || !again.Projected(8) || !again.Projected(9))
                throw new Exception("missing historical document");
            var missing=Path.Combine(dir,newer.Name);
            File.Delete(missing);
            await again.Refresh(pageFiles:[page[0]]);
            if(File.Exists(missing) || again.Projected(9) || fake.lists!=1)
                throw new Exception("search rescanned unrelated documents");
            await again.Refresh(pageFiles:[newer]);
            if(!again.Projected(9) || again.Count!=4) throw new Exception("missing placeholder repair");
            using var other=DriveLink.Connect(root,temp.FullName,DriveLink.Scope(43,false),-5,"Group",fake,Console.WriteLine);
            if(other.Root==dir) throw new Exception("catalog account collision");
            registered.Add(other.Root);
            Console.WriteLine("Passed: Explorer migration, native hydration, restart, account isolation and no write-back.");
        }
        finally
        {
            foreach(var pathToRoot in registered) CloudNative.Check(CloudNative.CfUnregisterSyncRoot(pathToRoot));
            temp.Delete(true);
        }
    }

    private static async Task IndependentFolders()
    {
        var temp=Directory.CreateTempSubdirectory("cloud-pair-");
        var dir=temp.FullName;
        var a=Directory.CreateDirectory(Path.Combine(dir,"a")).FullName;
        var b=Directory.CreateDirectory(Path.Combine(dir,"b")).FullName;
        var first=new ProviderTest(dir);
        var second=new ProviderTest(dir){content="other"u8.ToArray()};
        var fileA=Path.Combine(Directory.CreateDirectory(Path.Combine(a,"nested")).FullName,first.head.Name);
        var fileB=Path.Combine(Directory.CreateDirectory(Path.Combine(b,"nested")).FullName,second.head.Name);
        bool registeredA=false,registeredB=false;
        try
        {
            File.WriteAllBytes(fileA,first.content);
            File.WriteAllBytes(fileB,second.content);
            CloudFolder.RequireLocalSource(dir);
            using var one=new CloudFolder(a,dir,"group1",first,1000,Console.WriteLine,true);
            registeredA=true;
            using var two=new CloudFolder(b,dir,"group2",second,1000,Console.WriteLine,true);
            registeredB=true;
            await Task.WhenAll(one.Scan(),two.Scan());
            try { CloudFolder.RequireLocalSource(dir); throw new Exception("parent backup allowed"); }
            catch(InvalidOperationException e) when(e.Message==CloudFolder.LocalOnly) {}
            int reads=first.downloads;
            await one.ReturnAndPause(null,(_,_)=>throw new Exception("download requested"),()=>Task.CompletedTask);
            await one.StopAsync();
            if(first.downloads!=reads || !CloudNative.Inspect(fileA).Offline || File.ReadAllText(fileB)!="other")
                throw new Exception("changed sibling");
            File.WriteAllText(fileB,"second group");
            await two.Scan();
            if(second.uploads!=1 || first.uploads!=0) throw new Exception("misrouted edit");
            using var again=new CloudFolder(a,dir,"group1",first,1000,Console.WriteLine,true,true);
            if(File.ReadAllText(fileA)!="hello") throw new Exception("wrong version after reconnect");
            Console.WriteLine("Passed: two simultaneous roots, identical IDs, skip download, sibling edit, reconnect.");
        }
        finally
        {
            if(registeredA) CloudNative.Check(CloudNative.CfUnregisterSyncRoot(a));
            if(registeredB) CloudNative.Check(CloudNative.CfUnregisterSyncRoot(b));
            temp.Delete(true);
        }
    }

    private static async Task Interruptions()
    {
        await IndependentFolders();
        var temp=Directory.CreateTempSubdirectory("cloud-session-");
        string dir=temp.FullName;
        var root=Directory.CreateDirectory(Path.Combine(dir,"root")).FullName;
        var account=DriveLink.Scope(42,false);
        var other=DriveLink.Scope(43,false);
        var binding=new CloudBindings.Binding(account,-42,root,true);
        var saved=new CloudBindings(dir,false);
        var fake=new ProviderTest(dir);
        var path=Path.Combine(Directory.CreateDirectory(Path.Combine(root,"nested")).FullName,fake.head.Name);
        CloudFolder Mount(bool resume=true)=>new(root,dir,"account42",fake,1000,
            error=>{ if(error!=null && !fake.unavailable) Console.WriteLine(error.Message); },true,resume);
        bool registered=false;
        try
        {
            File.WriteAllBytes(path,fake.content);
            using(var provider=Mount(false))
            {
                registered=true;
                await saved.Activate(binding);
                await provider.Scan();
                if(!CloudNative.Inspect(path).Offline) throw new Exception("eviction expected");
                await saved.Pause();
                await provider.StopAsync();
            }
            saved=new CloudBindings(dir,false);
            if(saved.AutoStart || await saved.Load(other)!=null || await new CloudBindings(dir,true).Load(account)!=null ||
                await saved.Load(account)!=binding) throw new Exception("logout scope");
            var second=binding with {Profile=other,Chat=0,Selected=false};
            await saved.Activate(second);
            if(await saved.Load(account)!=binding || await saved.Load(other)!=second) throw new Exception("profile switch");
            await saved.Activate(binding);
            var sibling=binding with {Chat=0,Root=Path.Combine(dir,"sibling")};
            await saved.Put(sibling);
            await saved.Pause();
            if(saved.AutoStart || (await saved.Load(account))!.All().Count()!=2) throw new Exception("multi-chat pause");
            await saved.Put(binding);
            await saved.Remove(account,0);
            if(await saved.Load(account)!=binding) throw new Exception("lost sibling after detach");
            if(!saved.AutoStart || await saved.Load(other)!=second) throw new Exception("lost paused profile");
            try { using var wrong=new CloudFolder(root,dir,"other",fake,1000,Console.WriteLine,true); throw new Exception("foreign root"); }
            catch(IOException) {}
            string moved=root+"-moved";
            Directory.Move(root,moved);
            try
            {
                try { using var missing=Mount(); throw new Exception("created missing root"); }
                catch(DirectoryNotFoundException) {}
                Directory.CreateDirectory(root);
                try { using var replaced=Mount(); throw new Exception("accepted replacement root"); }
                catch(IOException) {}
                Directory.Delete(root);
            }
            finally { Directory.Move(moved,root); }
            using(var provider=Mount())
            {
                int beforeRead=fake.downloads;
                fake.unavailable=true;
                try { await File.ReadAllTextAsync(path).WaitAsync(TimeSpan.FromSeconds(15)); throw new Exception("offline read succeeded"); }
                catch(IOException) {}
                fake.unavailable=false;
                if(!CloudNative.Inspect(path).Offline || fake.downloads<=beforeRead) throw new Exception("failed read changed placeholder");
                int beforeRetry=fake.downloads;
                // The filter can briefly return the previous read error until
                // Windows closes the failed request. Retry like a new open.
                for(int attempt=0;;attempt++)
                {
                    try
                    {
                        if(await File.ReadAllTextAsync(path)!="hello") throw new Exception("cannot open after login");
                        if(fake.downloads<=beforeRetry) throw new Exception("missing network retry");
                        break;
                    }
                    catch(IOException) when(attempt<20) { await Task.Delay(250); }
                }
                Console.WriteLine("Passed: unavailable and replaced NTFS root, failed hydration and exact retry.");
                File.WriteAllText(path,"edit before logout");
                var sent=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var ack=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                fake.afterSend=()=>{sent.SetResult();return ack.Task;};
                var write=provider.Scan();
                await sent.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await saved.Pause();
                var stopping=provider.StopAsync();
                if(stopping.IsCompleted) throw new Exception("did not wait for acknowledgement");
                ack.SetResult();
                try { await write; } catch(OperationCanceledException) {}
                await stopping.WaitAsync(TimeSpan.FromSeconds(10));
                fake.afterSend=null;
            }
            if(await saved.Load(account)!=binding || saved.AutoStart || File.ReadAllText(path)!="edit before logout")
                throw new Exception("pending lost at logout");
            string index=Path.Combine(dir,"cloud-account42.json");
            File.WriteAllText(index,"[truncated");
            File.WriteAllText(path,"edit while signed out");
            using(var provider=Mount())
            {
                await saved.Activate(binding);
                await provider.Scan();
                if(fake.uploads!=1 || CloudNative.Inspect(path).InSync) throw new Exception("lost offline edit");
                await provider.Scan();
                await provider.Scan();
                if(fake.imports!=1 || fake.uploads!=2 || !CloudNative.Inspect(path).InSync ||
                    !fake.content.SequenceEqual("edit while signed out"u8.ToArray())) throw new Exception("duplicate or lost edit");
                await provider.Scan(true);
                await provider.StopAsync();
            }
            File.Delete(index);
            using(var provider=Mount())
            {
                if(!CloudNative.Inspect(path).Offline || await File.ReadAllTextAsync(path)!="edit while signed out")
                    throw new Exception("missing journal recovery");
                string replacement=Path.Combine(dir,"replacement");
                File.WriteAllText(replacement,"edit while signed out");
                File.Move(replacement,path,true);
                await provider.Scan();
                if(fake.uploads!=2 || !CloudNative.Inspect(path).InSync) throw new Exception("identical bytes re-uploaded");
                if(await provider.Scan(true)!=1 || !CloudNative.Inspect(path).Offline) throw new Exception("eviction after replacement");
            }
            // Windows can mask placeholder metadata for disconnected providers.
            var disconnected=File.GetAttributes(path);
            var mirror=index+".recovery";
            var valid=File.ReadAllBytes(mirror);
            File.WriteAllText(index,"[null]");
            File.WriteAllText(mirror,"[null]");
            try { using var bad=Mount(); throw new Exception("accepted corrupt indexes"); }
            catch(InvalidDataException) {}
            if(File.GetAttributes(path)!=disconnected || fake.uploads!=2) throw new Exception("unsafe recovery");
            File.WriteAllBytes(mirror,valid);
            Console.WriteLine("Passed: truncated, missing and doubly damaged indexes, identical replacement.");
            await saved.Disconnect(account);
            if(saved.AutoStart || await saved.Load(account)!=null || await saved.Load(other)!=second)
                throw new Exception("explicit disconnect");
            using(var provider=Mount())
                if(!CloudNative.Inspect(path).Offline || await File.ReadAllTextAsync(path)!="edit while signed out")
                    throw new Exception("manual reconnect");
            File.WriteAllText(Path.Combine(dir,"active-cloud.dpapi"),"broken");
            await saved.Pause();
            if(saved.AutoStart || await saved.Load(account)!=null || await saved.Load(other)!=second)
                throw new Exception("corrupt permission");
            Console.WriteLine("Passed: DPAPI logout, profile switch, corrupt permission, manual disconnect, pending acknowledgement, offline edit, no duplicate.");
        }
        finally
        {
            if(registered) CloudNative.Check(CloudNative.CfUnregisterSyncRoot(root));
            temp.Delete(true);
        }
    }
#endif

    public static async Task Run()
    {
#if WINDOWS
        await Catalog();
        await Interruptions();
#endif
        var batches=CloudFolder.ImportBatches([("Test/Win.iso",7344226304L),("Test/info.txt",10),("Test/sub/a.zip",13688584),("Test/notes.txt",100)]).ToArray();
        if(batches.Length!=2 || batches[1].Single()!="Test/Win.iso" || batches[0].Length!=3) throw new Exception("large sibling");
        var nested=new DriveFile(1,"name.txt",5,1781209599){Tree="Test/a/b/name.txt"};
        if(!nested.Nested || nested.FolderLabel!=@"Test\a\b" || nested.DisplayPath!=@"Test\a\b\name.txt") throw new Exception("folder label");
        var temp=Directory.CreateTempSubdirectory("cloud-roundtrip-");
        var fake=new ProviderTest(temp.FullName);
        var root=Path.Combine(temp.FullName,"root");
        string path=Path.Combine(root,fake.head.Name);
        CloudFolder Open() => new(root,temp.FullName,"fake",fake,1000,Console.WriteLine);
        bool registered=false;
        var chosen=Directory.CreateDirectory(Path.Combine(temp.FullName,"chosen")).FullName;
        fake.parent="nested/Windows 11/Документы";
        var sub=Directory.CreateDirectory(Path.Combine(chosen,fake.parent)).FullName;
        string original=Path.Combine(sub,fake.head.Name);
        File.WriteAllBytes(original,fake.content);
        File.WriteAllText(Path.Combine(sub,"editor.tmp"),"ignore");
        using(var selection=new CloudFolder(chosen,temp.FullName,"selected",fake,1000,Console.WriteLine,true))
        {
            await selection.Refresh();
            fake.corrupt=true;
            if(await selection.Scan()!=0 || CloudNative.Inspect(original).Identity!=null) throw new Exception("unsafe adoption");
            fake.corrupt=false;
        }
        using(var selection=new CloudFolder(chosen,temp.FullName,"selected",fake,1000,Console.WriteLine,true,true))
        {
            var transfers=new System.Collections.Concurrent.ConcurrentQueue<(string,bool)>();
            selection.Transferring+=(path,sending)=>transfers.Enqueue((path,sending));
            // Recover an untracked file already present at launch.
            selection.Start();
            using var timeout=new CancellationTokenSource(15000);
            while(!CloudNative.Inspect(original).Offline) await Task.Delay(150,timeout.Token);
            var reads=fake.downloads;
            foreach(var source in new[]{sub,chosen})
            {
                try { CloudFolder.RequireLocalSource(source); throw new Exception("cloud backup allowed"); }
                catch(InvalidOperationException e) when(e.Message==CloudFolder.LocalOnly) {}
            }
            File.Delete(Path.Combine(sub,"editor.tmp"));
            var plan=await selection.PreviewReturn();
            if((await selection.PreviewEviction()).Length!=0) throw new Exception("evicting online placeholder");
            if(plan.Remote.Length!=1 || plan.Bytes!=5 || fake.downloads!=reads) throw new Exception("preview hydrated data");
            fake.unavailable=true;
            bool detached=false;
            Task Commit(){ detached=true; return Task.CompletedTask; }
            try { await selection.ReturnAndPause(plan,(_,_)=>{},Commit); throw new Exception("failed return disconnected"); }
            catch(IOException) {}
            if(detached || !CloudNative.Inspect(original).Offline) throw new Exception("interrupted return");
            fake.unavailable=false;
            Console.WriteLine("Passed: cloud backup rejected and interrupted return kept connection.");
            if(await File.ReadAllTextAsync(original)!="hello" || selection.Count!=1 || File.Exists(Path.Combine(chosen,fake.head.Name))) throw new Exception("reconnect");
            var name=fake.parent+"/"+fake.head.Name;
            if(!transfers.Contains((name,true)) || !transfers.Contains((name,false))) throw new Exception("transfer stages");
            File.WriteAllText(original,"nested edit");
            while(fake.uploads!=1 || !CloudNative.Inspect(original).InSync) await Task.Delay(150,timeout.Token);
            await selection.Scan();
            if(fake.imports!=2 || fake.uploads!=1) throw new Exception("nested writeback");
            var candidates=await selection.PreviewEviction();
            if(candidates.Length!=1 || candidates[0].Doc.Size!="nested edit".Length) throw new Exception("eviction estimate");
            await selection.Scan(true,candidates);
            var revised=await selection.PreviewReturn();
            if(revised.Remote.Length!=1) throw new Exception("missing revised placeholder");
            var reported=0L;
            await selection.DownloadOne(revised.Remote[0].Doc.Id,n=>reported=n);
            if(reported!=revised.Bytes || (await selection.PreviewReturn()).Remote.Length!=0)
                throw new Exception("single item hydration or resume count");
            await selection.Scan(true);
            await selection.ReturnAndPause(revised,(_,_)=>{},Commit);
            await selection.StopAsync();
            if(!detached || CloudNative.Inspect(original).Offline || File.ReadAllText(original)!="nested edit")
                throw new Exception("local copy not available after detach");
            Console.WriteLine("Passed: local copy available after disconnect.");
        }
        var fresh=Directory.CreateDirectory(Path.Combine(temp.FullName,"empty")).FullName;
        var empty=new ProviderTest(temp.FullName);
        using(var selection=new CloudFolder(fresh,temp.FullName,"empty",empty,1000,Console.WriteLine,true)) { }
        using(var selection=new CloudFolder(fresh,temp.FullName,"empty",empty,1000,Console.WriteLine,true,true))
        {
            selection.Start();
            var nest=Directory.CreateDirectory(Path.Combine(fresh,"nested")).FullName;
            var target=Path.Combine(nest,empty.head.Name);
            using(var output=File.Create(target))
            {
                output.Write(empty.content);
                output.Flush();
                await Task.Delay(2600);
                if(empty.imports!=0) throw new Exception("open writer");
            }
            using var timeout=new CancellationTokenSource(15000);
            while(!CloudNative.Inspect(target).Offline) await Task.Delay(150,timeout.Token);
            if(await File.ReadAllTextAsync(target)!="hello" || empty.imports!=1) throw new Exception("watcher import");
        }
        CloudNative.Check(CloudNative.CfUnregisterSyncRoot(fresh));
        CloudNative.Check(CloudNative.CfUnregisterSyncRoot(chosen));
        Console.WriteLine("Passed: nested in-place verification, failed proof, free, reconnect and edit.");
        fake=new ProviderTest(temp.FullName);
        try
        {
            using(var folder=Open())
            {
                registered=true;
                await folder.Refresh();
                if(folder.Count!=2 || fake.downloads!=0 || !CloudNative.Inspect(path).Offline) throw new Exception("listing");
                if(await File.ReadAllTextAsync(path)!="hello") throw new Exception("hydrate");
                File.WriteAllText(path,"first edit");
                File.WriteAllText(Path.Combine(root,"Untracked.txt"),"do not send");
                fake.corrupt=true;
                try { await folder.Scan();throw new Exception("corruption accepted"); } catch(InvalidDataException){}
                if(CloudNative.Inspect(path).InSync || fake.uploads!=1 || File.ReadAllText(path)!="first edit") throw new Exception("unsafe ack");
            }
            using(var folder=Open())
            {
                var verified=new System.Collections.Concurrent.ConcurrentQueue<long>();
                folder.VersionVerified+=entry=>verified.Enqueue(entry.Doc.Id);
                fake.corrupt=false;
                await folder.Refresh();
                await folder.Scan();
                if(fake.uploads!=1 || !CloudNative.Inspect(path).InSync) throw new Exception("duplicate");
                string stage=Path.Combine(temp.FullName,"editor.tmp");
                File.WriteAllText(stage,"second edit");
                File.Move(stage,path,true);
                fake.duringSave=()=>File.WriteAllText(path,"third edit");
                await folder.Scan();
                if(CloudNative.Inspect(path).InSync) throw new Exception("concurrent edit lost");
                fake.duringSave=null;
                await folder.Scan();
                if(!CloudNative.Inspect(path).InSync || fake.uploads!=3) throw new Exception("writeback");
                fake.corrupt=true;
                try { await folder.Scan(true); throw new Exception("unsafe eviction"); } catch(InvalidDataException){}
                if(CloudNative.Inspect(path).Offline) throw new Exception("evicted");
                fake.corrupt=false;
                await folder.Scan(true);
                if(!CloudNative.Inspect(path).Offline || await File.ReadAllTextAsync(path)!="third edit") throw new Exception("rehydrate");
                folder.Start();
                await File.WriteAllTextAsync(path,"automatic");
                using(var timeout=new CancellationTokenSource(15000))
                {
                    while(fake.uploads!=4 || !CloudNative.Inspect(path).InSync || verified.Count<4) await Task.Delay(150,timeout.Token);
                }
                if(!verified.SequenceEqual(new long[]{3,4,5,6})) throw new Exception("version events");
                if(!fake.content.SequenceEqual("automatic"u8.ToArray())) throw new Exception("watcher mismatch");
                Console.WriteLine("Passed: editor change auto-upload via filesystem notifications.");
                Console.WriteLine("Passed: cloud folder roundtrip, duplicate names, concurrent edits, corrupt download, restart, no duplicate upload.");
            }
        }
        finally
        {
            if(registered) CloudNative.Check(CloudNative.CfUnregisterSyncRoot(root));
            temp.Delete(true);
        }
    }
}
