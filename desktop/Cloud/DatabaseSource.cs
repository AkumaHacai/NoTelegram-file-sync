using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace TfsDesktop;

internal sealed record DatabaseSource(string Tool,string Name,string Endpoint,string User,string? Defaults,string Digest)
{
    internal const string Invalid="Проверьте программу экспорта, имя базы и параметры локального сервера.";
    internal const string Failed="Экспорт базы не завершён. Проверьте подключение, права и свободное место.";
    internal static readonly string[] Tools=["pg_dump.exe","mysqldump.exe","mariadb-dump.exe","sqlcmd.exe"];
    internal int Engine=>Array.FindIndex(Tools,t=>t.Equals(Path.GetFileName(Tool),StringComparison.OrdinalIgnoreCase));
    internal string Label=>Name+" ("+new[]{"PostgreSQL","MySQL","MariaDB","SQL Server"}[Engine]+" "+Endpoint+")";
    private static bool Identifier(string text)=>Regex.IsMatch(text,@"\A[\p{L}\p{N}_][\p{L}\p{N}_-]{0,127}\z");
    private static bool LocalFile(string file)=>Path.IsPathFullyQualified(file) && char.IsAsciiLetter(file[0]) &&
        file[1]==':' && new DriveInfo(file[..3]).DriveType==DriveType.Fixed && !File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint);

    private void Validate()
    {
        if(Engine<0 || !LocalFile(Tool) || !Identifier(Name) || !TreePlan.BackupSegment(Name) ||
           Defaults!=null && (Engine is not (1 or 2) || !LocalFile(Defaults)) ||
           (Engine==3 ? !Regex.IsMatch(Endpoint,@"\A(?:\.|(?:\.|\(localdb\))\\[a-zA-Z0-9_-]{1,100})\z",RegexOptions.IgnoreCase)
                      : !Identifier(User) || !ushort.TryParse(Endpoint,out var port) || port==0 || port.ToString()!=Endpoint))
            throw new InvalidOperationException(Invalid);
    }

    internal static DatabaseSource Select(string tool,string name,string endpoint,string user,string? defaults=null)
    {
        var source=new DatabaseSource(tool,name,endpoint,user,defaults,"");
        source.Validate();
        using var file=File.OpenRead(tool);
        return source with {Digest=Convert.ToHexString(SHA256.HashData(file))};
    }

    internal async Task Export(string folder,CancellationToken token)
    {
        Validate();
        using var file=File.OpenRead(Tool);
        if(Digest!=Convert.ToHexString(await SHA256.HashDataAsync(file,token))) throw new InvalidOperationException(Invalid);
        string dest=Path.Combine(folder,Name+(Engine switch {0=>".dump",3=>".bak",_=>".sql"}));
        if(Path.Exists(dest)) throw new InvalidOperationException(Failed);
        var start=new ProcessStartInfo(Tool)
        {
            UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=folder,
            RedirectStandardInput=true,RedirectStandardError=true,RedirectStandardOutput=true
        };
        var args=start.ArgumentList;
        if(Engine==3)
        {
            var literal="N'"+dest.Replace("'","''")+"'";
            foreach(var arg in new[]{"-b","-x","-E","-S",Endpoint,"-Q",
                $"BACKUP DATABASE [{Name}] TO DISK={literal} WITH COPY_ONLY,CHECKSUM; RESTORE VERIFYONLY FROM DISK={literal} WITH CHECKSUM"})
                args.Add(arg);
        }
        else
        {
            if(Defaults!=null) args.Add("--defaults-file="+Defaults);
            args.Add("--host=127.0.0.1");
            args.Add("--port="+Endpoint);
            if(Engine==0)
            {
                args.Add("--username="+User);
                args.Add("--no-password");
                args.Add("--format=custom");
                args.Add("--file="+dest);
            }
            else
            {
                args.Add("--protocol=TCP");
                args.Add("--user="+User);
                foreach(var option in new[]{"--single-transaction","--quick","--skip-lock-tables","--routines","--events","--hex-blob"})
                    args.Add(option);
                if(Engine==1) { args.Add("--no-tablespaces"); args.Add("--set-gtid-purged=OFF"); }
                args.Add("--result-file="+dest);
            }
            args.Add(Name);
        }
        token.ThrowIfCancellationRequested();
        using var child=Process.Start(start) ?? throw new InvalidOperationException(Failed);
        child.StandardInput.Close();
        var output=child.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
        var errors=child.StandardError.BaseStream.CopyToAsync(Stream.Null);
        try { await child.WaitForExitAsync(token); }
        catch(OperationCanceledException)
        {
            if(!child.HasExited) child.Kill(entireProcessTree:true);
            await child.WaitForExitAsync();
            throw;
        }
        await Task.WhenAll(output,errors);
        if(child.ExitCode!=0 || !File.Exists(dest) || new FileInfo(dest).Length<32 ||
           Directory.EnumerateFileSystemEntries(folder).Count()!=1) throw new InvalidOperationException(Failed);
        if(Engine==0)
        {
            using var read=File.OpenRead(dest);
            var header=new byte[5];
            read.ReadExactly(header);
            if(!header.AsSpan().SequenceEqual("PGDMP"u8)) throw new InvalidOperationException(Failed);
        }
    }
}
