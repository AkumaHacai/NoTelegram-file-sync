using System.Runtime.InteropServices;

namespace TfsDesktop;

// One subclass per window, including when Explorer restarts. The shell copies
// the icon. We keep the original handle until the window has been detached.
internal sealed class TrayHost : IDisposable
{
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    private struct IconData
    {
        internal uint Size;
        internal nint Window;
        internal uint Id,Flags,Message;
        internal nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=128)] internal string Tip;
        internal uint State,Mask;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=256)] internal string Info;
        internal uint Timeout;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=64)] internal string Title;
        internal uint InfoFlags;
        internal Guid Guid;
        internal nint Balloon;
    }

    private delegate nint Proc(nint window,uint message,nuint w,nint l,nuint id,nuint data);
    [DllImport("comctl32.dll",SetLastError=true)] private static extern bool SetWindowSubclass(nint window,Proc proc,nuint id,nuint data);
    [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(nint window,Proc proc,nuint id);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint window,uint message,nuint w,nint l);
    [DllImport("shell32.dll",CharSet=CharSet.Unicode,SetLastError=true)] private static extern bool Shell_NotifyIcon(uint action,ref IconData icon);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll",CharSet=CharSet.Unicode,SetLastError=true)] private static extern nint LoadImage(nint instance,string file,uint type,int x,int y,uint flags);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(nint icon);
    [DllImport("user32.dll")] private static extern nint CreatePopupMenu();
    [DllImport("user32.dll")] private static extern bool DestroyMenu(nint menu);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern bool AppendMenu(nint menu,uint flags,nuint id,string text);
    [DllImport("user32.dll")] private static extern int TrackPopupMenu(nint menu,uint flags,int x,int y,int reserved,nint owner,nint rect);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Windows.Graphics.PointInt32 position);
    [DllImport("user32.dll")] internal static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] private static extern bool PostMessage(nint window,uint message,nuint w,nint l);

    private const uint Callback=0x8000+91;
    private readonly uint restarted=RegisterWindowMessage("TaskbarCreated");
    private readonly Proc proc;
    private readonly Func<bool> wanted;
    private IconData icon;
    internal bool Visible {get;private set;}
    internal event Action<int>? Command;
    internal event Action<bool>? Changed;
    internal event Action? Lost;
    internal TrayHost(nint window,Func<bool> wanted)
    {
        this.wanted=wanted;
        proc=Handle;
        icon=new(){Size=(uint)Marshal.SizeOf<IconData>(),Window=window,Id=1,Flags=7,Message=Callback,
            Icon=LoadImage(0,Path.Combine(AppContext.BaseDirectory,"Brand","NoTFS.ico"),1,0,0,0x50),
            Tip="NoTFS",Info="",Title=""};
        if(App.Smoke)
        {
            int error=Marshal.GetLastPInvokeError();
            App.Record($"Tray data size={icon.Size} window={window!=0} icon={icon.Icon!=0} load={error} restartMessage={restarted!=0}");
        }
        if(!SetWindowSubclass(window,proc,1,0))
        {
            if(App.Smoke) App.Record($"Tray subclass failed, status={Marshal.GetLastPInvokeError()}");
            DestroyIcon(icon.Icon);
            throw new InvalidOperationException();
        }
    }

    internal bool Show(bool show)
    {
        if(show==Visible) return true;
        if(show && icon.Icon==0) return false;
        if(show && !Shell_NotifyIcon(0,ref icon))
        {
            if(App.Smoke) App.Record($"Tray NIM_ADD failed, status={Marshal.GetLastPInvokeError()}");
            return false;
        }
        if(!show) Shell_NotifyIcon(2,ref icon);
        Visible=show;
        return true;
    }

    internal void Update(string tip)
    {
        if(tip.Length>127) tip=tip[..126]+"…";
        if(tip==icon.Tip) return;
        icon.Tip=tip;
        if(Visible && !Shell_NotifyIcon(1,ref icon)) RestoreIcon();
    }

    private void RestoreIcon()
    {
        bool wasVisible=Visible;
        Visible=false;
        if(wanted() && !Show(true) && wasVisible) Lost?.Invoke();
    }

    private nint Handle(nint window,uint message,nuint w,nint l,nuint id,nuint data)
    {
        if(message==Callback && w==1)
        {
            if(l==0x202) Command?.Invoke(1);
            if(l==0x205 || l==0x7b) Command?.Invoke(0);
            return 0;
        }
        // A display change may announce the taskbar without dropping our
        // existing icon. Adding the same window and ID twice then fails.
        if(restarted!=0 && message==restarted && wanted() &&
            (!Visible || !Shell_NotifyIcon(1,ref icon))) RestoreIcon();
        if(message==0x1e) Changed?.Invoke(false); // WM_TIMECHANGE
        if(message==0x218 && w is 7 or 18) Changed?.Invoke(true); // resume
        return DefSubclassProc(window,message,w,l);
    }

    internal int Menu(IEnumerable<string> lines,bool paused)
    {
        var menu=CreatePopupMenu();
        if(menu==0) return 0;
        try
        {
            foreach(var line in lines) AppendMenu(menu,1,0,line.Replace("&","&&"));
            AppendMenu(menu,0x800,0,"");
            AppendMenu(menu,0,1,Locale.T("Открыть NoTFS"));
            AppendMenu(menu,0,2,Locale.T(paused?"Продолжить задания":"Приостановить задания"));
            AppendMenu(menu,0,3,Locale.T("Завершить работу NoTFS"));
            GetCursorPos(out var point);
            SetForegroundWindow(icon.Window);
            int choice=TrackPopupMenu(menu,0x102,point.X,point.Y,0,icon.Window,0);
            PostMessage(icon.Window,0,0,0);
            return choice;
        }
        finally { DestroyMenu(menu); }
    }

    public void Dispose()
    {
        Show(false);
        RemoveWindowSubclass(icon.Window,proc,1);
        DestroyIcon(icon.Icon);
    }
}
