using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using WixToolset.Dtf.WindowsInstaller;

namespace NoTFS.Setup
{
    public static class UpgradeGuard
    {
        // A nested removal uses the old MSI's restart policy. In passive mode
        // it can close other applications without a files-in-use prompt.
        [CustomAction]
        public static ActionResult NoTFSCheckOwners(Session session)
        {
            using (var files = session.Database.OpenView("SELECT `File` FROM `File`"))
            {
                files.Execute();
                foreach (Record file in files)
                using (file)
                {
                    string path = session.Format("[#" + file.GetString(1) + "]");
                    if (!Path.IsPathRooted(path)) return ActionResult.Failure;
                    if (!Available(path))
                    {
                        session.Log("NoTFS guard: file in use, keeping the previous installation");
                        return ActionResult.UserExit;
                    }
                }
            }
            return ActionResult.Success;
        }

        // Merely opening for reading succeeds for loaded DLLs. Request
        // exclusive write access without creating, changing or deleting a file.
        internal static bool Available(string path)
        {
            var elapsed = Stopwatch.StartNew();
            while (true)
            {
                try
                {
                    using (File.Open(path, FileMode.Open, FileAccess.Write, FileShare.None))
                        return true;
                }
                catch (FileNotFoundException) { return true; }
                catch (DirectoryNotFoundException) { return true; }
                catch (IOException e) when ((e.HResult & 0xffff) == 32 || (e.HResult & 0xffff) == 33)
                {
                    // The client may still be exiting after starting msiexec.
                    if (elapsed.ElapsedMilliseconds >= 1500) return false;
                    Thread.Sleep(100);
                }
            }
        }
    }
}
