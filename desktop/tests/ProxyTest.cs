using System.Text;
using System.Text.Json;
using TfsDesktop;

internal static class ProxyTest
{
    private static void Check(bool valid,string detail)
    {
        if(!valid) throw new Exception("Proxy: "+detail);
    }

    private static void Invalid(Action action,string expected=ProxyProfile.Invalid)
    {
        try { action(); throw new Exception("Invalid proxy accepted"); }
        catch(InvalidDataException ex) when(ex.Message==expected) {}
    }

    private static JsonElement[] Commands(StringWriter output)=>output.ToString().Split('\n',StringSplitOptions.RemoveEmptyEntries)
        .Select(line=>JsonSerializer.Deserialize<JsonElement>(line)).ToArray();

    internal static async Task Routes()
    {
        var socks=new ProxyProfile("socks5","proxy.example",1080,"demo","fixture-pass");
        Check(ProxyProfile.Direct.Resolve()==null && socks.Resolve()==socks,"direct and explicit routes");
        Check(!socks.ToString().Contains("fixture") && !socks.ToString().Contains("demo"),"diagnostics");
        Invalid(()=>ProxyProfile.Direct.Wire());
        Invalid(()=>ProxyProfile.SystemProxy.Wire());
        foreach(var bad in new[]{socks with{Server="http://proxy.example"},socks with{Username=""},socks with{Port=0},
            socks with{Port=65536},socks with{Mode="system"},socks with{Mode="unknown"},socks with{Secret="unexpected"},
            socks with{Server="127.1"},socks with{Server="01.2.3.4"},socks with{Server="999.0.0.1"},
            socks with{Server="demo:fixture-pass@proxy.example"},socks with{Username=new string('ü',128)},
            socks with{Password="line\nbreak"},socks with{Mode="http",Username="a:b"},socks with{Server="[::1]:8080"}})
            Invalid(()=>bad.Validate());
        Check((socks with{Server="[::1]"}).Validate().Server=="::1","IPv6");
        Check((socks with{Server="Exämple.org"}).Validate().Server=="xn--exmple-cua.org","IDN");
        Check(ProxyProfile.ParseWindows("127.0.0.1:8080")==new ProxyProfile("http","127.0.0.1",8080),"Windows default");
        Check(ProxyProfile.ParseWindows("http=a:8080; https=b:3128; socks=c:1080")==new ProxyProfile("http","b",3128),"HTTPS preference");
        Check(ProxyProfile.ParseWindows("socks=[::1]:1080")==new ProxyProfile("socks5","::1",1080),"Windows IPv6");
        Check(ProxyProfile.ParseWindows("socks5://proxy.example:1080")==new ProxyProfile("socks5","proxy.example",1080),"explicit SOCKS5");
        foreach(var bad in new[]{null,"","https://proxy:777","ftp=host:21","http://user:pass@host:80","::1:80","host:0","host:80/path","proxy.pac"})
            Invalid(()=>ProxyProfile.ParseWindows(bad),ProxyProfile.SystemMissing);
        var mt=new ProxyProfile("mtproto","mt.example",443,Secret:new string('A',32));
        Check(ProxyProfile.FromLink("tg://proxy?port=443&server=mt.example&secret="+mt.Secret)==mt,"tg MTProto");
        Check(ProxyProfile.FromLink("https://t.me/socks?server=proxy.example&port=1080&user=demo&pass=fixture%2Dpass")==socks,"Telegram SOCKS");
        Check(ProxyProfile.FromLink("t.me/socks?server=%5B%3A%3A1%5D&port=5000&user=t&pass=%26%3D%2B").Password=="&=+","link decoding");
        foreach(byte[] secret in new byte[][]{new byte[16],[0xdd,..new byte[16]],[0xee,..new byte[16],..Encoding.ASCII.GetBytes("example.org")]})
        {
            secret[1]=255;
            string encoded=Convert.ToBase64String(secret);
            foreach(string item in new[]{encoded,encoded.Replace('+','-').Replace('/','_').TrimEnd('='),Convert.ToHexString(secret).ToLowerInvariant()})
                Check((mt with{Secret=item}).Validate().Secret==Convert.ToHexString(secret),"MTProto encoding");
        }
        foreach(var bad in new[]{"","ee","xyz",new string('F',34),"ee"+new string('F',398),"password\n"})
            Invalid(()=>(mt with{Secret=bad}).Validate());
        foreach(var prefix in new[]{"https://example.org/proxy","https://t.me@other.example/proxy","https://t.me/../proxy","tg://socks",
            "https://t.me/proxy?port=80&other=x","file:///proxy"})
            Invalid(()=>ProxyProfile.FromLink(prefix+"?server=mt.example&port=443&secret="+mt.Secret),ProxyProfile.BadLink);
        foreach(var suffix in new[]{"&port=99","&server=x","&foo=x","&pass=x","&user=x&pass=%ZZ","#other","&secret=x","&user=test%0A"})
            Invalid(()=>ProxyProfile.FromLink("tg://socks?server=localhost&port=1080"+suffix),ProxyProfile.BadLink);

        using var output=new StringWriter();
        using var client=new DriveClient(new StringReader("""
            {"ok":true,"account":42,"limit":1000}
            {"ok":true}
            {"ok":true}
            """),output);
        await client.LoginAsync(_=>throw new Exception(),()=>throw new Exception(),socks);
        await client.ChangeProxyAsync(mt);
        await client.ChangeProxyAsync(null);
        var commands=Commands(output);
        Check(commands.Length==3 && commands[0].GetProperty("op").GetString()=="login" &&
            commands[0].GetProperty("proxy").GetProperty("kind").GetString()=="socks5" &&
            commands[0].GetProperty("proxy").GetProperty("password").GetString()==socks.Password &&
            commands[1].GetProperty("op").GetString()=="setproxy" &&
            commands[1].GetProperty("proxy").GetProperty("secret").GetString()==mt.Secret &&
            commands[2].GetProperty("proxy").ValueKind==JsonValueKind.Null,"wire protocol");
        try { await DriveClient.CheckProxyAsync(socks,new CancellationToken(true)); throw new Exception("Started a cancelled test"); }
        catch(OperationCanceledException) {}
        Console.WriteLine("Proxy routes, links and desktop protocol OK.");
    }

#if WINDOWS
    // Opt in with an adjacent tfs.exe and the verified TDLib bundle. The only
    // server is a local listener. It never authenticates or forwards traffic.
    internal static async Task Loopback()
    {
        foreach(string mode in new[]{"http","socks5","mtproto"})
        {
            using var server=new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback,0);
            server.Start(1);
            var port=((System.Net.IPEndPoint)server.LocalEndpoint).Port;
            var route=new ProxyProfile(mode,"127.0.0.1",port,Secret:mode=="mtproto"?new string('A',32):"");
            using var cancel=new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var test=DriveClient.CheckProxyAsync(route,cancel.Token);
            try
            {
                using var socket=await server.AcceptTcpClientAsync(cancel.Token);
                var header=new byte[mode=="http"?8:2];
                await socket.GetStream().ReadExactlyAsync(header,cancel.Token);
                if(mode=="http") Check(header.AsSpan().SequenceEqual("CONNECT "u8),"HTTP CONNECT");
                if(mode=="socks5") Check(header[0]==5 && header[1]>0,"SOCKS5 greeting");
                Check(!test.IsCompleted,"a local accept must not count as a successful Telegram check");
                cancel.Cancel();
            }
            finally
            {
                cancel.Cancel();
                try { await test; throw new Exception("Probe reported a false success"); }
                catch(OperationCanceledException) when(cancel.IsCancellationRequested) {}
            }
            Console.WriteLine($"Passed: {mode} reached the local listener and the isolated check cancelled.");
        }
    }

    internal static async Task Store(string dir)
    {
        var path=Path.Combine(dir,"connection-production.dpapi");
        var testPath=Path.Combine(dir,"connection-test.dpapi");
        var store=new ConnectionStore(dir,false);
        var other=new ConnectionStore(dir,true);
        var original=new ProxyProfile("socks5","proxy.example",1080,"demo","fixture-secret-not-for-storage");
        var empty=new ConnectionStore(Path.Combine(dir,"new-profile"),false);
        await empty.Save(ProxyProfile.Direct);
        Check(await empty.Load()==ProxyProfile.Direct,"fresh profile");
        Check(await store.Load()==ProxyProfile.Direct,"default");
        Check(await store.Apply(original,null,null)==original && await store.Load()==original,"round trip");
        var bytes=await File.ReadAllBytesAsync(path);
        Check(!Encoding.UTF8.GetString(bytes).Contains(original.Password) && !Encoding.Unicode.GetString(bytes).Contains(original.Password),"plaintext on disk");
        Check(await other.Load()==ProxyProfile.Direct,"test network isolation");
        File.Copy(path,testPath);
        try { await other.Load(); throw new Exception("Mixed networks"); }
        catch(InvalidDataException ex) when(ex.Message==ProxyProfile.InvalidStore) {}
        await other.Save(ProxyProfile.SystemProxy);
        Check(await other.Load()==ProxyProfile.SystemProxy,"persist the choice only");
        var replacement=new ProxyProfile("http","127.0.0.1",3128);
        const string fail="{\"ok\":false,\"error\":\"refused\"}\n";
        const string ok="{\"ok\":true}\n";
        foreach(bool storageError in new[]{false,true})
        {
            using var log=new StringWriter();
            using var client=new DriveClient(new StringReader((storageError?ok:fail)+ok),log);
            using(var pin=storageError?File.Open(path,FileMode.Open,FileAccess.Read,FileShare.Read):null)
            {
                try { await store.Apply(replacement,client,original); throw new Exception("Applied failed change"); }
                catch(InvalidOperationException ex) when(ex.Message==ProxyProfile.ApplyFailed) {}
            }
            var commands=Commands(log);
            Check(commands.Length==2 && commands[0].GetProperty("proxy").GetProperty("port").GetInt32()==3128 &&
                commands[1].GetProperty("proxy").GetProperty("port").GetInt32()==1080 && await store.Load()==original,"route rollback");
        }
        using(var client=new DriveClient(new StringReader(fail+fail),new StringWriter()))
        {
            try { await store.Apply(replacement,client,original); throw new Exception("Missing rollback warning"); }
            catch(InvalidOperationException ex) when(ex.Message==ProxyProfile.RestoreFailed) {}
        }
        await File.WriteAllBytesAsync(path,[1,2,3]);
        try { await store.Load(); throw new Exception("Corrupt settings silently chose direct"); }
        catch(InvalidDataException ex) when(ex.Message==ProxyProfile.InvalidStore) {}
        await store.Save(ProxyProfile.Direct);
        Check(!File.Exists(path) && await store.Load()==ProxyProfile.Direct && await other.Load()==ProxyProfile.SystemProxy,"forget only selected network");
        Directory.CreateDirectory(path);
        try { await store.Load(); throw new Exception("Unavailable proxy settings silently chose direct"); }
        catch(InvalidDataException ex) when(ex.Message==ProxyProfile.InvalidStore) {}
        finally { Directory.Delete(path); }
        await other.Save(ProxyProfile.Direct);
        Console.WriteLine("Proxy DPAPI isolation and session rollback OK.");
    }
#endif
}
