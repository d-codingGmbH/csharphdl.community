using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using CSharpHDL.Protocol;
using static CSharpHDL.Eda.EdaJobFiles;

namespace CSharpHDL.Eda;

/// <summary>Explicit trusted installation registration, never deserialized from a user plan.
/// Registration and rereads do not execute or install tools.</summary>
public sealed class Ecp5JobRegistration
{
    public const string NativeProfileHash="7970735c399502f1b0e675779c5a66f5d40aa83538972147087e0e17739fc9b0";
    private const string ArchiveHash="bb0be778d91691bec8406bd7c090db3ebbdbc05d09e52cf8f01a7f560808e1d9";
    private const string StaClosureHash="ec2f45dffacfc68e4569c3c88bdcd77e1268d562449c45439daa65c068d8afdf";
    private const string PinHash="1035ba65087d49d84351898398a4c621a1b098e38486229cd698db6c4ccd0977";
    private const string TimingHash="adb7b2617eb3d3d214752b042e29caef504de70ea290221a4498d89a596bd3d1";
    private const string DotnetHash="09448be14f72ee40d5ddaaf6039e9103c1dfdab1b975982aa68b537c4fad4a9b";
    private readonly Ecp5InstalledRoots roots;
    private readonly Dictionary<string,string> runtime;
    private readonly Dictionary<string,string> host;
    private readonly Dictionary<string,string> binaries;
    public string Identity{get;}
    public string ManagedClosureHash{get;}
    public string RuntimeClosureHash{get;}
    internal string ManagedHost=>Join(roots.ManagedHostRoot,"CSharpHDL.Eda.ToolHost.dll");
    internal string OpenSta=>Join(roots.OpenStaRoot,"prefix/bin/sta");
    internal string Dotnet=>Join(roots.DotnetRoot,"dotnet");
    internal string TimingDatabase=>Join(roots.OssRoot,"share/trellis/database/ECP5/timing/speed_6/cells.json");
    internal string TclLibrary=>Join(roots.OpenStaRoot,"prefix/lib/tcl8.6");
    internal string OssBin=>Join(roots.OssRoot,"bin");
    internal string DotnetDirectory=>roots.DotnetRoot;
    internal string OssDirectory=>roots.OssRoot;
    private Ecp5JobRegistration(Ecp5InstalledRoots roots,Dictionary<string,string> runtime,Dictionary<string,string> host,Dictionary<string,string> binaries)
    {
        this.roots=roots;this.runtime=runtime;this.host=host;this.binaries=binaries;
        RuntimeClosureHash=SnapshotIdentity(runtime);
        ManagedClosureHash=CanonicalJson.Hash(CanonicalJson.Parse(JsonSerializer.Serialize(host.OrderBy(p=>p.Key,StringComparer.Ordinal).Select(p=>new{path=p.Key,sha256=p.Value}))));
        Identity=CanonicalJson.Hash(CanonicalJson.Parse(JsonSerializer.Serialize(new{schema="chdl.eda.ecp5-registration.v1",
            rootPathsHash=Ecp5BoardBinding.HashText(JsonSerializer.Serialize(roots)),archiveHash=ArchiveHash,staClosureHash=StaClosureHash,nativeProfileHash=NativeProfileHash,runtime,host,binaries,managedClosureHash=ManagedClosureHash})));
    }
    public static Ecp5JobRegistration CreateSelected(Ecp5InstalledRoots roots,CancellationToken token=default)
    {
        ValidateHost();
        ArgumentNullException.ThrowIfNull(roots);
        roots=roots with{OssRoot=Full(roots.OssRoot),OssArchive=Full(roots.OssArchive),OpenStaRoot=Full(roots.OpenStaRoot),DotnetRoot=Full(roots.DotnetRoot),ManagedHostRoot=Full(roots.ManagedHostRoot)};
        VerifyOss(roots,token);VerifySta(roots,token);
        if(FileHash(Join(roots.DotnetRoot,"dotnet"),134217728,token)!=DotnetHash)throw Error("RuntimeChanged");
        var runtime=CaptureRuntime(roots.DotnetRoot,token);
        var host=new Dictionary<string,string>(StringComparer.Ordinal);
        RejectLinks(roots.ManagedHostRoot);
        foreach(string file in Directory.EnumerateFiles(roots.ManagedHostRoot).Where(p=>p.EndsWith(".dll",StringComparison.Ordinal)||p.EndsWith(".json",StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {if(host.Count>=64)throw Error("RuntimeClosureLimit");host.Add(Path.GetFileName(file),FileHash(file,16777216,token));}
        foreach(string required in new[]{"CSharpHDL.Eda.ToolHost.dll","CSharpHDL.Eda.ToolHost.deps.json","CSharpHDL.Eda.ToolHost.runtimeconfig.json","CSharpHDL.Eda.dll","CSharpHDL.Protocol.dll","CSharpHDL.Model.dll","CSharpHDL.Verilog.dll"})
            if(!host.ContainsKey(required))throw Error("RunnableHostMissing");
        if(host["CSharpHDL.Eda.dll"]!=FileHash(typeof(Ecp5JobRegistration).Assembly.Location,16777216,token))throw Error("ControllerHostMismatch");
        var binaries=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(string name in new[]{"yosys","nextpnr-ecp5","ecppack"})binaries.Add(name,FileHash(Join(roots.OssRoot,"libexec/"+name),134217728,token));
        binaries.Add("opensta",FileHash(Join(roots.OpenStaRoot,"prefix/bin/sta"),16777216,token));
        return new(roots,runtime,host,binaries);
    }
    internal void Validate(EdaDocument passive,CancellationToken token)
    {
        ValidateHost();
        var c=passive.Data.GetProperty("context");
        if(c.GetProperty("nativeToolProfileHash").GetString()!=NativeProfileHash||c.GetProperty("pinDatabaseHash").GetString()!=PinHash||c.GetProperty("timingDatabaseHash").GetString()!=TimingHash)
            throw Error("SelectedProfileMismatch");
        ValidateInstalledClosures(token);
        var request=CanonicalJson.Parse(passive.Data.GetProperty("files").EnumerateArray().Single(f=>f.GetProperty("logicalPath").GetString()=="planning/request.json").GetProperty("content").GetString()!,131072);
        foreach(var tool in request.GetProperty("tools").EnumerateArray())
        {
            string id=tool.GetProperty("id").GetString()!,relative=tool.GetProperty("relativePath").GetString()!;
            string root=id switch{"yosys" or "nextpnr" or "ecppack"=>roots.OssRoot,"opensta"=>roots.OpenStaRoot,"dotnet"=>roots.DotnetRoot,"managed-adapter"=>roots.ManagedHostRoot,_=>throw Error("WorkerUnavailable")};
            if(tool.GetProperty("state").GetString()!="Available"||tool.GetProperty("sha256").ValueKind!=JsonValueKind.String||FileHash(Join(root,relative),134217728,token)!=tool.GetProperty("sha256").GetString())throw Error("RegisteredToolChanged");
        }
    }
    // Additive physical-reference families reuse exactly the installation checks;
    // they must supply their own source/plan admission, never a fake passive plan.
    internal void ValidateInstallation(CancellationToken token)
    {ValidateHost();ValidateInstalledClosures(token);}
    private void ValidateInstalledClosures(CancellationToken token)
    {VerifyOss(roots,token);VerifySta(roots,token);ValidateRuntime(token);}
    internal void ValidateRuntime(CancellationToken token)
    {
        VerifyRuntimeClosureIdentity(roots.DotnetRoot,RuntimeClosureHash,token);
        var current=Directory.EnumerateFiles(roots.ManagedHostRoot).Where(p=>p.EndsWith(".dll",StringComparison.Ordinal)||p.EndsWith(".json",StringComparison.Ordinal)).Select(Path.GetFileName).ToHashSet(StringComparer.Ordinal);
        if(!current.SetEquals(host.Keys))throw Error("RunnableHostChanged");
        foreach(var pair in host)if(FileHash(Join(roots.ManagedHostRoot,pair.Key),16777216,token)!=pair.Value)throw Error("RunnableHostChanged");
    }
    internal (string Path,string Hash) Tool(string id)=>id switch
    {
        "yosys"=>(Join(roots.OssRoot,"libexec/yosys"),binaries["yosys"]),
        "nextpnr"=>(Join(roots.OssRoot,"libexec/nextpnr-ecp5"),binaries["nextpnr-ecp5"]),
        "ecppack"=>(Join(roots.OssRoot,"libexec/ecppack"),binaries["ecppack"]),
        "opensta"=>(OpenSta,binaries["opensta"]),"dotnet"=>(Dotnet,DotnetHash),_=>throw Error("WorkerUnavailable")
    };
    internal object PublicBindings=>new{registrationHash=Identity,managedClosureHash=ManagedClosureHash,actualInvocations=new[]{"yosys","nextpnr","ecppack","opensta","dotnet"}.Select(id=>new{id,relativePath=id is "yosys" or "nextpnr" or "ecppack"?"libexec/"+(id=="nextpnr"?"nextpnr-ecp5":id):id=="opensta"?"prefix/bin/sta":"dotnet",sha256=Tool(id).Hash})};
    /// <summary>Read-only content/set identity. This helper alone grants no SDK or native execution qualification.</summary>
    public static string ReadRuntimeClosureIdentity(string root,CancellationToken token=default)=>SnapshotIdentity(CaptureRuntime(Full(root),token));
    public static void VerifyRuntimeClosureIdentity(string root,string independentlyRetained,CancellationToken token=default)
    {if(ReadRuntimeClosureIdentity(root,token)!=independentlyRetained)throw Error("RuntimeChanged");}
    private static Dictionary<string,string> CaptureRuntime(string root,CancellationToken token)
    {var result=Snapshot(root,["host","shared/Microsoft.NETCore.App"],2048,1073741824,token);result.Add("dotnet",FileHash(Join(root,"dotnet"),134217728,token));return result;}
    private static string SnapshotIdentity(Dictionary<string,string> snapshot)=>CanonicalJson.Hash(CanonicalJson.Parse(JsonSerializer.Serialize(snapshot.OrderBy(p=>p.Key,StringComparer.Ordinal).Select(p=>new{path=p.Key,identity=p.Value}))));
    private static string Full(string p){if(!Path.IsPathFullyQualified(p))throw Error("RegistrationRoot");p=Path.GetFullPath(p);RejectLinks(p);return p;}
    private static void ValidateHost()
    {
        if(!OperatingSystem.IsMacOS()||System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture!=System.Runtime.InteropServices.Architecture.Arm64)throw Error("HostUnqualified");
        VerifyHostVersionPlist(System.Text.Encoding.UTF8.GetString(Read("/System/Library/CoreServices/SystemVersion.plist",4096)));
    }
    private static void VerifyHostVersionPlist(string xml)
    {
        try
        {
            using var reader=XmlReader.Create(new StringReader(xml),new XmlReaderSettings{DtdProcessing=DtdProcessing.Ignore,XmlResolver=null,MaxCharactersInDocument=4096});
            var document=XDocument.Load(reader);var dictionary=document.Root?.Name=="plist"?document.Root.Element("dict"):null;
            var key=dictionary?.Elements("key").Single(k=>k.Value=="ProductVersion")??throw Error("HostVersionChanged");
            var value=key.ElementsAfterSelf().FirstOrDefault();
            if(value is null||value.Name!="string"||value.Value!="27.0.1")throw Error("HostVersionChanged");
        }
        catch(Exception e)when(e is XmlException or InvalidOperationException){throw Error("HostVersionChanged");}
    }
    internal static string Join(string root,string relative)
    {EdaOfflinePlanner.CheckPath(relative);string p=Path.GetFullPath(Path.Combine(root,relative));if(!p.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.Ordinal))throw Error("RegistrationPath");return p;}
    internal static string FileHash(string path,long max,CancellationToken token=default)
    {
        Regular(path);using var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);if(input.Length>max)throw Error("FileLimit");
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);byte[] b=new byte[65536];int n;long bytes=0;
        while((n=input.Read(b))>0){token.ThrowIfCancellationRequested();if((bytes+=n)>max)throw Error("FileLimit");hash.AppendData(b,0,n);}Regular(path);return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }
    private static Dictionary<string,string> Snapshot(string root,string[] dirs,int count,long max,CancellationToken token)
    {
        var result=new Dictionary<string,string>(StringComparer.Ordinal);long bytes=0;
        void Walk(string dir,int depth)
        {
            if(depth>16)throw Error("RuntimeClosureLimit");RejectLinks(dir);
            if(result.Count>=count)throw Error("RuntimeClosureLimit");result.Add(Path.GetRelativePath(root,dir).Replace('\\','/')+"/","directory");
            foreach(string p in Directory.EnumerateFileSystemEntries(dir))
            {
                token.ThrowIfCancellationRequested();RejectLinks(p);if(Directory.Exists(p))Walk(p,depth+1);else
                {if(result.Count>=count||(bytes+=new FileInfo(p).Length)>max)throw Error("RuntimeClosureLimit");result.Add(Path.GetRelativePath(root,p).Replace('\\','/'),FileHash(p,134217728,token));}
            }
        }
        foreach(string dir in dirs)Walk(Join(root,dir),0);return result;
    }
    private static void VerifyOss(Ecp5InstalledRoots roots,CancellationToken token)
    {
        if(!OperatingSystem.IsMacOS())throw Error("HostUnqualified");
        if(new FileInfo(roots.OssArchive).Length!=525260512||FileHash(roots.OssArchive,525260512,token)!=ArchiveHash)throw Error("RuntimeArchiveChanged");
        var expected=new HashSet<string>(StringComparer.Ordinal);int files=0,links=0;long expanded=0;
        using var input=File.OpenRead(roots.OssArchive);using var gzip=new GZipStream(input,CompressionMode.Decompress);using var reader=new TarReader(gzip);
        TarEntry? e;
        while((e=reader.GetNextEntry())is not null)
        {
            token.ThrowIfCancellationRequested();string name=e.Name.TrimEnd('/');
            if(name!="oss-cad-suite"&&!name.StartsWith("oss-cad-suite/",StringComparison.Ordinal))throw Error("RuntimeArchivePath");
            string rel=name=="oss-cad-suite"?"":name[14..];if(!expected.Add(rel)||expected.Count>30000||(expanded+=e.Length)>3221225472)throw Error("RuntimeClosureLimit");
            string p=rel.Length==0?roots.OssRoot:Join(roots.OssRoot,rel);
            if(e.EntryType==TarEntryType.Directory){if(!Directory.Exists(p)||new DirectoryInfo(p).LinkTarget is not null)throw Error("RuntimeDirectoryChanged");}
            else if(e.EntryType==TarEntryType.SymbolicLink)
            {
                if(new FileInfo(p).LinkTarget!=e.LinkName)throw Error("RuntimeLinkChanged");
                string target=Path.GetFullPath(Path.Combine(Path.GetDirectoryName(p)!,e.LinkName));if(!target.StartsWith(roots.OssRoot+"/",StringComparison.Ordinal))throw Error("RuntimeLinkEscape");links++;
            }
            else if(e.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile)
            {
                if(new FileInfo(p).Length!=e.Length)throw Error("RuntimeFileChanged");
                string archived=ArchiveContentHash(e.DataStream,e.Length);
                if(FileHash(p,268435456,token)!=archived||((int)File.GetUnixFileMode(p)&511)!=((int)e.Mode&511))throw Error("RuntimeFileChanged");files++;
            }
            else throw Error("RuntimeArchiveType");
        }
        if(expected.Count!=22663||files!=20015||links!=403)throw Error("RuntimeClosureChanged");
        var actual=TreeNames(roots.OssRoot,30000,token);actual.Add("");if(!expected.SetEquals(actual))throw Error("RuntimeClosureChanged");
        if(FileHash(Join(roots.OssRoot,"share/trellis/database/ECP5/LFE5U-45F/iodb.json"),1048576,token)!=PinHash||FileHash(Join(roots.OssRoot,"share/trellis/database/ECP5/timing/speed_6/cells.json"),4194304,token)!=TimingHash)throw Error("DatabaseChanged");
    }
    private static string ArchiveContentHash(Stream? data,long length)
    {
        if(data is null&&length!=0)throw Error("RuntimeFileChanged");
        return Convert.ToHexString(SHA256.HashData(data??Stream.Null)).ToLowerInvariant();
    }
    private static void VerifySta(Ecp5InstalledRoots roots,CancellationToken token)
    {
        if(!OperatingSystem.IsMacOS())throw Error("HostUnqualified");
        string path=Join(roots.OpenStaRoot,"closure.json");if(FileHash(path,1048576,token)!=StaClosureHash)throw Error("StaClosureChanged");
        var rows=CanonicalJson.Parse(Read(path,1048576),1048576);if(rows.ValueKind!=JsonValueKind.Array||rows.GetArrayLength()!=2862)throw Error("StaClosureChanged");
        string prefix=Join(roots.OpenStaRoot,"prefix");var expected=new HashSet<string>(StringComparer.Ordinal);
        VerifyReadOnlyFileSet(prefix,rows,token);
        foreach(var r in rows.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();string rel=r.GetProperty("path").GetString()!,p=Join(prefix,rel);if(!expected.Add(rel))throw Error("StaClosureChanged");
            switch(r.GetProperty("kind").GetString())
            {
                case "file":break; // Exact bytes/mode and complete alias groups were checked above.
                case "directory":if(!Directory.Exists(p)||new DirectoryInfo(p).LinkTarget is not null)throw Error("StaClosureChanged");break;
                case "link":if(new FileInfo(p).LinkTarget!=r.GetProperty("target").GetString())throw Error("StaClosureChanged");break;
                default:throw Error("StaClosureChanged");
            }
        }
        if(!expected.SetEquals(TreeNames(prefix,4096,token)))throw Error("StaClosureChanged");
    }
    private sealed record ReadOnlyFileIdentity(uint Device,ulong Inode,int Links,int Mode,long Bytes);
    // Same qualified Darwin ABI as the owned-file guard, additionally binding
    // dev_t at0 and ino_t at8. This exception is only for the pinned read-only
    // OpenSTA closure; owned files and the default FileHash stay single-linked.
    [DllImport("libc",EntryPoint="lstat",SetLastError=true)] private static extern int ReadOnlyStat(string path,IntPtr data);
    private static ReadOnlyFileIdentity ReadOnlyIdentity(string path)
    {
        RejectLinks(path);if(!OperatingSystem.IsMacOS())throw Error("HostUnqualified");IntPtr data=Marshal.AllocHGlobal(512);
        try
        {
            if(ReadOnlyStat(path,data)!=0)throw Error("StaClosureChanged");
            int mode=unchecked((ushort)Marshal.ReadInt16(data,4)),links=unchecked((ushort)Marshal.ReadInt16(data,6));
            if((mode&0xf000)!=0x8000||links<1)throw Error("StaClosureChanged");
            return new(unchecked((uint)Marshal.ReadInt32(data,0)),unchecked((ulong)Marshal.ReadInt64(data,8)),links,mode&511,new FileInfo(path).Length);
        }
        finally{Marshal.FreeHGlobal(data);}
    }
    private static void VerifyReadOnlyFileSet(string prefix,JsonElement manifest,CancellationToken token)
    {
        var files=manifest.EnumerateArray().Where(r=>r.GetProperty("kind").GetString()=="file").ToArray();
        if(files.Length is <1 or >4096)throw Error("StaClosureChanged");var identities=new Dictionary<string,ReadOnlyFileIdentity>(StringComparer.Ordinal);
        foreach(var row in files)
        {
            token.ThrowIfCancellationRequested();string rel=row.GetProperty("path").GetString()!;
            if(!identities.TryAdd(rel,ReadOnlyIdentity(Join(prefix,rel))))throw Error("StaClosureChanged");
        }
        foreach(var group in identities.Values.GroupBy(i=>(i.Device,i.Inode)))
            if(group.Any(i=>i.Links!=group.Count()))throw Error("StaClosureChanged");
        foreach(var row in files)
        {
            token.ThrowIfCancellationRequested();string rel=row.GetProperty("path").GetString()!;var identity=identities[rel];
            if(identity.Bytes!=row.GetProperty("bytes").GetInt64()||identity.Mode!=row.GetProperty("mode").GetInt32()||
                ReadOnlyFileHash(Join(prefix,rel),identity,134217728,token)!=row.GetProperty("sha256").GetString())throw Error("StaClosureChanged");
        }
        foreach(var pair in identities)
            if(ReadOnlyIdentity(Join(prefix,pair.Key))!=pair.Value)throw Error("StaClosureChanged");
    }
    private static string ReadOnlyFileHash(string path,ReadOnlyFileIdentity expected,long max,CancellationToken token)
    {
        if(ReadOnlyIdentity(path)!=expected)throw Error("StaClosureChanged");
        using var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);if(input.Length>max)throw Error("FileLimit");
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);byte[] buffer=new byte[65536];long bytes=0;int read;
        while((read=input.Read(buffer))>0){token.ThrowIfCancellationRequested();if((bytes+=read)>max)throw Error("FileLimit");hash.AppendData(buffer,0,read);}
        if(bytes!=expected.Bytes||ReadOnlyIdentity(path)!=expected)throw Error("StaClosureChanged");
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }
    private static HashSet<string> TreeNames(string root,int max,CancellationToken token)
    {
        var set=new HashSet<string>(StringComparer.Ordinal);
        void Walk(string dir,int depth)
        {
            if(depth>32)throw Error("RuntimeClosureLimit");foreach(string p in Directory.EnumerateFileSystemEntries(dir))
            {token.ThrowIfCancellationRequested();string rel=Path.GetRelativePath(root,p).Replace('\\','/');if(!set.Add(rel)||set.Count>max)throw Error("RuntimeClosureLimit");if(new FileInfo(p).LinkTarget is null&&Directory.Exists(p))Walk(p,depth+1);}
        }
        Walk(root,0);return set;
    }
}
