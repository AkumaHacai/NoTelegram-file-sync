using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TfsDesktop;

internal sealed record ReleaseAsset(string Name, long Size, string? Digest);

internal sealed record AppRelease(Version Version, ReleaseAsset? Installer)
{
    internal Uri Page => new($"{Updates.Releases}/tag/v{Version}");
    // Latest accepts stable tags only. A preview has the same numeric assembly version.
    internal bool IsNewerThan(Version current, string display) => Version > current ||
        Version == current && display.StartsWith($"{current}-pre.",StringComparison.Ordinal);
    internal bool IsNewer => IsNewerThan(Updates.Current,Updates.DisplayVersion);
    internal bool ShouldOffer(string? skipped) => IsNewer && Version.ToString() != skipped;
}

internal static class Updates
{
    private const string Repo = "AkumaHacai/NoTelegram-file-sync";
    internal const string Releases = "https://github.com/" + Repo + "/releases";
    private const string Api = "https://api.github.com/repos/" + Repo + "/releases/latest";
    internal static readonly Version Current = new(typeof(Updates).Assembly.GetName().Version!.ToString(3));
    internal static readonly string DisplayVersion = typeof(Updates).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? Current.ToString();
    internal static readonly Architecture Platform = RuntimeInformation.ProcessArchitecture;

    private sealed record Release([property:JsonPropertyName("tag_name")] string? Tag, bool? Draft,
        bool? Prerelease, ReleaseAsset[]? Assets);

    internal static HttpClient CreateClient()
    {
        var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 1024 * 1024
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"NoTFS/{Current}");
        return client;
    }

    internal static async Task<AppRelease> Latest(HttpClient client, Architecture arch, CancellationToken token)
    {
        using var response = await client.GetAsync(Api,token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var data = JsonSerializer.Deserialize<Release>(
            await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false), JsonSerializerOptions.Web);
        if (data is not { Draft:false, Prerelease:false, Tag: { Length: > 1 and <= 24 } tag } ||
            !Version.TryParse(tag[1..],out var version) || version.Build < 0 || version.Revision != -1 ||
            tag != $"v{version}") throw new InvalidDataException();

        var name = $"NoTFS-{version}-win-{arch.ToString().ToLowerInvariant()}.msi";
        var matches = data.Assets?.Where(a=>a?.Name == name).ToArray();
        if (arch is not (Architecture.X64 or Architecture.Arm64) ||
            matches is not [{ Size: > 0 and <= 512 * 1024 * 1024, Digest: { Length:71 } digest } asset] ||
            !digest.StartsWith("sha256:",StringComparison.Ordinal) || !digest[7..].All(char.IsAsciiHexDigit))
            return new(version,null);
        return new(version,asset);
    }

    internal static string? Skipped(string path)
    {
        try { return new FileInfo(path) is { Exists:true, Length: <= 32 } ? File.ReadAllText(path).Trim() : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static void Skip(string path, Version version)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        CloudFolder.ReplaceFile(path,System.Text.Encoding.UTF8.GetBytes(version.ToString()));
    }

    // Only the release tag and the exact platform filename are used to form URLs.
    // The GitHub download endpoint redirects once to its asset storage.
    private static async Task<HttpResponseMessage> Fetch(HttpClient client, Uri uri, CancellationToken token)
    {
        var response = await client.GetAsync(uri,HttpCompletionOption.ResponseHeadersRead,token).ConfigureAwait(false);
        if (response.StatusCode is not (HttpStatusCode.Redirect or HttpStatusCode.TemporaryRedirect)) return response;
        var location = response.Headers.Location;
        response.Dispose();
        if (location is not { IsAbsoluteUri:true, Scheme:"https", IsDefaultPort:true, UserInfo:"" } ||
            location.Host is not ("release-assets.githubusercontent.com" or "objects.githubusercontent.com" or "github-releases.githubusercontent.com"))
            throw new InvalidDataException();
        return await client.GetAsync(location,HttpCompletionOption.ResponseHeadersRead,token).ConfigureAwait(false);
    }

    internal static async Task<FileStream> Download(HttpClient client, AppRelease release,
        IProgress<double> progress, CancellationToken token)
    {
        var asset = release.Installer ?? throw new InvalidDataException();
        if (!release.IsNewer || asset.Name != $"NoTFS-{release.Version}-win-{Platform.ToString().ToLowerInvariant()}.msi")
            throw new InvalidDataException();
        var url = new Uri($"{Releases}/download/v{release.Version}/{asset.Name}");
        using var response = await Fetch(client,url,token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.StatusCode != HttpStatusCode.OK ||
            response.Content.Headers.ContentLength is long length && length != asset.Size)
            throw new InvalidDataException();
        using var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var directory = Directory.CreateTempSubdirectory("NoTFS-");
        var path = Path.Combine(directory.FullName,asset.Name);
        FileStream? verified = null;
        try
        {
            await using (var output = new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None,81920,true))
            {
                var buffer = new byte[81920];
                int last = -1;
                int read;
                while ((read=await source.ReadAsync(buffer,token).ConfigureAwait(false)) > 0)
                {
                    if (output.Position + read > asset.Size) throw new InvalidDataException();
                    await output.WriteAsync(buffer.AsMemory(0,read),token).ConfigureAwait(false);
                    int percent = (int)(100 * output.Position / asset.Size);
                    if (percent != last) progress.Report(last = percent);
                }
            }
            if (OperatingSystem.IsWindows())
                File.WriteAllText(path+":Zone.Identifier","[ZoneTransfer]\r\nZoneId=3\r\n");
            // Hold the checked file read-only through the handoff to Windows Installer.
            verified = new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,81920,true);
            if (verified.Length != asset.Size || !Convert.ToHexString(await SHA256.HashDataAsync(verified,token)
                .ConfigureAwait(false)).Equals(asset.Digest![7..],StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException();
            token.ThrowIfCancellationRequested();
            return verified;
        }
        catch
        {
            verified?.Dispose();
            Discard(path);
            throw;
        }
    }

    internal static void Discard(string path)
    {
        try { File.Delete(path); Directory.Delete(Path.GetDirectoryName(path)!); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static ProcessStartInfo InstallCommand(FileStream verified) => new()
    {
        FileName = Path.Combine(Environment.SystemDirectory,"msiexec.exe"),
        WorkingDirectory = Environment.SystemDirectory,
        UseShellExecute = false,
        ArgumentList = { "/i", verified.Name, "/passive", "/norestart" }
    };
}
