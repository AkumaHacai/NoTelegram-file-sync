// Compiled by Test-SetupUI.ps1 with the exact two assemblies used by this MSI.
// Only the message source is synthetic. No installer is opened on the build host.
using System;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NoTFS.Setup;
using WixToolset.Dtf.WindowsInstaller;

public static class SetupMessages
{
    const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
    const string Product = "{59EA4D89-4A04-485D-A05D-08EB68398027}";

    static void Check(bool valid, string message)
    {
        if (!valid) throw new InvalidOperationException(message);
    }

    static void Drain()
    {
        Dispatcher.CurrentDispatcher.Invoke(new Action(delegate {}), DispatcherPriority.ApplicationIdle);
    }

    static void Until(Func<bool> ready)
    {
        var clock = Stopwatch.StartNew();
        while (!ready())
        {
            if (clock.ElapsedMilliseconds > 5000) throw new TimeoutException("Setup did not respond");
            Drain();
            Thread.Sleep(2);
        }
    }

    static MessageResult Send(EmbeddedUI ui, InstallMessage type, params object[] data)
    {
        using (var record = new Record(data.Length))
        {
            for (int i = 0; i < data.Length; ++i)
                if (data[i] is int) record.SetInteger(i + 1, (int)data[i]);
                else record.SetString(i + 1, (string)data[i]);
            return ui.ProcessMessage(type, record, 0, 0, 0);
        }
    }

    static object Field(EmbeddedUI ui, string name)
    {
        return typeof(EmbeddedUI).GetField(name, Hidden).GetValue(ui);
    }

    static void Click(Window window, string name)
    {
        ((Button)window.FindName(name)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    static string Text(Window window, string name)
    {
        return ((TextBlock)window.FindName(name)).Text;
    }

    static void TestFlow(string arch, bool repair, int result, string heading)
    {
        var ui = new EmbeddedUI();
        int begins = 0;
        var window = (Window)typeof(SetupWindow).GetConstructors(Hidden)[0].Invoke(
            new object[] { "test", arch, repair, new Action(delegate { begins++; }) });
        typeof(EmbeddedUI).GetField("window", Hidden).SetValue(ui, window);
        typeof(EmbeddedUI).GetField("productCode", Hidden).SetValue(ui, Product);
        Check((string)((Button)window.FindName("Primary")).Content == (repair ? "Repair" : "Install"), "wrong action");
        Click(window, "Primary");
        Click(window, "Primary");
        Check(begins == 1, "double start");
        var client = typeof(EmbeddedUI).GetMethod("ClientRunning", BindingFlags.Static | BindingFlags.NonPublic);
        using (var self = Process.GetCurrentProcess())
        {
            var exe = self.MainModule.FileName;
            var elsewhere = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "NoTFS-portable-fixture",
                System.IO.Path.GetFileName(exe));
            Check((bool)client.Invoke(null, new object[] {exe.ToUpperInvariant()}), "running installed path not found");
            Check(!(bool)client.Invoke(null, new object[] {elsewhere}), "unrelated portable path blocked setup");
        }
        foreach (var reset in new[] { new object[]{0,100,1,0}, new object[]{0,100,0,1} })
        {
            Send(ui, InstallMessage.Progress, reset);
            Send(ui, InstallMessage.Progress, 2, 75);
            Drain();
            Check(Text(window, "Percent") == "0 %", "exposed estimation or reverse progress");
        }

        foreach (string phase in new[] {"RemoveExistingProducts", "InstallFiles"})
        {
            Send(ui, InstallMessage.ActionStart, phase);
            Send(ui, InstallMessage.Progress, 0, 100, 0, 0);
            int previous = 0;
            foreach (int target in new[]{0,5,50,90,100})
            {
                Send(ui, InstallMessage.Progress, 2, target - previous);
                Drain();
                Check(Text(window, "Percent") == Math.Min(99, target) + " %", phase + " frozen at " + target);
                previous = target;
            }
        }
        Check(Text(window, "ActionText") == "Copying files", "stale action");
        Send(ui, InstallMessage.Progress, 0, 100, 0, 0);
        Send(ui, InstallMessage.Progress, 1, 14, 1);
        Send(ui, InstallMessage.ActionData, "ignored");
        Send(ui, InstallMessage.Progress, 3, 100);
        Drain();
        Check(Text(window, "Percent") == "14 %", "progress regressed within a phase");
        var burst = Task.Run(delegate {
            Send(ui, InstallMessage.Progress, 0, 10000, 0, 0);
            for (int i = 0; i < 10000; ++i) Send(ui, InstallMessage.Progress, 2, 1);
        });
        Check(burst.Wait(10000), "progress blocked on the UI");
        Drain();
        Check(Text(window, "Percent") == "99 %", "wrong final progress");
        Send(ui, InstallMessage.InstallEnd, "NoTFS", Guid.NewGuid().ToString("B"), 1);
        Check(!(bool)Field(ui, "success"), "another product reported success");
        Send(ui, InstallMessage.InstallEnd, "NoTFS", Product, 3);
        Check(!(bool)Field(ui, "success"), "error reported success");

        var busy = Task.Run(() => Send(ui, InstallMessage.RMFilesInUse, 0, "TfsDesktop.exe", 0, "NoTFS"));
        Until(() => Text(window, "Heading") == "Files in use");
        Check(Text(window, "Owners") == "NoTFS" && Text(window, "Detail").Contains("tray"), "tray exit hint");
        Click(window, "Primary");
        Check(busy.Wait(5000) && busy.Result == MessageResult.Retry, "failed to retry");
        Check(Send(ui, InstallMessage.FilesInUse, "file", "NoTFS") == MessageResult.Retry, "repeated prompt");
        var other = Task.Run(() => Send(ui, InstallMessage.FilesInUse, "private.txt", @"C:\Folder\Another.exe"));
        Until(() => Text(window, "Heading") == "Files in use");
        Check(Text(window, "Owners") == "Another.exe" && !Text(window, "Detail").Contains("tray"), "wrong file owner");
        Click(window, "Primary");
        Check(other.Wait(5000) && other.Result == MessageResult.Retry, "second retry");

        window.Close();
        var cancel = Task.Run(() => Send(ui, InstallMessage.Progress, 2, 1));
        Check(!cancel.Wait(80), "continued copying before confirmation");
        Click(window, "Secondary");
        Check(cancel.Wait(5000) && cancel.Result == MessageResult.Cancel, "cancel ignored");
        Check(Send(ui, InstallMessage.ActionData, "ignored") == MessageResult.None, "cancel sent twice");
        Send(ui, InstallMessage.InstallEnd, "NoTFS", Guid.NewGuid().ToString("B"), 1);
        Check((bool)Field(ui, "canceled") && !(bool)Field(ui, "success"), "foreign result changed cancellation");
        Send(ui, InstallMessage.InstallEnd, "NoTFS", Product.ToLowerInvariant(), result);
        bool success = (bool)Field(ui, "success"), canceled = (bool)Field(ui, "canceled");
        window.GetType().GetMethod("Complete", Hidden).Invoke(window, new object[] { success, canceled, false });
        Check(Text(window, "Heading") == heading, "InstallEnd " + result + " showed: " + Text(window, "Heading"));
        Check(success == (result == 1) && canceled == (result == 2), "wrong final product result");
        Check((((UIElement)window.FindName("Problem")).Visibility == Visibility.Visible) == (result == 3), "wrong failure icon");
        window.Close();

        // Simulate an STA that exits after dispatch, before it processes the request.
        var late = Task.Run(() => Send(ui, InstallMessage.FilesInUse, "file", "NoTFS"));
        ((TaskCompletionSource<bool>)Field(ui, "stopped")).TrySetResult(true);
        Check(late.Wait(5000) && late.Result == MessageResult.Cancel, "installer waited on a dead dispatcher");
    }

    public static void Run(string arch)
    {
        var culture = Thread.CurrentThread.CurrentUICulture;
        try
        {
            Thread.CurrentThread.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            foreach (int value in new[] {2,3,4,0x82,0x43})
            {
                var level = (InstallUIOptions)value;
                Check(!new EmbeddedUI().Initialize(null, null, ref level) && (int)level == value, "unexpected UI");
            }
            TestFlow(arch, false, 3, "Could not install NoTFS");
            TestFlow(arch, true, 2, "Installation canceled");
            TestFlow(arch, false, 1, "NoTFS is installed");
        }
        finally { Thread.CurrentThread.CurrentUICulture = culture; }
    }
}
