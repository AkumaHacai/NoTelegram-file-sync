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
    private CancellationTokenSource? _loginCheck;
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
        BrandVersion.Text=$"v{Updates.DisplayVersion}";
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Brand", "NoTFS.ico"));
        App.Record("Main window XAML ready");
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(DragArea);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        SetupVisuals();
        Files.Loaded+=(_,_)=>QueueNextPage();
        Files.ContainerContentChanging+=(_,args)=>
        {
            if(args.InRecycleQueue) return;
            args.ItemContainer.FlowDirection=Files.FlowDirection;
            if(args.ItemIndex+3>=Files.Items.Count) QueueNextPage();
        };
        Status.CloseButtonClick+=(_,_)=>AcknowledgeNotice();
        _dismissStatus = DispatcherQueue.CreateTimer();
        _dismissStatus.Interval = TimeSpan.FromSeconds(7);
        _dismissStatus.IsRepeating = false;
        _dismissStatus.Tick += (_, _) => Status.IsOpen = false;

        AppWindow.Closing += async (_, e) =>
        {
            if(_quitting) return;
            if(_background && _tray?.Visible==true)
            {
                e.Cancel=true;
                if(!_confirming && !OpenDialog) AppWindow.Hide();
                return;
            }
            if (_authenticating) { BeginClosing(); AbortAuthentication(); return; }
            if (!_busy && !_transfers.Active && _spaces.Count==0 && _trees.Count==0 && _catalogs.Count==0 &&
                _writingWaits is not {IsCompleted:false} && _shortcutWork.IsCompleted) { BeginClosing(); return; }
            e.Cancel = true;
            if(_busy || _transfers.Active) { Notify("Дождитесь окончания операции перед закрытием окна.", InfoBarSeverity.Warning); return; }
            BeginClosing();
            await Run("Завершаем операции с папкой…",StopProviders);
            DispatcherQueue.TryEnqueue(Close);
        };
        Closed += (_, _) => { _explorerReady=false; _dismissStatus.Stop(); StopSync(all:true); foreach(var space in _spaces.Values) space.Dispose(); foreach(var tree in _trees.Values) tree.Dispose(); _client?.Dispose(); };
        Closed += (_, _) => _updateLifetime.Cancel();
        _transfers.Changed+=RenderQueue;
        _transfers.Changed+=FinishWaits;
        _transfers.Changed+=TryResumeWaits;
        _transfers.Describe=ex=>DriveClient.Display(T(ErrorMessage(ex)));
        AppId.TextChanged+=(_,_)=>FieldError(AppId,AppIdError,false);
        AppHash.PasswordChanged+=(_,_)=>FieldError(AppHash,AppHashError,false);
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
        WelcomeInfo.Visibility = Welcome.Visibility;
        Viewport.Visibility = VisibleIf(page != Manager);
        Status.IsOpen = false;
        if (changed && page != Manager) Viewport.ChangeView(0, 0, null, true);
        if(changed && PageRoot.ActualWidth>0)
            ArrangeWorkspace(PageRoot.ActualWidth,PageRoot.ActualHeight);
    }

    private void Notify(string message, InfoBarSeverity severity = InfoBarSeverity.Success, string? title = null,
        [System.Runtime.CompilerServices.CallerMemberName] string command="",long? chat=null)
    {
        _dismissStatus.Stop();
        bool manager = Manager.Visibility == Visibility.Visible;
        Status.VerticalAlignment = manager ? VerticalAlignment.Bottom : VerticalAlignment.Top;
        Status.Margin = manager ? new Thickness(0, 0, 0, 96) : new Thickness(0, 6, 0, 0);
        Status.Severity = severity;
        Status.ActionButton = null;
        Status.Title = title == null ? "" : DriveClient.Display(title,120);
        Status.Message = DriveClient.Display(T(message));
        Status.IsOpen = true;
        _shownError=null;
        if(TransferJob.Current.Value==null)
        {
            var key=(chat??_destination.Id,command);
            if(severity==InfoBarSeverity.Error) { _noticeErrors.Add(key); _shownError=key; }
            if(severity==InfoBarSeverity.Success) _noticeErrors.Remove(key);
        }
        RefreshTray();
        if (severity is InfoBarSeverity.Success or InfoBarSeverity.Informational) _dismissStatus.Start();
    }

    private static string PartError(string? reason,long part) => T(reason switch
        {
            "missing" => "Часть №{0} не найдена.",
            "changed" => "Часть №{0} изменилась.",
            "corrupt" => "Часть №{0} повреждена.",
            "access" => "Нет доступа к части №{0}.",
            "network" => "Не удалось получить часть №{0}. Повторите попытку.",
            "throttled" => "Telegram ограничил запросы. Проверьте часть №{0} позже.",
            _ => "Часть №{0} недоступна."
        },part);

    private static string ErrorMessage(Exception error) => error switch
    {
        _ when RestoreProblem.From(error) is {Part:>0} problem => PartError(problem.RestoreFailure,problem.Part.Value),
        TemporaryDriveException {Message:ProxyProfile.NoRoute or ProxyProfile.TgWsMissing or ProxyProfile.SystemMissing
            or "Telegram ещё не загрузил чат."} => T(error.Message),
        TemporaryDriveException => T("Telegram не ответил. Проверьте сеть и прокси."),
        InvalidOperationException or InvalidDataException when Locale.Current==0 || Locale.Known(error.Message) => T(error.Message),
        InvalidOperationException when error.Message.StartsWith("ошибка TDLib ",StringComparison.Ordinal)
            => "TDLib " + error.Message.Split(' ')[^1],
        JsonException or FormatException => "Не удалось прочитать ответ NoTFS. Проверьте версию приложения.",
        UnauthorizedAccessException => "Нет доступа к выбранному файлу или папке.",
        IOException => "Не удалось завершить операцию. Проверьте доступ к файлам и соединение с NoTFS.",
        _ => T("Не удалось выполнить операцию. Повторите попытку.")
    };

    // Only commands that would mutate the active TDLib request are gated.
    // Local search, tabs, scrolling, selection and settings stay interactive.
    private void SetTransferControls(bool running)
    {
        foreach(var button in new Button[]{LogoutButton,UploadButton,BackupButton,AddFolderButton,SpaceButton,
            DriveFolderButton,LocalFolderButton,TopicButton,RefreshButton,SaveButton,OpenButton})
            button.IsEnabled=!running;
        TargetPicker.IsEnabled=!running;
        if(Status.ActionButton is Button {Tag:CloudFolder or ScheduleItem} action) action.IsEnabled=!running;
        if(!running)
        {
            UpdateTargetButton();
            UpdateFileActions();
        }
    }

    private async Task Run(string label, Func<Task> task,
        [System.Runtime.CompilerServices.CallerMemberName] string command="")
    {
        if (_busy) return;
        long chat=_destination.Id;
        _busy = true;
        SetTransferControls(true);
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
        Activity.IsActive=true;
        Activity.Value=0;
        Activity.IsIndeterminate = true;
        try
        {
            await task();
            if((!Status.IsOpen || Status.Severity!=InfoBarSeverity.Error) && _noticeErrors.Remove((chat,command)))
                RefreshTray();
        }
        catch (Exception ex) { Notify(ErrorMessage(ex),InfoBarSeverity.Error,command:command,chat:chat); }
        finally
        {
            reveal.Stop();
            Activity.IsActive=false;
            Activity.IsIndeterminate = false;
            Progress.Visibility = Visibility.Collapsed;
            Progress.Opacity = 1;
            _busy = false;
            SetTransferControls(false);
            LanguagePicker.IsEnabled = true;
            _dialogReady?.TrySetResult();
            _dialogReady=null;
            if(_pendingPath!=null && !_processingPath && _explorerReady && !_quitting)
                DispatcherQueue.TryEnqueue(()=>_=ProcessPending());
            TryResumeWaits();
        }
    }

    private const string EnvironmentAndSavedHelp="Для входа используются переменные окружения. Кнопка ниже удалит только данные, сохранённые в Windows.";

    private void UpdateSettings() => ShowCredentialSource(Credentials.EnvironmentPair() is not null, SettingsStore.HasSaved);

    private void ShowCredentialSource(bool env,bool saved)
    {
        var hint = env ? T("Параметры из окружения") :
            saved ? "" : T("Сначала укажите API ID и API Hash, затем войдите по QR-коду.");
        EnvironmentLabel.Text = Test ? (hint.Length==0 ? Network : Network+"\n"+hint) : hint;
        EnvironmentLabel.Visibility = VisibleIf(EnvironmentLabel.Text.Length>0);
        SettingsHelp.Text = T(env && saved ? EnvironmentAndSavedHelp :
            env ? "Параметры API заданы в окружении." :
            saved ? "Параметры защищены Windows. Для замены удалите сохранённые." :
            "Скопируйте API ID и API Hash с сайта Telegram. Никому их не передавайте.");
        ApiSite.Visibility = InputFields.Visibility = VisibleIf(!env && !saved);
        Forget.Visibility = VisibleIf(saved);
    }

    private void SettingsClick(object sender, RoutedEventArgs e) { UpdateSettings(); ShowPage(Settings); }
    private void BackHome(object sender, RoutedEventArgs e)
    {
        AppId.Text = AppHash.Password = "";
        FieldError(AppId,AppIdError,false);
        FieldError(AppHash,AppHashError,false);
        ShowPage(Welcome);
    }
    private void NetworkChanged(object sender, RoutedEventArgs e) => UpdateSettings();
    private void ForgetClick(object sender, RoutedEventArgs e)
    {
        try { SettingsStore.Forget(); UpdateSettings(); }
        catch { Notify("Не удалось удалить сохранённые параметры.", InfoBarSeverity.Error); }
    }

    private const string ApiHelpTitle="Как получить API ID и API Hash";
    private const string CisGuideTitle="Памятка для СНГ";

    private ContentDialog ApiHelpDialog()
    {
        var body=new StackPanel { Spacing=10, MaxWidth=440 };
        var dialog=FolderDialog(ApiHelpTitle,body,"");
        dialog.CloseButtonText=T("Закрыть");
        bool regional=false;
        SetApiHelpPage(dialog,regional);
        dialog.SecondaryButtonClick+=(_,args)=>
        {
            args.Cancel=true;
            regional=!regional;
            SetApiHelpPage(dialog,regional);
        };
        return dialog;
    }

    private static void SetApiHelpPage(ContentDialog dialog,bool regional)
    {
        var scroll=(ScrollViewer)dialog.Content;
        var body=(StackPanel)scroll.Content;
        body.Children.Clear();
        dialog.Title=T(regional?CisGuideTitle:ApiHelpTitle);
        dialog.SecondaryButtonText=T(regional?"Назад":CisGuideTitle);
        void Line(string text,bool heading=false) => body.Children.Add(Note(T(text),heading));
        if(!regional)
        {
            Line("1. Войдите на my.telegram.org по номеру телефона. Код придёт в Telegram. Введите его только на этом сайте.");
            Line("2. Откройте API development tools. Если приложения ещё нет, заполните форму. Скопируйте API ID и API Hash в NoTFS.");
            Line("3. Нажмите «Продолжить вход». На телефоне откройте настройки Telegram. В разделе «Устройства» нажмите «Подключить устройство» и отсканируйте QR-код.");
        }
        Line("Сайт не открывается?",true);
        Line(regional
            ? "Откройте my.telegram.org на телефоне через мобильный интернет. Если на ПК уже настроен zapret, проверьте доступ с ним без WARP."
            : "Попробуйте другую сеть, например мобильный интернет. Прокси в NoTFS действует только в приложении.");
        Line("Ошибка при создании приложения?",true);
        Line("VPN и WARP могут помешать выдаче API ID. Если это безопасно, попробуйте подключиться напрямую.");
        if(regional)
        {
            Line("Если Telegram просит подождать, повторите попытку через указанное время.");
            Line("Данные получены, но NoTFS не подключается?",true);
            Line("Сверьте API ID и API Hash. Выключите тестовую сеть. В разделе «Прокси» выберите «Автоматически» и нажмите «Проверить». Это не меняет настройки браузера.");
            Line("Не отправляйте никому код входа, QR-код, API Hash и пароли.");
        }
        if(scroll.IsLoaded) scroll.ChangeView(null,0,null,true);
    }

    private async void ApiHelpClick(object sender,RoutedEventArgs args)
    {
        if(!_busy) await ApiHelpDialog().ShowAsync();
    }

    private static void FieldError(Control field,TextBlock hint,bool invalid)
    {
        hint.Visibility=VisibleIf(invalid);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(field,invalid?hint.Text:"");
    }

    private bool ValidateManual(Credentials pair)
    {
        bool id=pair.ValidId(), hash=pair.ValidHash();
        FieldError(AppId,AppIdError,!id);
        FieldError(AppHash,AppHashError,!hash);
        if(id && hash) return true;
        Status.IsOpen=false;
        Control first=id?AppHash:AppId;
        first.Focus(FocusState.Programmatic);
        return false;
    }

    private async void BeginLogin(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if(!ReferenceEquals(sender,this)) { _resumeLogin=false; PlanRecovery(); }
        var pair = Credentials.EnvironmentPair();
        bool saved = SettingsStore.HasSaved;
        bool manual = pair is null && !saved;
        if (manual && Settings.Visibility != Visibility.Visible) { ShowPage(Settings); return; }
        if (manual)
        {
            pair=new Credentials(AppId.Text.Trim(),AppHash.Password.Trim());
            if(!ValidateManual(pair)) return;
        }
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
        using var check=new CancellationTokenSource();
        _loginCheck=check;
        bool prompted=false;
        try
        {
            pair ??= await SettingsStore.ReadAsync();
            pair.Validate();
            var store=ConnectionStore.ForDesktop(PreferencesDirectory,Test);
            var choice=await store.Load();
            _automatic=choice==ProxyProfile.Auto;
            if(_automatic)
            {
                LoginNetwork.Text=(Test?Network+"\n":"")+T("Подбираем подключение к Telegram…");
                LoginNetwork.Visibility=Visibility.Visible;
            }
            void Prompted()
            {
                prompted=true;
                _resumeLogin=false;
                PlanRecovery();
            }
            Task<Session> Login(ProxyProfile? route)
            {
                _client?.Dispose();
                _client=DriveClient.Connect(pair,Test);
                if(_automatic) LoginNetwork.Text=(Test?Network+"\n":"")+ConnectionText(route);
                return _client.LoginAsync(bytes=>{ Prompted(); return DisplayQr(bytes); },
                    ()=>{ Prompted(); return PasswordPrompt(); },route,verify:_automatic);
            }
            (_session,_connectedProxy)=await store.SignIn(choice,Login,()=>prompted,check.Token);
            if (_cancelled) throw new OperationCanceledException();
            var dispatcher=DispatcherQueue;
            _client!.ObserveProvider=(chat,name,sending,cancel)=>
            {
                var ready=new TaskCompletionSource<Task<TransferJob>>(TaskCreationOptions.RunContinuationsAsynchronously);
                if(!dispatcher.TryEnqueue(()=>
                {
                    var target=_targets.FirstOrDefault(t=>t.Id==chat);
                    ready.SetResult(_transfers.AdmitProvider(chat,target==null?CurrentChatLabel(chat):TargetLabel(target),
                        WithName(sending?"Отправляется":"Скачать",DriveClient.Display(name)),cancel,reading:!sending));
                })) ready.SetCanceled();
                return ready.Task.Unwrap();
            };
        }
        catch (Exception ex)
        {
            _client?.Dispose();
            _client = null;
            _session = null;
            _connectedProxy = null;
            _automatic = false;
            ShowPage(manual || saved ? Settings : Welcome);
            LoginFailed(ex,prompted);
            if (!_cancelled)
            {
                Notify(ErrorMessage(ex), InfoBarSeverity.Error);
                if (ex is TemporaryDriveException || ex.Message is ProxyProfile.SystemMissing or ProxyProfile.TgWsMissing or
                    ProxyProfile.InvalidStore or ProxyProfile.Invalid or ProxyProfile.ApplyFailed)
                {
                    var edit=new Button { Content=T("Прокси") };
                    edit.Click+=ProxyClick;
                    Status.ActionButton=edit;
                }
            }
            return;
        }
        finally
        {
            _loginCheck=null;
            _busy = _authenticating = false;
            LanguagePicker.IsEnabled = true;
            ClearAuthentication();
        }

        _resumeLogin=false;
        PlanRecovery();
        _noticeErrors.Clear();
        _shownError=null;
        RefreshTray();
        _stopping=false;
        ReadHistory();
        ShowPage(Manager);
        AppId.Text = AppHash.Password = "";
        UpdateAccount();
        await Run("Загружаем список документов…", async () =>
        {
            await LoadAvatar();
            if (remember)
            {
                try { await SettingsStore.SaveAsync(pair); }
                catch { Notify("Вход выполнен, но Windows не сохранила параметры API.", InfoBarSeverity.Warning); }
            }
            if((_background || _signIn) && !App.Smoke && !App.Preview) SaveResumeMarker();
            await LoadJobHistory();
            await LoadWaits();
            await LoadBackupRules();
            await ResumeTrees();
            // A temporary error loading the document list must not disable
            // local schedules for the rest of the session.
            try { if(!await ResumeSpace()) await LoadPage(false); }
            finally { await LoadSyncRules(); }
        });
        if(_session!=null)
        {
            _explorerReady=true;
            RefreshTray();
            TryResumeWaits();
            await RefreshExplorerFolders(force:true);
        }
        if(_session is {CleanupPending:true})
            Notify("Остались временные копии файлов. NoTFS повторит очистку при следующем входе.",InfoBarSeverity.Warning);
        if(_session!=null && !Client.DirectoryLoaded) _=WarmDirectory(Client);
        else if(_session!=null) _=WarmPages(Client);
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

    private async Task LoadAvatar()
    {
        Avatar.ProfilePicture=null;
        if(_session?.Profile?.Avatar is not {Length:>0 and <=700000} data) return;
        try
        {
            using var stream=new InMemoryRandomAccessStream();
            await stream.WriteAsync(Convert.FromBase64String(data).AsBuffer());
            stream.Seek(0);
            var bitmap=new BitmapImage{DecodePixelWidth=96};
            await bitmap.SetSourceAsync(stream);
            Avatar.ProfilePicture=bitmap;
        }
        catch(Exception) { /* Initials remain available for missing or damaged photos. */ }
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
        _resumeLogin=false;
        PlanRecovery();
        _loginCheck?.Cancel();
        _password?.TrySetCanceled();
        _client?.AbortLogin();
    }

    private void CancelLogin(object sender, RoutedEventArgs e) => AbortAuthentication();

    private Task SwitchChatAsync(Target target) => SwitchChatAsync(target.Id);

    private async Task SwitchChatAsync(long chat)
    {
        InvalidateListing();
        var selected = await Client.SelectAsync(chat);
        ResetComparison();
        // The adapter now targets this chat. Keep the previous title and list
        // together until we have the first page, with input suspended by Run.
        Listing? page = null;
        try { page = await ReadPage(selected.Id, null, ""); }
        finally
        {
            ResetCloudView();
            _destination = selected;
            if(_space!=null) TrackCloud();
            if(_folder!=null) _comparisonFolder=_folder;
            UpdateTarget(selected);
            RebuildPicker();
            UpdateAccount();
            if (page == null)
            {
                // Never leave old message IDs actionable against the new chat.
                ClearListing();
                Empty.Text = T("Не удалось загрузить список. Нажмите «Обновить».");
            }
        }
        await PresentPage(page, false, "", resetSearch: true);
        if(selected.SameDestination(_destination)) ShowFolderDecision();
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

    private async Task PresentPage(Listing page, bool append, string query, bool resetSearch = false, string[]? paths = null, Listing? first=null)
    {
        var target=_destination;
        var cache=first??page;
        if(!append && query.Length==0) CacheFirstPage(target.Id,new([..cache.Files],cache.Next));
        _query = query;
        if (!append) { _files.Clear(); if(first==null) _fileScroll?.ChangeView(null,0,null,true); }
        var seen = _files.Select(x => x.Id).ToHashSet();
        _files.AddRange(page.Files.Where(x => seen.Add(x.Id)));
        _next = page.Next;
        if (resetSearch) Search.Text = "";
        Filter(keepPosition:first!=null);
        if (_comparisonFolder!=null) await UpdateComparison(paths);
        if (_destination.Id!=target.Id) return;
        if (!append && _space is {} cloud) await PrimeStates(cloud);
        if (target.Id==0 || _used.Contains(target.Id) || _pendingSpaces.ContainsKey(target.Id) || _space!=null)
            _=IndexFiles(target,page.Files);
    }

    private void Filter(bool keepPosition=false)
    {
        string query = Search.Text.Trim();
        bool submitted = query == _query;
        UpdateSection();
        var all=Rows();
        var rows=all.Where(f=>f.IsBackup==_backupsOnly).ToList();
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
            DriveFile? anchor=keepPosition && Files.ItemsPanelRoot is ItemsStackPanel panel &&
                panel.FirstVisibleIndex>=0 && panel.FirstVisibleIndex<Files.Items.Count
                ? Files.Items[panel.FirstVisibleIndex] as DriveFile : null;
            Files.ItemsSource = new ObservableCollection<DriveFile>(matches);
            if(selected!=null) Files.SelectedItem=matches.FirstOrDefault(x=>x.Id==selected.Id && x.Name==selected.Name);
            if(anchor!=null && matches.FirstOrDefault(f=>f.Id==anchor.Id && f.Name==anchor.Name) is {} row)
                Files.ScrollIntoView(row,ScrollIntoViewAlignment.Leading);
        }
        if(submitted && _next.HasValue) QueueNextPage();
        Empty.Visibility = VisibleIf(matches.Count == 0);
        Empty.Text = T(!DestinationActive ? AccessChanged : !submitted ? "Нажмите Enter для поиска во всём чате." :
            query.Length > 0 && !_next.HasValue ? "Совпадений нет." :
            _next.HasValue ? "Загружаем ещё…" : _backupsOnly ? "Копий пока нет. Нажмите «Создать копию»." : "Перетащите файлы сюда.");
        int local=matches.Count(f=>f.LocalOnly);
        FileCount.Text=local>0 ? T(_next.HasValue?"В списке {0}, на ПК {1}, есть ещё":"В списке {0}, на ПК {1}",matches.Count,local) :
            T(Listing.CountLabel(matches.Count,rows.Count,_next.HasValue),matches.Count,rows.Count);
        int files=_backupsOnly ? all.Count(f=>!f.IsBackup) : rows.Count;
        int shown=_backupsOnly ? files : matches.Count;
        TabCount.Text=CompactCount(shown,files,_next.HasValue);
        string count=_backupsOnly ? T(Listing.CountLabel(files,files,_next.HasValue),files,files) : FileCount.Text;
        ToolTipService.SetToolTip(FilesTab,count);
        ToolTipService.SetToolTip(BackupsTab,_backupsOnly ? FileCount.Text : null);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(FilesTab,count);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(BackupsTab,_backupsOnly ? FileCount.Text : "");
        UpdateFileActions();
    }

    private async void SearchChanged(object sender, TextChangedEventArgs e)
    {
        if (Files is null) return;
        Filter();
        if (string.IsNullOrWhiteSpace(Search.Text) && RequestedQuery.Length != 0 && _session != null && !_authenticating)
            await BrowsePage(false,"");
    }

    private async void SearchKey(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        e.Handled = true;
        if (_session is null || _busy) return;
        string query = Search.Text.Trim();
        await BrowsePage(false,query);
    }
    private void SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (OpenButton is not null) UpdateFileActions();
    }

    private async void Refresh(object sender, RoutedEventArgs e)
    {
        if(_busy || _session==null) return;
        if(_resumePending) await Run("Обновляем список…",async ()=>{await ResumeSpace();});
        else await BrowsePage(false,Search.Text.Trim(),true);
    }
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
            if(_busy || _readingQuery!=null) return;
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
            await BrowsePage(true,_query);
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

    private Task Preview(DriveFile? file)
    {
        if(file==null || _busy) return Task.CompletedTask;
        if(file.LocalOnly) return RevealLocal(file);
        if(IsBackup(file)) return Run("Восстановление из копии",()=>RestoreBackup(file));
        if(file.Restricted) return Run("Выберите папку для сохранения…",()=>SaveDocument(_destination,file));
        OpenDocument(_destination,file);
        return Task.CompletedTask;
    }

    private void OpenDocument(Target target,DriveFile file)
    {
        if(file.Restricted) throw new InvalidOperationException("Скачать без запуска");
        var test=Test;
        Schedule(target,WithName("Открыть",file.DisplayName),async job=>
        {
            await VerifySelection(target,file);
            string path=DriveClient.CheckedPreviewPath(await Client.OpenAsync(file.Id,target.Id),test);
            var local=await StorageFile.GetFileFromPathAsync(path);
            job.Token.ThrowIfCancellationRequested();
            if(!await Launcher.LaunchFileAsync(local))
                throw new InvalidOperationException("Windows не удалось открыть файл. Сохраните его в папку.");
            Notify("Временная копия открыта. Правки не синхронизируются.");
        });
    }

    private async void DoubleClickFile(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (e.OriginalSource is FrameworkElement { DataContext: DriveFile file }) await Preview(file);
    }

    private async void FileKey(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter) { e.Handled = true; await Preview(Selected); }
    }

    private async void OpenSelected(object sender, RoutedEventArgs e) => await Preview(Selected);

    private async void Save(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } file || file.LocalOnly) return;
        var target=_destination;
        await Run("Выберите папку для сохранения…",()=>SaveDocument(target,file));
    }

    private async Task SaveDocument(Target target,DriveFile file)
    {
        if(file.Restricted && await RestrictedFilesDialog(target.Id,file.Mine?_session!.Account:null,[file.DisplayPath],download:true)
            .ShowAsync()!=ContentDialogResult.Primary) return;
        long? Other(string dest)=>FolderSafety.OtherChat(dest,target.Id,
            _folders.Select(p=>(p.Key,p.Value))
                .Concat(_spaces.Where(p=>p.Value.SelectedFolder).Select(p=>(p.Key,p.Value.Root)))
                .Concat(_pendingSpaces.Values.Where(b=>b.Selected).Select(b=>(b.Chat,b.Root))));
        string path;
        long? approved;
        while(true)
        {
            if(await PickFolderAsync() is not {} selected) return;
            path=selected;
            approved=Other(path);
            if(approved is not {} chat) break;
            var body=new StackPanel{Spacing=10};
            body.Children.Add(Note(T("После сохранения NoTFS может отправить этот файл в другой чат.")));
            body.Children.Add(Note(CurrentChatLabel(chat),true));
            body.Children.Add(PathText(path));
            var warning=FolderDialog("Сохранить в подключённую папку?",body,"Сохранить здесь");
            warning.SecondaryButtonText=T("Выбрать другую папку");
            warning.DefaultButton=ContentDialogButton.Secondary;
            var action=await warning.ShowAsync();
            if(action==ContentDialogResult.None) return;
            if(action==ContentDialogResult.Primary) break;
        }
        Schedule(target,WithName("Скачать",file.DisplayName),async job=>
        {
            await VerifySelection(target,file);
            if(Other(path)!=approved) throw new InvalidOperationException("Выберите место вне синхронизируемой папки.");
            var saved=await Client.SaveAsync(file.Id,path,target.Id,file.Restricted);
            Notify(T("Сохранено в {0}",saved));
        });
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.AcceptedOperation = !_busy && _destination.CanWrite && e.DataView.Contains(StandardDataFormats.StorageItems)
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

    private async Task ConfirmUpload(IReadOnlyList<IStorageItem> items,bool chooseChat=false)
    {
        if (items.Count == 0 || _session is null) return;
        if (!chooseChat && !DestinationActive) throw new InvalidOperationException(AccessChanged);
        if (!chooseChat && !_destination.CanWrite) throw new InvalidOperationException(_destination.Closed?ClosedTopic:TopicRequired);
        if (items.Any(x => x is not StorageFile || !Path.IsPathFullyQualified(x.Path)))
            throw new InvalidOperationException("Выберите файлы или одну папку.");
        var paths = items.Select(x => x.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var owner=Client;
        var identities=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach (string path in paths)
        {
            if(Path.GetExtension(path).ToLowerInvariant() is ".tfsjoin" or ".tfschunk" or ".tfskey" or ".tfswrapped" or ".tfslink")
                throw new InvalidOperationException(T("Служебные файлы NoTFS нельзя загружать вручную."));
            if(FileReview.ManualWarning(Path.GetFileName(path))) identities.Add(path,CloudNative.OrdinaryIdentity(path));
            if (new FileInfo(path).Length > _session.Limit)
                throw new InvalidOperationException(T("Файл {0} превышает лимит {1}.",Path.GetFileName(path), DriveFile.Bytes(_session.Limit))+
                    " "+T("Для отправки по частям используйте синхронизацию папки."));
        }
        var active=_destination;
        var target=active;
        var choices=chooseChat ? (await owner.TargetsAsync(refresh:true)).ToList() : null;
        while(true)
        {
            if(owner!=_client || active!=_destination || _session==null || _stopping) return;
            var picker=new ComboBox();
            var dialog=UploadConfirmation(paths,target,choices,picker);
            Progress.Visibility=Visibility.Collapsed;
            if(await dialog.ShowAsync()!=ContentDialogResult.Primary) return;
            Progress.Visibility=Visibility.Visible;
            if(choices==null) break;
            if(picker.SelectedItem is not ComboBoxItem {IsEnabled:true,Tag:Target selected}) return;
            if(selected.WholeForum)
            {
                if(await PickTopic(selected) is not {} topic) continue;
                choices.RemoveAll(item=>item.Id==topic.Id);
                choices.Add(topic);
                target=topic;
                continue; // Confirm the specific topic and file together.
            }
            if(!selected.CanWrite) throw new InvalidOperationException(AccessChanged);
            target=selected.TopicId>0 ? await owner.VerifyTopic(selected,writing:true) : selected;
            if(!target.SameDestination(selected) || !target.CanWrite) throw new InvalidOperationException(AccessChanged);
            break;
        }
        if(owner!=_client || active!=_destination || !await ConfirmManualSecrets(paths,target) || owner!=_client ||
            active!=_destination || _session==null || _stopping) return;
        if(chooseChat) UseStorage(target);
        foreach(string path in paths)
        {
            var info=new FileInfo(path);
            string? identity=identities.GetValueOrDefault(path);
            string? approvedSecret=identity==null?null:info.Name;
            var length=info.Length;
            var modified=info.LastWriteTimeUtc;
            Schedule(target,WithName("Отправить",DriveClient.Display(info.Name)),async job=>
            {
                info.Refresh();
                if(owner!=_client || !info.Exists || info.Length!=length || info.LastWriteTimeUtc!=modified ||
                    identity!=null && CloudNative.OrdinaryIdentity(path)!=identity)
                    throw new InvalidOperationException("Файл изменился или недоступен. Обновите список");
                if(_destination.Id==target.Id) MarkTransfer(path,"sending");
                try
                {
                    var uploaded=await Client.UploadAsync(path,target.Id,approvedSecret);
                    Published(target,uploaded);
                    if(_spaces.GetValueOrDefault(target.Id) is {} cloud && !cloud.SelectedFolder)
                    {
                        try { await Task.Run(()=>cloud.Refresh()); }
                        catch { Notify("Обновите список файлов.",InfoBarSeverity.Warning); }
                    }
                }
                finally
                {
                    if(_destination.Id==target.Id) { _rowStages.Clear(); Filter(); }
                }
            });
        }
    }

    private async void Logout(object sender, RoutedEventArgs e) => await Run("Завершаем сессию…", async () =>
    {
        if(_transfers.Active) throw new InvalidOperationException("Дождитесь окончания операции.");
        if(_spaces.Count>0 || _trees.Count>0 || _catalogs.Count>0)
        {
            Progress.Visibility=Visibility.Collapsed;
            var panel=new StackPanel{Spacing=12};
            foreach(var space in _spaces.Values) panel.Children.Add(PathText(space.Root));
            panel.Children.Add(Note(T("Файлы из Telegram не откроются без подключения. Загруженные файлы и правки останутся на ПК."),true));
            if(_spaces.Count>0) panel.Children.Add(Note(T("Войдите в этот же аккаунт, чтобы подключить папку и продолжить отправку новых файлов и правок.")));
            if(_trees.Count>0) panel.Children.Add(Note(T(TreeHint)));
            var dialog=FolderDialog("Выйти из Telegram?",panel,"Выйти из Telegram");
            dialog.DefaultButton=ContentDialogButton.Close;
            if(await dialog.ShowAsync()!=ContentDialogResult.Primary) return;
            Progress.Visibility=Visibility.Visible;
        }
        _resumeLogin=false;
        File.Delete(ResumeMarker);
        File.Delete(TreeAutoStart);
        await SettingsStore.Folders(Test).Pause();
        await StopProviders();
        await RefreshExplorerFolders(force:true,clear:true);
        StopSync(all:true);
        _pendingSpaces.Clear();
        _spaceStoreUnavailable=false;
        bool confirmed=true;
        try { await Client.LogoutAsync(); }
        catch { confirmed=false; }
        _pendingPath=null;
        _transfers.ClearFinished();
        ResetTargets();
        _client?.Dispose();
        _client = null;
        _session = null;
        _noticeErrors.Clear();
        _shownError=null;
        RefreshTray();
        _connectedProxy = null;
        _automatic = false;
        ClearListing();
        AccountLabel.Text=Avatar.DisplayName=Handle.Text="";
        Avatar.ProfilePicture=null;
        ToolTipService.SetToolTip(AccountPanel,null);
        UpdateSettings();
        ShowPage(Welcome);
        if(confirmed) Notify("Сессия Telegram завершена.");
        else Notify("Telegram не подтвердил выход. Проверьте активные сеансы в Telegram.",InfoBarSeverity.Warning);
    });

    // Test the same manager and picker with synthetic rows and no TDLib session.
    internal void StartPreview()
    {
#if TFS_PREVIEW
        SetupGuides();
        _session = new Session(42, 1_990_000_000);
        PageRoot.PreviewKeyDown += async (_, e) =>
        {
            if (e.Key != VirtualKey.F3 || _busy) return;
            e.Handled = true;
            await Run("Резервная копия", () => CreateBackup(@"C:\Demo\Test"));
        };
#endif
        _targets.AddRange([
            new(-10,"Проектная группа","group"),
            new(-20,"Design Studio","private_channel"),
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
        AccountLabel.Text = "Preview";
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

    internal async Task CheckLayout()
    {
        CheckWindowSize();
        foreach(var theme in new[]{ElementTheme.Light,ElementTheme.Dark})
        {
            PageRoot.RequestedTheme=theme;
            PageRoot.UpdateLayout();
            if(_frameBrush!=null && PageRoot.Background is Microsoft.UI.Xaml.Media.SolidColorBrush page &&
                _frameBrush.Color!=page.Color)
                throw new InvalidDataException($"Stale resize background in {theme} theme");
            if (BrandMark.ActualWidth != 32 || BrandMark.ActualHeight != 32 ||
                BrandFolder.Data == null || BrandArrows.Data == null ||
                BrandTile.Fill is not Microsoft.UI.Xaml.Media.SolidColorBrush tile ||
                BrandFolder.Stroke is not Microsoft.UI.Xaml.Media.SolidColorBrush glyph ||
                BrandArrows.Stroke is not Microsoft.UI.Xaml.Media.SolidColorBrush arrows ||
                glyph.Color != Microsoft.UI.Colors.White || arrows.Color != Microsoft.UI.Colors.White)
                throw new InvalidDataException($"Invalid title bar icon in {theme} theme");
            App.Record($"Title bar icon {theme}: {tile.Color} / {glyph.Color}");
            for (int language=0; language<Locale.Codes.Length; language++)
            {
                LanguagePicker.SelectedIndex=language;
                ShowPage(Welcome);
                PageRoot.UpdateLayout();
                CheckSmallWelcome();
                CheckWelcomeFeedback();
                CheckSettingsInfo((Grid)UpdateSettingsRow.Children.Single());
                CheckApiHelp();
                await CheckManagerLayout();
            }
        }
        PageRoot.RequestedTheme=ElementTheme.Default;
        await CheckSaveDispatch();
        await CheckAutomaticQuestions();
        await CheckClearSearch(busy:false);
        await CheckClearSearch(busy:true);
        await CheckSettingsDraft();
        await CheckHistoryNavigation();
        await RestoreDialog.ExerciseAsync(this);
        StartPreview();
        await CheckOpenPaneResize();
        PrepareTargets(TargetPicker,EventArgs.Empty);
        TargetSearch.Text="  STUDIO ";
        ShowMatchingTargets();
        if (TargetRows.Items.Count!=1 || TargetRows.Items[0] is not TargetOption { Target.Id:-20, Target.Kind:"private_channel" })
            throw new InvalidOperationException("Channel search did not match the expected ID");
        TargetSearch.Text="unmatched";
        ShowMatchingTargets();
        if (NoTargets.Visibility!=Visibility.Visible || TargetRows.Items.Count!=0 ||
            CreateChatButton.Visibility!=Visibility.Visible || CreateChatLabel.Text!=T("Создать приватный чат"))
            throw new InvalidOperationException("Missing empty state");
        ClearTargets(TargetPicker,EventArgs.Empty);
        App.Record("Group picker search ready");
    }

    private async Task CheckManagerLayout()
    {
        if(AppWindow.Presenter is not OverlappedPresenter { IsResizable:true, IsMaximizable:true } ||
            !double.IsNaN(PageRoot.Width) || !double.IsNaN(PageRoot.Height))
            throw new InvalidDataException("A fixed-size surface scales the text on small screens");
        ShowPage(Manager);
        _files.Clear();
        _files.Add(new DriveFile(1, new string('W', 220) + ".pdf", 10240, 100000));
        _next = 1;
        Filter();
        Files.SelectedIndex = 0;
        PageRoot.UpdateLayout();
        await WaitForPane(overlay:false);
        CheckAxes();
        await CheckAdaptiveLayout();
        CheckBackupActions();
        foreach (var item in new FrameworkElement[] { Manager, Search, RefreshButton, TargetPicker, AddFolderButton, Files, SaveButton, OpenButton })
        {
            var origin = item.TransformToVisual(PageRoot).TransformPoint(new Windows.Foundation.Point());
            App.Record($"{item.Name} x={origin.X} width={item.ActualWidth} viewport={PageRoot.ActualWidth}");
            var end = item.TransformToVisual(PageRoot).TransformPoint(new Windows.Foundation.Point(item.ActualWidth, item.ActualHeight));
            if (item.ActualWidth < 1 || item.ActualHeight < 1 || Math.Min(origin.X,end.X) < -1 || Math.Max(origin.X,end.X)>PageRoot.ActualWidth+1 || end.Y>PageRoot.ActualHeight+1)
                throw new InvalidOperationException($"Layout clipped: {item.Name}");
        }
        CheckListingRefresh();
        CheckLoadingGeometry();
    }
}
