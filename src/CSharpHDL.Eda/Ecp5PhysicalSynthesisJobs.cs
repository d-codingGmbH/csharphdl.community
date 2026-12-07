using System.Collections.ObjectModel;
using System.Text.Json;
using CSharpHDL.Protocol;
using static CSharpHDL.Eda.EdaJobFiles;

namespace CSharpHDL.Eda;

public sealed record Ecp5PhysicalJobOptions(string Root,string OwnerId,string PythonExecutable,string PythonHash,Ecp5PhysicalRegistration? Registration=null);
public sealed record Ecp5PhysicalStageMeasurement(Guid JobId,Guid AttemptId,string JobPlanHash,string StageId,long ElapsedMilliseconds,
    string ProcessCode,int? ExitCode,long StdoutBytes,long StderrBytes,bool TerminationConfirmed,string MeasurementSource)
{
    public const string Source="StageStopwatchIncludingAdmissionNativeOutputAndFinalValidation_BeforeMeasurementCallback";
}

/// <summary>A passive snapshot. Only a matching local registration can admit its execution.</summary>
public sealed class Ecp5PhysicalSynthesisTask
{
    internal Ecp5PhysicalSynthesisTask(Ecp5PhysicalSynthesisInput input,string requestHash,Ecp5PhysicalSynthesisDocument plan,string key,Guid? previous)
    {Input=input;RequestHash=requestHash;Plan=plan;Key=key;Previous=previous;ContentHash=Ecp5PhysicalSynthesisPlan.HashText(plan.Identity+"\n"+previous?.ToString("D"));}
    internal Ecp5PhysicalSynthesisInput Input{get;} internal string RequestHash{get;} internal string Key{get;} internal Guid? Previous{get;}
    internal string ContentHash{get;}
    public Ecp5PhysicalSynthesisDocument Plan{get;}
}

public sealed record Ecp5PhysicalSynthesisStatus(string OwnerId,Guid JobId,Guid AttemptId,string CandidateId,Guid? PreviousJobId,
    string JobPlanHash,string Lifecycle,string ProcessOutcome,string VerificationOutcome,string Code,int? ExitCode,int CompletedStages,int ArtifactCount,
    bool TimingEvaluated=false,bool BitstreamProduced=false,bool FullPhysicalGoalQualified=false,bool ProgrammingAuthority=false);

/// <summary>Explicit local M13 synthesis/mapped-function jobs. Public and stored version166 contracts are unchanged.</summary>
public sealed class Ecp5PhysicalSynthesisJobs
{
    internal const int DrainMilliseconds=5000,FinalizationMilliseconds=5000;
    private readonly Ecp5PhysicalJobOptions options;
    private readonly Ecp5OwnedJobStore<Ecp5PhysicalSynthesisTask> store;
    public event Action<Ecp5StageEvent>? StageCompleted
    {add=>store.StageCompleted+=value;remove=>store.StageCompleted-=value;}
    public Ecp5PhysicalSynthesisJobs(Ecp5PhysicalJobOptions options):this(options,null){}
    public Ecp5PhysicalSynthesisJobs(Ecp5PhysicalJobOptions options,Action<Ecp5PhysicalStageMeasurement>? measured)
    {
        ArgumentNullException.ThrowIfNull(options);this.options=options;
        store=new(new(options.Root,options.OwnerId,options.PythonExecutable,options.PythonHash),new Ecp5SynthesisOwnedProfile(options,measured));
    }

    /// <summary>Pure planning; a descriptor in an input never grants execution authority.</summary>
    public Ecp5PhysicalSynthesisTask Prepare(Ecp5PhysicalSynthesisInput input,string independentlyRetainedRequestHash,string idempotencyKey)
    {
        ArgumentNullException.ThrowIfNull(input);Key(idempotencyKey);
        var snapshot=input with{CurrentSources=new ReadOnlyDictionary<string,CSharpHDL.Model.IrSourceFile>(input.CurrentSources.ToDictionary(p=>p.Key,p=>p.Value,StringComparer.Ordinal)),
            RawSourceHashes=new ReadOnlyDictionary<string,string>(input.RawSourceHashes.ToDictionary(p=>p.Key,p=>p.Value,StringComparer.Ordinal)),Sidecars=Array.AsReadOnly(input.Sidecars.ToArray())};
        var plan=Ecp5PhysicalSynthesisPlan.Generate(snapshot,independentlyRetainedRequestHash);
        if(plan.Data.GetProperty("ownerId").GetString()!=options.OwnerId)throw Error("ForeignOwner");
        if(options.Registration is not null)CheckRegistration(plan,options.Registration);
        return new(snapshot,independentlyRetainedRequestHash,plan,idempotencyKey,null);
    }
    public Ecp5PhysicalSynthesisTask Retry(Guid previous,Ecp5PhysicalSynthesisTask freshTask,string newKey)
    {
        ArgumentNullException.ThrowIfNull(freshTask);Key(newKey);var prior=Status(previous)??throw Error("AbsentJob");
        if(Active(prior.Lifecycle)||newKey==freshTask.Key)throw Error("RetryState");
        return new(freshTask.Input,freshTask.RequestHash,freshTask.Plan,newKey,previous);
    }
    public void Resume(Guid jobId)=>throw Error("CheckpointUnsupported");

    public async Task<Ecp5PhysicalSynthesisStatus> StartAsync(Ecp5PhysicalSynthesisTask task,CancellationToken cancellationToken=default)=>Project(await store.StartAsync(task,cancellationToken));
    public Ecp5PhysicalSynthesisStatus? Status(Guid jobId)=>store.Status(jobId) is{ } value?Project(value):null;
    public IReadOnlyList<Ecp5PhysicalSynthesisStatus> List(int offset=0,int limit=16)=>store.List(offset,limit).Select(Project).ToArray();
    public IReadOnlyList<Ecp5StageStatus> Stages(Guid jobId)=>store.Stages(jobId);
    public Ecp5PhysicalSynthesisStatus? Cancel(Guid jobId)=>store.Cancel(jobId) is{ } value?Project(value):null;
    public int Recover()=>store.Recover();
    public EdaJobArtifactPage Artifacts(Guid jobId,int offset=0,int limit=16)=>store.Artifacts(jobId,offset,limit);
    public void Cleanup(Guid jobId)=>store.Cleanup(jobId);
    internal static int ExecutionRemaining(long elapsed)=>Remaining(230000,elapsed);
    internal static int FinalizationRemaining(long elapsed)=>Remaining(240000,elapsed);
    internal static void RequireJobTime(long elapsed){if(FinalizationRemaining(elapsed)==0)throw Error("JobWallLimit");}
    private static int Remaining(int deadline,long elapsed)=>elapsed<0?throw Error("JobClock"):elapsed>=deadline?0:deadline-(int)elapsed;
    private static bool Active(string lifecycle)=>lifecycle is "Running" or "CleanupPending";
    private static void Key(string s){if(s is null||s.Length is <1 or >128||s.Any(char.IsControl))throw Error("TaskIdentity");}
    private static void CheckRegistration(Ecp5PhysicalSynthesisDocument plan,Ecp5PhysicalRegistration registration)
    {if(CanonicalJson.Canonical(plan.Data.GetProperty("registration"))!=CanonicalJson.Canonical(CanonicalJson.Parse(JsonSerializer.Serialize(registration.Descriptor,Json))))throw Error("PhysicalRegistrationChanged");}
    private static Ecp5PhysicalSynthesisStatus Project(Ecp5OwnedJobStatus r)=>new(r.OwnerId,r.JobId,r.AttemptId,r.CandidateId,r.PreviousJobId,r.JobPlanHash,r.Lifecycle,r.ProcessOutcome,r.VerificationOutcome,r.Code,r.ExitCode,r.CompletedStages,r.ArtifactCount);
}

internal sealed class Ecp5SynthesisOwnedProfile(Ecp5PhysicalJobOptions options,Action<Ecp5PhysicalStageMeasurement>? measured=null):Ecp5OwnedJobProfile<Ecp5PhysicalSynthesisTask>
{
    internal override int StoreVersion=>166;
    internal override int JobWallMilliseconds=>240000;
    internal override int MaxPlanBytes=>Ecp5PhysicalSynthesisPlan.MaxPlanBytes;
    internal override string ControlSchema=>"chdl.eda.ecp5-physical-store-control.v1";
    internal override string ConfigurationSchema=>"chdl.eda.ecp5-physical-store-configuration.v1";
    internal override string? RegistrationIdentity=>options.Registration?.Identity;
    internal override string SuccessVerification=>"ScopedSynthesisAndMappedFunctionPassed";
    internal override Ecp5OwnedTaskInfo TaskInfo(Ecp5PhysicalSynthesisTask task)=>new(new(task.Plan.Data,task.Plan.Identity,task.Plan.WireBytes),task.Key,task.ContentHash,task.Previous);
    internal override void Revalidate(Ecp5PhysicalSynthesisTask task,CancellationToken token)
    {
        if(options.Registration is null)throw Error("PhysicalRegistrationMissing");
        if(task.Plan.Data.GetProperty("ownerId").GetString()!=options.OwnerId)throw Error("ForeignOwner");
        if(Ecp5JobRegistration.FileHash(options.PythonExecutable,134217728,token)!=options.PythonHash)throw Error("ExecutableChanged");
        options.Registration.Validate(task.Input,token);Ecp5PhysicalSynthesisWorker.RevalidatePlan(task,options.Registration,token);
    }
    internal override void ValidateStoredPlan(JsonElement p,string planHash,string ownerId,string candidateId)
    {
        if(p.GetProperty("schema").GetString()!=Ecp5PhysicalSynthesisPlan.Version||CanonicalJson.Hash(p,"recordIntegrity")!=planHash||p.GetProperty("ownerId").GetString()!=ownerId||p.GetProperty("candidateId").GetString()!=candidateId||p.GetProperty("scope").GetString()!=Ecp5PhysicalSynthesisPlan.Scope)throw Error("StoredPhysicalPlan");
        if(p.GetProperty("qualified").GetBoolean()||p.GetProperty("fullGoalQualified").GetBoolean()||p.GetProperty("packAllowed").GetBoolean()||p.GetProperty("programmingAuthority").GetBoolean())throw Error("StoredPhysicalPlan");
        var l=p.GetProperty("limits");if(l.GetProperty("storageBytes").GetInt64()!=67108864||l.GetProperty("scratchBytes").GetInt64()!=16777216||l.GetProperty("globalStoreBytes").GetInt64()!=536870912||l.GetProperty("parallelJobs").GetInt32()!=1||l.GetProperty("maxProcessRssBytes").GetInt64()!=2147483648||l.GetProperty("processes").GetInt32()!=8||l.GetProperty("jobWallMilliseconds").GetInt32()!=240000)throw Error("StoredReservationChanged");
    }
    internal override async Task<Ecp5OwnedPipelineResult> ExecuteAsync(Ecp5PhysicalSynthesisTask task,Guid jobId,Guid attemptId,string jobRoot,CancellationToken token,Action<Ecp5StageStatus> observed)
    {var result=await Ecp5PhysicalSynthesisWorker.ExecuteAsync(options,task,jobId,attemptId,jobRoot,token,observed,measured);return new(result.Lifecycle,result.ProcessOutcome,result.Verification,result.Code,result.ExitCode,result.Stages,result.Allowed,result.Produced);}
}
