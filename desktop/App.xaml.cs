using Microsoft.UI.Xaml;
using System.Runtime.InteropServices;

namespace TfsDesktop;

public partial class App : Application
{
    private MainWindow? _window;
    internal static readonly bool Smoke = Environment.GetCommandLineArgs().Contains("--smoke-test");
    private static readonly string LogPath = Path.Combine(AppContext.BaseDirectory, "startup-test.log");

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBox(nint owner, string message, string title, uint flags);

    internal static void Record(string message)
    {
        if (Smoke) File.AppendAllText(LogPath, message + Environment.NewLine);
    }

    private static void StartupFailure(Exception error)
    {
        Record(error.ToString());
        if (!Smoke) MessageBox(0, $"Не удалось открыть окно TFS (0x{error.HResult:X8}). Проверьте комплектность папки приложения и запустите сборку заново.", "Telegram File Sync", 0x10);
        Environment.Exit(1);
    }

    public App()
    {
        if (Smoke) File.WriteAllText(LogPath, "Starting TFS desktop smoke test\n");
        UnhandledException += (_, e) =>
        {
            if (Smoke) StartupFailure(e.Exception);
        };
        try
        {
            InitializeComponent();
            Record("Application resources ready");
        }
        catch (Exception ex) { StartupFailure(ex); }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            Record("Creating main window");
            _window = new MainWindow();
            if (Smoke)
            {
                _window.AppWindow.Move(new Windows.Graphics.PointInt32(-30000, -30000));
                var timer = _window.DispatcherQueue.CreateTimer();
                timer.Interval = TimeSpan.FromSeconds(1);
                timer.IsRepeating = false;
                timer.Tick += (_, _) =>
                {
                    try { _window.CheckLayout(); }
                    catch (Exception ex) { StartupFailure(ex); }
                    Record("Main window ready");
                    _window.Close();
                };
                timer.Start();
            }
            _window.Activate();
            Record("Window activated");
        }
        catch (Exception ex) { StartupFailure(ex); }
    }
}
