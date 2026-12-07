using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Protocol;
using CSharpHDL.Verilog.Physical;
using static CSharpHDL.Eda.EdaJobFiles;

namespace CSharpHDL.Eda;

/// <summary>Trusted local installation and current source bindings for the separate M13 family. No execution.</summary>
public sealed class Ecp5PhysicalRegistration
{
    private const string IcarusPinsHash="1928dc5da6973bdacc720c1dd68493bd3a8c13109340ce73141ec83e94854411";
    private const string SourceHash="697bfa2f7c3940da0744899556fd952473a8dc269f58af3708b480950b1bbb6b";
    private const string ModelHash="1f030f7c1d4b6da80455b749d7752dcf9d2f4c4618391def92eb0975e6a842a2";
    private const string RtlHash="5ce286cd8d6828030533d3af701d77ea981cf559311ff4328ff2c389433f158a";
    private const string IcarusPrefix="icarus-13.0/icarus-verilog/13.0";
    private static readonly UTF8Encoding Utf8=new(false,true);
    private static readonly string[] PrimitiveNames=["cells_sim.v","common_sim.vh","ccu2c_sim.vh","cells_ff.vh","cells_io.vh"];
    private sealed record InputFile(string Path,string Sha256,long Bytes);
    private readonly Ecp5JobRegistration core;
    private readonly string hdlRoot,sourceRoot;
    private readonly ReadOnlyDictionary<string,InputFile> material;
    private readonly Dictionary<string,string> icarusFiles;
    public Ecp5PhysicalRegistrationDescriptor Descriptor{get;}
    public string Identity=>Descriptor.Identity;

    private Ecp5PhysicalRegistration(Ecp5JobRegistration core,string hdlRoot,string sourceRoot,
        Dictionary<string,InputFile> material,Dictionary<string,string> icarusFiles)
    {
        this.core=core;this.hdlRoot=hdlRoot;this.sourceRoot=sourceRoot;this.material=new(material);this.icarusFiles=icarusFiles;
        var tools=new[]{new Ecp5PhysicalToolBinding("yosys","oss-cad-suite-20261101","libexec/yosys","63eecf3dd",core.Tool("yosys").Hash),
            new Ecp5PhysicalToolBinding("iverilog","icarus-13.0","bin/iverilog","13.0",icarusFiles[IcarusPrefix+"/bin/iverilog"]),
            new Ecp5PhysicalToolBinding("vvp","icarus-13.0","bin/vvp","13.0",icarusFiles[IcarusPrefix+"/bin/vvp"])};
        var resources=new List<Ecp5PhysicalResourceBinding>{new("icarus-library","icarus-13.0","lib/ivl",SetHash(icarusFiles),icarusFiles.Keys.Sum(p=>new FileInfo(Ecp5JobRegistration.Join(hdlRoot,p)).Length))};
        foreach(string name in PrimitiveNames)
        {string relative="share/yosys/ecp5/"+name,path=Ecp5JobRegistration.Join(core.OssDirectory,relative);resources.Add(new("primitive-"+name,"oss-cad-suite-20261101",relative,Ecp5JobRegistration.FileHash(path,8388608),new FileInfo(path).Length));}
        string identity=CanonicalJson.Hash(CanonicalJson.Parse(JsonSerializer.Serialize(new{schema="chdl.eda.ecp5-physical-registration.v1",core.Identity,
            localPathsHash=Hash(Utf8.GetBytes(JsonSerializer.Serialize(new{hdlRoot,sourceRoot,inputs=material.OrderBy(p=>p.Key,StringComparer.Ordinal).Select(p=>new{logicalPath=p.Key,p.Value.Path})}))),
            inputs=material.OrderBy(p=>p.Key,StringComparer.Ordinal).Select(p=>new{logicalPath=p.Key,p.Value.Sha256,p.Value.Bytes}),icarusFiles,tools,resources})));
        Descriptor=new(identity,core.RuntimeClosureHash,core.ManagedClosureHash,Array.AsReadOnly(tools),Array.AsReadOnly(resources.ToArray()));
    }

    /// <param name="materialFiles">Exact sidecar logical path to current real file. It is not a serialized job parameter.</param>
    public static Ecp5PhysicalRegistration Create(Ecp5InstalledRoots coreRoots,string hdlRoot,string sourceRoot,
        IReadOnlyDictionary<string,string> materialFiles,CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(coreRoots);ArgumentNullException.ThrowIfNull(materialFiles);
        string Full(string path){if(!Path.IsPathFullyQualified(path))throw Error("PhysicalRegistrationRoot");path=Path.GetFullPath(path);RejectLinks(path);if(!Directory.Exists(path))throw Error("PhysicalRegistrationRoot");return path;}
        hdlRoot=Full(hdlRoot);sourceRoot=Full(sourceRoot);
        if(materialFiles.Count is <1 or >64)throw Error("PhysicalMaterialBindings");
        var files=new Dictionary<string,InputFile>(StringComparer.Ordinal);
        foreach(var pair in materialFiles)
        {
            EdaOfflinePlanner.CheckPath(pair.Key);if(!Path.IsPathFullyQualified(pair.Value))throw Error("PhysicalMaterialPath");
            string path=Path.GetFullPath(pair.Value);byte[] bytes=Read(path,8388608);token.ThrowIfCancellationRequested();files.Add(pair.Key,new(path,Hash(bytes),bytes.LongLength));
        }
        var native=Ecp5JobRegistration.CreateSelected(coreRoots,token);
        var icarus=ReadIcarus(sourceRoot,hdlRoot,token);
        return new(native,hdlRoot,sourceRoot,files,icarus);
    }

    internal void Validate(Ecp5PhysicalSynthesisInput input,CancellationToken token)
    {
        core.ValidateInstallation(token);
        if(SetHash(ReadIcarus(sourceRoot,hdlRoot,token))!=SetHash(icarusFiles))throw Error("PhysicalToolClosureChanged");
        if(input.Sidecars.Count!=material.Count||input.Sidecars.Select(s=>s.LogicalPath).Distinct(StringComparer.Ordinal).Count()!=input.Sidecars.Count)throw Error("PhysicalMaterialBindings");
        foreach(var sidecar in input.Sidecars)
        {
            token.ThrowIfCancellationRequested();if(!material.TryGetValue(sidecar.LogicalPath,out var stored))throw Error("PhysicalMaterialBindings");
            byte[] current=Read(stored.Path,8388608),declared=Utf8.GetBytes(sidecar.Content);
            if(current.LongLength!=stored.Bytes||Hash(current)!=stored.Sha256||!current.AsSpan().SequenceEqual(declared))throw Error("PhysicalMaterialChanged");
        }
        if(input.CurrentModel.Sources.Count!=1||input.CurrentSources.Count!=1||input.RawSourceHashes.Count!=1)throw Error("PhysicalCurrentSource");
        var source=input.CurrentModel.Sources.Single();
        string sourcePath=Ecp5JobRegistration.Join(sourceRoot,IrIdentity.RelativePath(source.Path));byte[] raw=Read(sourcePath,1048576);
        if(Hash(raw)!=SourceHash||!input.RawSourceHashes.TryGetValue(source.Path,out var retained)||retained!=Hash(raw)||
            !input.CurrentSources.TryGetValue(source.Path,out var catalog)||catalog.Path!=source.Path||catalog.Hash!=IrIdentity.Hash(Utf8.GetString(raw))||catalog.Utf16Length!=Utf8.GetString(raw).Length)throw Error("PhysicalCurrentSource");
        var findings=IrVerifier.Verify(input.CurrentModel,input.CurrentSources,token,new(32,10000,128));if(findings.Count!=0)throw Error("PhysicalCurrentIr");
        string canonical=CanonicalIr.Serialize(input.CurrentModel,token);
        if(Utf8.GetByteCount(canonical)>4194304||IrIdentity.Hash(canonical)!=ModelHash)throw Error("PhysicalCurrentIr");
        var exported=PhysicalVerilogExporter.Export(input.CurrentModel,input.CurrentSources,input.RawSourceHashes,PhysicalVerilogProfile.Id,token);
        if(!exported.Success||exported.VerilogSha256!=RtlHash)throw Error("PhysicalCurrentExport");
        foreach(var resource in Descriptor.Resources.Where(r=>r.Id.StartsWith("primitive-",StringComparison.Ordinal)))
            if(Ecp5JobRegistration.FileHash(Ecp5JobRegistration.Join(core.OssDirectory,resource.RelativePath),8388608,token)!=resource.Sha256)throw Error("PhysicalPrimitiveChanged");
    }
    internal (string Path,string Hash) Tool(string id)=>id switch
    {
        "yosys"=>core.Tool("yosys"),
        "iverilog" or "vvp"=>(Ecp5JobRegistration.Join(hdlRoot,IcarusPrefix+"/bin/"+id),icarusFiles[IcarusPrefix+"/bin/"+id]),
        _=>throw Error("PhysicalStageTool")
    };
    internal string Resolve(string argument)
    {
        if(!argument.StartsWith("resource:",StringComparison.Ordinal))return argument;
        return argument=="resource:icarus-library"?Ecp5JobRegistration.Join(hdlRoot,IcarusPrefix+"/lib/ivl"):throw Error("PhysicalStageResource");
    }
    internal IReadOnlyDictionary<string,string> PrimitiveSources(CancellationToken token)
    {
        var result=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(string name in PrimitiveNames)
        {token.ThrowIfCancellationRequested();result.Add(name,Utf8.GetString(Read(Ecp5JobRegistration.Join(core.OssDirectory,"share/yosys/ecp5/"+name),8388608)));}
        return new ReadOnlyDictionary<string,string>(result);
    }
    internal Dictionary<string,string> Environment(string scratch,string tool)
    {
        var result=new Dictionary<string,string>(StringComparer.Ordinal){["PATH"]=core.OssBin+":/usr/bin:/bin",["TMPDIR"]=scratch,
            ["XDG_CONFIG_HOME"]=Path.Combine(scratch,"config"),["XDG_CACHE_HOME"]=Path.Combine(scratch,"cache"),["XDG_DATA_HOME"]=Path.Combine(scratch,"data")};
        if(tool=="yosys")result["TERMINFO"]=Ecp5JobRegistration.Join(core.OssDirectory,"share/terminfo");return result;
    }
    private static Dictionary<string,string> ReadIcarus(string sourceRoot,string hdlRoot,CancellationToken token)
    {
        byte[] pins=Read(Ecp5JobRegistration.Join(sourceRoot,"specs/frontend-probes/reference-tool-pins.json"),1048576);
        if(Hash(pins)!=IcarusPinsHash)throw Error("PhysicalIcarusPinsChanged");
        using var document=JsonDocument.Parse(pins);var profile=document.RootElement.GetProperty("icarus");
        if(profile.GetProperty("prefix").GetString()!=IcarusPrefix)throw Error("PhysicalIcarusProfile");
        var result=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var row in profile.GetProperty("files").EnumerateArray())
        {
            string relative=row.GetProperty("path").GetString()!,expected=row.GetProperty("sha256").GetString()!;
            if(!relative.StartsWith(IcarusPrefix+"/",StringComparison.Ordinal)||!result.TryAdd(relative,Ecp5JobRegistration.FileHash(Ecp5JobRegistration.Join(hdlRoot,relative),134217728,token))||result[relative]!=expected)throw Error("PhysicalIcarusChanged");
        }
        if(result.Count!=53)throw Error("PhysicalIcarusProfile");
        var actual=new HashSet<string>(StringComparer.Ordinal);string prefix=Ecp5JobRegistration.Join(hdlRoot,IcarusPrefix);
        void Walk(string dir,int depth)
        {
            if(depth>16)throw Error("PhysicalIcarusClosureLimit");RejectLinks(dir);
            foreach(string path in Directory.EnumerateFileSystemEntries(dir))
            {token.ThrowIfCancellationRequested();RejectLinks(path);if(Directory.Exists(path))Walk(path,depth+1);else{Regular(path);if(actual.Count>=53)throw Error("PhysicalIcarusChanged");actual.Add(Path.GetRelativePath(hdlRoot,path).Replace('\\','/'));}}
        }
        Walk(prefix,0);if(!actual.SetEquals(result.Keys))throw Error("PhysicalIcarusChanged");return result;
    }
    private static string SetHash(IReadOnlyDictionary<string,string> values)=>CanonicalJson.Hash(CanonicalJson.Parse(JsonSerializer.Serialize(values.OrderBy(p=>p.Key,StringComparer.Ordinal).Select(p=>new{path=p.Key,sha256=p.Value}))));
}
