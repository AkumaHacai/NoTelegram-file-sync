using Microsoft.UI.Xaml.Controls;
using System.Text.Json;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private const string HistoryHint="В NoTFS нажмите файл правой кнопкой и выберите «История версий».";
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
                await SaveDocument(target,source);
            else if(result==ContentDialogResult.Primary && index>0)
                await RestoreVersion(target,versions[0],source,job);
        });
        return Task.CompletedTask;
    }

    private async Task RestoreVersion(Target target,DriveFile head,DriveFile source,TransferJob job)
    {
        var profile=Profile;
        var cloud=_spaces.GetValueOrDefault(target.Id);
        var connected=_folders.GetValueOrDefault(target.Id);
        bool Current()=>profile==Profile && cloud==_spaces.GetValueOrDefault(target.Id) &&
            connected==_folders.GetValueOrDefault(target.Id);
        var folder=connected;
        if(folder!=null && head.Tree?.StartsWith(Path.GetFileName(folder)+"/",StringComparison.Ordinal)!=true)
            folder=null;
        if(folder!=null && FolderSafety.SourceOnly(folder)) throw new InvalidOperationException(FolderSafety.ReadOnly);
        var body=new StackPanel{Spacing=10};
        body.Children.Add(PathText(head.DisplayPath));
        body.Children.Add(Note(TargetLabel(target)));
        body.Children.Add(Note($"{source.FullDate} ({source.SizeLabel})",true));
        body.Children.Add(Note(T("NoTFS отправит выбранную копию как новую версию. Предыдущие версии сохранятся.")));
        bool restricted=head.Restricted || source.Restricted;
        if(restricted) body.Children.Add(Note(T("При открытии этот файл может запустить программу или изменить настройки Windows."),true));
        if((cloud?.Root ?? folder) is {} local)
        {
            body.Children.Add(Note(T("Если файл синхронизирован, его копия на этом ПК тоже обновится.")));
            body.Children.Add(PathText(local));
        }
        var confirm=FolderDialog("Восстановить версию?",body,"Восстановить");
        confirm.DefaultButton=ContentDialogButton.Close;
        if(await confirm.ShowAsync()!=ContentDialogResult.Primary) return;
        job.Report($"{T("Восстановить")} ({source.FullDate})");
        async Task<DriveFile> Attempt(string? ticket)
        {
            job.Token.ThrowIfCancellationRequested();
            if(!Current()) throw new InvalidOperationException("Обновите список файлов.");
            await VerifySelection(target,head);
            await VerifySelection(target,source);
            job.Token.ThrowIfCancellationRequested();
            if(!Current()) throw new InvalidOperationException("Обновите список файлов.");
            var client=Client;
            Task<DriveFile> Publish()=>client.RestoreVersionAsync(target.Id,head,source,folder,restricted,ticket);
            return cloud==null ? await Publish() : await Task.Run(()=>cloud.RestoreVersion(head,Publish));
        }
        DriveFile sent;
        try { sent=await Attempt(null); }
        catch(UnconfirmedUpload pending)
        {
            // The folder gate is released before asking. On consent the full
            // check runs again, including local changes made under the dialog.
            if(!await ConfirmResend(target,pending.Choice,job,Current))
            {
                job.Warning=T(pending.Message);
                return;
            }
            sent=await Attempt(pending.Choice.Ticket);
        }
        Published(target,sent);
        if(_destination.Id==target.Id && _comparisonFolder!=null) await UpdateComparison();
        Notify("Новая версия проверена в Telegram.");
    }
}
