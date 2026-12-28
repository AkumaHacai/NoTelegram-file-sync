#if WINDOWS
using Microsoft.Win32;
using System.IO.Pipes;
using System.Security.Principal;
using TfsDesktop;

internal static class ExplorerTest
{
    private static void Check(bool success,string context)
    {
        if(!success) throw new InvalidDataException("Explorer: "+context);
    }

    private static void Commands()
    {
        const string app=@"C:\Program Files\NoTFS\TfsDesktop.exe";
        const string path=@"D:\Моя папка\A & B (1)";
        foreach(var action in new[]{ExplorerRequest.Sync,ExplorerRequest.Backup,ExplorerRequest.Upload,ExplorerRequest.Legacy,ExplorerRequest.Folder})
        {
            var request=ExplorerRequest.FromArgs([app,action,path]);
            Check(request.Action==action && request.Path==path && ExplorerRequest.Decode(request.Encode())==request,
                "command or IPC lost the action");
        }
        Check(ExplorerRequest.Decode(path)==new ExplorerRequest(ExplorerRequest.Legacy,path),"old registrations");
        Check(ExplorerRequest.FromArgs([app,ExplorerRequest.Choose])==ExplorerRequest.Decode(ExplorerRequest.Choose),"desktop picker");
        Check(ExplorerRequest.FromArgs([app,ExplorerRequest.Browse,path])==ExplorerRequest.Show,"browse only existing link type");
        Check(ExplorerRequest.FromArgs([app,ExplorerRequest.Browse,path+".tfslink"]).Action==ExplorerRequest.Browse,"legacy document");
        Check(ExplorerRequest.FromArgs([app,ExplorerRequest.Backup,path,"extra"])==ExplorerRequest.Show,"extra arguments");
        foreach(var value in new[]{@"C:\",@"\\host\share",@".\data",@"C:\data:ads",@"C:\x\..\folder",@"C:\x|bad",
            @"C:\foo.",@"C:\bad\ ",path+"\nmore",path+"\0data",path+"\""})
        {
            Check(ExplorerRequest.FromArgs([app,ExplorerRequest.Backup,value])==ExplorerRequest.Show &&
                ExplorerRequest.Decode(ExplorerRequest.Sync+"|"+value)==null,"unsafe path "+value);
        }
        Check(ExplorerRequest.Decode("--delete|"+path)==null,"arbitrary shell command");
        Check(ExplorerIntegration.Command(app,"Directory")==$"\"{app}\" --sync-folder \"%1\"" &&
              ExplorerIntegration.Command(app,@"Directory\Background")==$"\"{app}\" --folder-actions \"%V\"" &&
              ExplorerIntegration.Command(app,"*")==$"\"{app}\" --send-file \"%1\"" &&
              ExplorerIntegration.Command(app,"DesktopBackground")==$"\"{app}\" --choose-folder","verb quoting");
        Console.WriteLine("Passed: Explorer verbs, unambiguous backup activation, legacy IPC and invalid paths.");
    }

    private static void Forwarding()
    {
        // Never address the user's running application. Keep mutex ownership
        // on this thread while a second instance connects from a new thread.
        var channel=Guid.NewGuid();
        var inbox=System.Threading.Channels.Channel.CreateUnbounded<ExplorerRequest>();
        Task listener;
        using(var primary=new Activation(channel))
        {
            Check(!primary.Forward(ExplorerRequest.Show),"isolated first instance");
            listener=primary.Listen(request=>inbox.Writer.TryWrite(request));
            Task.Factory.StartNew(()=>
            {
                using(var login=new Activation(channel))
                    Check(login.Forward(ExplorerRequest.Show,signIn:true),"duplicate sign-in launch");
                const string folder=@"D:\2026\Проект 你好";
                foreach(var request in new ExplorerRequest[]{ExplorerRequest.Show,new(ExplorerRequest.Choose,""),
                    new(ExplorerRequest.Backup,folder),new(ExplorerRequest.Upload,folder+@"\данные.txt"),
                    new(ExplorerRequest.Folder,folder),new(ExplorerRequest.Sync,folder),
                    new(ExplorerRequest.Browse,folder+@"\old.tfslink"),new(ExplorerRequest.Legacy,folder)})
                {
                    using var next=new Activation(channel);
                    Check(next.Forward(request),"second instance did not forward");
                    var received=inbox.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                    Check(received==request,"wrong action delivered to running window");
                }
                primary.BeginShutdown();
                using var exiting=new Activation(channel);
                bool refused=false;
                try { exiting.Forward(new(ExplorerRequest.Sync,folder)); }
                catch(ActivationException failure) { refused=failure.Message==ActivationException.Closing; }
                Check(refused && !inbox.Reader.TryRead(out _),"Explorer request silently dropped during shutdown");
                Check(exiting.Forward(ExplorerRequest.Show,signIn:true),"duplicate sign-in during shutdown");
            },CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default).GetAwaiter().GetResult();
        }
        listener.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        Console.WriteLine("Passed: eight single-instance Explorer activations on an isolated local pipe.");
    }

    private static void AnotherSession()
    {
        // Simulate an owner with the same SID but no mutex in our Windows session.
        // An older preview also exposed a pipe without a session number.
        var channel=Guid.NewGuid();
        using var user=WindowsIdentity.GetCurrent();
        var name=$"TFS-{user.User?.Value}-offline-{channel:N}";
        using var owner=new Mutex(true,@"Global\"+name);
        using var inbox=new NamedPipeServerStream(name,PipeDirection.In,1,
            PipeTransmissionMode.Byte,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
        using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(6));
        async Task<bool> ReadPipe()
        {
            try { await inbox.WaitForConnectionAsync(stop.Token); }
            catch(OperationCanceledException) { return false; }
            using var reader=new StreamReader(inbox);
            await reader.ReadToEndAsync(stop.Token);
            return true;
        }
        var connected=ReadPipe();
        try
        {
            bool rejected=Task.Factory.StartNew(()=>
            {
                using var second=new Activation(channel);
                try { second.Forward(new(ExplorerRequest.Sync,@"D:\private")); }
                catch(ActivationException failure) { return failure.Message==ActivationException.OtherSession; }
                return false;
            },CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default).GetAwaiter().GetResult();
            stop.Cancel();
            Check(rejected && !connected.GetAwaiter().GetResult(),"path sent to a different Windows session");
        }
        finally { owner.ReleaseMutex(); }
        Console.WriteLine("Passed: no Explorer path forwarded across Windows sessions.");
    }

    private static void Registration(string temp)
    {
        // Only a private volatile test tree, never the real Classes or Explorer keys.
        string sandbox=@"Software\NoTFS-OfflineTest-"+Guid.NewGuid().ToString("N");
        using var taken=Registry.CurrentUser.OpenSubKey(sandbox);
        Check(taken==null,"temporary registry collision");
        try
        {
            using var user=Registry.CurrentUser.CreateSubKey(sandbox,true,RegistryOptions.Volatile);
            var startup=new StartupOptions(user,@"C:\Program Files\NoTFS\TfsDesktop.exe",RegistryOptions.Volatile);
            Check(!startup.SignIn && !startup.Background,"opt-in defaults");
            startup.Save(true,false);
            Check(startup.SignIn && !startup.Background,"startup only");
            startup.Save(true,true);
            Check(startup.SignIn && startup.Background,"both options");
            startup.Save(false,true);
            Check(!startup.SignIn && startup.Background,"background only");
            startup.Save(false,false);
            Check(!startup.SignIn && !startup.Background,"disable both");
            object? Read(string key,string? name=null)
            {
                using var item=user.OpenSubKey(key);
                return item?.GetValue(name,null,RegistryValueOptions.DoNotExpandEnvironmentNames);
            }
            void Put(string key,string? name,object value)
            {
                using var item=user.CreateSubKey(key,true,RegistryOptions.Volatile);
                item.SetValue(name,value);
            }
            string home=Path.Combine(temp,"NoTFS root");
            string exe=Path.Combine(temp,"TfsDesktop.exe"),icon=Path.Combine(temp,"app.ico");
            File.WriteAllText(exe,"fixture");
            File.WriteAllText(icon,"fixture");
            var editor=new ExplorerRegistration(user,exe,icon,home,temp,x=>x,RegistryOptions.Volatile);
            string dir=ExplorerRegistration.Verb("Directory"),file=ExplorerRegistration.Verb("*");
            string cls=ExplorerRegistration.ClassKey,ns=ExplorerRegistration.NamespaceKey;
            string bag=cls+@"\Instance\InitPropertyBag";
            Check(editor.ReadOptions()==null && !editor.Pinned,"fresh profile");
            Put(dir,"TfsOwner",ExplorerRegistration.ClassId);
            Put(dir,null,"Синхронизировать с NoTFS");
            Put(dir+@"\command",null,$"\"{exe}\" --sync \"%1\"");
            Check(editor.ReadOptions()==ExplorerOptions.Legacy && !editor.IsOtherCopy(),"legacy migration");
            Check(editor.Apply(ExplorerOptions.Legacy) && editor.Pinned,"first repair");
            Check(Directory.Exists(home) && Read(bag,"TargetFolderPath") as string==home &&
                Read(cls,"System.IsPinnedToNameSpaceTree") is 1 && Read(ns) as string=="NoTFS","namespace was not pinned");
            Check(Read(dir)==null && Read(dir+@"\command")==null && Read(dir,"MUIVerb") as string=="NoTFS" &&
                Read(dir,"SubCommands") as string=="" && Read(dir+@"\shell\02Backup\command") as string==
                ExplorerIntegration.Command(exe,"Directory",true),"directory cascade");
            Check(Read(file+@"\shell\02Backup\command")==null && Read(file+@"\shell\01Action\command") as string==
                ExplorerIntegration.Command(exe,"*"),"no folder backup on a single file");
            Check(!editor.Apply(ExplorerOptions.Legacy),"idempotent registration");
            ShellMenuTest.Verify(user,"Directory",home,"Синхронизация папки…","Создать резервную копию…","Открыть NoTFS");
            ShellMenuTest.Verify(user,"*",icon,"Отправить в чат…","Открыть NoTFS");
            ShellMenuTest.Verify(user,@"Directory\Background",home,"Действия с папкой в NoTFS…");
            ShellMenuTest.Verify(user,"DesktopBackground",home,"Выбрать папку для NoTFS…");
            Directory.Delete(home);
            Check(editor.Apply(ExplorerOptions.Legacy) && Directory.Exists(home) && !editor.Apply(ExplorerOptions.Legacy),
                "missing physical root must notify Explorer exactly once");
            Put(ExplorerRegistration.HideKey,ExplorerRegistration.ClassId,0);
            Put(dir+@"\shell\02Backup\command",null,"missing");
            Check(editor.Apply(ExplorerOptions.Legacy) &&
                Read(ExplorerRegistration.HideKey,ExplorerRegistration.ClassId) is 1 &&
                Read(dir+@"\shell\02Backup\command") as string==ExplorerIntegration.Command(exe,"Directory",true),
                "repair incomplete child verbs or duplicate desktop icons");
            user.DeleteSubKeyTree(ns);
            user.DeleteSubKeyTree(dir);
            Put(bag,"TargetFolderPath",temp);
            Put(cls,"System.IsPinnedToNameSpaceTree",0);
            Check(editor.ReadOptions()==ExplorerOptions.Legacy && !editor.Pinned && editor.Apply(ExplorerOptions.Legacy) && editor.Pinned &&
                Read(ns) as string=="NoTFS" && Read(bag,"TargetFolderPath") as string==home &&
                Read(cls,"System.IsPinnedToNameSpaceTree") is 1 && Read(dir,"MUIVerb") as string=="NoTFS",
                "missing namespace, wrong path, pin and missing verb");
            var portable=Path.Combine(Directory.CreateDirectory(Path.Combine(temp,"portable")).FullName,"TfsDesktop.exe");
            File.WriteAllText(portable,"fixture");
            var other=new ExplorerRegistration(user,portable,icon,home,temp,x=>"test "+x,RegistryOptions.Volatile);
            Check(other.IsOtherCopy(),"portable build displaced installed registration");
            other.Apply(ExplorerOptions.Legacy);
            Check(editor.IsOtherCopy() && !other.IsOtherCopy() &&
                Read(dir+@"\shell\01Action","MUIVerb") as string=="test Синхронизация папки…",
                "explicit build or menu language choice was lost");
            File.Delete(portable);
            Check(!editor.IsOtherCopy(),"installed build cannot repair a missing portable executable");
            var local=Path.Combine(home,"Important");
            File.WriteAllText(local,"keep");
            editor.Apply(ExplorerOptions.FoldersOnly);
            Check(Read(dir,"TfsOwner")==null && Read(cls,"System.IsPinnedToNameSpaceTree") is 1,"sidebar only");
            editor.Apply(new(false,true,false));
            Check(!editor.Pinned && Read(cls)==null && Read(ns)==null && Read(dir,"MUIVerb") as string=="NoTFS","commands only");
            editor.Apply(default);
            Check(editor.ReadOptions()==new ExplorerOptions() && !editor.Apply(default) && File.ReadAllText(local)=="keep",
                "opt-out lost or data removed");
            Put(file,"TfsOwner","foreign");
            bool refused=false;
            try { editor.Apply(ExplorerOptions.Legacy); } catch(InvalidOperationException) {refused=true;}
            Check(refused && Read(cls)==null && Read(file,"TfsOwner") as string=="foreign" &&
                editor.ReadOptions()==new ExplorerOptions(),"foreign verb must not be overwritten");
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(sandbox,false); }
        Console.WriteLine("Passed: private registry, missing namespace recovery, partial registration, independent switches and ownership.");
    }

    // Read-only diagnostic for the installed copy. Do not repair anything,
    // enumerate the user's files, load a third-party handler or invoke a verb.
    internal static void Inspect()
    {
        string app=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Programs","NoTFS");
        string exe=Path.Combine(app,"TfsDesktop.exe");
        string icon=Path.Combine(app,"Brand","NoTFS.ico");
        Check(File.Exists(exe) && File.Exists(icon),"missing installed executable or icon");
        var editor=new ExplorerRegistration(Registry.CurrentUser,exe,icon,ExplorerIntegration.Root,app,x=>x);
        var settings=editor.ReadOptions() ?? throw new InvalidDataException("Explorer integration has not been configured");
        Check(!editor.IsOtherCopy(),"Explorer is assigned to another copy");
        if(settings.Sidebar)
        {
            Check(editor.Pinned,"namespace or target is missing");
            using var provider=Registry.ClassesRoot.OpenSubKey(@"CLSID\"+ExplorerRegistration.ClassId+@"\InProcServer32");
            Check(string.Equals(provider?.GetValue(null) as string,Path.Combine(Environment.SystemDirectory,"shell32.dll"),
                StringComparison.OrdinalIgnoreCase),"unexpected Shell folder provider");
            dynamic shell=Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application",true)!)!;
            Check(shell.NameSpace("::"+ExplorerRegistration.ClassId) is not null,"Shell could not open the NoTFS namespace");
            using var browse=Registry.ClassesRoot.OpenSubKey(@"NotTelegramFileSync.Link\shell\open\command");
            Check(browse?.GetValue(null) as string==$"\"{exe}\" --browse \"%1\"","document command");
            Console.WriteLine("Passed: installed Shell namespace, target, icon and document handler.");
        }
        if(settings.Menu)
        {
            void Command(string type,string child,string expected)
            {
                using var key=Registry.ClassesRoot.OpenSubKey($@"{type}\shell\TelegramFileSync{child}\command");
                Check(key?.GetValue(null) as string==expected,"installed "+type+" command "+child);
            }
            foreach(string type in new[]{"Directory","*"})
            {
                Command(type,@"\shell\01Action",ExplorerIntegration.Command(exe,type));
                Command(type,@"\shell\03Open",$"\"{exe}\"");
            }
            Command("Directory",@"\shell\02Backup",ExplorerIntegration.Command(exe,"Directory",true));
            foreach(string type in new[]{@"Directory\Background","DesktopBackground"})
                Command(type,"",ExplorerIntegration.Command(exe,type));
            Console.WriteLine("Passed: all seven installed Explorer commands point to the installed client.");
        }
        Console.WriteLine($"Checked Explorer options: sidebar={settings.Sidebar}, menu={settings.Menu}, catalogs={settings.Catalogs}.");
    }

    // This check needs the actual merged Shell registry. It runs only in an
    // empty, disposable GitHub-hosted profile, never in the default suite.
    internal static void Installed(string stage)
    {
        Check(Environment.GetEnvironmentVariable("GITHUB_ACTIONS")=="true" &&
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT")=="github-hosted" &&
            stage is "create" or "repair" or "upgrade-start" or "upgrade-check","requires a disposable hosted runner");
        string app=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Programs","NoTFS");
        string exe=Path.Combine(app,"TfsDesktop.exe");
        bool upgrade=stage.StartsWith("upgrade-",StringComparison.Ordinal);
        string fixture=upgrade ? Environment.GetEnvironmentVariable("NOTFS_UPGRADE_SOURCE")??"stable" : "smoke";
        Check(fixture is "stable" or "preview" or "restorePreview" or "smoke","unexpected Explorer upgrade fixture");
        string temp=Path.Combine(Environment.GetEnvironmentVariable("RUNNER_TEMP")!,"NoTFS-Explorer-"+fixture);
        string root=ExplorerIntegration.Root,source=Path.Combine(temp,"Фото");
        string entry=Path.Combine(root,"Фото"),link=Path.Combine(entry,"target.lnk");
        var editor=new ExplorerRegistration(Registry.CurrentUser,exe,Path.Combine(app,"Brand","NoTFS.ico"),root,app,x=>x);
        ExplorerSource[] entries=[new(source)];
        bool create=stage is "create" or "upgrade-start";
        if(create)
        {
            var before=editor.ReadOptions();
            Check(!Path.Exists(temp) && !editor.Pinned && (!Directory.Exists(root) || !Directory.EnumerateFileSystemEntries(root).Any()) &&
                (before==null || fixture!="stable" && before==default(ExplorerOptions) && !editor.IsOtherCopy()),"expected clean Explorer profile");
            Directory.CreateDirectory(source);
            File.WriteAllText(Path.Combine(source,"original.txt"),"keep");
            Check(editor.Apply(ExplorerOptions.Legacy),"register installed copy");
        }
        else
        {
            Check(editor.ReadOptions()==ExplorerOptions.Legacy && editor.Pinned && !editor.IsOtherCopy() &&
                !File.Exists(link) && Directory.Exists(entry),"expected the previous process's broken shortcut");
            Inspect();
            // The namespace and verb belong to the fixture we just checked.
            // Lose them independently of the preference and the actual folder.
            foreach(var key in new[]{ExplorerRegistration.NamespaceKey,ExplorerRegistration.Verb("Directory")})
            {
                using(var owned=Registry.CurrentUser.OpenSubKey(key))
                    Check(owned?.GetValue("TfsOwner") as string==ExplorerRegistration.ClassId,"unexpected shell registration");
                Registry.CurrentUser.DeleteSubKeyTree(key);
            }
            Check(!editor.Pinned && ExplorerIntegration.Repair(editor)==ExplorerOptions.Legacy && editor.Pinned,
                "startup did not repair the missing namespace");
            Inspect();
        }
        Check(editor.Pinned && ExplorerFolders.Update(root,entries) && File.Exists(link) &&
            Directory.GetDirectories(root).Length==1 && ExplorerFolders.Resolve(root,entry,entries)==source,
            "registered shortcut missing or duplicated");
        foreach(string type in new[]{"Directory","*"})
        {
            using var command=Registry.ClassesRoot.OpenSubKey($@"{type}\shell\TelegramFileSync\shell\01Action\command");
            Check(command?.GetValue(null) as string==ExplorerIntegration.Command(exe,type),"installed verb "+type);
        }
        if(create)
        {
            File.Delete(link);
            Console.WriteLine("Passed: installed Explorer node, folder and file verbs. Removed one synthetic shortcut.");
            return;
        }
        dynamic shell=Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application",true)!)!;
        dynamic library=shell.NameSpace("::"+ExplorerRegistration.ClassId);
        Check(library is not null && library.ParseName("Фото").GetFolder.ParseName("original.txt") is not null,
            "Shell could not open the repaired shortcut through the NoTFS namespace");
        Check(ExplorerFolders.Update(root,[]) && editor.Apply(default) && !editor.Pinned &&
            File.ReadAllText(Path.Combine(source,"original.txt"))=="keep","detach damaged source");
        Console.WriteLine("Passed: new process repaired the shortcut and Shell resolved it through the installed namespace.");
        if(upgrade) Console.WriteLine("Passed: MSI upgrade preserved Explorer settings, restored namespace and menu and retained original bytes.");
    }

    private static void BusyShortcut(string temp)
    {
        string root=Directory.CreateDirectory(Path.Combine(temp,"BusyRoot")).FullName;
        string source=Directory.CreateDirectory(Path.Combine(temp,"BusySource")).FullName;
        ExplorerSource[] entries=[new(source)];
        Check(ExplorerFolders.Update(root,entries),"missing shortcut for sharing test");
        string staging=Path.Combine(root,"BusySource"),destination=Path.Combine(root,"Published");
        string owner;
        using(var pin=CloudNative.LockRoot(staging)) owner=CloudNative.RootIdentity(pin);
        // A reader without FILE_SHARE_DELETE blocks renaming the parent on NTFS.
        using(var reader=File.OpenRead(Path.Combine(staging,"target.lnk")))
        {
            var release=new Thread(()=>{ Thread.Sleep(55); reader.Dispose(); });
            release.Start();
            try { ExplorerFolders.Publish(staging,destination,owner); }
            finally { release.Join(); }
        }
        Check(!Directory.Exists(staging) && ExplorerFolders.Resolve(root,destination,entries)==source,
            "temporary read lock prevented shortcut publication");
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(staging,"user.txt"),"keep");
        bool collision=false;
        try { ExplorerFolders.Publish(destination,staging,owner); } catch(IOException) { collision=true; }
        Check(collision && File.ReadAllText(Path.Combine(staging,"user.txt"))=="keep" &&
            ExplorerFolders.Resolve(root,destination,entries)==source,"publish overwrote another folder");
        bool replaced=false;
        try { ExplorerFolders.Publish(destination,Path.Combine(root,"Wrong"),"replaced"); }
        catch(InvalidDataException) { replaced=true; }
        Check(replaced && ExplorerFolders.Resolve(root,destination,entries)==source,
            "published a shortcut from a different staging directory");
        Console.WriteLine("Passed: shortcut publication after a temporary NTFS lock and destination collision.");
    }

    private static void DelayedPublication(string temp)
    {
        string root=Directory.CreateDirectory(Path.Combine(temp,"DelayedLinks")).FullName;
        string original=Directory.CreateDirectory(Path.Combine(temp,"Connected")).FullName;
        File.WriteAllText(Path.Combine(original,"mine.txt"),"keep");
        string identity;
        using(var pin=CloudNative.LockRoot(original)) identity=CloudNative.RootIdentity(pin);
        ExplorerSource source=new(original,identity);
        Check(ExplorerFolders.Update(root,[source]),"initial connected folder alias");
        string published=Path.Combine(root,"Connected");
        string staging=Path.Combine(root,".NoTFS-"+Guid.NewGuid().ToString("N"));
        Directory.Move(published,staging);
        string owner;
        using(var pin=CloudNative.LockRoot(staging)) owner=CloudNative.RootIdentity(pin);
        using(var reader=File.OpenRead(Path.Combine(staging,"target.lnk")))
        {
            bool refused=false;
            try { ExplorerFolders.Publish(staging,published,owner); }
            catch(Exception e) when(e is IOException or UnauthorizedAccessException) { refused=true; }
            Check(refused && Directory.Exists(staging),"reader did not outlast all publication attempts");
            try { File.Delete(Path.Combine(staging,"target.lnk")); throw new Exception("reader permitted shortcut cleanup"); }
            catch(IOException) {}
        }
        Check(ExplorerFolders.Update(root,[source]) && !Directory.Exists(staging) && Directory.GetDirectories(root).Length==1 &&
            ExplorerFolders.Resolve(root,published,[source])==original,"staging folder was accepted as a published shortcut");
        string link=Path.Combine(published,"target.lnk");
        byte[] content=File.ReadAllBytes(link);
        var offline=Path.Combine(temp,"TemporarilyOffline");
        Directory.Move(original,offline);
        Check(!ExplorerFolders.Update(root,[source]) && File.ReadAllBytes(link).SequenceEqual(content),
            "offline source lost the owned shortcut");
        Directory.Move(offline,original);
        Check(!ExplorerFolders.Update(root,[source]) && ExplorerFolders.Resolve(root,published,[source])==original,
            "returning disk recreated stable alias");
        Directory.Move(original,offline);
        Directory.CreateDirectory(original);
        Check(ExplorerFolders.Update(root,[source]) && !Directory.Exists(published) &&
            File.ReadAllText(Path.Combine(offline,"mine.txt"))=="keep","replacement folder took over old shortcut");

        // A real source can itself have a staging-shaped name. A matching
        // directory without exact ownership metadata must never be touched.
        string user=Directory.CreateDirectory(staging).FullName;
        File.WriteAllText(Path.Combine(user,"mine.txt"),"user");
        string odd=Directory.CreateDirectory(Path.Combine(temp,".NoTFS-"+Guid.NewGuid().ToString("N"))).FullName;
        ExplorerSource named=new(odd);
        Check(ExplorerFolders.Update(root,[named]) && !ExplorerFolders.Update(root,[named]) &&
            ExplorerFolders.Resolve(root,Path.Combine(root,Path.GetFileName(odd)),[named])==odd,"legitimate source mistaken for staging");
        Check(ExplorerFolders.Update(root,[]) && File.ReadAllText(Path.Combine(user,"mine.txt"))=="user","unowned staging directory changed");
        Console.WriteLine("Passed: delayed NTFS publication, offline source, drive replacement and unowned staging name.");
    }

    private static void InterruptedShortcuts(string temp)
    {
        string root=Directory.CreateDirectory(Path.Combine(temp,"Interrupted")).FullName;
        string original=Directory.CreateDirectory(Path.Combine(temp,"Работа и фото")).FullName;
        string entry=Path.Combine(root,Path.GetFileName(original));
        string marker=Path.Combine(entry,"desktop.ini"),link=Path.Combine(entry,"target.lnk");
        string sentinel=Path.Combine(original,"keep.txt");
        File.WriteAllText(sentinel,"unchanged");
        using var source=CloudNative.LockRoot(original);
        var target=new ExplorerSource(original,CloudNative.RootIdentity(source));
        Check(ExplorerFolders.Update(root,[target]),"initial shortcut missing");
        using(var pin=CloudNative.LockRoot(entry))
        {
            string identity=CloudNative.RootIdentity(pin);
            foreach(string busy in new[]{link,marker})
            {
                string sibling=Directory.CreateDirectory(Path.Combine(temp,"Next "+Path.GetExtension(busy))).FullName;
                ExplorerSource[] entries=[target,new(sibling)];
                using(var held=File.Open(busy,FileMode.Open,FileAccess.Read,FileShare.None))
                {
                    bool retry=false;
                    string? refresh=null;
                    try { ExplorerFolders.Update(root,entries,folder=>refresh=folder); }
                    catch(IOException) { retry=true; }
                    Check(retry && refresh==root && Directory.Exists(Path.Combine(root,Path.GetFileName(sibling))) &&
                        Directory.GetDirectories(root).Length==2,"busy "+Path.GetFileName(busy)+" duplicated the shortcut or blocked a sibling");
                }
                Check(!ExplorerFolders.Update(root,entries) && ExplorerFolders.Resolve(root,entry,entries)==original,
                    "retry after a busy shortcut churned the library");
                Check(ExplorerFolders.Update(root,[target]) && Directory.GetDirectories(root).Length==1 &&
                    CloudNative.RootIdentity(pin)==identity,"busy shortcut changed directory identity");
            }
        }
        // DirectoryInfo and restored legacy rules may retain the final separator.
        Check(!ExplorerFolders.Update(root,[target with {Path=original+Path.DirectorySeparatorChar}]) &&
            File.Exists(link),"trailing separator removed a connected source");
        File.Delete(link);
        bool refused=false;
        try { ExplorerFolders.Resolve(root,entry,[target]); } catch(InvalidDataException) { refused=true; }
        Check(refused && ExplorerFolders.Update(root,[target]) && File.Exists(link),"incomplete shortcut used or not repaired");
        File.Delete(marker);
        bool stale=false;
        try { ExplorerFolders.Resolve(root,entry,[target]); } catch(InvalidDataException) { stale=true; }
        Check(stale && File.Exists(link),"orphaned target.lnk accepted as an ordinary source folder");
        Check(ExplorerFolders.Update(root,[target]) && Directory.Exists(entry+" (NoTFS)") &&
            File.Exists(link) && File.ReadAllText(sentinel)=="unchanged","unverified alias or source overwritten");
        File.WriteAllText(Path.Combine(entry,"mine.txt"),"keep");
        Check(ExplorerFolders.Resolve(root,entry,[target])==entry,"ordinary folder with an unrelated target.lnk was rejected");
        Console.WriteLine("Passed: sharing conflicts on both shortcut files, sibling progress, trailing separator and orphaned shortcut refusal.");
    }

    private static void Folders(string temp)
    {
        string root=Directory.CreateDirectory(Path.Combine(temp,"Library")).FullName;
        string folder=Directory.CreateDirectory(Path.Combine(temp,"personal","Фото 2026")).FullName;
        string twin=Directory.CreateDirectory(Path.Combine(temp,"other","Фото 2026")).FullName;
        string real=Directory.CreateDirectory(Path.Combine(root,"Фото 2026")).FullName;
        string nested=Directory.CreateDirectory(Path.Combine(root,"Recovery","Snapshot")).FullName;
        File.WriteAllText(Path.Combine(real,"existing"),"keep");
        File.WriteAllText(Path.Combine(folder,"sentinel.txt"),"original");
        File.WriteAllText(Path.Combine(twin,"other.txt"),"other");
        using var source=CloudNative.LockRoot(folder);
        var target=new ExplorerSource(folder,CloudNative.RootIdentity(source));
        var selection=new ExplorerSource[]{target,target,new(twin),new(nested),new(root),new(temp)};
        Check(ExplorerFolders.Update(root,selection),"no shortcuts created");
        string first=Path.Combine(root,"Фото 2026 (NoTFS)"),second=Path.Combine(root,"Фото 2026 (NoTFS 2)");
        Check(Directory.Exists(first) && Directory.Exists(second) && Directory.GetDirectories(root).Length==4 &&
            !File.GetAttributes(first).HasFlag(FileAttributes.ReparsePoint),"duplicate, existing or nested folders");
        Check(File.Exists(Path.Combine(first,"target.lnk")) && !File.Exists(Path.Combine(first,"sentinel.txt")),
            "shortcut must not be a junction, copy or hard link");
        Check(ExplorerFolders.Resolve(root,first,selection)==folder && ExplorerFolders.Resolve(root,second,selection)==twin &&
            ExplorerFolders.Resolve(root,real,selection)==real && ExplorerFolders.Resolve(root,folder,selection)==folder,
            "wrong source selected for shell command");
        bool stale=false;
        try { ExplorerFolders.Resolve(root,first,[target with {Identity="replaced"},new(twin)]); }
        catch(InvalidDataException) { stale=true; }
        Check(stale,"disconnected alias was resolved");
        File.Delete(Path.Combine(first,"target.lnk"));
        Check(ExplorerFolders.Update(root,selection) && File.Exists(Path.Combine(first,"target.lnk")) &&
            Directory.GetDirectories(root).Length==4 && ExplorerFolders.Resolve(root,first,selection)==folder,
            "lost shortcut was not restored in place");
        File.SetAttributes(second,FileAttributes.Normal);
        File.Delete(Path.Combine(second,"target.lnk"));
        File.Delete(Path.Combine(second,"desktop.ini"));
        Directory.Delete(second);
        Check(ExplorerFolders.Update(root,selection) && ExplorerFolders.Resolve(root,second,selection)==twin,
            "removed shortcut folder did not reappear");
        File.SetAttributes(first,FileAttributes.Normal);
        Check(ExplorerFolders.Update(root,selection) && File.GetAttributes(first).HasFlag(FileAttributes.ReadOnly) &&
            Directory.GetDirectories(root).Length==4,"missing shell customization attribute created a duplicate");
        // Verify the actual Windows shell recognizes the directory as a folder
        // shortcut and enumerates its source, without opening a visible window.
        var type=Type.GetTypeFromProgID("Shell.Application",true)!;
        dynamic shell=Activator.CreateInstance(type)!;
        dynamic items=shell.NameSpace(root);
        dynamic item=items.ParseName(Path.GetFileName(first));
        Check((bool)item.IsFolder && (bool)item.IsLink,"unrecognized folder shortcut");
        dynamic view=item.GetFolder;
        Check(view.ParseName("sentinel.txt")!=null && view.ParseName("other.txt")==null,
            "shell shortcut points at the wrong folder");
        Check(!ExplorerFolders.Update(root,selection),"unchanged links churn");
        Check(ExplorerFolders.Update(root,[target]) && Directory.Exists(first) && !Directory.Exists(second),
            "disconnect touched the wrong folder");
        Check(ExplorerFolders.Update(root,[target with {Identity="replaced"}]) && !Directory.Exists(first),
            "stale folder identity");
        Check(ExplorerFolders.Update(root,[target]),"reconnect");
        File.WriteAllText(Path.Combine(first,"user.txt"),"preserve");
        ExplorerFolders.Update(root,[]);
        Check(File.ReadAllText(Path.Combine(first,"user.txt"))=="preserve" &&
            File.ReadAllText(Path.Combine(real,"existing"))=="keep" &&
            File.ReadAllText(Path.Combine(folder,"sentinel.txt"))=="original" &&
            File.ReadAllText(Path.Combine(twin,"other.txt"))=="other","repurposed directory or original removed");
        Check(ExplorerFolders.Update(root,[new(twin)]),"second creation");
        File.AppendAllText(Path.Combine(second,"target.lnk"),"changed");
        bool rejected=false;
        try { ExplorerFolders.Resolve(root,second,[target,new(twin)]); } catch(InvalidDataException) { rejected=true; }
        Check(rejected,"trusted a modified shortcut");
        ExplorerFolders.Update(root,[]);
        Check(File.Exists(Path.Combine(second,"target.lnk")),"modified shortcut was removed");
        Console.WriteLine("Passed: native Shell folder shortcuts, matching contents, collisions, deduplication, detach, changed identity and originals.");
    }

    internal static void Run()
    {
        Commands();
        Forwarding();
        AnotherSession();
        var temp=Directory.CreateTempSubdirectory("NoTFS-Explorer-");
        try
        {
            Registration(temp.FullName);
            BusyShortcut(temp.FullName);
            DelayedPublication(temp.FullName);
            InterruptedShortcuts(temp.FullName);
            Folders(temp.FullName);
        }
        finally
        {
            if(temp.Parent?.FullName==Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) &&
                temp.Name.StartsWith("NoTFS-Explorer-",StringComparison.Ordinal) && temp.LinkTarget==null)
            {
                foreach(var dir in temp.EnumerateDirectories("*",SearchOption.AllDirectories))
                    dir.Attributes&=~FileAttributes.ReadOnly;
                temp.Delete(recursive:true);
            }
        }
    }
}
#endif
