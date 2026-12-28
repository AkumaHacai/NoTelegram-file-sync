using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private const string ExplorerTitle="Проводник Windows";
    private const string ExplorerSidebarOption="Показывать NoTFS в боковой панели";
    private const string MenuOption="Добавить команды NoTFS в контекстное меню";
    private const string ChatOption="Показывать мои документы из групп и каналов";
    private const string ShortcutWarning="Не удалось обновить ярлыки папок. Откройте настройки Проводника и нажмите «Применить».";
    private ExplorerOptions? _explorer;
    private ExplorerSource[]? _lastSources;
    private Task _shortcutWork=Task.CompletedTask;
    private bool _explorerReady;
    private bool _explorerError;
    private bool _shortcutsError;

    private void WatchExplorer()
    {
        if(App.Smoke || App.Preview) return;
        RepairExplorer();
        var timer=DispatcherQueue.CreateTimer();
        timer.Interval=TimeSpan.FromMinutes(1);
        timer.Tick+=(_,_) =>
        {
            if(!_explorerReady || _busy || _stopping || !_shortcutWork.IsCompleted ||
               _explorer is not ({Sidebar:true} or {Menu:true}) && !_explorerError) return;
            RepairExplorer();
            if(!_explorerError) _=RefreshExplorerFolders(force:true);
        };
        timer.Start();
        Closed+=(_,_)=>timer.Stop();
    }

    private void RepairExplorer()
    {
        if(App.Smoke || App.Preview) return;
        try
        {
            _explorer=ExplorerIntegration.Repair(label=>T(label));
            _explorerError=false;
        }
        catch
        {
            if(!_explorerError) Notify("Не удалось восстановить интеграцию с Проводником. Проверьте настройки NoTFS.",InfoBarSeverity.Warning);
            _explorerError=true;
        }
    }

    private ContentDialog ExplorerDialog(ExplorerOptions settings,bool otherCopy,CheckBox sidebar,CheckBox commands,CheckBox chats)
    {
        var panel=new StackPanel{Spacing=8};
        void Toggle(CheckBox check,string label,bool value)
        {
            check.Content=Note(T(label));
            check.IsChecked=value;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(check,T(label));
            panel.Children.Add(check);
        }
        Toggle(sidebar,ExplorerSidebarOption,settings.Sidebar);
        panel.Children.Add(Note(T("В папке NoTFS появятся ярлыки подключённых папок. Исходные файлы останутся на месте.")));
        Toggle(chats,ChatOption,settings.Catalogs);
        chats.IsEnabled=sidebar.IsChecked==true;
        sidebar.Checked+=(_,_)=>chats.IsEnabled=true;
        sidebar.Unchecked+=(_,_)=>chats.IsEnabled=false;
        panel.Children.Add(Note(T("При открытии документа из Telegram NoTFS скачает его целиком. «Избранное» настраивается отдельно в разделе «Работа с файлами».")));
        Toggle(commands,MenuOption,settings.Menu);
        panel.Children.Add(Note(T("В Windows 11 нажмите «Показать дополнительные параметры» и выберите NoTFS.")));
        if(otherCopy)
        {
            panel.Children.Add(Note(T("Проводник связан с другой копией NoTFS. После применения настроек команды будет открывать эта версия."),true));
            panel.Children.Add(PathText(AppContext.BaseDirectory));
        }
        return FolderDialog(ExplorerTitle,panel,"Применить");
    }

    private Task OpenExplorerSettings()=>Run(ExplorerTitle,async ()=>
    {
        if(await ConfigureExplorer() && _session!=null && DestinationActive)
            await IndexFiles(_destination,_files.ToArray());
    });

    private async Task<bool> ConfigureExplorer()
    {
        if(App.Smoke || App.Preview) return false;
        Progress.Visibility=Visibility.Collapsed;
        var sidebar=new CheckBox();
        var menu=new CheckBox();
        var chats=new CheckBox();
        var initial=ExplorerIntegration.Options??new ExplorerOptions(true,true,false);
        if(await ExplorerDialog(initial,ExplorerIntegration.OtherCopy,sidebar,menu,chats).ShowAsync()!=ContentDialogResult.Primary)
            return false;
        var choice=new ExplorerOptions(sidebar.IsChecked==true,menu.IsChecked==true,sidebar.IsChecked==true && chats.IsChecked==true);
        Progress.Visibility=Visibility.Visible;
        ExplorerIntegration.Apply(choice,label=>T(label));
        _explorer=choice;
        _explorerError=false;
        _shortcutsError=false;
        foreach(var chat in _catalogs.Keys.Where(id=>!choice.Sidebar || id!=0 && !choice.Catalogs).ToArray())
        {
            if(_catalogs.Remove(chat,out var opening)) await StopCatalog(opening);
        }
        await RefreshExplorerFolders(force:true,clear:!choice.Sidebar);
        if(!_shortcutsError) Notify("Настройки Проводника сохранены.");
        return true;
    }

    private IEnumerable<ExplorerSource> ConnectedSources()
    {
        foreach(var (id,path) in _folders)
            if(_connections.TryGetValue(id,out var source)) yield return new(path,source.Identity);
        foreach(var rule in _syncRules.Values)
            if(!_folders.ContainsKey(rule.Target.Id)) yield return new(rule.Source,rule.Identity);
        foreach(var rule in _rules)
            if(rule.Recurring && rule.Database==null) yield return new(rule.Source,rule.Identity);
        foreach(var folder in _spaces.Values) yield return new(folder.Root,folder.RootId);
        foreach(var b in _pendingSpaces.Values)
            if(b.Selected && b.Identity!=null) yield return new(b.Root,b.Identity);
        foreach(var tree in _trees.Values) yield return new(tree.Root);
    }

    // Enable the node for the first binding or an explicit Saved Messages
    // catalog request. Never override an earlier opt-out or enable the menu.
    private Task RefreshExplorerFolders(bool force=false,bool clear=false)
    {
        if(App.Smoke || App.Preview || !clear && (!_explorerReady || _stopping || _session==null)) return _shortcutWork;
        var sources=clear?[]:ConnectedSources().Distinct().OrderBy(item=>item.Path,StringComparer.OrdinalIgnoreCase).ToArray();
        if(!clear && _explorer==null && !_explorerError &&
            (sources.Length>0 || _automation.CatalogEnabled(Profile,0)))
        {
            try
            {
                _explorer=ExplorerIntegration.Options;
                if(_explorer==null)
                {
                    ExplorerIntegration.Apply(ExplorerOptions.FoldersOnly,label=>T(label));
                    _explorer=ExplorerOptions.FoldersOnly;
                }
            }
            catch
            {
                _explorerError=true;
                Notify(ShortcutWarning,InfoBarSeverity.Warning);
                return _shortcutWork;
            }
        }
        if(!clear && _explorer?.Sidebar!=true || !force && _lastSources!=null && _lastSources.SequenceEqual(sources))
            return _shortcutWork;
        _lastSources=sources;
        return _shortcutWork=Publish(_shortcutWork);

        async Task Publish(Task previous)
        {
            await previous;
            if(_lastSources!=sources) return;
            try
            {
                var root=ExplorerIntegration.Root;
                await Task.Run(()=>ExplorerFolders.Update(root,sources,ExplorerIntegration.RefreshFolder));
                _shortcutsError=false;
            }
            catch
            {
                if(_lastSources==sources && !_shortcutsError)
                {
                    _shortcutsError=true;
                    Notify(ShortcutWarning,InfoBarSeverity.Warning);
                }
            }
        }
    }
}
