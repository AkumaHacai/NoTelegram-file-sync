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

    private bool Matches(string root, string path)
    {
        try { return File.Exists(path) && Read(root,path) == this; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        { return false; }
    }

    private void Write(string folder, string name)
    {
        string path = Path.Combine(folder, name + Extension);
        if (File.Exists(path)) return;
        // Never replace a user's file, even if a link was renamed or edited.
        using var output = new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        JsonSerializer.Serialize(output,this);
    }

    internal static void Welcome(string root, string caption)
    {
        CheckFolder(root);
        new DriveLink("",0,0).Write(root,Clean(caption,60));
    }

    internal static void Publish(string root, string scope, Target target, string title,
        string browse, IReadOnlyList<DriveFile> files)
    {
        CheckFolder(root);
        string suffix = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            FormattableString.Invariant($"{scope}/{target.Id}"))))[..8];
        var group = new DriveLink(scope,target.Id,0);
        string labelBase = Clean(title,46);
        string index = Clean(browse,55);
        string folder = Path.Combine(root,labelBase);
        bool Available(string path)
        {
            if (!Path.Exists(path)) return true;
            if (!Directory.Exists(path) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) return false;
            return group.Matches(root,Path.Combine(path,index+Extension));
        }
        if (!Available(folder))
        {
            folder = Path.Combine(root,$"{labelBase} · {suffix}");
            if (!Available(folder)) throw new IOException();
        }
        Directory.CreateDirectory(folder);
        CheckFolder(folder);
        group.Write(folder,index);
        foreach (var file in files.Where(f => f.Mine && f.Visible && f.Id > 0))
        {
            var link = new DriveLink(scope,target.Id,file.Id);
            string label = file.IsBackup ? $"{file.DisplayName} · {file.DateLabel}" : file.Name;
            string stem = Clean(label,92);
            string entry = Path.Combine(folder,stem+Extension);
            if (!Path.Exists(entry))
            {
                link.Write(folder,stem);
                continue;
            }
            if (link.Matches(root,entry)) continue;
            string id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                FormattableString.Invariant($"{scope}/{target.Id}/{file.Id}"))))[..10];
            link.Write(folder,$"{stem} · {id}");
        }
    }

    internal static DriveLink Read(string root, string path)
    {
        string folder = Path.GetDirectoryName(Path.GetFullPath(path)) ?? throw new InvalidDataException();
        if (!Path.IsPathFullyQualified(path) || !IsLink(path) || path.AsSpan(3).Contains(':') || !(folder.Equals(root,StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Path.GetDirectoryName(folder),root,StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException();
        CheckFolder(root);
        CheckFolder(folder);
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
        using var stream = File.OpenRead(path);
        if (stream.Length is < 1 or > 512) throw new InvalidDataException();
        return JsonSerializer.Deserialize<DriveLink>(stream) ?? throw new InvalidDataException();
    }
}
