using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private static readonly string PreferencesDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"TFS-Desktop");
    private static readonly string KeyPreference = Path.Combine(PreferencesDirectory,"backup-storage.txt");
    private static readonly string[] Modes = ["local","saved","chat"];
    private static readonly string HideTipsFile=Path.Combine(PreferencesDirectory,"hide-tips");
    private bool _showTips=App.Smoke || App.Preview || !File.Exists(HideTipsFile);
    private string _keyMode = ReadKeyMode();

    private static string ReadKeyMode()
    {
        if (App.Preview || App.Smoke) return "local";
        try
        {
            string value = File.ReadAllText(KeyPreference).Trim();
            return Modes.Contains(value) ? value : "local";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "local"; }
    }

    private static string ModeText(string mode) => T(mode switch {
        "saved" => "Избранное", "chat" => "Чат с копией", _ => "На компьютере"
    });

    private static string ModeDescription(string mode) => T(mode switch {
        "saved" => "Защищённый паролем ключ попадёт в ваше «Избранное».",
        "chat" => "Ключ будет в чате с копией. Участники увидят зашифрованный файл.",
        _ => "Храните ключ отдельно от исходной папки. Без него восстановить копию не получится."
    });

    private void KeySettings(object sender, RoutedEventArgs e)
    {
        if(sender is FrameworkElement anchor) SettingsFlyout().ShowAt(anchor);
    }

    private Flyout SettingsFlyout()
    {
        var host=PageRoot.XamlRoot.Size;
        double width=Math.Clamp(host.Width-44,270,440);
        var panel=new StackPanel{Width=width,FlowDirection=Manager.FlowDirection,Language=PageRoot.Language};
        var popup=new Flyout{Content=panel,FlyoutPresenterStyle=(Style)Application.Current.Resources["SettingsPresenter"]};
        var title=Note(T("Настройки"),true);
        title.Margin=new Thickness(22,18,22,4);
        title.FontSize=20;
        panel.Children.Add(title);
        var tabs=new SelectorBar{Margin=new Thickness(10,0,10,8)};
        var mainTab=new SelectorBarItem{Text=T("Общие")};
        var otherTab=new SelectorBarItem{Text=T("Другие настройки")};
        AutomationProperties.SetAutomationId(tabs,"SettingsTabs");
        AutomationProperties.SetAutomationId(mainTab,"SettingsGeneral");
        AutomationProperties.SetAutomationId(otherTab,"SettingsOther");
        AutomationProperties.SetName(tabs,title.Text);
        tabs.Items.Add(mainTab);
        tabs.Items.Add(otherTab);
        tabs.SelectedItem=mainTab;
        panel.Children.Add(tabs);
        var pages=new Grid{Margin=new Thickness(22,4,22,14)};
        var general=new StackPanel{Spacing=12};
        var other=new StackPanel{Visibility=Visibility.Collapsed};
        pages.Children.Add(general);
        pages.Children.Add(other);
        var scroll=new ScrollViewer{Content=pages,MaxHeight=Math.Clamp(host.Height-228,116,318),
            HorizontalContentAlignment=HorizontalAlignment.Stretch,HorizontalScrollMode=ScrollMode.Disabled,
            HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled};
        panel.Children.Add(scroll);
        var language=new ComboBox {ItemsSource=LanguagePicker.ItemsSource,SelectedIndex=Locale.Current,
            HorizontalAlignment=HorizontalAlignment.Stretch,HorizontalContentAlignment=HorizontalAlignment.Stretch};
        AutomationProperties.SetAutomationId(language,"SettingsLanguage");
        AutomationProperties.SetName(language,T("Язык"));
        var tips=new CheckBox{Content=Note(T("Показывать подсказки")),IsChecked=_showTips};
        var mode=new ComboBox{Header=T("Ключи новых резервных копий"),ItemsSource=Modes.Select(ModeText).ToArray(),
            SelectedIndex=Array.IndexOf(Modes,_keyMode),HorizontalAlignment=HorizontalAlignment.Stretch};
        AutomationProperties.SetAutomationId(tips,"SettingsTips");
        AutomationProperties.SetName(tips,T("Показывать подсказки"));
        AutomationProperties.SetAutomationId(mode,"SettingsKeyStorage");
        if(width>=398) general.Children.Add(ControlPair(language,tips));
        else { general.Children.Add(language); general.Children.Add(tips); }
        general.Children.Add(mode);

        string Help(int i)=>ModeDescription(Modes[i])+(i==0?"":" "+T("Для ключей в Telegram нужен отдельный пароль."));
        var detail=SecondaryText(Help(mode.SelectedIndex));
        general.Children.Add(detail);
        // Keep Apply in place when changing storage, even if a translation
        // or larger system text needs more than two lines.
        void ReserveHint(double available)
        {
            double required=0;
            for(int i=0;i<Modes.Length;i++)
            {
                var sample=SecondaryText(Help(i));
                sample.Measure(new Windows.Foundation.Size(available,double.PositiveInfinity));
                required=Math.Max(required,sample.DesiredSize.Height);
            }
            detail.MinHeight=required;
        }
        ReserveHint(width-44);
        detail.SizeChanged+=(_,args)=>
        {
            if(args.NewSize.Width>0 && Math.Abs(args.NewSize.Width-args.PreviousSize.Width)>.5)
                ReserveHint(args.NewSize.Width);
        };
        AutomationProperties.SetHelpText(mode,detail.Text);

        var signIn=new CheckBox{Content=Note(T("Запускать при входе в Windows")),IsChecked=_signIn};
        var background=new CheckBox{Content=Note(T("Работать в фоне после закрытия окна")),IsChecked=_background};
        AutomationProperties.SetAutomationId(signIn,"SettingsStartup");
        AutomationProperties.SetAutomationId(background,"SettingsBackground");
        AutomationProperties.SetName(signIn,T("Запускать при входе в Windows"));
        AutomationProperties.SetName(background,T("Работать в фоне после закрытия окна"));
        general.Children.Add(DialogDivider());
        general.Children.Add(signIn);
        general.Children.Add(background);

        bool Edited()=>signIn.IsChecked!=_signIn || background.IsChecked!=_background ||
            language.SelectedIndex!=Locale.Current || tips.IsChecked!=_showTips ||
            mode.SelectedIndex!=Array.IndexOf(Modes,_keyMode);

        Grid SectionLabel(string glyph,string name,string? subtitle=null)
        {
            var row=DialogRow(glyph,name,bold:false);
            if(subtitle!=null)
            {
                var text=(TextBlock)row.Children[1];
                row.Children.Remove(text);
                var labels=new StackPanel{Spacing=1};
                labels.Children.Add(text);
                labels.Children.Add(SecondaryText(subtitle));
                Grid.SetColumn(labels,1);
                row.Children.Add(labels);
            }
            var next=new FontIcon{Glyph=panel.FlowDirection==FlowDirection.RightToLeft?"\uE76B":"\uE76C",FontSize=11};
            Grid.SetColumn(next,2);
            row.Children.Add(next);
            return row;
        }
        void Section(string id,string glyph,string name,Func<Task> open)
        {
            var button=new Button{Content=SectionLabel(glyph,T(name)),
                Style=(Style)Application.Current.Resources["SubtleButtonStyle"],Padding=new Thickness(12,6,12,6),
                HorizontalAlignment=HorizontalAlignment.Stretch,HorizontalContentAlignment=HorizontalAlignment.Stretch,
                MinHeight=42,IsEnabled=!_busy};
            AutomationProperties.SetName(button,T(name));
            AutomationProperties.SetAutomationId(button,id);
            button.Click+=async (_,_)=>
            {
                var anchor=popup.Target;
                popup.Hide();
                await open();
                if(Edited() && !_stopping && !_updateLifetime.IsCancellationRequested &&
                    anchor is {IsLoaded:true,Visibility:Visibility.Visible})
                {
                    popup.ShowAt(anchor);
                    DispatcherQueue.TryEnqueue(()=>button.Focus(FocusState.Programmatic));
                }
            };
            other.Children.Add(button);
            other.Children.Add(DialogDivider());
        }
        Section("SettingsFiles","\uE8A5","Файлы",OpenFileSettings);
        Section("SettingsFolders","\uE8B7",FoldersTitle,ManageSchedules);
        Section("SettingsExplorer","\uE838","Проводник",OpenExplorerSettings);
        Section("SettingsProxy","\uE774","Прокси",ManageConnection);
        Section("SettingsUpdates","\uE895",CheckUpdatesTitle,()=>CheckUpdates(manual:true));
        var feedback=FeedbackLink();
        feedback.Style=(Style)Application.Current.Resources["SettingsLink"];
        feedback.ContentTemplate=null;
        feedback.Padding=new Thickness(12,5,12,5);
        feedback.HorizontalAlignment=HorizontalAlignment.Stretch;
        feedback.Content=SectionLabel("\uE8BD",T("Обратная связь"),T("Telegram-бот"));
        AutomationProperties.SetAutomationId(feedback,"SettingsFeedback");
        other.Children.Add(feedback);

        var apply=new Button{Content=T("Применить"),Style=(Style)Application.Current.Resources["Primary"],
            HorizontalAlignment=HorizontalAlignment.Stretch,Height=38,Padding=new Thickness(11,0,11,0)};
        var cancel=new Button{Content=T("Отмена"),Style=(Style)Application.Current.Resources["ManagerCommand"]};
        AutomationProperties.SetAutomationId(apply,"SettingsApply");
        AutomationProperties.SetAutomationId(cancel,"SettingsCancel");
        var actions=ControlPair(apply,cancel);
        panel.Children.Add(new Border{Style=(Style)Application.Current.Resources["SettingsFooter"],Child=actions});
        void Footer()
        {
            bool close=tabs.SelectedItem==otherTab && !Edited();
            apply.Visibility=VisibleIf(!close);
            cancel.Content=T(close?"Закрыть":"Отмена");
            AutomationProperties.SetHelpText(cancel,close?"":T("Закрыть без сохранения изменений"));
        }
        tabs.SelectionChanged+=(_,_)=>
        {
            bool main=tabs.SelectedItem==mainTab;
            general.Visibility=VisibleIf(main);
            other.Visibility=VisibleIf(!main);
            scroll.ChangeView(null,0,null,true);
            Footer();
        };
        language.SelectionChanged+=(_,_)=>Footer();
        tips.Click+=(_,_)=>Footer();
        signIn.Click+=(_,_)=>Footer();
        background.Click+=(_,_)=>Footer();
        mode.SelectionChanged+=(_,_)=>
        {
            if(mode.SelectedIndex<0) return;
            detail.Text=Help(mode.SelectedIndex);
            AutomationProperties.SetHelpText(mode,detail.Text);
            Footer();
        };
        Footer();
        cancel.Click+=(_,_)=>popup.Hide();
        apply.Click+=(_,_)=>
        {
            try
            {
                var choice = Modes[mode.SelectedIndex];
                if (!App.Preview && !App.Smoke)
                {
                    ApplyStartup(signIn.IsChecked==true,background.IsChecked==true);
                    Directory.CreateDirectory(PreferencesDirectory);
                    File.WriteAllText(KeyPreference,choice);
                    if(tips.IsChecked==true) File.Delete(HideTipsFile);
                    else File.WriteAllText(HideTipsFile,"1");
                }
                _keyMode=choice;
                _showTips=tips.IsChecked==true;
                LanguagePicker.SelectedIndex=language.SelectedIndex;
                UpdateSection();
                popup.Hide();
            }
            catch(Exception ex) { popup.Hide(); Notify(ErrorMessage(ex),InfoBarSeverity.Error); }
        };
        return popup;
    }

    // Only the storage mode is a preference. Passwords live in the active dialog.
    private sealed class KeyInput
    {
        internal readonly string Mode;
        internal string Path { get; private set; } = "";
        private readonly PasswordBox _password = new() { MaxLength = 256, PasswordRevealMode = PasswordRevealMode.Peek };
        private readonly PasswordBox _repeat = new() { MaxLength = 256, PasswordRevealMode = PasswordRevealMode.Peek };
        internal string Password => _password.Password;
        internal bool Ready => Mode == "local" ? Path.Length > 0 :
            _password.Password.EnumerateRunes().Count() >= 12 && !string.IsNullOrWhiteSpace(_password.Password)
            && (_repeat.Visibility == Visibility.Collapsed || _repeat.Password == _password.Password);

        internal string TakePassword()
        {
            string password = _password.Password;
            _password.Password = _repeat.Password = "";
            return password;
        }

        internal KeyInput(StackPanel panel,string mode,bool restore,Func<Task<string?>> pick,Action update)
        {
            Mode = mode;
            if (mode == "local")
            {
                if (!restore) panel.Children.Add(Note(ModeDescription(mode)));
                AddPathPicker(panel, restore ? "Выбрать ключ .tfskey…" : "Папка для нового ключа…", pick, path =>
                {
                    Path = path ?? "";
                    update();
                });
                return;
            }
            if (!restore) panel.Children.Add(Note(ModeDescription(mode)));
            _password.Header = T(restore ? "Пароль копии" : "Пароль копии (не менее 12 символов)");
            if (restore)
            {
                AutomationProperties.SetAutomationId(_password,"RestorePassword");
                string rule=T("Пароль копии (не менее 12 символов)");
                AutomationProperties.SetHelpText(_password,rule);
                ToolTipService.SetToolTip(_password,rule);
            }
            _repeat.Header = T("Повторите пароль");
            _repeat.Visibility = VisibleIf(!restore);
            var warning = Note(T("Пароли не совпадают."));
            warning.Visibility = Visibility.Collapsed;
            void Changed(object sender,RoutedEventArgs args)
            {
                warning.Visibility = VisibleIf(!restore && _repeat.Password.Length > 0 && _repeat.Password != _password.Password);
                update();
            }
            _password.PasswordChanged += Changed;
            _repeat.PasswordChanged += Changed;
            panel.Children.Add(_password);
            panel.Children.Add(_repeat);
            panel.Children.Add(warning);
            if (!restore) panel.Children.Add(Note(T("Сохраните пароль отдельно. Без пароля и сообщения с ключом копию не восстановить.")));
        }
    }
}
