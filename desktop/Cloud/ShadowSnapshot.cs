using System.Diagnostics;
using System.IO.Pipes;
using System.Text.RegularExpressions;

namespace TfsDesktop;

internal static class ShadowSnapshot
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeClientProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe,out uint id);
    internal const long MaxBytes=8L*1024*1024*1024;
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
                try {
                    ([wmi]$path).psbase.Delete()
                    if(Get-WmiObject -Class Win32_ShadowCopy -Filter ('ID='+[char]34+$result.ShadowID+[char]34)) {exit 3}
                } catch { exit 3 }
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

    internal static async Task<DateTimeOffset> Capture(string source,string destination,CancellationToken token,
        HashSet<string>? excluded=null,string[]? paths=null,long budget=0)
    {
        FolderSafety.RequireSource(source);
        if(paths==null) CloudFolder.RequireLocalSource(source);
        else ValidateSelection(paths,budget);
        using var root=CloudNative.LockRoot(source);
        var path=CloudNative.FinalPath(root);
        FolderSafety.RequireSource(path);
        if(new DriveInfo(path[..3]).DriveType!=DriveType.Fixed || CloudNative.IsCloudPath(path)) throw new InvalidOperationException(Failed);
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
            if(!GetNamedPipeClientProcessId(pipe.SafePipeHandle,out uint client) || client!=process.Id)
                throw new InvalidOperationException(Failed);
            using var reader=new StreamReader(pipe,leaveOpen:true);
            var device=await reader.ReadLineAsync(token);
            if(device==null || !Regex.IsMatch(device,@"\A\\\\\?\\GLOBALROOT\\Device\\HarddiskVolumeShadowCopy[0-9]+\z"))
                throw new InvalidOperationException(Failed);
            var captured=DateTimeOffset.Now;
            string origin=device+path[2..];
            using var snap=CloudNative.LockRoot(origin);
            if(CloudNative.RootIdentity(root)!=CloudNative.RootIdentity(snap)) throw new InvalidOperationException(Failed);
            if(paths==null) await CopyTree(origin,destination,token,excluded);
            else await CopySelection(path,origin,destination,paths,budget,token);
            return captured;
        }
        finally
        {
            pipe.Dispose();
            if(await Task.WhenAny(exit,Task.Delay(TimeSpan.FromMinutes(3)))!=exit || process.ExitCode is not (0 or 2))
                throw new InvalidOperationException(Cleanup);
        }
    }

    internal static bool Candidate(string name)
    {
        if(string.IsNullOrEmpty(name) || name.Length>1024 || !name.Split('/').All(CloudFolder.Candidate)) return false;
        string lower=name.ToLowerInvariant();
        return !lower.EndsWith("-wal") && !lower.EndsWith("-journal") && !lower.EndsWith("-shm") &&
            Path.GetExtension(lower) is not (".sql" or ".dbf" or ".dbs" or ".dump" or ".frm" or ".myd" or ".myi" or ".log" or ".edb" or ".dbx" or ".sdf");
    }

    internal static void ValidateSelection(string[] paths,long budget)
    {
        if(budget is <=0 or >MaxBytes || paths.Length is 0 or >64 ||
            paths.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=paths.Length || paths.Any(path=>!Candidate(path)))
            throw new InvalidDataException(Failed);
    }

    internal static async Task CopySelection(string live,string snapshot,string output,string[] paths,long budget,CancellationToken token)
    {
        ValidateSelection(paths,budget);
        using var stage=CloudNative.LockRoot(output);
        if(File.GetAttributes(output).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException(Failed);
        foreach(string name in paths)
        {
            token.ThrowIfCancellationRequested();
            using var parents=CloudFolder.PinParents(live,name);
            using var captured=CloudFolder.PinParents(snapshot,name);
            if(parents==null || captured==null) continue;
            string relative=name.Replace('/','\\');
            var path=Path.Combine(live,relative);
            var expected=CloudNative.OrdinaryIdentity(path);
            await using var read=new FileStream(Path.Combine(snapshot,relative),FileMode.Open,FileAccess.Read,FileShare.Read,
                4096,FileOptions.Asynchronous|FileOptions.SequentialScan);
            if(CloudNative.OrdinaryIdentity(read.SafeFileHandle)!=expected || read.Length<=0 || read.Length>budget)
                throw new InvalidDataException(Failed);
            string dest=Path.Combine(output,relative);
            string dir=output;
            foreach(string part in name.Split('/').SkipLast(1))
            {
                dir=Path.Combine(dir,part);
                Directory.CreateDirectory(dir);
                if(File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException(Failed);
            }
            using var target=CloudFolder.PinParents(output,name) ?? throw new InvalidDataException(Failed);
            await using var write=new FileStream(dest,FileMode.CreateNew,FileAccess.Write,FileShare.None,4096,true);
            await read.CopyToAsync(write,256*1024,token);
            if(write.Length!=read.Length || CloudNative.OrdinaryIdentity(path)!=expected) throw new InvalidDataException(Failed);
            budget-=write.Length;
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
