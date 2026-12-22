using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private Rect RootBounds(FrameworkElement element) =>
        element.TransformToVisual(PageRoot).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));

    // Test the synchronous, in-memory adapter only. Inspect the old view at
    // the instant the adapter reads the first page of the newly selected chat.
    private sealed class PageProbe(Action beforePage) : TextReader
    {
        private int _step;
        public override Task<string?> ReadLineAsync()
        {
            if (++_step == 1) return Task.FromResult<string?>("""{"ok":true,"id":-999,"kind":"group","title":"Studio"}""");
            if (_step != 2) throw new InvalidDataException("Unexpected smoke command");
            beforePage();
            return Task.FromResult<string?>("""{"ok":true,"files":[{"id":7,"name":"Studio.pdf","size":1000,"date":100000}],"next":null}""");
        }
    }

    private void CheckLoadingGeometry()
    {
        if (!App.Smoke || _client != null) throw new InvalidOperationException("Expected offline smoke mode");
        if (Title != "NoTFS" || WelcomeTitle.Text != Title || BrandTitle.Text != Title)
            throw new InvalidOperationException("Inconsistent application title");
        const string installed=@"C:\Programs\NoTFS", portable=@"D:\out\TfsDesktop.exe";
        var exe=Path.Combine(installed,"TfsDesktop.exe");
        if(!ExplorerIntegration.CanRepair(exe,ExplorerIntegration.Command(portable,"Directory"),installed) ||
            ExplorerIntegration.CanRepair(portable,ExplorerIntegration.Command(exe,"Directory"),installed) ||
            ExplorerIntegration.CanRepair(exe,ExplorerIntegration.Command(@"D:\other.exe","Directory"),installed))
            throw new InvalidOperationException("Explorer command ownership");
        var target = new Target(-999, "Studio", "group");
        var oldTitle = TargetTitle.Text;
        var oldCount = Files.Items.Count;
        FrameworkElement[] anchors = [Manager, Sidebar, SidebarChats, SpaceButton, LocalFolderButton, DriveFolderButton,
            FileCard, Search, Files, StatusHeading, RefreshButton, UploadButton, BackupButton, SyncFolderButton, QueueButton];
        var baseline = anchors.ToDictionary(item => item, RootBounds);
        void Stable(string stage)
        {
            PageRoot.UpdateLayout();
            foreach (var (item, expected) in baseline)
            {
                var now = RootBounds(item);
                if (Math.Abs(now.Left-expected.Left) > .5 || Math.Abs(now.Top-expected.Top) > .5 ||
                    Math.Abs(now.Width-expected.Width) > .5 || Math.Abs(now.Height-expected.Height) > .5)
                    throw new InvalidOperationException($"{item.Name} moved {stage}: {expected} -> {now}");
            }
        }
        bool inspected = false;
        _targets.Add(target);
        _client = new DriveClient(new PageProbe(() =>
        {
            Progress.Opacity = 1;
            Stable("while loading");
            if(!Manager.IsHitTestVisible || !Search.IsEnabled || !FilesTab.IsEnabled || !BackupsTab.IsEnabled ||
                !ManagerSettings.IsEnabled || !QueueButton.IsEnabled || LogoutButton.IsEnabled || UploadButton.IsEnabled)
                throw new InvalidDataException("Busy state blocked local navigation or allowed conflicting changes");
            if(Math.Abs(RootBounds(Activity).Top+RootBounds(Activity).Height/2-
                RootBounds(TaskLabel).Top-RootBounds(TaskLabel).Height/2)>1)
                throw new InvalidDataException("Unbalanced transfer indicator");
            Notify(new string('W', 220), InfoBarSeverity.Warning);
            Stable("with notification");
            if (Status.Background is not Microsoft.UI.Xaml.Media.SolidColorBrush { Color.A: 255, Opacity: 1 } ||
                Status.Opacity != 1)
                throw new InvalidDataException("Notification surface must be opaque");
            if (RootBounds(Progress).Bottom > RootBounds(Manager).Top ||
                RootBounds(Status).Bottom > RootBounds(SelectionPanel).Top ||
                RootBounds(Status).Height < 1 || RootBounds(Progress).Height < 1 ||
                TargetTitle.Text != oldTitle || Files.Items.Count != oldCount || Empty.Visibility != Visibility.Collapsed)
                throw new InvalidDataException("Loading covered actions or cleared the old list");
            inspected = true;
        }), new StringWriter());
        try
        {
            var operation = Run("Обновляем список…", () => SwitchChatAsync(target));
            if (!operation.IsCompletedSuccessfully || !inspected || TargetTitle.Text != target.Title ||
                Files.Items.Count != 1 || Files.Items[0] is not DriveFile { Id: 7 } || Selected != null)
                throw new InvalidDataException("Chat switch did not commit title and list together: " + Status.Message);
            Status.IsOpen = false;
            Stable("after switching");
        }
        finally
        {
            _client.Dispose();
            _client = null;
            _targets.Remove(target);
            _destination = Saved;
            RebuildPicker();
        }
        ShowPage(Authentication);
        PasswordStep.Visibility=PasswordError.Visibility=Visibility.Visible;
        PageRoot.UpdateLayout();
        if(ConfirmPassword.IsEnabled || LoginNetwork.Visibility==Visibility.Visible ||
            RootBounds(PasswordError).Bottom>RootBounds(ConfirmPassword).Top ||
            RootBounds(ConfirmPassword).Bottom>RootBounds(CancelLoginButton).Top ||
            RootBounds(CancelLoginButton).Bottom>PageRoot.ActualHeight)
            throw new InvalidDataException("Cloud password layout or disabled state");
        ClearAuthentication();
        Notify("Неверный пароль. Проверьте раскладку и повторите ввод.", InfoBarSeverity.Error);
        PageRoot.UpdateLayout();
        if (RootBounds(Status).Bottom > RootBounds(CancelLoginButton).Top)
            throw new InvalidDataException("Notification covers Cancel login");
        ShowPage(Manager);
        Stable("after page switch");
        App.Record($"Stable loading geometry {Locale.Codes[Locale.Current]}");
    }

    // Offline probes use completed tasks to avoid nested message loops on the UI thread.
    private void CheckQueuePanel()
    {
        if (!App.Smoke || _transfers.Jobs.Count != 0) throw new InvalidOperationException("Expected an idle offline queue");
        var files = RootBounds(Files);
        var tabs = (RootBounds(FilesTab), RootBounds(BackupsTab));
        QueueOpening(QueueButton, EventArgs.Empty);
        try
        {
            if (QueueEmpty.Visibility != Visibility.Visible || QueueCount.Text != "0" ||
                QueuePanel.FlowDirection != Manager.FlowDirection || QueueHeading.Text != T("Очередь передач"))
                throw new InvalidDataException("Incorrect empty queue");
            bool running = false, cancelled = false, ranWaitingJob = false;
            var completed = _transfers.Enqueue(0, "Test", "example.txt", job =>
            {
                var pending = _transfers.Enqueue(0, "Other", "next.txt", _ =>
                {
                    ranWaitingJob = true;
                    return Task.CompletedTask;
                });
                var first = _queueRows[0];
                var waiting = _queueRows[1];
                job.Report("label", 50);
                running = QueueCount.Text == "2" && ReferenceEquals(first, _queueRows[0]) &&
                    first.Title == "example.txt" && first.Chat == "Test" && first.Detail == "label" &&
                    first.Value == 50 && !first.Indeterminate && first.ShowCancel == Visibility.Visible &&
                    waiting.StateLabel == T("В очереди") && QueueScroll.Visibility == Visibility.Visible;
                job.Report(T("Запись на диск"),100);
                if(first.Value!=99 || first.Detail.Contains('%') || first.PercentLabel!="99%")
                    throw new InvalidDataException("Ambiguous transfer progress");
                waiting.Cancel();
                cancelled = QueueCount.Text == "1" && _queueRows[1].StateLabel == T("Отменено") &&
                    _queueRows[1].ShowCancel == Visibility.Collapsed;
                return Task.CompletedTask;
            });
            if (!running || !cancelled || ranWaitingJob || completed.State != TransferState.Succeeded ||
                QueueCount.Text != "0" || ClearQueueButton.Visibility != Visibility.Visible)
                throw new InvalidDataException("Queue progress, cancellation or completion failed");
            _transfers.ClearFinished();
            var stopped=_transfers.Enqueue(0,"Test","active.txt",job=>
            {
                _queueRows.Single().Cancel();
                if(!job.Token.IsCancellationRequested || job.State!=TransferState.Cancelling)
                    throw new InvalidDataException("Active row did not signal the transfer");
                return Task.FromCanceled(job.Token);
            });
            if(stopped.State!=TransferState.Cancelled || QueueCount.Text!="0")
                throw new InvalidDataException("Active cancellation failed");
            _transfers.ClearFinished();
            PageRoot.UpdateLayout();
            if (_queueRows.Count != 0 || QueueEmpty.Visibility != Visibility.Visible ||
                !files.Equals(RootBounds(Files)) || !tabs.Equals((RootBounds(FilesTab), RootBounds(BackupsTab))))
                throw new InvalidDataException("Clearing transfer history moved the file manager");
        }
        finally
        {
            QueueClosed(QueueButton, EventArgs.Empty);
            _transfers.ClearFinished();
        }
        App.Record($"Queue panel ready {Locale.Codes[Locale.Current]}");
    }

    // Smoke only. Exercise the same selection and translations as a real listing.
    private void CheckBackupActions()
    {
        var offer=UpdateDialog(new(new(99,0,0),new("test.msi",70_000_000,null)));
        if (offer.DefaultButton!=ContentDialogButton.Close || offer.PrimaryButtonText!=T("Установить") ||
            offer.SecondaryButtonText!=T("Пропустить версию") || offer.CloseButtonText!=T("Позже") ||
            UpdateDialog(null).PrimaryButtonText!="" || UpdateDialog(new(new(99,0,0),null)).PrimaryButtonText!="")
            throw new InvalidDataException("Unsafe update default or missing manual fallback");
        if (UploadButton.Visibility != Visibility.Visible || BackupButton.Visibility != Visibility.Collapsed)
            throw new InvalidDataException("Both toolbar commands visible on startup");
        if (!Equals(OpenButton.Content, T("Открыть")) || SelectionPanel.Visibility != Visibility.Visible ||
            SaveButton.Visibility != Visibility.Visible || SelectedFileName.Text != Selected?.DisplayName)
            throw new InvalidDataException("Normal file action");
        foreach(bool backup in new[]{false,true})
        {
            var defaults=backup?FileRules.Backup:FileRules.Sync;
            var section=new RuleEditor(defaults,backup);
            section.Panel.Measure(new Size(330,double.PositiveInfinity));
            if(section.Read()!=defaults || section.Panel.DesiredSize.Width>330 || section.Panel.DesiredSize.Height>320)
                throw new InvalidDataException($"File rules layout {backup} {section.Panel.DesiredSize}");
        }
        CheckScheduleControls();
        CheckHistoryControls();
        CheckProxyControls();
        var download=RestrictedFilesDialog(-5,8,["setup.exe"],true);
        if(download.DefaultButton!=ContentDialogButton.Close || download.PrimaryButtonText!=T("Скачать без запуска") ||
            download.CloseButtonText!=T("Отмена")) throw new InvalidDataException("Download warning");
        var fixture=new DriveFile(974,"setup.exe",32,100000);
        _files.Add(fixture);
        Filter();
        Files.SelectedItem=Files.Items.OfType<DriveFile>().Single(f=>f.Id==fixture.Id);
        PageRoot.UpdateLayout();
        if(!Equals(OpenButton.Content,T("Скачать без запуска")) || SaveButton.Visibility!=Visibility.Collapsed ||
           !OpenButton.IsEnabled || OpenButton.ActualWidth<124) throw new InvalidDataException($"Executable action {Selected?.Id} {OpenButton.Content} {SaveButton.Visibility} {OpenButton.ActualWidth}");
        _files.Remove(fixture);
        Filter();
        Files.SelectedIndex=0;
        PageRoot.UpdateLayout();
        App.Record($"File selection and download warning ready {Locale.Codes[Locale.Current]}");
        double selectedHeight = Files.ActualHeight;
        var toolbar=(RootBounds(UploadButton),RootBounds(Search),RootBounds(RefreshButton),RootBounds(Files));
        Files.SelectedIndex = -1;
        PageRoot.UpdateLayout();
        if (SelectionPanel.Visibility != Visibility.Collapsed || SelectedFileName.Text != "" ||
            FileSummary.Visibility != Visibility.Visible || Math.Abs(Files.ActualHeight - selectedHeight) > 1)
            throw new InvalidDataException("Stale selection panel");
        _files.Add(new DriveFile(2, "Backup-0123456789abcdef0123456789abcdef.tfsbackup", 200, 100000));
        _backupsOnly=true;
        Filter();
        if(Files.Items.Count!=1 || BackupButton.Visibility!=Visibility.Visible || UploadButton.Visibility!=Visibility.Collapsed) throw new InvalidDataException("Backup tab");
        Files.SelectedIndex = 0;
        PageRoot.UpdateLayout();
        if(!toolbar.Equals((RootBounds(BackupButton),RootBounds(Search),RootBounds(RefreshButton),RootBounds(Files))))
            throw new InvalidDataException("Toolbar moved between sections");
        if (!OpenButton.IsEnabled || !Equals(OpenButton.Content, T("Восстановить…")) ||
            SaveButton.Visibility != Visibility.Collapsed || SelectionPanel.Visibility != Visibility.Visible ||
            FileSummary.Visibility != Visibility.Collapsed || SelectedFileName.Text != Selected?.DisplayName)
            throw new InvalidDataException("Missing backup action");
        var text = new TextBlock
        {
            Text = T("Восстановить…"), FontFamily = OpenButton.FontFamily,
            FontSize = OpenButton.FontSize, FontWeight = OpenButton.FontWeight
        };
        text.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        if (text.DesiredSize.Width + OpenButton.Padding.Left + OpenButton.Padding.Right > OpenButton.ActualWidth)
            throw new InvalidOperationException("Restore label clipped");
        if (!Inside(@"C:\Data", @"c:\DATA\Key.tfskey") || Inside(@"C:\Data", @"C:\Data2\Key.tfskey"))
            throw new InvalidDataException("Backup folder boundary");
        var excluded=ExclusionList([new(".notes",true,"service"),new("journal.tmp",false,"excluded")]);
        var remember=new CheckBox();
        var locked=BusyDialog(new(Saved,@"C:\Data","notes/report.docx",null,null),remember);
        if(locked.PrimaryButtonText!=T("Повторить") || locked.SecondaryButtonText!=T("Ждать") ||
           locked.CloseButtonText!=T("Пропустить") || remember.IsChecked!=false || !Locale.Known("Запомнить мой выбор"))
            throw new InvalidDataException("Busy file dialog actions");
        var options=new StackPanel();
        var timer=Minutes(options,"Освобождать место в этой папке по таймеру",0,15);
        if(timer.IsEnabled || SelectedMinutes(timer)!=0 || timer.Items.Count!=FileAutomation.Intervals.Length)
            throw new InvalidDataException("Unexpected automatic cleanup");
        timer.IsEnabled=true;
        if(SelectedMinutes(timer)!=15) throw new InvalidDataException("Cleanup interval");
        options.Measure(new Size(312,double.PositiveInfinity));
        if(options.DesiredSize.Width>312) throw new InvalidDataException("Timer layout overflow");
        excluded.IsExpanded=true;
        if(excluded.Header is not TextBlock label || label.Text!=T("Пропущено файлов {0}, целых папок {1}",1,1))
            throw new InvalidDataException("Excluded backup items");
        var skipped=SkippedFiles([new("work.db",false,"database")],["data/file.bin"]);
        if(skipped.Flyout is not Flyout {Content:StackPanel summary}
            || summary.Children.Last() is not ListView {ItemsSource:string[] paths}
            || paths.Length!=2 || paths[0]!=@"data\file.bin"+Environment.NewLine+T("Файл занят другой программой")
            || paths[1]!="work.db"+Environment.NewLine+T("База открыта или найден её журнал"))
            throw new InvalidDataException("Skipped backup paths and reasons");
        var free=new BackupPlan(2,8_594_128_935,0,1_990_000_000,"",MaxParts:5,PremiumParts:3,PremiumLimit:3_990_000_000);
        var limits=BackupLimits(free);
        if(limits.Children.Last() is not Button {Flyout:Flyout {Content:ScrollViewer {Content:StackPanel details}}}
            || details.FlowDirection!=Manager.FlowDirection
            || BackupLimits(free with {Premium=true}).Children.OfType<Button>().Any()
            || BackupLimits(free with {PremiumLimit=0}).Children.OfType<Button>().Any()
            || BackupLimits(free with {MaxParts=1}).Children.OfType<Button>().Any())
            throw new InvalidDataException("Backup tier comparison");
        details.Measure(new Size(312,double.PositiveInfinity));
        if(details.DesiredSize.Width>312 || details.DesiredSize.Height>420)
            throw new InvalidDataException($"Premium comparison overflow {details.DesiredSize}");
        App.Record($"Backup tiers ready {Locale.Codes[Locale.Current]}");
        var livePlan=free with {Sqlite=["active.db"],SqliteBytes=100000};
        var sqlite=SqlitePrompt(livePlan);
        var server=ServerPrompt();
        if(sqlite.SecondaryButtonText!=T("Пропустить") || SqlitePrompt(livePlan with {Files=1}).SecondaryButtonText!="" ||
            server.PrimaryButtonText!=T("Экспорт…") || server.IsSecondaryButtonEnabled ||
            server.Content is not ScrollViewer {Content:StackPanel serverPanel}) throw new InvalidDataException("Database consent options");
        var stopped=serverPanel.Children.OfType<CheckBox>().Single();
        stopped.IsChecked=true;
        if(!server.IsSecondaryButtonEnabled) throw new InvalidDataException("Stopped server confirmation");
        stopped.IsChecked=false;
        if(server.IsSecondaryButtonEnabled) throw new InvalidDataException("Raw server copy left enabled");
        foreach(var prompt in new[]{sqlite,server,locked})
            foreach(string buttonText in new[]{prompt.PrimaryButtonText,prompt.SecondaryButtonText,prompt.CloseButtonText})
            {
                text.Text=buttonText;
                text.Measure(new Size(double.PositiveInfinity,double.PositiveInfinity));
                if(text.DesiredSize.Width>106) throw new InvalidDataException($"Dialog button too wide {buttonText}");
            }
        App.Record($"Database consent and button sizes ready {Locale.Codes[Locale.Current]}");
        var shadowPrompt=ShadowPrompt(Saved,@"C:\Test",["doc.txt"]);
        if(shadowPrompt.DefaultButton!=ContentDialogButton.Close || shadowPrompt.CloseButtonText!=T("Продолжить ожидание"))
            throw new InvalidDataException("Unsafe VSS default");
        var warning=RestrictedFilesDialog(-5,8,["Test/setup.AppX"]);
        if(warning.DefaultButton!=ContentDialogButton.Close || warning.CloseButtonText!=T("Пропустить") ||
           warning.PrimaryButtonText!=T("Восстановить") || !Locale.Known(FolderSafety.Blocked))
            throw new InvalidDataException("Unsafe restore default or missing folder warning");
        var history=CreateVersionDialog([new(5,"report.txt",120,100000),new(2,"report.txt",80,91000)],[2],()=>{});
        var versions=history.Versions;
        if(history.IsPrimaryButtonEnabled || history.SecondaryButtonText!=T("Скачать копию") ||
            versions.Items.Count!=2 || versions.Items[1] is not VersionItem { Number:"1", Bookmarked:true } ||
            versions.Items[0] is not VersionItem { Number:"2" } latest || latest.Status!=T("Текущая"))
            throw new InvalidDataException("Version list");
        versions.SelectedIndex=1;
        if(!history.IsPrimaryButtonEnabled || history.DefaultButton!=ContentDialogButton.None)
            throw new InvalidDataException("Version selection");
        CheckRecoveryPicker();
        CheckFolderCommands();
        _backupsOnly=false;
        Filter();
        Files.SelectedIndex = 0;
        PageRoot.UpdateLayout();
    }

    private void CheckRecoveryPicker()
    {
        var files=Enumerable.Range(1,7).Select(i=>new TreeItem(8,i,"b.txt",i,1000,
            $"Folder {i}/a/b.txt",i,0,new string('a',64),i.ToString("x64"))).ToArray();
        var plan=TreePlan.Build(0,files).Single();
        var chooser=new RecoveryPicker(this,T("Избранное"),[plan],8,null);
        if(chooser.Folders.Items.Count!=7 || chooser.Folders.SelectedItems.Count!=0 ||
            chooser.Dialog.IsPrimaryButtonEnabled || chooser.Dialog.PrimaryButtonText!=T("Скачать"))
            throw new InvalidDataException("A restore requires a selection and a destination");
        chooser.Folders.SelectedIndex=6;
        if(chooser.Dialog.IsPrimaryButtonEnabled) throw new InvalidDataException("Unexpected default destination");
        var known=new RecoveryDestination(Path.Combine(Path.GetTempPath(),"NoTFS-recovery-preview"),"test");
        var other=new RecoveryPicker(this,T("Избранное"),[plan],8,known);
        other.Folders.SelectedIndex=6;
        var picked=other.Choice();
        if(!other.Dialog.IsPrimaryButtonEnabled || picked.Online || picked.Destination!=known ||
            picked.Plan.Files.Single()!=files[6] || !other.Space.Text.Contains(DriveFile.Bytes(14),StringComparison.Ordinal))
            throw new InvalidDataException("Wrong restore selection");
        other.Folders.SelectAll();
        if(!other.Space.Text.Contains(DriveFile.Bytes(35),StringComparison.Ordinal))
            throw new InvalidDataException("Temporary space estimate");
        other.Mode.SelectedIndex=1;
        if(other.Choice().Plan.Files.Length!=7 || !other.Choice().Online || other.Dialog.PrimaryButtonText!=T("Подключить"))
            throw new InvalidDataException("All folders on demand");
        other.Folders.SelectedItems.Clear();
        if(other.Dialog.IsPrimaryButtonEnabled) throw new InvalidDataException("Empty restore");
        var single=new RecoveryPicker(this,T("Избранное"),[plan with {Files=[files[0]]}],8,known);
        if(single.Choice().Plan.Files.Single()!=files[0]) throw new InvalidDataException("Single folder");
        App.Record($"Folder recovery controls ready {Locale.Codes[Locale.Current]}");
    }

    private void CheckProxyControls()
    {
        using var editor=new ProxyEditor(ProxyProfile.Direct);
        editor.Panel.Width=360;
        editor.Panel.VerticalAlignment=VerticalAlignment.Top;
        editor.Panel.FlowDirection=Manager.FlowDirection;
        Grid.SetRow(editor.Panel,1);
        PageRoot.Children.Add(editor.Panel);
        try
        {
            PageRoot.UpdateLayout();
            if(!editor.Ready || editor.Choice()!=ProxyProfile.Direct || editor.Check.IsEnabled ||
                editor.Server.Parent is not Grid {Visibility:Visibility.Collapsed} || ProxyButton.Content as string!=T("Прокси"))
                throw new InvalidDataException($"Invalid direct form {editor.Ready} {editor.Check.IsEnabled} {editor.Server.Parent?.GetType().Name} {ProxyButton.Content}");
            foreach(var value in new[]{ProxyProfile.Auto,ProxyProfile.TgWs,ProxyProfile.SystemProxy,new ProxyProfile("socks5","proxy.example",1080,"demo","fixture"),
                new ProxyProfile("http","127.0.0.1",8080),new ProxyProfile("mtproto","proxy.example",443,Secret:new string('A',32))})
            {
                editor.Fill(value);
                PageRoot.UpdateLayout();
                if(editor.Choice()!=value || !editor.Ready || !editor.Check.IsEnabled ||
                    editor.Method.ActualWidth<150 || editor.Check.ActualWidth<44 || editor.Panel.ActualHeight>395 ||
                    editor.Secret.PasswordRevealMode!=PasswordRevealMode.Hidden ||
                    editor.Password.PasswordRevealMode!=PasswordRevealMode.Hidden ||
                    (editor.Secret.Visibility==Visibility.Visible)!=(value.Mode=="mtproto"))
                    throw new InvalidDataException($"Invalid proxy layout {value.Mode} {editor.Panel.ActualHeight}");
                if(value==ProxyProfile.Auto)
                {
                    var finder=new ConnectionFinder(_=>Task.FromResult(13L),_=>throw new Exception(),(_,_)=>throw new Exception());
                    var direct=editor.Probe((_,_)=>throw new Exception(),finder);
                    if(!direct.IsCompletedSuccessfully || editor.StatusText.Text!=T("Напрямую до telegram.org за {0} мс",13))
                        throw new InvalidDataException("Missing direct website result");
                    var waiting=new TaskCompletionSource<long>();
                    CancellationToken token=default;
                    var pending=editor.Probe((_,_)=>throw new Exception(),new ConnectionFinder(
                        stop=>{token=stop;return waiting.Task;},_=>throw new Exception(),(_,_)=>throw new Exception()));
                    if(pending.IsCompleted || editor.CanApply) throw new InvalidDataException("Auto check did not lock Apply");
                    editor.Fill(ProxyProfile.TgWs);
                    waiting.SetResult(500);
                    if(!token.IsCancellationRequested || !editor.CanApply || editor.StatusText.Text!="")
                        throw new InvalidDataException("Stale automatic selection");
                }
                if(value.Mode=="socks5")
                {
                    var completed=editor.Probe((_,_)=>Task.FromResult(42L));
                    if(!completed.IsCompletedSuccessfully || editor.StatusText.Text!=T("Telegram ответил за {0} мс",42))
                        throw new InvalidDataException("Missing proxy result");
                    var stale=new TaskCompletionSource<long>();
                    CancellationToken pending=default;
                    var testing=editor.Probe((_,cancel)=>{ pending=cancel; return stale.Task; });
                    if(editor.CanApply || editor.Check.IsEnabled || testing.IsCompleted) throw new InvalidDataException("Duplicate proxy test");
                    editor.Port.Text="0";
                    stale.SetResult(500);
                    if(!pending.IsCancellationRequested || editor.StatusText.Text!="" ||
                        editor.Password.Password!="" || editor.User.Text!="" || editor.Ready || editor.Check.IsEnabled)
                        throw new InvalidDataException("Credentials survived a port edit");
                }
            }
            editor.Server.Text="second.example";
            if(editor.Secret.Password!="" || editor.Ready) throw new InvalidDataException("Reused MTProto secret");
            editor.Method.SelectedIndex=Array.IndexOf(ProxyProfile.Modes,"direct");
            if(editor.Choice()!=ProxyProfile.Direct || !editor.Ready) throw new InvalidDataException("Cannot disable proxy");
        }
        finally { PageRoot.Children.Remove(editor.Panel); }
        App.Record($"Proxy controls ready {Locale.Codes[Locale.Current]}");
    }

    private void CheckSelectionPrompts()
    {
        const string path=@"C:\Program Files\Image-Line\FL Studio 21\Data\Patches\Packs";
        var source=ApplicationSourceDialog(path,Saved,SelectionMode.Sync,new CheckBox());
        var receive=new StackPanel();
        if(source.DefaultButton!=ContentDialogButton.Close || ReceiveOption(receive,0,true,path)!=null ||
           receive.Children.Count!=1 || receive.Children[0] is not TextBlock note || note.Text!=T(FolderSafety.ReadOnly))
            throw new InvalidDataException("A read-only source offered downloads or default acceptance");
        var target=new Target(-5,"Studio","group");
        var review=new FileReview([".gitignore",".project"],[".env","sub/.env",".project/local.key"]);
        foreach(bool backup in new[]{false,true})
        {
            var editor=new ReviewEditor(path,Destination(target),review,false,[".env"],false,backup);
            var dialog=FolderDialog(ReviewFilesTitle,editor.Panel,"Далее");
            editor.Validate(dialog);
            if(!dialog.IsPrimaryButtonEnabled || editor.IncludeDots || editor.Remember.IsChecked!=false ||
               !editor.Selected.SequenceEqual([".env"]) || editor.Files.SelectionMode!=ListViewSelectionMode.Multiple)
                throw new InvalidDataException("New secret auto-selected or stored approval lost");
            editor.Files.SelectedItems.Add(".project/local.key");
            if(dialog.IsPrimaryButtonEnabled) throw new InvalidDataException("Implicit dot directory permission");
            editor.Dots.IsChecked=true;
            if(!dialog.IsPrimaryButtonEnabled || editor.Selected.Length!=2 || editor.Selected.Contains("sub/.env"))
                throw new InvalidDataException("Dot option changed secret selection");
            editor.Panel.Measure(new Size(330,double.PositiveInfinity));
            if(editor.Panel.DesiredSize.Width>331 || editor.Panel.DesiredSize.Height<=120)
                throw new InvalidDataException($"File review layout {editor.Panel.DesiredSize}");
            var warning=SecretDialog(path,target,editor.Selected,backup);
            if(warning.DefaultButton!=ContentDialogButton.Close || warning.CloseButtonText!=T("Отмена") ||
                warning.PrimaryButtonText!=T(backup?"Включить в копию":"Разрешить отправку") ||
                warning.Content is not ScrollViewer {Content:StackPanel content} ||
                !content.Children.OfType<TextBlock>().Any(x=>x.Text==T(backup?BackupWarning:PlainWarning)) ||
                !content.Children.OfType<TextBlock>().Any(x=>x.Text.Contains("-5")))
                throw new InvalidDataException("Approval not bound to a visible destination or encryption mode");
        }
        App.Record($"Application source and secret approval ready {Locale.Codes[Locale.Current]}");
    }

    private void CheckScheduleControls()
    {
        CheckSelectionPrompts();
        var choices=new StackPanel{Width=320,Spacing=8,FlowDirection=Manager.FlowDirection,VerticalAlignment=VerticalAlignment.Top};
        if(ReceiveOption(choices,-5,true)!=null || choices.Children.Count!=0)
            throw new InvalidDataException("A group offered downloads");
        var receive=ReceiveOption(choices,0)??throw new InvalidDataException("Missing Saved Messages option");
        var hint=(TextBlock)choices.Children[1];
        var initial=hint.Text;
        var catalog=CatalogOption(choices,"offline-layout");
        Grid.SetRow(choices,1);
        PageRoot.Children.Add(choices);
        try
        {
            PageRoot.UpdateLayout();
            if(receive.IsChecked!=false || catalog.IsChecked!=false || initial.Length==0 ||
                receive.ActualHeight<30 || catalog.ActualHeight<30 || choices.ActualWidth>321)
                throw new InvalidDataException("Folder settings defaults or layout");
            receive.IsChecked=true;
            if(hint.Text==initial || catalog.IsChecked!=false)
                throw new InvalidDataException("Download warning or Explorer consent");
            receive.IsChecked=false;
            catalog.IsChecked=true;
            if(hint.Text!=initial || receive.IsChecked!=false || ReceiveOption(new StackPanel(),0,true)?.IsChecked!=true)
                throw new InvalidDataException("Folder consent not isolated");
        }
        finally { PageRoot.Children.Remove(choices); }
        App.Record($"Folder direction and Explorer consent ready {Locale.Codes[Locale.Current]}");
        if(T(DayNames).Split(' ').Length!=7) throw new InvalidDataException("Weekday labels");
        foreach(bool backup in new[]{false,true})
        {
            var editor=new ScheduleEditor(backup);
            if(!editor.Ready || editor.Timed || editor.Hours!=0 || editor.Calendar!=null ||
                editor.Clock.Visibility!=Visibility.Collapsed) throw new InvalidDataException("Unexpected default schedule");
            editor.Frequency.SelectedIndex=1;
            editor.Clock.Time=new TimeSpan(22,35,0);
            if(editor.Calendar!=new WeeklySchedule(1355,127) || !editor.Ready ||
                editor.Clock.Visibility!=Visibility.Visible) throw new InvalidDataException("Invalid daily schedule");
            editor.Frequency.SelectedIndex=2;
            foreach(var day in editor.Days) day.IsChecked=false;
            if(editor.Ready) throw new InvalidDataException("Accepted an empty weekday selection");
            editor.Days[0].IsChecked=editor.Days[6].IsChecked=true;
            if(!editor.Ready || editor.Calendar!=new WeeklySchedule(1355,65)) throw new InvalidDataException("Invalid weekday selection");
            var reopened=new ScheduleEditor(backup,true,editor.Calendar);
            // Native picker templates are applied only after attachment to a XAML root.
            reopened.Panel.Width=360;
            reopened.Panel.VerticalAlignment=VerticalAlignment.Top;
            reopened.Panel.FlowDirection=Manager.FlowDirection;
            Grid.SetRow(reopened.Panel,1);
            PageRoot.Children.Add(reopened.Panel);
            try
            {
                PageRoot.UpdateLayout();
                if(reopened.Calendar!=editor.Calendar || reopened.Panel.ActualHeight>265 ||
                    reopened.Clock.ActualHeight<32 || reopened.Days.Any(day=>day.ActualWidth<42 || day.ActualHeight<32))
                    throw new InvalidDataException($"Schedule layout {reopened.Panel.ActualHeight}, clock {reopened.Clock.ActualHeight}, day {reopened.Days[0].ActualWidth}");
            }
            finally { PageRoot.Children.Remove(reopened.Panel); }
            if(!backup) continue;
            foreach(int hours in BackupRule.Periods.Skip(1))
            {
                var legacy=new ScheduleEditor(true,true,hours:hours);
                if(legacy.Timed || !legacy.Ready || legacy.Hours!=hours || legacy.Calendar!=null)
                    throw new InvalidDataException("Changed an existing backup interval");
            }
        }
        App.Record($"Schedule controls ready {Locale.Codes[Locale.Current]}");
    }

    private void CheckHistoryControls()
    {
        var target=new Target(-11,"Studio","group");
        var now=DateTimeOffset.UtcNow;
        var folder=@"C:\Work\Docs";
        var binding=JobBinding.Sync(target,folder,"sample",FileRules.Sync);
        var run=new JobRun(Guid.NewGuid(),binding,JobStart.Calendar,now.AddHours(-2),now,true)
        {
            Totals=new(2,1,1),Examples=[new("notes.txt",false,"pending")]
        };
        run=run.End(JobStatus.Failed,JobReason.Unconfirmed,now);
        var row=HistoryRow(run);
        var details=HistoryDetails(run,new(target,folder));
        var panel=new StackPanel{Spacing=8,Width=340,FlowDirection=Manager.FlowDirection,VerticalAlignment=VerticalAlignment.Top};
        panel.Children.Add(row);
        panel.Children.Add(details);
        Grid.SetRow(panel,1);
        PageRoot.Children.Add(panel);
        try
        {
            PageRoot.UpdateLayout();
            if(row.ActualHeight<32 || row.ActualWidth>341 || details.ActualWidth>341 ||
                details.ActualHeight<100 || !details.Children.OfType<Expander>().Any() ||
                !details.Children.OfType<TextBlock>().Any(label=>label.Text==RetryLabel(run.RetryAt!.Value)))
                throw new InvalidDataException($"Job history layout {row.ActualWidth}, {row.ActualHeight}, {details.ActualHeight}");
            foreach(var value in Enum.GetValues<JobReason>().Where(v=>v!=JobReason.None))
                if(string.IsNullOrEmpty(ReasonText(value))) throw new InvalidDataException("Job reason missing");
            App.Record($"Job history ready {Locale.Codes[Locale.Current]}");
        }
        finally { PageRoot.Children.Remove(panel); }
    }

    private void CheckFolderCommands()
    {
        const string path=@"C:\Work\Фото";
        Target[] choices=[Saved,new(-7,"Work","group"),new(-9,"Work","private_channel"),new(10,"Invalid","group")];
        var picker=new ComboBox();
        var title=new TextBox();
        var storage=StorageDialog(path,choices,picker,title,new CheckBox());
        if(picker.Items.Count!=5 || picker.SelectedIndex!=-1 || storage.IsPrimaryButtonEnabled ||
           title.Text!="Фото (NoTFS)" || storage.DefaultButton!=ContentDialogButton.None)
            throw new InvalidDataException("A folder needs an explicit destination");
        picker.SelectedIndex=1;
        if(!storage.IsPrimaryButtonEnabled || storage.PrimaryButtonText!=T("Создать чат")) throw new InvalidDataException("Create private channel");
        title.Text=" ";
        if(storage.IsPrimaryButtonEnabled) throw new InvalidDataException("Empty channel name");
        picker=new ComboBox();
        var link=new CheckBox();
        storage=StorageDialog(path,choices,picker,new TextBox(),link,reviewed:choices[2],state:"existing");
        if(picker.SelectedItem is not ComboBoxItem {Tag:Target {Id:-9}} || storage.IsPrimaryButtonEnabled || link.Visibility!=Visibility.Visible)
            throw new InvalidDataException("Missing folder history confirmation");
        link.IsChecked=true;
        if(!storage.IsPrimaryButtonEnabled) throw new InvalidDataException("Folder history confirmation");
        picker.SelectedIndex=3;
        if(!storage.IsPrimaryButtonEnabled || link.Visibility!=Visibility.Collapsed || link.IsChecked==true)
            throw new InvalidDataException("A folder history approval leaked to another chat");
        picker.SelectedIndex=4;
        if(storage.IsPrimaryButtonEnabled) throw new InvalidDataException("History consent reused");
        picker=new ComboBox();
        storage=StorageDialog(path,choices,picker,new TextBox(),new CheckBox(),reviewed:choices[1],state:"conflict");
        if(storage.IsPrimaryButtonEnabled) throw new InvalidDataException("Conflicting folder allowed");
        picker.SelectedIndex=2;
        if(!storage.IsPrimaryButtonEnabled) throw new InvalidDataException("Unrelated chat blocked");
        _folders.Add(-7,@"C:\Existing");
        _pendingSpaces.Add(0,new("test",0,@"C:\Cloud",true));
        UpdateAccount();
        UpdateSection();
        picker=new ComboBox();
        StorageDialog(path,choices,picker,new TextBox(),new CheckBox());
        if(picker.Items.Count!=3 || picker.Items[2] is not ComboBoxItem {Tag:Target {Id:-9}} ||
           new[]{SyncFolderButton,LocalFolderButton,DriveFolderButton,TreeButton,SpaceButton}.Any(b=>b.Visibility!=Visibility.Visible))
            throw new InvalidDataException("Occupied chat offered or sidebar commands hidden");
        picker=new ComboBox();
        storage=StorageDialog(path,choices,picker,new TextBox(),new CheckBox(),backup:true);
        if(picker.Items.Count!=5 || picker.SelectedItem is not ComboBoxItem {Tag:Target {Id:0}} || !storage.IsPrimaryButtonEnabled)
            throw new InvalidDataException("Independent backups lost access to a connected chat");
        _pendingSpaces.Clear();
        _folders.Clear();
        _comparisonFolder=path;
        _backupsOnly=false;
        UpdateAccount();
        UpdateSection();
        if(LocalFolderLabel.Text!=T("Сравнение") || SyncChevron.Visibility!=Visibility.Visible ||
           SectionHint.Text!=T("Сравнение с открытым чатом. Файлы не отправляются."))
            throw new InvalidDataException("Comparison presented as an upload");
        _folders.Add(0,path);
        UpdateAccount();
        if(LocalFolderLabel.Text!=T("Синхронизация") || SyncFolderButton.Visibility!=Visibility.Visible)
            throw new InvalidDataException("Cannot connect another folder during sync");
        _folders.Clear();
        ResetComparison();
        UpdateAccount();
        UpdateSection();
        picker=new ComboBox();
        storage=StorageDialog(null,[],picker,new TextBox(),new CheckBox());
        if(picker.Items.Count!=2 || storage.IsPrimaryButtonEnabled) throw new InvalidDataException("Create from picker");
        if(SettingsFlyout().Content is not StackPanel settings || settings.Children.Last() is not Grid {Children.Count:2})
            throw new InvalidDataException("Settings need visible actions without scrolling");
        var mode=settings.Children.OfType<ComboBox>().Last();
        foreach(var index in Enumerable.Range(0,Modes.Length))
        {
            mode.SelectedIndex=index;
            settings.Measure(new Size(368,double.PositiveInfinity));
            if(settings.DesiredSize.Height>460 || !settings.Children.OfType<TextBlock>().Any(t=>t.Text.Contains(ModeDescription(Modes[index]))))
                throw new InvalidDataException($"Settings overflow or missing description {settings.DesiredSize}");
        }
        App.Record($"Folder commands and settings ready {Locale.Codes[Locale.Current]} {settings.DesiredSize.Height}");
    }

    // Measure rendered template content, including the native ListViewItem insets.
    private Rect BoundsOf(FrameworkElement element) =>
        element.TransformToVisual(Manager).TransformBounds(
            new Rect(0, 0, element.ActualWidth, element.ActualHeight));

    private void CheckAxes()
    {
        if (Files.ContainerFromIndex(0) is not ListViewItem { ContentTemplateRoot: FrameworkElement row })
            throw new InvalidOperationException("No file row to measure");

        void Match(string label, double a, double b)
        {
            App.Record($"{label} {a:F1} / {b:F1}");
            if (Math.Abs(a - b) > 1) throw new InvalidOperationException($"Misaligned {label}");
        }

        double CenterY(FrameworkElement element)
        {
            var bounds = BoundsOf(element);
            return bounds.Top + bounds.Height / 2;
        }
        Match("chat title", CenterY(FilesHeading), CenterY(TargetPicker));
        Match("chat icon", CenterY(TargetGlyph), CenterY(TargetTitle));
        Match("left rail", BoundsOf(Sidebar).Left, BoundsOf(SidebarChats).Left);
        var previous=BoundsOf(SidebarChats);
        foreach(var button in new[]{SyncFolderButton,TreeButton,SpaceButton,DriveFolderButton,ManagerSettings})
        {
            var bounds=BoundsOf(button);
            Match(button.Name+" left",bounds.Left,BoundsOf(SidebarChats).Left);
            Match(button.Name+" width",bounds.Width,BoundsOf(SidebarChats).Width);
            if(bounds.Top<previous.Bottom || bounds.Height<1 ||
               button.Content is not StackPanel rowContent || rowContent.Children.OfType<TextBlock>().Any(t=>t.IsTextTrimmed))
                throw new InvalidOperationException($"Sidebar command hidden or clipped: {button.Name}");
            previous=bounds;
        }
        Match("action buttons", CenterY(SaveButton), CenterY(OpenButton));
        Match("selection", BoundsOf(SelectionPanel).Right, BoundsOf(Files).Right + 8);
        var date = BoundsOf(DateHeading);
        var status = BoundsOf(StatusHeading);
        var value = (TextBlock)row.FindName("RowStatus");
        var name = BoundsOf(NameHeading);
        var size = BoundsOf(SizeHeading);
        Match("name", name.Left, BoundsOf((FrameworkElement)row.FindName("RowName")).Left);
        Match("status", status.Left, BoundsOf(value).Left);
        Match("date", date.Left, BoundsOf((FrameworkElement)row.FindName("RowDate")).Left);
        Match("size", size.Right, BoundsOf((FrameworkElement)row.FindName("RowSize")).Right);
        var statusWidth = date.Left - status.Left - 12;
        var sample = new TextBlock { FontFamily = value.FontFamily, FontSize = value.FontSize, Language = PageRoot.Language };
        foreach (var key in new[] { "Синхронизирован", "Только на ПК", "В Telegram", "Отправляется", "На устройстве", "Проверка" })
        {
            sample.Text = T(key);
            sample.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            if (sample.DesiredSize.Width > statusWidth + 1)
                throw new InvalidOperationException($"Status label clipped: {sample.Text}");
        }
        Match("square refresh", BoundsOf(RefreshButton).Width, BoundsOf(RefreshButton).Height);
        Match("queue at toolbar edge", BoundsOf(QueueButton).Right, BoundsOf(RefreshButton).Right);
        Match("queue centered on tabs", CenterY(QueueButton), CenterY(BackupsTab));
        if (BoundsOf(QueueButton).Left < BoundsOf(BackupsTab).Right + 5 || QueueButton.ActualWidth < 1)
            throw new InvalidOperationException("Queue overlaps file tabs");
        CheckQueuePanel();
        Match("toolbar start", BoundsOf(UploadButton).Left, BoundsOf(FileCard).Left + 17);
        Match("toolbar end", BoundsOf(RefreshButton).Right, BoundsOf(FileCard).Right - 17);
        Match("footer", BoundsOf(RefreshButton).Right + 4, BoundsOf(ClearSelectionButton).Right);
        if (Search.ActualWidth < 150 || Files.ActualHeight < 120 || SidebarChats.ActualHeight < 96)
            throw new InvalidOperationException("Insufficient space for file manager");
        Match("local folder with title",CenterY(TargetTitle),CenterY(LocalFolderButton));
        foreach (var button in new[] { RefreshButton, UploadButton })
        {
            Match(button.Name + " top", BoundsOf(Search).Top, BoundsOf(button).Top);
            Match(button.Name + " bottom", BoundsOf(Search).Bottom, BoundsOf(button).Bottom);
        }
    }

#if TFS_PREVIEW
    // Preview only. F2 toggles the registration lines without affecting layout or focus.
    private void SetupGuides()
    {
        var layer = new Canvas { IsHitTestVisible=false, Visibility=Visibility.Collapsed };
        Grid.SetColumnSpan(layer, 2);
        Manager.Children.Add(layer);
        PageRoot.PreviewKeyDown += (_, args) =>
        {
            if (args.Key != Windows.System.VirtualKey.F2) return;
            args.Handled = true;
            if (layer.Visibility == Visibility.Visible) { layer.Visibility = Visibility.Collapsed; return; }
            layer.Children.Clear();
            void Rule(double x, double y, double width, double height)
            {
                var line = new Border { Width=width, Height=height, Background=new Microsoft.UI.Xaml.Media.SolidColorBrush(
                    Windows.UI.Color.FromArgb(132, 50, 233, 203)) };
                Canvas.SetLeft(line, x - Manager.Padding.Left);
                Canvas.SetTop(line, y - Manager.Padding.Top);
                layer.Children.Add(line);
            }
            var card=BoundsOf(FileCard);
            foreach (double x in new[] {card.Left, BoundsOf(FileCount).Left, BoundsOf(NameHeading).Left,
                BoundsOf(StatusHeading).Left, BoundsOf(DateHeading).Left, BoundsOf(UploadButton).Left, BoundsOf(SizeHeading).Right, card.Right})
                Rule(x, Manager.Padding.Top, 1, Manager.ActualHeight-Manager.Padding.Top-Manager.Padding.Bottom);
            foreach (var item in new FrameworkElement[] {TargetPicker, Search, SaveButton})
            {
                var box=BoundsOf(item);
                Rule(card.Left,box.Top+box.Height/2,card.Width,1);
            }
            layer.Visibility=Visibility.Visible;
        };
    }
#endif
}
