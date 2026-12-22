#if WINDOWS
using System.Text.Json;
using TfsDesktop;

internal static class SourceConsentTest
{
    internal static async Task Run()
    {
        static void Check(bool ok)
        {
            if(!ok) throw new Exception("Source consent check failed");
        }
        var local=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var parent=Directory.CreateDirectory(Path.Combine(local,"NoTFS-selection-"+Guid.NewGuid().ToString("N")));
        try
        {
            var folder=parent.CreateSubdirectory("Packs").FullName;
            var sample=Path.Combine(folder,"kick.wav");
            File.WriteAllText(sample,"sample");
            var path=FolderSafety.RequireSource(folder);
            Check(FolderSafety.SourceOnly(path));
            CloudFolder.RequireLocalSource(path);
            try { FolderSafety.Require(path); throw new Exception("Destination accepted"); }
            catch(InvalidOperationException ex) when(ex.Message==FolderSafety.Blocked) {}
            using var log=new StringWriter();
            using var client=new DriveClient(new StringReader("{\"ok\":true,\"uploaded\":1,\"downloaded\":0,\"conflicts\":0,\"skipped\":0}\n"),log);
            async Task Rejected(bool receive)
            {
                try { await client.SyncAsync(path,0,receive:receive); throw new Exception("Expected rejection"); }
                catch(InvalidOperationException) {}
            }
            await Rejected(false);
            using(var pin=CloudNative.LockRoot(path)) client.ApproveSource(path,CloudNative.RootIdentity(pin));
            await Rejected(true);
            try { await client.SyncAsync(path,-112); throw new Exception("Approval crossed chats"); }
            catch(InvalidOperationException ex) when(ex.Message==FolderSafety.ReadOnly) {}
            try { await client.PlanBackupAsync(path,0); throw new Exception("Approval crossed modes"); }
            catch(InvalidOperationException ex) when(ex.Message==FolderSafety.ReadOnly) {}
            using(var pin=CloudNative.LockRoot(path))
                client.ApproveSource(path,CloudNative.RootIdentity(pin),-110,SelectionMode.Compare);
            try { await client.SyncAsync(path,-110); throw new Exception("Comparison authorized sync"); }
            catch(InvalidOperationException ex) when(ex.Message==FolderSafety.ReadOnly) {}
            Check(log.ToString()=="");
            Check((await client.SyncAsync(path,0)).Uploaded==1);
            var request=JsonSerializer.Deserialize<JsonElement>(log.ToString());
            Check(request.GetProperty("folder").GetProperty("confirmed_read_only").GetString()==path);
            var target=new Target(0,"","saved");
            var rule=BackupRule.Create(target,path,"saved","test-only-credential","",false);
            Check(rule.NewKey()=="");
            try { BackupRule.Create(target,path,"local","",Path.Combine(parent.FullName,"test.tfskey"),false);
                throw new Exception("Key destination accepted"); }
            catch(InvalidOperationException ex) when(ex.Message==FolderSafety.Blocked) {}
            File.Delete(sample);
            Directory.Delete(folder);
            Directory.CreateDirectory(folder);
            await Rejected(false);
            try { rule.NewKey(); throw new Exception("Replaced source accepted"); }
            catch(InvalidDataException) {}
            Check(log.ToString().Split('\n',StringSplitOptions.RemoveEmptyEntries).Length==1);
            Directory.Delete(folder);
        }
        finally
        {
            if(parent.Exists) parent.Delete(true);
        }
        Console.WriteLine("Passed: application folder consent, outbound only, identity changes and protected key destinations.");
    }
}
#endif
