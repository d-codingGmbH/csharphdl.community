using System.Runtime.InteropServices;
using System.Text.Json;

namespace CSharpHDL.ReferenceWorkflows;

/// <summary>Live R1 work accounting only. Immutable artifacts are still read and
/// hashed strictly after producers stop. No public/wire hook or ownership proof.</summary>
internal static class OwnedWork
{
    private readonly record struct Entry(bool Directory,long Bytes,uint Device,ulong Inode);
    // Same qualified Darwin layout used by the unchanged Ecp5JobScratch:
    // mode_t@4,nlink_t@6,off_t@96; device@0/inode@8 bind the owned root.
    [DllImport("libc",EntryPoint="lstat",SetLastError=true)]private static extern int Stat(string path,IntPtr data);

    internal static long Measure(string root,long maxBytes,int maxEntries,int maxDepth,CancellationToken token,
        string codePrefix,Action<string>? afterListedForTests=null,Action<string>? beforeEnumerateForTests=null)
    {
        token.ThrowIfCancellationRequested();
        if(!OperatingSystem.IsMacOS()||RuntimeInformation.ProcessArchitecture!=Architecture.Arm64)
            throw Functional.Error(codePrefix+"Observation","Live R1 work accounting requires the qualified Darwin arm64 layout.");
        if(maxBytes<0||maxEntries<0||maxDepth<0)throw new ArgumentOutOfRangeException(nameof(maxBytes));
        root=Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));long bytes=0;int count=0;
        FunctionalException Error(string suffix,string path,int errno,string detail)
            =>Functional.Error(codePrefix+suffix,detail+" errno="+errno+" path="+JsonSerializer.Serialize(path)+".");
        Entry? Snapshot(string path,bool descendant)
        {
            token.ThrowIfCancellationRequested();IntPtr data=Marshal.AllocHGlobal(512);
            try
            {
                if(Stat(path,data)!=0)
                {
                    int errno=Marshal.GetLastPInvokeError();
                    if(descendant&&errno is 2 or 20)return null;
                    throw Error(descendant?"Observation":"Root",path,errno,"Native live work metadata is unavailable");
                }
                int mode=unchecked((ushort)Marshal.ReadInt16(data,4)),links=unchecked((ushort)Marshal.ReadInt16(data,6));
                uint device=unchecked((uint)Marshal.ReadInt32(data,0));ulong inode=unchecked((ulong)Marshal.ReadInt64(data,8));
                if((mode&0xf000)==0xa000)throw Error("Link",path,0,"A symbolic link cannot join owned work");
                if((mode&0xf000)==0x4000)
                {
                    if(!descendant&&links==0)throw Error("Root",path,2,"The owned root was removed");
                    return new(true,0,device,inode);
                }
                long size=Marshal.ReadInt64(data,96);
                // A listed regular descendant may be unlinked just after the
                // successful snapshot. Its observed bytes are still charged.
                if((mode&0xf000)!=0x8000||links!=1&&!(descendant&&links==0))
                    throw Error("Link",path,0,"Unsupported owned file kind/alias: mode=0x"+mode.ToString("x4")+", nlink="+links+", bytes="+size);
                return new(false,size,device,inode);
            }
            finally{Marshal.FreeHGlobal(data);}
        }
        void Charge(Entry entry,string path)
        {if(entry.Bytes<0||entry.Bytes>maxBytes-bytes)throw Error("Limit",path,0,"Observed file bytes exceed the selected work cap");bytes+=entry.Bytes;}
        void Count(string path)
        {token.ThrowIfCancellationRequested();if(++count>maxEntries)throw Error("Limit",path,0,"Live entries/resnapshots exceed the selected work cap");}
        Entry Root()
        {
            // Check every ancestor natively, including when a descendant was
            // removed. Final-component lstat alone would follow parent links.
            for(string? cursor=root;cursor is not null;cursor=Path.GetDirectoryName(cursor))
                if(Snapshot(cursor,false) is not{Directory:true})throw Error("Root",cursor,20,"The owned root/ancestor is not a directory");
            return Snapshot(root,false)!.Value;
        }
        Entry? Observe(string path)
        {
            for(string? parent=Path.GetDirectoryName(path);parent is not null&&parent!=root;parent=Path.GetDirectoryName(parent))
            {
                if(!parent.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.Ordinal))throw Error("Root",path,0,"A live path escaped its owned root");
                var ancestor=Snapshot(parent,true);if(ancestor is null)return null;
                if(!ancestor.Value.Directory){Charge(ancestor.Value,parent);return null;}
            }
            _=Root();
            return Snapshot(path,true);
        }
        void Visit(string path,int depth)
        {
            Count(path);afterListedForTests?.Invoke(path);var entry=Observe(path);
            if(entry is not Entry present)return;
            if(present.Directory)Walk(path,depth);else Charge(present,path);
        }
        void Walk(string directory,int depth)
        {
            if(depth>maxDepth)throw Error("Limit",directory,0,"Live directory depth exceeds the selected work cap");
            while(true)
            {
                token.ThrowIfCancellationRequested();
                var before=depth==0?Snapshot(directory,false):Observe(directory);
                if(before is null)return;
                if(!before.Value.Directory){if(depth==0)throw Error("Root",directory,20,"The root changed type");Charge(before.Value,directory);return;}
                try
                {
                    beforeEnumerateForTests?.Invoke(directory);
                    foreach(string path in Directory.EnumerateFileSystemEntries(directory))Visit(path,depth+1);
                    return;
                }
                catch(IOException error)when(depth>0&&(error is FileNotFoundException or DirectoryNotFoundException||(error.HResult&0xffff) is 2 or 20))
                {
                    // Only known vanished/type-transition descendants are
                    // reclassified. Each repeat consumes the same finite entry
                    // budget; permissions and unrelated I/O are never ignored.
                    Count(directory);var now=Observe(directory);if(now is null)return;
                    if(!now.Value.Directory){Charge(now.Value,directory);return;}
                }
                catch(Exception error)when(error is IOException or UnauthorizedAccessException)
                {throw Error(depth==0?"Root":"Observation",directory,error.HResult&0xffff,"Live directory enumeration failed: "+error.GetType().Name);}
            }
        }
        Entry initial=Root();Walk(root,0);Entry final=Root();
        if(initial.Device!=final.Device||initial.Inode!=final.Inode)throw Error("Root",root,0,"The owned root identity changed during observation");
        return bytes;
    }
}
