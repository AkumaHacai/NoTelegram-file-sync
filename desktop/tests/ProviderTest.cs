using TfsDesktop;
using System.Security.Cryptography;

internal sealed class ProviderTest(string temp) : ICloudStore
{
    private CloudDoc head=new(2,"Пример.txt",5,1781209599,"A",2,0,"",true);
    private string parent="nested";
    private byte[] content="hello"u8.ToArray();
    private bool corrupt;
    private int uploads,downloads,imports;
    public Task<CloudImports> Import(string folder,string[] paths,CancellationToken cancel,Action<SyncUpdate> progress)
    {
        if(paths.Length!=1 || paths[0]!=parent+"/"+head.Name) throw new Exception("unexpected import");
        progress(new SyncUpdate(paths[0],"sending"));
        imports++;
        return Task.FromResult(new CloudImports([new(paths[0],head)],0));
    }
    private Action? duringSave;
    public Task<CloudPage> List(long? before) => Task.FromResult(new CloudPage(
        [head,head with {Id=1,Root=1,Name="Пример.txt"},head with {Name="../outside"},head with {Name="bad.url"},
         head with {Id=999,Root=999,Name="foreign.docx",Mine=false}],null));

    public async Task Read(CloudDoc doc,Func<string,Task> consume,CancellationToken token,bool fresh=true)
    {
        if(head!=doc && doc.Root!=1) throw new InvalidDataException();
        downloads++;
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
        return head=doc with { Id=doc.Id+1, Parent=doc.Id, Version="V"+uploads, Size=content.Length, Digest=new string('b',64) };
    }

    public static async Task Run()
    {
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
            try { await selection.PreviewSnapshot(chosen); throw new Exception("unverified file included"); }
            catch(InvalidOperationException e) when(e.Message==CloudFolder.Incomplete) {}
            File.Delete(Path.Combine(sub,"editor.tmp"));
            var snapshot=await selection.PreviewSnapshot(chosen);
            if(snapshot.Files!=1 || snapshot.Bytes!=5) throw new Exception("placeholder was skipped");
            var branch=await selection.PreviewSnapshot(sub);
            if(branch.Items.Single().Relative!=fake.head.Name) throw new Exception("wrong selected subtree");
            string staged;
            using(var stage=await selection.StageSnapshot(snapshot,(_,_)=>{}))
            {
                staged=stage.Path;
                if(File.ReadAllText(Path.Combine(staged,fake.parent,fake.head.Name))!="hello" ||
                    !CloudNative.Inspect(original).Offline) throw new Exception("backup hydrated or lost a placeholder");
            }
            if(Directory.Exists(staged)) throw new Exception("staging leak");
            Directory.CreateDirectory(Path.Combine(chosen,"another"));
            try { using var bad=await selection.StageSnapshot(snapshot,(_,_)=>{}); throw new Exception("stale plan accepted"); }
            catch(InvalidOperationException e) when(e.Message==CloudFolder.SnapshotChanged) {}
            Console.WriteLine("Passed: backup with online-only files, validation, nested selection, cleanup and stale preview.");
            if(await File.ReadAllTextAsync(original)!="hello" || selection.Count!=1 || File.Exists(Path.Combine(chosen,fake.head.Name))) throw new Exception("reconnect");
            var name=fake.parent+"/"+fake.head.Name;
            if(!transfers.Contains((name,true)) || !transfers.Contains((name,false))) throw new Exception("transfer stages");
            File.WriteAllText(original,"nested edit");
            while(fake.uploads!=1 || !CloudNative.Inspect(original).InSync) await Task.Delay(150,timeout.Token);
            await selection.Scan();
            if(fake.imports!=2 || fake.uploads!=1) throw new Exception("nested writeback");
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