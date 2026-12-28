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
        _ => "Сохраните файл ключа отдельно от исходной папки. Без него восстановление невозможно."
    });

    private void KeySettings(object sender, RoutedEventArgs e)
    {
        if(sender is FrameworkElement anchor) SettingsFlyout().ShowAt(anchor);
    }

    private Flyout SettingsFlyout()
    {
        var panel = new StackPanel { Spacing=8,Width=416,FlowDirection=Manager.FlowDirection };
        var popup=new Flyout{Content=panel};
        var title=new TextBlock{Text=T("Настройки"),FontSize=20,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping=TextWrapping.Wrap,VerticalAlignment=VerticalAlignment.Center};
        var language=new ComboBox { ItemsSource=LanguagePicker.ItemsSource,SelectedIndex=Locale.Current,
            HorizontalAlignment=HorizontalAlignment.Stretch,HorizontalContentAlignment=HorizontalAlignment.Stretch };
        AutomationProperties.SetAutomationId(language,"SettingsLanguage");
        AutomationProperties.SetName(language,T("Язык"));
        ToolTipService.SetToolTip(language,T("Язык"));
        var tips=new CheckBox { Content=T("Показывать подсказки"),IsChecked=_showTips };
        var mode=new ComboBox {Header=T("Где хранить ключи новых копий?"),ItemsSource=Modes.Select(ModeText).ToArray(),
            SelectedIndex=Array.IndexOf(Modes,_keyMode),HorizontalAlignment=HorizontalAlignment.Stretch};

        AutomationProperties.SetAutomationId(tips,"SettingsTips");
        AutomationProperties.SetAutomationId(mode,"SettingsKeyStorage");

        var signIn=new CheckBox{Content=T("Запускать при входе в Windows"),IsChecked=_signIn};
        var background=new CheckBox{Content=T("Оставлять в фоне после закрытия окна"),IsChecked=_background};
        AutomationProperties.SetAutomationId(signIn,"SettingsStartup");
        AutomationProperties.SetAutomationId(background,"SettingsBackground");

        Button Section(string id,string name,Func<Task> open)
        {
            var button=new Button{Content=T(name),HorizontalAlignment=HorizontalAlignment.Stretch,IsEnabled=!_busy};
            AutomationProperties.SetAutomationId(button,id);
            button.Click+=async (_,_)=>
            {
                // A child dialog temporarily takes the flyout's place. Only Apply commits its draft.
                var anchor=popup.Target;
                bool edited=signIn.IsChecked!=_signIn || background.IsChecked!=_background || language.SelectedIndex!=Locale.Current || tips.IsChecked!=_showTips ||
                    mode.SelectedIndex!=Array.IndexOf(Modes,_keyMode);
                popup.Hide();
                await open();
                if(edited && !_stopping && !_updateLifetime.IsCancellationRequested &&
                    anchor is { IsLoaded:true, Visibility:Visibility.Visible })
                    popup.ShowAt(anchor);
            };
            return button;
        }

        panel.Children.Add(ControlPair(title,Section("SettingsUpdates",CheckUpdatesTitle,()=>CheckUpdates(manual:true))));
        panel.Children.Add(ControlPair(language,tips));
        panel.Children.Add(mode);
        var detail=Note("");
        detail.FontSize=13;
        detail.MinHeight=36; // Reserve two lines so the commands stay put when the key mode changes.
        panel.Children.Add(detail);
        void ExplainKey()
        {
            if(mode.SelectedIndex<0) return;
            detail.Text=ModeDescription(Modes[mode.SelectedIndex])+(mode.SelectedIndex==0 ? "" :
                " "+T("Для ключей в Telegram нужен отдельный пароль."));
        }
        mode.SelectionChanged+=(_,_)=>ExplainKey();
        ExplainKey();
        panel.Children.Add(ControlPair(Section("SettingsFiles","Работа с файлами…",OpenFileSettings),
            Section("SettingsFolders",FoldersTitle,ManageSchedules)));
        panel.Children.Add(ControlPair(Section("SettingsExplorer","Проводник…",OpenExplorerSettings),
            Section("SettingsProxy","Прокси",ManageConnection)));
        panel.Children.Add(signIn);
        panel.Children.Add(background);
        var apply=new Button{Content=T("Применить"),Style=(Style)Application.Current.Resources["Primary"],
            HorizontalAlignment=HorizontalAlignment.Stretch,Height=38,Padding=new Thickness(11,0,11,0)};
        var cancel=new Button{Content=T("Отмена"),Style=(Style)Application.Current.Resources["ManagerCommand"]};
        AutomationProperties.SetAutomationId(apply,"SettingsApply");
        AutomationProperties.SetAutomationId(cancel,"SettingsCancel");
        ToolTipService.SetToolTip(apply,T("Сохранить язык, подсказки и способ хранения новых ключей"));
        ToolTipService.SetToolTip(cancel,T("Закрыть без сохранения изменений"));
        var actions=ControlPair(apply,cancel);
        actions.Margin=new Thickness(0,4,0,0);
        panel.Children.Add(actions);
        var feedback=FeedbackLink();
        AutomationProperties.SetAutomationId(feedback,"SettingsFeedback");
        feedback.HorizontalAlignment=HorizontalAlignment.Center;
        panel.Children.Add(feedback);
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
