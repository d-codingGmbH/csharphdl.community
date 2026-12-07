using System.Globalization;
using System.Text;
using System.Text.Json;
using CSharpHDL.Protocol;

namespace CSharpHDL.Eda;

public sealed record Ecp5ManagedPrepareInput(string NetlistJson,string Sdf,string CellDatabaseJson,string SourceText,
    string RequirementsJson,string BindingJson,string ContextJson);
public sealed record Ecp5ManagedFile(string Name,string Content,string Sha256,int Bytes);
public sealed class Ecp5ManagedException(string code,string location,string message):Exception(message)
{public string Code{get;}=code;public string Location{get;}=location;}
public sealed class Ecp5ManagedPreparation
{
    internal Ecp5ManagedPreparation(EdaDocument model,EdaDocument inventory,EdaDocument coverageInput,IEnumerable<Ecp5ManagedFile> files)
    {Model=model;Inventory=inventory;CoverageInput=coverageInput;Files=Array.AsReadOnly(files.ToArray());}
    public EdaDocument Model{get;}public EdaDocument Inventory{get;}public EdaDocument CoverageInput{get;}
    public IReadOnlyList<Ecp5ManagedFile> Files{get;}
}
public sealed record Ecp5ManagedVerification(EdaDocument Report,int ExitCode);

/// <summary>Bounded pure managed stages. Native execution and its controller receipts belong to the owning worker.</summary>
public static partial class Ecp5ManagedStages
{
    public const string ContextVersion="chdl.eda.ecp5-managed-context.v1";
    public const string ProcessVersion="chdl.eda.ecp5-native-process.v1";
    public const string BundleVersion="chdl.eda.ecp5-managed-coverage-input.v1";
    public const int MaxBundleBytes=16*1024*1024;
    public const int MaxLogBytes=4*1024*1024;
    public const string TimingDatabaseHash="adb7b2617eb3d3d214752b042e29caef504de70ea290221a4498d89a596bd3d1";
    private static readonly UTF8Encoding Utf8=new(false,true);
    private static readonly JsonSerializerOptions Camel=new(){PropertyNamingPolicy=JsonNamingPolicy.CamelCase};
    private static readonly string[] ContextFields=["schema","jobPlanHash","passivePlanHash","jobId","attemptId","stageId","sourceHash","requirementsFileHash","originalGoalHash","originalRequirementsHash","bindingFileHash","fixtureBindingHash","selectedReferenceBoardHash","nativeToolProfileHash","pinDatabaseHash","timingDatabaseHash","toolBindingsHash","managedAdapterHash","openStaExecutableHash","netlistHash","sdfHash","recordIntegrity"];
    private static readonly string[] FileNames=["mapped.v","mapped.lib","mapped.sdf","mapped.sdc","model.json","inventory.json","endpoint-queries.tcl","coverage-input.json"];

    public static Ecp5ManagedPreparation Prepare(Ecp5ManagedPrepareInput input,CancellationToken token=default)
    {
        try{return PrepareCore(input,token);}
        catch(Ecp5ManagedException){throw;}catch(Ecp5TimingException){throw;}catch(Ecp5CoverageException){throw;}
        catch(Exception e)when(e is ProtocolContractException or JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException or FormatException or OverflowException or NullReferenceException)
        {throw Error("ManagedShape","/","Malformed or excessive managed stage input.");}
    }
    private static Ecp5ManagedPreparation PrepareCore(Ecp5ManagedPrepareInput input,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();ArgumentNullException.ThrowIfNull(input);
        Limit(input.NetlistJson,Ecp5TimingWire.MaxNativeBytes);Limit(input.Sdf,Ecp5TimingWire.MaxNativeBytes);Limit(input.CellDatabaseJson,Ecp5TimingWire.MaxNativeBytes);
        Limit(input.SourceText,16384);Limit(input.RequirementsJson,65536);Limit(input.BindingJson,32768);Limit(input.ContextJson,32768);
        var receipt=ParseReceipt(input.ContextJson,ContextFields);Is(receipt,"schema",ContextVersion);Is(receipt,"stageId","deriveTiming");
        foreach(var p in receipt.EnumerateObject().Where(p=>p.Name.EndsWith("Hash",StringComparison.Ordinal)))Hash(p.Value.GetString()!);
        GuidText(Text(receipt,"jobId"));GuidText(Text(receipt,"attemptId"));
        MatchHash(input.NetlistJson,receipt,"netlistHash");MatchHash(input.Sdf,receipt,"sdfHash");MatchHash(input.SourceText,receipt,"sourceHash");
        MatchHash(input.RequirementsJson,receipt,"requirementsFileHash");MatchHash(input.BindingJson,receipt,"bindingFileHash");
        if(Ecp5TimingWire.HashText(input.CellDatabaseJson)!=TimingDatabaseHash||Text(receipt,"timingDatabaseHash")!=TimingDatabaseHash||Text(receipt,"pinDatabaseHash")!="1035ba65087d49d84351898398a4c621a1b098e38486229cd698db6c4ccd0977")throw Error("ManagedDatabase","/context","Exact selected pin/timing databases required.");
        var requirements=CanonicalJson.Parse(input.RequirementsJson,65536);var binding=CanonicalJson.Parse(input.BindingJson,32768);
        string goalHash=CanonicalJson.Hash(requirements),bindingHash=CanonicalJson.Hash(binding);
        if(goalHash!=Text(receipt,"originalGoalHash")||goalHash!=Text(receipt,"originalRequirementsHash")||bindingHash!=Text(receipt,"fixtureBindingHash"))throw Error("ManagedChangedGoal","/context","Original goal/requirements/binding content differs.");
        var registered=ValidateGoal(requirements,binding,input.SourceText,receipt);
        var native=CanonicalJson.Parse(input.NetlistJson,Ecp5TimingWire.MaxNativeBytes);var modules=native.GetProperty("modules");
        if(modules.EnumerateObject().Count()!=1)throw Error("ManagedTop","/netlist","One selected flattened module required.");
        // The pinned nextpnr native export renames the source timing_fixture root to top.
        string top=modules.EnumerateObject().Single().Name;if(top!="top")throw Error("ManagedTop","/netlist","Exact selected native routed top required.");
        var module=modules.GetProperty(top);var cells=module.GetProperty("cells").EnumerateObject().OrderBy(c=>c.Name,StringComparer.Ordinal).ToArray();
        if(cells.Length is <1 or >Ecp5TimingWire.MaxCells)throw Error("ManagedLimit","/netlist/cells","Bounded actual primitive inventory required.");
        var regs=new List<(string Id,string Data,string Output,string Clock,string Source)>();
        for(int n=0;n<cells.Length;n++)
        {
            token.ThrowIfCancellationRequested();var c=cells[n];if(Text(c.Value,"type")!="TRELLIS_FF")continue;
            string mode=Text(c.Value.GetProperty("parameters"),"SD").Trim();if(mode is not("0" or "1"))throw Error("ManagedMode","/netlist/cells","Known register mode required.");
            string id="c"+n;regs.Add((id,id+"/"+(mode=="1"?"DI":"M"),id+"/Q",id+"/CLK",c.Name));
        }
        if(regs.Count!=8)throw Error("ManagedFixtureInventory","/netlist/cells","Registered eight-bit fixture must retain all eight state registers.");
        var actualPorts=module.GetProperty("ports").EnumerateObject().OrderBy(p=>p.Name,StringComparer.Ordinal).ToArray();
        if(!actualPorts.Select(p=>p.Name).ToHashSet(StringComparer.Ordinal).SetEquals(registered.Ports.Select(p=>p.Name)))throw Error("ManagedPortInventory","/netlist/ports","Actual fixture port inventory differs from original goal.");
        var contextPorts=registered.Ports.ToArray();var manifestRows=new List<object>();var endpoints=new List<object>();var starts=regs.Select(r=>r.Output).ToList();
        var sources=new List<object>();
        object Rule(string id,string obj,string kind,string disposition,string? clock,string? min,string? max,string? rationale)=>new{id,objectId=obj,kind,disposition,clockId=clock,minPs=min,maxPs=max,rationaleHash=rationale,selectorId="s:"+obj};
        foreach(var r in regs){manifestRows.Add(Rule("register:"+r.Data,r.Data,"RegisterData","Constrained","root",null,null,null));endpoints.Add(new{id=r.Data,role="RegisterData"});sources.Add(new{id=r.Data,sourceName=r.Source+"/"+r.Data.Split('/')[1]});}
        var assumptions=new List<object>{new{id="source-clock",hash=registered.Clock.AssumptionsHash}};
        for(int n=0;n<actualPorts.Length;n++)
        {
            var raw=actualPorts[n];var p=contextPorts.Single(p=>p.Name==raw.Name);string id="p"+n;
            if(Text(raw.Value,"direction")!=p.Direction||raw.Value.GetProperty("bits").GetArrayLength()!=1)throw Error("ManagedPortInventory","/netlist/ports","Original scalar port direction/width differs.");
            endpoints.Add(new{id,role=p.Role});sources.Add(new{id,sourceName=p.Name});
            if(p.Role=="AsyncObservation"){manifestRows.Add(Rule(p.RequirementId,id,p.Role,"NotApplicable",null,null,null,p.RationaleHash));assumptions.Add(new{id="observation:"+p.Name,hash=p.RationaleHash});}
            else manifestRows.Add(Rule(p.RequirementId,id,p.Role,"Constrained","root",p.MinimumPs,p.MaximumPs,null));
            if(p.Role=="SyncDataInput")starts.Add(id);
        }
        JsonElement Sorted(IEnumerable<object> rows,string key)=>CanonicalJson.Parse(JsonSerializer.Serialize(rows.Select(r=>JsonSerializer.SerializeToElement(r)).OrderBy(r=>Text(r,key),StringComparer.Ordinal)));
        var rules=Sorted(manifestRows,"objectId");
        var actualInventory=CanonicalJson.Parse(JsonSerializer.Serialize(new{endpoints=Sorted(endpoints,"id"),startpoints=starts.Order(StringComparer.Ordinal),clockSinks=regs.Select(r=>r.Clock).Order(StringComparer.Ordinal),checks=regs.OrderBy(r=>r.Data,StringComparer.Ordinal).Select(r=>new{signal=r.Data,clock=r.Clock})}));
        var timingContext=new Ecp5TimingContext(Text(receipt,"sourceHash"),CanonicalJson.Hash(CanonicalJson.Parse(JsonSerializer.Serialize(new{profile="native-eight-bit-qualification-fixture-v1",fixture=registered.Id,sourceHash=Text(receipt,"sourceHash")}))),
            goalHash,CanonicalJson.Hash(rules),Text(receipt,"nativeToolProfileHash"),TimingDatabaseHash,CanonicalJson.Hash(receipt,"recordIntegrity"),Text(receipt,"managedAdapterHash"),bindingHash,top,new("LFE5U-45F","CABGA381","6"),registered.Clock,contextPorts);
        var timingInput=new Ecp5TimingInput(Ecp5TimingWire.InputVersion,timingContext,input.NetlistJson,input.Sdf,input.CellDatabaseJson);
        var timingExpected=new Ecp5TimingExpected(Ecp5TimingWire.ContextIdentity(timingContext),Ecp5TimingWire.HashText(input.NetlistJson),Ecp5TimingWire.HashText(input.Sdf),TimingDatabaseHash);
        var model=Ecp5RoutedTiming.Build(timingInput,timingExpected);
        var clock=registered.Clock;
        var manifest=CanonicalJson.Parse(JsonSerializer.Serialize(new{schema=Ecp5ConstraintCoverage.ManifestVersion,contextHash=timingExpected.ContextHash,inventory=actualInventory,
            clocks=new[]{new{id=clock.Id,port=clock.Port,sourceClockId=(string?)null,periodPs=clock.PeriodPs,setupUncertaintyPs=clock.SetupUncertaintyPs,holdUncertaintyPs=clock.HoldUncertaintyPs,assumptionsHash=clock.AssumptionsHash}},assumptions,
            requirements=rules,selectors=rules.EnumerateArray().Select(r=>new{id=Text(r,"selectorId"),expectedIds=new[]{Text(r,"objectId")},actualIds=new[]{Text(r,"objectId")}}),supportedChecks=new[]{"setup","hold","clockUncertainty","ioMinMax","observationApplicability"},reportedSlack=new{setupPs=(string?)null,holdPs=(string?)null}}));
        string manifestText=CanonicalJson.Canonical(manifest);var coverageExpected=new Ecp5CoverageExpected(Ecp5TimingWire.HashText(manifestText),CanonicalJson.Hash(actualInventory),CanonicalJson.Hash(rules));
        var coverageCertificate=Ecp5ConstraintCoverage.Certify(timingInput,timingExpected,manifestText,coverageExpected);
        var inventory=Seal(new{schema="chdl.eda.ecp5-managed-inventory.v1",contextHash=CanonicalJson.Hash(receipt,"recordIntegrity"),modelHash=model.Identity,actualInventory,sources=Sorted(sources,"id"),qualified=false},Ecp5TimingWire.MaxModelBytes);
        var expectedAnnotations=AnnotationInventory(model);var queries=QueryInventory(model);string queryHash=CanonicalJson.Hash(queries);
        string script=EndpointScript(receipt,model,goalHash,queries,queryHash);
        var coverageInput=Seal(new{schema=BundleVersion,input,timingInput,timingExpected,manifestJson=manifestText,coverageExpected,modelHash=model.Identity,inventoryHash=inventory.Identity,endpointQueriesHash=Ecp5TimingWire.HashText(script),queryHash,queries,expectedAnnotations,coverageCertificate=coverageCertificate.Data,qualified=false},MaxBundleBytes);
        var files=new List<Ecp5ManagedFile>();foreach(var f in model.Data.GetProperty("files").EnumerateArray())files.Add(File(Text(f,"name"),f.GetProperty("content").GetString()!));
        files.Add(File("model.json",model.Data.GetRawText()));files.Add(File("inventory.json",inventory.Data.GetRawText()));files.Add(File("endpoint-queries.tcl",script));files.Add(File("coverage-input.json",coverageInput.Data.GetRawText()));
        if(!files.Select(f=>f.Name).SequenceEqual(FileNames)||files.Sum(f=>(long)f.Bytes)>32*1024*1024)throw Error("ManagedOutputLimit","/files","Exact bounded eight-file preparation set required.");
        token.ThrowIfCancellationRequested();return new(model,inventory,coverageInput,files);
    }

    private sealed record RegisteredGoal(string Id,Ecp5TimingClock Clock,IReadOnlyList<Ecp5TimingPort> Ports);
    private static RegisteredGoal ValidateGoal(JsonElement r,JsonElement b,string source,JsonElement receipt)
    {
        Keys(r,"schema","scope","fixtureId","fixtureSourceHash","rootClock","ports","generatedClocks","exceptions","reset","completenessPolicy","mandatoryChecks","negativeTimingMayBeWaived");
        Is(r,"schema","chdl.eda.ecp5-planning-requirements.v1");Is(r,"scope","NativeQualificationFixtureOnly");
        string id=Text(r,"fixtureId");string sourceHash=id switch{"counter"=>"ec1406d0cd636c9b17a081c32c53d0c975b080a51b1830e7465235076a52d1bd","io-feedback"=>"d108aeb37585cdb3131ea8f6da2db6e47c79abe1c0f8f8f7be6ee658b0499274",_=>throw Error("ManagedUnsupportedFixture","/requirements","Registered native qualification fixture required.")};
        if(Text(r,"fixtureSourceHash")!=sourceHash||Ecp5TimingWire.HashText(source)!=sourceHash)throw Error("ManagedSource","/source","Exact original registered fixture source required.");
        var c=r.GetProperty("rootClock");Keys(c,"id","port","periodPs","setupUncertaintyPs","holdUncertaintyPs","assumptionsHash");
        Is(c,"id","root");Is(c,"port","clk");Is(c,"periodPs","40000");Is(c,"setupUncertaintyPs","600");Is(c,"holdUncertaintyPs","600");Hash(Text(c,"assumptionsHash"));
        if(Rows(r.GetProperty("generatedClocks"),8).Length!=0||Rows(r.GetProperty("exceptions"),16).Length!=0||r.GetProperty("negativeTimingMayBeWaived").GetBoolean())throw Error("ManagedChangedGoal","/requirements","Generated clocks, path exceptions or weakened timing goals are unsupported.");
        Is(r,"reset","NoExternalReset; initialization qualification remains separate");Is(r,"completenessPolicy","AllActualStageObjectsMustResolveToOriginalRequirementsBeforeTimingPass");
        string[] checks=["setup","hold","clockUncertainty",id=="counter"?"observationApplicability":"ioMinMax"];
        if(!Rows(r.GetProperty("mandatoryChecks"),8).Select(x=>x.GetString()).SequenceEqual(checks))throw Error("ManagedChangedGoal","/requirements/mandatoryChecks","Original mandatory checks must remain exact.");
        var ports=Rows(r.GetProperty("ports"),3).Select(p=>{Keys(p,"name","direction","role","requirementId","minPs","maxPs","rationaleHash");return new Ecp5TimingPort(Text(p,"name"),Text(p,"direction"),Text(p,"role"),Text(p,"requirementId"),Nullable(p,"minPs"),Nullable(p,"maxPs"),Nullable(p,"rationaleHash"));}).ToArray();
        string rationale=Ecp5TimingWire.HashText("Declared observation-only LED; no synchronous external capture clock. Exact endpoint only; physical electrical behavior remains unverified.");
        Ecp5TimingPort[] wanted=id=="counter"?[new("clk","input","RootClock","root",null,null,null),new("led","output","AsyncObservation","led",null,null,rationale)]:[new("clk","input","RootClock","root",null,null,null),new("led","output","SyncDataOutput","led","0","1000",null),new("din","input","SyncDataInput","din","1000","2000",null)];
        if(!ports.SequenceEqual(wanted))throw Error("ManagedChangedGoal","/requirements/ports","Every original scalar port/role/minimum/maximum/rationale must remain exact.");
        Keys(b,"schema","scope","fixtureId","selectedReferenceBoardHash","target","ports","physicalQualified","completeReferenceInterfaceImplemented");
        Is(b,"schema","chdl.eda.ecp5-fixture-binding.v1");Is(b,"scope","NativeQualificationFixtureOnly");Is(b,"fixtureId",id);
        if(Text(b,"selectedReferenceBoardHash")!=Text(receipt,"selectedReferenceBoardHash")||b.GetProperty("physicalQualified").GetBoolean()||b.GetProperty("completeReferenceInterfaceImplemented").GetBoolean())throw Error("ManagedBinding","/binding","Exact fixture/reference pointer without physical authority required.");
        var t=b.GetProperty("target");Keys(t,"device","package","speedGrade");Is(t,"device","LFE5U-45F");Is(t,"package","CABGA381");Is(t,"speedGrade","6");
        var bp=Rows(b.GetProperty("ports"),3);if(bp.Length!=wanted.Length)throw Error("ManagedBinding","/binding/ports","Exact fixture pin set required.");
        string[] names=id=="counter"?["clk","led"]:["clk","led","din"];string[] sites=id=="counter"?["P3","L2"]:["P3","L2","J17"];
        for(int n=0;n<bp.Length;n++){var p=bp[n];Keys(p,"name","direction","site","bank","ioStandard","declaredVccioMv");Is(p,"name",names[n]);Is(p,"site",sites[n]);Is(p,"direction",names[n]=="led"?"Output":"Input");Is(p,"ioStandard","LVCMOS33");if(p.GetProperty("bank").GetInt32()!=(names[n]=="din"?2:6)||p.GetProperty("declaredVccioMv").GetInt32()!=3300)throw Error("ManagedBinding","/binding/ports","Exact declared bank/voltage required.");}
        return new(id,new("root","clk","40000","600","600",Text(c,"assumptionsHash")),ports);
    }

    private static JsonElement AnnotationInventory(EdaDocument model)
    {
        var i=model.Data.GetProperty("inventory");var ports=i.GetProperty("ports").EnumerateArray().ToDictionary(p=>Text(p,"id"),StringComparer.Ordinal);
        int cells=0,nets=0,inputs=0,outputs=0;
        foreach(var a in i.GetProperty("arcs").EnumerateArray())
        {
            string from=Text(a,"from"),to=Text(a,"to"),origin=Text(a,"origin");
            string fc=Text(ports[from],"cellId"),tc=Text(ports[to],"cellId");
            if(origin=="logical-top-boundary"){if(fc.Length==0)inputs++;else if(tc.Length==0)outputs++;else throw Error("ManagedAnnotation","/inventory","Unknown external boundary.");}
            else if(origin=="routed-sdf"&&fc!=tc)nets++;else cells++;
        }
        int checks=i.GetProperty("checks").GetArrayLength();return CanonicalJson.Parse(JsonSerializer.Serialize(new Dictionary<string,int>{{"cell arcs",cells},{"internal net arcs",nets},{"net arcs from primary inputs",inputs},{"net arcs to primary outputs",outputs},{"cell setup arcs",checks},{"cell hold arcs",checks}}));
    }
    private static JsonElement QueryInventory(EdaDocument model)=>CanonicalJson.Parse(JsonSerializer.Serialize(model.Data.GetProperty("bounds").EnumerateArray().OrderBy(b=>Text(b,"endpoint"),StringComparer.Ordinal).SelectMany(b=>new[]{new{endpoint=Text(b,"endpoint"),kind="setup",expectedSlackPs=Text(b,"setupSlackPs")},new{endpoint=Text(b,"endpoint"),kind="hold",expectedSlackPs=Text(b,"holdSlackPs")}})));
    private static string EndpointScript(JsonElement receipt,EdaDocument model,string goal,JsonElement queries,string queryHash)
    {
        var s=new StringBuilder();s.Append("puts \"CHDL_CONTEXT ").Append(CanonicalJson.Hash(receipt,"recordIntegrity")).Append("\"\nputs \"CHDL_MODEL ").Append(model.Identity).Append("\"\nputs \"CHDL_GOAL ").Append(goal).Append("\"\nputs \"CHDL_QUERYSET ").Append(queryHash).Append("\"\n");
        foreach(var q in queries.EnumerateArray())
        {
            string endpoint=Text(q,"endpoint"),kind=Text(q,"kind");if(!System.Text.RegularExpressions.Regex.IsMatch(endpoint,@"^(?:c[0-9]+/(?:DI|M)|p[0-9]+)$",System.Text.RegularExpressions.RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1)))throw Error("ManagedSelector","/queries","Safe exact mapped endpoint required.");
            s.Append("set p [find_timing_paths -to [").Append(endpoint.Contains('/')?"get_pins":"get_ports").Append(" {").Append(endpoint).Append("}] -path_delay ").Append(kind=="setup"?"max":"min").Append(" -group_path_count 1]\nputs \"PATHCOUNT ").Append(endpoint).Append(' ').Append(kind).Append(" [llength $p]\"\nif {[llength $p]!=1} {error \"endpoint missing\"}\nputs \"BOUND ").Append(endpoint).Append(' ').Append(kind).Append(" [get_property [lindex $p 0] slack]\"\n");
        }
        return s.ToString();
    }
    private static Ecp5ManagedFile File(string name,string content)=>new(name,content,Ecp5TimingWire.HashText(content),Utf8.GetByteCount(content));
    private static EdaDocument Seal(object value,int cap)
    {
        var p=CanonicalJson.Parse(JsonSerializer.Serialize(value,Camel),cap-200);string hash=CanonicalJson.Hash(p);
        string text=CanonicalJson.Canonical(p);text=text[..^1]+",\"recordIntegrity\":{\"algorithm\":\"sha256\",\"payloadHash\":\""+hash+"\"}}";
        return new EdaDocument(CanonicalJson.Parse(text,cap));
    }
    private static JsonElement ParseReceipt(string json,params string[] fields)
    {var r=CanonicalJson.Parse(json,32768);Keys(r,fields);Keys(r.GetProperty("recordIntegrity"),"algorithm","payloadHash");CanonicalJson.VerifyIntegrity(r);return r;}
    private static void MatchHash(string raw,JsonElement receipt,string field){if(Ecp5TimingWire.HashText(raw)!=Text(receipt,field))throw Error("ManagedStaleInput","/context/"+field,"Raw input differs from controller's exact receipt.");}
    private static void GuidText(string s){if(!Guid.TryParseExact(s,"D",out var g)||g.ToString("D")!=s)throw Error("ManagedNonce","/context","Canonical attempt/job identities required.");}
    private static string Text(JsonElement e,string key){string? s=e.GetProperty(key).GetString();return s is not null&&s.Length<=1024?s:throw Error("ManagedShape","/"+key,"Bounded string required.");}
    private static string? Nullable(JsonElement e,string key)=>e.GetProperty(key).ValueKind==JsonValueKind.Null?null:Text(e,key);
    private static void Hash(string h){if(h is null||h.Length!=64||h.Any(c=>!char.IsAsciiHexDigit(c)||char.IsAsciiLetterUpper(c)))throw Error("ManagedHash","/","Lowercase SHA-256 required.");}
    private static void Keys(JsonElement e,params string[] fields){if(e.ValueKind!=JsonValueKind.Object||!e.EnumerateObject().Select(p=>p.Name).ToHashSet(StringComparer.Ordinal).SetEquals(fields))throw Error("ManagedShape","/","Closed managed-stage object required.");}
    private static JsonElement[] Rows(JsonElement e,int cap){if(e.ValueKind!=JsonValueKind.Array||e.GetArrayLength()>cap)throw Error("ManagedLimit","/","Bounded array required.");return e.EnumerateArray().ToArray();}
    private static void Is(JsonElement e,string key,string value){if(Text(e,key)!=value)throw Error("ManagedGoal","/"+key,"Exact registered requirement/binding required.");}
    private static void Limit(string s,int cap){if(s is null||s.Length>cap||Utf8.GetByteCount(s)>cap)throw Error("ManagedLimit","/","Bounded UTF-8 stage input required.");}
    private static Ecp5ManagedException Error(string code,string location,string message)=>new(code,location,message);
}
