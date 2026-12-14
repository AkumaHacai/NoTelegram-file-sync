using TfsDesktop;
using System.Security.Cryptography;

internal static class NativeTest
{
    internal static async Task Run()
    {
        var temp=Directory.CreateTempSubdirectory("tfs-cloud-");
        string root=temp.CreateSubdirectory("drive").FullName;
        string original=Path.Combine(temp.FullName,"source");
        var data=RandomNumberGenerator.GetBytes(2200197);
        File.WriteAllBytes(original,data);
        string key=new('A',64);
        string file=Path.Combine(root,"Тест.txt");
        int reads=0;
        Task Download(string id,long size,Func<string,Task> consume,CancellationToken token)
        {
            if(id!=key || size!=data.Length) throw new InvalidDataException();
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
            using(var provider=new CloudConnection(root,"test",Download,Console.WriteLine))
            {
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
