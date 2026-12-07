using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CSharpHDL.Model;
using CSharpHDL.Protocol;
using CSharpHDL.Verilog.Physical;

namespace CSharpHDL.Eda;

/// <summary>Passive full-reference routing family. Qualified historical synthesis is imported explicitly;
/// this API never starts EDA, grants programming authority, or treats a plan as timing evidence.</summary>
public static class Ecp5PhysicalRoutePlan
{
    public const string Version="chdl.eda.ecp5-full-reference-route-plan.v1";
    public const string RequestVersion="chdl.eda.ecp5-full-reference-route-request.v1";
    public const string HoldVersion="chdl.eda.ecp5-full-reference-route-plan.v2";
    public const string HoldRequestVersion="chdl.eda.ecp5-full-reference-route-request.v2";
    public const string ComparisonVersion="chdl.eda.ecp5-full-reference-route-plan.v3";
    public const string ComparisonRequestVersion="chdl.eda.ecp5-full-reference-route-request.v3";
    public const string FinalistScope="QualifiedFinalist";
    public const string AgentPilotScope="AgentPilotSingleCandidate";
    // Immutable actual A/B function evidence from the separately executed,
    // independently audited preparation campaign; original 166 remains parent.
    public const string HoldFunctionQualificationHash="1359a5c1ead425c2d7faed5d477e6629b3f9fb062c68d3ea666c33810b6b4867";
    public const string ContextVersion="chdl.eda.ecp5-full-reference-route-context.v1";
    public const string Scope="FullReferenceRouteTimingAndLocalBitstream";
    public const string SuccessfulScope="ScopedOriginalTimingAndLocalBitstreamPassed";
    public const string ComponentScope="ComponentQualification";
    public const string ComparisonScope="FixedComparison";
    public const int MaxPlanBytes=16777216;
    public const long MaxCaseBytes=67108864;
    public const long MaxGlobalBytes=536870912;
    public const string OriginalSourcePath=Ecp5PhysicalSynthesisPlan.OriginalSourcePath;
    public const string SourceHash=Ecp5PhysicalSynthesisPlan.SourceHash;
    public const string ModelHash=Ecp5PhysicalSynthesisPlan.ModelHash;
    public const string RtlHash=Ecp5PhysicalSynthesisPlan.RtlHash;
    public const string ProvenanceHash=Ecp5PhysicalSynthesisPlan.ProvenanceHash;
    public const string GoalHash=Ecp5PhysicalSynthesisPlan.GoalHash;
    public const string PolicyHash=Ecp5PhysicalSynthesisPlan.PolicyHash;
    public const string QualificationHash=Ecp5PhysicalSynthesisPlan.QualificationHash;
    public const string HandoffHash=Ecp5PhysicalSynthesisPlan.HandoffHash;
    public const string MappingQualificationHash="baf37bd2219fbe5b35d83d7f66f4be2c43d4d87444d59e635a3da20ac8b28f44";
    public const string MappingHandoffHash="242f6bf86b7dcf315acd0e71b93361f24af0e3d50343f145502c6e456edd6efc";
    public const string PinDatabaseHash="1035ba65087d49d84351898398a4c621a1b098e38486229cd698db6c4ccd0977";
    public const string TimingDatabaseHash="adb7b2617eb3d3d214752b042e29caef504de70ea290221a4498d89a596bd3d1";
    public const string PinConstraints="LOCATE COMP \"clk\" SITE \"P3\";\nIOBUF PORT \"clk\" IO_TYPE=LVCMOS33;\nLOCATE COMP \"led\" SITE \"L2\";\nIOBUF PORT \"led\" IO_TYPE=LVCMOS33;\nLOCATE COMP \"uart_tx\" SITE \"J17\";\nIOBUF PORT \"uart_tx\" IO_TYPE=LVCMOS33;\n";
    public const string RootConstraints="create_clock -name root -period 40 [get_ports {clk}]\n";
    private static readonly UTF8Encoding Utf8=new(false,true);
    private static readonly JsonSerializerOptions Json=new(){PropertyNamingPolicy=JsonNamingPolicy.CamelCase,WriteIndented=true};
    public static string HashText(string content)=>Convert.ToHexString(SHA256.HashData(Utf8.GetBytes(content))).ToLowerInvariant();
    public static string CreateRequest(string ownerId,string candidateId,string variant,string seed,string scope,Ecp5PhysicalRouteRegistrationDescriptor registration)
        =>JsonSerializer.Serialize(new{schema=RequestVersion,ownerId,candidateId,variant,seed,scope,registration},Json);
    public static string CreateHoldRequest(string ownerId,string candidateId,string variant,string seed,string scope,Ecp5PhysicalRouteRegistrationDescriptor registration,string holdPolicyHash)
        =>JsonSerializer.Serialize(new{schema=HoldRequestVersion,ownerId,candidateId,variant,seed,scope,registration,holdPolicyHash},Json);
    public static string CreateComparisonRequest(string ownerId,string variant,string seed,string scope,Ecp5PhysicalRouteRegistration registration,string holdPolicyHash,string? decisionHash=null)
    {
        if(registration.AgentPilotOnly!=(scope==AgentPilotScope))throw Error("RouteAgentPilotRegistration","/registration","The separately registered single candidate cannot enter the historical comparison.");
        var common=registration.Comparison??throw Error("RouteComparisonRegistration","/registration","A campaign-bound A/B registry is required.");
        if(!common.VariantMaterialIdentities.TryGetValue(variant,out var material))throw Error("RouteComparisonVariant","/variant","A or B material is required.");
        return JsonSerializer.Serialize(new{schema=ComparisonRequestVersion,ownerId,candidateId=variant+seed,variant,seed,scope,registration=registration.Descriptor,holdPolicyHash,
            comparison=new{campaignId=common.CampaignId,ledgerRootHash=common.LedgerRootHash,variantMaterialHash=material,policyRawHash=PolicyHash,decisionHash}},Json);
    }
    public static string CreateAgentPilotRequest(string ownerId,Ecp5PhysicalRouteRegistration registration,string holdPolicyHash)
        =>CreateComparisonRequest(ownerId,"A","2",AgentPilotScope,registration,holdPolicyHash);
    public static bool IsHoldPlan(string schema)=>schema is HoldVersion or ComparisonVersion;
    public static Ecp5PhysicalRouteDocument Generate(Ecp5PhysicalRouteInput input,string retainedRequestHash,CancellationToken cancellationToken=default)
    {
        try{return GenerateCore(input,retainedRequestHash,cancellationToken);}
        catch(Ecp5PhysicalRouteException){throw;}catch(Ecp5PhysicalHoldException e){throw Error(e.Code,"/physicalPreparation",e.Message);}catch(OperationCanceledException){throw;}
        catch(Exception error)when(error is JsonException or ProtocolContractException or InvalidIrException or InvalidOperationException or ArgumentException or KeyNotFoundException or FormatException or OverflowException or NullReferenceException)
        {throw Error("RoutePlanShape","/","Malformed or unsupported full-reference route input.");}
    }
    public static Ecp5PhysicalRouteDocument ParseForInputs(string json,Ecp5PhysicalRouteInput input,string retainedRequestHash,CancellationToken cancellationToken=default)
    {
        try
        {
            var value=CanonicalJson.Parse(json,MaxPlanBytes);Object(value);var integrity=value.GetProperty("recordIntegrity");Keys(integrity,"algorithm","payloadHash");
            if(Text(integrity,"algorithm")!="sha256")throw Error("RoutePlanIntegrity","/recordIntegrity","Unsupported integrity algorithm.");
            Digest(Text(integrity,"payloadHash"));CanonicalJson.VerifyIntegrity(value);
            var regenerated=Generate(input,retainedRequestHash,cancellationToken);
            if(CanonicalJson.Canonical(value)!=CanonicalJson.Canonical(regenerated.Data))throw Error("RoutePlanMismatch","/","Plan differs from exact current inputs.");return regenerated;
        }
        catch(Ecp5PhysicalRouteException){throw;}catch(OperationCanceledException){throw;}
        catch(Exception error)when(error is JsonException or ProtocolContractException or InvalidOperationException or KeyNotFoundException or ArgumentException or FormatException or OverflowException or NullReferenceException)
        {throw Error("RoutePlanShape","/","Malformed closed route plan.");}
    }
    private static Ecp5PhysicalRouteDocument GenerateCore(Ecp5PhysicalRouteInput input,string retained,CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(input);token.ThrowIfCancellationRequested();Digest(retained);Bound(input.RequestJson,65536,"request");
        if(HashText(input.RequestJson)!=retained)throw Error("RouteRequestChanged","/request","Independently retained request bytes differ.");
        var r=CanonicalJson.Parse(input.RequestJson,65536);bool comparison=Text(r,"schema")==ComparisonRequestVersion,hold=comparison||Text(r,"schema")==HoldRequestVersion;
        if(comparison)Keys(r,"schema","ownerId","candidateId","variant","seed","scope","registration","holdPolicyHash","comparison");
        else if(hold)Keys(r,"schema","ownerId","candidateId","variant","seed","scope","registration","holdPolicyHash");
        else Keys(r,"schema","ownerId","candidateId","variant","seed","scope","registration");
        if(Text(r,"schema")!=RequestVersion&&!hold)throw Error("RouteRequestProfile","/schema","Separate full-reference route request required.");
        Name(Text(r,"ownerId"));Name(Text(r,"candidateId"));string variant=Text(r,"variant"),seed=Text(r,"seed"),scope=Text(r,"scope");
        if(variant is not("A" or "B")||seed is not("1" or "2")||(!comparison&&scope is not(ComponentScope or ComparisonScope))||(comparison&&scope is not(ComparisonScope or FinalistScope or AgentPilotScope))||scope==ComponentScope&&(variant!="A"||seed!="1")||scope==AgentPilotScope&&(variant!="A"||seed!="2"))
            throw Error("RouteCandidateScope","/scope","Component qualification admits only A1; fixed comparison admits only original A/B seeds1/2 under its separate fixed ledger.");
        if(comparison)
        {
            if(Text(r,"candidateId")!=variant+seed)throw Error("RouteComparisonCandidate","/candidateId","The exact variant/seed identity is mandatory.");
            var contract=r.GetProperty("comparison");Keys(contract,"campaignId","ledgerRootHash","variantMaterialHash","policyRawHash","decisionHash");Name(Text(contract,"campaignId"));Digest(Text(contract,"ledgerRootHash"));Digest(Text(contract,"variantMaterialHash"));
            if(Text(contract,"policyRawHash")!=PolicyHash)throw Error("RouteComparisonPolicy","/comparison/policyRawHash","Original experiment policy required.");
            if(scope==FinalistScope)Digest(Text(contract,"decisionHash"));else if(contract.GetProperty("decisionHash").ValueKind!=JsonValueKind.Null)throw Error("RouteComparisonDecision","/comparison/decisionHash","Exploration cannot claim a finalist decision.");
        }
        var registration=r.GetProperty("registration");CheckRegistration(registration);
        var sources=new Dictionary<string,IrSourceFile>(StringComparer.Ordinal);
        foreach(var pair in input.CurrentSources){if(sources.Count>=4||pair.Value is null||!sources.TryAdd(pair.Key,pair.Value))throw Error("RouteSources","/sources","Invalid source catalog.");}
        var rawHashes=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var pair in input.RawSourceHashes){if(rawHashes.Count>=4||!rawHashes.TryAdd(pair.Key,pair.Value))throw Error("RouteSources","/sources","Invalid raw source catalog.");Digest(pair.Value);}
        var files=new List<Ecp5PhysicalMaterial>();var roles=new Dictionary<string,Ecp5PhysicalMaterial>(StringComparer.Ordinal);var paths=new HashSet<string>(StringComparer.OrdinalIgnoreCase);long materialBytes=0;
        void Add(string role,string path,string content,int cap)
        {
            token.ThrowIfCancellationRequested();PathCheck(path);Bound(content,cap,role);long bytes=Utf8.GetByteCount(content);
            if(files.Count>=48||!paths.Add(path)||files.Any(f=>path.StartsWith(f.LogicalPath+"/",StringComparison.OrdinalIgnoreCase)||f.LogicalPath.StartsWith(path+"/",StringComparison.OrdinalIgnoreCase)))throw Error("RouteMaterialPath","/files","Duplicate, conflicting, or excessive material paths.");
            var file=new Ecp5PhysicalMaterial(role,path,content,HashText(content),bytes);if(!roles.TryAdd(role,file))throw Error("RouteMaterialRole","/files","Duplicate material role.");
            materialBytes=checked(materialBytes+bytes);if(materialBytes>MaxCaseBytes)throw Error("RouteMaterialBudget","/files","Material exceeds case work bound.");files.Add(file);
        }
        foreach(var sidecar in input.Sidecars)
        {if(sidecar is null)throw Error("RouteMaterialRole","/files","Null sidecar.");var spec=Role(sidecar.Role);if(sidecar.LogicalPath!=spec.Path)throw Error("RouteMaterialRole","/files","Foreign role path.");Add(sidecar.Role,sidecar.LogicalPath,sidecar.Content,spec.Cap);}
        string[] originalRoles=["ordinarySource","canonicalIr","physicalRtl","physicalProvenance","goal","policy","functionalProfile","parentQualification","parentHandoff","boardDeclaration","boardProfile","clockAssumptions","nativeToolProfile","requirements","observationRationale","logicalInventory","oracle","libraryManifest","libraryTimescaleContext"];
        string[] importRoles=["mappingQualification","mappingHandoff","parentMappedJson","parentMappedVerilog","parentStatistics","parentMappedContext","parentMappingReport","parentFunctionalReport","parentSynthesisProcess","parentCompileProcess","parentSimulateProcess"];
        var requiredRoles=originalRoles.Concat(importRoles).Concat(hold?new[]{"holdPolicy","preparedFunctionQualification"}:[]);
        if(!requiredRoles.ToHashSet(StringComparer.Ordinal).SetEquals(roles.Keys))throw Error("RouteMaterialRole","/files","The exact original/import roster and explicitly selected preparation materials are mandatory.");
        if(comparison)
        {
            string material=CanonicalJson.Hash(CanonicalJson.Parse(JsonSerializer.Serialize(files.OrderBy(f=>f.LogicalPath,StringComparer.Ordinal).Select(f=>new{logicalPath=f.LogicalPath,sha256=f.Sha256,bytes=f.Bytes}))));
            if(Text(r.GetProperty("comparison"),"variantMaterialHash")!=material)throw Error("RouteComparisonMaterial","/comparison/variantMaterialHash","Selected current A/B material differs from the common registry.");
        }
        var expected=new Dictionary<string,string>(StringComparer.Ordinal)
        {
            ["ordinarySource"]=SourceHash,["canonicalIr"]=ModelHash,["physicalRtl"]=RtlHash,["physicalProvenance"]=ProvenanceHash,["goal"]=GoalHash,["policy"]=PolicyHash,
            ["functionalProfile"]="49ec33c80c79ea0669b9afc43d43410e102b1fd93bfa51dbda73a795cf541de4",["parentQualification"]=QualificationHash,["parentHandoff"]=HandoffHash,
            ["boardDeclaration"]="bc4fafa787b82202fb088d7f5b81fabec9e0ec17144375613dfbdac341293470",["boardProfile"]="ede4c64ef780b77e99aa559ce008c3c77b3ed35358ac99512431003b589f4049",
            ["clockAssumptions"]="99214c9b45a3550dc4408a81da499246810bd5bcfd6a36bfb3549da5a92475df",["nativeToolProfile"]="7970735c399502f1b0e675779c5a66f5d40aa83538972147087e0e17739fc9b0",
            ["requirements"]="ef277309eff243a95c973294464eeec9386256f6813bacf2d097b91603499b21",["observationRationale"]="0743611762571d97a60c796ddedcf90a27fb0264f300191ad21a4abdf6f301bb",
            ["logicalInventory"]="1050fb61d52c8859c21f87c04a1e2ed2f1a0940641b0785e070c8af69c03e472",["oracle"]="db69c2da61caa40537820965d86db91ec21bee4117e24cb25fed7039ad26a897",
            ["libraryManifest"]=Ecp5PhysicalSynthesisVerification.LibraryManifestHash,["libraryTimescaleContext"]=Ecp5PhysicalSynthesisVerification.LibraryTimescaleContextHash
        };
        expected.Add("mappingQualification",MappingQualificationHash);expected.Add("mappingHandoff",MappingHandoffHash);
        foreach(var pair in expected)if(roles[pair.Key].Sha256!=pair.Value)throw Error("RouteOriginalInputChanged","/files/"+pair.Key,"Original source, requirements, or accepted handoff bytes differ.");
        if(sources.Count!=1||rawHashes.Count!=1||!sources.TryGetValue(OriginalSourcePath,out var source)||!rawHashes.TryGetValue(OriginalSourcePath,out var rawHash)||rawHash!=SourceHash||source.Path!=OriginalSourcePath||source.Hash!=HashText(roles["ordinarySource"].Content)||source.Utf16Length!=roles["ordinarySource"].Content.Length)
            throw Error("RouteSources","/sources","Current ordinary-source catalog differs.");
        if(IrVerifier.Verify(input.CurrentModel,sources,token,new IrVerificationLimits(4096,10000,128)).Count!=0)throw Error("RouteModel","/model","Full current IR verification failed.");
        string canonical=CanonicalIr.Serialize(input.CurrentModel,token);Bound(canonical,4194304,"canonicalIr");
        if(canonical!=roles["canonicalIr"].Content||HashText(canonical)!=ModelHash)throw Error("RouteModel","/model","Current canonical IR is not the original model.");
        var export=PhysicalVerilogExporter.Export(input.CurrentModel,sources,rawHashes,"chdl-ecp5-two-state-rtl-v1",token);
        if(!export.Success||export.Verilog is null||export.Provenance is null||export.Verilog!=roles["physicalRtl"].Content||export.VerilogSha256!=RtlHash||JsonSerializer.Serialize(export.Provenance,Json)!=roles["physicalProvenance"].Content)throw Error("RouteExport","/export","Actual regenerated physical export/provenance differs.");
        CheckGoal(roles);var import=CheckImport(roles,variant);
        Ecp5PhysicalHoldPreparationResult? preparation=null;
        string physicalInput="inputs/mapped.json";
        if(hold)
        {
            if(Text(r,"holdPolicyHash")!=roles["holdPolicy"].Sha256)throw Error("RouteHoldPolicyChanged","/request","The separately reviewed preparation policy differs.");
            preparation=Ecp5PhysicalHoldPreparation.Prepare(roles["parentMappedJson"].Content,roles["parentMappingReport"].Content,roles["holdPolicy"].Content,token);
            Add("preparedMappedJson","physical/mapped-hold.json",preparation.MappedJson,4194304);
            Add("physicalPreparation","planning/physical-preparation.json",preparation.ProofJson,262144);
            CheckPreparedFunction(roles,variant);
            physicalInput="physical/mapped-hold.json";
        }
        Add("request","planning/request.json",input.RequestJson,65536);Add("pinConstraints","physical/pins.lpf",PinConstraints,4096);Add("rootConstraints","physical/root.sdc",RootConstraints,4096);
        Add("timingScript","scripts/timing.tcl",TimingScript,4096);
        var rootContext=files.Where(f=>f.LogicalPath.StartsWith("planning/",StringComparison.Ordinal)||f.Role is "ordinarySource" or "canonicalIr" or "physicalProvenance").Select(f=>f.LogicalPath).Order(StringComparer.Ordinal).ToArray();
        object Parent(string path,string? producer)=>new{logicalPath=path,producerStage=producer};
        object Stage(string id,string execution,string? tool,string[] argv,string[] depends,object[] parents,string[] outputs,int milliseconds,object? environment=null,string[]? gates=null)=>new
        {id,executionKind=execution,toolId=tool,arguments=argv,dependsOn=depends,artifactInputs=parents,rootContextInputs=rootContext,expectedOutputs=outputs,stdoutPath="logs/"+id+".stdout.txt",stderrPath="logs/"+id+".stderr.txt",limits=Limits(milliseconds),requirementsHash=roles["requirements"].Sha256,goalHash=GoalHash,environment,requiredChecks=gates??[]};
        var timingOutputs=new[]{"timing/mapped.v","timing/mapped.lib","timing/mapped.sdf","timing/mapped.sdc","timing/model.json","timing/inventory.json","timing/endpoint-queries.tcl","timing/coverage-input.json"};
        var stages=new object[]
        {
            Stage("placeRoute","GuardedProcess","nextpnr",["--45k","--package","CABGA381","--speed","6","--placer","heap","--router","router1","--seed",seed,"--json",physicalInput,"--lpf","physical/pins.lpf","--sdc","physical/root.sdc","--textcfg","build/routed.config","--write","build/routed.json","--report","build/nextpnr-timing.json","--detailed-timing-report","--sdf","build/routed.sdf"],[],[Parent(physicalInput,null),Parent("physical/pins.lpf",null),Parent("physical/root.sdc",null)],["build/routed.config","build/routed.json","build/nextpnr-timing.json","build/routed.sdf","reports/placeRoute-process.json"],60000,gates:["Qualified166Import","Exact45FPackageSpeedAndCompletePins","NoUnconstrainedPinsOrTimingAllowFail"]),
            Stage("deriveTiming","PureCore",null,[],["placeRoute"],[Parent("build/routed.json","placeRoute"),Parent("build/routed.sdf","placeRoute"),Parent("build/routed.config","placeRoute"),Parent("build/nextpnr-timing.json","placeRoute"),Parent("reports/placeRoute-process.json","placeRoute"),Parent("planning/parent-mapping-report.json",null),Parent("planning/parent-functional-report.json",null)],timingOutputs.Append("planning/routed-context.json").ToArray(),30000,gates:["AllActualDataAndApplicableCEAndLSR","OriginalSeparate600PsSetupAndHold","ExactRawContextAndActualObjectInventory"]),
            Stage("staticTiming","GuardedProcess","opensta",["-no_init","-no_splash","-exit","scripts/timing.tcl"],["deriveTiming"],timingOutputs.Select(p=>Parent(p,"deriveTiming")).Append(Parent("planning/routed-context.json","deriveTiming")).Append(Parent("scripts/timing.tcl",null)).ToArray(),["reports/staticTiming-process.json"],60000,new{TCL_LIBRARY="resource:tclLibrary"},["AllSixAnnotationTablesMissingZero","CheckSetupOnlyExactObservationNA","ExactEndpointMinMaxPathCountOneAndDone"]),
            Stage("verifyTiming","PureCore",null,[],["staticTiming"],[Parent("timing/model.json","deriveTiming"),Parent("timing/inventory.json","deriveTiming"),Parent("timing/coverage-input.json","deriveTiming"),Parent("planning/routed-context.json","deriveTiming"),Parent("logs/staticTiming.stdout.txt","staticTiming"),Parent("logs/staticTiming.stderr.txt","staticTiming"),Parent("reports/staticTiming-process.json","staticTiming"),Parent("build/nextpnr-timing.json","placeRoute")],["reports/timing.json"],30000,gates:["CompleteControlAndDataCoverage","ActualResourcesWithinOriginalCaps","AllOriginalTimingNonnegative","FailedTimingNeverPass"]),
            Stage("bitstream","GuardedProcess","ecppack",["build/routed.config","build/design.bit"],["verifyTiming"],[Parent("build/routed.config","placeRoute"),Parent("reports/timing.json","verifyTiming"),Parent("planning/routed-context.json","deriveTiming")],["build/design.bit","reports/bitstream-process.json"],60000,gates:["VerifiedTimingPassBeforeLaunch","ExactRouteAndQualifiedFunctionParentage","LocalBitstreamOnlyNoProgramming"])
        };
        object context=new
        {
            variant,seed,sourceHash=SourceHash,modelHash=ModelHash,rtlHash=RtlHash,goalRawHash=GoalHash,policyRawHash=PolicyHash,
            requirementsRawHash=roles["requirements"].Sha256,observationRationaleHash=roles["observationRationale"].Sha256,parentQualificationHash=MappingQualificationHash,parentHandoffHash=MappingHandoffHash,
            parentMappedJsonHash=roles["parentMappedJson"].Sha256,parentMappingReportHash=roles["parentMappingReport"].Sha256,parentFunctionalReportHash=roles["parentFunctionalReport"].Sha256,
            boardDeclarationHash=roles["boardDeclaration"].Sha256,boardProfileRawHash=roles["boardProfile"].Sha256,boardProfileHash="11f6c4854e2c55f297411d9f593fc660a348b18f7a0bbc3c1f5b81dd1b50f9d3",
            clockAssumptionsHash=roles["clockAssumptions"].Sha256,pinDatabaseHash=PinDatabaseHash,timingDatabaseHash=TimingDatabaseHash,nativeToolProfileHash=roles["nativeToolProfile"].Sha256,
            toolBindingsHash=CanonicalJson.Hash(registration.GetProperty("tools")),resourceBindingsHash=CanonicalJson.Hash(registration.GetProperty("resources")),managedAdapterHash=Text(registration,"managedClosureHash"),
            openStaExecutableHash=Text(registration.GetProperty("tools").EnumerateArray().Single(t=>Text(t,"id")=="opensta"),"sha256"),lpfHash=roles["pinConstraints"].Sha256,rootSdcHash=roles["rootConstraints"].Sha256
        };
        if(hold)
        {
            var preparedContext=JsonSerializer.SerializeToNode(context,Json)!.AsObject();
            preparedContext["effectivePolicyRawHash"]=roles["holdPolicy"].Sha256;
            preparedContext["preparedMappedJsonHash"]=roles["preparedMappedJson"].Sha256;
            preparedContext["physicalPreparationHash"]=roles["physicalPreparation"].Sha256;
            context=preparedContext;
        }
        object attemptPolicy=scope==AgentPilotScope?new{ledger="SeparateAgentPilotOneA2V1",maximumActualPipelines=1,fixedCandidates=new[]{"A2"},automaticRetryAllowed=false,searchAllowed=false,sourceOrGoalChangesAllowed=false,componentDoesNotConsumeOrRankOriginalComparison=true,requiresPreviousTerminal=false,finalistRequiresRevalidatedComparison=false}:comparison?new{ledger="PersistentFourTerminalThenOnceSelectedFinalistV1",maximumActualPipelines=5,fixedCandidates=new[]{"A1","B1","A2","B2"},automaticRetryAllowed=false,searchAllowed=false,sourceOrGoalChangesAllowed=false,componentDoesNotConsumeOrRankOriginalComparison=false,requiresPreviousTerminal=true,finalistRequiresRevalidatedComparison=true}:
            new{ledger=scope==ComponentScope?"SeparateComponentQualificationLedger":"OriginalFixedComparisonLedger",maximumActualPipelines=scope==ComponentScope?1:4,fixedCandidates=scope==ComponentScope?new[]{"A1"}:new[]{"A1","B1","A2","B2"},automaticRetryAllowed=false,searchAllowed=false,sourceOrGoalChangesAllowed=false,componentDoesNotConsumeOrRankOriginalComparison=scope==ComponentScope};
        var payload=new
        {
            schema=comparison?ComparisonVersion:hold?HoldVersion:Version,profile=scope==AgentPilotScope?"m48-ecp5-single-agent-pilot-hold4-v1":comparison?"m13-ecp5-fixed-comparison-hold4-v3":hold?"m13-ecp5-full-reference-route-hold4-v2":"m13-ecp5-full-reference-route-v1",scope=Scope,requestScope=scope,ownerId=Text(r,"ownerId"),candidateId=Text(r,"candidateId"),requestHash=retained,variant,seed,
            planningOutcome="PreparedPassiveFullReferenceRoute",context,qualifiedImport=import,registration,limits=Limits(60000),stages,
            files=files.Select(f=>new{role=f.Role,logicalPath=f.LogicalPath,sha256=f.Sha256,bytes=f.Bytes}).ToArray(),materializedBytes=materialBytes,
            resourceIdentityKinds=new{timingDatabase="FileSha256",pinDatabase="FileSha256",tclLibrary="PinnedOpenStaClosureManifestSha256"},
            runtimeTransactions=new[]{new{beforeStage="deriveTiming",operation="BindActualRouteProducerContext",outputPath="planning/routed-context.json",producer="deriveTiming",identity="CurrentPlan+Job+Attempt+OriginalContext+ActualRouteReceipt+FourRawRouteOutputs"}},
            attemptPolicy,
            successfulScope=SuccessfulScope,fullGoalQualified=false,qualified=false,actualTimingPassed=(bool?)null,packAllowed=false,programmingAuthority=false,actualToolLaunches=0,installerLaunches=0,programmerLaunches=0,
            remainingMandatoryGates=scope==AgentPilotScope?new[]{"ActualCurrentSourceAndFullFunction","ActualFreshMappingAndRelocation","ActualPlaceRoute","CompleteOriginalDataAndControlSetupHold","GatedLocalBitstream","SeparateM48WorkflowDecision","NoNewPhysicalObservationClaim"}:new[]{"ActualPlaceRoute","CompleteOriginalDataAndControlSetupHold","GatedLocalBitstream","FixedComparisonAndFreshFinalist","PhysicalClockRailCarrierConditions","ExplicitM13Acceptance","M14ExplicitProgrammingAndObservedHardware"}
        };
        var value=CanonicalJson.Parse(JsonSerializer.Serialize(payload,Json),MaxPlanBytes);
        if(comparison){var node=JsonNode.Parse(value.GetRawText())!.AsObject();node["comparison"]=JsonNode.Parse(r.GetProperty("comparison").GetRawText());node["limits"]!["controllerBytes"]=1048576;value=CanonicalJson.Parse(node.ToJsonString(Json),MaxPlanBytes);}
        var sealedValue=CanonicalJson.Parse("{"+string.Join(',',value.EnumerateObject().Select(p=>CanonicalJson.Quote(p.Name)+":"+CanonicalJson.Canonical(p.Value)))+",\"recordIntegrity\":{\"algorithm\":\"sha256\",\"payloadHash\":\""+CanonicalJson.Hash(value)+"\"}}",MaxPlanBytes);
        var result=new Ecp5PhysicalRouteDocument(sealedValue,files);if(result.WireBytes>MaxPlanBytes||result.PlanAndMaterialBytes>MaxCaseBytes)throw Error("RoutePlanBudget","/","Plan wire plus material exceeds case work.");return result;
    }
    private static object Limits(int ms)=>new{maxToolMilliseconds=ms,maxTerminateMilliseconds=5000,stageWallMilliseconds=60000,stageWorkCutoffMilliseconds=50000,stageDrainReserveMilliseconds=5000,stageFinalizationReserveMilliseconds=5000,stageDeadlineMode="CooperativeSampledIncludingSourceAdmissionAndFinalization",maxToolStdoutBytes=4194304,maxToolStderrBytes=1048576,maxProcessRssBytes=2147483648L,storageBytes=MaxCaseBytes,scratchBytes=16777216,jobWallMilliseconds=300000,processes=8,maxArtifacts=128,maxQueryItems=128,parallelJobs=1,globalStoreBytes=MaxGlobalBytes,licenseSlots=0};
    private static void CheckPreparedFunction(IReadOnlyDictionary<string,Ecp5PhysicalMaterial> roles,string variant)
    {
        var qualified=roles["preparedFunctionQualification"];
        if(qualified.Sha256!=HoldFunctionQualificationHash)throw Error("RoutePreparedFunctionUnqualified","/preparedFunction","A separately verified actual prepared-function qualification is required.");
        var q=CanonicalJson.Parse(qualified.Content,131072);
        if(Text(q,"schema")!="chdl-m13-hold-prepared-function-qualification-v1"||Text(q,"status")!="ActualPreparedMappedFunctionPassed"||!q.GetProperty("success").GetBoolean()||Text(q,"originalGoalHash")!=GoalHash||Text(q,"basePolicyHash")!=PolicyHash||Text(q,"effectivePolicyRawHash")!=roles["holdPolicy"].Sha256)throw Error("RoutePreparedFunctionUnqualified","/preparedFunction","Original-goal prepared function did not pass.");
        var v=q.GetProperty("variants").EnumerateArray().Single(v=>Text(v,"variant")==variant);
        if(Text(v,"parentMappedJsonHash")!=roles["parentMappedJson"].Sha256||Text(v,"preparedMappedJsonHash")!=roles["preparedMappedJson"].Sha256||Text(v,"preparationProofHash")!=roles["physicalPreparation"].Sha256||Text(v,"canonicalExternalSha256")!=Ecp5PhysicalSynthesisVerification.ExternalOracleHash||v.GetProperty("risingRecords").GetInt32()!=277761||v.GetProperty("fallingHolds").GetInt32()!=277761||v.GetProperty("mismatchingRecords").GetInt32()!=0)throw Error("RoutePreparedFunctionUnqualified","/preparedFunction","Prepared netlist/function identities differ.");
    }
    private static void CheckGoal(IReadOnlyDictionary<string,Ecp5PhysicalMaterial> roles)
    {
        var goal=CanonicalJson.Parse(roles["goal"].Content,65536);var clock=goal.GetProperty("rootClock");var constraints=goal.GetProperty("constraints");var resources=goal.GetProperty("resourceAcceptance");
        if(Text(clock,"periodPs")!="40000"||Text(clock,"setupUncertaintyPs")!="600"||Text(clock,"holdUncertaintyPs")!="600"||constraints.GetProperty("exceptions").GetArrayLength()!=0||constraints.GetProperty("generatedClocks").GetArrayLength()!=0||
            resources.GetProperty("LUT4Maximum").GetInt32()!=512||resources.GetProperty("flipFlopMaximum").GetInt32()!=128||resources.GetProperty("CCU2CMaximum").GetInt32()!=64||resources.GetProperty("blockRamMaximum").GetInt32()!=0||resources.GetProperty("dspMaximum").GetInt32()!=0||resources.GetProperty("pllMaximum").GetInt32()!=0)
            throw Error("RouteGoal","/goal","Complete original clock/constraints/resources differ.");
        var ports=goal.GetProperty("interface").EnumerateArray().ToArray();
        if(ports.Length!=3||!ports.Select(p=>Text(p,"name")).SequenceEqual(new[]{"clk","led","uart_tx"})||ports.Any(p=>p.GetProperty("width").GetInt32()!=1))throw Error("RouteGoal","/interface","Complete original reference interface differs.");
    }

    private static object CheckImport(IReadOnlyDictionary<string,Ecp5PhysicalMaterial> roles,string variant)
    {
        var qualification=CanonicalJson.Parse(roles["mappingQualification"].Content,131072);
        var handoff=CanonicalJson.Parse(roles["mappingHandoff"].Content,32768);
        if(Text(qualification,"schema")!="chdl-m13-synthesis-mapped-function-qualification-v1"||Text(qualification,"status")!="ScopedSynthesisAndMappedFunctionPassed"||Text(handoff,"qualifiedScope")!="SynthesisAndFullMappedExternalFunctionOnly"||Text(handoff,"qualificationRawSha256")!=MappingQualificationHash)
            throw Error("RouteQualifiedImport","/qualifiedImport","Actual qualified the physical route handoff is required; no fixture substitution.");
        var candidates=qualification.GetProperty("variants").EnumerateArray().ToArray();var transfers=handoff.GetProperty("variants").EnumerateArray().ToArray();
        if(candidates.Length!=2||transfers.Length!=2||!candidates.Select(c=>Text(c,"variant")).SequenceEqual(new[]{"A","B"})||!transfers.Select(c=>Text(c,"variant")).SequenceEqual(new[]{"A","B"}))throw Error("RouteQualifiedImport","/variants","Both fixed historical variants must be declared.");
        var selected=candidates.Single(c=>Text(c,"variant")==variant);var transfer=transfers.Single(c=>Text(c,"variant")==variant);
        var historical=selected.GetProperty("artifactBindings").EnumerateArray().ToDictionary(a=>Text(a,"logicalPath"),StringComparer.Ordinal);
        var bindings=new[]{("parentMappedJson","build/mapped.json"),("parentMappedVerilog","build/mapped.v"),("parentStatistics","build/statistics.json"),("parentMappedContext","planning/mapped-context.json"),("parentMappingReport","reports/mapping.json"),("parentFunctionalReport","reports/mapped-functional.json"),("parentSynthesisProcess","reports/synthesisMap-process.json"),("parentCompileProcess","reports/compileMapped-process.json"),("parentSimulateProcess","reports/simulateMapped-process.json")};
        foreach(var (role,path) in bindings)
        {var accepted=historical[path];if(roles[role].Sha256!=Text(accepted,"sha256")||roles[role].Bytes!=accepted.GetProperty("bytes").GetInt64())throw Error("RouteQualifiedImportChanged","/files/"+role,"Selected historical actual stage bytes differ from the immutable qualification.");}
        if(Text(transfer,"jobPlanHash")!=Text(selected,"actualJobPlanHash")||Text(transfer,"jobId")!=Text(selected,"actualJobId")||Text(transfer.GetProperty("mappedJson"),"sha256")!=roles["parentMappedJson"].Sha256||Text(transfer,"mappedObjectsReportRawSha256")!=roles["parentMappingReport"].Sha256||Text(transfer,"mappedFunctionReportRawSha256")!=roles["parentFunctionalReport"].Sha256)
            throw Error("RouteQualifiedImport","/handoff","Historical parent identity and handoff disagree.");
        var nativeContext=CanonicalJson.Parse(roles["parentMappedContext"].Content,32768);
        foreach(var (role,stage) in new[]{("parentSynthesisProcess","synthesisMap"),("parentCompileProcess","compileMapped"),("parentSimulateProcess","simulateMapped")})
        {
            var receipt=CanonicalJson.Parse(roles[role].Content,32768);CanonicalJson.VerifyIntegrity(receipt);
            if(Text(receipt,"stageId")!=stage||Text(receipt,"jobId")!=Text(selected,"actualJobId")||Text(receipt,"attemptId")!=Text(selected,"actualAttemptId")||Text(receipt,"jobPlanHash")!=Text(selected,"actualJobPlanHash")||Text(receipt,"originalGoalHash")!=GoalHash||Text(receipt,"processOutcome")!="ProcessCompleted"||receipt.GetProperty("nativeExitCode").GetInt32()!=0||!receipt.GetProperty("terminationConfirmed").GetBoolean()||!receipt.GetProperty("streamsCaptured").GetBoolean())throw Error("RouteQualifiedImport","/process","A genuine completed, terminated native parent process receipt is mandatory.");
        }
        var mapping=CanonicalJson.Parse(roles["parentMappingReport"].Content,131072);var function=CanonicalJson.Parse(roles["parentFunctionalReport"].Content,32768);
        if(!mapping.GetProperty("success").GetBoolean()||!function.GetProperty("success").GetBoolean()||Text(function,"originalGoalHash")!=GoalHash||Text(function,"contextHash")!=roles["parentMappedContext"].Sha256||Text(function,"traceHash")!=Text(selected,"fullTraceRawSha256")||function.GetProperty("risingRecords").GetInt32()!=277761||function.GetProperty("fallingHoldsChecked").GetInt32()!=277761||function.GetProperty("idleHoldsChecked").GetInt32()!=277761||function.GetProperty("mismatchingRecords").GetInt32()!=0||Text(nativeContext,"variant")!=variant)
            throw Error("RouteQualifiedImport","/functional","Complete actual mapped function and original context are required.");
        return new{kind="Qualified166Import",scope="SynthesisAndFullMappedExternalFunctionOnly",qualificationHash=MappingQualificationHash,handoffHash=MappingHandoffHash,variant,
            historicalJobId=Text(selected,"actualJobId"),historicalAttemptId=Text(selected,"actualAttemptId"),historicalJobPlanHash=Text(selected,"actualJobPlanHash"),historicalProductCoreHash=Text(qualification,"productCoreRawSha256"),
            original165QualificationHash=QualificationHash,original165HandoffHash=HandoffHash,sourceHash=SourceHash,modelHash=ModelHash,rtlHash=RtlHash,provenanceHash=ProvenanceHash,originalGoalHash=GoalHash,
            artifactBindings=bindings.Select(b=>new{role=b.Item1,logicalPath=roles[b.Item1].LogicalPath,originalProducerPath=b.Item2,sha256=roles[b.Item1].Sha256,bytes=roles[b.Item1].Bytes}).ToArray(),
            retainedTraceHash=Text(selected,"fullTraceRawSha256"),traceBytesNotRematerialized=true,actualScopeDoesNotIncludeRouteTimingOrProgramming=true};
    }
    private static void CheckRegistration(JsonElement registration)
    {
        Keys(registration,"identity","runtimeClosureHash","managedClosureHash","tools","resources");foreach(string name in new[]{"identity","runtimeClosureHash","managedClosureHash"})Digest(Text(registration,name));
        var ids=new HashSet<string>(StringComparer.Ordinal);int count=0;
        foreach(var tool in registration.GetProperty("tools").EnumerateArray())
        {
            if(++count>3)throw Error("RouteRegistration","/tools","Exactly three selected native tools are required.");Keys(tool,"id","logicalRoot","relativePath","version","sha256");
            if(!ids.Add(Text(tool,"id")))throw Error("RouteRegistration","/tools","Duplicate tool.");
            var expected=Text(tool,"id") switch
            {
                "nextpnr"=>("oss-cad-suite-20261101","libexec/nextpnr-ecp5","a2c6479977d64d312686d853a93941744fdbeacf","657f2dfe9f344db5e4625ded753a2b189a310b4989db720a514166e01ece4886"),
                "ecppack"=>("oss-cad-suite-20261101","libexec/ecppack","2026-11-01","891ca2c69d6d511d8fdfb17d8ff4bf84be28bfd99ce1c92fd0608a036b544b1c"),
                "opensta"=>("opensta-candidate-03","prefix/bin/sta","f2e10f1da1d6c790dabc9f8bd7cc6e4b78b6198e","bca1bf70a09baf76645ab47e2e16b0fb8626766dbf8ae883f08447232c48d560"),
                _=>throw Error("RouteRegistration","/tools","Unsupported route tool.")
            };
            if((Text(tool,"logicalRoot"),Text(tool,"relativePath"),Text(tool,"version"),Text(tool,"sha256"))!=expected)throw Error("RouteRegistration","/tools","Selected executable path, version, or actual raw executable hash differs.");
        }
        if(!ids.SetEquals(new[]{"nextpnr","opensta","ecppack"}))throw Error("RouteRegistration","/tools","Complete selected native tool set required.");
        ids.Clear();count=0;
        foreach(var resource in registration.GetProperty("resources").EnumerateArray())
        {
            if(++count>3)throw Error("RouteRegistration","/resources","Exactly three selected resources are required.");Keys(resource,"id","logicalRoot","relativePath","sha256","bytes");
            if(!ids.Add(Text(resource,"id"))||resource.GetProperty("bytes").GetInt64() is <1 or >134217728)throw Error("RouteRegistration","/resources","Duplicate or unbounded resource.");
            var expected=Text(resource,"id") switch
            {
                "pinDatabase"=>("oss-cad-suite-20261101","share/trellis/database/ECP5/LFE5U-45F/iodb.json",PinDatabaseHash),
                "timingDatabase"=>("oss-cad-suite-20261101","share/trellis/database/ECP5/timing/speed_6/cells.json",TimingDatabaseHash),
                "tclLibrary"=>("opensta-candidate-03","prefix/lib/tcl8.6","ec2f45dffacfc68e4569c3c88bdcd77e1268d562449c45439daa65c068d8afdf"),
                _=>throw Error("RouteRegistration","/resources","Unsupported route resource.")
            };
            if((Text(resource,"logicalRoot"),Text(resource,"relativePath"),Text(resource,"sha256"))!=expected)throw Error("RouteRegistration","/resources","Exact database or pinned OpenSTA closure identity differs.");
        }
        if(!ids.SetEquals(new[]{"pinDatabase","timingDatabase","tclLibrary"}))throw Error("RouteRegistration","/resources","Complete database and Tcl closure set required.");
    }
    public static (string Path,int Cap) Role(string role)=>role switch
    {
        "holdPolicy"=>("planning/hold-repair-policy.json",4096),"preparedFunctionQualification"=>("planning/prepared-function-qualification.json",131072),
        "mappingQualification"=>("planning/mapping-qualification.json",131072),"mappingHandoff"=>("planning/mapping-handoff.json",32768),
        "parentMappedJson"=>("inputs/mapped.json",4194304),"parentMappedVerilog"=>("parent/mapped.v",1048576),"parentStatistics"=>("parent/statistics.json",65536),"parentMappedContext"=>("parent/mapped-context.json",32768),
        "parentMappingReport"=>("planning/parent-mapping-report.json",131072),"parentFunctionalReport"=>("planning/parent-functional-report.json",32768),
        "parentSynthesisProcess"=>("parent/synthesisMap-process.json",32768),"parentCompileProcess"=>("parent/compileMapped-process.json",32768),"parentSimulateProcess"=>("parent/simulateMapped-process.json",32768),
        "ordinarySource" or "canonicalIr" or "physicalRtl" or "physicalProvenance" or "goal" or "policy" or "functionalProfile" or "parentQualification" or "parentHandoff" or "boardDeclaration" or "boardProfile" or "clockAssumptions" or "nativeToolProfile" or "requirements" or "observationRationale" or "logicalInventory" or "oracle" or "libraryManifest" or "libraryTimescaleContext"=>Ecp5PhysicalSynthesisPlan.Role(role),
        _=>throw Error("RouteMaterialRole","/files","Unknown route material role.")
    };
    private const string TimingScript="read_liberty timing/mapped.lib\nread_verilog timing/mapped.v\nlink_design top\nread_sdf timing/mapped.sdf\nread_sdc timing/mapped.sdc\nputs \"COVERAGE [check_setup -verbose]\"\nreport_annotated_delay -cell -net -from_in_ports -to_out_ports -constant_arcs -report_unannotated\nreport_annotated_check -setup -hold -report_unannotated\nsource timing/endpoint-queries.tcl\nputs \"DONE\"\n";

    private static void Object(JsonElement value){if(value.ValueKind!=JsonValueKind.Object)throw Error("RoutePlanShape","/","Expected a closed object.");}
    private static void Keys(JsonElement value,params string[] keys)
    {Object(value);var actual=value.EnumerateObject().Select(p=>p.Name).ToArray();if(actual.Length!=keys.Length||actual.Distinct(StringComparer.Ordinal).Count()!=actual.Length||!actual.ToHashSet(StringComparer.Ordinal).SetEquals(keys))throw Error("RoutePlanShape","/","Closed object fields differ.");}
    private static string Text(JsonElement value,string name)=>value.GetProperty(name).GetString()??throw Error("RoutePlanShape","/"+name,"Expected text.");
    private static void Digest(string value){if(value is null||value.Length!=64||value.Any(c=>c is not(>='0' and <='9')and not(>='a' and <='f')))throw Error("RoutePlanHash","/","Expected a lowercase SHA-256.");}
    private static void Name(string value){if(value is null||value.Length is <1 or >128||value.Any(c=>!(char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.')))throw Error("RoutePlanName","/","Expected a bounded ASCII identity.");}
    private static void PathCheck(string value){if(value is null||value.Length is <1 or >256||value.StartsWith('/')||value.Contains('\\')||value.Contains(':')||value.Split('/').Any(p=>p.Length==0||p is "." or "..")||value.Any(c=>!char.IsAsciiLetterOrDigit(c)&&c is not('/' or '-' or '_' or '.')))throw Error("RoutePlanPath","/","Expected an owned normalized relative path.");}
    private static void Bound(string value,int cap,string role){if(value is null||Utf8.GetByteCount(value)>cap)throw Error("RoutePlanBudget","/"+role,"Input exceeds its exact UTF-8 byte budget.");}
    private static Ecp5PhysicalRouteException Error(string code,string location,string message)=>new(code,location,message);
}
