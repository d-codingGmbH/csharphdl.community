using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CSharpHDL.Model;
using CSharpHDL.Protocol;
using CSharpHDL.Runtime;
using CSharpHDL.Verilog;

namespace CSharpHDL.Verification.Formal;

public sealed class FifoFormalException(string code, string message) : Exception(message)
{ public string Code { get; } = code; }

/// <summary>Pure preparation of actual source-derived RTL plus a read-only binary monitor. No tool execution.</summary>
public sealed class FifoFormalPlan
{
    internal FifoFormalPlan(FifoVerificationBinding binding, VerilogDocument request, VerifiedVerilogModel verified,
        VerilogEmission emission, string original, string combinational, string projection, string template,
        string monitor, string instrumented, JsonElement mapping)
    {
        Binding=binding; Request=request; Verified=verified; Emission=emission; OriginalRtl=original;
        OriginalCombinational=combinational; Projection=projection; MonitorTemplate=template; Monitor=monitor;
        FormalRtl=instrumented; Mapping=mapping.Clone(); Identity=CanonicalJson.Hash(Mapping);
    }
    public FifoVerificationBinding Binding { get; }
    public VerilogDocument Request { get; }
    public VerifiedVerilogModel Verified { get; }
    public VerilogEmission Emission { get; }
    public string ModuleName => Verified.Plan.ModuleName;
    public string OriginalRtl { get; }
    public string OriginalCombinational { get; }
    public string Projection { get; }
    public string MonitorTemplate { get; }
    public string Monitor { get; }
    public string FormalRtl { get; }
    public JsonElement Mapping { get; }
    public string Identity { get; }
}

public static class FifoFormalAdapter
{
    public const string GeometryProfileId = "fifo-formal-geometry-v1";
    public const string TrackedWordProfileId = "fifo-formal-tracked-word-v1";
    public const int InlineQueueMaximumDepth = 64;
    private static readonly Regex Identifier=new(@"\b[A-Za-z_][A-Za-z0-9_$]*\b",RegexOptions.CultureInvariant,TimeSpan.FromSeconds(2));
    private static readonly Regex Wire=new(@"(?m)^wire (?:signed )?\[[0-9]+:0\] ([A-Za-z_][A-Za-z0-9_]*)\s*;",RegexOptions.CultureInvariant,TimeSpan.FromSeconds(2));
    private static readonly JsonSerializerOptions Json=new(){PropertyNamingPolicy=JsonNamingPolicy.CamelCase};
    private static void Require(bool value,string code,string message) { if(!value)throw new FifoFormalException(code,message); }
    private static string Hash(string value)=>IrIdentity.Hash(value);
    private static string Type(IrType t)=>(t.Signed?"signed ":"")+"["+(t.Width-1)+":0] ";

    public static FifoFormalPlan Create(LoadedModel model,IReadOnlyDictionary<string,string> currentSources,CancellationToken cancellationToken=default)
        => CreateCore(model, currentSources, null, cancellationToken);

    public static FifoFormalPlan Create(LoadedModel model, IReadOnlyDictionary<string, string> currentSources,
        FifoVerificationGeometry geometry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        return CreateCore(model, currentSources, geometry, cancellationToken);
    }

    public static string GeometryProfile(FifoVerificationGeometry geometry) =>
        geometry.Depth <= InlineQueueMaximumDepth ? GeometryProfileId : TrackedWordProfileId;

    public static string GeometryContractHash(FifoVerificationGeometry geometry)
        => CanonicalJson.Hash(JsonSerializer.SerializeToElement(new
        {
            profileId = GeometryProfile(geometry), geometry, propertyIds = FifoVerification.PropertyIds,
            assumptionIds = FifoProofHealth.RequiredAssumptionIds, requiredCoverIds = FifoVerification.CoverIds
        }, Json));

    private static FifoFormalPlan CreateCore(LoadedModel model,IReadOnlyDictionary<string,string> currentSources,
        FifoVerificationGeometry? geometry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(model); ArgumentNullException.ThrowIfNull(currentSources); cancellationToken.ThrowIfCancellationRequested();
        var binding=geometry is null ? FifoVerification.Bind(model) : FifoVerification.Bind(model, geometry); var hardware=model.Model;
        var selected = binding.Geometry;
        bool trackedWord = geometry is not null && GeometryProfile(geometry) == TrackedWordProfileId;
        Require(currentSources.Count==hardware.Sources.Count&&currentSources.Count is >0 and <=16,"CurrentSource","Exact current source texts are required.");
        var catalog=new Dictionary<string,IrSourceFile>(StringComparer.Ordinal);long total=0;
        foreach(var source in hardware.Sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Require(currentSources.TryGetValue(source.Path,out var text)&&text is not null&&text.Length==source.Utf16Length&&Hash(text)==source.Hash,
                "CurrentSource","Source text differs from its admitted current catalog.");
            total+=Encoding.UTF8.GetByteCount(text!);Require(total<=16777216,"SourceBudget","Current sources exceed the finite byte budget.");catalog.Add(source.Path,source);
        }
        var request=VerilogMemoryWire.Request(hardware);var verified=new VerilogAdmission().AdmitM16(hardware,catalog,request,cancellationToken);
        var emission=new VerilogEmitter().EmitM16(verified,request,cancellationToken);var plan=verified.Plan;
        Require(emission.Files.Count==1&&plan.Memories.Count==1,"ExportShape","One actual flattened module and one RAM are required.");
        string original=new UTF8Encoding(false,true).GetString(emission.Files[0].GetBytes());
        Require(original.EndsWith("endmodule\n",StringComparison.Ordinal)&&!original.Contains("m22_",StringComparison.Ordinal),"ModuleBoundary","Unexpected emitted module boundary or monitor namespace collision.");
        var memory=plan.Memories.Values.Single();var read=memory.ReadPort;var write=memory.WritePort;
        Require(write is not null&&memory.Original.Depth==selected.Depth&&memory.WordType.Equals(new IrType(selected.Width))&&read.CollisionMode==MemoryCollisionPolicy.WriteFirst,
            "MemoryBinding","The actual WriteFirst RAM must match the selected geometry.");
        IrStorage Cell(string name,int width)=>hardware.Storage.Single(s=>s.Instance==memory.Original.Instance&&s.Key.EndsWith("."+name,StringComparison.Ordinal)&&s.Kind==IrStorageKind.Register&&s.Type.Equals(new IrType(width)));
        var cells=binding.Roles.ToDictionary(p=>p.Key,p=>p.Value,StringComparer.Ordinal);
        cells.Add("head",Cell("h",selected.AddressBits));cells.Add("tail",Cell("t",selected.AddressBits));cells.Add("readQ",hardware.Storage.Single(s=>s.Id==read.ResultRegisterId));
        var sequential=VerilogSequential.Lower(verified,cancellationToken:cancellationToken);
        var comb=VerilogCombinational.Lower(verified,cancellationToken:cancellationToken);
        Require(original.Contains(comb.Text,StringComparison.Ordinal)&&original.Contains(sequential.Text,StringComparison.Ordinal),"ExportProjection","Projection must come from exact emitted combinational/sequential fragments.");
        string Signal(string id)=>plan.Storage[id].CanonicalName;
        string Proposal(string id)=>sequential.Proposals.TryGetValue(plan.Storage[id].CanonicalId,out var value)?value:Signal(id);
        // This is exactly the emitter's reset/enable/WriteFirst read-Q equation,
        // using actual read/write port metadata and current combinational signals.
        string q=Signal(read.ResultRegisterId),reset=Signal(read.ResetId),enable=Signal(read.EnableId),address=Signal(read.AddressId);
        string we=Signal(write!.EnableId),wa=Signal(write.AddressId),wd=Signal(write.DataId);
        string literalZero = selected.Width.ToString(CultureInfo.InvariantCulture) + "'b" + new string('0', selected.Width);
        string nextQ="("+reset+" === 1'b1) ? "+literalZero+" : (("+enable+" === 1'b1) ? ((("+we+" === 1'b1) && ("+address+" == "+wa+")) ? "+wd+" : "+memory.Name+"["+address+"]) : "+q+")";
        var substitutions=new Dictionary<string,string>(StringComparer.Ordinal);var prefix=new StringBuilder("// Read-only same-offer projection of the exact exported combinational DAG.\nwire "+Type(memory.WordType)+"m22_projection_next_read_q;\nassign m22_projection_next_read_q = "+nextQ+";\n");
        foreach(var storage in plan.Storage.Values.OrderBy(s=>s.Original.Id,StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string replacement;
            if(storage.Original.Kind==IrStorageKind.Register&&!storage.IsAlias)
                replacement=storage.CanonicalId==read.ResultRegisterId?"m22_projection_next_read_q":Proposal(storage.Original.Id);
            else if(storage.Port==VerilogPortDirection.Input&&!storage.IsAlias)replacement=storage.Name;
            else {replacement="m22_post_"+storage.Name;prefix.Append("wire "+Type(storage.Original.Type)+replacement+";\n");}
            substitutions.Add(storage.Name,replacement);
        }
        foreach(Match match in Wire.Matches(comb.Text))substitutions.Add(match.Groups[1].Value,"m22_post_"+match.Groups[1].Value);
        string projected=Identifier.Replace(comb.Text,m=>substitutions.GetValueOrDefault(m.Value,m.Value));string projectionPrefix=prefix.ToString();string projection=projectionPrefix+projected;
        Require(Encoding.UTF8.GetByteCount(projection)<=1048576,"ProjectionBudget","The observer projection exceeds one MiB.");
        string Post(string role)=>substitutions[Signal(cells[role].Id)];
        var tokens=new Dictionary<string,string>(StringComparer.Ordinal)
        {
            ["@@MODULE@@"]=plan.ModuleName,["@@RAM@@"]=memory.Name,["@@NEXT_READ_Q@@"]="m22_projection_next_read_q",
            ["@@NEXT_COUNT@@"]=Proposal(cells["count"].Id),["@@NEXT_HEAD@@"]=Proposal(cells["head"].Id),["@@NEXT_TAIL@@"]=Proposal(cells["tail"].Id),
            ["@@NEXT_INPUT_READY@@"]=Post("inputReady"),["@@NEXT_OUTPUT_VALID@@"]=Post("outputValid"),["@@NEXT_OUTPUT_DATA@@"]=Post("outputData")
        };
        foreach(var pair in new Dictionary<string,string>{{"CLOCK","clock"},{"RESET","reset"},{"FLUSH","flush"},{"ABORT","abort"},{"INPUT_VALID","inputValid"},{"INPUT_DATA","inputData"},{"OUTPUT_READY","outputReady"},{"INPUT_READY","inputReady"},{"OUTPUT_VALID","outputValid"},{"OUTPUT_DATA","outputData"},{"COUNT","count"},{"HEAD","head"},{"TAIL","tail"},{"READ_Q","readQ"}})
            tokens.Add("@@"+pair.Key+"@@",Signal(cells[pair.Value].Id));
        if (geometry is not null)
        {
            tokens.Add("@@DATA_MSB@@", (selected.Width - 1).ToString(CultureInfo.InvariantCulture));
            tokens.Add("@@DEPTH@@", selected.Depth.ToString(CultureInfo.InvariantCulture));
            tokens.Add("@@COUNT_MSB@@", (selected.CountBits - 1).ToString(CultureInfo.InvariantCulture));
            tokens.Add("@@EXTENDED_MSB@@", selected.CountBits.ToString(CultureInfo.InvariantCulture));
        }
        if (trackedWord) tokens.Add("@@ADDRESS_MSB@@", (selected.AddressBits - 1).ToString(CultureInfo.InvariantCulture));
        string monitorName = geometry is null ? "Monitor" : trackedWord ? "TrackedWordMonitor" : "GeometryMonitor";
        using var stream=typeof(FifoFormalAdapter).Assembly.GetManifestResourceStream("CSharpHDL.Verification.Formal."+monitorName)??throw new FifoFormalException("Monitor","Embedded monitor missing.");
        using var reader=new StreamReader(stream,Encoding.UTF8,true);string template=reader.ReadToEnd();Require(template.Length is >0 and <=65536&&!template.Contains("endmodule",StringComparison.Ordinal),"Monitor","Bounded inline monitor required.");
        string monitor=template;foreach(var token in tokens)monitor=monitor.Replace(token.Key,token.Value,StringComparison.Ordinal);
        Require(!monitor.Contains("@@",StringComparison.Ordinal),"MonitorToken","Monitor contains an unbound token.");
        int insertion=original.Length-"endmodule\n".Length;string inserted="\n"+projection+"\n"+monitor+"\n";
        string formal=original[..insertion]+inserted+original[insertion..];
        Require(Encoding.UTF8.GetByteCount(formal)<=2097152,"FormalBudget","Instrumented RTL exceeds two MiB.");
        object Source(IrSource s)=>new{s.Path,s.Hash,s.Start,s.Length,s.Declaration};
        var mapping=JsonSerializer.SerializeToElement(new
        {
            schema="chdl.verification.m22.formal-adapter.v1",profileId=FifoVerification.ProfileId,binding.ContractHash,binding.Identity,binding.SourceIdentity,binding.CheckIdentity,
            model.ModelId,model.ContentHash,sourceMode=model.SourceMode.ToString(),moduleName=plan.ModuleName,planIdentity=plan.Identity,plan.StructureHash,
            abstraction=trackedWord ? "Binary input/state two-state Yosys SMT abstraction with array memory; one abstract rising clock tick. No native four-state or 10fs waveform proof." :
                "Binary input/state two-state Yosys SAT abstraction; one abstract rising clock tick. No native four-state or 10fs waveform proof.",
            sampling="SAT step s is old state before abstract edge s-1; actual next proposal and projected DAG use SAME current offer. Registered state at s+1 may have NEW inputs and is not named native Settled.",
            roles=cells.OrderBy(p=>p.Key,StringComparer.Ordinal).ToDictionary(p=>p.Key,p=>new{storageId=p.Value.Id,canonicalId=plan.Storage[p.Value.Id].CanonicalId,signal=Signal(p.Value.Id),type=new{p.Value.Type.Width,p.Value.Type.Signed,domain=p.Value.Type.Domain.ToString()},source=Source(p.Value.Source)},StringComparer.Ordinal),
            memory=new{memory.Original.Id,memory.Name,memory.Original.Depth,memory.Original.WordTypeId,memory.ReadPort,memory.WritePort,source=Source(memory.Original.Source),
                slots=Enumerable.Range(0,selected.Depth).Select(index=>memory.Name+"["+index.ToString(CultureInfo.InvariantCulture)+"]").ToArray()},
            proposals=sequential.Proposals.OrderBy(p=>p.Key,StringComparer.Ordinal).ToDictionary(p=>p.Key,p=>p.Value,StringComparer.Ordinal),
            projection=new{method="Identifier-only clone of exact VerilogCombinational.Lower DAG; register reads use actual exported proposals and exact metadata WriteFirst next-q.",originalCombinationalSha256=Hash(comb.Text),prefix=projectionPrefix,substitutions=substitutions.OrderBy(p=>p.Key,StringComparer.Ordinal).ToDictionary(p=>p.Key,p=>p.Value,StringComparer.Ordinal),nextReadQEquation=nextQ,sha256=Hash(projection),regions=comb.Regions},
            monitor=new{templateSha256=Hash(template),sha256=Hash(monitor),tokens=tokens.OrderBy(p=>p.Key,StringComparer.Ordinal).ToDictionary(p=>p.Key,p=>p.Value,StringComparer.Ordinal)},
            insertion=new{utf16Offset=insertion,utf8Offset=Encoding.UTF8.GetByteCount(original[..insertion]),insertedSha256=Hash(inserted),originalSha256=Hash(original),formalSha256=Hash(formal),unchangedSuffix="endmodule\n"},
            claim="Adapter preparation only. Proof, bounded pass, negative counterexample and assumption health require separately retained actual tool executions."
        },Json);
        if (geometry is not null)
        {
            var fields = mapping.EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);
            fields["schema"] = JsonSerializer.SerializeToElement("chdl.verification.fifo.formal-adapter.v2", Json);
            fields["profileId"] = JsonSerializer.SerializeToElement(GeometryProfile(geometry), Json);
            fields["contractHash"] = JsonSerializer.SerializeToElement(GeometryContractHash(geometry), Json);
            fields.Add("geometry", JsonSerializer.SerializeToElement(geometry, Json));
            mapping = JsonSerializer.SerializeToElement(fields, Json);
        }
        cancellationToken.ThrowIfCancellationRequested();return new(binding,request,verified,emission,original,comb.Text,projection,template,monitor,formal,mapping);
    }
}
