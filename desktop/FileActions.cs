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
        enabled.Click+=(_,_)=>interval.IsEnabled=enabled.IsChecked==true;
        panel.Children.Add(enabled);
        panel.Children.Add(interval);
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

    private Task OpenFileSettings()=>Run("Работа с файлами…",async ()=>
    {
        Progress.Visibility=Visibility.Collapsed;
        var folder=_space;
        var chat=_destination.Id;
        var panel=new StackPanel {Spacing=8};
        var busy=new ComboBox {Header=T("Если файл занят другой программой"),HorizontalAlignment=HorizontalAlignment.Stretch,
            ItemsSource=new[]{T("Спрашивать для каждого файла"),T("Повторить один раз"),T("Пропустить"),T("Дождаться освобождения")},
            SelectedIndex=(int)_automation.Busy};
        panel.Children.Add(busy);
        var section=new ComboBox {HorizontalAlignment=HorizontalAlignment.Stretch,Header=T("Настройки"),
            ItemsSource=new[]{T("Синхронизация папок"),T("Экономия места"),T("Резервная копия")},
            SelectedIndex=folder!=null ? 1 : _backupsOnly ? 2 : 0};
        panel.Children.Add(section);
        var syncPanel=new StackPanel{Spacing=8};
        var sync=Minutes(syncPanel,"Проверять изменения по таймеру",_automation.SyncMinutes,1);
        syncPanel.Children.Add(Note(T("Настройка действует для обычной синхронизации, пока открыто приложение.")));
        var cloudPanel=new StackPanel{Spacing=8};
        ComboBox? free=null;
        if(folder!=null)
        {
            cloudPanel.Children.Add(PathText(folder.Root));
            free=Minutes(cloudPanel,"Освобождать место в этой папке по таймеру",folder.FreeMinutes,15);
            cloudPanel.Children.Add(Note(T("TFS повторно скачает файлы для сверки. Открытые, изменённые и закреплённые файлы останутся на ПК.")));
        }
        else cloudPanel.Children.Add(Note(T("Чтобы настроить таймер освобождения места, выберите чат с подключённой облачной папкой.")));
        var backupPanel=new StackPanel{Spacing=8};
        var sqlite=new CheckBox {Content=Note(T("Создавать снимки открытых баз SQLite в режиме WAL")),IsChecked=_automation.LiveSqlite};
        backupPanel.Children.Add(sqlite);
        backupPanel.Children.Add(Note(T("Для каждой базы нужен временный файл на ПК. В архив попадут только подтверждённые изменения.")));
        var options=new ContentControl{HorizontalContentAlignment=HorizontalAlignment.Stretch};
        panel.Children.Add(options);
        void ShowSection()=>options.Content=section.SelectedIndex switch {1=>cloudPanel,2=>backupPanel,_=>syncPanel};
        section.SelectionChanged+=(_,_)=>ShowSection();
        ShowSection();
        if(await FolderDialog("Работа с файлами",panel,"Применить").ShowAsync()!=ContentDialogResult.Primary) return;
        if(folder!=null && free!=null && folder.FreeMinutes!=SelectedMinutes(free))
        {
            if(_spaces.GetValueOrDefault(chat)!=folder) throw new InvalidOperationException(AccessChanged);
            int minutes=SelectedMinutes(free);
            await SettingsStore.Folders(Test).Put(new(Profile,chat,folder.Root,folder.SelectedFolder,FreeMinutes:minutes));
            folder.SetFreeInterval(minutes);
            ForgetBusy(chat,freeOnly:true);
        }
        SaveAutomation(new(SelectedMinutes(sync),(BusyAction)busy.SelectedIndex,sqlite.IsChecked==true));
        UpdateAccount();
    });

    private sealed record PendingFile(Target Target,string Root,string Name,CloudFolder? Folder,CloudFolder.Entry? Eviction,CloudFolder.Schedule? Timer=null);
    private readonly Dictionary<PendingFile,BusyAction> _pendingFiles=[];
    private DispatcherQueueTimer? _pendingTimer;

    private void ForgetBusy(long chat,bool freeOnly=false)
    {
        foreach(var file in _pendingFiles.Keys.Where(p=>p.Target.Id==chat && (!freeOnly || p.Timer!=null)).ToArray())
            _pendingFiles.Remove(file);
    }

    private bool StillConnected(PendingFile file)=>file.Folder==null ?
        _folders.GetValueOrDefault(file.Target.Id)==file.Root : _spaces.GetValueOrDefault(file.Target.Id)==file.Folder;

    private void ReportBusy(Target target,string root,string name,CloudFolder? folder,CloudFolder.Entry? eviction,CloudFolder.Schedule? schedule=null)
    {
        var item=new PendingFile(target,root,name,folder,eviction,schedule);
        if(_automation.Busy==BusyAction.Skip || !StillConnected(item) || !name.Split('/').All(TreePlan.SafeSegment)
            || !_pendingFiles.TryAdd(item,_automation.Busy)) return;
        if(_pendingTimer==null)
        {
            _pendingTimer=DispatcherQueue.CreateTimer();
            _pendingTimer.Interval=TimeSpan.FromSeconds(3);
            _pendingTimer.IsRepeating=false;
            _pendingTimer.Tick+=CheckPendingFiles;
        }
        if(!_pendingTimer.IsRunning) _pendingTimer.Start();
    }

    private ContentDialog BusyDialog(PendingFile file,CheckBox remember)
    {
        var panel=new StackPanel {Spacing=10};
        panel.Children.Add(Note(TargetLabel(file.Target),true));
        panel.Children.Add(PathText(Path.Combine(file.Root,file.Name.Replace('/','\\'))));
        panel.Children.Add(Note(T(file.Eviction==null ?
            "Закройте файл и нажмите «Повторить». Если выбрать «Ждать», TFS отправит файл после закрытия." :
            "Файл остался на ПК. Если выбрать «Ждать», TFS проверит копию в Telegram и освободит место после закрытия файла.")));
        panel.Children.Add(Note(T("Остальные файлы обрабатываются независимо. Пропущенный файл проверим при следующем запуске операции.")));
        remember.Content=T("Запомнить мой выбор");
        panel.Children.Add(remember);
        var dialog=FolderDialog("Файл занят другой программой",panel,"Повторить");
        dialog.SecondaryButtonText=T("Ждать");
        dialog.CloseButtonText=T("Пропустить");
        return dialog;
    }

    private async Task AskBusy(PendingFile file)
    {
        Progress.Visibility=Visibility.Collapsed;
        var remember=new CheckBox();
        var dialog=BusyDialog(file,remember);
        bool skipped=false;
        dialog.CloseButtonClick+=(_,_)=>skipped=true;
        var answer=await dialog.ShowAsync();
        if(!_pendingFiles.ContainsKey(file)) return;
        var choice=answer switch {ContentDialogResult.Primary=>BusyAction.Retry,
            ContentDialogResult.Secondary=>BusyAction.Wait,_=>BusyAction.Skip};
        _pendingFiles[file]=choice;
        if(remember.IsChecked==true && (answer!=ContentDialogResult.None || skipped))
            SaveAutomation(_automation with {Busy=choice});
    }

    // Waiting for an editor must not occupy the Telegram queue or keep a file open.
    private async void CheckPendingFiles(DispatcherQueueTimer timer,object args)
    {
        if(_checkingFiles) return;
        _checkingFiles=true;
        try
        {
            if(_busy || _stopping || _transfers.Active) return;
            var pending=_pendingFiles.Keys.ToArray();
            var locked=await Task.Run(()=>pending.Where(item=>CloudNative.InUse(
                Path.Combine(item.Root,item.Name),item.Folder!=null)).ToHashSet());
            var ready=new List<PendingFile>();
            foreach(var item in pending)
            {
                if(!_pendingFiles.TryGetValue(item,out var choice)) continue;
                if(!StillConnected(item)) { _pendingFiles.Remove(item); continue; }
                if(choice==BusyAction.Ask)
                {
                    choice=_automation.Busy;
                    if(choice==BusyAction.Ask && !locked.Contains(item)) choice=BusyAction.Wait;
                    if(choice==BusyAction.Ask)
                    {
                        if(_busy || _transfers.Active) continue;
                        await Run("Файл занят другой программой",()=>AskBusy(item));
                        if(!_pendingFiles.TryGetValue(item,out choice)) continue;
                    }
                    else _pendingFiles[item]=choice;
                }
                if(locked.Contains(item) && choice!=BusyAction.Retry && !(choice==BusyAction.Skip && _automation.Busy==BusyAction.Skip)) continue;
                if(choice==BusyAction.Skip) { _pendingFiles.Remove(item); continue; }
                ready.Add(item);
            }
            foreach(var group in ready.Where(StillConnected).GroupBy(p=>(p.Target.Id,p.Folder,p.Timer,Free:p.Eviction!=null)))
            {
                if(group.Key.Folder==null && _syncJobs.GetValueOrDefault(group.Key.Id) is {Active:true}) continue;
                var batch=group.Take(64).ToArray();
                foreach(var pendingFile in batch)
                {
                    if(locked.Contains(pendingFile) && _automation.Busy==BusyAction.Retry) _pendingFiles[pendingFile]=BusyAction.Skip;
                    else _pendingFiles.Remove(pendingFile);
                }
                var item=batch[0];
                if(item.Folder is not {} folder)
                    QueueSync(item.Target,item.Root,false,batch.Select(p=>p.Name).ToArray());
                else Schedule(item.Target,T(group.Key.Free?"Освободить место":"Синхронизировать сейчас"),async _=>
                {
                    if(!StillConnected(item)) throw new OperationCanceledException();
                    await Task.Run(()=>group.Key.Free ?
                        folder.Scan(true,batch.Select(p=>p.Eviction!).ToArray(),true,item.Timer) : folder.Scan(automatic:true));
                });
            }
        }
        catch(Exception ex) { Notify(ErrorMessage(ex),InfoBarSeverity.Warning); }
        finally
        {
            _checkingFiles=false;
            if(_pendingFiles.Count!=0 && !_stopping) timer.Start();
        }
    }
    private bool _checkingFiles;
}
