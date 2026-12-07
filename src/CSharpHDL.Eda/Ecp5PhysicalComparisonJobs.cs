using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using CSharpHDL.Protocol;
using static CSharpHDL.Eda.EdaJobFiles;

namespace CSharpHDL.Eda;

public sealed class Ecp5PhysicalComparisonReservation:IDisposable
{
    internal readonly Ecp5OwnedJobStore<Ecp5PhysicalRouteTask>.Reservation Inner;
    internal Ecp5PhysicalComparisonReservation(Ecp5OwnedJobStore<Ecp5PhysicalRouteTask>.Reservation value)=>Inner=value;
    public Guid JobId=>Inner.JobId;public Guid AttemptId=>Inner.AttemptId;public string JobPlanHash=>Inner.JobPlanHash;public string CandidateId=>Inner.CandidateId;
    public string JobRoot=>Inner.JobRoot;public string PreflightRoot=>Inner.PreflightRoot;public string ControllerRoot=>Inner.ControllerRoot;
    public string WorkRoot=>Path.Combine(JobRoot,"work");public string ScratchRoot=>Path.Combine(JobRoot,"scratch");
    public long CandidateElapsedMilliseconds=>Inner.CandidateClock.ElapsedMilliseconds;
    public int CandidateWallMilliseconds=>Inner.CandidateWallMilliseconds;
    public bool AdmissionAccepted=>Inner.AdmissionRejection is null;
    public Ecp5PhysicalRouteStatus? AdmissionFailureStatus=>Inner.AdmissionRejection is{ } value?Ecp5PhysicalComparisonJobs.Project(value):null;
    public void Dispose()=>Inner.Dispose();
}
public sealed record Ecp5PhysicalComparisonTerminal(Ecp5PhysicalRouteStatus Status,IReadOnlyList<Ecp5StageStatus> Stages,
    IReadOnlyList<EdaJobArtifact> Artifacts,IReadOnlyList<Ecp5PhysicalComparisonStageMeasurement> StageMeasurements,string? PreflightSnapshotHash,string SnapshotHash);

/// <summary>Explicit fixed4+once-finalist family. A live controller reserves before all fresh functional work.
/// Content-addressed archives retain raw evidence; cleanup never refunds an admission.</summary>
public sealed partial class Ecp5PhysicalComparisonJobs
{
    private readonly Ecp5PhysicalRouteJobOptions options;
    private readonly Ecp5OwnedJobStore<Ecp5PhysicalRouteTask> store;
    private readonly Ecp5PhysicalComparisonExperimentBinding? executionBinding;
    public event Action<Ecp5StageEvent>? StageCompleted{add=>store.StageCompleted+=value;remove=>store.StageCompleted-=value;}
    public Ecp5PhysicalComparisonJobs(Ecp5PhysicalRouteJobOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);this.options=options;
        var registration=options.Registration??throw Error("ComparisonRegistrationMissing");
        if(registration.Comparison is null||registration.ComparisonLedgerRoot!=Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.Root)))throw Error("ComparisonLedgerRoot");
        store=new(new(options.Root,options.OwnerId,options.PythonExecutable,options.PythonHash),new Ecp5ComparisonOwnedProfile(options));
    }
    public Ecp5PhysicalRouteTask Prepare(Ecp5PhysicalRouteInput input,string independentlyRetainedRequestHash,string idempotencyKey)
    {
        if(executionBinding is not null)throw Error("ComparisonExecutionProfileRequired");
        return PrepareCore(input,independentlyRetainedRequestHash,idempotencyKey);
    }
    private Ecp5PhysicalRouteTask PrepareCore(Ecp5PhysicalRouteInput input,string independentlyRetainedRequestHash,string idempotencyKey)
    {
        if(idempotencyKey is null||idempotencyKey.Length is <1 or >128||idempotencyKey.Any(char.IsControl))throw Error("TaskIdentity");
        var copy=input with{CurrentSources=new ReadOnlyDictionary<string,CSharpHDL.Model.IrSourceFile>(input.CurrentSources.ToDictionary(p=>p.Key,p=>p.Value,StringComparer.Ordinal)),
            RawSourceHashes=new ReadOnlyDictionary<string,string>(input.RawSourceHashes.ToDictionary(p=>p.Key,p=>p.Value,StringComparer.Ordinal)),Sidecars=Array.AsReadOnly(input.Sidecars.ToArray())};
        var plan=Ecp5PhysicalRoutePlan.Generate(copy,independentlyRetainedRequestHash);
        if(plan.Schema!=Ecp5PhysicalRoutePlan.ComparisonVersion||plan.Data.GetProperty("ownerId").GetString()!=options.OwnerId)throw Error("ComparisonPlanRequired");
        Ecp5ComparisonOwnedProfile.Check(plan.Data,options,executionBinding);return new(copy,independentlyRetainedRequestHash,plan,idempotencyKey);
    }
    public Ecp5PhysicalComparisonReservation ReserveCandidate(Ecp5PhysicalRouteTask task,CancellationToken token=default)
    {if(executionBinding is not null)throw Error("ComparisonExecutionProfileRequired");return new(store.Reserve(task,token));}
    public void CheckReservation(Ecp5PhysicalComparisonReservation reservation,bool requireSessionsEnded=false)
    {store.CheckReservation(reservation.Inner,requireSessionsEnded);if(executionBinding is not null)store.ReadExecutionContext(reservation.Inner,executionBinding);}
    public Ecp5PhysicalRouteStatus FailPreflight(Ecp5PhysicalComparisonReservation reservation,Ecp5PhysicalPreflightFailure phase)=>Project(store.FailReservation(reservation.Inner,phase));
    public static string PreflightIdentity(Ecp5PhysicalComparisonSuccessProof proof)
        =>CanonicalJson.Hash(CanonicalJson.Parse(JsonSerializer.Serialize(new{schema="chdl.eda.ecp5-comparison-preflight-input.v1",rawProofHash=Ecp5PhysicalRoutePlan.HashText(JsonSerializer.Serialize(proof,Json))})));
    public async Task<Ecp5PhysicalRouteStatus> StartReservedAsync(Ecp5PhysicalComparisonReservation reservation,Ecp5PhysicalRouteTask currentTask,
        Ecp5PhysicalComparisonSuccessProof proof,string independentlyRetainedProofHash,CancellationToken token=default)
    {
        if(executionBinding is not null)throw Error("ComparisonExecutionProfileRequired");
        return await StartReservedCore(reservation,currentTask,proof,independentlyRetainedProofHash,null,token);
    }
    private async Task<Ecp5PhysicalRouteStatus> StartReservedCore(Ecp5PhysicalComparisonReservation reservation,Ecp5PhysicalRouteTask currentTask,
        Ecp5PhysicalComparisonSuccessProof proof,string independentlyRetainedProofHash,Ecp5PhysicalComparisonExecutionEvidence? executionEvidence,CancellationToken token)
    {
        var routeClock=Stopwatch.StartNew();using var routeDeadline=CancellationTokenSource.CreateLinkedTokenSource(token);routeDeadline.CancelAfter(290000);token=routeDeadline.Token;
        try
        {
            CheckReservation(reservation,true);
            if(executionEvidence is null?PreflightIdentity(proof)!=independentlyRetainedProofHash:PreflightIdentity(proof,executionEvidence)!=independentlyRetainedProofHash)throw Error("ComparisonPreflightChanged");
            var p=currentTask.Plan.Data;
            bool relocation=executionBinding is not null&&Ecp5PhysicalComparison.UsesMappedRelocation(executionBinding.Execution.Profile);
            var verified=relocation?
                Ecp5PhysicalComparison.ValidatePreflight(proof,reservation.CandidateId,p.GetProperty("variant").GetString()!,int.Parse(p.GetProperty("seed").GetString()!,CultureInfo.InvariantCulture),
                    reservation.JobId.ToString("D"),reservation.AttemptId.ToString("D"),reservation.JobPlanHash,currentTask.Input.Sidecars.Single(f=>f.Role=="parentMappingReport").Content,executionBinding!.Execution,token):
                Ecp5PhysicalComparison.ValidatePreflight(proof,reservation.CandidateId,p.GetProperty("variant").GetString()!,int.Parse(p.GetProperty("seed").GetString()!,CultureInfo.InvariantCulture),
                    reservation.JobId.ToString("D"),reservation.AttemptId.ToString("D"),reservation.JobPlanHash,currentTask.Input.Sidecars.Single(f=>f.Role=="parentMappingReport").Content,token);
            if(executionEvidence is not null)
            {
                VerifyCurrentExecutionEvidence(reservation,proof,executionEvidence,token);
                verified=ExecutionPreflightReport(verified,proof,executionEvidence);
            }
            var snapshot=CapturePreflight(reservation.PreflightRoot,token);
            currentTask.ComparisonPreflight=new(reservation.PreflightRoot,snapshot.Bytes,new ReadOnlyDictionary<string,string>(snapshot.Files),verified.Identity);
            return Project(await store.StartReservedAsync(reservation.Inner,currentTask,verified.Identity,snapshot.Files,routeClock,token));
        }
        catch
        {
            if(!reservation.Inner.Transferred&&!reservation.Inner.Finished)store.FailReservation(reservation.Inner,Ecp5PhysicalPreflightFailure.SourceAdmission);
            throw;
        }
    }
    public EdaDocument AuthorizeFinalist(Ecp5PhysicalComparisonInput input,string independentlyRetainedInputHash,CancellationToken token=default)
    {
        if(executionBinding is not null)throw Error("ComparisonExecutionProfileRequired");
        if(input.FinalRepeat is not null)throw Error("ComparisonPrematureFinalRepeat");
        Ecp5PhysicalComparisonResult? checkedResult=null;
        _=store.AuthorizeComparison(terminals=>
        {
            token.ThrowIfCancellationRequested();var result=Ecp5PhysicalComparison.Compare(input,independentlyRetainedInputHash,token);
            if(result.Code!="FinalRepeatRequired"||!result.Complete||result.FinalistQualified)throw Error("ComparisonNoEligibleFinalist");
            foreach(var candidate in input.Candidates)
            {
                var raw=CanonicalJson.Parse(candidate.JobResultJson,4194304);var status=raw.GetProperty("status");
                var actual=terminals.SingleOrDefault(t=>t.Status.JobId==status.GetProperty("jobId").GetGuid())??throw Error("ComparisonForeignTerminal");
                if(actual.Status.AttemptId!=status.GetProperty("attemptId").GetGuid()||actual.Status.JobPlanHash!=status.GetProperty("jobPlanHash").GetString()||actual.Status.CandidateId!=candidate.CandidateId||
                    CanonicalJson.Canonical(raw.GetProperty("status"))!=CanonicalJson.Canonical(CanonicalJson.Parse(JsonSerializer.Serialize(Project(actual.Status),Json)))||
                    CanonicalJson.Canonical(raw.GetProperty("stages"))!=CanonicalJson.Canonical(CanonicalJson.Parse(JsonSerializer.Serialize(actual.Stages,Json)))||
                    CanonicalJson.Canonical(raw.GetProperty("artifacts"))!=CanonicalJson.Canonical(CanonicalJson.Parse(JsonSerializer.Serialize(actual.Artifacts,Json))))throw Error("ComparisonTerminalMismatch");
            }
            var selected=result.Document.Data.GetProperty("selected");checkedResult=result;
            return new(result.Document.Identity,independentlyRetainedInputHash,selected.GetProperty("candidateId").GetString()!,selected.GetProperty("variant").GetString()!,selected.GetProperty("seed").GetInt32(),selected.GetProperty("configurationHash").GetString()!,result.Document.Data.GetRawText());
        });
        return checkedResult!.Document;
    }
    public IReadOnlyList<Ecp5PhysicalComparisonTerminal> Terminals()=>store.ComparisonTerminals().Select(t=>new Ecp5PhysicalComparisonTerminal(Project(t.Status),Array.AsReadOnly(t.Stages.ToArray()),Array.AsReadOnly(t.Artifacts.ToArray()),Array.AsReadOnly(t.StageMeasurements.ToArray()),t.PreflightSnapshotHash,t.SnapshotHash)).ToArray();
    public IReadOnlyList<Ecp5PhysicalComparisonStageMeasurement> StageMeasurements(Guid jobId)=>Terminals().Single(t=>t.Status.JobId==jobId).StageMeasurements;
    public Ecp5PhysicalRouteStatus? Status(Guid jobId)=>store.Status(jobId) is{ } value?Project(value):Terminals().SingleOrDefault(t=>t.Status.JobId==jobId)?.Status;
    public IReadOnlyList<Ecp5StageStatus> Stages(Guid jobId)=>Terminals().SingleOrDefault(t=>t.Status.JobId==jobId)?.Stages??store.Stages(jobId);
    public EdaJobArtifactPage Artifacts(Guid jobId,int offset=0,int limit=16)=>store.Artifacts(jobId,offset,limit);
    public Ecp5PhysicalRouteStatus? Cancel(Guid jobId)=>store.Cancel(jobId) is{ } value?Project(value):null;
    public int Recover()=>store.Recover();
    public Ecp5PhysicalComparisonArchive ArchiveAndCleanup(Guid jobId,IReadOnlyDictionary<string,string> reusableFiles,CancellationToken token=default)=>store.ArchiveComparison(jobId,reusableFiles,token);
    /// <summary>Explicit reviewed retention profile; archive wire format, stage outcomes and
    /// persistent consumed attempts remain unchanged. The caller must bind its separate
    /// reviewed policy before selecting Reviewed10MiBV1 or Reviewed16MiBV1.</summary>
    public Ecp5PhysicalComparisonArchive ArchiveAndCleanup(Guid jobId,IReadOnlyDictionary<string,string> reusableFiles,Ecp5PhysicalComparisonArchiveProfile profile,CancellationToken token=default)=>store.ArchiveComparison(jobId,reusableFiles,profile,token);
    public Ecp5PhysicalComparisonArchive Archive(Guid jobId,CancellationToken token=default)=>store.ReadComparisonArchive(jobId,token);
    internal static Ecp5PhysicalRouteStatus Project(Ecp5OwnedJobStatus r)=>new(r.OwnerId,r.JobId,r.AttemptId,r.CandidateId,r.PreviousJobId,r.JobPlanHash,r.Lifecycle,r.ProcessOutcome,r.VerificationOutcome,r.Code,r.ExitCode,r.CompletedStages,r.ArtifactCount,r.TimingEvaluated,r.BitstreamProduced);
    internal static void VerifyPreflightSnapshot(Ecp5PhysicalRouteTask task,CancellationToken token)
    {
        if(task.Plan.Schema!=Ecp5PhysicalRoutePlan.ComparisonVersion)return;
        var bound=task.ComparisonPreflight??throw Error("ComparisonPreflightMissing");var actual=CapturePreflight(bound.Root,token);
        if(actual.Bytes!=bound.Bytes||actual.Files.Count!=bound.Files.Count||actual.Files.Any(p=>!bound.Files.TryGetValue(p.Key,out var expected)||p.Value!=expected))throw Error("ComparisonPreflightArtifactChanged");
    }
    private static (long Bytes,Dictionary<string,string> Files) CapturePreflight(string root,CancellationToken token)
    {
        long bytes=0;int count=0;var files=new Dictionary<string,string>(StringComparer.Ordinal);
        void Walk(string dir,int depth)
        {
            if(depth>24)throw Error("CandidateFileLimit");RejectLinks(dir);
            foreach(string p in Directory.EnumerateFileSystemEntries(dir))
            {token.ThrowIfCancellationRequested();if(++count>8192)throw Error("CandidateFileLimit");RejectLinks(p);if(Directory.Exists(p))Walk(p,depth+1);else{Regular(p);bytes=checked(bytes+new FileInfo(p).Length);if(bytes>66060288)throw Error("CandidateWorkLimit");files.Add(Path.GetRelativePath(root,p).Replace('\\','/'),Ecp5JobRegistration.FileHash(p,67108864,token));}}
        }
        Walk(root,0);return(bytes,files);
    }
}

internal sealed class Ecp5ComparisonOwnedProfile(Ecp5PhysicalRouteJobOptions options,Ecp5PhysicalComparisonExperimentBinding? executionBinding=null):Ecp5OwnedJobProfile<Ecp5PhysicalRouteTask>
{
    internal override bool AgentPilotSingleCandidate=>executionBinding?.Execution.Profile==Ecp5PhysicalComparisonExecutionProfile.AgentPilot512MiBV48;
    internal override int CandidateWallMilliseconds=>AgentPilotSingleCandidate?1200000:600000;
    internal override int StoreVersion=>170;internal override int JobWallMilliseconds=>300000;internal override int MaxPlanBytes=>Ecp5PhysicalRoutePlan.MaxPlanBytes;internal override int QueryLimit=>128;
    internal override string ControlSchema=>"chdl.eda.ecp5-fixed-comparison-store-control.v1";
    internal override string ConfigurationSchema=>executionBinding is null?"chdl.eda.ecp5-fixed-comparison-store-configuration.v1":"chdl.eda.ecp5-fixed-comparison-store-configuration.v2";
    internal override string? RegistrationIdentity=>executionBinding is null?options.Registration?.Identity:CanonicalJson.Hash(CanonicalJson.Parse(JsonSerializer.Serialize(new{registrationIdentity=options.Registration?.Identity,executionBindingHash=Ecp5PhysicalComparison.ExecutionBindingIdentity(executionBinding)},Json)));
    internal override string? ComparisonSourceRoot=>options.Registration?.ComparisonSourceRoot;
    internal override string SuccessVerification=>Ecp5PhysicalRoutePlan.SuccessfulScope;
    internal override bool ValidName(string? s)=>s is{Length:>0 and <=128}&&s.All(c=>char.IsAsciiLetterOrDigit(c)||c is '_' or '-' or '.');
    internal override Ecp5OwnedTaskInfo TaskInfo(Ecp5PhysicalRouteTask task)=>new(new(task.Plan.Data,task.Plan.Identity,task.Plan.WireBytes),task.Key,task.ContentHash,null);
    internal override Ecp5OwnedAttemptRequest Attempt(Ecp5PhysicalRouteTask task)=>new(task.Plan.Data.GetProperty("requestScope").GetString()!,task.Plan.Data.GetProperty("candidateId").GetString()!);
    internal override IReadOnlyList<Ecp5PhysicalComparisonStageMeasurement> Measurements(Ecp5PhysicalRouteTask task)=>task.ComparisonMeasurements.AsReadOnly();
    internal override void ValidateReservation(Ecp5PhysicalRouteTask task)
    {if(task.Plan.Schema!=Ecp5PhysicalRoutePlan.ComparisonVersion||task.Plan.Data.GetProperty("ownerId").GetString()!=options.OwnerId||CanonicalJson.Hash(task.Plan.Data,"recordIntegrity")!=task.Plan.Identity)throw Error("ComparisonPlanRequired");Check(task.Plan.Data,options,executionBinding);}
    internal override void Revalidate(Ecp5PhysicalRouteTask task,CancellationToken token)
    {
        ValidateReservation(task);var registration=options.Registration??throw Error("ComparisonRegistrationMissing");
        if(Ecp5JobRegistration.FileHash(options.PythonExecutable,134217728,token)!=options.PythonHash)throw Error("ExecutableChanged");
        registration.Validate(task.Input,token);
        if(Ecp5PhysicalRoutePlan.Generate(task.Input,task.RequestHash,token).Identity!=task.Plan.Identity)throw Error("PhysicalRoutePlanChanged");
        Ecp5PhysicalComparisonJobs.VerifyPreflightSnapshot(task,token);
    }
    internal static void ValidateExecutionScope(string scope,string variant,string seed,Ecp5PhysicalComparisonExecutionProfile? executionProfile,bool agentPilotRegistry)
    {
        bool pilot=executionProfile==Ecp5PhysicalComparisonExecutionProfile.AgentPilot512MiBV48;
        if(pilot!=agentPilotRegistry||pilot!=(scope==Ecp5PhysicalRoutePlan.AgentPilotScope)||pilot&&(variant!="A"||seed!="2"))throw Error("AgentPilotExecutionProfile");
    }
    internal static void Check(JsonElement plan,Ecp5PhysicalRouteJobOptions options,Ecp5PhysicalComparisonExperimentBinding? binding=null)
    {
        var r=options.Registration??throw Error("ComparisonRegistrationMissing");var common=r.Comparison??throw Error("ComparisonRegistrationMissing");
        ValidateExecutionScope(plan.GetProperty("requestScope").GetString()!,plan.GetProperty("variant").GetString()!,plan.GetProperty("seed").GetString()!,binding?.Execution.Profile,r.AgentPilotOnly);
        if(r.ComparisonLedgerRoot!=Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.Root)))throw Error("ComparisonLedgerRoot");
        Ecp5RouteOwnedProfile.CheckRegistration(plan,r);var c=plan.GetProperty("comparison");string variant=plan.GetProperty("variant").GetString()!;
        if(c.GetProperty("campaignId").GetString()!=common.CampaignId||c.GetProperty("ledgerRootHash").GetString()!=common.LedgerRootHash||c.GetProperty("variantMaterialHash").GetString()!=common.VariantMaterialIdentities[variant])throw Error("ComparisonRegistrationChanged");
    }
    internal override (bool TimingEvaluated,bool BitstreamProduced) StatusFlags(string lifecycle,string verification,IReadOnlyList<Ecp5StageStatus> stages,IReadOnlyList<EdaJobArtifact> artifacts)
        =>new Ecp5RouteOwnedProfile(options).StatusFlags(lifecycle,verification,stages,artifacts);
    internal override void ValidateStoredPlan(JsonElement plan,string hash,string owner,string candidate)
    {
        if(plan.GetProperty("schema").GetString()!=Ecp5PhysicalRoutePlan.ComparisonVersion||CanonicalJson.Hash(plan,"recordIntegrity")!=hash||plan.GetProperty("ownerId").GetString()!=owner||plan.GetProperty("candidateId").GetString()!=candidate)throw Error("StoredComparisonPlan");
        var copy=System.Text.Json.Nodes.JsonNode.Parse(plan.GetRawText())!.AsObject();copy["schema"]=Ecp5PhysicalRoutePlan.HoldVersion;copy.Remove("recordIntegrity");var old=CanonicalJson.Seal(CanonicalJson.Parse(copy.ToJsonString(),16777216));
        new Ecp5RouteOwnedProfile(options).ValidateStoredPlan(old,CanonicalJson.Hash(old,"recordIntegrity"),owner,candidate);
        Check(plan,options,executionBinding);
    }
    internal override Task<Ecp5OwnedPipelineResult> ExecuteAsync(Ecp5PhysicalRouteTask task,Guid job,Guid attempt,string root,CancellationToken token,Action<Ecp5StageStatus> observed)
        =>Ecp5PhysicalRouteWorker.ExecuteAsync(options,task,job,attempt,root,token,observed);
}
