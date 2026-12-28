using TfsDesktop;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

internal static class NativeTest
{
    [DllImport("cldapi.dll")]
    private static extern int CfSetPinState(SafeFileHandle file,int state,int flags,nint overlapped);

    internal static async Task Run()
    {
        var temp=Directory.CreateTempSubdirectory("tfs-cloud-");
        string root=temp.CreateSubdirectory("drive").FullName;
        string original=Path.Combine(temp.FullName,"source");
        var data=RandomNumberGenerator.GetBytes(2200197);
        File.WriteAllBytes(original,data);
        string key=new('A',64);
        string file=Path.Combine(root,"Тест.txt");
        string pinned=Path.Combine(root,"Закреплено.txt");
        string pinnedKey=new('C',64);
        string offlineSource=Path.Combine(temp.FullName,"offline-source");
        var offlineData=RandomNumberGenerator.GetBytes(4119);
        File.WriteAllBytes(offlineSource,offlineData);
        int reads=0,pinnedReads=0;
        var queue=new TransferQueue();
        queue.SetAvailability(false,true);
        int offlineReads=0;
        Task Download(string id,long size,Func<string,Task> consume,CancellationToken token)
        {
            if(id==pinnedKey && size==offlineData.Length)
            {
                Interlocked.Increment(ref pinnedReads);
                return consume(offlineSource);
            }
            if(id!=key || size!=data.Length) throw new InvalidDataException();
            if(queue.Offline)
            {
                Interlocked.Increment(ref offlineReads);
                return queue.AdmitProvider(1,"group","read",token,reading:true);
            }
            Interlocked.Increment(ref reads);
            return consume(original);
        }
        bool registered=false;
        try
        {
            using(var provider=new CloudConnection(root,"test",Download,Console.WriteLine))
            {
                registered=true;
                CloudNative.Create(root,Path.GetFileName(file),key,data.Length,DateTimeOffset.Now.ToUnixTimeSeconds());
                var state=CloudNative.Inspect(file);
                Console.WriteLine(state);
                if(!state.Offline || state.Size!=data.Length || reads!=0 || state.Identity!=key) throw new Exception("placeholder");
                // Use the real Windows placeholder and a synthetic offline
                // queue. Do not disconnect the runner or access Telegram.
                var elapsed=System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    await Task.Run(()=>File.ReadAllBytes(file)).WaitAsync(TimeSpan.FromSeconds(8));
                    throw new Exception("Unavailable file was read while offline");
                }
                catch(IOException) {}
                if(offlineReads==0 || queue.Waiting!=0 || reads!=0 || !CloudNative.Inspect(file).Offline)
                    throw new Exception("Offline read bypassed provider or left an active transfer");
                Console.WriteLine($"Passed: offline Windows read failed in {elapsed.ElapsedMilliseconds} ms without hydration.");
                queue.SetAvailability(false,false);
                var start=new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!)
                {
                    UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true
                };
                start.ArgumentList.Add("--read-fixture");
                start.ArgumentList.Add(file);
                using(var editor=System.Diagnostics.Process.Start(start)!)
                {
                    await editor.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
                    string bytes=(await editor.StandardOutput.ReadToEndAsync()).Trim();
                    if(bytes!=Convert.ToHexString(SHA256.HashData(data)) || reads==0) throw new Exception("fetch");
                }
                Console.WriteLine("Passed: separate process read exact file bytes.");
                Console.WriteLine(CloudNative.Inspect(file));
                CloudNative.Create(root,Path.GetFileName(pinned),pinnedKey,offlineData.Length,DateTimeOffset.Now.ToUnixTimeSeconds());
                using(var handle=CloudNative.OpenForTransfer(pinned))
                    CloudNative.Check(CfSetPinState(handle,1,0,0)); // CF_PIN_STATE_PINNED
                if(!(await File.ReadAllBytesAsync(pinned)).SequenceEqual(offlineData) || !CloudNative.Inspect(pinned).Pinned)
                    throw new Exception("pin or hydrate");
                using(var local=CloudNative.Exclusive(pinned))
                {
                    try { CloudNative.Evict(local.SafeFileHandle,pinnedKey); throw new Exception("evicted pinned file"); }
                    catch(IOException) {}
                }
                File.WriteAllBytes(file,data);
                if(CloudNative.Inspect(file).InSync) throw new Exception("dirty");
                key=new('B',64);
                using(var local=CloudNative.Exclusive(file))
                {
                    if(!SHA256.HashData(local).SequenceEqual(SHA256.HashData(data))) throw new Exception("bytes");
                    CloudNative.Mark(local.SafeFileHandle,key);
                    CloudNative.Evict(local.SafeFileHandle,key);
                }
                if(!CloudNative.Inspect(file).Offline) throw new Exception("evict");
            }
            int before=pinnedReads;
            // Hydrated files may appear as ordinary files while the provider
            // is disconnected. Check the actual bytes before reconnecting.
            if(before==0 || !(await File.ReadAllBytesAsync(pinned)).SequenceEqual(offlineData) || pinnedReads!=before)
                throw new Exception("pinned file unavailable without provider");
            using(var provider=new CloudConnection(root,"test",Download,Console.WriteLine))
            {
                if(CloudNative.Inspect(pinned) is not {Pinned:true,Offline:false} ||
                    !File.ReadAllBytes(pinned).SequenceEqual(offlineData) || pinnedReads!=before)
                    throw new Exception("pinned file changed across reconnect");
                Console.WriteLine("Passed: pinned bytes available without provider after evicting a different file.");
                if(!(await File.ReadAllBytesAsync(file)).SequenceEqual(data) || reads<2) throw new Exception("reconnect");
                string replacement=Path.Combine(temp.FullName,"edit");
                File.WriteAllBytes(replacement,data);
                File.Move(replacement,file,true);
                using(var local=CloudNative.Exclusive(file)) CloudNative.Mark(local.SafeFileHandle,key);
                if(CloudNative.Inspect(file).Identity!=key) throw new Exception("replace");
            }
            int errors=0,cancels=0;
            async Task Cancelled(string id,long size,Func<string,Task> consume,CancellationToken cancel)
            {
                var job=new TransferQueue().Observe(0,"test","cancel");
                TransferJob.Current.Value=job;
                job.Cancel();
                Interlocked.Increment(ref cancels);
                try { await consume(original); }
                finally { job.Finish(TransferState.Cancelled); }
            }
            var reading=new CloudConnection(root,"test",Cancelled,_=>Interlocked.Increment(ref errors));
            try
            {
                CloudNative.Create(root,"cancel.txt",key,data.Length,DateTimeOffset.Now.ToUnixTimeSeconds());
                try { await File.ReadAllBytesAsync(Path.Combine(root,"cancel.txt")).WaitAsync(TimeSpan.FromSeconds(15)); throw new Exception("cancel ignored"); }
                catch(IOException) {}
            }
            finally { reading.Dispose(); await reading.Drained; }
            if(cancels==0 || errors!=0) throw new Exception("cancel reported as a network error");
            Console.WriteLine("Passed: NTFS Cloud Files and real reads, edit, eviction, remount, replacement and cancellation.");
        }
        finally
        {
            if(registered) CloudNative.Check(CloudNative.CfUnregisterSyncRoot(root));
            temp.Delete(true);
        }
    }
}
