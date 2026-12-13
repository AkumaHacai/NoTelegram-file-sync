using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Text.Json;
using Windows.Storage;
using Windows.System;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private readonly HashSet<long> _used = [];
    private bool _linkError;
    private string Profile => DriveLink.Scope(_session!.Account,Test);
    private string HistoryFile => Path.Combine(PreferencesDirectory,$"pinned-{Profile}.json");

    private IReadOnlyList<Target> UsedTargets() => _targets
        .Where(t => t.Id == 0 || _used.Contains(t.Id) || t.Id == _destination.Id).ToList();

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
        if(_busy || sender is not FrameworkElement {DataContext:TargetOption choice} row || choice.Target.Id>=0) return;
        e.Handled=true;
        var id=choice.Target.Id;
        var menu=new MenuFlyout();
        AddMenu(menu,"Скрыть чат",async ()=>
        {
            if(_destination.Id==id)
            {
                if(_folder!=null || _space!=null)
                {
                    Notify("Сначала отключите синхронизацию или экономию места.",InfoBarSeverity.Warning);
                    return;
                }
                await ChangeTargetAsync(Saved);
                if(_destination.Id==id) return;
            }
            _used.Remove(id);
            SaveHistory();
            RebuildSidebar();
            Notify("Чат скрыт. Вернуть его можно через «+».",InfoBarSeverity.Informational);
        });
        if(e.TryGetPosition(row,out var point)) menu.ShowAt(row,new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions{Position=point});
        else menu.ShowAt(row);
    }

    private async Task IndexFiles(Target target, IReadOnlyList<DriveFile> files)
    {
        if (_session == null || App.Preview || App.Smoke || !target.Allowed || !ExplorerIntegration.Installed) return;
        string scope = Profile;
        string title = target.Id == 0 ? T("Избранное") : target.Title;
        string open = T("Все файлы в TFS");
        try
        {
            await Task.Run(()=>DriveLink.Publish(ExplorerIntegration.Root,scope,target,title,open,files));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (!_linkError) Notify("Не удалось обновить ярлыки Проводника.",InfoBarSeverity.Warning);
            _linkError = true;
        }
    }

    private async void OpenDriveFolder(object sender, RoutedEventArgs args) => await Run("Открыть папку TFS",async ()=>
    {
        if (App.Preview || App.Smoke) return;
        if (_space is {} cloud)
        {
            await OpenSpace(cloud);
            return;
        }
        if (!ExplorerIntegration.Installed)
        {
            Progress.Visibility = Visibility.Collapsed;
            var panel = new StackPanel();
            panel.Children.Add(Note(T("В Проводнике появятся меню TFS и ярлыки с названиями чатов и файлов.")));
            var dialog = FolderDialog("Добавить в Проводник",panel,"Добавить в Проводник");
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            ExplorerIntegration.Set(true,T("Синхронизировать с NoTFS"),T("Синхронизировать с NoTFS"));
            UpdateSettings();
        }
        foreach(var target in UsedTargets())
            await IndexFiles(target, target.Id == _destination.Id ? _files.ToArray() : []);
        if (!await Launcher.LaunchFolderAsync(await StorageFolder.GetFolderFromPathAsync(ExplorerIntegration.Root)))
            throw new IOException();
    });

    private async Task FollowLink(string path)
    {
        var link = DriveLink.Read(ExplorerIntegration.Root,path);
        if (link == new DriveLink("",0,0)) return;
        if (_session == null || !link.Allowed(_session.Account,Test))
            throw new InvalidOperationException("Ссылка относится к другому аккаунту или сети.");
        var target = _targets.FirstOrDefault(t=>t.Allowed && link.Chat == t.Id)
            ?? throw new InvalidOperationException(AccessChanged);
        if (target.Id != _destination.Id)
        {
            if (_folder != null) throw new InvalidOperationException("Сначала остановите синхронизацию текущей папки.");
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

    private async void BackupClick(object sender, RoutedEventArgs args) =>
        await Run("Резервная копия",()=>ChooseFolderAsync(backup:true));
}
