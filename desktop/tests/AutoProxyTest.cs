using System.Text;
using System.Text.Json;
using TfsDesktop;

internal static class AutoProxyTest
{
    private static readonly ProxyProfile Windows=new("http","127.0.0.1",8888);
    private static readonly ProxyProfile Local=new("mtproto","127.0.0.1",1443,Secret:"DD"+new string('A',32));
    private static void Check(bool ok,string detail)
    {
        if(!ok) throw new Exception("Auto proxy: "+detail);
    }

    private static ProxyProfile Resolve(ProxyProfile source)=>source==ProxyProfile.SystemProxy?Windows:
        source==ProxyProfile.TgWs?Local:throw new Exception("unexpected proxy lookup");
    private static Task<long> Down(CancellationToken token)=>throw new HttpRequestException();
    private static Task<long> Offline(ProxyProfile p,CancellationToken cancel)=>throw new InvalidOperationException("fixture");
    private static Task<long> OnlyLocal(ProxyProfile p,CancellationToken cancel)=>p==Local?Task.FromResult(88L):Offline(p,cancel);

    internal static async Task Routes()
    {
        string Config(string host="127.0.0.1",int port=1443,string? secret=null)=>
            JsonSerializer.Serialize(new{host,port,secret=secret??new string('a',32),extra=new[]{"ignored"}});
        ProxyProfile Parse(string json)=>TgWsProfile.Parse(Encoding.UTF8.GetBytes(json));
        Check(Parse(Config())==Local && Parse(Config("0.0.0.0",4291))==Local with{Port=4291} &&
            Parse(Config("localhost"))==Local && Parse(Config("::1")).Server=="::1","loopback config");
        foreach(string value in new[]{"","[]","{}","null",new string(' ',65537),Config("proxy.example"),Config("127.1"),
            Config("192.0.2.1"),Config(port:0),Config(port:65536),Config(secret:"bad"),Config(secret:new string('x',32)),
            Config().Replace("1443","true"),Config().Replace("1443","1443,\"port\":1080")})
        {
            try { Parse(value); throw new Exception("Invalid flowseal profile accepted"); }
            catch(InvalidDataException ex) when(ex.Message==ProxyProfile.TgWsMissing) {}
        }
        foreach(var choice in new[]{ProxyProfile.Auto,ProxyProfile.TgWs})
        {
            Check(choice.Validate()==choice,"reference");
            try { choice.Wire(); throw new Exception("Reference sent as a proxy"); }
            catch(InvalidDataException) {}
            try { (choice with {Secret=Local.Secret}).Validate(); throw new Exception("Stored secret in reference"); }
            catch(InvalidDataException) {}
        }
        var site=new ConnectionFinder(_=>Task.FromResult(14L),_=>throw new Exception("unexpected lookup"),Offline);
        Check(await site.Find(default)==new ConnectionResult(null,14),"direct priority");
        var windows=new ConnectionFinder(Down,p=>p==ProxyProfile.SystemProxy?Windows:throw new InvalidDataException(),
            (_,_)=>Task.FromResult(77L));
        Check(await windows.Find(default)==new ConnectionResult(Windows,77),"Windows only");
        var fallback=new ConnectionFinder(Down,Resolve,OnlyLocal);
        Check(await fallback.Find(default)==new ConnectionResult(Local,88),"Windows not responding");
        var missing=new ConnectionFinder(Down,p=>p==ProxyProfile.TgWs?Local:throw new InvalidDataException(),OnlyLocal);
        Check((await missing.Find(default)).Route==Local,"no Windows proxy");
        var dead=new ConnectionFinder(Down,Resolve,Offline);
        try { await dead.Find(default); throw new Exception("no route reported as success"); }
        catch(TemporaryDriveException e) when(e.Message==ProxyProfile.NoRoute) {}
        bool stopped=false;
        var slow=new ConnectionFinder(Down,Resolve,async (p,t)=>
        {
            if(p==Local) return 20L;
            try { await Task.Delay(Timeout.Infinite,t); }
            finally { stopped=t.IsCancellationRequested; }
            return 500L;
        });
        Check((await slow.Find(default)).Route==Local && stopped,"cancel slower probe");
        using var cancel=new CancellationTokenSource();
        var pending=new ConnectionFinder(Down,Resolve,async (_,t)=>{await Task.Delay(Timeout.Infinite,t);return 1;});
        var probe=pending.Find(cancel.Token);
        cancel.Cancel();
        try { await probe; throw new Exception("cancelled selection returned a route"); }
        catch(OperationCanceledException) {}
        try { await site.Find(cancel.Token); throw new Exception("pre-cancelled selection"); }
        catch(OperationCanceledException) {}
        Console.WriteLine("Passed: local TG WS config, direct priority, Windows, proxy race, offline and cancellation.");
    }

#if WINDOWS
    internal static async Task Store(string dir)
    {
        var finder=new ConnectionFinder(Down,Resolve,OnlyLocal);
        var fresh=new ConnectionStore(dir,false){Fresh=true,Finder=finder};
        var existing=new ConnectionStore(dir,false){Finder=finder};
        var test=new ConnectionStore(dir,true);
        Check(await fresh.Load()==ProxyProfile.Auto && await existing.Load()==ProxyProfile.Direct,"default and legacy");
        await fresh.Save(ProxyProfile.Direct);
        Check(await fresh.Load()==ProxyProfile.Direct,"pinned direct on a fresh install");
        await existing.Save(ProxyProfile.Direct);
        Task<Session> Login(ProxyProfile? route)=>Task.FromResult(new Session(1,100));
        var (_,route)=await fresh.SignIn(await fresh.Load(),Login,()=>false,default);
        Check(route==Local && await existing.Load()==ProxyProfile.Auto && await test.Load()==ProxyProfile.Direct,"auto persists without endpoint");
        var changed=new ConnectionStore(dir,false){Finder=new(Down,Resolve,(p,_)=>p==Windows?Task.FromResult(22L):throw new InvalidOperationException())};
        using var written=new StringWriter();
        using var session=new DriveClient(new StringReader("{\"ok\":true}\n"),written);
        Check(await changed.Reconnect(session,Local,true)==Windows && written.ToString().Contains("8888") &&
            JsonDocument.Parse(written.ToString()).RootElement.GetProperty("verify").GetBoolean(),"re-evaluate on retry");
        var unavailable=new ConnectionStore(dir,false){Finder=new(Down,Resolve,Offline)};
        var before=written.ToString();
        try { await unavailable.Apply(ProxyProfile.Auto,session,Windows); throw new Exception("offline change"); }
        catch(TemporaryDriveException) {}
        Check(written.ToString()==before && await existing.Load()==ProxyProfile.Auto,"preserve session and preference");
        int direct=0;
        var websiteBlocked=await unavailable.SignIn(ProxyProfile.Auto,p=>
        {
            Check(p==null,"unexpected route after all probes failed");
            direct++;
            return Login(p);
        },()=>false,default);
        Check(direct==1 && websiteBlocked.Item2==null,"blocked website does not block the actual login");
        using var directLog=new StringWriter();
        using var directSession=new DriveClient(new StringReader("{\"ok\":true}\n"),directLog);
        Check(await unavailable.Reconnect(directSession,null,true)==null &&
            directLog.ToString().Contains("\"verify\":true"),"verify direct retry when website is blocked");
        await existing.Save(ProxyProfile.TgWs);
        Check(await existing.Load()==ProxyProfile.TgWs,"TG WS preference without credentials");
        await existing.Save(ProxyProfile.Direct);
        try { await existing.Reconnect(session,Windows,true); throw new Exception("lost automatic preference"); }
        catch(InvalidDataException) {}
        var webOnly=new ConnectionStore(dir,false){Finder=new(_=>Task.FromResult(10L),Resolve,OnlyLocal)};
        const string timedOut="{\"ok\":false,\"error\":\"offline\",\"transient\":true}\n";
        const string ok="{\"ok\":true}\n";
        using var fallbackLog=new StringWriter();
        using var live=new DriveClient(new StringReader(timedOut+ok),fallbackLog);
        Check(await webOnly.Apply(ProxyProfile.Auto,live,Windows)==Local &&
            fallbackLog.ToString().Contains("1443"),"live fallback from unreachable direct transport");
        using var rollbackLog=new StringWriter();
        using var failed=new DriveClient(new StringReader(timedOut+timedOut+ok),rollbackLog);
        try { await webOnly.Reconnect(failed,Windows,true); throw new Exception("unverified connection persisted"); }
        catch(TemporaryDriveException) {}
        var rollback=rollbackLog.ToString().Split('\n',StringSplitOptions.RemoveEmptyEntries);
        Check(rollback.Length==3 && rollback[^1].Contains("8888") && await webOnly.Load()==ProxyProfile.Auto,"restore previous route");
        var attempts=new List<ProxyProfile?>();
        Task<Session> FailDirect(ProxyProfile? p)
        {
            attempts.Add(p);
            if(p==null) throw new TemporaryDriveException("fixture");
            return Login(p);
        }
        var (_,retry)=await webOnly.SignIn(ProxyProfile.Auto,FailDirect,()=>false,default);
        Check(retry==Local && attempts.SequenceEqual([null,Local]),"website works, Telegram transport blocked");
        foreach(var choice in new[]{ProxyProfile.Auto,ProxyProfile.Direct})
        {
            attempts.Clear();
            try { await webOnly.SignIn(choice,FailDirect,()=>choice==ProxyProfile.Auto,default); throw new Exception("unsafe login repeat"); }
            catch(TemporaryDriveException) {}
            Check(attempts.SequenceEqual([null]),"no retries after prompt or in manual mode");
        }
        var pinned=new ConnectionStore(dir,false){Finder=new(_=>throw new Exception("manual website probe"),Resolve,Offline)};
        Check((await pinned.SignIn(Windows,Login,()=>false,default)).Item2==Windows,"manual route isolated");
        Console.WriteLine("Passed: new/legacy settings, automatic retry, no secret persistence, failed apply and sign-in safeguards.");
    }

    // Explicit, account-free network check. Never print endpoints, secrets or exception details.
    internal static async Task Live()
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(45));
        foreach(var source in new[]{ProxyProfile.Direct,ProxyProfile.SystemProxy,ProxyProfile.TgWs})
        {
            try
            {
                var route=source.Resolve();
                var ms=route==null?await ConnectionFinder.CheckWebsite(timeout.Token):await DriveClient.CheckProxyAsync(route,timeout.Token);
                Console.WriteLine($"{source.Mode} OK {ms} ms");
            }
            catch(Exception ex) when(ex is HttpRequestException or InvalidOperationException or InvalidDataException or OperationCanceledException)
            {
                Console.WriteLine($"{source.Mode} unavailable");
            }
        }
        var result=await ConnectionFinder.Local.Find(timeout.Token);
        Console.WriteLine($"Auto selected {result.Source} in {result.Milliseconds} ms (winning check).");
    }
#endif
}
