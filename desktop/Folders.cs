using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage;
using Windows.Storage.Pickers;
using Launcher = Windows.System.Launcher;
using WinRT.Interop;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private static readonly Target Saved = new(0, "", "saved");
    private readonly List<Target> _targets = [Saved];
    private Target _destination = Saved;
    private bool DestinationActive => _targets.Any(t => t.Id == _destination.Id);
    private const string AccessChanged = "Доступ к чату изменился. Выберите другой чат или Избранное.";
    private ExplorerRequest? _pendingPath;
    private bool _processingPath;
    private readonly Dictionary<long,string> _folders=[];
    private string? _folder=>_folders.GetValueOrDefault(_destination.Id);
    private DispatcherQueueTimer? _syncTimer;
    private DateTimeOffset _nextSyncCheck;

    private void SetupFolders()
    {
        RebuildPicker();
        WatchExplorer();
        ExplorerButton.Click += async (_,_)=>await OpenExplorerSettings();
    }

    private async Task<string?> PickFolderAsync(bool source=false)
    {
        var picker=new FolderPicker();
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker,WindowNative.GetWindowHandle(this));
        try
        {
            if(await picker.PickSingleFolderAsync() is not {} folder) return null;
            if(source) return FolderSafety.RequireSource(folder.Path);
            FolderSafety.Require(folder.Path);
            return folder.Path;
        }
        catch(System.Runtime.InteropServices.COMException ex)
        {
            throw new InvalidOperationException(T("Windows не открыла папку. Выберите другую папку.")+$" (0x{ex.HResult:X8})",ex);
        }
    }

    private ContentDialog ApplicationSourceDialog(string path,Target target,SelectionMode mode,CheckBox remember)
    {
        var panel=new StackPanel{Spacing=10};
        panel.Children.Add(Note(Destination(target),true));
        panel.Children.Add(Note(T(mode switch {
            SelectionMode.Backup=>"Резервная копия",SelectionMode.Compare=>"Сравнить с ПК",_=>"Синхронизация папки"})));
        panel.Children.Add(PathText(path));
        panel.Children.Add(Note(T("В этой папке могут быть личные настройки и ключи доступа. Проверьте, что выбрали именно ту папку, которую хотите отправить.")));
        panel.Children.Add(Note(T("NoTFS сможет читать файлы в этой папке и её подпапках. Скачивание в неё отключено."),true));
        if(mode!=SelectionMode.Compare) panel.Children.Add(remember);
        var dialog=FolderDialog("Разрешить чтение папки приложения?",panel,"Разрешить чтение");
        dialog.DefaultButton=ContentDialogButton.Close;
        return dialog;
    }

    private async Task<bool> ConfirmApplicationSource(string path,Target target,SelectionMode mode)
    {
        if(!FolderSafety.SourceOnly(path)) return true;
        var owner=Client;
        string profile=Profile;
        using var root=CloudNative.LockRoot(path);
        string identity=CloudNative.RootIdentity(root);
        var scope=SelectionScope.Create(path,identity,target.Id,mode);
        var store=new FileChoices(PreferencesDirectory,profile);
        if(!await store.CanRead(scope))
        {
            Progress.Visibility=Visibility.Collapsed;
            var remember=new CheckBox{Content=Note(T(ReviewScope))};
            if(await ApplicationSourceDialog(path,target,mode,remember).ShowAsync()!=ContentDialogResult.Primary ||
                owner!=_client || _session==null || profile!=Profile) return false;
            if(remember.IsChecked==true) await store.RememberRead(scope);
        }
        if(owner!=_client || _session==null || profile!=Profile) return false;
        owner.ApproveSource(path,identity,target.Id,mode);
        Progress.Visibility=Visibility.Visible;
        return true;
    }

    private string TargetLabel(Target target)
    {
        if (target.Id==0) return T("Избранное");
        return WithName(target.Kind=="private_channel"?"Канал":"Группа", target.DisplayName(110));
    }
    private string ChatIdentity(Target target)=>target.TopicId>0 ?
        WithName("Группа",TargetOption.Caption(target))+target.Identity : TargetLabel(target)+target.Identity;
    private string Destination(Target target) => (Test ? Network+"\n" : "")+$"ID {_session?.Account}\n{ChatIdentity(target)}";

    private void UpdateAccount()
    {
        UpdateSpaceLabel();
        UpdateFolderHint();
        LocalFolderLabel.Text=T(_folder!=null ? "Синхронизация" : _comparisonFolder!=null ? "Сравнение" : "Сравнить с ПК");
        SyncChevron.Visibility=VisibleIf(_comparisonFolder!=null);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(LocalFolderButton,LocalFolderLabel.Text);
        ToolTipService.SetToolTip(LocalFolderButton,_folder is {} path ?
            path+"\n"+FolderStatus(new(_destination,path,_syncRules.GetValueOrDefault(_destination.Id))) :
            _comparisonFolder ?? T("Сравнить с папкой на ПК без отправки файлов"));
        var folder=_space?.Root ?? _folder ?? _comparisonFolder;
        if(_space!=null) SyncStatus.Text=CloudSummary(_space);
        else if(_folder==null) SyncStatus.Text="";
        else if(MassPaused(_destination.Id)) SyncStatus.Text=T("Приостановлено");
        else if(SyncStatus.Text.Length==0) SyncStatus.Text=IsLive(_destination.Id)?SyncFrequency():T("По расписанию");
        StatusBadge.Visibility=VisibleIf(_space!=null || _folder!=null);
        ShowFileSummary();
        ToolTipService.SetToolTip(StatusBadge,_space==null && _folder!=null && _comparisonBase==_folder && _comparison?.AuditTime is {} audit
            ? folder+"\n"+T("Последняя полная проверка в {0}",DisplayTime.Full(audit)) : folder);
        StatusIcon.Glyph=_space!=null ? "\uE753" : "\uE895";
        if (_session==null) return;
        _=RefreshExplorerFolders();
        var plan = _session.Premium ? "Telegram Premium" : "Telegram";
        var user=_session.Profile;
        var name=string.IsNullOrWhiteSpace(user?.Name) ? plan : DriveClient.Display(user.Name,120);
        var handle=string.IsNullOrWhiteSpace(user?.Username) ? "" : "@"+DriveClient.Display(user.Username,64);
        Avatar.DisplayName=AccountLabel.Text=name;
        Handle.Text=handle.Length==0 ? T("до {0} на часть",DriveFile.Bytes(_session.Limit)) : handle;
        PremiumBadge.Visibility=VisibleIf(_session.Premium);
        ToolTipService.SetToolTip(AccountPanel,$"{name} {handle}\n{plan}\n"+T("до {0} на часть",DriveFile.Bytes(_session.Limit)));
        RebuildSidebar();
    }
    private void RebuildPicker()
    {
        UpdateTargetButton();
        RebuildSidebar();
    }
    private void ResetTargets()
    {
        ResetComparison();
        _destination=Saved;
        _used.Clear();
        _readTopics.Clear();
        _recentPages.Clear();
        InvalidateListing();
        _targets.Clear();
        _targets.Add(Saved);
        RebuildPicker();
    }
    private void UpdateTarget(Target target)
    {
        if(target.Id==0) return; // Keep the canonical Saved entry for sidebar navigation.
        int index=_targets.FindIndex(t=>t.Id==target.Id);
        if(index<0) _targets.Add(target);
        else _targets[index]=target;
    }

    private async Task WarmDirectory(DriveClient owner)
    {
        try
        {
            var available=await owner.TargetsAsync();
            if(owner!=_client || _session==null || _stopping || _quitting) return;
            _directoryUnavailable=false;
            var live=available.Select(group=>group.Id).ToHashSet();
            _targets.RemoveAll(t=>t.Id!=_destination.Id && !live.Contains(t.Id) && !Connected(t.Id));
            foreach(var group in available) UpdateTarget(group);
            RebuildSidebar();
            if(TargetPopup.IsOpen) UpdateTargetRows();
            TryResumeWaits();
            _=WarmPages(owner);
            if(_awaitingDirectory.Count!=0) await RestoreAvailableRules(owner,available);
        }
        catch(Exception) when(owner!=_client || _session==null || _stopping || _quitting) {}
        catch
        {
            _directoryUnavailable=_syncRules.Keys.Any(id=>id<0) || _rules.Any(r=>r.Target.Id<0);
            Notify("Не удалось загрузить список. Нажмите «Обновить».",InfoBarSeverity.Warning);
        }
        finally
        {
            if(owner==_client && _session!=null && !_stopping && !_quitting) { PlanRecovery(); RefreshTray(); }
        }
    }

    private async Task LoadTargets()
    {
        var available=await Client.TargetsAsync();
        _targets.Clear();
        _targets.Add(Saved);
        _targets.AddRange(available.Where(t=>t.Id<0 && t.Allowed));
        if (_targets.Find(t=>t.Id==_destination.Id) is { } current) _destination=current;
        else
        {
            StopSync();
            if(_space is {} cloud)
            {
                _pendingSpaces[_destination.Id]=new(Profile,_destination.Id,cloud.Root,cloud.SelectedFolder,
                    FreeMinutes:cloud.FreeMinutes,Identity:cloud.RootId);
                PlanRecovery();
            }
            await StopSpace();
            ResetComparison();
            ClearListing();
            RebuildPicker();
            throw new InvalidOperationException(AccessChanged);
        }
        RebuildPicker();
    }

    private void ClearListing()
    {
        InvalidateListing();
        _files.Clear();
        _next=null;
        _query=Search.Text="";
        Filter();
    }

    private async Task ChangeTargetAsync(Target target)
    {
        if (!target.Allowed || !_targets.Contains(target)) return;
        CloseChats();
        if (target.WholeForum) {await BrowseTopics(target);return;}
        if (target.Id==_destination.Id) return;
        if (App.Preview) { ShowPreview(target); return; }
        if (_busy || _session==null) { RebuildPicker(); return; }
        if(target.TopicId>0)
        {
            await Run(ChooseTopic,async ()=>UseStorage(await Client.VerifyTopic(target,writing:false)));
            return;
        }
        BrowseChat(target);
    }

    internal void ReceivePath(ExplorerRequest request)
    {
        if(_quitting) return;
        if(!AppWindow.IsVisible) AppWindow.Show();
        if(AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } p) p.Restore();
        Activate();
        if(!App.Smoke) TrayHost.SetForegroundWindow(WinRT.Interop.WindowNative.GetWindowHandle(this));
        if(!_confirming)
        {
            CheckUpdatesWhenVisible();
            foreach(var (file,record) in _pendingFiles.Where(p=>NeedsChoice(p.Value)).ToArray())
                _pendingFiles[file]=record with {NextProbe=DateTimeOffset.MinValue};
            DispatcherQueue.TryEnqueue(TryResumeWaits);
        }
        if(request==ExplorerRequest.Show) return;
        if(_pendingPath==request) return;
        if(_pendingPath!=null) { Notify("Дождитесь окончания операции.",InfoBarSeverity.Warning); return; }
        _pendingPath=request;
        if(_session==null) Notify(DriveLink.IsLink(request.Path) ? "Войдите, чтобы перейти к файлам." : "Войдите в Telegram и подтвердите выбор из Проводника.",InfoBarSeverity.Informational);
        else _=ProcessPending();
    }

    private async Task ProcessPending()
    {
        if(_session==null || _pendingPath is not {} request || _busy || _processingPath || !_explorerReady || _quitting) return;
        // Keep the command claimed while showing its confirmation. An identical
        // second launch must not queue another dialog during reconnect.
        _processingPath=true;
        try { await ProcessExplorerRequest(request); }
        finally { _pendingPath=null; _processingPath=false; TryResumeWaits(); }
    }

    private async Task ProcessExplorerRequest(ExplorerRequest request)
    {
        long? manage=null;
        await Run("Проверяем выбранные файлы…",async ()=>
        {
            string path=request.Path;
            if(request.Action==ExplorerRequest.Choose)
            {
                if(await PickFolderAsync(source:true) is not {} picked) return;
                path=picked;
            }
            if(request.Action==ExplorerRequest.Browse || request.Action==ExplorerRequest.Legacy && DriveLink.IsLink(path))
            { await FollowLink(path); return; }
            if(request.Action==ExplorerRequest.Upload || request.Action==ExplorerRequest.Legacy && !Directory.Exists(path))
            {
                await ConfirmUpload([await StorageFile.GetFileFromPathAsync(path)],chooseChat:true);
                return;
            }

            if(!Directory.Exists(path)) throw new DirectoryNotFoundException();
            path=ExplorerFolders.Resolve(ExplorerIntegration.Root,path,ConnectedSources());
            if(request.Action==ExplorerRequest.Backup)
            {
                if(Overlap(SpaceRoot,path)) throw new InvalidOperationException("Выберите папку вне TFS Cloud.");
                await CreateBackup(path);
                return;
            }
            // An existing binding routes to its own controls, never to the
            // unrelated chat that happened to be open when Explorer called.
            long? chat=ExplorerConnection(path);
            if(chat is {} id)
            {
                var target=_targets.FirstOrDefault(t=>t.Id==id)??throw new InvalidOperationException(AccessChanged);
                UseStorage(target);
                if(_folder!=null) _comparisonFolder=_folder;
                UpdateAccount();
                manage=id;
                return;
            }
            await ConfirmFolder(path,direct:request.Action==ExplorerRequest.Sync);
        });
        if(manage!=_destination.Id || _busy || _session==null) return;
        if(_space!=null) await ShowSpaceMenu();
        else if(_folder!=null) await ShowLocalMenu();
    }

    private long? ExplorerConnection(string path)
    {
        foreach(var (id,source) in _folders) if(Inside(source,path)) return id;
        foreach(var (id,cloud) in _spaces) if(Inside(cloud.Root,path)) return id;
        return null;
    }

    private static CheckBox? ReceiveOption(StackPanel panel,long chat,bool enabled=false,string? source=null)
    {
        if(source!=null && FolderSafety.SourceOnly(source))
        {
            panel.Children.Add(Note(T(FolderSafety.ReadOnly)));
            return null;
        }
        if(chat!=0) return null;
        var option=new CheckBox { Content=Note(T("Скачивать файлы этой папки из «Избранного»")),IsChecked=enabled };
        var hint=Note("");
        void Describe()=>hint.Text=option.IsChecked==true
            ? T("На диск скачаются старые и новые файлы только из одноимённой папки NoTFS. Файлы на ПК останутся на месте.")
            : T("Только отправка. NoTFS не добавит в эту папку файлы из чата.");
        Describe();
        option.Checked+=(_,_)=>Describe();
        option.Unchecked+=(_,_)=>Describe();
        panel.Children.Add(option);
        panel.Children.Add(hint);
        return option;
    }

    private async Task ConfirmFolder(string path,bool direct=false)
    {
        if (_session==null) throw new IOException();
        path=FolderSafety.RequireSource(path);

        if (Inside(SpaceRoot,path) || Inside(path,SpaceRoot)) throw new InvalidOperationException("Выберите папку вне TFS Cloud.");
        if (!direct)
        {
            var mode = await ChooseFolderMode(path);
            if (mode == ContentDialogResult.Primary) { await CreateBackup(path); return; }
            if (mode != ContentDialogResult.Secondary) return;
        }
        using var rootPin=CloudNative.LockRoot(path);
        string approvedState="";
        if(await ChooseStorage(path,approved:state=>approvedState=state,
            beforeRead:t=>ConfirmApplicationSource(path,t,SelectionMode.Sync)) is not {} target) return;
        await Task.Run(()=>CloudFolder.RequireLocalSource(path));
        if(await ReviewSelection(path,target,_automation.SyncRules,false) is not {} review) return;
        Progress.Visibility=Visibility.Collapsed;
        var panel=new StackPanel{Spacing=12};
        panel.Children.Add(new TextBlock{Text=Destination(target),TextWrapping=TextWrapping.Wrap,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold});
        panel.Children.Add(new TextBlock{Text=path,TextWrapping=TextWrapping.Wrap,FlowDirection=FlowDirection.LeftToRight,IsTextSelectionEnabled=true});
        panel.Children.Add(Note(T("NoTFS сохранит файлы в чате и будет добавлять версии при изменениях.")));
        if(target.Id!=0)
            panel.Children.Add(Note(T("Участники чата увидят содержимое файлов и пути к ним.")));
        var receive=ReceiveOption(panel,target.Id,source:path);
        ShowSelection(panel,review.Rules);
        var resume=new CheckBox{Content=Note(T(ResumeFolder))};
        if(_syncStore!=null) panel.Children.Add(resume);
        var dialog=FolderDialog(AddFolderTitle,panel,"Подключить");
        if(await dialog.ShowAsync()!=ContentDialogResult.Primary) return;
        Progress.Visibility=Visibility.Visible;
        if (!Directory.Exists(path)) throw new DirectoryNotFoundException();
        if(Connected(target.Id)) throw new InvalidOperationException("К этому чату уже подключена папка.");
        UseStorage(target);
        CheckFolder(path);
        var identity=CloudNative.RootIdentity(rootPin);
        bool receiveSaved=receive?.IsChecked==true;
        await CommitSelection(review);
        if(approvedState=="removed")
        {
            await Client.ReconnectFolder(path,target.Id);
            approvedState="known";
        }
        if(resume.IsChecked==true)
            await SaveSyncRule(target.Id,SyncRule.Live(target,path,identity,review.Rules,approvedState,receiveSaved));
        _connections[target.Id]=(identity,review.Rules,receiveSaved);
        _folders.Add(target.Id,path);
        AttachWaits(target,path,null);
        if(_comparisonFolder!=path) ResetComparison();
        _comparisonFolder=path;
        _backupsOnly=false;
        Filter();
        UpdateAccount();
        UpdateSyncTimer();
        QueueSync(target,path,true);
    }

    private static string SyncFrequency()=>T("Версии при изменениях");

    private readonly Dictionary<long,TransferJob> _syncJobs=[];
    private readonly Dictionary<long,FolderWatch> _watches=[];
    private bool MassPaused(long id)=>_pausedSyncReasons.GetValueOrDefault(id)==JobReason.MassEdit;
    private bool IsLive(long id)=>!MassPaused(id) && (!_syncRules.TryGetValue(id,out var rule) || rule.OnChange);

    private const string ReviewMassTitle="Проверить и продолжить";

    private ContentDialog MassEditDialog(ScheduleItem item)
    {
        var panel=ScheduleDetails(item);
        panel.Children.Add(Note(ReasonText(JobReason.MassEdit),true));
        ShowSelection(panel,SyncRules(item.Target.Id));
        var dialog=FolderDialog(ReviewMassTitle,panel,"Синхронизировать сейчас");
        dialog.DefaultButton=ContentDialogButton.Close;
        dialog.SecondaryButtonText=T("Открыть папку");
        return dialog;
    }

    private async Task ReviewMassEdit(ScheduleItem item)
    {
        if(_transfers.Active || !MassPaused(item.Target.Id)) throw new InvalidOperationException(ReviewSchedule);
        Progress.Visibility=Visibility.Collapsed;
        var binding=Binding(item)??throw new InvalidOperationException(ReviewSchedule);
        using var root=CloudNative.LockRoot(item.Source);
        if(CloudNative.RootIdentity(root)!=_connections.GetValueOrDefault(item.Target.Id).Identity)
            throw new InvalidOperationException(ReviewSchedule);
        var dialog=MassEditDialog(item);
        while(true)
        {
            var action=await dialog.ShowAsync();
            if(action!=ContentDialogResult.Secondary)
            {
                await FinishMassReview(item,binding,action);
                return;
            }
            if(!await Launcher.LaunchFolderAsync(await StorageFolder.GetFolderFromPathAsync(item.Source)))
                throw new IOException();
        }
    }

    private async Task FinishMassReview(ScheduleItem item,JobBinding binding,ContentDialogResult action)
    {
        if(action!=ContentDialogResult.Primary) return;
        long id=item.Target.Id;
        if(!MassPaused(id) || _transfers.Active || _removing.Contains(id) || _folders.GetValueOrDefault(id)!=item.Source ||
            _syncRules.GetValueOrDefault(id)!=item.Sync || Binding(new(item.Target,item.Source))?.Key!=binding.Key ||
            _targets.Find(t=>t.CanWrite && t.SameDestination(item.Target)) is not {} current)
            throw new InvalidOperationException(ReviewSchedule);
        // Resume with the existing approvals only. QueueSync rechecks the root
        // identity and the destination before it can send any file.
        if(item.Sync is {MassReviewRequired:true} saved)
            await SaveSyncRule(id,saved with {MassReviewRequired=false});
        _pausedSyncReasons.Remove(id);
        if(_destination.Id==id) SyncStatus.Text="";
        UpdateSyncTimer();
        UpdateAccount();
        QueueSync(current,item.Source,true);
    }

    private void StopWatches()
    {
        if(_syncTimer!=null) { _syncTimer.Stop(); _syncTimer.Tick-=SyncTick; _syncTimer=null; }
        foreach(var watch in _watches.Values) watch.Dispose();
        _watches.Clear();
    }

    private void UpdateSyncTimer(bool catchUp=false)
    {
        if(_stopping || _folders.Count==0 || App.Smoke || App.Preview) { StopWatches(); return; }
        foreach(var (id,watch) in _watches.ToArray())
        {
            if(IsLive(id) && _folders.GetValueOrDefault(id)==watch.Root) continue;
            watch.Dispose();
            _watches.Remove(id);
        }
        foreach(var (id,path) in _folders)
        {
            if(!IsLive(id) || _watches.ContainsKey(id) || _targets.Find(t=>t.Id==id) is not {} target) continue;
            var watch=_watches[id]=new(target,path);
            if(catchUp) watch.Changes.Record(null,Environment.TickCount64);
        }
        if(_watches.Count==0) { StopWatches(); return; }
        _nextSyncCheck=DateTimeOffset.UtcNow.AddMinutes(_automation.SyncMinutes);
        if(_syncTimer!=null) return;
        _syncTimer=DispatcherQueue.CreateTimer();
        _syncTimer.Interval=TimeSpan.FromMilliseconds(500);
        _syncTimer.Tick+=SyncTick;
        _syncTimer.Start();
    }

    private void SyncTick(DispatcherQueueTimer timer,object args)
    {
        if(timer!=_syncTimer || _stopping || _session==null) return;
        if(_transfers.Blocked) { RefreshTray(); return; }
        DispatchChanges(Environment.TickCount64,DateTimeOffset.UtcNow);
    }

    private void DispatchChanges(long tick,DateTimeOffset now)
    {
        bool sweep=_automation.SyncMinutes>0 && now>=_nextSyncCheck;
        if(sweep) _nextSyncCheck=now.AddMinutes(_automation.SyncMinutes);
        foreach(var (id,watch) in _watches.ToArray())
        {
            watch.EnsureListening(tick);
            if(sweep) watch.Changes.Record(null,tick);
            if(_busy || !watch.Changes.Pending || _history is {Ready:false} || _removing.Contains(id) || !IsLive(id) ||
                _folders.GetValueOrDefault(id)!=watch.Root || _syncJobs.GetValueOrDefault(id) is {Active:true}) continue;
            if(Binding(new(watch.Target,watch.Root)) is {} binding && _history?.Last(binding.Key)?.RetryAt!=null) continue;
            if(watch.Changes.Take(tick) is not {} batch) continue;
            if(_targets.Find(t=>t.CanWrite && t.SameDestination(watch.Target)) is not {} target)
            {
                if(_syncRules.ContainsKey(id)) _pausedSyncReasons[id]=JobReason.Access;
                DisconnectSync(id);
                UpdateAccount();
                Notify(AccessChanged,InfoBarSeverity.Warning);
                continue;
            }
            QueueSync(target,watch.Root,false,changes:batch);
        }
    }

    private async Task Reconcile(Target target,string path,bool edit=false)
    {
        long id=target.Id;
        if(MassPaused(id)) { await ReviewMassEdit(new(target,path,_syncRules.GetValueOrDefault(id))); return; }
        if(_folders.GetValueOrDefault(id)!=path || !_connections.TryGetValue(id,out var active)) return;
        if(_syncJobs.GetValueOrDefault(id) is {Active:true}) throw new InvalidOperationException("Дождитесь окончания операции.");
        using var root=CloudNative.LockRoot(path);
        if(CloudNative.RootIdentity(root)!=active.Identity) throw new InvalidOperationException(ReviewSchedule);
        var saved=_syncRules.GetValueOrDefault(id);
        var review=await ReviewSelection(path,target,active.Rules,false,active:true,force:edit);
        if(review==null) return;
        if(_connections.GetValueOrDefault(id)!=active || _syncRules.GetValueOrDefault(id)!=saved ||
            _folders.GetValueOrDefault(id)!=path || _syncJobs.GetValueOrDefault(id) is {Active:true})
            throw new InvalidOperationException(ReviewSchedule);
        if(review.Rules!=active.Rules)
        {
            if(saved!=null) await SaveSyncRule(id,saved with {Rules=review.Rules});
            else await RetireRetry(JobBinding.Sync(target,path,active.Identity,active.Rules));
            _connections[id]=(active.Identity,review.Rules,active.ReceiveSaved);
            ForgetBusy(id);
        }
        await CommitSelection(review);
        if(!edit) QueueSync(target,path,true);
        else Notify("Выбор файлов сохранён.",InfoBarSeverity.Success,TargetLabel(target));
    }

    private static string SyncReason(string reason)=>T(reason switch {
        "space"=>"Недостаточно места. Проверьте свободное место на диске с папкой и на системном диске.",
        "missing"=>"Файл перемещён или удалён. Проверьте путь.",
        "denied"=>"Нет доступа к файлу. Проверьте разрешения Windows.",
        "rules"=>"Файл исключён правилами синхронизации.",
        "size"=>"Размер файла превышает предел синхронизации.",
        "path"=>"Путь слишком длинный для подписи Telegram. Сократите имена папок или файла.",
        "databaseType"=>"Для базы данных выберите зашифрованную копию",
        "server"=>"Для папки серверной базы используйте экспорт базы данных.",
        "read"=>"Не удалось прочитать файл на компьютере.",
        "pending"=>"Нет подтверждения от Telegram. Повторная отправка заблокирована до проверки.",
        "verify"=>"Не удалось подтвердить размер или содержимое файла в Telegram.",
        "send"=>"Не удалось подготовить файл к отправке.",
        "download"=>"Не удалось скачать или проверить файл.",
        _=>reason
    });

    private ContentDialog ResendDialog(Target target,string relative)
    {
        var panel=new StackPanel{Spacing=8};
        if(Test) panel.Children.Add(Note(Network,true));
        var file=DialogRow("\uE8A5",DriveClient.Display(relative,1024),path:true);
        ToolTipService.SetToolTip(file,DriveClient.Display(relative,32767));
        panel.Children.Add(file);
        var title=target.Id==0 ? T("Избранное") : TargetOption.Caption(target);
        bool duplicate=_targets.Any(t=>t.Id!=target.Id &&
            string.Equals(TargetOption.Caption(t),title,StringComparison.OrdinalIgnoreCase));
        var chat=DialogRow("\uE716",duplicate ? title+target.Identity : title,bold:false);
        ToolTipService.SetToolTip(chat,Destination(target));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(chat,Destination(target));
        panel.Children.Add(chat);
        var warning=Note(T("Telegram не подтвердил отправку. Если файл уже в чате, появится дубликат."));
        warning.Margin=new Thickness(0,6,0,0);
        panel.Children.Add(warning);
        return QuestionDialog("Отправить файл ещё раз?",panel,"Отправить снова",362);
    }

    private async Task<bool> ConfirmResend(Target target,ResendChoice choice,TransferJob job,Func<bool> current)
    {
        if(!choice.Valid || !current() || !AppWindow.IsVisible || _quitting || App.Smoke || App.Preview) return false;
        await WaitForDialog(job.Token);
        if(!current() || _quitting || !AppWindow.IsVisible) return false;
        var answer=await ResendDialog(target,choice.Relative).ShowAsync();
        job.Token.ThrowIfCancellationRequested();
        return answer==ContentDialogResult.Primary && !_quitting && current();
    }

    private async Task RecordSyncIssues(string profile,Target target,string root,SyncIssue[] issues)
    {
        if(App.Smoke || App.Preview || issues.Length==0) return;
        try
        {
            var now=DateTimeOffset.Now;
            var log=new SyncLog(PreferencesDirectory,profile);
            await log.Append(issues.Select(i=>new SyncLogEntry(now,TargetLabel(target),
                DriveClient.Display(Path.GetFileName(root)),DriveClient.Display(i.Relative,1024),i.Reason)).ToArray());
        }
        catch { Notify("Не удалось сохранить журнал синхронизации.",InfoBarSeverity.Warning); }
    }

    private TransferJob QueueSync(Target target,string path,bool manual,WaitingFile[]? resumed=null,SyncRule? scheduled=null,
        JobRun? previous=null,string[]? changes=null)
    {
        var retry=resumed?.Select(file=>file.Name).ToArray() ?? (changes is {Length:>0} ? changes : null);
        var id=target.Id;
        if(_syncJobs.GetValueOrDefault(id) is {Active:true} current) return current;
        var pending=_watches.GetValueOrDefault(id)?.Changes;
        void KeepInterruptedBatch()
        {
            // DispatchChanges will wait for any scheduled retry first.
            if(changes!=null || manual) pending?.Interrupted(Environment.TickCount64);
        }
        void Pause()
        {
            if(_folders.GetValueOrDefault(id)!=path) return;
            _folders.Remove(id);
            _connections.Remove(id);
            _reviewedSync.Remove(id);
            ForgetBusy(id);
            UpdateSyncTimer();
            if(_destination.Id==id) { _rowStages.Clear(); Filter(); }
            UpdateAccount();
            Notify("Синхронизация остановлена.",InfoBarSeverity.Warning,TargetLabel(target));
        }
        return _syncJobs[id]=Schedule(target,WithName("Синхронизация папки",DriveClient.Display(Path.GetFileName(path))),async job=>
        {
            if(_folders.GetValueOrDefault(id)!=path) throw new OperationCanceledException();
            if(scheduled!=null && _syncRules.GetValueOrDefault(id)!=scheduled) return;
            if(MassPaused(id) || changes!=null && !IsLive(id)) return;
            // An individual busy-file probe is a continuation of its existing
            // queue, not a new whole-folder run that could supersede a retry.
            if(resumed!=null) await Execute(job,null);
            else
            {
                var binding=Binding(new(target,path,scheduled))??throw new InvalidOperationException(ReviewSchedule);
                var start=scheduled!=null?JobStart.Calendar:manual?JobStart.Manual:JobStart.Interval;
                await TrackJob(job,binding,start,scheduled?.DueAt,true,previous,trace=>Execute(job,trace));
            }
        },()=>{ if(!_transfers.Stopping && IsLive(id)) Pause(); });

        async Task Execute(TransferJob job,JobAttempt? trace)
        {
            int sent=0;
            var progress=new Progress<SyncUpdate>(update=>
            {
                if(!job.Active) return;
                job.Report(WithName(update.Stage=="sent"?"Отправлен":"Отправляется",DriveClient.Display(update.Relative,55)));
                if(_destination.Id==id && _folder==path) ShowFileProgress(update);
            });
            void Report(SyncUpdate update)
            {
                if(update.Stage=="sent") Interlocked.Increment(ref sent);
                ((IProgress<SyncUpdate>)progress).Report(update);
            }
            var profile=Profile;
            SyncResult result;
            try
            {
                if(scheduled!=null || previous!=null) await CheckScheduledAccess(target,scheduled!=null);
                if(scheduled!=null)
                {
                    job.Token.ThrowIfCancellationRequested();
                    if(_syncRules.GetValueOrDefault(id)!=scheduled) throw new OperationCanceledException();
                    await SaveSyncRule(id,scheduled.Next(DateTimeOffset.UtcNow));
                }
                job.Token.ThrowIfCancellationRequested();
                using var rootPin=CloudNative.LockRoot(path);
                string identity=CloudNative.RootIdentity(rootPin);
                if(!_connections.TryGetValue(id,out var active) || active.Identity!=identity)
                    throw new InvalidOperationException("Папка была заменена. Подключите её заново.");
                bool receive=id==0 && active.ReceiveSaved && retry==null;
                if(resumed==null && _syncRules.TryGetValue(id,out var saved))
                {
                    if(receive) FolderSafety.Require(path);
                    else FolderSafety.RequireSource(path);
                    if(saved.Source!=path || saved.Rules!=active.Rules || saved.ReceiveSaved!=active.ReceiveSaved ||
                        CloudRoots().Any(root=>Overlap(root,path)) ||
                        !saved.Matches(target,identity,await Client.FolderStatusAsync(path,id)))
                        throw new InvalidOperationException(ReviewSchedule);
                    if(retry==null) await Task.Run(()=>CloudFolder.RequireLocalSource(path),job.Token);
                    job.Token.ThrowIfCancellationRequested();
                    AttachWaits(target,path,null);
                }
                result=await Client.SyncAsync(path,id,Report,manual,retry:retry,selection:active.Rules,receive:receive);
                trace?.Sync(result);
                if(_syncRules.TryGetValue(id,out var bound) && bound.ApprovedState!="known")
                    await SaveSyncRule(id,bound with {ApprovedState="known"});
                if(manual && receive && result is {Restricted.Length:>0,Token.Length:64})
                {
                    await WaitForDialog(job.Token);
                    var choice=await RestrictedFilesDialog(id,_session!.Account,result.Restricted).ShowAsync();
                    job.Token.ThrowIfCancellationRequested();
                    if(choice==ContentDialogResult.Primary && _folders.GetValueOrDefault(id)==path && _connections.GetValueOrDefault(id)==active)
                    {
                        var next=await Client.SyncAsync(path,id,Report,true,result.Token,selection:active.Rules,receive:receive);
                        result=next with {Uploaded=result.Uploaded+next.Uploaded,Downloaded=result.Downloaded+next.Downloaded,
                            RetryConnection=result.RetryConnection || next.RetryConnection,
                            Unconfirmed=result.Unconfirmed || next.Unconfirmed,
                            Deferred=(result.Deferred??[]).Concat(next.Deferred??[]).Distinct().ToArray(),
                            Revisit=(result.Revisit??[]).Concat(next.Revisit??[]).Distinct().ToArray(),
                            Issues=(result.Issues??[]).Concat(next.Issues??[]).Distinct().ToArray()};
                        trace?.Sync(result);
                    }
                }
                if(manual && !result.RetryConnection && result.Issues?.FirstOrDefault(i=>i.Choice is {Valid:true}) is {} issue
                    && await ConfirmResend(target,issue.Choice!,job,()=>Profile==profile && _folders.GetValueOrDefault(id)==path &&
                        _connections.GetValueOrDefault(id)==active && _syncJobs.GetValueOrDefault(id)==job))
                {
                    try
                    {
                        var next=await Client.SyncAsync(path,id,Report,true,selection:active.Rules,resend:issue.Choice);
                        result=result.WithRetry(issue,next);
                        trace?.Sync(result);
                    }
                    catch(InvalidOperationException ex) when(ex.Message=="Файл изменился. Перед повтором проверьте историю версий.")
                    {
                        // The file or journal changed during confirmation. Keep
                        // the original pending warning and the binding intact.
                    }
                }
            }
            catch(MassEditException) when(!manual)
            {
                trace?.InterruptedSync(sent,JobReason.MassEdit);
                if(_folders.GetValueOrDefault(id)!=path) return;
                _pausedSyncReasons[id]=JobReason.MassEdit;
                ForgetBusy(id);
                UpdateSyncTimer();
                if(_destination.Id==id) { _rowStages.Clear(); Filter(); }
                UpdateAccount();
                job.Warning=ReasonText(JobReason.MassEdit);
                if(_syncRules.TryGetValue(id,out var rule))
                {
                    try { await SaveSyncRule(id,rule with {MassReviewRequired=true}); }
                    catch(InvalidOperationException) { job.Warning+=" "+T(SyncRuleError); }
                }
                Notify(job.Warning,InfoBarSeverity.Warning,TargetLabel(target));
                var button=new Button{Content=T(ReviewMassTitle)};
                var item=new ScheduleItem(target,path,_syncRules.GetValueOrDefault(id));
                button.Click+=async (_,_)=>await Run(ReviewMassTitle,()=>ReviewMassEdit(item));
                Status.ActionButton=button;
                return;
            }
            catch(TemporaryDriveException ex)
            {
                KeepInterruptedBatch();
                trace?.InterruptedSync(sent,JobReason.Offline);
                if(_folders.GetValueOrDefault(id)!=path || !_connections.TryGetValue(id,out var connection)) return;
                // Resume by reconciling the journal, never by repeating a raw send.
                var now=DateTimeOffset.UtcNow;
                foreach(var file in resumed??[])
                    if(file.AfterOutage(connection.Identity,now) is {} later)
                        ReportBusy(target,path,later.Name,null,null,restored:later);
                job.Warning=T("Временная ошибка Telegram. Папка осталась подключённой.");
                if(_destination.Id==id) { _rowStages.Clear(); Filter(); }
                Notify(job.Warning,InfoBarSeverity.Warning,TargetLabel(target));
                await RecordSyncIssues(profile,target,path,[new("",DriveClient.Display(ErrorMessage(ex)))]);
                return;
            }
            catch(Exception ex)
            {
                trace?.InterruptedSync(sent,JobFailure(ex));
                if(ex is OperationCanceledException) throw;
                if(_syncRules.ContainsKey(id)) _pausedSyncReasons[id]=JobFailure(ex);
                Pause();
                await RecordSyncIssues(profile,target,path,[new("",DriveClient.Display(ErrorMessage(ex)))]);
                throw;
            }
            if(result.RetryConnection) KeepInterruptedBatch();
            else if(retry==null) pending?.Reconciled();
            bool notify=trace?.RepeatedWarning!=true;
            if(notify && result.Issues is {Length:>0} issues)
            {
                job.Warning=DriveClient.Display(issues[0].Relative,120)+"\n"+SyncReason(issues[0].Reason)+"\n"+T("Подробности в журнале синхронизации.");
                await RecordSyncIssues(profile,target,path,issues);
            }
            if(_folders.GetValueOrDefault(id)!=path) return;
            foreach(var name in result.Deferred??[]) ReportBusy(target,path,name,null,null,edited:true,deferred:true);
            foreach(var name in result.Revisit??[]) ReportBusy(target,path,name,null,null,edited:true);
            foreach(var name in result.Busy??[]) ReportBusy(target,path,name,null,null);
            if(result.Uploaded>0) _recentPages.Remove(id);
            if(_destination.Id==id)
            {
                _rowStages.Clear();
                SyncStatus.Text=T("Проверено в {0}",DisplayTime.Clock(DateTimeOffset.Now));
                if(manual || result.Uploaded>0 || result.Downloaded>0) RequestReload(id,retry);
                else await UpdateComparison(retry);
            }
            if(notify && (manual || result.Conflicts+result.Skipped>0 || changes==null && result.Uploaded+result.Downloaded>0))
                Notify(T("Отправлено {0}, скачано {1}, конфликтов {2}, пропущено {3}.",result.Uploaded,result.Downloaded,result.Conflicts,result.Skipped),
                    result.Conflicts+result.Skipped>0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success,TargetLabel(target));
            if(notify && result.Exclusions is {Length:>0} excluded)
                Status.ActionButton=SkippedFiles(excluded,result.Busy??[],result.ExcludedCount);
        }
    }

    private void DisconnectSync(long id)
    {
        if(MassPaused(id)) _pausedSyncReasons.Remove(id);
        ForgetBusy(id);
        _folders.Remove(id);
        _connections.Remove(id);
        _reviewedSync.Remove(id);
        if(_syncJobs.Remove(id,out var job)) _transfers.Cancel(job);
        if(id==_destination.Id) { _rowStages.Clear(); SyncStatus.Text=""; }
        UpdateSyncTimer();
        UpdateScheduleClock();
    }

    private void StopSync(bool all=false)
    {
        if(all) { _folders.Clear(); _connections.Clear(); _reviewedSync.Clear(); _syncJobs.Clear(); _pendingFiles.Clear(); _pendingTimer?.Stop(); }
        else DisconnectSync(_destination.Id);
        if(all) StopWatches();

        UpdateAccount();
    }
}
