using System.Globalization;
using System.Net;
using System.Text;
#if WINDOWS
using Microsoft.Win32;
#endif

namespace TfsDesktop;

// Persist a choice, not a resolved Windows endpoint. Re-read the user's manual
// proxy at each connection. A missing proxy must never silently select direct.
internal sealed record ProxyProfile(string Mode,string Server="",int Port=0,string Username="",string Password="",string Secret="")
{
    internal const string Invalid="Проверьте тип прокси, адрес, порт и данные доступа.";
    internal const string SystemMissing="В Windows нет подходящего ручного прокси. Укажите адрес вручную или выберите прямое подключение.";
    internal const string InvalidStore="Не удалось прочитать подключение. Выберите способ подключения и сохраните его заново.";
    internal const string Unavailable="Не удалось связаться с Telegram через прокси.";
    internal const string BadLink="Скопируйте ссылку Telegram на SOCKS5 или MTProto и повторите попытку.";
    internal const string ApplyFailed="Не удалось применить настройки подключения Telegram.";
    internal const string RestoreFailed="Не удалось восстановить подключение. Перезапустите NoTFS и проверьте настройки прокси.";
    internal static readonly ProxyProfile Direct=new("direct");
    internal static readonly ProxyProfile SystemProxy=new("system");
    internal static readonly string[] Modes=["direct","system","socks5","http","mtproto"];

    public override string ToString()=>Mode;

    private static string Host(string value)
    {
        if(string.IsNullOrEmpty(value) || value.Length>255 || value.Any(c=>char.IsWhiteSpace(c) || char.IsControl(c)))
            throw new InvalidDataException(Invalid);
        if(value.StartsWith('[') && value.EndsWith(']') && value.Contains(':')) value=value[1..^1];
        // IPAddress.TryParse also accepts "[::1]:8080" and discards the port.
        if(value.IndexOfAny(['%','[',']'])>=0) throw new InvalidDataException(Invalid);
        if(IPAddress.TryParse(value,out var ip))
        {
            if(!value.Contains(':') && ip.ToString()!=value) throw new InvalidDataException(Invalid);
            return ip.ToString();
        }
        try { value=new IdnMapping{UseStd3AsciiRules=true}.GetAscii(value); }
        catch(ArgumentException) { throw new InvalidDataException(Invalid); }
        if(value.Length>253 || value.All(c=>char.IsAsciiDigit(c) || c=='.') ||
           value.Split('.').Any(part=>part.Length is 0 or >63 || part[0]=='-' || part[^1]=='-' ||
            part.Any(c=>!char.IsAsciiLetterOrDigit(c) && c!='-'))) throw new InvalidDataException(Invalid);
        return value.ToLowerInvariant();
    }

    private static string NormalizeSecret(string value)
    {
        // The bundled TDLib accepts 16 secret bytes, a type marker and up to 182 domain bytes.
        if(value.Length is <22 or >398) throw new InvalidDataException(Invalid);
        bool Hex(string s)=>s.All(char.IsAsciiHexDigit) && (s.Length==32 ||
            s.Length==34 && s.StartsWith("dd",StringComparison.OrdinalIgnoreCase) ||
            s.Length is >=36 and <=398 && s.Length%2==0 && s.StartsWith("ee",StringComparison.OrdinalIgnoreCase));
        if(Hex(value)) return value.ToUpperInvariant();
        if(!value.All(c=>char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '+' or '/' or '=')) throw new InvalidDataException(Invalid);
        // Telegram links can use standard or URL-safe Base64 instead of hexadecimal.
        var base64=value.Replace('-','+').Replace('_','/');
        Span<byte> bytes=stackalloc byte[199];
        try
        {
            if(Convert.TryFromBase64String(base64.PadRight((base64.Length+3)/4*4,'='),bytes,out int length))
            {
                var hex=Convert.ToHexString(bytes[..length]);
                if(Hex(hex)) return hex;
            }
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes); }
        throw new InvalidDataException(Invalid);
    }

    internal ProxyProfile Validate()
    {
        if(this==Direct || this==SystemProxy) return this;
        if(Mode is not ("socks5" or "http" or "mtproto") || Port is <1 or >65535 ||
            Username==null || Password==null || Secret==null) throw new InvalidDataException(Invalid);
        var host=Host(Server);
        if(Mode=="mtproto")
        {
            if(Username!="" || Password!="") throw new InvalidDataException(Invalid);
            return this with {Server=host,Secret=NormalizeSecret(Secret)};
        }
        static bool Credential(string s)=>!s.Any(char.IsControl) && Encoding.UTF8.GetByteCount(s)<=255;
        if(!Credential(Username) || !Credential(Password) || Secret!="" || Username=="" && Password!="" ||
            Mode=="http" && Username.Contains(':')) throw new InvalidDataException(Invalid);
        return this with {Server=host};
    }

    // Import fills a form only. Do not follow a link, auto-apply it or include it in diagnostics.
    internal static ProxyProfile FromLink(string text)
    {
        if(string.IsNullOrWhiteSpace(text) || text.Length>4096) throw new InvalidDataException(BadLink);
        text=text.Trim();
        int separator=text.IndexOf('?');
        if(separator<1 || text.Contains('#') || text.Any(char.IsControl)) throw new InvalidDataException(BadLink);
        string mode=text[..separator].ToLowerInvariant() switch
        {
            "https://t.me/proxy" or "tg://proxy" or "t.me/proxy"=>"mtproto",
            "https://t.me/socks" or "tg://socks" or "t.me/socks"=>"socks5",
            _=>throw new InvalidDataException(BadLink)
        };
        var fields=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var part in text[(separator+1)..].Split('&'))
        {
            int equal=part.IndexOf('=');
            if(equal<1) throw new InvalidDataException(BadLink);
            var name=part[..equal];
            var encoded=part[(equal+1)..];
            for(int i=0;i<encoded.Length;i++)
                if(encoded[i]=='%' && !Uri.IsHexEncoding(encoded,i)) throw new InvalidDataException(BadLink);
            if(name is not ("server" or "port") && !(mode=="mtproto"?name=="secret":name is "user" or "pass") ||
                !fields.TryAdd(name,Uri.UnescapeDataString(encoded))) throw new InvalidDataException(BadLink);
        }
        if(!fields.TryGetValue("server",out var server) ||
            !int.TryParse(fields.GetValueOrDefault("port"),NumberStyles.None,CultureInfo.InvariantCulture,out int port))
            throw new InvalidDataException(BadLink);
        try
        {
            return new ProxyProfile(mode,server,port,fields.GetValueOrDefault("user",""),
                fields.GetValueOrDefault("pass",""),fields.GetValueOrDefault("secret","")).Validate();
        }
        catch(InvalidDataException){throw new InvalidDataException(BadLink);}
    }

    internal static ProxyProfile ParseWindows(string? endpoints)
    {
        if(string.IsNullOrWhiteSpace(endpoints) || endpoints.Length>4096) throw new InvalidDataException(SystemMissing);
        var parts=endpoints.Split(';',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries);
        foreach(var prefix in new[]{"https=","http=","socks=",""})
        {
            var match=parts.FirstOrDefault(x=>prefix==""?!x.Contains('='):x.StartsWith(prefix,StringComparison.OrdinalIgnoreCase));
            if(match==null) continue;
            var endpoint=match[prefix.Length..].Trim();
            var mode=prefix=="socks="?"socks5":"http";
            if(endpoint.StartsWith("socks5://",StringComparison.OrdinalIgnoreCase)){mode="socks5";endpoint=endpoint[9..];}
            else if(endpoint.StartsWith("http://",StringComparison.OrdinalIgnoreCase)){mode="http";endpoint=endpoint[7..];}
            var sep=endpoint.LastIndexOf(':');
            if(sep<1 || endpoint.AsSpan(0,sep).Contains(':') && !endpoint.StartsWith('[') ||
                !int.TryParse(endpoint.AsSpan(sep+1),NumberStyles.None,CultureInfo.InvariantCulture,out var port))
                throw new InvalidDataException(SystemMissing);
            try{return new ProxyProfile(mode,endpoint[..sep],port).Validate();}
            catch(InvalidDataException){throw new InvalidDataException(SystemMissing);}
        }
        throw new InvalidDataException(SystemMissing);
    }

    internal ProxyProfile? Resolve()
    {
        var p=Validate();
        if(p==Direct) return null;
        if(p!=SystemProxy) return p;
#if WINDOWS
        try
        {
            using var config=Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings");
            if(config?.GetValue("ProxyEnable") is 1) return ParseWindows(config.GetValue("ProxyServer") as string);
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) {}
#endif
        throw new InvalidDataException(SystemMissing);
    }

    internal object Wire()
    {
        var route=Validate();
        if(route.Mode is "direct" or "system") throw new InvalidDataException(Invalid);
        return new {kind=route.Mode,server=route.Server,port=route.Port,
            username=route.Username,password=route.Password,secret=route.Secret};
    }
}

#if WINDOWS
internal sealed class ConnectionStore(string directory,bool test)
{
    private readonly WorkJournal<ProxyProfile> journal=new(directory,test?"test":"production","connection");
    internal async Task<ProxyProfile> Load()
    {
        try
        {
            var records=await journal.Read();
            return records.Length==0?ProxyProfile.Direct:records.Single().Validate();
        }
        catch {throw new InvalidDataException(ProxyProfile.InvalidStore);}
    }
    internal Task Save(ProxyProfile selected)=>journal.Save(selected==ProxyProfile.Direct?[]:[selected.Validate()]);

    // Reconnect only the route approved in Settings. Losing the protected
    // preference during a session must never turn a retry into direct traffic.
    internal async Task<ProxyProfile?> Reconnect(DriveClient session,ProxyProfile? active)
    {
        var selected=await Load();
        if(selected==ProxyProfile.Direct)
        {
            if(active!=null) throw new InvalidDataException(ProxyProfile.InvalidStore);
            return null;
        }
        var route=selected.Resolve()??throw new InvalidDataException(ProxyProfile.SystemMissing);
        if(active==null || selected!=ProxyProfile.SystemProxy && route!=active)
            throw new InvalidDataException(ProxyProfile.InvalidStore);
        try { await session.ChangeProxyAsync(route); }
        catch(InvalidOperationException ex) when(ex is not (TemporaryDriveException or RejectedDriveException))
        {
            throw new InvalidOperationException(ProxyProfile.RestoreFailed);
        }
        return route;
    }

    // Keep the current session and the next login in sync. A rejected route or a
    // failed local write restores the exact active endpoint, even in Windows mode.
    internal async Task<ProxyProfile?> Apply(ProxyProfile choice,DriveClient? session,ProxyProfile? previous)
    {
        var selected=choice.Validate();
        var route=selected.Resolve();
        // A failed reconnect can leave TDLib offline while the last selected
        // profile still matches. Explicit Apply must restore that route too.
        bool switchNow=session!=null;
        try
        {
            if(switchNow) await session!.ChangeProxyAsync(route);
            await Save(selected);
            return route;
        }
        catch
        {
            if(switchNow)
            {
                try { await session!.ChangeProxyAsync(previous); }
                catch { throw new InvalidOperationException(ProxyProfile.RestoreFailed); }
            }
            throw new InvalidOperationException(ProxyProfile.ApplyFailed);
        }
    }
}
#endif
