using TfsDesktop;

internal static class TreeTest
{
    // Exercise real Windows placeholders and the desktop lease protocol.
    // The only supplied bytes are synthetic and local to this test.
    private static async Task SelectedRoot(DirectoryInfo temp,string home,string prefs,TreePlan plan)
    {
        var selected=temp.CreateSubdirectory("chosen").FullName;
        var destination=RecoveryDestination.Capture(selected);
        const string profile="custom";
        var scope=destination.Scope(plan,profile);
        var root=destination.Root(plan,profile);
        var first=Path.Combine(root,plan.Files[0].Tree!);
        var second=Path.Combine(root,plan.Files[1].Tree!);
        int reads=0;
        async Task Read(long chat,TreeItem item,Func<string,Task> consume,CancellationToken cancel)
        {
            using var pin=destination.Lock();
            if(chat!=plan.Chat || item!=plan.Files[0]) throw new InvalidDataException("Unrequested hydration");
            Interlocked.Increment(ref reads);
            string scratch=Directory.CreateDirectory(Path.Combine(selected,"cloud-test")).FullName;
            string file=Path.Combine(scratch,item.Name);
            try
            {
                await File.WriteAllTextAsync(file,"abc",cancel);
                var ok=System.Text.Json.JsonSerializer.Serialize(new{ok=true,path=file,token=item.Token});
                var output=new StringWriter();
                using var client=new DriveClient(new StringReader(ok+"\n{\"ok\":true}\n"),output);
                await client.ReadTreeFile(chat,item,consume,cancel,selected,false);
                if(!output.ToString().Contains("treerelease",StringComparison.Ordinal))
                    throw new InvalidDataException("Unreleased download");
            }
            finally { File.Delete(file); Directory.Delete(scratch); }
        }
        try
        {
            string identity;
            using(var mount=new RecoveryTree(home,prefs,profile,plan,Read,Console.WriteLine,destination:destination))
            {
                using var pin=CloudNative.LockRoot(root);
                identity=CloudNative.RootIdentity(pin);
                if(mount.Root!=root || Path.GetDirectoryName(root)!=selected || CloudNative.Owns(root,scope)!=true ||
                    reads!=0 || !CloudNative.Inspect(first).Offline || !CloudNative.Inspect(second).Offline)
                    throw new InvalidDataException("Unexpected location or eager download");
                if(await File.ReadAllTextAsync(first)!="abc" || reads!=1 || !CloudNative.Inspect(second).Offline)
                    throw new InvalidDataException("Wrong placeholder read");
                await mount.StopAsync();
            }
            if(Directory.Exists(Path.Combine(selected,"cloud-test"))) throw new IOException("Leftover lease");
            var descriptor=new RecoveryMount(destination,scope,identity);
            var loaded=RecoveryTree.Load(descriptor.Index(prefs,profile),profile,destination);
            File.WriteAllText(first,"local");
            try
            {
                using var wrong=new RecoveryTree(home,prefs,profile,loaded,Read,Console.WriteLine,true,
                    destination:destination,existingIdentity:"wrong");
                throw new Exception("Changed root accepted");
            }
            catch(IOException) {}
            using var again=new RecoveryTree(home,prefs,profile,loaded,Read,Console.WriteLine,true,
                destination:destination,existingIdentity:identity);
            if(again.Root!=root || File.ReadAllText(first)!="local" || !CloudNative.Inspect(second).Offline || reads!=1)
                throw new InvalidDataException("Remount changed local edits or downloaded another file");
            await again.StopAsync();
        }
        finally
        {
            if(Directory.Exists(root) && CloudNative.Owns(root,scope)==true)
                CloudNative.Check(CloudNative.CfUnregisterSyncRoot(root));
            if(Directory.Exists(root) && CloudNative.IsCloudPath(root)) throw new IOException("Root still registered");
        }
        Console.WriteLine("Passed: selected NTFS parent, one requested file, local edit after reconnect, wrong identity rejected, root unregistered.");
    }

    internal static async Task Run()
    {
        var temp=Directory.CreateTempSubdirectory("tfs-recovery-");
        string home=Path.Combine(temp.FullName,"home"), prefs=Path.Combine(temp.FullName,"prefs");
        var one=new TreeItem(8,10,"a.txt",3,1781209599,"Test/one/a.txt",10,0,new('a',64),new('a',64));
        var edit=one with{Id=11,Tree=null,Parent=10,Token=new('b',64)};
        var sibling=one with{Id=12,Root=12,Tree="Test/two/a.txt",Token=new('c',64)};
        var large=one with{Id=13,Root=13,Size=7344226304L,Name="Windows.iso",Tree="Test/two/Windows.iso",Token=new('d',64)};
        var other=one with{Id=14,Root=14,Author=9,Token=new('e',64)};
        var plans=TreePlan.Build(-55,[large,edit,sibling,one,other,one]);
        var plan=plans.Single(p=>p.Author==8);
        if(plans.Length!=2 || plan.Files.Length!=3 || plan.Files[0].Id!=11 || plan.Files[0].Tree!=one.Tree)
            throw new Exception("author/version resolution");
        foreach(var path in new[]{"Test/../a.txt","Test/CON/a.txt","Test/desktop.ini/a.txt","Test/bad.wsf/a.txt","Test/a.txt/child.txt","Test/C:/a.txt","Test/dir\\evil/a.txt"})
        {
            try {TreePlan.Build(-55,[one with{Tree=path}]);throw new Exception("bad path");}
            catch(InvalidDataException){}
        }
        foreach(var name in new[]{"setup.MSIXBUNDLE","installer.AppX","view.settingcontent-ms","sheet.xll","run.exe","build.ps1","a.js",".gitignore"})
        {
            if(!TreePlan.Build(-55,[one with{Name=name,Tree="Test/"+name}]).Single().Files.Single().Restricted)
                throw new Exception("unsafe document without confirmation");
        }
        if(!TreePlan.Build(-55,[one with {Tree="Test/folder.AppX/a.txt"}]).Single().Files.Single().Restricted)
            throw new Exception("unsafe parent without confirmation");
        int reads=0;
        var source=Path.Combine(temp.FullName,"content");
        File.WriteAllText(source,"abc");
        async Task Read(long chat,TreeItem item,Func<string,Task> consume,CancellationToken cancel)
        {
            if(chat!=-55 || item.Author!=8 || item.Id is not (11 or 12 or 16)) throw new Exception("wrong revision");
            reads++;
            await consume(source);
        }
        string? root=null,mixedRoot=null;
        try
        {
            using(var mount=new RecoveryTree(home,prefs,"user",plan,Read,Console.WriteLine))
            {
                root=mount.Root;
                var file=Path.Combine(root,one.Tree!);
                if(reads!=0 || !CloudNative.Inspect(file).Offline || await File.ReadAllTextAsync(file)!="abc")
                    throw new Exception("initial projection");
                File.WriteAllText(file,"local edits");
                await mount.StopAsync();
            }
            var index=Directory.GetFiles(prefs).Single();
            var loaded=RecoveryTree.Load(index,"user");
            using(var again=new RecoveryTree(home,prefs,"user",loaded,Read,Console.WriteLine,true))
            {
                if(File.ReadAllText(Path.Combine(root,one.Tree!))!="local edits" ||
                    await File.ReadAllTextAsync(Path.Combine(root,sibling.Tree!))!="abc" ||
                    !CloudNative.Inspect(Path.Combine(root,large.Tree!)).Offline || reads!=2)
                    throw new Exception("remount or unwanted read");
            }
            File.Delete(index);
            using(var rebuilt=new RecoveryTree(home,prefs,"user",plan,Read,Console.WriteLine))
                if(rebuilt.Root!=root || !File.Exists(index) || File.ReadAllText(Path.Combine(root,one.Tree!))!="local edits")
                    throw new Exception("rebuild from chat");
            using(var offline=new RecoveryTree(home,prefs,"user",new(-55,8,[sibling]),Read,Console.WriteLine))
            {
                var fullPath=Path.Combine(offline.Root,sibling.Tree!);
                try
                {
                    await offline.DownloadAll(new Progress<int>());
                    if(CloudNative.Inspect(fullPath).Offline || File.ReadAllText(fullPath)!="abc")
                        throw new Exception("incomplete offline copy");
                }
                finally
                {
                    await offline.StopAsync();
                    CloudNative.Check(CloudNative.CfUnregisterSyncRoot(offline.Root));
                }
            }
            var risky=one with{Id=16,Root=16,Name="setup.AppX",Tree="Test/setup.AppX",Token=new('f',64)};
            var mixed=TreePlan.Build(-55,[sibling,risky]).Single();
            string mixedIndex=Path.Combine(prefs,mixed.Scope("user")+".json");
            using(var skipped=new RecoveryTree(home,prefs,"user",mixed,Read,Console.WriteLine))
            {
                mixedRoot=skipped.Root;
                await skipped.DownloadAll(new Progress<int>());
                if(skipped.Plan.Files.Length!=1 || File.Exists(Path.Combine(mixedRoot,risky.Tree!)) ||
                    File.ReadAllText(Path.Combine(mixedRoot,sibling.Tree!))!="abc") throw new Exception("unsafe opt-out");
                await skipped.StopAsync();
            }
            var originalPlan=RecoveryTree.Load(mixedIndex,"user");
            if(originalPlan.Files.Length!=2) throw new Exception("snapshot identity changed");
            using(var approved=new RecoveryTree(home,prefs,"user",originalPlan,Read,Console.WriteLine,true,true))
            {
                if(approved.Root!=mixedRoot || !CloudNative.Inspect(Path.Combine(mixedRoot,risky.Tree!)).Offline)
                    throw new Exception("explicit opt-in not honored");
                if(await File.ReadAllTextAsync(Path.Combine(mixedRoot,risky.Tree!))!="abc")
                    throw new Exception("approved fixture unreadable");
                File.Delete(Path.Combine(mixedRoot,risky.Tree!));
                await approved.StopAsync();
            }
            using(var declined=new RecoveryTree(home,prefs,"user",originalPlan,Read,Console.WriteLine,true))
                if(File.Exists(Path.Combine(mixedRoot,risky.Tree!))) throw new Exception("consent carried over");
            await SelectedRoot(temp,home,prefs,plan);
            Console.WriteLine("Passed: nested snapshots, versions, local edits, offline copy and restricted file opt-in.");
        }
        finally
        {
            if(root!=null) CloudNative.Check(CloudNative.CfUnregisterSyncRoot(root));
            if(mixedRoot!=null) CloudNative.Check(CloudNative.CfUnregisterSyncRoot(mixedRoot));
            temp.Delete(true);
        }
    }
}
