// An unrelated editor on a disposable Windows runner. The window and the
// handle refer to a single file of the synthetic installation.
using System;
using System.IO;
using System.Windows.Forms;
[assembly: System.Reflection.AssemblyTitle("NoTFS Test Editor")]
[assembly: System.Reflection.AssemblyDescription("QA File Owner")]
class FixtureEditor
{
    [STAThread]
    static void Main(string[] args)
    {
        if (Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
            Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" || args.Length != 1) return;
        var target = Environment.GetEnvironmentVariable("QA_PREVIOUS") == "1"
            ? Path.Combine("tdlib", "libssl-3-x64.dll") : "TfsDesktop.dll";
        var file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "NoTFS", target);
        using (var stream = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var form = new Form { Text = "QA File Owner" })
        using (var timer = new Timer { Interval = 150 })
        {
            form.Shown += delegate {
                if (Environment.GetEnvironmentVariable("QA_HIDDEN") == "1") form.Hide();
                File.WriteAllText(args[0], "ready");
            };
            timer.Tick += delegate { if (File.Exists(args[0] + ".done")) form.Close(); };
            timer.Start();
            Application.Run(form);
        }
    }
}
