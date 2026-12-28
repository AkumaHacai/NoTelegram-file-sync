using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private ContentDialog ShadowPrompt(Target target,string root,string[] paths)
    {
        var panel=new StackPanel {Spacing=8};
        panel.Children.Add(Note(Destination(target),true));
        panel.Children.Add(PathText(root));
        panel.Children.Add(Note(T("В Telegram попадёт записанная на диск версия. Она может быть неполной, если приложение ещё сохраняет файл.")));
        panel.Children.Add(new ListView {ItemsSource=paths,MaxHeight=115,SelectionMode=ListViewSelectionMode.None,
            FlowDirection=FlowDirection.LeftToRight});
        panel.Children.Add(Note(T("До 64 файлов и 8 ГиБ за раз. После закрытия файлов NoTFS проверит их снова. Оригиналы останутся на ПК.")));
        panel.Children.Add(Note(T("Windows запросит права администратора. Снимок будет удалён до отправки.")));
        var dialog=FolderDialog("Сохранить версии из снимка Windows?",panel,"Создать снимок");
        dialog.CloseButtonText=T("Продолжить ожидание");
        dialog.DefaultButton=ContentDialogButton.Close;
        return dialog;
    }

    private async Task OfferShadow(Target target,string root,List<PendingFile>? candidates=null)
    {
        var chat=target.Id;
        if(_syncJobs.GetValueOrDefault(chat) is {Active:true} || !_connections.TryGetValue(chat,out var connection))
        {
            Notify("Дождитесь окончания операции.",InfoBarSeverity.Informational);
            return;
        }
        var entries=_pendingFiles.Where(p=>p.Key.Target.Id==chat && p.Key.Root==root &&
            p.Value.Identity==connection.Identity && p.Value.CanSnapshot && (candidates==null || candidates.Contains(p.Key)))
            .OrderBy(p=>p.Value.Offered).ThenBy(p=>p.Value.Since).Take(64).ToArray();
        if(entries.Length==0) return;
        var names=entries.Select(p=>p.Key.Name).ToArray();
        var identities=await Task.Run(()=>entries.Select(pair=>pair.Value.LockedIdentity()).ToArray());
        if(identities.Contains(null) || entries.Any(pair=>_pendingFiles.GetValueOrDefault(pair.Key)!=pair.Value)) return;
        Progress.Visibility=Visibility.Collapsed;
        var dialog=ShadowPrompt(target,root,names);
        var answer=candidates==null ? await dialog.ShowAsync() : await AskInForeground(dialog);
        if(answer==null || !await Task.Run(()=>identities.SequenceEqual(entries.Select(p=>p.Value.LockedIdentity()))) ||
            _stopping || _connections.GetValueOrDefault(chat)!=connection || _syncJobs.GetValueOrDefault(chat) is {Active:true} ||
            entries.Any(p=>_pendingFiles.GetValueOrDefault(p.Key) is not {} now ||
                now.Identity!=p.Value.Identity || now.Since!=p.Value.Since || !now.CanSnapshot)) return;
        foreach(var (file,_) in entries) _pendingFiles[file]=_pendingFiles[file] with {Offered=true};
        if(answer!=ContentDialogResult.Primary) return;
        var profile=Profile;
        var client=Client;
        bool test=Test;
        _syncJobs[chat]=Schedule(target,T(ShadowTitle),async job=>
        {
            try
            {
                if(_folders.GetValueOrDefault(chat)!=root || _connections.GetValueOrDefault(chat)!=connection ||
                    client!=_client) throw new OperationCanceledException();
                using var pin=CloudNative.LockRoot(root);
                if(CloudNative.RootIdentity(pin)!=connection.Identity)
                    throw new InvalidOperationException("Папка была заменена. Подключите её заново.");
                var time=DateTimeOffset.MinValue;
                int selected=0;
                var progress=new Progress<SyncUpdate>(p=>job.Report(WithName(p.Stage=="sent"?"Отправлен":"Отправляется",p.Relative)));
                var result=await client.SyncShadowAsync(root,chat,test,connection.Rules,names,async (stage,paths,bytes)=>
                {
                    selected=paths.Length;
                    job.Report(T(ShadowTitle)+" ("+DriveFile.Bytes(bytes)+")");
                    time=await Task.Run(()=>ShadowSnapshot.Capture(root,stage,job.Token,paths:paths,budget:bytes),job.Token);
                    job.Token.ThrowIfCancellationRequested();
                    if(_folders.GetValueOrDefault(chat)!=root || _connections.GetValueOrDefault(chat)!=connection)
                        throw new OperationCanceledException();
                },((IProgress<SyncUpdate>)progress).Report);
                if(result.Issues is {Length:>0} issues) await RecordSyncIssues(profile,target,root,issues);
                string message=T("Снимок от {0}. Отправлено версий {1}. Проверим оригиналы после закрытия.",time.ToString("g"),result.Uploaded);
                if(result.Skipped+result.Conflicts>0 || selected!=names.Length)
                    job.Warning=message+=" "+T("Часть файлов осталась в ожидании.");
                Notify(message,job.Warning==null?InfoBarSeverity.Success:InfoBarSeverity.Warning,TargetLabel(target));
                if(result.Uploaded>0) RequestReload(chat,names);
            }
            catch(OperationCanceledException) { throw; }
            catch(Exception e)
            {
                var message=e switch {
                    System.ComponentModel.Win32Exception {NativeErrorCode:1223}=>T("Снимок отменён. Ожидание продолжится."),
                    IOException or UnauthorizedAccessException=>T(ShadowSnapshot.Failed),
                    _=>ErrorMessage(e)
                };
                job.Warning=message;
                Notify(message,InfoBarSeverity.Warning,TargetLabel(target));
            }
        });
    }
}
