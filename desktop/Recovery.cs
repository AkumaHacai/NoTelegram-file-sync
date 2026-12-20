using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using StorageFolder=Windows.Storage.StorageFolder;
using Launcher=Windows.System.Launcher;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private readonly Dictionary<string,RecoveryTree> _trees=[];
    private string TreeAutoStart=>Path.Combine(PreferencesDirectory,Test?"trees-test.active":"trees.active");
    private const string TreeHint="Файлы скачаются при открытии. Правки в этой копии останутся на ПК.";
    private const string TreeTitle="Восстановить папки";

    private async Task StopProviders()
    {
        _stopping=true;
        _scheduleClock?.Stop();
        _history=null;
        _syncStore=null;
        _syncRules.Clear();
        _pausedSyncReasons.Clear();
        _pausedBackups.Clear();
        _ruleStore=null;
        _rules.Clear();
        if(_writingWaits!=null) await _writingWaits;
        _waitJournal=null;
        _unmounted.Clear();
        var catalogs=_catalogs.Values.ToArray();
        _catalogs.Clear();
        var trees=_trees.Values.ToArray();
        _trees.Clear();
        var spaces=_spaces.Values.ToArray();
        _spaces.Clear();
        ResetCloudView();
        await Task.WhenAll(trees.Select(t=>t.StopAsync()).Concat(spaces.Select(s=>s.StopAsync())).Concat(catalogs.Select(StopCatalog)));
    }

    private ContentDialog RestrictedFilesDialog(long chat,long? author,string[] paths,bool download=false)
    {
        var body=new StackPanel{Spacing=10};
        body.Children.Add(Note($"ID {chat}"+(author is {} id?"\n"+T("Автор {0}",id):"")));
        body.Children.Add(Note(download ? T("Файл можно сохранить. NoTFS не будет его запускать.") :
            T("Программы, скрипты или файлы настроек ({0}). Они могут изменить работу Windows или других приложений.",paths.Length),true));
        var list=new ListView {ItemsSource=paths,MaxHeight=150,SelectionMode=ListViewSelectionMode.None,FlowDirection=FlowDirection.LeftToRight};
        ScrollViewer.SetHorizontalScrollMode(list,ScrollMode.Enabled);
        ScrollViewer.SetHorizontalScrollBarVisibility(list,ScrollBarVisibility.Auto);
        body.Children.Add(list);
        body.Children.Add(Note(T(download ? "Открывайте файл только в том случае, если доверяете источнику." :
            "Восстановите их только при доверии к источнику. Остальные файлы будут доступны в любом случае.")));
        var warning=download ? FolderDialog("Скачать файл?",body,"Скачать без запуска") :
            FolderDialog("Восстановить эти файлы?",body,"Восстановить");
        warning.CloseButtonText=T(download?"Отмена":"Пропустить");
        warning.DefaultButton=ContentDialogButton.Close;
        return warning;
    }

    private async Task<RecoveryTree?> MountTree(TreePlan plan,bool resume,CancellationToken cancel=default)
    {
        var profile=Profile;
        var scope=plan.Scope(profile);
        var restricted=plan.Files.Where(f=>f.Restricted).Select(f=>f.Tree!).ToArray();
        bool allowRestricted=false;
        if(restricted.Length>0)
        {
            var warning=RestrictedFilesDialog(plan.Chat,plan.Author,restricted);
            allowRestricted=await warning.ShowAsync()==ContentDialogResult.Primary;
            cancel.ThrowIfCancellationRequested();
        }
        int selectedCount=allowRestricted ? plan.Files.Length : plan.Files.Length-restricted.Length;
        if(_trees.TryGetValue(scope,out var existing))
        {
            if(existing.Plan.Files.Length==selectedCount)
            {
                await Task.Run(existing.Repair);
                return existing;
            }
            _trees.Remove(scope);
            await existing.StopAsync();
            resume=true;
        }
        if(selectedCount==0) return null;
        var client=Client;
        bool test=Test;
        var queue=DispatcherQueue;
        var tree=await Task.Run(()=>new RecoveryTree(ExplorerIntegration.Root,PreferencesDirectory,profile,plan,
            (chat,file,consume,token)=>client.ReadTreeFile(chat,file,consume,token,test,allowRestricted),
            _=>queue.TryEnqueue(()=>
            {
                if(_trees.ContainsKey(scope)) Notify("Не удалось скачать файл. Проверьте сеть и доступ к исходному сообщению.",InfoBarSeverity.Warning);
            }),resume,allowRestricted));
        _trees.Add(scope,tree);
        File.WriteAllText(TreeAutoStart,"1");
        return tree;
    }

    private async Task ResumeTrees()
    {
        if(App.Smoke || App.Preview || !Directory.Exists(PreferencesDirectory)) return;
        var profile=Profile;
        foreach(string index in Directory.EnumerateFiles(PreferencesDirectory,$"tree-{profile}-*.json"))
        {
            try
            {
                var plan=await Task.Run(()=>RecoveryTree.Load(index,profile));
                if(!Directory.Exists(Path.Combine(ExplorerIntegration.Root,"Recovery",plan.FolderName(profile)))) continue;
                await MountTree(plan,true);
            }
            catch { Notify("Не все папки подключены. Повторите восстановление из Telegram.",InfoBarSeverity.Warning); }
        }
    }

    private static async Task BrowseTree(RecoveryTree tree)
    {
        if(!await Launcher.LaunchFolderAsync(await StorageFolder.GetFolderFromPathAsync(tree.Root))) throw new IOException();
    }

    private void ShowTrees(object sender,RoutedEventArgs args)
    {
        if(_busy || _session==null || App.Smoke || App.Preview) return;
        var menu=new MenuFlyout();
        var target=_destination;
        var title=target.Id==0 ? T("Избранное") : DriveClient.Display(target.Title,32);
        AddMenu(menu,T("Найти папки в «{0}»…",title),
            ()=>Run(TreeTitle,()=>DiscoverTrees(target)),hint:T("Посмотреть доступные папки перед восстановлением"));
        AddMenu(menu,"Выбрать другой чат…",()=>Run(TreeTitle,async ()=>
        {
            var groups=(await Client.RecoveryGroups()).Where(t=>t.Allowed && t.Id<0).ToArray();
            if(groups.Length==0) throw new InvalidOperationException("Чаты не найдены");
            Progress.Visibility=Visibility.Collapsed;
            var search=new TextBox{PlaceholderText=T("Поиск групп и каналов")};
            var picker=new ListView{Height=190,SelectionMode=ListViewSelectionMode.Single};
            var empty=Note(T("Чаты не найдены"));
            var body=new StackPanel{Spacing=10};
            body.Children.Add(Note(T("Выберите чат для чтения. Отправка файлов не включится.")));
            body.Children.Add(search);
            body.Children.Add(picker);
            body.Children.Add(empty);
            var dialog=FolderDialog(TreeTitle,body,"Найти папки");
            Target[] matches=[];
            void FilterGroups()
            {
                string query=search.Text.Trim();
                matches=groups.Where(t=>t.Title.Contains(query,StringComparison.OrdinalIgnoreCase) ||
                    t.Id.ToString(System.Globalization.CultureInfo.InvariantCulture).Contains(query,StringComparison.Ordinal)).ToArray();
                picker.SelectedIndex=-1;
                dialog.IsPrimaryButtonEnabled=false;
                var duplicates=matches.GroupBy(t=>t.Title,StringComparer.OrdinalIgnoreCase)
                    .Where(g=>g.Count()>1).Select(g=>g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
                picker.ItemsSource=matches.Select(t=>DriveClient.Display(t.Title,48)+(duplicates.Contains(t.Title)?$" (ID {t.Id})":"")).ToArray();
                empty.Visibility=VisibleIf(matches.Length==0);
                picker.Visibility=VisibleIf(matches.Length>0);
            }
            search.TextChanged+=(_,_)=>FilterGroups();
            picker.SelectionChanged+=(_,_)=>dialog.IsPrimaryButtonEnabled=picker.SelectedIndex>=0;
            FilterGroups();
            if(await dialog.ShowAsync()!=ContentDialogResult.Primary || picker.SelectedIndex<0) return;
            var selected=matches[picker.SelectedIndex];
            Progress.Visibility=Visibility.Visible;
            await DiscoverTrees(selected);
        }),hint:T("Выберите чат для чтения. Отправка файлов не включится."));
        if(_trees.Count!=0) menu.Items.Add(new MenuFlyoutSeparator());
        foreach(var tree in _trees.Values)
        {
            var name=tree.Plan.Files[0].Tree!.Split('/')[0];
            var date=DateTimeOffset.FromUnixTimeSeconds(tree.Plan.Files.Max(f=>f.Date)).ToLocalTime().ToString("dd.MM HH:mm");
            var roots=tree.Plan.Files.Select(f=>f.Tree!.Split('/')[0]).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var action=roots.Length==1 ? T("Открыть «{0}»",DriveClient.Display(name,26)) : T("Открыть копию");
            AddMenu(menu,$"{action} ({date})",()=>Run(TreeTitle,()=>BrowseTree(tree)),
                hint:DriveClient.Display(string.Join(", ",roots.Take(4)),90)+"\n"+T("Автор {0}",tree.Plan.Author)+"\n"+T(TreeHint));
        }
        menu.ShowAt(TreeButton);
    }

    private Task DiscoverTrees(Target target)
    {
        Schedule(target,T(TreeTitle),job=>RecoverTree(target,job));
        return Task.CompletedTask;
    }

    private async Task RecoverTree(Target target,TransferJob job)
    {
        var plans=(await Client.ReadTrees(target.Id,n=>job.Report(T("Найдено версий {0}",n))))
            .OrderByDescending(p=>p.Author==_session!.Account).ThenBy(p=>p.Author).ToArray();
        if(plans.Length==0)
        {
            Notify("В доступной истории нет папок NoTFS. Для архивов откройте «Резервные копии».",InfoBarSeverity.Informational);
            return;
        }
        await WaitForDialog(job.Token);
        var body=new StackPanel{Spacing=10};
        body.Children.Add(Note(TargetLabel(target),true));
        var author=new ComboBox{HorizontalAlignment=HorizontalAlignment.Stretch,
            ItemsSource=plans.Select(p=>p.Author==_session!.Account?T("Мои папки"):T("Автор {0}",p.Author)).ToArray(),SelectedIndex=0};
        body.Children.Add(author);
        var summary=Note("",true);
        var roots=Note("");
        var destination=PathText("");
        body.Children.Add(summary);
        body.Children.Add(roots);
        body.Children.Add(destination);
        body.Children.Add(Note(T(TreeHint)));
        var all=new CheckBox{Content=T("Скачать всё на этот ПК")};
        body.Children.Add(all);
        void Preview()
        {
            if(author.SelectedIndex<0) return;
            var items=plans[author.SelectedIndex].Files;
            destination.Text=Path.Combine(ExplorerIntegration.Root,"Recovery",plans[author.SelectedIndex].FolderName(Profile));
            var dirs=items.Select(i=>i.Tree!.Split('/')[0]).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            summary.Text=T("Файлов {0} ({1})",items.Length,DriveFile.Bytes(items.Sum(i=>i.Size)));
            roots.Text=string.Join("\n",dirs.Take(5).Select(dir=>"📁  "+DriveClient.Display(dir,48)))+(dirs.Length>5?"\n…":"");
            all.IsChecked=false;
        }
        author.SelectionChanged+=(_,_)=>Preview();
        Preview();
        var dialog=FolderDialog(TreeTitle,body,"Восстановить");
        if(await dialog.ShowAsync()!=ContentDialogResult.Primary) throw new OperationCanceledException();
        job.Token.ThrowIfCancellationRequested();
        var tree=await MountTree(plans[author.SelectedIndex],false,job.Token);
        if(tree==null) throw new OperationCanceledException();
        if(all.IsChecked==true)
        {
            var progress=new Progress<int>(n=>job.Report(T("Скачано {0} из {1}",n,tree.Plan.Files.Length),100d*n/tree.Plan.Files.Length));
            await Task.Run(()=>tree.DownloadAll(progress));
        }
        await BrowseTree(tree);
        Notify(T("Восстановлено файлов {0}",tree.Plan.Files.Length));
    }
}
