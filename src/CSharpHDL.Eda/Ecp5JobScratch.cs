using System.ComponentModel;
using System.Runtime.InteropServices;
using static CSharpHDL.Eda.EdaJobFiles;

namespace CSharpHDL.Eda;

/// <summary>Exclusive attempt scratch, distinct from the fixed artifact inventory.</summary>
internal static class Ecp5JobScratch
{
    private readonly record struct Entry(bool Directory,long Bytes);
    // Qualified Darwin lstat layout: mode_t at4, nlink_t at6, off_t at96.
    [DllImport("libc",EntryPoint="lstat",SetLastError=true)] private static extern int Stat(string path,IntPtr data);
    private static Entry? Observe(string path,bool descendant)
    {
        RejectLinks(path);if(!OperatingSystem.IsMacOS())throw Error("HostUnqualified");IntPtr data=Marshal.AllocHGlobal(512);
        try
        {
            if(Stat(path,data)!=0)
            {
                int error=Marshal.GetLastPInvokeError();
                if(error is 2 or 20)
                {
                    if(descendant)return null;
                    if(error==2)throw new FileNotFoundException("Owned scratch root is missing.");
                    throw new DirectoryNotFoundException("Owned scratch root is missing.");
                }
                if(error is 1 or 13)throw new UnauthorizedAccessException("Owned scratch metadata is inaccessible.");
                throw new IOException("Owned scratch metadata read failed.",new Win32Exception(error));
            }
            int mode=unchecked((ushort)Marshal.ReadInt16(data,4)),links=unchecked((ushort)Marshal.ReadInt16(data,6));
            if((mode&0xf000)==0xa000)throw Error("Redirect");
            if((mode&0xf000)==0x4000)
            {if(!descendant&&links==0)throw new DirectoryNotFoundException("Owned scratch root was removed.");return new(true,0);}
            long size=Marshal.ReadInt64(data,96);
            // lstat can resolve a regular scratch descendant immediately before
            // unlink drops its link count to zero. Charge the observed bytes;
            // this grants no authority to a still-linked alias or output file.
            if(descendant&&(mode&0xf000)==0x8000&&links==0)return new(false,size);
            if((mode&0xf000)!=0x8000||links!=1)
                throw new EdaJobException("UnownedFile","Owned scratch entry rejected: mode=0x"+mode.ToString("x4")+", nlink="+links+", bytes="+size+", leaf="+System.Text.Json.JsonSerializer.Serialize(Path.GetFileName(path))+".");
            return new(false,size);
        }
        finally{Marshal.FreeHGlobal(data);}
    }
    internal static void Check(string root,long max)
        =>_=Measure(root,max);
    internal static long Measure(string root,long max)
    {
        void RootPresent()
        {if(Observe(root,false) is not{Directory:true})throw Error("ScratchLimit");}
        RootPresent();long bytes=0;int count=0;
        void ChargeFile(Entry entry)
        {if(entry.Bytes<0||entry.Bytes>max-bytes)throw Error("ScratchLimit");bytes+=entry.Bytes;}
        void Visit(string path,int depth)
        {
            if(++count>1024)throw Error("ScratchLimit");var entry=Observe(path,true);
            if(entry is not Entry present)return;
            if(present.Directory)Walk(path,depth);else ChargeFile(present);
        }
        void Walk(string dir,int depth)
        {
            if(depth>12)throw Error("ScratchLimit");
            while(true)
            {
                try
                {
                    foreach(string path in Directory.EnumerateFileSystemEntries(dir))Visit(path,depth+1);
                    return;
                }
                catch(FileNotFoundException)when(depth>0){}
                catch(DirectoryNotFoundException)when(depth>0){}
                // An enumerated child directory may vanish or change type.
                // Reclassify from a new native snapshot and charge another
                // observation; never discard a generic IO/permission failure.
                if(++count>1024)throw Error("ScratchLimit");var current=Observe(dir,true);
                if(current is not Entry present)return;
                if(!present.Directory){ChargeFile(present);return;}
            }
        }
        Walk(root,0);RootPresent();return bytes;
    }
}
