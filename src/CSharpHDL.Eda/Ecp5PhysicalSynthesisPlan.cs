using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Protocol;
using CSharpHDL.Verilog.Physical;

namespace CSharpHDL.Eda;

/// <summary>Passive, separately versioned admission of the actual the physical synthesis reference.
/// No filesystem, installation, process, device or physical-success operation is performed.</summary>
public static class Ecp5PhysicalSynthesisPlan
{
    public const string Version="chdl.eda.ecp5-physical-synthesis-plan.v1";
    public const string RequestVersion="chdl.eda.ecp5-physical-synthesis-request.v1";
    public const string ContextVersion="chdl.eda.ecp5-physical-synthesis-plan-context.v1";
    public const string Scope="FullReferenceSynthesisAndMappedFunction";
    public const int MaxPlanBytes=16777216;
    public const long MaxCaseBytes=67108864;
    public const long MaxGlobalBytes=536870912;
    public const string OriginalSourcePath="specs/eda/m13/reference/CounterUart.cs";
    public const string SourceHash="697bfa2f7c3940da0744899556fd952473a8dc269f58af3708b480950b1bbb6b";
    public const string ModelHash="1f030f7c1d4b6da80455b749d7752dcf9d2f4c4618391def92eb0975e6a842a2";
    public const string RtlHash="5ce286cd8d6828030533d3af701d77ea981cf559311ff4328ff2c389433f158a";
    public const string ProvenanceHash="801a54ec2c26ba04719804a572915f93cca3daad36434ed60f1c02cf48a5c050";
    public const string GoalHash="e25d1f8936e988333f725d910a0d91a94c288b2a6c3ed2795e6fa8b71c0086f1";
    public const string PolicyHash="682cda8fe16d1f6682447da5566ed56c69ff0e0ac9978aaa9e93302a81a840a8";
    public const string QualificationHash="ece48a136c6503eb7d14bf911019f33e66561db388be793d4c3349726aa0887e";
    public const string HandoffHash="1ab7d39e52de86a666e29682ae9b56c7d463907b590aa6bf428b44d6f929c59c";
    private static readonly UTF8Encoding Utf8=new(false,true);
    private static readonly JsonSerializerOptions Json=new(){PropertyNamingPolicy=JsonNamingPolicy.CamelCase,WriteIndented=true};

    public static string HashText(string content)=>Convert.ToHexString(SHA256.HashData(Utf8.GetBytes(content))).ToLowerInvariant();
    public static string CreateRequest(string ownerId,string candidateId,string variant,string seed,
        Ecp5PhysicalRegistrationDescriptor registration,string? parentCandidateId=null)
        =>JsonSerializer.Serialize(new{schema=RequestVersion,ownerId,candidateId,parentCandidateId,variant,seed,registration},Json);

    public static Ecp5PhysicalSynthesisDocument Generate(Ecp5PhysicalSynthesisInput input,string retainedRequestHash,CancellationToken cancellationToken=default)
    {
        try{return GenerateCore(input,retainedRequestHash,cancellationToken);}
        catch(Ecp5PhysicalSynthesisException){throw;}
        catch(OperationCanceledException){throw;}
        catch(Exception error)when(error is JsonException or ProtocolContractException or InvalidIrException or InvalidOperationException or
            ArgumentException or KeyNotFoundException or FormatException or OverflowException or NullReferenceException)
        {throw Error("PhysicalPlanShape","/","Malformed or unsupported full-reference planning data.");}
    }
    public static Ecp5PhysicalSynthesisDocument ParseForInputs(string json,Ecp5PhysicalSynthesisInput input,string retainedRequestHash,CancellationToken cancellationToken=default)
    {
        try
        {
            var value=CanonicalJson.Parse(json,MaxPlanBytes);Object(value);
            var integrity=value.GetProperty("recordIntegrity");Keys(integrity,"algorithm","payloadHash");
            if(Text(integrity,"algorithm")!="sha256")throw Error("PhysicalPlanIntegrity","/recordIntegrity","Unsupported integrity algorithm.");
            Digest(Text(integrity,"payloadHash"));CanonicalJson.VerifyIntegrity(value);
            var regenerated=Generate(input,retainedRequestHash,cancellationToken);
            if(CanonicalJson.Canonical(value)!=CanonicalJson.Canonical(regenerated.Data))throw Error("PhysicalPlanMismatch","/","Candidate differs from the exact current-input full-reference plan.");
            return regenerated;
        }
        catch(Ecp5PhysicalSynthesisException){throw;}
        catch(OperationCanceledException){throw;}
        catch(Exception error)when(error is JsonException or ProtocolContractException or InvalidOperationException or KeyNotFoundException or ArgumentException or FormatException or NullReferenceException)
        {throw Error("PhysicalPlanShape","/","Malformed or unsupported full-reference planning document.");}
    }

    private static Ecp5PhysicalSynthesisDocument GenerateCore(Ecp5PhysicalSynthesisInput input,string retained,CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(input);token.ThrowIfCancellationRequested();Digest(retained);Bound(input.RequestJson,65536,"request");
        if(HashText(input.RequestJson)!=retained)throw Error("PhysicalRequestChanged","/request","Independently retained request bytes differ.");
        var r=CanonicalJson.Parse(input.RequestJson,65536);Keys(r,"schema","ownerId","candidateId","parentCandidateId","variant","seed","registration");
        if(Text(r,"schema")!=RequestVersion)throw Error("PhysicalRequestProfile","/schema","This is not the full-reference synthesis request family.");
        Name(Text(r,"ownerId"));Name(Text(r,"candidateId"));if(r.GetProperty("parentCandidateId").ValueKind!=JsonValueKind.Null)Name(Text(r,"parentCandidateId"));
        string variant=Text(r,"variant"),seed=Text(r,"seed");if(variant is not("A" or "B")||seed is not("1" or "2"))throw Error("PhysicalVariant","/variant","Only frozen A/B and later-routing seeds1/2 are supported.");
        var registration=r.GetProperty("registration");CheckRegistration(registration);
        // Caller-owned containers are consumed once; all subsequent work uses these snapshots.
        var sources=new Dictionary<string,IrSourceFile>(StringComparer.Ordinal);
        foreach(var pair in input.CurrentSources){if(sources.Count>=4||pair.Value is null||!sources.TryAdd(pair.Key,pair.Value))throw Error("PhysicalSources","/sources","Invalid current source catalog.");}
        var rawHashes=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var pair in input.RawSourceHashes){if(rawHashes.Count>=4||!rawHashes.TryAdd(pair.Key,pair.Value))throw Error("PhysicalSources","/sources","Invalid raw source catalog.");Digest(pair.Value);}
        var files=new List<Ecp5PhysicalMaterial>();var roles=new Dictionary<string,Ecp5PhysicalMaterial>(StringComparer.Ordinal);var paths=new HashSet<string>(StringComparer.OrdinalIgnoreCase);long materialBytes=0;
        void Add(string role,string path,string content,int cap)
        {
            token.ThrowIfCancellationRequested();PathCheck(path);Bound(content,cap,role);long bytes=Utf8.GetByteCount(content);
            if(files.Count>=32||!paths.Add(path)||files.Any(f=>path.StartsWith(f.LogicalPath+"/",StringComparison.OrdinalIgnoreCase)||f.LogicalPath.StartsWith(path+"/",StringComparison.OrdinalIgnoreCase)))
                throw Error("PhysicalMaterialPath","/files","Material paths collide or exceed the bounded inventory.");
            var file=new Ecp5PhysicalMaterial(role,path,content,HashText(content),bytes);
            if(!roles.TryAdd(role,file))throw Error("PhysicalMaterialRole","/files","Duplicate material role.");
            materialBytes=checked(materialBytes+bytes);if(materialBytes>MaxCaseBytes)throw Error("PhysicalMaterialBudget","/files","Material bytes exceed case work.");files.Add(file);
        }
        foreach(var sidecar in input.Sidecars)
        {
            if(sidecar is null)throw Error("PhysicalMaterialRole","/files","Null sidecar.");
            var spec=Role(sidecar.Role);if(sidecar.LogicalPath!=spec.Path)throw Error("PhysicalMaterialRole","/files","Sidecar role has a foreign logical path.");
            Add(sidecar.Role,sidecar.LogicalPath,sidecar.Content,spec.Cap);
        }
        string[] required=["ordinarySource","canonicalIr","physicalRtl","physicalProvenance","goal","policy","functionalProfile","parentQualification","parentHandoff","boardDeclaration","boardProfile","clockAssumptions","nativeToolProfile","requirements","observationRationale","logicalInventory","oracle","libraryManifest","libraryTimescaleContext"];
        if(!required.ToHashSet(StringComparer.Ordinal).SetEquals(roles.Keys))throw Error("PhysicalMaterialRole","/files","Every original source/goal/profile/library sidecar is required exactly once.");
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
        foreach(var pair in expected)if(roles[pair.Key].Sha256!=pair.Value)throw Error("PhysicalOriginalInputChanged","/files/"+pair.Key,"Exact accepted original reference input or library context differs.");
        if(sources.Count!=1||rawHashes.Count!=1||!sources.TryGetValue(OriginalSourcePath,out var source)||!rawHashes.TryGetValue(OriginalSourcePath,out var rawHash)||rawHash!=SourceHash||
            source.Path!=OriginalSourcePath||source.Hash!=HashText(roles["ordinarySource"].Content)||source.Utf16Length!=roles["ordinarySource"].Content.Length)
            throw Error("PhysicalSources","/sources","Current exact ordinary-source bytes/catalog differ.");
        if(IrVerifier.Verify(input.CurrentModel,sources,token,new IrVerificationLimits(4096,10000,128)).Count!=0)throw Error("PhysicalModel","/model","Full current-source IR verification failed.");
        string canonical=CanonicalIr.Serialize(input.CurrentModel,token);Bound(canonical,4194304,"canonicalIr");
        if(canonical!=roles["canonicalIr"].Content||HashText(canonical)!=ModelHash)throw Error("PhysicalModel","/model","Actual canonical model differs from the accepted current-source model.");
        var export=PhysicalVerilogExporter.Export(input.CurrentModel,sources,rawHashes,"chdl-ecp5-two-state-rtl-v1",token);
        if(!export.Success||export.Verilog is null||export.Provenance is null||export.Verilog!=roles["physicalRtl"].Content||export.VerilogSha256!=RtlHash||
            JsonSerializer.Serialize(export.Provenance,Json)!=roles["physicalProvenance"].Content)
            throw Error("PhysicalExport","/export","Actual pure physical export/provenance is not byte-identical to the qualified source-bound export.");
        CheckGoal(roles);
        string synthesis="read_verilog inputs/reference.v\nhierarchy -check -top chdl_reference\nsynth_ecp5 -top chdl_reference"+(variant=="B"?" -noccu2":"")+"\ncheck -assert\nwrite_json build/mapped.json\nwrite_verilog -norename -noattr build/mapped.v\ntee -o build/statistics.json stat -json\n";
        Add("request","planning/request.json",input.RequestJson,65536);Add("synthesisScript","scripts/synthesis.ys",synthesis,4096);
        var rootContext=files.Where(f=>f.LogicalPath.StartsWith("planning/",StringComparison.Ordinal)||f.Role is "ordinarySource" or "canonicalIr" or "physicalProvenance").Select(f=>f.LogicalPath).Order(StringComparer.Ordinal).ToArray();
        object Parent(string path,string? producer)=>new{logicalPath=path,producerStage=producer};
        object Stage(string id,string execution,string? tool,string[] argv,string[] depends,object[] parents,string[] outputs,int milliseconds)=>new
        {id,executionKind=execution,toolId=tool,arguments=argv,dependsOn=depends,artifactInputs=parents,rootContextInputs=rootContext,expectedOutputs=outputs,stdoutPath="logs/"+id+".stdout.txt",stderrPath="logs/"+id+".stderr.txt",limits=Limits(milliseconds),requirementsHash=roles["requirements"].Sha256,goalHash=GoalHash};
        var stages=new object[]
        {
            Stage("synthesisMap","GuardedProcess","yosys",["-Q","-T","-s","scripts/synthesis.ys"],[],[Parent("inputs/reference.v",null),Parent("scripts/synthesis.ys",null)],["build/mapped.json","build/mapped.v","build/statistics.json","reports/synthesisMap-process.json"],60000),
            Stage("inspect","PureCore",null,[],["synthesisMap"],[Parent("build/mapped.json","synthesisMap"),Parent("build/mapped.v","synthesisMap"),Parent("build/statistics.json","synthesisMap"),Parent("reports/synthesisMap-process.json","synthesisMap")],["reports/mapping.json","scripts/mapped-bench.v","scripts/primitive-models.v","planning/mapped-context.json"],30000),
            Stage("compileMapped","GuardedProcess","iverilog",["-B","resource:icarus-library","-g2001","-gno-xtypes","-gstrict-expr-width","-gno-specify","-gno-std-include","-gno-relative-include","-Wall","-t","vvp","-s","chdl_m13_mapped_bench","-o","build/mapped.vvp","scripts/primitive-models.v","scripts/mapped-bench.v"],["inspect"],[Parent("build/mapped.v","synthesisMap"),Parent("scripts/primitive-models.v","inspect"),Parent("scripts/mapped-bench.v","inspect"),Parent("reports/mapping.json","inspect"),Parent("planning/mapped-context.json","inspect")],["build/mapped.vvp","reports/compileMapped-process.json"],30000),
            Stage("simulateMapped","GuardedProcess","vvp",["-M-","-N","-M","resource:icarus-library","build/mapped.vvp"],["compileMapped"],[Parent("build/mapped.vvp","compileMapped"),Parent("planning/mapped-context.json","inspect")],["build/mapped-trace.bin","reports/simulateMapped-process.json"],60000),
            Stage("verify","PureCore",null,[],["simulateMapped"],[Parent("build/mapped-trace.bin","simulateMapped"),Parent("build/mapped.json","synthesisMap"),Parent("build/mapped.v","synthesisMap"),Parent("build/statistics.json","synthesisMap"),Parent("reports/mapping.json","inspect"),Parent("planning/mapped-context.json","inspect")],["reports/mapped-functional.json"],30000)
        };
        var context=new
        {
            schema=ContextVersion,variant,seed,seedUse="RetainedForLaterPlaceRouteNotYosysArgument",sourceHash=SourceHash,modelHash=ModelHash,rtlHash=RtlHash,provenanceHash=ProvenanceHash,
            goalRawHash=GoalHash,policyRawHash=PolicyHash,parentQualificationHash=QualificationHash,parentHandoffHash=HandoffHash,
            boardDeclarationHash=roles["boardDeclaration"].Sha256,boardProfileRawHash=roles["boardProfile"].Sha256,boardProfileHash="11f6c4854e2c55f297411d9f593fc660a348b18f7a0bbc3c1f5b81dd1b50f9d3",
            requirementsRawHash=roles["requirements"].Sha256,observationRationaleHash=roles["observationRationale"].Sha256,clockAssumptionsHash=roles["clockAssumptions"].Sha256,nativeToolProfileHash=roles["nativeToolProfile"].Sha256,
            pinDatabaseHash="1035ba65087d49d84351898398a4c621a1b098e38486229cd698db6c4ccd0977",timingDatabaseHash="adb7b2617eb3d3d214752b042e29caef504de70ea290221a4498d89a596bd3d1",
            libraryManifestHash=roles["libraryManifest"].Sha256,libraryTimescaleContextHash=roles["libraryTimescaleContext"].Sha256,registrationHash=Text(registration,"identity"),
            toolBindingsHash=CanonicalJson.Hash(registration.GetProperty("tools")),resourceBindingsHash=CanonicalJson.Hash(registration.GetProperty("resources"))
        };
        var payload=new
        {
            schema=Version,profile="m13-ecp5-synthesis-mapped-function-v1",physicalSourceProfile="chdl-ecp5-two-state-rtl-v1",scope=Scope,ownerId=Text(r,"ownerId"),candidateId=Text(r,"candidateId"),parentCandidateId=r.GetProperty("parentCandidateId"),requestHash=retained,variant,seed,
            planningOutcome="PreparedPassiveSynthesisMapping",context,registration,limits=Limits(60000),stages,
            files=files.Select(f=>new{role=f.Role,logicalPath=f.LogicalPath,sha256=f.Sha256,bytes=f.Bytes}).ToArray(),materializedBytes=materialBytes,
            runtimeTransactions=new[]{new{beforeStage="inspect",operation="BindSynthesisProducerContext",outputPath="planning/mapped-context.json",parentArtifacts=new[]{"build/mapped.json","build/mapped.v","build/statistics.json"},producer="inspect",identity="Plan+Job+Attempt+NativeProcessReceipt+OriginalContext+ExactRawStageBytes"}},
            successfulScope="ScopedSynthesisAndMappedFunctionPassed",fullGoalQualified=false,qualified=false,actualTimingPassed=(bool?)null,packAllowed=false,programmingAuthority=false,
            actualToolLaunches=0,installerLaunches=0,programmerLaunches=0,remainingMandatoryGates=new[]{"PlaceRoute","CompleteOriginalSetupHold","Bitstream","PhysicalConditions","ExplicitAcceptance"}
        };
        var value=CanonicalJson.Parse(JsonSerializer.Serialize(payload,Json),MaxPlanBytes);
        // This family has its own explicit wire bound; the legacy seal helper keeps its 1MiB cap.
        var sealedValue=CanonicalJson.Parse("{"+string.Join(',',value.EnumerateObject().Select(p=>CanonicalJson.Quote(p.Name)+":"+CanonicalJson.Canonical(p.Value)))+
            ",\"recordIntegrity\":{\"algorithm\":\"sha256\",\"payloadHash\":\""+CanonicalJson.Hash(value)+"\"}}",MaxPlanBytes);
        var result=new Ecp5PhysicalSynthesisDocument(sealedValue,files);
        if(result.WireBytes>MaxPlanBytes||result.PlanAndMaterialBytes>MaxCaseBytes)throw Error("PhysicalPlanBudget","/","Wire plus all material copies exceed the declared plan/case budget.");
        return result;
    }

    private static object Limits(int milliseconds)=>new{maxToolMilliseconds=milliseconds,maxTerminateMilliseconds=5000,stageWallMilliseconds=60000,stageWorkCutoffMilliseconds=50000,stageDrainReserveMilliseconds=5000,stageFinalizationReserveMilliseconds=5000,stageDeadlineMode="CooperativeSampledIncludingSourceAdmissionAndFinalization",maxToolStdoutBytes=4194304,maxToolStderrBytes=1048576,maxProcessRssBytes=2147483648L,storageBytes=MaxCaseBytes,scratchBytes=16777216,jobWallMilliseconds=240000,processes=8,maxArtifacts=128,maxQueryItems=64,parallelJobs=1,globalStoreBytes=MaxGlobalBytes,licenseSlots=0};
    private static void CheckGoal(IReadOnlyDictionary<string,Ecp5PhysicalMaterial> roles)
    {
        var goal=CanonicalJson.Parse(roles["goal"].Content,65536);var clock=goal.GetProperty("rootClock");var constraints=goal.GetProperty("constraints");var resources=goal.GetProperty("resourceAcceptance");
        if(Text(clock,"periodPs")!="40000"||Text(clock,"setupUncertaintyPs")!="600"||Text(clock,"holdUncertaintyPs")!="600"||constraints.GetProperty("exceptions").GetArrayLength()!=0||constraints.GetProperty("generatedClocks").GetArrayLength()!=0||
            resources.GetProperty("LUT4Maximum").GetInt32()!=512||resources.GetProperty("flipFlopMaximum").GetInt32()!=128||resources.GetProperty("CCU2CMaximum").GetInt32()!=64||resources.GetProperty("blockRamMaximum").GetInt32()!=0||resources.GetProperty("dspMaximum").GetInt32()!=0||resources.GetProperty("pllMaximum").GetInt32()!=0)
            throw Error("PhysicalGoal","/goal","Complete original clock/constraints/resources differ.");
        var ports=goal.GetProperty("interface").EnumerateArray().ToArray();
        if(ports.Length!=3||!ports.Select(p=>Text(p,"name")).SequenceEqual(new[]{"clk","led","uart_tx"})||ports.Any(p=>p.GetProperty("width").GetInt32()!=1))throw Error("PhysicalGoal","/interface","Complete original reference interface differs.");
    }
    private static void CheckRegistration(JsonElement registration)
    {
        Keys(registration,"identity","runtimeClosureHash","managedClosureHash","tools","resources");foreach(string field in new[]{"identity","runtimeClosureHash","managedClosureHash"})Digest(Text(registration,field));
        var ids=new HashSet<string>(StringComparer.Ordinal);int count=0;
        foreach(var tool in registration.GetProperty("tools").EnumerateArray())
        {
            if(++count>3)throw Error("PhysicalRegistration","/tools","Unexpected native tool set.");Keys(tool,"id","logicalRoot","relativePath","version","sha256");
            if(!ids.Add(Text(tool,"id")))throw Error("PhysicalRegistration","/tools","Duplicate tool.");Name(Text(tool,"logicalRoot"));PathCheck(Text(tool,"relativePath"));Digest(Text(tool,"sha256"));Bound(Text(tool,"version"),256,"toolVersion");
            var expected=Text(tool,"id") switch
            {
                "yosys"=>("oss-cad-suite-20261101","libexec/yosys","63eecf3dd","2943ccfd0499639a70ff04c89867793eb653fa0a190b8142418a4b4e51bc8c6d"),
                "iverilog"=>("icarus-13.0","bin/iverilog","13.0","a6f6455e79950c70363425360c57f5ef29a3f4888696c7f32744cd8e48144185"),
                "vvp"=>("icarus-13.0","bin/vvp","13.0","d6a883627dda230b3bf0c344643685b46e3d087809f17938ccfd4fd4e8c69547"),
                _=>throw Error("PhysicalRegistration","/tools","Unexpected native tool.")
            };
            if((Text(tool,"logicalRoot"),Text(tool,"relativePath"),Text(tool,"version"),Text(tool,"sha256"))!=expected)
                throw Error("PhysicalRegistration","/tools","Selected native tool profile, version or raw executable hash differs.");
        }
        if(!ids.SetEquals(new[]{"yosys","iverilog","vvp"}))throw Error("PhysicalRegistration","/tools","All three actual selected native tools are required.");
        ids.Clear();count=0;
        foreach(var resource in registration.GetProperty("resources").EnumerateArray())
        {
            if(++count>16)throw Error("PhysicalRegistration","/resources","Resource count exceeds profile.");Keys(resource,"id","logicalRoot","relativePath","sha256","bytes");
            if(!ids.Add(Text(resource,"id")))throw Error("PhysicalRegistration","/resources","Duplicate resource.");Name(Text(resource,"logicalRoot"));PathCheck(Text(resource,"relativePath"));Digest(Text(resource,"sha256"));
            if(resource.GetProperty("bytes").GetInt64() is <1 or >134217728)throw Error("PhysicalRegistration","/resources","Invalid bounded resource bytes.");
            string id=Text(resource,"id");
            if(id=="icarus-library")
            {
                if(Text(resource,"logicalRoot")!="icarus-13.0"||Text(resource,"relativePath")!="lib/ivl")throw Error("PhysicalRegistration","/resources","Selected Icarus closure location differs.");
            }
            else
            {
                const string prefix="primitive-";
                var manifest=CanonicalJson.Parse(Ecp5PhysicalSynthesisVerification.LibraryManifestJson).GetProperty("files");
                string name=id.StartsWith(prefix,StringComparison.Ordinal)?id[prefix.Length..]:"";
                if(!manifest.TryGetProperty(name,out var expected)||Text(resource,"sha256")!=expected.GetString()||
                    Text(resource,"logicalRoot")!="oss-cad-suite-20261101"||Text(resource,"relativePath")!="share/yosys/ecp5/"+name)
                    throw Error("PhysicalRegistration","/resources","Exact primitive raw bytes or library location differ.");
            }
        }
        if(!ids.SetEquals(new[]{"icarus-library","primitive-cells_sim.v","primitive-common_sim.vh","primitive-ccu2c_sim.vh","primitive-cells_ff.vh","primitive-cells_io.vh"}))throw Error("PhysicalRegistration","/resources","Exact five primitive sources and pinned Icarus closure are required.");
    }
    public static (string Path,int Cap) Role(string role)=>role switch
    {
        "ordinarySource"=>("inputs/CounterUart.cs",1048576),"canonicalIr"=>("inputs/model.xml",4194304),"physicalRtl"=>("inputs/reference.v",8388608),"physicalProvenance"=>("inputs/provenance.json",8388608),
        "goal"=>("planning/goal.json",65536),"policy"=>("planning/policy.json",65536),"functionalProfile"=>("planning/functional-profile.json",32768),"parentQualification"=>("planning/source-qualification.json",131072),"parentHandoff"=>("planning/source-handoff.json",32768),
        "boardDeclaration"=>("planning/board-declaration.json",32768),"boardProfile"=>("planning/board-profile.json",32768),"clockAssumptions"=>("planning/clock-assumptions.json",16384),"nativeToolProfile"=>("planning/native-tool-profile.json",32768),
        "requirements"=>("planning/requirements.json",32768),"observationRationale"=>("planning/observation-rationale.json",32768),"logicalInventory"=>("planning/logical-inventory.json",32768),"oracle"=>("planning/oracle.json",524288),
        "libraryManifest"=>("planning/library-manifest.json",32768),"libraryTimescaleContext"=>("planning/library-timescale-context.json",32768),_=>throw Error("PhysicalMaterialRole","/files","Unknown material role.")
    };
    private static void Object(JsonElement value){if(value.ValueKind!=JsonValueKind.Object)throw Error("PhysicalPlanShape","/","Expected a closed object.");}
    private static void Keys(JsonElement value,params string[] keys)
    {Object(value);var actual=value.EnumerateObject().Select(p=>p.Name).ToArray();if(actual.Length!=keys.Length||actual.Distinct(StringComparer.Ordinal).Count()!=actual.Length||!actual.ToHashSet(StringComparer.Ordinal).SetEquals(keys))throw Error("PhysicalPlanShape","/","Closed object fields differ.");}
    private static string Text(JsonElement value,string name)=>value.GetProperty(name).GetString()??throw Error("PhysicalPlanShape","/"+name,"Expected text.");
    private static void Digest(string value){if(value is null||value.Length!=64||value.Any(c=>c is not(>='0' and <='9')and not(>='a' and <='f')))throw Error("PhysicalPlanHash","/","Expected a lowercase SHA-256.");}
    private static void Name(string value){if(value is null||value.Length is <1 or >128||value.Any(c=>!(char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.')))throw Error("PhysicalPlanName","/","Expected a bounded ASCII identity.");}
    private static void PathCheck(string value){if(value is null||value.Length is <1 or >256||value.StartsWith('/')||value.Contains('\\')||value.Contains(':')||value.Split('/').Any(p=>p.Length==0||p is "." or "..")||value.Any(c=>!char.IsAsciiLetterOrDigit(c)&&c is not('/' or '-' or '_' or '.')))throw Error("PhysicalPlanPath","/","Expected an owned normalized relative path.");}
    private static void Bound(string value,int cap,string role){if(value is null||Utf8.GetByteCount(value)>cap)throw Error("PhysicalPlanBudget","/"+role,"Input exceeds its exact UTF-8 byte budget.");}
    private static Ecp5PhysicalSynthesisException Error(string code,string location,string message)=>new(code,location,message);
}
