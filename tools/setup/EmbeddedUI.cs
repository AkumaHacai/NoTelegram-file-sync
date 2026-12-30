using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using WixToolset.Dtf.WindowsInstaller;

namespace NoTFS.Setup
{
    public sealed class EmbeddedUI : IEmbeddedUI
    {
        private SetupWindow window;
        private Thread thread;
        private readonly TaskCompletionSource<bool> stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private string productCode;
        private bool newerInstalled, retryFromRestartManager;
        private bool canceled;
        private bool success;
        private string action = "Prepare";
        private long total, ticks, perItem;
        private int percent = -1;
        private string reportedAction;
        private bool backwards, estimating;
        private enum UpdatePhase { Single, Preparing, Installing }
        private UpdatePhase updatePhase;
        private int updatePercent;

        // Existing clients already pass /passive /norestart. Leave /quiet,
        // ordinary cancellable /qb and administrative operations to Windows.
        private static bool IsUpdate(InstallUIOptions level) =>
            ((int)level & 7) == (int)InstallUIOptions.Basic &&
            (level & (InstallUIOptions.HideCancel | InstallUIOptions.EndDialog)) == InstallUIOptions.HideCancel;

        public bool Initialize(Session session, string resourcePath, ref InstallUIOptions level)
        {
            bool update = IsUpdate(level);
            session?.Log("NoTFS setup UI level: " + (int)level + ", progress only: " + update);
            if ((!update && ((int)level & 7) != (int)InstallUIOptions.Full) ||
                session.EvaluateCondition("REMOVE OR UPGRADINGPRODUCTCODE OR ACTION = \"ADMIN\""))
                return false;

            // The CLR is hosted by msiexec. Opt this UI domain into live regions
            // before WPF caches legacy accessibility settings on its first window.
            AppContext.SetSwitch("Switch.UseLegacyAccessibilityFeatures", false);

            // The session belongs to this thread and expires when Initialize returns.
            productCode = session["ProductCode"];
            bool repair = session.EvaluateCondition("Installed");
            if (update && repair) return false;
            if (update)
            {
                // A portable client can start a first install. For an upgrade,
                // both packages can report actions. Identify the previous
                // installation independently of which label arrives first.
                try
                {
                    if (ProductInstallation.GetRelatedProducts(session["UpgradeCode"]).Any())
                        updatePhase = UpdatePhase.Preparing;
                }
                catch (InstallerException)
                {
                    session.Log("NoTFS setup UI: could not determine the number of passes.");
                }
            }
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
                        window = new SetupWindow(version, arch, repair, update, () =>
                        {
                            accepted = true;
                            ready.Set();
                        });
                        window.ShowDialog();
                    }
                    catch (Exception ex) { failure = ex; }
                    finally
                    {
                        stopped.TrySetResult(true);
                        if (!accepted) ready.Set();
                    }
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
                    if (update) return false;
                    throw new InstallerException("Could not display NoTFS setup.", failure);
                }
                throw new InstallCanceledException();
            }
            // A nested removal can close a hidden client without sending the
            // parent MSI a FilesInUse message. Ask before starting that transaction.
            // The updater is still closing. The MSI owner guard checks the
            // files before removing the old product, without an interactive retry.
            if (!update && !WaitForClient(SetupWindow.ClientPath))
            {
                canceled = true;
                Shutdown();
                throw new InstallCanceledException();
            }
            if (repair) session["REINSTALL"] = "ALL";
            // MSI rejects NoChange (zero) here and falls back to its basic UI.
            // Only the interactive wizard permits a missing-source dialog.
            level = update ? InstallUIOptions.Silent : InstallUIOptions.Silent | InstallUIOptions.SourceResolutionOnly;
            return true;
        }

        // A dispatcher can stop while Windows Installer is waiting for a response.
        // Never block the installer on an operation left behind on a dead STA.
        private T WhileOpen<T>(Task<T> task, T fallback)
        {
            if (Task.WhenAny(task, stopped.Task).GetAwaiter().GetResult() != task || task.IsCanceled)
                return fallback;
            return task.GetAwaiter().GetResult();
        }

        private bool WaitForClient(string path)
        {
            while (ClientRunning(path))
                if (!Retry(new[] { "NoTFS" })) return false;
            return !stopped.Task.IsCompleted && !window.CancelRequested;
        }

        private static bool ClientRunning(string path)
        {
            bool running = false;
            foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(path)))
            {
                using (process)
                {
                    // A portable copy or another user's installation is unrelated.
                    // Leave other file owners and access errors to Windows Installer.
                    try
                    {
                        if (string.Equals(process.MainModule?.FileName, path, StringComparison.OrdinalIgnoreCase))
                            running = true;
                    }
                    catch (Exception ex) when (ex is InvalidOperationException || ex is Win32Exception) { }
                }
            }
            return running;
        }

        private bool Retry(string[] names)
        {
            if (stopped.Task.IsCompleted) return false;
            var answer = window.Dispatcher.InvokeAsync(() => window.AskRetry(names)).Task.Unwrap();
            return WhileOpen(answer, false);
        }

        // FilesInUse contains (file, PID or title) pairs. Restart Manager sends
        // (PID, application name) pairs. Do not display file names or full paths.
        private static string[] Owners(Record record, bool restartManager)
        {
            var names = new List<string>();
            for (int i = 2; record != null && i <= record.FieldCount; i += 2)
            {
                string name = (record.GetString(i) ?? "").Trim();
                int pid;
                if (int.TryParse(restartManager ? record.GetString(i - 1) : name, out pid) && pid > 0)
                {
                    if (!restartManager) name = "";
                    try
                    {
                        using (var process = Process.GetProcessById(pid))
                        {
                            if (name.Length == 0 || process.ProcessName.Equals("TfsDesktop", StringComparison.OrdinalIgnoreCase))
                                name = process.ProcessName;
                        }
                    }
                    catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException || ex is Win32Exception) { }
                }
                name = name.Substring(name.LastIndexOfAny(new[] { '/', '\\' }) + 1).Replace('\r', ' ').Replace('\n', ' ').Trim();
                if (name.Equals("TfsDesktop.exe", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("TfsDesktop", StringComparison.OrdinalIgnoreCase)) name = "NoTFS";
                if (name.Length > 0 && !names.Contains(name)) names.Add(name);
            }
            return names.ToArray();
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int MessageBoxW(IntPtr owner, string text, string title, int flags);

        public MessageResult ProcessMessage(InstallMessage type, Record record, MessageButtons buttons,
            MessageIcon icon, MessageDefaultButton defaultButton)
        {
            var decision = window.Question;
            if (decision != null && type != InstallMessage.InstallEnd) WhileOpen(decision, false);
            if ((window.CancelRequested || stopped.Task.IsCompleted) && !canceled &&
                (type == InstallMessage.Progress || type == InstallMessage.ActionData || type == InstallMessage.ActionStart))
            {
                canceled = true;
                return MessageResult.Cancel;
            }
            switch (type)
            {
                case InstallMessage.InstallEnd:
                    // Only the requested product can complete the installation.
                    // Removing an older product may send a separate INSTALLEND.
                    if (record == null || record.FieldCount < 3 || string.IsNullOrEmpty(productCode) ||
                        !string.Equals(record.GetString(2), productCode, StringComparison.OrdinalIgnoreCase)) break;
                    int result = record.GetInteger(3);
                    success = result == 1;
                    canceled = result == 2;
                    break;
                case InstallMessage.FilesInUse:
                case InstallMessage.RMFilesInUse:
                    if (window.ProgressOnly) return MessageResult.None;
                    bool rm = type == InstallMessage.RMFilesInUse;
                    // IDRETRY from Restart Manager first forwards the same list to
                    // FilesInUse. Ask Windows to recheck it without prompting twice.
                    if (!rm && retryFromRestartManager)
                    {
                        retryFromRestartManager = false;
                        return MessageResult.Retry;
                    }
                    if (!Retry(Owners(record, rm)))
                    {
                        canceled = true;
                        return MessageResult.Cancel;
                    }
                    retryFromRestartManager = rm;
                    return MessageResult.Retry;
                case InstallMessage.Error:
                case InstallMessage.User:
                case InstallMessage.OutOfDiskSpace:
                    if (window.ProgressOnly) return MessageResult.None;
                    var text = record?.ToString();
                    if (string.IsNullOrEmpty(text)) return MessageResult.None;
                    if (text.Contains("A newer version of NoTFS is already installed."))
                    {
                        newerInstalled = true;
                        return MessageResult.OK;
                    }
                    var dialog = window.Dispatcher.InvokeAsync(() => (MessageResult)MessageBoxW(
                        new WindowInteropHelper(window).Handle, text, window.Title,
                        (int)buttons | (int)icon | (int)defaultButton));
                    return WhileOpen(dialog.Task, MessageResult.Cancel);
                case InstallMessage.ActionStart:
                    retryFromRestartManager = false;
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
                            // Each execution phase has its own total. Keep monotonic
                            // progress within a phase, not across remove and install.
                            if (!estimating && !backwards)
                            {
                                if (updatePhase == UpdatePhase.Preparing && percent > 0) updatePhase = UpdatePhase.Installing;
                                percent = -1;
                            }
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
            int value = (int)Math.Max(0, Math.Min(99, 100 * ticks / total));
            value = Math.Max(value, percent);
            if (value == percent && reportedAction == action) return;
            reportedAction = action;
            percent = value;
            string label = action;
            if (window.ProgressOnly)
            {
                // Give each execution pass half of the bar only on upgrades.
                if (updatePhase == UpdatePhase.Preparing)
                {
                    value /= 2;
                    label = "Prepare";
                }
                else if (updatePhase == UpdatePhase.Installing) value = 50 + value / 2;
                // Publishing the product can send a final reset just before exit.
                updatePercent = Math.Max(updatePercent, value);
                value = updatePercent;
            }
            window.Dispatcher.InvokeAsync(() => window.UpdateProgress(value, label));
        }

        public void Shutdown()
        {
            if (!stopped.Task.IsCompleted)
                window.Dispatcher.InvokeAsync(() => window.Complete(success, canceled, newerInstalled));
            thread.Join();
        }
    }
}
