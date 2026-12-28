using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using static TfsDesktop.CloudNative;
namespace TfsDesktop;

// Callback arguments are valid only until the delegate returns. Copy values,
// never keep native pointers. Complete every non-cancelled read via CfExecute.
internal sealed class CloudConnection : IDisposable
{
    internal delegate Task Download(string identity,long size,Func<string,Task> consume,CancellationToken cancel);
    private readonly Download download;
    private readonly Action<Exception> error;
    private readonly Callback fetch, cancel;
    private readonly ConcurrentDictionary<(long,long),CancellationTokenSource> active=new();
    private readonly CancellationTokenSource stop=new();
    private readonly TaskCompletionSource drained=new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task Drained => drained.Task;
    private long connection;
    private readonly Microsoft.Win32.SafeHandles.SafeFileHandle directory;
    internal string RootId {get;}

    internal CloudConnection(string path,string scope,Download download,Action<Exception> error,bool selected=false,bool reconnect=false)
    {
        this.download=download;
        this.error=error;
        fetch=Fetch;
        cancel=Cancel;
        directory=LockRoot(path);
        try
        {
            RootId=CloudNative.RootIdentity(directory);
            if(selected) FolderSafety.Require(path);
            Register(path,scope,selected,reconnect);
            CallbackEntry[] callbacks=[
                new(){Type=0,Function=Marshal.GetFunctionPointerForDelegate(fetch)},
                new(){Type=2,Function=Marshal.GetFunctionPointerForDelegate(cancel)},
                new(){Type=-1}];
            CloudNative.Check(CfConnectSyncRoot(path,callbacks,0,0,out connection));
        }
        catch { directory.Dispose(); throw; }
    }

    private void Cancel(in CallbackInfo info,in CloudNative.Range range)
    {
        try { if(active.TryGetValue((info.Transfer,info.Request),out var token)) token.Cancel(); }
        catch(ObjectDisposedException) {}
    }
    private void Fetch(in CallbackInfo native,in CloudNative.Range request)
    {
        var info=native;
        var range=request;
        try
        {
            string key=info.Length==64 && info.Identity!=0 ? Marshal.PtrToStringAnsi(info.Identity,64)! : "";
            var token=CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            if(!active.TryAdd((info.Transfer,info.Request),token))
            {
                token.Dispose();
                throw new IOException("Duplicate transfer");
            }
            _=Task.Run(()=>ReadAsync(info,range,key,token));
        }
        catch(Exception) { Fail(info,range); }
    }

    private static void Fail(CallbackInfo info,CloudNative.Range range)
    {
        try { Transfer(info,range.Offset,range.Length,0,unchecked((int)0xc000cf12)); }
        catch (Exception) { /* request already gone */ }
    }

    private async Task ReadAsync(CallbackInfo info,CloudNative.Range range,string key,CancellationTokenSource token)
    {
        long done=0;
        try
        {
            if(key.Length!=64 || range.Offset<0 || range.Offset>=info.SizeBytes || range.Length<=0)
                throw new InvalidDataException();
            long count=Math.Min(range.Length,info.SizeBytes-range.Offset);
            using var heartbeat=new Timer(_=>CfReportProviderProgress(info.Connection,info.Transfer,count,
                Interlocked.Read(ref done)),null,TimeSpan.FromSeconds(10),TimeSpan.FromSeconds(10));
            token.Token.ThrowIfCancellationRequested();
            await download(key,info.SizeBytes,async path=>
            {
                await using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,65536,true);
                if(file.Length!=info.SizeBytes) throw new InvalidDataException();
                file.Position=range.Offset;
                byte[] buffer=GC.AllocateArray<byte>(1024*1024,pinned:true);
                var pin=GCHandle.Alloc(buffer,GCHandleType.Pinned);
                try
                {
                    while(done<count)
                    {
                        int n=(int)Math.Min(count-done,buffer.Length);
                        await file.ReadExactlyAsync(buffer.AsMemory(0,n),token.Token);
                        token.Token.ThrowIfCancellationRequested();
                        TransferJob.Current.Value?.Token.ThrowIfCancellationRequested();
                        Transfer(info,range.Offset+done,n,pin.AddrOfPinnedObject());
                        Interlocked.Add(ref done,n);
                    }
                }
                finally { pin.Free(); }
            },token.Token);
            if(done!=count) throw new IOException();
        }
        catch(Exception e)
        {
            Fail(info,range);
            if(!token.IsCancellationRequested && e is not OperationCanceledException) error(e);
        }
        finally
        {
            active.TryRemove((info.Transfer,info.Request),out _);
            if(stop.IsCancellationRequested && active.IsEmpty) drained.TrySetResult();
            token.Dispose();
        }
    }

    // Explicit downloads do not open a pending Windows read while Telegram
    // fetches and verifies all parts. Recheck identity after the network wait.
    internal async Task Hydrate(string path,string key,long size,Action<long>? progress=null)
    {
        void Validate(State state)
        {
            if(state.Identity!=key || state.Size!=size || !state.InSync)
                throw new InvalidOperationException(CloudFolder.ChangedDuringReturn);
        }
        var state=Inspect(path);
        Validate(state);
        if(!state.Offline) return;
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(stop.Token,TransferJob.Current.Value?.Token ?? default);
        var cancel=linked.Token;
        await download(key,size,async source=>
        {
            cancel.ThrowIfCancellationRequested();
            using var handle=OpenForTransfer(path);
            var current=Inspect(handle);
            Validate(current);
            if(!current.Offline) return;
            using var input=new FileStream(source,FileMode.Open,FileAccess.Read,FileShare.Read,65536,true);
            if(input.Length!=size) throw new InvalidDataException();
            CloudNative.Check(CfGetTransferKey(handle,out var transfer));
            try
            {
                var info=new CallbackInfo{Connection=connection,Transfer=transfer};
                var buffer=GC.AllocateArray<byte>(1024*1024,pinned:true);
                var pin=GCHandle.Alloc(buffer,GCHandleType.Pinned);
                try
                {
                    long next=0;
                    for(long offset=0;offset<size;)
                    {
                        int n=(int)Math.Min(size-offset,buffer.Length);
                        await input.ReadExactlyAsync(buffer.AsMemory(0,n),cancel);
                        Transfer(info,offset,n,pin.AddrOfPinnedObject());
                        offset+=n;
                        if(offset==size || Environment.TickCount64>=next)
                        {
                            progress?.Invoke(offset);
                            next=Environment.TickCount64+200;
                        }
                    }
                }
                finally { pin.Free(); }
            }
            finally { CfReleaseTransferKey(handle,in transfer); }
        },cancel);
        var final=Inspect(path);
        Validate(final);
        if(final.Offline) throw new IOException("Incomplete hydration");
    }

    public void Dispose()
    {
        if(stop.IsCancellationRequested) return;
        stop.Cancel();
        CfDisconnectSyncRoot(connection);
        if(active.IsEmpty) drained.TrySetResult();
        directory.Dispose();
        GC.KeepAlive(this);
    }
}
