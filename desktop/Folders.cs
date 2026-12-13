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
    private const string AccessChanged = "Доступ к группе изменился. Выберите другую группу или Избранное.";
    private string? _pendingPath;
    private string? _folder;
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
            menu.Items.Add(new MenuFlyoutItem{Text=T("Включена · каждые 60 с"),IsEnabled=false});
            menu.Items.Add(new MenuFlyoutItem{Text=DriveClient.Display(_folder,56),IsEnabled=false});
            AddMenu(menu,"Проверить сейчас",()=>Run("Проверить изменения",()=>Reconcile(true)));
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
        return (await picker.PickSingleFolderAsync())?.Path;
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
        return $"{T("Группа")} · {DriveClient.Display(target.Title,110)}";
    }
    private string Destination() => (Test ? Network+" · " : "")+$"ID {_session?.Account}\n{TargetLabel(_destination)}" +
        (_destination.Id==0 ? "" : $"  (ID {_destination.Id})");

    private void UpdateAccount()
    {
        UpdateSpaceLabel();
        if (_session==null) return;
        var plan = _session.Premium ? "Telegram Premium" : "Telegram";
        var folder=_space?.Root ?? _folder ?? _comparisonFolder;
        LocalFolderButton.Visibility=VisibleIf(_space==null);
        DriveFolderButton.Visibility=VisibleIf(_space==null);
        var state=_folder!=null ? T("Синхронизация включена") : T("Синхронизация выключена");
        AccountLabel.Text = $"{plan}  ·  {T("до {0} на часть", DriveFile.Bytes(_session.Limit))}" +
            (Test ? "  ·  " + Network : "") + (_space!=null ? "  ·  "+T("Облако подключено") : "  ·  "+state) +
            (folder!=null ? "  ·  " + DriveClient.Display(Path.GetFileName(folder),22) : "");
        ToolTipService.SetToolTip(AccountLabel,$"ID {_session.Account}");
        SyncLabel.Text=T(_folder==null && folder!=null ? "Начать синхронизацию" : "Синхронизация");
        SyncChevron.Visibility=VisibleIf(_folder!=null);
        LocalFolderLabel.Text=folder==null ? T("Сравнить папку") : DriveClient.Display(Path.GetFileName(folder),24);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(SyncFolderButton,T(_folder!=null?"Включена · каждые 60 с":folder!=null?"Начать синхронизацию":"Синхронизация папки"));
        if(_folder==null) SyncStatus.Text="";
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
        _targets.Clear();
        _targets.Add(Saved);
        RebuildPicker();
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
            StopSpace();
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
        await Run("Обновляем список…",()=>SwitchChatAsync(target));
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
        if (_session==null || !ExplorerIntegration.LocalPath(path)) throw new IOException();
        EnsureSpaceCanSwitch();
        if (Inside(SpaceRoot,path) || Inside(path,SpaceRoot)) throw new InvalidOperationException("Выберите папку вне TFS Cloud.");
        if (!direct)
        {
            var mode = await ChooseFolderMode(path);
            if (mode == ContentDialogResult.Primary) { await CreateBackup(path); return; }
            if (mode != ContentDialogResult.Secondary) return;
        }
        if (_folder!=null) throw new InvalidOperationException("Сначала остановите синхронизацию текущей папки.");
        Progress.Visibility=Visibility.Collapsed;
        var panel=new StackPanel{Spacing=12};
        panel.Children.Add(new TextBlock{Text=Destination(),TextWrapping=TextWrapping.Wrap,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold});
        panel.Children.Add(new TextBlock{Text=path,TextWrapping=TextWrapping.Wrap,FlowDirection=FlowDirection.LeftToRight,IsTextSelectionEnabled=true});
        panel.Children.Add(new TextBlock{Text=T("Все доступные файлы и изменения во вложенных папках будут отправляться каждую минуту, пока открыто окно. Участники увидят содержимое и пути внутри папки."),TextWrapping=TextWrapping.Wrap});
        panel.Children.Add(new TextBlock{Text=T(_destination.Id==0 ?
            "Новые файлы из одноимённой папки TFS в Избранном будут скачаны. Существующие файлы останутся на месте." :
            "В этом чате работает только отправка. Файлы других участников не скачиваются."), TextWrapping=TextWrapping.Wrap});
        if(_destination.Id!=0) panel.Children.Add(Note(T("При запуске TFS проверит журнал и отправит заново файлы, которых больше нет в группе.")));
        panel.Children.Add(Note(T("Файлы больше {0} TFS разделит на части и соберёт при скачивании.",DriveFile.Bytes(_session.Limit))));
        var dialog=FolderDialog("Синхронизация папки",panel,"Начать");
        if (await dialog.ShowAsync()!=ContentDialogResult.Primary) return;
        Progress.Visibility=Visibility.Visible;
        if (!Directory.Exists(path)) throw new DirectoryNotFoundException();
        _folder=path;
        _comparisonFolder=path;
        UpdateAccount();
        await Reconcile(true);
        _syncTimer=DispatcherQueue.CreateTimer();
        _syncTimer.Interval=TimeSpan.FromMinutes(1);
        _syncTimer.Tick+=SyncTick;
        _syncTimer.Start();
    }

    private async void SyncTick(DispatcherQueueTimer timer,object args)
    {
        if (_folder==null || timer!=_syncTimer || _busy) return;
        await Run("Синхронизация папки",()=>Reconcile(false));
    }

    private async Task Reconcile(bool manual)
    {
        if (_folder==null) return;
        SyncResult result;
        try
        {
            if(_comparison==null || _comparisonBase!=_folder) await UpdateComparison();
            SyncStatus.Text=T("Проверка");
            result=await Client.SyncAsync(_folder,_destination.Id,ShowFileProgress,manual);
            if (result.Uploaded>0) RememberTarget();
            if (manual || result.Uploaded>0 || result.Downloaded>0) await LoadPage(false,"",resetSearch:true);
            else await UpdateComparison();
            SyncStatus.Text=T("Проверено в {0}",DateTime.Now.ToString("HH:mm"));
        }
        catch
        {
            StopSync();
            try { await UpdateComparison(); } catch { ResetComparison(); Filter(); }
            throw;
        }
        if (manual || result is not { Uploaded:0, Downloaded:0, Conflicts:0, Skipped:0 })
            Notify(T("Отправлено {0} · Скачано {1} · Конфликты {2} · Пропущено {3}",result.Uploaded,result.Downloaded,result.Conflicts,result.Skipped),
                result.Conflicts+result.Skipped>0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success);
    }

    private void StopSync()
    {
        if (_syncTimer!=null) { _syncTimer.Stop(); _syncTimer.Tick-=SyncTick; _syncTimer=null; }
        _folder=null;
        UpdateAccount();
    }
}
