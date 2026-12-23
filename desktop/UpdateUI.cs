using System.Diagnostics;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private static string SkippedRelease => Path.Combine(PreferencesDirectory,"skip-version.txt");
    private readonly CancellationTokenSource _updateLifetime = new();
    private bool _checkingUpdates, _manualUpdate;

    private static StackPanel FeedbackInfo(Orientation orientation)
    {
        var info = new StackPanel { Orientation=orientation, Spacing=orientation==Orientation.Horizontal ? 16 : 0,
            HorizontalAlignment=HorizontalAlignment.Left };
        var service = new TextBlock { Text="ServerLess Telegram", FontSize=13, Opacity=0.75,
            VerticalAlignment=VerticalAlignment.Center, FlowDirection=FlowDirection.LeftToRight };
        var summary = T("NoTFS синхронизирует файлы через Telegram без отдельного сервера NoTFS.");
        ToolTipService.SetToolTip(service,summary);
        AutomationProperties.SetHelpText(service,summary);
        const string bot = "ReplyForMe_app";
        var feedback = new HyperlinkButton { Content=T("Обратная связь"), NavigateUri=new Uri($"https://t.me/{bot}"),
            Padding=new Thickness(0,2,0,2), MinHeight=24, HorizontalAlignment=HorizontalAlignment.Left };
        ToolTipService.SetToolTip(feedback,$"Telegram @{bot}");
        AutomationProperties.SetHelpText(feedback,$"Telegram @{bot}");
        info.Children.Add(service);
        info.Children.Add(feedback);
        return info;
    }

    private Grid UpdateSettingsControl(Flyout? flyout)
    {
        var row = new Grid { ColumnSpacing=8 };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width=GridLength.Auto });
        row.Children.Add(FeedbackInfo(Orientation.Vertical));
        var check = new Button { Content=T("Проверить обновления"),VerticalAlignment=VerticalAlignment.Center };
        Grid.SetColumn(check,1);
        row.Children.Add(check);
        check.Click += async (_,_) =>
        {
            flyout?.Hide();
            await CheckUpdates(manual:true);
        };
        return row;
    }

    private ContentDialog UpdateDialog(AppRelease? release)
    {
        bool newer = release != null && release.Version > Updates.Current;
        var body = new StackPanel { Spacing=10 };
        if (newer) body.Children.Add(Note($"NoTFS {release!.Version}",true));
        body.Children.Add(Note(T("Установлена версия {0}.",Updates.DisplayVersion)));
        var dialog = FolderDialog(newer ? "Доступно обновление" : "Обновления NoTFS",body,"");
        dialog.CloseButtonText = T(newer ? "Позже" : "Закрыть");
        dialog.DefaultButton = ContentDialogButton.Close;
        if (newer)
        {
            dialog.SecondaryButtonText = T("Пропустить версию");
            if (release!.Installer is {} asset)
            {
                body.Children.Add(Note(T("Установить обновление ({0})? После скачивания NoTFS закроется и запустит установщик Windows.",DriveFile.Bytes(asset.Size))));
                string installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Programs","NoTFS");
                if (!Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory).Equals(installed,StringComparison.OrdinalIgnoreCase))
                    body.Children.Add(Note(T("Переносная копия останется в своей папке. Установленная версия появится в меню «Пуск».")));
                dialog.PrimaryButtonText = T("Установить");
            }
            else body.Children.Add(Note(T("Автоматическая установка недоступна. Скачайте подходящий файл на GitHub.")));
        }
        else body.Children.Add(Note(T(release == null
            ? "Не удалось проверить обновления. Проверьте подключение к интернету и доступ к репозиторию на GitHub."
            : "У вас последняя версия NoTFS.")));
        body.Children.Add(new HyperlinkButton { Content=T("Открыть на GitHub"),
            NavigateUri=newer ? release!.Page : new Uri(Updates.Releases), Padding=new Thickness(0,4,0,4) });
        return dialog;
    }

    internal async Task CheckUpdates(bool manual=false)
    {
        if (App.Smoke || App.Preview || _updateLifetime.IsCancellationRequested) return;
        if (manual)
        {
            _manualUpdate=true;
            Notify("Проверяем обновления…",InfoBarSeverity.Informational);
        }
        if (_checkingUpdates) return;
        _checkingUpdates=true;
        var token=_updateLifetime.Token;
        using var client=Updates.CreateClient();
        try
        {
            AppRelease? release=null;
            try { release=await Updates.Latest(client,Updates.Platform,token); }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidDataException or OperationCanceledException)
            {
                if (!_manualUpdate || token.IsCancellationRequested) return;
            }
            if (!_manualUpdate && release?.ShouldOffer(Updates.Current,Updates.Skipped(SkippedRelease))!=true) return;
            // Login, Explorer activation and a transfer can each own a dialog at startup.
            while (!token.IsCancellationRequested && (_busy || _transfers.Active ||
                VisualTreeHelper.GetOpenPopupsForXamlRoot(PageRoot.XamlRoot).Any(p=>p.IsOpen)))
                await Task.Delay(500,token);
            token.ThrowIfCancellationRequested();
            FileStream? ready=null;
            await Run("Проверяем обновления…",async () =>
            {
                Progress.Visibility=Visibility.Collapsed;
                var choice=await UpdateDialog(release).ShowAsync();
                if (release==null || release.Version<=Updates.Current || token.IsCancellationRequested) return;
                if (choice==ContentDialogResult.Secondary)
                {
                    Updates.Skip(SkippedRelease,release.Version);
                    return;
                }
                if (choice!=ContentDialogResult.Primary || release.Installer==null) return;
                var file=await DownloadUpdate(client,release);
                if (file==null) return;
                try
                {
                    if (_transfers.Active) throw new InvalidOperationException("Дождитесь окончания операции.");
                    await StopProviders();
                    token.ThrowIfCancellationRequested();
                    StopSync(all:true);
                    ready=file;
                }
                finally
                {
                    if (ready==null)
                    {
                        file.Dispose();
                        Updates.Discard(file.Name);
                    }
                }
            });
            if (ready!=null)
            {
                Closed += (_,_) => LaunchInstaller(ready);
                Close();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { _manualUpdate=_checkingUpdates=false; }
    }

    private async Task<FileStream?> DownloadUpdate(HttpClient client, AppRelease release)
    {
        using var cancel=CancellationTokenSource.CreateLinkedTokenSource(_updateLifetime.Token);
        cancel.CancelAfter(TimeSpan.FromMinutes(10));
        var bar=new ProgressBar { Maximum=100 };
        var body=new StackPanel { Spacing=12 };
        body.Children.Add(Note($"NoTFS {release.Version}"));
        body.Children.Add(bar);
        var dialog=FolderDialog("Скачиваем обновление…",body,"");
        bool dismissed=false, finished=false;
        dialog.Closing+=(_,_)=> { if (!finished) { dismissed=true; cancel.Cancel(); } };
        var shown=dialog.ShowAsync();
        try
        {
            var progress=new Progress<double>(value=>bar.Value=value);
            var file=await Updates.Download(client,release,progress,cancel.Token);
            if (!cancel.IsCancellationRequested) return file;
            file.Dispose();
            Updates.Discard(file.Name);
            cancel.Token.ThrowIfCancellationRequested();
            return null;
        }
        catch (OperationCanceledException) when (dismissed) { return null; }
        catch (Exception ex) when (ex is IOException or HttpRequestException or InvalidDataException or OperationCanceledException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("Не удалось скачать или проверить установщик. Скачайте обновление с GitHub.",ex);
        }
        finally
        {
            finished=true;
            if (!dismissed) dialog.Hide();
            await shown;
        }
    }

    private static void LaunchInstaller(FileStream installer)
    {
        using (installer)
        {
            try { Process.Start(Updates.InstallCommand(installer))?.Dispose(); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                App.InstallerFailed();
            }
        }
    }
}
