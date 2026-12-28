using System.Security.Principal;
using System.IO.Pipes;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private sealed class DelayedDirectory : TextReader
    {
        internal readonly TaskCompletionSource<string?> Reply=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override Task<string?> ReadLineAsync()=>Reply.Task;
    }

    // --smoke-test --lifetime-test --background-check. No shell registration,
    // Telegram profile or real activation channel.
    private async Task CheckBackgroundRegressions()
    {
        if(!App.Smoke || _client!=null || _session!=null) throw new InvalidOperationException();
        var failures=new List<string>();
        void Check(bool value,string label)
        {
            App.Record((value?"PASS ":"FAIL ")+label);
            if(!value) failures.Add(label);
        }

        var channel=Guid.NewGuid();
        using var user=WindowsIdentity.GetCurrent();
        using var process=System.Diagnostics.Process.GetCurrentProcess();
        string LegacyPipe(Guid id)=>$"TFS-{user.User?.Value}-{process.SessionId}-offline-{id:N}";
        var pipe=LegacyPipe(channel);
        using(var owner=new Activation(channel))
        {
            Check(!owner.Forward(ExplorerRequest.Show),"isolated owner");
            Check(await Task.Run(()=>
            {
                using var second=new Mutex(false,@"Local\"+pipe);
                if(!second.WaitOne(0)) return true;
                second.ReleaseMutex();
                return false;
            }),"old version cannot become a second owner");
            var posted=new TaskCompletionSource<ExplorerRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            _=owner.Listen(request=>posted.TrySetResult(request));
            using(var client=new NamedPipeClientStream(".",pipe,PipeDirection.Out,PipeOptions.CurrentUserOnly))
            {
                await client.ConnectAsync(3000);
                using var writer=new StreamWriter(client);
                writer.WriteLine(ExplorerRequest.Choose);
            }
            Check((await posted.Task.WaitAsync(TimeSpan.FromSeconds(4))).Action==ExplorerRequest.Choose,
                "old version forwards to new owner");
        }
        channel=Guid.NewGuid();
        pipe=LegacyPipe(channel);
        using(var oldOwner=new Mutex(true,@"Local\"+pipe))
        using(var server=new NamedPipeServerStream(pipe,PipeDirection.In,1,
            PipeTransmissionMode.Byte,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly))
        {
            var connected=server.WaitForConnectionAsync();
            var forwarding=Task.Run(()=>
            {
                using var second=new Activation(channel);
                return second.Forward(ExplorerRequest.Show);
            });
            await connected.WaitAsync(TimeSpan.FromSeconds(4));
            using var reader=new StreamReader(server);
            Check(await reader.ReadLineAsync()==ExplorerRequest.Show.Encode(),"legacy pipe receives activation");
            Check(await forwarding,"new version forwards to old owner");
            oldOwner.ReleaseMutex();
        }
        var dir=Directory.CreateTempSubdirectory("notfs-wake-");
        try
        {
            var target=new Target(-55,"fixture","group");
            var path=dir.CreateSubdirectory("documents").FullName;
            using var pin=CloudNative.LockRoot(path);
            var identity=CloudNative.RootIdentity(pin);
            var rule=SyncRule.Live(target,path,identity,FileRules.Sync,"known",false);
            _session=new(42,1_990_000_000);
            using var output=new StringWriter();
            const string response="""{"ok":true,"targets":[{"id":-55,"title":"fixture","kind":"group"}]}""";
            // These fixtures answer directory requests only. Keep the first
            // page cached so speculative listing cannot consume a reply.
            _recentPages[target.Id]=new([],null);
            _client=new DriveClient(new StringReader(response+"\n"+response),output);
            _syncRules[target.Id]=rule;
            Check(!await TryRestoreRule(rule),"unavailable directory defers saved rule");
            _reconcile=true;
            await Recheck();
            Check(_folders.GetValueOrDefault(target.Id)==path,"wake reconnects cold directory");
            Check(!_awaitingDirectory.Contains(target.Id),"no duplicate recovery");
            _reconcile=true;
            await Recheck();
            Check(_folders.Count==1 && _connections.Count==1,"second wake retains a single binding");
            DisconnectSync(target.Id);
            _targets.RemoveAll(t=>t.Id==target.Id);
            _client.Dispose();
            const string empty="""{"ok":true,"targets":[]}""";
            _client=new DriveClient(new StringReader(empty+"\n"+response+"\n"+response),TextWriter.Null);
            await TryRestoreRule(rule);
            _reconcile=true;
            await Recheck();
            Check(_awaitingDirectory.Contains(target.Id) && !_folders.ContainsKey(target.Id),"incomplete wake does not attach an unavailable chat");
            _transfers.SetAvailability(true,false);
            await WarmDirectory(_client);
            Check(_awaitingDirectory.Contains(target.Id) && !_folders.ContainsKey(target.Id),"refresh respects a paused deferred folder");
            _transfers.SetAvailability(false,false);
            // A successful explicit refresh can follow a wake with no second
            // network event. It must bind the saved rule, not just draw the chat.
            await WarmDirectory(_client);
            Check(_folders.GetValueOrDefault(target.Id)==path && !_awaitingDirectory.Contains(target.Id),
                "later directory refresh restores the deferred folder without a second wake");
            DisconnectSync(target.Id);
            _targets.RemoveAll(t=>t.Id==target.Id);
            _client.Dispose();
            var delayed=new DelayedDirectory();
            _client=new DriveClient(delayed,TextWriter.Null);
            _syncStore=new SyncRuleStore(dir.FullName,"offline");
            await TryRestoreRule(rule);
            _reconcile=true;
            var refresh=Recheck();
            Check(!refresh.IsCompleted && _awaitingDirectory.Contains(target.Id),"directory request in flight");
            await SaveSyncRule(target.Id,null);
            delayed.Reply.SetResult(response);
            await refresh;
            Check(!_folders.ContainsKey(target.Id) && !_awaitingDirectory.Contains(target.Id),"removed rule stays removed");
            _syncStore=null;
            _transfers.SetAvailability(true,false);
            _rules.Add(new(Guid.NewGuid(),target,path,identity,"saved","","","",false,DateTimeOffset.UtcNow.AddHours(-1),Hours:1));
            Check(WaitingCount==1,"overdue backup counted during pause");
            _pausedBackups.Add(_rules[0].Id);
            Check(WaitingCount==0,"disabled backup excluded");
            _pausedBackups.Clear();
            _rules.Clear();
            using(var watch=new FolderWatch(target,path))
            {
                _watches[target.Id]=watch;
                _folders[target.Id]=path;
                _transfers.SetAvailability(false,true);
                watch.Changes.Record("first.txt",1);
                watch.Changes.Record("second.txt",2);
                Check(WaitingCount==1,"pending folder counted once");
                _watches.Clear();
                _folders.Clear();
            }
            using(var gate=new SemaphoreSlim(0,1))
            {
                Check(CloudFolder.MayHaveOfflineFiles(gate,path,[]),"busy provider warns without waiting");
                gate.Release();
                Check(!CloudFolder.MayHaveOfflineFiles(gate,path,[]),"empty cloud skips warning");
                Check(CloudFolder.MayHaveOfflineFiles(gate,path,[new string('a',33000)]),"unreadable attributes warn");
            }
            _transfers.SetAvailability(false,false);
            _trayError=@"Access denied C:\private\secret.txt";
            Check(TrayLines().Last()==T("Не удалось выполнить операцию. Повторите попытку.") &&
                !TrayLines().Any(line=>line.Contains("private")),"no private path in tray");
            _trayError=null;
            _history=new JobHistory(dir.FullName,"offline");
            await _history.Load();
            var binding=JobBinding.Sync(target,path,identity,FileRules.Sync);
            var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var drain=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var job=_transfers.Enqueue(target.Id,"fixture","sync",item=>
                TrackJob(item,binding,JobStart.Calendar,DateTimeOffset.UtcNow,true,null,async _=>
                {
                    entered.SetResult();
                    await drain.Task;
                    item.Token.ThrowIfCancellationRequested();
                }));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(4));
            var other=_transfers.Enqueue(target.Id,"fixture","pending",_=>Task.CompletedTask);
            job.Cancel();
            _transfers.Stop();
            Check(other.StoppedByExit && !job.StoppedByExit,"quit only suspends outstanding work");
            drain.SetResult();
            for(int i=0;i<150 && job.Active;i++) await Task.Delay(20);
            Check(_history.Last(binding.Key) is {Status:JobStatus.Cancelled,RetryAt:null},"manual cancel wins over quit");
        }
        finally
        {
            _scheduleClock?.Stop();
            _client?.Dispose();
            _client=null;
            _session=null;
            _history=null;
            dir.Delete(true);
        }
        if(failures.Count!=0) throw new InvalidDataException(string.Join(", ",failures));
    }
}
