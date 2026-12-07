using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using static CSharpHDL.Eda.BoardEdaData;

namespace CSharpHDL.Eda;

/// <summary>Actual read-only tool registration, not a parsed descriptor. M16's
/// exact archive verifier is used only as an OSS prerequisite, never circuit proof.</summary>
public sealed class BoardEdaRegistration
{
    public const string StaClosureHash="ec2f45dffacfc68e4569c3c88bdcd77e1268d562449c45439daa65c068d8afdf";
    public const string PinHash="1035ba65087d49d84351898398a4c621a1b098e38486229cd698db6c4ccd0977";
    public const string DatabaseHash="adb7b2617eb3d3d214752b042e29caef504de70ea290221a4498d89a596bd3d1";
    private readonly MemorySynthesisRegistration oss;
    private readonly BoardEdaInstalledRoots roots;
    private readonly Dictionary<string,(string Path,string Hash)> tools;
    private readonly string producerHash;
    private BoardEdaRegistration(BoardEdaInstalledRoots roots,MemorySynthesisRegistration oss,Dictionary<string,(string Path,string Hash)> tools)
    {
        this.roots=roots;this.oss=oss;this.tools=tools;
        producerHash=Ecp5JobRegistration.FileHash(typeof(BoardEdaRegistration).Assembly.Location,16_777_216);
        Descriptor=Parse(Json(new{schema="chdl.r1.eda.registration.v1",boardProfile=BoardEdaPlan.BoardProfileHash,
            paddingPolicy=BoardEdaPlan.PaddingProfileHash,timingPolicy=BoardEdaPlan.FullTimingProfileHash,
            ossArchive=MemorySynthesisRegistration.ArchiveHash,ossClosure=oss.ClosureHash,openStaClosure=StaClosureHash,
            pinDatabase=PinHash,timingDatabase=DatabaseHash,producerHash,guardian=MemorySynthesisPlan.GuardianHash,
            pathsHash=BoardEdaData.Identity(roots),tools=tools.OrderBy(p=>p.Key,StringComparer.Ordinal).Select(p=>new{id=p.Key,sha256=p.Value.Hash})}));
        Identity=Hash(Descriptor.GetRawText());
    }
    public string Identity { get; }
    public JsonElement Descriptor { get; }
    internal string Python => oss.Python;
    internal string PythonHash => MemorySynthesisRegistration.PythonHash;
    internal string TimingDatabase => Join(roots.OssRoot,"share/trellis/database/ECP5/timing/speed_6/cells.json");
    internal string PinDatabase => Join(roots.OssRoot,"share/trellis/database/ECP5/LFE5U-45F/iodb.json");
    public static BoardEdaRegistration Create(BoardEdaInstalledRoots roots,CancellationToken cancellationToken=default)
    {
        ArgumentNullException.ThrowIfNull(roots);cancellationToken.ThrowIfCancellationRequested();
        Require(OperatingSystem.IsMacOS()&&RuntimeInformation.ProcessArchitecture==Architecture.Arm64,"R1HostUnqualified");
        roots=roots with{OssRoot=Full(roots.OssRoot),OssArchive=Full(roots.OssArchive),OpenStaRoot=Full(roots.OpenStaRoot)};
        var prerequisite=MemorySynthesisRegistration.Create(roots.OssRoot,roots.OssArchive,BoardEdaPlan.Resource("Memory.SynthesisProfile.v1.json",65_536),cancellationToken);
        VerifySta(roots.OpenStaRoot,cancellationToken);
        var tools=new Dictionary<string,(string Path,string Hash)>(StringComparer.Ordinal);
        foreach(var pair in new[]{("yosys","libexec/yosys"),("nextpnr","libexec/nextpnr-ecp5"),("ecppack","libexec/ecppack")})
        {string path=Join(roots.OssRoot,pair.Item2);tools.Add(pair.Item1,(path,Ecp5JobRegistration.FileHash(path,134_217_728,cancellationToken)));}
        string sta=Join(roots.OpenStaRoot,"prefix/bin/sta");tools.Add("opensta",(sta,Ecp5JobRegistration.FileHash(sta,16_777_216,cancellationToken)));
        Require(Ecp5JobRegistration.FileHash(Join(roots.OssRoot,"share/trellis/database/ECP5/LFE5U-45F/iodb.json"),4_194_304,cancellationToken)==PinHash&&
            Ecp5JobRegistration.FileHash(Join(roots.OssRoot,"share/trellis/database/ECP5/timing/speed_6/cells.json"),4_194_304,cancellationToken)==DatabaseHash,"R1DatabaseChanged");
        return new(roots,prerequisite,tools);
    }
    public void Validate(CancellationToken cancellationToken=default)
    {
        oss.Validate(cancellationToken);VerifySta(roots.OpenStaRoot,cancellationToken);
        foreach(var tool in tools.Values)Require(Ecp5JobRegistration.FileHash(tool.Path,134_217_728,cancellationToken)==tool.Hash,"R1ToolChanged");
        Require(Ecp5JobRegistration.FileHash(typeof(BoardEdaRegistration).Assembly.Location,16_777_216,cancellationToken)==producerHash,"R1ProducerChanged");
    }
    internal (string Path,string Hash) Tool(string id) => tools.TryGetValue(id,out var value)?value:throw Error("R1ToolRole");
    internal IReadOnlyDictionary<string,string> Environment(string scratch)=>new Dictionary<string,string>(StringComparer.Ordinal)
    {
        ["PATH"]=Join(roots.OssRoot,"bin")+":/usr/bin:/bin",["TMPDIR"]=scratch,
        ["TCL_LIBRARY"]=Join(roots.OpenStaRoot,"prefix/lib/tcl8.6"),["TERMINFO"]=Join(roots.OssRoot,"share/terminfo"),
        ["XDG_CONFIG_HOME"]=Path.Combine(scratch,"config"),["XDG_CACHE_HOME"]=Path.Combine(scratch,"cache"),
        ["XDG_DATA_HOME"]=Path.Combine(scratch,"data"),["XDG_CONFIG_DIRS"]=Path.Combine(scratch,"config"),["XDG_DATA_DIRS"]=Path.Combine(scratch,"data")
    };
    private static string Full(string p)
    {Require(Path.IsPathFullyQualified(p),"R1RegistrationRoot");p=Path.GetFullPath(p);EdaJobFiles.RejectLinks(p);return p;}
    private static string Join(string root,string relative)=>Ecp5JobRegistration.Join(root,relative);
    private sealed record FileIdentity(uint Device,ulong Inode,int Links,int Mode,long Bytes);
    [DllImport("libc",EntryPoint="lstat",SetLastError=true)]private static extern int Stat(string path,IntPtr data);
    private static FileIdentity Observe(string path)
    {
        EdaJobFiles.RejectLinks(path);IntPtr data=Marshal.AllocHGlobal(512);
        try
        {
            Require(Stat(path,data)==0,"R1StaClosure");int mode=unchecked((ushort)Marshal.ReadInt16(data,4));int links=unchecked((ushort)Marshal.ReadInt16(data,6));
            Require((mode&0xf000)==0x8000&&links>=1,"R1StaClosure");
            return new(unchecked((uint)Marshal.ReadInt32(data,0)),unchecked((ulong)Marshal.ReadInt64(data,8)),links,mode&511,new FileInfo(path).Length);
        }
        finally{Marshal.FreeHGlobal(data);}
    }
    private static void VerifySta(string root,CancellationToken token)
    {
        string manifest=Join(root,"closure.json");Require(Ecp5JobRegistration.FileHash(manifest,1_048_576,token)==StaClosureHash,"R1StaClosure");
        var rows=Parse(Utf8.GetString(EdaJobFiles.Read(manifest,1_048_576)),1_048_576);
        Require(rows.ValueKind==JsonValueKind.Array&&rows.GetArrayLength()==2862,"R1StaClosure");
        string prefix=Join(root,"prefix");var expected=new HashSet<string>(StringComparer.Ordinal);var files=new Dictionary<string,FileIdentity>(StringComparer.Ordinal);
        foreach(var row in rows.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();string relative=row.GetProperty("path").GetString()!;string path=Join(prefix,relative);
            Require(expected.Add(relative),"R1StaClosure");string kind=row.GetProperty("kind").GetString()!;
            if(kind=="file")files.Add(relative,Observe(path));
            else if(kind=="directory")Require(Directory.Exists(path)&&new DirectoryInfo(path).LinkTarget is null,"R1StaClosure");
            else if(kind=="link")
            {Require(new FileInfo(path).LinkTarget==row.GetProperty("target").GetString(),"R1StaClosure");string target=Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!,row.GetProperty("target").GetString()!));Require(target.StartsWith(prefix+Path.DirectorySeparatorChar,StringComparison.Ordinal),"R1StaClosure");}
            else throw Error("R1StaClosure");
        }
        foreach(var group in files.Values.GroupBy(v=>(v.Device,v.Inode)))Require(group.All(v=>v.Links==group.Count()),"R1StaAliasGroup");
        foreach(var row in rows.EnumerateArray().Where(r=>r.GetProperty("kind").GetString()=="file"))
        {
            token.ThrowIfCancellationRequested();string relative=row.GetProperty("path").GetString()!;string path=Join(prefix,relative);var before=files[relative];
            Require(before.Bytes==row.GetProperty("bytes").GetInt64()&&before.Mode==row.GetProperty("mode").GetInt32()&&before.Bytes<=134_217_728,"R1StaClosure");
            using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
            using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);var buffer=new byte[65536];long bytes=0;int n;
            while((n=stream.Read(buffer))>0){token.ThrowIfCancellationRequested();Require((bytes+=n)<=before.Bytes,"R1StaClosure");hash.AppendData(buffer,0,n);}
            Require(bytes==before.Bytes&&Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant()==row.GetProperty("sha256").GetString()&&Observe(path)==before,"R1StaClosure");
        }
        var actual=new HashSet<string>(StringComparer.Ordinal);
        void Walk(string directory,int depth)
        {
            Require(depth<=32,"R1StaClosure");
            foreach(string path in Directory.EnumerateFileSystemEntries(directory))
            {token.ThrowIfCancellationRequested();Require(actual.Count<4096&&actual.Add(Path.GetRelativePath(prefix,path).Replace('\\','/')),"R1StaClosure");if(new FileInfo(path).LinkTarget is null&&Directory.Exists(path))Walk(path,depth+1);}
        }
        Walk(prefix,0);Require(expected.SetEquals(actual),"R1StaClosure");
        foreach(var pair in files)Require(Observe(Join(prefix,pair.Key))==pair.Value,"R1StaClosure");
    }
}
