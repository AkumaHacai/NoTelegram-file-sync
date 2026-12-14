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
        SaveButton.IsEnabled = !_busy && !backup && file != null;
        OpenButton.IsEnabled = !_busy && file != null;
        OpenButton.Content = T(file?.LocalOnly==true ? "Показать в папке" : backup ? "Восстановить…" : "Открыть");
        ActionHint.Text = file?.LocalOnly==true ? DriveClient.Display(file.LocalPath) : backup ? T("Ключ ({0})", ModeText(file!.KeyMode)) : T("Временная копия. Правки не синхронизируются.");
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
        if (CloudRoots().Concat(_folders.Values).Any(root=>Inside(root,path)) || CloudNative.IsCloudPath(parent))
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
        T("Файлов {0} ({1}), частей {2}", files, DriveFile.Bytes(bytes), parts);

    private static void ShowBackupProgress(TransferJob job,BackupProgress progress, long total = 0)
    {
        string stage = T(progress.Stage switch
        {
            "pack" => "Создаём архив…",
            "upload" => "Отправляем копию…",
            "download" => "Скачиваем копию…",
            "restore" => "Восстанавливаем файлы…",
            _ => "Резервная копия…"
        });
        job.Report(stage+"  "+Counts(progress.Files,progress.Bytes,progress.Parts),
            total>0 && progress.Stage=="pack" ? 100d*progress.Bytes/total : null);
    }

    private async Task CreateBackup(string source)
    {
        if(App.Preview) { await PrepareBackup(source,_destination,Destination(),null); return; }
        FolderSafety.Require(source);
        if(CloudRoots().Any(root=>Overlap(root,source))) throw new InvalidOperationException(CloudFolder.LocalOnly);
        if(!await ChooseStorage(source,backup:true)) return;
        var target=_destination;
        var description=Destination();
        Schedule(target,WithName("Проверка папки",DriveClient.Display(Path.GetFileName(source))),
            job=>PrepareBackup(source,target,description,job));
    }

    private async Task PrepareBackup(string source,Target target,string description,TransferJob? preparation)
    {
        if (!target.Allowed) throw new InvalidOperationException(AccessChanged);
        if (_session == null || !ExplorerIntegration.LocalPath(source)) throw new IOException();
        if (Inside(SpaceRoot,source) || Inside(source,SpaceRoot)) throw new InvalidOperationException("Выберите папку вне TFS Cloud.");
        long chat=target.Id;
        if(!App.Preview)
        {
            if(CloudRoots().Any(root=>Overlap(root,source))) throw new InvalidOperationException(CloudFolder.LocalOnly);
            await Task.Run(()=>CloudFolder.RequireLocalSource(source));
        }
        var plan = App.Preview ? new BackupPlan(2, 8_594_128_935, 0, _session.Limit, "")
            : await Client.PlanBackupAsync(source, chat);
        if(preparation!=null) await WaitForDialog(preparation.Token);
        else Progress.Visibility=Visibility.Collapsed;
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(Note(description,true));
        panel.Children.Add(PathText(source));
        panel.Children.Add(Note(T("Файлов {0} ({1}), пропущено {2}",
            plan.Files, DriveFile.Bytes(plan.Bytes), plan.Skipped), true));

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
            if(preparation!=null) throw new OperationCanceledException();
            return;
        }

        preparation?.Token.ThrowIfCancellationRequested();
        var mode=input.Mode;
        var key=input.Path;
        var password=input.TakePassword();
        Schedule(target,WithName("Резервная копия",DriveClient.Display(Path.GetFileName(source))),async job=>
        {
            _creatingBackup=chat;
            RebuildSidebar();
            try
            {
                if(CloudRoots().Any(root=>Overlap(root,source))) throw new InvalidOperationException(CloudFolder.LocalOnly);
                await Task.Run(()=>CloudFolder.RequireLocalSource(source));
                var result=await Client.BackupAsync(source,key,chat,plan.Token,p=>ShowBackupProgress(job,p,plan.Bytes),mode,password);
                if(result.File is {} catalog) Published(target,catalog);
                Notify(T("Всего файлов {0}, пропущено {1}.",result.Files,result.Skipped)+" "+
                    T("Исходный размер {0}, размер архива с каталогом {1}.",DriveFile.Bytes(result.Bytes),DriveFile.Bytes(result.Stored))+
                    " "+T("Ключ ({0})",mode=="local"?key:ModeText(mode)),
                    result.Skipped>0?InfoBarSeverity.Warning:InfoBarSeverity.Success,
                    T(result.Skipped>0?"Копия с пропусками":"Копия отправлена")+$" ({TargetLabel(target)})");
            }
            finally
            {
                password="";
                _creatingBackup=null;
                RebuildSidebar();
            }
        });
    }

    private async Task RestoreBackup(DriveFile file)
    {
        if (!DestinationActive) throw new InvalidOperationException(AccessChanged);
        Progress.Visibility = Visibility.Collapsed;
        long chat = _destination.Id;
        string? dest = null;
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(Note(file.DisplayName,true));
        panel.Children.Add(Note(TargetLabel(_destination)));
        panel.Children.Add(Note(T("1. Укажите ключ или пароль копии.")));
        var dialog = FolderDialog("Восстановление из копии", panel, "Восстановить");
        KeyInput? input = null;
        void CheckReady() => dialog.IsPrimaryButtonEnabled = input?.Ready == true && dest != null;
        CheckReady();
        // A catalog caption can be edited in another client. Keep its suggested
        // location selectable so the user can recover even without the hint.
        var location = new ComboBox
        {
            ItemsSource = Modes.Select(mode => T("Ключ ({0})", ModeText(mode))).ToList(),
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
        var target=_destination;
        var mode=input.Mode;
        var key=input.Path;
        var password=input.TakePassword();
        Schedule(target,WithName("Восстановление из копии",file.DisplayName),async job=>
        {
            try
            {
                await VerifySelection(target,file);
                if(CloudRoots().Concat(_folders.Values).Any(root=>Inside(root,dest)))
                    throw new InvalidOperationException("Выберите место вне синхронизируемой папки.");
                var result=await Client.RestoreBackupAsync(file.Id,key,dest,chat,p=>ShowBackupProgress(job,p),mode,password);
                Notify((result.Skipped>0?T("Пропущено при создании копии {0}",result.Skipped)+". ":"")+T("Сохранено в {0}",dest),
                    result.Skipped>0?InfoBarSeverity.Warning:InfoBarSeverity.Success,
                    T("Восстановлено файлов {0} ({1})",result.Files,DriveFile.Bytes(result.Bytes)));
            }
            finally { password=""; }
        });
    }
}
