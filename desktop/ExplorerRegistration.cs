using Microsoft.Win32;

namespace TfsDesktop;

internal readonly record struct ExplorerOptions(bool Sidebar,bool Menu,bool Catalogs)
{
    internal static readonly ExplorerOptions Legacy=new(true,true,true);
    internal static readonly ExplorerOptions FoldersOnly=new(true,false,false);
}

// Separate the user's choice from its projection into Windows. Repair can then
// recreate a missing namespace or verb even when the Directory command is gone.
internal sealed class ExplorerRegistration(RegistryKey user,string exe,string icon,string root,
    string installDir,Func<string,string> translate,RegistryOptions options=RegistryOptions.None)
{
    internal const string ClassId="{2365572B-ECF0-4A56-802F-4FBB3EB18F4D}";
    internal const string Settings=@"Software\NoTFS\Explorer";
    private const string Explorer=@"Software\Microsoft\Windows\CurrentVersion\Explorer\";
    internal const string ClassKey=@"Software\Classes\CLSID\"+ClassId;
    internal const string NamespaceKey=Explorer+@"Desktop\NameSpace\"+ClassId;
    internal const string HideKey=Explorer+@"HideDesktopIcons\NewStartPanel";
    private const string LinkExtension=@"Software\Classes\.tfslink";
    private const string LinkProgId="NotTelegramFileSync.Link";
    private const string LinkType=@"Software\Classes\"+LinkProgId;
    private const string OpenLink=LinkType+@"\shell\open\command";
    private const string Owner="TfsOwner";
    private const string Conflict="Записи Проводника принадлежат другой программе. NoTFS оставил их без изменений.";
    private static readonly string[] Types=["*","Directory",@"Directory\Background","DesktopBackground"];
    private static readonly string[] SidebarKeys=[ClassKey,NamespaceKey,LinkType,LinkExtension];
    internal static string Verb(string type)=>$@"Software\Classes\{type}\shell\TelegramFileSync";
    private static readonly string[] Menus=Types.Select(Verb).ToArray();

    private object? Read(string path,string? name=null)
    {
        using var key=user.OpenSubKey(path);
        return key?.GetValue(name,null,RegistryValueOptions.DoNotExpandEnvironmentNames);
    }
    private bool Owned(string key)=>Read(key,Owner) as string==ClassId;
    internal bool Pinned=>Owned(ClassKey) && Owned(NamespaceKey) &&
        Read(ClassKey,"System.IsPinnedToNameSpaceTree") is 1 && Read(NamespaceKey) as string=="NoTFS" &&
        string.Equals(Read(ClassKey+@"\Instance\InitPropertyBag","TargetFolderPath") as string,root,StringComparison.OrdinalIgnoreCase) &&
        Directory.Exists(root);
    private void Check(string path)
    {
        using var key=user.OpenSubKey(path);
        if(key!=null && key.GetValue(Owner) as string!=ClassId) throw new InvalidOperationException(Conflict);
    }

    internal ExplorerOptions? ReadOptions()
    {
        Check(Settings);
        if(Read(Settings,"Features") is int flags)
        {
            if(flags is <0 or >7 || (flags&5)==4) throw new InvalidDataException(Conflict);
            return new((flags&1)!=0,(flags&2)!=0,(flags&4)!=0);
        }
        // All previous releases installed both features in one operation.
        return SidebarKeys.Concat(Menus).Any(Owned) ? ExplorerOptions.Legacy : null;
    }

    internal bool IsOtherCopy()
    {
        if(Read(Settings,"Executable") is string previous)
            return !string.Equals(previous,exe,StringComparison.OrdinalIgnoreCase) &&
                (File.Exists(previous) || !ExplorerIntegration.CanRepair(exe,ExplorerIntegration.Command(previous,"Directory"),installDir));
        // A portable build must never silently take over another copy's verbs.
        if(Owned(Verb("Directory")) && Read(Verb("Directory")+@"\command") is string command)
            return !ExplorerIntegration.CanRepair(exe,command,installDir);
        if(Owned(LinkType) && Read(OpenLink) is string browse)
            return !string.Equals(browse,Browse,StringComparison.OrdinalIgnoreCase);
        if(Owned(ClassKey) && Read(ClassKey+@"\DefaultIcon") is string oldIcon)
            return !string.Equals(oldIcon,Icon,StringComparison.OrdinalIgnoreCase);
        return SidebarKeys.Concat(Menus).Any(Owned) &&
            !string.Equals(exe,Path.Combine(installDir,"TfsDesktop.exe"),StringComparison.OrdinalIgnoreCase);
    }

    private string Browse=>$"\"{exe}\" --browse \"%1\"";
    private string Icon=>icon+",0";
    private bool changed;

    private void Put(string path,string? name,object value,RegistryValueKind kind=RegistryValueKind.String)
    {
        if(value is int) kind=RegistryValueKind.DWord;
        bool Matches(RegistryKey? key)=>key!=null &&
            Equals(key.GetValue(name,null,RegistryValueOptions.DoNotExpandEnvironmentNames),value) &&
            key.GetValueKind(name)==kind;
        using(var current=user.OpenSubKey(path))
            if(Matches(current)) return;
        using var key=user.CreateSubKey(path,true,options);
        key.SetValue(name,value,kind);
        if(!Matches(key)) throw new IOException();
        changed=true;
    }

    private void Drop(string path)
    {
        if(!Owned(path)) return;
        user.DeleteSubKeyTree(path,false);
        changed=true;
    }

    private void RegisterSidebar()
    {
        foreach(string key in SidebarKeys) if(key!=NamespaceKey) Put(key,Owner,ClassId);
        Put(LinkExtension,null,LinkProgId);
        Put(LinkType,null,translate("Документ Telegram"));
        Put(LinkType+@"\DefaultIcon",null,Icon);
        Put(OpenLink,null,Browse);
        // The built-in shell folder class points to a real local directory.
        Put(ClassKey,null,"NoTFS");
        Put(ClassKey,"System.IsPinnedToNameSpaceTree",1);
        Put(ClassKey,"SortOrderIndex",0x42);
        Put(ClassKey+@"\DefaultIcon",null,Icon,RegistryValueKind.ExpandString);
        Put(ClassKey+@"\InProcServer32",null,@"%SystemRoot%\system32\shell32.dll",RegistryValueKind.ExpandString);
        Put(ClassKey+@"\Instance","CLSID","{0E5AAE11-A475-4c5b-AB00-C66DE400274E}");
        Put(ClassKey+@"\Instance\InitPropertyBag","Attributes",0x11);
        Put(ClassKey+@"\Instance\InitPropertyBag","TargetFolderPath",root);
        Put(ClassKey+@"\ShellFolder","FolderValueFlags",0x28);
        Put(ClassKey+@"\ShellFolder","Attributes",unchecked((int)0xF080004D));
        Put(HideKey,ClassId,1);
        // Publish the namespace only after its class and target are complete.
        Put(NamespaceKey,Owner,ClassId);
        Put(NamespaceKey,null,"NoTFS");
        if(!Pinned) throw new IOException();
    }

    private void RegisterMenu(string type)
    {
        var path=Verb(type);
        Put(path,Owner,ClassId);
        Put(path,"Icon",Icon);
        using var key=user.OpenSubKey(path)!;
        void ClearValue(string name)
        {
            if(key.GetValue(name)==null) return;
            using var edit=user.OpenSubKey(path,true)!;
            edit.DeleteValue(name,false);
            changed=true;
        }
        void ClearBranch(string name)
        {
            if(!key.GetSubKeyNames().Contains(name,StringComparer.OrdinalIgnoreCase)) return;
            using var edit=user.OpenSubKey(path,true)!;
            edit.DeleteSubKeyTree(name,false);
            changed=true;
        }
        ClearValue("");
        // Without a selected object the Shell can leave a cascade empty.
        // Keep a single direct, non-destructive verb for each background.
        if(type is "DesktopBackground" or @"Directory\Background")
        {
            ClearValue("SubCommands");
            ClearValue("MultiSelectModel");
            ClearBranch("shell");
            Put(path,"MUIVerb",translate(type=="DesktopBackground" ? "Выбрать папку для NoTFS…" : "Действия с папкой в NoTFS…"));
            Put(path+@"\command",null,ExplorerIntegration.Command(exe,type));
            return;
        }
        ClearBranch("command");
        Put(path,"MUIVerb","NoTFS");
        Put(path,"SubCommands","");
        Put(path,"MultiSelectModel","Single");
        void Add(string id,string label,string command)
        {
            var entry=path+@"\shell\"+id;
            Put(entry,"MUIVerb",translate(label));
            Put(entry+@"\command",null,command);
        }
        Add("01Action",type=="*"?"Отправить в чат…":"Синхронизация папки…",ExplorerIntegration.Command(exe,type));
        if(type=="Directory")
            Add("02Backup","Создать резервную копию…",ExplorerIntegration.Command(exe,type,backup:true));
        Add("03Open","Открыть NoTFS",$"\"{exe}\"");
    }

    internal bool Apply(ExplorerOptions selection)
    {
        if(selection.Catalogs && !selection.Sidebar) throw new ArgumentException(nameof(selection));
        changed=false;
        Check(Settings);
        // Check every enabled key before writing any. Disabled components can
        // only remove their own entries, even if a different handler exists.
        if(selection.Menu) foreach(var path in Menus) Check(path);
        if(selection.Sidebar) foreach(var path in SidebarKeys) Check(path);
        if((selection.Sidebar || selection.Menu) && (!File.Exists(icon) || !File.Exists(exe)))
            throw new FileNotFoundException();
        if(selection.Sidebar)
        {
            changed=!Directory.Exists(root);
            var folder=Directory.CreateDirectory(root);
            using var pin=CloudNative.LockRoot(root);
            if((folder.Attributes&FileAttributes.ReparsePoint)!=0 ||
               !string.Equals(CloudNative.FinalPath(pin),root,StringComparison.OrdinalIgnoreCase)) throw new IOException();
        }
        var flags=(selection.Sidebar?1:0)|(selection.Menu?2:0)|(selection.Catalogs?4:0);
        Put(Settings,Owner,ClassId);
        Put(Settings,"Executable",exe);
        Put(Settings,"Features",flags);
        if(selection.Sidebar) RegisterSidebar();
        else
        {
            bool registered=Owned(ClassKey) || Owned(NamespaceKey);
            foreach(string path in SidebarKeys.Reverse()) Drop(path);
            if(registered)
            {
                using var hide=user.OpenSubKey(HideKey,true);
                hide?.DeleteValue(ClassId,false);
            }
        }
        if(selection.Menu) foreach(string type in Types) RegisterMenu(type);
        else foreach(string path in Menus) Drop(path);
        return changed;
    }
}
