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
        queue.Record(@"Draft\Sub\one.txt",0);
        queue.Record("draft/two.txt",5);
        queue.Record("Drafts/two.txt",10);
        queue.Forget("DRAFT");
        Check(queue.Take(1500) is ["Drafts/two.txt"],"forget a deleted directory and its descendants only");
        queue.Record("temp/a.txt",0);
        queue.Record("temp2/b.txt",1);
        queue.Record("final.txt",2,"TEMP");
        Check(queue.Take(1500) is ["temp2/b.txt","final.txt"] or ["final.txt","temp2/b.txt"],"discard stale paths on rename");
        queue.Record(null,0);
        queue.Forget("gone");
        Check(queue.Take(1500) is [],"deletion must not discard a required rescan");
        foreach(string owner in new[]{@"docs\~$отчёт.docx","docs/.~lock.doc.odt#","docs/.file.SWP"})
            queue.Record(owner,0);
        Check(!queue.Pending,"editor locks must not start a job or fill its history");
        queue.Record("docs/.gitignore",0);
        queue.Record("docs/report.docx",2,"docs/~$report.docx");
        Check(queue.Take(1500) is ["docs/.gitignore","docs/report.docx"],"keep real saves and configurable dot names");
        queue.Interrupted(10);
        Check(queue.Pending && queue.Take(500)==null && queue.Take(1500) is [],"recover without any later save");
        queue.Interrupted(10);
        queue.Record("during-retry.txt",100);
        queue.Reconciled();
        Check(queue.Take(1500) is ["during-retry.txt"],"successful retry preserves concurrent edits without a second full scan");
        queue.Interrupted(10);
        queue.Record(null,200);
        queue.Reconciled();
        Check(queue.Take(1500) is [],"successful retry cannot clear a later watcher overflow");
        queue.Record("next",2000);
        Check(queue.Take(4000) is ["next"] && queue.Take(5000)==null,"retain a second save during upload");
        foreach(int count in new[]{19,20,21,64})
        {
            for(int i=0;i<count;i++) queue.Record($"file{i}",6000);
            Check(queue.Take(8000)?.Length==count && !queue.Pending,"keep the changed paths up to the adapter limit");
        }
        for(int i=0;i<65;i++) queue.Record($"file{i}",6000);
        Check(queue.Take(8000) is [] && !queue.Pending,"too many paths require a single full scan");
        for(int i=0;i<50;i++) queue.Record($"{i}/{new string('x',180)}",6000);
        Check(queue.Take(8000) is [],"long paths still bound the size of one request");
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
            string ownerPath=Path.Combine(sub,"~$документ.docx");
            File.WriteAllText(ownerPath,"Word");
            File.WriteAllText(Path.Combine(sub,".~lock.документ.odt#"),"LibreOffice");
            File.WriteAllText(Path.Combine(sub,".документ.swp"),"Vim");
            File.WriteAllText(file,"first save");
            await ExpectDocument();
            File.Delete(ownerPath);
            File.WriteAllText(temp,"second save");
            File.Move(temp,file,true);
            await ExpectDocument();
            watch.Dispose();
            File.WriteAllText(file,"disconnected");
            Check(!watch.Listening && watch.Changes.Take(Environment.TickCount64+10000)==null,"stop on disconnect");
        }
        finally {root.Delete(true);}
        Console.WriteLine("Passed: folder watcher, editor locks, real save, atomic replacement, interrupted scans, subtree removal, overflow, disconnect.");
    }
}
