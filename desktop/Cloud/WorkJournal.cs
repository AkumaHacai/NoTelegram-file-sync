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

    // File.Exists also returns false for access errors. Only a missing journal
    // means defaults are safe, especially for the Telegram connection.
    private FileStream? Open()
    {
        try { return File.OpenRead(path); }
        catch(Exception ex) when(ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    internal async Task<T[]> Read()
    {
        using var stream=Open();
        if(stream==null) return [];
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
            if(items.Length==0)
            {
                try { await RetryWrite(()=>File.Delete(path)); }
                catch(DirectoryNotFoundException) {}
                return;
            }
            Directory.CreateDirectory(directory);
            var data=JsonSerializer.SerializeToUtf8Bytes(new Payload(profile,name,items));
            Windows.Storage.Streams.IBuffer encoded;
            try { encoded=await new DataProtectionProvider("LOCAL=user").ProtectAsync(data.AsBuffer()); }
            finally { CryptographicOperations.ZeroMemory(data); }
            if(encoded.Length>MaxSize) throw new InvalidDataException();
            var bytes=encoded.ToArray();
            await RetryWrite(()=>CloudFolder.ReplaceFile(path,bytes,CloudNative.ReplaceJournal));
        }
        finally { writer.Release(); }
    }

    // A short-lived reader can prevent atomic replacement on Windows. The
    // writer remains serialized and callers still wait for durable success.
    private static async Task RetryWrite(Action write)
    {
        for(int delay=20;;delay*=2)
        {
            try
            {
                await Task.Run(write).ConfigureAwait(false);
                return;
            }
            catch(Exception ex) when(delay<=320 &&
                (ex is UnauthorizedAccessException || ex is IOException io && CloudNative.Busy(io)))
            {
                await Task.Delay(delay).ConfigureAwait(false);
            }
        }
    }
}

// Authenticate the whole journal first. One bad rule must not disable unrelated
// folders, and two conflicting approvals must never be resolved by array order.
internal sealed class SyncRuleStore(string directory,string profile)
{
    private readonly WorkJournal<JsonElement> store=new(directory,profile,"sync-schedules");
    private JsonElement[] rejected=[];
    internal int Skipped=>rejected.Length;

    private static long? Destination(JsonElement row)=>
        row.ValueKind==JsonValueKind.Object && row.TryGetProperty("Target",out var target) &&
        target.ValueKind==JsonValueKind.Object && target.TryGetProperty("Id",out var id) &&
        id.ValueKind==JsonValueKind.Number && id.TryGetInt64(out var value) ? value : null;

    internal async Task<SyncRule[]> Read()
    {
        List<SyncRule> valid=[];
        List<JsonElement> invalid=[];
        foreach(var group in (await store.Read()).GroupBy(Destination))
        {
            if(group.Key!=null && group.Count()==1)
            {
                try
                {
                    if(group.First().Deserialize<SyncRule>() is {Valid:true} rule && rule.Target.Id==group.Key)
                    {
                        valid.Add(rule);
                        continue;
                    }
                }
                catch(JsonException) { }
            }
            invalid.AddRange(group);
        }
        rejected=invalid.ToArray();
        return valid.ToArray();
    }

    internal async Task Save(SyncRule[] rules)
    {
        var ids=rules.Select(r=>r.Target.Id).ToHashSet();
        if(ids.Count!=rules.Length || rules.Any(r=>!r.Valid)) throw new InvalidDataException();
        // Preserve unreadable rows on unrelated edits. Only a new explicit
        // connection to the same destination can replace a rejected approval.
        var keep=rejected.Where(row=>Destination(row) is not long id || !ids.Contains(id)).ToArray();
        await store.Save([..rules.Select(r=>JsonSerializer.SerializeToElement(r)),..keep]);
        rejected=keep;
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

internal enum FileState { Ready, Busy, Missing, Denied, Unreadable, RootChanged, RootUnavailable }

internal sealed record WaitingFile(long Chat,string Root,string Identity,string Name,BusyAction Action,
    bool Cloud,CloudFolder.Entry? Eviction,int Interval,DateTimeOffset Since)
{
    public FileRules Rules {get;init;}=FileRules.Sync;
    [System.Text.Json.Serialization.JsonIgnore] internal DateTimeOffset NextProbe {get;init;}
    [System.Text.Json.Serialization.JsonIgnore] internal bool Offered {get;init;}
    [System.Text.Json.Serialization.JsonIgnore] internal bool QuestionPending {get;init;}

    // Compare the actual Windows identities, including cloud placeholders,
    // before and after consent. Never open the content of a locked file.
    internal string? LockedIdentity()
    {
        try
        {
            using var root=CloudNative.LockRoot(Root);
            if(CloudNative.RootIdentity(root)!=Identity) return null;
            using var parents=CloudFolder.PinParents(Root,Name);
            if(parents==null) return null;
            var path=Path.Combine(Root,Name);
            if(!CloudNative.InUse(path,Cloud)) return null;
            return CloudNative.WaitIdentity(path);
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or InvalidDataException)
        { return null; }
    }
    internal bool CanSnapshot=>!Cloud && Eviction==null && Action==BusyAction.Wait && ShadowSnapshot.Candidate(Name);
    internal bool ShouldOffer(DateTimeOffset now)=>CanSnapshot && !Offered && now-Since>=TimeSpan.FromMinutes(5);
    [System.Text.Json.Serialization.JsonIgnore] internal int Delay {get;init;}

    // Probe scheduling may advance while a user is answering. Only the
    // same wait, file, rules and requested action can inherit that answer.
    internal bool SameQuestion(WaitingFile? current)=>current!=null &&
        this==(current with {NextProbe=NextProbe,Delay=Delay});

    internal WaitingFile Later(DateTimeOffset now,int minimum=3)
    {
        int seconds=Math.Clamp(Delay*2,minimum,60);
        return this with {NextProbe=now.AddSeconds(seconds),Delay=seconds};
    }

    // An explicit Retry is a single attempt. Only a Wait may be resumed
    // automatically after a temporary network outage, for the same root.
    internal WaitingFile? AfterOutage(string identity,DateTimeOffset now) =>
        !Cloud && Identity==identity && Action==BusyAction.Wait ? Later(now,15) : null;

    // Only loss of the root invalidates an entire batch. One inaccessible child
    // must not suppress or remove the other waits in the same folder.
    internal static Dictionary<WaitingFile,FileState> Check(IEnumerable<WaitingFile> pending)
    {
        var result=new Dictionary<WaitingFile,FileState>();
        foreach(var group in pending.GroupBy(p=>p.Root))
        {
            try
            {
                using var pin=CloudNative.LockRoot(group.Key);
                string identity=CloudNative.RootIdentity(pin);
                foreach(var file in group)
                {
                    if(file.Identity!=identity) { result[file]=FileState.RootChanged; continue; }
                    try { result[file]=CloudFolder.ProbeBusy(file.Root,file.Name,file.Cloud)?FileState.Busy:FileState.Ready; }
                    catch(IOException e) when(CloudNative.Busy(e)) { result[file]=FileState.Busy; }
                    catch(Exception e) when(e is IOException or InvalidDataException or UnauthorizedAccessException)
                    {
                        result[file]=(e.HResult&0xffff) switch {
                            2 or 3=>FileState.Missing, 5=>FileState.Denied, _=>FileState.Unreadable };
                    }
                }
            }
            catch(Exception e) when(e is IOException or UnauthorizedAccessException)
            {
                foreach(var file in group) result[file]=FileState.RootUnavailable;
            }
        }
        return result;
    }

    internal bool Matches(long chat,string root,string identity,bool cloud,int minutes) =>
        Chat==chat && Root==root && Identity==identity && Cloud==cloud &&
        (Interval==0 || Interval==minutes && Eviction!=null) &&
        (Eviction==null || Cloud && Eviction.Name==Name && Eviction.Doc.Valid) &&
        Action is BusyAction.Ask or BusyAction.Retry or BusyAction.Wait &&
        Rules?.Valid(false)==true && (Cloud ? Name.Split('/').All(TreePlan.SafeSegment) : Rules.RetryPath(Name));
}
#endif
