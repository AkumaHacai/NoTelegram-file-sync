using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using WixToolset.Dtf.WindowsInstaller;
using FileAttributes = System.IO.FileAttributes;

namespace NoTFS.Setup
{
    public static class UpgradeGuard
    {
        // A nested removal uses the old MSI's restart policy. In passive mode
        // it can close other applications without a files-in-use prompt.
        [CustomAction]
        public static ActionResult NoTFSCheckOwners(Session session)
        {
            foreach (string path in Targets(session))
            {
                if (!Available(path))
                {
                    session.Log("NoTFS guard: file in use, keeping the previous installation");
                    // This is a blocked upgrade, not a cancellation by the user.
                    return ActionResult.Failure;
                }
            }
            return ActionResult.Success;
        }

        private static IEnumerable<string> Targets(Session session)
        {
            var libraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var files = session.Database.OpenView("SELECT `File` FROM `File`"))
            {
                files.Execute();
                foreach (Record file in files)
                using (file)
                {
                    string path = session.Format("[#" + file.GetString(1) + "]");
                    if (!Path.IsPathRooted(path)) throw new IOException("Missing MSI target path");
                    if (path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                        libraries.Add(Path.GetDirectoryName(path));
                    else
                        yield return path;
                }
            }
            // x64 and ARM64 ship different native libraries. The old package
            // removes its own DLLs even if the new one no longer lists them.
            foreach (string directory in libraries)
            {
                if (!Directory.Exists(directory)) continue;
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Unexpected linked installation directory");
                foreach (string path in Directory.EnumerateFiles(directory, "*.dll", SearchOption.TopDirectoryOnly))
                    if (path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                        yield return path;
            }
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
                    if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("Unexpected linked installation file");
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
