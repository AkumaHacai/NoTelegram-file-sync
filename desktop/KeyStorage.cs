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
        if(sender is not FrameworkElement anchor) return;
        var panel = new StackPanel { Spacing = 12,Width=368,FlowDirection=Manager.FlowDirection };
        panel.Children.Add(new TextBlock{Text=T("Настройки"),FontSize=20,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold});
        var language=new ComboBox { Header=T("Язык"),ItemsSource=LanguagePicker.ItemsSource,SelectedIndex=Locale.Current,
            HorizontalAlignment=HorizontalAlignment.Stretch,HorizontalContentAlignment=HorizontalAlignment.Stretch };
        var tips=new CheckBox { Content=T("Показывать подсказки"),IsChecked=_showTips };
        panel.Children.Add(language);
        panel.Children.Add(tips);
        panel.Children.Add(Note(T("Где хранить ключи новых копий?"),true));
        var buttons = new List<RadioButton>();
        foreach (string mode in Modes)
        {
            var body = new StackPanel { Spacing = 3, MaxWidth = 390 };
            body.Children.Add(Note(ModeText(mode),true));
            var detail = Note(ModeDescription(mode));
            detail.FontSize = 13;
            detail.Opacity = .82;
            body.Children.Add(detail);
            var button = new RadioButton { GroupName="BackupKeyMode", Content = body, IsChecked = mode == _keyMode };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button,ModeText(mode));
            panel.Children.Add(button);
            buttons.Add(button);
        }
        panel.Children.Add(Note(T("Для ключей в Telegram нужен отдельный пароль. TFS его не хранит.")));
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
        var popup=new Flyout{Content=new ScrollViewer{MaxHeight=Math.Min(510,PageRoot.XamlRoot.Size.Height-80),Content=panel,
            HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled,Padding=new Thickness(0,0,10,0)}};
        panel.Children.Add(UpdateSettingsControl(popup));
        cancel.Click+=(_,_)=>popup.Hide();
        apply.Click+=(_,_)=>
        {
            try
            {
                var choice = Modes[buttons.FindIndex(b=>b.IsChecked == true)];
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
        popup.ShowAt(anchor);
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
