using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private const string RemoveTitle="Удалить папку из чата";
    private const string KeepRemaining="Оставить остальные";
    private const string CheckingRemoval="Проверяем историю, версии и права на удаление…";
    private const string StopSpaceBeforeRemoval="Сначала отключите режим облака для этого чата. Сохраните нужные файлы на ПК.";
    private readonly HashSet<long> _removing=[];

    private Task StartRemoval(Target target,string? suggested=null)
    {
        if(_session==null || !target.CanWrite || App.Smoke || App.Preview || _stopping ||
            !_targets.Any(t=>t.SameDestination(target) && t.CanWrite) || !_removing.Add(target.Id))
            return Task.CompletedTask;
        Schedule(target,T(RemoveTitle),async job=>
        {
            try
            {
                RemovalPlan? plan;
                try
                {
                    CheckRemoval(target);
                    job.Report(T(CheckingRemoval));
                    if(target.TopicId>0) target=await Client.VerifyTopic(target,writing:true);
                    plan=await ConfirmRemoval(target,suggested,job);
                }
                catch(Exception ex) when(ex is not OperationCanceledException)
                {
                    Notify(ErrorMessage(ex),InfoBarSeverity.Warning,TargetLabel(target));
                    throw;
                }
                if(plan!=null) await CommitRemoval(target,plan,job);
            }
            finally {_removing.Remove(target.Id);}
        },()=>_removing.Remove(target.Id));
        return Task.CompletedTask;
    }

    private ContentDialog RemovalPicker(Target target,RemovalFolders folders,ListView picker,string? suggested)
    {
        var body=new StackPanel{Spacing=10};
        body.Children.Add(Note(ChatIdentity(target),true));
        body.Children.Add(Note(T(folders.Pending
            ?"Предыдущее удаление прервано. Проверьте оставшиеся сообщения или оставьте их в чате."
            :"Выберите одну из своих папок. Архивы, ключи и сообщения других участников сохранятся.")));
        AutomationProperties.SetName(picker,T(RemoveTitle));
        foreach(string name in folders.Roots)
        {
            var item=new ListViewItem{Tag=name,Content=PathText(name)};
            AutomationProperties.SetName(item,name);
            picker.Items.Add(item);
            if(name==suggested || folders.Pending) picker.SelectedItem=item;
        }
        body.Children.Add(picker);
        var dialog=FolderDialog(RemoveTitle,body,"Проверить папку");
        dialog.IsPrimaryButtonEnabled=picker.SelectedIndex>=0;
        picker.SelectionChanged+=(_,_)=>dialog.IsPrimaryButtonEnabled=picker.SelectedIndex>=0;
        if(folders.Pending) dialog.SecondaryButtonText=T(KeepRemaining);
        return dialog;
    }

    private ContentDialog RemovalConfirmation(Target target,RemovalPlan plan,CheckBox agree)
    {
        var body=new StackPanel{Spacing=10};
        body.Children.Add(Note(Destination(target),true));
        body.Children.Add(PathText(plan.Root));
        body.Children.Add(Note(T("Файлов и пустых папок {0}, версий {1}, частей {2}",plan.Entries,plan.Versions,plan.Parts)));
        if(plan.Examples.Length>0)
        {
            var paths=new StackPanel{Spacing=8};
            foreach(var entry in plan.Examples)
            {
                var item=new StackPanel{Spacing=2};
                item.Children.Add(PathText(entry.Path));
                item.Children.Add(Note(T("Версий {0}",entry.Versions)));
                paths.Children.Add(item);
            }
            body.Children.Add(new Expander{Header=Note(T("Пути в папке ({0} из {1})",plan.Examples.Length,plan.Entries)),
                Content=paths,HorizontalAlignment=HorizontalAlignment.Stretch,HorizontalContentAlignment=HorizontalAlignment.Stretch});
        }
        body.Children.Add(Note(T("Будет удалено сообщений {0}. Объём версий {1}.",
            plan.Versions+plan.Parts,DriveFile.Bytes(plan.Bytes)),true));
        if(plan.Retained>0) body.Children.Add(Note(T("Общие или непроверенные части останутся в чате ({0}).",plan.Retained)));
        body.Children.Add(Note(T(target.Id==0 ?
            "Сообщения исчезнут из «Избранного» на всех устройствах. Отменить удаление нельзя." :
            "Сообщения исчезнут у всех участников чата. Отменить удаление нельзя."),true));
        body.Children.Add(Note(T("Файлы на ПК сохранятся. Файлы, доступные только через Telegram, больше не откроются.")));
        agree.Content=Note(T("Удалить выбранную папку со всеми моими версиями."));
        body.Children.Add(agree);
        var dialog=FolderDialog(RemoveTitle,body,"Удалить");
        dialog.DefaultButton=ContentDialogButton.Close;
        dialog.IsPrimaryButtonEnabled=false;
        agree.Checked+=(_,_)=>dialog.IsPrimaryButtonEnabled=true;
        agree.Unchecked+=(_,_)=>dialog.IsPrimaryButtonEnabled=false;
        return dialog;
    }

    private string? ActiveSource(long chat,string root)
    {
        var path=_folders.GetValueOrDefault(chat) ?? _syncRules.GetValueOrDefault(chat)?.Source;
        return RemovalPlan.SameRoot(path,root) ? path : null;
    }

    private void CheckRemoval(Target target)
    {
        if(_stopping || _session==null || !_targets.Any(t=>t.CanWrite && t.SameDestination(target)))
            throw new InvalidOperationException(AccessChanged);
        if(_spaces.ContainsKey(target.Id) || _pendingSpaces.ContainsKey(target.Id))
            throw new InvalidOperationException(StopSpaceBeforeRemoval);
    }

    private async Task<RemovalPlan?> ConfirmRemoval(Target target,string? suggested,TransferJob job)
    {
        var folders=await Client.RemovalFoldersAsync(target);
        if(folders.Roots.Length==0)
        {
            Notify("В этом чате нет ваших синхронизированных папок.",InfoBarSeverity.Informational);
            return null;
        }
        await WaitForDialog(job.Token);
        var picker=new ListView{MaxHeight=195,SelectionMode=ListViewSelectionMode.Single};
        var choice=await RemovalPicker(target,folders,picker,suggested).ShowAsync();
        job.Token.ThrowIfCancellationRequested();
        if(choice==ContentDialogResult.None || picker.SelectedItem is not ListViewItem{Tag:string root})
            throw new OperationCanceledException();
        if(choice==ContentDialogResult.Secondary && folders.Pending)
        {
            await Client.KeepRemainingAsync(target,root);
            Notify("Оставшиеся сообщения сохранены в чате.",InfoBarSeverity.Informational);
            return null;
        }
        if(choice!=ContentDialogResult.Primary) throw new OperationCanceledException();
        CheckRemoval(target);
        var plan=await Client.RemovalPreviewAsync(target,root);
        await WaitForDialog(job.Token);
        var source=ActiveSource(target.Id,root);
        var schedule=_syncRules.GetValueOrDefault(target.Id);
        if(source!=null)
        {
            var panel=new StackPanel{Spacing=10};
            panel.Children.Add(PathText(source));
            panel.Children.Add(Note(T("NoTFS отключит синхронизацию этой папки. Файлы на ПК сохранятся.")));
            if(AttachedBackup(new(target,source,schedule))!=null)
                panel.Children.Add(Note(T("Полные копии по расписанию продолжатся."),true));
            var stop=FolderDialog("Остановить синхронизацию?",panel,"Остановить");
            if(await stop.ShowAsync()!=ContentDialogResult.Primary) throw new OperationCanceledException();
        }
        job.Token.ThrowIfCancellationRequested();
        var agree=new CheckBox();
        if(await RemovalConfirmation(target,plan,agree).ShowAsync()!=ContentDialogResult.Primary || agree.IsChecked!=true)
            throw new OperationCanceledException();
        job.Token.ThrowIfCancellationRequested();
        CheckRemoval(target);
        if(source!=ActiveSource(target.Id,root) || schedule!=_syncRules.GetValueOrDefault(target.Id))
            throw new InvalidOperationException(AccessChanged);
        if(source!=null)
        {
            if(schedule!=null) await RemoveScheduledSync(target.Id);
            else {DisconnectSync(target.Id);UpdateAccount();Filter();}
        }
        CheckRemoval(target);
        if(ActiveSource(target.Id,root)!=null) throw new InvalidOperationException(AccessChanged);
        job.Token.ThrowIfCancellationRequested();
        return plan;
    }

    private async Task CommitRemoval(Target target,RemovalPlan plan,TransferJob job)
    {
        job.Report(T("Проверяем подтверждение и удаляем сообщения…"));
        try
        {
            var result=await Client.RemoveConfirmedAsync(target,plan,(done,total)=>
                job.Report(T("Проверено сообщений {0} из {1}",done,total),100d*done/total));
            Notify(T("Удалено сообщений {0}. Сохранено общих или непроверенных частей {1}.",result.Removed,result.Retained),
                InfoBarSeverity.Success,TargetLabel(target));
        }
        catch(Exception ex)
        {
            Notify("Удаление остановлено. Чтобы проверить остаток, снова откройте «Удалить папку из чата».",
                InfoBarSeverity.Warning,ex is OperationCanceledException ? TargetLabel(target) : ErrorMessage(ex));
            throw;
        }
        finally
        {
            // An interrupted operation may already have removed a batch.
            _recentPages.Remove(target.Id);
            _recentPages.Remove(target.PhysicalId);
            if(_destination.Id==target.Id || _destination.Id==target.PhysicalId)
            {
                _listingVersion++;
                _readingPage=false;
                Files.SelectedItem=null;
                ClearListing();
                RequestReload(_destination.Id);
            }
        }
    }
}
