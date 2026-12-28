using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.Storage;
using Launcher=Windows.System.Launcher;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private string? _comparisonFolder,_comparisonBase;
    private Comparison? _comparison;
    private readonly Dictionary<string,string> _rowStages=new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<long,string> _cloudState=[];
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _cloudTimer;
    private bool _readingStates;
    private bool _cloudPagingFailed;
    private readonly HashSet<long> _verifiedVersions=[];

    private void ResetComparison()
    {
        _comparisonFolder=_comparisonBase=null;
        _comparison=null;
        _rowStages.Clear();
    }

    // Use the source state, independent of the current UI language.
    private static string StatusIconFor(string state)=>state switch
    {
        "synced" or "На устройстве"=>"\uE930",
        "changed" or "Изменён на ПК"=>"\uE7BA",
        "similar" or "unknown" or "Не подтверждено"=>"\uE9CE",
        "sending" or "Проверка"=>"\uE895",
        "sent"=>"\uE73E",
        "indexed"=>"\uE81C",
        "multipart"=>"\uE8B1",
        "В Telegram"=>"\uE753",
        _=>"\uE770"
    };

    private List<DriveFile> Rows()
    {
        var visible=new List<DriveFile>();
        var remote=DriveFile.Latest(_files).ToDictionary(f=>f.Id);
        var used=new HashSet<long>();
        long localId=0;
        if(_comparison!=null && _comparisonBase!=null)
        {
            foreach(var item in _comparison.Entries.OrderBy(e=>e.Relative,StringComparer.CurrentCultureIgnoreCase))
            {
                string path=Path.GetFullPath(Path.Combine(_comparisonBase,item.Relative));
                if(!Inside(_comparisonBase,path) || !ExplorerIntegration.LocalPath(path)) continue;
                string state=_rowStages.GetValueOrDefault(item.Relative,item.State);
                if(_session!=null && item.Size>_session.Limit && state=="local") state="multipart";
                string text=T(state switch
                {
                    "synced"=>"Синхронизирован","changed"=>"Различаются","similar"=>"Имя и размер",
                    "sending"=>"Отправляется","sent"=>"Отправлен","unknown"=>"Не подтверждено",
                    "indexed"=>"В журнале","multipart"=>"По частям",
                    _=>_next.HasValue || _query.Length>0 ? "Нет в выборке" : "Только на ПК"
                });
                string hint=state switch
                {
                    "multipart"=>T("Файлы больше {0} NoTFS разделит на части и соберёт при скачивании.",DriveFile.Bytes(_session!.Limit)),
                    "indexed"=>T("Есть запись о синхронизации. В загруженном списке чата файла нет."),
                    "similar"=>T("Совпали имя и размер. Содержимое не проверено."),
                    "changed"=>T("Версия в Telegram отличается от копии в выбранной папке."),
                    _=>text
                };
                if(remote.TryGetValue(item.Message,out var doc) && used.Add(doc.Id))
                {
                    visible.Add(doc with{LocalPath=item.State=="changed"?null:path,StatusLabel=text,StatusGlyph=StatusIconFor(state),StatusHint=hint,VerifiedMatch=state=="synced"});
                    if(item.State!="changed") continue;
                }
                visible.Add(new DriveFile(--localId,item.Relative,item.Size,item.Date){LocalPath=path,
                    StatusLabel=state=="changed" ? T("Версия на ПК") : text,StatusHint=hint,
                    StatusGlyph=StatusIconFor(state=="changed" ? "local" : state)});
            }
        }
        foreach(var file in remote.Values)
        {
            if(used.Contains(file.Id)) continue;
            var state=_cloudState.GetValueOrDefault(file.Id,"В Telegram");
            visible.Add(file with {StatusLabel=T(state),StatusHint=T(state),StatusGlyph=StatusIconFor(state)});
        }
        return visible;
    }

    private Task UpdateComparison()=>UpdateComparison(null);

    private async Task UpdateComparison(string[]? paths)
    {
        string? folder=_comparisonFolder;
        if(folder==null) return;
        var chat=_destination.Id;
        if(_comparison==null || _comparisonBase!=folder || _folders.GetValueOrDefault(chat)!=folder) paths=null;
        var result=await Client.CompareAsync(folder,chat,SyncRules(chat),paths);
        if(chat!=_destination.Id || folder!=_comparisonFolder) return;
        if(paths!=null && (_comparison==null || _comparisonBase!=folder)) return;
        _comparison=paths==null ? result : _comparison!.Refresh(paths,result);
        _comparisonBase=folder;
        _rowStages.Clear();
        UpdateAccount();
        Filter(keepPosition:true);
    }

    private void ShowFileProgress(SyncUpdate update)
    {
        _rowStages[update.Relative]=update.Stage;
        Filter(keepPosition:true);
    }

    private void MarkTransfer(string path,string state)
    {
        if(_comparisonBase!=null && Inside(_comparisonBase,path))
            ShowFileProgress(new(Path.GetRelativePath(_comparisonBase,path).Replace('\\','/'),state));
    }

    private async void ChooseLocalFolder(object sender,RoutedEventArgs args)=>await ShowLocalMenu();

    private async Task ShowLocalMenu()
    {
        if(_session==null || _busy) return;
        if(_comparisonFolder is not {} path)
        {
            await Run("Сравнить с ПК",PickComparison);
            return;
        }
        var menu=new MenuFlyout();
        menu.Items.Add(new MenuFlyoutItem{Text=DriveClient.Display(path,56),IsEnabled=false});
        AddMenu(menu,"Открыть папку",()=>Run("Открыть папку",async ()=>
            await Launcher.LaunchFolderAsync(await StorageFolder.GetFolderFromPathAsync(path))));
        if(_folder==null)
        {
            AddMenu(menu,"Сравнить ещё раз",()=>Run("Сравнить с ПК",UpdateComparison),!_destination.WholeForum,
                hint:T("Сравнить с папкой на ПК без отправки файлов"));
            AddMenu(menu,"Начать синхронизацию",()=>Run("Синхронизация папки",()=>ConfirmFolder(path,direct:true)));
            AddMenu(menu,"Выбрать папку…",()=>Run("Сравнить с ПК",PickComparison));
            AddMenu(menu,"Скрыть папку ПК",()=>{ ResetComparison(); UpdateAccount(); Filter(); return Task.CompletedTask; });
        }
        else
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            var item=new ScheduleItem(_destination,path,_syncRules.GetValueOrDefault(_destination.Id));
            foreach(string line in FolderStatus(item).Split('\n'))
                menu.Items.Add(new MenuFlyoutItem{Text=line,IsEnabled=false});
            if(MassPaused(item.Target.Id))
                AddMenu(menu,ReviewMassTitle,()=>Run(ReviewMassTitle,()=>ReviewMassEdit(item)),!_transfers.Active && item.Target.CanWrite);
            else
            {
                AddMenu(menu,FolderSettingsTitle,()=>Run(FolderSettingsTitle,()=>EditSchedule(item)),!_transfers.Active);
                AddMenu(menu,"Проверить и синхронизировать",()=>Run("Проверить изменения",()=>Reconcile(item.Target,path)),item.Target.CanWrite,
                    hint:T("Проверить содержимое всех файлов и отправить изменения"));
            }
            if(item.Target.CanWrite && _pendingFiles.Any(p=>p.Key.Target.Id==item.Target.Id && p.Value.CanSnapshot))
                AddMenu(menu,"Сохранить из снимка Windows…",()=>Run(ShadowTitle,()=>OfferShadow(item.Target,path)));
            AddMenu(menu,"Остановить синхронизацию",()=>Run(FolderSettingsTitle,()=>DeleteSchedule(item)),!_transfers.Active);
        }
        menu.ShowAt(_compact ? CompactMore : LocalFolderButton);
    }

    private async Task PickComparison()
    {
        if(App.Preview || App.Smoke || await PickFolderAsync(source:true) is not {} path) return;
        if(!await ConfirmApplicationSource(path,_destination,SelectionMode.Compare)) return;
        if(!ExplorerIntegration.LocalPath(path) || Overlap(SpaceRoot,path) || CloudRoots().Any(root=>Overlap(root,path)))
            throw new InvalidOperationException("Выберите папку вне TFS Cloud.");
        var previous=_comparisonFolder;
        _comparisonFolder=path;
        try { await UpdateComparison(); }
        catch { _comparisonFolder=previous; throw; }
        _backupsOnly=false;
        Files.SelectedIndex=-1;
        Filter();
        if(_comparison?.Skipped>0)
            Notify(T("Пропущено файлов {0}",_comparison.Skipped),InfoBarSeverity.Informational);
    }

    private Task RevealLocal(DriveFile file)=>Run("Показать в папке",async ()=>
    {
        if(file.LocalPath is not {} path) return;
        var folder=await StorageFolder.GetFolderFromPathAsync(Path.GetDirectoryName(path)!);
        var options=new Windows.System.FolderLauncherOptions();
        options.ItemsToSelect.Add(await StorageFile.GetFileFromPathAsync(path));
        if(!await Launcher.LaunchFolderAsync(folder,options)) throw new IOException();
    });

    private void AddMenu(MenuFlyout menu,string title,Func<Task> action,bool enabled=true,string? hint=null)=>
        menu.Items.Add(MenuCommand(title,action,enabled,hint));

    private MenuFlyoutItem MenuCommand(string title,Func<Task> action,bool enabled=true,string? hint=null)
    {
        var item=new MenuFlyoutItem{Text=T(title),FlowDirection=Manager.FlowDirection,IsEnabled=enabled};
        if(hint!=null) ToolTipService.SetToolTip(item,hint);
        item.Click+=async (_,_)=>{ if(!_busy) await action(); };
        return item;
    }

    private void FileContextRequested(UIElement sender,ContextRequestedEventArgs e)
    {
        if(_busy || sender is not FrameworkElement {DataContext:DriveFile file} row) return;
        e.Handled=true;
        Files.SelectedItem=file;
        var menu=new MenuFlyout();
        if(!file.LocalOnly)
        {
            AddMenu(menu,file.IsBackup?"Восстановить…":"Открыть",()=>Preview(file));
            if(file.HasHistory) AddMenu(menu,"История версий",()=>VersionHistory(file));
            if(_space is {} cloud && _cloudState.GetValueOrDefault(file.Id)=="В Telegram")
                AddMenu(menu,"Вернуть на этот ПК",()=>ReturnFile(cloud,file));
            if(!file.IsBackup) AddMenu(menu,"Скачать",()=>
            {
                if(Selected?.Id==file.Id) Save(row,new RoutedEventArgs());
                return Task.CompletedTask;
            });
        }
        if(file.LocalPath is {} path)
        {
            AddMenu(menu,"Показать в папке",()=>RevealLocal(file));
            if(_session!=null && file.Size>_session.Limit)
                AddMenu(menu,"Начать синхронизацию",()=>Run("Синхронизация папки",()=>ConfirmFolder(_comparisonFolder!,direct:true)),_folder==null);
            else AddMenu(menu,"Синхронизировать с NoTFS",()=>Run("Отправить",async ()=>
                await ConfirmUpload([await StorageFile.GetFileFromPathAsync(path)])),!file.VerifiedMatch);
        }
        else if(!file.IsBackup)
            AddMenu(menu,"Сравнить с ПК",()=>Run("Сравнить с ПК",_comparisonFolder==null?PickComparison:UpdateComparison));
        if(_destination.CanWrite && file.Mine && !file.IsBackup && file.Tree?.Split('/') is [var root,_,..])
        {
            var target=_destination;
            menu.Items.Add(new MenuFlyoutSeparator());
            AddMenu(menu,RemoveTitle,()=>StartRemoval(target,root),!_removing.Contains(target.Id));
        }
        if(e.TryGetPosition(row,out var point)) menu.ShowAt(row,new FlyoutShowOptions{Position=point});
        else menu.ShowAt(row);
    }

    private Task ReturnFile(CloudFolder folder,DriveFile file)
    {
        if(_space!=folder) return Task.CompletedTask;
        var target=_destination;
        Schedule(target,WithName("Вернуть на этот ПК",file.DisplayName),async job=>
        {
            if(_spaces.GetValueOrDefault(target.Id)!=folder) throw new OperationCanceledException();
            await Task.Run(()=>folder.DownloadOne(file.Id,done=>
            {
                job.Report(T("Запись на диск"),100d*done/file.Size);
            }));
            if(_space==folder)
            {
                _cloudState[file.Id]="На устройстве";
                Filter();
            }
            Notify("На устройстве",title:file.DisplayName);
        });
        return Task.CompletedTask;
    }

    private void TrackCloud()
    {
        _cloudPagingFailed=false;
        _cloudTimer=DispatcherQueue.CreateTimer();
        _cloudTimer.Interval=TimeSpan.FromSeconds(3);
        _cloudTimer.Tick+=async (_,_)=>await RefreshCloudStates();
        _cloudTimer.Start();
    }

    private async Task PrimeStates(CloudFolder cloud)
    {
        var ids=_files.Select(f=>f.Id).ToHashSet();
        var states=await Task.Run(()=>cloud.States(ids));
        if(_space==cloud && states!=null) { _cloudState=states; Filter(); }
    }

    private async Task RefreshCloudStates()
    {
        if(_readingStates || _busy || _space is not {} cloud) return;
        _readingStates=true;
        try
        {
            // Fetch only the verified messages. Restarting search here would discard
            // previously loaded pages, and Telegram may not have indexed the edit yet.
            if(_verifiedVersions.Count>0 && _query.Length==0)
            {
                var versions=_verifiedVersions.ToArray();
                _verifiedVersions.Clear();
                try
                {
                    var updates=new List<DriveFile>();
                    var chat=_destination.Id;
                    foreach(long id in versions)
                    {
                        if(_space!=cloud || _query.Length>0) return;
                        if(!_files.Any(f=>f.Id==id)) updates.Add(await Client.LocateAsync(chat,id));
                    }
                    if(_space!=cloud || _query.Length>0) return;
                    _files.InsertRange(0,updates.Where(f=>_files.All(other=>other.Id!=f.Id)).OrderByDescending(f=>f.Id).ToArray());
                    Filter();
                    await IndexFiles(_destination,updates);
                }
                catch(Exception ex) { if(_space==cloud) Notify(ErrorMessage(ex),InfoBarSeverity.Warning); }
                if(_space!=cloud || _busy) return;
            }
            if(cloud.More && !_cloudPagingFailed)
            {
                try { await Task.Run(()=>cloud.Refresh(true)); }
                catch(Exception) when(_space!=cloud) {return;}
                catch(Exception error)
                {
                    _cloudPagingFailed=true;
                    Notify(ErrorMessage(error),InfoBarSeverity.Warning);
                }
                if(_space!=cloud || _busy) return;
            }
            var ids=_files.Select(f=>f.Id).ToHashSet();
            var states=await Task.Run(()=>cloud.States(ids));
            if(_space==cloud && !_busy && states!=null &&
                (_cloudState.Count!=states.Count || states.Any(p=>_cloudState.GetValueOrDefault(p.Key)!=p.Value)))
            {
                _cloudState=states;
                Filter();
            }
        }
        catch(OperationCanceledException) { }
        finally { _readingStates=false; }
    }
}
