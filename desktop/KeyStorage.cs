using Microsoft.UI.Xaml;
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
        var panel = new StackPanel { Spacing = 8,Width=368,FlowDirection=Manager.FlowDirection };
        var title=new Grid{ColumnSpacing=8};
        title.ColumnDefinitions.Add(new ColumnDefinition());
        title.ColumnDefinitions.Add(new ColumnDefinition{Width=GridLength.Auto});
        title.Children.Add(new TextBlock{Text=T("Настройки"),FontSize=20,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping=TextWrapping.Wrap,VerticalAlignment=VerticalAlignment.Center});
        var proxy=new Button {Content=T("Прокси"),IsEnabled=!_busy};
        var explorer=new Button {Content=T("Проводник…"),IsEnabled=!_busy};
        var tools=new StackPanel{Spacing=6,Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right};
        tools.Children.Add(explorer);
        tools.Children.Add(proxy);
        Grid.SetColumn(tools,1);
        title.Children.Add(tools);
        panel.Children.Add(title);
        var language=new ComboBox { ItemsSource=LanguagePicker.ItemsSource,SelectedIndex=Locale.Current,
            HorizontalAlignment=HorizontalAlignment.Stretch,HorizontalContentAlignment=HorizontalAlignment.Stretch };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(language,T("Язык"));
        ToolTipService.SetToolTip(language,T("Язык"));
        var tips=new CheckBox { Content=T("Показывать подсказки"),IsChecked=_showTips };
        var general=new Grid{ColumnSpacing=12};
        general.ColumnDefinitions.Add(new ColumnDefinition());
        general.ColumnDefinitions.Add(new ColumnDefinition{Width=GridLength.Auto});
        Grid.SetColumn(tips,1);
        general.Children.Add(language);
        general.Children.Add(tips);
        panel.Children.Add(general);
        var files=new Button {Content=T("Работа с файлами…"),HorizontalAlignment=HorizontalAlignment.Stretch};
        var mode=new ComboBox {Header=T("Где хранить ключи новых копий?"),ItemsSource=Modes.Select(ModeText).ToArray(),
            SelectedIndex=Array.IndexOf(Modes,_keyMode),HorizontalAlignment=HorizontalAlignment.Stretch};
        panel.Children.Add(mode);
        var detail=Note("");
        detail.FontSize=13;
        panel.Children.Add(detail);
        void ExplainKey()
        {
            if(mode.SelectedIndex<0) return;
            detail.Text=ModeDescription(Modes[mode.SelectedIndex])+(mode.SelectedIndex==0 ? "" :
                " "+T("Для ключей в Telegram нужен отдельный пароль."));
        }
        mode.SelectionChanged+=(_,_)=>ExplainKey();
        ExplainKey();
        var popup=new Flyout{Content=panel};
        proxy.Click+=async (_,_)=>{ popup.Hide(); await ManageConnection(); };
        explorer.Click+=async (_,_)=>{ popup.Hide(); await OpenExplorerSettings(); };
        var schedules=new Button {Content=T(FoldersTitle),HorizontalAlignment=HorizontalAlignment.Stretch,IsEnabled=!_busy};
        schedules.Click+=async (_,_)=>{ popup.Hide(); await ManageSchedules(); };
        panel.Children.Add(CommandPair(files,schedules));
        panel.Children.Add(UpdateSettingsControl(popup));
        var actionStyle=(Style)Application.Current.Resources["ManagerCommand"];
        var apply=new Button{Content=T("Применить"),Style=actionStyle,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold};
        var cancel=new Button{Content=T("Отмена"),Style=actionStyle};
        ToolTipService.SetToolTip(apply,T("Сохранить язык, подсказки и способ хранения новых ключей"));
        ToolTipService.SetToolTip(cancel,T("Закрыть без сохранения изменений"));
        var actions=new Grid{ColumnSpacing=8};
        actions.ColumnDefinitions.Add(new ColumnDefinition());
        actions.ColumnDefinitions.Add(new ColumnDefinition());
        Grid.SetColumn(cancel,1);
        actions.Children.Add(apply);
        actions.Children.Add(cancel);
        panel.Children.Add(actions);
        files.IsEnabled=!_busy;
        files.Click+=async (_,_)=>{ popup.Hide(); await OpenFileSettings(); };
        cancel.Click+=(_,_)=>popup.Hide();
        apply.Click+=(_,_)=>
        {
            try
            {
                var choice = Modes[mode.SelectedIndex];
                if (!App.Preview && !App.Smoke)
                {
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
            _password.Header = T(restore ? "Пароль резервной копии" : "Пароль копии (не менее 12 символов)");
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
