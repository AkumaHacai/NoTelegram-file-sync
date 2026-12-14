using Microsoft.UI.Xaml.Controls;
using System.Text.Json;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private const string HistoryHint="Shadow Backup сохраняет версии в чате. Нажмите на файл правой кнопкой и выберите «История версий».";
    private VersionDialog CreateVersionDialog(DriveFile[] versions, HashSet<long> pins, Action savePins) =>
        new(versions, pins, savePins, e => Notify(ErrorMessage(e), InfoBarSeverity.Warning))
        {
            XamlRoot = PageRoot.XamlRoot, FlowDirection = Manager.FlowDirection, Language = PageRoot.Language
        };

    private Task VersionHistory(DriveFile file)
    {
        var target=_destination;
        Schedule(target,WithName("История версий",file.DisplayName),async job=>
        {
            var versions=await Client.HistoryAsync(target.Id,file);
            await WaitForDialog(job.Token);
            var path=Path.Combine(PreferencesDirectory,$"bookmarks-{Profile}-{target.Id}.json");
            var pins=new FileInfo(path) is {Exists:true,Length:<4194304}
                ? JsonSerializer.Deserialize<HashSet<long>>(File.ReadAllBytes(path)) ?? [] : [];
            void SavePins()
            {
                Directory.CreateDirectory(PreferencesDirectory);
                CloudFolder.ReplaceFile(path,JsonSerializer.SerializeToUtf8Bytes(pins));
            }
            var dialog=CreateVersionDialog(versions,pins,SavePins);
            var result=await dialog.ShowAsync();
            job.Token.ThrowIfCancellationRequested();
            int index=dialog.Versions.SelectedIndex;
            if(index<0) return;
            var source=versions[index];
            if(dialog.OpenRequested) OpenDocument(target,source);
            else if(result==ContentDialogResult.Secondary)
            {
                if(source.Restricted && await RestrictedFilesDialog(target.Id,_session!.Account,[source.DisplayPath]).ShowAsync()!=ContentDialogResult.Primary) return;
                await SaveDocument(target,source);
            }
            else if(result==ContentDialogResult.Primary && index>0)
                await RestoreVersion(target,versions[0],source,job);
        });
        return Task.CompletedTask;
    }

    private async Task RestoreVersion(Target target,DriveFile head,DriveFile source,TransferJob job)
    {
        var cloud=_spaces.GetValueOrDefault(target.Id);
        var folder=_folders.GetValueOrDefault(target.Id);
        if(folder!=null && head.Tree?.StartsWith(Path.GetFileName(folder)+"/",StringComparison.Ordinal)!=true)
            folder=null;
        var body=new StackPanel{Spacing=10};
        body.Children.Add(PathText(head.DisplayPath));
        body.Children.Add(Note(TargetLabel(target)));
        body.Children.Add(Note($"{source.DateLabel} ({source.SizeLabel})",true));
        body.Children.Add(Note(T("TFS отправит выбранную копию как новую версию. Предыдущие версии сохранятся.")));
        bool restricted=head.Restricted || source.Restricted;
        if(restricted) body.Children.Add(Note(T("Файлов с потенциально опасными расширениями — {0}. При открытии они могут запустить программу или изменить настройки Windows.",1),true));
        if((cloud?.Root ?? folder) is {} local)
        {
            body.Children.Add(Note(T("Если файл синхронизирован, его копия на этом ПК тоже обновится.")));
            body.Children.Add(PathText(local));
        }
        var confirm=FolderDialog("Восстановить версию?",body,"Восстановить");
        confirm.DefaultButton=ContentDialogButton.Close;
        if(await confirm.ShowAsync()!=ContentDialogResult.Primary) return;
        job.Token.ThrowIfCancellationRequested();
        if(_spaces.GetValueOrDefault(target.Id)!=cloud || folder!=null && _folders.GetValueOrDefault(target.Id)!=folder)
            throw new InvalidOperationException("Обновите список файлов.");
        job.Report($"{T("Восстановить")} ({source.DateLabel})");
        await VerifySelection(target,head);
        await VerifySelection(target,source);
        Task<DriveFile> Publish()=>Client.RestoreVersionAsync(target.Id,head,source,folder,restricted);
        var sent=cloud==null ? await Publish() : await Task.Run(()=>cloud.RestoreVersion(head,Publish));
        Published(target,sent);
        if(_destination.Id==target.Id && _comparisonFolder!=null) await UpdateComparison();
        Notify("Новая версия проверена в Telegram.");
    }
}
