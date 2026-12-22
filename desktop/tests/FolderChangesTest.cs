using TfsDesktop;

internal static class FolderChangesTest
{
    private static void Check(bool success,string purpose)
    {
        if(!success) throw new InvalidOperationException(purpose);
    }

    internal static async Task Run()
    {
        var queue=new FolderChanges();
        queue.Record(@"notes\temporary.tmp",0);
        queue.Record(@"notes\file.txt",300,@"notes\temporary.tmp");
        queue.Record("notes/FILE.txt",600);
        queue.Record("other.txt",700);
        queue.Forget("OTHER.txt");
        Check(queue.Take(701)==null && queue.Take(700+FolderChanges.QuietMs) is ["notes/FILE.txt"],"coalesce save and rename");
        queue.Record("next",2000);
        Check(queue.Take(4000) is ["next"] && queue.Take(5000)==null,"retain a second save during upload");
        for(int i=0;i<20;i++) queue.Record($"file{i}",6000);
        Check(queue.Take(8000) is [],"mass edits need a full protected scan");
        queue.Record("tiny",9000);
        queue.Record(null,9001);
        queue.Record("after",9002);
        Check(queue.Take(11000) is [],"overflow requests a single scan");
        for(int i=0;i<=FolderChanges.MaxWaitMs;i+=500) queue.Record("log",12000+i);
        Check(queue.Take(12000+FolderChanges.MaxWaitMs) is ["log"],"busy writer cannot starve the folder");

        var root=Directory.CreateTempSubdirectory("NoTFS-changes-");
        try
        {
            string sub=root.CreateSubdirectory("notes").FullName;
            string file=Path.Combine(sub,"документ.txt");
            string temp=Path.Combine(sub,"saving.tmp");
            File.WriteAllText(file,"before");
            var saved=new Target(0,"","saved");
            var unavailable=Path.Combine(root.FullName,"offline");
            using(var recovery=new FolderWatch(saved,unavailable))
            {
                long time=Environment.TickCount64;
                Check(!recovery.Listening && recovery.Changes.Take(time+2000) is [],"unavailable watcher requests a scan");
                Directory.CreateDirectory(unavailable);
                recovery.EnsureListening(time+32000);
                Check(recovery.Listening && recovery.Changes.Take(time+34000) is [],"catch up after reopening");
            }
            using var watch=new FolderWatch(saved,root.FullName);
            Check(watch.Listening,"start monitoring");
            async Task ExpectDocument()
            {
                long start=Environment.TickCount64;
                while(Environment.TickCount64-start<10000)
                {
                    if(watch.Changes.Take(Environment.TickCount64) is {} names)
                    {
                        Check(names is ["notes/документ.txt"],"only the final saved path belongs in the upload");
                        return;
                    }
                    await Task.Delay(50);
                }
                throw new TimeoutException("no file event");
            }
            File.WriteAllText(file,"first save");
            await ExpectDocument();
            File.WriteAllText(temp,"second save");
            File.Move(temp,file,true);
            await ExpectDocument();
            watch.Dispose();
            File.WriteAllText(file,"disconnected");
            Check(!watch.Listening && watch.Changes.Take(Environment.TickCount64+10000)==null,"stop on disconnect");
        }
        finally {root.Delete(true);}
        Console.WriteLine("Passed: folder watcher, real save, atomic replacement, batch limits, overflow, disconnect.");
    }
}
