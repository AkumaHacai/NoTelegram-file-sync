namespace TfsDesktop;

internal static class FolderSafety
{
    internal const string Blocked="Выберите отдельную папку с документами. Корни дисков, системные папки и профили приложений недоступны.";

    internal const string ReadOnly="Эта папка доступна только для чтения. Для скачивания выберите другую папку.";

    private static bool Within(string path,string parent) =>
        path.Equals(parent,StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(parent+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase);

    internal static long? OtherChat(string path,long source,IEnumerable<(long Chat,string Root)> folders)
    {
        Require(path);
        using var dest=CloudNative.LockRoot(path);
        var physical=CloudNative.FinalPath(dest);
        foreach(var (chat,root) in folders)
        {
            if(chat==source) continue;
            if(Within(path,Path.TrimEndingDirectorySeparator(root))) return chat;
            if(!Directory.Exists(root)) continue;
            using var pin=CloudNative.LockRoot(root);
            if(Within(physical,CloudNative.FinalPath(pin))) return chat;
        }
        return null;
    }

    private enum Access { Writable, SourceOnly, Blocked }

    internal static bool Protected(string path)=>Classify(path)!=Access.Writable;
    internal static bool SourceOnly(string path)=>Classify(path)==Access.SourceOnly;

    // Reading a selected sample library does not grant permission to download
    // documents, register placeholders or restore file versions into it.
    private static Access Classify(string path)
    {
        if(!Path.IsPathFullyQualified(path) || path.Length<=3 || !char.IsAsciiLetter(path[0]) ||
            path[1]!=':' || path[2]!='\\' || path.AsSpan(3).Contains(':')) return Access.Blocked;
        var parts=path[3..].ToLowerInvariant().Split('\\');
        if(parts[0] is "windows" or "windows.old" or "$windows.~bt" or "$windows.~ws" or "$winreagent" or "config.msi"
            or "perflogs" or "boot" or "efi" or "recovery" or "$recycle.bin" or "system volume information" or "documents and settings"
            || parts[0]=="users" && (parts.Length<=2 || parts[1]=="default")) return Access.Blocked;
        if(parts.Any(p=>p is ".ssh" or ".gnupg" or ".aws" or ".azure" or ".config" or ".codex" or ".git"
            or ".env" or "tdata" or "tdlib-prod" or "tdlib-test" or "tfs-agent" or "tfs-telegram" or "tfs-telegram-test"
            or "tfs-desktop" or ".kube" or ".password-store")) return Access.Blocked;

        var temp=Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        bool underTemp=path.StartsWith(temp+"\\",StringComparison.OrdinalIgnoreCase);
        if(path.Equals(temp,StringComparison.OrdinalIgnoreCase)) return Access.Blocked;
        bool application=parts[0] is "program files" or "program files (x86)" or "program files (arm)" or "programdata";
        if(application && parts.Length==1) return Access.Blocked;
        int data=Array.LastIndexOf(parts,"appdata");
        if(data>=0 && !underTemp)
        {
            if(data==parts.Length-1 || data==parts.Length-2 && parts[^1] is "roaming" or "local" or "locallow")
                return Access.Blocked;
            application=true;
        }
        foreach(var folder in new[]{Environment.SpecialFolder.Windows,Environment.SpecialFolder.ProgramFiles,
            Environment.SpecialFolder.ProgramFilesX86,Environment.SpecialFolder.CommonApplicationData,
            Environment.SpecialFolder.ApplicationData,Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolder.UserProfile})
        {
            string dir=Environment.GetFolderPath(folder,Environment.SpecialFolderOption.DoNotVerify);
            if(dir.Length==0 || folder==Environment.SpecialFolder.LocalApplicationData && underTemp) continue;
            if(Within(dir,path)) return Access.Blocked;
            if(folder==Environment.SpecialFolder.UserProfile || !Within(path,dir)) continue;
            if(folder==Environment.SpecialFolder.Windows) return Access.Blocked;
            application=true;
        }
        return application ? Access.SourceOnly : Access.Writable;
    }

    internal static void Require(string path)=>Inspect(path,false);
    internal static string RequireSource(string path)=>Inspect(path,true);

    private static string Inspect(string path,bool source)
    {
        if(!Path.IsPathFullyQualified(path)) throw new InvalidOperationException(Blocked);
        var full=Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var access=Classify(full);
        if(access==Access.Blocked || !source && access==Access.SourceOnly) throw new InvalidOperationException(Blocked);
        var folder=new DirectoryInfo(full);
        for(var dir=folder;dir!=null;dir=dir.Parent)
        {
            if(!dir.Exists) throw new DirectoryNotFoundException();
            if(dir.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
                (dir!=folder || dir.LinkTarget!=null || !CloudNative.IsCloudPath(full)))
                throw new InvalidOperationException(Blocked);
        }
        // Short DOS names and drive aliases must lead to the same warning as
        // the resolved path. Use that path for the prompt and the saved rule.
        using var handle=CloudNative.LockRoot(full);
        var physical=CloudNative.FinalPath(handle);
        var actual=Classify(physical);
        if(actual==Access.Blocked || !source && actual==Access.SourceOnly) throw new InvalidOperationException(Blocked);
        if(actual==Access.SourceOnly) return physical;
        return full;
    }
}
