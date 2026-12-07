using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CSharpHDL.Protocol;

namespace CSharpHDL.Eda;

public sealed record Ecp5PhysicalHoldMaterial(string ParentMappedJson,string HoldPolicyJson,string PreparedMappedJson,string PreparationProofJson);
public sealed record Ecp5PhysicalManagedPrepareInput(string RoutedNetlistJson,string Sdf,string CellDatabaseJson,
    string NativeRouteReportJson,string GoalJson,string RequirementsJson,string ObservationRationaleJson,
    string ParentMappingReportJson,string ParentFunctionalReportJson,string ContextJson,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] Ecp5PhysicalHoldMaterial? HoldPreparation=null);
public sealed class Ecp5PhysicalManagedException(string code,string location,string message):Exception(message)
{public string Code{get;}=code;public string Location{get;}=location;}
public sealed class Ecp5PhysicalManagedPreparation
{
    internal Ecp5PhysicalManagedPreparation(EdaDocument model,EdaDocument inventory,EdaDocument coverage,IEnumerable<Ecp5ManagedFile> files)
    {Model=model;Inventory=inventory;CoverageInput=coverage;Files=Array.AsReadOnly(files.ToArray());}
    public EdaDocument Model{get;}public EdaDocument Inventory{get;}public EdaDocument CoverageInput{get;}public IReadOnlyList<Ecp5ManagedFile> Files{get;}
}
public sealed record Ecp5PhysicalManagedVerification(EdaDocument Report,int ExitCode);

/// <summary>Separate pure full-reference routing family. No process/file/board authority.</summary>
public static partial class Ecp5PhysicalManagedStages
{
    public const string ContextVersion="chdl.eda.ecp5-full-reference-route-context.v1";
    public const string HoldContextVersion="chdl.eda.ecp5-full-reference-route-context.v2";
    public const string HoldBundleVersion="chdl.eda.ecp5-full-reference-coverage-input.v3";
    public const string HoldPolicyRawHash="0b37fb2c8be6f949b2a7e392c99f2acafba64c4265a2fe29c61c409f5b63ccb5";
    public const string ProcessVersion="chdl.eda.ecp5-full-reference-sta-process.v1";
    public const string BundleVersion="chdl.eda.ecp5-full-reference-coverage-input.v2";
    public const string TimingDatabaseHash="adb7b2617eb3d3d214752b042e29caef504de70ea290221a4498d89a596bd3d1";
    public const int MaxBundleBytes=16*1024*1024;
    public const int MaxLogBytes=4*1024*1024;
    private static readonly UTF8Encoding Utf8=new(false,true);
    private static readonly JsonSerializerOptions Json=new(){PropertyNamingPolicy=JsonNamingPolicy.CamelCase};
    private static readonly string[] ContextFields=["schema","stageId","jobPlanHash","jobId","attemptId","variant","seed","sourceHash","modelHash","rtlHash","goalRawHash","policyRawHash","requirementsRawHash","observationRationaleHash","parentQualificationHash","parentHandoffHash","parentMappedJsonHash","parentMappingReportHash","parentFunctionalReportHash","boardDeclarationHash","boardProfileRawHash","boardProfileHash","clockAssumptionsHash","pinDatabaseHash","timingDatabaseHash","nativeToolProfileHash","toolBindingsHash","resourceBindingsHash","managedAdapterHash","openStaExecutableHash","lpfHash","rootSdcHash","routeProcessReceiptHash","routedNetlistHash","sdfHash","routedConfigHash","nativeReportHash","recordIntegrity"];
    private static readonly string[] HoldContextFields=[..ContextFields,"effectivePolicyRawHash","preparedMappedJsonHash","physicalPreparationHash"];
    private static readonly string[] ProcessFields=["schema","jobPlanHash","jobId","attemptId","stageId","goalRawHash","toolHash","processCode","exitCode","stdoutHash","stderrHash","terminationConfirmed","contextHash","modelHash","recordIntegrity"];
    private static readonly string[] FileNames=["mapped.v","mapped.lib","mapped.sdf","mapped.sdc","model.json","inventory.json","endpoint-queries.tcl","coverage-input.json"];
    private static readonly string[] AnnotationNames=["cell arcs","internal net arcs","net arcs from primary inputs","net arcs to primary outputs","cell setup arcs","cell hold arcs"];
    private static readonly Dictionary<string,string> Fixed=new(StringComparer.Ordinal)
    {
        ["sourceHash"]="697bfa2f7c3940da0744899556fd952473a8dc269f58af3708b480950b1bbb6b",["modelHash"]="1f030f7c1d4b6da80455b749d7752dcf9d2f4c4618391def92eb0975e6a842a2",["rtlHash"]="5ce286cd8d6828030533d3af701d77ea981cf559311ff4328ff2c389433f158a",
        ["goalRawHash"]=Ecp5PhysicalSynthesisVerification.GoalHash,["policyRawHash"]="682cda8fe16d1f6682447da5566ed56c69ff0e0ac9978aaa9e93302a81a840a8",
        ["requirementsRawHash"]="ef277309eff243a95c973294464eeec9386256f6813bacf2d097b91603499b21",["observationRationaleHash"]="0743611762571d97a60c796ddedcf90a27fb0264f300191ad21a4abdf6f301bb",
        ["parentQualificationHash"]="baf37bd2219fbe5b35d83d7f66f4be2c43d4d87444d59e635a3da20ac8b28f44",["parentHandoffHash"]="242f6bf86b7dcf315acd0e71b93361f24af0e3d50343f145502c6e456edd6efc",
        ["boardDeclarationHash"]="bc4fafa787b82202fb088d7f5b81fabec9e0ec17144375613dfbdac341293470",["boardProfileRawHash"]="ede4c64ef780b77e99aa559ce008c3c77b3ed35358ac99512431003b589f4049",["boardProfileHash"]="11f6c4854e2c55f297411d9f593fc660a348b18f7a0bbc3c1f5b81dd1b50f9d3",
        ["clockAssumptionsHash"]="99214c9b45a3550dc4408a81da499246810bd5bcfd6a36bfb3549da5a92475df",["pinDatabaseHash"]="1035ba65087d49d84351898398a4c621a1b098e38486229cd698db6c4ccd0977",["timingDatabaseHash"]=TimingDatabaseHash,["nativeToolProfileHash"]="7970735c399502f1b0e675779c5a66f5d40aa83538972147087e0e17739fc9b0"
    };
    public static Ecp5PhysicalManagedPreparation Prepare(Ecp5PhysicalManagedPrepareInput input,CancellationToken token=default)
    {
        try{return PrepareCore(input,token);}
        catch(Ecp5PhysicalManagedException){throw;}catch(Ecp5PhysicalTimingException){throw;}catch(Ecp5PhysicalCoverageException){throw;}
        catch(Exception e)when(e is JsonException or ProtocolContractException or InvalidOperationException or ArgumentException or KeyNotFoundException or FormatException or OverflowException or NullReferenceException)
        {throw Error("PhysicalManagedShape","/","Malformed or unsupported complete routing input.");}
    }
    private static Ecp5PhysicalManagedPreparation PrepareCore(Ecp5PhysicalManagedPrepareInput input,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();ArgumentNullException.ThrowIfNull(input);
        foreach(string text in new[]{input.RoutedNetlistJson,input.Sdf,input.CellDatabaseJson,input.NativeRouteReportJson})Limit(text,Ecp5PhysicalTimingWire.MaxNativeBytes);
        foreach(string text in new[]{input.GoalJson,input.RequirementsJson,input.ObservationRationaleJson,input.ParentMappingReportJson,input.ParentFunctionalReportJson})Limit(text,1048576);
        var context=RouteContext(input.ContextJson,input.HoldPreparation);Is(context,"stageId","deriveTiming");
        foreach(var p in context.EnumerateObject().Where(p=>p.Name.EndsWith("Hash",StringComparison.Ordinal)))Hash(Text(context,p.Name));
        foreach(var p in Fixed)Is(context,p.Key,p.Value);GuidText(Text(context,"jobId"));GuidText(Text(context,"attemptId"));
        string variant=Text(context,"variant");if(variant is not("A" or "B")||Text(context,"seed") is not("1" or "2"))throw Error("PhysicalRouteVariant","/context","Frozen variant/seed required.");
        Match(input.GoalJson,context,"goalRawHash");Match(input.RequirementsJson,context,"requirementsRawHash");Match(input.ObservationRationaleJson,context,"observationRationaleHash");
        Match(input.CellDatabaseJson,context,"timingDatabaseHash");Match(input.RoutedNetlistJson,context,"routedNetlistHash");Match(input.Sdf,context,"sdfHash");Match(input.NativeRouteReportJson,context,"nativeReportHash");Match(input.ParentMappingReportJson,context,"parentMappingReportHash");Match(input.ParentFunctionalReportJson,context,"parentFunctionalReportHash");
        if(Text(context,"lpfHash")!=Ecp5PhysicalTimingWire.HashText(Ecp5PhysicalRoutePlan.PinConstraints)||Text(context,"rootSdcHash")!=Ecp5PhysicalTimingWire.HashText(Ecp5PhysicalRoutePlan.RootConstraints))throw Error("PhysicalRouteConstraints","/context","Exact original pin and root-clock scripts required.");
        var goal=CanonicalJson.Parse(input.GoalJson,1048576);var obligations=CanonicalJson.Parse(input.RequirementsJson,65536);
        var parent=CanonicalJson.Parse(input.ParentMappingReportJson,1048576);var function=CanonicalJson.Parse(input.ParentFunctionalReportJson,1048576);
        Is(parent,"status","MappingObjectsVerified");Is(function,"status","MappedFunctionalVerified");
        if(!parent.GetProperty("success").GetBoolean()||!function.GetProperty("success").GetBoolean()||Text(function,"mappingIdentity")!=Text(parent,"mappingIdentity")||Text(function,"originalGoalHash")!=Ecp5PhysicalSynthesisVerification.GoalHash||Text(function,"canonicalHash")!=Ecp5PhysicalSynthesisVerification.ExternalOracleHash||function.GetProperty("risingRecords").GetInt32()!=277761||function.GetProperty("fallingHoldsChecked").GetInt32()!=277761||function.GetProperty("selectedSamples").GetInt32()!=3869)throw Error("PhysicalParentFunction","/parent","Complete actual 166 mapped function is required; no routed simulation is inferred.");
        var pc=parent.GetProperty("context");if(Text(pc,"variant")!=variant||Text(pc,"mappedJsonHash")!=Text(context,"parentMappedJsonHash")||Text(pc,"goalRawHash")!=Fixed["goalRawHash"]||Text(pc,"sourceHash")!=Fixed["sourceHash"]||Text(pc,"modelHash")!=Fixed["modelHash"]||Text(pc,"rtlHash")!=Fixed["rtlHash"])throw Error("PhysicalParentContext","/parent","Source/goal/mapped/variant lineage differs.");
        var ports=obligations.GetProperty("ports").EnumerateArray().Select(p=>new Ecp5TimingPort(Text(p,"name"),Text(p,"direction").ToLowerInvariant(),Text(p,"role"),Text(p,"requirementId"),null,null,p.TryGetProperty("rationaleHash",out var h)?h.GetString():null)).ToArray();
        if(!ports.Select(p=>p.Name).ToHashSet(StringComparer.Ordinal).SetEquals(new[]{"clk","led","uart_tx"}))throw Error("PhysicalInterface","/requirements","Exact full-reference interface required.");
        var clock=goal.GetProperty("rootClock");if(Text(clock,"periodPs")!="40000"||Text(clock,"setupUncertaintyPs")!="600"||Text(clock,"holdUncertaintyPs")!="600")throw Error("PhysicalOriginalClock","/goal","Original separate 600/600 budgets required.");
        var native=CanonicalJson.Parse(input.RoutedNetlistJson,Ecp5PhysicalTimingWire.MaxNativeBytes);ValidateLocations(native,goal);
        JsonElement? holdVerification=input.HoldPreparation is null?null:ValidateHoldMaterial(input.HoldPreparation,input.ParentMappingReportJson,context,native,token);
        var tc=new Ecp5TimingContext(Fixed["sourceHash"],Fixed["modelHash"],Fixed["goalRawHash"],new string('0',64),Fixed["nativeToolProfileHash"],TimingDatabaseHash,CanonicalJson.Hash(context,"recordIntegrity"),Text(context,"managedAdapterHash"),Fixed["boardProfileHash"],"top",new("LFE5U-45F","CABGA381","6"),new("root","clk","40000","600","600",Fixed["clockAssumptionsHash"]),ports);
        Ecp5TimingInput Timing(Ecp5TimingContext c)=>new(Ecp5PhysicalTimingWire.InputVersion,c,input.RoutedNetlistJson,input.Sdf,input.CellDatabaseJson);
        Ecp5TimingExpected Expected(Ecp5TimingInput t)=>new(Ecp5PhysicalTimingWire.ContextIdentity(t.Context),Ecp5PhysicalTimingWire.HashText(input.RoutedNetlistJson),Ecp5PhysicalTimingWire.HashText(input.Sdf),TimingDatabaseHash);
        var first=Ecp5PhysicalRoutedTiming.Build(Timing(tc),Expected(Timing(tc)));var inventory=first.Data.GetProperty("inventory");
        var routedRegisters=inventory.GetProperty("cells").EnumerateArray().Where(c=>Text(c,"kind")=="TRELLIS_FF").Select(c=>Text(c,"sourceName")).ToHashSet(StringComparer.Ordinal);
        var mappedRegisters=parent.GetProperty("flipFlops").EnumerateArray().Select(c=>Text(c,"cellId")).ToHashSet(StringComparer.Ordinal);
        if(!routedRegisters.SetEquals(mappedRegisters))throw Error("PhysicalRegisterLineage","/inventory","Every current routed register must reconcile with the qualified mapped parent; no fixture count substitution.");
        var controlParentReconciliation=ValidateControlLineage(first,parent,native);
        var rows=new List<object>();
        foreach(var e in inventory.GetProperty("endpoints").EnumerateArray())
        {
            string id=Text(e,"id"),role=Text(e,"role");bool na=role=="AsyncObservation";
            rows.Add(new{id=Text(e,"requirementId"),objectId=id,kind=role,disposition=na?"NotApplicable":"Constrained",clockId=na?null:"root",minPs=(string?)null,maxPs=(string?)null,rationaleHash=na?e.GetProperty("rationaleHash").GetString():null,selectorId="s:"+id});
        }
        var rules=Sorted(rows,"objectId");tc=tc with{ConstraintsHash=CanonicalJson.Hash(rules)};
        var timing=Timing(tc);var expected=Expected(timing);var model=Ecp5PhysicalRoutedTiming.Build(timing,expected);
        var actualInventory=Ecp5PhysicalConstraintCoverage.InventoryIdentity(model);
        var sources=model.Data.GetProperty("inventory").GetProperty("cells").EnumerateArray().ToDictionary(c=>Text(c,"id"),c=>Text(c,"sourceName"),StringComparer.Ordinal);
        var endpoints=model.Data.GetProperty("inventory").GetProperty("endpoints").EnumerateArray().Select(e=>new{id=Text(e,"id"),role=Text(e,"role")}).OrderBy(e=>e.id,StringComparer.Ordinal).ToArray();
        var mi=model.Data.GetProperty("inventory");var starts=mi.GetProperty("registers").EnumerateArray().Select(r=>Text(r,"output")).Order(StringComparer.Ordinal).ToArray();
        var nativeInventory=CanonicalJson.Parse(JsonSerializer.Serialize(new{endpoints,startpoints=starts,clockSinks=mi.GetProperty("registers").EnumerateArray().Select(r=>Text(r,"clock")).Order(StringComparer.Ordinal),checks=mi.GetProperty("checks").EnumerateArray().Select(c=>new{signal=Text(c,"signal"),clock=Text(c,"clock"),role=Text(c,"role")}).OrderBy(c=>c.signal,StringComparer.Ordinal),controls=mi.GetProperty("controls").EnumerateArray().OrderBy(c=>Text(c,"id"),StringComparer.Ordinal)}));
        var assumptions=new[]{new{id="source-clock",hash=Fixed["clockAssumptionsHash"]}}.Cast<object>().Concat(ports.Where(p=>p.Role=="AsyncObservation").Select(p=>(object)new{id="observation:"+p.Name,hash=p.RationaleHash}));
        var manifest=CanonicalJson.Parse(JsonSerializer.Serialize(new{schema=Ecp5PhysicalConstraintCoverage.ManifestVersion,contextHash=expected.ContextHash,inventory=nativeInventory,clocks=new[]{new{id="root",port="clk",sourceClockId=(string?)null,periodPs="40000",setupUncertaintyPs="600",holdUncertaintyPs="600",assumptionsHash=Fixed["clockAssumptionsHash"]}},assumptions,requirements=rules,selectors=endpoints.Select(e=>new{id="s:"+e.id,expectedIds=new[]{e.id},actualIds=new[]{e.id}}),supportedChecks=new[]{"setup","hold","clockUncertainty","observationApplicability","controlSetupHold"},reportedSlack=new{setupPs=(string?)null,holdPs=(string?)null}}));
        string manifestJson=CanonicalJson.Canonical(manifest);var ce=new Ecp5CoverageExpected(Ecp5PhysicalTimingWire.HashText(manifestJson),actualInventory,CanonicalJson.Hash(rules));
        var coverage=Ecp5PhysicalConstraintCoverage.Certify(timing,expected,manifestJson,ce);
        var resources=Resources(native,input.NativeRouteReportJson,parent,variant);
        var queries=CanonicalJson.Parse(JsonSerializer.Serialize(model.Data.GetProperty("bounds").EnumerateArray().OrderBy(b=>Text(b,"endpoint"),StringComparer.Ordinal).SelectMany(b=>new[]{new{endpoint=Text(b,"endpoint"),kind="setup",expectedSlackPs=Text(b,"setupSlackPs")},new{endpoint=Text(b,"endpoint"),kind="hold",expectedSlackPs=Text(b,"holdSlackPs")}})));
        string queryHash=CanonicalJson.Hash(queries),script=EndpointScript(context,model,queries,queryHash);
        var inv=SealWithHold(new{schema="chdl.eda.ecp5-full-reference-inventory.v2",contextHash=CanonicalJson.Hash(context,"recordIntegrity"),modelHash=model.Identity,actualInventory=nativeInventory,sourceNames=sources,resources,controlParentReconciliation,scope="CurrentRoutedStageOnlyNoPhysicalPowerupClaim"},holdVerification,"chdl.eda.ecp5-full-reference-inventory.v3");
        var bundle=SealWithHold(new{schema=BundleVersion,input,timingInput=timing,timingExpected=expected,manifestJson,coverageExpected=ce,modelHash=model.Identity,inventoryHash=inv.Identity,queries,queryHash,endpointQueriesHash=Ecp5PhysicalTimingWire.HashText(script),expectedAnnotations=AnnotationInventory(model),coverageCertificate=coverage.Data,resources,controlParentReconciliation,qualified=false},holdVerification,HoldBundleVersion);
        var files=model.Data.GetProperty("files").EnumerateArray().Select(f=>File("timing/"+Text(f,"name"),Text(f,"content"))).ToList();
        files.Add(File("timing/model.json",model.Data.GetRawText()));files.Add(File("timing/inventory.json",inv.Data.GetRawText()));files.Add(File("timing/endpoint-queries.tcl",script));files.Add(File("timing/coverage-input.json",bundle.Data.GetRawText()));
        if(!files.Select(f=>f.Name).ToHashSet(StringComparer.Ordinal).SetEquals(FileNames.Select(n=>"timing/"+n)))throw Error("PhysicalDerivativeFiles","/files","Exact eight derivative files required.");
        return new(model,inv,bundle,files);
    }
    private static JsonElement RouteContext(string json,Ecp5PhysicalHoldMaterial? material)
    {
        var raw=CanonicalJson.Parse(json,65536);bool hold=Text(raw,"schema")==HoldContextVersion;
        if(Text(raw,"schema") is not(ContextVersion or HoldContextVersion)||hold!=(material is not null))throw Error("PhysicalHoldContext","/context","Context v1 forbids hold material; v2 requires its complete explicit material.");
        return Receipt(json,hold?HoldContextFields:ContextFields);
    }
    private static JsonElement ValidateHoldMaterial(Ecp5PhysicalHoldMaterial material,string parentReport,JsonElement context,JsonElement native,CancellationToken token)
    {
        Limit(material.ParentMappedJson,Ecp5PhysicalTimingWire.MaxNativeBytes);Limit(material.PreparedMappedJson,Ecp5PhysicalTimingWire.MaxNativeBytes);Limit(material.HoldPolicyJson,65536);Limit(material.PreparationProofJson,1048576);
        Match(material.ParentMappedJson,context,"parentMappedJsonHash");Match(material.PreparedMappedJson,context,"preparedMappedJsonHash");Match(material.HoldPolicyJson,context,"effectivePolicyRawHash");Match(material.PreparationProofJson,context,"physicalPreparationHash");
        Is(context,"effectivePolicyRawHash",HoldPolicyRawHash);
        Ecp5PhysicalHoldPreparationResult regenerated;
        try{regenerated=Ecp5PhysicalHoldPreparation.Prepare(material.ParentMappedJson,parentReport,material.HoldPolicyJson,token);}
        catch(Ecp5PhysicalHoldException e){throw Error(e.Code,"/hold","Original qualified inputs and fixed preparation policy failed regeneration.");}
        if(regenerated.MappedJson!=material.PreparedMappedJson||regenerated.ProofJson!=material.PreparationProofJson)throw Error("PhysicalHoldPreparation","/hold","The exact new policy and original mapping must regenerate every preparation byte.");
        var proof=CanonicalJson.Parse(material.PreparationProofJson,1048576);CanonicalJson.VerifyIntegrity(proof);
        var parent=CanonicalJson.Parse(material.ParentMappedJson,Ecp5PhysicalTimingWire.MaxNativeBytes);
        var retained=ValidateHoldRetention(native,parent,proof,token);
        return CanonicalJson.Parse(JsonSerializer.Serialize(new{effectivePolicyRawHash=Text(context,"effectivePolicyRawHash"),preparedMappedJsonHash=Text(context,"preparedMappedJsonHash"),physicalPreparationHash=Text(context,"physicalPreparationHash"),parentMappedJsonHash=Text(context,"parentMappedJsonHash"),basePolicyRawHash=Text(context,"policyRawHash"),retained,
            conditionalPredictedHoldMarginPs="173",predictionInputs=new{clockToQMinimumPs="429",fourLutMinimumPs="800",maximumSetupHoldPinHoldPs="306",originalHoldUncertaintyPs="600",clockIoModelSpanPs="150"},predictionIsTimingQualification=false,actualAllEndpointSetupHoldStillRequired=true,preparedFunctionalQualificationClaimedByThisPureCore=false,physicalGuaranteeEstablished=false}));
    }
    internal static JsonElement ValidateHoldRetention(JsonElement native,JsonElement parent,JsonElement proof,CancellationToken token=default)
    {
        var top=native.GetProperty("modules").GetProperty("top");var cells=top.GetProperty("cells");var original=parent.GetProperty("modules").GetProperty("chdl_reference");var originalCells=original.GetProperty("cells");
        var sinks=proof.GetProperty("bufferedSinks").EnumerateArray().ToArray();if(sinks.Length is <1 or >128||proof.GetProperty("bufferDepth").GetInt32()!=4||proof.GetProperty("sinkCount").GetInt32()!=sinks.Length||proof.GetProperty("addedCells").GetInt32()!=4*sinks.Length)throw Error("PhysicalHoldRoster","/hold","Complete four-stage sink roster required.");
        var declaredBuffers=sinks.SelectMany(s=>s.GetProperty("stages").EnumerateArray()).Select(s=>Text(s,"cellName")).ToHashSet(StringComparer.Ordinal);
        foreach(string name in declaredBuffers)if(!cells.TryGetProperty(name,out _))throw Error("PhysicalHoldCell","/hold/"+name,"A declared physical buffer is missing.");
        var roster=new HashSet<string>(StringComparer.Ordinal);var targetSet=new HashSet<string>(StringComparer.Ordinal);var bels=new HashSet<string>(StringComparer.Ordinal);var rows=new List<object>();
        string Connection(JsonElement cell,string pin){var bits=cell.GetProperty("connections").GetProperty(pin);if(bits.GetArrayLength()!=1)throw Error("PhysicalHoldConnection","/hold/"+pin,"Concrete scalar routed pin required.");return bits[0].GetRawText();}
        string Param(JsonElement cell,string key,string fallback)=>cell.GetProperty("parameters").TryGetProperty(key,out var v)?v.GetString()!.TrimEnd(' '):fallback;
        string? IdentityPin(JsonElement cell)
        {
            string init=Param(cell,"INITVAL","");if(init.Length!=16||init.Any(b=>b is not('0' or '1')))return null;
            foreach(var (candidate,bit) in new[]{("A",0),("B",1),("C",2),("D",3)})if(Enumerable.Range(0,16).All(i=>init[15-i]==(((i>>bit)&1)==1?'1':'0')))return candidate;
            return null;
        }
        string SourceBit(JsonElement raw)
        {
            if(raw.ValueKind==JsonValueKind.String&&raw.GetString() is "0" or "1")
            {string constantType=raw.GetString()=="0"?"GND":"VCC";var constant=cells.EnumerateObject().Where(c=>Text(c.Value,"type")==constantType).ToArray();if(constant.Length!=1)throw Error("PhysicalHoldSource","/hold","Unique native constant source required.");return Connection(constant[0].Value,"F");}
            var drivers=originalCells.EnumerateObject().SelectMany(c=>c.Value.GetProperty("port_directions").EnumerateObject().Where(p=>p.Value.GetString()=="output").Select(p=>(Cell:c,Pin:p.Name))).Where(p=>p.Cell.Value.GetProperty("connections").GetProperty(p.Pin).EnumerateArray().Any(b=>b.GetRawText()==raw.GetRawText())).ToArray();
            if(drivers.Length!=1)throw Error("PhysicalHoldSource","/hold","Unique original mapped driver required.");
            var driver=drivers[0];string type=Text(driver.Cell.Value,"type"),name=driver.Cell.Name;string? nativePin=type=="TRELLIS_FF"&&driver.Pin=="Q"?"Q":type=="LUT4"&&driver.Pin=="Z"?"F":null;
            if(type=="CCU2C"&&driver.Pin is "S0" or "S1"){name+="$CCU2_COMB"+(driver.Pin=="S0"?"0":"1");nativePin="F";}
            if(nativePin is not null&&cells.TryGetProperty(name,out var direct))return Connection(direct,nativePin);
            var aliases=new HashSet<string>(StringComparer.Ordinal);
            foreach(var alias in original.GetProperty("netnames").EnumerateObject())
            {
                if(original.GetProperty("ports").TryGetProperty(alias.Name,out _))continue;
                var bits=alias.Value.GetProperty("bits");if(!top.GetProperty("netnames").TryGetProperty(alias.Name,out var found))continue;var actual=found.GetProperty("bits");
                for(int index=0;index<bits.GetArrayLength();index++)if(bits[index].GetRawText()==raw.GetRawText()&&index<actual.GetArrayLength())aliases.Add(actual[index].GetRawText());
            }
            if(aliases.Count!=1)throw Error("PhysicalHoldSource","/hold","The original driver needs an exact retained native alias, never a guessed net number.");return aliases.Single();
        }
        // Establish every truth-table/type before interpreting downstream
        // functional fanout; an invalid consumer cannot hide its own defect.
        foreach(string name in declaredBuffers)
        {
            token.ThrowIfCancellationRequested();var cell=cells.GetProperty(name);
            if(Text(cell,"type")!="TRELLIS_COMB"||Param(cell,"MODE","LOGIC")!="LOGIC")throw Error("PhysicalHoldCell","/hold/"+name,"Every declared buffer must survive as a native LUT.");
            if(IdentityPin(cell) is null)throw Error("PhysicalHoldTruth","/hold/"+name,"Complete positive single-variable identity is required before fanout interpretation.");
        }
        foreach(var sink in sinks)
        {
            token.ThrowIfCancellationRequested();string source=Text(sink,"sourceName"),role=Text(sink,"role"),pin=Text(sink,"pin");
            if(!targetSet.Add(source+"/"+pin)||role is not("RegisterData" or "RegisterEnable" or "SynchronousReset")||(role=="RegisterData"?pin!="DI":role=="RegisterEnable"?pin!="CE":pin!="LSR"))throw Error("PhysicalHoldRoster","/hold","Exact unique original data/enable/reset sink roles required.");
            var ff=cells.GetProperty(source);if(Text(ff,"type")!="TRELLIS_FF")throw Error("PhysicalHoldSink","/hold/"+source,"Same native register must survive.");
            string nativePin=role=="RegisterData"?(Param(ff,"SD","")=="1"?"DI":Param(ff,"SD","")=="0"?"M":throw Error("PhysicalHoldSink","/hold","Selected native SD data mode required.")):pin;
            var stages=sink.GetProperty("stages").EnumerateArray().ToArray();if(stages.Length!=4)throw Error("PhysicalHoldRoster","/hold","No stage removal or additional trial depth.");
            string previous=SourceBit(sink.GetProperty("originalBit"));var stageRows=new List<object>();
            for(int index=0;index<4;index++)
            {
                string name=Text(stages[index],"cellName");if(!roster.Add(name)||!cells.TryGetProperty(name,out var cell)||Text(cell,"type")!="TRELLIS_COMB"||Param(cell,"MODE","LOGIC")!="LOGIC")throw Error("PhysicalHoldCell","/hold/"+name,"Every distinct declared buffer must survive as a native LUT.");
                string bel=Text(cell.GetProperty("attributes"),"NEXTPNR_BEL");if(!Regex.IsMatch(bel,@"^X[0-9]+/Y[0-9]+/SLICE[A-D]\.K[01]$",RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1))||!bels.Add(bel)||cells.EnumerateObject().Count(c=>c.Value.GetProperty("attributes").TryGetProperty("NEXTPNR_BEL",out var b)&&b.GetString()==bel)!=1)throw Error("PhysicalHoldBel","/hold/"+name,"Each buffer needs its own unique native LUT BEL.");
                string init=Param(cell,"INITVAL","");if(init.Length!=16||init.Any(b=>b is not('0' or '1')))throw Error("PhysicalHoldTruth","/hold/"+name,"Complete exact native truth table required.");
                string? active=IdentityPin(cell);
                if(active is null)throw Error("PhysicalHoldTruth","/hold/"+name,"Only a complete positive single-variable identity under explicit A-D pin permutation is admitted.");
                var connections=cell.GetProperty("connections");foreach(var connected in connections.EnumerateObject().Where(p=>p.Value.GetArrayLength()!=0))if(connected.Name is not("A" or "B" or "C" or "D" or "F"))throw Error("PhysicalHoldCell","/hold/"+name,"No extra carry/mux function may replace a buffer.");
                if(Connection(cell,active)!=previous)throw Error("PhysicalHoldChain","/hold/"+name,"Changed, bypassed or reordered predecessor.");
                string output=Connection(cell,"F");string nextName=index==3?source:Text(stages[index+1],"cellName");string? nextPin=index==3?nativePin:null;
                var users=cells.EnumerateObject().SelectMany(c=>c.Value.GetProperty("port_directions").EnumerateObject().Where(p=>p.Value.GetString()=="input").Select(p=>(Cell:c.Name,Pin:p.Name,Connections:c.Value.GetProperty("connections").GetProperty(p.Name)))).Where(p=>p.Connections.EnumerateArray().Any(b=>b.GetRawText()==output)&&(!declaredBuffers.Contains(p.Cell)||p.Pin==IdentityPin(cells.GetProperty(p.Cell)))).ToArray();
                if(users.Length!=1||users[0].Cell!=nextName||nextPin is not null&&users[0].Pin!=nextPin)throw Error("PhysicalHoldFanout","/hold/"+name,"Every stage output must feed exactly its next retained stage or declared register sink.");
                stageRows.Add(new{name,bel,activePin=active,init,nativeInput=previous,nativeOutput=output,truthTableAssignmentsChecked=16});previous=output;
            }
            if(Connection(ff,nativePin)!=previous)throw Error("PhysicalHoldSink","/hold/"+source,"Final buffer must drive the same actual data/control sink.");
            rows.Add(new{sourceName=source,role,originalPin=pin,nativePin,stages=stageRows});
        }
        var actualNames=cells.EnumerateObject().Where(c=>c.Name.StartsWith("$chdl_hold$",StringComparison.Ordinal)).Select(c=>c.Name).ToHashSet(StringComparer.Ordinal);
        if(!actualNames.SetEquals(roster))throw Error("PhysicalHoldRoster","/hold","Missing, foreign or extra hold-buffer identities.");
        return CanonicalJson.Parse(JsonSerializer.Serialize(new{schema="chdl.eda.ecp5-actual-hold-buffer-retention.v1",sinkCount=sinks.Length,bufferDepth=4,retainedBufferCells=roster.Count,sourceAncestryVerified=true,allFourStagesRetained=true,rows,actualTimingPassInferred=false,physicalGuarantee=false}));
    }
    private static EdaDocument SealWithHold(object payload,JsonElement? hold,string schema)
    {
        if(hold is null)return Seal(payload);var node=JsonSerializer.SerializeToNode(payload,Json)!.AsObject();node["schema"]=schema;node["holdPreparation"]=JsonNode.Parse(hold.Value.GetRawText());return Seal(node);
    }
    internal static JsonElement ValidateControlLineage(EdaDocument model,JsonElement parent,JsonElement native)
    {
        var reconciled=new List<object>();
        var inventory=model.Data.GetProperty("inventory");var names=inventory.GetProperty("cells").EnumerateArray().ToDictionary(c=>Text(c,"sourceName"),c=>Text(c,"id"),StringComparer.Ordinal);
        var actual=inventory.GetProperty("checks").EnumerateArray().Select(c=>Text(c,"signal")).ToHashSet(StringComparer.Ordinal);
        var cells=native.GetProperty("modules").GetProperty("top").GetProperty("cells");
        foreach(var ff in parent.GetProperty("flipFlops").EnumerateArray())
        {
            string name=Text(ff,"cellId");var cell=cells.GetProperty(name);var parameters=cell.GetProperty("parameters");
            string P(string key,string fallback)=>parameters.TryGetProperty(key,out var value)?value.GetString()!.TrimEnd(' '):fallback;
            if((P("REGSET","RESET")=="SET"?"1":"0")!=Text(ff,"initialization")||P("CLKMUX","CLK")!=Text(ff,"clockMux"))throw Error("PhysicalRegisterModeLineage","/cells/"+name,"Initial state and positive root-clock mode must retain the qualified mapped parent.");
            string enable=Text(ff,"enable"),ce=P("CEMUX","1");
            if(ce!=(enable=="constant1"?"1":enable=="constant0"?"0":enable.Split(':')[0]))throw Error("PhysicalRegisterModeLineage","/cells/"+name,"Register enable polarity/mode changed from the qualified mapped parent.");
            string reset=Text(ff,"reset");string[] parts=reset.Split(':');
            if(parts.Length!=4||P("LSRMUX","LSR")!=parts[1]||P("SRMODE","LSR_OVER_CE")!=parts[3])throw Error("PhysicalRegisterModeLineage","/cells/"+name,"Synchronous reset polarity/priority changed from the mapped parent.");
            foreach(var control in ff.GetProperty("controlEndpoints").EnumerateArray())
                if(Text(control,"applicability").StartsWith("Active",StringComparison.Ordinal)&&!actual.Contains(names[name]+"/"+Text(control,"pin")))throw Error("PhysicalControlLineage","/inventory","An applicable mapped control disappeared from routed timing checks.");
            if(parts[0]=="inactive")
            {
                var pin=cell.GetProperty("connections").GetProperty("LSR");
                if(pin.GetArrayLength()==0)
                {
                    if(reset!="inactive:LSR:0:LSR_OVER_CE"||P("LSRMUX","LSR")!="LSR"||P("SRMODE","LSR_OVER_CE")!="LSR_OVER_CE")throw Error("PhysicalRegisterModeLineage","/cells/"+name,"Only the accepted exact inactive-LSR0 parent supports this native constant removal.");
                    reconciled.Add(new{sourceName=name,objectId=names[name]+"/LSR",role="SynchronousReset",disposition="NotApplicable",classification="QualifiedParentConstantRemovedByNativePacking",parentReset=reset,parentInitialization=Text(ff,"initialization"),nativeLsrConnectionCount=0});continue;
                }
                if(pin.GetArrayLength()!=1)throw Error("PhysicalRegisterModeLineage","/cells/"+name,"Explicit inactive reset connection required.");
                string? constant=pin[0].ValueKind==JsonValueKind.String?pin[0].GetString():null;
                foreach(var c in cells.EnumerateObject().Where(c=>Text(c.Value,"type") is "GND" or "VCC"))
                    if(c.Value.GetProperty("connections").GetProperty("F")[0].GetRawText()==pin[0].GetRawText())constant=Text(c.Value,"type")=="VCC"?"1":"0";
                if(constant!=parts[2])throw Error("PhysicalRegisterModeLineage","/cells/"+name,"Inactive reset must remain the exact source-bound constant, not an invented N/A.");
            }
        }
        return CanonicalJson.Parse(JsonSerializer.Serialize(reconciled));
    }
    private static void ValidateLocations(JsonElement native,JsonElement goal)
    {
        var top=native.GetProperty("modules").GetProperty("top");
        foreach(var port in goal.GetProperty("interface").EnumerateArray())
        {
            string name=Text(port,"name"),site=Text(port,"site");
            string bel=name switch{"clk"=>"X0/Y68/PIOC","led"=>"X0/Y62/PIOD","uart_tx"=>"X90/Y20/PIOC",_=>throw Error("PhysicalPinBinding","/ports","Original pin inventory required.")};var bits=top.GetProperty("ports").GetProperty(name).GetProperty("bits");
            if(bits.GetArrayLength()!=1)throw Error("PhysicalPinBinding","/ports","Scalar full-reference pin required.");
            string bit=bits[0].GetRawText();var ios=top.GetProperty("cells").EnumerateObject().Where(c=>Text(c.Value,"type")=="TRELLIS_IO"&&c.Value.GetProperty("connections").GetProperty("B").GetArrayLength()==1&&c.Value.GetProperty("connections").GetProperty("B")[0].GetRawText()==bit).ToArray();
            if(ios.Length!=1||Text(ios[0].Value.GetProperty("attributes"),"LOC")!=site||Text(ios[0].Value.GetProperty("attributes"),"IO_TYPE")!="LVCMOS33"||Text(ios[0].Value.GetProperty("attributes"),"NEXTPNR_BEL")!=bel)throw Error("PhysicalPinBinding","/ports/"+name,"Exact selected package pin/electrical attributes required.");
        }
    }
    internal static JsonElement Resources(JsonElement native,string report,JsonElement parent,string variant)
    {
        // Native vendor JSON has real-valued non-resource diagnostics. Only
        // explicitly integral utilization fields are consumed as resource data.
        using var d=JsonDocument.Parse(report,new(){MaxDepth=128});int reportItems=0;
        void Unique(JsonElement e)
        {
            if(++reportItems>65536)throw Error("PhysicalNativeReportShape","/report","Bounded native report required.");
            if(e.ValueKind==JsonValueKind.Object){var names=new HashSet<string>(StringComparer.Ordinal);foreach(var p in e.EnumerateObject()){if(!names.Add(p.Name))throw Error("PhysicalNativeReportShape","/report","Duplicate native report property.");Unique(p.Value);}}
            else if(e.ValueKind==JsonValueKind.Array)foreach(var item in e.EnumerateArray())Unique(item);
        }
        Unique(d.RootElement);var util=d.RootElement.GetProperty("utilization");
        var cells=native.GetProperty("modules").GetProperty("top").GetProperty("cells").EnumerateObject().ToArray();
        int Count(string type)=>cells.Count(c=>Text(c.Value,"type")==type);
        int Used(string type){var v=util.GetProperty(type);int n=v.GetProperty("used").GetInt32(),cap=v.GetProperty("available").GetInt32();if(n<0||cap<1||n>cap)throw Error("PhysicalResourceRange","/utilization","Native resource range invalid.");return n;}
        string[] counted=["TRELLIS_FF","TRELLIS_COMB","TRELLIS_IO","DCCA","GND","VCC"];
        foreach(string type in counted)if(Count(type)!=Used(type))throw Error("PhysicalResourceMismatch","/utilization/"+type,"Routed object counts disagree with native utilization.");
        foreach(var type in util.EnumerateObject())if(!counted.Contains(type.Name,StringComparer.Ordinal)&&Used(type.Name)!=0)throw Error("PhysicalResourceCap","/utilization/"+type.Name,"Only the completely modeled selected primitive set may consume resources.");
        foreach(string type in new[]{"DP16KD","MULT18X18D","ALU54B","EHXPLLL","TRELLIS_RAMW","IOLOGIC","SIOLOGIC"})_ = Used(type);
        var carries=cells.Where(c=>Text(c.Value,"type")=="TRELLIS_COMB"&&c.Value.GetProperty("parameters").TryGetProperty("MODE",out var mode)&&mode.GetString()!.TrimEnd(' ')=="CCU2").ToArray();
        int parentCarry=parent.GetProperty("cellCounts").TryGetProperty("CCU2C",out var count)?count.GetInt32():0;
        var carryGroups=new Dictionary<string,Dictionary<int,JsonProperty>>(StringComparer.Ordinal);
        foreach(var cell in carries)
        {
            var name=Regex.Match(cell.Name,@"^(.+)\$CCU2_COMB([01])$",RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1));
            if(!name.Success)throw Error("PhysicalCarryNormalization","/resources","Every native carry half must retain its explicit original/packer pair identity.");
            string pair=name.Groups[1].Value;int lane=int.Parse(name.Groups[2].Value,CultureInfo.InvariantCulture);
            if(!carryGroups.TryGetValue(pair,out var group))carryGroups.Add(pair,group=[]);
            if(!group.TryAdd(lane,cell))throw Error("PhysicalCarryNormalization","/resources","Duplicate named carry half.");
        }
        var occupied=new HashSet<string>(StringComparer.Ordinal);var pairRows=new List<object>();int mappedPairs=0,packingPairs=0;
        string? Bit(JsonProperty cell,string port){var connections=cell.Value.GetProperty("connections");if(!connections.TryGetProperty(port,out var bits)||bits.GetArrayLength()==0)return null;if(bits.GetArrayLength()!=1)throw Error("PhysicalCarryNormalization","/resources","Scalar carry connection required.");return bits[0].GetRawText();}
        string P(JsonProperty cell,string key)=>Text(cell.Value.GetProperty("parameters"),key).TrimEnd(' ');
        HashSet<string> Connected(JsonProperty cell)=>cell.Value.GetProperty("connections").EnumerateObject().Where(p=>p.Value.GetArrayLength()!=0).Select(p=>p.Name).ToHashSet(StringComparer.Ordinal);
        object Half(JsonProperty cell)=>new{name=cell.Name,bel=Text(cell.Value.GetProperty("attributes"),"NEXTPNR_BEL"),parametersHash=CanonicalJson.Hash(cell.Value.GetProperty("parameters")),connections=cell.Value.GetProperty("connections")};
        foreach(var entry in carryGroups.OrderBy(p=>p.Key,StringComparer.Ordinal))
        {
            if(entry.Value.Count!=2||!entry.Value.ContainsKey(0)||!entry.Value.ContainsKey(1))throw Error("PhysicalCarryNormalization","/resources","Every actual physical carry pair needs both retained halves.");
            var zero=entry.Value[0];var one=entry.Value[1];string? pairBel=null;
            for(int lane=0;lane<2;lane++)
            {string bel=Text(entry.Value[lane].Value.GetProperty("attributes"),"NEXTPNR_BEL");var m=Regex.Match(bel,@"^(X[0-9]+/Y[0-9]+/SLICE[A-D])\.K([01])$",RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1));if(!m.Success||m.Groups[2].Value!=lane.ToString(CultureInfo.InvariantCulture)||!occupied.Add(bel)||pairBel is not null&&pairBel!=m.Groups[1].Value)throw Error("PhysicalCarryNormalization","/resources","Unique colocated K0/K1 carry BELs required.");pairBel=m.Groups[1].Value;}
            string origin="MappedParentCountReconciledNativePair";
            if(entry.Key.StartsWith("$nextpnr_CCU2C_",StringComparison.Ordinal))
            {
                // Pinned nextpnr a2c647... ecp5/pack.cc (blob
                // 46e7fb00712863a2e9492964e1ef401bfdcfc5ef), lines605-680:
                // make_carry_feed_in/out introduce these exact truth-table,
                // injection and connection shapes. Never infer from name alone.
                // https://github.com/YosysHQ/nextpnr/blob/a2c6479977d64d312686d853a93941744fdbeacf/ecp5/pack.cc
                bool named=Regex.IsMatch(entry.Key,@"^\$nextpnr_CCU2C_[0-9]+$",RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1));
                bool inner=Bit(zero,"FCO") is string zco&&zco==Bit(one,"FCI");
                bool feedIn=P(zero,"INITVAL")=="0000000000001010"&&P(one,"INITVAL")=="1111111111111111"&&P(zero,"CCU2_INJECT1")=="NO"&&P(one,"CCU2_INJECT1")=="YES"&&Connected(zero).SetEquals(new[]{"A","FCO"})&&Connected(one).SetEquals(new[]{"FCI","FCO"});
                bool feedOut=P(zero,"INITVAL")=="0000000000000000"&&P(one,"INITVAL")=="0000000000001010"&&P(zero,"CCU2_INJECT1")=="NO"&&P(one,"CCU2_INJECT1")=="NO"&&Connected(zero).SetEquals(new[]{"FCI","F","FCO"})&&Connected(one).SetEquals(new[]{"FCI"});
                bool outer=feedIn?carries.Any(c=>!c.Name.StartsWith("$nextpnr_CCU2C_",StringComparison.Ordinal)&&Bit(c,"FCI")==Bit(one,"FCO")):feedOut&&carries.Any(c=>!c.Name.StartsWith("$nextpnr_CCU2C_",StringComparison.Ordinal)&&Bit(c,"FCO")==Bit(zero,"FCI"));
                if(!named||!inner||!outer||!feedIn&&!feedOut)throw Error("PhysicalCarryNormalization","/resources/"+entry.Key,"Additional carry pair lacks the exact pinned feed-in/out parameter and chain-connectivity proof.");
                origin=feedIn?"PinnedNativePackerFeedIn":"PinnedNativePackerFeedOut";packingPairs++;
            }
            else mappedPairs++;
            pairRows.Add(new{id=entry.Key,physicalPairBel=pairBel,origin,half0=Half(zero),half1=Half(one),includedInCap=true});
        }
        if(mappedPairs!=parentCarry)throw Error("PhysicalCarryNormalization","/resources","All parent carry pairs must reconcile by count; parent report does not supply a primitive identity roster.");
        int carryHalves=carries.Length,physicalPairs=carryGroups.Count,logic=Count("TRELLIS_COMB")-carryHalves,ffs=Count("TRELLIS_FF");
        if(logic>512||ffs>128||physicalPairs>64||parentCarry>64||variant=="B"&&carryHalves!=0)throw Error("PhysicalResourceCap","/resources","Original stage-normalized caps apply to every actual pair, including native packer carry overhead.");
        int slices=cells.Where(c=>Text(c.Value,"type") is "TRELLIS_FF" or "TRELLIS_COMB").Select(c=>Text(c.Value.GetProperty("attributes"),"NEXTPNR_BEL")).Select(b=>b[..b.LastIndexOf('.')]).Distinct(StringComparer.Ordinal).Count();
        return CanonicalJson.Parse(JsonSerializer.Serialize(new{stage="PackedRoutedImplementation",units="NativePrimitiveAndPackedBelCounts",lut4Logic=logic,flipFlops=ffs,ccu2c=physicalPairs,mappedParentCcu2c=parentCarry,mappedNamedNativePairs=mappedPairs,additionalPackerPairs=packingPairs,carryHalfBels=carryHalves,carryPairs=pairRows,parentCarryIdentityRosterAvailable=false,parentCountLineage="QualifiedParentReportCountAndActualProducerBoundMappedInputHash;IndependentAuditUsesOriginalMappedJson",totalCombBels=Count("TRELLIS_COMB"),packedSlices=slices,blockRam=0,dsp=0,pll=0,nativeReportHash=Ecp5PhysicalTimingWire.HashText(report),complete=true}));
    }
    private static JsonElement AnnotationInventory(EdaDocument model)
    {
        var inventory=model.Data.GetProperty("inventory");var ports=inventory.GetProperty("ports").EnumerateArray().ToDictionary(p=>Text(p,"id"));int cells=0,nets=0,inputs=0,outputs=0;
        foreach(var arc in inventory.GetProperty("arcs").EnumerateArray())
        {string from=Text(arc,"from"),to=Text(arc,"to"),origin=Text(arc,"origin"),fc=Text(ports[from],"cellId"),tc=Text(ports[to],"cellId");if(origin=="logical-top-boundary"){if(fc.Length==0)inputs++;else outputs++;}else if(origin=="routed-sdf"&&fc!=tc)nets++;else cells++;}
        int checks=inventory.GetProperty("checks").GetArrayLength();return CanonicalJson.Parse(JsonSerializer.Serialize(new Dictionary<string,int>{{"cell arcs",cells},{"internal net arcs",nets},{"net arcs from primary inputs",inputs},{"net arcs to primary outputs",outputs},{"cell setup arcs",checks},{"cell hold arcs",checks}}));
    }
    private static string EndpointScript(JsonElement context,EdaDocument model,JsonElement queries,string queryHash)
    {
        var s=new StringBuilder("puts \"CHDL_CONTEXT "+CanonicalJson.Hash(context,"recordIntegrity")+"\"\nputs \"CHDL_MODEL "+model.Identity+"\"\nputs \"CHDL_GOAL "+Fixed["goalRawHash"]+"\"\nputs \"CHDL_QUERYSET "+queryHash+"\"\n");
        foreach(var q in queries.EnumerateArray())
        {string endpoint=Text(q,"endpoint"),kind=Text(q,"kind");if(!Regex.IsMatch(endpoint,@"^c[0-9]+/(?:DI|M|CE|LSR)$",RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1)))throw Error("PhysicalEndpointSelector","/queries","Exact independently enumerated data/control pin required.");s.Append("set p [find_timing_paths -to [get_pins {").Append(endpoint).Append("}] -path_delay ").Append(kind=="setup"?"max":"min").Append(" -group_path_count 1]\nputs \"PATHCOUNT ").Append(endpoint).Append(' ').Append(kind).Append(" [llength $p]\"\nif {[llength $p]!=1} {error \"endpoint missing\"}\nputs \"BOUND ").Append(endpoint).Append(' ').Append(kind).Append(" [get_property [lindex $p 0] slack]\"\n");}
        return s.ToString();
    }
    private static JsonElement Sorted(IEnumerable<object> rows,string key)=>CanonicalJson.Parse(JsonSerializer.Serialize(rows.Select(r=>JsonSerializer.SerializeToElement(r)).OrderBy(r=>Text(r,key),StringComparer.Ordinal)));
    private static Ecp5ManagedFile File(string name,string content)=>new(name,content,Ecp5PhysicalTimingWire.HashText(content),Utf8.GetByteCount(content));
    private static EdaDocument Seal(object payload)
    {
        var p=CanonicalJson.Parse(JsonSerializer.Serialize(payload,Json),MaxBundleBytes-200);string hash=CanonicalJson.Hash(p),text=CanonicalJson.Canonical(p);
        text=text[..^1]+",\"recordIntegrity\":{\"algorithm\":\"sha256\",\"payloadHash\":\""+hash+"\"}}";
        return new EdaDocument(CanonicalJson.Parse(text,MaxBundleBytes));
    }
    private static JsonElement Receipt(string json,string[] fields){var r=CanonicalJson.Parse(json,65536);Keys(r,fields);Keys(r.GetProperty("recordIntegrity"),"algorithm","payloadHash");CanonicalJson.VerifyIntegrity(r);return r;}
    private static void Match(string raw,JsonElement context,string field){if(Ecp5PhysicalTimingWire.HashText(raw)!=Text(context,field))throw Error("PhysicalManagedStaleInput","/context/"+field,"Raw producer input differs.");}
    private static void GuidText(string value){if(!Guid.TryParseExact(value,"D",out var id)||id==Guid.Empty)throw Error("PhysicalManagedNonce","/context","Current job/attempt identity required.");}
    private static string Text(JsonElement e,string key)=>e.GetProperty(key).GetString()??throw Error("PhysicalManagedShape","/"+key,"Text required.");
    private static void Is(JsonElement e,string key,string expected){if(Text(e,key)!=expected)throw Error("PhysicalManagedBinding","/"+key,"Original input or scope differs.");}
    private static void Hash(string value){if(value.Length!=64||value.Any(c=>c is not(>= '0' and <= '9' or >= 'a' and <= 'f')))throw Error("PhysicalManagedHash","/context","Exact lowercase SHA256 required.");}
    private static void Keys(JsonElement e,params string[] fields){if(e.ValueKind!=JsonValueKind.Object||!e.EnumerateObject().Select(p=>p.Name).ToHashSet(StringComparer.Ordinal).SetEquals(fields))throw Error("PhysicalManagedShape","/","Closed original context required.");}
    private static void Limit(string value,int cap){if(value is null||Utf8.GetByteCount(value)>cap)throw Error("PhysicalManagedLimit","/input","Bounded UTF8 input required.");}
    private static Ecp5PhysicalManagedException Error(string code,string location,string message)=>new(code,location,message);
}
