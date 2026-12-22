using System.Text.Json;

namespace TfsDesktop;

// This operation only enumerates names under an explicitly chosen folder.
// Rust applies the same masks and directory exclusions again at transfer time.
internal sealed record FileReview(string[] Dots,string[] Secrets)
{
    internal static bool EnvironmentName(string name) =>
        name.EndsWith(".env",StringComparison.OrdinalIgnoreCase) || name.StartsWith(".env.",StringComparison.OrdinalIgnoreCase) ||
        name.Equals(".envrc",StringComparison.OrdinalIgnoreCase) || name.StartsWith(".envrc.",StringComparison.OrdinalIgnoreCase);

    internal static bool IsSecret(string name) => EnvironmentName(name) ||
        name.ToLowerInvariant() is "credentials.json" or "secrets.json" or "id_rsa" or "id_dsa" or "id_ed25519" or "id_ecdsa" ||
        Path.GetExtension(name).ToLowerInvariant() is ".key" or ".pem" or ".ppk" or ".pfx" or ".p12";

    // These explicitly picked service files also need a warning, but may
    // never become automatic folder exceptions.
    internal static bool ManualWarning(string name)=>IsSecret(name) ||
        name.ToLowerInvariant() is ".netrc" or "_netrc" or ".npmrc" or ".pypirc" or ".git-credentials" or "credentials" ||
        Path.GetExtension(name).ToLowerInvariant() is ".kdbx" or ".session" or ".rdp" or ".ovpn";

    internal static bool SecretLeaf(string name)
    {
        if(!IsSecret(name) || !Safe(name)) return false;
        // Never allow a disguised executable, sidecar or internal artifact as an .env file.
        if(!EnvironmentName(name)) return true;
        string ext=Path.GetExtension(name).ToLowerInvariant();
        return CloudDoc.ValidExtension(name) && !name.EndsWith("-wal",StringComparison.OrdinalIgnoreCase) &&
            !name.EndsWith("-shm",StringComparison.OrdinalIgnoreCase) && ext is not
            (".session" or ".dpapi" or ".tdbinlog" or ".kdbx" or ".tfs" or ".tfs-lock" or ".wsh" or ".wsf" or
             ".jse" or ".vbe" or ".psm1" or ".sct" or ".msix" or ".msc" or ".gadget" or ".appinstaller" or
             ".application" or ".chm" or ".db" or ".sqlite" or ".sqlite3" or ".mdb" or ".accdb");
    }

    private static bool Safe(string name)=>TreePlan.BackupSegment(name) && !name.StartsWith('~') && !name.StartsWith('$') &&
        !name.Any(c=>char.GetUnicodeCategory(c)==System.Globalization.UnicodeCategory.Format);
    internal static bool UnderDot(string path)=>path.Split('/').SkipLast(1).Any(x=>x.StartsWith('.'));

    private static bool ValidName(string path,bool secret)
    {
        if(string.IsNullOrEmpty(path)) return false;
        var parts=path.Split('/');
        return parts.Length<=64 && parts.All(Safe) && parts.SkipLast(1).All(DriveLink.HistoryDirectory) &&
            (secret ? SecretLeaf(parts[^1]) : parts[^1].StartsWith('.') && !IsSecret(parts[^1]));
    }

    internal static bool ValidApprovals(string[] paths,bool dots) =>
        paths.Length>0 && JsonSerializer.SerializeToUtf8Bytes(paths).Length<=32*1024 &&
        paths.Distinct(StringComparer.Ordinal).Count()==paths.Length &&
        paths.All(path=>ValidName(path,true) && (dots || !UnderDot(path)));

    internal bool Valid=>Dots!=null && Secrets!=null && Dots.Length+Secrets.Length<=100_000 &&
        Dots.All(path=>ValidName(path,false)) && Secrets.All(path=>ValidName(path,true)) &&
        Secrets.Distinct(StringComparer.Ordinal).Count()==Secrets.Length;

    internal bool NeedsReview(FileChoice? prior)=>
        Dots.Length!=0 && prior?.Dots==null || Secrets.Except(prior?.Considered??[],StringComparer.Ordinal).Any();

    internal FileRules Apply(FileRules defaults,bool dots,IEnumerable<string> selected)
    {
        var approved=Secrets.Intersect(selected,StringComparer.Ordinal).Where(p=>dots || !UnderDot(p))
            .Order(StringComparer.Ordinal).ToArray();
        if(approved.Length>0 && !ValidApprovals(approved,dots)) throw new InvalidDataException("Проверьте правила выбора файлов.");
        return defaults with { DotNames=dots,EnvironmentFiles=false,SecretPaths=approved.Length==0?null:string.Join('\n',approved) };
    }
}

internal enum SelectionMode { Sync, Backup, Upload, Compare }
internal sealed record SelectionScope(string Folder,string Identity,long Chat,SelectionMode Mode)
{
    internal static SelectionScope Create(string path,string identity,long chat,SelectionMode mode) =>
        new(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)).ToUpperInvariant(),identity,chat,mode);
}

internal sealed record FileChoice(SelectionScope Scope,bool? Dots,string[] Considered,string[] Approved)
{
    internal bool Valid=>Scope!=null && !string.IsNullOrWhiteSpace(Scope.Identity) && Enum.IsDefined(Scope.Mode) &&
        Considered!=null && Approved!=null && new FileReview([],Considered).Valid &&
        !Approved.Except(Considered,StringComparer.Ordinal).Any();
}

#if WINDOWS
// The journal also binds choices to the Telegram account, network and Windows user.
internal sealed class FileChoices(string directory,string profile)
{
    private readonly WorkJournal<FileChoice> journal=new(directory,profile,"file-choices");
    private readonly WorkJournal<SelectionScope> sources=new(directory,profile,"application-sources");
    private static readonly SemaphoreSlim writer=new(1,1);
    internal async Task<FileChoice?> Find(SelectionScope scope) =>
        (await journal.Read()).SingleOrDefault(c=>c?.Scope==scope && c.Valid);

    internal async Task Replace(SelectionScope scope,FileChoice? choice)
    {
        if(choice!=null && (choice.Scope!=scope || !choice.Valid)) throw new InvalidDataException();
        await writer.WaitAsync();
        try
        {
            var others=(await journal.Read()).Where(c=>c?.Scope!=scope && c?.Valid==true);
            await journal.Save((choice==null?others:others.Prepend(choice)).Take(128).ToArray());
        }
        finally { writer.Release(); }
    }

    internal async Task<bool> CanRead(SelectionScope scope)=>(await sources.Read()).Contains(scope);

    internal async Task RememberRead(SelectionScope scope)
    {
        await writer.WaitAsync();
        try { await sources.Save((await sources.Read()).Prepend(scope).Distinct().Take(128).ToArray()); }
        finally { writer.Release(); }
    }

    internal async Task Reset()
    {
        await writer.WaitAsync();
        try { await journal.Save([]); await sources.Save([]); }
        finally { writer.Release(); }
    }
}
#endif

internal sealed partial class DriveClient
{
    internal async Task<FileReview> ReviewFolderAsync(string folder,long chat,FileRules rules,bool backup,CancellationToken cancel=default)
    {
        var reply=await RequestAsync(new {op="reviewfolder",folder=SourceRequest(folder,chat,backup?SelectionMode.Backup:SelectionMode.Sync),
            chat,backup,rules=rules.Wire(backup)},cancel);
        var review=reply.Deserialize<FileReview>(Json);
        return review?.Valid==true ? review : throw new InvalidDataException("Проверьте правила выбора файлов.");
    }
}
