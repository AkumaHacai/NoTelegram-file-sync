using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private static bool IsBackup(DriveFile? file) =>
        file?.IsBackup == true;

    private void UpdateFileActions()
    {
        var file = Selected;
        bool backup = IsBackup(file);
        SelectionPanel.Visibility = VisibleIf(file != null);
        FileSummary.Visibility = VisibleIf(file == null);
        SelectedFileName.Text = file?.DisplayName ?? "";
        SaveButton.Visibility = VisibleIf(!backup && file?.LocalOnly!=true);
        SaveButton.IsEnabled = !backup && file != null;
        OpenButton.IsEnabled = file != null;
        OpenButton.Content = T(file?.LocalOnly==true ? "Показать в папке" : backup ? "Восстановить…" : "Открыть");
        ActionHint.Text = file?.LocalOnly==true ? DriveClient.Display(file.LocalPath) : backup ? T("Ключ · {0}", ModeText(file!.KeyMode)) : T("Временная копия. Правки не синхронизируются.");
    }

    private ContentDialog FolderDialog(string title, StackPanel body, string primary)
    {
        return new ContentDialog
        {
            XamlRoot = PageRoot.XamlRoot, FlowDirection = Manager.FlowDirection, Language = PageRoot.Language,
            Title = T(title), PrimaryButtonText = T(primary), CloseButtonText = T("Отмена"),
            DefaultButton = ContentDialogButton.None,
            Content = new ScrollViewer
            {
                MaxHeight = 395, HorizontalScrollMode = ScrollMode.Disabled,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Padding = new Thickness(0,0,9,0), HorizontalContentAlignment = HorizontalAlignment.Stretch, Content = body
            }
        };
    }

    private static TextBlock Note(string text, bool strong = false) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, FontWeight = strong ? FontWeights.SemiBold : FontWeights.Normal
    };

    private static TextBlock PathText(string path) => new()
    {
        Text = path, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, FontSize = 13,
        FlowDirection = FlowDirection.LeftToRight, TextReadingOrder = TextReadingOrder.UseFlowDirection
    };

    private async Task<ContentDialogResult> ChooseFolderMode(string path)
    {
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(PathText(path));
        panel.Children.Add(Note(T("Копия — один зашифрованный архив. Для восстановления нужен ключ.")));
        panel.Children.Add(Note(T("Синхронизация отправляет файлы и изменения каждую минуту, пока открыто окно. Участники чата видят содержимое.")));
        var dialog = FolderDialog("Что сделать с папкой?", panel, "Создать копию");
        dialog.SecondaryButtonText = T("Синхронизация");
        return await dialog.ShowAsync();
    }

    // Keep the full selected path and validation errors next to the picker.
    // Neither picking a path nor cancelling a dialog creates anything on disk.
    private static void AddPathPicker(StackPanel panel, string label, Func<Task<string?>> pick, Action<string?> accept)
    {
        var button = new Button { Content = T(label), Padding = new Thickness(12, 7, 12, 7), CornerRadius = new CornerRadius(8) };
        var path = PathText("");
        var error = Note("");
        path.Visibility = error.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(path, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        AutomationProperties.SetLiveSetting(error, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Assertive);
        var field = new StackPanel { Spacing = 5 };
        field.Children.Add(button);
        field.Children.Add(path);
        field.Children.Add(error);
        panel.Children.Add(field);
        button.Click += async (_, _) =>
        {
            button.IsEnabled = false;
            try
            {
                if (await pick() is not { } selection) return;
                accept(selection);
                path.Text = selection;
                path.Visibility = Visibility.Visible;
                error.Visibility = Visibility.Collapsed;
            }
            catch (Exception ex)
            {
                accept(null);
                path.Visibility = Visibility.Collapsed;
                error.Text = T(ErrorMessage(ex));
                error.Visibility = Visibility.Visible;
            }
            finally { button.IsEnabled = true; }
        };
    }

    private static bool Inside(string folder, string path)
    {
        string relative = Path.GetRelativePath(folder, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(@"..\", StringComparison.Ordinal);
    }

    private async Task<string?> PickNewPath(string? source = null)
    {
        if (await PickFolderAsync() is not { } parent) return null;
        if (string.IsNullOrEmpty(parent) || !Path.IsPathFullyQualified(parent)) throw new IOException();
        string tag = DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture)
            + "-" + Guid.NewGuid().ToString("N")[..8];
        string path = Path.GetFullPath(Path.Combine(parent, source == null
            ? $"TFS-Restore-{tag}" : $"Backup-{Guid.NewGuid():N}.tfskey"));
        if (!ExplorerIntegration.LocalPath(path)) throw new IOException();
        if (Inside(SpaceRoot,path)) throw new InvalidOperationException("Выберите папку вне TFS Cloud.");
        if (source != null && Inside(source, path))
            throw new InvalidOperationException("Сохраните ключ вне копируемой папки.");
        if ((_folder != null && Inside(_folder, path)) || (_space!=null && Inside(_space.Root,path)))
            throw new InvalidOperationException("Выберите место вне синхронизируемой папки.");
        // The Rust writer checks again at the time of exclusive creation.
        if (Path.Exists(path)) throw new InvalidOperationException("Имя уже занято. Выберите папку ещё раз.");
        return path;
    }

    private async Task<string?> PickKey()
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(".tfskey");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        if (await picker.PickSingleFileAsync() is not { } file) return null;
        if (!ExplorerIntegration.LocalPath(file.Path) || !file.Path.EndsWith(".tfskey", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Для восстановления нужен ключ .tfskey.");
        return file.Path;
    }

    private static string Counts(long files, long bytes, long parts) =>
        T("Файлов {0} · {1} · Частей {2}", files, DriveFile.Bytes(bytes), parts);

    private void ShowBackupProgress(BackupProgress progress, long total = 0)
    {
        string stage = T(progress.Stage switch
        {
            "pack" => "Создаём архив…",
            "upload" => "Отправляем копию…",
            "download" => "Скачиваем копию…",
            "restore" => "Восстанавливаем файлы…",
            _ => "Резервная копия…"
        });
        TaskLabel.Text = stage + "  " + Counts(progress.Files, progress.Bytes, progress.Parts);
        Activity.IsIndeterminate = total <= 0 || progress.Stage != "pack";
        if (!Activity.IsIndeterminate)
            Activity.Value = Math.Clamp(100d * progress.Bytes / total, 0, 100);
    }

    private async Task CreateBackup(string source)
    {
        if (!DestinationActive) throw new InvalidOperationException(AccessChanged);
        if (_session == null || !ExplorerIntegration.LocalPath(source)) throw new IOException();
        if (Inside(SpaceRoot,source) || Inside(source,SpaceRoot)) throw new InvalidOperationException("Выберите папку вне TFS Cloud.");
        long chat = _destination.Id;
        TaskLabel.Text = T("Проверяем папку…");
        var cloud=_space;
        CloudFolder.Snapshot? snapshot=null;
        if(!App.Preview && cloud is {SelectedFolder:true})
        {
            if(Inside(cloud.Root,source))
                snapshot=await Task.Run(()=>cloud.PreviewSnapshot(source));
            else if(Inside(source,cloud.Root))
                throw new InvalidOperationException(CloudFolder.Incomplete);
        }
        var plan = App.Preview ? new BackupPlan(2, 8_594_128_935, 0, _session.Limit, "")
            : snapshot!=null ? new BackupPlan(snapshot.Files,snapshot.Bytes,0,_session.Limit,"")
            : await Client.PlanBackupAsync(source, chat);
        Progress.Visibility = Visibility.Collapsed;
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(Note(Destination(), true));
        panel.Children.Add(PathText(source));
        panel.Children.Add(Note(T("Файлов {0} · {1} · Пропущено {2}",
            plan.Files, DriveFile.Bytes(plan.Bytes), plan.Skipped), true));
        if(snapshot!=null)
            panel.Children.Add(Note(T("Перед упаковкой TFS скачает {0} во временную папку. Исходные файлы останутся в облаке.",DriveFile.Bytes(plan.Bytes))));
        if(plan.Skipped>0)
            panel.Children.Add(Note(T("Часть файлов не попадёт в копию. Проверьте число пропусков."),true));
        panel.Children.Add(Note(T("Зашифрованный архив разделим на части до {0}. Их число зависит от сжатия.",
            DriveFile.Bytes(plan.Limit))));
        var dialog = FolderDialog("Резервная копия", panel, "Создать и отправить");
        dialog.IsPrimaryButtonEnabled = false;
        KeyInput? input = null;
        input = new KeyInput(panel,_keyMode,false,()=>PickNewPath(source),
            ()=>dialog.IsPrimaryButtonEnabled = input?.Ready == true);
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || !input.Ready || App.Preview)
        {
            input.TakePassword();
            return;
        }

        TaskLabel.Text = T("Создаём архив…");
        Progress.Visibility = Visibility.Visible;
        BackupResult result;
        CloudFolder.BackupStage? stage=null;
        try
        {
            if(snapshot!=null)
            {
                if(_space!=cloud || _destination.Id!=chat) throw new InvalidOperationException(CloudFolder.SnapshotChanged);
                var queue=DispatcherQueue;
                stage=await Task.Run(()=>cloud!.StageSnapshot(snapshot,(number,name)=>queue.TryEnqueue(()=>
                    TaskLabel.Text=T("Скачиваем файлы для копии · {0} из {1}",number,snapshot.Files)+" · "+DriveClient.Display(Path.GetFileName(name),26))));
                source=stage.Path;
                plan=await Client.PlanBackupAsync(source,chat);
                if(plan.Skipped!=0 || plan.Bytes!=snapshot.Bytes || plan.Files!=snapshot.Files)
                    throw new InvalidOperationException(CloudFolder.Incomplete);
            }
            result=await Client.BackupAsync(source,input.Path,chat,plan.Token,p=>ShowBackupProgress(p,plan.Bytes),
                input.Mode,input.TakePassword());
        }
        finally
        {
            input.TakePassword();
            stage?.Dispose();
        }
        RememberTarget();
        if (result.File is { } catalog) await IndexFiles(_destination,[catalog]);
        Progress.Visibility = Visibility.Collapsed;
        var summary = new StackPanel { Spacing = 12 };
        summary.Children.Add(Note(T("Файлов {0} · Пропущено {1}",result.Files,result.Skipped),true));
        summary.Children.Add(Note(T("Исходные данные · {0}   Архив с каталогом · {1}",DriveFile.Bytes(result.Bytes),DriveFile.Bytes(result.Stored))));
        summary.Children.Add(Note(T("Частей отправлено {0}. Каталог опубликован последним.", result.Parts)));
        summary.Children.Add(PathText(result.Catalog));
        summary.Children.Add(Note(T("Ключ · {0}",ModeText(input.Mode)),true));
        if (input.Mode == "local") summary.Children.Add(PathText(input.Path));
        else summary.Children.Add(Note(T("Для восстановления откройте копию и введите пароль.")));
        var done = FolderDialog(result.Skipped>0?"Копия с пропусками":"Копия отправлена", summary, "");
        done.CloseButtonText = T("Готово");
        await done.ShowAsync();

        // A refresh failure does not invalidate a committed backup.
        TaskLabel.Text = T("Обновляем список…");
        Activity.IsIndeterminate = true;
        Progress.Visibility = Visibility.Visible;
        try { await LoadPage(false, ""); Search.Text = ""; }
        catch { Notify("Копия отправлена. Обновите список вручную.", InfoBarSeverity.Warning); }
        if (result.File is { } sent && _files.All(f => f.Id != sent.Id))
        {
            // The refresh resets Rust's allowed document list. Re-register
            // the confirmed upload if Telegram's search index hasn't caught up.
            try { await Client.LocateAsync(chat,sent.Id); }
            catch { Notify("Копия отправлена. Обновите список вручную.", InfoBarSeverity.Warning); }
            _files.Insert(0,sent);
            Filter();
        }
    }

    private async Task RestoreBackup(DriveFile file)
    {
        if (!DestinationActive) throw new InvalidOperationException(AccessChanged);
        Progress.Visibility = Visibility.Collapsed;
        long chat = _destination.Id;
        string? dest = null;
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(Note(TargetLabel(_destination)+"  ·  "+file.DisplayName,true));
        panel.Children.Add(Note(T("1. Укажите ключ или пароль копии.")));
        var dialog = FolderDialog("Восстановление из копии", panel, "Восстановить");
        KeyInput? input = null;
        void CheckReady() => dialog.IsPrimaryButtonEnabled = input?.Ready == true && dest != null;
        CheckReady();
        // A catalog caption can be edited in another client. Keep its suggested
        // location selectable so the user can recover even without the hint.
        var location = new ComboBox
        {
            ItemsSource = Modes.Select(mode => T("Ключ · {0}", ModeText(mode))).ToList(),
            SelectedIndex = Math.Max(0,Array.IndexOf(Modes,file.KeyMode)),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetName(location,T("Ключи копий"));
        var fields = new StackPanel { Spacing = 8 };
        panel.Children.Add(location);
        panel.Children.Add(fields);
        void ChangeLocation()
        {
            if (location.SelectedIndex < 0) return;
            input?.TakePassword();
            fields.Children.Clear();
            input = new KeyInput(fields,Modes[location.SelectedIndex],true,PickKey,CheckReady);
            CheckReady();
        }
        ChangeLocation();
        location.SelectionChanged += (_,_) => ChangeLocation();
        panel.Children.Add(Note(T("2. Выберите папку для восстановления.")));
        panel.Children.Add(Note(T("Файлы появятся в новой папке. Существующие файлы останутся на месте.")));
        AddPathPicker(panel, "Где создать папку…", () => PickNewPath(), path => { dest = path; CheckReady(); });
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || input?.Ready != true || dest == null || App.Preview)
        {
            input?.TakePassword();
            return;
        }
        TaskLabel.Text = T("Скачиваем копию…");
        Progress.Visibility = Visibility.Visible;
        var result = await Client.RestoreBackupAsync(file.Id, input.Path, dest, chat, p => ShowBackupProgress(p),
            input.Mode, input.TakePassword());
        Notify(T("Восстановлено файлов {0} · {1}", result.Files, DriveFile.Bytes(result.Bytes)) +
            (result.Skipped > 0 ? "  ·  " + T("Пропущено при создании копии {0}", result.Skipped) : "") + "  " + dest,
            result.Skipped > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success);
    }
}
