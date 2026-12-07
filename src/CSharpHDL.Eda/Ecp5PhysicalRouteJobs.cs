using System.Collections.ObjectModel;
using System.Text.Json;
using CSharpHDL.Protocol;
using static CSharpHDL.Eda.EdaJobFiles;

namespace CSharpHDL.Eda;

public sealed record Ecp5PhysicalRouteJobOptions(string Root,string OwnerId,string PythonExecutable,string PythonHash,Ecp5PhysicalRouteRegistration? Registration=null);
public sealed class Ecp5PhysicalRouteTask
{
    internal Ecp5PhysicalRouteTask(Ecp5PhysicalRouteInput input,string requestHash,Ecp5PhysicalRouteDocument plan,string key)
    {Input=input;RequestHash=requestHash;Plan=plan;Key=key;ContentHash=Ecp5PhysicalRoutePlan.HashText(plan.Identity+"\n");}
    internal Ecp5PhysicalRouteInput Input{get;}internal string RequestHash{get;}internal string Key{get;}internal string ContentHash{get;}
    public Ecp5PhysicalRouteDocument Plan{get;}
    internal Ecp5ComparisonPreflightBinding? ComparisonPreflight{get;set;}
    internal List<Ecp5PhysicalComparisonStageMeasurement> ComparisonMeasurements{get;}=[];
}
public sealed record Ecp5PhysicalRouteStatus(string OwnerId,Guid JobId,Guid AttemptId,string CandidateId,Guid? PreviousJobId,
    string JobPlanHash,string Lifecycle,string ProcessOutcome,string VerificationOutcome,string Code,int? ExitCode,int CompletedStages,int ArtifactCount,
    bool TimingEvaluated=false,bool BitstreamProduced=false,bool FullPhysicalGoalQualified=false,bool ProgrammingAuthority=false,bool PhysicalPowerUpQualified=false,bool ObservedHardwareQualified=false);

/// <summary>Distinct local route/timing/bitstream family. The persistent attempt ledger survives cleanup; no programming operation exists.</summary>
public sealed class Ecp5PhysicalRouteJobs
{
    internal const int DrainMilliseconds=5000,FinalizationMilliseconds=5000;
    private readonly Ecp5PhysicalRouteJobOptions options;
    private readonly Ecp5OwnedJobStore<Ecp5PhysicalRouteTask> store;
    public event Action<Ecp5StageEvent>? StageCompleted{add=>store.StageCompleted+=value;remove=>store.StageCompleted-=value;}
    public Ecp5PhysicalRouteJobs(Ecp5PhysicalRouteJobOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);this.options=options;
        store=new(new(options.Root,options.OwnerId,options.PythonExecutable,options.PythonHash),new Ecp5RouteOwnedProfile(options));
    }
    public Ecp5PhysicalRouteTask Prepare(Ecp5PhysicalRouteInput input,string independentlyRetainedRequestHash,string idempotencyKey)
    {
        ArgumentNullException.ThrowIfNull(input);Key(idempotencyKey);
        var snapshot=input with{CurrentSources=new ReadOnlyDictionary<string,CSharpHDL.Model.IrSourceFile>(input.CurrentSources.ToDictionary(p=>p.Key,p=>p.Value,StringComparer.Ordinal)),
            RawSourceHashes=new ReadOnlyDictionary<string,string>(input.RawSourceHashes.ToDictionary(p=>p.Key,p=>p.Value,StringComparer.Ordinal)),Sidecars=Array.AsReadOnly(input.Sidecars.ToArray())};
        var plan=Ecp5PhysicalRoutePlan.Generate(snapshot,independentlyRetainedRequestHash);
        if(plan.Schema==Ecp5PhysicalRoutePlan.ComparisonVersion||options.Registration?.Comparison is not null)throw Error("ComparisonStoreRequired");
        if(plan.Data.GetProperty("ownerId").GetString()!=options.OwnerId)throw Error("ForeignOwner");
        if(options.Registration is not null)Ecp5RouteOwnedProfile.CheckRegistration(plan.Data,options.Registration);
        return new(snapshot,independentlyRetainedRequestHash,plan,idempotencyKey);
    }
    public void Resume(Guid jobId)=>throw Error("CheckpointUnsupported");
    public Ecp5PhysicalRouteTask Retry(Guid previous,Ecp5PhysicalRouteTask freshTask,string newKey)=>throw Error("RouteRetryUnsupported");
    public async Task<Ecp5PhysicalRouteStatus> StartAsync(Ecp5PhysicalRouteTask task,CancellationToken cancellationToken=default)=>Project(await store.StartAsync(task,cancellationToken));
    public Ecp5PhysicalRouteStatus? Status(Guid jobId)=>store.Status(jobId) is{ } value?Project(value):null;
    public IReadOnlyList<Ecp5PhysicalRouteStatus> List(int offset=0,int limit=16)=>store.List(offset,limit).Select(Project).ToArray();
    public IReadOnlyList<Ecp5StageStatus> Stages(Guid jobId)=>store.Stages(jobId);
    public Ecp5PhysicalRouteStatus? Cancel(Guid jobId)=>store.Cancel(jobId) is{ } value?Project(value):null;
    public int Recover()=>store.Recover();
    public EdaJobArtifactPage Artifacts(Guid jobId,int offset=0,int limit=16)=>store.Artifacts(jobId,offset,limit);
    public void Cleanup(Guid jobId)=>store.Cleanup(jobId);
    internal static int ExecutionRemaining(long elapsed)=>Remaining(290000,elapsed);
    internal static int FinalizationRemaining(long elapsed)=>Remaining(300000,elapsed);
    internal static void RequireJobTime(long elapsed){if(FinalizationRemaining(elapsed)==0)throw Error("JobWallLimit");}
    private static int Remaining(int deadline,long elapsed)=>elapsed<0?throw Error("JobClock"):elapsed>=deadline?0:deadline-(int)elapsed;
    private static void Key(string key){if(key is null||key.Length is <1 or >128||key.Any(char.IsControl))throw Error("TaskIdentity");}
    private static Ecp5PhysicalRouteStatus Project(Ecp5OwnedJobStatus r)
    {
        return new(r.OwnerId,r.JobId,r.AttemptId,r.CandidateId,r.PreviousJobId,r.JobPlanHash,r.Lifecycle,r.ProcessOutcome,r.VerificationOutcome,r.Code,r.ExitCode,r.CompletedStages,r.ArtifactCount,
            TimingEvaluated:r.TimingEvaluated,BitstreamProduced:r.BitstreamProduced);
    }
}

internal sealed class Ecp5RouteOwnedProfile(Ecp5PhysicalRouteJobOptions options):Ecp5OwnedJobProfile<Ecp5PhysicalRouteTask>
{
    internal override int StoreVersion=>167;
    internal override int JobWallMilliseconds=>300000;
    internal override int MaxPlanBytes=>Ecp5PhysicalRoutePlan.MaxPlanBytes;
    internal override int QueryLimit=>128;
    internal override string ControlSchema=>"chdl.eda.ecp5-full-reference-route-store-control.v1";
    internal override string ConfigurationSchema=>"chdl.eda.ecp5-full-reference-route-store-configuration.v1";
    internal override string? RegistrationIdentity=>options.Registration?.Identity;
    internal override string SuccessVerification=>Ecp5PhysicalRoutePlan.SuccessfulScope;
    internal override bool ValidName(string? s)=>s is{Length:>0 and <=128}&&s.All(c=>char.IsAsciiLetterOrDigit(c)||c is '_' or '-' or '.');
    internal override Ecp5OwnedTaskInfo TaskInfo(Ecp5PhysicalRouteTask task)=>new(new(task.Plan.Data,task.Plan.Identity,task.Plan.WireBytes),task.Key,task.ContentHash,null);
    internal override Ecp5OwnedAttemptRequest Attempt(Ecp5PhysicalRouteTask task)=>new(task.Plan.Data.GetProperty("requestScope").GetString()!,task.Plan.Data.GetProperty("variant").GetString()+task.Plan.Data.GetProperty("seed").GetString());
    internal override (bool TimingEvaluated,bool BitstreamProduced) StatusFlags(string lifecycle,string verification,IReadOnlyList<Ecp5StageStatus> stages,IReadOnlyList<EdaJobArtifact> artifacts)
    {
        bool evaluated=stages.Any(s=>s.StageId=="staticTiming"&&(s.ProcessCode is "ProcessCompleted" or "NonzeroExit"))&&
            stages.Any(s=>s.StageId=="verifyTiming"&&s.ProcessCode=="NotApplicablePureCore"&&(s.Verification is "Passed" or "FailedTiming")&&s.Artifacts?.Any(a=>a.LogicalPath=="reports/timing.json")==true);
        bool packed=lifecycle=="Completed"&&verification==Ecp5PhysicalRoutePlan.SuccessfulScope&&stages.Count==5&&evaluated&&
            stages.Any(s=>s.StageId=="bitstream"&&s.ProcessCode=="ProcessCompleted"&&s.ExitCode==0)&&artifacts.Any(a=>a.LogicalPath=="build/design.bit"&&a.Bytes>0);
        return(evaluated,packed);
    }
    internal override void Revalidate(Ecp5PhysicalRouteTask task,CancellationToken token)
    {
        if(options.Registration is null)throw Error("PhysicalRouteRegistrationMissing");
        if(task.Plan.Data.GetProperty("ownerId").GetString()!=options.OwnerId)throw Error("ForeignOwner");
        if(Ecp5JobRegistration.FileHash(options.PythonExecutable,134217728,token)!=options.PythonHash)throw Error("ExecutableChanged");
        options.Registration.Validate(task.Input,token);CheckRegistration(task.Plan.Data,options.Registration);
        if(Ecp5PhysicalRoutePlan.Generate(task.Input,task.RequestHash,token).Identity!=task.Plan.Identity)throw Error("PhysicalRoutePlanChanged");
    }
    internal static void CheckRegistration(JsonElement plan,Ecp5PhysicalRouteRegistration registration)
    {if(CanonicalJson.Canonical(plan.GetProperty("registration"))!=CanonicalJson.Canonical(CanonicalJson.Parse(JsonSerializer.Serialize(registration.Descriptor,Json))))throw Error("PhysicalRouteRegistrationChanged");}
    internal override void ValidateStoredPlan(JsonElement p,string planHash,string ownerId,string candidateId)
    {
        if(p.GetProperty("schema").GetString() is not(Ecp5PhysicalRoutePlan.Version or Ecp5PhysicalRoutePlan.HoldVersion)||CanonicalJson.Hash(p,"recordIntegrity")!=planHash||p.GetProperty("ownerId").GetString()!=ownerId||p.GetProperty("candidateId").GetString()!=candidateId||p.GetProperty("scope").GetString()!=Ecp5PhysicalRoutePlan.Scope)throw Error("StoredPhysicalRoutePlan");
        if(p.GetProperty("qualified").GetBoolean()||p.GetProperty("fullGoalQualified").GetBoolean()||p.GetProperty("packAllowed").GetBoolean()||p.GetProperty("programmingAuthority").GetBoolean()||p.GetProperty("successfulScope").GetString()!=Ecp5PhysicalRoutePlan.SuccessfulScope)throw Error("StoredPhysicalRoutePlan");
        var l=p.GetProperty("limits");if(l.GetProperty("storageBytes").GetInt64()!=67108864||l.GetProperty("scratchBytes").GetInt64()!=16777216||l.GetProperty("globalStoreBytes").GetInt64()!=536870912||l.GetProperty("parallelJobs").GetInt32()!=1||l.GetProperty("maxProcessRssBytes").GetInt64()!=2147483648||l.GetProperty("processes").GetInt32()!=8||l.GetProperty("jobWallMilliseconds").GetInt32()!=300000||l.GetProperty("maxQueryItems").GetInt32()!=128)throw Error("StoredReservationChanged");
        if(p.GetProperty("stages").GetArrayLength()!=5||p.GetProperty("attemptPolicy").GetProperty("automaticRetryAllowed").GetBoolean())throw Error("StoredPhysicalRoutePlan");
    }
    internal override Task<Ecp5OwnedPipelineResult> ExecuteAsync(Ecp5PhysicalRouteTask task,Guid jobId,Guid attemptId,string jobRoot,CancellationToken token,Action<Ecp5StageStatus> observed)
        =>Ecp5PhysicalRouteWorker.ExecuteAsync(options,task,jobId,attemptId,jobRoot,token,observed);
}
