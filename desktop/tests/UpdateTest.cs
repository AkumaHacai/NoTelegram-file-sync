using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using TfsDesktop;

internal static class UpdateTest
{
    private sealed class Fake(params HttpResponseMessage[] replies) : HttpMessageHandler
    {
        internal readonly List<Uri> Requests=[];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (request.Method!=HttpMethod.Get || request.Headers.Authorization!=null ||
                request.Headers.ProxyAuthorization!=null || request.Headers.Contains("Cookie")) throw new Exception("Unexpected GitHub request");
            Requests.Add(request.RequestUri!);
            return Task.FromResult(replies[Requests.Count-1]);
        }
    }

    internal static async Task Run()
    {
        static void Check(bool value)
        {
            if (!value) throw new Exception("Update contract failed");
        }
        Check(Updates.DisplayVersion.StartsWith(Updates.Current.ToString(),StringComparison.Ordinal)
            && !Updates.DisplayVersion.Contains('+'));
        var current=new Version(0,7,6);
        var version=new Version(Updates.Current.Major+1,0,0);
        byte[] bytes="offline test file"u8.ToArray();
        string hash="sha256:"+Convert.ToHexStringLower(SHA256.HashData(bytes));
        ReleaseAsset Asset(string arch) => new($"NoTFS-{version}-win-{arch}.msi",bytes.Length,hash);
        async Task<AppRelease> Read(string tag, Architecture arch, ReleaseAsset[] assets, bool preview=false, bool draft=false)
        {
            var body=JsonSerializer.Serialize(new{tag_name=tag, prerelease=preview, draft, assets}, JsonSerializerOptions.Web);
            var fake=new Fake(new HttpResponseMessage { Content=new StringContent(body) });
            using var client=new HttpClient(fake);
            var release=await Updates.Latest(client,arch,default);
            Check(fake.Requests.Single().AbsoluteUri=="https://api.github.com/repos/AkumaHacai/NoTelegram-file-sync/releases/latest");
            return release;
        }
        var x64=Asset("x64");
        var arm=Asset("arm64");
        // Background and manual checks must proceed independently of Telegram.
        // Canceling the connection editor must not cancel an installer download.
        var originalProxy=HttpClient.DefaultProxy;
        using var edit=new CancellationTokenSource();
        var finder=new ConnectionFinder(async token=>{await Task.Delay(Timeout.Infinite,token);return 1;},
            _=>throw new Exception("Unexpected proxy lookup"),(_,_)=>throw new Exception());
        var detecting=finder.Find(edit.Token);
        var release=await Read($"v{version}",Updates.Platform,[arm,x64]);
        Check(!detecting.IsCompleted && release.ShouldOffer(null));
        edit.Cancel();
        try { await detecting; throw new Exception("Connection editor ignored cancellation"); }
        catch(OperationCanceledException) {}
        Check(ReferenceEquals(originalProxy,HttpClient.DefaultProxy));
        Check(await Read($"v{version}",Updates.Platform,[arm,x64])==release);
        Check(release.Installer==(Updates.Platform==Architecture.Arm64?arm:x64));
        Check((await Read($"v{version}",Architecture.Arm64,[x64,arm])).Installer==arm);
        Check((await Read($"v{version}",Architecture.X64,[arm])).Installer==null);
        Check((await Read($"v{version}",Architecture.X64,[x64,x64])).Installer==null);
        Check((await Read($"v{version}",Architecture.X64,[x64 with {Digest=null}])).Installer==null);
        Check((await Read($"v{version}",Architecture.X64,[x64 with {Size=long.MaxValue}])).Installer==null);
        var sameAsset=new ReleaseAsset($"NoTFS-{Updates.Current}-win-{Updates.Platform.ToString().ToLowerInvariant()}.msi",bytes.Length,hash);
        var stable=await Read($"v{Updates.Current}",Updates.Platform,[sameAsset]);
        bool fromPreview=Updates.DisplayVersion.StartsWith($"{Updates.Current}-pre.",StringComparison.Ordinal);
        Check(stable.ShouldOffer(null)==fromPreview);
        Check(!stable.ShouldOffer(Updates.Current.ToString()));
        var equalVersion=new Fake(new HttpResponseMessage {Content=new ByteArrayContent(bytes)});
        using(var equalClient=new HttpClient(equalVersion))
        {
            try
            {
                string verified;
                using(var file=await Updates.Download(equalClient,stable,new Progress<double>(),default))
                    verified=file.Name;
                Updates.Discard(verified);
                Check(fromPreview && equalVersion.Requests.Count==1);
            }
            catch(InvalidDataException) when(!fromPreview) { Check(equalVersion.Requests.Count==0); }
        }
        var final=new AppRelease(current,null);
        Check(final.IsNewerThan(current,"0.7.6-pre.1"));
        Check(final.IsNewerThan(current,"0.7.6-pre.2"));
        Check(final.IsNewerThan(current,"0.7.6-pre.3"));
        Check(final.IsNewerThan(current,"0.7.6-pre.4"));
        Check(!final.IsNewerThan(current,"0.7.6"));
        Check(!final.IsNewerThan(current,"0.7.5-pre.1"));
        Check(!new AppRelease(new(0,7,5),null).IsNewerThan(current,"0.7.6-pre.1"));
        var folder=Directory.CreateTempSubdirectory("NoTFS-Skip-");
        var skip=Path.Combine(folder.FullName,"skip.txt");
        Check(release.ShouldOffer(Updates.Skipped(skip)));
        Updates.Skip(skip,Updates.Current);
        Check(!stable.ShouldOffer(Updates.Skipped(skip)));
        Updates.Skip(skip,version);
        Check(!release.ShouldOffer(Updates.Skipped(skip)));
        Check(new AppRelease(new(version.Major,0,1),null).ShouldOffer(Updates.Skipped(skip)));
        File.Delete(skip);
        folder.Delete();
        foreach (var tag in new[]{"v0.3.1-beta","v0.3.1-pre.1","v0.3.1/other","v0.3","v00.3.4","0.3.2","draft","preview"})
        {
            try
            {
                await Read(tag is "draft" or "preview"?"v0.4.0":tag,Architecture.X64,[],tag=="preview",tag=="draft");
                throw new Exception("Untrusted release tag accepted");
            }
            catch(InvalidDataException) {}
        }
        using (var offline=new HttpClient(new Fake(new HttpResponseMessage(HttpStatusCode.NotFound))))
        {
            try { await Updates.Latest(offline,Updates.Platform,default); throw new Exception("Private repository accepted"); }
            catch(HttpRequestException e) when (e.StatusCode==HttpStatusCode.NotFound) {}
        }
        static HttpResponseMessage Redirect(string url) => new(HttpStatusCode.Redirect){ Headers={ Location=new Uri(url) } };
        var success=new Fake(Redirect("https://release-assets.githubusercontent.com/download"),
            new HttpResponseMessage { Content=new ByteArrayContent(bytes) });
        using var http=new HttpClient(success);
        var progress=new Progress<double>();
        string path;
        using (var file=await Updates.Download(http,release,progress,default))
        {
            path=file.Name;
            if (OperatingSystem.IsWindows()) Check(File.ReadAllText(path+":Zone.Identifier").Contains("ZoneId=3"));
            Check(success.Requests.First().AbsoluteUri==$"{Updates.Releases}/download/v{version}/{release.Installer!.Name}");
            var start=Updates.InstallCommand(file);
            Check(!start.UseShellExecute && Path.GetFileName(start.FileName)=="msiexec.exe" &&
                start.ArgumentList.SequenceEqual(["/i",path,"/passive","/norestart"]));
        }
        Updates.Discard(path);
        Check(!File.Exists(path));
        foreach (var bad in new[]{Redirect("https://release-assets.githubusercontent.com.invalid/f"),
            Redirect("http://release-assets.githubusercontent.com/f"),
            new HttpResponseMessage {Content=new ByteArrayContent(new byte[bytes.Length])},
            new HttpResponseMessage {Content=new ByteArrayContent(bytes[..^1])}})
        {
            using var client=new HttpClient(new Fake(bad));
            try { using var file=await Updates.Download(client,release,progress,default); throw new Exception("Invalid update accepted"); }
            catch(InvalidDataException) {}
        }
        using var cancelled=new CancellationTokenSource();
        cancelled.Cancel();
        try { using var file=await Updates.Download(http,release,progress,cancelled.Token); throw new Exception("Cancel ignored"); }
        catch(OperationCanceledException) {}
        Console.WriteLine("Passed: stable updates during proxy discovery, skip, platform, private repository, redirect, digest, independent cancellation and MSI command.");
    }
}
