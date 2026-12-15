namespace TfsDesktop;

internal static class FolderSafety
{
    internal const string Blocked="Выберите отдельную папку с документами. Корни дисков, системные папки и профили приложений недоступны.";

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

    internal static bool Protected(string path)
    {
        if(!Path.IsPathFullyQualified(path) || path.Length<=3 || !char.IsAsciiLetter(path[0]) ||
            path[1]!=':' || path[2]!='\\' || path.AsSpan(3).Contains(':')) return true;
        var parts=path[3..].ToLowerInvariant().Split('\\');
        if(parts[0] is "windows" or "windows.old" or "program files" or "program files (x86)" or "program files (arm)" or "programdata"
            or "$windows.~bt" or "$windows.~ws" or "$winreagent" or "config.msi" or "perflogs"
            or "boot" or "efi" or "recovery" or "$recycle.bin" or "system volume information" or "documents and settings"
            || parts[0]=="users" && (parts.Length<=2 || parts[1]=="default")) return true;
        if(parts.Any(p=>p is ".ssh" or ".gnupg" or ".aws" or ".azure" or ".config" or ".codex" or ".git"
            or ".env" or "tdata" or "tdlib-prod" or "tdlib-test" or "tfs-agent")) return true;

        var temp=Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        bool underTemp=path.StartsWith(temp+"\\",StringComparison.OrdinalIgnoreCase);
        if(path.Equals(temp,StringComparison.OrdinalIgnoreCase) || !underTemp && parts.Contains("appdata")) return true;
        foreach(var folder in new[]{Environment.SpecialFolder.Windows,Environment.SpecialFolder.ProgramFiles,
            Environment.SpecialFolder.ProgramFilesX86,Environment.SpecialFolder.CommonApplicationData,
            Environment.SpecialFolder.ApplicationData,Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolder.UserProfile})
        {
            string dir=Environment.GetFolderPath(folder,Environment.SpecialFolderOption.DoNotVerify);
            if(dir.Length==0 || folder==Environment.SpecialFolder.LocalApplicationData && underTemp) continue;
            if(Within(dir,path) || folder!=Environment.SpecialFolder.UserProfile && Within(path,dir)) return true;
        }
        return false;
    }

    internal static void Require(string path)
    {
        if(!Path.IsPathFullyQualified(path)) throw new InvalidOperationException(Blocked);
        var full=Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if(Protected(full)) throw new InvalidOperationException(Blocked);
        var folder=new DirectoryInfo(full);
        for(var dir=folder;dir!=null;dir=dir.Parent)
        {
            if(!dir.Exists) throw new DirectoryNotFoundException();
            if(dir.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
                (dir!=folder || dir.LinkTarget!=null || !CloudNative.IsCloudPath(full)))
                throw new InvalidOperationException(Blocked);
        }
        // Check the physical location as well as drive aliases and short DOS names.
        using var handle=CloudNative.LockRoot(full);
        if(Protected(CloudNative.FinalPath(handle))) throw new InvalidOperationException(Blocked);
    }
}
