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
    private string? _pendingPath;
    private readonly Dictionary<long,string> _folders=[];
    private string? _folder=>_folders.GetValueOrDefault(_destination.Id);
    private DispatcherQueueTimer? _syncTimer;

    private void SetupFolders()
    {
        RebuildPicker();
        if (!App.Smoke && !App.Preview) RepairExplorer();
        ExplorerButton.Click += (_,_) =>
        {
            try
            {
                bool enable = !ExplorerIntegration.Installed;
                ExplorerIntegration.Set(enable,T("Синхронизировать с NoTFS"),T("Синхронизировать с NoTFS"));
                UpdateSettings();
                Notify(enable ? "TFS добавлен в меню и боковую панель Проводника." : "Команды убраны. Файлы сохранены.");
            }
            catch { Notify("Не удалось изменить меню Проводника.",InfoBarSeverity.Error); }
        };
        SyncFolderButton.Click += async (_,_) =>
        {
            if (_busy || _session==null) return;
            if (_folder==null)
            {
                if(_space!=null) { Notify(StopFirst,InfoBarSeverity.Warning); return; }
                await Run("Синхронизация папки",async ()=>
                {
                    if((_comparisonFolder ?? await PickFolderAsync()) is {} path)
                        await ConfirmFolder(path,direct:true);
                });
                return;
            }
            var menu=new MenuFlyout();
            menu.Items.Add(new MenuFlyoutItem{Text=T("Включена, проверка раз в минуту"),IsEnabled=false});
            menu.Items.Add(new MenuFlyoutItem{Text=DriveClient.Display(_folder,56),IsEnabled=false});
            AddMenu(menu,"Проверить сейчас",()=>Run("Проверить изменения",()=>Reconcile(true)));
            AddMenu(menu,"Другая папка в новом чате…",()=>Run("Синхронизация папки",async ()=>
            {
                if(await PickFolderAsync() is {} other) await ConfirmFolder(other,direct:true);
            }));
            AddMenu(menu,"Остановить синхронизацию",()=>
            {
                StopSync();
                Notify("Синхронизация остановлена.");
                return Task.CompletedTask;
            });
            menu.ShowAt(SyncFolderButton);
        };
    }

    private void RepairExplorer()
    {
        try { ExplorerIntegration.Repair(T("Синхронизировать с NoTFS"),T("Синхронизировать с NoTFS")); }
        catch { Notify("Не удалось изменить меню Проводника.",InfoBarSeverity.Warning); }
    }

    private async Task<string?> PickFolderAsync()
    {
        var picker=new FolderPicker();
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker,WindowNative.GetWindowHandle(this));
        try
        {
            if(await picker.PickSingleFolderAsync() is not {} folder) return null;
            FolderSafety.Require(folder.Path);
            return folder.Path;
        }
        catch(System.Runtime.InteropServices.COMException ex)
        {
            throw new InvalidOperationException(T("Windows не открыла папку. Выберите другую папку.")+$" (0x{ex.HResult:X8})",ex);
        }
    }

    private async Task ChooseFolderAsync(bool backup=false)
    {
        if (await PickFolderAsync() is not { } path) return;
        if (backup) await CreateBackup(path);
        else await ConfirmFolder(path);
    }

    private string TargetLabel(Target target)
    {
        if (target.Id==0) return T("Избранное");
        return WithName(target.Kind=="private_channel"?"Канал":"Группа", DriveClient.Display(target.Title,110));
    }
    private string Destination() => (Test ? Network+"\n" : "")+$"ID {_session?.Account}\n{TargetLabel(_destination)}" +
        (_destination.Id==0 ? "" : $"  (ID {_destination.Id})");

    private void UpdateAccount()
    {
        UpdateSpaceLabel();
        if (_session==null) return;
        var plan = _session.Premium ? "Telegram Premium" : "Telegram";
        var folder=_space?.Root ?? _folder ?? _comparisonFolder;
        LocalFolderButton.Visibility=VisibleIf(_space==null);
        DriveFolderButton.Visibility=VisibleIf(_space==null);
        var user=_session.Profile;
        var name=string.IsNullOrWhiteSpace(user?.Name) ? plan : DriveClient.Display(user.Name,120);
        var handle=string.IsNullOrWhiteSpace(user?.Username) ? "" : "@"+DriveClient.Display(user.Username,64);
        Avatar.DisplayName=AccountLabel.Text=name;
        Handle.Text=handle.Length==0 ? T("до {0} на часть",DriveFile.Bytes(_session.Limit)) : handle;
        PremiumBadge.Visibility=VisibleIf(_session.Premium);
        ToolTipService.SetToolTip(AccountPanel,$"{name} {handle}\n{plan}\n"+T("до {0} на часть",DriveFile.Bytes(_session.Limit)));
        if(_space!=null) SyncStatus.Text=CloudSummary(_space);
        else if(_folder==null) SyncStatus.Text="";
        else if(SyncStatus.Text.Length==0) SyncStatus.Text=T("Синхронизация включена");
        StatusBadge.Visibility=VisibleIf(_space!=null || _folder!=null);
        ToolTipService.SetToolTip(StatusBadge,folder);
        StatusIcon.Glyph=_space!=null ? "\uE753" : "\uE895";
        RebuildSidebar();
        SyncLabel.Text=T(_folder==null && folder!=null ? "Начать синхронизацию" : "Синхронизация");
        SyncChevron.Visibility=VisibleIf(_folder!=null);
        LocalFolderLabel.Text=folder==null ? T("Сравнить папку") : DriveClient.Display(Path.GetFileName(folder),24);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(SyncFolderButton,T(_folder!=null?"Включена, проверка раз в минуту":folder!=null?"Начать синхронизацию":"Синхронизация папки"));
        ToolTipService.SetToolTip(LocalFolderButton,folder ?? T("Сравнить с папкой на ПК без отправки файлов"));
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
        _recentPages.Clear();
        _listingVersion++;
        _readingPage=false;
        _targets.Clear();
        _targets.Add(Saved);
        RebuildPicker();
    }
    private async Task WarmDirectory(DriveClient owner)
    {
        try
        {
            var available=await owner.TargetsAsync();
            if(owner!=_client || _session==null) return;
            var live=available.Select(group=>group.Id).ToHashSet();
            _targets.RemoveAll(t=>t.Id!=_destination.Id && !live.Contains(t.Id) &&
                !_spaces.ContainsKey(t.Id) && !_folders.ContainsKey(t.Id) && !_pendingSpaces.ContainsKey(t.Id));
            foreach(var group in available.Where(t=>t.Id<0))
            {
                int i=_targets.FindIndex(t=>t.Id==group.Id);
                if(i<0) _targets.Add(group);
                else _targets[i]=group;
            }
            RebuildSidebar();
            if(TargetPopup.IsOpen) UpdateTargetRows();
            _=WarmPages(owner);
        }
        catch(Exception) when(owner!=_client || _session==null) {}
        catch { Notify("Не удалось загрузить список. Нажмите «Обновить».",InfoBarSeverity.Warning); }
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
            if(_space is {} cloud) _pendingSpaces[_destination.Id]=new(Profile,_destination.Id,cloud.Root,cloud.SelectedFolder);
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
        _files.Clear();
        _next=null;
        _query=Search.Text="";
        Filter();
    }

    private async Task ChangeTargetAsync(Target target)
    {
        if (!target.Allowed || !_targets.Contains(target)) return;
        if (target.Id==_destination.Id) return;
        if (App.Preview) { ShowPreview(target); return; }
        if (_busy || _session==null) { RebuildPicker(); return; }
        BrowseChat(target);
        await Task.CompletedTask;
    }

    internal void ReceivePath(string path)
    {
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } p) p.Restore();
        Activate();
        if (path.Length==0) return;
        if (!DestinationActive) { Notify(AccessChanged,InfoBarSeverity.Warning); return; }
        if (_pendingPath!=null || _busy) { Notify("Дождитесь окончания операции.",InfoBarSeverity.Warning); return; }
        _pendingPath=path;
        if (_session==null) Notify(DriveLink.IsLink(path) ? "Войдите, чтобы перейти к файлам." : "Войдите в Telegram и подтвердите выбор из Проводника.",InfoBarSeverity.Informational);
        else _=ProcessPending();
    }

    private async Task ProcessPending()
    {
        if (_session==null || _pendingPath==null || _busy) return;
        var path=_pendingPath;
        _pendingPath=null;
        await Run("Проверяем выбранные файлы…",async ()=>
        {
            if (DriveLink.IsLink(path)) await FollowLink(path);
            else if (path == ExplorerIntegration.ChooseFolder) await ChooseFolderAsync();
            else if (Directory.Exists(path)) await ConfirmFolder(path);
            else await ConfirmUpload([await StorageFile.GetFileFromPathAsync(path)]);
        });
    }

    private async Task ConfirmFolder(string path,bool direct=false)
    {
        if (!DestinationActive) throw new InvalidOperationException(AccessChanged);
        if (_session==null) throw new IOException();
        FolderSafety.Require(path);

        if (Inside(SpaceRoot,path) || Inside(path,SpaceRoot)) throw new InvalidOperationException("Выберите папку вне TFS Cloud.");
        if (!direct)
        {
            var mode = await ChooseFolderMode(path);
            if (mode == ContentDialogResult.Primary) { await CreateBackup(path); return; }
            if (mode != ContentDialogResult.Secondary) return;
        }
        await Task.Run(()=>CloudFolder.RequireLocalSource(path));
        if(!await ChooseStorage(path)) return;
        if(_folder!=null) throw new InvalidOperationException("Сначала остановите синхронизацию текущей папки.");
        CheckFolder(path);
        Progress.Visibility=Visibility.Collapsed;
        var panel=new StackPanel{Spacing=12};
        panel.Children.Add(new TextBlock{Text=Destination(),TextWrapping=TextWrapping.Wrap,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold});
        panel.Children.Add(new TextBlock{Text=path,TextWrapping=TextWrapping.Wrap,FlowDirection=FlowDirection.LeftToRight,IsTextSelectionEnabled=true});
        panel.Children.Add(new TextBlock{Text=T("Все доступные файлы и изменения во вложенных папках будут отправляться каждую минуту, пока открыто окно. Участники увидят содержимое и пути внутри папки."),TextWrapping=TextWrapping.Wrap});
        panel.Children.Add(Note(T(HistoryHint)));
        panel.Children.Add(new TextBlock{Text=T(_destination.Id==0 ?
            "Новые файлы из одноимённой папки TFS в Избранном будут скачаны. Существующие файлы останутся на месте." :
            "В этом чате работает только отправка. Файлы других участников не скачиваются."), TextWrapping=TextWrapping.Wrap});
        if(_destination.Id!=0) panel.Children.Add(Note(T("При запуске TFS проверит журнал и отправит заново файлы, которых больше нет в чате.")));
        panel.Children.Add(Note(T("Файлы больше {0} TFS разделит на части и соберёт при скачивании.",DriveFile.Bytes(_session.Limit))));
        var dialog=FolderDialog("Синхронизация папки",panel,"Начать");
        if (await dialog.ShowAsync()!=ContentDialogResult.Primary) return;
        Progress.Visibility=Visibility.Visible;
        if (!Directory.Exists(path)) throw new DirectoryNotFoundException();
        _folders.Add(_destination.Id,path);
        RememberTarget();
        _comparisonFolder=path;
        UpdateAccount();
        await Reconcile(true);
        if(_syncTimer!=null) return;
        _syncTimer=DispatcherQueue.CreateTimer();
        _syncTimer.Interval=TimeSpan.FromMinutes(1);
        _syncTimer.Tick+=SyncTick;
        _syncTimer.Start();
    }

    private readonly Dictionary<long,TransferJob> _syncJobs=[];

    private void SyncTick(DispatcherQueueTimer timer,object args)
    {
        if(timer!=_syncTimer || _busy) return;
        foreach(var (id,path) in _folders.ToArray())
            if(_targets.FirstOrDefault(t=>t.Id==id) is {} target) QueueSync(target,path,false);
    }

    private Task Reconcile(bool manual)
    {
        if(_folder is {} path) QueueSync(_destination,path,manual);
        return Task.CompletedTask;
    }

    private void QueueSync(Target target,string path,bool manual)
    {
        var id=target.Id;
        if(_syncJobs.GetValueOrDefault(id) is {Active:true}) return;
        void Pause()
        {
            if(_folders.GetValueOrDefault(id)!=path) return;
            _folders.Remove(id);
            if(_folders.Count==0) { _syncTimer?.Stop(); _syncTimer=null; }
            if(_destination.Id==id) { _rowStages.Clear(); Filter(); }
            UpdateAccount();
            Notify("Синхронизация остановлена.",InfoBarSeverity.Warning,TargetLabel(target));
        }
        _syncJobs[id]=Schedule(target,WithName("Синхронизация папки",DriveClient.Display(Path.GetFileName(path))),async job=>
        {
            if(_folders.GetValueOrDefault(id)!=path) throw new OperationCanceledException();
            var progress=new Progress<SyncUpdate>(update=>
            {
                if(!job.Active) return;
                job.Report(WithName(update.Stage=="sent"?"Отправлен":"Отправляется",DriveClient.Display(update.Relative,55)));
                if(_destination.Id==id && _folder==path) ShowFileProgress(update);
            });
            SyncResult result;
            try
            {
                result=await Client.SyncAsync(path,id,((IProgress<SyncUpdate>)progress).Report,manual);
                if(manual && id==0 && result is {Restricted.Length:>0,Token.Length:64})
                {
                    await WaitForDialog(job.Token);
                    var choice=await RestrictedFilesDialog(id,_session!.Account,result.Restricted).ShowAsync();
                    job.Token.ThrowIfCancellationRequested();
                    if(choice==ContentDialogResult.Primary && _folders.GetValueOrDefault(id)==path)
                    {
                        var next=await Client.SyncAsync(path,id,((IProgress<SyncUpdate>)progress).Report,true,result.Token);
                        result=next with {Uploaded=result.Uploaded+next.Uploaded,Downloaded=result.Downloaded+next.Downloaded};
                    }
                }
            }
            catch(Exception ex) when(ex is not OperationCanceledException) { Pause(); throw; }
            if(_folders.GetValueOrDefault(id)!=path) return;
            if(_destination.Id==id)
            {
                _rowStages.Clear();
                SyncStatus.Text=T("Проверено в {0}",DateTime.Now.ToString("HH:mm"));
                if(manual || result.Uploaded>0 || result.Downloaded>0) RequestReload(id);
                else await UpdateComparison();
            }
            if(manual || result is not { Uploaded:0, Downloaded:0, Conflicts:0, Skipped:0 })
                Notify(T("Отправлено {0}, скачано {1}, конфликтов {2}, пропущено {3}.",result.Uploaded,result.Downloaded,result.Conflicts,result.Skipped),
                    result.Conflicts+result.Skipped>0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success,TargetLabel(target));
        },Pause);
    }
    private void StopSync(bool all=false)
    {
        if(all) { _folders.Clear(); _syncJobs.Clear(); }
        else
        {
            _folders.Remove(_destination.Id);
            if(_syncJobs.Remove(_destination.Id,out var job)) _transfers.Cancel(job);
        }
        if (_folders.Count==0 && _syncTimer!=null) { _syncTimer.Stop(); _syncTimer.Tick-=SyncTick; _syncTimer=null; }

        UpdateAccount();
    }
}
