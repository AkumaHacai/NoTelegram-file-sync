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

    private static Grid ControlPair(FrameworkElement first,FrameworkElement second)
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

    private const string FoldersTitle="Мои папки";
    private const string FolderSettingsTitle="Настройки папки";
    private const string ResumeFolder="Подключать при входе в NoTFS";
    private const string SetBackup="Настроить полную копию";
    private const string DisableBackup="Отключить расписание";

    private BackupRule? AttachedBackup(ScheduleItem item)
    {
        if(item.Backup!=null) return null;
        string? identity=item.Sync?.Identity??_connections.GetValueOrDefault(item.Target.Id).Identity;
        return identity==null ? null : _rules.Find(r=>r.Covers(item.Target,item.Source,identity));
    }

    // Only the presentation is grouped. Each job keeps its own history,
    // revision, retry policy and consent, including stand-alone older backups.
    private ScheduleItem[] FolderRows()
    {
        var items=Schedules().ToArray();
        var grouped=items.Select(AttachedBackup).OfType<BackupRule>().Select(b=>b.Id).ToHashSet();
        return items.Where(i=>i.Backup==null || !grouped.Contains(i.Backup.Id))
            .OrderBy(i=>i.Source,StringComparer.OrdinalIgnoreCase).ThenBy(i=>i.Target.Title).ToArray();
    }

    private HashSet<string> FolderHistory(ScheduleItem item)
    {
        var keys=new HashSet<string>(StringComparer.Ordinal);
        if(Binding(item) is {} binding) keys.Add(binding.Key);
        if(AttachedBackup(item) is {} full) keys.Add(JobBinding.Backup(full.Target,full.Source,full).Key);
        return keys;
    }

    private static string BackupFrequency(BackupRule backup)=>backup.Calendar is {} cal ? CalendarLabel(cal) :
        backup.Hours==0 ? T("Повторить") : T("Каждые {0} ч",backup.Hours);

    private string BackupStatus(BackupRule backup)=>T("Полная копия ({0})",
        _pausedBackups.Contains(backup.Id)?T("Приостановлено"):BackupFrequency(backup));

    private string FolderStatus(ScheduleItem item)
    {
        if(item.Backup is {} backup) return BackupStatus(backup);
        string live=item.Sync?.Calendar is {} cal ? T("Синхронизация ({0})",CalendarLabel(cal)) : SyncFrequency();
        if(MassPaused(item.Target.Id)) live=T("Приостановлено");
        if(AttachedBackup(item) is not {} full) return live;
        return live+"\n"+BackupStatus(full);
    }

    private StackPanel ScheduleRow(ScheduleItem item)
    {
        var row=new StackPanel{Spacing=3,Margin=new Thickness(0,6,0,6)};
        row.Children.Add(Note(ChatIdentity(item.Target),true));
        var path=PathText(item.Source);
        path.IsTextSelectionEnabled=false;
        row.Children.Add(path);
        row.Children.Add(Note(FolderStatus(item)));
        if(Paused(item)) row.Children.Add(Note(PauseReason(item),true));
        else if(Binding(item) is {} binding && _history?.Last(binding.Key) is {} last)
        {
            if(last.RetryAt is {} retry && (item.Due==null || retry<item.Due))
                row.Children.Add(Note(RetryLabel(retry)));
            else if(last.Reason!=JobReason.None) row.Children.Add(Note(ReasonText(last.Reason)));
        }
        return row;
    }

    private Task ManageSchedules()=>Run(FoldersTitle,async ()=>
    {
        Progress.Visibility=Visibility.Collapsed;
        var items=FolderRows();
        var panel=new StackPanel{Spacing=10};
        var list=new ListView{MaxHeight=280,SelectionMode=ListViewSelectionMode.Single};
        AutomationProperties.SetName(list,T(FoldersTitle));
        foreach(var item in items) list.Items.Add(ScheduleRow(item));
        if(items.Length>0) panel.Children.Add(list);
        else panel.Children.Add(Note(T("Нажмите «+» рядом с чатами, чтобы добавить папку.")));
        var history=new Button{Content=T(JobHistoryTitle),HorizontalAlignment=HorizontalAlignment.Stretch};
        panel.Children.Add(history);
        if(_history is {Ready:false}) panel.Children.Add(Note(T(JobHistory.Unavailable),true));
        if(_transfers.Active) panel.Children.Add(Note(T("Дождитесь окончания операции.")));
        if(_syncStore==null && !App.Preview) panel.Children.Add(Note(T(SyncRuleError)));
        if(_syncStore is {Skipped:>0} store) panel.Children.Add(Note(T(SkippedRules,store.Skipped)));
        if(_ruleStore==null && !App.Preview) panel.Children.Add(Note(T(RuleError)));
        var dialog=FolderDialog(FoldersTitle,panel,items.Length==0?"":"Изменить");
        dialog.CloseButtonText=T("Закрыть");
        dialog.IsPrimaryButtonEnabled=false;
        bool showHistory=false;
        history.Click+=(_,_)=>{showHistory=true;dialog.Hide();};
        list.SelectionChanged+=(_,_)=>
        {
            var item=list.SelectedIndex>=0 ? items[list.SelectedIndex] : null;
            dialog.PrimaryButtonText=T(item is {Backup:null} && MassPaused(item.Target.Id)?ReviewMassTitle:"Изменить");
            dialog.IsPrimaryButtonEnabled=!_transfers.Active && item!=null && (item.Backup?.Recurring??true);
            dialog.SecondaryButtonText=item==null?"":T(item.Backup==null?"Остановить":"Удалить");
            dialog.IsSecondaryButtonEnabled=!_transfers.Active && item!=null;
        };
        if(items.Length==1) list.SelectedIndex=0;
        var action=await dialog.ShowAsync();
        if(showHistory)
        {
            await ShowJobHistory(list.SelectedIndex<0 ? null : FolderHistory(items[list.SelectedIndex]));
            return;
        }
        if(_transfers.Active || list.SelectedIndex<0) return;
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
        if(item.Backup is not {} backup) { await EditFolder(item); return; }
        var panel=ScheduleDetails(item);
        var editor=new ScheduleEditor(true,true,backup.Calendar,backup.Hours);
        panel.Children.Add(editor.Panel);
        panel.Children.Add(Note(T("Ключ ({0})",ModeText(backup.Mode))));
        if(Binding(item) is {} binding && _history?.Last(binding.Key) is {Retryable:true})
            panel.Children.Add(Note(T("Если изменить расписание, повторы прошлого запуска прекратятся.")));
        panel.Children.Add(Note(T(CalendarNote)));
        var dialog=FolderDialog("Расписание копий",panel,"Применить");
        if(backup.Recurring && backup.Database==null) dialog.SecondaryButtonText=T(ReviewFilesTitle);
        dialog.IsPrimaryButtonEnabled=editor.Ready;
        editor.Changed+=()=>dialog.IsPrimaryButtonEnabled=editor.Ready;
        var action=await dialog.ShowAsync();
        if(_transfers.Active) throw new InvalidOperationException("Дождитесь окончания операции.");
        if(action==ContentDialogResult.Secondary) { await ReviewBackupFiles(item,backup); return; }
        if(action!=ContentDialogResult.Primary || !editor.Ready) return;
        if(!backup.Recurring || !_rules.Contains(backup)) throw new InvalidOperationException(RuleError);
        var updated=backup.WithSchedule(editor.Hours,editor.Calendar);
        if(updated==backup)
        {
            if(_pausedBackups.Contains(backup.Id))
            {
                await SaveRule(backup.Id,backup);
                Notify(NextLabel(backup.DueAt));
            }
            return;
        }
        // Only a committed change supersedes a pending retry.
        var next=updated.Next(DateTimeOffset.UtcNow)! with {Revision=Guid.NewGuid()};
        await SaveRule(backup.Id,next);
        await RetireRetry(Binding(item));
        Notify(NextLabel(next.DueAt));
    }

    private async Task DeleteSchedule(ScheduleItem item)
    {
        if(_transfers.Active) throw new InvalidOperationException("Дождитесь окончания операции.");
        Progress.Visibility=Visibility.Collapsed;
        var panel=ScheduleDetails(item);
        panel.Children.Add(Note(T(item.Backup==null ?
            "Синхронизация остановится. Файлы останутся на компьютере и в чате." :
            "Созданные копии останутся в чате. Сохраните ключ или пароль для восстановления.")));
        if(AttachedBackup(item)!=null) panel.Children.Add(Note(T("Полные копии по расписанию продолжатся."),true));
        var dialog=item.Backup==null ? FolderDialog("Остановить синхронизацию?",panel,"Остановить") :
            item.Backup.Recurring ? FolderDialog("Отключить расписание?",panel,DisableBackup) :
            FolderDialog("Удалить задание?",panel,"Удалить задание");
        dialog.DefaultButton=ContentDialogButton.Close;
        if(await dialog.ShowAsync()!=ContentDialogResult.Primary) return;
        if(_transfers.Active) throw new InvalidOperationException("Дождитесь окончания операции.");
        if(item.Backup is {} backup)
        {
            await SaveRule(backup.Id,null);
            await RetireRetry(Binding(item));
        }
        else if(_syncRules.GetValueOrDefault(item.Target.Id)!=item.Sync) throw new InvalidOperationException(ReviewSchedule);
        else if(item.Sync!=null) await RemoveScheduledSync(item.Target.Id);
        else if(_folders.GetValueOrDefault(item.Target.Id)==item.Source)
        {
            await RetireRetry(Binding(item));
            DisconnectSync(item.Target.Id);
            UpdateAccount();
            Filter();
            Notify("Синхронизация остановлена.");
        }
    }
}
