using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Text;
using System.Security.Cryptography;

namespace TfsDesktop;

// x64 ABI from Windows SDK cfapi.h. The sync root belongs to one account and
// one destination. Never update or unregister an unknown provider's root.
internal static class CloudNative
{
    const string Lib = "cldapi.dll";
    private static readonly Guid ProviderId = new("A55832C6-6E1A-49C3-A844-6D1623702B71");
    [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)]
    struct Registration
    {
        public int Size;
        public string Name, Version;
        public IntPtr Root;
        public int RootLength;
        public IntPtr Identity;
        public int Length;
        public Guid Provider;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Policies
    {
        public int Size;
        public ushort Hydration, HydrationFlags, Population, PopulationFlags;
        public int InSync, HardLink, Management;
    }
    [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)]
    struct Placeholder
    {
        public string Name;
        public long Creation, Access, Write, Change;
        public int Attributes;
        public long Size;
        public IntPtr Identity;
        public int Length, Flags, Result;
        public long Usn;
    }
    [StructLayout(LayoutKind.Explicit, Size=152)]
    internal struct CallbackInfo
    {
        [FieldOffset(0)] public int Size;
        [FieldOffset(8)] public long Connection;
        [FieldOffset(72)] public long FileId;
        [FieldOffset(80)] public long SizeBytes;
        [FieldOffset(88)] public IntPtr Identity;
        [FieldOffset(96)] public int Length;
        [FieldOffset(104)] public IntPtr NormalizedPath;
        [FieldOffset(112)] public long Transfer;
        [FieldOffset(144)] public long Request;
    }
    [StructLayout(LayoutKind.Explicit, Size=32)]
    internal struct Range
    {
        [FieldOffset(16)] public long Offset;
        [FieldOffset(24)] public long Length;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct CallbackEntry { public int Type; public IntPtr Function; }
    internal delegate void Callback(in CallbackInfo info, in Range range);
    [StructLayout(LayoutKind.Sequential)]
    struct Operation
    {
        public int Size, Type;
        public long Connection, Transfer, Correlation, SyncStatus, Request;
    }
    [StructLayout(LayoutKind.Explicit, Size=40)]
    struct Data
    {
        [FieldOffset(0)] public int Size;
        [FieldOffset(12)] public int Status;
        [FieldOffset(16)] public IntPtr Buffer;
        [FieldOffset(24)] public long Offset;
        [FieldOffset(32)] public long Length;
    }
    [DllImport(Lib,CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern int CfRegisterSyncRoot(string path, in Registration registration,in Policies policies,int flags);
    [DllImport(Lib,CharSet=CharSet.Unicode,ExactSpelling=true)]
    internal static extern int CfUnregisterSyncRoot(string path);
    [DllImport(Lib,CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern int CfGetSyncRootInfoByPath(string path,int kind,[Out] byte[] info,int length,out int returned);
    [DllImport(Lib,CharSet=CharSet.Unicode,ExactSpelling=true)]
    internal static extern int CfConnectSyncRoot(string path,[In] CallbackEntry[] callbacks,IntPtr context,int flags,out long connection);
    [DllImport(Lib)] internal static extern int CfDisconnectSyncRoot(long connection);
    [DllImport(Lib)] internal static extern int CfGetTransferKey(SafeFileHandle file,out long transfer);
    [DllImport(Lib)] internal static extern void CfReleaseTransferKey(SafeFileHandle file,in long transfer);
    internal static SafeFileHandle OpenForTransfer(string path)
    {
        var handle=CreateFileW(path,0x80,1,0,3,0x00200000,0);
        if(!handle.IsInvalid) return handle;
        int hr=Marshal.GetHRForLastWin32Error();
        handle.Dispose();
        throw new IOException("Cloud file busy",hr);
    }

    [DllImport(Lib)] static extern int CfExecute(in Operation op,in Data data);
    [DllImport(Lib)] internal static extern int CfReportProviderProgress(long connection,long transfer,long total,long done);
    [DllImport(Lib,CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern int CfCreatePlaceholders(string path,ref Placeholder file,int count,int flags,out int created);
    [DllImport(Lib)] static extern int CfGetPlaceholderInfo(SafeFileHandle h,int kind,[Out] byte[] data,int length,out int returned);
    [StructLayout(LayoutKind.Explicit,Size=48)]
    struct Metadata
    {
        [FieldOffset(16)] public long Write;
        [FieldOffset(40)] public long Size;
    }
    [DllImport(Lib)] static extern int CfUpdatePlaceholder(SafeFileHandle h,in Metadata metadata,byte[] identity,int length,
        IntPtr ranges,int count,int flags,IntPtr usn,IntPtr overlapped);
    [DllImport(Lib)] static extern int CfConvertToPlaceholder(SafeFileHandle h,byte[] identity,int length,int flags,IntPtr usn,IntPtr overlapped);
    [DllImport(Lib)] static extern int CfDehydratePlaceholder(SafeFileHandle h,long offset,long length,int flags,IntPtr overlapped);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    private static extern SafeFileHandle CreateFileW(string path,uint access,int share,IntPtr security,int disposition,int flags,IntPtr template);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool GetFileInformationByHandle(SafeFileHandle h,[Out] byte[] info);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool GetFileInformationByHandleEx(SafeFileHandle h,int kind,[Out] byte[] info,int size);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    static extern uint GetFinalPathNameByHandleW(SafeFileHandle h,[Out] char[] path,int size,uint flags);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    static extern bool MoveFileExW(string source,string destination,uint flags);

    internal static void ReplaceJournal(string staged,string path)
    {
        // Both names are in the same directory. Request write-through for
        // the rename as well as flushing the staged contents before the ACK.
        const uint replaceExisting=1,writeThrough=8;
        if(MoveFileExW(staged,path,replaceExisting|writeThrough)) return;
        int hr=Marshal.GetHRForLastWin32Error();
        if(hr==unchecked((int)0x80070005)) throw new UnauthorizedAccessException();
        throw new IOException("Cannot replace job journal",hr);
    }

    internal static string FinalPath(SafeFileHandle h)
    {
        var buffer=new char[32768];
        uint length=GetFinalPathNameByHandleW(h,buffer,buffer.Length,0);
        if(length==0 || length>=buffer.Length) throw new IOException();
        var path=new string(buffer,0,(int)length);
        return path.StartsWith(@"\\?\",StringComparison.Ordinal) ? path[4..] : path;
    }

    internal static void Check(int hr)
    {
        if (hr<0) throw new IOException($"Windows Cloud Files (0x{hr:X8})",hr);
    }
    internal static SafeFileHandle LockRoot(string path)
    {
        var h=CreateFileW(path,0x80,3,0,3,0x02200000,0);
        if(h.IsInvalid)
        {
            int error=Marshal.GetLastWin32Error();
            h.Dispose();
            if(error is 2 or 3) throw new DirectoryNotFoundException();
            throw new IOException("Cannot inspect folder",unchecked((int)(0x80070000 | (uint)error)));
        }
        return h;
    }
    internal static void RequireSingleLink(SafeFileHandle handle)
    {
        var info=new byte[52];
        if(!GetFileInformationByHandle(handle,info) || BitConverter.ToUInt32(info,40)!=1)
            throw new InvalidOperationException(CloudFolder.LocalOnly);
    }

    private static string Identity(byte[] info)=>
        Convert.ToHexString(info,28,4)+Convert.ToHexString(info,44,8)+Convert.ToHexString(info,4,8);

    internal static string RootIdentity(SafeFileHandle handle)
    {
        var info=new byte[52];
        if(!GetFileInformationByHandle(handle,info) || (info[0]&0x10)==0) throw new IOException();
        return Identity(info);
    }

    // Metadata-only access works with a deny-read writer. No data are read
    // through this handle. The snapshot itself still requires normal read ACLs.
    internal static string WaitIdentity(string path)
    {
        using var handle=CreateFileW(path,0,7,0,3,0x00200000,0);
        var info=new byte[52];
        if(handle.IsInvalid || !GetFileInformationByHandle(handle,info) || (info[0]&0x10)!=0)
            throw new IOException();
        return Identity(info);
    }

    internal static string OrdinaryIdentity(string path)
    {
        using var handle=CreateFileW(path,0,7,0,3,0x00200000,0);
        if(handle.IsInvalid) throw new IOException("Cannot inspect file",Marshal.GetHRForLastWin32Error());
        return OrdinaryIdentity(handle);
    }

    internal static string OrdinaryIdentity(SafeFileHandle handle)
    {
        var info=new byte[52];
        const uint excluded=2|4|16|0x400|0x1000|0x40000|0x400000;
        if(!GetFileInformationByHandle(handle,info) || (BitConverter.ToUInt32(info,0)&excluded)!=0 ||
            BitConverter.ToUInt32(info,40)!=1) throw new IOException();
        return Identity(info);
    }

    internal static bool IsCloudPath(string path)
    {
        var buffer=new byte[8192];
        return CfGetSyncRootInfoByPath(path,1,buffer,buffer.Length,out _)>=0;
    }

    internal static bool? Owns(string root,string scope)
    {
        var buffer=new byte[4096];
        if(CfGetSyncRootInfoByPath(root,1,buffer,buffer.Length,out int used)<0) return null;
        var tag=SHA256.HashData(Encoding.UTF8.GetBytes("TFS-cloud-1/"+scope));
        // CF_SYNC_ROOT_STANDARD_INFO, including both 256-WCHAR arrays.
        return used>=1056+tag.Length && BitConverter.ToInt32(buffer,1052)==tag.Length &&
            tag.AsSpan().SequenceEqual(buffer.AsSpan(1056,tag.Length));
    }

    internal static void Register(string root,string scope,bool selected=false,bool reconnect=false)
    {
        if(Owns(root,scope) is bool owned)
        {
            if(!owned) throw new IOException("Foreign sync root");
            return;
        }
        if(reconnect) throw new IOException("Missing sync root");
        if(!selected && Directory.EnumerateFileSystemEntries(root).Any()) throw new IOException("Unregistered folder contains files");
        byte[] tag=SHA256.HashData(Encoding.UTF8.GetBytes("TFS-cloud-1/"+scope));
        var pin=GCHandle.Alloc(tag,GCHandleType.Pinned);
        try
        {
            var reg=new Registration { Size=Marshal.SizeOf<Registration>(),Name="NoTFS",Version="1.0",
                Provider=ProviderId,Root=pin.AddrOfPinnedObject(),RootLength=tag.Length };
            // FULL hydration, eagerly populated names, no auto-dehydration or hardlinks.
            var policies=new Policies { Size=Marshal.SizeOf<Policies>(),Hydration=2,Population=3,InSync=0x100 };
            Check(CfRegisterSyncRoot(root,reg,policies,6));
        }
        finally { pin.Free(); }
    }

    internal static void Create(string root,string name,string key,long bytes,long date)
    {
        var id=Encoding.ASCII.GetBytes(key);
        var pin=GCHandle.Alloc(id,GCHandleType.Pinned);
        try
        {
            long time=DateTimeOffset.FromUnixTimeSeconds(date).ToFileTime();
            var file=new Placeholder {Name=name,Size=bytes,Creation=time,Access=time,Write=time,Change=time,
                Attributes=0x80,Flags=2,Identity=pin.AddrOfPinnedObject(),Length=id.Length};
            Check(CfCreatePlaceholders(root,ref file,1,1,out int created));
            Check(file.Result);
            if(created!=1) throw new IOException();
            File.WriteAllText(Path.Combine(root,name)+":Zone.Identifier","[ZoneTransfer]\r\nZoneId=3\r\n");
        }
        finally { pin.Free(); }
    }

    internal static void Transfer(CallbackInfo info,long start,long count,IntPtr data,int status=0)
    {
        var op=new Operation {Size=Marshal.SizeOf<Operation>(),Connection=info.Connection,Transfer=info.Transfer,Request=info.Request};
        var args=new Data {Size=40,Buffer=data,Offset=start,Length=count,Status=status};
        Check(CfExecute(op,args));
    }

    internal readonly record struct State(string? Identity,bool InSync,bool Offline,bool Pinned,long Size,bool Modified=false);
    internal static State Inspect(SafeFileHandle h)
    {
        byte[] info=new byte[52],tag=new byte[8];
        if(!GetFileInformationByHandle(h,info) || !GetFileInformationByHandleEx(h,9,tag,8) ||
            BitConverter.ToInt32(info,40)!=1 || (BitConverter.ToInt32(info,0)&0x10)!=0)
            throw new IOException();
        long size=((long)BitConverter.ToUInt32(info,32)<<32) | BitConverter.ToUInt32(info,36);
        int attributes=BitConverter.ToInt32(tag);
        if((attributes&0x400)==0) return new(null,false,false,false,size);
        if((BitConverter.ToUInt32(tag,4)&0xffff0fff)!=0x9000001a) throw new IOException("Unexpected reparse point");
        var data=new byte[4096+64];
        // CF_PLACEHOLDER_STANDARD_INFO puts four 64-bit sizes before the
        // basic fields. ModifiedDataSize distinguishes a write from a rename
        // even when an editor restores the old timestamp and file length.
        const int standard=1,modified=16,pinState=32,inSync=36,idLength=56,idStart=60;
        Check(CfGetPlaceholderInfo(h,standard,data,data.Length,out int used));
        int length=BitConverter.ToInt32(data,idLength);
        if(length!=64 || used<idStart+length) throw new IOException("Unknown placeholder");
        return new(Encoding.ASCII.GetString(data,idStart,length),BitConverter.ToInt32(data,inSync)==1,
            (attributes&0x441000)!=0,BitConverter.ToInt32(data,pinState)==1,size,BitConverter.ToInt64(data,modified)!=0);
    }

    internal static State Inspect(string path)
    {
        using var h=CreateFileW(path,0x80,7,0,3,0x00200000,0);
        if(h.IsInvalid) throw new IOException("Cannot inspect file",Marshal.GetHRForLastWin32Error());
        return Inspect(h);
    }

    internal static bool Busy(IOException error) =>
        error.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021);

    // Probe without reading bytes or hydrating an offline placeholder.
    internal static bool InUse(string path,bool exclusive)
    {
        using var h=CreateFileW(path,0x80000000,exclusive?0:1,0,3,0x00200000,0);
        if(h.IsInvalid)
        {
            var error=new IOException("Cannot inspect file",Marshal.GetHRForLastWin32Error());
            if(Busy(error)) return true;
            throw error;
        }
        if(exclusive) return false;
        using var stream=new FileStream(h,FileAccess.Read);
        try { stream.Lock(0,long.MaxValue); }
        catch(IOException e) when(Busy(e)) { return true; }
        return false;
    }

    // Writing Zone.Identifier also updates the main stream's timestamp.
    internal static void RestoreCatalogDate(string path,string key,long date)
    {
        var utc=DateTimeOffset.FromUnixTimeSeconds(date).UtcDateTime;
        if(File.GetLastWriteTimeUtc(path)==utc) return;
        using var h=CreateFileW(path,0x180,1,0,3,0x00200000,0);
        if(h.IsInvalid) return;
        var state=Inspect(h);
        if(!state.Offline || !state.InSync || state.Identity!=key) return;
        File.SetLastWriteTimeUtc(h,utc);
        Mark(h,key);
    }

    internal static FileStream Exclusive(string path)
    {
        var h=CreateFileW(path,0xc0000000,0,0,3,0x00200000,0);
        try
        {
            if(h.IsInvalid) throw new IOException("File in use",Marshal.GetHRForLastWin32Error());
            if(Inspect(h).Offline) throw new IOException();
            return new FileStream(h,FileAccess.ReadWrite);
        }
        catch { h.Dispose(); throw; }
    }

    internal static void Mark(SafeFileHandle h,string key,bool synced=true)
    {
        var id=Encoding.ASCII.GetBytes(key);
        var current=Inspect(h);
        // After an in-place edit Windows can retain the original fetch length.
        var metadata=new Metadata{Size=current.Size};
        Check(current.Identity==null ? CfConvertToPlaceholder(h,id,id.Length,synced?1:0,0,0)
            : CfUpdatePlaceholder(h,in metadata,id,id.Length,0,0,synced?2:64,0,0));
    }
    internal static void Advance(string path,string previous,string key,CloudDoc doc,bool offlineOnly)
    {
        using var h=CreateFileW(path,0x180,0,0,3,0x00200000,0);
        if(h.IsInvalid) throw new IOException("File in use",Marshal.GetHRForLastWin32Error());
        var state=Inspect(h);
        if(state.Identity!=previous || !state.InSync || state.Pinned || offlineOnly && !state.Offline)
            throw new IOException();
        var metadata=new Metadata{Write=DateTimeOffset.FromUnixTimeSeconds(doc.Date).ToFileTime(),Size=doc.Size};
        var id=Encoding.ASCII.GetBytes(key);
        // Verify in sync, mark in sync and invalidate the old data in a single Windows operation.
        Check(CfUpdatePlaceholder(h,in metadata,id,id.Length,0,0,1|2|4,0,0));
    }
    internal static void Evict(SafeFileHandle h,string key)
    {
        var file=Inspect(h);
        if(file.Identity!=key || file.Offline || !file.InSync || file.Pinned) throw new IOException();
        Check(CfDehydratePlaceholder(h,0,-1,0,0));
    }
}
