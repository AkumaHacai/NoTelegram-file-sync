using Microsoft.UI.Xaml;
using System.Runtime.InteropServices;

namespace TfsDesktop;

public partial class App : Application
{
    private MainWindow? _window;
    private Activation? _activation;
#if TFS_PREVIEW
    internal static readonly bool Preview = true;
#else
    internal static readonly bool Preview = false;
#endif
    internal static readonly bool Smoke = Environment.GetCommandLineArgs().Contains("--smoke-test");
    private static readonly string LogPath = Path.Combine(AppContext.BaseDirectory, "startup-test.log");

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBox(nint owner, string message, string title, uint flags);

    internal static void InstallerFailed() =>
        MessageBox(0,Locale.T("Не удалось запустить установщик. Скачайте обновление с GitHub."),"NotTelegram File Sync",0x10);

    internal static void Record(string message)
    {
        if (Smoke) File.AppendAllText(LogPath, message + Environment.NewLine);
    }

    private static void StartupFailure(Exception error)
    {
        Record(error.ToString());
        if (!Smoke) MessageBox(0, Locale.T("Не удалось открыть окно TFS.") + $" (0x{error.HResult:X8})", "NotTelegram File Sync", 0x10);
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
            string[] arguments=Environment.GetCommandLineArgs();
            string path=arguments switch {
                [_, "--browse", var value] when ExplorerIntegration.LocalPath(value) && DriveLink.IsLink(value) => value,
                [_, "--sync", var value] when ExplorerIntegration.LocalPath(value) => value,
                [_, ExplorerIntegration.ChooseFolder] => ExplorerIntegration.ChooseFolder,
                _ => ""
            };
            if (!Smoke && !Preview)
            {
                _activation=new Activation();
                if (_activation.Forward(path)) { Exit(); return; }
            }
            Record("Creating main window");
            _window = new MainWindow();
            if (Preview && !Smoke) _window.StartPreview();
            if (_activation != null)
            {
                _window.Closed += (_,_)=>_activation.Dispose();
                var queue=_window.DispatcherQueue;
                _ = _activation.Listen(item=>queue.TryEnqueue(()=>_window.ReceivePath(item)));
            }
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
            if (path.Length > 0) _window.ReceivePath(path);
            if(!Smoke && !Preview)
            {
                _window.ResumeOnLaunch();
                _ = _window.CheckUpdates();
            }
            Record("Window activated");
        }
        catch (Exception ex) { StartupFailure(ex); }
    }
}
