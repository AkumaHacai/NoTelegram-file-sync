using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    // Build the controls once. Changing the section must not save or discard
    // pending edits, and scrolling a page must not move the navigation or footer.
    private sealed class FileSettingsEditor
    {
        internal readonly ContentDialog Dialog;
        internal readonly ListView Sections=new()
        {
            SelectionMode=ListViewSelectionMode.Single,SingleSelectionFollowsFocus=true
        };
        internal readonly Grid Body=new(){ColumnSpacing=16};
        internal readonly CheckBox? Receive,Catalog;
        internal readonly CheckBox Forget=new(){Content=Note(T(ReviewReset))};
        internal readonly ComboBox? Free;
        internal readonly RuleEditor SyncFiles,BackupFiles;
        private readonly ComboBox sync,busy,wait;
        private readonly CheckBox sqlite,snapshots;
        private readonly ListViewItem synchronization,backups;
        private readonly TextBox history=new(){IsReadOnly=true,AcceptsReturn=true,TextWrapping=TextWrapping.Wrap,
            Header=T("Последние ошибки синхронизации"),Text=T("Ошибок нет.")};

        private static TextBlock Heading(string title)
        {
            var heading=Note(T(title),true);
            heading.Margin=new Thickness(0,12,0,0);
            AutomationProperties.SetHeadingLevel(heading,AutomationHeadingLevel.Level2);
            return heading;
        }

        private ListViewItem Section(string label,string glyph,FrameworkElement page)
        {
            var title=T(label);
            var row=new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition{Width=GridLength.Auto});
            row.ColumnDefinitions.Add(new ColumnDefinition());
            var icon=new FontIcon{Glyph=glyph,FontSize=16,Margin=new Thickness(0,0,10,0),VerticalAlignment=VerticalAlignment.Center};
            // Give translated labels the full rail width on compact displays.
            Sections.SizeChanged+=(_,args)=>icon.Visibility=VisibleIf(args.NewSize.Width>=172);
            AutomationProperties.SetAccessibilityView(icon,AccessibilityView.Raw);
            row.Children.Add(icon);
            var name=Note(title);
            Grid.SetColumn(name,1);
            row.Children.Add(name);
            var item=new ListViewItem{Content=row,MinHeight=44,HorizontalContentAlignment=HorizontalAlignment.Stretch};
            AutomationProperties.SetName(item,title);
            Sections.Items.Add(item);
            // The read-only log already owns its scrolling and text selection.
            FrameworkElement pane=page==history ? page : new ScrollViewer
            {
                Content=page,HorizontalScrollMode=ScrollMode.Disabled,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled,
                HorizontalContentAlignment=HorizontalAlignment.Stretch,Padding=new Thickness(0,4,12,8),IsTabStop=false
            };
            AutomationProperties.SetName(pane,title);
            pane.Visibility=Visibility.Collapsed;
            Grid.SetColumn(pane,1);
            Body.Children.Add(pane);
            item.Tag=pane;
            return item;
        }

        internal FileSettingsEditor(MainWindow owner,string? profile,string? savedPath,bool receiveSaved,
            string? cloudRoot,int freeMinutes,bool backupsOnly)
        {
            var current=owner._automation;
            Body.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star),MaxWidth=196});
            Body.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(2,GridUnitType.Star)});
            Body.Children.Add(Sections);
            AutomationProperties.SetName(Sections,T("Настройки"));

            var syncPanel=new StackPanel{Spacing=8};
            sync=Minutes(syncPanel,"Дополнительная сверка папок",current.SyncMinutes,1);
            syncPanel.Children.Add(Note(T("NoTFS следит за сохранениями. Сверка находит пропущенные изменения.")));
            SyncFiles=new RuleEditor(current.SyncRules,false);
            syncPanel.Children.Add(Heading("Файлы для синхронизации"));
            syncPanel.Children.Add(SyncFiles.Panel);
            if(profile!=null && !App.Preview && !App.Smoke) syncPanel.Children.Add(Forget);
            syncPanel.Children.Add(Heading("Избранное"));
            if(savedPath!=null)
            {
                syncPanel.Children.Add(PathText(savedPath));
                Receive=ReceiveOption(syncPanel,0,receiveSaved,savedPath);
            }
            else syncPanel.Children.Add(Note(T("При подключении папки к «Избранному» по умолчанию работает только отправка. Здесь можно включить скачивание для подключённой папки.")));
            if(profile!=null) Catalog=owner.CatalogOption(syncPanel,profile);
            synchronization=Section("Синхронизация","\uE895",syncPanel);

            var cloudPanel=new StackPanel{Spacing=8};
            if(cloudRoot!=null)
            {
                cloudPanel.Children.Add(PathText(cloudRoot));
                Free=Minutes(cloudPanel,"Освобождать место в этой папке по таймеру",freeMinutes,15);
                cloudPanel.Children.Add(Note(T("NoTFS повторно скачает файлы для сверки. Открытые, изменённые и закреплённые файлы останутся на ПК.")));
            }
            else cloudPanel.Children.Add(Note(T("Чтобы настроить таймер освобождения места, выберите чат с подключённой облачной папкой.")));
            var cloud=Section("Режим облака","\uE753",cloudPanel);

            var backupPanel=new StackPanel{Spacing=8};
            sqlite=new CheckBox{Content=Note(T("Создавать снимки открытых баз SQLite")),IsChecked=current.LiveSqlite};
            backupPanel.Children.Add(sqlite);
            backupPanel.Children.Add(Note(T("Для каждой базы нужен временный файл на ПК. В архив попадут только подтверждённые изменения.")));
            BackupFiles=new RuleEditor(current.BackupRules,true);
            backupPanel.Children.Add(Heading("Файлы для резервной копии"));
            backupPanel.Children.Add(BackupFiles.Panel);
            backups=Section("Резервные копии","\uE74E",backupPanel);

            var busyPanel=new StackPanel{Spacing=8};
            busy=new ComboBox{Header=Note(T("Если файл занят другой программой")),HorizontalAlignment=HorizontalAlignment.Stretch,
                ItemsSource=new[]{T("Спрашивать для каждого файла"),T("Повторить один раз"),T("Пропустить"),T("Дождаться освобождения")},
                SelectedIndex=(int)current.Busy};
            AutomationProperties.SetName(busy,T("Если файл занят другой программой"));
            busyPanel.Children.Add(busy);
            wait=Minutes(busyPanel,"Ограничить время ожидания",current.WaitMinutes,5);
            snapshots=new CheckBox{Content=Note(T("Предлагать снимок Windows через 5 минут ожидания")),IsChecked=current.OfferSnapshots};
            busyPanel.Children.Add(snapshots);
            busyPanel.Children.Add(Note(T("Только при синхронизации обычных файлов. Снимок создаётся с вашего согласия.")));
            Section("Занятые файлы","\uE823",busyPanel);
            var log=Section("Журнал","\uE81C",history);
            Sections.SelectionChanged+=(_,args)=>
            {
                if(Sections.SelectedIndex<0 && args.RemovedItems.Count>0)
                {
                    Sections.SelectedItem=args.RemovedItems[0];
                    return;
                }
                var selected=Sections.SelectedItem as ListViewItem;
                foreach(ListViewItem item in Sections.Items)
                    ((FrameworkElement)item.Tag).Visibility=VisibleIf(item==selected);
                if(selected==log) _=ReadLog(profile);
            };
            Sections.SelectedItem=cloudRoot!=null ? cloud : backupsOnly ? backups : synchronization;

            var root=owner.PageRoot.XamlRoot;
            Body.FlowDirection=owner.Manager.FlowDirection;
            Body.Language=owner.PageRoot.Language;
            Dialog=new ContentDialog
            {
                XamlRoot=root,FlowDirection=Body.FlowDirection,Language=Body.Language,Title=T("Работа с файлами"),
                Content=Body,PrimaryButtonText=T("Применить"),CloseButtonText=T("Отмена"),DefaultButton=ContentDialogButton.None
            };
            Dialog.Resources["ContentDialogMaxWidth"]=728d;
            void Resize()
            {
                Body.Width=Math.Clamp(root.Size.Width-96,260,672);
                Body.Height=Math.Clamp(root.Size.Height-212,192,432);
            }
            void Resized(XamlRoot sender,XamlRootChangedEventArgs args)=>Resize();
            Resize();
            void FollowKeyboard(object sender,RoutedEventArgs args)
            {
                if(args.OriginalSource is ListViewItem {FocusState:FocusState.Keyboard} item)
                    Sections.SelectedItem=item;
            }
            Dialog.Opened+=(_,_)=>
            {
                root.Changed+=Resized;
                // The dialog initially focuses the first item, even if a cloud
                // folder is open. Move focus to the selected page before tracking it.
                (Sections.SelectedItem as ListViewItem)?.Focus(FocusState.Programmatic);
                Sections.GotFocus+=FollowKeyboard;
            };
            Dialog.Closed+=(_,_)=>
            {
                root.Changed-=Resized;
                Sections.GotFocus-=FollowKeyboard;
            };
            Dialog.PrimaryButtonClick+=(_,args)=>args.Cancel=!Validate();
        }

        private async Task ReadLog(string? profile)
        {
            if(App.Preview || App.Smoke || profile==null) return;
            try
            {
                var entries=await new SyncLog(PreferencesDirectory,profile).Read();
                history.Text=entries.Length==0 ? T("Ошибок нет.") : string.Join("\r\n\r\n",entries.Select(e=>
                    $"{DisplayTime.Full(e.Time)}\r\n{e.Target}\r\n{Path.Combine(e.Folder,e.Relative.Replace('/','\\'))}\r\n{SyncReason(e.Reason)}"));
            }
            catch { history.Text=T("Не удалось прочитать журнал синхронизации."); }
        }

        internal bool Validate()
        {
            bool syncValid=SyncFiles.Read().Valid(false);
            if(syncValid && BackupFiles.Read().Valid(true)) return true;
            Sections.SelectedItem=syncValid ? backups : synchronization;
            var input=(syncValid ? BackupFiles : SyncFiles).Masks;
            var warning=Note(T("Укажите до 32 имён без путей, каждое до 128 символов. Для подстановки используйте звёздочку."));
            warning.FlowDirection=Body.FlowDirection;
            input.Description=warning;
            AutomationProperties.SetHelpText(input,warning.Text);
            Body.UpdateLayout();
            input.Focus(FocusState.Programmatic);
            input.StartBringIntoView();
            return false;
        }

        internal FileAutomation Read(FileAutomation current)=>current with
        {
            SyncMinutes=SelectedMinutes(sync), Busy=(BusyAction)busy.SelectedIndex,LiveSqlite=sqlite.IsChecked==true,
            WaitMinutes=SelectedMinutes(wait),SyncRules=SyncFiles.Read(),BackupRules=BackupFiles.Read(),OfferSnapshots=snapshots.IsChecked==true
        };
    }
}
