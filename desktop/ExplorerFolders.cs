using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Cryptography;
using System.Text;

namespace TfsDesktop;

internal sealed record ExplorerSource(string Path,string? Identity=null);

// A Windows Folder Shortcut (desktop.ini + target.lnk) is a folder in the
// Shell tree, but never a filesystem junction. A backup walker cannot follow
// it into the original folder, and removing it cannot remove the user's data.
internal static class ExplorerFolders
{
    private const string Header="[.ShellClassInfo]\r\nCLSID2={0AFACED1-E828-11D1-9187-B532F1E9575D}\r\nFlags=2\r\n[NoTFS]\r\n";
    private const string Link="target.lnk", Meta="desktop.ini";
    private const string Problem="Не удалось обновить ярлыки папок. Откройте настройки Проводника и нажмите «Применить».";
    private const string Stale="Папка больше не подключена. Обновите Проводник и выберите исходную папку.";
    private static readonly StringComparer Same=StringComparer.OrdinalIgnoreCase;

    private static string Hash(string text)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static bool Within(string candidate,string parent)=>Same.Equals(candidate,parent) ||
        candidate.StartsWith(parent+@"\",StringComparison.OrdinalIgnoreCase);

    internal static bool Separate(string root,string path)=>
        ExplorerIntegration.LocalPath(path) && !Within(path,root) && !Within(root,path);

    private static string Id(string path,string identity)=>Hash(path.ToUpperInvariant()+"\n"+identity);

    private static bool CanBeShortcut(DirectoryInfo folder)=>
        !folder.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
        !Same.Equals(folder.Name,"Recovery") && !Same.Equals(folder.Name,"TFS Cloud") &&
        !CloudNative.IsCloudPath(folder.FullName);

    // Keep ownership bound to the exact directory and shortcut contents. A
    // copied, edited or repurposed folder is left alone, even at the old name.
    private static string Stamp(string id,string owner,string link)=>
        $"{Header}Target={id}\r\nOwner={owner}\r\nShortcut={link}\r\n";

    private static byte[] ReadFile(string path,int limit)
    {
        if((File.GetAttributes(path)&(FileAttributes.ReparsePoint|FileAttributes.Directory))!=0)
            throw new InvalidDataException();
        using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        try { CloudNative.RequireSingleLink(file.SafeFileHandle); }
        catch(InvalidOperationException e) { throw new InvalidDataException(null,e); }
        if(file.Length<=0 || file.Length>limit || !Same.Equals(CloudNative.FinalPath(file.SafeFileHandle),path))
            throw new InvalidDataException();
        var bytes=new byte[file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }

    private static (string Id,bool HasLink)? ReadOwner(string folder,string identity)
    {
        string ini=Path.Combine(folder,Meta);
        if(!File.Exists(ini) ||
           (File.GetAttributes(ini)&(FileAttributes.Hidden|FileAttributes.System))!=(FileAttributes.Hidden|FileAttributes.System)) return null;
        var data=ReadFile(ini,2048);
        var text=Encoding.Unicode.GetString(data).TrimStart('\uFEFF');
        const string prefix=Header+"Target=";
        if(!text.StartsWith(prefix,StringComparison.Ordinal) || text.Length<prefix.Length+64) return null;
        string id=text.Substring(prefix.Length,64);
        if(!id.All(char.IsAsciiHexDigit)) return null;
        var files=Directory.EnumerateFileSystemEntries(folder).Take(3).Select(Path.GetFileName).ToArray();
        bool hasLink=files.Length==2 && files.Contains(Link,Same);
        if(!files.Contains(Meta,Same) || !hasLink && files.Length!=1) return null;
        // A missing .lnk can be re-created only when the exact, directory-bound
        // metadata is the sole remaining file. An edited .lnk is never replaced.
        string digest=hasLink ? Convert.ToHexString(SHA256.HashData(ReadFile(Path.Combine(folder,Link),1024*1024))) :
            text.Substring(text.Length-66,64);
        return digest.All(char.IsAsciiHexDigit) && text==Stamp(id,identity,digest) ? (id,hasLink) : null;
    }

    internal static void Publish(string staging,string destination,string owner)
    {
        // A brief read of target.lnk without FILE_SHARE_DELETE can make NTFS
        // deny the parent rename. Never overwrite an occupied destination.
        for(int delay=15;;delay*=2)
        {
            try
            {
                using(var pin=CloudNative.LockRoot(staging))
                {
                    if(!Same.Equals(CloudNative.FinalPath(pin),staging) || CloudNative.RootIdentity(pin)!=owner ||
                        ReadOwner(staging,owner) is not {HasLink:true}) throw new InvalidDataException(Problem);
                }
                Directory.Move(staging,destination);
                return;
            }
            catch(IOException e) when(delay<=120 && (e.HResult&0xffff) is 5 or 32 or 33 && !Path.Exists(destination))
            {
                Thread.Sleep(delay);
            }
        }
    }

    private static void Create(string root,string name,string path,string id)
    {
        // Stage under a fresh name, publish only after both files are complete.
        string staging=Path.Combine(root,".NoTFS-"+Guid.NewGuid().ToString("N"));
        if(!CreateDirectoryW(staging,0)) throw new IOException(Problem);
        string link=Path.Combine(staging,Link);
        string ini=Path.Combine(staging,Meta);
        string? owner=null;
        try
        {
            using(var pin=CloudNative.LockRoot(staging))
            {
                if(!Same.Equals(CloudNative.FinalPath(pin),staging)) throw new IOException();
                owner=CloudNative.RootIdentity(pin);
                ShellLink.Save(path,link);
                string digest=Convert.ToHexString(SHA256.HashData(ReadFile(link,1024*1024)));
                using(var output=new FileStream(ini,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                using(var writer=new StreamWriter(output,Encoding.Unicode))
                    writer.Write(Stamp(id,owner,digest));
                File.SetAttributes(ini,FileAttributes.Hidden|FileAttributes.System);
                File.SetAttributes(staging,FileAttributes.ReadOnly);
            }
            Publish(staging,Path.Combine(root,name),owner);
        }
        catch
        {
            // No recursive cleanup, even for an unpublished directory.
            if(owner!=null && Directory.Exists(staging) && !File.GetAttributes(staging).HasFlag(FileAttributes.ReparsePoint))
            {
                using(var pin=CloudNative.LockRoot(staging))
                {
                    if(!Same.Equals(CloudNative.FinalPath(pin),staging) || CloudNative.RootIdentity(pin)!=owner) throw;
                    File.Delete(link);
                    File.Delete(ini);
                    File.SetAttributes(staging,FileAttributes.Normal);
                }
                Directory.Delete(staging,recursive:false);
            }
            throw;
        }
    }

    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    private static extern bool CreateDirectoryW(string path,nint security);

    // Never follow a shortcut from Explorer. Match only a shortcut we made to
    // an already known, still-identical source for the current account.
    internal static string Resolve(string root,string path,IEnumerable<ExplorerSource> sources)
    {
        if(!Same.Equals(Path.GetDirectoryName(path),root)) return path;
        using var parent=CloudNative.LockRoot(root);
        using var folder=CloudNative.LockRoot(path);
        if(!Same.Equals(CloudNative.FinalPath(parent),root) || !Same.Equals(CloudNative.FinalPath(folder),path))
            throw new IOException(Problem);
        var item=new DirectoryInfo(path);
        if(!CanBeShortcut(item)) return path;
        // A missing desktop.ini leaves a read-only Shell folder with just
        // target.lnk. It must not be offered as a fresh sync/backup source.
        if(!File.Exists(Path.Combine(path,Meta)))
        {
            if(item.Attributes.HasFlag(FileAttributes.ReadOnly) && File.Exists(Path.Combine(path,Link)) &&
                !item.EnumerateFileSystemInfos().Skip(1).Any()) throw new InvalidDataException(Stale);
            return path;
        }
        if(ReadOwner(path,CloudNative.RootIdentity(folder)) is not {} shortcut)
        {
            // A damaged link must not turn into a backup of desktop.ini and
            // target.lnk or a sync of an unverified destination.
            if(File.Exists(Path.Combine(path,Link))) throw new InvalidDataException(Stale);
            return path;
        }
        if(!shortcut.HasLink) throw new InvalidDataException(Stale);
        foreach(var entry in sources)
        {
            string target=Path.TrimEndingDirectorySeparator(entry.Path);
            if(!Separate(root,target) || !Directory.Exists(target)) continue;
            using var pin=CloudNative.LockRoot(target);
            string identity=CloudNative.RootIdentity(pin);
            if((entry.Identity==null || entry.Identity==identity) && Id(target,identity)==shortcut.Id &&
               Same.Equals(CloudNative.FinalPath(pin),target) && new DirectoryInfo(target).LinkTarget==null)
                return target;
        }
        throw new InvalidDataException(Stale);
    }

    private static bool StagingName(string name)=>name.Length==39 &&
        name.StartsWith(".NoTFS-",StringComparison.OrdinalIgnoreCase) && Guid.TryParseExact(name.AsSpan(7),"N",out _);

    internal static bool Update(string root,IEnumerable<ExplorerSource> sources,Action<string>? notify=null)
    {
        root=Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var entries=sources.ToArray();
        if(entries.Length==0 && !Directory.Exists(root)) return false;
        Directory.CreateDirectory(root);
        using var pin=CloudNative.LockRoot(root);
        if(File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint) || !Same.Equals(CloudNative.FinalPath(pin),root))
            throw new IOException(Problem);
        var pending=new Dictionary<string,(string Path,string Identity)>();
        var offline=new HashSet<string>();
        var staged=new Dictionary<string,(string Path,string Owner)>();
        bool changed=false,failed=false;
        foreach(var entry in entries)
        {
            string path=Path.TrimEndingDirectorySeparator(entry.Path);
            if(!ExplorerIntegration.LocalPath(path)) continue;
            try
            {
                path=Path.GetFullPath(path);
                if(!Separate(root,path)) continue;
                using var source=CloudNative.LockRoot(path);
                string identity=CloudNative.RootIdentity(source);
                if(!Same.Equals(CloudNative.FinalPath(source),path) || new DirectoryInfo(path).LinkTarget!=null ||
                   entry.Identity!=null && entry.Identity!=identity) continue;
                pending.TryAdd(Id(path,identity),(path,identity));
            }
            catch(IOException e) when(e is DirectoryNotFoundException || (e.HResult&0xffff) is 2 or 3 or 15 or 21 or 55 or 1167)
            {
                // A disconnected drive is not a detach. Only keep an existing
                // alias with this exact path and saved volume/file identity.
                if(entry.Identity!=null) offline.Add(Id(path,entry.Identity));
            }
            catch(Exception e) when(e is IOException or UnauthorizedAccessException)
            {
                if(entry.Identity!=null) offline.Add(Id(path,entry.Identity));
                failed=true;
            }
        }

        // Real chat catalogs, TFS Cloud and Recovery are already physical
        // children. Never walk into them or read their placeholders.
        var unreadable=new HashSet<string>(Same);
        // Process final names before remnants from an interrupted publish.
        foreach(var item in new DirectoryInfo(root).EnumerateDirectories().OrderBy(i=>StagingName(i.Name)))
        {
            try
            {
                if(!CanBeShortcut(item) || !File.Exists(Path.Combine(item.FullName,Meta))) continue;
                using(var child=CloudNative.LockRoot(item.FullName))
                {
                    string owner=CloudNative.RootIdentity(child);
                    if(!Same.Equals(CloudNative.FinalPath(child),item.FullName) ||
                        ReadOwner(item.FullName,owner) is not {} shortcut) continue;
                    if(offline.Contains(shortcut.Id)) continue;
                    if(shortcut.HasLink && StagingName(item.Name) && pending.TryGetValue(shortcut.Id,out var source) &&
                        !Same.Equals(item.Name,Path.GetFileName(source.Path)) && staged.TryAdd(shortcut.Id,(item.FullName,owner)))
                        continue;
                    if(shortcut.HasLink && !staged.ContainsKey(shortcut.Id) && pending.Remove(shortcut.Id))
                    {
                        if(!item.Attributes.HasFlag(FileAttributes.ReadOnly))
                        {
                            item.Attributes|=FileAttributes.ReadOnly;
                            changed=true;
                        }
                        continue;
                    }
                    if(shortcut.HasLink) File.Delete(Path.Combine(item.FullName,Link));
                    File.Delete(Path.Combine(item.FullName,Meta));
                    item.Attributes&=~FileAttributes.ReadOnly;
                }
                item.Delete(recursive:false);
                changed=true;
            }
            catch(InvalidDataException) { /* Unrecognized metadata is not ours. */ }
            catch(Exception e) when(e is IOException or UnauthorizedAccessException)
            {
                // A locked alias is not a name collision. Defer that name
                // until ownership can be checked, and still publish siblings.
                unreadable.Add(item.Name);
                failed=true;
            }
        }

        foreach(var (id,entry) in pending)
        {
            try
            {
                using var source=CloudNative.LockRoot(entry.Path);
                if(CloudNative.RootIdentity(source)!=entry.Identity || !Same.Equals(CloudNative.FinalPath(source),entry.Path))
                    throw new IOException();
                string leaf=Path.GetFileName(entry.Path);
                if(leaf.Length>80) leaf=leaf[..(char.IsHighSurrogate(leaf[79])?79:80)].TrimEnd(' ','.');
                if(unreadable.Any(name=>Same.Equals(name,leaf) ||
                    name.StartsWith(leaf+" (NoTFS",StringComparison.OrdinalIgnoreCase))) continue;
                string label=leaf;
                for(int n=1;Same.Equals(label,"Recovery") || Same.Equals(label,"TFS Cloud") ||
                    Path.Exists(Path.Combine(root,label));n++)
                {
                    if(n>128) throw new IOException();
                    label=n==1 ? $"{leaf} (NoTFS)" : $"{leaf} (NoTFS {n})";
                }
                if(staged.TryGetValue(id,out var prior)) Publish(prior.Path,Path.Combine(root,label),prior.Owner);
                else Create(root,label,entry.Path,id);
                changed=true;
            }
            catch(Exception e) when(e is IOException or UnauthorizedAccessException or COMException or InvalidDataException)
            { failed=true; }
        }
        // A locked item must not hide a successful change elsewhere in the library.
        if(changed) notify?.Invoke(root);
        if(failed) throw new IOException(Problem);
        return changed;
    }

    // IShellLinkW vtable order is fixed by shobjidl_core.h. Use the system
    // shell directly without WSH, PowerShell, elevation or a shell extension.
    private static class ShellLink
    {
        [ComImport,Guid("000214F9-0000-0000-C000-000000000046"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellLinkW
        {
            void GetPath(nint file,int size,nint data,uint flags);
            void GetIDList(out nint pidl);
            void SetIDList(nint pidl);
            void GetDescription(nint text,int size);
            void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string text);
            void GetWorkingDirectory(nint text,int size);
            void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string text);
            void GetArguments(nint text,int size);
            void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string text);
            void GetHotkey(out ushort key);
            void SetHotkey(ushort key);
            void GetShowCmd(out int show);
            void SetShowCmd(int show);
            void GetIconLocation(nint file,int size,out int index);
            void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string text,int index);
            void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string text,uint reserved);
            void Resolve(nint window,uint flags);
            void SetPath([MarshalAs(UnmanagedType.LPWStr)] string text);
        }

        internal static void Save(string path,string link)
        {
            var type=Type.GetTypeFromCLSID(new Guid("00021401-0000-0000-C000-000000000046"),throwOnError:true)!;
            var shell=(IShellLinkW)Activator.CreateInstance(type)!;
            try
            {
                shell.SetPath(path);
                ((IPersistFile)shell).Save(link,true);
            }
            finally {Marshal.FinalReleaseComObject(shell);}
        }
    }
}
