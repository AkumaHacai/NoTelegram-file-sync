namespace TfsDesktop;

internal sealed class BackupStage : IDisposable
{
    private readonly DirectoryInfo directory=Directory.CreateTempSubdirectory("NoTFS-export-");
    internal string Path=>directory.FullName;
    internal BackupStage(IEnumerable<string> connected)
    {
        try
        {
            FolderSafety.Require(Path);
            if(CloudNative.IsCloudPath(Path) || connected.Any(root=>Path.StartsWith(
                System.IO.Path.TrimEndingDirectorySeparator(root)+"\\",StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException(CloudFolder.LocalOnly);
        }
        catch { Dispose(); throw; }
    }

    public void Dispose()=>directory.Delete(true);
}
