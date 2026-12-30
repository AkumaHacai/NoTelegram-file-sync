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
    private static readonly string LogPath = Path.Combine(AppContext.BaseDirectory,
        Environment.GetCommandLineArgs().Contains("--idle-open")?"idle-open.log":
        Environment.GetCommandLineArgs().Contains("--idle-hidden")?"idle-hidden.log":
        Environment.GetCommandLineArgs().Contains("--forward-fixture")?"forward-test.log":
        Environment.GetCommandLineArgs().Contains("--lifetime-test")?"lifetime-test.log":"startup-test.log");

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBox(nint owner, string message, string title, uint flags);

    internal static void InstallerFailed() =>
        MessageBox(0,Locale.T("Не удалось запустить установщик. Скачайте обновление с GitHub."),"NoTFS",0x10);

    internal static void Record(string message)
    {
        if (Smoke) File.AppendAllText(LogPath, message + Environment.NewLine);
    }

    private static void StartupFailure(Exception error)
    {
        Record(error.ToString());
        if (!Smoke) MessageBox(0, error is ActivationException ? Locale.T(error.Message) :
            Locale.T("Не удалось открыть окно NoTFS.") + $" (0x{error.HResult:X8})", "NoTFS", 0x10);
        Environment.Exit(1);
    }

    public App()
    {
        if (Smoke) File.WriteAllText(LogPath, "Starting NoTFS desktop smoke test\n");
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
            if(Smoke && arguments is [_,"--smoke-test","--forward-fixture",var id])
            {
                using var second=new Activation(Guid.ParseExact(id,"N"));
                if(!second.Forward(new(ExplorerRequest.Sync,Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory)))) throw new InvalidOperationException("No test owner");
                Exit();
                return;
            }
            var request=ExplorerRequest.FromArgs(arguments);
            bool signIn=arguments is [_,StartupOptions.Argument];
            if (!Smoke && !Preview)
            {
                _activation=new Activation();
                if (_activation.Forward(request,signIn)) { Exit(); return; }
            }
            Record("Creating main window");
            _window = new MainWindow();
            if (Preview && !Smoke) _window.StartPreview();
            if (_activation != null)
            {
                _window.QuitStarted+=_activation.BeginShutdown;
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
                timer.Tick += async (_, _) =>
                {
                    try
                    {
                        if(arguments is [_,"--smoke-test","--idle-open" or "--idle-hidden"])
                        {
                            await _window.CheckIdle(arguments[2]=="--idle-hidden");
                            return;
                        }
                        if(arguments.Contains("--lifetime-test")) { await _window.CheckLifetime(); return; }
                        if(arguments is [_,"--smoke-test","--pane-stress"]) await _window.CheckPaneStress();
                        else await _window.CheckLayout();
                    }
                    catch (Exception ex) { StartupFailure(ex); }
                    Locale.RecordCoverage();
                    Record("Main window ready");
                    _window.Close();
                };
                timer.Start();
            }
            bool hidden=!Smoke && !Preview && _window.StartLifetime(signIn);
            if(!hidden) _window.Activate();
            if(request!=ExplorerRequest.Show) _window.ReceivePath(request);
            if(!Smoke && !Preview)
            {
                _window.ResumeOnLaunch();
                _window.CheckUpdatesWhenVisible();
            }
            Record("Window activated");
        }
        catch (Exception ex) { StartupFailure(ex); }
    }
}
