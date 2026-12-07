using System.Globalization;
using System.Text;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Protocol;
using CSharpHDL.Verilog;

namespace CSharpHDL.Eda;

public sealed record Ecp5QualificationRtl(string FixtureId, string TopModule, string Content);
public sealed record Ecp5OfflineInput(string RequestJson, Ecp5BoardInput BoardInput, Ecp5BoardExpected BoardExpected,
    string NativeToolProfileJson, HardwareModel Model, IReadOnlyDictionary<string, IrSourceFile> CurrentSources,
    VerilogDocument ExportRequest, Ecp5QualificationRtl? PhysicalFixture);
public sealed class Ecp5PlanningException(string code,string location,string message):Exception(message)
{public string Code{get;}=code;public string Location{get;}=location;}

/// <summary>Explicit passive orchestration: real accepted semantic export, separately owned native qualification input.
/// No discovery, filesystem, process, installation, device or publication operation.</summary>
public static class Ecp5OfflinePlanner
{
    public const string RequestVersion="chdl.eda.ecp5-offline-request.v1";
    public const string PlanVersion="chdl.eda.ecp5-offline-plan.v1";
    public const int MaxPlanBytes=1024*1024;
    private const string TimingDatabaseHash="adb7b2617eb3d3d214752b042e29caef504de70ea290221a4498d89a596bd3d1";
    private static readonly UTF8Encoding Utf8=new(false,true);
    private static readonly string[] ToolOrder=["yosys","nextpnr","ecppack","opensta","dotnet","managed-adapter"];

    public static string CurrentSourcesIdentity(IReadOnlyDictionary<string,IrSourceFile> sources)=>CanonicalJson.Hash(SourceSnapshot(sources));
    public static string HashText(string text)=>Ecp5BoardBinding.HashText(text);

    public static EdaDocument Generate(Ecp5OfflineInput input,string independentlyRetainedRequestHash,CancellationToken cancellationToken=default)
    {
        try{return GenerateCore(input,independentlyRetainedRequestHash,cancellationToken);}
        catch(Ecp5PlanningException){throw;}catch(Ecp5BoardException){throw;}catch(VerilogAdmissionException){throw;}catch(VerilogContractException){throw;}
        catch(Exception e)when(e is ProtocolContractException or JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException or FormatException or OverflowException or NullReferenceException)
        {throw Error("PlanningShape","/","Malformed, excessive or unsupported selected planning input.");}
    }

    private static EdaDocument GenerateCore(Ecp5OfflineInput input,string expected,CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(input);Hash(expected);Limit(input.RequestJson,131072);Limit(input.NativeToolProfileJson,32768);
        if(HashText(input.RequestJson)!=expected)throw Error("PlanningStaleInput","/request","Request differs from its independently retained identity.");
        var r=CanonicalJson.Parse(input.RequestJson,131072);
        Keys(r,"schema","ownerId","candidateId","parentCandidateId","goalHash","requirements","requirementsHash","exportRequestHash","currentSourcesHash","boardProfileHash","nativeToolProfileHash","physicalFixtureId","physicalFixtureHash","seed","options","tools","limits");
        Is(r,"schema",RequestVersion);Name(Text(r,"ownerId"));Name(Text(r,"candidateId"));if(Nullable(r,"parentCandidateId") is string parent)Name(parent);
        foreach(string key in new[]{"goalHash","requirementsHash","exportRequestHash","currentSourcesHash","boardProfileHash","nativeToolProfileHash"})Hash(Text(r,key));
        string seed=Text(r,"seed");if(!uint.TryParse(seed,NumberStyles.None,CultureInfo.InvariantCulture,out uint n)||n.ToString(CultureInfo.InvariantCulture)!=seed)throw Error("PlanningSeed","/seed","Explicit canonical UInt32 seed required.");
        var options=r.GetProperty("options");Keys(options,"synthesisFlatten","packCompressed");bool flatten=options.GetProperty("synthesisFlatten").GetBoolean(),compress=options.GetProperty("packCompressed").GetBoolean();
        var limits=r.GetProperty("limits");CheckLimits(limits);
        // Copy a caller-owned dictionary once before admission or hashing. No repeated mutable enumeration.
        var sourceData=SourceSnapshot(input.CurrentSources);
        var sources=sourceData.EnumerateArray().ToDictionary(s=>Text(s,"path"),s=>new IrSourceFile(Text(s,"path"),Text(s,"hash"),s.GetProperty("utf16Length").GetInt32()),StringComparer.Ordinal);
        if(CanonicalJson.Hash(sourceData)!=Text(r,"currentSourcesHash")||input.ExportRequest.Identity!=Text(r,"exportRequestHash"))throw Error("PlanningExportContext","/export","Accepted export request/current source catalog differs.");
        var admitted=new VerilogAdmission().Admit(input.Model,sources,input.ExportRequest,token);
        var emission=new VerilogEmitter().Emit(admitted,input.ExportRequest,token);
        var board=Ecp5BoardBinding.Build(input.BoardInput,input.BoardExpected);
        if(board.Identity!=Text(r,"boardProfileHash"))throw Error("PlanningBoardContext","/boardProfileHash","Exact selected reference board pointer differs.");
        var declaration=board.Data.GetProperty("declaration");
        if(HashText(input.NativeToolProfileJson)!=Text(r,"nativeToolProfileHash")||Text(r,"nativeToolProfileHash")!=Text(declaration.GetProperty("tool"),"profileHash"))throw Error("PlanningToolProfile","/nativeToolProfileHash","Exact selected tool-profile bytes differ.");
        var native=CanonicalJson.Parse(input.NativeToolProfileJson,32768);CheckNativeProfile(native);
        if(Text(native,"pinDatabaseSha256")!=Text(declaration.GetProperty("tool"),"databaseSha256"))throw Error("PlanningDatabase","/nativeToolProfile/pinDatabaseSha256","Selected tool and board pin-database identities differ.");
        string? fixtureId=Nullable(r,"physicalFixtureId");
        var fixture=input.PhysicalFixture;
        if((fixtureId is null)!=(fixture is null)||fixture is not null&&(fixture.FixtureId!=fixtureId||fixture.TopModule!="timing_fixture"||fixture.Content is null))throw Error("PlanningFixture","/physicalFixtureId","Explicit native qualification source identity/top differs.");
        if(fixture is not null)
        {
            Limit(fixture.Content,16384);string wanted=FixtureHash(fixture.FixtureId);
            if(HashText(fixture.Content)!=wanted||Nullable(r,"physicalFixtureHash")!=wanted)throw Error("PlanningFixtureSource","/physicalFixtureHash","Only the exact independently registered native qualification source is supported.");
        }
        else if(Nullable(r,"physicalFixtureHash") is not null)throw Error("PlanningFixtureSource","/physicalFixtureHash","No physical source may be inferred from the accepted semantic export.");
        var requirements=DescribeRequirements(board,fixtureId);
        string requirementsHash=CanonicalJson.Hash(requirements);
        if(Text(r,"requirementsHash")!=requirementsHash||Text(r,"goalHash")!=requirementsHash||CanonicalJson.Canonical(r.GetProperty("requirements"))!=CanonicalJson.Canonical(requirements))throw Error("PlanningRequirements","/requirements","Original registered fixture/interface requirement definition differs; no wider exception or smaller uncertainty is inferred.");
        var binding=FixtureBinding(board,fixtureId);string bindingHash=CanonicalJson.Hash(binding);
        var tools=CheckTools(r.GetProperty("tools"),native);var reasons=new List<string>();
        foreach(var t in tools.Values)if(Text(t,"state")!="Available")reasons.Add("tool-"+Text(t,"id")+"-"+Text(t,"state").ToLowerInvariant());
        if(fixture is null)reasons.Add("physical-rtl-profile-unavailable");
        if(Text(native,"profileQualification")!="SourceDeclaredInterfaceOnly")reasons.Add("native-tool-profile-provisional");
        var files=new List<object>();var filePaths=new HashSet<string>(StringComparer.OrdinalIgnoreCase);long fileBytes=0;
        object AddFile(string path,string content)
        {
            Path(path);int bytes=Utf8.GetByteCount(content);if(!filePaths.Add(path)||filePaths.Any(p=>p!=path&&(p.StartsWith(path+"/",StringComparison.OrdinalIgnoreCase)||path.StartsWith(p+"/",StringComparison.OrdinalIgnoreCase))))throw Error("PlanningPathCollision","/files","Generated/input paths overlap.");
            fileBytes+=bytes;if(fileBytes>limits.GetProperty("storageBytes").GetInt64()||fileBytes>700000)throw Error("PlanningStorage","/files","Generated plan/input content exceeds the explicit storage/encoding budget.");
            var f=new{logicalPath=path,content,bytes,sha256=HashText(content)};files.Add(f);return f;
        }
        foreach(var file in emission.Files)AddFile("semantic/"+file.Path,Utf8.GetString(file.GetBytes()));
        AddFile("semantic/export.map.json",emission.Map.Json);AddFile("semantic/export.manifest.json",emission.Manifest.Json);
        AddFile("planning/requirements.json",CanonicalJson.Canonical(requirements));AddFile("planning/fixture-binding.json",CanonicalJson.Canonical(binding));
        AddFile("planning/selected-reference-board.json",board.Data.GetRawText());AddFile("planning/native-tool-profile.json",input.NativeToolProfileJson);
        AddFile("planning/request.json",input.RequestJson);
        var stages=new List<object>();var artifacts=new List<object>();
        object[] rootResources=[new{id="timingDatabase",root="oss-cad-suite-20261101",relativePath="share/trellis/database/ECP5/timing/speed_6/cells.json",sha256=TimingDatabaseHash,identityKind="FileSha256"},new{id="tclLibrary",root="opensta-candidate-03",relativePath="prefix/lib/tcl8.6",sha256=Text(native,"openStaClosureSha256"),identityKind="PinnedClosureManifestSha256"},
            new{id="managed-adapter",root="registered-ecp5-host",relativePath="CSharpHDL.Eda.ToolHost.dll",sha256=Nullable(tools["managed-adapter"],"sha256"),state=Text(tools["managed-adapter"],"state"),identityKind="RegisteredRunnableAssemblySha256"}];
        string[] contextInputs=["planning/requirements.json","planning/fixture-binding.json","planning/selected-reference-board.json","planning/native-tool-profile.json","planning/request.json"];
        void Stage(string id,string toolId,string[] arguments,string[] dependsOn,object[] artifactInputs,string[] outputPaths,object? environment=null,string[]? requiredChecks=null)
        {
            var tool=tools[toolId];string stdout="logs/"+id+".stdout.txt",stderr="logs/"+id+".stderr.txt";
            foreach(string path in outputPaths.Concat(new[]{stdout,stderr})){Path(path);if(!filePaths.Add(path))throw Error("PlanningPathCollision","/stages","Owned outputs/logs collide.");}
            string[] resourceInputs=id=="deriveTiming"?["managed-adapter","timingDatabase"]:id=="verifyTiming"?["managed-adapter"]:id=="staticTiming"?["tclLibrary"]:[];
            stages.Add(new{id,toolId,tool,arguments,dependsOn,artifactInputs,rootResourceInputs=resourceInputs,rootContextInputs=contextInputs,requirementsHash,goalHash=requirementsHash,fixtureBindingHash=bindingHash,
                limits,environment,expectedOutputs=outputPaths,stdoutPath=stdout,stderrPath=stderr,requiredChecks=requiredChecks??[],nativeExitZeroIsNotTimingPass=true});
            foreach(string path in outputPaths.Concat(new[]{stdout,stderr}))artifacts.Add(new{id=path,producerStage=id,logicalPath=path,requirementsHash,fixtureBindingHash=bindingHash});
        }
        object Input(string path,string? stage)=>new{logicalPath=path,producerStage=stage};
        if(fixture is not null)
        {
            AddFile("physical/qualification.v",fixture.Content);
            string lpf="LOCATE COMP \"clk\" SITE \"P3\";\nIOBUF PORT \"clk\" IO_TYPE=LVCMOS33;\nLOCATE COMP \"led\" SITE \"L2\";\nIOBUF PORT \"led\" IO_TYPE=LVCMOS33;\n";
            if(fixtureId=="io-feedback")lpf+="LOCATE COMP \"din\" SITE \"J17\";\nIOBUF PORT \"din\" IO_TYPE=LVCMOS33;\n";
            AddFile("physical/pins.lpf",lpf);AddFile("physical/root.sdc","create_clock -name root -period 40 [get_ports {clk}]\n");
            AddFile("scripts/synthesis.ys","read_verilog physical/qualification.v\nsynth_ecp5 "+(flatten?"-flatten ":"")+"-top timing_fixture -json build/synth.json\ncheck -assert\n");
            AddFile("scripts/timing.tcl",TimingScript);
            Stage("synthesis","yosys",["-Q","-T","-s","scripts/synthesis.ys"],[],[Input("physical/qualification.v",null),Input("scripts/synthesis.ys",null)],["build/synth.json"],requiredChecks:["synthesis-check-assert","complete-source-goal-identity"]);
            Stage("placeRoute","nextpnr",["--45k","--package","CABGA381","--speed","6","--seed",seed,"--json","build/synth.json","--lpf","physical/pins.lpf","--sdc","physical/root.sdc","--textcfg","build/routed.config","--write","build/routed.json","--report","build/nextpnr-timing.json","--detailed-timing-report","--sdf","build/routed.sdf"],["synthesis"],[Input("build/synth.json","synthesis"),Input("physical/pins.lpf",null),Input("physical/root.sdc",null)],["build/routed.config","build/routed.json","build/nextpnr-timing.json","build/routed.sdf"],requiredChecks:["exact-routed-target","no-unconstrained-pins","native-report-is-not-complete-timing-proof"]);
            Stage("deriveTiming","dotnet",["resource:managed-adapter","ecp5-routed-prepare","--netlist","build/routed.json","--sdf","build/routed.sdf","--database","resource:timingDatabase","--requirements","planning/requirements.json","--binding","planning/fixture-binding.json","--out","timing"],["placeRoute"],[Input("build/routed.json","placeRoute"),Input("build/routed.sdf","placeRoute")],["timing/mapped.v","timing/mapped.lib","timing/mapped.sdf","timing/mapped.sdc","timing/model.json","timing/inventory.json","timing/endpoint-queries.tcl","timing/coverage-input.json"],requiredChecks:["source-bound-routed-model","independent-actual-object-inventory","original-requirements-exact","separate-setup-hold-uncertainty"]);
            Stage("staticTiming","opensta",["-no_init","-no_splash","-exit","scripts/timing.tcl"],["deriveTiming"],[Input("timing/mapped.v","deriveTiming"),Input("timing/mapped.lib","deriveTiming"),Input("timing/mapped.sdf","deriveTiming"),Input("timing/mapped.sdc","deriveTiming"),Input("timing/endpoint-queries.tcl","deriveTiming"),Input("scripts/timing.tcl",null)],[],environment:new{TCL_LIBRARY="resource:tclLibrary"},requiredChecks:["check-setup-complete","six-annotation-tables-missing-zero","exact-endpoint-min-max-path-count-one","all-original-bounds-reported"]);
            Stage("verifyTiming","dotnet",["resource:managed-adapter","ecp5-routed-verify","--model","timing/model.json","--coverage-input","timing/coverage-input.json","--stdout","logs/staticTiming.stdout.txt","--stderr","logs/staticTiming.stderr.txt","--requirements","planning/requirements.json","--out","reports/timing-certificate.json"],["staticTiming"],[Input("timing/model.json","deriveTiming"),Input("timing/inventory.json","deriveTiming"),Input("timing/coverage-input.json","deriveTiming"),Input("logs/staticTiming.stdout.txt","staticTiming"),Input("logs/staticTiming.stderr.txt","staticTiming")],["reports/timing-certificate.json"],requiredChecks:["complete-independent-coverage-certificate","all-native-annotation-exact","all-original-setup-hold-bounds-nonnegative","failed-or-partial-is-non-success"]);
            Stage("bitstream","ecppack",compress?["--compress","build/routed.config","build/design.bit"]:["build/routed.config","build/design.bit"],["verifyTiming"],[Input("build/routed.config","placeRoute"),Input("reports/timing-certificate.json","verifyTiming")],["build/design.bit"],requiredChecks:["verified-timing-certificate-must-pass-before-launch","exact-route-parentage","local-artifact-only-no-programming"]);
            if(Text(tools["managed-adapter"],"state")!="Available"&&!reasons.Contains("managed-adapter-unregistered"))reasons.Add("managed-adapter-unregistered");
        }
        var context=new
        {
            inspectedSemanticExport=new{requestHash=input.ExportRequest.Identity,model=input.ExportRequest.Data.GetProperty("model"),manifestHash=emission.Manifest.Identity,mapHash=emission.Map.Identity,artifactSetHash=Text(emission.Manifest.Data,"artifactSetHash"),currentSourcesHash=CanonicalJson.Hash(sourceData),synthesisOrPhysicalPowerUpQualified=false},
            qualificationFixture=new{id=fixtureId,sourceHash=fixture is null?null:HashText(fixture.Content),goalHash=requirementsHash,bindingHash,scope=fixture is null?"Unavailable":"NativeQualificationFixtureOnly",semanticToPhysicalEquivalence="NotEstablished"},
            selectedReferenceBoardHash=board.Identity,nativeToolProfileHash=Text(r,"nativeToolProfileHash"),toolBindingsHash=CanonicalJson.Hash(r.GetProperty("tools")),pinDatabaseHash=Text(declaration.GetProperty("tool"),"databaseSha256"),timingDatabaseHash=TimingDatabaseHash,
            originalRequirementsHash=requirementsHash,optionsHash=CanonicalJson.Hash(options),limitsHash=CanonicalJson.Hash(limits),seed
        };
        var manifest=CanonicalJson.Parse(JsonSerializer.Serialize(new{schema="chdl.eda.ecp5-execution-manifest.v1",requestHash=expected,context,stages,artifacts,rootResources,rootContextInputs=contextInputs,files=files.Select(f=>JsonSerializer.SerializeToElement(f)).Select(f=>new{logicalPath=Text(f,"logicalPath"),sha256=Text(f,"sha256"),bytes=f.GetProperty("bytes").GetInt32()}),startAllowed=false,qualified=false,programmingAuthority=false}),MaxPlanBytes-200);
        string manifestText=CanonicalJson.Canonical(manifest);AddFile("planning/execution-manifest.json",manifestText);
        return Create(new{schema=PlanVersion,requestHash=expected,planningOutcome=reasons.Count==0?"PreparedPassiveQualification":"Blocked",context,files,stages,artifacts,rootResources,manifestHash=HashText(manifestText),blockedReasons=reasons,
            qualified=false,startAllowed=false,programmingAuthority=false,toolLaunches=0,installerLaunches=0,programmerLaunches=0,
            limitations=new[]{"semantic-export-inspection-is-not-physical-lowering","native-fixture-is-not-complete-counter-uart-reference","physical-clock-electrical-characterization-unverified","actual-owned-job-admission-separate"}});
    }

    public static JsonElement DescribeRequirements(EdaDocument selectedBoard,string? fixtureId)
    {
        if(selectedBoard.Schema!=Ecp5BoardBinding.ProfileVersion)throw Error("PlanningBoardContext","/board","Source-bound selected board profile required.");
        if(fixtureId is not(null or "counter" or "io-feedback"))throw Error("PlanningFixtureUnsupported","/physicalFixtureId","Selected native source profile is unsupported.");
        var d=selectedBoard.Data.GetProperty("declaration");var clock=d.GetProperty("clock");
        if(Text(clock,"periodPs")!="40000"||Text(clock,"setupUncertaintyPs")!="600"||Text(clock,"holdUncertaintyPs")!="600")throw Error("PlanningFixtureClock","/clock","Registered qualification fixtures retain the original uniform600ps requirement; no silent budget substitution.");
        string assumptions=Text(d.GetProperty("sources"),"clockAssumptionsHash");
        object Port(string name,string direction,string role,string? min=null,string? max=null,string? rationale=null)=>new{name,direction,role,requirementId=role=="RootClock"?"root":name,minPs=min,maxPs=max,rationaleHash=rationale};
        var ports=new List<object>{Port("clk","input","RootClock"),Port("led","output",fixtureId=="io-feedback"?"SyncDataOutput":"AsyncObservation",fixtureId=="io-feedback"?"0":null,fixtureId=="io-feedback"?"1000":null,fixtureId=="io-feedback"?null:HashText("Declared observation-only LED; no synchronous external capture clock. Exact endpoint only; physical electrical behavior remains unverified."))};
        if(fixtureId=="io-feedback")ports.Add(Port("din","input","SyncDataInput","1000","2000"));
        if(fixtureId is null)ports.Add(Port("uart_tx","output","AsyncObservation",rationale:HashText("Declared asynchronous UART receiver, no synchronous capture relation. Baud/tolerance and physical observation remain separate obligations.")));
        return CanonicalJson.Parse(JsonSerializer.Serialize(new{schema="chdl.eda.ecp5-planning-requirements.v1",scope=fixtureId is null?"DeclaredReferenceInterfaceOnly":"NativeQualificationFixtureOnly",fixtureId,fixtureSourceHash=fixtureId is null?null:FixtureHash(fixtureId),
            rootClock=new{id="root",port="clk",periodPs="40000",setupUncertaintyPs="600",holdUncertaintyPs="600",assumptionsHash=assumptions},ports,generatedClocks=Array.Empty<object>(),exceptions=Array.Empty<object>(),reset="NoExternalReset; initialization qualification remains separate",
            completenessPolicy="AllActualStageObjectsMustResolveToOriginalRequirementsBeforeTimingPass",mandatoryChecks=new[]{"setup","hold","clockUncertainty",fixtureId=="io-feedback"?"ioMinMax":"observationApplicability"},negativeTimingMayBeWaived=false}));
    }

    private static JsonElement FixtureBinding(EdaDocument board,string? id)
    {
        var pins=board.Data.GetProperty("resolvedPins").EnumerateArray().ToDictionary(p=>Text(p,"name"),StringComparer.Ordinal);
        object Pin(string name,string selectedName,string direction)=>new{name,direction,site=Text(pins[selectedName],"site"),bank=pins[selectedName].GetProperty("bank").GetInt32(),ioStandard="LVCMOS33",declaredVccioMv=3300};
        var ports=new List<object>{Pin("clk","clk","Input"),Pin("led","led","Output")};if(id=="io-feedback")ports.Add(Pin("din","uart_tx","Input"));
        return CanonicalJson.Parse(JsonSerializer.Serialize(new{schema="chdl.eda.ecp5-fixture-binding.v1",scope=id is null?"NotAvailable":"NativeQualificationFixtureOnly",fixtureId=id,selectedReferenceBoardHash=board.Identity,target=new{device="LFE5U-45F",package="CABGA381",speedGrade="6"},ports,physicalQualified=false,completeReferenceInterfaceImplemented=false}));
    }
    private static Dictionary<string,JsonElement> CheckTools(JsonElement value,JsonElement profile)
    {
        var list=Rows(value,6,"/tools");if(list.Length!=6)throw Error("PlanningTools","/tools","Exact selected native/runtime/managed tool inventory required.");
        string[] roots=["oss-cad-suite-20261101","oss-cad-suite-20261101","oss-cad-suite-20261101","opensta-candidate-03","dotnet-sdk-10.0.403","registered-ecp5-host"];
        string[] paths=["bin/yosys","bin/nextpnr-ecp5","bin/ecppack","prefix/bin/sta","dotnet","CSharpHDL.Eda.ToolHost.dll"];
        string[] versions=[Text(profile,"yosysSource"),Text(profile,"nextpnrSource"),Text(profile,"ossCadSuiteRelease"),Text(profile,"openStaSource"),"10.0.403","chdl.ecp5.managed-stages.v1"];
        var result=new Dictionary<string,JsonElement>(StringComparer.Ordinal);
        for(int i=0;i<list.Length;i++)
        {
            var t=list[i];Keys(t,"id","root","relativePath","version","sha256","state");
            if(Text(t,"id")!=ToolOrder[i]||Text(t,"root")!=roots[i]||Text(t,"relativePath")!=paths[i]||Text(t,"version")!=versions[i]||!result.TryAdd(ToolOrder[i],t))throw Error("PlanningToolBinding","/tools","Tool identity/root/path/version/order differs from the selected profile.");
            string state=Text(t,"state");if(state is not("Available" or "Unavailable" or "Unsupported"))throw Error("PlanningToolState","/tools","Explicit tool availability/support required.");
            if(Nullable(t,"sha256") is string hash)Hash(hash);else if(state=="Available")throw Error("PlanningToolHash","/tools","Available tools need exact executable/assembly hashes.");
        }
        return result;
    }
    private static void CheckNativeProfile(JsonElement p)
    {
        Keys(p,"schema","host","ossCadSuiteRelease","archiveSha256","payloadManifestSha256","yosysSource","nextpnrSource","openFPGALoaderSource","openStaSource","openStaClosureSha256","pinDatabaseSha256","pinDatabaseRelativePath","profileQualification","physicalQualification","programmingAuthority");
        Is(p,"schema","chdl-selected-ecp5-tool-profile-v1");Is(p,"ossCadSuiteRelease","2026-11-01");Is(p,"pinDatabaseRelativePath","share/trellis/database/ECP5/LFE5U-45F/iodb.json");
        Keys(p.GetProperty("host"),"os","version","architecture");Is(p.GetProperty("host"),"os","macOS");Is(p.GetProperty("host"),"architecture","arm64");
        foreach(string field in new[]{"archiveSha256","payloadManifestSha256","openStaClosureSha256","pinDatabaseSha256"})Hash(Text(p,field));
        if(p.GetProperty("physicalQualification").GetBoolean()||p.GetProperty("programmingAuthority").GetBoolean())throw Error("PlanningAuthority","/nativeToolProfile","Selection receipts grant no physical/programming authority.");
    }
    private static JsonElement SourceSnapshot(IReadOnlyDictionary<string,IrSourceFile> sources)
    {
        if(sources is null||sources.Count is <1 or >64)throw Error("PlanningSources","/sources","Bounded explicit current source catalog required.");
        var entries=sources.Take(65).ToArray();if(entries.Length!=sources.Count||entries.Any(p=>p.Value is null||p.Key!=p.Value.Path||p.Key.Length>512||p.Value.Hash is null||p.Value.Hash.Length!=64||p.Value.Utf16Length is <0 or >1048576))throw Error("PlanningSources","/sources","Stable bounded exact current source entries required before materialization.");
        foreach(var entry in entries){Hash(entry.Value.Hash);try{_ = Utf8.GetByteCount(entry.Key);}catch(EncoderFallbackException){throw Error("PlanningSources","/sources","Current source paths must be valid UTF-8 text.");}}
        return CanonicalJson.Parse(JsonSerializer.Serialize(entries.OrderBy(p=>p.Key,StringComparer.Ordinal).Select(p=>new{path=p.Key,hash=p.Value.Hash,utf16Length=p.Value.Utf16Length})),131072);
    }
    private static string FixtureHash(string id)=>id switch{"counter"=>"ec1406d0cd636c9b17a081c32c53d0c975b080a51b1830e7465235076a52d1bd","io-feedback"=>"d108aeb37585cdb3131ea8f6da2db6e47c79abe1c0f8f8f7be6ee658b0499274",_=>throw Error("PlanningFixtureUnsupported","/physicalFixtureId","Unregistered native physical source.")};
    private static void CheckLimits(JsonElement l)
    {
        Keys(l,"maxToolMilliseconds","maxTerminateMilliseconds","maxToolStdoutBytes","maxToolStderrBytes","maxProcessRssBytes","storageBytes","maxOwnedJobs","licenseSlots");
        foreach(string key in new[]{"maxToolMilliseconds","maxTerminateMilliseconds","maxToolStdoutBytes","maxToolStderrBytes","maxProcessRssBytes","storageBytes"})if(l.GetProperty(key).GetInt64()<1)throw Error("PlanningLimits","/limits","Every owned execution/storage limit must be positive.");
        if(l.GetProperty("maxToolMilliseconds").GetInt64()>1800000||l.GetProperty("maxTerminateMilliseconds").GetInt64()>10000||l.GetProperty("maxToolStdoutBytes").GetInt64()>67108864||l.GetProperty("maxToolStderrBytes").GetInt64()>16777216||l.GetProperty("maxProcessRssBytes").GetInt64()>8589934592||l.GetProperty("storageBytes").GetInt64()>4294967296||l.GetProperty("maxOwnedJobs").GetInt32()!=1||l.GetProperty("licenseSlots").GetInt32()!=0)throw Error("PlanningLimits","/limits","Selected profile has finite single-owned-job/no-license-slot limits.");
    }
    public static void ValidateForInputs(EdaDocument plan,Ecp5OfflineInput input,string expected,CancellationToken token=default)
    {if(plan.Schema!=PlanVersion||plan.Identity!=Generate(input,expected,token).Identity)throw Error("PlanningResultContext","/","Plan differs from repeated deterministic export/planning over original inputs.");}
    public static EdaDocument ParseForInputs(string json,Ecp5OfflineInput input,string expected,CancellationToken token=default)
    {
        try{var r=CanonicalJson.Parse(json,MaxPlanBytes);Keys(r.GetProperty("recordIntegrity"),"algorithm","payloadHash");CanonicalJson.VerifyIntegrity(r);var p=new EdaDocument(r);ValidateForInputs(p,input,expected,token);return p;}
        catch(Ecp5PlanningException e)when(e.Code=="PlanningShape"){throw Error("PlanningResultShape","/recordIntegrity","Closed integrity object required.");}
        catch(Exception e)when(e is ProtocolContractException or JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException or FormatException or OverflowException){throw Error("PlanningResultShape","/","Bounded integrity-valid passive plan required.");}
    }
    private static EdaDocument Create(object value){var p=CanonicalJson.Parse(JsonSerializer.Serialize(value),MaxPlanBytes-200);return new EdaDocument(CanonicalJson.Seal(p));}
    private static string Text(JsonElement e,string key){string? s=e.GetProperty(key).GetString();return s is not null&&s.Length<=1024?s:throw Error("PlanningShape","/"+key,"Bounded text required.");}
    private static string? Nullable(JsonElement e,string key)=>e.GetProperty(key).ValueKind==JsonValueKind.Null?null:Text(e,key);
    private static JsonElement[] Rows(JsonElement a,int cap,string at){if(a.ValueKind!=JsonValueKind.Array||a.GetArrayLength()>cap)throw Error("PlanningLimit",at,"Bounded array required.");return a.EnumerateArray().ToArray();}
    private static void Keys(JsonElement e,params string[] keys){if(e.ValueKind!=JsonValueKind.Object||!e.EnumerateObject().Select(p=>p.Name).ToHashSet(StringComparer.Ordinal).SetEquals(keys))throw Error("PlanningShape","/","Closed planning fields required.");}
    private static void Hash(string s){if(s is null||s.Length!=64||s.Any(c=>!char.IsAsciiHexDigit(c)||char.IsAsciiLetterUpper(c)))throw Error("PlanningHash","/","Lowercase SHA-256 required.");}
    private static void Is(JsonElement e,string key,string wanted){if(Text(e,key)!=wanted)throw Error("PlanningProfile","/"+key,"Selected profile differs.");}
    private static void Name(string s){if(s.Length is <1 or >128||!char.IsAsciiLetterOrDigit(s[0])||s.Any(c=>!char.IsAsciiLetterOrDigit(c)&&c is not('_' or '-')))throw Error("PlanningName","/","Portable opaque identity required.");}
    private static void Path(string path){if(path.Length>256||path.Any(c=>!char.IsAsciiLetterOrDigit(c)&&c is not('_' or '-' or '.' or '/')))throw Error("PlanningPath","/","Portable fixed resource path required.");EdaOfflinePlanner.CheckPath(path);}
    private static void Limit(string s,int cap){if(s is null||s.Length>cap||Utf8.GetByteCount(s)>cap)throw Error("PlanningLimit","/","Bounded UTF-8 planning input required.");}
    private static Ecp5PlanningException Error(string code,string location,string message)=>new(code,location,message);

    private const string TimingScript="read_liberty timing/mapped.lib\nread_verilog timing/mapped.v\nlink_design top\nread_sdf timing/mapped.sdf\nread_sdc timing/mapped.sdc\nputs \"COVERAGE [check_setup -verbose]\"\nreport_annotated_delay -cell -net -from_in_ports -to_out_ports -constant_arcs -report_unannotated\nreport_annotated_check -setup -hold -report_unannotated\nsource timing/endpoint-queries.tcl\nputs \"DONE\"\n";
}
