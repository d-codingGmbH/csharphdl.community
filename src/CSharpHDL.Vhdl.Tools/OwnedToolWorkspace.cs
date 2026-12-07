using CSharpHDL.Protocol;

namespace CSharpHDL.Vhdl.Tools;

internal sealed class OwnedToolWorkspace:IDisposable
{
    internal string Path{get;}
    private readonly HashSet<string> files=new(StringComparer.Ordinal);
    private bool preserve;
    internal OwnedToolWorkspace(string root)
    {
        root=System.IO.Path.GetFullPath(root);RejectLinks(root);string marker=System.IO.Path.Combine(root,"tool-root.json");
        if(Directory.Exists(root)&&!File.Exists(marker)&&Directory.EnumerateFileSystemEntries(root).Any())throw new ToolFailure("UnownedWorkRoot","A nonempty unowned tool root cannot be adopted.",VhdlStatus.OwnershipMismatch);
        Directory.CreateDirectory(root);string binding=VhdlToolProfile.Hash(System.Text.Encoding.UTF8.GetBytes(root));
        if(!File.Exists(marker))
        {
            try{using var f=new FileStream(marker,FileMode.CreateNew,FileAccess.Write,FileShare.None);f.Write(System.Text.Encoding.UTF8.GetBytes("{\"schema\":\"chdl.vhdl.tool-root.v1\",\"binding\":\""+binding+"\"}"));f.Flush(true);}
            catch(IOException)when(File.Exists(marker)){}
        }
        RejectLinks(marker);if(new FileInfo(marker).Length>1024)throw new ToolFailure("WorkRootMarker","Malformed owned work root marker.",VhdlStatus.OwnershipMismatch);
        byte[] markerBytes;var initialization=System.Diagnostics.Stopwatch.StartNew();
        while(true){try{markerBytes=File.ReadAllBytes(marker);break;}catch(IOException)when(initialization.ElapsedMilliseconds<1000){Thread.Sleep(10);}}
        var m=CanonicalJson.Parse(markerBytes);if(m.ValueKind!=System.Text.Json.JsonValueKind.Object||m.EnumerateObject().Count()!=2||m.GetProperty("schema").GetString()!="chdl.vhdl.tool-root.v1"||m.GetProperty("binding").GetString()!=binding)throw new ToolFailure("WorkRootMarker","Work root binding differs from configured resource.",VhdlStatus.OwnershipMismatch);
        Path=System.IO.Path.Combine(root,"task-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(Path);
    }
    internal void Write(string relative,byte[] bytes)
    {
        VhdlWire.CheckPath(relative);string full=System.IO.Path.Combine(Path,relative);RejectLinks(full);Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
        using var f=new FileStream(full,FileMode.CreateNew,FileAccess.Write,FileShare.None);f.Write(bytes);f.Flush(true);files.Add(relative);
    }
    internal void Expect(string relative)=>files.Add(relative);
    internal void ReserveDirectory(string relative){VhdlWire.CheckPath(relative);Directory.CreateDirectory(System.IO.Path.Combine(Path,relative));files.Add(relative+"/");}
    internal void ReserveToolTemporaryDirectory(){Directory.CreateDirectory(System.IO.Path.Combine(Path,"tool-tmp"));files.Add("tool-tmp/");}
    internal void PreserveForRecovery()=>preserve=true;
    public void Dispose()
    {
        if(preserve||!Directory.Exists(Path))return;int count=0;void Check(string directory,int depth)
        {
            RejectLinks(directory);if(depth>16)throw new ToolFailure("WorkRecovery","Unknown owned work depth is preserved.",VhdlStatus.Incomplete);
            foreach(string p in Directory.EnumerateFileSystemEntries(directory))
            {RejectLinks(p);if(++count>1024)throw new ToolFailure("WorkRecovery","Unknown owned work count is preserved.",VhdlStatus.Incomplete);string rel=System.IO.Path.GetRelativePath(Path,p).Replace(System.IO.Path.DirectorySeparatorChar,'/');bool toolTemporary=files.Any(f=>f.EndsWith("/",StringComparison.Ordinal)&&rel.StartsWith(f,StringComparison.Ordinal));if(Directory.Exists(p)){if(!toolTemporary&&!files.Any(f=>f.StartsWith(rel+"/",StringComparison.Ordinal)))throw new ToolFailure("WorkRecovery","Unknown work directory is preserved.",VhdlStatus.Incomplete);Check(p,depth+1);}else if(!toolTemporary&&!files.Contains(rel))throw new ToolFailure("WorkRecovery","Unknown work file is preserved.",VhdlStatus.Incomplete);}
        }
        Check(Path,0);Directory.Delete(Path,true);
    }
    internal static void RejectLinks(string path)
    {
        string? cursor=path;
        while(cursor is not null)
        {
            try
            {
                if(new FileInfo(cursor).LinkTarget is not null||(File.GetAttributes(cursor)&FileAttributes.ReparsePoint)!=0)
                    throw new ToolFailure("WorkRedirected","Redirected work ancestors/payloads are not admitted.",VhdlStatus.OwnershipMismatch);
            }
            // A tool may atomically replace or unlink a temporary entry while
            // its workspace is monitored. Missing entries still require every
            // ancestor to be checked; other I/O and permission failures remain
            // failures, and LinkTarget also detects dangling symbolic links.
            catch(FileNotFoundException){}
            catch(DirectoryNotFoundException){}
            cursor=System.IO.Path.GetDirectoryName(cursor);
        }
    }
}
