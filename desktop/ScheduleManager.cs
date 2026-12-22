using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private sealed record ScheduleItem(Target Target,string Source,SyncRule? Sync=null,BackupRule? Backup=null)
    {
        internal DateTimeOffset? Due=>Sync?.DueAt??Backup?.DueAt;
    }

    private static Grid CommandPair(Button first,Button second)
    {
        var grid=new Grid{ColumnSpacing=8};
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        Grid.SetColumn(second,1);
        grid.Children.Add(first);
        grid.Children.Add(second);
        return grid;
    }

    private IEnumerable<ScheduleItem> Schedules()
    {
        foreach(var rule in _rules) yield return new(rule.Target,rule.Source,Backup:rule);
        foreach(var rule in _syncRules.Values)
            yield return new(_targets.Find(t=>t.Id==rule.Target.Id)??rule.Target,rule.Source,rule);
        foreach(var (id,path) in _folders)
            if(!_syncRules.ContainsKey(id) && _targets.Find(t=>t.Id==id) is {} target)
                yield return new(target,path);
    }

    private StackPanel ScheduleRow(ScheduleItem item)
    {
        var row=new StackPanel{Spacing=3,Margin=new Thickness(0,6,0,6)};
        var backup=item.Backup;
        var kind=T(backup==null?"Синхронизация":"Резервная копия");
        row.Children.Add(Note($"{kind}   {ChatIdentity(item.Target)}",true));
        var path=PathText(item.Source);
        path.IsTextSelectionEnabled=false;
        row.Children.Add(path);
        var calendar=item.Sync?.Calendar??backup?.Calendar;
        var when=calendar!=null ? CalendarLabel(calendar) : backup==null ? SyncFrequency() :
            backup.Hours==0 ? T("Повторить") : T("Каждые {0} ч",backup.Hours);
        bool paused=Paused(item);
        if(backup!=null) when+="   "+T("Ключ ({0})",ModeText(backup.Mode));
        else when+="   "+SyncDirection(item.Sync?.ReceiveSaved??_connections.GetValueOrDefault(item.Target.Id).ReceiveSaved);
        row.Children.Add(Note(when));
        if(paused) row.Children.Add(Note(PauseReason(item),true));
        else if(NextCheck(item) is {} due) row.Children.Add(Note(DueText(due)));
        if(Binding(item) is {} binding && _history?.Last(binding.Key) is {} last)
        {
            row.Children.Add(Note(LastResult(last),true));
            if(last.Reason!=JobReason.None && (!paused || PauseReason(item)!=ReasonText(last.Reason)))
                row.Children.Add(Note(ReasonText(last.Reason)));
            if(!paused && last.RetryAt is {} retry && (item.Due==null || retry<item.Due))
                row.Children.Add(Note(RetryLabel(retry)));
        }
        return row;
    }

    private Task ManageSchedules()=>Run(ScheduleTitle,async ()=>
    {
        Progress.Visibility=Visibility.Collapsed;
        var items=Schedules().OrderBy(item=>item.Due??DateTimeOffset.MaxValue).ToArray();
        var panel=new StackPanel{Spacing=10};
        var addSync=new Button{Content=Note(T("Добавить синхронизацию")),HorizontalAlignment=HorizontalAlignment.Stretch,
            IsEnabled=_syncStore!=null && !_transfers.Active};
        var addBackup=new Button{Content=Note(T("Добавить копию")),HorizontalAlignment=HorizontalAlignment.Stretch,
            IsEnabled=_ruleStore!=null && !_transfers.Active};
        panel.Children.Add(CommandPair(addSync,addBackup));
        var history=new Button{Content=Note(T(JobHistoryTitle)),HorizontalAlignment=HorizontalAlignment.Stretch};
        panel.Children.Add(history);
        if(_history is {Ready:false}) panel.Children.Add(Note(T(JobHistory.Unavailable),true));
        if(_transfers.Active) panel.Children.Add(Note(T("Дождитесь окончания операции.")));
        if(_syncStore==null && !App.Preview) panel.Children.Add(Note(T(SyncRuleError)));
        if(_ruleStore==null && !App.Preview) panel.Children.Add(Note(T(RuleError)));
        var list=new ListView{MaxHeight=230,SelectionMode=ListViewSelectionMode.Single};
        AutomationProperties.SetName(list,T(ScheduleTitle));
        foreach(var item in items) list.Items.Add(ScheduleRow(item));
        if(items.Length>0) panel.Children.Add(list);
        else panel.Children.Add(Note(T("Заданий пока нет. Выберите папку, чат и время запуска."),true));
        panel.Children.Add(Note(T(CalendarNote)));
        var dialog=FolderDialog(ScheduleTitle,panel,items.Length==0?"":"Изменить");
        dialog.SecondaryButtonText=items.Length==0?"":T("Удалить");
        dialog.CloseButtonText=T("Закрыть");
        dialog.IsPrimaryButtonEnabled=dialog.IsSecondaryButtonEnabled=false;
        bool? createBackup=null;
        bool showHistory=false;
        history.Click+=(_,_)=>{showHistory=true;dialog.Hide();};
        addSync.Click+=(_,_)=>{ createBackup=false; dialog.Hide(); };
        addBackup.Click+=(_,_)=>{ createBackup=true; dialog.Hide(); };
        list.SelectionChanged+=(_,_)=>
        {
            var item=list.SelectedIndex>=0 ? items[list.SelectedIndex] : null;
            dialog.IsPrimaryButtonEnabled=!_transfers.Active && item!=null &&
                (item.Backup?.Recurring??(_syncStore!=null));
            dialog.IsSecondaryButtonEnabled=!_transfers.Active && item?.Due!=null;
        };
        var action=await dialog.ShowAsync();
        if(showHistory)
        {
            string? filter=list.SelectedIndex>=0?Binding(items[list.SelectedIndex])?.Key:null;
            await ShowJobHistory(filter);
            return;
        }
        if(_transfers.Active) return;
        if(createBackup is {} backup)
        {
            if(await PickFolderAsync(source:true) is not {} path) return;
            if(backup) await CreateBackup(path,startScheduled:true);
            else await ConfirmFolder(path,direct:true,startScheduled:true);
            return;
        }
        if(list.SelectedIndex<0) return;
        var selected=items[list.SelectedIndex];
        if(action==ContentDialogResult.Primary) await EditSchedule(selected);
        else if(action==ContentDialogResult.Secondary) await DeleteSchedule(selected);
    });

    private StackPanel ScheduleDetails(ScheduleItem item)
    {
        var panel=new StackPanel{Spacing=10};
        panel.Children.Add(Note(Destination(item.Target),true));
        panel.Children.Add(PathText(item.Source));
        return panel;
    }

    private async Task ReviewBackupFiles(ScheduleItem item,BackupRule rule)
    {
        if(!rule.Recurring || rule.Database!=null || !_rules.Contains(rule)) throw new InvalidOperationException(RuleError);
        FolderSafety.RequireSource(item.Source);
        using var root=CloudNative.LockRoot(item.Source);
        if(CloudNative.RootIdentity(root)!=rule.Identity || CloudRoots().Any(path=>Overlap(path,item.Source)))
            throw new InvalidOperationException(ReviewSchedule);
        Client.ApproveSource(item.Source,rule.Identity,item.Target.Id,SelectionMode.Backup);
        var review=await ReviewSelection(item.Source,item.Target,rule.Rules,true,active:true,force:true);
        if(review==null) return;
        if(_transfers.Active || !_rules.Contains(rule)) throw new InvalidOperationException(ReviewSchedule);
        if(review.Rules!=rule.Rules)
        {
            var next=rule with {Rules=review.Rules,Attempts=0,Waiting=null,Revision=Guid.NewGuid()};
            await SaveRule(rule.Id,next);
            await RetireRetry(Binding(item));
        }
        await CommitSelection(review);
        Notify("Выбор файлов сохранён.",InfoBarSeverity.Success,TargetLabel(item.Target));
    }

    private async Task EditSchedule(ScheduleItem item)
    {
        if(_transfers.Active) throw new InvalidOperationException("Дождитесь окончания операции.");
        Progress.Visibility=Visibility.Collapsed;
        var panel=ScheduleDetails(item);
        var backup=item.Backup;
        var receive=backup==null ? ReceiveOption(panel,item.Target.Id,
            item.Sync?.ReceiveSaved??_connections.GetValueOrDefault(item.Target.Id).ReceiveSaved,item.Source) : null;
        var editor=new ScheduleEditor(backup!=null,true,item.Sync?.Calendar??backup?.Calendar,backup?.Hours??0);
        panel.Children.Add(editor.Panel);
        if(backup==null) panel.Children.Add(Note(T(item.Target.Id==0 ? SyncResumeNote : CalendarSyncNote)));
        else panel.Children.Add(Note(T("Ключ ({0})",ModeText(backup.Mode))));
        if(Binding(item) is {} binding && _history?.Last(binding.Key) is {Retryable:true})
            panel.Children.Add(Note(T("Если изменить расписание, повторы прошлого запуска прекратятся.")));
        panel.Children.Add(Note(T(CalendarNote)));
        var dialog=FolderDialog(backup==null?"Синхронизация папки":"Расписание копий",panel,"Применить");
        bool reviewable=backup==null?_folders.GetValueOrDefault(item.Target.Id)==item.Source:
            backup.Recurring && backup.Database==null;
        if(reviewable) dialog.SecondaryButtonText=T(ReviewFilesTitle);
        dialog.IsPrimaryButtonEnabled=editor.Ready;
        editor.Changed+=()=>dialog.IsPrimaryButtonEnabled=editor.Ready;
        var action=await dialog.ShowAsync();
        if(action==ContentDialogResult.Secondary && reviewable)
        {
            if(_transfers.Active) throw new InvalidOperationException("Дождитесь окончания операции.");
            if(backup!=null) await ReviewBackupFiles(item,backup);
            else await Reconcile(item.Target,item.Source,edit:true);
            return;
        }
        if(action!=ContentDialogResult.Primary || !editor.Ready) return;
        if(_transfers.Active) throw new InvalidOperationException("Дождитесь окончания операции.");
        var now=DateTimeOffset.UtcNow;
        if(backup!=null)
        {
            if(!backup.Recurring || !_rules.Contains(backup)) throw new InvalidOperationException(RuleError);
            var updated=backup.WithSchedule(editor.Hours,editor.Calendar);
            if(updated==backup)
            {
                // A failed schedule write pauses the rule. Resuming the same
                // schedule must not erase the still-valid pending delivery.
                if(_pausedBackups.Contains(backup.Id))
                {
                    await SaveRule(backup.Id,backup);
                    Notify(NextLabel(backup.DueAt));
                }
                return;
            }
            // Commit the new binding first. A failed write must leave the
            // previous receipt usable, even if the app stops between writes.
            var next=updated.Next(now)! with {Revision=Guid.NewGuid()};
            await SaveRule(backup.Id,next);
            await RetireRetry(Binding(item));
            Notify(NextLabel(next.DueAt));
            return;
        }
        var id=item.Target.Id;
        if(editor.Calendar is not {} calendar || _syncRules.GetValueOrDefault(id)!=item.Sync)
            throw new InvalidOperationException(SyncRuleError);
        bool paused=!_folders.ContainsKey(id);
        bool receiveSaved=receive?.IsChecked==true;
        if(!paused && item.Sync?.Calendar==calendar && item.Sync.ReceiveSaved==receiveSaved) return;
        if(paused && item.Sync is {} saved)
        {
            if(id<0) await WarmDirectory(Client);
            await RestoreScheduledFolder(saved);
        }
        try
        {
            if(_folders.GetValueOrDefault(id)!=item.Source || !_connections.TryGetValue(id,out var connection))
                throw new InvalidOperationException(ReviewSchedule);
            using var pin=CloudNative.LockRoot(item.Source);
            if(CloudNative.RootIdentity(pin)!=connection.Identity) throw new InvalidOperationException(ReviewSchedule);
            var due=!paused && item.Sync?.Calendar==calendar ? item.Sync.Due : calendar.Next(now);
            var next=new SyncRule(item.Target,item.Source,connection.Identity,connection.Rules,calendar,
                due,item.Sync?.ApprovedState??"known") {ReceiveSaved=receiveSaved};
            await SaveSyncRule(id,next);
            Notify(NextLabel(next.DueAt));
        }
        catch
        {
            if(paused) DisconnectSync(id);
            throw;
        }
        UpdateSyncTimer();
        UpdateAccount();
    }

    private async Task DeleteSchedule(ScheduleItem item)
    {
        if(_transfers.Active) throw new InvalidOperationException("Дождитесь окончания операции.");
        Progress.Visibility=Visibility.Collapsed;
        var panel=ScheduleDetails(item);
        panel.Children.Add(Note(T(item.Backup==null ?
            "Синхронизация остановится. Файлы останутся на компьютере и в чате." :
            "Созданные копии останутся в чате. Сохраните ключ или пароль для восстановления.")));
        var dialog=FolderDialog("Удалить задание?",panel,"Удалить задание");
        dialog.DefaultButton=ContentDialogButton.Close;
        if(await dialog.ShowAsync()!=ContentDialogResult.Primary) return;
        if(_transfers.Active) throw new InvalidOperationException("Дождитесь окончания операции.");
        if(item.Backup is {} backup)
        {
            await SaveRule(backup.Id,null);
            await RetireRetry(Binding(item));
        }
        else if(item.Sync!=null) await RemoveScheduledSync(item.Target.Id);
    }
}
