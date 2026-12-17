#if WINDOWS
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using System.Security.Cryptography;
using Windows.Security.Cryptography.DataProtection;

namespace TfsDesktop;

// Authenticated, user-bound storage. A record copied to another account or network is invalid.
internal sealed class WorkJournal<T>(string directory,string profile,string name)
{
    private sealed record Payload(string Profile,string Name,T[] Items);
    private readonly string path=Path.Combine(directory,$"{name}-{profile}.dpapi");
    private readonly SemaphoreSlim writer=new(1,1);
    private const int MaxSize=16*1024*1024;

    internal async Task<T[]> Read()
    {
        if(!File.Exists(path)) return [];
        using var stream=File.OpenRead(path);
        if(stream.Length is <=0 or >MaxSize) throw new InvalidDataException();
        var data=new byte[stream.Length];
        await stream.ReadExactlyAsync(data);
        var decoded=await new DataProtectionProvider().UnprotectAsync(data.AsBuffer());
        var clear=decoded.ToArray();
        Payload? payload;
        try { payload=JsonSerializer.Deserialize<Payload>(clear); }
        finally { CryptographicOperations.ZeroMemory(clear); }
        if(payload?.Profile!=profile || payload.Name!=name || payload.Items==null) throw new InvalidDataException();
        return payload.Items;
    }

    internal async Task Save(T[] items)
    {
        await writer.WaitAsync();
        try
        {
            if(items.Length==0) { File.Delete(path); return; }
            Directory.CreateDirectory(directory);
            var data=JsonSerializer.SerializeToUtf8Bytes(new Payload(profile,name,items));
            Windows.Storage.Streams.IBuffer encoded;
            try { encoded=await new DataProtectionProvider("LOCAL=user").ProtectAsync(data.AsBuffer()); }
            finally { CryptographicOperations.ZeroMemory(data); }
            if(encoded.Length>MaxSize) throw new InvalidDataException();
            await Task.Run(()=>CloudFolder.ReplaceFile(path,encoded.ToArray()));
        }
        finally { writer.Release(); }
    }
}

internal sealed record SyncLogEntry(DateTimeOffset Time,string Target,string Folder,string Relative,string Reason);

internal sealed class SyncLog(string directory,string profile)
{
    private readonly WorkJournal<SyncLogEntry> store=new(directory,profile,"sync-errors");
    internal Task<SyncLogEntry[]> Read()=>store.Read();
    internal async Task Append(SyncLogEntry[] items)
    {
        if(items.Length==0) return;
        var previous=await store.Read();
        await store.Save(items.Concat(previous).Take(200).ToArray());
    }
}

internal sealed record WaitingFile(long Chat,string Root,string Identity,string Name,BusyAction Action,
    bool Cloud,CloudFolder.Entry? Eviction,int Interval,DateTimeOffset Since)
{
    internal bool Matches(long chat,string root,string identity,bool cloud,int minutes) =>
        Chat==chat && Root==root && Identity==identity && Cloud==cloud &&
        (Interval==0 || Interval==minutes && Eviction!=null) &&
        (Eviction==null || Cloud && Eviction.Name==Name && Eviction.Doc.Valid) &&
        Action is BusyAction.Ask or BusyAction.Retry or BusyAction.Wait &&
        Name.Split('/').All(TreePlan.SafeSegment);
}
#endif
