using Microsoft.Win32;

namespace TfsDesktop;

// Use the actual Run entry as the source of truth. Reading settings never
// registers a new copy, even when a portable application has moved.
internal sealed class StartupOptions(RegistryKey user,string exe,RegistryOptions options=RegistryOptions.None)
{
    internal const string Argument="--windows-sign-in";
    private const string Run=@"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Options=@"Software\NoTFS";
    private string Command=>$"\"{exe}\" {Argument}";
    private object? Read(string key,string name)
    {
        using var entry=user.OpenSubKey(key);
        return entry?.GetValue(name,null,RegistryValueOptions.DoNotExpandEnvironmentNames);
    }
    internal bool SignIn=>string.Equals(Read(Run,"NoTFS") as string,Command,StringComparison.OrdinalIgnoreCase);
    internal bool Background=>Read(Options,"Background") is 1;

    internal void Save(bool signIn,bool background)
    {
        bool change=signIn!=SignIn;
        if(change && signIn && Command.Length>260) throw new PathTooLongException();
        using var run=change?user.CreateSubKey(Run,true,options):null;
        using var settings=background!=Background?user.CreateSubKey(Options,true,options):null;
        if(run!=null)
        {
            if(signIn) run.SetValue("NoTFS",Command);
            else run.DeleteValue("NoTFS",false);
        }
        settings?.SetValue("Background",background?1:0);
    }
}
