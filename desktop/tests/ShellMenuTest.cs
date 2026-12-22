#if WINDOWS
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

internal static class ShellMenuTest
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MenuSource
    {
        public nint Window,Callback,ParentId,Parent;
        public uint Count;
        public nint Items,Associations;
        public uint KeyCount;
        public nint Keys;
    }

    [ComImport,Guid("000214F4-0000-0000-C000-000000000046"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContextMenu2
    {
        [PreserveSig] int QueryContextMenu(nint menu,uint index,uint first,uint last,uint flags);
        void InvokeCommand(nint command);
        void GetCommandString(nuint id,uint type,nint reserved,nint name,uint length);
        [PreserveSig] int HandleMenuMsg(uint message,nint wParam,nint lParam);
    }

    [DllImport("shell32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    private static extern int SHParseDisplayName(string path,nint context,out nint item,uint mask,nint attributes);
    [DllImport("shell32.dll")]
    private static extern int SHBindToParent(nint item,in Guid iid,out nint folder,out nint relative);
    [DllImport("shell32.dll")]
    private static extern int SHCreateDefaultContextMenu(in MenuSource spec,in Guid iid,out IContextMenu2 context);
    [DllImport("user32.dll")] private static extern nint CreatePopupMenu();
    [DllImport("user32.dll")] private static extern bool DestroyMenu(nint menu);
    [DllImport("user32.dll")] private static extern nint GetSubMenu(nint menu,int index);
    [DllImport("user32.dll")] private static extern int GetMenuItemCount(nint menu);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]
    private static extern int GetMenuString(nint menu,int index,StringBuilder buffer,int length,int flags);

    private static string Text(nint menu,int index)
    {
        var label=new StringBuilder(160);
        GetMenuString(menu,index,label,label.Capacity,0x400);
        return label.ToString().Replace("&","");
    }

    // Ask Windows to build a menu only from the sandbox class key. Never
    // display the menu, invoke a command or change Explorer's associations.
    internal static void Verify(RegistryKey user,string type,string item,params string[] labels)
    {
        using var key=user.OpenSubKey(@"Software\Classes\"+type)??throw new InvalidDataException(type);
        bool background=type.EndsWith("Background",StringComparison.Ordinal);
        var spec=new MenuSource{Count=background?0u:1u,KeyCount=1,Keys=Marshal.AllocCoTaskMem(IntPtr.Size),
            Items=background?0:Marshal.AllocCoTaskMem(IntPtr.Size)};
        var menu=CreatePopupMenu();
        nint pidl=0;
        IContextMenu2? context=null;
        try
        {
            Marshal.ThrowExceptionForHR(SHParseDisplayName(item,0,out pidl,0,0));
            var folderId=new Guid("000214E6-0000-0000-C000-000000000046");
            Marshal.ThrowExceptionForHR(SHBindToParent(pidl,folderId,out spec.Parent,out var child));
            Marshal.ThrowExceptionForHR(SHParseDisplayName(Path.GetDirectoryName(item)!,0,out spec.ParentId,0,0));
            if(!background) Marshal.WriteIntPtr(spec.Items,child);
            Marshal.WriteIntPtr(spec.Keys,key.Handle.DangerousGetHandle());
            Marshal.ThrowExceptionForHR(SHCreateDefaultContextMenu(spec,typeof(IContextMenu2).GUID,out context));
            Marshal.ThrowExceptionForHR(context.QueryContextMenu(menu,0,1,0x7fff,0));
            int count=GetMenuItemCount(menu);
            var parents=Enumerable.Range(0,count).Where(i=>Text(menu,i)==(background?labels.Single():"NoTFS")).ToArray();
            if(parents.Length!=1)
                throw new InvalidDataException($"NoTFS parent count {parents.Length} of {count} in {type}");
            nint sub=GetSubMenu(menu,parents[0]);
            if(background)
            {
                if(sub!=0) throw new InvalidDataException("Empty background cascade for "+type);
                Console.WriteLine($"Passed: Windows Shell {type} command: {labels.Single()}.");
                return;
            }
            if(sub==0) throw new InvalidDataException("Missing NoTFS submenu for "+type);
            // Explorer initializes cascades on demand when the user expands them.
            Marshal.ThrowExceptionForHR(context.HandleMenuMsg(0x117,sub,parents[0])); // WM_INITMENUPOPUP
            var actual=Enumerable.Range(0,GetMenuItemCount(sub)).Select(i=>Text(sub,i)).ToArray();
            if(!actual.SequenceEqual(labels))
                throw new InvalidDataException($"NoTFS menu for {type} contains {actual.Length} entries {string.Join(", ",actual)}");
            Console.WriteLine($"Passed: Windows Shell {type} submenu: {string.Join(", ",actual)}.");
        }
        finally
        {
            DestroyMenu(menu);
            if(context!=null) Marshal.FinalReleaseComObject(context);
            if(spec.Parent!=0) Marshal.Release(spec.Parent);
            Marshal.FreeCoTaskMem(pidl);
            Marshal.FreeCoTaskMem(spec.ParentId);
            Marshal.FreeCoTaskMem(spec.Items);
            Marshal.FreeCoTaskMem(spec.Keys);
        }
    }
}
#endif
