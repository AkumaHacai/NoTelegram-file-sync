#if WINDOWS
using System.Text.Json;
using TfsDesktop;

internal static class FileReviewTest
{
    internal static async Task Run()
    {
        static void Check(bool ok,[System.Runtime.CompilerServices.CallerArgumentExpression(nameof(ok))] string? message=null)
        {
            if(!ok) throw new Exception("File review check failed: "+message);
        }
        var dir=Directory.CreateTempSubdirectory("notfs-review");
        try
        {
            string root=dir.FullName;
            using var pin=CloudNative.LockRoot(root);
            string identity=CloudNative.RootIdentity(pin);
            SelectionScope scope=SelectionScope.Create(root,identity,-5,SelectionMode.Sync);
            var review=new FileReview([".gitignore",".config"],[".env","sub/.env","server.pem",".config/service.key"]);
            Check(review.Valid && review.NeedsReview(null));
            var selected=review.Apply(FileRules.Sync,false,[".env","absent.key",".config/service.key"]);
            Check(selected.ApprovedSecrets.SequenceEqual([".env"]) && !selected.DotNames);
            Check(selected.Valid(false) && selected.RetryPath(".env") && !selected.RetryPath("sub/.env"));
            Check(!FileRules.Sync.RetryPath(".env") && !FileRules.Sync.RetryPath("secret.key"));
            var choice=new FileChoice(scope,false,review.Secrets,selected.ApprovedSecrets);
            Check(choice.Valid && !review.NeedsReview(choice));
            var changed=review with {Secrets=[..review.Secrets,".env.production"]};
            Check(changed.NeedsReview(choice));
            Check(changed.Apply(FileRules.Sync,false,choice.Approved)==selected);
            Check((review with {Secrets=[".ENV"]}).NeedsReview(choice));
            Check(review.NeedsReview(choice with {Dots=null}));
            Check(!review.NeedsReview(choice with {Approved=[]}));
            var broad=review.Apply(FileRules.Backup with {EnvironmentFiles=true},true,[".config/service.key","sub/.env"]);
            Check(broad.Valid(true) && broad.DotNames && !broad.EnvironmentFiles && broad.ApprovedSecrets.Length==2);
            Check(JsonSerializer.Deserialize<FileRules>(JsonSerializer.Serialize(broad))==broad);
            Check(!JsonSerializer.Serialize(FileRules.Sync).Contains("SecretPaths"));
            Check(!JsonSerializer.SerializeToElement((FileRules.Backup with {EnvironmentFiles=true}).Wire(true)).GetProperty("EnvironmentFiles").GetBoolean());
            Check(!FileReview.ValidApprovals(["sub/.env","sub/.env"],true));
            Check(FileReview.SecretLeaf(".envrc") && FileReview.SecretLeaf(".ENVRC.local"));
            Check(FileReview.ManualWarning(".npmrc") && !FileReview.SecretLeaf(".npmrc"));
            Check(!FileReview.ManualWarning(".gitignore"));
            var item=new TreeItem(72,10,".env",11,12,"Project/.env",10,0,new string('d',64),new string('c',64));
            var tree=TreePlan.Build(0,[item]);
            Check(tree.Single().Files.Single().Restricted);
            Check(!CloudFolder.Candidate(".env") && !CloudFolder.Candidate("private.pem"));
            try { TreePlan.Build(0,[item with {Tree="Project/.ssh/.env"}]); throw new Exception("Protected folder in restore"); }
            catch(InvalidDataException) {}
            Check(!FileReview.ValidApprovals([..Enumerable.Range(0,4000).Select(i=>$"sub/{i}.key")],true));
            foreach(string name in new[]{"../.env","A:/id_rsa","D:\\a.key","x\\a.pem","plain.txt",".env.exe",
                ".env.tfskey","name.session","x.tfskey","x.key:stream","CON.key",".ssh/id_rsa",".git/secret.key"})
                Check(!(selected with {SecretPaths=name}).Valid(false),name);
            var global=new FileAutomation {SyncRules=selected};
            string config=Path.Combine(root,"file-actions.json");
            try { global.Save(config); throw new Exception("Saved approvals globally"); }
            catch(InvalidDataException) {}
            Check(!File.Exists(config));
            var prefs=new FileChoices(root,"prod-1");
            await prefs.RememberRead(scope);
            Check(await new FileChoices(root,"prod-1").CanRead(scope));
            Check(!await prefs.CanRead(scope with {Mode=SelectionMode.Backup}));
            Check(!await prefs.CanRead(scope with {Chat=0}));
            Check(!await prefs.CanRead(scope with {Identity="changed"}));
            Check(!await new FileChoices(root,"prod-2").CanRead(scope));
            await prefs.Replace(scope,choice);
            var loaded=await new FileChoices(root,"prod-1").Find(scope);
            Check(loaded!=null && loaded.Approved.SequenceEqual([".env"]) && !review.NeedsReview(loaded));
            foreach(var other in new[]{scope with {Chat=0},scope with {Chat=-6},scope with {Mode=SelectionMode.Backup},
                scope with {Mode=SelectionMode.Upload},scope with {Identity="replaced"},scope with {Folder=root+"other"}})
                Check(await prefs.Find(other)==null);
            Check(await new FileChoices(root,"test-1").Find(scope)==null);
            Check(await new FileChoices(root,"prod-2").Find(scope)==null);
            var data=File.ReadAllBytes(Path.Combine(root,"file-choices-prod-1.dpapi"));
            Check(data.AsSpan().IndexOf("server.pem"u8)<0);
            File.WriteAllBytes(Path.Combine(root,"file-choices-prod-2.dpapi"),data);
            try { await new FileChoices(root,"prod-2").Find(scope); throw new Exception("Copied journal accepted"); }
            catch(InvalidDataException) {}
            await prefs.Replace(scope,null);
            Check(await prefs.Find(scope)==null);
            await prefs.Replace(scope,choice);
            await prefs.Reset();
            Check(await prefs.Find(scope)==null && !await prefs.CanRead(scope));
            var target=new Target(-5,"synthetic","group");
            Check(JobBinding.Sync(target,root,identity,selected).Key!=JobBinding.Sync(target,root,identity,FileRules.Sync).Key);
            using var output=new StringWriter();
            using var client=new DriveClient(new StringReader(
                "{\"ok\":true,\"dots\":[\".gitignore\"],\"secrets\":[\".env\"]}\n"+
                "{\"ok\":true,\"uploaded\":1,\"downloaded\":0,\"conflicts\":0,\"skipped\":0}\n"+
                "{\"ok\":true,\"dots\":[],\"secrets\":[\"../.env\"]}\n"),output);
            var list=await client.ReviewFolderAsync(root,-5,FileRules.Sync,false);
            Check(list.Valid && list.Secrets.SequenceEqual([".env"]));
            Check((await client.SyncAsync(root,-5,selection:selected)).Uploaded==1);
            try { await client.ReviewFolderAsync(root,-5,FileRules.Sync,false); throw new Exception("Unsafe review accepted"); }
            catch(InvalidDataException) {}
            var requests=output.ToString().Split('\n',StringSplitOptions.RemoveEmptyEntries)
                .Select(line=>JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
            Check(requests[0].GetProperty("op").GetString()=="reviewfolder");
            Check(requests[0].GetProperty("rules").GetProperty("ApprovedSecrets").GetArrayLength()==0);
            Check(requests[1].GetProperty("rules").GetProperty("ApprovedSecrets")[0].GetString()==".env");
            foreach(string name in new[]{".env","sub.env","server.pem","credentials.json","id_rsa"})
                Check(DriveLink.RequiresConfirmation(name) && !DriveLink.SafeDocument(name));
        }
        finally { dir.Delete(true); }
        Console.WriteLine("Passed: file review, exact paths, masks, scope isolation, defaults, encrypted choices and reset.");
    }
}
#endif
