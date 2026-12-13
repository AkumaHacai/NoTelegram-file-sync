namespace TfsDesktop;

internal sealed partial class CloudFolder
{
    internal const string Incomplete="Копия остановлена. Есть неподтверждённые файлы или ссылки. Проверьте синхронизацию папки.";
    internal const string SnapshotChanged="Папка изменилась. Проверьте состав копии заново.";
    internal sealed record SnapshotItem(string Relative,CloudDoc? Document);
    internal sealed record Snapshot(string Source,SnapshotItem[] Items)
    {
        internal long Bytes => Items.Sum(i=>i.Document?.Size ?? 0L);
        internal int Files => Items.Count(i=>i.Document!=null);
    }

    // Only the active provider knows which Telegram version corresponds to
    // each placeholder. Never follow a reparse point to discover its data.
    private Snapshot Describe(string source)
    {
        var relative=Path.GetRelativePath(Root,source).Replace('\\','/');
        if(!SelectedFolder || relative!="." && !relative.Split('/').All(CloudDoc.ValidName))
            throw new InvalidOperationException(Incomplete);
        var items=new List<SnapshotItem>();
        var pending=new Stack<string>();
        pending.Push(source);
        while(pending.TryPop(out var dir))
        {
            stop.Token.ThrowIfCancellationRequested();
            using var pins=new Parents(Root,Path.GetRelativePath(Root,Path.Combine(dir,"leaf")).Replace('\\','/'));
            foreach(var info in new DirectoryInfo(dir).EnumerateFileSystemInfos())
            {
                if(items.Count>=100000 || !CloudDoc.ValidName(info.Name) ||
                    (info.Attributes & (FileAttributes.Hidden | FileAttributes.System))!=0)
                    throw new InvalidOperationException(Incomplete);
                string name=Path.GetRelativePath(source,info.FullName).Replace('\\','/');
                if(name.Split('/').Length>64) throw new InvalidOperationException(Incomplete);
                if(info.Attributes.HasFlag(FileAttributes.Directory))
                {
                    if(info.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidOperationException(Incomplete);
                    pending.Push(info.FullName);
                    items.Add(new(name,null));
                    continue;
                }
                var key=Path.GetRelativePath(Root,info.FullName).Replace('\\','/');
                if(!files.TryGetValue(key,out var entry) || entry.Pending!=null)
                    throw new InvalidOperationException(Incomplete);
                var state=CloudNative.Inspect(info.FullName);
                if(!state.InSync || state.Identity!=Key(entry.Doc) || state.Size!=entry.Doc.Size)
                    throw new InvalidOperationException(Incomplete);
                items.Add(new(name,entry.Doc));
            }
        }
        if(items.Count==0) throw new InvalidOperationException(Incomplete);
        return new(source,items.OrderBy(i=>i.Relative,StringComparer.Ordinal).ToArray());
    }

    internal async Task<Snapshot> PreviewSnapshot(string source)
    {
        await operations.WaitAsync(stop.Token);
        try { return Describe(source); }
        finally { operations.Release(); }
    }

    internal sealed class BackupStage : IDisposable
    {
        private readonly DirectoryInfo temp=Directory.CreateTempSubdirectory("NoTFS-snapshot-");
        internal string Path => temp.FullName;
        public void Dispose() => temp.Delete(true);
    }

    // Reading placeholders from the Rust backup command would deadlock:
    // Windows would queue a hydration request behind that very command.
    // Fetch immutable revisions first without hydrating the selected folder.
    internal async Task<BackupStage> StageSnapshot(Snapshot plan,Action<int,string> progress)
    {
        await operations.WaitAsync(stop.Token);
        try
        {
            void Validate()
            {
                if(!plan.Items.SequenceEqual(Describe(plan.Source).Items))
                    throw new InvalidOperationException(SnapshotChanged);
            }
            Validate();
            if(new DriveInfo(Path.GetPathRoot(Path.GetTempPath())!).AvailableFreeSpace<plan.Bytes)
                throw new IOException("Недостаточно места для временной части или восстановления.");
            var stage=new BackupStage();
            try
            {
                int count=0;
                foreach(var item in plan.Items)
                {
                    stop.Token.ThrowIfCancellationRequested();
                    string dest=Path.Combine(stage.Path,item.Relative);
                    if(item.Document is not {} doc)
                    {
                        Directory.CreateDirectory(dest);
                        continue;
                    }
                    progress(++count,item.Relative);
                    await store.Read(doc,async path=>
                    {
                        await using var input=File.OpenRead(path);
                        if(input.Length!=doc.Size) throw new InvalidDataException();
                        await using var output=new FileStream(dest,FileMode.CreateNew,FileAccess.Write,FileShare.None,131072,true);
                        await input.CopyToAsync(output,stop.Token);
                        if(output.Length!=doc.Size) throw new InvalidDataException();
                    },stop.Token,fresh:false);
                }
                Validate();
                return stage;
            }
            catch { stage.Dispose(); throw; }
        }
        finally { operations.Release(); }
    }
}
