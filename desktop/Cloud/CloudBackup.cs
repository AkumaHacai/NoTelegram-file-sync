namespace TfsDesktop;

internal sealed partial class CloudFolder
{
    internal const string LocalOnly="Для резервной копии выберите локальную папку без облачных файлов.";
    internal const string ChangedDuringReturn="Состав папки изменился. Проверьте файлы и повторите отключение.";

    // Metadata only. Check nested and disconnected sync roots too. Never open
    // file contents or traverse a junction while deciding whether to pack.
    internal static (long Files,long Bytes) RequireLocalSource(string source)
    {
        long count=0,bytes=0;
        if(CloudNative.IsCloudPath(source)) throw new InvalidOperationException(LocalOnly);
        FolderSafety.RequireSource(source);
        var pending=new Stack<string>();
        pending.Push(source);
        while(pending.TryPop(out var dir))
        {
            if(CloudNative.IsCloudPath(dir) || File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidOperationException(LocalOnly);
            foreach(var info in new DirectoryInfo(dir).EnumerateFileSystemInfos())
            {
                if((info.Attributes & (FileAttributes.Offline|FileAttributes.ReparsePoint))!=0)
                    throw new InvalidOperationException(LocalOnly);
                if(info is DirectoryInfo) pending.Push(info.FullName);
                else if(info is FileInfo file) { count++; bytes=checked(bytes+file.Length); }
            }
        }
        return (count,bytes);
    }

    internal sealed record ReturnPlan(Entry[] Remote)
    {
        internal long Bytes=>Remote.Sum(e=>e.Doc.Size);
    }

    private ReturnPlan InspectReturn()
    {
        FlushJournal();
        var remote=new List<Entry>();
        Dictionary<string,Entry>? moved=null;
        // Inspect actual paths too. An orphaned or moved online-only file
        // must never be reported as successfully returned to this PC.
        var pending=new Stack<string>();
        pending.Push(Root);
        while(pending.TryPop(out var dir))
        {
            using var pins=new Parents(Root,Path.GetRelativePath(Root,Path.Combine(dir,"leaf")).Replace('\\','/'));
            foreach(var info in new DirectoryInfo(dir).EnumerateFileSystemInfos())
            {
                if(info is DirectoryInfo)
                {
                    if(info.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidOperationException(ChangedDuringReturn);
                    pending.Push(info.FullName);
                    continue;
                }
                if((info.Attributes & (FileAttributes.ReparsePoint|FileAttributes.Offline))==0) continue;
                var state=CloudNative.Inspect(info.FullName);
                if(!state.Offline) continue;
                var key=Path.GetRelativePath(Root,info.FullName).Replace('\\','/');
                if(state.Identity==null) throw new InvalidOperationException(ChangedDuringReturn);
                if(!files.TryGetValue(key,out var entry) || Key(entry.Doc)!=state.Identity)
                {
                    moved??=files.Values.ToDictionary(e=>Key(e.Doc));
                    if(!moved.TryGetValue(state.Identity,out entry)) throw new InvalidOperationException(ChangedDuringReturn);
                    entry=entry with {Name=key};
                }
                if(entry.Pending!=null || state.Size!=entry.Doc.Size)
                    throw new InvalidOperationException(ChangedDuringReturn);
                remote.Add(entry);
            }
        }
        return new(remote.OrderBy(e=>e.Name,StringComparer.Ordinal).ToArray());
    }

    // A rename clears the in-sync flag. Read through Windows so only missing
    // ranges are fetched and a local edit is never overwritten or marked clean.
    private async Task ReadMovedFile(string path,string identity)
    {
        using var pin=CloudNative.OpenForTransfer(path);
        if(CloudNative.Inspect(pin).Identity!=identity) throw new InvalidOperationException(ChangedDuringReturn);
        await using var read=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,4096,true);
        await read.ReadExactlyAsync(new byte[1],TransferJob.Current.Value?.Token ?? stop.Token);
        if(CloudNative.Inspect(pin).Offline) throw new IOException(ChangedDuringReturn);
    }

    internal const string TransferPaused="Передача приостановлена. Продолжите задания или восстановите связь.";
    private int takeovers;
    private bool Yielding=>suspended || Volatile.Read(ref takeovers)!=0;
    // An automatic batch stops after its current file. While the queue is
    // paused that file cannot finish, so report it instead of waiting.
    private async Task TakeOver()
    {
        Interlocked.Increment(ref takeovers);
        try
        {
            while(!await operations.WaitAsync(250,stop.Token))
                if(suspended) throw new InvalidOperationException(TransferPaused);
        }
        finally { Interlocked.Decrement(ref takeovers); }
    }

    internal async Task<ReturnPlan> PreviewReturn()
    {
        await TakeOver();
        try { return InspectReturn(); }
        finally { operations.Release(); }
    }

    internal async Task DownloadOne(long id,Action<long>? progress=null)
    {
        await operations.WaitAsync(stop.Token);
        try
        {
            var entry=files.Values.SingleOrDefault(e=>e.Doc.Id==id && e.Pending==null)
                ?? throw new InvalidOperationException(ChangedDuringReturn);
            using var pins=new Parents(Root,entry.Name);
            await connection.Hydrate(Path.Combine(Root,entry.Name),Key(entry.Doc),entry.Doc.Size,progress);
        }
        finally { operations.Release(); }
    }

    // Keep hydration connected and exclude imports/evictions until the
    // encrypted permission has been removed. Failure leaves the watcher live.
    internal async Task ReturnAndPause(ReturnPlan? plan,Action<int,string> progress,Func<Task> commit)
    {
        await TakeOver();
        try
        {
            if(plan!=null)
            {
                if(!InspectReturn().Remote.SequenceEqual(plan.Remote)) throw new InvalidOperationException(ChangedDuringReturn);
                int done=0;
                foreach(var entry in plan.Remote)
                {
                    using var parents=new Parents(Root,entry.Name);
                    var path=Path.Combine(Root,entry.Name);
                    var state=CloudNative.Inspect(path);
                    if(state.Identity!=Key(entry.Doc) || state.Size!=entry.Doc.Size)
                        throw new InvalidOperationException(ChangedDuringReturn);
                    progress(++done,entry.Name);
                    if(!state.InSync) await ReadMovedFile(path,state.Identity);
                    else await connection.Hydrate(path,Key(entry.Doc),entry.Doc.Size);
                }
                if(InspectReturn().Remote.Length!=0) throw new InvalidOperationException(ChangedDuringReturn);
            }
            await commit();
            StopWatching();
            returned=plan!=null;
        }
        finally { operations.Release(); }
    }

    private bool returned;
    internal void MakeLocal()
    {
        // Unregister removes any unhydrated placeholders. Recheck the entire
        // owned tree after the provider has stopped, including renamed files.
        if(!SelectedFolder || !returned || !connection.Drained.IsCompletedSuccessfully)
            throw new InvalidOperationException(ChangedDuringReturn);
        using var pin=CloudNative.LockRoot(Root);
        if(CloudNative.Owns(Root,scope)!=true || InspectReturn().Remote.Length!=0)
            throw new InvalidOperationException(ChangedDuringReturn);
        CloudNative.Check(CloudNative.CfUnregisterSyncRoot(Root));
        File.Delete(Mirror);
        File.Delete(manifest);
        RequireLocalSource(Root);
    }
}
