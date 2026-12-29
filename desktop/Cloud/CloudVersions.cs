namespace TfsDesktop;

internal sealed partial class CloudFolder
{
    private const string LocalChanges="Сначала синхронизируйте файл. Правки на компьютере сохранены.";
    private const string ChangedAfterRestore="Версия сохранена в Telegram. Файл на компьютере изменился. Проверьте папку.";

    // Persist both identities before switching the placeholder. A restart can
    // then recover whichever identity Windows actually committed.
    private void Advance(Entry entry,CloudDoc next,bool offlineOnly,string path)
    {
        Save(entry with {Advancing=next});
        identities[Key(next)]=next;
        try { CloudNative.Advance(path,Key(entry.Doc),Key(next),next,offlineOnly); }
        catch
        {
            Save(entry);
            throw;
        }
        catalogEntries.Remove(entry.Doc.Id);
        Save(new(entry.Name,next));
        identities.TryRemove(Key(entry.Doc),out _);
    }

    private bool TryAdvanceOffline(Entry entry,CloudDoc next)
    {
        var path=Path.Combine(Root,entry.Name);
        if(!File.Exists(path)) return false;
        var state=CloudNative.Inspect(path);
        if(!state.Offline || state.Pinned || !state.InSync || state.Identity!=Key(entry.Doc)) return false;
        Advance(entry,next,true,path);
        return true;
    }

    internal async Task<DriveFile> RestoreVersion(DriveFile head,Func<Task<DriveFile>> publish)
    {
        if(catalog || !head.HasHistory) throw new InvalidOperationException();
        await operations.WaitAsync(stop.Token);
        try
        {
            var doc=head.CatalogDocument!;
            var entry=files.Values.FirstOrDefault(e=>e.Doc.Id==head.Id);
            if(entry==null)
            {
                if(files.Values.Any(e=>e.Doc.Series==doc.Series || e.Doc.Root==doc.Root) ||
                    SelectedFolder && doc.Tree?.StartsWith(Path.GetFileName(Root)+"/",StringComparison.Ordinal)==true)
                    throw new InvalidOperationException(LocalChanges);
                return await publish();
            }
            if(!entry.Doc.Matches(doc) || entry.Pending!=null) throw new InvalidOperationException(LocalChanges);
            var name=Locate(entry,FindRenamed()) ?? throw new InvalidOperationException(LocalChanges);
            using var parents=new Parents(Root,name);
            var path=Path.Combine(Root,name);
            var state=CloudNative.Inspect(path);
            if(state.Identity!=Key(entry.Doc) || !state.InSync || state.Size!=doc.Size)
                throw new InvalidOperationException(LocalChanges);
            if(state.Pinned) throw new InvalidOperationException("Сначала открепите файл в Проводнике или скачайте отдельную копию.");
            if(!state.Offline)
            {
                var expected=entry.Snapshot ?? await HashRemote(store,entry.Doc,stop.Token);
                using var local=CloudNative.Exclusive(path);
                if(CloudNative.Inspect(local.SafeFileHandle).Identity!=Key(entry.Doc) || Hash(local)!=expected)
                    throw new InvalidOperationException(LocalChanges);
            }
            stop.Token.ThrowIfCancellationRequested();
            var sent=await publish();
            var next=sent.CatalogDocument;
            if(next?.Valid!=true || next.Parent!=head.Id || next.Root!=head.Root || next.Name!=head.Name)
                throw new InvalidDataException();
            try { Advance(entry,next,state.Offline,path); }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
            {
                // The version is already in Telegram. Remember it so the next
                // scan can finish the switch if the local file is still clean.
                files[entry.Name]=entry with {Advancing=next};
                identities[Key(next)]=next;
                unsaved=true;
                Interlocked.Exchange(ref changed,1);
                try { FlushJournal(); }
                catch(Exception e) when(e is IOException or UnauthorizedAccessException) {}
                throw new InvalidOperationException(ChangedAfterRestore,ex);
            }
            if(!state.Offline) await connection.Hydrate(path,Key(next),next.Size,null);
            return sent;
        }
        finally { operations.Release(); }
    }
}
