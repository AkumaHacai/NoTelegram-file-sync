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
        DeferQuestion();
        _pendingTrees.Clear();
        _resumeRoots.Clear();
        StopWatches();
        _explorerReady=false;
        await _shortcutWork;
        _scheduleClock?.Stop();
        _history=null;
        _syncStore=null;
        _syncRules.Clear();
        _awaitingDirectory.Clear();
        _waitingForAccess.Clear();
        _directoryUnavailable=false;
        PlanRecovery();
        _pausedSyncReasons.Clear();
        _pausedBackups.Clear();
        _awaitingDirectory.Clear();
        _waitingForAccess.Clear();
        PlanRecovery();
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
        var body=new StackPanel{Spacing=12};
        var selected=_targets.Find(t=>t.Id==chat)??_readTopics.GetValueOrDefault(chat);
        var name=selected==null ? CurrentChatLabel(chat) : TargetOption.Caption(selected);
        var header=DialogRow("\uE716",name,author is {} id?T("Автор {0}",id):null);
        ToolTipService.SetToolTip(header,CurrentChatLabel(chat));
        body.Children.Add(header);
        body.Children.Add(Note(T(download ? "Файл можно сохранить. NoTFS не будет его запускать." :
            "Эти файлы могут изменить настройки Windows или других программ."),true));
        var list=new ListView
        {
            ItemsSource=paths.Select(p=>DriveClient.Display(p.Replace('/','\\'),p.Length)).ToArray(),
            ItemTemplate=(DataTemplate)Application.Current.Resources["RestrictedPath"],
            MaxHeight=148,SelectionMode=ListViewSelectionMode.None
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(list,T("Файлы"));
        body.Children.Add(list);
        body.Children.Add(DialogDivider());
        body.Children.Add(SecondaryText(T(download ? "Открывайте файл только в том случае, если доверяете источнику." :
            "Восстанавливайте их, только если доверяете источнику. Остальные файлы можно восстановить без них.")));
        var warning=download ? QuestionDialog("Скачать файл?",body,"Скачать без запуска",372) :
            QuestionDialog("Восстановить эти файлы?",body,"Восстановить",372);
        warning.CloseButtonText=T(download?"Отмена":"Пропустить");
        return warning;
    }

    private WorkJournal<RecoveryMount> RecoveryMounts => new(PreferencesDirectory,Profile,"recovery-mounts");
    private WorkJournal<RecoveryDestination> LastRecovery => new(PreferencesDirectory,Profile,"recovery-last");

    private async Task<bool> ApproveRestricted(TreePlan plan,CancellationToken cancel)
    {
        var restricted=plan.Files.Where(f=>f.Restricted).Select(f=>f.Tree!).ToArray();
        if(restricted.Length==0) return false;
        var warning=RestrictedFilesDialog(plan.Chat,plan.Author,restricted);
        bool approved=await warning.ShowAsync()==ContentDialogResult.Primary;
        cancel.ThrowIfCancellationRequested();
        return approved;
    }

    private void CheckRecoveryPath(RecoveryDestination destination,TreePlan plan,bool online)
    {
        using var guard=destination.Lock();
        var roots=CloudRoots().Concat(_folders.Values).Concat(_syncRules.Values.Select(r=>r.Source)).ToArray();
        if(roots.Any(root=>Inside(root,destination.Folder)) || Inside(SpaceRoot,destination.Folder))
            throw new InvalidOperationException("Выберите место вне синхронизируемой папки.");
        string[] targets=online ? [destination.Root(plan,Profile)] :
            RecoveryFolder.List(plan).Select(f=>Path.Combine(destination.Folder,f.Name)).ToArray();
        var own=online ? _trees.GetValueOrDefault(destination.Scope(plan,Profile))?.Root : null;
        if(targets.Any(path=>Overlap(SpaceRoot,path) ||
            roots.Any(root=>!StringComparer.OrdinalIgnoreCase.Equals(root,own) && Overlap(root,path)) ||
            !online && Directory.Exists(path) && CloudNative.IsCloudPath(path)))
            throw new InvalidOperationException("Выберите место вне синхронизируемой папки.");
    }

    private async Task<RecoveryTree?> MountTree(TreePlan plan,bool resume,CancellationToken cancel=default,
        RecoveryDestination? destination=null,string? existingIdentity=null,bool? approved=null)
    {
        var profile=Profile;
        var scope=destination?.Scope(plan,profile)??plan.Scope(profile);
        bool allowRestricted=approved ?? await ApproveRestricted(plan,cancel);
        int selectedCount=plan.Files.Count(f=>allowRestricted || !f.Restricted);
        if(destination!=null) CheckRecoveryPath(destination,plan,true);
        if(_trees.TryGetValue(scope,out var existing))
        {
            if(existing.Plan.Files.Length==selectedCount)
            {
                await Task.Run(existing.Repair);
                return existing;
            }
            _trees.Remove(scope);
            _=RefreshExplorerFolders();
            await existing.StopAsync();
            resume=true;
        }
        if(selectedCount==0) return null;
        var client=Client;
        var queue=DispatcherQueue;
        var folder=destination?.Folder??Path.Combine(ExplorerIntegration.Root,"Recovery");
        async Task Read(long chat,TreeItem file,Func<string,Task> consume,CancellationToken token)
        {
            using var guard=destination?.Lock();
            await client.ReadTreeFile(chat,file,consume,token,folder,allowRestricted);
        }
        var tree=await Task.Run(()=>new RecoveryTree(ExplorerIntegration.Root,PreferencesDirectory,profile,plan,Read,
            _=>queue.TryEnqueue(()=>
            {
                if(_trees.ContainsKey(scope)) Notify("Не удалось скачать файл. Проверьте сеть и доступ к исходному сообщению.",InfoBarSeverity.Warning);
            }),resume,allowRestricted,destination,existingIdentity));
        try
        {
            if(_stopping || _client!=client) throw new OperationCanceledException();
            if(destination!=null && !resume)
            {
                using var guard=CloudNative.LockRoot(tree.Root);
                var mounts=RecoveryMounts;
                var others=await mounts.Read();
                var current=new RecoveryMount(destination,scope,CloudNative.RootIdentity(guard));
                await mounts.Save([current,..others.Where(m=>m.Scope!=scope)]);
            }
            File.WriteAllText(TreeAutoStart,"1");
            _trees.Add(scope,tree);
            _=RefreshExplorerFolders();
            return tree;
        }
        catch {await tree.StopAsync();throw;}
    }

    private const string MountFailed="Не все папки подключены. Повторите восстановление из Telegram.";
    private sealed record SavedTree(string Index,string Root,string Identity,RecoveryDestination? Destination);
    private readonly Dictionary<string,SavedTree> _pendingTrees=[];

    private async Task ResumeTree(string index,string profile,RecoveryMount? mount=null)
    {
        var destination=mount?.Destination;
        var plan=await Task.Run(()=>RecoveryTree.Load(index,profile,destination));
        if(_stopping || _session==null || profile!=Profile) return;
        var root=destination?.Root(plan,profile)??Path.Combine(ExplorerIntegration.Root,"Recovery",plan.FolderName(profile));
        if(destination==null && !Directory.Exists(root)) return;
        if(!plan.Files.Any(f=>f.Restricted))
        {
            await MountTree(plan,true,destination:destination,existingIdentity:mount?.RootIdentity);
            return;
        }
        // Keep only the address of a validated snapshot. Loading the index
        // checks its name against the full plan, author and destination.
        using var parent=destination?.Lock();
        using var pin=CloudNative.LockRoot(root);
        var identity=CloudNative.RootIdentity(pin);
        if(mount!=null && identity!=mount.RootIdentity) throw new IOException();
        _pendingTrees[Path.GetFileNameWithoutExtension(index)]=new(index,root,identity,destination);
        RefreshTray();
    }

    private static TreePlan ReadSavedTree(SavedTree saved,string profile)
    {
        using var parent=saved.Destination?.Lock();
        using var pin=CloudNative.LockRoot(saved.Root);
        if(CloudNative.RootIdentity(pin)!=saved.Identity) throw new IOException();
        return RecoveryTree.Load(saved.Index,profile,saved.Destination);
    }

    private async Task ResumeRestrictedTrees()
    {
        var owner=_client;
        var profile=Profile;
        foreach(var (scope,saved) in _pendingTrees.ToArray())
        {
            bool Current()=>!_stopping && owner==_client && _session!=null && Profile==profile &&
                _pendingTrees.GetValueOrDefault(scope)==saved;
            if(!Current() || !CanAsk || _transfers.Active) return;
            try
            {
                if(_trees.ContainsKey(scope)) { _pendingTrees.Remove(scope); continue; }
                var plan=await Task.Run(()=>ReadSavedTree(saved,profile));
                if(!Current()) return;
                var paths=plan.Files.Where(f=>f.Restricted).Select(f=>f.Tree!).ToArray();
                var choice=await AskInForeground(RestrictedFilesDialog(plan.Chat,plan.Author,paths));
                if(choice==null || !Current()) return;
                var verified=await Task.Run(()=>ReadSavedTree(saved,profile));
                if(!Current()) return;
                _pendingTrees.Remove(scope);
                if(_trees.ContainsKey(scope)) continue;
                await MountTree(verified,true,destination:saved.Destination,existingIdentity:saved.Identity,
                    approved:choice==ContentDialogResult.Primary);
            }
            catch
            {
                if(_stopping || owner!=_client) return;
                _pendingTrees.Remove(scope);
                Notify(MountFailed,InfoBarSeverity.Warning);
            }
        }
    }

    private async Task ResumeTrees()
    {
        if(App.Smoke || App.Preview || !Directory.Exists(PreferencesDirectory)) return;
        var profile=Profile;
        // The original indices had no destination. Only these belong in Recovery.
        foreach(string index in Directory.EnumerateFiles(PreferencesDirectory,$"tree-{profile}-*.json"))
        {
            try { await ResumeTree(index,profile); }
            catch { Notify(MountFailed,InfoBarSeverity.Warning); }
        }
        RecoveryMount[] saved;
        try { saved=await RecoveryMounts.Read(); }
        catch {Notify(MountFailed,InfoBarSeverity.Warning);return;}
        foreach(var mount in saved)
        {
            try { await ResumeTree(mount.Index(PreferencesDirectory,profile),profile,mount); }
            catch {Notify(MountFailed,InfoBarSeverity.Warning);}
        }
    }

    private static async Task BrowseTree(RecoveryTree tree)
    {
        if(!await Launcher.LaunchFolderAsync(await StorageFolder.GetFolderFromPathAsync(tree.Root))) throw new IOException();
    }

    private const string AddFolderTitle="Добавить папку";
    private const string DownloadFolderTitle="Скачать папку из Telegram";

    private void ShowFolderMenu(object sender,RoutedEventArgs args)
    {
        if(_busy || _session==null || App.Smoke || App.Preview) return;
        FolderMenu(_destination).ShowAt(AddFolderButton);
    }

    private MenuFlyout FolderMenu(Target target)
    {
        var menu=new MenuFlyout();
        var add=MenuCommand(AddFolderTitle,()=>Run(AddFolderTitle,async ()=>
        {
            if(await PickFolderAsync(source:true) is {} path) await ConfirmFolder(path,direct:true);
        }));
        add.Icon=new FontIcon{Glyph="\uE8B7"};
        menu.Items.Add(add);
        var download=new MenuFlyoutSubItem{Text=T(DownloadFolderTitle),FlowDirection=Manager.FlowDirection,
            Icon=new FontIcon{Glyph="\uE896"}};
        menu.Items.Add(download);
        void Choice(string label,Func<Task> action,string? hint=null)=>
            download.Items.Add(MenuCommand(label,action,hint:hint));
        var title=target.Id==0 ? T("Избранное") : target.DisplayName(32);
        Choice(T("Найти папки в «{0}»…",title),
            ()=>Run(TreeTitle,()=>DiscoverTrees(target)),hint:T("Посмотреть доступные папки перед восстановлением"));
        Choice("Выбрать другой чат…",()=>Run(TreeTitle,async ()=>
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
                    t.PhysicalId.ToString(System.Globalization.CultureInfo.InvariantCulture).Contains(query,StringComparison.Ordinal)).ToArray();
                picker.SelectedIndex=-1;
                dialog.IsPrimaryButtonEnabled=false;
                var duplicates=matches.GroupBy(t=>t.Title,StringComparer.OrdinalIgnoreCase)
                    .Where(g=>g.Count()>1).Select(g=>g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
                picker.ItemsSource=matches.Select(t=>DriveClient.Display(t.Title,48)+(duplicates.Contains(t.Title) || t.TopicId>0 ? t.Identity:"")).ToArray();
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
        if(_trees.Count!=0) download.Items.Add(new MenuFlyoutSeparator());
        foreach(var tree in _trees.Values)
        {
            var name=tree.Plan.Files[0].Tree!.Split('/')[0];
            var date=DisplayTime.Short(DateTimeOffset.FromUnixTimeSeconds(tree.Plan.Files.Max(f=>f.Date)));
            var roots=tree.Plan.Files.Select(f=>f.Tree!.Split('/')[0]).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var action=roots.Length==1 ? T("Открыть «{0}»",DriveClient.Display(name,26)) : T("Открыть копию");
            Choice($"{action} ({date})",()=>Run(TreeTitle,()=>BrowseTree(tree)),
                hint:DriveClient.Display(string.Join(", ",roots.Take(4)),90)+"\n"+T("Автор {0}",tree.Plan.Author)+"\n"+T(TreeHint));
        }
        return menu;
    }

    private async Task DiscoverTrees(Target target)
    {
        if(target.WholeForum)
        {
            if(await PickTopic(target,readOnly:true) is not {} selected) return;
            target=selected;
        }
        if(target.TopicId>0) _readTopics[target.Id]=target;
        Schedule(target,T(TreeTitle),job=>RecoverTree(target,job));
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
        RecoveryDestination? last=null;
        try
        {
            last=(await LastRecovery.Read()).SingleOrDefault();
            using var pin=last?.Lock();
        }
        catch {last=null;}
        await WaitForDialog(job.Token);
        var picker=new RecoveryPicker(this,TargetLabel(target),plans,_session!.Account,last);
        if(await picker.Dialog.ShowAsync()!=ContentDialogResult.Primary) throw new OperationCanceledException();
        job.Token.ThrowIfCancellationRequested();
        var (plan,destination,online)=picker.Choice();
        string open;
        string message;
        if(online)
        {
            var tree=await MountTree(plan,false,job.Token,destination);
            if(tree==null) throw new OperationCanceledException();
            open=tree.Root;
            message=T("Доступно по запросу файлов {0}",tree.Plan.Files.Length);
        }
        else
        {
            bool allow=await ApproveRestricted(plan,job.Token);
            if(!allow) plan=plan with {Files=plan.Files.Where(f=>!f.Restricted).ToArray()};
            if(plan.Files.Length==0) throw new OperationCanceledException();
            CheckRecoveryPath(destination,plan,false);
            using var pin=destination.Lock();
            job.Report(T("Проверяем файлы и свободное место…"));
            var result=await Client.CopyTree(plan,destination.Folder,allow,
                n=>job.Report(T("Обработано файлов {0} из {1}",n,plan.Files.Length),100d*n/plan.Files.Length),job.Token);
            open=destination.Folder;
            message=T("Скачано {0}, уже на диске {1}",result.Copied,result.Same);
            if(result.Conflicts>0)
            {
                message+="\n"+T("Оставлены местные версии ({0}). Для другой копии выберите пустую папку.",result.Conflicts)
                    +"\n"+string.Join("\n",result.Examples.Select(p=>DriveClient.Display(p)));
                job.Warning=message;
            }
        }
        try {await LastRecovery.Save([destination]);}
        catch {job.Warning=message+"\n"+T("Не удалось запомнить папку.");}
        if(!_stopping)
        {
            try
            {
                using var guard=destination.Lock();
                if(!await Launcher.LaunchFolderAsync(await StorageFolder.GetFolderFromPathAsync(open)))
                    throw new IOException();
            }
            catch {job.Warning=message+"\n"+T("Откройте папку в Проводнике.")+"\n"+open;}
            Notify(job.Warning??message,job.Warning==null?InfoBarSeverity.Success:InfoBarSeverity.Warning);
        }
    }
}
