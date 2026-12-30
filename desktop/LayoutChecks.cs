using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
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

    private sealed class DelayedSearch : TextReader
    {
        internal readonly TaskCompletionSource<string?> Reply=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override Task<string?> ReadLineAsync()=>!Reply.Task.IsCompleted ? Reply.Task :
            Task.FromResult<string?>("""{"ok":true,"files":[{"id":91,"name":"report.pdf","size":1000,"date":100000},{"id":92,"name":"notes.txt","size":12,"date":100000}],"next":null}""");
    }

    private async Task CheckClearSearch(bool busy)
    {
        if(!App.Smoke || _client!=null || _session!=null) throw new InvalidOperationException("Expected offline search");
        var delayed=new DelayedSearch();
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var log=new StringWriter();
        var gate=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _client=new DriveClient(delayed,log);
        _session=new(42,1_990_000_000);
        try
        {
            Search.Text="report";
            var search=BrowsePage(false,Search.Text);
            var operation=busy ? Run("Обновляем список…",()=>gate.Task) : Task.CompletedTask;
            var cleared=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Clear(object sender,TextChangedEventArgs args) { if(Search.Text=="") cleared.TrySetResult(); }
            Search.TextChanged+=Clear;
            try
            {
                Search.Text="";
                await cleared.Task.WaitAsync(limit.Token);
            }
            finally { Search.TextChanged-=Clear; }
            delayed.Reply.SetResult("""{"ok":true,"files":[{"id":91,"name":"report.pdf","size":1000,"date":100000}],"next":null}""");
            await search.WaitAsync(limit.Token);
            if(busy && (_query!="" || log.ToString().Count(c=>c=='\n')!=1))
                throw new InvalidDataException("A stale search committed or a reload interrupted a foreground operation");
            gate.SetResult();
            await operation.WaitAsync(limit.Token);
            while(_readingQuery!=null) await Task.Delay(10,limit.Token);
            if(_query!="" || Search.Text!="" || Files.Items.Count!=2 || Files.Items[1] is not DriveFile { Id:92 } ||
                log.ToString().Count(c=>c=='\n')!=2)
                throw new InvalidDataException("A late search response replaced the full chat after clearing the input");
            App.Record($"Offline search clear with a pending response ready, busy={busy}");
        }
        finally
        {
            gate.TrySetResult();
            _client.Dispose();
            _client=null;
            _session=null;
        }
    }

    private static HyperlinkButton CheckFeedback(UIElement? content,bool compact=false)
    {
        if (content is not HyperlinkButton link || link.ContentTemplate==null || link.Content is not string title ||
            title!=T(compact ? "Обратная связь" : "Telegram-бот обратной связи") || AutomationProperties.GetName(link)!=title ||
            ToolTipService.GetToolTip(link) as string!="@ReplyForMe_app" ||
            AutomationProperties.GetHelpText(link)!="@ReplyForMe_app" ||
            link.NavigateUri?.AbsoluteUri!="https://t.me/ReplyForMe_app" || !link.IsEnabled || !link.IsTabStop ||
            link.ActualWidth<=0 || link.ActualHeight<32)
            throw new InvalidDataException($"Missing or incorrect Telegram feedback link in {Locale.Codes[Locale.Current]}");
        return link;
    }

    private void CheckWelcomeFeedback()
    {
        var link=CheckFeedback(WelcomeInfo.Child,compact:true);
        var bounds=RootBounds(link);
        if(WelcomeInfo.Visibility!=Visibility.Visible || bounds.Left<RootBounds(DragArea).Right-1 ||
            bounds.Right>PageRoot.ActualWidth-154 || bounds.Top<0 || bounds.Bottom>48 ||
            link.FlowDirection!=Viewport.FlowDirection || link.TabIndex<=Configure.TabIndex ||
            SignIn.TabIndex>=Configure.TabIndex || !link.IsHitTestVisible ||
            AutomationProperties.GetAutomationId(link)!="WelcomeFeedback")
            throw new InvalidDataException("Welcome feedback overlaps the draggable area or window controls");
        link.Measure(new Size(double.PositiveInfinity,double.PositiveInfinity));
        if(link.DesiredSize.Width>link.ActualWidth+1 || link.DesiredSize.Height>link.ActualHeight+1)
            throw new InvalidDataException("Welcome feedback is clipped");
        ShowPage(Settings);
        PageRoot.UpdateLayout();
        if(WelcomeInfo.Visibility!=Visibility.Collapsed)
            throw new InvalidDataException("Duplicate feedback outside the welcome page");
        App.Record($"Welcome feedback ready {Locale.Codes[Locale.Current]} {PageRoot.RequestedTheme}");
    }

    private static void CheckSettingsInfo(Grid row)
    {
        if (row.Children.Count!=2 || row.Children[1] is not Button check ||
            !Equals(check.Content,T("Проверить обновления")))
            throw new InvalidDataException("Missing update button next to feedback");
        var link=CheckFeedback(row.Children[0]);
        link.Measure(new Size(double.PositiveInfinity,double.PositiveInfinity));
        if (Math.Abs(link.ActualWidth-link.DesiredSize.Width)>1 || check.ActualWidth<=0 ||
            link.ActualWidth+check.ActualWidth+row.ColumnSpacing>row.ActualWidth+1 ||
            Grid.GetColumn(link)==Grid.GetColumn(check))
            throw new InvalidDataException($"Feedback clipped or misaligned in {Locale.Codes[Locale.Current]}");
        App.Record($"Feedback ready {Locale.Codes[Locale.Current]} {row.ActualWidth}: {link.ActualWidth} x {link.ActualHeight}");
    }

    private void CheckApiHelp()
    {
        if(!App.Smoke || _client!=null) throw new InvalidOperationException("Expected offline settings");
        ShowCredentialSource(env:true,saved:true);
        if(InputFields.Visibility!=Visibility.Collapsed || Forget.Visibility!=Visibility.Visible ||
            EnvironmentLabel.Visibility!=Visibility.Visible || EnvironmentLabel.Text!=T("Параметры из окружения") ||
            !Locale.Known(EnvironmentAndSavedHelp) ||
            SettingsHelp.Text!=T(EnvironmentAndSavedHelp))
            throw new InvalidDataException("Forgetting Windows credentials must not imply removing environment settings");
        ShowCredentialSource(env:true,saved:false);
        if(InputFields.Visibility!=Visibility.Collapsed || Forget.Visibility!=Visibility.Collapsed ||
            SettingsHelp.Text!=T("Параметры API заданы в окружении."))
            throw new InvalidDataException("Environment overrides manual sign-in");
        ShowCredentialSource(env:false,saved:true);
        if(InputFields.Visibility!=Visibility.Collapsed || Forget.Visibility!=Visibility.Visible ||
            EnvironmentLabel.Visibility!=Visibility.Collapsed || EnvironmentLabel.Text.Length!=0 ||
            SettingsHelp.Text!=T("Параметры защищены Windows. Для замены удалите сохранённые."))
            throw new InvalidDataException("Saved credentials belong in settings only");
        TestNetwork.IsChecked=true;
        ShowCredentialSource(env:false,saved:true);
        if(EnvironmentLabel.Visibility!=Visibility.Visible || EnvironmentLabel.Text!=T("Тестовая сеть"))
            throw new InvalidDataException("Test network warning must survive saved credentials");
        TestNetwork.IsChecked=false;
        ShowCredentialSource(env:false,saved:false);
        PageRoot.UpdateLayout();
        if(InputFields.Visibility!=Visibility.Visible || ApiSite.Visibility!=Visibility.Visible || Forget.Visibility!=Visibility.Collapsed ||
            EnvironmentLabel.Visibility!=Visibility.Visible ||
            EnvironmentLabel.Text!=T("Сначала укажите API ID и API Hash, затем войдите по QR-коду."))
            throw new InvalidDataException("Manual sign-in must be available without credentials");
        if(ApiSite.NavigateUri?.AbsoluteUri!="https://my.telegram.org/apps" ||
            !Equals(ApiSite.Content,T("Открыть my.telegram.org")) || !Equals(ApiHelp.Content,T("Помощь со входом")) ||
            !ApiSite.IsTabStop || !ApiHelp.IsTabStop || ApiSite.ActualWidth<1 || ApiHelp.ActualWidth<1 ||
            Math.Max(RootBounds(ApiSite).Left,RootBounds(ApiHelp).Left)<Math.Min(RootBounds(ApiSite).Right,RootBounds(ApiHelp).Right))
            throw new InvalidDataException("API site and help must be separate, accessible actions");
        var dialog=ApiHelpDialog();
        if(!Equals(dialog.Title,T(ApiHelpTitle)) || dialog.CloseButtonText!=T("Закрыть") ||
           dialog.SecondaryButtonText!=T(CisGuideTitle) ||
           dialog.Content is not ScrollViewer { Content:StackPanel content } || !string.IsNullOrEmpty(dialog.PrimaryButtonText))
            throw new InvalidDataException("Local help must close without submitting credentials");
        string HelpText() => string.Join(" ",content.Children.OfType<TextBlock>().Select(block=>block.Text));
        var help=HelpText();
        if(!help.Contains("my.telegram.org") || !help.Contains("API development tools") ||
           !help.Contains(T("Продолжить вход")) || !help.Contains("WARP"))
            throw new InvalidDataException("Missing browser instructions");
        SetApiHelpPage(dialog,true);
        var regional=HelpText();
        if(!Equals(dialog.Title,T(CisGuideTitle)) || dialog.SecondaryButtonText!=T("Назад") ||
           content.Children.Any(child=>child is not TextBlock) ||
           new[]{"my.telegram.org","zapret","WARP","API ID","API Hash",T("Прокси"),T("Проверить")}.Any(term=>!regional.Contains(term)))
            throw new InvalidDataException("Missing offline sign-in guide or unexpected interaction");
        SetApiHelpPage(dialog,false);
        if(HelpText()!=help || dialog.SecondaryButtonText!=T(CisGuideTitle) || _client!=null)
            throw new InvalidDataException("Sign-in help did not return to the original page");
        var valid=new Credentials("42",new string('a',32));
        if(ValidateManual(new("","")) || AppIdError.Visibility!=Visibility.Visible || AppHashError.Visibility!=Visibility.Visible ||
           Microsoft.UI.Xaml.Automation.AutomationProperties.GetHelpText(AppId)!=AppIdError.Text ||
           Microsoft.UI.Xaml.Automation.AutomationProperties.GetHelpText(AppHash)!=AppHashError.Text ||
           ValidateManual(valid with {Hash=new string('x',32)}) || AppIdError.Visibility!=Visibility.Collapsed ||
           AppHashError.Visibility!=Visibility.Visible || ValidateManual(valid with {Id="0"}) ||
           AppIdError.Visibility!=Visibility.Visible || AppHashError.Visibility!=Visibility.Collapsed ||
           ValidateManual(valid with {Id="2147483648"}) || !AppIdError.Text.Contains("2147483647") ||
           AutomationProperties.GetHelpText(AppId)!=AppIdError.Text || !ValidateManual(valid with {Id="2147483647"}) ||
           !ValidateManual(valid) || AppIdError.Visibility!=Visibility.Collapsed || AppHashError.Visibility!=Visibility.Collapsed ||
           !string.IsNullOrEmpty(Microsoft.UI.Xaml.Automation.AutomationProperties.GetHelpText(AppId)) ||
           !string.IsNullOrEmpty(Microsoft.UI.Xaml.Automation.AutomationProperties.GetHelpText(AppHash)) ||
           Status.IsOpen || _client!=null)
            throw new InvalidDataException("API field validation must stay local");
        App.Record($"API help ready {Locale.Codes[Locale.Current]} {PageRoot.RequestedTheme}");
    }

    private void CheckQuitWarnings()
    {
        if(QuitDialog(false,false)!=null || !Locale.Known("Завершить работу NoTFS"))
            throw new InvalidDataException("Idle quit must not ask, or missing tray command");
        foreach(var (transfers,cloud) in new[]{(true,false),(false,true),(true,true)})
        {
            var dialog=QuitDialog(transfers,cloud);
            if(dialog==null || dialog.DefaultButton!=ContentDialogButton.Close ||
                dialog.PrimaryButtonText!=T("Завершить работу") || dialog.CloseButtonText!=T("Отмена") ||
                !Equals(dialog.Title,T("Завершить работу NoTFS?")) || dialog.FlowDirection!=Manager.FlowDirection ||
                dialog.Content is not ScrollViewer { Content: StackPanel panel } ||
                panel.Children.Count!=(transfers && cloud ? 2 : 1))
                throw new InvalidDataException("Wrong quit action, scope or dialog default");
            var texts=panel.Children.Cast<Grid>().Select(x=>x.Children.OfType<TextBlock>().Single().Text).ToArray();
            if(texts.Contains(T(QuitTransferWarning))!=transfers || texts.Contains(T(QuitCloudWarning))!=cloud ||
                panel.Children.Cast<Grid>().Any(x=>x.Children.OfType<FontIcon>().Count()!=1))
                throw new InvalidDataException("Quit dialog risk rows are incomplete");
        }
        App.Record($"Quit warnings, button and safe defaults ready {PageRoot.Language} {PageRoot.ActualTheme}");
    }

    private void CheckLoadingGeometry()
    {
        CheckQuitWarnings();
        if (!App.Smoke || _client != null) throw new InvalidOperationException("Expected offline smoke mode");
        if (Title != "NoTFS" || WelcomeTitle.Text != Title || BrandTitle.Text != Title ||
            BrandVersion.Text!=$"v{Updates.DisplayVersion}" || BrandVersion.FontSize>=BrandTitle.FontSize)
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
            FileCard, Search, Files, StatusHeading, RefreshButton, UploadButton, BackupButton, AddFolderButton, QueueButton];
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
                PageRoot.UpdateLayout();
                var caption=new TextBlock { Text=T("Версии при изменениях"), FontFamily=SyncStatus.FontFamily,
                    FontSize=SyncStatus.FontSize, Language=PageRoot.Language };
                caption.Measure(new Size(double.PositiveInfinity,double.PositiveInfinity));
                if(caption.DesiredSize.Width>SyncStatus.MaxWidth)
                    throw new InvalidDataException("Transfer hides the sync mode");
                if(TransferSummary.ActualWidth<100 || TransferSummary.ActualHeight<1 ||
                   RootBounds(TransferSummary).Right>PageRoot.ActualWidth+1 ||
                   RootBounds(TransferSummary).Left<0 || QueueCount.Visibility!=Visibility.Visible)
                    throw new InvalidDataException("Active transfer summary is clipped");
                running = QueueCount.Text == "2" && QueueAccent.Visibility==Visibility.Visible &&
                    TransferSummary.Visibility==Visibility.Visible && TransferProgress.Value==50 && !TransferProgress.IsIndeterminate &&
                    TransferPercent.Text=="50%" && TransferLabel.Text=="label" &&
                    AutomationProperties.GetItemStatus(TransferSummary).Contains("example.txt") &&
                    ReferenceEquals(first, _queueRows[0]) &&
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
                QueueCount.Text != "0" || QueueAccent.Visibility!=Visibility.Collapsed || TransferSummary.Visibility!=Visibility.Collapsed || ClearQueueButton.Visibility != Visibility.Visible)
                throw new InvalidDataException("Queue progress, cancellation or completion failed");
            _transfers.ClearFinished();
            var stopped=_transfers.Enqueue(0,"Test","active.txt",job=>
            {
                if(!TransferProgress.IsIndeterminate) throw new InvalidDataException("Missing unknown-size transfer status");
                _queueRows.Single().Cancel();
                if(!job.Token.IsCancellationRequested || job.State!=TransferState.Cancelling)
                    throw new InvalidDataException("Active row did not signal the transfer");
                return Task.FromCanceled(job.Token);
            });
            if(stopped.State!=TransferState.Cancelled || QueueCount.Text!="0" || QueueAlert.Visibility!=Visibility.Collapsed)
                throw new InvalidDataException("Active cancellation failed");
            _transfers.ClearFinished();
            var failure=_transfers.Enqueue(0,"Test","failed.txt",_=>Task.FromException(new IOException("test")));
            if(failure.State!=TransferState.Failed || QueueAlert.Visibility!=Visibility.Visible ||
               QueueBadge.Visibility!=Visibility.Collapsed)
                throw new InvalidDataException("Failure looks like an idle queue");
            var warning=_transfers.Enqueue(0,"Test","warning.txt",job=>
            {
                if(QueueAlert.Visibility!=Visibility.Visible || QueueBadge.Visibility!=Visibility.Visible ||
                   QueueCount.Text!="1" || QueueCount.Visibility!=Visibility.Visible)
                    throw new InvalidDataException("Pending issue hid the active count");
                job.Warning="test";
                return Task.CompletedTask;
            });
            if(warning.State!=TransferState.Warning || QueueAlert.Visibility!=Visibility.Visible ||
               !(ToolTipService.GetToolTip(QueueButton) as string ?? "").Contains(T("Требуют внимания ({0})",2)))
                throw new InvalidDataException("Missing warning or issue count");
            _transfers.ClearFinished();
            if(QueueAlert.Visibility!=Visibility.Collapsed || QueueBadge.Visibility!=Visibility.Collapsed)
                throw new InvalidDataException("Attention indicator outlived queue history");
            RestoreDialog.CheckReports(this);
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
        var stable=UpdateDialog(new(Updates.Current,new("stable.msi",70_000_000,null)));
        bool preview=Updates.DisplayVersion.StartsWith($"{Updates.Current}-pre.",StringComparison.Ordinal);
        if((stable.PrimaryButtonText==T("Установить"))!=preview ||
            (stable.SecondaryButtonText==T("Пропустить версию"))!=preview)
            throw new InvalidDataException("Stable update from a preview with the same version was not offered correctly");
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
        CheckFileSettings();
        CheckExplorerSettings();
        CheckScheduleControls();
        CheckFolderControls();
        CheckHistoryControls();
        CheckCloudConsent();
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
        CheckForumAndRemoval();
        App.Record($"Topic and removal controls ready {Locale.Codes[Locale.Current]}");
        CheckFolderCommands();
        _backupsOnly=false;
        Filter();
        Files.SelectedIndex = 0;
        PageRoot.UpdateLayout();
    }

    private void CheckCloudConsent()
    {
        const string path=@"D:\Документы";
        var chat=new Target(-58,"Projects","group");
        var topic=new Target(-6_000_000_000_000_000_009,"Projects","group",true,chat.Id,9,TopicName:"Contracts");
        static StackPanel Body(ContentDialog dialog)
        {
            if(dialog.DefaultButton!=ContentDialogButton.Close ||
                dialog.Content is not ScrollViewer {Content:StackPanel stack} scroll)
                throw new InvalidDataException("Unsafe default action or missing scroll");
            scroll.Measure(new Size(412,double.PositiveInfinity));
            if(scroll.DesiredSize.Width>412 || scroll.DesiredSize.Height>396)
                throw new InvalidDataException("Unbounded confirmation panel");
            return stack;
        }
        var resend=ResendDialog(topic,"plans/Договор.docx");
        var prompt=Body(resend);
        var labels=prompt.Children.OfType<Grid>().SelectMany(g=>g.Children.OfType<TextBlock>()).Select(t=>t.Text).ToArray();
        if(!labels.SequenceEqual(new[]{"plans/Договор.docx",TargetOption.Caption(topic)}) ||
            !Equals(resend.Title,T("Отправить файл ещё раз?")) || resend.PrimaryButtonText!=T("Отправить снова") ||
            resend.CloseButtonText!=T("Отмена") || !prompt.Children.OfType<TextBlock>().Any(t=>
                t.Text==T("Telegram не подтвердил отправку. Если файл уже в чате, появится дубликат.")))
            throw new InvalidDataException("Retry must identify a single topic and file, warn about duplicates and default to cancel");
        foreach(var label in new[]{"Отправить файл ещё раз?","Отправить снова","Файл переименован",
            "Чтобы отправить правки, верните файлу «{0}» имя «{1}».",HistoryHint,
            "Недостаточно места. Проверьте свободное место на диске с папкой и на системном диске."})
            if(!Locale.Known(label)) throw new InvalidDataException("Missing delivery label "+label);
        if(!HistoryHint.Contains("NoTFS",StringComparison.Ordinal)) throw new InvalidDataException("Ambiguous version menu");
        var upload=SpaceConsent(topic,path,false,(128,9L<<30));
        var body=Body(upload);
        var lines=body.Children.OfType<TextBlock>().Select(t=>t.Text).ToArray();
        var header=body.Children.OfType<Grid>().SelectMany(g=>g.Children.OfType<TextBlock>()).Select(t=>t.Text).ToArray();
        if(upload.PrimaryButtonText!=T("Отправить и освободить место") || !header.Contains(path) ||
            !header.Contains(TargetOption.Caption(topic)) || !header.Contains(SourceTotal(128,9L<<30)) ||
            !lines.Contains(T("Для открытия нужны интернет и запущенный NoTFS.")) ||
            !lines.Contains(T("После проверки Windows освободит место.")) ||
            !lines.Contains(T("Участники увидят файлы, пути и правки.")) || lines.Length!=(Test?4:3))
            throw new InvalidDataException("Cloud folder confirmation lost its scope, total or consequences");
        static string[] Details(StackPanel body)
        {
            var extra=body.Children.OfType<Expander>().Single();
            if(extra.IsExpanded || extra.Content is not StackPanel details || extra.MinHeight>36)
                throw new InvalidDataException("Cloud folder disclosure");
            extra.IsExpanded=true;
            return details.Children.OfType<TextBlock>().Select(t=>t.Text).ToArray();
        }
        var details=Details(body);
        if(details.Length!=3 || !details.Contains(T(HistoryHint)) ||
            !details.Contains(T("NoTFS сам отправляет новые файлы и правки. Исключённые файлы останутся на ПК.")))
            throw new InvalidDataException("Cloud folder details");
        Body(upload);
        var reconnect=SpaceConsent(topic,path,false);
        var again=Body(reconnect);
        if(again.Children.OfType<TextBlock>().Any(label=>label.Text==T("После проверки Windows освободит место.")) ||
            !Details(again).SequenceEqual(details) || reconnect.PrimaryButtonText!=T("Подключить папку"))
            throw new InvalidDataException("Reconnect advertised eviction");
        foreach(bool single in new[]{true,false})
        {
            var view=SpaceConsent(single?topic:chat,path,true);
            var viewBody=Body(view);
            var visible=viewBody.Children.OfType<TextBlock>().Select(t=>t.Text).ToArray();
            var hidden=Details(viewBody);
            if(view.PrimaryButtonText!=T(single?"Подключить тему":"Подключить чат") || visible.Length!=(Test?3:2) ||
                !visible.Contains(T(single?"Правки отправляются в тему автоматически.":"Правки отправляются в чат автоматически.")) ||
                !visible.Contains(T("Новые файлы добавляйте вручную.")) || hidden.Length!=3 ||
                !hidden.Contains(T(single?"В Проводнике появятся документы темы. Исходная папка не изменится." :
                    "В Проводнике появятся все документы чата. Исходная папка не изменится.")) ||
                !hidden.Contains(T("При чтении NoTFS скачает файл целиком. Нужны интернет и запущенный NoTFS.")))
                throw new InvalidDataException("Chat and topic connection scope");
        }
        var restore=RestrictedFilesDialog(chat.Id,42001,["Home/setup.ps1","Home/options.reg"]);
        if(Body(restore).Children.OfType<ListView>().Single().Items.Count!=2 || restore.CloseButtonText!=T("Пропустить"))
            throw new InvalidDataException("Restricted restore skip");
    }

    private void CheckForumAndRemoval()
    {
        var group=new Target(-908,"Work","group",Forum:true);
        var general=new Target(-6000000000000000001,"Work › General","group",true,group.Id,1);
        var first=general with {Id=general.Id-1,TopicId=2,Title="Work › Design"};
        var second=first with {Id=first.Id-1,TopicId=3,Closed=true};
        var sendPicker=new ComboBox();
        var send=UploadConfirmation([@"D:\Notes.txt"],group,[Saved,group,second,first,first],sendPicker);
        if(sendPicker.Items.Count!=4 || sendPicker.SelectedIndex!=1 || !send.IsPrimaryButtonEnabled ||
           send.PrimaryButtonText!=T(ChooseTopic) || send.DefaultButton!=ContentDialogButton.None ||
           sendPicker.Items[2] is not ComboBoxItem {IsEnabled:false})
            throw new InvalidDataException("Explorer file command bypasses topic selection");
        sendPicker.SelectedIndex=3;
        if(sendPicker.SelectedItem is not ComboBoxItem {Tag:Target destination} || destination!=first ||
           !send.IsPrimaryButtonEnabled || send.PrimaryButtonText!=T("Отправить"))
            throw new InvalidDataException("Explorer target or confirmation changed");
        sendPicker=new ComboBox();
        send=UploadConfirmation([@"D:\Notes.txt"],first,[Saved,group],sendPicker);
        if(sendPicker.SelectedIndex!=-1 || send.IsPrimaryButtonEnabled)
            throw new InvalidDataException("Explorer silently replaced a missing chat");
        sendPicker=new ComboBox();
        send=UploadConfirmation([@"D:\Notes.txt"],Saved,null,sendPicker);
        if(sendPicker.Items.Count!=0 || !send.IsPrimaryButtonEnabled || send.PrimaryButtonText!=T("Отправить"))
            throw new InvalidDataException("In-app file uploads changed their destination");
        var previous=_destination;
        _targets.AddRange([group,general,first,second]);
        try
        {
            foreach(var target in new[]{group,general,second,first})
            {
                _destination=target;
                UpdateTargetButton();
                PageRoot.UpdateLayout();
                bool writable=target==first || target==general;
                var button=RootBounds(TopicButton);
                var local=RootBounds(LocalFolderButton);
                if(TopicButton.Visibility!=Visibility.Visible || !TopicButton.IsEnabled ||
                    UploadButton.IsEnabled!=writable || Manager.AllowDrop!=writable || SpaceButton.IsEnabled!=writable ||
                    button.Width<24 || button.Left<0 || button.Right>PageRoot.ActualWidth+1 ||
                    button.Left<local.Right-.5 && button.Right>local.Left+.5 ||
                    !TargetTitle.Text.Contains(target.Title,StringComparison.Ordinal))
                    throw new InvalidDataException($"Forum header, scope or write controls {target.TopicId}");
            }
            _destination=group;
            _folders.Add(group.Id,@"C:\Data");
            UpdateTargetButton();
            if(!LocalFolderButton.IsEnabled || Manager.AllowDrop)
                throw new InvalidDataException("A legacy connection must remain stoppable in a read-only forum");
        }
        finally
        {
            _folders.Remove(group.Id);
            _targets.RemoveAll(t=>t==group || t==general || t==first || t==second);
            _destination=previous;
            UpdateTargetButton();
            PageRoot.UpdateLayout();
        }
        if(TopicButton.Visibility!=Visibility.Collapsed)
            throw new InvalidDataException("Forum controls persisted in an ordinary chat");
        static TextBox TopicSearch(ContentDialog modal)
        {
            var body=(StackPanel)((ScrollViewer)modal.Content).Content;
            return body.Children.OfType<Grid>().SelectMany(g=>g.Children.OfType<TextBox>())
                .Single(t=>AutomationProperties.GetAutomationId(t)=="TopicSearch");
        }
        static string[] Captions(RadioButton radio)=>
            ((Grid)radio.Content).Children.OfType<Grid>().Single().Children.OfType<TextBlock>().Select(t=>t.Text).ToArray();
        var picker=new StackPanel();
        var dialog=TopicDialog(group,[general,first,second],picker,false,false,true);
        var choices=TopicChoices(picker).ToArray();
        if(dialog.IsPrimaryButtonEnabled || choices.Length!=3 || choices[2].IsEnabled ||
            AutomationProperties.GetName(dialog)!=T("Темы группы «{0}»",TargetOption.Caption(group)) ||
            ((Grid)choices[2].Content).Children.OfType<StackPanel>().Single().Children.OfType<FontIcon>().Count()!=1)
            throw new InvalidDataException("Forum write picker");
        choices[1].IsChecked=true;
        if(!dialog.IsPrimaryButtonEnabled || ChosenTopic(picker)?.TopicId!=2)
            throw new InvalidDataException("Forum selection");
        var search=TopicSearch(dialog);
        static double ListHeight(ContentDialog modal)
        {
            var body=(StackPanel)((ScrollViewer)modal.Content).Content;
            body.Measure(new Size(368,double.PositiveInfinity));
            return body.DesiredSize.Height;
        }
        double height=ListHeight(dialog);
        search.Text="#3";
        if(Math.Abs(ListHeight(dialog)-height)>1) throw new InvalidDataException("Topic search moved confirmation");
        if(TopicChoices(picker).Count()!=1 || dialog.IsPrimaryButtonEnabled || ChosenTopic(picker)!=null)
            throw new InvalidDataException("Forum search kept old selection");
        search.Text="";
        if(dialog.IsPrimaryButtonEnabled || TopicChoices(picker).Any(r=>r.IsChecked==true))
            throw new InvalidDataException("Clearing a search silently chose a topic");
        search.Text="unmatched";
        if(TopicChoices(picker).Any() || dialog.IsPrimaryButtonEnabled || Math.Abs(ListHeight(dialog)-height)>1)
            throw new InvalidDataException("Missing topic fell back to General");
        picker=new StackPanel();
        var separate=first with {Title="Work",TopicName="Work › Design"};
        var rtl=second with {Title="Work",TopicName="هماهنگی"};
        dialog=TopicDialog(group,[separate,rtl,general],picker,false,false,false);
        if(separate.TopicFor(group)!="Work › Design" || general.TopicFor(group)!="General" ||
            first.TopicFor(group)!="Design" || !separate.SameDestination(first) ||
            TargetOption.Caption(rtl).Contains('#') || !TargetOption.Caption(rtl).Contains(rtl.TopicName) ||
            !Captions(TopicChoices(picker).First()).SequenceEqual(["Work › Design"]))
            throw new InvalidDataException("A literal separator or legacy topic lost its real name");
        TopicSearch(dialog).Text="هماهنگی";
        if(TopicChoices(picker).Single() is not {IsEnabled:false,Tag:Target {TopicId:3}})
            throw new InvalidDataException("RTL topic search");
        picker=new StackPanel();
        dialog=TopicDialog(group,[general,first,second],picker,false,false,false);
        TopicSearch(dialog).Text="№ 2";
        var matched=TopicChoices(picker).Single();
        if(matched.Tag is not Target {TopicId:2} || !Captions(matched).SequenceEqual(["Design",T("№ {0}","2")]))
            throw new InvalidDataException("Search discarded distinguishing topic number");
        picker=new StackPanel();
        dialog=TopicDialog(group,[general,second],picker,true,false,false);
        if(TopicChoices(picker).First().Tag is not Target {WholeForum:true} || !TopicChoices(picker).Last().IsEnabled)
            throw new InvalidDataException("Legacy forum view or closed topic inaccessible");
        TopicSearch(dialog).Text="Design";
        if(TopicChoices(picker).Single().Tag is not Target {TopicId:3})
            throw new InvalidDataException("The whole forum appeared in a topic-only search");
        picker=new StackPanel();
        dialog=TopicDialog(group,[second],picker,false,true,false);
        if(!TopicChoices(picker).Single().IsEnabled)
            throw new InvalidDataException("Read-only recovery topic");

        var storage=new ComboBox();
        var link=new CheckBox();
        dialog=StorageDialog(@"C:\Work\Data",[group,first,second],storage,new(),link,reviewed:first,state:"removed");
        if(dialog.IsPrimaryButtonEnabled || link.Visibility!=Visibility.Visible ||
            storage.Items[4] is not ComboBoxItem {IsEnabled:false})
            throw new InvalidDataException("Reconnect without consent");
        link.IsChecked=true;
        if(!dialog.IsPrimaryButtonEnabled) throw new InvalidDataException("Explicit reconnect disabled");
        storage.SelectedIndex=2;
        if(dialog.PrimaryButtonText!=T(ChooseTopic) || link.IsChecked==true)
            throw new InvalidDataException("Forum picker must choose an explicit topic");

        var removalList=new ListView();
        dialog=RemovalPicker(first,new(["Data","Data 2"],false),removalList,null);
        if(dialog.IsPrimaryButtonEnabled || removalList.SelectedIndex!=-1) throw new InvalidDataException("Preselected removal");
        removalList.SelectedIndex=1;
        if(!dialog.IsPrimaryButtonEnabled || removalList.SelectedItem is not ListViewItem {Tag:"Data 2"})
            throw new InvalidDataException("Removal root choice");
        removalList=new ListView();
        dialog=RemovalPicker(first,new(["Data"],true),removalList,null);
        if(dialog.SecondaryButtonText!=T(KeepRemaining) || !dialog.IsPrimaryButtonEnabled)
            throw new InvalidDataException("Missing incomplete removal actions");
        var agree=new CheckBox();
        var plan=new RemovalPlan(first.Id,"Data",new string('a',64),false,3,7,35000000000,4,2,
            [new("Data/a",5),new("Data/b",1),new("Data/sub/",1)]);
        dialog=RemovalConfirmation(first,plan,agree);
        if(dialog.IsPrimaryButtonEnabled || dialog.DefaultButton!=ContentDialogButton.Close)
            throw new InvalidDataException("Deletion was enabled by default");
        if(dialog.Content is not ScrollViewer{Content:StackPanel review} ||
            review.Children.OfType<Expander>().Single() is not {IsExpanded:false,Content:StackPanel paths} ||
            paths.Children.Count!=3 || paths.Children[0] is not StackPanel item ||
            item.Children[0] is not TextBlock {Text:"Data/a"} || item.Children[1] is not TextBlock count ||
            count.Text!=T("Версий {0}",5)) throw new InvalidDataException("Wrong removal examples");
        _folders.Add(first.Id,@"C:\Data");
        try
        {
            if(ActiveSource(first.Id,"Data")!=@"C:\Data" || ActiveSource(first.Id,"Data 2")!=null ||
                ActiveSource(second.Id,"Data")!=null) throw new InvalidDataException("Wrong synchronization selected for disconnect");
        }
        finally {_folders.Remove(first.Id);}
        agree.IsChecked=true;
        if(!dialog.IsPrimaryButtonEnabled) throw new InvalidDataException("Confirmed removal unavailable");
        agree.IsChecked=false;
        if(dialog.IsPrimaryButtonEnabled) throw new InvalidDataException("Revoked removal consent");
        foreach(var key in new[]{RemoveTitle,KeepRemaining,CheckingRemoval,ChooseTopic,AllTopics,ClosedTopic,TopicRequired,"Пути в папке ({0} из {1})","Версий {0}"})
            if(!Locale.Known(key)) throw new InvalidDataException("Missing label "+key);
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
        if(other.Summary!=T("Выбрано папок {0} из {1}, файлов {2} ({3})",1,7,1,DriveFile.Bytes(7)) ||
            !other.Dialog.IsPrimaryButtonEnabled || picked.Online || picked.Destination!=known ||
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

    // Exercise the real automatic queue up to the adapter pipe. No Telegram,
    // shell registration, account storage or real wall-clock delay is needed.
    private async Task CheckSaveDispatch()
    {
        if(!App.Smoke || _client!=null || _history!=null || _watches.Count!=0 || _transfers.Active)
            throw new InvalidOperationException("Expected offline synchronization check");
        const long id=-8088;
        var target=new Target(id,"Offline docs","group");
        var root=Directory.CreateTempSubdirectory("NoTFS-auto-sync-");
        using var sink=new StringWriter();
        var profile=_session;
        var defaults=_automation;
        try
        {
            string path=root.FullName;
            File.WriteAllText(Path.Combine(path,"report.txt"),"saved");
            using var pin=CloudNative.LockRoot(path);
            string identity=CloudNative.RootIdentity(pin);
            var rules=new FileRules(Masks:"*.bak");
            _automation=defaults with {SyncMinutes=0};
            _client=new DriveClient(new StringReader(
                """{"ok":true,"state":"known"}"""+"\n"+
                """{"ok":true,"uploaded":1,"downloaded":0,"conflicts":0,"skipped":0}"""),sink);
            _session=new(42,1_990_000_000);
            _targets.Add(target);
            _connections[id]=(identity,rules,false);
            _folders[id]=path;
            _syncRules[id]=new(target,path,identity,rules,new(540,127),DateTimeOffset.UtcNow,"known");
            var watch=_watches[id]=new(target,path);
            long now=Environment.TickCount64;
            watch.Changes.Record("report.txt",now);
            void Tick()=>DispatchChanges(now+FolderChanges.QuietMs,DateTimeOffset.UtcNow);
            Tick();
            if(IsLive(id) || !watch.Changes.Pending || sink.ToString()!="") throw new InvalidDataException("Early legacy sync");
            _syncRules[id]=SyncRule.Live(target,path,identity,rules,"known",false);
            _syncJobs[id]=_transfers.Observe(id,target.Title,"test upload");
            Tick();
            if(!watch.Changes.Pending || sink.ToString()!="") throw new InvalidDataException("Save lost during transfer");
            _syncJobs[id].Finish(TransferState.Succeeded);
            _removing.Add(id);
            Tick();
            if(!watch.Changes.Pending || sink.ToString()!="") throw new InvalidDataException("Upload raced folder removal");
            _removing.Remove(id);
            Tick();
            Tick();
            var requests=sink.ToString().Split('\n',StringSplitOptions.RemoveEmptyEntries);
            if(watch.Changes.Pending || _syncJobs[id].State!=TransferState.Succeeded || requests.Length!=2)
                throw new InvalidDataException("Automatic save was not sent exactly once: "+_syncJobs[id].Detail);
            using var document=System.Text.Json.JsonDocument.Parse(requests[1]);
            var sent=document.RootElement;
            if(sent.GetProperty("op").GetString()!="sync" || sent.GetProperty("chat").GetInt64()!=id ||
                sent.GetProperty("repair").GetBoolean() || sent.GetProperty("receive").GetBoolean() ||
                sent.GetProperty("retry").GetArrayLength()!=1 || sent.GetProperty("retry")[0].GetString()!="report.txt" ||
                sent.GetProperty("rules").GetProperty("Exclude")[0].GetString()!="*.bak")
                throw new InvalidDataException("Save changed chat, file rules or transfer scope");
            await CheckInterruptedSaves(target,watch);
            await CheckScheduledLimit(target,path);
            await CheckOldPauses(target,path);
            DisconnectSync(id);
            if(watch.Listening || _watches.Count!=0) throw new InvalidDataException("Disconnect retained a file watcher");
        }
        finally
        {
            StopWatches();
            _removing.Remove(id);
            _folders.Remove(id);
            _connections.Remove(id);
            _syncRules.Remove(id);
            _syncJobs.Remove(id);
            _targets.Remove(target);
            _client?.Dispose();
            _client=null;
            _session=profile;
            _automation=defaults;
            _transfers.ClearFinished();
            root.Delete(true);
        }
        App.Record("Offline save dispatch, pinned selection, removal guard, transfer contention and stop ready");
    }

    // Give each offline operation its own deadline. A previous DPAPI write or
    // restart must not consume the next job's timeout. The process watchdog
    // still bounds the complete startup check.
    private async Task DrainOfflineSync(long? chat=null,[System.Runtime.CompilerServices.CallerLineNumber] int line=0)
    {
        bool Active()=>chat is long id ? _syncJobs.GetValueOrDefault(id) is {Active:true} : _transfers.Active;
        if(!Active()) return;
        var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Changed() { if(!Active()) done.TrySetResult(); }
        _transfers.Changed+=Changed;
        try { await done.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
        catch(TimeoutException ex) { throw new TimeoutException($"Offline sync still active at LayoutChecks.cs line {line}",ex); }
        finally { _transfers.Changed-=Changed; }
    }

    private async Task CheckScheduledLimit(Target target,string path)
    {
        var storage=Directory.CreateTempSubdirectory("NoTFS-timed-limit-");
        long id=target.Id;
        var live=_syncRules[id];
        var rule=live with {OnChange=false,Calendar=new(540,127),Due=DateTimeOffset.Now.AddDays(-1)};
        const string limit="""{"ok":false,"stop":"throttled","error":"limit"}""";
        const string known="""{"ok":true,"state":"known"}""";
        const string success="""{"ok":true,"uploaded":1,"downloaded":0,"conflicts":0,"skipped":0}""";
        using var wire=new StringWriter();
        try
        {
            _client?.Dispose();
            var access=System.Text.Json.JsonSerializer.Serialize(new{ok=true,id,kind="group",title=target.Title});
            _client=new DriveClient(new StringReader(string.Join('\n',limit,access,known,success)),wire);
            _syncRules[id]=rule;
            _syncStore=new SyncRuleStore(storage.FullName,"offline");
            _history=new JobHistory(storage.FullName,"offline");
            await _history.Load();
            CheckSchedules(DispatcherQueue.CreateTimer(),this);
            await DrainOfflineSync();
            var failed=_history.Items.Single();
            if(failed.Reason!=JobReason.Throttled || failed.RetryAt-failed.Finished!=TimeSpan.FromMinutes(15))
                throw new InvalidDataException("A limited access check lost its retry time");
            await Recheck();
            await DrainOfflineSync();
            _history=new JobHistory(storage.FullName,"offline");
            await _history.Load();
            await Recheck();
            await DrainOfflineSync();
            int Checks()=>wire.ToString().Split("\"op\":\"checktarget\"").Length-1;
            if(Checks()!=1 || _syncRules[id]!=rule || _history.Items.Count!=1)
                throw new InvalidDataException($"Scheduled access before the retry deadline: {Checks()} checks");
            // Age the stored deadline instead of waiting fifteen minutes.
            await new WorkJournal<JobRun>(storage.FullName,"offline","job-history")
                .Save([failed with {Reason=JobReason.Offline,RetryAt=DateTimeOffset.UtcNow.AddSeconds(-1)}]);
            await _history.Load();
            await Recheck();
            await DrainOfflineSync();
            await Recheck();
            await DrainOfflineSync();
            if(Checks()!=2 || _history.Items[0].Status!=JobStatus.Completed || _syncRules[id].DueAt<=DateTimeOffset.UtcNow)
                throw new InvalidDataException("The deferred slot must run exactly once after the deadline");
            App.Record("Offline scheduled sync honors the rate limit through wake and restart");
        }
        finally
        {
            _syncRules[id]=live;
            _waitingForAccess.Remove(id);
            PlanRecovery();
            _scheduleClock?.Stop();
            _history=null;
            _syncStore=null;
            storage.Delete(true);
        }
    }

    // An older build could leave a pause only in the history. Losing that entry
    // before the rule is saved must never count as an approval.
    private async Task CheckOldPauses(Target target,string path)
    {
        var storage=Directory.CreateTempSubdirectory("NoTFS-old-pause-");
        long id=target.Id;
        var plain=_syncRules[id] with {MassReviewRequired=false,ReviewedMassEdit=null};
        var binding=Binding(new(target,path,plain))??throw new InvalidDataException("No saved binding");
        const string known="""{"ok":true,"state":"known"}""";
        const string success="""{"ok":true,"uploaded":1,"downloaded":0,"conflicts":0,"skipped":0}""";
        using var wire=new StringWriter();
        int Requests()=>wire.ToString().Count(c=>c=='\n');
        async Task Reopen()
        {
            DisconnectSync(id);
            _awaitingDirectory.Remove(id);
            _history=new JobHistory(storage.FullName,"offline");
            await _history.Load();
            _syncStore=new SyncRuleStore(storage.FullName,"offline");
            _syncRules[id]=(await _syncStore.Read()).Single();
        }
        async Task Leave()
        {
            await new SyncRuleStore(storage.FullName,"offline").Save([plain]);
            await Reopen();
            var old=await _history!.Begin(binding,JobStart.Interval,null,true);
            await old.Finish(JobStatus.Failed,JobReason.MassEdit);
        }
        async Task Edit()
        {
            StopWatches();
            long tick=Environment.TickCount64;
            var watch=_watches[id]=new(target,path);
            watch.Changes.Record("report.txt",tick);
            DispatchChanges(tick+FolderChanges.MaxWaitMs,DateTimeOffset.UtcNow);
            await DrainOfflineSync(id);
            StopWatches();
        }
        async Task Refused(string step)
        {
            await Edit();
            if(!MassPaused(id) || IsLive(id) || _folders.GetValueOrDefault(id)!=path || Requests()!=0)
                throw new InvalidDataException($"{step}: paused={MassPaused(id)}, live={IsLive(id)}, requests={Requests()}");
        }
        try
        {
            _client?.Dispose();
            _client=new DriveClient(new StringReader(string.Join('\n',known,success,known,success)),wire);
            // The chat is missing at startup, so the folder cannot attach yet.
            foreach(bool menu in new[]{false,true})
            {
                await Leave();
                _targets.Remove(target);
                if(await TryRestoreRule(_syncRules[id]) || !_awaitingDirectory.Contains(id))
                    throw new InvalidDataException("A missing chat did not postpone the folder");
                if(menu) await ClearJobHistory(_history!);
                else await _history!.Clear();
                bool stored=(await new SyncRuleStore(storage.FullName,"offline").Read()).Single().MassReviewRequired;
                if(stored!=menu || _history!.Items.Count!=(menu?0:1) || !_awaitingDirectory.Contains(id))
                    throw new InvalidDataException("Clearing lost the pause or the pending reconnection");
                _targets.Add(target);
                await RestoreAvailableRules(_client,[target]);
                await Refused("Returning chat");
            }
            // The rule file stays locked while the history becomes readable.
            await Leave();
            _history=new JobHistory(storage.FullName,"offline");
            await RestoreScheduledFolder(_syncRules[id]);
            try
            {
                await SaveSyncRule(id,_syncRules[id] with {Rules=new FileRules(Masks:"*.old")});
                throw new InvalidDataException("An edit replaced the key of an unread pause");
            }
            catch(JobHistoryException) {}
            using(File.OpenRead(Path.Combine(storage.FullName,"sync-schedules-offline.dpapi")))
            {
                await _history.Load();
                await HoldOldPauses();
                await FinishMassReview(new(target,path,_syncRules[id]),binding,ContentDialogResult.None);
                await ClearJobHistory(_history);
            }
            if(_syncRules[id].MassReviewRequired || _history.Items.Count!=1)
                throw new InvalidDataException("A failed save released the only copy of the pause");
            await Refused("Locked rule");
            await Reopen();
            await RestoreScheduledFolder(_syncRules[id]);
            await Refused("Restart after a locked rule");
            if(!(await _syncStore!.Read()).Single().MassReviewRequired)
                throw new InvalidDataException("The pause was not saved after the lock ended");
            // One approval is enough, also after a restart.
            await FinishMassReview(new(target,path,_syncRules[id]),binding,ContentDialogResult.Primary);
            await DrainOfflineSync(id);
            await Reopen();
            await RestoreScheduledFolder(_syncRules[id]);
            await Edit();
            if(!IsLive(id) || Requests()!=4) throw new InvalidDataException("An approved folder asked again or did not resume");
            App.Record("Offline legacy pause survives a missing chat, a locked rule, cleared history and restart");
        }
        finally
        {
            if(!_targets.Contains(target)) _targets.Add(target);
            _awaitingDirectory.Remove(id);
            PlanRecovery();
            _scheduleClock?.Stop();
            _history=null;
            _syncStore=null;
            Status.IsOpen=false;
            storage.Delete(true);
        }
    }

    private async Task CheckInterruptedSaves(Target target,FolderWatch watch)
    {
        var storage=Directory.CreateTempSubdirectory("NoTFS-outage-");
        long id=target.Id;
        var active=_destination;
        var comparison=_comparisonFolder;
        const string known="""{"ok":true,"state":"known"}""";
        const string success="""{"ok":true,"uploaded":2,"downloaded":0,"conflicts":0,"skipped":0}""";
        long tick=Environment.TickCount64;
        async Task Dispatch()
        {
            tick=Math.Max(tick,Environment.TickCount64)+FolderChanges.MaxWaitMs;
            DispatchChanges(tick,DateTimeOffset.UtcNow);
            await DrainOfflineSync(id);
        }
        try
        {
            _history=new JobHistory(storage.FullName,"offline");
            await _history.Load();
            var binding=Binding(new(target,watch.Root))??throw new InvalidDataException("No live binding");
            foreach(var failure in new[]{
                """{"ok":false,"error":"offline","transient":true}""",
                """{"ok":true,"uploaded":1,"downloaded":0,"conflicts":0,"skipped":1,"retryConnection":true,"issues":[{"relative":"a.txt","reason":"send"}]}"""
            })
            {
                using var sink=new StringWriter();
                _client?.Dispose();
                _client=new DriveClient(new StringReader(string.Join('\n',known,failure,known,success)),sink);
                watch.Changes.Record("a.txt",tick);
                watch.Changes.Record("b.txt",tick);
                await Dispatch();
                if(!watch.Changes.Pending || _history.Last(binding.Key) is not {RetryAt:not null} failed)
                    throw new InvalidDataException("Lost a save during an outage: "+_syncJobs[id].Detail);
                watch.Changes.Record("later.txt",tick);
                // Advance the actual retry journal without dialing Telegram.
                foreach(int minutes in new[]{1,5,15})
                {
                    await Dispatch();
                    if(!watch.Changes.Pending || failed.RetryAt-failed.Finished!=TimeSpan.FromMinutes(minutes) ||
                        sink.ToString().Count(c=>c=='\n')!=2)
                        throw new InvalidDataException("A save bypassed the scheduled retry");
                    var retry=await _history.Begin(binding,JobStart.Interval,null,true,failed);
                    await retry.Finish(JobStatus.Failed,JobReason.Offline);
                    failed=retry.Run;
                }
                if(failed.RetryAt!=null) throw new InvalidDataException("Unexpected fourth retry");
                await Dispatch();
                await Dispatch();
                var requests=sink.ToString().Split('\n',StringSplitOptions.RemoveEmptyEntries);
                if(watch.Changes.Pending || requests.Length!=4 || _syncJobs[id].State!=TransferState.Succeeded)
                    throw new InvalidDataException("Missing or repeated recovery scan: "+_syncJobs[id].Detail);
                using var doc=System.Text.Json.JsonDocument.Parse(requests[^1]);
                var scan=doc.RootElement;
                if(scan.GetProperty("op").GetString()!="sync" || scan.GetProperty("chat").GetInt64()!=id ||
                    scan.GetProperty("retry").ValueKind!=System.Text.Json.JsonValueKind.Null ||
                    scan.GetProperty("repair").GetBoolean() || scan.GetProperty("receive").GetBoolean() ||
                    scan.GetProperty("rules").GetProperty("Exclude")[0].GetString()!="*.bak")
                    throw new InvalidDataException("Outage recovery must reconcile the same folder and rules");
            }
            using(var limited=new StringWriter())
            {
                _client?.Dispose();
                const string limitReply="""{"ok":false,"stop":"throttled","transient":false,"error":"limit"}""";
                _client=new DriveClient(new StringReader(string.Join('\n',known,limitReply,known,success)),limited);
                watch.Changes.Record("a.txt",tick);
                await Dispatch();
                await Dispatch();
                if(!IsLive(id) || _folders.GetValueOrDefault(id)!=watch.Root || _pausedSyncReasons.ContainsKey(id) ||
                    !watch.Changes.Pending || limited.ToString().Count(c=>c=='\n')!=2 ||
                    _history.Last(binding.Key) is not {Reason:JobReason.Throttled,RetryAt:not null} held)
                    throw new InvalidDataException("A rate limit detached the folder or skipped the pause: "+_syncJobs[id].Detail);
                await EndRetries(_history,held);
                watch.Changes.Interrupted(tick);
                await Dispatch();
                if(watch.Changes.Pending || limited.ToString().Count(c=>c=='\n')!=4 || _syncJobs[id].State!=TransferState.Succeeded)
                    throw new InvalidDataException("The folder did not resume after a rate limit: "+_syncJobs[id].Detail);
            }
            var stopped=await _history.Begin(binding,JobStart.Interval,null,true);
            await stopped.Finish(JobStatus.Failed,JobReason.Offline);
            watch.Changes.Interrupted(tick);
            watch.Changes.Record("later.txt",tick);
            await EndRetries(_history,stopped.Run);
            if(watch.Changes.Take(tick+FolderChanges.QuietMs) is not ["later.txt"] ||
                _history.Last(binding.Key) is not {Retryable:false,RetryAt:null})
                throw new InvalidDataException("Stopping retries discarded fresh saves or scheduled another catch-up");
            _syncStore=new SyncRuleStore(storage.FullName,"offline");
            await _syncStore.Save([_syncRules[id]]);
            using var paused=new StringWriter();
            _client?.Dispose();
            const string stop="""{"ok":false,"stop":"massEdit","transient":false,"error":"mass change"}""";
            _client=new DriveClient(new StringReader(string.Join('\n',known,stop,known,success,known,success)),paused);
            Status.IsOpen=false;
            watch.Changes.Record(null,tick);
            await Dispatch();
            var item=new ScheduleItem(target,watch.Root,_syncRules[id]);
            if(!Paused(item) || IsLive(id) || _folders.GetValueOrDefault(id)!=watch.Root ||
                Binding(item)!=binding || Status.IsOpen || !TrayLines().Contains(T("Требуется решение")) ||
                SidebarOption(target).ModeLabel!=T("Приостановлено") ||
                _history.Last(binding.Key) is not {Reason:JobReason.MassEdit,Retryable:false,RetryAt:null})
                throw new InvalidDataException("An old pause was hidden or interrupted the wrong chat");
            _destination=target;
            ShowFolderDecision();
            if(!Status.IsOpen || Status.Title!=T("Отправка приостановлена") ||
                Status.ActionButton is not Button {Tag:ScheduleItem} decision || decision.Content?.ToString()!=T(ReviewMassTitle))
                throw new InvalidDataException("No review action for the paused folder");
            Status.IsOpen=false;
            var transfer=_transfers.Observe(-1,"Other","test upload");
            try
            {
                await ReviewMassEdit(item);
                throw new InvalidDataException("Review started during another transfer");
            }
            catch(InvalidOperationException ex) when(ex.Message=="Дождитесь окончания операции.") {}
            finally { transfer.Finish(TransferState.Succeeded); }
            var dialog=MassEditDialog(item);
            if(dialog.DefaultButton!=ContentDialogButton.Close || dialog.SecondaryButtonText!=T("Открыть папку") ||
                dialog.PrimaryButtonText!=T("Синхронизировать сейчас") || dialog.Title?.ToString()!=T(ReviewMassTitle))
                throw new InvalidDataException("Mass review must require explicit consent");
            await FinishMassReview(item,binding,ContentDialogResult.None);
            DisconnectSync(id);
            await _history.Clear();
            _history=new JobHistory(storage.FullName,"offline");
            await _history.Load();
            _syncStore=new SyncRuleStore(storage.FullName,"offline");
            _syncRules[id]=(await _syncStore.Read()).Single();
            await RestoreScheduledFolder(_syncRules[id]);
            if(!Paused(item) || IsLive(id) || !Status.IsOpen || Status.ActionButton is not Button {Tag:ScheduleItem})
                throw new InvalidDataException("Restart bypassed mass review");
            try
            {
                await FinishMassReview(item,binding with {Key=new string('0',64)},ContentDialogResult.Primary);
                throw new InvalidDataException("Accepted a different connection during review");
            }
            catch(InvalidOperationException) {}
            await Dispatch();
            if(paused.ToString().Count(c=>c=='\n')!=2)
                throw new InvalidDataException("Mass edits were accepted without confirmation");
            // Leave this chat so a page refresh doesn't consume the fake
            // adapter's next pair of sync replies.
            _destination=active;
            Status.IsOpen=false;
            await FinishMassReview(item,binding,ContentDialogResult.Primary);
            await DrainOfflineSync(id);
            var sent=paused.ToString().Split('\n',StringSplitOptions.RemoveEmptyEntries);
            using var confirmed=System.Text.Json.JsonDocument.Parse(sent[^1]);
            if(sent.Length!=4 || !confirmed.RootElement.GetProperty("repair").GetBoolean() ||
                confirmed.RootElement.GetProperty("chat").GetInt64()!=id || !IsLive(id) ||
                _history.Last(binding.Key) is not {Status:JobStatus.Completed,Start:JobStart.Manual} ||
                (await _syncStore.Read()).Single().MassReviewRequired)
                throw new InvalidDataException("Manual confirmation did not resume the same connection");
            // Older builds could leave a pause only in the history, and that
            // history can become readable late. A refusal must outlive both.
            DisconnectSync(id);
            _syncRules[id]=(await _syncStore.Read()).Single();
            var unsaved=await _history.Begin(binding,JobStart.Interval,null,true);
            await unsaved.Finish(JobStatus.Failed,JobReason.MassEdit);
            _history=new JobHistory(storage.FullName,"offline");
            await RestoreScheduledFolder(_syncRules[id]);
            await _history.Load();
            await HoldOldPauses();
            if(!MassPaused(id)) throw new InvalidDataException("Late history released an old pause");
            await FinishMassReview(new(target,watch.Root,_syncRules[id]),binding,ContentDialogResult.None);
            DisconnectSync(id);
            await _history.Clear();
            _syncRules[id]=(await _syncStore.Read()).Single();
            await RestoreScheduledFolder(_syncRules[id]);
            if(!MassPaused(id) || IsLive(id) || paused.ToString().Count(c=>c=='\n')!=4)
                throw new InvalidDataException("Clearing the history approved an old pause");
            await SaveSyncRule(id,_syncRules[id] with {MassReviewRequired=false});
            // The rule may be saved before a new manual job reaches the
            // history. A stale copy of the old journal must not ask twice.
            DisconnectSync(id);
            _syncRules[id]=(await _syncStore.Read()).Single();
            var legacy=await _history.Begin(binding,JobStart.Interval,null,true);
            await legacy.Finish(JobStatus.Failed,JobReason.MassEdit);
            var oldHistory=new JobHistory(storage.FullName,"offline");
            await oldHistory.Load();
            await RestoreScheduledFolder(_syncRules[id]);
            if(!MassPaused(id)) throw new InvalidDataException("History-only pause ignored");
            await FinishMassReview(new(target,watch.Root,_syncRules[id]),binding,ContentDialogResult.Primary);
            await DrainOfflineSync(id);
            DisconnectSync(id);
            _history=oldHistory;
            _destination=target;
            _syncRules[id]=(await _syncStore.Read()).Single();
            Status.IsOpen=false;
            await RestoreScheduledFolder(_syncRules[id]);
            if(!IsLive(id) || Status.IsOpen || TrayLines().Contains(T("Требуется решение")) ||
                SidebarOption(target).ModeLabel!=T("Синхронизация включена") || paused.ToString().Count(c=>c=='\n')!=6)
                throw new InvalidDataException("Restart repeated a confirmed decision or sent an extra request");
            App.Record("Offline mass edit pause, cancellation, cleared history, restart, changed binding and explicit resume ready");
            App.Record("Offline legacy pause is scoped and acknowledged once even with stale history");
        }
        finally
        {
            _destination=active;
            _comparisonFolder=comparison;
            _scheduleClock?.Stop();
            _history=null;
            _syncStore=null;
            storage.Delete(true);
        }
        App.Record("Offline save recovery ready after both outage responses and three failed retries with periodic scans off");
    }

    private void CheckFolderControls()
    {
        if(TargetPicker.Content is not FontIcon {Glyph:"\uE721"} || AddFolderButton.Content is not FontIcon {Glyph:"\uE710"} ||
            FolderMenu(Saved).Items is not [MenuFlyoutItem add,MenuFlyoutSubItem get] ||
            add.Text!=T(AddFolderTitle) || get.Text!=T(DownloadFolderTitle) || get.Items.Count<2 ||
            get.Items.OfType<MenuFlyoutItem>().Any(item=>item.Text==T(RemoveTitle)))
            throw new InvalidDataException("The plus menu must only offer connect and download");
        foreach(var label in new[]{AddFolderTitle,DownloadFolderTitle,FolderSettingsTitle,ResumeFolder,SetBackup,DisableBackup,
            "Версии при изменениях","Полная копия ({0})","Сохранять версии при изменениях","Дополнительная сверка папок"})
            if(!Locale.Known(label)) throw new InvalidDataException("Missing label "+label);
        const string root=@"D:\Documents";
        const string identity="documents";
        var target=new Target(-482,"Files","group");
        var live=SyncRule.Live(target,root,identity,FileRules.Sync,"known",false);
        var full=new BackupRule(Guid.NewGuid(),target,root,identity,"local","","","",false,DateTimeOffset.UtcNow,Hours:24);
        _folders.Add(target.Id,root);
        _connections.Add(target.Id,(identity,live.Rules,false));
        _syncRules.Add(target.Id,live);
        try
        {
            var item=FolderRows().Single(s=>s.Target.Id==target.Id);
            if(BackupMenu(target,root).Items[0] is not MenuFlyoutItem current || !current.Text.Contains("Documents") ||
                BackupMenu(target,null).Items[0] is not MenuFlyoutItem other || other.Text!=T("Выбрать папку…"))
                throw new InvalidDataException("A linked folder should be available without another picker");
            var connection=new FolderEditor(this,item);
            if(connection.Legacy!=null || connection.Live.IsChecked!=true || connection.Resume.IsChecked!=true ||
                connection.Receive!=null || item.Due!=null || FolderStatus(item)!=SyncFrequency())
                throw new InvalidDataException("New sync should only offer saved versions");
            _rules.Add(full);
            if(FolderRows().Count(s=>s.Target.Id==target.Id)!=1 || Schedules().Count(s=>s.Target.Id==target.Id)!=2 ||
                AttachedBackup(item)!=full || !FolderHistory(item).SetEquals([Binding(item)!.Key,JobBinding.Backup(target,root,full).Key]) ||
                !FolderStatus(item).Contains(BackupFrequency(full),StringComparison.Ordinal))
                throw new InvalidDataException("Backup status is missing or duplicates the folder");
            var editor=new FolderEditor(this,item);
            if(!editor.Configure.IsEnabled || !editor.Disable.IsEnabled ||
                editor.Dialog.Content is not ScrollViewer {Content:StackPanel body})
                throw new InvalidDataException("Attached backup controls missing");
            body.Width=350;
            body.Measure(new Size(350,1000));
            if(body.DesiredSize.Height>395) throw new InvalidDataException("Folder settings unnecessarily scroll");
            editor.Resume.IsChecked=false;
            if(editor.Configure.IsEnabled || editor.Disable.IsEnabled) throw new InvalidDataException("Lost pending changes");
            var old=live with {OnChange=false,Calendar=new(540,127),Due=DateTimeOffset.UtcNow};
            var legacy=new FolderEditor(this,item with {Sync=old});
            if(legacy.Legacy?.Calendar!=old.Calendar || legacy.Live.IsChecked!=false)
                throw new InvalidDataException("Legacy sync time changed silently");
            legacy.Live.IsChecked=true;
            if(legacy.Legacy!.Panel.Visibility!=Visibility.Collapsed || legacy.Resume.Visibility!=Visibility.Visible)
                throw new InvalidDataException("Legacy switch to on-save failed");
        }
        finally
        {
            _rules.Remove(full);
            _syncRules.Remove(target.Id);
            _connections.Remove(target.Id);
            _folders.Remove(target.Id);
        }
        App.Record($"Folder menu, on-save sync, backup and title version {BrandVersion.Text} ready {Locale.Codes[Locale.Current]}");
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

    private void CheckExplorerSettings()
    {
        var pin=new CheckBox();
        var menu=new CheckBox();
        var docs=new CheckBox();
        var dialog=ExplorerDialog(ExplorerOptions.FoldersOnly,true,pin,menu,docs);
        if(!Equals(ExplorerButton.Content,T("Проводник…")) || !Equals(dialog.Title,T(ExplorerTitle)) ||
           dialog.FlowDirection!=Manager.FlowDirection || dialog.DefaultButton!=ContentDialogButton.None ||
           dialog.PrimaryButtonText!=T("Применить") || dialog.CloseButtonText!=T("Отмена") ||
           pin.IsChecked!=true || docs.IsChecked!=false || menu.IsChecked!=false || !docs.IsEnabled ||
           SpaceLabel.Text!=T("Режим облака") ||
           Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(SpaceButton)!=SpaceLabel.Text)
            throw new InvalidDataException("Explorer preferences or cloud mode label");
        foreach(var control in new[]{pin,menu,docs})
            if(control.Content is not TextBlock text || text.Text=="" ||
               Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(control)!=text.Text)
                throw new InvalidDataException("Unnamed Explorer option");
        docs.IsChecked=true;
        menu.IsChecked=true;
        pin.IsChecked=false;
        if(docs.IsEnabled || !menu.IsEnabled || menu.IsChecked!=true) throw new InvalidDataException("Explorer switches coupled");
        pin.IsChecked=true;
        if(!docs.IsEnabled || docs.IsChecked!=true || _explorer!=null || _explorerReady)
            throw new InvalidDataException("Explorer edits persisted before Apply");

        const long id=-765;
        const string folder=@"D:\Local folder";
        var target=new Target(id,"Offline","group");
        var backup=new BackupRule(Guid.NewGuid(),target,@"D:\Photos","photos","local","","","",false,DateTimeOffset.UtcNow);
        _folders.Add(id,folder);
        _connections.Add(id,("connected",FileRules.Sync,false));
        _syncRules.Add(id,new(target,folder,"connected",FileRules.Sync,new(540,127),DateTimeOffset.UtcNow,"new"));
        _rules.Add(backup);
        try
        {
            if(ExplorerConnection(folder)!=id || ExplorerConnection(folder+@"\sub")!=id ||
               ExplorerConnection(folder+" 2")!=null || ConnectedSources().Single()!=new ExplorerSource(folder,"connected"))
                throw new InvalidDataException("Explorer targeted the wrong chat or duplicated a folder");
            _folders.Remove(id);
            _rules.Remove(backup);
            backup=backup with {Hours=24};
            _rules.Add(backup);
            var sources=ConnectedSources().ToArray();
            if(sources.Length!=2 || !sources.Contains(new ExplorerSource(folder,"connected")) ||
               !sources.Contains(new ExplorerSource(backup.Source,backup.Identity)))
                throw new InvalidDataException("Missing scheduled folders in Explorer");
        }
        finally
        {
            _rules.Remove(backup);
            _syncRules.Remove(id);
            _connections.Remove(id);
            _folders.Remove(id);
        }
        App.Record($"Explorer preferences, folder routing and cloud mode ready {Locale.Codes[Locale.Current]}");
    }

    private void CheckFileSettings()
    {
        var baseline=_automation;
        var editor=new FileSettingsEditor(this,"settings-demo",null,false,null,0,false);
        var dialog=editor.Dialog;
        var sections=editor.Sections;
        string[] labels=["Синхронизация","Режим облака","Резервные копии","Занятые файлы","Журнал"];
        if(dialog.PrimaryButtonText!=T("Применить") || dialog.CloseButtonText!=T("Отмена") ||
            dialog.DefaultButton!=ContentDialogButton.None || sections.SelectedIndex!=0 ||
            sections.Items.Count!=labels.Length || !sections.SingleSelectionFollowsFocus || editor.Read(baseline)!=baseline ||
            editor.Receive!=null || editor.Catalog==null || editor.Free!=null)
            throw new InvalidDataException("File settings navigation or defaults");
        var backup=new FileSettingsEditor(this,null,null,false,null,0,true);
        var cloud=new FileSettingsEditor(this,null,@"C:\Test",true,@"C:\Cloud\"+new string('x',190),15,true);
        if(backup.Sections.SelectedIndex!=2 || cloud.Sections.SelectedIndex!=1 ||
            cloud.Receive?.IsChecked!=true || cloud.Free==null || SelectedMinutes(cloud.Free)!=15)
            throw new InvalidDataException("Wrong initial settings page or lost consent");
        // Attach the actual body to a XAML root so native templates, RTL and
        // narrow layouts run without opening a modal dialog or writing settings.
        dialog.Content=null;
        var body=editor.Body;
        Grid.SetRow(body,1);
        PageRoot.Children.Add(body);
        try
        {
            foreach(var width in new[]{672,424})
            {
                body.Width=width;
                body.Height=width==672 ? 432 : 308;
                for(int i=0;i<labels.Length;i++)
                {
                    sections.SelectedIndex=i;
                    PageRoot.UpdateLayout();
                    var item=(ListViewItem)sections.SelectedItem;
                    var pane=(FrameworkElement)item.Tag;
                    var list=RootBounds(sections);
                    var content=RootBounds(pane);
                    if(!Locale.Known(labels[i]) || Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(item)!=T(labels[i]) ||
                        pane.Visibility!=Visibility.Visible || body.Children.OfType<FrameworkElement>().Count(c=>c.Visibility==Visibility.Visible)!=2 ||
                        list.Left<content.Right-.5 && list.Right>content.Left+.5 || item.ActualHeight<40 || pane.ActualWidth<240 ||
                        pane is ScrollViewer view && view.ScrollableWidth>.5 ||
                        ((Grid)item.Content).Children.OfType<FontIcon>().Single().Visibility!=VisibleIf(width==672) ||
                        (list.Left<content.Left)!=(Manager.FlowDirection==FlowDirection.LeftToRight))
                        throw new InvalidDataException($"File settings layout {width}, page {i}, rail {list}, pane {content}");
                    // An unconfigured cloud page only has explanatory text.
                    if(i!=1 && pane is not Control {IsTabStop:true} &&
                        Microsoft.UI.Xaml.Input.FocusManager.FindFirstFocusableElement(pane)==null)
                        throw new InvalidDataException($"No keyboard destination on settings page {i}");
                }
            }
            sections.SelectedIndex=-1;
            if(sections.SelectedIndex!=4) throw new InvalidDataException("Settings page deselected");
            var sync=editor.SyncFiles.Masks;
            var archive=editor.BackupFiles.Masks;
            sync.Text="bad/name";
            archive.Text="bad?";
            if(editor.Validate() || sections.SelectedIndex!=0 || sync.Description==null)
                throw new InvalidDataException("Invalid sync filter stayed hidden");
            sync.Text="cache, *.log";
            if(sync.Description!=null || editor.Validate() || sections.SelectedIndex!=2 || archive.Description==null)
                throw new InvalidDataException("Invalid backup filter stayed hidden");
            archive.Text="*.bak";
            sections.SelectedIndex=3;
            var result=editor.Read(baseline);
            if(!editor.Validate() || archive.Description!=null || result.SyncRules.Masks!=sync.Text ||
                result.BackupRules.Masks!=archive.Text || _automation!=baseline)
                throw new InvalidDataException("Switching settings pages lost edits or saved before Apply");
        }
        finally { PageRoot.Children.Remove(body); }
        App.Record($"File settings navigation ready {Locale.Codes[Locale.Current]}");
    }

    private async Task CheckHistoryNavigation()
    {
        if(!App.Smoke || _history!=null) throw new InvalidDataException("Expected synthetic history");
        var dir=Directory.CreateTempSubdirectory("NoTFS-history-check-");
        ContentDialog? modal=null;
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            _history=new JobHistory(dir.FullName,"offline");
            await _history.Load();
            var binding=JobBinding.Sync(new(-11,"Studio","group"),@"D:\Documents","folder",FileRules.Sync);
            var attempt=await _history.Begin(binding,JobStart.Manual,null,false);
            await _history.Save(attempt.Run.End(JobStatus.Warning,JobReason.Busy,DateTimeOffset.UtcNow));
            var show=ShowJobHistory(null);
            while((modal=VisualTreeHelper.GetOpenPopupsForXamlRoot(PageRoot.XamlRoot)
                .Select(p=>p.Child).OfType<ContentDialog>().FirstOrDefault()) is not {IsLoaded:true})
            {
                if(show.IsCompleted) { await show; throw new InvalidDataException("History did not open"); }
                await Task.Delay(10,limit.Token);
            }
            modal.UpdateLayout();
            var list=((StackPanel)((ScrollViewer)modal.Content).Content).Children.OfType<ListView>().Single();
            var entry=(ListViewItem)list.Items.Single();
            if(modal.PrimaryButtonText!="" || modal.CloseButtonText!=T("Закрыть") ||
                !AutomationProperties.GetName(entry).Contains(T("Файл занят")) ||
                FrameworkElementAutomationPeer.CreatePeerForElement(entry)?.GetPattern(PatternInterface.Invoke)
                    is not IInvokeProvider open) throw new InvalidDataException("History row inaccessible");
            open.Invoke();
            while(list.Visibility==Visibility.Visible) await Task.Delay(10,limit.Token);
            if(modal.CloseButtonText!=T("Назад") || modal.PrimaryButtonText!="")
                throw new InvalidDataException("Unexpected retry for detached job");
            static Button? Back(DependencyObject node)
            {
                if(node is Button b && Equals(b.Content,T("Назад"))) return b;
                for(int i=0;i<VisualTreeHelper.GetChildrenCount(node);i++)
                    if(Back(VisualTreeHelper.GetChild(node,i)) is {} command) return command;
                return null;
            }
            modal.UpdateLayout();
            if(Back(modal) is not {} back ||
                FrameworkElementAutomationPeer.CreatePeerForElement(back)?.GetPattern(PatternInterface.Invoke)
                    is not IInvokeProvider previous) throw new InvalidDataException("History back inaccessible");
            previous.Invoke();
            while(list.Visibility!=Visibility.Visible) await Task.Delay(10,limit.Token);
            modal.Hide();
            await show.WaitAsync(limit.Token);
            if(_history.Items.Count!=1 || _history.Items[0].Status!=JobStatus.Warning)
                throw new InvalidDataException("Viewing a history row changed the job");
            App.Record("Offline history list, time, status, details, retry guard and back passed");
        }
        finally
        {
            _history=null;
            modal?.Hide();
            dir.Delete(true);
        }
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

    private void CheckListingRefresh()
    {
        var original=new Listing([.._files],_next);
        var rows=Enumerable.Range(1,48).Reverse().Select(id=>new DriveFile(id,$"{id}.txt",1,100000)).ToList();
        var first=new Listing(rows.Take(32).ToList(),16);
        PresentPage(first,false,"").GetAwaiter().GetResult();
        if(FileCount.Text!=T("Загружено {0}, есть ещё",32)) throw new InvalidDataException("Premature final count");
        PresentPage(new(rows.Skip(32).ToList(),null),true,"").GetAwaiter().GetResult();
        Files.SelectedIndex=40;
        Files.ScrollIntoView(Files.Items[35],ScrollIntoViewAlignment.Leading);
        PageRoot.UpdateLayout();
        var panel=(ItemsStackPanel)Files.ItemsPanelRoot;
        long anchor=((DriveFile)Files.Items[panel.FirstVisibleIndex]).Id;
        var selected=Selected?.Id;
        PresentPage(new([new DriveFile(49,"49.txt",1,100000),..rows],null),false,"",first:first).GetAwaiter().GetResult();
        PageRoot.UpdateLayout();
        if(anchor!=((DriveFile)Files.Items[panel.FirstVisibleIndex]).Id)
            throw new InvalidDataException($"Lost visible item {anchor}, index {panel.FirstVisibleIndex}");
        if(selected==null || Selected?.Id!=selected || Files.Items.Count!=49 || FileCount.Text!=T("Всего {0}",49))
            throw new InvalidDataException("Reload lost the second page, count or selection");
        CheckRecycledFileRows();
        PresentPage(original,false,"").GetAwaiter().GetResult();
        Files.SelectedIndex=-1;
        PageRoot.UpdateLayout();
        App.Record($"Paging and selection ready {Locale.Codes[Locale.Current]}");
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
        _syncRules[-9]=new(choices[2],path,"test",FileRules.Sync,new(540,127),DateTimeOffset.UtcNow,"new");
        picker=new ComboBox();
        storage=StorageDialog(path,choices,picker,new TextBox(),new CheckBox());
        if(picker.Items[4] is not ComboBoxItem {IsEnabled:false,Content:StackPanel reason} disabled ||
            !reason.Children.OfType<TextBlock>().Any(label=>label.Text==T("По расписанию")) ||
            !AutomationProperties.GetName(disabled).Contains(T("По расписанию"),StringComparison.Ordinal))
            throw new InvalidDataException("A scheduled chat needs a visible reason");
        _syncRules.Remove(-9);
        UpdateAccount();
        UpdateSection();
        picker=new ComboBox();
        storage=StorageDialog(path,choices,picker,new TextBox(),new CheckBox());
        if(picker.Items.Count!=5 || picker.Items[2] is not ComboBoxItem {IsEnabled:false,Tag:Target {Id:0}} ||
           picker.Items[3] is not ComboBoxItem {IsEnabled:false,Tag:Target {Id:-7}} ||
           picker.Items[4] is not ComboBoxItem {IsEnabled:true,Tag:Target {Id:-9}} ||
           new[]{AddFolderButton,LocalFolderButton,DriveFolderButton,TargetPicker,SpaceButton}.Any(b=>b.Visibility!=Visibility.Visible))
            throw new InvalidDataException("Occupied chat offered or sidebar commands hidden");
        picker=new ComboBox();
        storage=StorageDialog(path,choices,picker,new TextBox(),new CheckBox(),backup:true);
        if(picker.Items.Count!=5 || picker.SelectedItem is not ComboBoxItem {Tag:Target {Id:0}} || !storage.IsPrimaryButtonEnabled)
            throw new InvalidDataException("Independent backups lost access to a connected chat");
        _pendingSpaces.Clear();
        _folders.Clear();
        UpdateSpaceLabel();
        if(SpaceLabel.Text!=T("Режим облака") ||
            !Equals(ToolTipService.GetToolTip(SpaceButton),T("Файлы останутся видны на ПК. Для скачивания при открытии нужны интернет и запущенный NoTFS.")))
            throw new InvalidDataException("Missing on-demand explanation");
        picker=new ComboBox();
        storage=StorageDialog(path,choices,picker,new TextBox(),new CheckBox());
        picker.SelectedIndex=3;
        if(picker.SelectedItem is not ComboBoxItem {IsEnabled:true,Tag:Target {Id:-7}} || !storage.IsPrimaryButtonEnabled)
            throw new InvalidDataException("Stopped folder still blocks its chat");
        _comparisonFolder=null;
        _backupsOnly=false;
        UpdateFolderHint();
        if(SectionHint.Text!="" || SectionHint.Visibility!=Visibility.Collapsed || ToolTipService.GetToolTip(FileCount)!=null)
            throw new InvalidDataException("Disconnected chat claims to be syncing");
        _comparisonFolder=path;
        UpdateAccount();
        UpdateSection();
        if(LocalFolderLabel.Text!=T("Сравнение") || SyncChevron.Visibility!=Visibility.Visible ||
           SectionHint.Text!=T("Сравнение с открытым чатом. Файлы не отправляются."))
            throw new InvalidDataException("Comparison presented as an upload");
        _folders.Add(0,path);
        _comparisonBase=path;
        _comparison=new([],0,1797959842);
        UpdateAccount();
        if(ToolTipService.GetToolTip(StatusBadge) is not string status ||
            !status.Contains(T("Последняя полная проверка в {0}",_comparison.AuditTime!.Value.ToString("g")),StringComparison.Ordinal))
            throw new InvalidDataException("Full content check time missing");
        if(LocalFolderLabel.Text!=T("Синхронизация") || AddFolderButton.Visibility!=Visibility.Visible)
            throw new InvalidDataException("Cannot connect another folder during sync");
        _folders.Clear();
        ResetComparison();
        UpdateAccount();
        UpdateSection();
        picker=new ComboBox();
        storage=StorageDialog(null,[],picker,new TextBox(),new CheckBox());
        if(picker.Items.Count!=2 || storage.IsPrimaryButtonEnabled) throw new InvalidDataException("Create from picker");
        if(SettingsFlyout().Content is not StackPanel settings || settings.Children[^1] is not Border {Child:Grid {Children.Count:2}})
            throw new InvalidDataException("Settings need visible actions without scrolling");
        // WinUI resolves native button templates only in a visual tree.
        settings.VerticalAlignment=VerticalAlignment.Top;
        Grid.SetRow(settings,1);
        PageRoot.Children.Add(settings);
        try
        {
            PageRoot.UpdateLayout();
            CheckSettingsLayout(settings);
        }
        finally { PageRoot.Children.Remove(settings); }
    }

    private static Dictionary<string,Control> SettingsControls(FrameworkElement root)
    {
        static IEnumerable<Control> Read(FrameworkElement node)
        {
            if(node is Control control && AutomationProperties.GetAutomationId(control).Length>0) yield return control;
            IEnumerable<FrameworkElement> children=node switch
            {
                Panel p=>p.Children.OfType<FrameworkElement>(),
                ScrollViewer {Content:FrameworkElement inner}=>[inner],
                Border {Child:FrameworkElement inner}=>[inner],
                SelectorBar bar=>bar.Items,
                _=>[]
            };
            foreach(var child in children)
                foreach(var command in Read(child)) yield return command;
        }
        return Read(root).ToDictionary(c=>AutomationProperties.GetAutomationId(c));
    }

    private static void CheckSettingsLayout(StackPanel settings)
    {
        var controls=SettingsControls(settings);
        string[] ids=["SettingsTabs","SettingsGeneral","SettingsOther","SettingsLanguage","SettingsTips","SettingsKeyStorage",
            "SettingsFiles","SettingsFolders","SettingsExplorer","SettingsProxy","SettingsUpdates","SettingsFeedback",
            "SettingsStartup","SettingsBackground","SettingsApply","SettingsCancel"];
        if(!controls.Keys.Order().SequenceEqual(ids.Order()))
            throw new InvalidDataException("Missing or duplicate settings automation ID");
        var tabs=(SelectorBar)controls["SettingsTabs"];
        var mode=(ComboBox)controls["SettingsKeyStorage"];
        var apply=(Button)controls["SettingsApply"];
        var cancel=(Button)controls["SettingsCancel"];
        var link=(HyperlinkButton)controls["SettingsFeedback"];
        if(tabs.SelectedItem!=controls["SettingsGeneral"] || apply.Visibility!=Visibility.Visible ||
            ToolTipService.GetToolTip(apply)!=null || link.NavigateUri?.AbsoluteUri!="https://t.me/ReplyForMe_app" ||
            AutomationProperties.GetName(link)!=T("Telegram-бот обратной связи") ||
            AutomationProperties.GetHelpText(link)!="@ReplyForMe_app" || !link.IsTabStop)
            throw new InvalidDataException("Settings tab, tooltip or bot link");
        Rect Bounds(FrameworkElement element)=>element.TransformToVisual(settings).TransformBounds(
            new Rect(0,0,element.ActualWidth,element.ActualHeight));
        var actionsTop=Bounds(apply).Top;
        var startup=(CheckBox)controls["SettingsStartup"];
        var background=(CheckBox)controls["SettingsBackground"];
        if(AutomationProperties.GetName(startup)!=T("Запускать при входе в Windows") ||
            AutomationProperties.GetName(background)!=T("Работать в фоне после закрытия окна") ||
            Bounds(startup).Bottom>Bounds(background).Top || Bounds(background).Bottom>actionsTop+1)
            throw new InvalidDataException("Overlapping or unnamed startup settings");
        startup.IsChecked=true;
        tabs.SelectedItem=(SelectorBarItem)controls["SettingsOther"];
        settings.UpdateLayout();
        if(apply.Visibility!=Visibility.Visible || !Equals(cancel.Content,T("Отмена")))
            throw new InvalidDataException("Startup-only edit lost Apply");
        tabs.SelectedItem=(SelectorBarItem)controls["SettingsGeneral"];
        startup.IsChecked=false;
        int original=mode.SelectedIndex;
        foreach(int i in Enumerable.Range(0,Modes.Length))
        {
            mode.SelectedIndex=i;
            settings.UpdateLayout();
            if(Math.Abs(Bounds(apply).Top-actionsTop)>1 || Math.Abs(apply.ActualWidth-cancel.ActualWidth)>1 ||
                AutomationProperties.GetHelpText(mode)!=ModeDescription(Modes[i]) ||
                (i==0 && ModeDescription(Modes[i])!=T("Храните ключ вне исходной папки.")))
                throw new InvalidDataException($"Settings hint or actions moved {Locale.Codes[Locale.Current]} {i}");
        }
        mode.SelectedIndex=original;
        tabs.SelectedItem=(SelectorBarItem)controls["SettingsOther"];
        settings.UpdateLayout();
        if(apply.Visibility!=Visibility.Collapsed || !Equals(cancel.Content,T("Закрыть")))
            throw new InvalidDataException("Section list has no pending changes");
        string[] commands=["SettingsFiles","SettingsFolders","SettingsExplorer","SettingsProxy","SettingsUpdates","SettingsFeedback"];
        double last=0;
        foreach(string id in commands)
        {
            var bounds=Bounds(controls[id]);
            if(bounds.Top<last-.5 || bounds.Width<300 || bounds.Right>settings.ActualWidth+1 || bounds.Height<32)
                throw new InvalidDataException($"Settings section overlap {id} {bounds}");
            last=bounds.Bottom;
        }
        if(last>Bounds(cancel).Top+1) throw new InvalidDataException("Settings list overlaps footer");
        tabs.SelectedItem=(SelectorBarItem)controls["SettingsGeneral"];
        mode.SelectedIndex=(original+1)%Modes.Length;
        tabs.SelectedItem=(SelectorBarItem)controls["SettingsOther"];
        settings.UpdateLayout();
        if(apply.Visibility!=Visibility.Visible || !Equals(cancel.Content,T("Отмена")))
            throw new InvalidDataException("Unsaved settings lost Apply on the second tab");
        if(settings.ActualHeight>500 || settings.ActualHeight<280)
            throw new InvalidDataException($"Settings height {settings.ActualHeight}");
        App.Record($"Folder commands and settings ready {Locale.Codes[Locale.Current]} {settings.ActualHeight}");
    }

    private async Task CheckSettingsDraft()
    {
        if(!App.Smoke || _client!=null) throw new InvalidOperationException("Expected offline settings");
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var saved=(_keyMode,_showTips,Locale.Current);
        var popup=SettingsFlyout();
        var panel=(StackPanel)popup.Content;
        var controls=SettingsControls(panel);
        var tabs=(SelectorBar)controls["SettingsTabs"];
        var language=(ComboBox)controls["SettingsLanguage"];
        var tips=(CheckBox)controls["SettingsTips"];
        var startup=(CheckBox)controls["SettingsStartup"];
        var background=(CheckBox)controls["SettingsBackground"];
        if(startup.IsChecked!=false || background.IsChecked!=false) throw new InvalidDataException("Startup must be opt-in");
        startup.IsChecked=background.IsChecked=true;
        var mode=(ComboBox)controls["SettingsKeyStorage"];
        void Invoke(string id)
        {
            if(FrameworkElementAutomationPeer.CreatePeerForElement(controls[id])?.GetPattern(PatternInterface.Invoke)
                is not IInvokeProvider action) throw new InvalidDataException($"Cannot invoke {id}");
            action.Invoke();
        }
        int opened=0,closed=0;
        popup.Opened+=(_,_)=>opened++;
        popup.Closed+=(_,_)=>closed++;
        popup.ShowAt(ManagerSettings);
        while(opened==0) await Task.Delay(10,limit.Token);
        int nextLanguage=(Locale.Current+1)%Locale.Codes.Length;
        bool nextTips=!_showTips;
        language.SelectedIndex=nextLanguage;
        mode.SelectedIndex=2;
        tips.IsChecked=nextTips;
        void CheckDraft(string source)
        {
            if(!popup.IsOpen || !panel.IsLoaded || language.SelectedIndex!=nextLanguage ||
                startup.IsChecked!=true || background.IsChecked!=true || _background || _signIn ||
                mode.SelectedIndex!=2 || tips.IsChecked!=nextTips || (_keyMode,_showTips,Locale.Current)!=saved)
                throw new InvalidDataException($"Settings draft lost or committed after {source}");
        }
        tabs.SelectedItem=(SelectorBarItem)controls["SettingsOther"];
        panel.UpdateLayout();
        CheckDraft("switching tabs");
        Invoke("SettingsFiles");
        ContentDialog? Child()=>VisualTreeHelper.GetOpenPopupsForXamlRoot(PageRoot.XamlRoot)
            .Select(p=>p.Child).OfType<ContentDialog>().FirstOrDefault();
        ContentDialog? child;
        while((child=Child()) is not { IsLoaded:true }) await Task.Delay(10,limit.Token);
        child.Hide();
        while(opened<2) await Task.Delay(10,limit.Token);
        CheckDraft("file settings");
        var checking=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _updateCheck=checking.Task;
        Invoke("SettingsUpdates");
        while(closed<2) await Task.Delay(10,limit.Token);
        if(popup.IsOpen || opened!=2 || CheckUpdates(manual:true)!=checking.Task)
            throw new InvalidDataException("Settings blocked an update check already in progress");
        checking.SetResult();
        while(opened<3) await Task.Delay(10,limit.Token);
        CheckDraft("update check");
        if(tabs.SelectedItem!=controls["SettingsOther"]) throw new InvalidDataException("Wrong tab on return");
        tabs.SelectedItem=(SelectorBarItem)controls["SettingsGeneral"];
        panel.UpdateLayout();
        CheckDraft("back to General");
        Invoke("SettingsCancel");
        while(closed<3) await Task.Delay(10,limit.Token);
        if((_keyMode,_showTips,Locale.Current)!=saved)
            throw new InvalidDataException("Cancel committed the settings draft");
        App.Record("Offline settings draft survived file and update dialogs and was cancelled");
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
        Match("folder button", CenterY(FilesHeading), CenterY(AddFolderButton));
        Match("chat title", CenterY(FilesHeading), CenterY(TargetPicker));
        Match("chat icon", CenterY(TargetGlyph), CenterY(TargetTitle));
        Match("left rail", BoundsOf(Sidebar).Left, BoundsOf(SidebarChats).Left);
        var previous=BoundsOf(SidebarChats);
        foreach(var button in new[]{SpaceButton,DriveFolderButton,ManagerSettings})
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
        Match("queue centered on folder command", CenterY(QueueButton), CenterY(LocalFolderButton));
        if (BoundsOf(QueueButton).Left < BoundsOf(LocalFolderButton).Right + 3 || QueueButton.ActualWidth < 1)
            throw new InvalidOperationException("Queue overlaps folder command");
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
