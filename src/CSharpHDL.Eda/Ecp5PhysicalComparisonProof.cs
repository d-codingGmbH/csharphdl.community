using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Nodes;
using CSharpHDL.Protocol;

namespace CSharpHDL.Eda;

public sealed record Ecp5PhysicalComparisonSuccessProof(string FunctionalPackageJson,string PrefixResultJson,string NativeResultJson,
    string NativeComparisonJson,string RtlComparisonJson,string PreparedFunctionResultJson,string MappingJobResultJson,
    string MappingReportJson,string MappingFunctionalReportJson,string ControllerReceiptJson,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] Ecp5PhysicalMappedRelocationInput? MappedRelocation=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? MappedSynthesisProcessJson=null);

public static partial class Ecp5PhysicalComparison
{
    public const string CurrentFunctionProofVersion="chdl.eda.ecp5-current-candidate-function-proof.v1";
    public const string CurrentFunctionRelocationProofVersion="chdl.eda.ecp5-current-candidate-function-proof.v2";
    private const string SourceHash="697bfa2f7c3940da0744899556fd952473a8dc269f58af3708b480950b1bbb6b";
    private const string IrHash="1f030f7c1d4b6da80455b749d7752dcf9d2f4c4618391def92eb0975e6a842a2";
    private const string RtlHash="5ce286cd8d6828030533d3af701d77ea981cf559311ff4328ff2c389433f158a";
    private const string ExternalHash="b243647cebd9237756ecf0b5ce0fafada7be25cd3c5ff67c4a9563af177ec1c2";
    private const string FullHash="a39a5c89687a933840b7d333b97ac45ff5e840bb423abd9087bcab811acb8346";
    private static readonly string[] CurrentProcessRoles=["source-prepare","prefix-128","native-full","rtl-compile","rtl-simulate","prepared-export","prepared-compile","prepared-simulate","mapping-synthesis","mapping-compile","mapping-simulate"];
    public static EdaDocument ValidatePreflight(Ecp5PhysicalComparisonSuccessProof proof,string candidateId,string variant,int seed,
        string routeJobId,string routeAttemptId,string routePlanHash,string parentMappingReportJson,CancellationToken token=default)
    {
        try
        {
            token.ThrowIfCancellationRequested();GuidValue(routeJobId);GuidValue(routeAttemptId);Hash(routePlanHash);
            if(proof is not null)Require(proof.MappedRelocation is null&&proof.MappedSynthesisProcessJson is null,"ComparisonRelocationProfile","/execution/profile");
            // This record supplies immutable proof fields only. It contains no
            // route result, invented route process or positive route metric.
            var c=new Ecp5PhysicalComparisonCandidate(candidateId,variant,seed,new string('0',64),parentMappingReportJson,"","",null,null,null,"",proof);
            ValidateCandidate(c);_=MappedResources(parentMappingReportJson,variant);
            var checkedProof=CheckCurrentFunctionProof(c,routeJobId,routeAttemptId,routePlanHash);token.ThrowIfCancellationRequested();
            return Seal(new{schema="chdl.eda.ecp5-comparison-pre-route-proof.v1",candidateId,variant,seed,routeJobId,routeAttemptId,routeJobPlanHash=routePlanHash,
                code="Passed",currentFunctionProof=checkedProof.Report,routeExecutionClaimed=false,routeMetricsClaimed=false,programmingAuthority=false,toolLaunches=0});
        }
        catch(Ecp5PhysicalComparisonException){throw;}catch(OperationCanceledException){throw;}
        catch(Exception e)when(Shape(e)){throw Error("ComparisonShape","/currentFunctionProof","Complete current pre-route evidence required.");}
    }
    public static EdaDocument ValidatePreflight(Ecp5PhysicalComparisonSuccessProof proof,string candidateId,string variant,int seed,
        string routeJobId,string routeAttemptId,string routePlanHash,string parentMappingReportJson,
        Ecp5PhysicalComparisonExecutionIdentity execution,CancellationToken token=default)
    {
        try
        {
            token.ThrowIfCancellationRequested();ValidateExecutionIdentity(execution);
            Require(UsesMappedRelocation(execution.Profile),"ComparisonRelocationProfile","/execution/profile");
            GuidValue(routeJobId);GuidValue(routeAttemptId);Hash(routePlanHash);
            var c=new Ecp5PhysicalComparisonCandidate(candidateId,variant,seed,new string('0',64),parentMappingReportJson,"","",null,null,null,"",SnapshotProof(proof));
            ValidateCandidate(c);_=MappedResources(parentMappingReportJson,variant);
            var checkedProof=CheckCurrentFunctionProof(c,routeJobId,routeAttemptId,routePlanHash,true);token.ThrowIfCancellationRequested();
            return Seal(new{schema="chdl.eda.ecp5-comparison-pre-route-proof.v3",candidateId,variant,seed,routeJobId,routeAttemptId,routeJobPlanHash=routePlanHash,
                profileHash=ExecutionProfile(execution.Profile).Identity,code="Passed",currentFunctionProof=checkedProof.Report,
                routeExecutionClaimed=false,routeMetricsClaimed=false,programmingAuthority=false,toolLaunches=0});
        }
        catch(Ecp5PhysicalComparisonException){throw;}catch(OperationCanceledException){throw;}
        catch(Exception e)when(Shape(e)){throw Error("ComparisonShape","/currentFunctionProof","Complete current profile4 pre-route evidence required.");}
    }
    internal static Ecp5PhysicalComparisonSuccessProof SnapshotProof(Ecp5PhysicalComparisonSuccessProof proof)
    {
        try{return proof.MappedRelocation is null?proof:proof with{MappedRelocation=Ecp5PhysicalMappedRelocation.Snapshot(proof.MappedRelocation)};}
        catch(Ecp5PhysicalMappedRelocationException e){throw Error("ComparisonRelocation."+e.Code,"/currentFunctionProof/relocation",e.Message);}
    }
    internal static EdaDocument RelocationProof(Ecp5PhysicalMappedRelocationInput input)
    {
        try{return Ecp5PhysicalMappedRelocation.Verify(input);}
        catch(Ecp5PhysicalMappedRelocationException e){throw Error("ComparisonRelocation."+e.Code,"/currentFunctionProof/relocation",e.Message);}
    }
    private static (JsonElement Report,string[] Ids) CheckCurrentFunctionProof(Ecp5PhysicalComparisonCandidate c,string routeJobId,string routeAttemptId,string routePlan,bool allowRelocation=false)
    {
        Require(c.SuccessProof is not null,"ComparisonMissingCurrentFunction","/currentFunctionProof");var p=c.SuccessProof;
        Require(allowRelocation?p.MappedRelocation is not null:p.MappedRelocation is null&&p.MappedSynthesisProcessJson is null,
            "ComparisonRelocationProfile","/currentFunctionProof/relocation");
        if(allowRelocation)Require(p.MappedSynthesisProcessJson is not null,"ComparisonRelocationProducer","/currentFunctionProof/producer");
        EdaDocument? relocation=allowRelocation?RelocationProof(p.MappedRelocation!):null;
        var raws=new SortedDictionary<string,string>(StringComparer.Ordinal){["functionalPackage"]=p.FunctionalPackageJson,["prefixResult"]=p.PrefixResultJson,["nativeResult"]=p.NativeResultJson,["nativeComparison"]=p.NativeComparisonJson,["rtlComparison"]=p.RtlComparisonJson,["preparedFunctionResult"]=p.PreparedFunctionResultJson,["mappingJobResult"]=p.MappingJobResultJson,["mappingReport"]=p.MappingReportJson,["mappingFunctionalReport"]=p.MappingFunctionalReportJson};
        if(allowRelocation)raws.Add("mappingSynthesisProcess",p.MappedSynthesisProcessJson!);
        var receipt=CanonicalJson.Parse(p.ControllerReceiptJson,131072);
        string[] receiptFields=["schema","candidateId","variant","seed","executionId","routeJobId","routeAttemptId","routeJobPlanHash","expectedParentMappedJsonHash","freshMappedJsonHash","expectedPreparedMappedJsonHash","preparedMappedJsonHash","reports","processes"];
        Keys(receipt,allowRelocation?receiptFields.Append("mappedRelocationProofHash").ToArray():receiptFields);
        Require(Text(receipt,"schema")== (allowRelocation?CurrentFunctionRelocationProofVersion:CurrentFunctionProofVersion)&&Text(receipt,"candidateId")==c.CandidateId&&Text(receipt,"variant")==c.Variant&&receipt.GetProperty("seed").GetInt32()==c.Seed&&Text(receipt,"routeJobId")==routeJobId&&Text(receipt,"routeAttemptId")==routeAttemptId&&Text(receipt,"routeJobPlanHash")==routePlan,"ComparisonCurrentFunctionIdentity","/currentFunctionProof/receipt");
        if(relocation is not null)Require(Text(receipt,"mappedRelocationProofHash")==relocation.Identity,"ComparisonRelocationBinding","/currentFunctionProof/relocation");
        string execution=Text(receipt,"executionId");GuidValue(execution);var reports=receipt.GetProperty("reports");Keys(reports,raws.Keys.ToArray());
        foreach(var raw in raws)Require(Ecp5PhysicalTimingWire.HashText(raw.Value)==Text(reports,raw.Key),"ComparisonStaleFunctionProof","/currentFunctionProof/reports/"+raw.Key);
        var processes=receipt.GetProperty("processes");Require(processes.ValueKind==JsonValueKind.Array&&processes.GetArrayLength()==CurrentProcessRoles.Length&&processes.EnumerateArray().Select(s=>Text(s,"stageId")).SequenceEqual(CurrentProcessRoles),"ComparisonCurrentProcess","/currentFunctionProof/processes");
        var processHashes=new HashSet<string>(StringComparer.Ordinal);
        foreach(var process in processes.EnumerateArray())
        {
            Keys(process,"stageId","processReceiptHash","processOutcome","exitCode","terminationConfirmed","actuallyStarted");string hash=Text(process,"processReceiptHash");Hash(hash);
            Require(processHashes.Add(hash)&&Text(process,"processOutcome")=="ProcessCompleted"&&process.GetProperty("exitCode").GetInt32()==0&&process.GetProperty("terminationConfirmed").GetBoolean()&&process.GetProperty("actuallyStarted").GetBoolean(),"ComparisonCurrentProcess","/currentFunctionProof/processes/"+Text(process,"stageId"));
        }
        var package=CanonicalJson.Parse(p.FunctionalPackageJson,65536);
        Require(Text(package,"schema")=="chdl-m13-actual-reference-package-v1"&&Text(package,"role")=="baseline"&&package.GetProperty("matchesOriginalGoal").GetBoolean(),"ComparisonCurrentSource","/currentFunctionProof/package");
        CheckSourceIdentity(package);string caseIdentity=Text(package,"caseIdentity");Hash(caseIdentity);
        var prefix=CanonicalJson.Parse(p.PrefixResultJson,1048576);ValidatePrefix(prefix);
        Require(Text(prefix,"goalRawSha256")==GoalHash&&Text(prefix,"modelContentHash")==IrHash,"ComparisonCurrentSource","/currentFunctionProof/prefix");
        var native=CanonicalJson.Parse(p.NativeResultJson,1048576);
        Require(native.GetProperty("success").GetBoolean()&&Text(native,"caseIdentity")==caseIdentity&&Text(native,"goalRawSha256")==GoalHash&&Text(native,"sourceRawSha256")==SourceHash&&Text(native,"modelContentHash")==IrHash&&native.GetProperty("matchesOriginalGoal").GetBoolean()&&native.GetProperty("risingRecords").GetInt32()==277761&&native.GetProperty("fallingHoldsChecked").GetInt32()==277761&&native.GetProperty("startupChecked").GetBoolean(),"ComparisonCurrentNative","/currentFunctionProof/native");
        var stream=native.GetProperty("streamResult");Require(stream.GetProperty("isSuccessful").GetBoolean()&&stream.GetProperty("halfTransitionsCompleted").GetInt32()==555522&&stream.GetProperty("risingEdgesCompleted").GetInt32()==277761&&Text(stream,"sourceMode")=="CurrentCatalogVerified","ComparisonCurrentNative","/currentFunctionProof/native/stream");
        var nativeCompare=CheckComparison(p.NativeComparisonJson,caseIdentity);var rtlCompare=CheckComparison(p.RtlComparisonJson,caseIdentity);
        Require(Text(nativeCompare,"compactTraceRawSha256")==Text(native,"traceRawSha256")&&Text(nativeCompare,"compactTraceRawSha256")==Text(rtlCompare,"compactTraceRawSha256"),"ComparisonCurrentFunctionMismatch","/currentFunctionProof/nativeRtlParity");
        var parent=CanonicalJson.Parse(c.ParentMappingReportJson,1048576).GetProperty("context");string expectedMapped=Text(parent,"mappedJsonHash");
        string freshMapped=relocation is null?expectedMapped:Text(relocation.Data,"freshMappedJsonHash");
        if(relocation is not null)Require(Text(relocation.Data,"parentMappedJsonHash")==expectedMapped,"ComparisonRelocationBinding","/currentFunctionProof/relocation/parent");
        string expectedPrepared=c.MetricInput is null?Text(receipt,"expectedPreparedMappedJsonHash"):Text(CanonicalJson.Parse(c.MetricInput.Preparation.ContextJson,65536),"preparedMappedJsonHash");Hash(expectedPrepared);
        Require(Text(receipt,"expectedParentMappedJsonHash")==expectedMapped&&Text(receipt,"freshMappedJsonHash")==freshMapped&&Text(receipt,"expectedPreparedMappedJsonHash")==expectedPrepared&&Text(receipt,"preparedMappedJsonHash")==expectedPrepared,"ComparisonCurrentMappedEquivalence","/currentFunctionProof/equivalence");
        var held=CanonicalJson.Parse(p.PreparedFunctionResultJson,1048576);CanonicalJson.VerifyIntegrity(held);
        Require(held.GetProperty("success").GetBoolean()&&Text(held,"variant")==c.Variant&&Text(held,"effectivePolicyRawHash")==Ecp5PhysicalManagedStages.HoldPolicyRawHash&&Text(held,"parentMappedJsonHash")==expectedMapped&&Text(held,"preparedMappedJsonHash")==expectedPrepared&&Text(held,"canonicalExternalSha256")==ExternalHash&&held.GetProperty("risingRecords").GetInt32()==277761&&held.GetProperty("fallingHolds").GetInt32()==277761&&held.GetProperty("mismatchingRecords").GetInt32()==0,"ComparisonCurrentPreparedFunction","/currentFunctionProof/prepared");
        var heldProcesses=held.GetProperty("processes");Require(heldProcesses.GetArrayLength()==3&&heldProcesses.EnumerateArray().Select(v=>Text(v,"stageId")).SequenceEqual(new[]{"export","compile","simulate"}),"ComparisonCurrentPreparedFunction","/currentFunctionProof/prepared/processes");
        foreach(var process in heldProcesses.EnumerateArray())
        {
            Require(Text(process,"processOutcome")=="ProcessCompleted"&&process.GetProperty("nativeExitCode").GetInt32()==0&&process.GetProperty("terminationConfirmed").GetBoolean(),"ComparisonCurrentPreparedFunction","/currentFunctionProof/prepared/process");
            foreach(string key in new[]{"jobId","attemptId","jobPlanHash"})Require(Text(process,key)==Text(held,key),"ComparisonCurrentPreparedFunction","/currentFunctionProof/prepared/process/"+key);
        }
        var mapping=CanonicalJson.Parse(p.MappingJobResultJson,4*1024*1024);var ms=mapping.GetProperty("status");
        Require(Text(mapping,"schema")=="chdl-m13-mapping-actual-job-v1"&&mapping.GetProperty("freshJobExecuted").GetBoolean()&&mapping.GetProperty("nativePayloadsExecutedInThisInvocation").GetInt32()==3&&Text(mapping,"variant")==c.Variant&&Text(mapping,"goalHash")==GoalHash&&Text(ms,"lifecycle")=="Completed"&&Text(ms,"processOutcome")=="ProcessCompleted"&&Text(ms,"verificationOutcome")=="ScopedSynthesisAndMappedFunctionPassed"&&ms.GetProperty("completedStages").GetInt32()==5&&ms.GetProperty("exitCode").GetInt32()==0,"ComparisonCurrentMapping","/currentFunctionProof/mapping");
        Require(mapping.GetProperty("stages").EnumerateArray().Select(s=>Text(s,"stageId")).SequenceEqual(new[]{"synthesisMap","inspect","compileMapped","simulateMapped","verify"}),"ComparisonCurrentMapping","/currentFunctionProof/mapping/stages");
        var mapReport=CanonicalJson.Parse(p.MappingReportJson,1048576);var mapContext=mapReport.GetProperty("context");
        Require(mapReport.GetProperty("success").GetBoolean()&&Text(mapReport,"status")=="MappingObjectsVerified"&&Text(mapContext,"variant")==c.Variant&&Text(mapContext,"sourceHash")==SourceHash&&Text(mapContext,"modelHash")==IrHash&&Text(mapContext,"rtlHash")==RtlHash&&Text(mapContext,"goalRawHash")==GoalHash&&Text(mapContext,"mappedJsonHash")==freshMapped,"ComparisonCurrentMapping","/currentFunctionProof/mapping/report");
        foreach(string key in new[]{"jobId","attemptId","jobPlanHash"})Require(Text(ms,key)==Text(mapContext,key),"ComparisonCurrentMapping","/currentFunctionProof/mapping/"+key);
        var parentReport=CanonicalJson.Parse(c.ParentMappingReportJson,1048576);Require(CanonicalJson.Canonical(mapReport.GetProperty("cellCounts"))==CanonicalJson.Canonical(parentReport.GetProperty("cellCounts"))&&CanonicalJson.Canonical(mapReport.GetProperty("resourceMetrics"))==CanonicalJson.Canonical(parentReport.GetProperty("resourceMetrics")),"ComparisonCurrentMappedEquivalence","/currentFunctionProof/mapping/resources");
        var artifacts=mapping.GetProperty("artifacts").EnumerateArray().ToArray();
        foreach(var (logical,hash) in new[]{("build/mapped.json",freshMapped),("reports/mapping.json",Ecp5PhysicalTimingWire.HashText(p.MappingReportJson)),("reports/mapped-functional.json",Ecp5PhysicalTimingWire.HashText(p.MappingFunctionalReportJson))})
            Require(artifacts.Count(a=>Text(a,"logicalPath")==logical&&Text(a,"sha256")==hash)==1,"ComparisonCurrentMapping","/currentFunctionProof/mapping/artifacts/"+logical);
        if(allowRelocation)CheckRelocationProducer(p,mapping,mapContext,freshMapped);
        var function=CanonicalJson.Parse(p.MappingFunctionalReportJson,1048576);
        Require(function.GetProperty("success").GetBoolean()&&Text(function,"status")=="MappedFunctionalVerified"&&Text(function,"mappingIdentity")==Text(mapReport,"mappingIdentity")&&Text(function,"originalGoalHash")==GoalHash&&Text(function,"canonicalHash")==ExternalHash&&function.GetProperty("risingRecords").GetInt32()==277761&&function.GetProperty("fallingHoldsChecked").GetInt32()==277761&&function.GetProperty("selectedSamples").GetInt32()==3869,"ComparisonCurrentMapping","/currentFunctionProof/mapping/function");
        string[] ids=["function-execution:"+execution,"job:"+Text(ms,"jobId"),"attempt:"+Text(ms,"attemptId"),"job:"+Text(held,"jobId"),"attempt:"+Text(held,"attemptId")];
        GuidValue(Text(ms,"jobId"));GuidValue(Text(ms,"attemptId"));GuidValue(Text(held,"jobId"));GuidValue(Text(held,"attemptId"));
        var report=CanonicalJson.Parse(JsonSerializer.Serialize(new{schema=CurrentFunctionProofVersion,executionId=execution,controllerReceiptHash=Ecp5PhysicalTimingWire.HashText(p.ControllerReceiptJson),reportHashes=reports,
            currentSource=SourceHash,currentIr=IrHash,currentRtl=RtlHash,goalRawHash=GoalHash,prefixRises=128,fullRises=277761,fullFallHolds=277761,selectedSamples=3869,
            expectedMappedJsonHash=expectedMapped,freshMappedJsonHash=Text(mapContext,"mappedJsonHash"),preparedMappedJsonHash=expectedPrepared,
            currentMappingJobId=Text(ms,"jobId"),currentMappingAttemptId=Text(ms,"attemptId"),currentMappingJobPlanHash=Text(ms,"jobPlanHash"),currentPreparedJobId=Text(held,"jobId"),
            oldParentNotRelabeledAsFreshProducer=true,callerAuthenticatedProcessReceipts=true,processRoles=CurrentProcessRoles,physicalQualification=false},Json));
        if(relocation is not null)
        {
            var node=JsonNode.Parse(report.GetRawText())!.AsObject();node["schema"]=CurrentFunctionRelocationProofVersion;
            node["mappedRelocation"]=JsonNode.Parse(relocation.Data.GetRawText());node["freshNativeMappingProducerVerified"]=true;
            report=CanonicalJson.Parse(node.ToJsonString(),1048576);
        }
        return(report,ids);
    }
    internal static void CheckRelocationProducer(Ecp5PhysicalComparisonSuccessProof proof,JsonElement mapping,JsonElement context,string freshMapped)
    {
        try
        {
        Require(proof.MappedSynthesisProcessJson is not null,"ComparisonRelocationProducer","/currentFunctionProof/producer");
        var producer=CanonicalJson.Parse(proof.MappedSynthesisProcessJson!,32768);CheckExecutionIntegrity(producer);
        Require(Text(producer,"schema")=="chdl.eda.ecp5-physical-process.v1"&&Text(producer,"originalGoalHash")==GoalHash&&Text(producer,"stageId")=="synthesisMap"&&
            Text(producer,"processOutcome")=="ProcessCompleted"&&producer.GetProperty("nativeExitCode").GetInt32()==0&&
            Text(producer,"startEvidence")=="ConfirmedByGuardianWorkerBranch"&&Text(producer,"guardianCode")=="Exited"&&producer.GetProperty("guardianExit").GetInt32()==0&&
            producer.GetProperty("terminationConfirmed").GetBoolean()&&producer.GetProperty("streamsCaptured").GetBoolean(),"ComparisonRelocationProducer","/currentFunctionProof/producer");
        foreach(string key in new[]{"jobId","attemptId","jobPlanHash"})Require(Text(producer,key)==Text(context,key),"ComparisonRelocationProducer","/currentFunctionProof/producer/"+key);
        var artifacts=mapping.GetProperty("artifacts").EnumerateArray().ToArray();string producerHash=Ecp5PhysicalTimingWire.HashText(proof.MappedSynthesisProcessJson!);
        Require(Text(context,"synthesisReceiptHash")==producerHash&&Text(context,"mappedJsonHash")==freshMapped&&
            artifacts.Count(a=>Text(a,"logicalPath")=="reports/synthesisMap-process.json"&&Text(a,"sha256")==producerHash)==1&&
            artifacts.Count(a=>Text(a,"logicalPath")=="build/mapped.json"&&Text(a,"sha256")==freshMapped)==1,
            "ComparisonRelocationProducer","/currentFunctionProof/producer/artifacts");
        }
        catch(Ecp5PhysicalComparisonException){throw;}
        catch(Exception e)when(Shape(e)){throw Error("ComparisonRelocationProducer","/currentFunctionProof/producer","Complete confirmed fresh synthesis producer required.");}
    }
    internal static void ValidatePrefix(JsonElement prefix)
    {
        Require(Text(prefix,"schema")=="chdl-m13-actual-prefix-parity-v1"&&prefix.GetProperty("success").GetBoolean()&&prefix.GetProperty("risingEdges").GetInt32()==128&&prefix.GetProperty("halfTransitions").GetInt32()==256&&prefix.GetProperty("allStorageCells").GetInt32()==8&&prefix.GetProperty("comparedFrames").GetInt32()==2053,"ComparisonCurrentPrefix","/currentFunctionProof/prefix");
        var stream=prefix.GetProperty("streamResult");Require(stream.GetProperty("isSuccessful").GetBoolean()&&stream.GetProperty("risingEdgesCompleted").GetInt32()==128&&stream.GetProperty("halfTransitionsCompleted").GetInt32()==256&&Text(stream,"sourceMode")=="CurrentCatalogVerified","ComparisonCurrentPrefix","/currentFunctionProof/prefix/stream");
    }
    private static void CheckSourceIdentity(JsonElement value)
        =>Require(Text(value,"goalRawSha256")==GoalHash&&Text(value,"sourceRawSha256")==SourceHash&&Text(value,"modelContentHash")==IrHash&&Text(value,"rtlRawSha256")==RtlHash,"ComparisonCurrentSource","/currentFunctionProof/source");
    private static JsonElement CheckComparison(string raw,string caseIdentity)
    {
        var value=CanonicalJson.Parse(raw,1048576);Require(value.GetProperty("success").GetBoolean()&&value.GetProperty("originalGoalPass").GetBoolean()&&value.GetProperty("protocolComplete").GetBoolean()&&value.GetProperty("startupChecked").GetBoolean()&&value.GetProperty("risingRecords").GetInt32()==277761&&value.GetProperty("fallingHoldsChecked").GetInt32()==277761&&value.GetProperty("samples").GetProperty("compared").GetInt32()==3869&&Text(value.GetProperty("externalStream"),"sha256")==ExternalHash&&Text(value.GetProperty("fullStream"),"sha256")==FullHash,"ComparisonCurrentFunctionMismatch","/currentFunctionProof/comparison");
        var identities=value.GetProperty("identities");CheckSourceIdentity(identities);Require(Text(identities,"caseIdentity")==caseIdentity,"ComparisonCurrentFunctionMismatch","/currentFunctionProof/comparison/identity");return value;
    }
}
