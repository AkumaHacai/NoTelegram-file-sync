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

        foreach(var ex in new Exception[]{new TemporaryDriveException("fixture"),
            new InvalidDataException(ProxyProfile.TgWsMissing),new InvalidDataException(ProxyProfile.SystemMissing)})
        {
            int calls=0;
            _resumeLogin=true;
            LoginFailed(ex,prompted:false);
            Check(_recoveryTimer is {IsRunning:true} && _recoveryTimer.Interval==TimeSpan.FromMinutes(1),
                "temporary startup failure schedules one retry");
            void Succeed() { calls++; _resumeLogin=false; }
            await RetryRecovery(Succeed);
            await RetryRecovery(Succeed);
            Check(calls==1 && !_recoveryTimer!.IsRunning,"startup retry succeeds once without a network event");
        }
        _resumeLogin=true;
        var offline=new TemporaryDriveException("fixture");
        LoginFailed(offline,prompted:false);
        foreach(int minutes in new[]{5,15,15})
        {
            await RetryRecovery(()=>LoginFailed(offline,prompted:false));
            Check(_recoveryTimer!.Interval==TimeSpan.FromMinutes(minutes),"bounded recovery delay "+minutes);
        }
        LoginFailed(offline,prompted:true);
        Check(!_resumeLogin && !_recoveryTimer!.IsRunning,"QR and password requests never retry");
        _resumeLogin=true;
        LoginFailed(new InvalidDataException(ProxyProfile.InvalidStore),prompted:false);
        Check(!_resumeLogin && !_recoveryTimer!.IsRunning,"a damaged proxy profile never falls back to another route");
        _resumeLogin=true;
        _cancelled=true;
        LoginFailed(offline,prompted:false);
        Check(!_resumeLogin && !_recoveryTimer!.IsRunning,"manual cancellation stops automatic sign-in");
        _cancelled=false;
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
            // Exercise the real deferred-directory path with a fake mount. No
            // provider registration or Telegram account in the smoke process.
            var cloudBinding=new CloudBindings.Binding(Profile,target.Id,path,true,Identity:identity);
            var openChat=_destination;
            var mounts=0;
            Task AttachCloud(CloudBindings.Binding b,Target live)
            {
                if(b!=cloudBinding || !target.SameDestination(live)) throw new InvalidDataException();
                _pendingSpaces.Remove(b.Chat);
                mounts++;
                return Task.CompletedTask;
            }
            const string cloudAccess="""{"ok":true,"id":-55,"title":"fixture","kind":"group"}""";
            using var cloudWire=new StringWriter();
            _client=new DriveClient(new StringReader(string.Join("\n",
                """{"ok":true,"targets":[]}""","""{"ok":false,"error":"network","transient":true}""",response,cloudAccess)),cloudWire);
            _pendingSpaces[target.Id]=cloudBinding;
            PlanRecovery();
            Check(_recoveryTimer!.IsRunning && TrayLines().Contains(T("Требуется внимание")),
                "offline cloud permission arms recovery and tray attention");
            await Recheck(()=>{},AttachCloud);
            Check(_recoveryTimer.IsRunning && _pendingSpaces.ContainsKey(target.Id) && mounts==0,
                "incomplete cloud directory retains the saved permission");
            await Recheck(()=>{},AttachCloud);
            Check(!_recoveryTimer.IsRunning && mounts==1 && _destination==openChat &&
                !_pendingSpaces.ContainsKey(target.Id) && !cloudWire.ToString().Contains("\"op\":\"select\""),
                "cloud folder reconnects once without changing the open chat");
            _client.Dispose();
            var cloudReply=new DelayedDirectory();
            _client=new DriveClient(cloudReply,TextWriter.Null);
            _pendingSpaces[target.Id]=cloudBinding;
            var checking=RetrySpaces(_client,AttachCloud);
            Check(!checking.IsCompleted,"cloud chat check is in flight");
            _pendingSpaces.Remove(target.Id);
            cloudReply.Reply.SetResult(cloudAccess);
            await checking;
            Check(mounts==1,"disconnect wins over cloud retry");
            _client.Dispose();
            // Exercise a disappearing volume with an actual temporary NTFS
            // directory. The fixture never registers a provider in smoke mode.
            var removable=dir.CreateSubdirectory("removable").FullName;
            string originalId;
            using(var h=CloudNative.LockRoot(removable)) originalId=CloudNative.RootIdentity(h);
            var missing=cloudBinding with {Root=removable,Identity=originalId};
            var away=Path.Combine(dir.FullName,"away");
            Directory.Move(removable,away);
            _pendingSpaces[target.Id]=missing;
            using var returnWire=new StringWriter();
            _client=new DriveClient(new StringReader(cloudAccess+"\n"+cloudAccess),returnWire);
            int connected=0;
            Task AttachReturned(CloudBindings.Binding b,Target live)
            {
                if(b!=missing || !target.SameDestination(live)) throw new InvalidDataException();
                using var restored=b.LockSavedRoot();
                connected++;
                _pendingSpaces.Remove(b.Chat);
                return Task.CompletedTask;
            }
            await RetrySpaces(_client,AttachReturned);
            Check(returnWire.ToString().Length==0 && connected==0 && SpaceRecoveryNeeded,
                "absent cloud directory waits without requesting chat access");
            Directory.CreateDirectory(removable);
            await RetrySpaces(_client,AttachReturned);
            Check(connected==0 && SpaceRecoveryNeeded && TrayLines().Contains(T("Требуется внимание")),
                "different directory at the same path does not inherit permission");
            Directory.Delete(removable);
            Directory.Move(away,removable);
            await RetrySpaces(_client,AttachReturned);
            await RetrySpaces(_client,AttachReturned);
            Check(connected==1 && !SpaceRecoveryNeeded && _destination==openChat &&
                !returnWire.ToString().Contains("\"op\":\"select\""),
                "returning cloud directory reconnects exactly once without switching chat");
            _client.Dispose();
            _targets.RemoveAll(t=>t.Id==target.Id);
            _client=new DriveClient(new StringReader(response+"\n"+response),output);
            _syncRules[target.Id]=rule;
            Check(!await TryRestoreRule(rule),"unavailable directory defers saved rule");
            _reconcile=true;
            await Recheck();
            Check(_folders.GetValueOrDefault(target.Id)==path,"wake reconnects cold directory");
            Check(!_awaitingDirectory.Contains(target.Id),"no duplicate recovery");
            Check(!_recoveryTimer!.IsRunning,"a complete directory stops its retry timer");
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
            _client.Dispose();
            _client=new DriveClient(new StringReader("""{"ok":false,"error":"network","transient":true}"""+"\n"+empty+"\n"+response),TextWriter.Null);
            _targets.RemoveAll(t=>t.Id==target.Id);
            _syncRules[target.Id]=rule;
            await TryRestoreRule(rule);
            await WarmDirectory(_client);
            Check(_recoveryTimer.IsRunning && _directoryUnavailable && !_folders.ContainsKey(target.Id),
                "failed directory arms recovery even if the network stays up");
            var peer=new Target(-99,"independent","group");
            using(var otherWatch=new FolderWatch(peer,dir.CreateSubdirectory("independent").FullName))
            {
                _watches.Add(peer.Id,otherWatch);
                otherWatch.Changes.Record("one.txt",Environment.TickCount64);
                await RetryRecovery(()=>throw new InvalidOperationException("unexpected sign-in"));
                Check(otherWatch.Changes.Take(Environment.TickCount64+FolderChanges.MaxWaitMs) is ["one.txt"],
                    "retrying a chat list preserves the other folder's named edit");
                Check(_recoveryTimer.IsRunning && !_directoryUnavailable && _awaitingDirectory.Contains(target.Id),
                    "an incomplete reply keeps the missing chat pending");
                _watches.Remove(peer.Id);
            }
            _busy=true;
            await RetryRecovery(()=>throw new InvalidOperationException("unexpected sign-in"));
            _busy=false;
            _wakeTimer?.Stop();
            Check(!_reconcile && _awaitingDirectory.Contains(target.Id),
                "a busy directory retry does not schedule an all-folder scan");
            await Recheck();
            Check(!_recoveryTimer.IsRunning && !_directoryUnavailable && _folders.GetValueOrDefault(target.Id)==path,
                "delayed directory binds once without a second wake");
            _targets.RemoveAll(t=>t.Id==target.Id);
            var calendar=new WeeklySchedule(0,WeeklySchedule.EveryDay);
            var timed=rule with {Calendar=calendar,Due=DateTimeOffset.Now.AddDays(-1),OnChange=false};
            _syncRules[target.Id]=timed;
            using var syncOutput=new StringWriter();
            _client.Dispose();
            _client=new DriveClient(new StringReader(string.Join("\n",
                """{"ok":true,"id":-55,"title":"fixture","kind":"group"}""",
                """{"ok":true,"state":"known"}""",
                """{"ok":true,"uploaded":1,"downloaded":0,"conflicts":0,"skipped":0}""")),syncOutput);
            _client.ApproveSource(path,identity,target.Id);
            CheckSchedules(DispatcherQueue.CreateTimer(),this);
            for(int i=0;i<200 && _transfers.Active;i++) await Task.Delay(20);
            Check(_folders.GetValueOrDefault(target.Id)==path && _syncRules[target.Id].DueAt>DateTimeOffset.UtcNow &&
                _transfers.Jobs.LastOrDefault()?.State==TransferState.Succeeded &&
                syncOutput.ToString().Split('\n',StringSplitOptions.RemoveEmptyEntries)
                    .Select(q=>System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(q)
                        .GetProperty("op").GetString()).SequenceEqual(["checktarget","folderstatus","sync"]),
                "a missing chat row cannot detach or retarget scheduled sync");
            _transfers.ClearFinished();
            DisconnectSync(target.Id);
            _syncRules.Remove(target.Id);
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
            Notify(@"Access denied C:\private\secret.txt",Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error);
            Check(TrayLines().Last()==T("Не удалось выполнить операцию. Повторите попытку.") &&
                !TrayLines().Any(line=>line.Contains("private")),"no private path in tray");
            AcknowledgeNotice();
            // A paused folder is a stopped backup. The tray is the only surface
            // the user sees after a hidden sign-in launch.
            _syncRules[target.Id]=rule;
            _pausedSyncReasons[target.Id]=JobReason.Access;
            Check(TrayLines().Count()>2,"tray reports a paused saved folder");
            _syncRules.Remove(target.Id);
            _pausedSyncReasons.Remove(target.Id);
            _history=new JobHistory(dir.FullName,"offline");
            Check(TrayLines().Last()==T("Требуется внимание"),"unavailable job history is visible in the tray");
            _history=null;
            _pausedBackups.Add(Guid.NewGuid());
            Check(TrayLines().Last()==T("Требуется внимание"),"paused backup is visible in the tray");
            _pausedBackups.Clear();
            Check(TrayLines().Count()==2,"cleared warnings leave no stale tray status");
            AppWindow.Hide();
            StageWaits([new WaitingFile(target.Id,path,identity,"locked.txt",BusyAction.Ask,false,null,0,DateTimeOffset.UtcNow)]);
            await ResumeWaits();
            Check(_resumeWaitPrompt && !OpenDialog && !Connected(target.Id) && TrayLines().Last()==T("Требуется решение"),
                "hidden launch defers consent without reconnecting the folder");
            Notify(@"raw C:\private\old.log",Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error);
            Check(TrayLines().Last()==T("Требуется решение") && !TrayLines().Any(line=>line.Contains("private")),
                "stale status cannot cover pending choice or show a path");
            _transfers.SetAvailability(true,true);
            Check(TrayLines().Contains(T("Задания приостановлены")) && TrayLines().Contains(T("Нет подключения к Telegram")) &&
                TrayLines().Last()==T("Требуется решение"),"pause, offline and pending decision coexist");
            _transfers.SetAvailability(false,false);
            var priorTarget=_destination;
            _destination=new Target(-64323,"other","group");
            Notify("Готово");
            _destination=priorTarget;
            _unmounted.Clear();
            WaitsChanged();
            Check(!_resumeWaitPrompt,"removing a saved wait clears the deferred prompt");
            Check(TrayLines().Last()==T("Не удалось выполнить операцию. Повторите попытку."),
                "unrelated chat success cannot clear a pending operation error");
            _pausedBackups.Add(Guid.NewGuid());
            Check(TrayLines().Last()==T("Требуется внимание"),"current attention precedes old operation errors");
            _pausedBackups.Clear();
            Notify("Готово");
            Check(TrayLines().Count()==2,"success of the same command resolves its own error");
            TransferJob Attempt(string key,bool fail)=>_transfers.Enqueue(target.Id,"same","sync",job=>
            {
                job.BindingKey=key;
                return fail ? Task.FromException(new IOException("private")) : Task.CompletedTask;
            });
            var first=Attempt("A",true);
            var second=Attempt("B",true);
            Attempt("A",false);
            Check(first.Resolved && !second.Resolved && _transfers.HasFailure && !TrayLines().Any(line=>line.Contains("private")),
                "successful sync only resolves the matching folder");
            Attempt("B",false);
            Check(!_transfers.HasFailure && TrayLines().Count()==2 && _transfers.Jobs.Count==4,
                "retry clears the last tray issue and keeps job history");
            TransferJob RestoreAttempt(long chat,long message,string folder,bool fail)=>_transfers.Enqueue(chat,"same","restore",job=>
            {
                job.RestoreMessage=message;
                job.Receipt=fail ? new RestoreReport.Interrupted("same",folder,"network",1,2,null,[],false) :
                    new RestoreReport.Completed("same",folder,1,1,0,[],0,false);
                return fail ? Task.FromException(new IOException("private")) : Task.CompletedTask;
            });
            var previous=RestoreAttempt(-41,1,"p",true);
            RestoreAttempt(-42,1,"p",false);
            RestoreAttempt(-41,1,"q",false);
            RestoreAttempt(-41,2,"p",false);
            Check(!previous.Resolved && _transfers.HasFailure,"other backup, chat or folder cannot hide interrupted restore");
            RestoreAttempt(-41,1,"p",false);
            Check(previous.Resolved && !_transfers.HasFailure && previous.Receipt!=null,"same restore resolved without losing receipt");
            Attempt("C",true);
            _transfers.ClearFinished();
            Check(!_transfers.HasFailure && TrayLines().Count()==2,"clearing completed jobs removes the final tray issue");
            // The default busy-file choice is Ask. A question nobody can see
            // must not hold the owner of every scheduled job.
            _folders[target.Id]=path;
            _connections[target.Id]=(identity,FileRules.Sync,false);
            var lockedPath=Path.Combine(path,"locked.txt");
            using(var held=new FileStream(lockedPath,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None))
            {
                AppWindow.Hide();
                ReportBusy(target,path,"locked.txt",null,null);
                await Task.Delay(5000); // The first probe is due after three seconds.
                Check(_pendingFiles.Count==1,"busy file stays queued");
                Check(!_busy,"hidden busy-file question does not stop background jobs");
                // A different folder's overdue backup must run with a cold
                // directory, even while the first folder has a locked file.
                await CheckScheduledBackup(dir,Check);
                Check(!OpenDialog && TrayLines().Last()==T("Требуется решение") &&
                    _pendingFiles.Values.Single() is {Action:BusyAction.Ask,QuestionPending:true},
                    "hidden file wait signals the decision without changing consent");
                var previousOffer=_automation;
                _automation=_automation with {OfferSnapshots=true};
                var entry=_pendingFiles.Single();
                _pendingFiles[entry.Key]=entry.Value with {Action=BusyAction.Wait,QuestionPending=false,
                    Since=DateTimeOffset.UtcNow.AddMinutes(-6),NextProbe=DateTimeOffset.MinValue};
                _pendingTimer!.Stop();
                CheckPendingFiles(_pendingTimer,this);
                for(int i=0;i<100 && _checkingFiles;i++) await Task.Delay(20);
                Check(!_busy && !OpenDialog && _pendingFiles[entry.Key] is {Offered:false} waiting &&
                    NeedsChoice(waiting),"hidden snapshot offer stays deferred");
                _automation=previousOffer;
                _pendingFiles[entry.Key]=entry.Value;
                foreach(var popup in Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(PageRoot.XamlRoot))
                    if(popup.Child is Microsoft.UI.Xaml.Controls.ContentDialog question) question.Hide();
                ReceivePath(ExplorerRequest.Show);
                Check(_pendingFiles[entry.Key].NextProbe<=DateTimeOffset.UtcNow,
                    "showing the window makes the deferred choice eligible for the next probe");
            }
            for(int i=0;i<100 && _busy;i++) await Task.Delay(20);
            _pendingTimer?.Stop();
            _pendingFiles.Clear();
            _folders.Clear();
            _connections.Clear();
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
            _recoveryTimer?.Stop();
            _client?.Dispose();
            _client=null;
            _session=null;
            _history=null;
            dir.Delete(true);
        }
        if(failures.Count!=0) throw new InvalidDataException(string.Join(", ",failures));
    }

    private async Task CheckScheduledBackup(DirectoryInfo dir,Action<bool,string> check)
    {
        var folder=dir.CreateSubdirectory("other").FullName;
        var keys=dir.CreateSubdirectory("keys").FullName;
        await File.WriteAllTextAsync(Path.Combine(folder,"fixture.txt"),"abc");
        using var root=CloudNative.LockRoot(folder);
        using var keyRoot=CloudNative.LockRoot(keys);
        var target=new Target(-81,"other","group");
        var due=DateTimeOffset.UtcNow.AddHours(-1);
        var rule=new BackupRule(Guid.NewGuid(),target,folder,CloudNative.RootIdentity(root),"local","",keys,
            CloudNative.RootIdentity(keyRoot),false,due,Hours:168);
        _ruleStore=new WorkJournal<BackupRule>(dir.FullName,"offline","backups");
        _history=new JobHistory(dir.FullName,"check-access");
        await _history.Load();
        _rules.Add(rule);
        using var output=new StringWriter();
        const string empty="""{"ok":true,"targets":[],"recovery":[]}""";
        const string access="""{"ok":true,"id":-81,"kind":"group","title":"other"}""";
        var plan=System.Text.Json.JsonSerializer.Serialize(new{ok=true,files=1,bytes=3,limit=99,token=new string('a',64),maxParts=1});
        const string result="""{"ok":true,"catalog":"fixture.tfsbackup","files":1,"bytes":3,"parts":1}""";
        _client!.Dispose();
        _client=new DriveClient(new StringReader(string.Join("\n",empty,access,plan,result)),output);
        await Client.TargetsAsync();
        var clock=DispatcherQueue.CreateTimer();
        CheckSchedules(clock,this);
        for(int i=0;i<200 && _transfers.Active;i++) await Task.Delay(20);
        CheckSchedules(clock,this);
        var calls=output.ToString().Split('\n',StringSplitOptions.RemoveEmptyEntries)
            .Select(line=>System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(line)
                .GetProperty("op").GetString()).ToArray();
        App.Record($"Scheduled fixture {string.Join(",",calls)} state={_transfers.Jobs.LastOrDefault()?.State}");
        check(calls.SequenceEqual(["targets","checktarget","backupplan","backup"]) &&
            _transfers.Jobs.LastOrDefault()?.State==TransferState.Succeeded &&
            _rules.Single().DueAt>due.AddDays(6) && _pendingFiles.Count==1 && !AppWindow.IsVisible,
            "a cold directory and a locked file do not skip or duplicate another folder's weekly backup");
        _transfers.ClearFinished();
        _rules.Clear();
        _rules.Add(rule);
        _client.Dispose();
        using var retryOutput=new StringWriter();
        const string offline="""{"ok":false,"error":"network","transient":true}""";
        _client=new DriveClient(new StringReader(string.Join("\n",offline,access,plan,result)),retryOutput);
        CheckSchedules(clock,this);
        for(int i=0;i<200 && _transfers.Active;i++) await Task.Delay(20);
        CheckSchedules(clock,this);
        check(_rules.Single().DueAt==due && _recoveryTimer!.IsRunning && _waitingForAccess.Contains(target.Id) &&
            retryOutput.ToString().Split('\n',StringSplitOptions.RemoveEmptyEntries).Length==1,
            "temporary access failure preserves the due date and backs off");
        var peer=new Target(-98,"stable","group");
        using(var quiet=new FolderWatch(peer,dir.CreateSubdirectory("stable").FullName))
        {
            _watches.Add(peer.Id,quiet);
            await RetryRecovery(()=>throw new InvalidOperationException("unexpected sign-in"));
            for(int i=0;i<200 && _transfers.Active;i++) await Task.Delay(20);
            check(!quiet.Changes.Pending,"scheduled access retry leaves unrelated watches idle");
            Wake(true);
            _wakeTimer?.Stop();
            await Recheck();
            check(quiet.Changes.Take(Environment.TickCount64+FolderChanges.MaxWaitMs) is [],
                "real wake still requests a full reconciliation");
            _watches.Remove(peer.Id);
        }
        check(_rules.Single().DueAt>due.AddDays(6) && !_recoveryTimer!.IsRunning &&
            _transfers.Jobs.LastOrDefault()?.State==TransferState.Succeeded &&
            retryOutput.ToString().Split("\"op\":\"backup\"").Length==2,
            "recovered scheduled target publishes once and advances only that slot");
        _transfers.ClearFinished();
        _rules.Clear();
        _rules.Add(rule);
        _client.Dispose();
        using var deniedOutput=new StringWriter();
        _client=new DriveClient(new StringReader("""{"ok":false,"stop":"access","error":"denied"}"""),deniedOutput);
        CheckSchedules(clock,this);
        for(int i=0;i<200 && _transfers.Active;i++) await Task.Delay(20);
        CheckSchedules(clock,this);
        check(_pausedBackups.Contains(rule.Id) && _rules.Single().DueAt==due &&
            deniedOutput.ToString().Split('\n',StringSplitOptions.RemoveEmptyEntries).Length==1 && !_recoveryTimer!.IsRunning,
            "denied chat access pauses the rule without a send or an automatic retry");
        _pausedBackups.Clear();
        _rules.Clear();
        _ruleStore=null;
        _history=null;
        _scheduleClock?.Stop();
        _transfers.ClearFinished();
    }
}
