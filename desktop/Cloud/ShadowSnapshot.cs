using System.Diagnostics;
using System.IO.Pipes;
using System.Text.RegularExpressions;

namespace TfsDesktop;

internal static class ShadowSnapshot
{
    internal const string Failed="Windows не удалось создать или прочитать снимок VSS. Проверьте права и свободное место.";
    internal const string Cleanup="Windows не подтвердила удаление созданного снимка VSS.";
    // The elevated helper knows only the drive letter and a random pipe. All file reads run as the user.
    private static Process Start(char drive,string pipe)
    {
        if(!char.IsAsciiLetter(drive)) throw new InvalidDataException();
        var script=$$"""
            $ErrorActionPreference='Stop'
            $p=[IO.Pipes.NamedPipeClientStream]::new('.','{{pipe}}','InOut','None','Anonymous')
            try { $p.Connect(15000) } catch { exit 2 }
            $writer=[IO.StreamWriter]::new($p)
            $writer.AutoFlush=$true
            $reader=[IO.StreamReader]::new($p)
            try { $result=([wmiclass]'Win32_ShadowCopy').Create('{{drive}}:\','ClientAccessible') } catch { exit 2 }
            if($result.ReturnValue -ne 0){exit 2}
            $path='Win32_ShadowCopy.ID='+[char]34+$result.ShadowID+[char]34
            try {
                $shadow=[wmi]$path
                $writer.WriteLine($shadow.DeviceObject)
                try { [void]$reader.ReadLineAsync().Wait(7200000) } catch { }
            } finally {
                try { ([wmi]$path).psbase.Delete() } catch { exit 3 }
                $p.Dispose()
            }
            """;
        var start=new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,@"WindowsPowerShell\v1.0\powershell.exe"))
        {
            Verb="runas",UseShellExecute=true,WindowStyle=ProcessWindowStyle.Hidden,
            WorkingDirectory=Environment.SystemDirectory,ArgumentList={"-NoProfile","-NonInteractive","-Command",script}
        };
        return Process.Start(start) ?? throw new InvalidOperationException(Failed);
    }

    internal static async Task Capture(string source,string destination,CancellationToken token,HashSet<string>? excluded=null)
    {
        CloudFolder.RequireLocalSource(source);
        using var root=CloudNative.LockRoot(source);
        var path=CloudNative.FinalPath(root);
        if(new DriveInfo(path[..3]).DriveType!=DriveType.Fixed) throw new InvalidOperationException(Failed);
        token.ThrowIfCancellationRequested();
        var name="NoTFS-"+Guid.NewGuid().ToString("N");
        using var pipe=new NamedPipeServerStream(name,PipeDirection.InOut,1,PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
        using var process=Start(path[0],name);
        var exit=process.WaitForExitAsync();
        try
        {
            var connect=pipe.WaitForConnectionAsync(token);
            if(await Task.WhenAny(connect,exit)!=connect) throw new InvalidOperationException(Failed);
            await connect;
            using var reader=new StreamReader(pipe,leaveOpen:true);
            var device=await reader.ReadLineAsync(token);
            if(device==null || !Regex.IsMatch(device,@"\A\\\\\?\\GLOBALROOT\\Device\\HarddiskVolumeShadowCopy[0-9]+\z"))
                throw new InvalidOperationException(Failed);
            string origin=device+path[2..];
            using var snap=CloudNative.LockRoot(origin);
            if(CloudNative.RootIdentity(root)!=CloudNative.RootIdentity(snap)) throw new InvalidOperationException(Failed);
            await CopyTree(origin,destination,token,excluded);
        }
        finally
        {
            pipe.Dispose();
            if(await Task.WhenAny(exit,Task.Delay(TimeSpan.FromMinutes(3)))!=exit || process.ExitCode is not (0 or 2))
                throw new InvalidOperationException(Cleanup);
        }
    }

    internal static async Task CopyTree(string source,string destination,CancellationToken token,HashSet<string>? excluded=null)
    {
        var queue=new Stack<(string From,string To)>();
        queue.Push((source,destination));
        while(queue.TryPop(out var dir))
        {
            foreach(var info in new DirectoryInfo(dir.From).EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                if(excluded?.Contains(Path.GetRelativePath(source,info.FullName).Replace('\\','/'))==true) continue;
                if((info.Attributes & (FileAttributes.Offline|FileAttributes.ReparsePoint))!=0 || !TreePlan.BackupSegment(info.Name))
                    throw new InvalidOperationException(CloudFolder.LocalOnly);
                var target=Path.Combine(dir.To,info.Name);
                if(info is DirectoryInfo)
                {
                    Directory.CreateDirectory(target);
                    queue.Push((info.FullName,target));
                    continue;
                }
                await using var read=new FileStream(info.FullName,FileMode.Open,FileAccess.Read,FileShare.Read,4096,true);
                CloudNative.RequireSingleLink(read.SafeFileHandle);
                await using var output=new FileStream(target,FileMode.CreateNew,FileAccess.Write,FileShare.None,4096,true);
                await read.CopyToAsync(output,token);
            }
        }
    }
}
