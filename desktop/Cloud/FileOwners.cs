#if WINDOWS
using System.Runtime.InteropServices;
using System.Text;

namespace TfsDesktop;

// Restart Manager is advisory. Only the next guarded open can prove that a
// lock has been released. No shutdown, restart or process handles are needed.
internal static class FileOwners
{
    private const string Library="rstrtmgr.dll";
    private const int MoreData=234;

    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    private struct AppInfo
    {
        public uint Pid,StartLow,StartHigh;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=256)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=64)] public string Service;
        public uint Type,Status,Session,Restartable;
    }

    [DllImport(Library,CharSet=CharSet.Unicode,ExactSpelling=true)]
    private static extern int RmStartSession(out uint session,uint flags,[Out] StringBuilder key);
    [DllImport(Library,CharSet=CharSet.Unicode,ExactSpelling=true)]
    private static extern int RmRegisterResources(uint session,uint count,
        [MarshalAs(UnmanagedType.LPArray,ArraySubType=UnmanagedType.LPWStr)] string[] files,
        uint apps,nint processes,uint services,nint names);
    [DllImport(Library,ExactSpelling=true)]
    private static extern int RmGetList(uint session,out uint needed,ref uint count,[Out] AppInfo[] apps,ref uint reboot);
    [DllImport(Library,ExactSpelling=true)]
    private static extern int RmEndSession(uint session);

    internal static string[] Names(WaitingFile file)
    {
        try
        {
            if(!file.Matches(file.Chat,file.Root,file.Identity,file.Cloud,file.Interval)) return [];
            using var pin=CloudNative.LockRoot(file.Root);
            if(CloudNative.RootIdentity(pin)!=file.Identity) return [];
            return CloudFolder.Owners(file.Root,file.Name);
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or InvalidDataException
            or DllNotFoundException or EntryPointNotFoundException or ArgumentException) { return []; }
    }

    internal static string[] Read(string path)
    {
        if(RmStartSession(out uint session,0,new(33))!=0) return [];
        try
        {
            if(RmRegisterResources(session,1,[path],0,0,0,0)!=0) return [];
            var entries=new AppInfo[4];
            for(int attempt=0;attempt<3;attempt++)
            {
                uint count=(uint)entries.Length,reboot=0;
                int error=RmGetList(session,out uint needed,ref count,entries,ref reboot);
                if(error==0)
                    return entries.Take((int)count).Where(app=>app.Pid!=Environment.ProcessId)
                        .Select(app=>app.Name).Where(name=>!string.IsNullOrWhiteSpace(name) && name.IndexOfAny(['\\','/'])<0)
                        .Select(name=>DriveClient.Display(name,80)).Distinct(StringComparer.OrdinalIgnoreCase).Take(3).ToArray();
                if(error!=MoreData || needed is 0 or >128) break;
                entries=new AppInfo[needed];
            }
            return [];
        }
        finally { RmEndSession(session); }
    }
}

internal sealed partial class CloudFolder
{
    internal static string[] Owners(string root,string relative)
    {
        using var parents=Parents.Existing(root,relative);
        if(parents==null) return [];
        string path=Path.Combine(root,relative.Replace('/','\\'));
        if((File.GetAttributes(path)&(FileAttributes.ReparsePoint|FileAttributes.Directory|FileAttributes.Offline))!=0) return [];
        return FileOwners.Read(path);
    }
}
#endif
