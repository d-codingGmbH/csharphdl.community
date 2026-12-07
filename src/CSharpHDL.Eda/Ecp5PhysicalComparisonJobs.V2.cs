using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CSharpHDL.Protocol;
using static CSharpHDL.Eda.EdaJobFiles;

namespace CSharpHDL.Eda;

public sealed partial class Ecp5PhysicalComparisonJobs
{
    private static readonly UTF8Encoding ExecutionUtf8=new(false,true);
    public Ecp5PhysicalComparisonExperimentBinding? ExperimentBinding=>executionBinding;
    public string StoreConfigurationIdentity{get{_=RequireExecution();return store.ComparisonConfigurationIdentity;}}
    public Ecp5PhysicalComparisonJobs(Ecp5PhysicalRouteJobOptions options,Ecp5PhysicalComparisonExecutionIdentity execution)
    {
        ArgumentNullException.ThrowIfNull(options);Ecp5PhysicalComparison.ValidateExecutionIdentity(execution);this.options=options;
        var registration=options.Registration??throw Error("ComparisonRegistrationMissing");var common=registration.Comparison??throw Error("ComparisonRegistrationMissing");
        if(common.CampaignId!=execution.ExperimentId||registration.ComparisonLedgerRoot!=Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.Root)))throw Error("ComparisonExecutionRegistration");
        executionBinding=new(execution,registration.Identity,common.LedgerRootHash);_=Ecp5PhysicalComparison.ExecutionBindingIdentity(executionBinding);
        store=new(new(options.Root,options.OwnerId,options.PythonExecutable,options.PythonHash),new Ecp5ComparisonOwnedProfile(options,executionBinding));
    }
    private Ecp5PhysicalComparisonExperimentBinding RequireExecution(string? expected=null)
    {
        var binding=executionBinding??throw Error("ComparisonExecutionProfileRequired");
        if(expected is not null&&expected!=Ecp5PhysicalComparison.ExecutionBindingIdentity(binding))throw Error("ComparisonExecutionBinding");return binding;
    }
    public Ecp5PhysicalRouteTask Prepare(Ecp5PhysicalRouteInput input,string independentlyRetainedRequestHash,string idempotencyKey,string expectedExperimentBindingHash)
    {_=RequireExecution(expectedExperimentBindingHash);return PrepareCore(input,independentlyRetainedRequestHash,idempotencyKey);}
    public Ecp5PhysicalComparisonReservation ReserveCandidate(Ecp5PhysicalRouteTask task,string expectedExperimentBindingHash,CancellationToken token=default)
    {
        var binding=RequireExecution(expectedExperimentBindingHash);var reservation=new Ecp5PhysicalComparisonReservation(store.Reserve(task,token));
        try{_=store.WriteExecutionContext(reservation.Inner,binding);return reservation;}catch{reservation.Dispose();throw;}
    }
    public string ExecutionContext(Ecp5PhysicalComparisonReservation reservation)=>store.ReadExecutionContext(reservation.Inner,RequireExecution());
    internal void ValidateSourceExecutorBinding(Ecp5PhysicalComparisonReservation reservation,string actual)
    {
        if(executionBinding is null)return;
        if(actual!=executionBinding.Execution.ExpectedExecutorBindingHash)throw Error("ComparisonExecutionCaller");_=store.ReadExecutionContext(reservation.Inner,executionBinding);
    }
    public Ecp5PhysicalComparisonExecutionEvidence ReadExecutionEvidence(Ecp5PhysicalComparisonReservation reservation)
    {
        string context=ExecutionContext(reservation);string sidecar=Path.Combine(reservation.PreflightRoot,Ecp5PhysicalComparison.FunctionExperimentPath);
        if(!File.Exists(sidecar))return new(context,null,Array.Empty<string>());
        return new(context,ExecutionUtf8.GetString(Read(sidecar,65536)),ReadRoles(reservation));
    }
    private static IReadOnlyList<string> ReadRoles(Ecp5PhysicalComparisonReservation reservation)
        =>Array.AsReadOnly(ExecutionRoles.Select(role=>ExecutionUtf8.GetString(Read(Path.Combine(reservation.PreflightRoot,"role-receipts",role+".json"),131072))).ToArray());
    private static readonly string[] ExecutionRoles=["source-prepare","prefix-128","native-full","rtl-compile","rtl-simulate","prepared-export","prepared-compile","prepared-simulate","mapping-synthesis","mapping-compile","mapping-simulate"];
    private void VerifyActualProof(Ecp5PhysicalComparisonReservation reservation,Ecp5PhysicalComparisonSuccessProof proof,CancellationToken token)
    {
        string root=reservation.PreflightRoot;var mapping=CanonicalJson.Parse(proof.MappingJobResultJson,4194304);string id=mapping.GetProperty("status").GetProperty("jobId").GetString()!;
        if(!Guid.TryParseExact(id,"D",out _))throw Error("ComparisonExecutionMappingIdentity");
        string map=Path.Combine(root,"mapping-store/jobs",id,"work");
        var fields=new[]{("functional/package.json",proof.FunctionalPackageJson),("functional/prefix.json",proof.PrefixResultJson),("functional/native.json",proof.NativeResultJson),
            ("functional/native-comparison.json",proof.NativeComparisonJson),("functional/rtl-comparison.json",proof.RtlComparisonJson),("prepared-function/result.json",proof.PreparedFunctionResultJson),
            ("mapping-result.json",proof.MappingJobResultJson),(Path.GetRelativePath(root,Path.Combine(map,"reports/mapping.json")),proof.MappingReportJson),
            (Path.GetRelativePath(root,Path.Combine(map,"reports/mapped-functional.json")),proof.MappingFunctionalReportJson),("current-function-proof.json",proof.ControllerReceiptJson)};
        foreach(var (path,raw) in fields){token.ThrowIfCancellationRequested();if(!Read(Path.Combine(root,path),4194304).AsSpan().SequenceEqual(ExecutionUtf8.GetBytes(raw)))throw Error("ComparisonExecutionActualProofChanged");}
        bool relocation=Ecp5PhysicalComparison.UsesMappedRelocation(RequireExecution().Execution.Profile);
        if(!relocation)
        {if(proof.MappedRelocation is not null||proof.MappedSynthesisProcessJson is not null)throw Error("ComparisonRelocationProfile");return;}
        var supplied=proof.MappedRelocation??throw Error("ComparisonRelocationProfile");
        var registration=options.Registration??throw Error("ComparisonRegistrationMissing");
        if(supplied.CurrentOssRoot!=registration.RegisteredOssRoot)throw Error("ComparisonRelocationCurrentRoot");
        string parent=reservation.Inner.Task.Input.Sidecars.Single(f=>f.Role=="parentMappedJson").Content;
        if(supplied.ParentMappedJson!=parent||!Read(Path.Combine(map,"build/mapped.json"),4194304).AsSpan().SequenceEqual(ExecutionUtf8.GetBytes(supplied.FreshMappedJson))||
            proof.MappedSynthesisProcessJson is null||!Read(Path.Combine(map,"reports/synthesisMap-process.json"),32768).AsSpan().SequenceEqual(ExecutionUtf8.GetBytes(proof.MappedSynthesisProcessJson)))throw Error("ComparisonExecutionActualProofChanged");
        _=Ecp5PhysicalComparison.RelocationProof(supplied);
        foreach(var library in supplied.Libraries)
        {token.ThrowIfCancellationRequested();if(!Read(Ecp5JobRegistration.Join(registration.RegisteredOssRoot,"share/yosys/"+library.RelativePath),131072).AsSpan().SequenceEqual(ExecutionUtf8.GetBytes(library.CurrentContent)))throw Error("ComparisonRelocationLibraryChanged");}
    }
    public Ecp5PhysicalComparisonExecutionEvidence CaptureExecutionEvidence(Ecp5PhysicalComparisonReservation reservation,Ecp5PhysicalComparisonSuccessProof proof,CancellationToken token=default)
    {
        var binding=RequireExecution();proof=Ecp5PhysicalComparison.SnapshotProof(proof);CheckReservation(reservation,true);VerifyActualProof(reservation,proof,token);
        string context=ExecutionContext(reservation);var roles=ReadRoles(reservation);var receipt=CanonicalJson.Parse(proof.ControllerReceiptJson,131072);
        var task=reservation.Inner.Task;var p=task.Plan.Data;string variant=p.GetProperty("variant").GetString()!;int seed=int.Parse(p.GetProperty("seed").GetString()!,CultureInfo.InvariantCulture);
        var sidecar=CanonicalJson.Seal(CanonicalJson.Parse(JsonSerializer.Serialize(new{schema=Ecp5PhysicalComparison.FunctionExperimentVersion,
            profileHash=Ecp5PhysicalComparison.ExecutionProfile(binding.Execution.Profile).Identity,experimentBindingHash=Ecp5PhysicalComparison.ExecutionBindingIdentity(binding),
            reservationContextRawHash=Ecp5PhysicalTimingWire.HashText(context),candidateId=reservation.CandidateId,variant,seed,jobId=reservation.JobId,attemptId=reservation.AttemptId,jobPlanHash=reservation.JobPlanHash,
            currentExecutionId=receipt.GetProperty("executionId").GetString(),functionalPackageRawHash=Ecp5PhysicalTimingWire.HashText(proof.FunctionalPackageJson),controllerReceiptRawHash=Ecp5PhysicalTimingWire.HashText(proof.ControllerReceiptJson),
            roles=ExecutionRoles.Select((role,i)=>new{stageId=role,rawSha256=Ecp5PhysicalTimingWire.HashText(roles[i])})},Json)));
        if(Ecp5PhysicalComparison.UsesMappedRelocation(binding.Execution.Profile))
        {
            var node=JsonNode.Parse(sidecar.GetRawText())!.AsObject();node.Remove("recordIntegrity");
            node["schema"]=Ecp5PhysicalComparison.FunctionExperimentRelocationVersion;
            node["mappedRelocationProofHash"]=Ecp5PhysicalComparison.RelocationProof(proof.MappedRelocation!).Identity;
            sidecar=CanonicalJson.Seal(CanonicalJson.Parse(node.ToJsonString()));
        }
        string text=CanonicalJson.Canonical(sidecar);var evidence=new Ecp5PhysicalComparisonExecutionEvidence(context,text,roles);
        Ecp5PhysicalComparison.CheckFunctionExperiment(proof,evidence,binding,reservation.CandidateId,variant,seed,reservation.JobId.ToString("D"),reservation.AttemptId.ToString("D"),reservation.JobPlanHash);
        string path=Path.Combine(reservation.PreflightRoot,Ecp5PhysicalComparison.FunctionExperimentPath);RejectLinks(path);if(File.Exists(path)||Directory.Exists(path))throw Error("ComparisonExecutionEvidenceExists");
        Atomic(path,ExecutionUtf8.GetBytes(text),65536);CheckReservation(reservation,true);return evidence;
    }
    private void VerifyCurrentExecutionEvidence(Ecp5PhysicalComparisonReservation reservation,Ecp5PhysicalComparisonSuccessProof proof,Ecp5PhysicalComparisonExecutionEvidence evidence,CancellationToken token)
    {
        var actual=ReadExecutionEvidence(reservation);VerifyActualProof(reservation,proof,token);
        if(actual.ReservationContextJson!=evidence.ReservationContextJson||actual.CurrentFunctionSidecarJson!=evidence.CurrentFunctionSidecarJson||!actual.OriginalRoleReceiptJson.SequenceEqual(evidence.OriginalRoleReceiptJson))throw Error("ComparisonExecutionActualEvidenceChanged");
        var p=reservation.Inner.Task.Plan.Data;Ecp5PhysicalComparison.CheckFunctionExperiment(proof,actual,RequireExecution(),reservation.CandidateId,p.GetProperty("variant").GetString()!,int.Parse(p.GetProperty("seed").GetString()!,CultureInfo.InvariantCulture),
            reservation.JobId.ToString("D"),reservation.AttemptId.ToString("D"),reservation.JobPlanHash);
    }
    public string PreflightIdentity(Ecp5PhysicalComparisonSuccessProof proof,Ecp5PhysicalComparisonExecutionEvidence evidence)
        =>CanonicalJson.Hash(CanonicalJson.Parse(JsonSerializer.Serialize(new{schema="chdl.eda.ecp5-comparison-preflight-input.v2",experimentBindingHash=Ecp5PhysicalComparison.ExecutionBindingIdentity(RequireExecution()),proof,evidence},Json),16777216));
    private EdaDocument ExecutionPreflightReport(EdaDocument original,Ecp5PhysicalComparisonSuccessProof proof,Ecp5PhysicalComparisonExecutionEvidence evidence)
        =>new(CanonicalJson.Seal(CanonicalJson.Parse(JsonSerializer.Serialize(new{schema="chdl.eda.ecp5-comparison-pre-route-proof.v2",experimentBindingHash=Ecp5PhysicalComparison.ExecutionBindingIdentity(RequireExecution()),
            originalProof=original.Data,executionEvidenceHash=PreflightIdentity(proof,evidence),routeExecutionClaimed=false,routeMetricsClaimed=false,programmingAuthority=false},Json))));
    public Task<Ecp5PhysicalRouteStatus> StartReservedAsync(Ecp5PhysicalComparisonReservation reservation,Ecp5PhysicalRouteTask currentTask,
        Ecp5PhysicalComparisonSuccessProof proof,Ecp5PhysicalComparisonExecutionEvidence executionEvidence,string independentlyRetainedProofHash,CancellationToken token=default)
    {_=RequireExecution();return StartReservedCore(reservation,currentTask,proof,independentlyRetainedProofHash,Ecp5PhysicalComparison.SnapshotEvidence(executionEvidence),token);}
    public EdaDocument AuthorizeFinalist(Ecp5PhysicalComparisonInputV2 input,string independentlyRetainedInputHash,CancellationToken token=default)
    {
        var binding=RequireExecution();if(binding.Execution.Profile==Ecp5PhysicalComparisonExecutionProfile.AgentPilot512MiBV48)throw Error("AgentPilotFinalistUnsupported");
        if(Ecp5PhysicalComparison.ExecutionBindingIdentity(input.ExperimentBinding)!=Ecp5PhysicalComparison.ExecutionBindingIdentity(binding))throw Error("ComparisonExecutionBinding");
        if(input.ExpectedStoreConfigurationHash!=store.ComparisonConfigurationIdentity)throw Error("ComparisonExecutionStore");
        if(input.FinalRepeat is not null)throw Error("ComparisonPrematureFinalRepeat");Ecp5PhysicalComparisonResult? result=null;
        _=store.AuthorizeComparison(terminals=>
        {
            token.ThrowIfCancellationRequested();result=Ecp5PhysicalComparison.Compare(input,independentlyRetainedInputHash,token);
            if(result.Code!="FinalRepeatRequired"||!result.Complete||result.FinalistQualified)throw Error("ComparisonNoEligibleFinalist");
            foreach(var wrapped in input.Candidates)
            {
                var candidate=wrapped.Candidate;var raw=CanonicalJson.Parse(candidate.JobResultJson,4194304);var status=raw.GetProperty("status");
                var actual=terminals.SingleOrDefault(t=>t.Status.JobId==status.GetProperty("jobId").GetGuid())??throw Error("ComparisonForeignTerminal");
                if(CanonicalJson.Canonical(status)!=CanonicalJson.Canonical(CanonicalJson.Parse(JsonSerializer.Serialize(Project(actual.Status),Json)))||
                    CanonicalJson.Canonical(raw.GetProperty("stages"))!=CanonicalJson.Canonical(CanonicalJson.Parse(JsonSerializer.Serialize(actual.Stages,Json)))||
                    CanonicalJson.Canonical(raw.GetProperty("artifacts"))!=CanonicalJson.Canonical(CanonicalJson.Parse(JsonSerializer.Serialize(actual.Artifacts,Json))))throw Error("ComparisonTerminalMismatch");
            }
            var selected=result.Document.Data.GetProperty("selected");return new(result.Document.Identity,independentlyRetainedInputHash,selected.GetProperty("candidateId").GetString()!,selected.GetProperty("variant").GetString()!,selected.GetProperty("seed").GetInt32(),selected.GetProperty("configurationHash").GetString()!,result.Document.Data.GetRawText());
        });return result!.Document;
    }
}
