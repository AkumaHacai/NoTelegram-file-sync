using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using WixToolset.Dtf.WindowsInstaller;

namespace NoTFS.Setup
{
    public sealed class EmbeddedUI : IEmbeddedUI
    {
        private SetupWindow window;
        private Thread thread;
        private bool canceled;
        private bool success;
        private string action = "Prepare";
        private long total, ticks, perItem;
        private int percent = -1;
        private string reportedAction;
        private bool backwards, estimating;

        public bool Initialize(Session session, string resourcePath, ref InstallUIOptions level)
        {
            if (((int)level & 7) != (int)InstallUIOptions.Full ||
                session.EvaluateCondition("REMOVE OR UPGRADINGPRODUCTCODE OR ACTION = \"ADMIN\""))
                return false;

            // The session belongs to this thread and expires when Initialize returns.
            bool repair = session.EvaluateCondition("Installed");
            string version = session["NoTFSVersion"];
            string arch = session["NoTFSArch"];
            Exception failure = null;
            bool accepted = false;
            using (var ready = new ManualResetEventSlim())
            {
                thread = new Thread(() =>
                {
                    try
                    {
                        window = new SetupWindow(version, arch, repair, () =>
                        {
                            accepted = true;
                            ready.Set();
                        });
                        window.ShowDialog();
                    }
                    catch (Exception ex) { failure = ex; }
                    finally { if (!accepted) ready.Set(); }
                });
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
                ready.Wait();
            }
            if (!accepted)
            {
                thread.Join();
                if (failure != null)
                {
                    session.Log("NoTFS setup UI: " + failure);
                    throw new InstallerException("Could not display NoTFS setup.", failure);
                }
                throw new InstallCanceledException();
            }
            if (repair) session["REINSTALL"] = "ALL";
            level = InstallUIOptions.NoChange | InstallUIOptions.SourceResolutionOnly;
            return true;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int MessageBoxW(IntPtr owner, string text, string title, int flags);

        public MessageResult ProcessMessage(InstallMessage type, Record record, MessageButtons buttons,
            MessageIcon icon, MessageDefaultButton defaultButton)
        {
            if (window.CancelRequested && !canceled &&
                (type == InstallMessage.Progress || type == InstallMessage.ActionData || type == InstallMessage.ActionStart))
            {
                canceled = true;
                return MessageResult.Cancel;
            }
            switch (type)
            {
                case InstallMessage.InstallEnd:
                    // INSTALLEND uses MSI action results (1 success, 2 user exit, 3 failure).
                    int result = record != null && record.FieldCount >= 3 ? record.GetInteger(3) : 0;
                    success = result == 1;
                    canceled |= result == 2;
                    break;
                case InstallMessage.FilesInUse:
                case InstallMessage.RMFilesInUse:
                    return window.Dispatcher.Invoke(() =>
                        MessageBox.Show(window, window.InUse, window.Title, MessageBoxButton.OKCancel,
                            MessageBoxImage.Warning) == MessageBoxResult.OK ? MessageResult.Retry : MessageResult.Cancel);
                case InstallMessage.Error:
                case InstallMessage.User:
                case InstallMessage.OutOfDiskSpace:
                    var text = record?.ToString();
                    if (string.IsNullOrEmpty(text)) return MessageResult.None;
                    return window.Dispatcher.Invoke(() => (MessageResult)MessageBoxW(
                        new WindowInteropHelper(window).Handle, text, window.Title,
                        (int)buttons | (int)icon | (int)defaultButton));
                case InstallMessage.ActionStart:
                    perItem = 0;
                    switch (record.GetString(1))
                    {
                        case "InstallFiles": action = "Copy"; break;
                        case "CreateShortcuts": action = "Shortcut"; break;
                        case "RegisterProduct":
                        case "PublishProduct": action = "Finish"; break;
                    }
                    break;
                case InstallMessage.Progress:
                    switch (record.GetInteger(1))
                    {
                        case 0:
                            total = record.GetInteger(2);
                            backwards = record.GetInteger(3) != 0;
                            estimating = record.GetInteger(4) != 0;
                            ticks = perItem = 0;
                            break;
                        case 1:
                            perItem = record.GetInteger(3) == 1 ? record.GetInteger(2) : 0;
                            break;
                        case 2: ticks += record.GetInteger(2); break;
                        case 3: total += record.GetInteger(2); break;
                    }
                    Report();
                    break;
                case InstallMessage.ActionData:
                    ticks += perItem;
                    Report();
                    break;
            }
            return MessageResult.None;
        }

        private void Report()
        {
            if (estimating || backwards || total <= 0 || canceled) return;
            int value = (int)Math.Min(99, 100 * ticks / total);
            value = Math.Max(value, percent);
            if (value == percent && reportedAction == action) return;
            reportedAction = action;
            percent = value;
            string label = action;
            window.Dispatcher.InvokeAsync(() => window.UpdateProgress(value, label));
        }

        public void Shutdown()
        {
            window.Dispatcher.InvokeAsync(() => window.Complete(success, canceled));
            thread.Join();
        }
    }
}
