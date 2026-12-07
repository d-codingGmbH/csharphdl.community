using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Protocol;
using CSharpHDL.Verilog.Physical;
using static CSharpHDL.Eda.EdaJobFiles;

namespace CSharpHDL.Eda;

/// <summary>Read-only installed-tool and original-material bindings for the distinct full-reference routing family.</summary>
public sealed class Ecp5PhysicalRouteRegistration
{
    private const string TimingHash="adb7b2617eb3d3d214752b042e29caef504de70ea290221a4498d89a596bd3d1";
    private const string PinHash="1035ba65087d49d84351898398a4c621a1b098e38486229cd698db6c4ccd0977";
    private const string StaClosureHash="ec2f45dffacfc68e4569c3c88bdcd77e1268d562449c45439daa65c068d8afdf";
    private static readonly UTF8Encoding Utf8=new(false,true);
    private sealed record InputFile(string Path,string Sha256,long Bytes);
    private readonly Ecp5JobRegistration core;
    private readonly string sourceRoot;
    private readonly ReadOnlyDictionary<string,InputFile> material;
    private readonly IReadOnlyDictionary<string,Dictionary<string,InputFile>>? comparisonMaterial;
    internal string? ComparisonLedgerRoot{get;}
    internal string ComparisonSourceRoot=>sourceRoot;
    internal string RegisteredOssRoot=>core.OssDirectory;
    public string RegisteredSourceRoot=>sourceRoot;
    public IReadOnlyDictionary<string,IReadOnlyDictionary<string,string>> VariantMaterialFiles=>comparisonMaterial is null?
        new ReadOnlyDictionary<string,IReadOnlyDictionary<string,string>>(new Dictionary<string,IReadOnlyDictionary<string,string>>(StringComparer.Ordinal)):
        new ReadOnlyDictionary<string,IReadOnlyDictionary<string,string>>(comparisonMaterial.ToDictionary(p=>p.Key,p=>(IReadOnlyDictionary<string,string>)new ReadOnlyDictionary<string,string>(p.Value.ToDictionary(f=>f.Key,f=>f.Value.Path,StringComparer.Ordinal)),StringComparer.Ordinal));
    public Ecp5PhysicalComparisonRegistrationInfo? Comparison{get;}
    public bool AgentPilotOnly{get;}
    public Ecp5PhysicalRouteRegistrationDescriptor Descriptor{get;}
    public string Identity=>Descriptor.Identity;

    private Ecp5PhysicalRouteRegistration(Ecp5JobRegistration core,string sourceRoot,Dictionary<string,InputFile> material,
        IReadOnlyDictionary<string,Dictionary<string,InputFile>>? comparisonMaterial=null,string? campaignId=null,string? ledgerRoot=null,bool agentPilotOnly=false)
    {
        this.core=core;this.sourceRoot=sourceRoot;this.material=new(material);this.comparisonMaterial=comparisonMaterial;ComparisonLedgerRoot=ledgerRoot;AgentPilotOnly=agentPilotOnly;
        var tools=new[]{new Ecp5PhysicalToolBinding("nextpnr","oss-cad-suite-20261101","libexec/nextpnr-ecp5","a2c6479977d64d312686d853a93941744fdbeacf",core.Tool("nextpnr").Hash),
            new Ecp5PhysicalToolBinding("opensta","opensta-candidate-03","prefix/bin/sta","f2e10f1da1d6c790dabc9f8bd7cc6e4b78b6198e",core.Tool("opensta").Hash),
            new Ecp5PhysicalToolBinding("ecppack","oss-cad-suite-20261101","libexec/ecppack","2026-11-01",core.Tool("ecppack").Hash)};
        var resources=new[]{new Ecp5PhysicalResourceBinding("timingDatabase","oss-cad-suite-20261101","share/trellis/database/ECP5/timing/speed_6/cells.json",TimingHash,new FileInfo(core.TimingDatabase).Length),
            new Ecp5PhysicalResourceBinding("pinDatabase","oss-cad-suite-20261101","share/trellis/database/ECP5/LFE5U-45F/iodb.json",PinHash,new FileInfo(PinDatabase).Length),
            // This is the pinned whole-OpenSTA closure-manifest identity, not
            // a directory-content hash. The route plan names that identity kind.
            new Ecp5PhysicalResourceBinding("tclLibrary","opensta-candidate-03","prefix/lib/tcl8.6",StaClosureHash,TclBytes(core.TclLibrary))};
        string identity=CanonicalJson.Hash(CanonicalJson.Parse(JsonSerializer.Serialize(new{schema="chdl.eda.ecp5-full-reference-route-registration.v1",core.Identity,
            localPathsHash=Hash(Utf8.GetBytes(JsonSerializer.Serialize(new{sourceRoot,inputs=material.OrderBy(p=>p.Key,StringComparer.Ordinal).Select(p=>new{logicalPath=p.Key,p.Value.Path})}))),
            inputs=material.OrderBy(p=>p.Key,StringComparer.Ordinal).Select(p=>new{logicalPath=p.Key,p.Value.Sha256,p.Value.Bytes}),tools,resources,
            resourceIdentityKinds=new{timingDatabase="FileSha256",pinDatabase="FileSha256",tclLibrary="PinnedOpenStaClosureManifestSha256"}})));
        if(comparisonMaterial is not null)
        {
            var variants=comparisonMaterial.OrderBy(p=>p.Key,StringComparer.Ordinal).ToDictionary(p=>p.Key,p=>MaterialIdentity(p.Value),StringComparer.Ordinal);
            Comparison=new(campaignId!,Hash(Utf8.GetBytes(ledgerRoot!)),new ReadOnlyDictionary<string,string>(variants));
            identity=CanonicalJson.Hash(CanonicalJson.Parse(JsonSerializer.Serialize(new{schema="chdl.eda.ecp5-fixed-comparison-registration.v1",core.Identity,comparison=Comparison,
                localPathsHash=Hash(Utf8.GetBytes(JsonSerializer.Serialize(new{sourceRoot,ledgerRoot,inputs=comparisonMaterial.OrderBy(p=>p.Key,StringComparer.Ordinal).Select(p=>new{variant=p.Key,files=p.Value.OrderBy(f=>f.Key,StringComparer.Ordinal).Select(f=>new{logicalPath=f.Key,f.Value.Path})})}))),
                inputs=comparisonMaterial.OrderBy(p=>p.Key,StringComparer.Ordinal).Select(p=>new{variant=p.Key,materialHash=variants[p.Key]}),tools,resources})));
        }
        Descriptor=new(identity,core.RuntimeClosureHash,core.ManagedClosureHash,Array.AsReadOnly(tools),Array.AsReadOnly(resources));
    }

    public static Ecp5PhysicalRouteRegistration Create(Ecp5InstalledRoots roots,string sourceRoot,IReadOnlyDictionary<string,string> materialFiles,CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(roots);ArgumentNullException.ThrowIfNull(materialFiles);
        if(!Path.IsPathFullyQualified(sourceRoot))throw Error("PhysicalRegistrationRoot");sourceRoot=Path.GetFullPath(sourceRoot);RejectLinks(sourceRoot);
        if(!Directory.Exists(sourceRoot))throw Error("PhysicalRegistrationRoot");
        if(materialFiles.Count is <1 or >64)throw Error("PhysicalMaterialBindings");
        var files=new Dictionary<string,InputFile>(StringComparer.Ordinal);
        foreach(var pair in materialFiles)
        {
            token.ThrowIfCancellationRequested();EdaOfflinePlanner.CheckPath(pair.Key);if(!Path.IsPathFullyQualified(pair.Value))throw Error("PhysicalMaterialPath");
            string path=Path.GetFullPath(pair.Value);byte[] bytes=Read(path,8388608);files.Add(pair.Key,new(path,Hash(bytes),bytes.LongLength));
        }
        var native=Ecp5JobRegistration.CreateSelected(roots,token);
        if(Ecp5JobRegistration.FileHash(native.TimingDatabase,4194304,token)!=TimingHash||Ecp5JobRegistration.FileHash(Ecp5JobRegistration.Join(native.OssDirectory,"share/trellis/database/ECP5/LFE5U-45F/iodb.json"),4194304,token)!=PinHash)throw Error("PhysicalRouteDatabaseChanged");
        return new(native,sourceRoot,files);
    }

    /// <summary>One campaign/root-bound read-only registry for the exact A/B material rosters.
    /// No ledger or execution slot is created by registration.</summary>
    public static Ecp5PhysicalRouteRegistration CreateComparison(Ecp5InstalledRoots roots,string sourceRoot,
        IReadOnlyDictionary<string,IReadOnlyDictionary<string,string>> variantMaterialFiles,string campaignId,string ledgerRoot,CancellationToken token=default)
        =>CreateCampaign(roots,sourceRoot,variantMaterialFiles,campaignId,ledgerRoot,false,token);
    /// <summary>A separately bound A-only registry. It creates no slot and grants no execution or hardware authority.</summary>
    public static Ecp5PhysicalRouteRegistration CreateAgentPilot(Ecp5InstalledRoots roots,string sourceRoot,
        IReadOnlyDictionary<string,string> materialFiles,string campaignId,string ledgerRoot,CancellationToken token=default)
        =>CreateCampaign(roots,sourceRoot,new Dictionary<string,IReadOnlyDictionary<string,string>>(StringComparer.Ordinal){["A"]=materialFiles},campaignId,ledgerRoot,true,token);
    private static Ecp5PhysicalRouteRegistration CreateCampaign(Ecp5InstalledRoots roots,string sourceRoot,
        IReadOnlyDictionary<string,IReadOnlyDictionary<string,string>> variantMaterialFiles,string campaignId,string ledgerRoot,bool agentPilotOnly,CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(variantMaterialFiles);
        if(campaignId is null||campaignId.Length is <1 or >128||campaignId.Any(c=>!char.IsAsciiLetterOrDigit(c)&&c is not('-' or '_' or '.')))throw Error("ComparisonCampaignId");
        if(!Path.IsPathFullyQualified(ledgerRoot))throw Error("ComparisonLedgerRoot");ledgerRoot=Path.TrimEndingDirectorySeparator(Path.GetFullPath(ledgerRoot));RejectLinks(ledgerRoot);
        string[] variants=agentPilotOnly?["A"]:["A","B"];
        if(!variantMaterialFiles.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(variants))throw Error("ComparisonMaterialVariants");
        var sets=new Dictionary<string,Dictionary<string,InputFile>>(StringComparer.Ordinal);
        foreach(string variant in variants)
        {
            var supplied=variantMaterialFiles[variant];
            if(!supplied.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(ComparisonMaterialPaths))throw Error("ComparisonMaterialRoster");
            var captured=new Dictionary<string,InputFile>(StringComparer.Ordinal);
            foreach(var pair in supplied)
            {
                token.ThrowIfCancellationRequested();if(!Path.IsPathFullyQualified(pair.Value))throw Error("PhysicalMaterialPath");
                string path=Path.GetFullPath(pair.Value);byte[] bytes=Read(path,8388608);captured.Add(pair.Key,new(path,Hash(bytes),bytes.LongLength));
            }
            sets.Add(variant,captured);
        }
        // Existing installation/source-root admission remains exactly the v1 path.
        var first=Create(roots,sourceRoot,variantMaterialFiles["A"],token);
        if(!ledgerRoot.StartsWith(first.sourceRoot+Path.DirectorySeparatorChar,StringComparison.Ordinal))throw Error("ComparisonLedgerRoot");
        return new(first.core,first.sourceRoot,sets["A"],new ReadOnlyDictionary<string,Dictionary<string,InputFile>>(sets),campaignId,ledgerRoot,agentPilotOnly);
    }

    internal static IReadOnlyList<string> ComparisonMaterialPaths{get;}=new[]{
        "ordinarySource","canonicalIr","physicalRtl","physicalProvenance","goal","policy","functionalProfile","parentQualification","parentHandoff","boardDeclaration","boardProfile","clockAssumptions","nativeToolProfile","requirements","observationRationale","logicalInventory","oracle","libraryManifest","libraryTimescaleContext",
        "mappingQualification","mappingHandoff","parentMappedJson","parentMappedVerilog","parentStatistics","parentMappedContext","parentMappingReport","parentFunctionalReport","parentSynthesisProcess","parentCompileProcess","parentSimulateProcess","holdPolicy","preparedFunctionQualification"}.Select(r=>Ecp5PhysicalRoutePlan.Role(r).Path).ToArray();
    private static string MaterialIdentity(IReadOnlyDictionary<string,InputFile> files)=>CanonicalJson.Hash(CanonicalJson.Parse(JsonSerializer.Serialize(files.OrderBy(p=>p.Key,StringComparer.Ordinal).Select(p=>new{logicalPath=p.Key,sha256=p.Value.Sha256,bytes=p.Value.Bytes}))));

    internal void Validate(Ecp5PhysicalRouteInput input,CancellationToken token)
    {
        core.ValidateInstallation(token);
        IReadOnlyDictionary<string,InputFile> selected=material;
        if(comparisonMaterial is not null)
        {
            var request=CanonicalJson.Parse(input.RequestJson,65536);
            if(request.GetProperty("schema").GetString()!=Ecp5PhysicalRoutePlan.ComparisonRequestVersion)throw Error("ComparisonRegistrationFamily");
            if(AgentPilotOnly!=(request.GetProperty("scope").GetString()==Ecp5PhysicalRoutePlan.AgentPilotScope))throw Error("AgentPilotRegistrationScope");
            string variant=request.GetProperty("variant").GetString()!;
            if(!comparisonMaterial.TryGetValue(variant,out var chosen))throw Error("ComparisonMaterialVariants");selected=chosen;
            var declared=request.GetProperty("comparison");
            if(declared.GetProperty("campaignId").GetString()!=Comparison!.CampaignId||declared.GetProperty("ledgerRootHash").GetString()!=Comparison.LedgerRootHash||declared.GetProperty("variantMaterialHash").GetString()!=Comparison.VariantMaterialIdentities[variant])throw Error("ComparisonRegistrationChanged");
            foreach(var set in comparisonMaterial.Values)foreach(var file in set.Values)
            {token.ThrowIfCancellationRequested();byte[] bytes=Read(file.Path,8388608);if(bytes.LongLength!=file.Bytes||Hash(bytes)!=file.Sha256)throw Error("PhysicalMaterialChanged");}
        }
        else if(CanonicalJson.Parse(input.RequestJson,65536).GetProperty("schema").GetString()==Ecp5PhysicalRoutePlan.ComparisonRequestVersion)throw Error("ComparisonRegistrationMissing");
        if(input.Sidecars.Count!=selected.Count||input.Sidecars.Select(s=>s.LogicalPath).Distinct(StringComparer.Ordinal).Count()!=input.Sidecars.Count)throw Error("PhysicalMaterialBindings");
        foreach(var sidecar in input.Sidecars)
        {
            token.ThrowIfCancellationRequested();if(!selected.TryGetValue(sidecar.LogicalPath,out var stored))throw Error("PhysicalMaterialBindings");
            byte[] current=Read(stored.Path,8388608),declared=Utf8.GetBytes(sidecar.Content);
            if(current.LongLength!=stored.Bytes||Hash(current)!=stored.Sha256||!current.AsSpan().SequenceEqual(declared))throw Error("PhysicalMaterialChanged");
        }
        if(input.CurrentModel.Sources.Count!=1||input.CurrentSources.Count!=1||input.RawSourceHashes.Count!=1)throw Error("PhysicalCurrentSource");
        var source=input.CurrentModel.Sources.Single();byte[] raw=Read(Ecp5JobRegistration.Join(sourceRoot,IrIdentity.RelativePath(source.Path)),1048576);string text=Utf8.GetString(raw);
        if(Hash(raw)!=Ecp5PhysicalSynthesisPlan.SourceHash||!input.RawSourceHashes.TryGetValue(source.Path,out var retained)||retained!=Hash(raw)||
            !input.CurrentSources.TryGetValue(source.Path,out var catalog)||catalog.Path!=source.Path||catalog.Hash!=IrIdentity.Hash(text)||catalog.Utf16Length!=text.Length)throw Error("PhysicalCurrentSource");
        if(IrVerifier.Verify(input.CurrentModel,input.CurrentSources,token,new(32,10000,128)).Count!=0)throw Error("PhysicalCurrentIr");
        string canonical=CanonicalIr.Serialize(input.CurrentModel,token);
        if(Utf8.GetByteCount(canonical)>4194304||IrIdentity.Hash(canonical)!=Ecp5PhysicalSynthesisPlan.ModelHash)throw Error("PhysicalCurrentIr");
        var exported=PhysicalVerilogExporter.Export(input.CurrentModel,input.CurrentSources,input.RawSourceHashes,PhysicalVerilogProfile.Id,token);
        if(!exported.Success||exported.VerilogSha256!=Ecp5PhysicalSynthesisPlan.RtlHash)throw Error("PhysicalCurrentExport");
        foreach(var resource in Descriptor.Resources.Where(r=>r.Id is "timingDatabase" or "pinDatabase"))
            if(Ecp5JobRegistration.FileHash(ResourcePath(resource.Id),4194304,token)!=resource.Sha256)throw Error("PhysicalRouteDatabaseChanged");
    }

    internal (string Path,string Hash) Tool(string id)=>id is "nextpnr" or "opensta" or "ecppack"?core.Tool(id):throw Error("PhysicalRouteStageTool");
    internal string Resolve(string argument)=>argument.StartsWith("resource:",StringComparison.Ordinal)?ResourcePath(argument[9..]):argument;
    internal string ResourcePath(string id)=>id switch{"timingDatabase"=>core.TimingDatabase,"pinDatabase"=>PinDatabase,"tclLibrary"=>core.TclLibrary,_=>throw Error("PhysicalRouteResource")};
    internal string ResourceText(string id,CancellationToken token=default)
    {token.ThrowIfCancellationRequested();if(id is not("timingDatabase" or "pinDatabase"))throw Error("PhysicalRouteTextResource");byte[] raw=Read(ResourcePath(id),4194304);if(Hash(raw)!=Descriptor.Resources.Single(r=>r.Id==id).Sha256)throw Error("PhysicalRouteDatabaseChanged");return Utf8.GetString(raw);}
    internal Dictionary<string,string> Environment(string scratch,string stage)
    {
        var env=new Dictionary<string,string>(StringComparer.Ordinal){["PATH"]=core.OssBin+":/usr/bin:/bin",["TMPDIR"]=scratch,
            ["XDG_CONFIG_HOME"]=Path.Combine(scratch,"config"),["XDG_CACHE_HOME"]=Path.Combine(scratch,"cache"),["XDG_DATA_HOME"]=Path.Combine(scratch,"data")};
        if(stage=="placeRoute")
        {env["PYTHONHOME"]=core.OssDirectory;env["QT_PLUGIN_PATH"]=Path.Combine(core.OssDirectory,"lib/qt6/plugins");env["SSL_CERT_FILE"]=Path.Combine(core.OssDirectory,"etc/cacert.pem");env["XDG_DATA_DIRS"]=Path.Combine(core.OssDirectory,"share");env["XDG_CONFIG_DIRS"]=core.OssDirectory;}
        else if(stage=="staticTiming")env["TCL_LIBRARY"]=core.TclLibrary;
        else if(stage!="bitstream")throw Error("PhysicalRouteStageEnvironment");
        return env;
    }
    private string PinDatabase=>Ecp5JobRegistration.Join(core.OssDirectory,"share/trellis/database/ECP5/LFE5U-45F/iodb.json");
    private static long TclBytes(string root)
    {
        // Installation admission has already verified the entire pinned OpenSTA
        // manifest, including its explicit symlinks and internal hardlink groups.
        long total=0;int entries=0;void Walk(string dir,int depth)
        {
            if(depth>16)throw Error("PhysicalRouteTclLimit");foreach(string path in Directory.EnumerateFileSystemEntries(dir))
            {if(++entries>2048)throw Error("PhysicalRouteTclLimit");if(Directory.Exists(path))Walk(path,depth+1);else total=checked(total+new FileInfo(path).Length);}
        }
        Walk(root,0);if(total>1073741824)throw Error("PhysicalRouteTclLimit");return total;
    }
}
