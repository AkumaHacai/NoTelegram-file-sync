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
    private const string ClassId = "{2365572B-ECF0-4A56-802F-4FBB3EB18F4D}";
    private const string Explorer = @"Software\Microsoft\Windows\CurrentVersion\Explorer\";
    private const string ClassKey = @"Software\Classes\CLSID\" + ClassId;
    private const string NamespaceKey = Explorer + @"Desktop\NameSpace\" + ClassId;
    private const string HideKey = Explorer + @"HideDesktopIcons\NewStartPanel";
    private const string Name = "NoTFS";
    internal const string ChooseFolder = "--choose-folder";
    private const string LinkExtension = @"Software\Classes\.tfslink";
    // Keep the registered ProgID and verb keys stable for existing .tfslink files.
    private const string LinkProgId = "NotTelegramFileSync.Link";
    private const string LinkType = @"Software\Classes\" + LinkProgId;
    private const string OpenLink = LinkType + @"\shell\open\command";
    private static string Browse => $"\"{Exe}\" --browse \"%1\"";
    private static readonly string[] Types = ["*", "Directory", @"Directory\Background", "DesktopBackground"];
    private static string Verb(string type) => $@"Software\Classes\{type}\shell\TelegramFileSync";
    private static string Exe => Environment.ProcessPath ?? throw new InvalidOperationException();
    internal static bool Installed
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(Verb("Directory"));
            return key?.GetValue("TfsOwner") as string == ClassId;
        }
    }

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(uint type, uint flags, nint first, nint second);

    [DllImport("shell32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    private static extern void SHChangeNotify(uint type,uint flags,string folder,nint second);

    internal static void RefreshFolder(string folder) =>
        SHChangeNotify(0x1000,0x0005,folder,0); // SHCNE_UPDATEDIR, SHCNF_PATHW

    internal static string Command(string exe, string type) => type switch
    {
        "DesktopBackground" => $"\"{exe}\" {ChooseFolder}",
        @"Directory\Background" => $"\"{exe}\" --sync \"%V\"",
        "Directory" or "*" => $"\"{exe}\" --sync \"%1\"",
        _ => throw new ArgumentOutOfRangeException(nameof(type))
    };

    private static string Icon => Path.Combine(AppContext.BaseDirectory, "Brand", "NoTFS.ico");

    // A portable build must never take the installed application's verbs.
    internal static bool CanRepair(string exe,string? command,string installDir)
    {
        if(string.Equals(command,Command(exe,"Directory"),StringComparison.OrdinalIgnoreCase)) return true;
        if(!string.Equals(exe,Path.Combine(installDir,"TfsDesktop.exe"),StringComparison.OrdinalIgnoreCase)
            || command==null || !command.StartsWith('"')) return false;
        int end=command.IndexOf('"',1);
        if(end<=1) return false;
        var previous=command[1..end];
        return LocalPath(previous) && Path.GetFileName(previous).Equals("TfsDesktop.exe",StringComparison.OrdinalIgnoreCase)
            && command==Command(previous,"Directory");
    }

    internal static void Repair(string fileLabel, string folderLabel)
    {
        if (!Installed) return;
        using var owner = Registry.CurrentUser.OpenSubKey(Verb("Directory") + @"\command");
        var command=owner?.GetValue("") as string;
        var installDir=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Programs","NoTFS");
        if (!CanRepair(Exe,command,installDir)) return;
        using var registeredClass = Registry.CurrentUser.OpenSubKey(ClassKey);
        using var oldIcon = Registry.CurrentUser.OpenSubKey(ClassKey + @"\DefaultIcon");
        using var desktop = Registry.CurrentUser.OpenSubKey(Verb("DesktopBackground"));
        using var link = Registry.CurrentUser.OpenSubKey(OpenLink);
        if (!string.Equals(command, Command(Exe,"Directory"), StringComparison.OrdinalIgnoreCase)
            || registeredClass?.GetValue("") as string != Name
            || oldIcon?.GetValue("") as string != Icon + ",0" || desktop?.GetValue("") as string != folderLabel
            || !string.Equals(link?.GetValue("") as string, Browse, StringComparison.OrdinalIgnoreCase))
            Set(true, fileLabel, folderLabel);
    }

    private static void Put(string key, string? name, object value,
        RegistryValueKind kind = RegistryValueKind.Unknown)
    {
        using var entry = Registry.CurrentUser.CreateSubKey(key);
        entry.SetValue(name, value, kind);
    }

    private static void CheckOwner(string key)
    {
        using var current = Registry.CurrentUser.OpenSubKey(key);
        if (current != null && current.GetValue("TfsOwner") as string != ClassId)
            throw new InvalidOperationException("Explorer registration conflict");
    }

    internal static void Set(bool enable, string fileLabel, string folderLabel)
    {
        string[] owned = [.. Types.Select(Verb), ClassKey, NamespaceKey, LinkType, LinkExtension];
        foreach (var key in owned) CheckOwner(key);
        if (enable)
        {
            if (!File.Exists(Icon)) throw new FileNotFoundException();
            Directory.CreateDirectory(Root);
            if (File.GetAttributes(Root).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException();
            foreach (var key in owned) Put(key, "TfsOwner", ClassId);
            Put(LinkExtension, null, LinkProgId);
            Put(LinkType, null, Locale.T("Документ Telegram"));
            Put(LinkType + @"\DefaultIcon", null, Icon + ",0");
            Put(OpenLink, null, Browse);
            foreach (string type in Types)
            {
                string key = Verb(type);
                Put(key, null, type == "*" ? fileLabel : folderLabel);
                Put(key, "Icon", Icon + ",0");
                if (type is "*" or "Directory") Put(key, "MultiSelectModel", "Single");
                else
                {
                    using var background=Registry.CurrentUser.OpenSubKey(key,true);
                    background?.DeleteValue("MultiSelectModel",false);
                }
                Put(key + @"\command", null, Command(Exe, type));
            }
            // Explorer's built-in folder class points at a real directory, without a shell DLL of our own.
            Put(ClassKey, null, Name);
            Put(ClassKey, "System.IsPinnedToNameSpaceTree", 1);
            Put(ClassKey, "SortOrderIndex", 0x42);
            Put(ClassKey + @"\DefaultIcon", null, Icon + ",0", RegistryValueKind.ExpandString);
            Put(ClassKey + @"\InProcServer32", null, @"%SystemRoot%\system32\shell32.dll", RegistryValueKind.ExpandString);
            Put(ClassKey + @"\Instance", "CLSID", "{0E5AAE11-A475-4c5b-AB00-C66DE400274E}");
            Put(ClassKey + @"\Instance\InitPropertyBag", "Attributes", 0x11);
            Put(ClassKey + @"\Instance\InitPropertyBag", "TargetFolderPath", Root);
            Put(ClassKey + @"\ShellFolder", "FolderValueFlags", 0x28);
            Put(ClassKey + @"\ShellFolder", "Attributes", unchecked((int)0xF080004D));
            Put(HideKey, ClassId, 1);
            Put(NamespaceKey, null, Name);
        }
        else
        {
            foreach (string key in owned.Reverse()) Registry.CurrentUser.DeleteSubKeyTree(key, false);
            using var hide = Registry.CurrentUser.OpenSubKey(HideKey, writable:true);
            hide?.DeleteValue(ClassId, false);
        }
        SHChangeNotify(0x08000000, 0, 0, 0);
    }

    internal static bool LocalPath(string path)
        => Path.IsPathFullyQualified(path) && path.Length is > 3 and <= 32767 &&
           char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\' &&
           path.AsSpan(3).IndexOfAny(":\r\n\0\"".AsSpan()) < 0;
}

// A menu click while NoTFS is open must use the existing account and its selected chat.
// A received path only presents a local confirmation, never an upload command.
internal sealed class Activation : IDisposable
{
    private static readonly string Name = $"TFS-{WindowsIdentity.GetCurrent().User?.Value}-{System.Diagnostics.Process.GetCurrentProcess().SessionId}";
    private readonly Mutex _mutex = new(false, @"Local\" + Name, out _);
    private readonly CancellationTokenSource _stop = new();

    internal bool Forward(string path)
    {
        try { if (_mutex.WaitOne(0)) return false; }
        catch (AbandonedMutexException) { return false; }
        using var pipe = new NamedPipeClientStream(".", Name, PipeDirection.Out,
            PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
        pipe.Connect(3000);
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false));
        writer.WriteLine(path);
        return true;
    }

    internal async Task Listen(Action<string> post)
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(Name, PipeDirection.In, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                timeout.CancelAfter(3000);
                using var reader = new StreamReader(server, Encoding.UTF8);
                var buf = new char[32770];
                int n = await reader.ReadBlockAsync(buf, timeout.Token).ConfigureAwait(false);
                string path = new string(buf, 0, n).TrimEnd('\r','\n');
                if (path.Length == 0 || path == ExplorerIntegration.ChooseFolder || ExplorerIntegration.LocalPath(path)) post(path);
            }
            catch (OperationCanceledException) { }
            catch (IOException) { await Task.Delay(250).ConfigureAwait(false); }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _mutex.Dispose();
    }
}
