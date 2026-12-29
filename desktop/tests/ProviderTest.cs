using TfsDesktop;
using System.Security.Cryptography;
using System.Text.Json;

internal sealed class ProviderTest(string temp) : ICloudStore
{
    private CloudDoc head=new(2,"Пример.txt",5,1781209599,"A",2,0,"",true);
    private string parent="nested";
    private byte[] content="hello"u8.ToArray();
    private bool corrupt,unavailable;
    private int uploads,downloads,imports,lists;
    private string? importTicket;
    public Task<CloudImports> Import(string folder,string[] paths,CancellationToken cancel,Action<SyncUpdate> progress,bool repair=false,ResendChoice? resend=null)
    {
        if(paths.Length!=1 || paths[0]!=parent+"/"+head.Name) throw new Exception("unexpected import");
        if(importTicket!=null)
        {
            if(resend==null) return Task.FromResult(new CloudImports([],0,Issues:[new(paths[0],"pending",repair?importTicket:null)]));
            if(!repair || resend.Relative!=paths[0] || resend.Ticket!=importTicket)
                throw new Exception("unexpected import approval");
            importTicket=null;
        }
        progress(new SyncUpdate(paths[0],"sending"));
        imports++;
        return Task.FromResult(new CloudImports([new(paths[0],head)],0));
    }
    private Action? duringSave;
    private Action? duringRead;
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
        if(head!=doc && doc.Root!=1) throw new InvalidDataException($"Expected {head}, received {doc}");
        downloads++;
        duringRead?.Invoke();
        if(unavailable) throw new IOException("test connection interrupted");
        var path=Path.Combine(temp,Guid.NewGuid().ToString("N"));
        File.WriteAllBytes(path,corrupt?new byte[content.Length]:content);
        try { await consume(path); }
        finally { File.Delete(path); }
    }

    public Task<bool> Pending(CloudDoc doc,CancellationToken token)=>Task.FromResult(doc!=head || pendingTicket!=null);
    private string? pendingTicket;
    private CloudDoc? recoveredBase;
    public async Task<CloudWrite> Write(CloudDoc doc,Func<string,Task> produce,CancellationToken token,string? resend=null)
    {
        if(doc==recoveredBase)
        {
            recoveredBase=null;
            return new(head,true);
        }
        if(head!=doc) throw new InvalidDataException();
        if(pendingTicket!=null && resend==null) throw new UnconfirmedUpload(new(doc.Name,pendingTicket),doc);
        if(resend!=pendingTicket) throw new InvalidDataException();
        pendingTicket=null;
        string stage=Path.Combine(temp,"stage");
        await produce(stage);
        content=File.ReadAllBytes(stage);
        File.Delete(stage);
        duringSave?.Invoke();
        uploads++;
        head=doc with { Id=doc.Id+1, Parent=doc.Id, Version="V"+uploads, Size=content.Length, Digest=new string('b',64) };
        if(afterSend!=null) await afterSend();
        return new(head);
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
                if(!catalog.MayHaveOfflineFiles() || fake.downloads!=0) throw new Exception("quit check must never fetch a placeholder");
                if(catalog.Count!=1 || !DriveLink.HideLegacy(root,catalog,profile,-5,[page[0]]) || File.GetAttributes(pending).HasFlag(FileAttributes.Hidden))
                    throw new Exception("unloaded document shortcut hidden");
                await catalog.Refresh(pageFiles:page);
                if(!DriveLink.HideLegacy(root,catalog,profile,-5,page) || DriveLink.HideLegacy(root,catalog,profile,-5,page))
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
            if(again.Root!=dir || !again.Projected(fake.head) || fake.lists!=1 ||
                await File.ReadAllTextAsync(path)!="hello" || fake.downloads!=1)
                throw new Exception("native document open");
            File.WriteAllText(path,"local edit");
            try { await again.Scan(); throw new Exception("catalog uploads enabled"); } catch(InvalidOperationException) {}
            await again.Refresh(pageFiles:page);
            if(fake.uploads!=0 || fake.imports!=0 || File.ReadAllText(path)!="local edit" || again.Count!=2)
                throw new Exception("local edit lost");
            var edited=Path.Combine(dir,"Edited.tfslink");
            File.WriteAllText(edited,System.Text.Json.JsonSerializer.Serialize(new DriveLink(profile,-5,2)));
            if(DriveLink.HideLegacy(root,again,profile,-5,page) || File.GetAttributes(edited).HasFlag(FileAttributes.Hidden))
                throw new Exception("shortcut hidden behind modified file");
            var newer=page[0] with{Id=9,Root=8,Parent=8,Digest=new string('b',64),Name="revision.txt",Version="new"};
            var older=newer with{Id=8,Parent=0,Version="old"};
            await again.Refresh(pageFiles:[newer,older,older]);
            if(again.Count!=3 || again.Projected(older.CatalogDocument!) || !again.Projected(newer.CatalogDocument!))
                throw new Exception("historical document projected");
            await again.Refresh(pageFiles:[older]);
            if(again.Count!=3 || again.Projected(older.CatalogDocument!)) throw new Exception("older page replaced latest");
            var tagged=older with{Id=30,Root=30,Tree="Docs/revision.txt"};
            var updated=tagged with{Id=31,Root=31,Version="sync-latest",Size=9};
            await again.Refresh(pageFiles:[tagged]);
            await again.Refresh(pageFiles:[updated,tagged]);
            if(again.Count!=4 || again.Projected(tagged.CatalogDocument!) || !again.Projected(updated.CatalogDocument!))
                throw new Exception("synced path was duplicated");
            var missing=Path.Combine(dir,newer.Name);
            File.Delete(missing);
            await again.Refresh(pageFiles:[page[0]]);
            if(File.Exists(missing) || again.Projected(newer.CatalogDocument!) || fake.lists!=1)
                throw new Exception("search rescanned unrelated documents");
            await again.Refresh(pageFiles:[newer]);
            if(!again.Projected(newer.CatalogDocument!) || again.Count!=4) throw new Exception("missing placeholder repair");
            File.Delete(missing);
            var revised=newer with {Version="updated"};
            await again.Refresh(pageFiles:[revised]);
            if(!File.Exists(missing) || !again.Projected(revised.CatalogDocument!) || again.Projected(newer.CatalogDocument!))
                throw new Exception("missing path not reused for new version");
            var replacement=page[0] with {Version="B",Size=9};
            await again.Refresh(pageFiles:[replacement]);
            if(!again.Projected(replacement.CatalogDocument!) || again.Projected(fake.head) ||
                File.ReadAllText(path)!="local edit" || again.Count!=4 ||
                DriveLink.HideLegacy(root,again,profile,-5,page) || !DriveLink.HideLegacy(root,again,profile,-5,[replacement]))
                throw new Exception("changed version hid the wrong link or overwrote a local edit");
            using var other=DriveLink.Connect(root,temp.FullName,DriveLink.Scope(43,false),-5,"Group",fake,Console.WriteLine);
            registered.Add(other.Root);
            if(other.Root==dir || !Path.GetFileName(other.Root).StartsWith("Group (",StringComparison.Ordinal))
                throw new Exception("catalog account collision");
            Console.WriteLine("Passed: Explorer migration, native hydration, restart, account isolation and no write-back.");
        }
        finally
        {
            foreach(var pathToRoot in registered) CloudNative.Check(CloudNative.CfUnregisterSyncRoot(pathToRoot));
            temp.Delete(true);
        }
    }

    private static async Task CatalogUpgrade()
    {
        var temp=Directory.CreateTempSubdirectory("tfs-upgrade-");
        var explorer=Path.Combine(temp.FullName,"Explorer");
        var profile=DriveLink.Scope(42,false);
        var index=Path.Combine(temp.FullName,$"cloud-{DriveLink.CatalogScope(profile,-5)}.json");
        var fake=new ProviderTest(temp.FullName);
        var first=fake.head with{Id=8,Root=7,Parent=7,Digest=new string('a',64),Name="b.txt"};
        var changed=first with{Root=8,Parent=0,Digest=""};
        var blocked=fake.head with{Id=3,Root=3,Name="old.AppX"};
        CloudFolder.Entry[] old=[new(first.Name,first),new(fake.head.Name,fake.head),new("b (8).txt",changed),new(blocked.Name,blocked)];
        File.WriteAllText(index,"[truncated");
        File.WriteAllText(index+".recovery",JsonSerializer.Serialize(old));
        string? root=null;
        try
        {
            using var catalog=DriveLink.Connect(explorer,temp.FullName,profile,-5,"Group",fake,Console.WriteLine);
            root=catalog.Root;
            if(catalog.Count!=3 || !catalog.Projected(changed) || !catalog.Projected(fake.head) ||
                File.Exists(Path.Combine(root,blocked.Name)) || File.ReadAllText(index)!=File.ReadAllText(index+".recovery") ||
                JsonSerializer.Deserialize<CloudFolder.Entry[]>(File.ReadAllText(index))!.Length!=3)
                throw new Exception("legacy duplicate or lost root recovery");
            var next=new DriveFile(3,"new.txt",3,blocked.Date,true){Root=3,Version="B"};
            var link=Path.Combine(root,"changed.tfslink");
            File.WriteAllText(link,JsonSerializer.Serialize(new DriveLink(profile,-5,3)));
            if(DriveLink.HideLegacy(explorer,catalog,profile,-5,[next])) throw new Exception("stale link hidden");
            await catalog.Refresh(pageFiles:[next]);
            if(!catalog.Projected(next.CatalogDocument!) || File.Exists(Path.Combine(root,blocked.Name)) ||
                !DriveLink.HideLegacy(explorer,catalog,profile,-5,[next])) throw new Exception("stale version reused");
            await catalog.StopAsync();
            using var reopened=DriveLink.Connect(explorer,temp.FullName,profile,-5,"Group",fake,Console.WriteLine);
            if(!reopened.Projected(next.CatalogDocument!) || !reopened.Projected(changed) || fake.downloads!=0)
                throw new Exception("upgrade lost after restart");
            Console.WriteLine("Passed: v0.2.0 duplicate migration, lost root, version replacement and restart.");
        }
        finally
        {
            if(root!=null) CloudNative.Check(CloudNative.CfUnregisterSyncRoot(root));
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
            var sibling=binding with {Chat=0,Root=Path.Combine(dir,"sibling"),FreeMinutes=15};
            await saved.Put(sibling);
            await saved.Pause();
            if(saved.AutoStart || !(await saved.Load(account))!.All().ToHashSet().SetEquals([binding,sibling])) throw new Exception("multi-chat pause");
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

    private static async Task RestoreHistory()
    {
        var temp=Directory.CreateTempSubdirectory("tfs-history-");
        var dir=temp.FullName;
        var root=Directory.CreateDirectory(Path.Combine(dir,"cloud")).FullName;
        var fake=new ProviderTest(dir);
        var path=Path.Combine(root,fake.head.Name);
        DriveFile Current()=>new(fake.head.Id,fake.head.Name,fake.head.Size,fake.head.Date,true)
            {Version=fake.head.Version,Root=fake.head.Root,Parent=fake.head.Parent,Digest=fake.head.Digest};
        Task<DriveFile> Publish(string text)
        {
            fake.content=System.Text.Encoding.UTF8.GetBytes(text);
            fake.head=fake.head with{Id=fake.head.Id+1,Parent=fake.head.Id,Size=fake.content.Length,
                Version="restored"+fake.head.Id,Digest=new string('d',64)};
            return Task.FromResult(Current());
        }
        try
        {
            using(var folder=new CloudFolder(root,dir,"history",fake,1000,Console.WriteLine))
            {
                await folder.Refresh();
                await folder.RestoreVersion(Current(),()=>Publish("previous bytes"));
                if(!CloudNative.Inspect(path).Offline || fake.downloads!=0 || await File.ReadAllTextAsync(path)!="previous bytes")
                    throw new Exception("offline version mismatch");
                await folder.RestoreVersion(Current(),()=>Publish("v1"));
                if(CloudNative.Inspect(path).Offline || File.ReadAllText(path)!="v1" || folder.Count!=2)
                    throw new Exception("hydrated version mismatch");
                await folder.StopAsync();
            }
            using var again=new CloudFolder(root,dir,"history",fake,1000,Console.WriteLine,resume:true);
            await again.Refresh();
            File.WriteAllText(path,"v1");
            await again.Scan();
            if(fake.uploads!=0 || !CloudNative.Inspect(path).InSync) throw new Exception("duplicate after restore");
            File.WriteAllText(path,"pending edit");
            await again.Scan(automatic:true);
            if(fake.uploads!=0) throw new Exception("no quiet period");
            try { await again.RestoreVersion(Current(),()=>throw new Exception("overwrote pending edit")); throw new Exception("accepted edit"); }
            catch(InvalidOperationException) {}
            if(File.ReadAllText(path)!="pending edit") throw new Exception("lost pending edit");
            await again.Scan();
            File.WriteAllText(path,"pending edit");
            await again.Scan();
            if(fake.uploads!=1) throw new Exception("identical save duplicated");
            try
            {
                await again.RestoreVersion(Current(),()=>
                {
                    File.WriteAllText(path,"saved during restore");
                    return Publish("older");
                });
                throw new Exception("concurrent edit overwritten");
            }
            catch(InvalidOperationException) {}
            if(File.ReadAllText(path)!="saved during restore") throw new Exception("lost concurrent edit");
            Console.WriteLine("Passed: shadow versions on NTFS, offline and hydrated restore, restart, duplicate and concurrent edits.");
        }
        finally { CloudNative.Check(CloudNative.CfUnregisterSyncRoot(root)); temp.Delete(true); }
    }

    private static async Task WithShortReader(string path,Func<Task> operation)
    {
        using var reader=File.OpenRead(path);
        var release=new Thread(()=>{ Thread.Sleep(55); reader.Dispose(); });
        release.Start();
        try { await operation(); }
        finally { release.Join(); }
    }

    private static async Task LockedIndex()
    {
        var temp=Directory.CreateTempSubdirectory("tfs-journal-");
        var root=Directory.CreateDirectory(Path.Combine(temp.FullName,"root")).FullName;
        var fake=new ProviderTest(temp.FullName);
        var file=Path.Combine(Directory.CreateDirectory(Path.Combine(root,fake.parent)).FullName,fake.head.Name);
        var index=Path.Combine(temp.FullName,"cloud-locked.json");
        File.WriteAllBytes(file,fake.content);
        try
        {
            using(var folder=new CloudFolder(root,temp.FullName,"locked",fake,1000,Console.WriteLine,true))
            {
                await folder.Scan();
                await folder.DownloadOne(fake.head.Id);
                var previous=CloudNative.Inspect(file).Identity;
                using(var writer=File.OpenWrite(file)) writer.Write("first revision"u8);
                using(var block=File.OpenRead(index))
                {
                    for(int i=0;i<2;++i)
                    {
                        try {await folder.Scan(); throw new Exception("locked journal accepted");}
                        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {}
                    }
                    var state=CloudNative.Inspect(file);
                    if(state.Identity!=previous || state.InSync || state.Offline) throw new Exception("premature mark");
                    try {await folder.PreviewEviction(); throw new Exception("eviction before commit");}
                    catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {}
                }
                await folder.StopAsync();
            }
            await WithShortReader(index,async ()=>
            {
                using var retry=new CloudFolder(root,temp.FullName,"locked",fake,1000,Console.WriteLine,true,true);
                await retry.Scan();
                if(fake.uploads!=1 || await retry.Scan(true,await retry.PreviewEviction())!=1)
                    throw new Exception("lost pending receipt");
                await retry.StopAsync();
            });
            using var again=new CloudFolder(root,temp.FullName,"locked",fake,1000,Console.WriteLine,true,true);
            if(await File.ReadAllTextAsync(file)!="first revision") throw new Exception("restart hydration failed");
            File.WriteAllText(file,"second revision");
            await WithShortReader(index+".recovery",()=>again.Scan());
            if(fake.uploads!=2 || !CloudNative.Inspect(file).InSync) throw new Exception("edit after restart missed");
            await again.StopAsync();
            Console.WriteLine("Passed: index locked twice, restart, no duplicate, eviction, reopen and edit.");
        }
        finally { CloudNative.Check(CloudNative.CfUnregisterSyncRoot(root)); temp.Delete(true); }
    }

    private static async Task ReceiptRecovery()
    {
        var temp=Directory.CreateTempSubdirectory("tfs-receipt-");
        string root=temp.CreateSubdirectory("root").FullName;
        var fake=new ProviderTest(temp.FullName);
        var file=Path.Combine(root,fake.head.Name);
        try
        {
            using var provider=new CloudFolder(root,temp.FullName,"receipt",fake,1000,Console.WriteLine);
            await provider.Refresh();
            if(await File.ReadAllTextAsync(file)!="hello") throw new Exception("missing initial cloud file");
            var verified=new List<long>();
            provider.VersionVerified+=entry=>verified.Add(entry.Doc.Id);
            // The first upload survived, but its response did not. The
            // placeholder still has the first id and contains a newer edit.
            fake.recoveredBase=fake.head;
            fake.content="first edit"u8.ToArray();
            fake.head=fake.head with{Id=3,Parent=2,Version="V1",Size=fake.content.Length,Digest=new string('a',64)};
            fake.uploads=1;
            File.WriteAllText(file,"second edit");
            await provider.Scan();
            if(fake.uploads!=2 || fake.head.Parent!=3 || !verified.SequenceEqual([3L,4L]) ||
                File.ReadAllText(file)!="second edit" || !fake.content.SequenceEqual("second edit"u8.ToArray()) ||
                !CloudNative.Inspect(file).InSync) throw new Exception("late receipt failed to rebase the local edit");
            // If the bytes were reverted, an outstanding send must still be
            // checked. A manual choice, not a watcher, authorizes the retry.
            fake.pendingTicket=new string('b',64);
            File.WriteAllText(file,"temporary edit");
            File.WriteAllText(file,"second edit");
            UnconfirmedUpload pending;
            try { await provider.Scan(); throw new Exception("lost pending edit on revert"); }
            catch(UnconfirmedUpload e) { pending=e; }
            if(!provider.NeedsAttention || pending.Doc!=fake.head || pending.Choice.Relative!=fake.head.Name || fake.uploads!=2 ||
                CloudNative.Inspect(file).InSync) throw new Exception("pending upload marked clean");
            if(await provider.Scan(automatic:true)!=0 || fake.uploads!=2) throw new Exception("automatic repost");
            try { await provider.Scan(automatic:true,resend:pending); throw new Exception("background consent accepted"); }
            catch(InvalidDataException) {}
            await provider.Scan(resend:pending);
            await provider.Scan();
            if(provider.NeedsAttention || fake.uploads!=3 || !CloudNative.Inspect(file).InSync)
                throw new Exception("explicit retry did not settle once");
            try { await provider.Scan(resend:pending); throw new Exception("stale consent reused"); }
            catch(InvalidOperationException) {}
            await provider.StopAsync();
            Console.WriteLine("Passed: earlier cloud receipt, next edit, local revert, one explicit retry and replay rejection.");
        }
        finally
        {
            if(CloudNative.Owns(root,"receipt")==true) CloudNative.Check(CloudNative.CfUnregisterSyncRoot(root));
            temp.Delete(true);
        }
    }

    private static async Task ImportRecovery()
    {
        var temp=Directory.CreateTempSubdirectory("tfs-import-retry-");
        var root=temp.CreateSubdirectory("root").FullName;
        var fake=new ProviderTest(temp.FullName){importTicket=new string('d',64)};
        var file=Path.Combine(Directory.CreateDirectory(Path.Combine(root,fake.parent)).FullName,fake.head.Name);
        File.WriteAllBytes(file,fake.content);
        try
        {
            using var provider=new CloudFolder(root,temp.FullName,"import-retry",fake,1000,_=>{},true);
            if(await provider.Scan(automatic:true)!=0 || fake.imports!=0 || !provider.NeedsAttention)
                throw new Exception("automatic import retried or hid a pending send");
            // There is nothing left to approve once the new file is gone.
            File.Delete(file);
            if(await provider.Scan()!=0 || provider.NeedsAttention) throw new Exception("a deleted import kept its warning");
            File.WriteAllBytes(file,fake.content);
            UnconfirmedUpload pending;
            try { await provider.Scan(); throw new Exception("no approval offered for import"); }
            catch(UnconfirmedUpload e) { pending=e; }
            if(pending.Doc!=null || pending.Choice.Relative!=fake.parent+"/"+fake.head.Name || pending.OtherFailures)
                throw new Exception("incorrect choice for import");
            using(var held=File.Open(file,FileMode.Open,FileAccess.ReadWrite,FileShare.None))
            {
                try { await provider.Scan(resend:pending); throw new Exception("busy import reported success"); }
                catch(InvalidOperationException) {}
            }
            if(!provider.NeedsAttention || fake.imports!=0 || await provider.Scan(resend:pending)!=1 ||
                provider.NeedsAttention || fake.imports!=1 ||
                !CloudNative.Inspect(file).InSync || await File.ReadAllTextAsync(file)!="hello")
                throw new Exception("approved cloud import was not verified");
            try { await provider.Scan(resend:pending); throw new Exception("import consent reused"); }
            catch(InvalidOperationException) {}
            await provider.StopAsync();
            Console.WriteLine("Passed: unconfirmed import, busy file, explicit retry, verified read and no replay.");
        }
        finally
        {
            if(CloudNative.Owns(root,"import-retry")==true) CloudNative.Check(CloudNative.CfUnregisterSyncRoot(root));
            temp.Delete(true);
        }
    }

    // FileMode.Create may replace the placeholder with an ordinary file.
    // These edits retain the Windows identity after a move.
    private static void EditInPlace(string path,string text)
    {
        var before=CloudNative.Inspect(path).Identity;
        using(var edit=File.Open(path,FileMode.Open,FileAccess.Write,FileShare.None))
        {
            edit.SetLength(0);
            edit.Write(System.Text.Encoding.UTF8.GetBytes(text));
        }
        if(before==null || CloudNative.Inspect(path).Identity!=before)
            throw new Exception("in-place edit lost its Windows placeholder");
    }

    private static async Task RenamedEdit()
    {
        foreach(bool selected in new[]{false,true})
        {
            var temp=Directory.CreateTempSubdirectory("tfs-rename-edit-");
            var root=temp.CreateSubdirectory("root").FullName;
            var fake=new ProviderTest(temp.FullName);
            string original=fake.head.Name;
            string file=selected?Path.Combine(Directory.CreateDirectory(Path.Combine(root,fake.parent)).FullName,original)
                :Path.Combine(root,original);
            string moved=Path.Combine(root,"changed.txt");
            if(selected) File.WriteAllBytes(file,fake.content);
            try
            {
                using(var folder=new CloudFolder(root,temp.FullName,"rename-edit",fake,1000,Console.WriteLine,selected))
                {
                    if(selected) await folder.Scan(); else await folder.Refresh();
                    int reads=fake.downloads;
                    File.Move(file,moved);
                    await folder.Scan();
                    await folder.Refresh();
                    if(fake.downloads!=reads || fake.uploads!=0 || File.Exists(file) || !CloudNative.Inspect(moved).Offline ||
                        (await folder.PreviewReturn()).Remote.Single(e=>e.Doc.Root==2).Name!="changed.txt")
                        throw new Exception("offline rename fetched bytes or recreated the old path");
                    if(await File.ReadAllTextAsync(moved)!="hello") throw new Exception("missing moved file");
                    await folder.Scan();
                    if(fake.uploads!=0) throw new Exception("rename alone sent a version");
                    EditInPlace(moved,"updated");
                    File.SetLastWriteTimeUtc(moved,DateTime.UtcNow.AddMinutes(-1));
                    await folder.Scan(automatic:true);
                    await folder.Scan();
                    await folder.Refresh();
                    if(folder.Renamed!=null || fake.uploads!=1 || fake.imports!=(selected?1:0) ||
                        fake.head.Name!=original || fake.head.Parent!=2 || fake.head.Root!=2 ||
                        !fake.content.SequenceEqual("updated"u8.ToArray()) || !CloudNative.Inspect(moved).InSync ||
                        File.Exists(file) || File.ReadAllText(moved)!="updated")
                        throw new Exception("edited placeholder did not advance under its original name");
                    await folder.StopAsync();
                }
                using var again=new CloudFolder(root,temp.FullName,"rename-edit",fake,1000,Console.WriteLine,selected,true);
                await again.Refresh();
                EditInPlace(moved,"another");
                File.WriteAllText(file,"unrelated");
                try { await again.Scan(); throw new Exception("ignored collision after rename"); }
                catch(InvalidOperationException e) when(e.Message.Contains("Конфликт имён")) {}
                if(fake.uploads!=1 || File.ReadAllText(file)!="unrelated" || File.ReadAllText(moved)!="another" ||
                    CloudNative.Inspect(moved).InSync) throw new Exception("collision overwrote the document");
                File.Delete(file);
                fake.pendingTicket=new string('a',64);
                UnconfirmedUpload consent;
                try { await again.Scan(); throw new Exception("missing approval for moved file"); }
                catch(UnconfirmedUpload pending) { consent=pending; }
                if(consent.Choice.Relative!="changed.txt" || consent.Doc!=fake.head) throw new Exception("wrong moved file consent");
                await again.Scan(resend:consent);
                if(fake.uploads!=2 || !fake.content.SequenceEqual("another"u8.ToArray()) ||
                    !CloudNative.Inspect(moved).InSync) throw new Exception("moved edit did not resume after restart");
                var busy=new List<string>();
                again.FileBusy+=(name,_,_)=>busy.Add(name);
                EditInPlace(moved,"busy");
                File.SetLastWriteTimeUtc(moved,DateTime.UtcNow.AddMinutes(-1));
                using(var editor=File.Open(moved,FileMode.Open,FileAccess.ReadWrite,FileShare.None))
                    if(await again.Scan()!=0 || busy.Single()!="changed.txt") throw new Exception("wrong busy path");
                await again.Scan(automatic:true,retry:[busy[0]]);
                if(fake.uploads!=3 || !fake.content.SequenceEqual("busy"u8.ToArray()))
                    throw new Exception("moved busy file not retried");
                var check=await again.PreviewEviction();
                if(check.Single().Name!="changed.txt" || await again.Scan(true,check)!=1 ||
                    !CloudNative.Inspect(moved).Offline || !again.MayHaveOfflineFiles() ||
                    again.States([fake.head.Id])?[fake.head.Id]!="В Telegram" || await File.ReadAllTextAsync(moved)!="busy")
                    throw new Exception("eviction or status used old path");
                DriveFile Current()=>new(fake.head.Id,original,fake.head.Size,fake.head.Date,true)
                    {Version=fake.head.Version,Root=fake.head.Root,Parent=fake.head.Parent,Digest=fake.head.Digest};
                try
                {
                    await again.RestoreVersion(Current(),()=>throw new UnconfirmedUpload(new(original,new string('d',64))));
                    throw new Exception("unconfirmed restore updated the placeholder");
                }
                catch(UnconfirmedUpload) {}
                if(File.ReadAllText(moved)!="busy" || !CloudNative.Inspect(moved).InSync)
                    throw new Exception("unconfirmed receipt changed local bytes");
                // A reader without delete sharing can delay publishing the index
                // after Telegram has already accepted the restored version.
                int published=0;
                await WithShortReader(Path.Combine(temp.FullName,"cloud-rename-edit.json"),()=>
                    again.RestoreVersion(Current(),()=>
                    {
                        if(++published!=1) throw new Exception("index retry repeated the restore upload");
                        fake.content="restored"u8.ToArray();
                        fake.head=fake.head with{Id=fake.head.Id+1,Parent=fake.head.Id,Size=fake.content.Length,
                            Version="restored",Digest=new string('d',64)};
                        return Task.FromResult(Current());
                    }));
                if(published!=1) throw new Exception("lost restore after a short index lock");
                await again.Refresh();
                if(File.ReadAllText(moved)!="restored" || File.Exists(file)) throw new Exception("history used old path");
                string temporary=moved+".bak";
                File.Move(moved,temporary);
                EditInPlace(temporary,"temporary");
                await again.Scan();
                await again.Refresh();
                if(fake.uploads!=3 || File.Exists(file) || CloudNative.Inspect(temporary).InSync)
                    throw new Exception("temporary editor file sent or original recreated");
                File.Move(temporary,file);
                await again.Scan();
                if(again.Renamed!=null || fake.uploads!=4 || File.ReadAllText(file)!="temporary" ||
                    !CloudNative.Inspect(file).InSync) throw new Exception("edit did not resume under its approved path");
                // The editor moves the actual document while Telegram is
                // accepting a version. The old path now belongs to a stranger.
                EditInPlace(file,"during-send");
                fake.afterSend=()=>
                {
                    File.Move(file,moved);
                    File.WriteAllText(file,"unrelated");
                    return Task.CompletedTask;
                };
                try { await again.Scan(); throw new Exception("old path adopted after send"); }
                catch(InvalidOperationException e) when(e.Message.Contains("Конфликт имён")) {}
                finally { fake.afterSend=null; }
                if(fake.uploads!=5 || CloudNative.Inspect(file).Identity!=null ||
                    File.ReadAllText(file)!="unrelated" || File.ReadAllText(moved)!="during-send")
                    throw new Exception("mid-send replacement inherited the placeholder");
                File.Delete(file);
                await again.Scan();
                if(fake.uploads!=5 || !CloudNative.Inspect(moved).InSync || File.Exists(file))
                    throw new Exception("receipt did not follow the moved file");
                await again.StopAsync();
            }
            finally
            {
                if(CloudNative.Owns(root,"rename-edit")==true) CloudNative.Check(CloudNative.CfUnregisterSyncRoot(root));
                temp.Delete(true);
            }
        }
        Console.WriteLine("Passed: flat and selected cloud rename, offline refresh, old-name history, collision, restart, retry and temporary files.");
    }

    private static async Task RenameAndDetach()
    {
        foreach(bool undo in new[]{false,true})
        {
            var temp=Directory.CreateTempSubdirectory("tfs-rename-");
            var root=Directory.CreateDirectory(Path.Combine(temp.FullName,"root")).FullName;
            var fake=new ProviderTest(temp.FullName);
            var file=Path.Combine(Directory.CreateDirectory(Path.Combine(root,fake.parent)).FullName,fake.head.Name);
            var moved=Path.Combine(root,"other.txt");
            File.WriteAllBytes(file,fake.content);
            try
            {
                using(var folder=new CloudFolder(root,temp.FullName,"rename",fake,1000,Console.WriteLine,true))
                {
                    await folder.Scan();
                    await folder.StopAsync();
                }
                var index=Path.Combine(temp.FullName,"cloud-rename.json");
                var entry=JsonSerializer.Deserialize<CloudFolder.Entry[]>(File.ReadAllBytes(index))!.Single();
                foreach(int count in new[]{19,20,21})
                {
                    var entries=Enumerable.Range(1,count-1).Select(i=>new CloudFolder.Entry((i==1?"missing/":"")+i+".txt",
                        entry.Doc with{Id=i+10,Root=i+10,Name=i+".txt"})).Prepend(entry);
                    File.WriteAllBytes(index,JsonSerializer.SerializeToUtf8Bytes(entries));
                    using var resume=new CloudFolder(root,temp.FullName,"rename",fake,1000,Console.WriteLine,true,true);
                    await resume.Scan(automatic:true);
                    if((await resume.PreviewEviction()).Length!=0) throw new Exception("unexpected eviction");
                    await resume.StopAsync();
                }
                using var again=new CloudFolder(root,temp.FullName,"rename",fake,1000,Console.WriteLine,true,true);
                int reads=fake.downloads;
                File.Move(file,moved);
                await again.Scan();
                if((await again.PreviewReturn()).Remote.Single().Name!="other.txt") throw new Exception("rename missed");
                if(undo) { File.Move(moved,file); await again.Scan(); }
                if(fake.downloads!=reads || !again.MayHaveOfflineFiles() ||
                    again.States([entry.Doc.Id])?[entry.Doc.Id]!="В Telegram")
                    throw new Exception("rename or undo fetched bytes or reported a local edit");
                var plan=await again.PreviewReturn();
                await again.ReturnAndPause(plan,(_,_)=>{},()=>Task.CompletedTask);
                await again.StopAsync();
                again.MakeLocal();
                CloudFolder.RequireLocalSource(root);
                if(File.Exists(index) || File.ReadAllText(undo?file:moved)!="hello" || fake.uploads!=0)
                    throw new Exception("detach or renamed bytes");
            }
            finally
            {
                if(CloudNative.Owns(root,"rename")==true) CloudNative.Check(CloudNative.CfUnregisterSyncRoot(root));
                temp.Delete(true);
            }
        }
        Console.WriteLine("Passed: missing parent with 19/20/21 entries, rename, undo, download, detach, local backup eligibility.");
    }

    private sealed class BatchStore(string dir) : ICloudStore
    {
        internal readonly HashSet<long> Waiting=[];
        internal int Writes;
        internal Func<CloudDoc,Exception?>? Refuse;
        internal Func<Task>? During;
        internal readonly List<(CloudDoc Parent,CloudDoc Child,byte[] Bytes)> Sent=[];
        public Task<CloudPage> List(long? before)=>throw new InvalidOperationException();
        public Task<CloudImports> Import(string folder,string[] paths,CancellationToken cancel,Action<SyncUpdate> progress,
            bool repair=false,ResendChoice? resend=null)=>throw new InvalidDataException("batch imported a new path");
        public Task<bool> Pending(CloudDoc doc,CancellationToken token)=>Task.FromResult(Waiting.Contains(doc.Id));
        public async Task Read(CloudDoc doc,Func<string,Task> consume,CancellationToken token,bool fresh=true)
        {
            string path=Path.Combine(dir,"read-back");
            File.WriteAllBytes(path,doc.Parent==0?"hello"u8.ToArray():Sent.Single(x=>x.Child==doc).Bytes);
            try { await consume(path); }
            finally { File.Delete(path); }
        }
        public async Task<CloudWrite> Write(CloudDoc doc,Func<string,Task> produce,CancellationToken token,string? resend=null)
        {
            Writes++;
            if(Refuse?.Invoke(doc) is {} refused) throw refused;
            if(During!=null) await During();
            string ticket=doc.Id.ToString("x64");
            if(Waiting.Contains(doc.Id) && resend==null) throw new UnconfirmedUpload(new(doc.Name,ticket),doc);
            if(resend!=null && (resend!=ticket || !Waiting.Remove(doc.Id))) throw new InvalidDataException("incorrect approval");
            string stage=Path.Combine(dir,"batch-write");
            await produce(stage);
            byte[] data=File.ReadAllBytes(stage);
            File.Delete(stage);
            var child=doc with{Id=100+Sent.Count,Parent=doc.Id,Size=data.Length,Version="V"+Sent.Count,Digest=new string('b',64)};
            Sent.Add((doc,child,data));
            return new(child);
        }
    }

    private static async Task BulkVersions()
    {
        foreach(var (count,move) in new[]{(19,false),(20,true),(21,false)})
        {
            var temp=Directory.CreateTempSubdirectory("tfs-batch-");
            var root=temp.CreateSubdirectory("cloud").FullName;
            var store=new BatchStore(temp.FullName);
            var entries=Enumerable.Range(1,count).Select(i=>new CloudFolder.Entry($"file{i}.txt",
                new(i,$"file{i}.txt",5,1781209599,"A",i,0,"",true))).ToArray();
            File.WriteAllText(Path.Combine(temp.FullName,"cloud-bulk.json"),JsonSerializer.Serialize(entries));
            try
            {
                using var provider=new CloudFolder(root,temp.FullName,"bulk",store,1000,Console.WriteLine);
                foreach(var entry in entries)
                {
                    var path=Path.Combine(root,entry.Name);
                    if(move)
                    {
                        File.WriteAllText(path,"hello");
                        var doc=entry.Doc;
                        var id=FormattableString.Invariant($"tfs1/bulk/{doc.Root}/{doc.Id}/{doc.Version}");
                        using(var file=CloudNative.Exclusive(path))
                            CloudNative.Mark(file.SafeFileHandle,Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(id))));
                        var moved=Path.Combine(root,"moved-"+entry.Name);
                        File.Move(path,moved);
                        path=moved;
                        EditInPlace(path,"other");
                    }
                    else File.WriteAllText(path,"other");
                    File.SetLastWriteTimeUtc(path,DateTimeOffset.FromUnixTimeSeconds(entry.Doc.Date).UtcDateTime);
                }
                if(await provider.Scan(automatic:true)!=count || await provider.Scan(automatic:true)!=0 ||
                    store.Sent.Count!=count || entries.Any(entry=>store.Sent.Count(s=>s.Parent==entry.Doc &&
                        s.Child.Parent==entry.Doc.Id && s.Child.Name==entry.Name && s.Bytes.SequenceEqual("other"u8.ToArray()))!=1))
                    throw new Exception("each changed file must get exactly one version under its original name");
                if(provider.NeedsAttention) throw new Exception("normal batch asked for consent");
                if(count==21)
                {
                    // Two missing receipts must neither block a sibling nor
                    // clear the folder warning after only one decision.
                    var changes=new List<bool>();
                    provider.AttentionChanged+=()=>changes.Add(provider.NeedsAttention);
                    var next=store.Sent.Take(3).Select(s=>s.Child).ToArray();
                    store.Waiting.UnionWith([next[0].Id,next[1].Id]);
                    foreach(var doc in next)
                    {
                        string path=Path.Combine(root,doc.Name);
                        EditInPlace(path,"third");
                        File.SetLastWriteTimeUtc(path,DateTime.UtcNow.AddMinutes(-3));
                    }
                    UnconfirmedUpload first;
                    try { await provider.Scan(automatic:true); throw new Exception("missing receipt ignored"); }
                    catch(UnconfirmedUpload pending) { first=pending; }
                    if(!first.OtherFailures || store.Sent.Count!=count+1 || store.Sent[^1].Parent!=next[2] ||
                        !changes.SequenceEqual([true]) || await provider.Scan(automatic:true)!=0)
                        throw new Exception("unconfirmed edits blocked a sibling or lost their warning");
                    if(await provider.Scan(resend:first)!=1 || !provider.NeedsAttention || store.Waiting.Count!=1)
                        throw new Exception("one approval cleared a second pending edit");
                    UnconfirmedUpload second;
                    try { await provider.Scan(); throw new Exception("missing second approval"); }
                    catch(UnconfirmedUpload pending) { second=pending; }
                    if(second.Doc==first.Doc || second.OtherFailures || await provider.Scan(resend:second)!=1 ||
                        provider.NeedsAttention || !changes.SequenceEqual([true,false]) || await provider.Scan()!=0 ||
                        next.Any(doc=>store.Sent.Count(s=>s.Parent==doc)!=1))
                        throw new Exception("the last receipt did not settle the folder exactly once");
                }
                await provider.StopAsync();
            }
            finally
            {
                if(CloudNative.Owns(root,"bulk")==true) CloudNative.Check(CloudNative.CfUnregisterSyncRoot(root));
                temp.Delete(true);
            }
        }
        Console.WriteLine("Passed: 19, 20 and 21 cloud edits upload automatically once per document, including moved files.");
    }

    // A limit or an outage applies to the whole chat. Stop, keep every edit
    // and continue later without repeating a document already sent.
    private static async Task InterruptedBatch()
    {
        const int count=21;
        var temp=Directory.CreateTempSubdirectory("tfs-stop-");
        var root=temp.CreateSubdirectory("cloud").FullName;
        var store=new BatchStore(temp.FullName);
        var entries=Enumerable.Range(1,count).Select(i=>new CloudFolder.Entry($"file{i}.txt",
            new(i,$"file{i}.txt",5,1781209599,"A",i,0,"",true))).ToArray();
        File.WriteAllText(Path.Combine(temp.FullName,"cloud-stop.json"),JsonSerializer.Serialize(entries));
        void Edit(string text,int files=count)
        {
            foreach(var entry in entries.Take(files))
            {
                string path=Path.Combine(root,entry.Name);
                if(File.Exists(path)) EditInPlace(path,text);
                else File.WriteAllText(path,text);
                File.SetLastWriteTimeUtc(path,DateTime.UtcNow.AddMinutes(-3));
            }
        }
        async Task Stopped<T>(Task<int> scan,int writes,int sent) where T:Exception
        {
            try { await scan; throw new Exception("interrupted batch reported success"); }
            catch(T) {}
            if(store.Writes!=writes || store.Sent.Count!=sent)
                throw new Exception($"interrupted batch wrote {store.Writes} and sent {store.Sent.Count}");
        }
        try
        {
            using var provider=new CloudFolder(root,temp.FullName,"stop",store,1000,Console.WriteLine);
            Edit("other");
            store.Refuse=_=>store.Writes==2 ? new RejectedDriveException("limit",true) : null;
            await Stopped<RejectedDriveException>(provider.Scan(automatic:true),2,1);
            store.Refuse=null;
            if(await provider.Scan(automatic:true)!=0 || store.Writes!=2) throw new Exception("no pause after a rate limit");
            provider.RequestScan();
            if(await provider.Scan(automatic:true)!=count-1 || store.Sent.Count!=count ||
                store.Sent.DistinctBy(s=>s.Child.Name).Count()!=count) throw new Exception("resumed batch lost or repeated a file");

            // One failing file cannot starve the others after an outage ends.
            Edit("third");
            store.Writes=0;
            store.Refuse=doc=>doc.Name=="file1.txt" ? new TemporaryDriveException("offline") : null;
            await Stopped<TemporaryDriveException>(provider.Scan(automatic:true),1,count);
            provider.RequestScan();
            await Stopped<TemporaryDriveException>(provider.Scan(automatic:true),1+count,2*count-1);
            store.Refuse=null;
            if(await provider.Scan()!=1 || store.Sent.Count!=2*count) throw new Exception("failed file did not recover once");

            // Disconnecting waits for the current file, not the whole batch.
            Edit("forth");
            var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            store.During=()=>{ entered.TrySetResult(); return release.Task; };
            var batch=Task.Run(()=>provider.Scan(automatic:true));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            provider.SuspendMonitoring(true);
            try
            {
                await provider.PreviewReturn().WaitAsync(TimeSpan.FromSeconds(10));
                throw new Exception("paused transfer released the folder");
            }
            catch(InvalidOperationException e) when(e.Message==CloudFolder.TransferPaused) {}
            provider.SuspendMonitoring(false);
            var preview=provider.PreviewReturn();
            release.SetResult();
            await preview.WaitAsync(TimeSpan.FromSeconds(30));
            if(await batch!=1 || store.Sent.Count!=2*count+1) throw new Exception("disconnect waited for the whole batch");
            store.During=null;
            if(await provider.Scan(automatic:true)!=count-1 || store.Sent.Count!=3*count)
                throw new Exception("cancelled disconnect did not resume the batch");

            // A deleted document cannot keep the folder waiting for a decision.
            var changes=new List<bool>();
            provider.AttentionChanged+=()=>changes.Add(provider.NeedsAttention);
            store.Waiting.UnionWith(entries.Take(2).Select(entry=>store.Sent.Last(s=>s.Child.Name==entry.Name).Child.Id));
            Edit("fifth",2);
            try { await provider.Scan(automatic:true); throw new Exception("missing receipt ignored"); }
            catch(UnconfirmedUpload) {}
            File.Delete(Path.Combine(root,entries[0].Name));
            UnconfirmedUpload pending;
            try { await provider.Scan(); throw new Exception("second receipt ignored"); }
            catch(UnconfirmedUpload e) { pending=e; }
            if(!provider.NeedsAttention || await provider.Scan(resend:pending)!=1 || provider.NeedsAttention ||
                !changes.SequenceEqual([true,false]) || store.Sent.Count!=3*count+1)
                throw new Exception("deleted document kept or cleared the wrong warning");
            await provider.StopAsync();
            Console.WriteLine("Passed: cloud batch limit, outage, pause, disconnect and a deleted unconfirmed file.");
        }
        finally
        {
            if(CloudNative.Owns(root,"stop")==true) CloudNative.Check(CloudNative.CfUnregisterSyncRoot(root));
            temp.Delete(true);
        }
    }

    // Keeps every accepted document, so a repeated request finds it instead of
    // creating another. This matches the adapter's journal and chat check.
    private sealed class ImportStore(string dir) : ICloudStore
    {
        internal readonly Dictionary<string,(CloudDoc Doc,byte[] Bytes)> Sent=new(StringComparer.Ordinal);
        internal int Imports,Reads;
        internal bool Lost;
        internal Func<CloudDoc,Exception?>? Refuse;
        public Task<CloudPage> List(long? before)=>throw new InvalidOperationException();
        public Task<bool> Pending(CloudDoc doc,CancellationToken token)=>throw new InvalidOperationException();
        public Task<CloudWrite> Write(CloudDoc doc,Func<string,Task> produce,CancellationToken token,string? resend=null)=>
            throw new InvalidOperationException();
        private CloudAddition Send(string folder,string path)
        {
            if(!Sent.TryGetValue(path,out var item))
            {
                var data=File.ReadAllBytes(Path.Combine(folder,path));
                long id=100+Sent.Count;
                Sent[path]=item=(new(id,Path.GetFileName(path),data.Length,1781209599,"I"+id,id,0,"",true),data);
            }
            return new(path,item.Doc);
        }
        public Task<CloudImports> Import(string folder,string[] paths,CancellationToken cancel,Action<SyncUpdate> progress,
            bool repair=false,ResendChoice? resend=null)
        {
            Imports++;
            if(!Lost) return Task.FromResult(new CloudImports(paths.Select(path=>Send(folder,path)).ToList(),0));
            // The second document arrives, but its confirmation does not.
            Lost=false;
            var confirmed=Send(folder,paths[0]);
            Send(folder,paths[1]);
            return Task.FromResult(new CloudImports([confirmed],0,Issues:[new(paths[1],"pending")],RetryConnection:true));
        }
        public async Task Read(CloudDoc doc,Func<string,Task> consume,CancellationToken token,bool fresh=true)
        {
            Reads++;
            if(Refuse?.Invoke(doc) is {} refused) throw refused;
            string path=Path.Combine(dir,"import-check");
            File.WriteAllBytes(path,Sent.Values.Single(item=>item.Doc==doc).Bytes);
            try { await consume(path); }
            finally { File.Delete(path); }
        }
    }

    private static async Task InterruptedImport()
    {
        var temp=Directory.CreateTempSubdirectory("tfs-import-stop-");
        var root=temp.CreateSubdirectory("cloud").FullName;
        var store=new ImportStore(temp.FullName);
        void Add(string prefix,int count)
        {
            for(int i=0;i<count;i++) File.WriteAllText(Path.Combine(root,$"{prefix}{i}.txt"),$"{prefix} {i}");
        }
        void Expect(int imports,int reads,int sent,string step)
        {
            if(store.Imports!=imports || store.Reads!=reads || store.Sent.Count!=sent)
                throw new Exception($"{step}: imports {store.Imports}, reads {store.Reads}, sent {store.Sent.Count}");
        }
        try
        {
            Add("new",33);
            var local=new List<string>();
            using var provider=new CloudFolder(root,temp.FullName,"import-stop",store,1000,
                e=>{ if(e!=null) local.Add(e.GetType().Name); },true);
            store.Refuse=_=>new RejectedDriveException("limit",true);
            try { await provider.Scan(automatic:true); throw new Exception("import ignored a rate limit"); }
            catch(RejectedDriveException) {}
            Expect(1,1,32,"limit during the first check");
            if(await provider.Scan(automatic:true)!=0 || local.Count!=0) throw new Exception("no pause after an import limit");
            Expect(1,1,32,"pause after a limit");
            store.Refuse=null;
            provider.RequestScan();
            if(await provider.Scan(automatic:true)!=33) throw new Exception("import did not resume");
            Expect(3,34,33,"resume after a limit");

            // Keep the confirmed file, flag the uncertain one, send no more.
            Add("later",33);
            store.Lost=true;
            try { await provider.Scan(automatic:true); throw new Exception("import ignored a timeout"); }
            catch(TemporaryDriveException) {}
            Expect(4,35,35,"timeout inside an import");
            if(!provider.NeedsAttention || provider.Count!=34) throw new Exception("timeout lost a confirmed or uncertain file");
            provider.RequestScan();
            if(await provider.Scan(automatic:true)!=31 || !provider.NeedsAttention) throw new Exception("uncertain file blocked its siblings");
            Expect(5,66,66,"resume after a timeout");
            if(await provider.Scan()!=1 || provider.NeedsAttention || provider.Count!=66) throw new Exception("late receipt did not settle");
            Expect(6,67,66,"late receipt");

            // One file that cannot be verified does not stop its siblings.
            Add("mixed",3);
            store.Refuse=doc=>doc.Name=="mixed1.txt" ? new InvalidDataException("fixture") : null;
            if(await provider.Scan()!=2 || !local.SequenceEqual([nameof(InvalidDataException)]))
                throw new Exception("a local error stopped the import");
            store.Refuse=null;
            if(await provider.Scan()!=1 || provider.Count!=69) throw new Exception("local error did not recover");
            Expect(8,71,69,"local error");
            await provider.StopAsync();
            Console.WriteLine("Passed: cloud import stops at a limit or a timeout, keeps receipts and isolates a local error.");
        }
        finally
        {
            if(CloudNative.Owns(root,"import-stop")==true) CloudNative.Check(CloudNative.CfUnregisterSyncRoot(root));
            temp.Delete(true);
        }
    }

    // Telegram has the restored version, but the index stays locked. Finish
    // the local switch later, including after a restart or a deleted file.
    private static async Task InterruptedRestore()
    {
        foreach(string next in new[]{"scan","restart","missing"})
        {
            var temp=Directory.CreateTempSubdirectory("tfs-restore-lock-");
            var root=temp.CreateSubdirectory("cloud").FullName;
            var index=Path.Combine(temp.FullName,"cloud-restore-lock.json");
            var fake=new ProviderTest(temp.FullName);
            var path=Path.Combine(root,fake.head.Name);
            int published=0;
            DriveFile Current()=>new(fake.head.Id,fake.head.Name,fake.head.Size,fake.head.Date,true)
                {Version=fake.head.Version,Root=fake.head.Root,Parent=fake.head.Parent,Digest=fake.head.Digest};
            async Task Finish(CloudFolder folder)
            {
                await folder.Scan();
                if(await File.ReadAllTextAsync(path)!="restored" || !CloudNative.Inspect(path).InSync ||
                    published!=1 || fake.uploads!=0) throw new Exception("interrupted restore did not settle once: "+next);
                await folder.StopAsync();
            }
            try
            {
                using(var folder=new CloudFolder(root,temp.FullName,"restore-lock",fake,1000,Console.WriteLine))
                {
                    await folder.Refresh();
                    if(await File.ReadAllTextAsync(path)!="hello") throw new Exception("missing original");
                    FileStream? held=null;
                    try
                    {
                        await folder.RestoreVersion(Current(),()=>
                        {
                            published++;
                            held=File.OpenRead(index);
                            fake.content="restored"u8.ToArray();
                            fake.head=fake.head with{Id=fake.head.Id+1,Parent=fake.head.Id,Size=fake.content.Length,
                                Version="restored",Digest=new string('d',64)};
                            return Task.FromResult(Current());
                        });
                        throw new Exception("a locked index was reported as success");
                    }
                    catch(InvalidOperationException) {}
                    finally { held?.Dispose(); }
                    if(await File.ReadAllTextAsync(path)!="hello") throw new Exception("lock lost the local bytes");
                    if(next=="scan") { await Finish(folder); continue; }
                    await folder.StopAsync();
                }
                if(next=="missing") File.Delete(path);
                using var again=new CloudFolder(root,temp.FullName,"restore-lock",fake,1000,Console.WriteLine,resume:true);
                await again.Refresh();
                await Finish(again);
            }
            finally
            {
                if(CloudNative.Owns(root,"restore-lock")==true) CloudNative.Check(CloudNative.CfUnregisterSyncRoot(root));
                temp.Delete(true);
            }
        }
        Console.WriteLine("Passed: restored version settles after a long index lock, a restart and a deleted local file.");
    }

    private static async Task AutomaticEviction()
    {
        var temp=Directory.CreateTempSubdirectory("tfs-timer-");
        var root=Directory.CreateDirectory(Path.Combine(temp.FullName,"root")).FullName;
        var fake=new ProviderTest(temp.FullName);
        var file=Path.Combine(Directory.CreateDirectory(Path.Combine(root,fake.parent)).FullName,fake.head.Name);
        File.WriteAllBytes(file,fake.content);
        try
        {
            using var provider=new CloudFolder(root,temp.FullName,"timer",fake,1000,Console.WriteLine,true);
            var busy=new List<string>();
            CloudFolder.Schedule? oldSchedule=null;
            provider.FileBusy+=(name,_,schedule)=>{ busy.Add(name); oldSchedule=schedule; };
            using(var held=File.Open(file,FileMode.Open,FileAccess.ReadWrite,FileShare.None))
                if(await provider.Scan()!=0 || fake.imports!=0 || busy.Count!=1) throw new Exception("busy import");
            string other=Path.Combine(root,"other.txt");
            File.WriteAllText(other,"later");
            try { await provider.Scan(automatic:true,retry:["../other.txt"]); throw new Exception("unsafe retry"); }
            catch(InvalidDataException) {}
            if(await provider.Scan(automatic:true,retry:[busy[0]])!=1 || fake.imports!=1 ||
                await File.ReadAllTextAsync(file)!="hello" || CloudNative.Inspect(other).Identity!=null)
                throw new Exception("targeted retry after close");
            File.Delete(other);
            long now=Environment.TickCount64;
            if(await provider.FreeIfDue(now+900000)!=0 || CloudNative.Inspect(file).Offline) throw new Exception("timer enabled by default");
            provider.SetFreeInterval(1);
            var reads=fake.downloads;
            if(await provider.FreeIfDue(now)!=0 || fake.downloads!=reads) throw new Exception("early eviction");
            using(var held=File.Open(file,FileMode.Open,FileAccess.Read,FileShare.Read))
                if(await provider.FreeIfDue(now+61000)!=0 || fake.downloads!=reads || busy.Count!=2) throw new Exception("busy eviction");
            fake.corrupt=true;
            try { await provider.FreeIfDue(now+122000); throw new Exception("corrupt eviction"); }
            catch(InvalidDataException) {}
            fake.corrupt=false;
            if(CloudNative.Inspect(file).Offline || await provider.FreeIfDue(now+183000)!=1 ||
                !CloudNative.Inspect(file).Offline || await File.ReadAllTextAsync(file)!="hello") throw new Exception("timed eviction roundtrip");
            File.WriteAllText(file,"edited");
            if(await provider.FreeIfDue(now+244000)!=0 || File.ReadAllText(file)!="edited") throw new Exception("evicted dirty file");
            await provider.Scan();
            fake.duringRead=()=>provider.SetFreeInterval(0);
            if(await provider.FreeIfDue(now+305000)!=0 || CloudNative.Inspect(file).Offline) throw new Exception("disabled during read");
            fake.duringRead=null;
            if(await provider.FreeIfDue(now+366000)!=0 || CloudNative.Inspect(file).Offline) throw new Exception("disabled timer");
            if(oldSchedule==null || await provider.Scan(true,await provider.PreviewEviction(),true,oldSchedule)!=0 ||
               CloudNative.Inspect(file).Offline) throw new Exception("queued eviction survived disabled timer");
            provider.SetFreeInterval(1);
            provider.Start();
            using var timeout=new CancellationTokenSource(85000);
            while(!CloudNative.Inspect(file).Offline) await Task.Delay(250,timeout.Token);
            if(await File.ReadAllTextAsync(file)!="edited") throw new Exception("timer restore");
            await provider.StopAsync();
            Console.WriteLine("Passed: timed eviction, busy file, read-back failure, edit, disable and hydration.");
        }
        finally
        {
            if(CloudNative.IsCloudPath(root)) CloudNative.Check(CloudNative.CfUnregisterSyncRoot(root));
            temp.Delete(true);
        }
    }

    // A close need not trigger a write notification. Cover both an editor
    // creating a file and an existing file held by a reader at startup.
    private static async Task BusyImport(bool existing)
    {
        var temp=Directory.CreateTempSubdirectory("cloud-watcher-");
        var root=Directory.CreateDirectory(Path.Combine(temp.FullName,"root")).FullName;
        var store=new ProviderTest(temp.FullName);
        try
        {
            using(var first=new CloudFolder(root,temp.FullName,"empty",store,1000,Console.WriteLine,true)) { }
            using var folder=new CloudFolder(root,temp.FullName,"empty",store,1000,Console.WriteLine,true,true);
            var busy=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var verified=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            folder.FileBusy+=(name,_,_)=>{ if(name==store.parent+"/"+store.head.Name) busy.TrySetResult(); };
            folder.VersionVerified+=_=>verified.TrySetResult();
            if(!existing) folder.Start();
            var nest=Directory.CreateDirectory(Path.Combine(root,store.parent)).FullName;
            var path=Path.Combine(nest,store.head.Name);
            if(existing) File.WriteAllBytes(path,store.content);
            using(var held=existing ? File.Open(path,FileMode.Open,FileAccess.Read,FileShare.None) : File.Create(path))
            {
                if(existing) folder.Start();
                else { held.Write(store.content); held.Flush(); }
                await busy.Task.WaitAsync(TimeSpan.FromSeconds(15));
                if(store.imports!=0) throw new Exception("imported a locked file");
            }
            // Without the desktop retry queue, allow one full 60 s sweep.
            // CfGetPlaceholderInfo can race CfConvertToPlaceholder. Wait for
            // Attach to finish, then check the Windows state and the actual bytes.
            await verified.Task.WaitAsync(TimeSpan.FromSeconds(75));
            if(!CloudNative.Inspect(path).Offline || await File.ReadAllTextAsync(path)!="hello" || store.imports!=1)
                throw new Exception("watcher import");
            Console.WriteLine($"Passed: one verified import after a locked {(existing?"existing":"new")} file closed.");
        }
        finally
        {
            if(CloudNative.Owns(root,"empty")==true) CloudNative.Check(CloudNative.CfUnregisterSyncRoot(root));
            temp.Delete(true);
        }
    }

    // Always drain the parallel fixtures and unregister their temporary sync roots.
    public static Task Run()=>
#if WINDOWS
        Task.WhenAll(AutomaticEviction(),BusyImport(false),BusyImport(true),RunCases());
#else
        RunCases();
#endif

    private static async Task RunCases()
    {
#if WINDOWS
        await RestoreHistory();
        await LockedIndex();
        await RenameAndDetach();
        await RenamedEdit();
        await ReceiptRecovery();
        await ImportRecovery();
        await BulkVersions();
        await InterruptedBatch();
        await InterruptedImport();
        await InterruptedRestore();
        await Catalog();
        await CatalogUpgrade();
        await Interruptions();
#endif
        if(!CloudFolder.Settling(5,0) || CloudFolder.Settling(5,300_000) || CloudFolder.Settling(30,0) || CloudFolder.Settling(-1,0))
            throw new Exception("quick saves wait at most five minutes");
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
            var confirmed=new System.Collections.Concurrent.ConcurrentQueue<long>();
            selection.VersionVerified+=entry=>confirmed.Enqueue(entry.Doc.Id);
            // Recover an untracked file already present at launch.
            selection.Start();
            using var timeout=new CancellationTokenSource(55000);
            while(confirmed.IsEmpty) await Task.Delay(150,timeout.Token);
            if(!CloudNative.Inspect(original).Offline) throw new Exception("import did not evict");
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
            while(confirmed.Count<2) await Task.Delay(150,timeout.Token);
            await selection.Scan();
            if(fake.imports!=2 || fake.uploads!=1 || !confirmed.SequenceEqual(new long[]{2,3}) ||
                !CloudNative.Inspect(original).InSync)
                throw new Exception("nested writeback");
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
            selection.MakeLocal();
            if(!detached || CloudNative.IsCloudPath(chosen) || File.ReadAllText(original)!="nested edit")
                throw new Exception("local copy not available after detach");
            Console.WriteLine("Passed: local copy available after disconnect.");
        }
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
                folder.SuspendMonitoring(true);
                folder.Start();
                await File.WriteAllTextAsync(path,"paused");
                File.SetLastWriteTimeUtc(path,DateTime.UtcNow.AddMinutes(-1));
                await folder.Scan(automatic:true);
                if(fake.uploads!=3) throw new Exception("paused cloud upload");
                await File.WriteAllTextAsync(path,"automatic");
                folder.SuspendMonitoring(false);
                folder.RequestScan();
                folder.RequestScan();
                using(var timeout=new CancellationTokenSource(55000))
                {
                    while(verified.Count<4) await Task.Delay(150,timeout.Token);
                    if(fake.uploads!=4 || !CloudNative.Inspect(path).InSync) throw new Exception("automatic writeback");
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
