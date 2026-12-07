using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CSharpHDL.Protocol;

namespace CSharpHDL.Eda;

public sealed record Ecp5PhysicalHoldPreparationResult(string MappedJson,string ProofJson,string Identity);
public sealed class Ecp5PhysicalHoldException(string code):Exception(code){public string Code{get;}=code;}
internal sealed record Ecp5PhysicalHoldSink(string SourceName,string Role,string Pin);

/// <summary>Pure binary-identity preparation, not a routed-delay, native-execution or hardware qualification.</summary>
public static class Ecp5PhysicalHoldPreparation
{
    public const string Version="chdl.eda.ecp5-fixed-hold-buffer-preparation.v1";
    public const string PolicyVersion="chdl.eda.ecp5-fixed-hold-buffer-policy.v1";
    public const string Profile="m13-ecp5-hold4-all-applicable-sinks-v1";
    public const string IdentityInit="1010101010101010";
    private const int MaxJsonBytes=8388608,Depth=4;
    private static readonly UTF8Encoding Utf8=new(false,true);
    private sealed record ParentPin(string Variant,string JsonHash,string ReportHash,int Luts,int Carry,int Modules);
    private static readonly ParentPin[] Parents=[
        new("A","6581b81cc8865a7e8f57dc28cf3638e15f31fdca478c371fbfda6b02dcc2fd7f","e983c144f215da3834db3ac1af804ac102a721f655cd918b04b7adebd19af13b",26,8,102),
        new("B","3db00d11be1d6e32b11a47e289a6b8a23e8500fd79170374629aedee49464b9e","3001759e2f4e9e9de15345a62019ebcc67c2809e1e5a45c2b93f33c75b451871",43,0,99)];

    public static Ecp5PhysicalHoldPreparationResult Prepare(string parentMappedJson,string parentMappingReportJson,string holdPolicyJson,CancellationToken cancellationToken=default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();ValidatePolicy(holdPolicyJson);
            Bound(parentMappedJson,MaxJsonBytes);Bound(parentMappingReportJson,1048576);
            string parentHash=Hash(parentMappedJson),reportHash=Hash(parentMappingReportJson);
            var pin=Parents.SingleOrDefault(p=>p.JsonHash==parentHash&&p.ReportHash==reportHash)??throw Error("HoldUnqualifiedParent");
            var parent=CanonicalJson.Parse(parentMappedJson,MaxJsonBytes);var report=CanonicalJson.Parse(parentMappingReportJson,1048576);
            Require(parent.GetProperty("modules").EnumerateObject().Count()==pin.Modules,"HoldParentModules");
            Require(Text(report,"schema")=="chdl.ecp5-physical-mapping-verification.v1"&&report.GetProperty("success").ValueKind==JsonValueKind.True,"HoldParentReport");
            var context=report.GetProperty("context");
            foreach(var pair in new[]{("sourceHash",Ecp5PhysicalSynthesisPlan.SourceHash),("modelHash",Ecp5PhysicalSynthesisPlan.ModelHash),("rtlHash",Ecp5PhysicalSynthesisPlan.RtlHash),
                ("goalRawHash",Ecp5PhysicalSynthesisPlan.GoalHash),("policyRawHash",Ecp5PhysicalSynthesisPlan.PolicyHash),("mappedJsonHash",parentHash),("variant",pin.Variant)})
                Require(Text(context,pair.Item1)==pair.Item2,"HoldParentContext");
            var cells=parent.GetProperty("modules").GetProperty("chdl_reference").GetProperty("cells");
            var ffs=report.GetProperty("flipFlops").EnumerateArray().ToArray();Require(ffs.Length==29,"HoldParentRegisterCount");
            var sinks=new List<Ecp5PhysicalHoldSink>();
            foreach(var ff in ffs)
            {
                cancellationToken.ThrowIfCancellationRequested();string name=Text(ff,"cellId");var cell=cells.GetProperty(name);
                Require(Text(cell,"type")=="TRELLIS_FF"&&Text(ff,"dataEndpoint")==name+"/DI","HoldParentRegister");
                Require(BitName(cell.GetProperty("connections").GetProperty("DI")[0])==Text(ff,"dataBit"),"HoldParentDataBinding");sinks.Add(new(name,"RegisterData","DI"));
                foreach(var control in ff.GetProperty("controlEndpoints").EnumerateArray())
                {
                    string applicability=Text(control,"applicability"),port=Text(control,"pin");
                    if(applicability is "DeclaredNotApplicable" or "ConstantInactiveReset")continue;
                    string role=applicability switch{"ActiveEnableTimingEndpoint" when port=="CE"=>"RegisterEnable","ActiveSynchronousResetTimingEndpoint" when port=="LSR"=>"SynchronousReset",_=>throw Error("HoldUnsupportedControl")};
                    Require(BitName(cell.GetProperty("connections").GetProperty(port)[0])==Text(control,"bit"),"HoldParentControlBinding");sinks.Add(new(name,role,port));
                }
            }
            Require(sinks.Count==48&&sinks.Count(s=>s.Role=="RegisterData")==29&&sinks.Count(s=>s.Role=="RegisterEnable")==13&&sinks.Count(s=>s.Role=="SynchronousReset")==6,"HoldSinkInventory");
            var counts=cells.EnumerateObject().GroupBy(c=>Text(c.Value,"type"),StringComparer.Ordinal).ToDictionary(g=>g.Key,g=>g.Count(),StringComparer.Ordinal);
            Require(counts.GetValueOrDefault("LUT4")==pin.Luts&&counts.GetValueOrDefault("TRELLIS_FF")==29&&counts.GetValueOrDefault("CCU2C")==pin.Carry,"HoldParentResourceInventory");
            return Transform(parentMappedJson,sinks,reportHash,Hash(holdPolicyJson),pin.Variant,cancellationToken);
        }
        catch(Ecp5PhysicalHoldException){throw;}catch(OperationCanceledException){throw;}
        catch(Exception e)when(e is ProtocolContractException or JsonException or InvalidOperationException or ArgumentException or KeyNotFoundException or FormatException or OverflowException or NullReferenceException)
        {throw Error("HoldPreparationShape");}
    }

    public static void ValidateForInputs(Ecp5PhysicalHoldPreparationResult result,string parentMappedJson,string parentMappingReportJson,string holdPolicyJson,CancellationToken cancellationToken=default)
    {
        ArgumentNullException.ThrowIfNull(result);var expected=Prepare(parentMappedJson,parentMappingReportJson,holdPolicyJson,cancellationToken);
        if(result.MappedJson!=expected.MappedJson||result.ProofJson!=expected.ProofJson||result.Identity!=expected.Identity)throw Error("HoldPreparationChanged");
    }

    // Finite synthetic unit controls may exercise the graph operation only.
    // Public admission above additionally requires the exact qualified A/B pins.
    internal static Ecp5PhysicalHoldPreparationResult Transform(string parentJson,IReadOnlyList<Ecp5PhysicalHoldSink> sinks,string parentReportHash,string effectivePolicyHash,string variant,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();Bound(parentJson,MaxJsonBytes);
        var parent=CanonicalJson.Parse(parentJson,MaxJsonBytes);var root=JsonNode.Parse(parent.GetRawText())!.AsObject();
        var top=root["modules"]!["chdl_reference"]!.AsObject();var cells=top["cells"]!.AsObject();var nets=top["netnames"]!.AsObject();
        var ordered=sinks.OrderBy(s=>s.SourceName,StringComparer.Ordinal).ThenBy(s=>s.Pin,StringComparer.Ordinal).ToArray();
        Require(ordered.Length is >0 and <=128&&ordered.Select(s=>s.SourceName+"/"+s.Pin).Distinct(StringComparer.Ordinal).Count()==ordered.Length,"HoldSinkInventory");
        int maximum=1;
        void ScanBits(JsonArray bits)
        {
            foreach(var bit in bits)
            {
                var value=Scalar(bit);if(value.ValueKind==JsonValueKind.Number){Require(value.TryGetInt32(out int n)&&n>=2,"HoldBitRange");maximum=Math.Max(maximum,n);}
            }
        }
        foreach(var port in top["ports"]!.AsObject())ScanBits(port.Value!["bits"]!.AsArray());
        foreach(var net in nets)ScanBits(net.Value!["bits"]!.AsArray());
        foreach(var cell in cells)foreach(var port in cell.Value!["connections"]!.AsObject())ScanBits(port.Value!.AsArray());
        Require(maximum<=int.MaxValue-checked(ordered.Length*Depth),"HoldBitRange");int next=maximum+1;
        var buffered=new List<BufferedSink>();
        for(int ordinal=0;ordinal<ordered.Length;ordinal++)
        {
            token.ThrowIfCancellationRequested();var sink=ordered[ordinal];Require(sink.Role==Role(sink.Pin),"HoldSinkRole");
            var cell=cells[sink.SourceName]?.AsObject()??throw Error("HoldMissingSink");Require(cell["type"]!.GetValue<string>()=="TRELLIS_FF","HoldMissingSink");
            var connection=cell["connections"]![sink.Pin]?.AsArray()??throw Error("HoldMissingSink");Require(connection.Count==1,"HoldScalarSink");
            JsonElement original=Scalar(connection[0]),input=original;var stages=new List<BufferStage>();
            for(int stage=0;stage<Depth;stage++)
            {
                token.ThrowIfCancellationRequested();string name="$chdl_hold$"+ordinal.ToString(CultureInfo.InvariantCulture)+"$"+stage.ToString(CultureInfo.InvariantCulture);
                string netName=NetName(name);
                // Yosys uses one identifier namespace for cells and wires.
                // Check both new names against both existing collections.
                Require(!cells.ContainsKey(name)&&!nets.ContainsKey(name)&&!cells.ContainsKey(netName)&&!nets.ContainsKey(netName),"HoldNameCollision");int output=next++;
                cells.Add(name,new JsonObject{["hide_name"]=1,["type"]="LUT4",["parameters"]=new JsonObject{["INIT"]=IdentityInit},["attributes"]=new JsonObject{["keep"]="1"},
                    ["port_directions"]=new JsonObject{["A"]="input",["B"]="input",["C"]="input",["D"]="input",["Z"]="output"},
                    ["connections"]=new JsonObject{["A"]=new JsonArray(Node(input)),["B"]=new JsonArray("0"),["C"]=new JsonArray("0"),["D"]=new JsonArray("0"),["Z"]=new JsonArray(output)}});
                nets.Add(netName,new JsonObject{["hide_name"]=1,["bits"]=new JsonArray(output),["attributes"]=new JsonObject{["keep"]="1"}});
                stages.Add(new(name,input,output,IdentityInit));input=CanonicalJson.Parse(output.ToString(CultureInfo.InvariantCulture));
            }
            connection[0]=Node(input);buffered.Add(new(sink.SourceName,sink.Role,sink.Pin,original,input.GetInt32(),stages.ToArray()));
        }
        string prepared=CanonicalJson.Canonical(CanonicalJson.Parse(root.ToJsonString(),MaxJsonBytes));Bound(prepared,MaxJsonBytes);
        // A complete inverse covers all original module/port/cell/parameter/net
        // properties. Removing only the declared additions must restore exactly
        // the original canonical JSON, not just an output sample or cell count.
        string contracted=Contract(prepared,buffered,token);string originalCanonical=CanonicalJson.Canonical(parent);
        Require(contracted==originalCanonical,"HoldContractionMismatch");
        string proof=CanonicalJson.Canonical(CanonicalJson.Seal(CanonicalJson.Parse(JsonSerializer.Serialize(new{
            schema=Version,goalRawHash=Ecp5PhysicalSynthesisPlan.GoalHash,basePolicyRawHash=Ecp5PhysicalSynthesisPlan.PolicyHash,effectivePolicyRawHash=effectivePolicyHash,
            parentMappedJsonHash=Hash(parentJson),parentMappingReportHash=parentReportHash,preparedMappedJsonHash=Hash(prepared),topModule="chdl_reference",variant,
            bufferDepth=Depth,sinkCount=buffered.Count,addedCells=buffered.Count*Depth,addedNets=buffered.Count*Depth,bufferedSinks=buffered,
            universalContract=new{binaryIdentityTruthTable=IdentityTruthTable(),originalCanonicalJsonHash=Hash(originalCanonical),contractedCanonicalJsonHash=Hash(contracted),allOriginalModulesRestored=true,
                clockStateInitializationResetPortsLatencyUnchanged=true,noNewStorage=true,noNewClock=true,noTimingException=true},
            actualFullTraceStillRequired=true,actualRoutedRetentionStillRequired=true,actualOriginalTimingStillRequired=true,keepIsNotADelayGuarantee=true,
            qualified=false,timingEvaluated=false,programmingAuthority=false},EdaJobFiles.Json),1048576)));
        var sealedProof=CanonicalJson.Parse(proof,1048576);return new(prepared,proof,CanonicalJson.Hash(sealedProof,"recordIntegrity"));
    }
    private sealed record BufferStage(string CellName,JsonElement InputBit,int OutputBit,string Init);
    private sealed record BufferedSink(string SourceName,string Role,string Pin,JsonElement OriginalBit,int FinalBit,IReadOnlyList<BufferStage> Stages);
    private static string Contract(string prepared,IReadOnlyList<BufferedSink> sinks,CancellationToken token)
    {
        var root=JsonNode.Parse(prepared)!.AsObject();var top=root["modules"]!["chdl_reference"]!;var cells=top["cells"]!.AsObject();var nets=top["netnames"]!.AsObject();
        foreach(var sink in sinks)
        {
            token.ThrowIfCancellationRequested();foreach(var stage in sink.Stages){Require(cells.Remove(stage.CellName)&&nets.Remove(NetName(stage.CellName)),"HoldContractionMismatch");}
            cells[sink.SourceName]!["connections"]![sink.Pin]![0]=Node(sink.OriginalBit);
        }
        return CanonicalJson.Canonical(CanonicalJson.Parse(root.ToJsonString(),MaxJsonBytes));
    }
    private static void ValidatePolicy(string policy)
    {
        Bound(policy,65536);var p=CanonicalJson.Parse(policy,65536);string[] keys=["schema","profile","bufferDepth","goalRawHash","basePolicyRawHash","sourceHash","modelHash","rtlHash","variantScope","unchangedClock","unchangedLatency","unchangedState","unchangedPorts","unchangedConstraints","unchangedOracle","unchangedResourceCaps"];
        Require(p.ValueKind==JsonValueKind.Object&&p.EnumerateObject().Select(x=>x.Name).ToHashSet(StringComparer.Ordinal).SetEquals(keys)&&p.EnumerateObject().Count()==keys.Length,"HoldPolicyShape");
        Require(Text(p,"schema")==PolicyVersion&&Text(p,"profile")==Profile&&p.GetProperty("bufferDepth").GetInt32()==Depth,"HoldPolicyProfile");
        foreach(var pair in new[]{("goalRawHash",Ecp5PhysicalSynthesisPlan.GoalHash),("basePolicyRawHash",Ecp5PhysicalSynthesisPlan.PolicyHash),("sourceHash",Ecp5PhysicalSynthesisPlan.SourceHash),("modelHash",Ecp5PhysicalSynthesisPlan.ModelHash),("rtlHash",Ecp5PhysicalSynthesisPlan.RtlHash)})Require(Text(p,pair.Item1)==pair.Item2,"HoldPolicyChangedGoal");
        Require(p.GetProperty("variantScope").EnumerateArray().Select(x=>x.GetString()).SequenceEqual(new[]{"A","B"}),"HoldPolicyVariants");
        foreach(string key in keys.Where(k=>k.StartsWith("unchanged",StringComparison.Ordinal)))Require(p.GetProperty(key).ValueKind==JsonValueKind.True,"HoldPolicyChangedGoal");
    }
    private static string NetName(string cellName)=>cellName+"$net";
    private static string Role(string pin)=>pin switch{"DI"=>"RegisterData","CE"=>"RegisterEnable","LSR"=>"SynchronousReset",_=>throw Error("HoldSinkRole")};
    private static bool IdentityTruthTable()
    {for(int address=0;address<16;address++)Require(IdentityInit[15-address]-'0'==(address&1),"HoldIdentityTruthTable");return true;}
    private static JsonElement Scalar(JsonNode? bit)
    {
        Require(bit is not null,"HoldScalarBit");var value=CanonicalJson.Parse(bit!.ToJsonString());
        Require(value.ValueKind==JsonValueKind.Number&&value.TryGetInt32(out int number)&&number>=2||value.ValueKind==JsonValueKind.String&&value.GetString() is "0" or "1","HoldScalarBit");return value;
    }
    private static string BitName(JsonElement bit)=>bit.ValueKind==JsonValueKind.Number?"n"+bit.GetInt32().ToString(CultureInfo.InvariantCulture):bit.GetString()!;
    private static JsonNode Node(JsonElement value)=>JsonNode.Parse(value.GetRawText())!;
    private static string Text(JsonElement value,string key)=>value.GetProperty(key).GetString()??throw Error("HoldPreparationShape");
    private static string Hash(string value)=>Ecp5PhysicalRoutePlan.HashText(value);
    private static void Bound(string value,int cap){if(value is null||Utf8.GetByteCount(value)>cap)throw Error("HoldPreparationLimit");}
    private static void Require(bool condition,string code){if(!condition)throw Error(code);}
    private static Ecp5PhysicalHoldException Error(string code)=>new(code);
}
