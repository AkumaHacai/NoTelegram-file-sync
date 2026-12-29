using TfsDesktop;
using System.Text.Json;

if(args is ["--stalled-fixture"])
{
    Console.WriteLine("ready");
    await Task.Delay(TimeSpan.FromMinutes(1));
    return;
}

if(args is ["--read-fixture",var fixture])
{
    Console.WriteLine(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(fixture))));
    return;
}

#if WINDOWS
if(args is ["--explorer-inspect"]) { ExplorerTest.Inspect(); return; }
if(args is ["--explorer"]) { ExplorerTest.Run(); return; }
if(args is ["--explorer-installed",var explorerStage]) { ExplorerTest.Installed(explorerStage); return; }
if(args is ["--recovery-native"]) { await TreeTest.Run(); return; }
if(args is ["--proxy-loopback"]) { await ProxyTest.Loopback(); return; }
if(args is ["--proxy-live"]) { await AutoProxyTest.Live(); return; }
if(args is ["--hold-fixture",var lockPath])
{
    using var handle=File.Open(lockPath,FileMode.Open,FileAccess.Read,FileShare.None);
    Console.WriteLine("ready");
    await Task.WhenAny(Console.In.ReadLineAsync(),Task.Delay(30000));
    return;
}

if(args is ["--database-test",var dumpTool]) { await DatabaseTest.Run(dumpTool); return; }

if(args is ["--vss-test"] || args is ["--copy-tree"])
{
    var test=Directory.CreateTempSubdirectory("NoTFS-test-");
    try
    {
        var source=test.CreateSubdirectory("source").FullName;
        var dest=test.CreateSubdirectory("copy").FullName;
        var snapshotSample=System.Security.Cryptography.RandomNumberGenerator.GetBytes(245763);
        var snapshotPath=Path.Combine(source,"locked.bin");
        using var snapshotWriter=new FileStream(snapshotPath,FileMode.CreateNew,FileAccess.Write,args[0]=="--vss-test"?FileShare.None:FileShare.Read);
        snapshotWriter.Write(snapshotSample);
        snapshotWriter.Flush(true);
        string nested=Path.Combine(Directory.CreateDirectory(Path.Combine(source,"docs")).FullName,"notes.txt");
        File.WriteAllText(nested,"committed");
        File.WriteAllText(Path.Combine(source,"unselected.txt"),"omit");
        File.WriteAllText(Path.Combine(source,"test.db"),"skip");
        string[] paths=["locked.bin","docs/notes.txt"];
        long limit=snapshotSample.Length+new FileInfo(nested).Length;
        var id=CloudNative.OrdinaryIdentity(snapshotPath);
        if(args[0]=="--vss-test")
        {
            using var held=File.Open(nested,FileMode.Open,FileAccess.ReadWrite,FileShare.None);
            var captured=await ShadowSnapshot.Capture(source,dest,default,paths:paths,budget:limit);
            Check(CloudNative.InUse(snapshotPath,false) && CloudNative.InUse(nested,false));
            Console.WriteLine($"VSS returned at {captured:O}. Removal verified by helper. Both original locks still held.");
        }
        else
        {
            snapshotWriter.Dispose();
            var full=test.CreateSubdirectory("full").FullName;
            await ShadowSnapshot.CopyTree(source,full,default);
            Check(File.Exists(Path.Combine(full,"test.db")));
            await ShadowSnapshot.CopySelection(source,source,dest,paths,limit,default);
            var zero=test.CreateSubdirectory("zero").FullName;
            File.WriteAllBytes(Path.Combine(source,"draft.txt"),[]);
            await ShadowSnapshot.CopySelection(source,source,zero,["draft.txt"],0,default);
            Check(new FileInfo(Path.Combine(zero,"draft.txt")).Length==0);
            try { await ShadowSnapshot.CopySelection(source,source,zero,["locked.bin"],0,default); throw new Exception("zero budget exceeded"); }
            catch(InvalidDataException){}
            foreach(string name in new[]{"../bad","bad.lnk","secret.tfskey","live.sqlite","script.ps1",".env","test.db-wal","disk.vhdx"})
            {
                try { ShadowSnapshot.ValidateSelection([name],limit); throw new Exception("unsafe VSS request"); }
                catch(InvalidDataException){}
            }
            using var cancel=new CancellationTokenSource();
            cancel.Cancel();
            try { await ShadowSnapshot.CopySelection(source,source,dest,paths,limit,cancel.Token); throw new Exception("missing cancellation"); }
            catch(OperationCanceledException){}
            var small=test.CreateSubdirectory("small").FullName;
            try { await ShadowSnapshot.CopySelection(source,source,small,paths,3,default); throw new Exception("space cap"); }
            catch(InvalidDataException){}
        }
        Check(File.ReadAllBytes(Path.Combine(dest,"locked.bin")).SequenceEqual(snapshotSample));
        Check(File.ReadAllText(Path.Combine(dest,"docs","notes.txt"))=="committed" &&
            Directory.GetFiles(dest,"*",SearchOption.AllDirectories).Length==2 && CloudNative.OrdinaryIdentity(snapshotPath)==id);
        Console.WriteLine("Passed: byte-for-byte match, nested selection, untouched source identity and no unrelated files.");
    }
    finally { test.Delete(true); }
    return;
}

#endif

if(args.Contains("--cloud-native")) { await NativeTest.Run(); await TreeTest.Run(); await ProviderTest.Run(); return; }
var originalCulture=System.Globalization.CultureInfo.CurrentCulture;
try
{
    var instant=new DateTimeOffset(2026,12,31,23,49,0,TimeSpan.FromHours(-8));
    foreach(string code in new[]{"ru","en","fa","zh-Hans"})
    {
        var culture=System.Globalization.CultureInfo.GetCultureInfo(code);
        System.Globalization.CultureInfo.CurrentCulture=culture;
        var local=instant.ToLocalTime();
        Check(DisplayTime.Full(instant)==local.ToString("g",culture));
        Check(DisplayTime.Short(instant,instant).Contains(local.ToString("t",culture)));
        Check(DisplayTime.Date(instant,instant)==local.ToString("M",culture));
        Check(DisplayTime.Short(instant,instant.AddYears(1))==local.ToString("g",culture));
        Check(DisplayTime.Short(instant.ToOffset(TimeSpan.FromHours(10)),instant)==DisplayTime.Short(instant,instant));
        Check(DisplayTime.Date(instant,instant.AddYears(1))==local.ToString("d",culture));
        Check(new DriveFile(4,"date.txt",1,-1).DateLabel=="");
    }
}
finally { System.Globalization.CultureInfo.CurrentCulture=originalCulture; }
Console.WriteLine("Passed: local time zone, year boundaries, short and full dates in ru/en/fa/zh-Hans.");
await UpdateTest.Run();
ScheduleTest.Calendar();
await FolderChangesTest.Run();
await ProxyTest.Routes();
await AutoProxyTest.Routes();

void Check(bool expected)
{
    if (!expected) throw new Exception("Offline drive contract check failed.");
}

if(OperatingSystem.IsWindows())
{
    var windows=Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    var drive=Path.GetPathRoot(windows)!;
    foreach(var dir in new[]{drive, @"D:\",windows,Path.Combine(windows,"System32"),
        Path.Combine(windows,"System32",".."),Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),Path.GetTempPath(),
        @"C:\PrOgRaM fIlEs (x86)\app",@"C:\Users\Alice\AppData\Roaming",@"C:\ProgramData\logs",
        @"D:\$Recycle.Bin",@"C:\System Volume Information",@"C:\Recovery\tools",@"C:\Boot",@"C:\EFI",
        @"C:\Users\Alice\.ssh\keys",@"\\server\share\Windows",@"C:\Users\Alice\..\.."})
    {
        try { FolderSafety.Require(dir); throw new Exception("protected folder allowed: "+dir); }
        catch(InvalidOperationException ex) when(ex.Message==FolderSafety.Blocked) {}
    }
    foreach(var dir in new[]{@"C:\Users\Alice\Documents",@"D:\Windows 11",@"C:\Program Files Backup",@"C:\Data\Windows"})
        Check(!FolderSafety.Protected(dir));
    foreach(var dir in new[]{@"C:\Program Files\Image-Line\FL Studio 21\Data\Patches\Packs",
        @"C:\Program Files (ARM)\Vendor\Samples",@"C:\Program Files (x86)\Audio\Samples",
        @"C:\ProgramData\Vendor\Presets",@"C:\Users\Alice\AppData\Roaming\Vendor\Library"})
        Check(FolderSafety.SourceOnly(dir) && FolderSafety.Protected(dir));
    foreach(var dir in new[]{drive,windows,@"C:\Users\Alice\AppData\Roaming",@"C:\Windows\System32",
        @"C:\Users\Alice",@"C:\ProgramData",@"C:\Program Files",@"C:\Program Files\vendor\.ssh\data",
        @"C:\Users\Alice\AppData\Local\TFS-Desktop\internal",@"C:\ProgramData\test\tdata\session"})
        Check(!FolderSafety.SourceOnly(dir) && FolderSafety.Protected(dir));
#if WINDOWS
    await SourceConsentTest.Run();
    await FileReviewTest.Run();
#endif
    var chosen=Directory.CreateTempSubdirectory("tfs-selection-");
    try
    {
        FolderSafety.Require(chosen.FullName);
        var nested=chosen.CreateSubdirectory("nested").FullName;
        var sibling=chosen.CreateSubdirectory("nested2").FullName;
        var db=Path.Combine(nested,"busy.db");
        using(var locked=File.Open(db,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None))
        {
            Check(CloudFolder.RequireLocalSource(chosen.FullName)==(1,0));
            locked.Write([1,2,3]);
            locked.Flush(true);
            Check(CloudFolder.RequireLocalSource(chosen.FullName)==(1,3));
            Check(CloudNative.InUse(db,false) && CloudNative.InUse(db,true));
        }
        Check(!CloudNative.InUse(db,false) && !CloudNative.InUse(db,true));
#if WINDOWS
        string Identity(string path) { using var root=CloudNative.LockRoot(path); return CloudNative.RootIdentity(root); }
        var syncLog=new SyncLog(sibling,"account1");
        await syncLog.Append(Enumerable.Range(1,200).Select(i=>new SyncLogEntry(DateTimeOffset.Now,"Group","Project",$"{i}.jpg","pending")).ToArray());
        var latest=new SyncLogEntry(DateTimeOffset.Now,"Group","Project","sub/clip.mp4","verify");
        await syncLog.Append([latest]);
        var logItems=await new SyncLog(sibling,"account1").Read();
        Check(logItems.Length==200 && logItems[0]==latest && logItems[^1].Relative=="199.jpg");
        Check((await new SyncLog(sibling,"account2").Read()).Length==0);
        var journal=new WorkJournal<WaitingFile>(sibling,"account1","wait");
        var entry=new WaitingFile(-2,nested,Identity(nested),"editing.docx",BusyAction.Wait,false,null,0,DateTimeOffset.UtcNow);
        var checkAt=entry.Since;
        var afterOutage=entry.AfterOutage(entry.Identity,checkAt);
        Check(afterOutage!=null && afterOutage.Name==entry.Name && afterOutage.NextProbe==checkAt.AddSeconds(15));
        Check(afterOutage!.AfterOutage(entry.Identity,checkAt)?.Delay==30 && entry.AfterOutage("different root",checkAt)==null);
        foreach(var choice in new[]{BusyAction.Retry,BusyAction.Skip,BusyAction.Ask})
            Check((entry with {Action=choice}).AfterOutage(entry.Identity,checkAt)==null);
        Check(!new FileAutomation().OfferSnapshots && !entry.ShouldOffer(checkAt.AddMinutes(4)) && entry.ShouldOffer(checkAt.AddMinutes(5)));
        foreach(var blocked in new[]{entry with {Cloud=true},entry with {Action=BusyAction.Ask},entry with {Offered=true},entry with {Name="open.db"}})
            Check(!blocked.ShouldOffer(checkAt.AddMinutes(6)));
        foreach(bool cancelSnapshot in new[]{false,true})
        {
            var shadowCommands=new StringWriter();
            var shadowToken="sync-stage-test";
            string marker=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"TFS-Telegram-Test",shadowToken,".notfs-stage");
            var proof=JsonSerializer.Serialize(new{ok=true,token=shadowToken,marker,paths=new[]{"editing.docx"},bytes=8});
            using var shadowClient=new DriveClient(new StringReader(proof+"\n"+(cancelSnapshot?"":"{\"ok\":true,\"uploaded\":1,\"skipped\":0}\n")+"{\"ok\":true}\n"),shadowCommands);
            bool captured=false;
            try
            {
                var response=await shadowClient.SyncShadowAsync(nested,-2,true,FileRules.Sync,["editing.docx"],(stage,paths,budget)=>
                {
                    Check(paths is ["editing.docx"] && budget==8 && stage==Path.GetDirectoryName(marker));
                    if(cancelSnapshot) throw new OperationCanceledException();
                    captured=true;
                    return Task.CompletedTask;
                },_=>{});
                Check(response.Uploaded==1 && captured);
            }
            catch(OperationCanceledException) when(cancelSnapshot) {}
            var snapshotOps=shadowCommands.ToString().Split('\n',StringSplitOptions.RemoveEmptyEntries).Select(l=>JsonDocument.Parse(l).RootElement.GetProperty("op").GetString()).ToArray();
            Check(cancelSnapshot ? snapshotOps is ["shadowplan","shadowrelease"] : snapshotOps is ["shadowplan","shadowupload","shadowrelease"]);
        }
        Console.WriteLine("Passed: VSS requires explicit consent, ordinary files only, cancellation skips upload and releases staging.");
        var held=entry with {Name="held.txt"};
        var gone=entry with {Name="missing/gone.txt"};
        var moved=entry with {Identity=Identity(sibling)};
        var invalid=entry with {Name="../other.txt"};
        File.WriteAllText(Path.Combine(nested,entry.Name),"ready");
        using(var handle=File.Open(Path.Combine(nested,held.Name),FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None))
        {
            var states=WaitingFile.Check([gone,held,invalid,moved,entry]);
            Check(states[gone]==FileState.Missing && states[invalid]==FileState.Unreadable &&
                states[moved]==FileState.RootChanged && states[held]==FileState.Busy && states[entry]==FileState.Ready);
        }
        Check(WaitingFile.Check([held])[held]==FileState.Ready);
        var delayed=entry;
        foreach(var seconds in new[]{3,6,12,24,48,60,60})
        {
            delayed=delayed.Later(checkAt);
            Check(delayed.NextProbe==checkAt.AddSeconds(seconds));
        }
        var childInfo=new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!)
        {
            CreateNoWindow=true,UseShellExecute=false,RedirectStandardInput=true,RedirectStandardOutput=true
        };
        if(Path.GetFileNameWithoutExtension(childInfo.FileName)=="dotnet")
            childInfo.ArgumentList.Add(System.Reflection.Assembly.GetExecutingAssembly().Location);
        childInfo.ArgumentList.Add("--hold-fixture");
        childInfo.ArgumentList.Add(Path.Combine(nested,held.Name));
        using(var child=System.Diagnostics.Process.Start(childInfo)!)
        {
            try
            {
                Check(await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10))=="ready");
                var names=FileOwners.Names(held);
                Check(names.Length>0 && names.All(n=>!n.Contains(nested)) && !child.HasExited && CloudNative.InUse(Path.Combine(nested,held.Name),false));
                Check(FileOwners.Names(held with {Identity=Identity(sibling)}).Length==0 && FileOwners.Names(invalid).Length==0);
                Console.WriteLine($"Passed: Restart Manager identified {names[0]} and the external lock remains held.");
            }
            finally
            {
                await child.StandardInput.WriteLineAsync();
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(12));
            }
        }
        Check(WaitingFile.Check([held])[held]==FileState.Ready);
        File.Delete(Path.Combine(nested,held.Name));
        File.Delete(Path.Combine(nested,entry.Name));
        Console.WriteLine("Passed: independent probes after a missing or invalid path, replaced directory, real sharing lock and bounded backoff.");
        await journal.Save([delayed]);
        var reopened=await new WorkJournal<WaitingFile>(sibling,"account1","wait").Read();
        Check(reopened.Single()==entry && entry.Matches(-2,nested,Identity(nested),false,0));
        Check(!entry.Matches(-3,nested,entry.Identity,false,0) && !entry.Matches(-2,nested,Identity(sibling),false,0)
            && !(entry with {Name="../file"}).Matches(-2,nested,entry.Identity,false,0));
        File.Copy(Path.Combine(sibling,"wait-account1.dpapi"),Path.Combine(sibling,"wait-account2.dpapi"));
        try { await new WorkJournal<WaitingFile>(sibling,"account2","wait").Read(); throw new Exception("wrong account"); }
        catch(InvalidDataException) {}
        await journal.Save([]);
        Check((await journal.Read()).Length==0);
        Console.WriteLine("Passed: durable file waits, directory identity, traversal and account separation.");
        var retryRule=BackupRule.Create(new(-5,"Group","group"),nested,"local","",Path.Combine(sibling,"key.tfskey"),true);
        await ScheduleTest.Journals(nested,sibling,Identity(nested),retryRule);
        await ProxyTest.Store(sibling);
        await AutoProxyTest.Store(Path.Combine(sibling,"auto-proxy"));
        await JobHistoryTest.Run(sibling,retryRule);
        var now=DateTimeOffset.UtcNow;
        var again=retryRule.Retry(now,["busy.db"])!;
        Check(again.Due==now.AddMinutes(1) && again.NewKey()!=again.NewKey() && !again.StillLocked());
        using(var blocker=File.Open(db,FileMode.Open,FileAccess.ReadWrite,FileShare.None))
            Check(again.StillLocked());
        Check(!again.StillLocked() && again.Retry(now)!.Due==now.AddMinutes(2) && (again with{Attempts=4}).Retry(now)==null);
        try { retryRule.Retry(now,["../unsafe"]); throw new Exception("unsafe path"); }
        catch(InvalidDataException) {}
        Console.WriteLine("Passed: bounded backup retries, locked files and distinct keys.");
        var rules=new WorkJournal<BackupRule>(sibling,"account1","schedules");
        foreach(var mode in new[]{"saved","chat"})
        {
            var scheduled=BackupRule.Create(new(-13,"Test","group"),nested,mode,"fixture-password","",true) with{Hours=6};
            await rules.Save([scheduled]);
            var loaded=(await rules.Read()).Single();
            Check(loaded==scheduled && !loaded.ToString().Contains(scheduled.Secret) && loaded.NewKey()=="");
            Check(!System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(sibling,"schedules-account1.dpapi"))).Contains(scheduled.Secret));
            Check(loaded.Next(now)!.Due==now.AddHours(6) && loaded.Retry(now)!.Next(now)!.Attempts==0);
            Check((loaded with{Attempts=4}).Retry(now)!.Due==now.AddHours(6));
        }
        await rules.Save([]);
        Console.WriteLine("Passed: recurring jobs, protected credentials, retry reset, both Telegram key locations.");
        var exe=Path.Combine(sibling,"pg_dump.exe");
        File.WriteAllText(exe,"test file only");
        foreach(var value in new[]{"--help","db/name","DB;","CON","../bad"})
        {
            try { DatabaseSource.Select(exe,value,"5432","qa"); throw new Exception("unsafe name"); }
            catch(InvalidOperationException ex) when(ex.Message==DatabaseSource.Invalid) {}
        }
        var selection=DatabaseSource.Select(exe,"data","5432","qa");
        File.AppendAllText(exe,"changed");
        try { await selection.Export(nested,default); throw new Exception("changed tool"); }
        catch(InvalidOperationException ex) when(ex.Message==DatabaseSource.Invalid) {}
        using(var stage=new BackupStage([]))
        {
            File.WriteAllText(Path.Combine(nested,"script.ps1"),"test only");
            File.WriteAllText(Path.Combine(nested,"hidden.tfskey"),"exclude");
            await ShadowSnapshot.CopyTree(nested,stage.Path,default,["hidden.tfskey"]);
            Check(File.Exists(Path.Combine(stage.Path,"script.ps1")) && !File.Exists(Path.Combine(stage.Path,"hidden.tfskey")));
            Check(retryRule.Retry(now,["script.ps1"])!.StillLocked()==false);
            using var cancel=new CancellationTokenSource();
            cancel.Cancel();
            try { await ShadowSnapshot.CopyTree(nested,stage.Path,cancel.Token); throw new Exception("cancel"); }
            catch(OperationCanceledException) {}
        }
        Console.WriteLine("Passed: staged copy exclusions, scripts, cancellation, unsafe database names and changed tool.");
#endif
        var preferences=Path.Combine(nested,"automation.json");
        Check(FileAutomation.Load(preferences)==new FileAutomation(1,BusyAction.Ask));
        File.WriteAllText(preferences,"{\"SyncMinutes\":5,\"Busy\":3}");
        Check(FileAutomation.Load(preferences)==new FileAutomation(5,BusyAction.Wait));
        var catalogs=FileAutomation.Load(preferences);
        Check(!catalogs.CatalogEnabled("profile-A",0) && catalogs.CatalogEnabled("profile-A",-51));
        catalogs.WithSavedCatalog("profile-A",true).Save(preferences);
        catalogs=FileAutomation.Load(preferences);
        Check(catalogs.CatalogEnabled("profile-A",0) && !catalogs.CatalogEnabled("profile-B",0));
        Check(!catalogs.WithSavedCatalog("profile-A",false).CatalogEnabled("profile-A",0));
        var syncSelection=new FileRules(true,true,true,Masks:"*.LOG, cache,*.log");
        Check(syncSelection.Valid(false) && syncSelection.Exclude.SequenceEqual(["*.log","cache"]));
        Check(!FileRules.Backup.Valid(false) && !new FileRules(EnvironmentFiles:true).Valid(false) &&
            !new FileRules(Masks:"../bad").Valid(true) && !new FileRules(Masks:new string('a',129)).Valid(true));
        foreach(var name in new[]{"setup.exe","script.JS","build.ps1",".gitignore","install.cmd"})
        {
            var doc=new DriveFile(7,name,25,100000,true){Version="origin",Root=7};
            Check(doc.HasHistory && doc.Restricted && !DriveLink.SafeDocument(name));
        }
        foreach(var action in Enum.GetValues<BusyAction>())
        {
            var value=new FileAutomation(0,action,true,15) {SyncRules=syncSelection,
                BackupRules=FileRules.Backup with {EnvironmentFiles=true,Programs=true}};
            value.Save(preferences);
            Check(FileAutomation.Load(preferences)==value);
        }
        File.WriteAllText(preferences,"{\"SyncMinutes\":-2,\"Busy\":999}");
        Check(FileAutomation.Load(preferences)==new FileAutomation(0,BusyAction.Ask));
        foreach(string name in new[]{".ssh",".git",".netrc",".env.local.js",".codex",".aws",".notfs-stage",".env"})
            Check(!DriveLink.HistoryName(name) && !DriveLink.HistoryDirectory(name));
        Check(DriveLink.HistoryDirectory(".config") && DriveLink.HistoryName(".gitignore") &&
            DriveLink.HistoryName("."+new string('a',254)) && !DriveLink.HistoryName("."+new string('a',255)));
        Check(!DriveLink.HistoryDirectory("path.exe") && !DriveLink.HistoryDirectory(".bad.ps1"));
        foreach(var name in new[]{"id_rsa","private.bin-shm","PG_VERSION","ibdata1","cache.frm","work.env","mail.pst","base.db-wal","changes.sqlite3","model.vhdx","lock.laccdb","editor.swp","draft.partial","x.ps1"})
            Check(!CloudFolder.Candidate(name));
        foreach(var name in new[]{"draft.docx","photos.zip","records.csv","movie.mkv","export.sql","work.psd","my-journal"})
            Check(CloudFolder.Candidate(name));
        Check(FolderSafety.OtherChat(nested,0,[])==null);
        Check(FolderSafety.OtherChat(nested,0,[(-7,chosen.FullName)])==-7);
        Check(FolderSafety.OtherChat(nested,-7,[(-7,chosen.FullName)])==null);
        Check(FolderSafety.OtherChat(nested,0,[(-8,sibling)])==null);
        Check(FolderSafety.OtherChat(nested,-7,[(0,nested)])==0);
    }
    finally { chosen.Delete(true); }
    Console.WriteLine("Passed: export into a linked folder identifies the other chat, including queued binding changes and Saved Messages.");
    Console.WriteLine("Passed: system folders, profile roots, drive roots, aliases and local folders with locked files.");
}

// Pure JSONL fixture. No process, user profile, TDLib or network access.
const string responses = """
    {"event":"qr","png":"AA=="}
    {"event":"qr","png":"AQ=="}
    {"event":"password"}
    {"event":"password"}
    {"ok":true,"account":42,"limit":1990000000}
    {"ok":true,"files":[],"next":80}
    {"ok":true,"files":[{"id":75,"name":"пример.txt","size":50,"date":100,"version":"v","root":75,"parent":0,"mine":true,"digest":""}],"next":null}
    {"ok":true,"file":{"id":100,"name":"тест.txt","size":9,"date":200}}
    {"ok":true,"path":"view"}
    {"ok":true,"path":"saved"}
    {"ok":false,"error":"Недоступно"}
    {"ok":true}
    """;
int qrCount = 0, attempt = 0;
using var writer = new StringWriter();
using var client = new DriveClient(new StringReader(responses), writer);
var session = await client.LoginAsync(png => { Check(png[0] == qrCount++); return Task.CompletedTask; },
    () => Task.FromResult("test\n" + ++attempt));
Check(session.Account == 42 && session.Limit == 1990000000 && qrCount == 2 && attempt == 2);
var first = await client.ListAsync(null);
Check(first.Files.Count == 0 && first.Next == 80);
var second = await client.ListAsync(first.Next);
Check(second.Files.Single().CatalogDocument is { Valid:true, Version:"v", Id:75 });
Check(second.Files.Single().Id == 75 && second.Files.Single().Name == "пример.txt" && second.Next == null);
{
    var file=second.Files.Single();
    var latest=file with{Id=77,Parent=75,Digest=new string('a',64),Version="v2"};
    var sync=file with{Id=78,Root=78,Tree="Docs/пример.txt"};
    var next=sync with{Id=79,Root=79};
    var other=next with{Id=80,Root=80,Tree="Other/пример.txt"};
    var foreign=next with{Id=81,Mine=false};
    Check(DriveFile.Latest([file,latest,sync,next,other,foreign]).Select(v=>v.Id).SequenceEqual([77L,79,80,81]));
    string Page(params DriveFile[] files)=>JsonSerializer.Serialize(new{ok=true,files})+"\n";
    using var historyRequests=new StringWriter();
    using var versions=new DriveClient(new StringReader(Page(latest,file)+Page(other,file)+Page(file,latest)+
        JsonSerializer.Serialize(new{ok=true,file=latest with{Id=82,Parent=77,Version="v3"}})),historyRequests);
    Check((await versions.HistoryAsync(-7,file)).Select(v=>v.Id).SequenceEqual([77L,75]));
    for(int i=0;i<2;i++)
    {
        try { await versions.HistoryAsync(-7,file); throw new Exception("mixed or unordered history"); }
        catch(InvalidDataException) {}
    }
    Check((await versions.RestoreVersionAsync(-7,latest,file,null)).Id==82);
    try
    {
        await versions.RestoreVersionAsync(-7,latest with{Name="setup.AppX"},file with{Name="setup.AppX"},null);
        throw new Exception("restricted version accepted without consent");
    }
    catch(InvalidDataException) {}
    var request=JsonSerializer.Deserialize<JsonElement>(historyRequests.ToString().Trim().Split('\n')[^1]);
    Check(request.GetProperty("op").GetString()=="restoreversion" && request.GetProperty("chat").GetInt64()==-7 &&
        request.GetProperty("id").GetInt64()==77 && request.GetProperty("source").GetInt64()==75 &&
        !request.GetProperty("allow_restricted").GetBoolean());
    Console.WriteLine("Passed: file history, latest projection, chat and parent binding.");
    var ticket=new string('a',64);
    string Receipt(object value)=>JsonSerializer.Serialize(value)+"\n";
    var missing=Receipt(new {ok=true,unconfirmed=ticket});
    var stored=Receipt(new {ok=true,file=latest with{Id=82,Parent=77,Version="v3"}});
    using var attempts=new StringWriter();
    using var retry=new DriveClient(new StringReader(missing+stored+missing+
        Receipt(new {ok=true,unconfirmed=ticket,file=latest})+Receipt(new {ok=true,unconfirmed="bad"})+
        Receipt(new {ok=true,unconfirmed=23})),attempts);
    try
    {
        await retry.RestoreVersionAsync(-7,latest,file,null);
        throw new Exception("missing receipt accepted");
    }
    catch(UnconfirmedUpload pending)
    {
        Check(pending.Choice==new ResendChoice(latest.DisplayPath,ticket));
        Check(attempts.ToString().Trim().Split('\n').Length==1);
        Check((await retry.RestoreVersionAsync(-7,latest,file,null,resend:pending.Choice.Ticket)).Id==82);
    }
    var sentRequests=attempts.ToString().Trim().Split('\n').Select(x=>JsonSerializer.Deserialize<JsonElement>(x)).ToArray();
    Check(sentRequests.Length==2 && sentRequests[1].GetProperty("resend").GetString()==ticket &&
        sentRequests.All(r=>r.GetProperty("chat").GetInt64()==-7 && r.GetProperty("id").GetInt64()==77 &&
            r.GetProperty("source").GetInt64()==75));
    foreach(var approval in new string?[]{"bad",ticket,null,null,null})
    {
        try
        {
            await retry.RestoreVersionAsync(-7,latest,file,null,resend:approval);
            throw new Exception("invalid consent or receipt accepted");
        }
        catch(InvalidDataException) {}
    }
    Check(attempts.ToString().Trim().Split('\n').Length==6);
    Console.WriteLine("Passed: history restore consent is explicit, scoped and cannot loop on invalid receipts.");
}
const string path = @"C:\Мои файлы\файл & тест.txt";
Check((await client.UploadAsync(path)).Id == 100);
Check(await client.OpenAsync(75) == "view");
Check(await client.SaveAsync(75, @"C:\test") == "saved");
try { await client.ListAsync(null); throw new Exception("Error was ignored."); }
catch (InvalidOperationException ex) when (ex.Message == "Недоступно") { }
await client.LogoutAsync();
var sent = writer.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
    .Select(x => JsonSerializer.Deserialize<JsonElement>(x)).ToArray();
Check(sent.Select(x => x.GetProperty("op").GetString()).SequenceEqual(
    ["login", "password", "password", "list", "list", "upload", "open", "save", "list", "logout"]));
Check(sent[2].GetProperty("value").GetString() == "test\n2");
Check(sent[4].GetProperty("before").GetInt64() == 80);
Check(sent[5].GetProperty("path").GetString() == path);
Check(sent[6].GetProperty("id").GetInt64() == 75);
var credentials = new Credentials("42", new string('a', 32));
credentials.Validate();
foreach(var bad in new [] { credentials with { Id = "0" }, credentials with { Id = "2147483648" },
    credentials with { Id = "-1" }, credentials with { Id = "4.2" }, credentials with { Hash = "" },
    credentials with { Hash = new string('G',32) }, credentials with { Hash = new string('f',31) } })
{
    Check(!bad.ValidId() || !bad.ValidHash());
    try { bad.Validate(); throw new Exception("Invalid Telegram API credentials accepted"); }
    catch(InvalidOperationException) { }
}
Check(credentials.ValidId() && credentials.ValidHash() && (credentials with { Hash = new string('F',32) }).ValidHash());
foreach (bool test in new[] { false, true })
{
    var config = DriveClient.Options(credentials, test);
    Check(config.ArgumentList.SequenceEqual(test ? ["drive", "--test"] : new[] { "drive" }));
    Check(config.CreateNoWindow && config.RedirectStandardError && !config.UseShellExecute);
    Check(config.Environment["TFS_API_HASH"] == credentials.Hash);
    string original = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        test ? "TFS-Telegram-Test" : "TFS-Telegram", "view-0001", "f.txt");
    Check(DriveClient.CheckedPreviewPath(original, test) == original);
    foreach (string value in new[] { @"C:\some\file.pdf", original + ":stream", Path.Combine(original, "..", "..", "escape.pdf") })
    {
        try { DriveClient.CheckedPreviewPath(value, test); throw new Exception("Outside path accepted."); }
        catch (InvalidDataException) { }
    }
}
Check(DriveClient.Display("safe\u202e\n.txt") == "safe  .txt");
using var actions=new StringWriter();
using var targetClient=new DriveClient(new StringReader("""
    {"ok":true,"targets":[{"id":0,"kind":"saved","title":"Saved"},{"id":-5,"kind":"group","title":"Group"},{"id":16,"kind":"chat","title":"Private"},{"id":-6,"kind":"channel","title":"News"},{"id":19,"kind":"group","title":"Invalid"},{"id":-5,"kind":"group","title":"Duplicate"}],"recovery":[{"id":-5,"kind":"group","title":"Group"},{"id":-6,"kind":"group","title":"Read only"},{"id":4,"kind":"chat","title":"Private"}]}
    {"ok":true,"id":-5,"kind":"group","title":"Group"}
    {"ok":true,"file":{"id":9,"name":"doc.txt","size":9,"date":200}}
    {"event":"sync","relative":"док/一.txt","stage":"sending"}
    {"event":"sync","relative":"док/一.txt","stage":"sent"}
    {"ok":true,"uploaded":3,"downloaded":0,"skipped":2,"conflicts":1}
    {"ok":true,"files":[],"next":30}
    {"ok":true,"files":[],"next":null}
    {"ok":true,"path":"read"}
    {"ok":true,"path":"write"}
    {"ok":true,"id":-7,"kind":"channel","title":"Not a group"}
    {"ok":true,"id":-8,"kind":"group","title":"Photos"}
    {"ok":true,"id":-9,"kind":"private_channel","title":"Photos"}
    {"ok":true,"id":-9,"kind":"private_channel","title":"Photos"}
    {"ok":true,"id":-10,"kind":"group","title":"Wrong type"}
    {"ok":true,"state":"conflict"}
    {"ok":true,"state":"unexpected"}
    """),actions);
Check(!targetClient.DirectoryLoaded);
var targets=await targetClient.TargetsAsync();
Check(targetClient.DirectoryLoaded && targets.Count==2 && targets[1].Id==-5);
Check((await targetClient.TargetsAsync(refresh:false)).Select(t=>t.Id).SequenceEqual([0L,-5L]));
Check((await targetClient.RecoveryGroups()).Select(t=>t.Id).SequenceEqual([-5L,-6L]));
Check((await targetClient.RecoveryGroups()).Length==2 && actions.ToString().Trim().Split('\n').Length==1);
try { await targetClient.SelectAsync(16); throw new Exception("Private destination accepted"); }
catch (InvalidDataException) { }
var group=await targetClient.SelectAsync(targets[1].Id);
Check(group.Kind=="group" && group.Title=="Group");
Check((await targetClient.UploadAsync(path,group.Id)).Name=="doc.txt");
var syncEvents=new List<SyncUpdate>();
Check(await targetClient.SyncAsync(@"C:\Тест",group.Id,syncEvents.Add,true)==new SyncResult(3,0,1,2));
using(var directions=new StringWriter())
using(var sender=new DriveClient(new StringReader(string.Concat(Enumerable.Repeat(
    "{\"ok\":true,\"uploaded\":0,\"downloaded\":0,\"conflicts\":0,\"skipped\":0}\n",4))),directions))
{
    await sender.SyncAsync(@"C:\Test",0,repair:true);
    await sender.SyncAsync(@"C:\Test",0,receive:true);
    await sender.SyncAsync(@"C:\Test",group.Id,receive:true);
    await sender.SyncAsync(@"C:\Test",0,retry:["one.txt"],receive:true);
    Check(directions.ToString().Split('\n',StringSplitOptions.RemoveEmptyEntries)
        .Select(line=>JsonSerializer.Deserialize<JsonElement>(line).GetProperty("receive").GetBoolean())
        .SequenceEqual([false,true,false,false]));
    Console.WriteLine("Passed: folder direction, targeted retries and per-account Saved Messages catalog consent.");
}
using(var issueClient=new DriveClient(new StringReader("""
    {"ok":true,"uploaded":3,"downloaded":0,"conflicts":0,"skipped":1,"issues":[{"relative":"media/clip.mp4","reason":"pending"}],"revisit":["doc/новый.txt"],"deferred":["full.txt"]}
    {"ok":true,"uploaded":0,"downloaded":0,"conflicts":0,"skipped":1,"issues":[{"relative":"a","reason":"arbitrary error"}]}
    """),new StringWriter()))
{
    var partial=await issueClient.SyncAsync(@"C:\Test",group.Id);
    Check(partial.Revisit is ["doc/новый.txt"] && partial.Deferred is ["full.txt"]);
    Check(partial.Uploaded==3 && partial.Issues is [{Relative:"media/clip.mp4",Reason:"pending"}]);
    try { await issueClient.SyncAsync(@"C:\Test",group.Id); throw new Exception("Invalid issue accepted"); }
    catch(InvalidDataException) {}
}
using(var errorPipe=new StringWriter())
using(var interrupted=new DriveClient(new StringReader("""
    {"ok":false,"error":"temporary","transient":true}
    {"ok":false,"error":"permissions","transient":false}
    {"ok":true,"uploaded":0,"downloaded":0,"conflicts":0,"skipped":0}
    """),errorPipe))
{
    try { await interrupted.SyncAsync(@"C:\Test",group.Id); throw new Exception("missing network error"); }
    catch(TemporaryDriveException e) { Check(e.Message=="temporary"); }
    try { await interrupted.SyncAsync(@"C:\Test",group.Id); throw new Exception("missing permission error"); }
    catch(InvalidOperationException e) { Check(e is not TemporaryDriveException && e.Message=="permissions"); }
    Check((await interrupted.SyncAsync(@"C:\Test",group.Id)).Uploaded==0);
    Check(errorPipe.ToString().Split('\n',StringSplitOptions.RemoveEmptyEntries).Length==3);
}
using(var retryPipe=new StringWriter())
using(var retryClient=new DriveClient(new StringReader("""
    {"ok":true,"uploaded":0,"downloaded":0,"conflicts":0,"skipped":1,"busy":["docs/book.xlsx"]}
    """),retryPipe))
{
    var pending=await retryClient.SyncAsync(@"C:\Test",group.Id,retry:["docs/book.xlsx"]);
    Check(pending.Busy is ["docs/book.xlsx"]);
    var request=JsonSerializer.Deserialize<JsonElement>(retryPipe.ToString());
    Check(request.GetProperty("retry")[0].GetString()=="docs/book.xlsx" && !request.GetProperty("repair").GetBoolean());
}
Check(syncEvents.SequenceEqual(new SyncUpdate[]{new("док/一.txt","sending"),new("док/一.txt","sent")}));
Check(new SyncIssue("large.bin","size").Valid && new SyncIssue("nested.txt","path").Valid);
using var compareOut=new StringWriter();
using var comparer=new DriveClient(new StringReader("""
    {"ok":true,"entries":[{"relative":"док/一.txt","size":12,"date":123,"message":22,"state":"synced"}],"skipped":1}
    """),compareOut);
var comparison=await comparer.CompareAsync(@"C:\Тест",group.Id);
Check(comparison.Skipped==1 && comparison.Entries.Single()==new LocalEntry("док/一.txt",12,123,22,"synced"));
Check(JsonSerializer.Deserialize<JsonElement>(compareOut.ToString()).GetProperty("op").GetString()=="comparefolder");
foreach(var invalidPage in new[]{
    """{"ok":true,"files":[]}""",
    """{"ok":true,"entries":null}""",
    """{"ok":true,"entries":[null]}""",
    """{"ok":true,"entries":[{"state":"synced"}]}"""})
{
    using var invalidClient=new DriveClient(new StringReader(invalidPage),TextWriter.Null);
    try { await invalidClient.CompareAsync(@"C:\Тест",group.Id); throw new Exception("incomplete comparison reached the file list"); }
    catch(InvalidDataException) {}
}
using(var interruptedImport=new DriveClient(new StringReader(
    """{"ok":true,"files":[],"conflicts":0,"busy":null,"issues":[{"relative":"a.txt","reason":"pending"}],"retryConnection":true}"""),TextWriter.Null))
{
    var stoppedImport=await new DriveClient.CloudStore(interruptedImport,group.Id,false).Import(@"C:\Тест",["a.txt"],default,_=>{});
    Check(stoppedImport is {RetryConnection:true,Files.Count:0,Issues:[{Relative:"a.txt",Reason:"pending"}]});
}
using(var subsetOut=new StringWriter())
using(var subsetClient=new DriveClient(new StringReader("""
    {"ok":true,"entries":[{"relative":"док/一.txt","size":14,"date":124,"message":27,"state":"synced"}],"skipped":1,"lastAudit":1797959842}
    """),subsetOut))
{
    var extra=new LocalEntry("keep.txt",24,212,90,"indexed");
    comparison.Entries.AddRange([extra,new LocalEntry("removed.bin",1,100,2,"changed")]);
    string[] paths=["ДОК/一.txt","removed.bin"];
    var subset=await subsetClient.CompareAsync(@"C:\Тест",group.Id,paths:paths);
    var updated=comparison.Refresh(paths,subset);
    Check(comparison.AuditTime==null && updated.AuditTime?.ToUnixTimeSeconds()==1797959842);
    Check((updated with {LastAudit=long.MaxValue}).AuditTime==null);
    Check(updated.Entries.Count==2 && updated.Entries.Contains(extra) && updated.Entries.Single(e=>e.Message==27).Size==14);
    Check(JsonSerializer.Deserialize<JsonElement>(subsetOut.ToString()).GetProperty("paths").GetArrayLength()==2);
    try { comparison.Refresh(paths,new([extra],0)); throw new Exception("unrelated file accepted"); }
    catch(InvalidDataException) {}
    try { comparison.Refresh(paths,new([..subset.Entries,..subset.Entries],0)); throw new Exception("duplicate row accepted"); }
    catch(InvalidDataException) {}
}
var hits=await targetClient.ListAsync(null,group.Id,"план 版本");
Check(hits.Next==30);
Check((await targetClient.ListAsync(hits.Next,group.Id,"план 版本")).Next==null);
Check(await targetClient.OpenAsync(9,group.Id)=="read");
Check(await targetClient.SaveAsync(9,@"C:\Тест",group.Id)=="write");
var requests=actions.ToString().Split('\n',StringSplitOptions.RemoveEmptyEntries)
    .Select(x=>JsonSerializer.Deserialize<JsonElement>(x)).ToArray();
Check(requests.Skip(1).All(x=>x.GetProperty("chat").GetInt64()==-5));
Check(requests[3].GetProperty("repair").GetBoolean());
Check(requests[3].GetProperty("folder").GetString()==@"C:\Тест");
Check(requests[4].GetProperty("query").GetString()=="план 版本" &&
    requests[5].GetProperty("query").GetString()=="план 版本" && requests[5].GetProperty("before").GetInt64()==30);
try { await targetClient.SelectAsync(-7); throw new Exception("Unverified channel accepted"); }
catch (InvalidDataException) { }
Check(!Target.ValidTitle(" ") && !Target.ValidTitle("no\u202e") && !Target.ValidTitle("a\u200b") &&
    Target.ValidTitle(new string('x',128)) && !Target.ValidTitle(new string('x',129)));
Check((await targetClient.CreateChatAsync(" Photos ",false)).Id==-8);
var channel=await targetClient.CreateChatAsync("Photos",true);
Check(channel.Id==-9 && channel.Kind=="private_channel" && await targetClient.SelectAsync(-9)==channel);
Check((await targetClient.RecoveryGroups()).First()==channel);
Check((await targetClient.TargetsAsync(refresh:false)).Select(t=>t.Id).SequenceEqual([0L,-5L,-8L,-9L]));
try { await targetClient.CreateChatAsync("Wrong type",true); throw new Exception("Wrong destination created"); }
catch(InvalidDataException) { }
Check(await targetClient.FolderStatusAsync(@"C:\Work\Photos",-9)=="conflict");
try { await targetClient.FolderStatusAsync(@"C:\Work\Photos",-9); throw new Exception("Unknown state accepted"); }
catch(InvalidDataException) { }
var creation=actions.ToString().Split('\n',StringSplitOptions.RemoveEmptyEntries)
    .Select(x=>JsonSerializer.Deserialize<JsonElement>(x)).Where(x=>x.GetProperty("op").GetString()=="createchat").ToArray();
Check(creation.Length==3 && creation[0].GetProperty("title").GetString()=="Photos" &&
    !creation[0].GetProperty("channel").GetBoolean() && creation[1].GetProperty("channel").GetBoolean() &&
    creation.All(x=>x.EnumerateObject().Count()==3));
Check(!session.Premium);
using var operations = new StringWriter();
using var backups = new DriveClient(new StringReader("""
    {"ok":true,"account":42,"limit":3990000000,"premium":true}
    {"ok":true,"files":2,"bytes":8594128935,"skipped":1,"exclusions":[{"path":".notes","directory":true,"reason":"service"}],"limit":3990000000,"premium":true,"maxParts":3,"premiumParts":3,"token":"0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"}
    {"event":"backup","stage":"pack","files":0,"bytes":0,"parts":0}
    {"event":"backup","stage":"upload","files":2,"bytes":8594128935,"parts":3}
    {"event":"backup","stage":"verify","files":2,"bytes":8594128935,"parts":3}
    {"ok":true,"verified":true,"files":2,"bytes":8594128935,"parts":3,"skipped":1,"stored":8200000300,"catalog":"Backup-demo.tfsbackup"}
    {"event":"backup","stage":"download","files":0,"bytes":0,"parts":0}
    {"event":"backup","stage":"restore","files":1,"bytes":8589934592,"parts":3}
    {"ok":true,"files":2,"bytes":8594128935,"parts":3,"skipped":1,"stored":8200000300,"catalog":"Backup-demo.tfsbackup"}
    {"ok":false,"error":"Ключ не подходит или каталог повреждён."}
    """),operations);
var premium = await backups.LoginAsync(_=>throw new Exception(),()=>throw new Exception());
Check(premium.Premium && premium.Limit == 3990000000);
const string folderPath = @"C:\Test";
const string keyPath = @"C:\Keys\backup.tfskey";
var plan = await backups.PlanBackupAsync(folderPath, -9);
Check(plan.Exclusions is [{Path:".notes",Directory:true,Reason:"service"}]);
Check(plan.Bytes == 8594128935 && plan.Limit == premium.Limit);
Check(plan.Premium && plan.MaxParts==3 && !plan.ComparePremium);
using(var ordinary=new DriveClient(new StringReader("""
    {"ok":true,"files":2,"bytes":8594128935,"skipped":0,"sqlite":["active.db"],"limit":1990000000,"premium":false,"maxParts":5,"premiumParts":3,"premiumLimit":3990000000,"token":"0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"}
    """),new StringWriter()))
{
    var free=await ordinary.PlanBackupAsync(folderPath,0,true);
    Check(free.Sqlite is ["active.db"]);
    Check(free.ComparePremium && free.MaxParts==5 && free.PremiumParts==3);
    Check(!(free with {PremiumLimit=0}).ComparePremium);
    Check(!(free with {MaxParts=1,PremiumParts=1}).ComparePremium);
    Check(!(free with {Premium=true}).ComparePremium);
}
var updates = new List<BackupProgress>();
var snapshot = await backups.BackupAsync(folderPath,keyPath,-9,plan.Token,updates.Add,verify:true,preSkipped:1);
Check(snapshot.Verified==true);
var restored = await backups.RestoreBackupAsync(101,keyPath,@"C:\New",-9,updates.Add);
foreach(bool approve in new[]{false,true})
{
    var pipe=new StringWriter();
    var receipt=new string('b',64);
    var test=new DriveClient(new StringReader(JsonSerializer.Serialize(new{ok=true,restricted=new[]{"sample.xll"},token=receipt})+"\n"+
        JsonSerializer.Serialize(new{ok=true,files=1,bytes=11,parts=1,skipped=0,catalog="test.tfsbackup",declined=approve?0:1})+"\n"),pipe);
    var reply=await test.RestoreBackupAsync(101,keyPath,@"C:\New",-9,_=>{},confirm:paths=>
    {
        Check(paths.SequenceEqual(["sample.xll"]));
        return Task.FromResult(approve);
    });
    Check(reply.Declined==(approve?0:1));
    var decision=JsonSerializer.Deserialize<JsonElement>(pipe.ToString().Trim().Split('\n').Last()).GetProperty("decision");
    Check(decision.GetProperty("token").GetString()==receipt && decision.GetProperty("allow").GetBoolean()==approve);
}
Check(snapshot == restored with {Verified=true} && restored.Verified==null && snapshot.Stored==8200000300 && restored.Parts == 3 && restored.Bytes == plan.Bytes);
using(var partial=new DriveClient(new StringReader("""
    {"ok":true,"files":1,"bytes":42,"parts":1,"skipped":2,"busy":["data/test.db"],"catalog":"Backup-demo.tfsbackup"}
    {"ok":true,"files":1,"bytes":42,"parts":1,"skipped":0,"busy":["data/test.db"],"catalog":"Backup-demo.tfsbackup"}
    """),new StringWriter()))
{
    var report=await partial.BackupAsync(folderPath,keyPath,-9,plan.Token,_=>{});
    Check(report is {Skipped:2,Busy:["data/test.db"]});
    try { await partial.BackupAsync(folderPath,keyPath,-9,plan.Token,_=>{}); throw new Exception(); }
    catch(InvalidDataException) {}
}
Check(updates.Select(p=>p.Stage).SequenceEqual(["pack","upload","verify","download","restore"]));
Check(updates.Last().Bytes == 8589934592);
try { await backups.RestoreBackupAsync(101,keyPath,@"C:\New",-9,updates.Add); throw new Exception(); }
catch (InvalidOperationException ex) when (ex.Message.StartsWith("Ключ")) { }
var ops=operations.ToString().Split('\n',StringSplitOptions.RemoveEmptyEntries)
    .Select(x=>JsonSerializer.Deserialize<JsonElement>(x)).ToArray();
Check(ops.Select(x=>x.GetProperty("op").GetString()).SequenceEqual(["login","backupplan","backup","restorebackup","restorebackup"]));
Check(ops.Skip(1).All(x=>x.GetProperty("chat").GetInt64()==-9));
Check(ops[2].GetProperty("verify").GetBoolean() && ops[2].GetProperty("pre_skipped").GetInt32()==1);
Check(ops[2].GetProperty("token").GetString()==plan.Token && ops[2].GetProperty("key").GetString()==keyPath);
Check(ops[3].GetProperty("dest").GetString()==@"C:\New" && ops[3].GetProperty("id").GetInt64()==101);
Console.WriteLine("Passed: backup plan, account tier, 64-bit progress, confirmation, restore.");
Console.WriteLine("Passed: destinations, explicit chat identity, folder sync results.");
Console.WriteLine("Passed: offline drive protocol, QR renewal, repeated 2FA, paging, upload, open, save, logout, preview containment.");

Check(!ops[2].TryGetProperty("passphrase",out _));
using var cloudWriter = new StringWriter();
using var cloud = new DriveClient(new StringReader("""
    {"ok":true,"targets":[{"id":-5,"kind":"group","title":"Group"}],"checked":[-5,-8],"partial":true,"recent":[{"chat":-5,"files":[{"id":101,"name":"Backup-test.tfsbackup","size":50,"date":1,"mine":true,"key_mode":"saved"}]}]}
    {"ok":true,"file":{"id":101,"name":"Backup-test.tfsbackup","size":50,"date":1,"mine":true,"key_mode":"saved"}}
    {"ok":true,"file":{"id":102,"name":"foreign.txt","size":50,"date":1,"mine":false}}
    {"ok":true,"files":1,"bytes":42,"parts":1,"skipped":0,"catalog":"Backup-new.tfsbackup","file":{"id":103,"name":"Backup-new.tfsbackup","size":42,"date":1,"mine":true,"key_mode":"chat"}}
    {"ok":true,"files":1,"bytes":42,"parts":1,"skipped":0,"catalog":"Backup-test.tfsbackup"}
    """), cloudWriter);
var history = await cloud.UsedChatsAsync([-6]);
Check(history.Partial && history.Checked.SequenceEqual([-5L,-8L]) && history.Targets.Single() == group);
var listed = history.Recent.Single().Files.Single();
Check(listed is { KeyMode:"saved", IsBackup:true, Visible:true, Mine:true } && await cloud.LocateAsync(-5,101)==listed);
try { await cloud.LocateAsync(-5,102); throw new Exception(); } catch (InvalidDataException) {}
const string sample = "test-fixture-only";
foreach (var (key,mode,phrase) in new[] { (keyPath,"saved",sample),("","chat","short"),("","other",sample),(keyPath,"local",sample) })
{
    try { await cloud.BackupAsync(folderPath,key,-5,plan.Token,updates.Add,mode,phrase); throw new Exception(); }
    catch (InvalidDataException) {}
}
var created = await cloud.BackupAsync(folderPath,"",-5,plan.Token,updates.Add,"chat",sample);
Check(created.File is { KeyMode:"chat", Id:103 });
Check((await cloud.RestoreBackupAsync(101,"",@"C:\New",-5,updates.Add,listed.KeyMode,sample)).Files == 1);
var commands=cloudWriter.ToString().Split('\n',StringSplitOptions.RemoveEmptyEntries)
    .Select(x=>JsonSerializer.Deserialize<JsonElement>(x)).ToArray();
Check(commands.Length==5 && commands[0].GetProperty("skip")[0].GetInt64()==-6);
Check(commands.Skip(3).All(c=>c.GetProperty("key").GetString()=="" && c.GetProperty("passphrase").GetString()==sample));
Check(commands[3].GetProperty("key_mode").GetString()=="chat" && commands[4].GetProperty("key_mode").GetString()=="saved");

var temp = Directory.CreateTempSubdirectory("tfs-links-");
try
{
    var root = temp.FullName;
    var scope = DriveLink.Scope(42,false);
    var dir = Directory.CreateDirectory(Path.Combine(root,"Group")).FullName;
    var original=Path.Combine(dir,"Test.pdf.tfslink");
    File.WriteAllText(original,JsonSerializer.Serialize(new DriveLink(scope,-5,102)));
    var link=DriveLink.Read(root,original);
    Check(link.Message==102 && link.Allowed(42,false) && !link.Allowed(42,true) && !link.Allowed(43,false) && link.Chat==-5);
    Check(DriveLink.SafeDocument("Test.pdf") && DriveLink.SafeDocument("Test.zip"));
    foreach(var name in new[]{"desktop.ini","bad.tfslink","bad.cmd","CON.txt","../outside","bad.lnk","bad.tfsbackup","bad.wsf","bad\u202Etxt.exe"})
        Check(!DriveLink.SafeDocument(name));
    try { DriveLink.Read(root,Path.Combine(root,"..","outside.tfslink")); throw new Exception(); }
    catch (InvalidDataException) {}
}
finally { temp.Delete(true); }
Console.WriteLine("Passed: cloud key requests, discovery, account-scoped Explorer links, filtering and collisions.");

using var cloudLines=new StringWriter();
using var protocol=new DriveClient(new StringReader("""
    {"ok":true,"next":30,"files":[{"id":42,"root":42,"parent":0,"version":"x","name":"doc.txt","size":20,"date":11,"mine":true,"digest":""}]}
    {"ok":false,"error":"cloud-read"}
    {"ok":false,"error":"cloud-check"}
    {"ok":false,"error":"cloud-write"}
    {"ok":true}
    """),cloudLines);
var attention=new TransferQueue().Enqueue(0,"Saved","Backup",job=>
{
    job.Warning="unverified";
    return Task.CompletedTask;
});
Check(attention is { State: TransferState.Warning,Detail:"unverified",Active:false,Percent:null });
var issue=new SyncIssue("folder/name.txt","pending",new string('a',64));
var otherIssue=new SyncIssue("busy.txt","read");
var deliveryResult=new SyncResult(2,1,1,2,Issues:[issue,otherIssue],Unconfirmed:true);
var done=deliveryResult.WithRetry(issue,new(1,0,0,0));
Check(done is {Uploaded:3,Downloaded:1,Conflicts:1,Skipped:1,Unconfirmed:false} && done.Issues!.SequenceEqual([otherIssue]));
Check(deliveryResult.WithRetry(issue,new(0,0,0,1,Busy:["folder/name.txt"])).Unconfirmed);
Check(deliveryResult.WithRetry(issue,new(0,0,1,0)).Unconfirmed);
var otherPending=issue with {Relative="folder/other.txt"};
var multiple=deliveryResult with {Issues=[issue,otherPending]};
Check(multiple.WithRetry(issue,new(1,0,0,0)) is {Unconfirmed:true,Skipped:1,Issues:[var left]} && left==otherPending);
Check(CloudFolder.NextDelay(0)==30 && CloudFolder.NextDelay(30)==60 && CloudFolder.NextDelay(60)==300 &&
    CloudFolder.NextDelay(300)==900 && CloudFolder.NextDelay(900)==900);
Check(issue is {Valid:true,Choice.Valid:true} && !(issue with {Reason="read"}).Valid && !(issue with {Ticket="bad"}).Valid);
using(var deliveryCommands=new StringWriter())
using(var retryClient=new DriveClient(new StringReader("{\"ok\":true,\"uploaded\":1}\n"),deliveryCommands))
{
    Check((await retryClient.SyncAsync(@"D:\Проекты",-7,repair:true,resend:issue.Choice)).Uploaded==1);
    var sendRequest=JsonSerializer.Deserialize<JsonElement>(deliveryCommands.ToString());
    Check(!sendRequest.GetProperty("receive").GetBoolean() && sendRequest.GetProperty("repair").GetBoolean() &&
        sendRequest.GetProperty("resend").GetProperty("relative").GetString()==issue.Relative &&
        sendRequest.GetProperty("resend").GetProperty("ticket").GetString()==issue.Ticket);
    try { await retryClient.SyncAsync(@"D:\Проекты",-7,resend:issue.Choice); throw new Exception("automatic resend"); }
    catch(InvalidDataException){}
}
Console.WriteLine("Passed: manual receipt retry binds a single path, keeps sibling warnings and backs off repeated lookups.");
var observed=new TransferQueue();
protocol.ObserveProvider=(chat,name,_,_)=>Task.FromResult(observed.Observe(chat,"Group",name));
var remote=new DriveClient.CloudStore(protocol,-4,false);
var listing=await remote.List(null);
var firstDoc=listing.Files.Single();
Check(listing.Next==30 && firstDoc.Valid);
foreach(bool verify in new[]{false,true})
{
    try { await remote.Read(firstDoc,_=>throw new Exception(),default,verify); throw new Exception(); }
    catch(InvalidOperationException ex) when(ex.Message=="cloud-"+(verify?"check":"read")){}
}
try { await remote.Write(firstDoc,_=>throw new Exception(),default); throw new Exception(); }
catch(InvalidOperationException ex) when(ex.Message=="cloud-write"){}
try { await remote.Read(firstDoc,_=>Task.CompletedTask,default); throw new Exception(); }
catch(KeyNotFoundException) {}
Check(observed.Jobs.Count==4 && observed.Jobs.All(j=>j.State==TransferState.Failed) && TransferJob.Current.Value==null);
var sentCloud=cloudLines.ToString().Split('\n',StringSplitOptions.RemoveEmptyEntries)
    .Select(x=>JsonSerializer.Deserialize<JsonElement>(x)).ToArray();
Check(sentCloud.Select(x=>x.GetProperty("op").GetString()).SequenceEqual(["cloudlist","cloudget","cloudget","cloudstage","cloudget"]));
Check(sentCloud.All(x=>x.GetProperty("chat").GetInt64()==-4));
Check(!sentCloud[1].GetProperty("fresh").GetBoolean() && sentCloud[2].GetProperty("fresh").GetBoolean());
Check(sentCloud.Skip(1).All(x=>x.GetProperty("id").GetInt64()==42 && x.GetProperty("version").GetString()=="x"));
// A well-formed lease still needs release if its filename is unexpected.
var wrongLease=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
    "TFS-Telegram","cloud-test","other.txt");
using var leaseLog=new StringWriter();
using var badLease=new DriveClient(new StringReader(JsonSerializer.Serialize(new{ok=true,path=wrongLease})+
    "\n{\"ok\":true}\n"),leaseLog);
badLease.ObserveProvider=protocol.ObserveProvider;
try { await new DriveClient.CloudStore(badLease,-4,false).Read(firstDoc,_=>throw new Exception(),default); throw new Exception(); }
catch(InvalidDataException){}
Check(leaseLog.ToString().Contains("\"op\":\"cloudrelease\"") && observed.Jobs.Last().State==TransferState.Failed);
Console.WriteLine("Passed: cloud document version binding, lease cleanup and strict read-back mode.");


using var importLines = new StringWriter();
using var importClient = new DriveClient(new StringReader("""
    {"event":"sync","relative":"Windows 11/Документы/read me.txt","stage":"sending"}
    {"event":"sync","relative":"Windows 11/Документы/read me.txt","stage":"sent"}
    {"ok":true,"files":[{"relative":"Windows 11/Документы/read me.txt","doc":{"id":42,"root":42,"parent":0,"version":"x","name":"read me.txt","size":20,"date":11,"mine":true,"digest":""}}],"conflicts":0}
    {"ok":true,"next":null,"files":[{"id":42,"name":"read me.txt","size":20,"date":11,"tree":"Test/Windows 11/Документы/read me.txt"}]}
    """),importLines);
var importStore = new DriveClient.CloudStore(importClient,-4,false);
var stages = new List<SyncUpdate>();
var imported = await importStore.Import(@"C:\Test",["Windows 11/Документы/read me.txt"],default,stages.Add);
Check(imported.Files.Single().Doc.Valid && stages.Count==2 && stages.All(s=>s.Relative==imported.Files.Single().Relative));
var shown=(await importClient.ListAsync(null,-4)).Files.Single();
Check(shown.FolderLabel==@"Test\Windows 11\Документы" && shown.DisplayName=="read me.txt");
Console.WriteLine("Passed: nested upload stages, response framing, and folder label.");


using var treeLines=new StringWriter();
using var treeClient=new DriveClient(new StringReader("""
    {"ok":true,"next":42,"files":[]}
    {"ok":true,"next":null,"files":[{"author":8,"id":18,"root":18,"parent":0,"tree":"Test/sub/file.txt","size":5,"name":"file.txt","date":1000,"token":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","digest":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"}]}
    """),treeLines);
var treePage=await treeClient.ReadTrees(-4,_=>{});
Check(treePage.Single().Files.Single().Tree=="Test/sub/file.txt");
var pageRequests=treeLines.ToString().Split('\n',StringSplitOptions.RemoveEmptyEntries).Select(l=>JsonSerializer.Deserialize<JsonElement>(l)).ToList();
Check(pageRequests.Count==2 && pageRequests[1].GetProperty("before").GetInt64()==42 && pageRequests.All(r=>r.GetProperty("op").GetString()=="treepage" && r.GetProperty("chat").GetInt64()==-4 && r.GetProperty("include_restricted").GetBoolean()));
var risk=treePage.Single().Files.Single() with {Tree="Test/setup.AppX",Name="setup.AppX"};
using var readLog=new StringWriter();
using var readClient=new DriveClient(new StringReader("""{"ok":false,"error":"expected"}"""),readLog);
string treeDestination=Path.GetFullPath("tree-destination");
try { await readClient.ReadTreeFile(-4,risk,_=>Task.CompletedTask,default,treeDestination,false); throw new Exception("unapproved download"); }
catch(InvalidDataException) {}
Check(readLog.ToString().Length==0);
try { await readClient.ReadTreeFile(-4,risk,_=>Task.CompletedTask,default,treeDestination,true); throw new Exception(); }
catch(InvalidOperationException ex) when(ex.Message=="expected") {}
Check(JsonSerializer.Deserialize<JsonElement>(readLog.ToString()).GetProperty("allow_restricted").GetBoolean());
Check(JsonSerializer.Deserialize<JsonElement>(readLog.ToString()).GetProperty("folder").GetString()==treeDestination);
Console.WriteLine("Passed: recover across empty history pages with an independent destination.");
await RecoveryTest.Run();
await BackupRestoreTest.Run();
await TopicRemovalTest.Run();
#if WINDOWS
ExplorerTest.Run();
#endif


await QueueTests.Run();

internal static class QueueTests
{
    private sealed class DelayedReply : TextReader
    {
        internal readonly TaskCompletionSource<string?> Reply=new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int step;
        public override Task<string?> ReadLineAsync()=>++step switch
        {
            1=>Task.FromResult<string?>("""{"event":"transfer","bytes":50,"total":200,"sending":false}"""),
            2=>Reply.Task,
            3=>Task.FromResult<string?>("""{"ok":true,"file":{"id":12,"name":"b.txt","size":9,"date":22}}"""),
            _=>throw new InvalidDataException()
        };
    }

    internal static async Task Run()
    {
        var child=new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!)
        {
            RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,
            UseShellExecute=false,CreateNoWindow=true
        };
        if(Path.GetFileNameWithoutExtension(child.FileName).Equals("dotnet",StringComparison.OrdinalIgnoreCase))
            child.ArgumentList.Add(typeof(QueueTests).Assembly.Location);
        child.ArgumentList.Add("--stalled-fixture");
        using(var process=System.Diagnostics.Process.Start(child)!)
        using(var adapter=new DriveClient(process,new EventWaitHandle(false,EventResetMode.ManualReset)))
        {
            if(await process.StandardOutput.ReadLineAsync()!="ready") throw new Exception("Stalled fixture");
            await adapter.ShutdownAsync(100).WaitAsync(TimeSpan.FromSeconds(5));
            if(!process.HasExited) throw new Exception("Orphaned adapter");
        }

        var offlineReads=new TransferQueue();
        offlineReads.SetAvailability(false,true);
        static async Task FailsOffline(Task<TransferJob> read)
        {
            try { await read.WaitAsync(TimeSpan.FromSeconds(2)); throw new Exception("Offline placeholder read passed"); }
            catch(InvalidOperationException e) when(e.Message=="Нет подключения к Telegram") {}
        }
        await FailsOffline(offlineReads.AdmitProvider(1,"","",default,reading:true));
        offlineReads.SetAvailability(true,true);
        var reading=offlineReads.AdmitProvider(1,"","",default,reading:true);
        if(reading.IsCompleted) throw new Exception("Explicit pause lost");
        offlineReads.SetAvailability(false,true);
        await FailsOffline(reading);
        if(offlineReads.Waiting!=0 || offlineReads.Jobs.Any(j=>j.Active)) throw new Exception("Offline read left a queued provider");
        offlineReads.SetAvailability(false,false);
        var online=await offlineReads.AdmitProvider(1,"","",default,reading:true);
        online.Finish(TransferState.Succeeded);
        Console.WriteLine("Passed: offline reads fail promptly, a pause stays explicit and reconnect allows a new read.");
        var suspended=new TransferQueue();
        int starts=0;
        suspended.SetAvailability(true,false);
        using var cancelledRead=new CancellationTokenSource();
        var read=suspended.AdmitProvider(1,"","",cancelledRead.Token);
        cancelledRead.Cancel();
        try { await read; throw new Exception("Read passed pause"); }
        catch(OperationCanceledException) {}
        var provider=suspended.AdmitProvider(1,"","",default);
        var held=suspended.Enqueue(1,"","",_=>{starts++;return Task.CompletedTask;});
        suspended.SetAvailability(true,true);
        suspended.SetAvailability(true,false);
        suspended.SetAvailability(false,true);
        if(starts!=0 || suspended.Waiting!=2 || provider.IsCompleted) throw new Exception("Pause lost on reconnect");
        suspended.SetAvailability(false,false);
        suspended.SetAvailability(false,false);
        var admitted=await provider.WaitAsync(TimeSpan.FromSeconds(2));
        if(admitted.State!=TransferState.Running) throw new Exception("Provider did not resume");
        admitted.Finish(TransferState.Succeeded);
        if(starts!=1 || held.State!=TransferState.Succeeded) throw new Exception("Duplicate resume");
        suspended.SetAvailability(true,false);
        var pending=suspended.Enqueue(1,"","",_=>throw new Exception());
        suspended.Stop();
        suspended.SetAvailability(false,false);
        if(pending.State!=TransferState.Cancelled || suspended.Active) throw new Exception("Shutdown started queued work");

        var queue=new TransferQueue();
        using var signal=new EventWaitHandle(false,EventResetMode.ManualReset);
        var pipe=new DelayedReply();
        using var log=new StringWriter();
        using var owner=new DriveClient(pipe,log,signal);
        var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first=queue.Enqueue(-5,"A","a.txt",async job=>await owner.OpenAsync(11,job.Chat));
        var skipped=queue.Enqueue(-5,"A","skip",job=>throw new Exception("Never start"));
        var next=queue.Enqueue(0,"Saved","b.txt",async job=>
        {
            if(signal.WaitOne(0)) throw new Exception("Cancellation leaked into next transfer");
            if((await owner.UploadAsync("b.txt",job.Chat)).Id!=12) throw new Exception();
        });
        queue.Changed+=()=>{if(!queue.Active) done.TrySetResult();};
        if(first.Percent!=25 || TransferJob.Current.Value!=null || next.State!=TransferState.Queued) throw new Exception("Invalid initial state");
        queue.Cancel(skipped);
        if(signal.WaitOne(0)) throw new Exception("Queued cancel signalled active request");
        queue.Cancel(first);
        if(!signal.WaitOne(0) || first.State!=TransferState.Cancelling || log.ToString().Trim().Contains('\n')) throw new Exception("Did not drain cancelled command");
        pipe.Reply.SetResult("""{"ok":false,"cancelled":true,"error":"cancelled"}""");
        await done.Task.WaitAsync(TimeSpan.FromSeconds(4));
        var requests=log.ToString().Split('\n',StringSplitOptions.RemoveEmptyEntries).Select(l=>JsonSerializer.Deserialize<JsonElement>(l)).ToList();
        if(first.State!=TransferState.Cancelled || skipped.State!=TransferState.Cancelled ||
            next.State!=TransferState.Succeeded || requests.Count!=2 || requests[0].GetProperty("chat").GetInt64()!=-5 ||
            requests[1].GetProperty("chat").GetInt64()!=0 || signal.WaitOne(0)) throw new Exception("Wrong destination or leaked cancellation");
        var handoff=queue.Observe(-5,"A","download");
        handoff.Report("received",100);
        if(handoff.Percent!=99 || !handoff.Active) throw new Exception("Premature completion");
        handoff.Finish(TransferState.Succeeded);
        if(handoff.Percent!=100 || handoff.Active) throw new Exception("Missing completion");
        var late=queue.Enqueue(-5,"A","committed",job=>{queue.Cancel(job);return Task.CompletedTask;});
        if(late.State!=TransferState.Succeeded) throw new Exception("Late cancel masked a committed send");
        for(int i=0;i<35;i++) queue.Enqueue(-5,"A","history",_=>Task.CompletedTask);
        if(queue.Jobs.Count!=30) throw new Exception("Unbounded history");
        queue.ClearFinished();
        if(queue.Jobs.Count!=0) throw new Exception("Uncleared transfer history");
        Console.WriteLine("Passed: transfer queue, 25% progress, FIFO, chat isolation, pending and active cancel, signal reset and late commit.");
    }
}
