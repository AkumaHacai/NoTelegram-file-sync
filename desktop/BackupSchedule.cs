using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private WorkJournal<BackupRule>? _ruleStore;
    private readonly List<BackupRule> _rules=[];
    private DispatcherQueueTimer? _backupClock;
    private const string AllBusy="Все файлы заняты. Закройте программы, которые их используют, и повторите попытку.";
    private const string RetryCopy="Повторить полный бэкап, если файлы заняты";
    private const string RuleError="Не удалось сохранить или загрузить задания резервного копирования.";
    private const string SecretNote="Для автоматических копий пароль будет сохранён под защитой Windows в вашей учётной записи. Сохраните его отдельно для восстановления.";

    private async Task LoadBackupRules()
    {
        if(App.Smoke || App.Preview) return;
        var store=new WorkJournal<BackupRule>(PreferencesDirectory,Profile,"backups");
        try
        {
            var rules=await store.Read();
            if(rules.Any(r=>!r.Target.Allowed || r.Id==Guid.Empty || r.Attempts is <0 or >4 ||
                r.Rules?.Valid(true)!=true || !BackupRule.Periods.Contains(r.Hours))) throw new InvalidDataException();
            _rules.AddRange(rules);
            _ruleStore=store;
            if(_backupClock==null)
            {
                _backupClock=DispatcherQueue.CreateTimer();
                _backupClock.Interval=TimeSpan.FromSeconds(15);
                _backupClock.Tick+=CheckBackups;
            }
            if(_rules.Count>0) _backupClock.Start();
        }
        catch { Notify(RuleError,InfoBarSeverity.Warning); }
    }

    private async Task SaveRule(Guid id,BackupRule? replacement)
    {
        if(_ruleStore==null) throw new InvalidOperationException(RuleError);
        _backupClock?.Stop();
        var updated=_rules.Where(r=>r.Id!=id).ToList();
        if(replacement!=null) updated.Add(replacement);
        try { await _ruleStore.Save(updated.ToArray()); }
        catch { throw new InvalidOperationException(RuleError); }
        _rules.Clear();
        _rules.AddRange(updated);
        if(_rules.Count>0) _backupClock?.Start();
    }

    private void CheckBackups(DispatcherQueueTimer timer,object args)
    {
        if(_busy || _stopping || _session==null || _transfers.Active) return;
        var rule=_rules.Where(r=>r.Due<=DateTimeOffset.UtcNow).MinBy(r=>r.Due);
        if(rule==null) return;
        Schedule(rule.Target,WithName("Резервная копия",DriveClient.Display(rule.Database?.Label??Path.GetFileName(rule.Source))),async job=>
        {
            if(!_rules.Contains(rule)) return;
            try
            {
                using var root=rule.Database==null?CloudNative.LockRoot(rule.Source):null;
                using var keys=rule.Mode=="local"?CloudNative.LockRoot(rule.Keys):null;
                var key=rule.NewKey();
                if(rule.Database==null && CloudRoots().Any(r=>Overlap(r,rule.Source)) ||
                    key!="" && (rule.Database==null && Inside(rule.Source,key) || CloudRoots().Concat(_folders.Values).Any(r=>Inside(r,key))))
                    throw new InvalidOperationException("Выберите место вне синхронизируемой папки.");
                if(rule.Database is {} db)
                {
                    using var stage=new BackupStage(CloudRoots().Concat(_folders.Values));
                    job.Report(T(DatabaseTitle));
                    await db.Export(stage.Path,job.Token);
                    var dump=await Client.PlanBackupAsync(stage.Path,rule.Target.Id);
                    await SendBackup(job,stage.Path,rule.Target,dump,key,rule.Mode,rule.Secret,false,rule,rule.Verify);
                    return;
                }
                if(await Task.Run(rule.StillLocked))
                {
                    job.Warning=await RetryBackup(rule,rule.Waiting);
                    return;
                }
                var plan=await Client.PlanBackupAsync(rule.Source,rule.Target.Id,rule.LiveSqlite,rule.Rules);
                if(plan.Server) throw new InvalidOperationException("Для папки серверной базы используйте экспорт базы данных.");
                await SendBackup(job,rule.Source,rule.Target,plan,key,rule.Mode,rule.Secret,rule.LiveSqlite,rule,rule.Verify);
            }
            catch(InvalidOperationException ex) when(rule.RetryBusy && ex.Message==AllBusy)
            {
                await RetryBackup(rule,rule.Waiting);
                throw;
            }
            catch
            {
                // A failed network response can follow an already published catalog.
                if(_rules.Contains(rule)) await SaveRule(rule.Id,rule.Next(DateTimeOffset.UtcNow));
                throw;
            }
        });
    }

    private async Task<string> RetryBackup(BackupRule rule,string[]? paths,bool notify=true)
    {
        var next=rule.Retry(DateTimeOffset.UtcNow,paths);
        await SaveRule(rule.Id,next);
        string notice=next==null ? T("Повторы исчерпаны. Проверьте копию и запустите бэкап вручную.") :
            T("Следующая попытка в {0}.",next.Due.ToLocalTime().ToString("HH:mm"));
        if(notify) Notify(notice,InfoBarSeverity.Warning,TargetLabel(rule.Target));
        return notice;
    }

    private async Task SendBackup(TransferJob job,string source,Target target,BackupPlan plan,string key,string mode,
        string password,bool liveSqlite,BackupRule? rule,bool verify)
    {
        long chat=target.Id;
        _creatingBackup=chat;
        RebuildSidebar();
        try
        {
            if(CloudRoots().Any(root=>Overlap(root,source))) throw new InvalidOperationException(CloudFolder.LocalOnly);
            await Task.Run(()=>CloudFolder.RequireLocalSource(source));
            var result=await Client.BackupAsync(source,key,chat,plan.Token,p=>ShowBackupProgress(job,p,plan.Bytes),mode,password,liveSqlite,verify,plan.PreSkipped,plan.Rules);
            if(result.File is {} catalog) Published(target,catalog);
            string retry="";
            if(rule!=null)
            {
                if(result.Busy is {Length:>0} && rule.RetryBusy) retry=await RetryBackup(rule,result.Busy,false)+" ";
                else if(rule.Hours>0) await SaveRule(rule.Id,rule.Next(DateTimeOffset.UtcNow));
                else if(_rules.Any(r=>r.Id==rule.Id)) await SaveRule(rule.Id,null);
            }
            var failed=verify && result.Verified!=true;
            var checkedText=!verify?"":T(failed?"Восстановление не подтверждено. Сохраните ключ и проверьте копию вручную.":"Данные архива проверены.")+" ";
            if(failed || result.Skipped>0)
                job.Warning=checkedText+retry+T("Всего файлов {0}, пропущено {1}.",result.Files,result.Skipped);
            Notify(checkedText+retry+T("Всего файлов {0}, пропущено {1}.",result.Files,result.Skipped)+" "+
                T("Частей отправлено {0}. Каталог опубликован последним.",result.Parts)+" "+
                T("Исходный размер {0}, размер архива с каталогом {1}.",DriveFile.Bytes(result.Bytes),DriveFile.Bytes(result.Stored))+
                " "+T("Ключ ({0})",mode=="local"?key:ModeText(mode)),
                failed || result.Skipped>0?InfoBarSeverity.Warning:InfoBarSeverity.Success,
                T(failed?"Копия отправлена без подтверждения":result.Skipped>0?"Копия с пропусками":"Копия отправлена")+$" ({TargetLabel(target)})");
            if(result.Busy is {Length:>0} || plan.Exclusions is {Length:>0})
                Status.ActionButton=SkippedFiles(plan.Exclusions??[],result.Busy??[]);
        }
        finally { _creatingBackup=null; RebuildSidebar(); }
    }

    private Task ManageBackups()=>Run("Расписание копий",async ()=>
    {
        Progress.Visibility=Visibility.Collapsed;
        var rules=_rules.OrderBy(r=>r.Due).ToArray();
        var panel=new StackPanel{Spacing=8};
        panel.Children.Add(Note(T("Задания выполняются после входа, пока открыт NoTFS. Расписание задаётся при создании копии.")));
        var list=new ListView{MaxHeight=220,SelectionMode=ListViewSelectionMode.Single};
        foreach(var rule in rules)
        {
            var row=new StackPanel{Spacing=4};
            row.Children.Add(Note(ChatIdentity(rule.Target),true));
            row.Children.Add(PathText(rule.Source));
            row.Children.Add(Note((rule.Hours==0?T("Повторить"):T("Каждые {0} ч",rule.Hours))+
                "  "+rule.Due.ToLocalTime().ToString("g")+"  "+ModeText(rule.Mode)));
            list.Items.Add(row);
        }
        panel.Children.Add(list);
        var dialog=FolderDialog("Расписание копий",panel,rules.Length==0?"":"Удалить задание");
        dialog.CloseButtonText=T("Закрыть");
        dialog.IsPrimaryButtonEnabled=false;
        list.SelectionChanged+=(_,_)=>dialog.IsPrimaryButtonEnabled=list.SelectedIndex>=0 && !_transfers.Active;
        if(await dialog.ShowAsync()==ContentDialogResult.Primary && list.SelectedIndex>=0 && !_transfers.Active)
            await SaveRule(rules[list.SelectedIndex].Id,null);
    });
}
