// Compiled by Check-Desktop.ps1 only on disposable Windows runners.
using System;
using System.Runtime.InteropServices;
namespace TestDesktop
{
    public sealed class Contrast : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct HighContrast
        {
            public uint Size, Flags;
            public IntPtr Scheme;
        }
        [DllImport("user32.dll", SetLastError=true, ExactSpelling=true)]
        static extern bool SystemParametersInfoW(uint action, uint size, ref HighContrast data, uint flags);
        [DllImport("user32.dll")]
        public static extern uint GetSysColor(int index);
        [DllImport("kernel32.dll")]
        static extern IntPtr LocalFree(IntPtr h);
        private HighContrast original;
        private static HighContrast Read()
        {
            var value=new HighContrast { Size=(uint)Marshal.SizeOf(typeof(HighContrast)) };
            if(!SystemParametersInfoW(0x42,value.Size,ref value,0))
                throw new InvalidOperationException("Cannot query high contrast");
            return value;
        }
        public static bool Enabled()
        {
            var v=Read();
            if(v.Scheme!=IntPtr.Zero) LocalFree(v.Scheme);
            return (v.Flags & 1)!=0;
        }
        public Contrast()
        {
            if(Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT")!="github-hosted" ||
               Environment.GetEnvironmentVariable("GITHUB_ACTIONS")!="true") throw new InvalidOperationException();
            original=Read();
            var value=original;
            value.Flags |= 1;
            value.Scheme=Marshal.StringToHGlobalUni("High Contrast Black");
            try
            {
                if(!SystemParametersInfoW(0x43,value.Size,ref value,3))
                    throw new InvalidOperationException("High contrast refused by Windows");
            }
            finally {Marshal.FreeHGlobal(value.Scheme);}
        }
        public void Dispose()
        {
            if(original.Size==0) return;
            try
            {
                if(!SystemParametersInfoW(0x43,original.Size,ref original,3))
                    throw new InvalidOperationException("Could not restore the test VM theme");
            }
            finally
            {
                if(original.Scheme!=IntPtr.Zero) LocalFree(original.Scheme);
                original=default(HighContrast);
            }
        }
    }

    public static class Shell
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Identifier
        {
            internal uint Size;
            internal IntPtr Hwnd;
            internal uint Id;
            internal Guid Guid;
        }
        [StructLayout(LayoutKind.Sequential)]
        public struct Rect { public int Left,Top,Right,Bottom; }
        [DllImport("shell32.dll")]
        static extern int Shell_NotifyIconGetRect(ref Identifier id,out Rect bounds);
        public static int Locate(IntPtr hwnd,out Rect rect)
        {
            var id=new Identifier{Size=(uint)Marshal.SizeOf(typeof(Identifier)),Hwnd=hwnd,Id=1};
            return Shell_NotifyIconGetRect(ref id,out rect);
        }
        [DllImport("user32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
        public static extern IntPtr FindWindowW(string cls, IntPtr title);
        [DllImport("user32.dll")] public static extern bool SetCursorPos(int x,int y);
        [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr window,out Rect bounds);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")] public static extern bool PostMessageW(IntPtr hwnd,uint msg,UIntPtr id,IntPtr code);
        [DllImport("user32.dll")] public static extern void mouse_event(uint flags,uint x,uint y,uint data,UIntPtr info);
        [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
        public static extern int GetPackageFamilyName(IntPtr process,ref uint length,System.Text.StringBuilder family);
    }
}
