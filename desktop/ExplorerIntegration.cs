using Microsoft.Win32;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace TfsDesktop;

// All registrations are per user. Do not write to arbitrary paths from Explorer.
internal static class ExplorerIntegration
{
    // Keep the existing sync location stable across the display-name change.
    internal static readonly string Root = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Telegram File Sync");
    private static string Exe => Environment.ProcessPath ?? throw new InvalidOperationException();
    private static ExplorerRegistration RegistryForUser(Func<string,string>? translate=null)=>new(Registry.CurrentUser,Exe,
        Path.Combine(AppContext.BaseDirectory,"Brand","NoTFS.ico"),Root,
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Programs","NoTFS"),
        translate??(label=>label));

    internal static ExplorerOptions? Options=>RegistryForUser().ReadOptions();

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(uint type, uint flags, nint first, nint second);
    [DllImport("shell32.dll")]
    private static extern int SHGetSpecialFolderLocation(nint owner,int folder,out nint pidl);
    [DllImport("shell32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    private static extern int SHParseDisplayName(string name,nint context,out nint pidl,uint mask,nint attributes);
    [DllImport("shell32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    private static extern void SHChangeNotify(uint type,uint flags,string folder,nint second);

    internal static void RefreshFolder(string folder) =>
        SHChangeNotify(0x1000,0x0005,folder,0); // SHCNE_UPDATEDIR, SHCNF_PATHW

    private static nint NamespaceItem()=>
        SHParseDisplayName("::"+ExplorerRegistration.ClassId,0,out var pidl,0,0)>=0 ? pidl : 0;

    private static void Configure(ExplorerRegistration registration,ExplorerOptions choice,bool force)
    {
        bool pinned=registration.Pinned;
        // Capture the Shell ID before removal, or resolve it after publishing.
        // A filesystem notification alone does not name the navigation node.
        nint item=pinned && !choice.Sidebar ? NamespaceItem() : 0;
        try
        {
            if(!registration.Apply(choice) && !force) return;
            SHChangeNotify(0x08000000,0,0,0); // SHCNE_ASSOCCHANGED
            if(choice.Sidebar) item=NamespaceItem();
            if(item!=0)
            {
                uint change=!choice.Sidebar ? 0x10u : pinned ? 0x2000u : 0x8u; // RMDIR, UPDATEITEM, MKDIR
                SHChangeNotify(change,0x3000,item,0); // IDLIST, FLUSHNOWAIT
            }
        }
        finally { if(item!=0) Marshal.FreeCoTaskMem(item); }
        if(SHGetSpecialFolderLocation(0,0,out var desktop)>=0 && desktop!=0)
        {
            try { SHChangeNotify(0x1000,0,desktop,0); }
            finally { Marshal.FreeCoTaskMem(desktop); }
        }
        if(choice.Sidebar) RefreshFolder(Root);
    }

    internal static string Command(string exe,string type,bool backup=false)
    {
        var flag=backup?ExplorerRequest.Backup:ExplorerRequest.Sync;
        return type switch
        {
            "DesktopBackground" when !backup => $"\"{exe}\" {ExplorerRequest.Choose}",
            @"Directory\Background" when !backup => $"\"{exe}\" {ExplorerRequest.Folder} \"%V\"",
            "Directory" => $"\"{exe}\" {flag} \"%1\"",
            "*" when !backup => $"\"{exe}\" {ExplorerRequest.Upload} \"%1\"",
            _=>throw new ArgumentOutOfRangeException(nameof(type))
        };
    }

    // A portable build must never take the installed application's verbs.
    internal static bool CanRepair(string exe,string? command,string installDir)
    {
        static bool Matches(string? value,string path)=>
            string.Equals(value,Command(path,"Directory"),StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value,$"\"{path}\" --sync \"%1\"",StringComparison.OrdinalIgnoreCase);
        if(Matches(command,exe)) return true;
        if(!string.Equals(exe,Path.Combine(installDir,"TfsDesktop.exe"),StringComparison.OrdinalIgnoreCase)
            || command==null || !command.StartsWith('"')) return false;
        int end=command.IndexOf('"',1);
        if(end<=1) return false;
        var previous=command[1..end];
        return LocalPath(previous) && Path.GetFileName(previous).Equals("TfsDesktop.exe",StringComparison.OrdinalIgnoreCase)
            && Matches(command,previous);
    }

    internal static bool OtherCopy=>RegistryForUser().IsOtherCopy();

    internal static ExplorerOptions? Repair(Func<string,string> translate)=>Repair(RegistryForUser(translate));

    internal static ExplorerOptions? Repair(ExplorerRegistration registration)
    {
        var options=registration.ReadOptions();
        if(options is {} choice && !registration.IsOtherCopy())
            Configure(registration,choice,force:false);
        return options;
    }

    internal static void Apply(ExplorerOptions options,Func<string,string> translate)
    {
        Configure(RegistryForUser(translate),options,force:true);
    }

    internal static bool LocalPath(string path)
    {
        if(path.Length is <=3 or >32767 || !char.IsAsciiLetter(path[0]) || path[1]!=':' || path[2]!='\\' ||
           path.AsSpan(3).IndexOfAny(":\"<>|?*/".AsSpan())>=0 || path.Any(char.IsControl)) return false;
        return path[3..].Split('\\').All(s=>s.Length>0 && !s.EndsWith('.') && !s.EndsWith(' '));
    }
}

// An activation is a request to review an action. No chat, permissions or
// upload instructions can be supplied by a shell command or another process.
internal sealed record ExplorerRequest(string Action,string Path)
{
    internal const string Choose="--choose-folder",Browse="--browse",Legacy="--sync",
        Folder="--folder-actions",Sync="--sync-folder",Backup="--backup-folder",Upload="--send-file";
    internal static readonly ExplorerRequest Show=new("","");

    internal static ExplorerRequest FromArgs(string[] args)=>args switch
    {
        [_,Choose]=>new(Choose,""),
        [_,var verb,var path] when Valid(verb,path)=>new(verb,path),
        _=>Show
    };

    private static bool Valid(string verb,string path)=>ExplorerIntegration.LocalPath(path) &&
        (verb is Legacy or Folder or Sync or Backup or Upload || verb==Browse && DriveLink.IsLink(path));

    // Keep the original raw path protocol for existing Explorer registrations.
    // The separator cannot occur in a Windows file or folder name.
    internal string Encode()=>Action switch
    {
        ""=>"",
        Choose=>Choose,
        Legacy=>Path,
        _=>Action+"|"+Path
    };

    internal static ExplorerRequest? Decode(string wire)
    {
        if(wire.Length==0) return Show;
        if(wire==Choose) return new(Choose,"");
        int sep=wire.IndexOf('|');
        if(sep<0) return ExplorerIntegration.LocalPath(wire)?new(Legacy,wire):null;
        var verb=wire[..sep];
        var path=wire[(sep+1)..];
        return Valid(verb,path)?new(verb,path):null;
    }
}

internal sealed class ActivationException(string message) : IOException(message)
{
    internal const string OtherSession="NoTFS уже открыт в другом сеансе Windows";
    internal const string Closing="NoTFS завершает работу. Повторите запуск через несколько секунд";
}

// A menu click while NoTFS is open must use the existing account and its selected chat.
// A received path only presents a local confirmation, never an upload command.
internal sealed class Activation : IDisposable
{
    private readonly string _sessionPipe;
    private readonly Mutex _profileMutex;
    private readonly Mutex _sessionMutex;
    private readonly EventWaitHandle _closing;
    private readonly CancellationTokenSource _stop = new();

    internal Activation(Guid? testId=null)
    {
        using var user=WindowsIdentity.GetCurrent();
        string profile=$"TFS-{user.User?.Value}";
        // Keep the 0.7/0.8 activation channel local to this Windows session.
        using var process=System.Diagnostics.Process.GetCurrentProcess();
        string suffix=testId is Guid id?"-offline-"+id.ToString("N"):"";
        _sessionPipe=$"{profile}-{process.SessionId}{suffix}";
        _sessionMutex=new(false,@"Local\"+_sessionPipe,out _);
        _profileMutex=new(false,@"Global\"+profile+suffix,out _);
        // Keep the 0.7/0.8 wire format. A local marker can be checked even
        // after the owner has stopped accepting pipe connections.
        _closing=new(false,EventResetMode.ManualReset,@"Local\"+_sessionPipe+"-closing");
    }

    internal bool Forward(ExplorerRequest request,bool signIn=false)
    {
        static bool Claim(Mutex mutex)
        {
            try { return mutex.WaitOne(0); }
            catch(AbandonedMutexException) { return true; }
        }
        if(Claim(_sessionMutex))
        {
            if(Claim(_profileMutex)) { _closing.Reset(); return false; }
            // This session has no window to receive or confirm an Explorer path.
            if(signIn) return true;
            throw new ActivationException(ActivationException.OtherSession);
        }
        if(signIn) return true; // A delayed login launch must not reveal a hidden window.
        if(_closing.WaitOne(0)) throw new ActivationException(ActivationException.Closing);
        try
        {
            using var pipe = new NamedPipeClientStream(".", _sessionPipe, PipeDirection.Out,
                PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
            pipe.Connect(3000);
            if(_closing.WaitOne(0)) throw new ActivationException(ActivationException.Closing);
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false));
            writer.WriteLine(request.Encode());
        }
        catch(Exception ex) when(ex is IOException or TimeoutException && _closing.WaitOne(0))
        { throw new ActivationException(ActivationException.Closing); }
        if(_closing.WaitOne(0)) throw new ActivationException(ActivationException.Closing);
        return true;
    }

    internal void BeginShutdown()
    {
        _closing.Set();
        _stop.Cancel();
    }

    internal async Task Listen(Action<ExplorerRequest> post)
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(_sessionPipe, PipeDirection.In, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                timeout.CancelAfter(3000);
                using var reader = new StreamReader(server, Encoding.UTF8);
                var buf = new char[32800];
                int n = await reader.ReadBlockAsync(buf, timeout.Token).ConfigureAwait(false);
                string path = new string(buf, 0, n).TrimEnd('\r','\n');
                if(!_stop.IsCancellationRequested && n<buf.Length && ExplorerRequest.Decode(path) is {} request) post(request);
            }
            catch (OperationCanceledException) { }
            catch (IOException) { await Task.Delay(250).ConfigureAwait(false); }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _closing.Dispose();
        _sessionMutex.Dispose();
        _profileMutex.Dispose();
    }
}
