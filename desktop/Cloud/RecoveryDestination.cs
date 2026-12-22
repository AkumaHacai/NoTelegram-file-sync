using Microsoft.Win32.SafeHandles;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
namespace TfsDesktop;

public sealed record RecoveryFolder(string Name,long Bytes,int Count,long Largest)
{
    public string DisplayName=>DriveClient.Display(Name);
    public string SizeLabel {get;}=DriveFile.Bytes(Bytes);
    public override string ToString()=>DisplayName+" ("+SizeLabel+")";

    internal static RecoveryFolder[] List(TreePlan plan) => plan.Files
        .GroupBy(f=>Root(f),StringComparer.OrdinalIgnoreCase)
        .Select(g=>new RecoveryFolder(g.Key,g.Sum(f=>f.Size),g.Count(f=>!f.DirectoryEntry),g.Max(f=>f.Size)))
        .OrderBy(f=>f.Name,StringComparer.OrdinalIgnoreCase).ToArray();

    // The Rust preflight subtracts files that are already present, and
    // reserves one extra copy of the largest remaining file for TDLib.
    internal static long Estimate(RecoveryFolder[] selected) =>
        selected.Length==0 ? 0 : checked(selected.Sum(f=>f.Bytes)+selected.Max(f=>f.Largest));

    private static string Root(TreeItem file)
    {
        string path=file.Tree ?? throw new InvalidDataException();
        return path[..path.IndexOf('/')];
    }

    internal static TreePlan Select(TreePlan plan,IEnumerable<RecoveryFolder> selected)
    {
        var roots=selected.Select(f=>f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var files=plan.Files.Where(f=>roots.Contains(Root(f))).ToArray();
        if(files.Length==0) throw new InvalidDataException();
        return plan with {Files=files};
    }
}

// A remembered path is only a suggestion. The device and directory must
// still be the same ones the user picked, including after a drive swap.
internal sealed record RecoveryDestination(string Folder,string Identity)
{
    internal static RecoveryDestination Capture(string path)
    {
        FolderSafety.Require(path);
        using var pin=CloudNative.LockRoot(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
        return Inspect(pin);
    }

    private static RecoveryDestination Inspect(SafeFileHandle pin)
    {
        string folder=Path.TrimEndingDirectorySeparator(CloudNative.FinalPath(pin));
        if(FolderSafety.Protected(folder)) throw new InvalidOperationException(FolderSafety.Blocked);
        if(CloudNative.IsCloudPath(folder)) throw new InvalidOperationException("Выберите место вне синхронизируемой папки.");
        return new(folder,CloudNative.RootIdentity(pin));
    }

    internal SafeFileHandle Lock()
    {
        FolderSafety.Require(Folder);
        var pin=CloudNative.LockRoot(Folder);
        try
        {
            if(Inspect(pin)!=this) throw new InvalidOperationException("Папка или диск изменились. Выберите папку заново.");
            return pin;
        }
        catch { pin.Dispose(); throw; }
    }

    internal string Scope(TreePlan plan,string profile)
    {
        var key=Encoding.UTF8.GetBytes($"{plan.Scope(profile)}\n{Folder.ToUpperInvariant()}\n{Identity}");
        return "mounted-"+profile+"-"+Convert.ToHexString(SHA256.HashData(key))[..24];
    }

    internal string Root(TreePlan plan,string profile) =>
        Path.Combine(Folder,"NoTFS - "+plan.FolderName(profile));

    internal DriveInfo Drive => new(Path.GetPathRoot(Folder)!);
}

internal sealed record RecoveryMount(RecoveryDestination Destination,string Scope,string RootIdentity)
{
    internal string Index(string directory,string profile)
    {
        string prefix="mounted-"+profile+"-";
        if(!Scope.StartsWith(prefix,StringComparison.Ordinal) || Scope.Length!=prefix.Length+24 ||
            !Scope[prefix.Length..].All(char.IsAsciiHexDigit))
            throw new InvalidDataException();
        return Path.Combine(directory,Scope+".json");
    }
}

internal sealed record TreeCopyResult(int Copied,int Same,int Conflicts,string[] Examples);

internal sealed partial class DriveClient
{
    internal async Task<TreeCopyResult> CopyTree(TreePlan plan,string folder,bool allowRestricted,
        Action<int> progress,CancellationToken cancel)
    {
        if(plan.Files.Length is 0 or >100000 || !Path.IsPathFullyQualified(folder) ||
            plan.Files.Any(f=>f.Author!=plan.Author || f.Tree==null || !allowRestricted && f.Restricted))
            throw new InvalidDataException();
        var reply=await RequestAsync(new {op="treecopy",chat=plan.Chat,author=plan.Author,folder,
            count=plan.Files.Length,allow_restricted=allowRestricted},cancel,tree:plan.Files,treeProgress:progress).ConfigureAwait(false);
        var result=reply.Deserialize<TreeCopyResult>(Json) ?? throw new InvalidDataException();
        if(result.Copied<0 || result.Same<0 || result.Conflicts<0 ||
           (long)result.Copied+result.Same+result.Conflicts!=plan.Files.Length ||
           result.Examples==null || result.Examples.Length!=Math.Min(3,result.Conflicts))
            throw new InvalidDataException();
        return result;
    }
}
