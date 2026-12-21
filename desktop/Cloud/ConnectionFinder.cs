using System.Diagnostics;
using System.Net;
using System.Net.Http;

namespace TfsDesktop;

internal sealed record ConnectionResult(ProxyProfile? Route,long Milliseconds)
{
    internal string Source=>Route?.Mode switch {null=>"direct","mtproto"=>"tgws",_=>"system"};
}

// Website reachability is only a direct-route hint. The login may still fail
// on MTProto, in which case we try the remaining routes before showing a QR.
internal sealed class ConnectionFinder(
    Func<CancellationToken,Task<long>> website,
    Func<ProxyProfile,ProxyProfile?> resolve,
    Func<ProxyProfile,CancellationToken,Task<long>> probe)
{
    internal static readonly ConnectionFinder Local=new(CheckWebsite,p=>p.Resolve(),DriveClient.CheckProxyAsync);

    internal static async Task<long> CheckWebsite(CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        using var http=new HttpClient(new SocketsHttpHandler
        {
            UseProxy=false,UseCookies=false,AllowAutoRedirect=false
        }) { Timeout=TimeSpan.FromSeconds(3) };
        using var request=new HttpRequestMessage(HttpMethod.Head,"https://telegram.org/");
        var started=Stopwatch.StartNew();
        using var reply=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,cancel).ConfigureAwait(false);
        if(reply.StatusCode!=HttpStatusCode.OK) throw new HttpRequestException();
        return started.ElapsedMilliseconds;
    }

    private async Task<ConnectionResult?> TryProxy(ProxyProfile source,ProxyProfile? exclude,CancellationToken cancel)
    {
        try
        {
            cancel.ThrowIfCancellationRequested();
            var route=resolve(source);
            if(route==null || route==exclude) return null;
            var ms=await probe(route,cancel).ConfigureAwait(false);
            return new(route,ms);
        }
        catch(Exception ex) when(ex is InvalidDataException or InvalidOperationException or IOException or
            OperationCanceledException or System.ComponentModel.Win32Exception) { return null; }
    }

    internal async Task<ConnectionResult> Find(CancellationToken cancel,bool skipDirect=false,ProxyProfile? exclude=null)
    {
        cancel.ThrowIfCancellationRequested();
        if(!skipDirect)
        {
            try
            {
                var ms=await website(cancel).ConfigureAwait(false);
                cancel.ThrowIfCancellationRequested();
                return new(null,ms);
            }
            catch(Exception ex) when(ex is HttpRequestException or IOException or OperationCanceledException)
            {
                cancel.ThrowIfCancellationRequested();
            }
        }

        // Test the configured routes concurrently. A listening local port alone
        // does not qualify. Only a response from Telegram via TDLib does.
        using var race=CancellationTokenSource.CreateLinkedTokenSource(cancel);
        race.CancelAfter(TimeSpan.FromSeconds(13));
        var pending=new List<Task<ConnectionResult?>>
        {
            TryProxy(ProxyProfile.SystemProxy,exclude,race.Token),
            TryProxy(ProxyProfile.TgWs,exclude,race.Token)
        };
        try
        {
            while(pending.Count>0)
            {
                var completed=await Task.WhenAny(pending).ConfigureAwait(false);
                pending.Remove(completed);
                cancel.ThrowIfCancellationRequested();
                if(await completed.ConfigureAwait(false) is {} result) return result;
            }
            throw new TemporaryDriveException(ProxyProfile.NoRoute);
        }
        finally
        {
            race.Cancel();
            await Task.WhenAll(pending).ConfigureAwait(false);
        }
    }
}
