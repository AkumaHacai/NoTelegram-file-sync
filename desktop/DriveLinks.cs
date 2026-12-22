using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TfsDesktop;

// A .tfslink has no command, URL, local source path or key. Its only effect is
// to select a document in the manager after the app checks the live account.
internal sealed record DriveLink(string Profile, long Chat, long Message)
{
    internal const string Extension = ".tfslink";
    internal static string Scope(long account, bool test) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{account}/{test}"))))[..16];

    internal static string CatalogScope(string profile,long chat) => FormattableString.Invariant($"catalog-{profile}-{chat}");
    internal static bool IsLink(string path) => path.EndsWith(Extension,StringComparison.OrdinalIgnoreCase);
    internal bool Allowed(long account, bool test) => Profile == Scope(account,test) && Chat <= 0 && Message >= 0;

    private static string Clean(string text, int limit)
    {
        var invalid = Path.GetInvalidFileNameChars();
        string cleaned = new(DriveClient.Display(text,limit).Select(c=>invalid.Contains(c) ? '_' : c).ToArray());
        cleaned = Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(cleaned)).Trim().TrimEnd('.', ' ');
        string stem = cleaned.Split('.')[0].TrimEnd().ToUpperInvariant();
        if (stem is "" or "CON" or "NUL" or "AUX" or "PRN" or "CONIN$" or "CONOUT$"
            || stem.Length == 4 && (stem.StartsWith("COM",StringComparison.Ordinal) || stem.StartsWith("LPT",StringComparison.Ordinal)))
            cleaned = "_" + cleaned;
        return cleaned;
    }

    private static void CheckFolder(string folder)
    {
        if (File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
    }

    // Older catalogs still need to serve existing placeholders after policy changes.
    internal static bool ValidCatalogName(string name) =>
        TreePlan.SafeSegment(name) && !name.Equals("desktop.ini",StringComparison.OrdinalIgnoreCase) &&
        !name.Any(c=>char.GetUnicodeCategory(c)==System.Globalization.UnicodeCategory.Format) && CatalogExtension(name);

    private static bool CatalogExtension(string name) =>
        Path.GetExtension(name).ToLowerInvariant() is not (".wsf" or ".wsh" or ".jse" or ".vbe" or ".msc"
            or ".msix" or ".appinstaller" or ".psm1" or ".sct" or ".gadget" or ".application" or ".chm");

    internal static bool RequiresConfirmation(string name) =>
        name.StartsWith('.') || FileReview.IsSecret(name) || name.Equals("gcloud",StringComparison.OrdinalIgnoreCase) ||
        name.Equals("_netrc",StringComparison.OrdinalIgnoreCase) || Path.GetExtension(name).ToLowerInvariant() is
            ".env" or ".exe" or ".com" or ".scr" or ".dll" or ".msi" or ".msc" or ".msix" or ".appinstaller" or ".gadget"
            or ".application" or ".chm" or ".scf" or ".hta" or ".reg" or ".library-ms" or ".search-ms"
            or ".website" or ".pif" or ".cpl" or ".lnk" or ".url"
            or ".bat" or ".cmd" or ".vbs" or ".ps1" or ".wsf" or ".wsh" or ".jse" or ".vbe" or ".psm1" or ".sct" or ".js"
            or ".appx" or ".appxbundle" or ".msixbundle" or ".msp" or ".mst" or ".wsc" or ".xll"
            or ".settingcontent-ms" or ".searchconnector-ms" or ".diagcab";

    // Historical versions and explicit restores do not grant permission to
    // use an executable as a writable Cloud Files placeholder.
    internal static bool HistoryDirectory(string name) => ValidCatalogName(name) ||
        name.StartsWith('.') && HistoryName(name) && CloudDoc.ValidExtension(name) && CatalogExtension(name);

    internal static bool HistoryName(string name)
    {
        if(ValidCatalogName(name)) return true;
        if(!TreePlan.BackupSegment(name) || name.Any(c=>char.GetUnicodeCategory(c)==System.Globalization.UnicodeCategory.Format))
            return false;
        if(name.StartsWith('.') && (name.StartsWith(".env.",StringComparison.OrdinalIgnoreCase) ||
            name.ToLowerInvariant() is ".env" or ".git" or ".svn" or ".hg" or ".ssh" or ".gnupg" or ".aws" or ".azure"
                or ".docker" or ".npmrc" or ".netrc" or ".pypirc" or ".git-credentials" or ".gitconfig" or ".codex"
                or ".claude" or ".op" or ".vault" or ".kube" or ".password-store" or ".bash_history" or ".zsh_history" or ".notfs-stage"))
            return false;
        string ext=Path.GetExtension(name).ToLowerInvariant();
        return ext is ".exe" or ".bat" or ".cmd" or ".vbs" or ".ps1" or ".wsf" or ".wsh" or ".jse"
            or ".vbe" or ".psm1" or ".sct" or ".js" ||
            name.StartsWith('.') && CloudDoc.ValidExtension(name) && CatalogExtension(name);
    }

    internal static bool SafeDocument(string name) => ValidCatalogName(name) && !RequiresConfirmation(name);

    private static DriveLink? Legacy(string root,string path)
    {
        if(!IsLink(path)) return null;
        try { return Read(root,path); }
        catch(Exception ex) when(ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        { return null; }
    }

    // Only migrate a folder created for this chat. A matching title alone
    // must never turn an arbitrary local directory into a sync root.
    internal static CloudFolder Connect(string root,string prefs,string profile,long chat,string title,
        ICloudStore store,Action<Exception?> status)
    {
        if(chat>0 || profile.Length!=16 || !profile.All(char.IsAsciiHexDigit)) throw new InvalidDataException();
        var scope=CatalogScope(profile,chat);
        Directory.CreateDirectory(root);
        using var pin=CloudNative.LockRoot(root);
        CheckFolder(root);
        var label=Clean(title,46);
        if(label.Equals("Recovery",StringComparison.OrdinalIgnoreCase) ||
           label.Equals("TFS Cloud",StringComparison.OrdinalIgnoreCase)) label+="_";
        var folder=Path.Combine(root,label);
        var existing=Directory.EnumerateDirectories(root).FirstOrDefault(dir=>
            new DirectoryInfo(dir).LinkTarget==null && CloudNative.Owns(dir,scope)==true);
        if(existing!=null) folder=existing;
        else if(Path.Exists(folder) && !LegacyFolder(folder))
        {
            string suffix=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope)))[..8];
            folder=Path.Combine(root,$"{label} ({suffix})");
            if(Path.Exists(folder) && !LegacyFolder(folder)) throw new IOException();
        }
        Directory.CreateDirectory(folder);
        using var child=CloudNative.LockRoot(folder);
        if(existing==null) CheckFolder(folder);
        else if(new DirectoryInfo(folder).LinkTarget!=null || CloudNative.Owns(folder,scope)!=true)
            throw new IOException();
        if(existing==null && Directory.EnumerateFileSystemEntries(folder).Any() && !LegacyFolder(folder))
            throw new IOException();
        return new CloudFolder(folder,prefs,scope,store,0,status,resume:existing!=null,catalog:true);

        bool LegacyFolder(string dir)
        {
            if(!Directory.Exists(dir) || File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint) ||
                CloudNative.IsCloudPath(dir)) return false;
            bool marker=false;
            foreach(string path in Directory.EnumerateFileSystemEntries(dir))
            {
                if(Legacy(root,path) is not {} link || link.Profile!=profile || link.Chat!=chat || link.Message<0)
                    return false;
                marker|=link.Message==0;
            }
            return marker;
        }
    }

    // Keep old shortcuts for rollback. Never rename, replace or delete user files.
    internal static bool HideLegacy(string root,CloudFolder catalog,string profile,long chat,IReadOnlyList<DriveFile> page)
    {
        var folder=catalog.Root;
        var current=page.DistinctBy(f=>f.Id).ToDictionary(f=>f.Id,f=>f.CatalogDocument);
        bool changed=false;
        foreach(var path in Directory.EnumerateFiles(folder,"*.tfslink").Concat(Directory.EnumerateFiles(root,"*.tfslink")))
        {
            var flags=File.GetAttributes(path);
            if((flags & (FileAttributes.Hidden|FileAttributes.ReparsePoint))!=0) continue;
            var link=Legacy(root,path);
            if(link==null || (Path.GetDirectoryName(path)==root ? link!=new DriveLink("",0,0) :
                link.Profile!=profile || link.Chat!=chat || link.Message<0)) continue;
            if(link.Message>0 && (current.GetValueOrDefault(link.Message) is not {} doc || !catalog.Projected(doc))) continue;
            if(CloudNative.Inspect(path).Identity!=null) continue;
            File.SetAttributes(path,flags|FileAttributes.Hidden);
            changed=true;
        }
        return changed;
    }

    internal static DriveLink Read(string root, string path)
    {
        string folder = Path.GetDirectoryName(Path.GetFullPath(path)) ?? throw new InvalidDataException();
        if (!Path.IsPathFullyQualified(path) || !IsLink(path) || path.AsSpan(3).Contains(':') || !(folder.Equals(root,StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Path.GetDirectoryName(folder),root,StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException();
        CheckFolder(root);
        // Windows marks a registered Cloud Files root as a reparse point too.
        if(new DirectoryInfo(folder).LinkTarget!=null || !CloudNative.IsCloudPath(folder)) CheckFolder(folder);
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
        using var stream = File.OpenRead(path);
        if (stream.Length is < 1 or > 512) throw new InvalidDataException();
        return JsonSerializer.Deserialize<DriveLink>(stream) ?? throw new InvalidDataException();
    }
}
