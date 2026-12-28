using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Text.Json;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private readonly HashSet<long> _used = [];
    private bool _linkError;
    private string Profile => DriveLink.Scope(_session!.Account,Test);
    private string HistoryFile => Path.Combine(PreferencesDirectory,$"pinned-{Profile}.json");

    private IReadOnlyList<Target> UsedTargets() => _targets
        .Where(t => t.Id == 0 || _used.Contains(t.Id) || Connected(t.Id) || t.Id == _destination.Id).ToList();

    private void ReadHistory()
    {
        _used.Clear();
        _linkError = false;
        if (_session == null || App.Preview || App.Smoke) return;
        try
        {
            if (new FileInfo(HistoryFile) is { Exists:true, Length: < 262144 })
                _used.UnionWith((JsonSerializer.Deserialize<long[]>(File.ReadAllText(HistoryFile)) ?? []).Where(id=>id<0));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
    }

    private void RememberTarget()
    {
        if (_destination.Id < 0 && _used.Add(_destination.Id)) SaveHistory();
        RebuildSidebar();
    }

    private void SaveHistory()
    {
        if (_session == null || App.Preview || App.Smoke) return;
        try
        {
            Directory.CreateDirectory(PreferencesDirectory);
            File.WriteAllText(HistoryFile, JsonSerializer.Serialize(_used));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void ChatContext(UIElement sender,Microsoft.UI.Xaml.Input.ContextRequestedEventArgs e)
    {
        if(_busy || sender is not FrameworkElement {DataContext:TargetOption choice} row) return;
        e.Handled=true;
        var id=choice.Target.Id;
        var menu=new MenuFlyout();
        if(choice.Target.Forum) AddMenu(menu,ChooseTopic,()=>BrowseTopics(choice.Target));
        if(_folders.GetValueOrDefault(id) is {} source)
        {
            var item=new ScheduleItem(choice.Target,source,_syncRules.GetValueOrDefault(id));
            AddMenu(menu,FolderSettingsTitle,()=>Run(FolderSettingsTitle,()=>EditSchedule(item)),!_transfers.Active);
        }
        if(choice.Target.CanWrite) AddMenu(menu,RemoveTitle,()=>StartRemoval(choice.Target),!_removing.Contains(id));
        if(id<0) AddMenu(menu,"Скрыть чат",async ()=>
        {
            if(Connected(id))
                {
                    Notify("Сначала отключите синхронизацию или режим облака.",InfoBarSeverity.Warning);
                    return;
                }
            if(_destination.Id==id)
            {
                await ChangeTargetAsync(Saved);
                if(_destination.Id==id) return;
            }
            _used.Remove(id);
            SaveHistory();
            RebuildSidebar();
            Notify("Чат скрыт. Вернуть его можно через поиск чатов.",InfoBarSeverity.Informational);
        });
        if(e.TryGetPosition(row,out var point)) menu.ShowAt(row,new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions{Position=point});
        else menu.ShowAt(row);
    }

    // Explorer catalogs expose only the account's own documents. Only explicitly
    // connected sync folders have a watcher or permission to send changes.
    private readonly Dictionary<long,Task<CloudFolder>> _catalogs=[];
    private bool _stopping;
    private const string CatalogError="Не удалось подключить файлы чата в Проводнике.";

    private CheckBox CatalogOption(StackPanel panel,string profile)
    {
        var option=new CheckBox { Content=Note(T("Показывать документы «Избранного» в Проводнике")),
            IsChecked=_automation.CatalogEnabled(profile,0) };
        panel.Children.Add(option);
        panel.Children.Add(Note(T("Отдельный каталог NoTFS покажет значки файлов чата. При чтении любой программой файл скачается целиком. Отключение не удалит локальные копии.")));
        if(_explorer is {Sidebar:false})
            panel.Children.Add(Note(T("Чтобы видеть каталог, включите боковую панель в настройках Проводника."),true));
        return option;
    }

    private async Task SaveCatalogOption(FileAutomation actions,string profile,bool enabled)
    {
        if(_session==null || profile!=Profile) throw new InvalidOperationException(AccessChanged);
        SaveAutomation(actions.WithSavedCatalog(profile,enabled));
        if(enabled && _explorer==null) await RefreshExplorerFolders();
        if(!enabled && _catalogs.Remove(0,out var opening)) await StopCatalog(opening);
    }

    private async Task IndexFiles(Target target,IReadOnlyList<DriveFile>? files)
    {
        if (_session==null || _stopping || App.Preview || App.Smoke || !target.Allowed || target.WholeForum ||
            _explorer is not {Sidebar:true} config || target.Id!=0 && !config.Catalogs) return;
        var owner=Client;
        string profile=Profile;
        long chat=target.Id;
        if(!_automation.CatalogEnabled(profile,chat)) return;
        bool connecting=!_catalogs.TryGetValue(chat,out var opening);
        if(opening==null)
        {
            if(files==null)
            {
                string index=Path.Combine(PreferencesDirectory,$"cloud-{DriveLink.CatalogScope(profile,chat)}.json");
                if(!File.Exists(index) && !File.Exists(index+".recovery")) return;
            }
            string title=chat==0 ? T("Избранное") : target.DisplayName(256);
            var store=new DriveClient.CloudStore(owner,chat,Test);
            var dispatcher=DispatcherQueue;
            opening=Task.Run(()=>DriveLink.Connect(ExplorerIntegration.Root,PreferencesDirectory,profile,chat,title,store,
                _=>dispatcher.TryEnqueue(()=>
                {
                    if(_client==owner && !_stopping) Notify("Не удалось скачать файл. Проверьте сеть и доступ к исходному сообщению.",InfoBarSeverity.Warning);
                })));
            _catalogs.Add(chat,opening);
        }
        try
        {
            var folder=await opening;
            if(files==null || _stopping || owner!=_client || _catalogs.GetValueOrDefault(chat)!=opening ||
                !_automation.CatalogEnabled(profile,chat)) return;
            await Task.Run(async ()=>
            {
                var previous=folder.Count;
                await folder.Refresh(pageFiles:files);
                bool migrated=DriveLink.HideLegacy(ExplorerIntegration.Root,folder,profile,chat,files);
                if(connecting || migrated || previous!=folder.Count) ExplorerIntegration.RefreshFolder(folder.Root);
                if(migrated) ExplorerIntegration.RefreshFolder(ExplorerIntegration.Root);
            });
        }
        catch(Exception)
        {
            if(owner!=_client || _stopping) return;
            if(opening.IsFaulted && _catalogs.GetValueOrDefault(chat)==opening) _catalogs.Remove(chat);
            if(!_linkError) Notify(CatalogError,InfoBarSeverity.Warning);
            _linkError=true;
        }
    }

    private static async Task StopCatalog(Task<CloudFolder> opening)
    {
        CloudFolder folder;
        try { folder=await opening; }
        catch { return; } // Failed before a provider was connected.
        await folder.StopAsync();
    }

    private async void OpenDriveFolder(object sender, RoutedEventArgs args) => await Run("Открыть папку NoTFS",async ()=>
    {
        if (App.Preview || App.Smoke) return;
        RepairExplorer();
        if(_explorer?.Sidebar!=true && (!await ConfigureExplorer() || _explorer?.Sidebar!=true)) return;
        await RefreshExplorerFolders(force:true);
        if(DestinationActive) await IndexFiles(_destination,_files.ToArray());
        var root=await Windows.Storage.StorageFolder.GetFolderFromPathAsync(ExplorerIntegration.Root);
        if(!await Windows.System.Launcher.LaunchFolderAsync(root)) throw new IOException();
    });

    private async Task FollowLink(string path)
    {
        var link = DriveLink.Read(ExplorerIntegration.Root,path);
        if (link == new DriveLink("",0,0)) return;
        if (_session == null || !link.Allowed(_session.Account,Test))
            throw new InvalidOperationException("Ссылка относится к другому аккаунту или сети.");
        if(link.Chat<0 && !Client.DirectoryLoaded) await WarmDirectory(Client);
        var target = _targets.FirstOrDefault(t=>t.Allowed && link.Chat == t.Id)
            ?? throw new InvalidOperationException(AccessChanged);
        if (target.Id != _destination.Id)
        {

            await SwitchChatAsync(target);
        }
        else
        {
            Search.Text = "";
            await LoadPage(false,"");
        }
        if (link.Message == 0) return;
        var file = await Client.LocateAsync(target.Id,link.Message);
        _files.RemoveAll(f=>f.Id==file.Id);
        _files.Insert(0,file);
        _backupsOnly=file.IsBackup;
        Filter();
        Files.SelectedItem = Files.Items.OfType<DriveFile>().FirstOrDefault(f=>f.Id==file.Id);
        if(Files.SelectedItem!=null) Files.ScrollIntoView(Files.SelectedItem);
        Files.Focus(FocusState.Programmatic);
    }

    private void BackupClick(object sender, RoutedEventArgs args)=>BackupMenu(_destination,_folder).ShowAt(BackupButton);

    private MenuFlyout BackupMenu(Target target,string? source)
    {
        var menu=new MenuFlyout();
        if(source!=null && target.CanWrite)
        {
            var name=DriveClient.Display(Path.GetFileName(Path.TrimEndingDirectorySeparator(source)),36);
            AddMenu(menu,WithName("Резервная копия",name),
                ()=>Run("Резервная копия",()=>CreateBackup(source,connected:target)),!_transfers.Active,hint:source);
        }
        AddMenu(menu,"Выбрать папку…",()=>Run("Резервная копия",async ()=>
        {
            if(await PickFolderAsync(source:true) is {} path) await CreateBackup(path);
        }));
        AddMenu(menu,DatabaseTitle,()=>Run(DatabaseTitle,CreateDatabaseBackup));
        AddMenu(menu,ShadowTitle,()=>Run(ShadowTitle,async ()=>
        {
            if(await PickFolderAsync(source:true) is {} path) await CreateBackup(path,true);
        }));
        AddMenu(menu,FoldersTitle,ManageSchedules);
        return menu;
    }
}
