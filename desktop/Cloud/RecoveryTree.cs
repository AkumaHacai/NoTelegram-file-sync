using System.Security.Cryptography;
using System.Text.Json;

namespace TfsDesktop;

internal sealed record TreeItem(long Author,long Id,string Name,long Size,long Date,string? Tree,long Root,long Parent,string Digest,string Token)
{
    internal bool DirectoryEntry => Size==0 && Name==DriveFile.DirectoryMarker;
    internal bool Restricted => (Tree ?? Name).Split('/').Any(DriveLink.RequiresConfirmation);
}
internal sealed record TreePage(TreeItem[] Files,long? Next);
internal sealed record TreePlan(long Chat,long Author,TreeItem[] Files)
{
    internal static TreePlan[] Build(long chat,IEnumerable<TreeItem> history)
    {
        if(chat>0) throw new InvalidDataException();
        List<TreePlan> plans=[];
        foreach(var group in history.GroupBy(f=>f.Author))
        {
            Dictionary<long,TreeItem> known=[];
            Dictionary<string,TreeItem> latest=new(StringComparer.OrdinalIgnoreCase);
            foreach(var item in group.OrderBy(f=>f.Id))
            {
                if(item.Author<=0 || item.Id<=0 || item.Size<0 || item.Size==0 && item.Digest!=DriveFile.EmptyDigest || item.Date<=0 || item.Date>=253402300800 ||
                   item.Token.Length!=64 || !item.Token.All(char.IsAsciiHexDigit) ||
                   item.Digest.Length!=64 || !item.Digest.All(char.IsAsciiHexDigit)) throw new InvalidDataException();
                var path=item.Tree;
                if(item.Parent!=0)
                {
                    if(item.Parent>=item.Id || item.Root<=0 || item.Root>item.Parent) throw new InvalidDataException();
                    // Older edits have no path. Inherit only from the same
                    // author's original message in this chat.
                    if(known.TryGetValue(item.Root,out var original) && original.Root==item.Root && original.Name==item.Name)
                    {
                        if(path!=null && path!=original.Tree) throw new InvalidDataException();
                        path=original.Tree;
                    }
                }
                else if(item.Root!=item.Id) throw new InvalidDataException();
                if(path==null) continue;
                var parts=path.Split('/');
                if(parts.Length is <2 or >65 || parts[^1]!=item.Name ||
                    !(DriveLink.HistoryName(item.Name) || FileReview.SecretLeaf(item.Name)) ||
                    !parts.SkipLast(1).All(DriveLink.HistoryDirectory))
                    throw new InvalidDataException();
                var record=item with{Tree=path};
                if(known.TryGetValue(item.Id,out var prior) && prior!=record) throw new InvalidDataException();
                known[item.Id]=record;
                latest[path]=record;
            }
            if(latest.Count==0) continue;
            foreach(string path in latest.Keys)
            {
                for(int end=path.IndexOf('/');end>=0;end=path.IndexOf('/',end+1))
                    if(latest.ContainsKey(path[..end])) throw new InvalidDataException();
            }
            plans.Add(new(chat,group.Key,latest.Values.OrderBy(f=>f.Tree,StringComparer.Ordinal).ToArray()));
        }
        return plans.ToArray();
    }

    internal static bool SafeSegment(string part)=>CloudDoc.ValidName(part) && BackupSegment(part);

    internal static bool BackupSegment(string part)
    {
        if(!CloudDoc.PlainName(part,allowDot:true) || part.Contains('\\') || part.Contains(':') || part.Any(char.IsControl)) return false;
        string stem=part.Split('.')[0].TrimEnd().ToUpperInvariant();
        return stem is not ("CON" or "NUL" or "AUX" or "PRN" or "CONIN$" or "CONOUT$") &&
            !(stem.Length==4 && (stem.StartsWith("COM",StringComparison.Ordinal) || stem.StartsWith("LPT",StringComparison.Ordinal))
            && "0123456789¹²³".Contains(stem[3]));
    }

    internal string FolderName(string profile)
    {
        var date=DateTimeOffset.FromUnixTimeSeconds(Files.Max(f=>f.Date)).UtcDateTime;
        return date.ToString("yyyy-MM-dd HH-mm",System.Globalization.CultureInfo.InvariantCulture)+" UTC - "+Scope(profile)[^12..];
    }

    internal string Scope(string profile) => "tree-"+profile+"-"+Convert.ToHexString(
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this)))[..24];
}

// A snapshot has no watcher, import, put or eviction operation. Local changes
// are private. Different authors and different source snapshots never overlay.
internal sealed class RecoveryTree : IDisposable
{
    internal delegate Task Reader(long chat,TreeItem file,Func<string,Task> consume,CancellationToken cancel);
    private readonly CloudConnection connection;
    internal string Root {get;}
    internal TreePlan Plan {get;}

    internal static TreePlan Load(string index,string profile,RecoveryDestination? destination=null)
    {
        using var stream=File.OpenRead(index);
        if(stream.Length>64*1024*1024) throw new InvalidDataException();
        var data=JsonSerializer.Deserialize<TreePlan>(stream) ?? throw new InvalidDataException();
        var plan=TreePlan.Build(data.Chat,data.Files).Single();
        if(data.Author!=plan.Author || Path.GetFileName(index)!=(destination?.Scope(plan,profile)??plan.Scope(profile))+".json") throw new InvalidDataException();
        return plan;
    }

    internal RecoveryTree(string home,string prefs,string profile,TreePlan plan,Reader read,Action<Exception> error,
        bool resume=false,bool allowRestricted=false,RecoveryDestination? destination=null,string? existingIdentity=null)
    {
        // Keep the full snapshot identity on disk. Only approved files can be fetched or repaired.
        Plan=allowRestricted ? plan : plan with {Files=plan.Files.Where(f=>!f.Restricted).ToArray()};
        string scope=destination?.Scope(plan,profile)??plan.Scope(profile);
        string index=Path.Combine(prefs,scope+".json");
        using var selected=destination?.Lock();
        var folder=destination?.Folder??Path.Combine(home,"Recovery");
        Root=destination?.Root(plan,profile)??Path.Combine(folder,plan.FolderName(profile));
        if(resume && (!File.Exists(index) || !Directory.Exists(Root))) throw new DirectoryNotFoundException();
        if(new DriveInfo(Path.GetPathRoot(folder)!).DriveFormat!="NTFS") throw new IOException();
        using var parent=destination==null?Pin(home):null;
        using var recovery=Pin(folder);
        if(Directory.Exists(Root) && new DirectoryInfo(Root).LinkTarget!=null) throw new IOException();
        Directory.CreateDirectory(Root);
        using var rootPin=CloudNative.LockRoot(Root);
        if(existingIdentity!=null && CloudNative.RootIdentity(rootPin)!=existingIdentity) throw new IOException();
        var map=Plan.Files.ToDictionary(f=>f.Token.ToUpperInvariant());
        connection=new CloudConnection(Root,scope,(key,size,consume,cancel)=>
        {
            if(!map.TryGetValue(key,out var item) || size!=item.Size) throw new InvalidDataException();
            return read(plan.Chat,item,consume,cancel);
        },error,reconnect:resume);
        try
        {
            if(!resume)
            {
                Directory.CreateDirectory(prefs);
                string tmp=index+"."+Guid.NewGuid().ToString("N")+".tmp";
                try
                {
                    using(var output=new FileStream(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                    {
                        JsonSerializer.Serialize(output,plan);
                        if(output.Length>64*1024*1024) throw new InvalidDataException();
                        output.Flush(true);
                    }
                    File.Move(tmp,index,true);
                }
                finally {File.Delete(tmp);}
            }
            Repair();
        }
        catch {connection.Dispose();throw;}
    }

    private static IDisposable Pin(string path)
    {
        Directory.CreateDirectory(path);
        var pin=CloudNative.LockRoot(path);
        try
        {
            if(File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
            return pin;
        }
        catch {pin.Dispose();throw;}
    }

    internal void Repair()
    {
        foreach(var file in Plan.Files) Project(file);
    }

    private sealed class Branch : IDisposable
    {
        private readonly Stack<IDisposable> pins=new();
        internal string DirectoryPath {get;}
        internal Branch(string root,TreeItem item)
        {
            try
            {
                foreach(var segment in item.Tree!.Split('/').SkipLast(1))
                {
                    root=Path.Combine(root,segment);
                    pins.Push(Pin(root));
                }
                DirectoryPath=root;
            }
            catch { Dispose();throw; }
        }
        public void Dispose(){while(pins.TryPop(out var pin)) pin.Dispose();}
    }

    private void Project(TreeItem item)
    {
            using var branch=new Branch(Root,item);
            if(item.DirectoryEntry) return;
            var dir=branch.DirectoryPath;
            string target=Path.Combine(dir,item.Name);
            if(Path.Exists(target))
            {
                if(Directory.Exists(target)) throw new IOException();
                // A local editor may have replaced this file. Never overwrite it.
                var state=CloudNative.Inspect(target);
                if(state.Identity!=null && state.Identity!=item.Token.ToUpperInvariant()) throw new IOException();
                return;
            }
            if(item.Size==0)
            {
                using var empty=File.Open(target,FileMode.CreateNew,FileAccess.Write,FileShare.None);
                return;
            }
            CloudNative.Create(dir,item.Name,item.Token.ToUpperInvariant(),item.Size,item.Date);
    }

    internal async Task DownloadAll(IProgress<int> progress)
    {
        int done=0;
        foreach(var file in Plan.Files)
        {
            TransferJob.Current.Value?.Token.ThrowIfCancellationRequested();
            using var branch=new Branch(Root,file);
            if(file.DirectoryEntry || file.Size==0) {progress.Report(++done);continue;}
            var path=Path.Combine(branch.DirectoryPath,file.Name);
            var state=CloudNative.Inspect(path);
            if(state.Offline)
            {
                if(state.Identity!=file.Token.ToUpperInvariant()) throw new IOException();
                await connection.Hydrate(path,file.Token.ToUpperInvariant(),file.Size);
            }
            progress.Report(++done);
        }
    }

    public void Dispose()=>connection.Dispose();
    internal Task StopAsync(){ Dispose(); return connection.Drained; }
}

internal sealed partial class DriveClient
{


    internal async Task<TreePlan[]> ReadTrees(long chat,Action<int> progress)
    {
        long? before=null;
        List<TreeItem> items=[];
        for(int page=0;page<10000;page++)
        {
            var result=(await RequestAsync(new {op="treepage",chat,before,include_restricted=true}).ConfigureAwait(false)).Deserialize<TreePage>(Json)
                ?? throw new InvalidDataException();
            items.AddRange(result.Files);
            if(items.Count>100000) throw new InvalidDataException();
            progress(items.Count);
            if(result.Next==null) return TreePlan.Build(chat,items);
            if(result.Next<=0 || result.Next>=before) throw new InvalidDataException();
            before=result.Next;
        }
        throw new InvalidDataException();
    }

    internal Task ReadTreeFile(long chat,TreeItem item,Func<string,Task> consume,CancellationToken token,string folder,bool allowRestricted) =>
        Provider(chat,item.Name,false,token,async ()=>
    {
        bool restricted=item.Restricted;
        if(restricted && !allowRestricted || !Path.IsPathFullyQualified(folder)) throw new InvalidDataException();
        var reply=await RequestAsync(new {op="treeget",folder,chat,author=item.Author,id=item.Id,token=item.Token,allow_restricted=restricted},token);
        var path=reply.GetProperty("path").GetString() ?? throw new InvalidDataException();
        try
        {
            path=CheckedTemporaryPath(path,folder,"cloud-");
            token.ThrowIfCancellationRequested();
            if(reply.GetProperty("token").GetString()!=item.Token || Path.GetFileName(path)!=item.Name ||
                File.GetAttributes(Path.GetDirectoryName(path)!).HasFlag(FileAttributes.ReparsePoint) ||
                File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint) || new FileInfo(path).Length!=item.Size)
                throw new InvalidDataException();
            TransferJob.Current.Value?.Token.ThrowIfCancellationRequested();
            await consume(path);
            return true;
        }
        finally {await RequestAsync(new {op="treerelease",path},cleanup:true);}
    });
}
