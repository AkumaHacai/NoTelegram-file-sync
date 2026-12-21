using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace TfsDesktop;

// Read the same local settings used by Flowseal's tray app to build its link.
// Never follow an address from config.json to a remote host.
internal static class TgWsProfile
{
    private const int MaxBytes=64*1024;

    internal static ProxyProfile Parse(ReadOnlyMemory<byte> data)
    {
        try
        {
            if(data.Length is 0 or >MaxBytes) throw new InvalidDataException(ProxyProfile.TgWsMissing);
            using var json=JsonDocument.Parse(data,new JsonDocumentOptions{MaxDepth=12,AllowDuplicateProperties=false});
            var config=json.RootElement;
            string address=config.GetProperty("host").GetString() switch
            {
                "127.0.0.1" or "0.0.0.0" or "localhost"=>"127.0.0.1",
                "::1" or "::"=>"::1",
                _=>throw new InvalidDataException(ProxyProfile.TgWsMissing)
            };
            if(!config.GetProperty("port").TryGetInt32(out int port) || port is <1 or >65535 ||
                config.GetProperty("secret").GetString() is not {Length:32} secret ||
                !secret.All(char.IsAsciiHexDigit)) throw new InvalidDataException(ProxyProfile.TgWsMissing);
            return new ProxyProfile("mtproto",address,port,Secret:"DD"+secret.ToUpperInvariant());
        }
        catch(Exception ex) when(ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            throw new InvalidDataException(ProxyProfile.TgWsMissing);
        }
    }

    private static string? PortableDirectory()
    {
#if WINDOWS
        var processes=Process.GetProcessesByName("TgWsProxy_windows");
        try
        {
            using var current=Process.GetCurrentProcess();
            foreach(var process in processes)
            {
                try
                {
                    if(process.SessionId!=current.SessionId || process.MainModule?.FileName is not {} exe ||
                        Path.GetDirectoryName(exe) is not {} dir || !Path.IsPathFullyQualified(dir) ||
                        dir.StartsWith(@"\\",StringComparison.Ordinal) || new DriveInfo(dir).DriveType==DriveType.Network) continue;
                    var portable=Path.Combine(dir,"TgWsProxy_data");
                    if(Directory.Exists(portable)) return portable;
                }
                catch(Exception ex) when(ex is InvalidOperationException or System.ComponentModel.Win32Exception or
                    IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) {}
            }
        }
        finally { foreach(var process in processes) process.Dispose(); }
#endif
        return null;
    }

    internal static ProxyProfile Read()
    {
        try
        {
            string root=Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var folder=PortableDirectory() ?? Path.Combine(root,"TgWsProxy");
            var path=Path.Combine(folder,"config.json");
            if(!Path.IsPathFullyQualified(folder) || folder.StartsWith(@"\\",StringComparison.Ordinal) ||
                new DriveInfo(folder).DriveType==DriveType.Network ||
                File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint) ||
                File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException(ProxyProfile.TgWsMissing);
            using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
            if(file.Length is <=0 or >MaxBytes) throw new InvalidDataException(ProxyProfile.TgWsMissing);
            var bytes=new byte[file.Length];
            try { file.ReadExactly(bytes); return Parse(bytes); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or
            InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException or ArgumentException)
        {
            throw new InvalidDataException(ProxyProfile.TgWsMissing);
        }
    }
}
