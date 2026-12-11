using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CSharpHDL.Protocol;
using static CSharpHDL.Eda.BoardEdaData;

namespace CSharpHDL.Eda;

public sealed class BoardEdaTimingPreparation
{
    internal BoardEdaTimingPreparation(Ecp5TimingInput input,Ecp5TimingExpected expected,EdaDocument model,EdaDocument coverage,
        string manifest,Ecp5CoverageExpected coverageExpected,Dictionary<string,string> files,JsonElement queries,JsonElement annotations,string context,string goal,string retention,string resources)
    {Input=input;Expected=expected;Model=model;Coverage=coverage;ManifestJson=manifest;CoverageExpected=coverageExpected;Files=files;Queries=queries;Annotations=annotations;ContextIdentity=context;GoalIdentity=goal;RetentionJson=retention;ResourcesJson=resources;}
    public Ecp5TimingInput Input{get;} public Ecp5TimingExpected Expected{get;} public EdaDocument Model{get;} public EdaDocument Coverage{get;}
    public string ManifestJson{get;} public Ecp5CoverageExpected CoverageExpected{get;} public IReadOnlyDictionary<string,string> Files{get;}
    public JsonElement Queries{get;} public JsonElement Annotations{get;} public string ContextIdentity{get;} public string GoalIdentity{get;}
    public string RetentionJson{get;} public string ResourcesJson{get;}
    public long RetainedBytes => checked(4L*(BoardEdaData.Utf8.GetByteCount(Input.NetlistJson)+BoardEdaData.Utf8.GetByteCount(Input.Sdf)+BoardEdaData.Utf8.GetByteCount(Input.CellDatabaseJson))+8L*BoardEdaData.Utf8.GetByteCount(Model.Data.GetRawText())+4L*Files.Values.Sum(s=>(long)BoardEdaData.Utf8.GetByteCount(s))+4L*BoardEdaData.Utf8.GetByteCount(Coverage.Data.GetRawText())+2L*BoardEdaData.Utf8.GetByteCount(ManifestJson));
}

public static class BoardEdaTiming
{
    private static readonly string[] AnnotationNames=["cell arcs","internal net arcs","net arcs from primary inputs","net arcs to primary outputs","cell setup arcs","cell hold arcs"];
    public static BoardEdaTimingPreparation Prepare(BoardEdaPlan plan,string routedJson,string sdf,string databaseJson,
        string routeReportJson,string paddedJson,BoardEdaPaddingResult padding,BoardEdaMappingResult mapping,CancellationToken token=default,long availableOwnedWorkBytes=536_870_912)
    {
        token.ThrowIfCancellationRequested();
        Require(Hash(BoardEdaPlan.Resource("Board.FullTimingProfile.v1.json",65_536))==BoardEdaPlan.FullTimingProfileHash,"R1FullTimingPolicy");
        long inputCopies=checked(2L*(Utf8.GetByteCount(routedJson)+Utf8.GetByteCount(sdf)+Utf8.GetByteCount(databaseJson)+Utf8.GetByteCount(routeReportJson))+4L*Utf8.GetByteCount(paddedJson));
        Require(availableOwnedWorkBytes>0&&availableOwnedWorkBytes<=OwnedBytes&&checked(268_435_456L+inputCopies)<=availableOwnedWorkBytes,"R1TimingPreparationWorkLimit");
        Limit(routedJson,BoardFullTimingWire.LargeNativeBytes);Limit(sdf,BoardFullTimingWire.LargeNativeBytes);
        Limit(databaseJson,BoardFullTimingWire.MaxNativeBytes);Limit(routeReportJson,16_777_216);
        Require(Hash(databaseJson)==BoardEdaRegistration.DatabaseHash,"R1TimingDatabase");
        var native=Parse(routedJson,BoardFullTimingWire.LargeNativeBytes);var top=native.GetProperty("modules").GetProperty("top");
        var nativeCells=top.GetProperty("cells");var ffs=nativeCells.EnumerateObject().Where(c=>Text(c.Value,"type")=="TRELLIS_FF").Select(c=>c.Name).ToHashSet(StringComparer.Ordinal);
        Require(ffs.SetEquals(mapping.Registers),"R1RoutedRegisterLineage");
        ValidateLocations(top);string retention=Retention(native,Parse(paddedJson,134_217_728),Parse(padding.ProofJson),token);
        bool expanded=Utf8.GetByteCount(routedJson)>BoardFullTimingWire.MaxNativeBytes||Utf8.GetByteCount(sdf)>BoardFullTimingWire.MaxNativeBytes||
            Utf8.GetByteCount(routeReportJson)>BoardFullTimingWire.MaxNativeBytes||
            nativeCells.EnumerateObject().Count()>BoardFullTimingWire.MaxCells;
        var envelope=expanded?BoardFullTimingWire.Large:BoardFullTimingWire.Legacy;
        string resources=Resources(native,routeReportJson,envelope.Cells);
        string goal=BoardEdaData.Identity(new{profile=BoardEdaPlan.BoardProfileHash,independentFunction=plan.Functional.Identity,paddingPolicy=BoardEdaPlan.PaddingProfileHash,timingPolicy=BoardEdaPlan.FullTimingProfileHash});
        string assumptions=BoardEdaData.Identity(new{source="SourceDeclaredNominal",periodPs="40000",setupPs="600",holdPs="600",profile=BoardEdaPlan.BoardProfileHash});
        string observation=BoardEdaData.Identity(new{scope="AsyncObservation",profile=BoardEdaPlan.BoardProfileHash,externalSynchronousReceiver=false});
        var ports=new[]{new Ecp5TimingPort("clk","input","RootClock","clock:root",null,null,null),
            new Ecp5TimingPort("uart_tx","output","AsyncObservation","observation:uart",null,null,observation),new Ecp5TimingPort("pwm","output","AsyncObservation","observation:pwm",null,null,observation)};
        var context=new Ecp5TimingContext(plan.InputIdentity,Hash(CSharpHDL.Model.CanonicalIr.Serialize(plan.Input.CurrentModel,token)),goal,new string('0',64),
            BoardEdaPlan.BoardProfileHash,BoardEdaRegistration.DatabaseHash,BoardEdaData.Identity(new{plan=plan.Identity,routed=Hash(routedJson),sdf=Hash(sdf),rawReport=Hash(routeReportJson),padding=padding.Identity}),
            Hash(typeof(BoardEdaTiming).Assembly.GetName().FullName??"R1"),BoardEdaPlan.BoardProfileHash,"top",new("LFE5U-45F","CABGA381","6"),new("root","clk","40000","600","600",assumptions),ports);
        var input=new Ecp5TimingInput(envelope.Input,context,routedJson,sdf,databaseJson);
        var expected=new Ecp5TimingExpected(BoardFullTimingWire.ContextIdentity(context,envelope.Input),Hash(routedJson),Hash(sdf),BoardEdaRegistration.DatabaseHash);
        return PrepareTiming(input,expected,retention,resources,token);
    }

    /// <summary>Analyze an independently retained route for the registered ECP5 board. This grants no run or device authority.</summary>
    public static BoardEdaTimingPreparation PrepareRegisteredRoute(BoardEdaRegistration registration, Ecp5TimingInput input,
        Ecp5TimingExpected independentlyRetained, string mappedJson, string nativeReport, string expectedNativeReportHash, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        registration.Validate(token);
        var envelope=BoardFullTimingWire.ForInput(input.Version);
        var context=input.Context;
        Require(context.TopModule=="top"&&context.Target.Device=="LFE5U-45F"&&context.Target.Package=="CABGA381"&&context.Target.SpeedGrade=="6"&&
            context.BoardBindingHash==BoardEdaPlan.BoardProfileHash&&context.ToolProfileHash==registration.Identity&&
            context.Clock.Id=="root"&&context.Clock.Port=="clk"&&context.Clock.PeriodPs=="40000"&&context.Clock.SetupUncertaintyPs=="600"&&
            context.Clock.HoldUncertaintyPs=="600","R1RegisteredTimingContext");
        Require(context.Ports.Count==3&&context.Ports.Any(p=>p.Name=="clk"&&p.Direction=="input"&&p.Role=="RootClock")&&
            new[]{"uart_tx","pwm"}.All(name=>context.Ports.Any(p=>p.Name==name&&p.Direction=="output"&&p.Role=="AsyncObservation")),"R1RegisteredTimingPorts");
        Limit(nativeReport,16_777_216);Require(Hash(nativeReport)==expectedNativeReportHash,"R1RoutedReportIdentity");
        Require(independentlyRetained.DatabaseHash==BoardEdaRegistration.DatabaseHash&&
            context.StageHash==RegisteredRouteStageIdentity(context.ModelHash,independentlyRetained.NetlistHash,independentlyRetained.SdfHash,expectedNativeReportHash),
            "R1RegisteredTimingProvenance");
        Limit(input.NetlistJson,envelope.NativeBytes);Limit(mappedJson,envelope.NativeBytes);
        Require(Ecp5PhysicalTimingWire.HashText(mappedJson,token)==context.ModelHash,"R1MappedArtifactIdentity");
        var native=Parse(input.NetlistJson,envelope.NativeBytes);
        var top=native.GetProperty("modules").GetProperty("top");
        ValidateLocations(top);
        var mapped=Parse(mappedJson,envelope.NativeBytes).GetProperty("modules").GetProperty("top");
        IEnumerable<string> Registers(JsonElement module)=>module.GetProperty("cells").EnumerateObject()
            .Where(cell=>Text(cell.Value,"type")=="TRELLIS_FF").Select(cell=>cell.Name);
        Require(Registers(top).ToHashSet(StringComparer.Ordinal).SetEquals(Registers(mapped)),"R1RoutedRegisterLineage");
        string resources=Resources(native,nativeReport,envelope.Cells);
        string retention=Json(new{schema="chdl.r1.retained-route.v1",mappedSourceHash=context.ModelHash,
            stageHash=context.StageHash,reportHash=expectedNativeReportHash,
            registration=registration.Identity,paddingProof="NotEvaluated",deviceActions=0});
        return PrepareTiming(input,independentlyRetained,retention,resources,token);
    }

    public static string RegisteredRouteStageIdentity(string mappedHash,string netlistHash,string sdfHash,string reportHash)
    {
        foreach (string value in new[]{mappedHash,netlistHash,sdfHash,reportHash}) HashShape(value);
        return BoardEdaData.Identity(new{schema="chdl.r1.retained-route-stage.v1",mappedHash,netlistHash,sdfHash,reportHash});
    }

    private static BoardEdaTimingPreparation PrepareTiming(Ecp5TimingInput original,Ecp5TimingExpected originalExpected,
        string retention,string resources,CancellationToken token)
    {
        var envelope=BoardFullTimingWire.ForInput(original.Version);
        var context=original.Context;
        string goal=context.GoalHash;
        int manifestLimit=envelope.CoverageBytes;
        var obligations=BoardFullRoutedTiming.ReadEndpointObligations(original,originalExpected,token);
        var rules=Parse(Json(obligations.EnumerateArray().OrderBy(e=>Text(e,"id"),StringComparer.Ordinal).Select(e=>new{
            id=Text(e,"requirementId"),objectId=Text(e,"id"),kind=Text(e,"role"),disposition=Text(e,"role")=="AsyncObservation"||Text(e,"disposition")=="ProvenConstantNotApplicable"?"NotApplicable":"Constrained",
            clockId=Text(e,"role")=="AsyncObservation"?(string?)null:"root",minPs=(string?)null,maxPs=(string?)null,
            rationaleHash=e.GetProperty("rationaleHash").GetString(),selectorId="s:"+Text(e,"id")}),manifestLimit),manifestLimit);
        string rulesHash=CanonicalJson.Hash(rules);
        Require(context.ConstraintsHash==new string('0',64)||context.ConstraintsHash==rulesHash,"R1TimingChangedGoal");
        context=context with{ConstraintsHash=rulesHash};
        var input=original with{Context=context};
        var expected=originalExpected with{ContextHash=BoardFullTimingWire.ContextIdentity(context,envelope.Input)};
        var model=BoardFullRoutedTiming.Build(input,expected,token);var inventory=model.Data.GetProperty("inventory");
        var endpoints=inventory.GetProperty("endpoints").EnumerateArray().OrderBy(e=>Text(e,"id"),StringComparer.Ordinal).ToArray();
        var actualInventory=BoardFullConstraintCoverage.Inventory(model);
        var assumptions=context.Ports.Where(p=>p.Role=="AsyncObservation").OrderBy(p=>p.Name=="uart_tx"?0:1)
            .Select(p=>new{id="observation:"+p.Name,hash=p.RationaleHash})
            .Prepend(new{id="source-clock",hash=(string?)context.Clock.AssumptionsHash});
        string manifest=Json(new{schema=BoardFullConstraintCoverage.ManifestFor(envelope),contextHash=expected.ContextHash,inventory=actualInventory,
            clocks=new[]{new{id=context.Clock.Id,port=context.Clock.Port,sourceClockId=(string?)null,periodPs=context.Clock.PeriodPs,
                setupUncertaintyPs=context.Clock.SetupUncertaintyPs,holdUncertaintyPs=context.Clock.HoldUncertaintyPs,assumptionsHash=context.Clock.AssumptionsHash}},
            assumptions,
            requirements=rules,selectors=endpoints.Select(e=>new{id="s:"+Text(e,"id"),expectedIds=new[]{Text(e,"id")},actualIds=new[]{Text(e,"id")}}),
            supportedChecks=new[]{"setup","hold","clockUncertainty","observationApplicability","controlSetupHold","staticDataApplicability"},reportedSlack=new{setupPs=(string?)null,holdPs=(string?)null}},manifestLimit);
        var ce=new Ecp5CoverageExpected(Hash(manifest),CanonicalJson.Hash(actualInventory),rulesHash);
        var certificate=BoardFullConstraintCoverage.CertifyCore(input,expected,manifest,ce,token,model);
        var dynamicQueries=model.Data.GetProperty("bounds").EnumerateArray().SelectMany(b=>new[]{
            new{endpoint=Text(b,"endpoint"),kind="setup",expectedPathCount=1,expectedSlackPs=(string?)Text(b,"setupSlackPs")},new{endpoint=Text(b,"endpoint"),kind="hold",expectedPathCount=1,expectedSlackPs=(string?)Text(b,"holdSlackPs")}});
        var staticQueries=inventory.GetProperty("staticData").EnumerateArray().SelectMany(p=>new[]{
            new{endpoint=Text(p,"id"),kind="setup",expectedPathCount=0,expectedSlackPs=(string?)null},new{endpoint=Text(p,"id"),kind="hold",expectedPathCount=0,expectedSlackPs=(string?)null}});
        var queries=Parse(Json(dynamicQueries.Concat(staticQueries).OrderBy(q=>q.endpoint,StringComparer.Ordinal).ThenBy(q=>q.kind,StringComparer.Ordinal),manifestLimit),manifestLimit);
        var annotations=AnnotationInventory(model);string queryHash=CanonicalJson.Hash(queries);
        var script=new BoardEdaTextBuffer(new BoardEdaTextBudget(envelope.Large?67_108_864:4_194_304),
            "read_liberty timing/mapped.lib\nread_verilog timing/mapped.v\nlink_design top\nread_sdf timing/mapped.sdf\nread_sdc timing/mapped.sdc\nputs \"COVERAGE [check_setup -verbose]\"\nreport_annotated_delay -cell -net -from_in_ports -to_out_ports -constant_arcs -report_unannotated\nreport_annotated_check -setup -hold -report_unannotated\n");
        script.Append("puts \"CHDL_CONTEXT ").Append(expected.ContextHash).Append("\"\nputs \"CHDL_MODEL ").Append(model.Identity).Append("\"\nputs \"CHDL_GOAL ").Append(goal).Append("\"\nputs \"CHDL_QUERYSET ").Append(queryHash).Append("\"\n");
        foreach(var query in queries.EnumerateArray())
        {
            string endpoint=Text(query,"endpoint"),kind=Text(query,"kind");Require(Regex.IsMatch(endpoint,@"^c[0-9]+/(?:DI|M|CE|LSR)$",RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1)),"R1TimingSelector");
            int count=query.GetProperty("expectedPathCount").GetInt32();
            script.Append("set p [find_timing_paths -to [get_pins {").Append(endpoint).Append("}] -path_delay ").Append(kind=="setup"?"max":"min").Append(" -group_path_count 1]\nputs \"PATHCOUNT ").Append(endpoint).Append(' ').Append(kind).Append(" [llength $p]\"\nif {[llength $p]!=").Append(count).Append("} {error \"endpoint applicability mismatch\"}\n");
            if(count==1)script.Append("puts \"BOUND ").Append(endpoint).Append(' ').Append(kind).Append(" [get_property [lindex $p 0] slack]\"\n");
        }
        script.Append("puts \"DONE\"\n");
        var files=model.Data.GetProperty("files").EnumerateArray().ToDictionary(f=>"timing/"+Text(f,"name"),f=>Text(f,"content"),StringComparer.Ordinal);
        files.Add("scripts/timing.tcl",script.ToString());files.Add("timing/model.json",model.Data.GetRawText());files.Add("timing/coverage.json",certificate.Data.GetRawText());files.Add("timing/constraints.json",manifest);
        files.Add("timing/retention.json",retention);files.Add("timing/resources.json",resources);
        token.ThrowIfCancellationRequested();return new(input,expected,model,certificate,manifest,ce,files,queries,annotations,expected.ContextHash,goal,retention,resources);
    }
    public static string Verify(BoardEdaTimingPreparation preparation,string stdout,string stderr,string processCode,int? exitCode,bool terminationConfirmed,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        Require(processCode=="ProcessCompleted"&&exitCode==0&&terminationConfirmed,"R1TimingProcess");
        var envelope=BoardFullTimingWire.ForInput(preparation.Input.Version);
        int logLimit=envelope.Large?67_108_864:16_777_216;
        Limit(stdout,logLimit);Limit(stderr,logLimit);Require(Utf8.GetByteCount(stdout)+Utf8.GetByteCount(stderr)<=logLimit,"R1TimingLogLimit");
        BoardFullRoutedTiming.ValidateForInputs(preparation.Model,preparation.Input,preparation.Expected,token);
        var verifiedCoverage=BoardFullConstraintCoverage.CertifyCore(preparation.Input,preparation.Expected,preparation.ManifestJson,preparation.CoverageExpected,token,preparation.Model);
        Require(verifiedCoverage.Identity==preparation.Coverage.Identity,"R1TimingCoverageIdentity");
        var expectedPaths=preparation.Queries.EnumerateArray().ToDictionary(q=>(Text(q,"endpoint"),Text(q,"kind")),q=>q.GetProperty("expectedPathCount").GetInt32());
        var expected=preparation.Queries.EnumerateArray().Where(q=>q.GetProperty("expectedPathCount").GetInt32()==1).ToDictionary(q=>(Text(q,"endpoint"),Text(q,"kind")),q=>Number(Text(q,"expectedSlackPs")));
        var values=new Dictionary<(string,string),decimal>();var paths=new Dictionary<(string,string),int>();var markers=new Dictionary<string,string>(StringComparer.Ordinal);
        var annotations=new Dictionary<string,(int Total,int Annotated,int Missing)>(StringComparer.Ordinal);var warnings=new Dictionary<string,string[]>(StringComparer.Ordinal);
        bool? coverage=null;int done=0,last=-1,doneAt=-1;string[] lines=(stdout+"\n"+stderr).Split('\n');
        Require(lines.Length<=(envelope.Large?1_000_000:100_000)&&lines.All(l=>l.Length<=2048),"R1TimingLogLimit");
        for(int i=0;i<lines.Length;i++)
        {
            token.ThrowIfCancellationRequested();string line=lines[i].Trim();if(line.Length==0)continue;
            if(line=="DONE"){done++;doneAt=i;continue;}
            if(line.StartsWith("COVERAGE",StringComparison.Ordinal)){Require(coverage is null&&line is "COVERAGE 0" or "COVERAGE 1","R1TimingCoverageRecord");coverage=line=="COVERAGE 1";last=i;continue;}
            if(line.StartsWith("CHDL_",StringComparison.Ordinal)){var p=line.Split(' ',StringSplitOptions.RemoveEmptyEntries);Require(p.Length==2&&markers.TryAdd(p[0],p[1]),"R1TimingMarker");last=i;continue;}
            if(line.StartsWith("BOUND ",StringComparison.Ordinal)||line.StartsWith("PATHCOUNT ",StringComparison.Ordinal))
            {
                var p=line.Split(' ',StringSplitOptions.RemoveEmptyEntries);Require(p.Length==4&&expectedPaths.ContainsKey((p[1],p[2])),"R1TimingQuerySet");
                if(p[0]=="BOUND")Require(expected.ContainsKey((p[1],p[2]))&&values.TryAdd((p[1],p[2]),Number(p[3])),"R1TimingDuplicateBound");
                else Require(int.TryParse(p[3],out int n)&&n==expectedPaths[(p[1],p[2])]&&paths.TryAdd((p[1],p[2]),n),"R1TimingPathCount");last=i;continue;
            }
            string? a=AnnotationNames.FirstOrDefault(n=>line.StartsWith(n+" ",StringComparison.Ordinal));
            if(a is not null){var p=line[a.Length..].Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries);Require(p.Length==3&&int.TryParse(p[0],out _)&&int.TryParse(p[1],out _)&&int.TryParse(p[2],out _),"R1TimingAnnotation");Require(annotations.TryAdd(a,(int.Parse(p[0]),int.Parse(p[1]),int.Parse(p[2]))),"R1TimingAnnotation");last=i;continue;}
            if(line.StartsWith("Warning:",StringComparison.Ordinal))
            {
                var match=Regex.Match(line,@"^Warning: There (?:is|are) ([0-9]+) (output ports? missing set_output_delay|unconstrained endpoints?)\.$",RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1));
                Require(match.Success&&int.TryParse(match.Groups[1].Value,out int n)&&n is >0 and <=32,"R1TimingWarning");int count=int.Parse(match.Groups[1].Value);var objects=new List<string>();
                for(int j=0;j<count;j++){while(i+1<lines.Length&&lines[i+1].Trim().Length==0)i++;Require(i+1<lines.Length,"R1TimingWarning");string obj=lines[++i].Trim();Require(Regex.IsMatch(obj,@"^p[0-9]+$",RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1)),"R1TimingWarning");objects.Add(obj);}
                Require(objects.Distinct().Count()==count&&warnings.TryAdd(match.Groups[2].Value.StartsWith("output",StringComparison.Ordinal)?"missing-output-delay":"unconstrained-endpoint",objects.Order(StringComparer.Ordinal).ToArray()),"R1TimingWarning");continue;
            }
            Require(!line.StartsWith("Error",StringComparison.OrdinalIgnoreCase)&&!line.StartsWith("Critical",StringComparison.OrdinalIgnoreCase)&&!line.StartsWith("TclError",StringComparison.OrdinalIgnoreCase),"R1TimingDiagnostic");
        }
        Require(done==1&&doneAt>last&&lines.Skip(doneAt+1).All(l=>l.Trim().Length==0),"R1TimingIncomplete");
        var wanted=new Dictionary<string,string>{{"CHDL_CONTEXT",preparation.ContextIdentity},{"CHDL_MODEL",preparation.Model.Identity},{"CHDL_GOAL",preparation.GoalIdentity},{"CHDL_QUERYSET",CanonicalJson.Hash(preparation.Queries)}};
        Require(markers.Count==wanted.Count&&wanted.All(p=>markers.GetValueOrDefault(p.Key)==p.Value),"R1TimingForeignContext");
        foreach(string name in AnnotationNames)Require(annotations.TryGetValue(name,out var a)&&a.Total==preparation.Annotations.GetProperty(name).GetInt32()&&a.Annotated==a.Total&&a.Missing==0,"R1TimingIncompleteAnnotation");
        Require(values.Count==expected.Count&&paths.Count==expectedPaths.Count&&expected.All(p=>values.TryGetValue(p.Key,out decimal actual)&&Math.Abs(actual-p.Value)<0.01m),"R1TimingBoundMismatch");
        var na=preparation.Model.Data.GetProperty("inventory").GetProperty("endpoints").EnumerateArray().Where(e=>Text(e,"role")=="AsyncObservation").Select(e=>Text(e,"id")).Order(StringComparer.Ordinal).ToArray();
        bool declaredNa=coverage==false&&warnings.Count==2&&new[]{"missing-output-delay","unconstrained-endpoint"}.All(k=>warnings.TryGetValue(k,out var list)&&list.SequenceEqual(na));
        Require(declaredNa||coverage==true&&warnings.Count==0,"R1TimingUnclassifiedCoverage");bool pass=values.Values.All(v=>v>=0)&&expected.Values.All(v=>v>=0);
        return Json(new{schema=envelope.Large?"chdl.r1.timing-verification.v2":"chdl.r1.timing-verification.v1",code=pass?"R1TimingPassed":"R1TimingFailed",context=preparation.ContextIdentity,goal=preparation.GoalIdentity,model=preparation.Model.Identity,
            coverage=preparation.Coverage.Data,stdoutHash=Hash(stdout),stderrHash=Hash(stderr),queryCount=expectedPaths.Count,dynamicBoundCount=expected.Count,provenStaticPathQueries=expectedPaths.Count-expected.Count,completeAnnotations=true,completeQueries=true,
            setupMinimumPs=values.Where(p=>p.Key.Item2=="setup").Min(p=>p.Value).ToString(CultureInfo.InvariantCulture),holdMinimumPs=values.Where(p=>p.Key.Item2=="hold").Min(p=>p.Value).ToString(CultureInfo.InvariantCulture),
            bounds=values.OrderBy(p=>p.Key.Item1,StringComparer.Ordinal).ThenBy(p=>p.Key.Item2,StringComparer.Ordinal).Select(p=>new{endpoint=p.Key.Item1,kind=p.Key.Item2,actualPs=p.Value.ToString(CultureInfo.InvariantCulture),expectedPs=expected[p.Key].ToString(CultureInfo.InvariantCulture)}),
            physicalClockCalibration="NotEvaluated",physicalOperatingMargin="NotEvaluated",deviceActions=0},envelope.CoverageBytes);
    }
    private static decimal Number(string s){Require(s.Length<=64&&decimal.TryParse(s,NumberStyles.AllowDecimalPoint|NumberStyles.AllowLeadingSign|NumberStyles.AllowExponent,CultureInfo.InvariantCulture,out decimal n)&&Math.Abs(n)<=1_000_000_000_000_000m,"R1TimingNumber");return decimal.Parse(s,NumberStyles.Float,CultureInfo.InvariantCulture);}
    private static string Text(JsonElement e,string name)=>e.GetProperty(name).GetString()??throw Error("R1TimingText");
    private static JsonElement AnnotationInventory(EdaDocument model)
    {
        var inv=model.Data.GetProperty("inventory");var ports=inv.GetProperty("ports").EnumerateArray().ToDictionary(p=>Text(p,"id"));int cells=0,nets=0,inputs=0,outputs=0;
        foreach(var arc in inv.GetProperty("arcs").EnumerateArray()){string from=Text(arc,"from"),to=Text(arc,"to"),origin=Text(arc,"origin"),fc=Text(ports[from],"cellId"),tc=Text(ports[to],"cellId");if(origin=="logical-top-boundary"){if(fc.Length==0)inputs++;else outputs++;}else if(origin=="routed-sdf"&&fc!=tc)nets++;else cells++;}
        int checks=inv.GetProperty("checks").GetArrayLength();return Parse(Json(new Dictionary<string,int>{{"cell arcs",cells},{"internal net arcs",nets},{"net arcs from primary inputs",inputs},{"net arcs to primary outputs",outputs},{"cell setup arcs",checks},{"cell hold arcs",checks}}));
    }
    private static void ValidateLocations(JsonElement top)
    {
        foreach(var (name,site,bel) in new[]{("clk","P3","X0/Y68/PIOC"),("uart_tx","J17","X90/Y20/PIOC"),("pwm","L2","X0/Y62/PIOD")})
        {string bit=top.GetProperty("ports").GetProperty(name).GetProperty("bits")[0].GetRawText();var ios=top.GetProperty("cells").EnumerateObject().Where(c=>Text(c.Value,"type")=="TRELLIS_IO"&&c.Value.GetProperty("connections").GetProperty("B")[0].GetRawText()==bit).ToArray();Require(ios.Length==1&&Text(ios[0].Value.GetProperty("attributes"),"LOC")==site&&Text(ios[0].Value.GetProperty("attributes"),"IO_TYPE")=="LVCMOS33"&&Text(ios[0].Value.GetProperty("attributes"),"NEXTPNR_BEL")==bel,"R1PinBinding");}
    }
    private static string Resources(JsonElement native,string report,int maximumCells)
    {
        using var doc=JsonDocument.Parse(report,new(){MaxDepth=32});var util=doc.RootElement.GetProperty("utilization");var cells=native.GetProperty("modules").GetProperty("top").GetProperty("cells").EnumerateObject().ToArray();
        foreach(var row in util.EnumerateObject())
        {int used=row.Value.GetProperty("used").GetInt32(),available=row.Value.GetProperty("available").GetInt32();Require(used>=0&&available>=0&&used<=available,"R1RoutedResourceRange");int actual=cells.Count(c=>Text(c.Value,"type")==row.Name);Require(actual==used,"R1RoutedResourceMismatch");if(!new[]{"TRELLIS_FF","TRELLIS_COMB","TRELLIS_IO","DCCA","GND","VCC"}.Contains(row.Name))Require(used==0,"R1RoutedUnknownResource");}
        Require(cells.Length<=maximumCells&&cells.All(c=>new[]{"TRELLIS_FF","TRELLIS_COMB","TRELLIS_IO","DCCA","GND","VCC"}.Contains(Text(c.Value,"type"))),"R1RoutedResourceLimit");
        var counts=cells.GroupBy(c=>Text(c.Value,"type"),StringComparer.Ordinal).ToDictionary(g=>g.Key,g=>g.Count(),StringComparer.Ordinal);
        return Json(new{schema="chdl.r1.routed-resources.v1",stage="PackedRoutedImplementation",units="ActualPrimitiveCells",counts,
            packedSlices=cells.Where(c=>Text(c.Value,"type") is "TRELLIS_FF" or "TRELLIS_COMB").Select(c=>Text(c.Value.GetProperty("attributes"),"NEXTPNR_BEL")).Select(b=>b[..b.LastIndexOf('.')]).Distinct().Count(),
            rawNativeReportHash=Hash(report),complete=true,mappedBudgetSubstitute=false});
    }
    private static string Retention(JsonElement native,JsonElement parent,JsonElement proof,CancellationToken token=default)
    {
        var top=native.GetProperty("modules").GetProperty("top");var cells=top.GetProperty("cells");var original=parent.GetProperty("modules").GetProperty(BoardEdaPlan.Top);var originalCells=original.GetProperty("cells");
        var sinks=proof.GetProperty("sinks").EnumerateArray().ToArray();if(sinks.Length is <1 or >512||proof.GetProperty("depth").GetInt32()!=4||proof.GetProperty("sinkCount").GetInt32()!=sinks.Length||proof.GetProperty("addedCells").GetInt32()!=4*sinks.Length)throw Fail3("R1IdentityRoster","/hold","Complete four-stage sink roster required.");
        var declaredBuffers=sinks.SelectMany(s=>s.GetProperty("chain").EnumerateArray()).Select(s=>Text(s,"cell")).ToHashSet(StringComparer.Ordinal);
        foreach(string name in declaredBuffers)if(!cells.TryGetProperty(name,out _))throw Fail3("R1IdentityCell","/hold/"+name,"A declared physical buffer is missing.");
        var roster=new HashSet<string>(StringComparer.Ordinal);var targetSet=new HashSet<string>(StringComparer.Ordinal);var bels=new HashSet<string>(StringComparer.Ordinal);var rows=new List<object>();
        string Connection(JsonElement cell,string pin){var bits=cell.GetProperty("connections").GetProperty(pin);if(bits.GetArrayLength()!=1)throw Fail3("R1IdentityConnection","/hold/"+pin,"Concrete scalar routed pin required.");return bits[0].GetRawText();}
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
            {string constantType=raw.GetString()=="0"?"GND":"VCC";var constant=cells.EnumerateObject().Where(c=>Text(c.Value,"type")==constantType).ToArray();if(constant.Length!=1)throw Fail3("R1IdentitySource","/hold","Unique native constant source required.");return Connection(constant[0].Value,"F");}
            var drivers=originalCells.EnumerateObject().SelectMany(c=>c.Value.GetProperty("port_directions").EnumerateObject().Where(p=>p.Value.GetString()=="output").Select(p=>(Cell:c,Pin:p.Name))).Where(p=>p.Cell.Value.GetProperty("connections").GetProperty(p.Pin).EnumerateArray().Any(b=>b.GetRawText()==raw.GetRawText())).ToArray();
            if(drivers.Length!=1)throw Fail3("R1IdentitySource","/hold","Unique original mapped driver required.");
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
            if(aliases.Count!=1)throw Fail3("R1IdentitySource","/hold","The original driver needs an exact retained native alias, never a guessed net number.");return aliases.Single();
        }
        // Establish every truth-table/type before interpreting downstream
        // functional fanout; an invalid consumer cannot hide its own defect.
        foreach(string name in declaredBuffers)
        {
            token.ThrowIfCancellationRequested();var cell=cells.GetProperty(name);
            if(Text(cell,"type")!="TRELLIS_COMB"||Param(cell,"MODE","LOGIC")!="LOGIC")throw Fail3("R1IdentityCell","/hold/"+name,"Every declared buffer must survive as a native LUT.");
            if(IdentityPin(cell) is null)throw Fail3("R1IdentityTruth","/hold/"+name,"Complete positive single-variable identity is required before fanout interpretation.");
        }
        foreach(var sink in sinks)
        {
            token.ThrowIfCancellationRequested();string source=Text(sink,"cell"),pin=Text(sink,"pin"),role=pin=="DI"?"RegisterData":pin=="CE"?"RegisterEnable":"SynchronousReset";
            if(!targetSet.Add(source+"/"+pin)||role is not("RegisterData" or "RegisterEnable" or "SynchronousReset")||(role=="RegisterData"?pin!="DI":role=="RegisterEnable"?pin!="CE":pin!="LSR"))throw Fail3("R1IdentityRoster","/hold","Exact unique original data/enable/reset sink roles required.");
            var ff=cells.GetProperty(source);if(Text(ff,"type")!="TRELLIS_FF")throw Fail3("R1IdentitySink","/hold/"+source,"Same native register must survive.");
            string nativePin=role=="RegisterData"?(Param(ff,"SD","")=="1"?"DI":Param(ff,"SD","")=="0"?"M":throw Fail3("R1IdentitySink","/hold","Selected native SD data mode required.")):pin;
            var stages=sink.GetProperty("chain").EnumerateArray().ToArray();if(stages.Length!=4)throw Fail3("R1IdentityRoster","/hold","No stage removal or additional trial depth.");
            string previous=SourceBit(sink.GetProperty("originalBit"));var stageRows=new List<object>();
            for(int index=0;index<4;index++)
            {
                string name=Text(stages[index],"cell");if(!roster.Add(name)||!cells.TryGetProperty(name,out var cell)||Text(cell,"type")!="TRELLIS_COMB"||Param(cell,"MODE","LOGIC")!="LOGIC")throw Fail3("R1IdentityCell","/hold/"+name,"Every distinct declared buffer must survive as a native LUT.");
                string bel=Text(cell.GetProperty("attributes"),"NEXTPNR_BEL");if(!Regex.IsMatch(bel,@"^X[0-9]+/Y[0-9]+/SLICE[A-D]\.K[01]$",RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1))||!bels.Add(bel)||cells.EnumerateObject().Count(c=>c.Value.GetProperty("attributes").TryGetProperty("NEXTPNR_BEL",out var b)&&b.GetString()==bel)!=1)throw Fail3("R1IdentityBel","/hold/"+name,"Each buffer needs its own unique native LUT BEL.");
                string init=Param(cell,"INITVAL","");if(init.Length!=16||init.Any(b=>b is not('0' or '1')))throw Fail3("R1IdentityTruth","/hold/"+name,"Complete exact native truth table required.");
                string? active=IdentityPin(cell);
                if(active is null)throw Fail3("R1IdentityTruth","/hold/"+name,"Only a complete positive single-variable identity under explicit A-D pin permutation is admitted.");
                var connections=cell.GetProperty("connections");foreach(var connected in connections.EnumerateObject().Where(p=>p.Value.GetArrayLength()!=0))if(connected.Name is not("A" or "B" or "C" or "D" or "F"))throw Fail3("R1IdentityCell","/hold/"+name,"No extra carry/mux function may replace a buffer.");
                if(Connection(cell,active)!=previous)throw Fail3("R1IdentityChain","/hold/"+name,"Changed, bypassed or reordered predecessor.");
                string output=Connection(cell,"F");string nextName=index==3?source:Text(stages[index+1],"cell");string? nextPin=index==3?nativePin:null;
                var users=cells.EnumerateObject().SelectMany(c=>c.Value.GetProperty("port_directions").EnumerateObject().Where(p=>p.Value.GetString()=="input").Select(p=>(Cell:c.Name,Pin:p.Name,Connections:c.Value.GetProperty("connections").GetProperty(p.Name)))).Where(p=>p.Connections.EnumerateArray().Any(b=>b.GetRawText()==output)&&(!declaredBuffers.Contains(p.Cell)||p.Pin==IdentityPin(cells.GetProperty(p.Cell)))).ToArray();
                if(users.Length!=1||users[0].Cell!=nextName||nextPin is not null&&users[0].Pin!=nextPin)throw Fail3("R1IdentityFanout","/hold/"+name,"Every stage output must feed exactly its next retained stage or declared register sink.");
                stageRows.Add(new{name,bel,activePin=active,init,nativeInput=previous,nativeOutput=output,truthTableAssignmentsChecked=16});previous=output;
            }
            if(Connection(ff,nativePin)!=previous)throw Fail3("R1IdentitySink","/hold/"+source,"Final buffer must drive the same actual data/control sink.");
            rows.Add(new{sourceName=source,role,originalPin=pin,nativePin,stages=stageRows});
        }
        var actualNames=cells.EnumerateObject().Where(c=>c.Name.StartsWith("$chdl_r1_identity$",StringComparison.Ordinal)).Select(c=>c.Name).ToHashSet(StringComparer.Ordinal);
        if(!actualNames.SetEquals(roster))throw Fail3("R1IdentityRoster","/hold","Missing, foreign or extra hold-buffer identities.");
        return Json(new{schema="chdl.r1.actual-identity-retention.v1",sinkCount=sinks.Length,bufferDepth=4,retainedBufferCells=roster.Count,sourceAncestryVerified=true,allFourStagesRetained=true,rows,actualTimingPassInferred=false,physicalGuarantee=false});
    }
    private static BoardEdaException Fail3(string code,string location,string message)=>new(code,location+": "+message);
}
