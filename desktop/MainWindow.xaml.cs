using System.Runtime.InteropServices.WindowsRuntime;
using System.Collections.ObjectModel;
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
    private long? _visibleChat;
    private int _visibleLanguage = -1;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _dismissStatus;
    private long? _next;
    private string _query = "";
    private bool _busy;
    private bool _authenticating;
    private bool _cancelled;
    private bool _enteredPassword;
    private TaskCompletionSource<string>? _password;
    private bool Test => TestNetwork.IsChecked == true;
    private string Network => T(Test ? "Тестовая сеть" : "Основная сеть");
    private DriveFile? Selected => Files.SelectedItem as DriveFile;
    private DriveClient Client => _client ?? throw new InvalidOperationException("Сначала войдите в Telegram.");

    public MainWindow()
    {
        InitializeComponent();
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Brand", "NotTelegramFileSync.ico"));
        App.Record("Main window XAML ready");
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(DragArea);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        SetupVisuals();
        Files.Loaded+=(_,_)=>QueueNextPage();
        Files.ContainerContentChanging+=(_,args)=>
        {
            if(!args.InRecycleQueue && args.ItemIndex+3>=Files.Items.Count) QueueNextPage();
        };
        _dismissStatus = DispatcherQueue.CreateTimer();
        _dismissStatus.Interval = TimeSpan.FromSeconds(7);
        _dismissStatus.IsRepeating = false;
        _dismissStatus.Tick += (_, _) => Status.IsOpen = false;
        Manager.PreviewKeyDown += (_, args) => { if (_busy) args.Handled = true; };
        AppWindow.Closing += (_, e) =>
        {
            if (_authenticating) { AbortAuthentication(); return; }
            if (!_busy) return;
            e.Cancel = true;
            Notify("Дождитесь окончания операции перед закрытием окна.", InfoBarSeverity.Warning);
        };
        Closed += (_, _) => { _dismissStatus.Stop(); StopSync(); StopSpace(); _client?.Dispose(); };
        SetupLanguage();
        SetupFolders();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);

    private static Visibility VisibleIf(bool yes) => yes ? Visibility.Visible : Visibility.Collapsed;

    private void ShowPage(FrameworkElement page)
    {
        bool changed = page.Visibility != Visibility.Visible;
        foreach (var panel in new FrameworkElement[] { Welcome, Settings, Authentication, Manager })
            panel.Visibility = VisibleIf(panel == page);
        Viewport.Visibility = VisibleIf(page != Manager);
        Status.IsOpen = false;
        if (changed && page != Manager) Viewport.ChangeView(0, 0, null, true);
    }

    private void Notify(string message, InfoBarSeverity severity = InfoBarSeverity.Success)
    {
        _dismissStatus.Stop();
        bool manager = Manager.Visibility == Visibility.Visible;
        Status.VerticalAlignment = manager ? VerticalAlignment.Bottom : VerticalAlignment.Top;
        Status.Margin = manager ? new Thickness(0, 0, 0, 96) : new Thickness(0, 6, 0, 0);
        Status.Severity = severity;
        Status.Message = DriveClient.Display(T(message));
        Status.IsOpen = true;
        if (severity is InfoBarSeverity.Success or InfoBarSeverity.Informational) _dismissStatus.Start();
    }

    private static string ErrorMessage(Exception error) => error switch
    {
        InvalidOperationException or InvalidDataException when Locale.Current==0 || Locale.Known(error.Message) => T(error.Message),
        InvalidOperationException when error.Message.StartsWith("ошибка TDLib ",StringComparison.Ordinal)
            => "TDLib " + error.Message.Split(' ')[^1],
        JsonException or FormatException => "Не удалось прочитать ответ TFS. Проверьте версию приложения.",
        UnauthorizedAccessException => "Нет доступа к выбранному файлу или папке.",
        IOException => "Не удалось завершить операцию. Проверьте доступ к файлам и соединение с TFS.",
        _ => T("Не удалось выполнить операцию. Повторите попытку.")
    };

    private async Task Run(string label, Func<Task> task)
    {
        if (_busy) return;
        _busy = true;
        Manager.IsHitTestVisible = false;
        if(label!="Загружаем ещё…") Status.IsOpen = false;
        LanguagePicker.IsEnabled = false;
        TaskLabel.Text = T(label);
        // Avoid flashing the progress indicator for operations that finish in one frame.
        var reveal = DispatcherQueue.CreateTimer();
        reveal.IsRepeating = false;
        reveal.Interval = TimeSpan.FromMilliseconds(150);
        reveal.Tick += (_, _) => Progress.Opacity = 1;
        Progress.Opacity = 0;
        reveal.Start();
        Progress.Visibility = Visibility.Visible;
        Activity.IsIndeterminate = true;
        try { await task(); }
        catch (Exception ex) { Notify(ErrorMessage(ex), InfoBarSeverity.Error); }
        finally
        {
            reveal.Stop();
            Activity.IsIndeterminate = false;
            Progress.Visibility = Visibility.Collapsed;
            Progress.Opacity = 1;
            Manager.IsHitTestVisible = true;
            LanguagePicker.IsEnabled = true;
            _busy = false;
        }
    }

    private void UpdateSettings()
    {
        bool env = Credentials.EnvironmentPair() is not null;
        bool saved = SettingsStore.HasSaved;
        EnvironmentLabel.Text = (Test ? Network + "  ·  " : "") + T(env ? "Параметры из окружения" :
            saved ? "Параметры сохранены в Windows" : "Нужны API ID и API Hash");
        SettingsHelp.Text = T(env ? "Параметры API заданы в окружении." :
            saved ? "Параметры защищены Windows. Для замены удалите сохранённые." :
            "Получите API ID и API Hash на my.telegram.org в разделе API development tools. Храните их в тайне.");
        ExplorerButton.Content=T(ExplorerIntegration.Installed ? "Убрать из Проводника" : "Добавить в Проводник");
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
        LanguagePicker.IsEnabled = false;
        _busy = _authenticating = true;
        _cancelled = false;
        _enteredPassword = false;
        LoginNetwork.Text = Network;
        LoginNetwork.Visibility = VisibleIf(Test);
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
            LanguagePicker.IsEnabled = true;
            ClearAuthentication();
        }

        ReadHistory();
        ShowPage(Manager);
        AppId.Text = AppHash.Password = "";
        UpdateAccount();
        await Run("Загружаем список документов…", async () =>
        {
            if (remember)
            {
                try { await SettingsStore.SaveAsync(pair); }
                catch { Notify("Вход выполнен, но Windows не сохранила параметры API.", InfoBarSeverity.Warning); }
            }
            await LoadTargets();
            if(!await ResumeSpace()) await LoadPage(false);
        });
        await ProcessPending();
    }

    private void ClearAuthentication()
    {
        QrImage.Source = null;
        LoginRing.IsActive = false;
        LoginRing.Visibility = QrStep.Visibility = PasswordStep.Visibility = Visibility.Collapsed;
        TwoFactor.Password = "";
        PasswordError.Visibility=Visibility.Collapsed;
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
        PasswordError.Visibility=VisibleIf(_enteredPassword);
        PasswordStep.Visibility = Visibility.Visible;
        TwoFactor.Focus(FocusState.Programmatic);
        _password = new(TaskCreationOptions.RunContinuationsAsynchronously);
        return _password.Task;
    }

    private void PasswordChanged(object sender, RoutedEventArgs args)
    {
        if(ConfirmPassword==null) return;
        ConfirmPassword.IsEnabled=TwoFactor.Password.Length>0;
        if(ConfirmPassword.IsEnabled) PasswordError.Visibility=Visibility.Collapsed;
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

    private async Task SwitchChatAsync(Target target)
    {
        EnsureSpaceCanSwitch();
        var selected = await Client.SelectAsync(target.Id);
        ResetComparison();
        // The adapter now targets this chat. Keep the previous title and list
        // together until we have the first page, with input suspended by Run.
        StopSync();
        Listing? page = null;
        try { page = await ReadPage(selected.Id, null, ""); }
        finally
        {
            _destination = selected;
            _targets[_targets.FindIndex(t => t.Id == selected.Id)] = selected;
            RebuildPicker();
            if (page == null)
            {
                // Never leave old message IDs actionable against the new chat.
                ClearListing();
                Empty.Text = T("Не удалось загрузить список. Нажмите «Обновить».");
            }
        }
        await PresentPage(page, false, "", resetSearch: true);
    }

    private async Task<Listing> ReadPage(long chat, long? before, string query)
    {
        var rows = new List<DriveFile>();
        for (int attempt=0;attempt<5;attempt++)
        {
            var page = await Client.ListAsync(before,chat,query);
            rows.AddRange(page.Files.Where(f=>f.Visible));
            if (page.Next == before) { before=null; break; }
            before = page.Next;
            // The caption and document searches can end on different IDs.
            // Fill a reasonable viewport before deferring to scrolling.
            if (rows.Count>=32 || before==null) break;
        }
        return new Listing(rows.DistinctBy(f=>f.Id).ToList(), before);
    }

    private async Task LoadPage(bool append, string? search = null, bool resetSearch=false)
    {
        if (append && _next is null) return;
        string query = append ? _query : search ?? _query;
        var page = await ReadPage(_destination.Id, append ? _next : null, query);
        await PresentPage(page, append, query, resetSearch);
    }

    private async Task PresentPage(Listing page, bool append, string query, bool resetSearch = false)
    {
        _query = query;
        if (!append) { _files.Clear(); _fileScroll?.ChangeView(null,0,null,true); }
        var seen = _files.Select(x => x.Id).ToHashSet();
        _files.AddRange(page.Files.Where(x => seen.Add(x.Id)));
        _next = page.Next;
        if (resetSearch) Search.Text = "";
        Filter();
        if (_comparisonFolder!=null) await UpdateComparison();
        if (_destination.Id==0 || _used.Contains(_destination.Id)) await IndexFiles(_destination,page.Files);
    }

    private void Filter()
    {
        string query = Search.Text.Trim();
        bool submitted = query == _query;
        UpdateSection();
        var rows=Rows().Where(f=>f.IsBackup==_backupsOnly).ToList();
        var matches=rows.Where(f=>(submitted && !f.LocalOnly) || f.Name.Contains(query,StringComparison.OrdinalIgnoreCase)
                || f.DisplayName.Contains(query,StringComparison.OrdinalIgnoreCase)
                || f.DisplayPath.Contains(query,StringComparison.OrdinalIgnoreCase)).ToList();
        // Preserve the viewport and current selection when refreshing an
        // unchanged prefix or appending another page.
        if (_visibleChat == _destination.Id && _visibleLanguage == Locale.Current &&
            Files.ItemsSource is ObservableCollection<DriveFile> existing &&
            existing.Count <= matches.Count && existing.SequenceEqual(matches.Take(existing.Count)))
        {
            for (int i = existing.Count; i < matches.Count; i++) existing.Add(matches[i]);
        }
        else
        {
            _visibleChat = _destination.Id;
            _visibleLanguage = Locale.Current;
            var selected=Selected;
            Files.ItemsSource = new ObservableCollection<DriveFile>(matches);
            if(selected!=null) Files.SelectedItem=matches.FirstOrDefault(x=>x.Id==selected.Id && x.Name==selected.Name);
        }
        if(submitted && _next.HasValue) QueueNextPage();
        Empty.Visibility = VisibleIf(matches.Count == 0);
        Empty.Text = T(!DestinationActive ? AccessChanged : !submitted ? "Нажмите Enter для поиска во всём чате." :
            query.Length > 0 && !_next.HasValue ? "Совпадений нет." :
            _next.HasValue ? "Загружаем ещё…" : _backupsOnly ? "Копий пока нет. Нажмите «Создать копию»." : "Перетащите файлы сюда.");
        FileCount.Text = T("Показано {0} из {1}",matches.Count,rows.Count);
        UpdateFileActions();
    }

    private async void SearchChanged(object sender, TextChangedEventArgs e)
    {
        if (Files is null) return;
        Filter();
        if (Search.Text.Length == 0 && _query.Length != 0 && !_busy && _session != null)
            await Run("Обновляем список…", () => LoadPage(false,""));
    }

    private async void SearchKey(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        e.Handled = true;
        if (_session is null || _busy) return;
        string query = Search.Text.Trim();
        await Run("Поиск файлов", () => LoadPage(false,query));
        Search.Focus(FocusState.Programmatic);
    }
    private void SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (OpenButton is not null) UpdateFileActions();
    }

    private async void Refresh(object sender, RoutedEventArgs e) => await Run("Обновляем список…", async () =>
    {
        await LoadTargets();
        await LoadPage(false,Search.Text.Trim());
        if (_space is {} cloud) await Task.Run(()=>cloud.Refresh());
    });
    private ScrollViewer? _fileScroll;
    private bool _pageQueued;
    private void QueueNextPage()
    {
        if(_pageQueued || App.Smoke || App.Preview || _next==null) return;
        _pageQueued=true;
        var timer=DispatcherQueue.CreateTimer();
        timer.Interval=TimeSpan.FromMilliseconds(160);
        timer.Tick+=async (_,_) =>
        {
            if(_busy) return;
            timer.Stop();
            _pageQueued=false;
            if(_session==null || _next==null || _query!=Search.Text.Trim() || Manager.Visibility!=Visibility.Visible) return;
            var scroll=FindScroll(Files);
            if(scroll!=_fileScroll)
            {
                if(_fileScroll!=null) _fileScroll.ViewChanged-=ListScrolled;
                _fileScroll=scroll;
                if(scroll!=null) scroll.ViewChanged+=ListScrolled;
            }
            if(scroll!=null && scroll.ScrollableHeight-scroll.VerticalOffset>120) return;
            await Run("Загружаем ещё…",()=>LoadPage(true));
        };
        timer.Start();
    }

    private static ScrollViewer? FindScroll(DependencyObject root)
    {
        if(root is ScrollViewer scroll) return scroll;
        for(int i=0;i<Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root);i++)
            if(FindScroll(Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root,i)) is {} found) return found;
        return null;
    }

    private void ListScrolled(object? sender,ScrollViewerViewChangedEventArgs args)
    {
        if(sender is ScrollViewer scroll && scroll.ScrollableHeight-scroll.VerticalOffset<=120) QueueNextPage();
    }

    private Task Preview(DriveFile? file) => file?.LocalOnly==true ? RevealLocal(file) : IsBackup(file)
        ? Run("Восстановление из копии", () => RestoreBackup(file!))
        : Run("Загружаем временную копию…", async () =>
    {
        if (file is null) return;
        string path = DriveClient.CheckedPreviewPath(await Client.OpenAsync(file.Id,_destination.Id), Test);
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
        if (Selected is not { } file || file.LocalOnly) return;
        var picker = new FolderPicker();
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        if (await picker.PickSingleFolderAsync() is not { } folder) return;
        TaskLabel.Text = T("Скачиваем файл…");
        Notify(T("Сохранено в {0}", await Client.SaveAsync(file.Id, folder.Path,_destination.Id)));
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
        if (items.Count==1 && items[0] is StorageFolder dir) await Run("Папка",()=>ConfirmFolder(dir.Path));
        else await Run("Проверяем выбранные файлы…", () => ConfirmUpload(items));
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
        if (!DestinationActive) throw new InvalidOperationException(AccessChanged);
        if (items.Any(x => x is not StorageFile || !Path.IsPathFullyQualified(x.Path)))
            throw new InvalidOperationException("Выберите файлы или одну папку.");
        var paths = items.Select(x => x.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (string path in paths)
        {
            if(Path.GetExtension(path).ToLowerInvariant() is ".tfsjoin" or ".tfschunk")
                throw new InvalidOperationException(T("Служебные файлы TFS нельзя загружать вручную."));
            if (new FileInfo(path).Length > _session.Limit)
                throw new InvalidOperationException(T("Файл {0} превышает лимит {1}.",Path.GetFileName(path), DriveFile.Bytes(_session.Limit))+
                    " "+T("Для отправки по частям используйте синхронизацию папки."));
        }
        var names = new ListView { MaxHeight = 170, SelectionMode = ListViewSelectionMode.None,
            ItemsSource = paths.Select(p => DriveClient.Display(p, 500)).ToArray() };
        var detail = new TextBlock { TextWrapping = TextWrapping.Wrap, Text =
            Destination() + "\n" + T("Имена и файлы будут доступны Telegram и участникам чата.") };
        var box = new StackPanel { Spacing = 14 };
        box.Children.Add(detail);
        box.Children.Add(names);
        var dialog = new ContentDialog { XamlRoot = PageRoot.XamlRoot, FlowDirection=Manager.FlowDirection, Title = T("Отправить файлы ({0})?",paths.Count),
            Content = box, PrimaryButtonText = T("Отправить"), CloseButtonText = T("Отмена") };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        int done = 0;
        try
        {
            foreach (string path in paths)
            {
                TaskLabel.Text = T("Отправляем файл {0} из {1}…",done + 1,paths.Count);
                MarkTransfer(path,"sending");
                var uploaded = await Client.UploadAsync(path,_destination.Id);
                MarkTransfer(path,"sent");
                _files.RemoveAll(x => x.Id == uploaded.Id);
                _files.Insert(0, uploaded);
                RememberTarget();
                await IndexFiles(_destination,[uploaded]);
                done++;
            }
            Search.Text = "";
            if (_query.Length != 0) await LoadPage(false,"");
            else if (_comparisonFolder!=null) await UpdateComparison();
            Notify(T("Отправлено файлов — {0}.",done));
            if (_space is {} cloud)
            {
                try { await Task.Run(()=>cloud.Refresh()); }
                catch { Notify("Обновите список файлов.",InfoBarSeverity.Warning); }
            }
        }
        catch (Exception ex)
        {
            Notify(T("Подтверждено {0} из {1}. Обновите список. {2}",done,paths.Count,ErrorMessage(ex)), InfoBarSeverity.Error);
        }
        finally { _transfers.Clear(); Filter(); }
    }

    private async void Logout(object sender, RoutedEventArgs e) => await Run("Завершаем сессию…", async () =>
    {
        StopSync();
        SettingsStore.Disconnect(Test);
        StopSpace();
        await Client.LogoutAsync();
        _pendingPath=null;
        ResetTargets();
        _client?.Dispose();
        _client = null;
        _session = null;
        ClearListing();
        AccountLabel.Text = "";
        UpdateSettings();
        ShowPage(Welcome);
        Notify("Сессия Telegram завершена.");
    });

    // Test the same manager and picker with synthetic rows and no TDLib session.
    internal void StartPreview()
    {
#if TFS_PREVIEW
        SetupGuides();
        _session = new Session(42, 3_990_000_000, true);
        PageRoot.PreviewKeyDown += async (_, e) =>
        {
            if (e.Key != VirtualKey.F3 || _busy) return;
            e.Handled = true;
            await Run("Резервная копия", () => CreateBackup(@"C:\Demo\Test"));
        };
#endif
        _targets.AddRange([
            new(-10,"Проектная группа","group"),
            new(-20,"Design Studio","group"),
            new(-30,"Совместные документы и материалы проекта","group"),
            new(-40,"Фотографии","group"),
            new(-50,"جلسات تیم","group"),
            new(-60,"设计讨论","group")
        ]);
        _used.UnionWith([-10,-20,-30]);
        ShowPreview(Saved);
    }

    private void ShowPreview(Target target)
    {
        _destination=target;
        RebuildPicker();
        ShowPage(Manager);
        UpdateAccount();
        AccountLabel.Text = (_session == null ? "" : AccountLabel.Text + "  ·  ") + "Offline preview";
        _files.Clear();
        _next = null;
        _query = "";
        _files.Add(new DriveFile(5, "Backup-1234567890abcdef1234567890abcdef.tfsbackup", 42012, 1770568921, true, "saved"));
        _files.Add(new DriveFile(1, "Illustrations.zip", 7623210, 1770568921));
        _files.Add(new DriveFile(2, "Отчёт за октябрь.pdf", 341020, 1770539021));
        _files.Add(new DriveFile(3, "Design system.fig", 14645201, 1770524021));
        _files.Add(new DriveFile(4, "Оценка проекта.xlsx", 56798, 1770404021));
        Search.Text = "";
        Filter();
    }

    internal void CheckLayout()
    {
        if (BrandMark.Source is not BitmapImage { PixelWidth: > 0, PixelHeight: > 0 })
            throw new InvalidDataException("Title bar logo did not load");
        if (AppWindow.Presenter is not OverlappedPresenter {IsResizable:false, IsMaximizable:false})
            throw new InvalidOperationException("Window should be fixed");
        for (int language=0; language<Locale.Codes.Length; language++)
        {
            ApplyLanguage(language,false);
            CheckManagerLayout();
        }
        StartPreview();
        PrepareTargets(TargetPicker,EventArgs.Empty);
        TargetSearch.Text="  STUDIO ";
        ShowMatchingTargets();
        if (TargetRows.Items.Count!=1 || TargetRows.Items[0] is not TargetOption { Target.Id:-20 })
            throw new InvalidOperationException("Group search did not match the expected ID");
        TargetSearch.Text="unmatched";
        ShowMatchingTargets();
        if (NoTargets.Visibility!=Visibility.Visible || TargetRows.Items.Count!=0)
            throw new InvalidOperationException("Missing empty state");
        ClearTargets(TargetPicker,EventArgs.Empty);
        App.Record("Group picker search ready");
    }

    private void CheckManagerLayout()
    {
        ShowPage(Manager);
        _files.Clear();
        _files.Add(new DriveFile(1, new string('W', 220) + ".pdf", 10240, 100000));
        _next = 1;
        Filter();
        Files.SelectedIndex = 0;
        PageRoot.UpdateLayout();
        CheckAxes();
        CheckBackupActions();
        foreach (var item in new FrameworkElement[] { Manager, Search, RefreshButton, TargetPicker, SyncFolderButton, Files, SaveButton, OpenButton })
        {
            var origin = item.TransformToVisual(PageRoot).TransformPoint(new Windows.Foundation.Point());
            App.Record($"{item.Name} x={origin.X} width={item.ActualWidth} viewport={PageRoot.ActualWidth}");
            var end = item.TransformToVisual(PageRoot).TransformPoint(new Windows.Foundation.Point(item.ActualWidth, item.ActualHeight));
            if (item.ActualWidth < 1 || item.ActualHeight < 1 || Math.Min(origin.X,end.X) < -1 || Math.Max(origin.X,end.X)>PageRoot.ActualWidth+1 || end.Y>PageRoot.ActualHeight+1)
                throw new InvalidOperationException($"Layout clipped: {item.Name}");
        }
        CheckLoadingGeometry();
    }
}
