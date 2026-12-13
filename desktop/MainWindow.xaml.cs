using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using Windows.System;
using WinRT.Interop;

namespace TfsDesktop;

public sealed partial class MainWindow : Window
{
    private DriveClient? _client;
    private Session? _session;
    private readonly List<DriveFile> _files = [];
    private long? _next;
    private bool _busy;
    private bool _authenticating;
    private bool _cancelled;
    private bool _enteredPassword;
    private TaskCompletionSource<string>? _password;
    private bool Test => TestNetwork.IsChecked == true;
    private string Network => Test ? "Тестовая сеть" : "Основная сеть";
    private DriveFile? Selected => Files.SelectedItem as DriveFile;
    private DriveClient Client => _client ?? throw new InvalidOperationException("Сначала войдите в Telegram.");

    public MainWindow()
    {
        InitializeComponent();
        App.Record("Main window XAML ready");
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(DragArea);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        double scale = GetDpiForWindow(WindowNative.GetWindowHandle(this)) / 96.0;
        var bounds = area.WorkArea;
        int width = Math.Min((int)(960 * scale), bounds.Width - 24);
        int height = Math.Min((int)(680 * scale), bounds.Height - 24);
        AppWindow.MoveAndResize(new RectInt32(bounds.X + (bounds.Width - width) / 2,
            bounds.Y + (bounds.Height - height) / 2, width, height));
        AppWindow.Closing += (_, e) =>
        {
            if (_authenticating) { AbortAuthentication(); return; }
            if (!_busy) return;
            e.Cancel = true;
            Notify("Дождитесь окончания операции перед закрытием окна.", InfoBarSeverity.Warning);
        };
        Closed += (_, _) => _client?.Dispose();
        Viewport.SizeChanged += (_, e) => ContentShell.Width = Math.Min(900, e.NewSize.Width);
        PageRoot.SizeChanged += (_, e) => Artwork.Visibility = VisibleIf(e.NewSize.Width >= 755);
        if (!App.Smoke) UpdateSettings();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);

    private static Visibility VisibleIf(bool yes) => yes ? Visibility.Visible : Visibility.Collapsed;

    private void ShowPage(FrameworkElement page)
    {
        foreach (var panel in new FrameworkElement[] { Welcome, Settings, Authentication, Manager })
            panel.Visibility = VisibleIf(panel == page);
        Viewport.Visibility = VisibleIf(page != Manager);
        Status.IsOpen = false;
        Viewport.ChangeView(0, 0, null, true);
    }

    private void Notify(string message, InfoBarSeverity severity = InfoBarSeverity.Success)
    {
        Status.Severity = severity;
        Status.Message = DriveClient.Display(message);
        Status.IsOpen = true;
    }

    private static string ErrorMessage(Exception error) => error switch
    {
        InvalidOperationException or InvalidDataException => error.Message,
        JsonException or FormatException => "Не удалось прочитать ответ TFS. Проверьте версию приложения.",
        UnauthorizedAccessException => "Нет доступа к выбранному файлу или папке.",
        IOException => "Не удалось завершить операцию. Проверьте доступ к файлам и соединение с TFS.",
        _ => "Не удалось выполнить операцию. Повторите попытку."
    };

    private async Task Run(string label, Func<Task> task)
    {
        if (_busy) return;
        _busy = true;
        Manager.IsHitTestVisible = false;
        Status.IsOpen = false;
        TaskLabel.Text = label;
        Progress.Visibility = Visibility.Visible;
        Activity.IsIndeterminate = true;
        try { await task(); }
        catch (Exception ex) { Notify(ErrorMessage(ex), InfoBarSeverity.Error); }
        finally
        {
            Activity.IsIndeterminate = false;
            Progress.Visibility = Visibility.Collapsed;
            Manager.IsHitTestVisible = true;
            _busy = false;
        }
    }

    private void UpdateSettings()
    {
        bool env = Credentials.EnvironmentPair() is not null;
        bool saved = SettingsStore.HasSaved;
        EnvironmentLabel.Text = Network + "  ·  " + (env ? "Параметры из окружения" :
            saved ? "Параметры сохранены в Windows" : "Для первого входа нужны API ID и API Hash вашего приложения.");
        SettingsHelp.Text = env ? "TFS использует API ID и API Hash из окружения процесса." :
            saved ? "Параметры защищены средствами Windows. Чтобы задать новые, сначала забудьте сохранённые." :
            "Укажите API ID и API Hash приложения, созданного на my.telegram.org в разделе API development tools. Эти параметры идентифицируют клиент Telegram. Никому их не передавайте.";
        InputFields.Visibility = VisibleIf(!env && !saved);
        Forget.Visibility = VisibleIf(saved);
    }

    private void SettingsClick(object sender, RoutedEventArgs e) { UpdateSettings(); ShowPage(Settings); }
    private void BackHome(object sender, RoutedEventArgs e)
    {
        AppId.Text = AppHash.Password = "";
        ShowPage(Welcome);
    }
    private void NetworkChanged(object sender, RoutedEventArgs e) => UpdateSettings();
    private void ForgetClick(object sender, RoutedEventArgs e)
    {
        try { SettingsStore.Forget(); UpdateSettings(); }
        catch { Notify("Не удалось удалить сохранённые параметры.", InfoBarSeverity.Error); }
    }

    private async void BeginLogin(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var pair = Credentials.EnvironmentPair();
        bool saved = SettingsStore.HasSaved;
        bool manual = pair is null && !saved;
        if (manual && Settings.Visibility != Visibility.Visible) { ShowPage(Settings); return; }
        bool remember = manual && Remember.IsChecked == true;
        _busy = _authenticating = true;
        _cancelled = false;
        _enteredPassword = false;
        LoginNetwork.Text = Network;
        LoginRing.IsActive = true;
        LoginRing.Visibility = Visibility.Visible;
        ShowPage(Authentication);
        try
        {
            pair ??= saved ? await SettingsStore.ReadAsync() : new Credentials(AppId.Text.Trim(), AppHash.Password.Trim());
            if (_cancelled) throw new OperationCanceledException();
            _client = DriveClient.Connect(pair, Test);
            _session = await _client.LoginAsync(DisplayQr, PasswordPrompt);
            if (_cancelled) throw new OperationCanceledException();
        }
        catch (Exception ex)
        {
            _client?.Dispose();
            _client = null;
            _session = null;
            ShowPage(manual || saved ? Settings : Welcome);
            if (!_cancelled) Notify(ErrorMessage(ex), InfoBarSeverity.Error);
            return;
        }
        finally
        {
            _busy = _authenticating = false;
            ClearAuthentication();
        }

        ShowPage(Manager);
        AppId.Text = AppHash.Password = "";
        AccountLabel.Text = $"{Network}   ·   ID {_session.Account}   ·   До {DriveFile.Bytes(_session.Limit)} на файл";
        await Run("Загружаем список документов…", async () =>
        {
            if (remember)
            {
                try { await SettingsStore.SaveAsync(pair); }
                catch { Notify("Вход выполнен, но Windows не сохранила параметры API.", InfoBarSeverity.Warning); }
            }
            await LoadPage(false);
        });
    }

    private void ClearAuthentication()
    {
        QrImage.Source = null;
        LoginRing.IsActive = false;
        LoginRing.Visibility = QrStep.Visibility = PasswordStep.Visibility = Visibility.Collapsed;
        TwoFactor.Password = "";
        _password = null;
    }

    private async Task DisplayQr(byte[] bytes)
    {
        using var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(bytes.AsBuffer());
        stream.Seek(0);
        var image = new BitmapImage();
        await image.SetSourceAsync(stream);
        if (_cancelled) throw new OperationCanceledException();
        ClearAuthentication();
        QrImage.Source = image;
        QrStep.Visibility = Visibility.Visible;
    }

    private Task<string> PasswordPrompt()
    {
        ClearAuthentication();
        if (_enteredPassword) Notify("Неверный пароль. Проверьте раскладку и повторите ввод.", InfoBarSeverity.Error);
        PasswordStep.Visibility = Visibility.Visible;
        TwoFactor.Focus(FocusState.Programmatic);
        _password = new(TaskCreationOptions.RunContinuationsAsynchronously);
        return _password.Task;
    }

    private void SendPassword()
    {
        if (_password is null || TwoFactor.Password.Length == 0) return;
        _enteredPassword = true;
        Status.IsOpen = false;
        _password.TrySetResult(TwoFactor.Password);
        ClearAuthentication();
        LoginRing.IsActive = true;
        LoginRing.Visibility = Visibility.Visible;
    }

    private void PasswordKey(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter) { e.Handled = true; SendPassword(); }
    }

    private void SubmitPassword(object sender, RoutedEventArgs e) => SendPassword();

    private void AbortAuthentication()
    {
        _cancelled = true;
        _password?.TrySetCanceled();
        _client?.AbortLogin();
    }

    private void CancelLogin(object sender, RoutedEventArgs e) => AbortAuthentication();

    private async Task LoadPage(bool append)
    {
        if (append && _next is null) return;
        var page = await Client.ListAsync(append ? _next : null);
        if (!append) _files.Clear();
        var seen = _files.Select(x => x.Id).ToHashSet();
        _files.AddRange(page.Files.Where(x => seen.Add(x.Id)));
        _next = page.Next;
        Filter();
    }

    private void Filter()
    {
        string query = Search.Text.Trim();
        var matches = _files.Where(f => f.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        Files.ItemsSource = matches;
        More.Visibility = VisibleIf(_next.HasValue);
        Empty.Visibility = VisibleIf(matches.Count == 0);
        Empty.Text = query.Length > 0 ? "Совпадений на загруженных страницах нет." :
            _next.HasValue ? "На этой странице нет документов. Нажмите «Показать ещё»." : "Документов пока нет. Перетащите файлы сюда.";
        FileCount.Text = $"Показано {matches.Count} из {_files.Count}   ·   Можно перетащить файлы сюда";
        SaveButton.IsEnabled = OpenButton.IsEnabled = Selected is not null;
    }

    private void SearchChanged(object sender, TextChangedEventArgs e) { if (Files is not null) Filter(); }
    private void SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (OpenButton is not null) SaveButton.IsEnabled = OpenButton.IsEnabled = Selected is not null;
    }

    private async void Refresh(object sender, RoutedEventArgs e) => await Run("Обновляем список…", () => LoadPage(false));
    private async void ShowMore(object sender, RoutedEventArgs e) => await Run("Загружаем ещё…", () => LoadPage(true));

    private Task Preview(DriveFile? file) => Run("Загружаем временную копию…", async () =>
    {
        if (file is null) return;
        string path = DriveClient.CheckedPreviewPath(await Client.OpenAsync(file.Id), Test);
        var local = await StorageFile.GetFileFromPathAsync(path);
        if (!await Launcher.LaunchFileAsync(local))
            throw new InvalidOperationException("Windows не удалось открыть файл. Сохраните его в папку.");
        Notify("Временная копия открыта. Правки не синхронизируются.");
    });

    private async void DoubleClickFile(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (e.OriginalSource is FrameworkElement { DataContext: DriveFile file }) await Preview(file);
    }

    private async void FileKey(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter) { e.Handled = true; await Preview(Selected); }
    }

    private async void OpenSelected(object sender, RoutedEventArgs e) => await Preview(Selected);

    private async void Save(object sender, RoutedEventArgs e) => await Run("Выберите папку для сохранения…", async () =>
    {
        if (Selected is not { } file) return;
        var picker = new FolderPicker();
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        if (await picker.PickSingleFolderAsync() is not { } folder) return;
        TaskLabel.Text = "Скачиваем файл…";
        Notify("Сохранено в " + await Client.SaveAsync(file.Id, folder.Path));
    });

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.AcceptedOperation = !_busy && e.DataView.Contains(StandardDataFormats.StorageItems)
            ? DataPackageOperation.Copy : DataPackageOperation.None;
        e.Handled = true;
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        var deferral = e.GetDeferral();
        IReadOnlyList<IStorageItem> items;
        try { items = await e.DataView.GetStorageItemsAsync(); }
        catch { Notify("Не удалось прочитать выбранные файлы.", InfoBarSeverity.Error); return; }
        finally { deferral.Complete(); }
        await Run("Проверяем выбранные файлы…", () => ConfirmUpload(items));
    }

    private async void Upload(object sender, RoutedEventArgs e) => await Run("Выберите файлы…", async () =>
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        await ConfirmUpload(await picker.PickMultipleFilesAsync());
    });

    private async Task ConfirmUpload(IReadOnlyList<IStorageItem> items)
    {
        if (items.Count == 0 || _session is null) return;
        if (items.Any(x => x is not StorageFile || !Path.IsPathFullyQualified(x.Path)))
            throw new InvalidOperationException("Выберите обычные локальные файлы. Папки не поддерживаются.");
        var paths = items.Select(x => x.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (string path in paths)
            if (new FileInfo(path).Length > _session.Limit)
                throw new InvalidOperationException($"Файл {Path.GetFileName(path)} превышает лимит {DriveFile.Bytes(_session.Limit)}.");
        var names = new ListView { MaxHeight = 170, SelectionMode = ListViewSelectionMode.None,
            ItemsSource = paths.Select(p => DriveClient.Display(p, 500)).ToArray() };
        var detail = new TextBlock { TextWrapping = TextWrapping.Wrap, Text =
            $"Аккаунт {_session.Account} · {Network}. Файлы будут отправлены как обычные документы в облачный чат Telegram без дополнительного шифрования TFS. Имена и содержимое доступны Telegram." };
        var box = new StackPanel { Spacing = 14 };
        box.Children.Add(detail);
        box.Children.Add(names);
        var dialog = new ContentDialog { XamlRoot = PageRoot.XamlRoot, Title = $"Отправить в «Избранное»? ({paths.Count})",
            Content = box, PrimaryButtonText = "Отправить", CloseButtonText = "Отмена" };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        int done = 0;
        try
        {
            foreach (string path in paths)
            {
                TaskLabel.Text = $"Отправляем файл {done + 1} из {paths.Count}…";
                var uploaded = await Client.UploadAsync(path);
                _files.RemoveAll(x => x.Id == uploaded.Id);
                _files.Insert(0, uploaded);
                done++;
            }
            Search.Text = "";
            Notify($"Отправлено файлов в «Избранное» — {done}.");
        }
        catch (Exception ex)
        {
            Notify($"Подтверждено {done} из {paths.Count}. Перед повтором обновите список. {ErrorMessage(ex)}", InfoBarSeverity.Error);
        }
        finally { Filter(); }
    }

    private async void Logout(object sender, RoutedEventArgs e) => await Run("Завершаем сессию…", async () =>
    {
        await Client.LogoutAsync();
        _client?.Dispose();
        _client = null;
        _session = null;
        _files.Clear();
        _next = null;
        Search.Text = AccountLabel.Text = "";
        Filter();
        UpdateSettings();
        ShowPage(Welcome);
        Notify("Сессия Telegram завершена.");
    });

    internal void CheckLayout()
    {
        ShowPage(Manager);
        _files.Add(new DriveFile(1, new string('W', 220) + ".pdf", 10240, 100000));
        _next = 1;
        Filter();
        Files.SelectedIndex = 0;
        PageRoot.UpdateLayout();
        foreach (var item in new FrameworkElement[] { Manager, Search, RefreshButton, Files, SaveButton, OpenButton })
        {
            var origin = item.TransformToVisual(PageRoot).TransformPoint(new Windows.Foundation.Point());
            App.Record($"{item.Name} x={origin.X} width={item.ActualWidth} viewport={PageRoot.ActualWidth}");
            if (item.ActualWidth < 1 || origin.X < -1 || origin.X + item.ActualWidth > PageRoot.ActualWidth + 1)
                throw new InvalidOperationException($"Layout clipped: {item.Name}");
        }
    }
}
