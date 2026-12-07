using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace CSharpHDL.Eda;

/// <summary>Narrow immutable qualified-host prerequisites. These system files
/// may have system hardlink aliases; they are never owned build outputs.</summary>
internal static class ReadOnlyHostExecutable
{
    internal sealed record Identity(string Path,uint Device,ulong Inode,int Mode,int Links,int Owner,int Group,long Bytes,long ModifiedTicks,string Sha256);
    private sealed record StatIdentity(uint Device,ulong Inode,int Mode,int Links,int Owner,int Group,long Bytes,long ModifiedTicks);
    [DllImport("libc",EntryPoint="lstat",SetLastError=true)]private static extern int Stat(string path,IntPtr data);
    internal static bool Selected(string path)=>path is "/usr/bin/cc" or "/usr/bin/xcrun";
    private static StatIdentity Observe(string path)
    {
        if(!OperatingSystem.IsMacOS()||!Selected(path))throw EdaJobFiles.Error("R1HostExecutable");
        EdaJobFiles.RejectLinks(path);IntPtr data=Marshal.AllocHGlobal(512);
        try
        {
            if(Stat(path,data)!=0)throw EdaJobFiles.Error("R1HostExecutable");
            int mode=unchecked((ushort)Marshal.ReadInt16(data,4)),links=unchecked((ushort)Marshal.ReadInt16(data,6));
            int owner=Marshal.ReadInt32(data,16),group=Marshal.ReadInt32(data,20);var file=new FileInfo(path);
            if((mode&0xf000)!=0x8000||(mode&0x12)!=0||owner!=0||links<1||file.Length is <1 or >1048576)
                throw EdaJobFiles.Error("R1HostExecutable");
            return new(unchecked((uint)Marshal.ReadInt32(data,0)),unchecked((ulong)Marshal.ReadInt64(data,8)),mode,links,owner,group,file.Length,file.LastWriteTimeUtc.Ticks);
        }
        finally{Marshal.FreeHGlobal(data);}
    }
    internal static Identity Capture(string path,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();var before=Observe(path);using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using(var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read))
        {
            byte[] buffer=new byte[65536];long bytes=0;int count;
            while((count=stream.Read(buffer))!=0){token.ThrowIfCancellationRequested();bytes+=count;if(bytes>before.Bytes)throw EdaJobFiles.Error("R1HostExecutableChanged");hash.AppendData(buffer,0,count);}
            if(bytes!=before.Bytes)throw EdaJobFiles.Error("R1HostExecutableChanged");
        }
        if(Observe(path)!=before)throw EdaJobFiles.Error("R1HostExecutableChanged");
        return new(path,before.Device,before.Inode,before.Mode,before.Links,before.Owner,before.Group,before.Bytes,before.ModifiedTicks,
            Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant());
    }
}
