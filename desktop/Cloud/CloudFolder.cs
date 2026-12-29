using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TfsDesktop;

// Imports are scoped to a confirmed local root. Existing documents always use
// the versioned write-back path, including atomic editor replacements.
internal sealed partial class CloudFolder : IDisposable
{
    internal sealed record Entry(string Name,CloudDoc Doc,CloudDoc? Pending=null,string? Snapshot=null,CloudDoc? Advancing=null);
    private readonly Dictionary<string,Entry> files=new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string,CloudDoc> identities=new();
    private readonly Dictionary<long,Entry> catalogEntries=[];
    private readonly SemaphoreSlim operations=new(1,1);
    private readonly CancellationTokenSource stop=new();
    private readonly string scope, manifest;
    private readonly ICloudStore store;
    private readonly CloudConnection connection;
    private readonly Action<Exception?> status;
    internal event Action<Entry>? VersionVerified;
    internal event Action<string,bool>? Transferring;
    internal event Action<string,Entry?,Schedule?>? FileBusy;
    private readonly long limit;
    internal bool SelectedFolder {get;}
    private readonly bool catalog;
    private long? cursor;
    private FileSystemWatcher? watcher;
    private int changed=1;
    private long lastWrite;
    internal sealed class Schedule(int minutes)
    {
        internal int Minutes=>minutes;
        internal long Due=Environment.TickCount64+minutes*60000L;
    }
    private volatile Schedule? freeing;
    internal Schedule? FreeSchedule=>freeing;
    internal int FreeMinutes=>freeing?.Minutes ?? 0;
    internal void SetFreeInterval(int minutes)
    {
        if(catalog || !FileAutomation.ValidInterval(minutes)) throw new InvalidDataException();
        freeing=minutes==0 ? null : new(minutes);
    }

    internal async Task<int> FreeIfDue(long now)
    {
        var plan=freeing;
        if(plan==null || now<plan.Due) return 0;
        try { return await Scan(true,null,true,plan); }
        finally
        {
            plan.Due=Math.Max(now,Environment.TickCount64)+plan.Minutes*60000L;
        }
    }
    private readonly HashSet<long> pagination=[];
    internal string Root {get;}
    internal string RootId=>connection.RootId;
    internal int Count => files.Count;
    internal bool More => cursor.HasValue;

    internal CloudFolder(string root,string preferences,string scope,ICloudStore store,long limit,Action<Exception?> status,bool selected=false,bool resume=false,bool catalog=false)
    {
        if(catalog && selected) throw new ArgumentException(nameof(selected));
        this.catalog=catalog;
        Root=root;
        SelectedFolder=selected;
        if((selected || resume) && !Directory.Exists(root)) throw new DirectoryNotFoundException();
        this.scope=scope;
        this.store=store;
        this.limit=limit;
        this.status=status;
        if(!OperatingSystem.IsWindows() || !Environment.Is64BitProcess || new DriveInfo(Path.GetPathRoot(root)!).DriveFormat!="NTFS")
            throw new IOException("NTFS");
        Directory.CreateDirectory(preferences);
        manifest=Path.Combine(preferences,$"cloud-{scope}.json");
        if(File.Exists(Checkpoint))
        {
            ReadManifest(Checkpoint);
            CommitIndex(()=>File.Delete(Mirror));
            MoveIndex(Checkpoint,manifest);
        }
        bool recover=false, migrate=false;
        if(File.Exists(manifest) || File.Exists(Mirror) || resume)
        {
            Entry[] entries;
            try { entries=ReadManifest(manifest); }
            catch(Exception e) when(e is FileNotFoundException or JsonException or InvalidDataException)
            {
                if(!File.Exists(Mirror)) throw;
                entries=ReadManifest(Mirror);
                recover=true;
            }
            // v0.2.0 appended a new mapping when a message lost its version caption.
            foreach(var stored in entries)
            {
                var entry=stored;
                if(stored.Advancing is {} next)
                {
                    using var parents=Parents.Existing(Root,stored.Name);
                    var path=Path.Combine(Root,stored.Name);
                    bool exists=parents!=null && File.Exists(path);
                    var identity=exists ? CloudNative.Inspect(path).Identity : null;
                    if(identity==Key(next)) entry=new(stored.Name,next);
                    else if(catalog)
                    {
                        if(exists && identity!=Key(stored.Doc)) throw new InvalidDataException();
                        entry=stored with {Advancing=null};
                    }
                    // Otherwise Scan finishes the switch. A busy, moved or
                    // missing file must not keep the whole folder offline.
                    migrate|=entry!=stored;
                }
                if(catalog && catalogEntries.TryGetValue(entry.Doc.Id,out var prior))
                {
                    files.Remove(prior.Name);
                    migrate=true;
                }
                files.Add(entry.Name,entry);
                Remember(entry);
            }
        }
        Directory.CreateDirectory(root);
        if(new DirectoryInfo(root).LinkTarget!=null) throw new IOException();
        connection=new CloudConnection(root,scope,Fetch,e=>status(e),selected || catalog,resume || selected && files.Count>0);
        try
        {
            if(recover) ReplaceFile(manifest,JsonSerializer.SerializeToUtf8Bytes(files.Values),MoveIndex);
            if(migrate || !File.Exists(manifest)) Persist();
            else if(!File.Exists(Mirror)) ReplaceFile(Mirror,File.ReadAllBytes(manifest),MoveIndex);
            // A crash can leave a committed catalog before Windows created its files.
            if(catalog)
                foreach(var entry in files.Values)
                {
                    if(Path.Exists(Path.Combine(Root,entry.Name))) continue;
                    try { EnsurePlaceholder(entry); }
                    catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { status(ex); }
                }
        }
        catch { connection.Dispose(); throw; }
    }

    private string Key(CloudDoc doc) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        FormattableString.Invariant($"tfs1/{scope}/{doc.Root}/{doc.Id}/{doc.Version}"))));
    private void Remember(Entry entry)
    {
        var key=Key(entry.Doc);
        if(catalog)
        {
            if(catalogEntries.TryGetValue(entry.Doc.Id,out var prior))
            {
                var previous=Key(prior.Doc);
                if(previous!=key) identities.TryRemove(previous,out _);
            }
            catalogEntries[entry.Doc.Id]=entry;
        }
        identities[key]=entry.Doc;
        if(entry.Pending!=null) identities[Key(entry.Pending)]=entry.Pending;
        if(entry.Advancing!=null) identities[Key(entry.Advancing)]=entry.Advancing;
    }

    private string Mirror => manifest+".recovery";
    private string Checkpoint => manifest+".pending";
    private bool unsaved;
    private const int MaxIndex=64*1024*1024;
    private Entry[] ReadManifest(string path)
    {
        using var input=File.OpenRead(path);
        if(input.Length>MaxIndex) throw new InvalidDataException();
        var entries=JsonSerializer.Deserialize<Entry[]>(input) ?? throw new InvalidDataException();
        HashSet<string> seen=new(StringComparer.OrdinalIgnoreCase);
        foreach(var entry in entries)
        {
            if(entry?.Doc?.Valid!=true || string.IsNullOrEmpty(entry.Name) || !ValidEntry(entry) || !seen.Add(entry.Name) ||
                entry.Advancing is {} next && (entry.Pending!=null || !next.Valid || next.Id<=entry.Doc.Id ||
                    next.Name!=entry.Doc.Name || next.Series!=entry.Doc.Series && next.Root!=entry.Doc.Root) ||
                entry.Pending is {} pending && (!pending.Valid || pending.Root!=entry.Doc.Root ||
                    pending.Parent!=entry.Doc.Id || pending.Name!=entry.Doc.Name || entry.Snapshot?.Length!=64))
                throw new InvalidDataException();
        }
        return entries;
    }

    // A reader without delete sharing can briefly block replacement on
    // NTFS. Retry only the local rename or delete, never an upload. A
    // lasting lock must still fail before the file can be marked clean.
    private static void CommitIndex(Action commit)
    {
        for(int delay=15;;delay*=2)
        {
            try { commit(); return; }
            catch(Exception e) when(delay<=120 &&
                (e is UnauthorizedAccessException || e is IOException io && CloudNative.Busy(io)))
            {
                Thread.Sleep(delay);
            }
        }
    }

    private static void MoveIndex(string source,string destination)=>
        CommitIndex(()=>File.Move(source,destination,true));

    internal static void ReplaceFile(string path,byte[] bytes,Action<string,string>? publish=null)
    {
        string tmp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            using(var stream=new FileStream(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(true);
            }
            if(publish==null) File.Move(tmp,path,true);
            else publish(tmp,path);
        }
        finally { File.Delete(tmp); }
    }

    private void Persist(bool checkpoint=false)
    {
        var bytes=JsonSerializer.SerializeToUtf8Bytes(files.Values);
        if(bytes.Length>MaxIndex) throw new InvalidDataException();
        // Never allow an older mirror to roll back a pending revision. If
        // interrupted between moves the primary is authoritative on restart.
        // Keep the receipt across a restart even if another program locks the index.
        if(checkpoint) ReplaceFile(Checkpoint,bytes,MoveIndex);
        CommitIndex(()=>File.Delete(Mirror));
        if(checkpoint) MoveIndex(Checkpoint,manifest);
        else ReplaceFile(manifest,bytes,MoveIndex);
        ReplaceFile(Mirror,bytes,MoveIndex);
        unsaved=false;
    }

    private void FlushJournal()
    {
        if(unsaved) Persist(checkpoint:true);
    }
    private void Save(Entry entry)
    {
        FlushJournal();
        unsaved=true;
        files[entry.Name]=entry;
        Remember(entry);
        Persist(entry.Pending!=null);
    }

    private Task Fetch(string identity,long size,Func<string,Task> consume,CancellationToken cancel)
    {
        if(!identities.TryGetValue(identity,out var doc) || doc.Size!=size) throw new InvalidDataException();
        return store.Read(doc,consume,cancel,fresh:false);
    }

    private bool ValidEntry(Entry entry) => catalog ? DriveLink.ValidCatalogName(entry.Name) &&
        DriveLink.ValidCatalogName(entry.Doc.Name) && entry.Pending==null &&
        Path.GetExtension(entry.Name).Equals(Path.GetExtension(entry.Doc.Name),StringComparison.OrdinalIgnoreCase) :
        !SelectedFolder ? CloudDoc.ValidName(entry.Name) :
        entry.Name.Split('/').All(CloudDoc.ValidName) && Path.GetFileName(entry.Name)==entry.Doc.Name;

    // Keep parent directories stable across the final open, including editor
    // replacements. Never follow a junction out of the selected tree.
    private sealed class Parents : IDisposable
    {
        private readonly Stack<IDisposable> pins=new();
        internal static Parents? Existing(string root,string relative)
        {
            try { return new Parents(root,relative); }
            catch(DirectoryNotFoundException) { return null; }
        }
        internal Parents(string root,string relative)
        {
            try
            {
                foreach(string segment in relative.Split('/').SkipLast(1))
                {
                    root=Path.Combine(root,segment);
                    pins.Push(CloudNative.LockRoot(root));
                    if(File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
                }
            }
            catch { Dispose(); throw; }
        }
        public void Dispose(){ while(pins.TryPop(out var pin)) pin.Dispose(); }
    }

    internal static IDisposable? PinParents(string root,string relative)=>Parents.Existing(root,relative);

    internal static bool ProbeBusy(string root,string relative,bool cloud)
    {
        if(!relative.Split('/').All(TreePlan.BackupSegment)) throw new InvalidDataException();
        using var parents=Parents.Existing(root,relative);
        if(parents==null) throw new DirectoryNotFoundException();
        return CloudNative.InUse(Path.Combine(root,relative),cloud);
    }

    // A rename keeps the placeholder identity, including for online-only
    // files. Match metadata once per pass. Do not follow directory junctions
    // or change the name recorded in the document's version history.
    private Dictionary<string,Rename> FindRenamed(ICollection<Entry>? entries=null)
    {
        Dictionary<string,Rename> found=new(StringComparer.OrdinalIgnoreCase);
        entries??=files.Values;
        if(entries.Count==0 || catalog) return found;
        Dictionary<string,string> known=new(StringComparer.Ordinal);
        foreach(var entry in entries)
        {
            known[Key(entry.Doc)]=entry.Name;
            if(entry.Pending!=null) known[Key(entry.Pending)]=entry.Name;
            if(entry.Advancing!=null) known[Key(entry.Advancing)]=entry.Name;
        }
        var pending=new Stack<(string Path,bool Allowed)>();
        pending.Push((Root,true));
        while(pending.TryPop(out var dir))
        {
            stop.Token.ThrowIfCancellationRequested();
            try
            {
                using var pins=new Parents(Root,Path.GetRelativePath(Root,Path.Combine(dir.Path,"leaf")).Replace('\\','/'));
                foreach(var info in new DirectoryInfo(dir.Path).EnumerateFileSystemInfos())
                {
                    stop.Token.ThrowIfCancellationRequested();
                    bool allowed=dir.Allowed && (info.Attributes & (FileAttributes.Hidden|FileAttributes.System))==0;
                    if(info is DirectoryInfo)
                    {
                        if(!info.Attributes.HasFlag(FileAttributes.ReparsePoint)) pending.Push((info.FullName,allowed));
                        continue;
                    }
                    if(!info.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                    string relative=Path.GetRelativePath(Root,info.FullName).Replace('\\','/');
                    try
                    {
                        if(CloudNative.Inspect(info.FullName).Identity is not {} key || !known.TryGetValue(key,out var name)
                            || StringComparer.OrdinalIgnoreCase.Equals(name,relative)) continue;
                        allowed&=relative.Length<=950 && relative.Split('/').All(Candidate);
                        if(!found.TryAdd(name,new(relative,name,allowed)))
                            found[name]=found[name] with {Ambiguous=true};
                    }
                    catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {}
                }
            }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {}
        }
        return found;
    }

    private const string NameConflict="Конфликт имён. Локальные файлы сохранены.";
    private bool Matches(Entry entry,string? key)=>key==Key(entry.Doc) || entry.Pending!=null && key==Key(entry.Pending);
    private bool RemoteOnly(Entry entry,CloudNative.State state)=>state.Offline && !state.Modified &&
        entry.Pending==null && state.Size==entry.Doc.Size && state.Identity==Key(entry.Doc);

    private string? Locate(Entry entry,Dictionary<string,Rename> moves)
    {
        if(!moves.TryGetValue(entry.Name,out var move)) return entry.Name;
        if(move.Ambiguous || files.ContainsKey(move.Current)) throw new InvalidOperationException(NameConflict);
        using var parents=Parents.Existing(Root,entry.Name);
        if(parents!=null && Path.Exists(Path.Combine(Root,entry.Name)))
        {
            // Editors can park the old placeholder as a backup while replacing
            // the document. Never treat a second eligible path as that backup.
            if(!move.Allowed) return entry.Name;
            throw new InvalidOperationException(NameConflict);
        }
        return move.Allowed ? move.Current : null;
    }

    // A watcher is only a wakeup. Re-enumeration also handles directory moves,
    // missed events and files copied while the application was closed.
    private readonly Dictionary<string,(long Size,long Write,long Retry)> attempts=new(StringComparer.OrdinalIgnoreCase);
    // Keep retries per file. A missing receipt must not make every watcher
    // notification re-read the chat, or delay other files in this folder.
    private readonly Dictionary<string,(long Due,int Delay)> delayed=new(StringComparer.OrdinalIgnoreCase);
    internal static int NextDelay(int previous)=>previous switch {0=>30,30=>60,60=>300,_=>900};
    // Only the scan owns the retry times. The UI needs one stable bit per
    // folder, including during cooldown or while other documents succeed.
    private volatile bool needsAttention;
    internal bool NeedsAttention=>needsAttention;
    internal event Action? AttentionChanged;
    private void Defer(string name)
    {
        int seconds=NextDelay(delayed.GetValueOrDefault(name).Delay);
        delayed[name]=(Environment.TickCount64+seconds*1000L,seconds);
        if(needsAttention) return;
        needsAttention=true;
        AttentionChanged?.Invoke();
    }
    private void Confirmed(string name)
    {
        if(!delayed.Remove(name) || delayed.Count!=0) return;
        needsAttention=false;
        AttentionChanged?.Invoke();
    }
    // A deleted or renamed document has nothing left to send again. Keep the
    // warning if the drive is gone or Windows still tracks the moved file.
    private void ForgetMissing(Dictionary<string,Rename> moves)
    {
        if(!Directory.Exists(Root)) return;
        foreach(var name in delayed.Keys.ToArray())
            if(!moves.ContainsKey(name) && !File.Exists(Path.Combine(Root,name))) Confirmed(name);
    }

    // After a limit or an outage automatic passes wait here. A manual check, a
    // resumed queue or a restored network does not.
    private long hold;
    private int holdDelay;
    private string? stalled;
    // A limit, lost access or an outage affects every file. If the same file
    // fails twice in a row, treat it as a local error and try the others.
    private bool StopsBatch(Exception e,string name)
    {
        if(e is not RejectedDriveException && (e is not TemporaryDriveException || stalled==name)) return false;
        stalled=name;
        return true;
    }
    // Merge quick saves, but an autosave timer cannot postpone a version forever.
    private readonly Dictionary<string,long> settling=new(StringComparer.OrdinalIgnoreCase);
    internal static bool Settling(double idleSeconds,long waitedMs)=>idleSeconds is >=0 and <30 && waitedMs<300_000;
    private bool Waiting(string name)=>delayed.TryGetValue(name,out var retry) && Environment.TickCount64<retry.Due;
    internal sealed record Rename(string Current,string Original,bool Allowed=true,bool Ambiguous=false);
    private volatile Rename? renamed;
    internal Rename? Renamed=>renamed;
    internal event Action<Rename>? RenameFound;
    internal static bool Candidate(string name) => DriveLink.SafeDocument(name) &&
        !name.Equals(DriveFile.DirectoryMarker,StringComparison.OrdinalIgnoreCase) &&
        !name.StartsWith('~') && !name.StartsWith('$') && !name.EndsWith('~') &&
        name.ToLowerInvariant() is not ("pg_version" or "ibdata1" or "aria_log_control" or "id_rsa" or "id_dsa" or "id_ed25519" or "id_ecdsa"
            or "credentials" or "credentials.json" or "secrets.json" or "logins.json" or "login data" or "cookies" or "web data") &&
        !name.EndsWith("-wal",StringComparison.OrdinalIgnoreCase) && !name.EndsWith("-shm",StringComparison.OrdinalIgnoreCase) &&
        Path.GetExtension(name).ToLowerInvariant() is not (".tmp" or ".crdownload" or ".part" or ".partial" or ".swp" or ".download" or ".bak"
            or ".lock" or ".lck" or ".laccdb" or ".ldb" or ".dwl" or ".dwl2" or ".db" or ".sqlite" or ".db3" or ".sqlite3" or ".s3db" or ".sl3"
            or ".mdb" or ".accdb" or ".myd" or ".myi" or ".frm" or ".mdf" or ".ndf" or ".ldf" or ".ibd" or ".pst" or ".ost"
            or ".vhd" or ".vhdx" or ".avhdx" or ".vmdk" or ".vdi" or ".qcow2" or ".vmem" or ".vmsn")
        && !DatabaseJournal(name);

    private static bool DatabaseJournal(string name)
    {
        var extension=Path.GetExtension(name);
        int dash=extension.IndexOf('-');
        return dash>0 && extension[..dash].ToLowerInvariant() is ".db" or ".sqlite" or ".sqlite3" or ".db3" or ".s3db" or ".sl3"
            && extension[(dash+1)..].ToLowerInvariant() is "wal" or "shm" or "journal";
    }

    private IEnumerable<(string Path,long Size)> NewPaths(string[]? retry,bool automatic)
    {
        var options=new EnumerationOptions { RecurseSubdirectories=true,MaxRecursionDepth=63,
            AttributesToSkip=FileAttributes.Hidden|FileAttributes.System|FileAttributes.ReparsePoint|FileAttributes.Offline,
            IgnoreInaccessible=true };
        long now=Environment.TickCount64;
        var paths=retry==null?Directory.EnumerateFiles(Root,"*",options):retry.Select(n=>Path.Combine(Root,n));
        foreach(var path in paths)
        {
            stop.Token.ThrowIfCancellationRequested();
            string relative=Path.GetRelativePath(Root,path).Replace('\\','/');
            if(files.ContainsKey(relative) || relative.Length>950 || !relative.Split('/').All(Candidate)) continue;
            try
            {
                using var parents=new Parents(Root,relative);
                var info=new FileInfo(path);
                if(!info.Exists || (info.Attributes & options.AttributesToSkip)!=0 || info.Length>limit) continue;
                long write=info.LastWriteTimeUtc.Ticks;
                if(automatic && (Waiting(relative) ||
                    attempts.TryGetValue(relative,out var last) && last.Size==info.Length && last.Write==write && last.Retry>now)) continue;
                using var local=CloudNative.Exclusive(path);
                if(CloudNative.Inspect(local.SafeFileHandle).Identity!=null) continue;
                attempts[relative]=(info.Length,write,now+60000);
            }
            catch(Exception e) when(e is IOException or UnauthorizedAccessException)
            {
                if(e is IOException io && CloudNative.Busy(io)) FileBusy?.Invoke(relative,null,null);
                continue;
            }
            yield return (relative,attempts[relative].Size);
        }
    }

    // A multi-gigabyte document must not hold up the acknowledgement and
    // read-back of its siblings. Bound the total bytes in each small batch.
    internal static IEnumerable<string[]> ImportBatches(IEnumerable<(string Path,long Size)> candidates)
    {
        const long maxBytes=64L*1024*1024;
        List<string> small=[],large=[];
        long bytes=0;
        foreach(var (path,size) in candidates)
        {
            if(size>=maxBytes){ large.Add(path); continue; }
            if(small.Count==32 || bytes+size>maxBytes)
            {
                yield return small.ToArray();
                small.Clear();
                bytes=0;
            }
            small.Add(path);
            bytes+=size;
        }
        if(small.Count!=0) yield return small.ToArray();
        foreach(var path in large) yield return [path];
    }

    private async Task<int> ImportNew(string[]? retry,bool automatic,ResendChoice? resend,Action<UnconfirmedUpload> pending)
    {
        int added=0;
        foreach(var paths in ImportBatches(NewPaths(retry,automatic)))
        {
            stop.Token.ThrowIfCancellationRequested();
            if(automatic && Yielding) { Interlocked.Exchange(ref changed,1); break; }
            Transferring?.Invoke(paths[0],false);
            var response=await store.Import(Root,paths,stop.Token,update=>
            {
                if(update.Stage=="sending") Transferring?.Invoke(update.Relative,true);
            },!automatic,resend);
            foreach(var issue in response.Issues??[])
            {
                if(issue.Reason!="pending") continue;
                Defer(issue.Relative);
                if(!automatic && issue.Choice is {Valid:true} choice)
                    pending(new(choice){OtherFailures=response.Conflicts>0 || response.Issues?.Length>1});
            }
            foreach(var name in response.Busy??[])
                if(paths.Contains(name,StringComparer.Ordinal))
                {
                    attempts.Remove(name);
                    FileBusy?.Invoke(name,null,null);
                }
            if(response.Issues?.Any(i=>i.Reason!="pending")==true) status(new InvalidOperationException("Не удалось проверить некоторые файлы. Оригиналы остались на компьютере."));
            if(response.Conflicts>0) status(new InvalidOperationException(NameConflict));
            foreach(var item in response.Files)
            {
                var doc=item.Doc;
                var entry=new Entry(item.Relative,doc);
                if(!paths.Contains(item.Relative,StringComparer.Ordinal) || !doc.Valid ||
                    !ValidEntry(entry) || files.ContainsKey(entry.Name)) throw new InvalidDataException();
                try
                {
                    Transferring?.Invoke(entry.Name,false);
                    await Attach(entry);
                    Confirmed(entry.Name);
                    attempts.Remove(entry.Name);
                    VersionVerified?.Invoke(entry);
                    added++;
                }
                catch(IOException ex) when(CloudNative.Busy(ex) && !files.ContainsKey(entry.Name))
                {
                    attempts.Remove(entry.Name);
                    FileBusy?.Invoke(entry.Name,null,null);
                }
                catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException)
                {
                    if(StopsBatch(ex,entry.Name)) throw;
                    status(ex);
                }
            }
            // The adapter keeps confirmed files and reports the uncertain one.
            // The next pass finds them without sending the documents again.
            if(response.RetryConnection) throw new TemporaryDriveException("Telegram не ответил. Проверьте сеть и прокси.");
        }
        return added;
    }

    private async Task Attach(Entry entry)
    {
        var doc=entry.Doc;
        var expected=await HashRemote(store,doc,stop.Token);
        stop.Token.ThrowIfCancellationRequested();
        using var parents=new Parents(Root,entry.Name);
        using var local=CloudNative.Exclusive(Path.Combine(Root,entry.Name));
        var state=CloudNative.Inspect(local.SafeFileHandle);
        if(state.Identity!=null || state.Size!=doc.Size || state.Pinned || Hash(local)!=expected)
            throw new InvalidDataException();
        stop.Token.ThrowIfCancellationRequested();
        // Persist the mapping before Windows sees a new placeholder. If the
        // process dies before Mark, Scan can finish without a second import.
        Save(entry with {Snapshot=expected});
        CloudNative.Mark(local.SafeFileHandle,Key(doc));
        TransferJob.Current.Value?.Token.ThrowIfCancellationRequested();
        if(doc.Size>0) CloudNative.Evict(local.SafeFileHandle,Key(doc));
    }

    internal async Task Refresh(bool more=false,IReadOnlyList<DriveFile>? pageFiles=null)
    {
        if(SelectedFolder) return;
        await operations.WaitAsync(stop.Token);
        try
        {
            FlushJournal();
            // The chat listing already contains validated projection metadata.
            // Searching for one old message must not walk the chat history again.
            if(catalog!=(pageFiles!=null)) throw new ArgumentException(nameof(pageFiles));
            var projection=pageFiles?.Select(f=>f.CatalogDocument).OfType<CloudDoc>()
                .Where(d=>d.Valid && DriveLink.SafeDocument(d.Name)).DistinctBy(d=>d.Id).ToList();
            if(!more){ cursor=null; pagination.Clear(); }
            var known=files.Values.GroupBy(x=>x.Doc.Series).ToDictionary(g=>g.Key,g=>g.MaxBy(x=>x.Pending?.Id ?? x.Doc.Id)!);
            // Older manifests stored the root message but not the tagged path.
            var roots=files.Values.Where(e=>e.Doc.Tree==null).GroupBy(e=>(e.Doc.Root,e.Doc.Name))
                .ToDictionary(g=>g.Key,g=>g.MaxBy(e=>e.Pending?.Id ?? e.Doc.Id)!);
            var additions=new Dictionary<string,Entry>(StringComparer.OrdinalIgnoreCase);
            List<Entry> replaced=[];
            bool Taken(string name)=>files.ContainsKey(name) || additions.ContainsKey(name) || Path.Exists(Path.Combine(Root,name));
            for(int page=0;page<4;page++)
            {
                stop.Token.ThrowIfCancellationRequested();
                var result=projection!=null ? new CloudPage(projection,null) : await store.List(cursor);
                foreach(var doc in result.Files.OrderByDescending(f=>f.Id))
                {
                    if(!doc.Valid) continue;
                    var prior=catalogEntries.GetValueOrDefault(doc.Id);
                    var latest=known.GetValueOrDefault(doc.Series) ?? roots.GetValueOrDefault((doc.Root,doc.Name));
                    var high=latest?.Pending?.Id ?? (catalog ? null : latest?.Advancing?.Id) ?? latest?.Doc.Id ?? 0;
                    if(high>doc.Id || high==doc.Id && (!catalog || prior==null || prior.Doc.Matches(doc))) continue;
                    if(prior==null && latest!=null && latest.Pending==null && files.ContainsKey(latest.Name) &&
                        TryAdvanceOffline(latest,doc))
                    {
                        known[doc.Series]=files[latest.Name];
                        continue;
                    }
                    string name=doc.Name;
                    // Retain both versions if a different device has advanced the
                    // remote head. Do not rewrite bytes of a local open file.
                    if(prior?.Doc.Name==name && !Path.Exists(Path.Combine(Root,prior.Name)))
                        name=prior.Name;
                    else if(Taken(name))
                    {
                        string ext=Path.GetExtension(name);
                        var stem=Path.GetFileNameWithoutExtension(name);
                        stem=stem[..Math.Min(stem.Length,180)];
                        name=$"{stem} ({doc.Id}){ext}";
                        if(catalog && Taken(name)) name=$"{stem} ({doc.Id}-{Key(doc)[..8]}){ext}";
                        if(!CloudDoc.ValidName(name) || Taken(name)) continue;
                    }
                    var entry=new Entry(name,doc);
                    additions.Add(name,entry);
                    if(prior!=null) replaced.Add(prior);
                    known[doc.Series]=entry;
                }
                cursor=result.Next;
                if(cursor is null) break;
                if(cursor<=0 || !pagination.Add(cursor.Value)) throw new InvalidDataException();
            }
            // Persist identity mappings before the OS can see a placeholder.
            if(additions.Count>0)
            {
                stop.Token.ThrowIfCancellationRequested();
                foreach(var prior in replaced) files.Remove(prior.Name);
                foreach(var entry in additions.Values) files.Add(entry.Name,entry);
                try { Persist(); }
                catch
                {
                    foreach(var name in additions.Keys) files.Remove(name);
                    foreach(var prior in replaced) files.Add(prior.Name,prior);
                    throw;
                }
                foreach(var entry in additions.Values) Remember(entry);
            }
            // A search should not probe every previously indexed path on disk.
            IEnumerable<Entry> requested=projection==null ? files.Values :
                projection.Where(d=>catalogEntries.GetValueOrDefault(d.Id)?.Doc.Matches(d)==true).Select(d=>catalogEntries[d.Id]);
            Dictionary<string,Rename>? moves=null;
            foreach(var file in requested)
            {
                stop.Token.ThrowIfCancellationRequested();
                if(!catalog && !additions.ContainsKey(file.Name) && !Path.Exists(Path.Combine(Root,file.Name)) &&
                    (moves??=FindRenamed()).ContainsKey(file.Name)) continue;
                EnsurePlaceholder(file);
            }
        }
        finally { operations.Release(); }
    }

    private void EnsurePlaceholder(Entry file)
    {
        string path=Path.Combine(Root,file.Name);
        if(file.Pending!=null || catalog && !DriveLink.SafeDocument(file.Name)) return;
        bool exists=Path.Exists(path);
        if(!exists) CloudNative.Create(Root,file.Name,Key(file.Doc),file.Doc.Size,file.Doc.Date);
        if(catalog && (!exists || File.GetAttributes(path).HasFlag(FileAttributes.Offline)))
            CloudNative.RestoreCatalogDate(path,Key(file.Doc),file.Doc.Date);
    }

    internal bool Projected(CloudDoc doc)
    {
        if(!catalog || !operations.Wait(0)) return false;
        try
        {
            if(!catalogEntries.TryGetValue(doc.Id,out var entry) || !entry.Doc.Matches(doc) || !DriveLink.SafeDocument(entry.Name)) return false;
            var state=CloudNative.Inspect(Path.Combine(Root,entry.Name));
            return state.InSync && state.Size==entry.Doc.Size && state.Identity==Key(entry.Doc);
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { return false; }
        finally { operations.Release(); }
    }

    internal Dictionary<long,string>? States(HashSet<long> ids)
    {
        if(!operations.Wait(0)) return null;
        try
        {
            var result=new Dictionary<long,string>();
            Dictionary<string,Rename>? moves=null;
            foreach(var entry in files.Values.Where(f=>ids.Contains(f.Doc.Id)))
            {
                try
                {
                    var name=entry.Name;
                    using var original=Parents.Existing(Root,name);
                    if(original==null || !File.Exists(Path.Combine(Root,name)))
                        name=Locate(entry,moves??=FindRenamed()) ?? throw new IOException();
                    using var parents=new Parents(Root,name);
                    var state=CloudNative.Inspect(Path.Combine(Root,name));
                    if((name!=entry.Name || state.Identity!=null) && !Matches(entry,state.Identity))
                        throw new IOException();
                    result[entry.Doc.Id]=entry.Pending!=null ? "Проверка" : RemoteOnly(entry,state) ?
                        "В Telegram" : !state.InSync ? "Изменён на ПК" : "На устройстве";
                }
                catch(Exception e) when(e is IOException or UnauthorizedAccessException || e.Message==NameConflict)
                { result[entry.Doc.Id]="Не подтверждено"; }
            }
            return result;
        }
        finally { operations.Release(); }
    }

    internal void Start()
    {
        if(catalog) throw new InvalidOperationException();
        try
        {
            watcher=new FileSystemWatcher(Root)
            {
                IncludeSubdirectories=SelectedFolder,
                NotifyFilter=NotifyFilters.Size|NotifyFilters.LastWrite|NotifyFilters.FileName|NotifyFilters.DirectoryName
            };
            watcher.Changed+=Changed;
            watcher.Renamed+=Changed;
            watcher.Created+=Changed;
            watcher.Error+=(_,_)=>Interlocked.Exchange(ref changed,1);
            watcher.EnableRaisingEvents=true;
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { watcher?.Dispose(); watcher=null; }
        _=Task.Run(Watch);
    }

    private void Changed(object sender,FileSystemEventArgs args)
    {
        Interlocked.Exchange(ref lastWrite,Environment.TickCount64);
        Interlocked.Exchange(ref changed,1);
    }

    private volatile bool suspended;
    internal void SuspendMonitoring(bool suspend)
    {
        if(suspended==suspend) return;
        suspended=suspend;
        if(!suspend) RequestScan();
    }
    internal void RequestScan()
    {
        Interlocked.Exchange(ref hold,0);
        Interlocked.Exchange(ref changed,1);
    }

    internal static bool IsOffline(string path)
    {
        try { return ((int)File.GetAttributes(path)&0x441000)!=0; }
        catch(FileNotFoundException) { return false; }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { return true; }
    }

    internal bool MayHaveOfflineFiles()
    {
        IEnumerable<string> Paths()
        {
            foreach(var name in files.Keys) yield return name;
            foreach(var move in FindRenamed().Values) yield return move.Current;
        }
        return MayHaveOfflineFiles(operations,Root,Paths());
    }

    internal static bool MayHaveOfflineFiles(SemaphoreSlim gate,string root,IEnumerable<string> names)
    {
        // Unknown availability needs the same warning as an online-only file.
        // Never wait behind a provider that is itself waiting for Resume.
        if(!gate.Wait(0)) return true;
        try { return names.Any(name=>IsOffline(Path.Combine(root,name))); }
        finally { gate.Release(); }
    }

    private async Task Watch()
    {
        using var timer=new PeriodicTimer(TimeSpan.FromSeconds(2));
        try
        {
            long nextScan=0;
            while(await timer.WaitForNextTickAsync(stop.Token))
            {
                if(suspended) continue;
                long now=Environment.TickCount64;
                // Wait for a quiet interval after an editor's rename/write burst.
                // A periodic sweep also recovers missed events and offline edits.
                try
                {
                    if(now>=nextScan || now-Interlocked.Read(ref lastWrite)>=1200 && Volatile.Read(ref changed)!=0)
                    {
                        Interlocked.Exchange(ref changed,0);
                        nextScan=now+(watcher==null ? 5000 : 60000);
                        await Scan(automatic:true);
                    }
                    await FreeIfDue(Environment.TickCount64);
                }
                catch(Exception e) when(!stop.IsCancellationRequested)
                {
                    status(e);
                    nextScan=Environment.TickCount64+30000;
                }
            }
        }
        catch(Exception) when(stop.IsCancellationRequested) {}
    }

    // One writer for the local index. Hydration runs independently so it can
    // service reads during a scan. No network operation holds an editor lock.
    internal async Task<Entry[]> PreviewEviction()
    {
        await TakeOver();
        try
        {
            FlushJournal();
            var candidates=new List<Entry>();
            var moves=FindRenamed();
            foreach(var entry in files.Values)
            {
                if(entry.Pending!=null || Locate(entry,moves) is not {} name) continue;
                using var parents=Parents.Existing(Root,name);
                if(parents==null) continue;
                var path=Path.Combine(Root,name);
                if(!File.Exists(path)) continue;
                var state=CloudNative.Inspect(path);
                if(state.InSync && !state.Pinned && !state.Offline && state.Size>0 && state.Size==entry.Doc.Size && state.Identity==Key(entry.Doc))
                    candidates.Add(entry with {Name=name});
            }
            return candidates.ToArray();
        }
        finally { operations.Release(); }
    }

    internal async Task<int> Scan(bool free=false,Entry[]? confirmed=null,bool automatic=false,Schedule? schedule=null,string[]? retry=null,
        UnconfirmedUpload? resend=null)
    {
        if(resend!=null && (automatic || free || confirmed!=null || retry!=null || !resend.Choice.Valid ||
            !resend.Choice.Relative.Split('/').All(TreePlan.SafeSegment))) throw new InvalidDataException();
        if(retry!=null && (!automatic || free || confirmed!=null || retry.Length is 0 or >64 ||
           retry.Any(path=>!path.Split('/').All(TreePlan.SafeSegment)))) throw new InvalidDataException();
        if(catalog) throw new InvalidOperationException();
        await operations.WaitAsync(stop.Token);
        try
        {
            FlushJournal();
            if(automatic && (suspended || Environment.TickCount64<Interlocked.Read(ref hold))) return 0;
            var moves=FindRenamed();
            Dictionary<string,string>? originals=null;
            Entry? LocalEntry(string path)
            {
                if(files.TryGetValue(path,out var entry)) return entry;
                originals??=moves.Values.ToDictionary(m=>m.Current,m=>m.Original,StringComparer.OrdinalIgnoreCase);
                return originals.TryGetValue(path,out var original) ? files[original] : null;
            }
            if(resend!=null)
            {
                string name=resend.Choice.Relative;
                if(LocalEntry(name)?.Doc!=resend.Doc || resend.Doc==null && !SelectedFolder)
                    throw new InvalidOperationException("Файл изменился. Перед повтором проверьте историю версий.");
                retry=[name];
            }
            int completed=0;
            Rename? blocked=null;
            Exception? failure=null,stopped=null;
            UnconfirmedUpload? unconfirmed=null;
            void Remember(UnconfirmedUpload issue)
            {
                if(unconfirmed==null) unconfirmed=issue;
                else unconfirmed.OtherFailures=true;
            }
            var selected=retry?.Distinct(StringComparer.OrdinalIgnoreCase).Select(LocalEntry).OfType<Entry>().Distinct();
            foreach(var item in selected ?? confirmed ?? files.Values.ToArray())
            {
                if(automatic && Yielding) { Interlocked.Exchange(ref changed,1); return completed; }
                if(schedule!=null && !ReferenceEquals(schedule,freeing)) break;
                var entry=confirmed==null ? item : LocalEntry(item.Name);
                if(entry==null || confirmed!=null && (entry with {Name=item.Name})!=item) continue;
                if(schedule!=null && !Candidate(entry.Doc.Name)) continue;
                TransferJob.Current.Value?.Token.ThrowIfCancellationRequested();
                stop.Token.ThrowIfCancellationRequested();
                string name=entry.Name;
                try
                {
                    if(Locate(entry,moves) is not {} actual)
                    {
                        blocked??=moves[entry.Name];
                        continue;
                    }
                    name=actual;
                    if(confirmed!=null && item.Name!=name) continue;
                    bool moved=name!=entry.Name;
                    if(resend!=null && resend.Choice.Relative!=name) throw new InvalidOperationException(LocalChanges);
                    using var parents=Parents.Existing(Root,name);
                    var path=Path.Combine(Root,name);
                    if(parents==null || !File.Exists(path)) continue;
                    var state=CloudNative.Inspect(path);
                    if(!free && entry.Advancing is {} next)
                    {
                        // Telegram already has this version. Finish a switch
                        // interrupted by a lock or a restart, never send again.
                        if(state.InSync && !state.Pinned && state.Identity==Key(entry.Doc))
                        {
                            Advance(entry,next,state.Offline,path);
                            if(!state.Offline) await connection.Hydrate(path,Key(next),next.Size,null);
                            continue;
                        }
                        if(state.Identity==Key(next)) { entry=new(entry.Name,next); Save(entry); }
                    }
                    if((moved || state.Identity!=null) && !Matches(entry,state.Identity))
                        throw new InvalidOperationException(NameConflict);
                    // A rename alone clears Windows' in-sync flag. Do not fetch
                    // an online-only file just to compare it to its own bytes.
                    if(RemoteOnly(entry,state)) continue;
                    if(entry.Pending!=null || !state.InSync)
                    {
                        if(free) continue;
                        if(automatic && Waiting(entry.Name)) continue;
                        // Coalesce saves of this file without delaying unrelated imports.
                        if(automatic && entry.Pending==null &&
                            Settling((DateTime.UtcNow-File.GetLastWriteTimeUtc(path)).TotalSeconds,
                                Environment.TickCount64-settling.GetValueOrDefault(entry.Name,Environment.TickCount64)))
                        {
                            settling.TryAdd(entry.Name,Environment.TickCount64);
                            Interlocked.Exchange(ref changed,1);
                            continue;
                        }
                        if(state.Offline && state.Identity==Key(entry.Doc) && entry.Pending==null && state.Size==entry.Doc.Size)
                            await ReadMovedFile(path,state.Identity);
                        else if(state.Offline || state.Size>limit)
                            throw new InvalidOperationException("Правки остались на диске. Проверьте размер и доступность файла.");
                        if(CloudNative.InUse(path,true))
                        {
                            FileBusy?.Invoke(name,null,null);
                            continue;
                        }
                        Transferring?.Invoke(name,entry.Pending==null);
                        // An older receipt can advance the base while leaving
                        // the current file dirty. Close the handle, then stage
                        // the latest bytes once against that verified base.
                        if(await Upload(entry,name,resend?.Choice.Ticket,state.Identity!=null))
                            await Upload(files[entry.Name],name,null,true);
                        Confirmed(entry.Name);
                        settling.Remove(entry.Name);
                        if(!free) completed++;
                    }
                    else if(free && !state.Offline && !state.Pinned && state.Size>0 && state.Size==entry.Doc.Size && state.Identity==Key(entry.Doc))
                    {
                        Transferring?.Invoke(name,false);
                        if(await Evict(entry,name,schedule)) completed++;
                    }
                }
                catch(IOException e) when(CloudNative.Busy(e) && !unsaved)
                {
                    FileBusy?.Invoke(name,free?entry with {Name=name}:null,schedule);
                }
                catch(Exception e) when(!stop.IsCancellationRequested && e is not OperationCanceledException)
                {
                    if(e is UnconfirmedUpload pending)
                    {
                        Defer(entry.Name);
                        Remember(new(pending.Choice with {Relative=name},entry.Doc));
                    }
                    else
                    {
                        failure??=e;
                        if(StopsBatch(e,entry.Name)) { stopped=e; break; }
                    }
                }
            }
            if(!free && retry==null) ForgetMissing(moves);
            if(SelectedFolder && !free && stopped==null && !(automatic && Yielding) && resend?.Doc==null)
            {
                try { completed+=await ImportNew(retry,automatic,resend?.Choice,Remember); }
                catch(Exception e) when(e is TemporaryDriveException or RejectedDriveException)
                {
                    stopped=e;
                    attempts.Clear(); // The pause below replaces the per-file delay.
                }
            }
            holdDelay=stopped==null ? 0 : NextDelay(holdDelay);
            Interlocked.Exchange(ref hold,holdDelay==0 ? 0 : Environment.TickCount64+holdDelay*1000L);
            if(!free && retry==null && renamed!=blocked)
            {
                renamed=blocked;
                if(blocked!=null) RenameFound?.Invoke(blocked);
            }
            if(stopped!=null) throw stopped;
            if(unconfirmed!=null)
            {
                unconfirmed.OtherFailures|=failure!=null;
                throw unconfirmed;
            }
            if(failure!=null) throw failure;
            if(resend!=null && completed!=1)
                throw new InvalidOperationException("Файл изменился. Перед повтором проверьте историю версий.");
            return completed;
        }
        finally { operations.Release(); Transferring?.Invoke("",false); }
    }

    private static string Hash(Stream stream) => Convert.ToHexString(SHA256.HashData(stream));
    private static async Task<string> HashRemote(ICloudStore store,CloudDoc doc,CancellationToken token)
    {
        string? hash=null;
        await store.Read(doc,async path=>
        {
            await using var remote=File.OpenRead(path);
            hash=Convert.ToHexString(await SHA256.HashDataAsync(remote,token));
        },token);
        return hash ?? throw new InvalidDataException();
    }

    private async Task<bool> Upload(Entry entry,string name,string? resend,bool wasPlaceholder)
    {
        string path=Path.Combine(Root,name);
        bool Source(string? identity)
        {
            if(identity!=null) return identity==Key(entry.Doc);
            if(name!=entry.Name) return false;
            // An atomic editor save can replace the original placeholder.
            // If that identity still exists elsewhere, never attach the new
            // occupant to a receipt for the document that moved.
            return !wasPlaceholder || Locate(entry,FindRenamed())==name;
        }
        bool earlier=false;
        CloudDoc? sent=entry.Pending;
        string? hash=entry.Snapshot;
        if(sent==null)
        {
            if(hash==null && CloudNative.Inspect(path).Size==entry.Doc.Size)
                hash=await HashRemote(store,entry.Doc,stop.Token);
            // A recheck under a share-nothing handle prevents uploads of a
            // partially written file and refuses symlinks, junctions and links.
            bool identical;
            using(var check=CloudNative.Exclusive(path))
            {
                var state=CloudNative.Inspect(check.SafeFileHandle);
                if(!Source(state.Identity)) throw new IOException();
                if(state.InSync) return false;
                identical=hash!=null && state.Size==entry.Doc.Size && Hash(check)==hash;
            }
            // An editor can put back the original bytes during a timeout.
            // Reconcile any earlier send before declaring the file clean.
            if(identical && resend==null && !await store.Pending(entry.Doc,stop.Token))
            {
                using var check=CloudNative.Exclusive(path);
                var state=CloudNative.Inspect(check.SafeFileHandle);
                if(!Source(state.Identity)) throw new IOException();
                if(state.InSync) return false;
                if(state.Size==entry.Doc.Size && Hash(check)==hash)
                {
                    Save(entry with{Snapshot=hash});
                    CloudNative.Mark(check.SafeFileHandle,Key(entry.Doc));
                    return false;
                }
            }
            var written=await store.Write(entry.Doc,async stage=>
            {
                using var source=CloudNative.Exclusive(path);
                var state=CloudNative.Inspect(source.SafeFileHandle);
                if(state.InSync || state.Size>limit || !Source(state.Identity))
                    throw new IOException();
                await using var target=new FileStream(stage,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,65536,true);
                await source.CopyToAsync(target,stop.Token);
                await target.FlushAsync(stop.Token);
                target.Position=0;
                hash=Convert.ToHexString(await SHA256.HashDataAsync(target,stop.Token));
            },stop.Token,resend);
            sent=written.Doc;
            earlier=written.Earlier;
            // Keep the earlier receipt's own digest, never the staged bytes'.
            if(earlier) hash=await HashRemote(store,sent,stop.Token);
            // Do not resend a confirmed upload if read-back or marking fails.
            Save(entry with {Pending=sent,Snapshot=hash,Advancing=null});
        }
        Transferring?.Invoke(name,false);
        if(!earlier && hash!=await HashRemote(store,sent,stop.Token)) throw new InvalidDataException();
        stop.Token.ThrowIfCancellationRequested();
        using var local=CloudNative.Exclusive(path);
        var now=CloudNative.Inspect(local.SafeFileHandle);
        if(!Source(now.Identity) && now.Identity!=Key(sent)) throw new IOException();
        bool changedAgain=Hash(local)!=hash;
        if(!changedAgain)
            CloudNative.Mark(local.SafeFileHandle,Key(sent));
        else
        {
            // The editor saved again during the roundtrip. Advance the base
            // identity without marking the newer local bytes as in sync.
            CloudNative.Mark(local.SafeFileHandle,Key(sent),false);
            Interlocked.Exchange(ref changed,1);
        }
        var verified=new Entry(entry.Name,sent,Snapshot:hash);
        Save(verified);
        VersionVerified?.Invoke(verified);
        if(!changedAgain) status(null);
        return earlier && changedAgain;
    }

    private async Task<bool> Evict(Entry entry,string name,Schedule? schedule)
    {
        string path=Path.Combine(Root,name);
        // Avoid downloading gigabytes for a file still open in an editor.
        if(CloudNative.InUse(path,true))
        {
            FileBusy?.Invoke(name,entry with {Name=name},schedule);
            return false;
        }
        string hash=await HashRemote(store,entry.Doc,stop.Token);
        stop.Token.ThrowIfCancellationRequested();
        using var local=CloudNative.Exclusive(path);
        if(Hash(local)!=hash) throw new InvalidDataException();
        TransferJob.Current.Value?.Token.ThrowIfCancellationRequested();
        if(schedule!=null && !ReferenceEquals(schedule,freeing)) return false;
        stop.Token.ThrowIfCancellationRequested();
        CloudNative.Evict(local.SafeFileHandle,Key(entry.Doc));
        return true;
    }

    // Do not tear down the TDLib session until the last acknowledged write
    // has reached the journal and hydration leases have been released.
    internal async Task StopAsync()
    {
        StopWatching();
        await operations.WaitAsync();
        operations.Release();
        connection.Dispose();
        await connection.Drained;
    }

    private void StopWatching()
    {
        if(stop.IsCancellationRequested) return;
        stop.Cancel();
        watcher?.Dispose();
    }

    public void Dispose()
    {
        StopWatching();
        connection.Dispose();
    }
}
