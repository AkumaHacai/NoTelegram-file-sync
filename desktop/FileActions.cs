using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private static string AutomationPath=>Path.Combine(PreferencesDirectory,"file-actions.json");
    private FileAutomation _automation=App.Preview || App.Smoke ? new() : FileAutomation.Load(AutomationPath);
    private static ComboBox Minutes(StackPanel panel,string title,int value,int fallback)
    {
        var enabled=new CheckBox { Content=Note(T(title)),IsChecked=value>0 };
        var interval=new ComboBox { ItemsSource=FileAutomation.Intervals.Select(n=>T("{0} мин",n)).ToArray(),
            HorizontalAlignment=HorizontalAlignment.Stretch,SelectedIndex=Array.IndexOf(FileAutomation.Intervals,value==0?fallback:value),
            IsEnabled=value>0 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(interval,T(title));
        enabled.Checked+=(_,_)=>interval.IsEnabled=true;
        enabled.Unchecked+=(_,_)=>interval.IsEnabled=false;
        var row=new Grid{ColumnSpacing=8};
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition{Width=GridLength.Auto});
        Grid.SetColumn(interval,1);
        row.Children.Add(enabled);
        row.Children.Add(interval);
        panel.Children.Add(row);
        return interval;
    }

    private static int SelectedMinutes(ComboBox field)=>field.IsEnabled ? FileAutomation.Intervals[field.SelectedIndex] : 0;

    private void SaveAutomation(FileAutomation value)
    {
        if(!App.Preview && !App.Smoke) value.Save(AutomationPath);
        bool reschedule=_automation.SyncMinutes!=value.SyncMinutes;
        _automation=value;
        if(reschedule) UpdateSyncTimer();
    }

    private async Task SetSavedDirection(string source,string identity,bool receive)
    {
        if(_transfers.Active) throw new InvalidOperationException("Дождитесь окончания операции.");
        if(receive) FolderSafety.Require(source);
        if(_folders.GetValueOrDefault(0)!=source || !_connections.TryGetValue(0,out var active) || active.Identity!=identity)
            throw new InvalidOperationException(ReviewSchedule);
        if(_syncRules.TryGetValue(0,out var rule))
        {
            if(rule.Source!=source || rule.Identity!=identity) throw new InvalidOperationException(ReviewSchedule);
            await SaveSyncRule(0,rule with {ReceiveSaved=receive,MassReviewRequired=NeedsMassReview(rule)});
        }
        else
        {
            var target=_targets.First(t=>t.Id==0);
            await RetireRetry(JobBinding.Sync(target,source,identity,active.Rules));
            _connections[0]=(identity,active.Rules,receive);
        }
    }

    private Task OpenFileSettings()=>Run("Работа с файлами…",async ()=>
    {
        Progress.Visibility=Visibility.Collapsed;
        var folder=_space;
        var chat=_destination.Id;
        var profile=_session==null ? null : Profile;
        var savedPath=_folders.GetValueOrDefault(0);
        var saved=_connections.GetValueOrDefault(0);
        var settings=new FileSettingsEditor(this,profile,savedPath,saved.ReceiveSaved,folder?.Root,folder?.FreeMinutes??0,_backupsOnly);
        if(await settings.Dialog.ShowAsync()!=ContentDialogResult.Primary) return;
        if(profile!=null && (_session==null || profile!=Profile)) throw new InvalidOperationException(AccessChanged);
        if(profile!=null && settings.Forget.IsChecked==true)
            await new FileChoices(PreferencesDirectory,profile).Reset();
        if(savedPath!=null && settings.Receive is {} receive && saved.ReceiveSaved!=(receive.IsChecked==true))
            await SetSavedDirection(savedPath,saved.Identity,receive.IsChecked==true);
        if(folder!=null && settings.Free is {} free && folder.FreeMinutes!=SelectedMinutes(free))
        {
            if(_spaces.GetValueOrDefault(chat)!=folder) throw new InvalidOperationException(AccessChanged);
            int minutes=SelectedMinutes(free);
            await SettingsStore.Folders(Test).Put(new(Profile,chat,folder.Root,folder.SelectedFolder,FreeMinutes:minutes,Identity:folder.RootId));
            folder.SetFreeInterval(minutes);
            ForgetBusy(chat,freeOnly:true);
        }
        var actions=settings.Read(_automation);
        if(profile==null) SaveAutomation(actions);
        else
        {
            bool enabled=settings.Catalog?.IsChecked==true;
            bool start=enabled && !_automation.CatalogEnabled(profile,0);
            await SaveCatalogOption(actions,profile,enabled);
            if(start && _destination.Id==0 && DestinationActive) await IndexFiles(_destination,_files.ToArray());
        }
        UpdateAccount();
    });

    private sealed record PendingFile(Target Target,string Root,string Name,CloudFolder? Folder,CloudFolder.Entry? Eviction,CloudFolder.Schedule? Timer=null);
    private readonly Dictionary<PendingFile,WaitingFile> _pendingFiles=[];
    private DispatcherQueueTimer? _pendingTimer;

    private bool NeedsChoice(WaitingFile file) => file.QuestionPending ||
        _automation.OfferSnapshots && file.ShouldOffer(DateTimeOffset.UtcNow);

    private void ForgetBusy(long chat,bool freeOnly=false)
    {
        foreach(var file in _pendingFiles.Keys.Where(p=>p.Target.Id==chat && (!freeOnly || p.Timer!=null)).ToArray())
            _pendingFiles.Remove(file);
        _unmounted.RemoveAll(p=>p.Chat==chat && (!freeOnly || p.Interval!=0));
        WaitsChanged();
    }

    private bool StillConnected(PendingFile file)=>file.Folder==null ?
        _folders.GetValueOrDefault(file.Target.Id)==file.Root : _spaces.GetValueOrDefault(file.Target.Id)==file.Folder;

    private void ReportBusy(Target target,string root,string name,CloudFolder? folder,CloudFolder.Entry? eviction,CloudFolder.Schedule? schedule=null,WaitingFile? restored=null,bool edited=false,bool deferred=false)
    {
        var item=new PendingFile(target,root,name,folder,eviction,schedule);
        if(_stopping || !edited && restored==null && _automation.Busy==BusyAction.Skip || !StillConnected(item) ||
           !(folder==null ? SyncRules(target.Id).RetryPath(name) : name.Split('/').All(TreePlan.SafeSegment)) ||
           _pendingFiles.ContainsKey(item)) return;
        try
        {
            using var pin=CloudNative.LockRoot(root);
            var now=DateTimeOffset.UtcNow;
            var record=restored ?? new WaitingFile(target.Id,root,CloudNative.RootIdentity(pin),name,edited?BusyAction.Wait:_automation.Busy,
                folder!=null,eviction,schedule?.Minutes??0,now) {Rules=folder==null?SyncRules(target.Id):FileRules.Sync};
            _pendingFiles.Add(item,deferred?record.Later(now,60):record);
            WaitsChanged();
        }
        catch(IOException) { Notify(QueueFailure,InfoBarSeverity.Warning); return; }
        if(_pendingTimer==null)
        {
            _pendingTimer=DispatcherQueue.CreateTimer();
            _pendingTimer.Interval=TimeSpan.FromSeconds(3);
            _pendingTimer.IsRepeating=false;
            _pendingTimer.Tick+=CheckPendingFiles;
        }
        if(!_pendingTimer.IsRunning) _pendingTimer.Start();
    }

    private ContentDialog BusyDialog(PendingFile file,CheckBox remember,TextBlock? owner=null)
    {
        var panel=new StackPanel {Spacing=10};
        panel.Children.Add(Note(TargetLabel(file.Target),true));
        panel.Children.Add(PathText(Path.Combine(file.Root,file.Name.Replace('/','\\'))));
        if(owner!=null) panel.Children.Add(owner);
        panel.Children.Add(Note(T(file.Eviction==null ?
            "Закройте файл и нажмите «Повторить». Если выбрать «Ждать», NoTFS отправит файл после закрытия." :
            "Файл остался на ПК. Если выбрать «Ждать», NoTFS проверит копию в Telegram и освободит место после закрытия файла.")));
        panel.Children.Add(Note(T("Остальные файлы обрабатываются независимо. Пропущенный файл проверим при следующем запуске операции.")));
        remember.Content=T("Запомнить мой выбор");
        panel.Children.Add(remember);
        var dialog=FolderDialog("Файл занят другой программой",panel,"Повторить");
        dialog.SecondaryButtonText=T("Ждать");
        dialog.CloseButtonText=T("Пропустить");
        return dialog;
    }

    private PendingFile? _askingAbout;
    private async Task AskBusy(PendingFile file)
    {
        Progress.Visibility=Visibility.Collapsed;
        var remember=new CheckBox();
        if(!_pendingFiles.TryGetValue(file,out var entry) || entry.Action!=BusyAction.Ask) return;
        var id=await Task.Run(entry.LockedIdentity);
        if(id==null || !StillConnected(file) || !entry.SameQuestion(_pendingFiles.GetValueOrDefault(file)) ||
            !CanAsk || _askingAbout!=null) return;
        var owner=Note("");
        owner.Visibility=Visibility.Collapsed;
        var dialog=BusyDialog(file,remember,owner);
        async Task ShowOwners()
        {
            try
            {
                var names=await Task.Run(()=>FileOwners.Names(entry));
                if(names.Length==0 || _stopping || !entry.SameQuestion(_pendingFiles.GetValueOrDefault(file))) return;
                owner.Text=T("Файл используется в {0}",string.Join(", ",names));
                owner.Visibility=Visibility.Visible;
            }
            catch(Exception) { /* The choices remain available if Windows cannot identify the app. */ }
        }
        _=ShowOwners();
        bool skipped=false;
        dialog.CloseButtonClick+=(_,_)=>skipped=true;
        _askingAbout=file;
        ContentDialogResult? answer;
        var client=_client;
        try
        {
            answer=await AskInForeground(dialog);
            if(answer==null || id!=await Task.Run(entry.LockedIdentity) || client!=_client || !StillConnected(file) ||
                !entry.SameQuestion(_pendingFiles.GetValueOrDefault(file)) || _stopping) return;
        }
        finally { _askingAbout=null; }
        var choice=answer switch {ContentDialogResult.Primary=>BusyAction.Retry,
            ContentDialogResult.Secondary=>BusyAction.Wait,_=>BusyAction.Skip};
        _pendingFiles[file]=entry with {Action=choice,Since=DateTimeOffset.UtcNow,QuestionPending=false,NextProbe=default};
        WaitsChanged();
        if(remember.IsChecked==true && (answer!=ContentDialogResult.None || skipped))
            SaveAutomation(_automation with {Busy=choice});
    }

    private async Task OfferPending(PendingFile? question,List<PendingFile> snapshots)
    {
        try
        {
            if(question!=null) await AskBusy(question);
            else if(snapshots.Count!=0) await OfferShadow(snapshots[0].Target,snapshots[0].Root,snapshots);
        }
        catch(Exception ex) { if(!_stopping) Notify(ErrorMessage(ex),InfoBarSeverity.Warning); }
    }

    // Waiting for an editor must not occupy the Telegram queue or keep a file open.
    private async void CheckPendingFiles(DispatcherQueueTimer timer,object args)
    {
        if(_checkingFiles) return;
        _checkingFiles=true;
        try
        {
            if(_busy || _stopping || _transfers.Blocked || _transfers.Active) return;
            var now=DateTimeOffset.UtcNow;
            int originalCount=_pendingFiles.Count;
            var pending=_pendingFiles.Where(p=>p.Value.NextProbe<=now).Take(256).ToArray();
            if(pending.Length==0) return;
            var states=await Task.Run(()=>WaitingFile.Check(pending.Select(p=>p.Value)));
            if(_stopping) return;
            var ready=new List<PendingFile>();
            var offers=new List<PendingFile>();
            PendingFile? question=null;
            var errors=new List<(PendingFile File,SyncIssue Issue)>();
            foreach(var (item,saved) in pending)
            {
                if(!_pendingFiles.TryGetValue(item,out var record) || record!=saved) continue;
                var state=states[saved];
                if(_askingAbout==item)
                {
                    if(state==FileState.Busy) continue;
                    DeferQuestion();
                }
                if(state==FileState.RootUnavailable)
                {
                    if(record.Delay==0) Notify("Папка недоступна. Ожидание продолжится.",InfoBarSeverity.Warning,item.Root);
                    _pendingFiles[item]=record.Later(now);
                    continue;
                }
                if(state==FileState.RootChanged)
                {
                    long id=item.Target.Id;
                    ForgetBusy(id);
                    if(item.Folder==null && _connections.GetValueOrDefault(id).Identity==record.Identity)
                    {
                        _folders.Remove(id);
                        _connections.Remove(id);
                        _reviewedSync.Remove(id);
                        UpdateSyncTimer();
                        UpdateAccount();
                    }
                    else if(item.Folder!=null && _spaces.GetValueOrDefault(id)==item.Folder)
                    {
                        _spaces.Remove(id);
                        await item.Folder.StopAsync();
                        UpdateAccount();
                    }
                    Notify("Папка была заменена. Подключите её заново.",InfoBarSeverity.Warning,item.Root);
                    continue;
                }
                if(state is FileState.Missing or FileState.Denied or FileState.Unreadable)
                {
                    _pendingFiles.Remove(item);
                    string reason=state==FileState.Missing?"missing":state==FileState.Denied?"denied":"read";
                    errors.Add((item,new(item.Name,reason)));
                    continue;
                }
                bool locked=state==FileState.Busy;
                var choice=record.Action;
                if(!StillConnected(item)) { _pendingFiles.Remove(item); continue; }
                if(choice==BusyAction.Ask)
                {
                    choice=_automation.Busy;
                    if(choice==BusyAction.Ask && !locked) choice=BusyAction.Wait;
                    if(choice==BusyAction.Ask)
                    {
                        _pendingFiles[item]=record.Later(now) with {QuestionPending=true};
                        question??=item;
                        continue;
                    }
                    _pendingFiles[item]=record with {Action=choice,QuestionPending=false};
                    WaitsChanged();
                }
                if(choice==BusyAction.Skip) { _pendingFiles.Remove(item); continue; }
                if(locked && choice==BusyAction.Wait)
                {
                    if(_automation.WaitMinutes>0 && DateTimeOffset.UtcNow-record.Since>=TimeSpan.FromMinutes(_automation.WaitMinutes))
                    {
                        _pendingFiles.Remove(item);
                        Notify("Время ожидания истекло. Файл остался на ПК.",InfoBarSeverity.Warning,item.Name);
                    }
                    else
                    {
                        var wait=_pendingFiles[item].Later(now);
                        _pendingFiles[item]=wait;
                        if(_automation.OfferSnapshots && wait.ShouldOffer(now)) offers.Add(item);
                    }
                    continue;
                }
                ready.Add(item);
            }
            if(errors.Count!=0)
            {
                Notify(SyncReason(errors[0].Issue.Reason),InfoBarSeverity.Warning,errors[0].File.Name);
                foreach(var group in errors.GroupBy(e=>(e.File.Target,e.File.Root)))
                    await RecordSyncIssues(Profile,group.Key.Target,group.Key.Root,group.Select(e=>e.Issue).ToArray());
            }
            if(originalCount!=_pendingFiles.Count) WaitsChanged();
            if(ready.Count==0 && !_transfers.Active && CanAsk)
                _=OfferPending(question,offers);
            foreach(var group in ready.Where(p=>StillConnected(p) && _pendingFiles.ContainsKey(p)).GroupBy(p=>(p.Target.Id,p.Folder,p.Timer,Free:p.Eviction!=null)))
            {
                if(group.Key.Folder==null && _syncJobs.GetValueOrDefault(group.Key.Id) is {Active:true}) continue;
                var batch=group.Take(64).ToArray();
                using var pin=CloudNative.LockRoot(batch[0].Root);
                var identity=CloudNative.RootIdentity(pin);
                if(batch.Any(p=>_pendingFiles[p].Identity!=identity)) continue;
                var records=batch.Select(p=>_pendingFiles[p]).ToArray();
                foreach(var pendingFile in batch)
                {
                    if(_pendingFiles[pendingFile].Action==BusyAction.Retry) _pendingFiles[pendingFile]=_pendingFiles[pendingFile] with {Action=BusyAction.Skip};
                    else _pendingFiles.Remove(pendingFile);
                }
                WaitsChanged();
                var item=batch[0];
                var retry=item.Folder is not {} folder ?
                    QueueSync(item.Target,item.Root,false,records) :
                    Schedule(item.Target,T(group.Key.Free?"Освободить место":"Синхронизировать сейчас"),async _=>
                {
                    if(!StillConnected(item)) throw new OperationCanceledException();
                    await Task.Run(()=>group.Key.Free ?
                        folder.Scan(true,batch.Select(p=>p.Eviction!).ToArray(),true,item.Timer) : folder.Scan(automatic:true,retry:batch.Select(p=>p.Name).ToArray()));
                });
                _retrying[retry]=records;
                FinishWaits();
            }
        }
        catch(Exception ex) { Notify(ErrorMessage(ex),InfoBarSeverity.Warning); }
        finally
        {
            _checkingFiles=false;
            RefreshTray();
            if(_pendingFiles.Count!=0 && !_stopping) timer.Start();
        }
    }
    private bool _checkingFiles;
}
