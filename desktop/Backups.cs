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

    private void ShowFileSummary() =>
        FileSummary.Visibility=VisibleIf(Selected==null && (!_compact || StatusBadge.Visibility==Visibility.Visible));

    private void UpdateFileActions()
    {
        var file = Selected;
        bool backup = IsBackup(file);
        SelectionPanel.Visibility = VisibleIf(file != null);
        ShowFileSummary();
        SelectedFileName.Text = file==null ? "" : _compact ? T("Выбран 1 файл") : file.DisplayName;
        bool restricted=file is {LocalOnly:false,Restricted:true} && !backup;
        SaveButton.Content=T(_compact ? "Сохранить" : "Скачать");
        SaveButton.Visibility = VisibleIf(!backup && !restricted && file?.LocalOnly!=true);
        SaveButton.IsEnabled = !_busy && !backup && file != null;
        OpenButton.IsEnabled = !_busy && file != null;
        OpenButton.Content = T(restricted ? "Скачать без запуска" : file?.LocalOnly==true ? "Показать в папке" : backup ? "Восстановить…" : "Открыть");
        ActionHint.Text = restricted ? T("Файл можно сохранить. NoTFS не будет его запускать.") : file?.LocalOnly==true ? DriveClient.Display(file.LocalPath) : backup ? T("Ключ ({0})", ModeText(file!.KeyMode)) : T("Правки копии не синхронизируются");
        ActionHint.Visibility=VisibleIf(!_compact || restricted || backup || file?.LocalOnly==true);
        string info=file==null ? "" : file.DisplayName+"\n"+ActionHint.Text;
        ToolTipService.SetToolTip(SelectedFileName,info);
        AutomationProperties.SetHelpText(SelectedFileName,info);
        ToolTipService.SetToolTip(OpenButton,ActionHint.Text);
    }

    private ContentDialog FolderDialog(string title, StackPanel body, string primary)
    {
        var dialog = new ContentDialog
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
        // A foreground operation may have been hidden while awaiting I/O.
        // Automatic busy-file questions are deferred before reaching here.
        dialog.Opened+=(_,_)=>{
            if(!AppWindow.IsVisible && !_quitting && !App.Smoke && !App.Preview)
                ReceivePath(ExplorerRequest.Show);
        };
        return dialog;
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
        panel.Children.Add(Note(T("Файлы сохранятся в зашифрованном архиве. Для восстановления нужен ключ.")));
        panel.Children.Add(Note(T("NoTFS отправит файлы из этой папки и подпапок. Участники чата увидят их содержимое и пути.")));
        panel.Children.Add(Note(SyncFrequency()));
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
            "verify" => "Проверяем восстановление…",
            "restore" => "Восстанавливаем файлы…",
            _ => "Резервная копия…"
        });
        job.Report(stage+"\n"+Counts(progress.Files,progress.Bytes,progress.Parts),
            total>0 && progress.Stage=="pack" ? 100d*progress.Bytes/total : null);
    }

    private const string ShadowTitle="Снимок Windows (VSS)";
    private async Task CreateBackup(string source,bool shadow=false,Target? connected=null,bool timed=false)
    {
        if(App.Preview) { await PrepareBackup(source,_destination,Destination(_destination),null); return; }
        source=FolderSafety.RequireSource(source);
        if(CloudRoots().Any(root=>Overlap(root,source))) throw new InvalidOperationException(CloudFolder.LocalOnly);
        if(shadow)
        {
            var panel=new StackPanel{Spacing=10};
            panel.Children.Add(PathText(source));
            panel.Children.Add(Note(T("Windows запросит права администратора. Для временной копии нужно место на диске. Снимок будет удалён до отправки.")));
            panel.Children.Add(Note(T("Снимок подходит для занятых файлов. Для работающих серверных баз используйте экспорт.")));
            if(await FolderDialog(ShadowTitle,panel,"Далее").ShowAsync()!=ContentDialogResult.Primary) return;
        }
        Target target;
        string? identity=null;
        if(connected!=null)
        {
            if(_folders.GetValueOrDefault(connected.Id)!=source || !_connections.TryGetValue(connected.Id,out var binding)
                || timed && _ruleStore==null || _transfers.Active)
                throw new InvalidOperationException(ReviewSchedule);
            target=_targets.FirstOrDefault(t=>t.CanWrite && t.SameDestination(connected))
                ??throw new InvalidOperationException(AccessChanged);
            identity=binding.Identity;
            using var pin=CloudNative.LockRoot(source);
            if(CloudNative.RootIdentity(pin)!=identity) throw new InvalidOperationException(ReviewSchedule);
            if(target.TopicId>0) target=await Client.VerifyTopic(target,writing:true);
            if(!await ConfirmApplicationSource(source,target,SelectionMode.Backup)) return;
        }
        else
        {
            if(await ChooseStorage(source,backup:true,beforeRead:t=>ConfirmApplicationSource(source,t,SelectionMode.Backup)) is not {} picked) return;
            target=picked;
            UseStorage(target);
        }
        var description=Destination(target);
        Schedule(target,WithName("Проверка папки",DriveClient.Display(Path.GetFileName(source))),
            job=>PrepareBackup(source,target,description,job,shadow,connection:identity==null?null:(identity,timed)));
    }

    private static Expander ExclusionList(BackupExclusion[] items)
    {
        int folders=items.Count(e=>e.Directory);
        var title=T("Пропущено файлов {0}, целых папок {1}",items.Length-folders,folders);
        var details=new Expander{Header=Note(title),
            HorizontalAlignment=HorizontalAlignment.Stretch,HorizontalContentAlignment=HorizontalAlignment.Stretch};
        details.Expanding+=(_,_)=>details.Content??=ExclusionPaths(items,title);
        return details;
    }

    private static ListView ExclusionPaths(IEnumerable<BackupExclusion> items,string title)
    {
        var list=new ListView {SelectionMode=ListViewSelectionMode.None,MaxHeight=156,
            FlowDirection=FlowDirection.LeftToRight};
        ScrollViewer.SetHorizontalScrollMode(list,ScrollMode.Enabled);
        ScrollViewer.SetHorizontalScrollBarVisibility(list,ScrollBarVisibility.Auto);
        AutomationProperties.SetName(list,title);
        list.ItemsSource=items.Select(e=>
        {
            string reason=e.Reason is "read" or "pending" or "send" or "verify" or "download" or
                "space" or "missing" or "rules" or "denied" ? SyncReason(e.Reason):T(e.Reason switch
            {
                "name"=>"Недопустимое имя для Windows",
                "service"=>"Служебное имя",
                "attributes"=>"Скрытый или системный объект",
                "depth"=>"Более 64 уровней вложенности",
                "busy"=>"Файл занят другой программой",
                "database"=>"База открыта или найден её журнал",
                "mask"=>"Совпадение с маской исключения",
                "sensitive"=>ReviewSecrets,
                "restricted"=>"Нужно подтверждение перед отправкой.",
                "databaseType"=>"Для базы данных выберите зашифрованную копию",
                "server"=>"Для папки серверной базы используйте экспорт базы данных.",
                _=>"Имя или тип исключён правилами копирования"
            });
            return e.Path.Replace('/','\\')+(e.Directory?"\\":"")+Environment.NewLine+reason;
        }).ToArray();
        return list;
    }

    private Button SkippedFiles(BackupExclusion[] excluded,string[] busy,int count=0)
    {
        var title=T("Показать пропуски");
        var panel=new StackPanel {Spacing=8,MaxWidth=340,FlowDirection=Manager.FlowDirection};
        if(busy.Length>0)
            panel.Children.Add(Note(T("Закройте программы, которые используют эти файлы, и создайте копию заново.")));
        if(excluded.Any(e=>e.Reason=="sensitive"))
            panel.Children.Add(Note(T("Разрешить отдельные файлы можно в настройках папки или полной копии.")));
        if(count>excluded.Length) panel.Children.Add(Note(T("Показаны первые {0} из {1} исключений.",excluded.Length,count)));
        var items=busy.Select(path=>new BackupExclusion(path,false,"busy")).Concat(excluded);
        panel.Children.Add(ExclusionPaths(items,title));
        return new Button {Content=title,Flyout=new Flyout {Content=panel}};
    }

    private StackPanel BackupLimits(BackupPlan plan)
    {
        var panel=new StackPanel {Spacing=4};
        if(plan.MaxParts==0)
        {
            panel.Children.Add(Note(T("Для пустых файлов и папок достаточно каталога копии.")));
            return panel;
        }
        var account=plan.Premium ? "Telegram Premium" : T("Обычный аккаунт Telegram");
        panel.Children.Add(Note(T("{0}. До {1} на часть.",account,DriveFile.Bytes(plan.Limit))));
        if(plan.MaxParts==1 || plan.Sqlite is {Length:>0}) return panel;
        panel.Children.Add(Note(T("NoTFS автоматически разделит архив на части. Их будет не больше {0}.",plan.MaxParts)));
        if(!plan.ComparePremium || !_showTips) return panel;

        var title=T("Сравнить с Telegram Premium");
        var label=new StackPanel {Orientation=Orientation.Horizontal,Spacing=8};
        label.Children.Add(PremiumStar(16));
        label.Children.Add(Note(title));
        var compare=new Button {Content=label,Margin=new Thickness(0,4,0,0)};
        AutomationProperties.SetName(compare,title);
        compare.Flyout=new Flyout {Content=PremiumDetails(plan)};
        panel.Children.Add(compare);
        return panel;
    }

    private FrameworkElement PremiumStar(double size)
    {
        var star=(FrameworkElement)((DataTemplate)PageRoot.Resources["PremiumStar"]).LoadContent();
        star.Width=star.Height=size;
        star.HorizontalAlignment=HorizontalAlignment.Center;
        return star;
    }

    private ScrollViewer PremiumDetails(BackupPlan plan)
    {
        var body=new StackPanel {Spacing=12,Width=312,FlowDirection=Manager.FlowDirection};
        body.Children.Add(PremiumStar(56));
        body.Children.Add(new TextBlock {Text="Telegram Premium",FontSize=21,FontWeight=FontWeights.SemiBold,
            TextAlignment=TextAlignment.Center,TextWrapping=TextWrapping.Wrap});
        body.Children.Add(Note(T("Для больших копий рекомендуем Premium. В каждую часть помещается больше данных.")));
        var table=new Grid {ColumnSpacing=12,RowSpacing=6};
        for(int i=0;i<3;i++)
        {
            table.ColumnDefinitions.Add(new ColumnDefinition {Width=i==0 ? new GridLength(1,GridUnitType.Star) : GridLength.Auto});
            table.RowDefinitions.Add(new RowDefinition {Height=GridLength.Auto});
        }
        void Row(int index,string name,string size,string count)
        {
            int column=0;
            foreach(var value in new[]{name,size,count})
            {
                var cell=Note(value,index==2);
                if(index==0) cell.FontSize=12;
                if(column>0) cell.HorizontalAlignment=HorizontalAlignment.Right;
                Grid.SetColumn(cell,column++);
                Grid.SetRow(cell,index);
                table.Children.Add(cell);
            }
        }
        Row(0,T("Аккаунт"),T("Лимит части"),T("Частей до сжатия"));
        Row(1,T("Обычный"),DriveFile.Bytes(plan.Limit),plan.MaxParts.ToString());
        Row(2,"Premium",DriveFile.Bytes(plan.PremiumLimit),plan.PremiumParts.ToString());
        body.Children.Add(table);
        body.Children.Add(Note(T("С Premium восстановление может быть быстрее. Создавать и восстанавливать копии можно и без подписки.")));
        body.Children.Add(new HyperlinkButton {Content=T("Как подключить Premium"),HorizontalAlignment=HorizontalAlignment.Center,
            NavigateUri=new Uri("https://telegram.org/faq_premium")});
        return new ScrollViewer {Content=body,MaxHeight=420,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled};
    }

    private ContentDialog SqlitePrompt(BackupPlan plan)
    {
        var panel=new StackPanel {Spacing=8};
        panel.Children.Add(Note(T("Обнаружены открытые базы SQLite. Сохранить подтверждённые изменения, пока приложения работают?")));
        var files=new ListView {ItemsSource=plan.Sqlite,MaxHeight=136,SelectionMode=ListViewSelectionMode.None,
            FlowDirection=FlowDirection.LeftToRight};
        ScrollViewer.SetHorizontalScrollMode(files,ScrollMode.Enabled);
        ScrollViewer.SetHorizontalScrollBarVisibility(files,ScrollBarVisibility.Auto);
        AutomationProperties.SetName(files,T("Открытые базы SQLite"));
        panel.Children.Add(files);
        panel.Children.Add(Note(T("Для временной копии понадобится около {0}. Запись в базу может ненадолго приостановиться.",DriveFile.Bytes(plan.SqliteBytes))));
        var prompt=FolderDialog("Создать снимки SQLite?",panel,"Создать");
        if(plan.Files>plan.Sqlite!.Length)
        {
            panel.Children.Add(Note(T("Если пропустить открытые базы, закрытые останутся в копии.")));
            prompt.SecondaryButtonText=T("Пропустить");
        }
        return prompt;
    }

    private ContentDialog ServerPrompt()
    {
        var panel=new StackPanel {Spacing=10};
        panel.Children.Add(Note(T("В папке обнаружены файлы серверной базы. Для работающей базы используйте программу экспорта.")));
        panel.Children.Add(Note(T("Копируйте файлы напрямую только после остановки сервера. Для такой копии расписание недоступно.")));
        var stopped=new CheckBox {Content=Note(T("Сервер базы данных остановлен"))};
        panel.Children.Add(stopped);
        var dialog=FolderDialog("Как сохранить базу данных?",panel,"Экспорт…");
        dialog.SecondaryButtonText=T("Копировать");
        dialog.IsSecondaryButtonEnabled=false;
        stopped.Checked+=(_,_)=>dialog.IsSecondaryButtonEnabled=true;
        stopped.Unchecked+=(_,_)=>dialog.IsSecondaryButtonEnabled=false;
        return dialog;
    }

    private async Task PrepareBackup(string source,Target target,string description,TransferJob? preparation,bool shadow=false,
        DatabaseSource? database=null,(string Identity,bool Timed)? connection=null)
    {
        if (!target.Allowed) throw new InvalidOperationException(AccessChanged);
        if (_session == null || !ExplorerIntegration.LocalPath(source)) throw new IOException();
        if (Inside(SpaceRoot,source) || Inside(source,SpaceRoot)) throw new InvalidOperationException("Выберите папку вне TFS Cloud.");
        long chat=target.Id;
        using var sourcePin=database==null && !App.Preview?CloudNative.LockRoot(source):null;
        if(connection is {} linked && (sourcePin==null || CloudNative.RootIdentity(sourcePin)!=linked.Identity ||
            _folders.GetValueOrDefault(chat)!=source || _connections.GetValueOrDefault(chat).Identity!=linked.Identity ||
            !_targets.Any(t=>t.CanWrite && t.SameDestination(target))))
            throw new InvalidOperationException(ReviewSchedule);
        if(!App.Preview)
        {
            if(CloudRoots().Any(root=>Overlap(root,source))) throw new InvalidOperationException(CloudFolder.LocalOnly);
            await Task.Run(()=>CloudFolder.RequireLocalSource(source));
        }
        ReviewedFiles? review=null;
        if(sourcePin!=null)
            review=await ReviewSelection(source,target,_automation.BackupRules,true,preparation)??throw new OperationCanceledException();
        var selection=review?.Rules??FileRules.Backup;
        bool probe=database==null && selection.Databases;
        bool liveSqlite=probe && _automation.LiveSqlite;
        // The preview reads only enough metadata to offer the database path.
        // No SQLite backup, key or Telegram upload is created before consent.
        var plan = App.Preview ? new BackupPlan(2,8_594_128_935,0,_session.Limit,"",MaxParts:5,PremiumParts:3,PremiumLimit:3_990_000_000)
            : await Client.PlanBackupAsync(source,chat,probe,selection);
        if(plan.Server)
        {
            if(preparation!=null) await WaitForDialog(preparation.Token);
            var choice=await ServerPrompt().ShowAsync();
            if(choice==ContentDialogResult.Primary) { await CreateDatabaseBackup(target); return; }
            if(choice!=ContentDialogResult.Secondary) throw new OperationCanceledException();
        }
        if(!liveSqlite && plan.Sqlite is {Length:>0})
        {
            if(preparation!=null) await WaitForDialog(preparation.Token);
            var choice=await SqlitePrompt(plan).ShowAsync();
            if(choice==ContentDialogResult.None) throw new OperationCanceledException();
            liveSqlite=choice==ContentDialogResult.Primary;
            if(!liveSqlite)
            {
                plan=await Client.PlanBackupAsync(source,chat,false,selection);
            }
        }
        using var stage=shadow ? new BackupStage(CloudRoots().Concat(_folders.Values)) : null;
        if(stage!=null)
        {
            preparation!.Report(T(ShadowTitle));
            var omitted=(plan.Exclusions??[]).Select(e=>e.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            await Task.Run(()=>ShadowSnapshot.Capture(source,stage.Path,preparation.Token,omitted));
            var captured=await Client.PlanBackupAsync(stage.Path,chat,liveSqlite,selection);
            if(captured.Server && !plan.Server)
                throw new InvalidOperationException("Папка или лимит изменились. Проверьте состав копии заново.");
            plan=captured with {PreSkipped=omitted.Count,Skipped=captured.Skipped+omitted.Count,
                Exclusions=[..plan.Exclusions??[],..captured.Exclusions??[]]};
            description+="\n"+T(ShadowTitle);
        }
        if(!App.Preview && (_session.Limit!=plan.Limit || _session.Premium!=plan.Premium))
        {
            _session=_session with {Limit=plan.Limit,Premium=plan.Premium};
            UpdateAccount();
        }
        if(preparation!=null) await WaitForDialog(preparation.Token);
        else Progress.Visibility=Visibility.Collapsed;
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(Note(description,true));
        panel.Children.Add(PathText(database?.Label??source));
        ShowSecrets(panel,selection);
        panel.Children.Add(Note(T("Файлов в копии {0} ({1})",plan.Files, DriveFile.Bytes(plan.Bytes)),true));
        if(plan.Sqlite is {Length:>0} databases)
        {
            panel.Children.Add(new Expander {Header=Note(T("Снимки SQLite ({0})",databases.Length)),
                Content=new ListView {ItemsSource=databases,MaxHeight=138,SelectionMode=ListViewSelectionMode.None,FlowDirection=FlowDirection.LeftToRight}});
            panel.Children.Add(Note(T("Размер снимков и число частей могут измениться во время копирования.")));
        }
        if(plan.Exclusions is {Length:>0} excluded)
        {
            if(excluded.Any(e=>e.Reason=="database"))
                panel.Children.Add(Note(T("База данных пропущена. Закройте программу и повторите попытку или экспортируйте данные."),true));
            panel.Children.Add(ExclusionList(excluded));
        }
        else if(plan.Skipped>0)
            panel.Children.Add(Note(T("Часть файлов не попадёт в копию. Проверьте число пропусков."),true));
        panel.Children.Add(BackupLimits(plan));
        var dialog = FolderDialog("Резервная копия", panel, "Создать и отправить");
        dialog.IsPrimaryButtonEnabled = false;
        KeyInput? input = null;
        string? identity=sourcePin==null ? null : CloudNative.RootIdentity(sourcePin);
        bool hasSchedule=identity!=null && _rules.Any(r=>r.Covers(target,source,identity));
        bool canSchedule=!hasSchedule && !shadow && !plan.Server && (_ruleStore!=null || App.Preview);
        var editor=new ScheduleEditor(true,startScheduled:connection?.Timed==true && canSchedule);
        if(canSchedule) panel.Children.Add(editor.Panel);
        var retry=new CheckBox{Content=Note(T(RetryCopy)),IsEnabled=_ruleStore!=null};
        if(!shadow && database==null && !plan.Server) panel.Children.Add(retry);
        var verify=new CheckBox{Content=Note(T("Проверить восстановление после отправки. Архив будет скачан ещё раз.")),
            IsChecked=database!=null || plan.Sqlite is {Length:>0}};
        panel.Children.Add(verify);
        var notice=Note("");
        var consent=new CheckBox{Content=Note(T(SecretNote))};
        bool Automatic()=>retry.IsChecked==true || editor.Timed || editor.Hours>0;
        void Update()
        {
            bool remember=Automatic() && _keyMode!="local";
            consent.Visibility=VisibleIf(remember);
            notice.Visibility=VisibleIf(Automatic());
            notice.Text=T(editor.Timed?CalendarNote:"Задания выполняются после входа, пока открыт NoTFS.");
            dialog.PrimaryButtonText=T(editor.Timed?PlanAction:"Создать и отправить");
            dialog.IsPrimaryButtonEnabled=editor.Ready && input?.Ready==true && (!remember || consent.IsChecked==true);
        }
        input=new KeyInput(panel,_keyMode,false,()=>PickNewPath(source),Update);
        panel.Children.Add(notice);
        panel.Children.Add(consent);
        editor.Changed+=Update;
        retry.Click+=(_,_)=>Update();
        consent.Click+=(_,_)=>Update();
        Update();
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || !editor.Ready || !input.Ready || App.Preview)
        {
            input.TakePassword();
            if(preparation!=null) throw new OperationCanceledException();
            return;
        }

        preparation?.Token.ThrowIfCancellationRequested();
        if(review!=null) await CommitSelection(review);
        var mode=input.Mode;
        var key=input.Path;
        var password=input.TakePassword();
        bool check=verify.IsChecked==true;
        var rule=Automatic() ? BackupRule.Create(target,source,mode,password,key,liveSqlite,database)
            .WithSchedule(editor.Hours,editor.Calendar) with
            {Rules=plan.Rules,RetryBusy=retry.IsChecked==true,Verify=check} : null;
        if(rule is {Recurring:true})
        {
            if(_rules.Any(r=>r.Target.Id==target.Id && r.Recurring && r.Identity==rule.Identity))
                throw new InvalidOperationException("Для этой папки и чата уже есть расписание.");
            var next=rule.Next(DateTimeOffset.UtcNow)!;
            await SaveRule(rule.Id,next);
            if(rule.Calendar!=null)
            {
                password="";
                Notify(NextLabel(next.DueAt),InfoBarSeverity.Success,TargetLabel(target));
                return;
            }
        }
        var binding=JobBinding.Backup(target,source,rule,database);
        if(stage!=null || database!=null)
        {
            await TrackJob(preparation!,binding,JobStart.Manual,null,false,null,trace=>
                SendBackup(preparation!,stage?.Path??source,target,plan,key,mode,password,liveSqlite,rule,check,trace));
            return;
        }
        var selectedRoot=review?.Choice.Scope.Identity??throw new InvalidOperationException(ReviewSchedule);
        Schedule(target,T("Резервная копия «{0}»",DriveClient.Display(Path.GetFileName(source))),async job=>
        {
            try
            {
                // A manual backup can wait behind other transfers after its
                // preview has closed. Keep consent bound to the chosen directory.
                using var root=CloudNative.LockRoot(source);
                if(CloudNative.RootIdentity(root)!=selectedRoot)
                    throw new InvalidOperationException("Папка была заменена. Подключите её заново.");
                await TrackJob(job,binding,JobStart.Manual,null,rule?.Recurring==true,null,trace=>
                    SendBackup(job,source,target,plan,key,mode,password,liveSqlite,rule,check,trace));
            }
            catch(InvalidOperationException ex) when(rule is {RetryBusy:true} && ex.Message==AllBusy)
            {
                await RetryBackup(rule,null);
                throw;
            }
            finally { password=""; }
        });
    }

    private async Task RestoreBackup(DriveFile file)
    {
        if (!DestinationActive) throw new InvalidOperationException(AccessChanged);
        Progress.Visibility = Visibility.Collapsed;
        var target = _destination;
        long chat = target.Id;
        void CheckPath(string path)
        {
            if (Inside(SpaceRoot,path) || CloudNative.IsCloudPath(Path.GetDirectoryName(path)!) ||
                CloudRoots().Concat(_folders.Values).Any(root=>Inside(root,path)))
                throw new InvalidOperationException("Выберите место вне синхронизируемой папки.");
        }

        var session=_session;
        var owner=Client;
        string? checkedParent=null;
        static string? ParentIdentity(string path)
        {
            try
            {
                if(Path.Exists(path)) return null;
                using var root=CloudNative.LockRoot(Path.GetDirectoryName(path)!);
                return CloudNative.RootIdentity(root);
            }
            catch(Exception) { return null; } // An optional historical hint must not hide a restore error.
        }

        async Task<RestorePreview> Check(KeyInput key, string dest, CancellationToken cancel)
        {
            if (App.Preview) throw new InvalidOperationException(AccessChanged);
            await VerifySelection(target,file,cancel);
            cancel.ThrowIfCancellationRequested();
            CheckPath(dest);
            checkedParent=null;
            string? parent=ParentIdentity(dest);
            var verified=await owner.CheckBackupAsync(file.Id,key.Path,dest,chat,_=>{},key.Mode,key.Password,cancel);
            if(verified.Retained.Parts>0 && parent==ParentIdentity(dest)) checkedParent=parent;
            return verified;
        }

        var editor = new RestoreDialog(this,file,PickKey,()=>PickNewPath(),Check);
        if (!await editor.ShowAsync()) return;
        var mode = editor.Key.Mode;
        var key = editor.Key.Path;
        var dest = editor.Destination!;
        var plan = editor.Preview!;
        var password = editor.Key.TakePassword();
        Schedule(target,WithName("Восстановление",RestoreReport.CopyName(file)),async job=>
        {
            job.RestoreMessage=file.Id;
            try
            {
                if(owner!=_client || !ReferenceEquals(session,_session)) throw new OperationCanceledException();
                await VerifySelection(target,file);
                CheckPath(dest);
                var result=await Client.RestoreBackupAsync(file.Id,key,dest,chat,p=>ShowBackupProgress(job,p),mode,password,async paths=>
                {
                    await WaitForDialog(job.Token);
                    var choice=await RestrictedFilesDialog(chat,_session!.Account,paths).ShowAsync();
                    job.Token.ThrowIfCancellationRequested();
                    CheckPath(dest);
                    return choice==ContentDialogResult.Primary;
                },preview:plan);
                RecordRestore(job,RestoreReport.Restored(file,dest,result));
                Notify(T("Сохранено в {0}",dest),
                    job.Warning==null ? InfoBarSeverity.Success : InfoBarSeverity.Warning,
                    job.Warning ?? T("Восстановлено файлов {0} ({1})",result.Files,DriveFile.Bytes(result.Bytes)));
            }
            catch(Exception ex) when(job.Receipt==null)
            {
                bool same=ex is TemporaryDriveException && owner==_client && ReferenceEquals(session,_session)
                    && checkedParent!=null && checkedParent==ParentIdentity(dest);
                var report=RestoreReport.Stopped(file,dest,plan,ex,same);
                job.Receipt=report;
                if(report.Saved is {} saved)
                    Notify(T("Для продолжения выберите ту же копию и папку."),InfoBarSeverity.Warning,
                        T("Сохранено частей {0} из {1}",saved.Parts,plan.Parts));
                throw;
            }
            finally { password=""; }
        },()=>password="");
    }
}
