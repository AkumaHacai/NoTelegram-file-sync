using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    // This editor changes one connection. Only older timed connections have
    // a synchronization calendar. A new calendar belongs to the full backup.
    private sealed class FolderEditor
    {
        internal readonly ContentDialog Dialog;
        internal readonly CheckBox Resume,Live;
        internal readonly CheckBox? Receive;
        internal readonly ScheduleEditor? Legacy;
        internal readonly Button Configure,Disable;
        internal Func<Task>? Next;
        internal bool ReceiveSaved=>Receive?.IsChecked==true;

        internal FolderEditor(MainWindow owner,ScheduleItem item)
        {
            var panel=new StackPanel{Spacing=10};
            panel.Children.Add(Note(owner.ChatIdentity(item.Target),true));
            panel.Children.Add(PathText(item.Source));
            var prior=item.Sync;
            long id=item.Target.Id;
            bool paused=owner.Paused(item);
            bool receive=prior?.ReceiveSaved??owner._connections.GetValueOrDefault(id).ReceiveSaved;
            if(paused) panel.Children.Add(Note(owner.PauseReason(item),true));
            Live=new CheckBox{Content=Note(T("Сохранять версии при изменениях")),IsChecked=prior?.Calendar==null};
            if(prior?.Calendar is {} calendar)
            {
                panel.Children.Add(Live);
                Legacy=new ScheduleEditor(false,true,calendar);
                panel.Children.Add(Legacy.Panel);
            }
            else panel.Children.Add(Note(SyncFrequency(),true));
            Resume=new CheckBox{Content=Note(T(ResumeFolder)),IsChecked=prior!=null};
            if(owner._syncStore!=null || App.Smoke || App.Preview) panel.Children.Add(Resume);
            Receive=ReceiveOption(panel,id,receive,item.Source);
            var backup=owner.AttachedBackup(item);
            var backupItem=backup==null?null:new ScheduleItem(backup.Target,backup.Source,Backup:backup);
            panel.Children.Add(new Border{Height=1,Background=(Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"],
                Margin=new Thickness(0,4,0,4)});
            Configure=new Button{Content=Note(T(backup==null?SetBackup:"Изменить")),HorizontalAlignment=HorizontalAlignment.Stretch};
            Disable=new Button{Content=Note(T(DisableBackup)),HorizontalAlignment=HorizontalAlignment.Stretch};
            if(backupItem!=null)
            {
                panel.Children.Add(Note(owner.FolderStatus(backupItem),true));
                panel.Children.Add(Note(owner.Paused(backupItem) ? owner.PauseReason(backupItem) : owner.DueText(backup!.DueAt)));
                panel.Children.Add(ControlPair(Configure,Disable));
            }
            else panel.Children.Add(Configure);
            Dialog=owner.FolderDialog(FolderSettingsTitle,panel,paused?"Возобновить":"Применить");
            if(!paused) Dialog.SecondaryButtonText=T(ReviewFilesTitle);
            Configure.Click+=(_,_)=>
            {
                Next=backupItem==null ? ()=>owner.CreateBackup(item.Source,connected:item.Target,timed:true) : ()=>owner.EditSchedule(backupItem);
                Dialog.Hide();
            };
            Disable.Click+=(_,_)=>{Next=()=>owner.DeleteSchedule(backupItem!);Dialog.Hide();};

            void Refresh()
            {
                bool live=Live.IsChecked==true;
                if(Legacy!=null) Legacy.Panel.Visibility=VisibleIf(!live);
                Resume.Visibility=VisibleIf(live);
                Dialog.IsPrimaryButtonEnabled=live || Legacy?.Ready==true;
                bool dirty=live!=(prior?.Calendar==null) || (live && Resume.IsChecked!=(prior!=null)) ||
                    (!live && Legacy?.Calendar!=prior?.Calendar) || receive!=ReceiveSaved;
                Dialog.IsSecondaryButtonEnabled=!dirty;
                Configure.IsEnabled=!dirty && (backup!=null || !paused && owner._ruleStore!=null && item.Target.CanWrite);
                Disable.IsEnabled=!dirty;
            }
            if(Legacy!=null) Legacy.Changed+=Refresh;
            foreach(var option in new[]{Live,Resume,Receive}.OfType<CheckBox>())
            {
                option.Checked+=(_,_)=>Refresh();
                option.Unchecked+=(_,_)=>Refresh();
            }
            Refresh();
        }
    }

    private async Task EditFolder(ScheduleItem item)
    {
        if(MassPaused(item.Target.Id)) { await ReviewMassEdit(item); return; }
        var editor=new FolderEditor(this,item);
        var action=await editor.Dialog.ShowAsync();
        if(_transfers.Active) throw new InvalidOperationException("Дождитесь окончания операции.");
        long id=item.Target.Id;
        if(_syncRules.GetValueOrDefault(id)!=item.Sync) throw new InvalidOperationException(ReviewSchedule);
        if(editor.Next!=null) { await editor.Next(); return; }
        if(action==ContentDialogResult.Secondary) { await Reconcile(item.Target,item.Source,edit:true); return; }
        if(action!=ContentDialogResult.Primary) return;
        bool paused=Paused(item);
        if(paused && item.Sync is {} saved)
        {
            if(id<0) await WarmDirectory(Client);
            await RestoreScheduledFolder(saved);
            // Other settings cannot stand in for approving an old pause.
            if(MassPaused(id)) { await ReviewMassEdit(new(item.Target,item.Source,_syncRules.GetValueOrDefault(id))); return; }
        }
        try
        {
            if(_folders.GetValueOrDefault(id)!=item.Source || !_connections.TryGetValue(id,out var connection))
                throw new InvalidOperationException(ReviewSchedule);
            using var pin=CloudNative.LockRoot(item.Source);
            if(CloudNative.RootIdentity(pin)!=connection.Identity) throw new InvalidOperationException(ReviewSchedule);
            if(editor.ReceiveSaved) FolderSafety.Require(item.Source);
            if(editor.Live.IsChecked==true)
            {
                if(editor.Resume.IsChecked==true)
                {
                    var next=SyncRule.Live(item.Target,item.Source,connection.Identity,connection.Rules,
                        item.Sync?.ApprovedState??"known",editor.ReceiveSaved);
                    if(item.Sync==null || !item.Sync.OnChange || item.Sync.ReceiveSaved!=editor.ReceiveSaved)
                        await SaveSyncRule(id,next);
                }
                else
                {
                    if(item.Sync!=null) await SaveSyncRule(id,null);
                    if(editor.ReceiveSaved!=connection.ReceiveSaved)
                        await SetSavedDirection(item.Source,connection.Identity,editor.ReceiveSaved);
                }
                AttachWaits(item.Target,item.Source,null);
            }
            else if(item.Sync is {Calendar:not null} timed && editor.Legacy?.Calendar is {Valid:true} calendar)
            {
                if(timed.Calendar!=calendar || timed.ReceiveSaved!=editor.ReceiveSaved)
                    await SaveSyncRule(id,timed with {Calendar=calendar,ReceiveSaved=editor.ReceiveSaved,
                        Due=timed.Calendar==calendar ? timed.Due : calendar.Next(DateTimeOffset.UtcNow)});
            }
            else throw new InvalidOperationException(ReviewSchedule);
        }
        catch
        {
            if(paused) DisconnectSync(id);
            throw;
        }
        UpdateSyncTimer(catchUp:true);
        UpdateScheduleClock();
        UpdateAccount();
    }
}
