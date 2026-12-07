using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using CSharpHDL.Protocol;
using static CSharpHDL.Eda.EdaJobFiles;

namespace CSharpHDL.Eda;

internal sealed record Ecp5OwnedStoreOptions(string Root,string OwnerId,string PythonExecutable,string PythonHash);
internal sealed record Ecp5OwnedPlan(JsonElement Data,string Identity,long WireBytes);
internal sealed record Ecp5OwnedTaskInfo(Ecp5OwnedPlan Plan,string Key,string ContentHash,Guid? Previous);
internal sealed record Ecp5OwnedAttemptRequest(string Scope,string Candidate);
internal sealed record Ecp5OwnedAttemptEntry(string Scope,string Candidate,string KeyHash,string JobPlanHash,Guid JobId);
internal sealed record Ecp5OwnedJobStatus(string OwnerId,Guid JobId,Guid AttemptId,string CandidateId,Guid? PreviousJobId,string JobPlanHash,
    string Lifecycle,string ProcessOutcome,string VerificationOutcome,string Code,int? ExitCode,int CompletedStages,int ArtifactCount,bool TimingEvaluated=false,bool BitstreamProduced=false);
internal sealed record Ecp5OwnedPipelineResult(string Lifecycle,string ProcessOutcome,string Verification,string Code,int? ExitCode,
    IReadOnlyList<Ecp5StageStatus> Stages,IReadOnlySet<string> Allowed,IReadOnlyList<Ecp5ProducedArtifact> Produced);

// Only internal, typed synthesis/route profiles construct this coordinator.
// No profile, worker, executable or argument delegate comes from serialized input.
internal abstract class Ecp5OwnedJobProfile<TTask> where TTask:class
{
    private protected Ecp5OwnedJobProfile(){}
    internal abstract int StoreVersion{get;}
    internal abstract int JobWallMilliseconds{get;}
    internal abstract int MaxPlanBytes{get;}
    internal abstract string ControlSchema{get;}
    internal abstract string ConfigurationSchema{get;}
    internal abstract string? RegistrationIdentity{get;}
    internal abstract string SuccessVerification{get;}
    internal virtual int QueryLimit=>64;
    internal virtual bool AgentPilotSingleCandidate=>false;
    internal virtual int CandidateWallMilliseconds=>600000;
    internal virtual bool ValidName(string? s)=>s is{Length:>0 and <=128}&&s.All(c=>char.IsAsciiLetterOrDigit(c)||c is '_' or '-');
    internal virtual Ecp5OwnedAttemptRequest? Attempt(TTask task)=>null;
    internal virtual void ValidateReservation(TTask task)=>throw EdaJobFiles.Error("ReservationUnsupported");
    internal virtual IReadOnlyList<Ecp5PhysicalComparisonStageMeasurement>? Measurements(TTask task)=>null;
    internal virtual string? ComparisonSourceRoot=>null;
    internal virtual (bool TimingEvaluated,bool BitstreamProduced) StatusFlags(string lifecycle,string verification,IReadOnlyList<Ecp5StageStatus> stages,IReadOnlyList<EdaJobArtifact> artifacts)=>(false,false);
    internal abstract Ecp5OwnedTaskInfo TaskInfo(TTask task);
    internal abstract void Revalidate(TTask task,CancellationToken token);
    internal abstract void ValidateStoredPlan(JsonElement plan,string planHash,string ownerId,string candidateId);
    internal abstract Task<Ecp5OwnedPipelineResult> ExecuteAsync(TTask task,Guid jobId,Guid attemptId,string jobRoot,CancellationToken token,Action<Ecp5StageStatus> observed);
    internal HashSet<string> AllowedUniverse(JsonElement plan)
    {
        var paths=plan.GetProperty("files").EnumerateArray().Select(f=>f.GetProperty("logicalPath").GetString()!).ToHashSet(StringComparer.Ordinal);
        foreach(var stage in plan.GetProperty("stages").EnumerateArray())
        {foreach(var output in stage.GetProperty("expectedOutputs").EnumerateArray())paths.Add(output.GetString()!);paths.Add(stage.GetProperty("stdoutPath").GetString()!);paths.Add(stage.GetProperty("stderrPath").GetString()!);}
        return paths;
    }
}

/// <summary>Mechanically shared trusted-store machinery; each family retains its own closed admission, codec and success policy.</summary>
internal sealed partial class Ecp5OwnedJobStore<TTask> where TTask:class
{
    private const int MaxJobs=8,LockMilliseconds=2000,DrainMilliseconds=5000,FinalizationMilliseconds=5000;
    private const long StoreBytes=536870912,WorkBytes=67108864,ScratchBytes=16777216,MemoryBytes=2147483648;
    private const long ReservedBytes=WorkBytes+ScratchBytes+4194304+1048576+2097152;
    private const int GuardianBytes=5083,ControlEnvelopeBytes=262144+3*(262144+GuardianBytes+2*4096);
    private const string GuardianHash="3ff7a47d0d8288b4ae2794fdee35c3c9d1cf518cd6673e7a410dcf6620a135d6";
    private static readonly UTF8Encoding Utf8=new(false,true);
    private readonly Ecp5OwnedStoreOptions options;
    private readonly Ecp5OwnedJobProfile<TTask> profile;
    private readonly string root,configurationHash;
    private readonly ConcurrentDictionary<Guid,FileStream> pendingLeases=new();
    internal event Action<Ecp5StageEvent>? StageCompleted;
    private int StoreVersion=>profile.StoreVersion;
    private int JobWallMilliseconds=>profile.JobWallMilliseconds;
    private int ExecutionMilliseconds=>JobWallMilliseconds-DrainMilliseconds-FinalizationMilliseconds;
    private string ControlSchema=>profile.ControlSchema;

    internal Ecp5OwnedJobStore(Ecp5OwnedStoreOptions options,Ecp5OwnedJobProfile<TTask> profile)
    {
        ArgumentNullException.ThrowIfNull(options);ArgumentNullException.ThrowIfNull(profile);
        if(!Path.IsPathFullyQualified(options.Root)||!Path.IsPathFullyQualified(options.PythonExecutable)||!profile.ValidName(options.OwnerId)||!ValidHash(options.PythonHash))throw Error("PhysicalConfiguration");
        if(profile.StoreVersion is not(166 or 167 or 170)||profile.JobWallMilliseconds!=(profile.StoreVersion==166?240000:300000)||profile.CandidateWallMilliseconds!=(profile.AgentPilotSingleCandidate?1200000:600000)||profile.AgentPilotSingleCandidate&&profile.StoreVersion!=170)throw Error("PhysicalProfile");
        using(var guardian=typeof(EdaJobProcess).Assembly.GetManifestResourceStream("EdaJob.guardian.py")??throw Error("PhysicalGuardianProfile"))
        {if(guardian.Length!=GuardianBytes||ControlEnvelopeBytes>2097152)throw Error("PhysicalGuardianProfile");using var bytes=new MemoryStream();guardian.CopyTo(bytes);if(Hash(bytes.ToArray())!=GuardianHash)throw Error("PhysicalGuardianProfile");}
        this.options=options;this.profile=profile;root=Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.Root));
        var configuration=CanonicalJson.Parse(JsonSerializer.Serialize(new{schema=profile.ConfigurationSchema,ownerId=options.OwnerId,
            rootHash=Hash(Utf8.GetBytes(root)),pythonPathHash=Hash(Utf8.GetBytes(options.PythonExecutable)),options.PythonHash,registrationHash=profile.RegistrationIdentity,
            recordVersion=StoreVersion,maxJobs=MaxJobs,parallelCandidates=1,parallelStages=1,groupMemoryBytes=MemoryBytes,globalMemoryBytes=4294967296L,groupProcesses=8,globalProcesses=16,
            storeBytes=StoreBytes,workBytes=WorkBytes,scratchBytes=ScratchBytes,reservedBytes=ReservedBytes,guardianHash=GuardianHash,guardianBytes=GuardianBytes,controlEnvelopeBytes=ControlEnvelopeBytes,
            jobWallMilliseconds=JobWallMilliseconds,executionMilliseconds=ExecutionMilliseconds,drainMilliseconds=DrainMilliseconds,
            finalizationMilliseconds=FinalizationMilliseconds,deadlineMode="CooperativeSampledIncludingFinalization",lockMilliseconds=LockMilliseconds},Json));
        if(profile.StoreVersion==167)
        {
            var own=JsonNode.Parse(configuration.GetRawText())!.AsObject();own["attemptLedgerPolicy"]="PersistentComponentA1OrFixedA1B1A2B2;NoCleanupReplay;NoAutomaticRetry;NoMixedScope";own["queryLimit"]=profile.QueryLimit;
            configuration=CanonicalJson.Parse(own.ToJsonString());
        }
        if(profile.StoreVersion==170)
        {
            var own=JsonNode.Parse(configuration.GetRawText())!.AsObject();
            own["attemptLedgerPolicy"]=profile.AgentPilotSingleCandidate?"PersistentSingleA2TerminalArchive;NoFinalistOrRefundOrCachedStart":"PersistentA1B1A2B2TerminalArchiveThenOnceAuthorizedFinalist;NoResetReplayOrCachedStart";own["queryLimit"]=profile.QueryLimit;
            own["reservationPolicy"]=profile.AgentPilotSingleCandidate?"LiveControllerLeaseBeforePreflight;Shared64MiBWork16MiBScratch;Candidate1200s":"LiveControllerLeaseBeforePreflight;Shared64MiBWork16MiBScratch;Candidate600s";
            configuration=CanonicalJson.Parse(own.ToJsonString());
        }
        configurationHash=CanonicalJson.Hash(configuration);
    }

    internal async Task<Ecp5OwnedJobStatus> StartAsync(TTask task,CancellationToken cancellationToken=default)
    {
        if(StoreVersion==170)throw Error("ComparisonReservationRequired");
        ArgumentNullException.ThrowIfNull(task);cancellationToken.ThrowIfCancellationRequested();var total=Stopwatch.StartNew();var info=profile.TaskInfo(task);
        using var admission=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);admission.CancelAfter(ExecutionMilliseconds);
        await Task.Run(()=>profile.Revalidate(task,admission.Token),admission.Token);
        if(ExecutionRemaining(total.ElapsedMilliseconds)==0)throw Error("AdmissionTimeLimit");
        Ensure();Record record;FileStream lease;
        using(var held=Lock(true))
        {
            var state=ReadState();var existing=state.Jobs.SingleOrDefault(j=>j.KeyHash==Hash(Utf8.GetBytes(info.Key)));
            if(existing is not null)
            {
                if(StoreVersion==170)throw Error("ComparisonAttemptConsumedNoReplay");
                if(existing.ContentHash!=info.ContentHash)throw Error("IdempotencyConflict");VerifyOwned(existing);
                if(!Active(existing.Lifecycle)&&existing.Artifacts.Count>0)VerifyArtifactSnapshot(existing,total);
                else if(existing.Lifecycle=="Completed")throw Error("EvidenceUnverified");
                // Interrupted historical attempts have no frozen artifact set.
                // Returning that unverified history never replays a process.
                CheckBudget(total);return StatusOf(existing);
            }
            if(state.Jobs.Count>=MaxJobs)throw Error("RetentionLimit");
            var attempt=profile.Attempt(task);ValidateAdmission(state,attempt,info);
            if(state.Jobs.Any(j=>Active(j.Lifecycle)))throw Error("ResourceBusy");
            if(checked(Footprint(state,total)+ReservedBytes+info.Plan.WireBytes)>StoreBytes)throw Error("StoreReserve");
            if(info.Previous is Guid previous&&!state.Jobs.Any(j=>j.JobId==previous&&!Active(j.Lifecycle)))throw Error("RetryState");
            if(ExecutionRemaining(total.ElapsedMilliseconds)==0)throw Error("AdmissionTimeLimit");
            record=new(){Scope=state.Scope,OwnerId=options.OwnerId,JobId=Guid.NewGuid(),AttemptId=Guid.NewGuid(),PreviousJobId=info.Previous,
                CandidateId=info.Plan.Data.GetProperty("candidateId").GetString()!,JobPlanHash=info.Plan.Identity,ContentHash=info.ContentHash,KeyHash=Hash(Utf8.GetBytes(info.Key)),
                Lifecycle="Running",ProcessOutcome="NotStarted",Verification="Pending",Code="Accepted"};
            string job=Job(record.JobId);Directory.CreateDirectory(job);Directory.CreateDirectory(Path.Combine(job,"work"));Directory.CreateDirectory(Path.Combine(job,"scratch"));
            Atomic(Path.Combine(job,"owner.json"),WrapPhysical(OwnerOf(record)));
            Atomic(Path.Combine(job,"plan.json"),Utf8.GetBytes(info.Plan.Data.GetRawText()),profile.MaxPlanBytes);
            using(var session=new FileStream(Path.Combine(job,".session"),FileMode.CreateNew,FileAccess.ReadWrite,FileShare.ReadWrite)){}
            lease=new FileStream(Path.Combine(job,".lease"),FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None);state.Jobs.Add(record);
            if(attempt is not null)state.AttemptLedger!.Add(new(attempt.Scope,attempt.Candidate,record.KeyHash,record.JobPlanHash,record.JobId));
            try{Save(state,total);}catch{lease.Dispose();throw;}
        }
        return await ExecuteAdmittedAsync(task,record,total,lease,cancellationToken);
    }

    private async Task<Ecp5OwnedJobStatus> ExecuteAdmittedAsync(TTask task,Record record,Stopwatch total,FileStream lease,CancellationToken cancellationToken)
    {
        bool retainLease=false;
        try
        {
            using var cancel=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            int remaining=ExecutionRemaining(total.ElapsedMilliseconds);if(remaining<1)cancel.Cancel();else cancel.CancelAfter(remaining);
            void Observed(Ecp5StageStatus stage)
            {
                using(var held=Lock(false))
                {var current=ReadState();var r=current.Jobs.Single(j=>j.JobId==record.JobId);VerifyOwned(r);if(r.Stages.Any(s=>s.StageId==stage.StageId))throw Error("DuplicateStage");r.Stages.Add(Copy(stage));Save(current,total);}
                StageCompleted?.Invoke(new(record.JobId,record.AttemptId,Copy(stage)));
            }
            var running=Task.Run(()=>profile.ExecuteAsync(task,record.JobId,record.AttemptId,Job(record.JobId),cancel.Token,Observed),CancellationToken.None);
            Ecp5OwnedPipelineResult result;
            try
            {
                while(!running.IsCompleted)
                {await Task.WhenAny(running,Task.Delay(20));using var held=Lock(false);var r=ReadState().Jobs.Single(j=>j.JobId==record.JobId);VerifyOwned(r);if(r.CancelRequested)cancel.Cancel();}
            }
            finally{if(!running.IsCompleted)cancel.Cancel();result=await running;}
            using var finalLock=Lock(false);var state=ReadState();record=state.Jobs.Single(j=>j.JobId==record.JobId);VerifyOwned(record);
            record.Stages=result.Stages.Select(Copy).ToList();record.ExitCode=result.ExitCode;
            if(StoreVersion==170)
            {
                record.ComparisonMeasurements=profile.Measurements(task)?.ToList()??[];
                string measurements=Path.Combine(Job(record.JobId),"controller","route-stage-measurements.json");
                Atomic(measurements,Utf8.GetBytes(JsonSerializer.Serialize(new{schema="chdl.eda.ecp5-comparison-route-stage-measurements.v1",jobId=record.JobId,attemptId=record.AttemptId,jobPlanHash=record.JobPlanHash,stages=record.ComparisonMeasurements},Json)),262144);
            }
            if(!SessionFree(record.JobId))
            {record.Lifecycle="CleanupPending";record.ProcessOutcome="TerminationUnconfirmed";record.Verification="InvalidEvidence";record.Code="TerminationUnconfirmed";pendingLeases[record.JobId]=lease;retainLease=true;}
            else
            {
                record.Lifecycle=result.Lifecycle;record.ProcessOutcome=result.ProcessOutcome;record.Verification=result.Verification;record.Code=result.Code;
                if(StoreVersion==170&&record.Lifecycle=="Completed"&&(record.ComparisonMeasurements!.Count!=5||record.ComparisonMeasurements.Any(m=>m.ElapsedMilliseconds is <0 or >=60000)))
                {record.Lifecycle="Failed";record.Verification="InvalidEvidence";record.Code="ComparisonStageMeasurements";}
                if(record.CancelRequested||cancellationToken.IsCancellationRequested){record.Lifecycle="Cancelled";record.Code="Cancelled";record.Verification="NotVerified";}
                else if(cancel.IsCancellationRequested){record.Lifecycle="Failed";record.Code="JobWallLimit";record.Verification="NotVerified";}
                try
                {
                    CheckBudget(total);Ecp5JobScratch.Check(Path.Combine(Job(record.JobId),"scratch"),ScratchBytes);CheckBudget(total);
                    if(StoreVersion==170&&ComparisonWorkBytes(Job(record.JobId))>WorkBytes)throw Error("CandidateWorkLimit");
                    record.Artifacts=Snapshot(record,result.Allowed,total).ToList();
                    foreach(var p in result.Produced)if(!record.Artifacts.Any(a=>a.LogicalPath==p.LogicalPath&&a.Sha256==p.Sha256&&a.Bytes==p.Bytes))throw Error("ArtifactChanged");
                    if(Footprint(state,total)>StoreBytes)throw Error("StoreLimit");
                }
                catch(EdaJobException e){record.Lifecycle="Failed";record.Code=e.Code;record.Verification=e.Code=="JobWallLimit"?"NotVerified":"InvalidEvidence";record.Artifacts.Clear();}
            }
            if(!retainLease&&!record.CancelRequested&&!cancellationToken.IsCancellationRequested&&ExecutionRemaining(total.ElapsedMilliseconds)==0)
            {record.Lifecycle="Failed";record.Code="JobWallLimit";record.Verification="NotVerified";}
            UpdateComparisonTerminal(state,record);
            try{Save(state,total);}
            catch(EdaJobException e)when(e.Code=="JobWallLimit")
            {
                // No positive result is returned after an observed deadline.
                // Failure-only durability is byte-bounded to the existing 1MiB
                // control record; it grants no additional successful runtime.
                if(!retainLease){record.Lifecycle="Failed";record.Code="JobWallLimit";record.Verification="NotVerified";}
                record.Artifacts.Clear();UpdateComparisonTerminal(state,record);Save(state);
            }
            return StatusOf(record);
        }
        catch{if(!SessionFree(record.JobId)){pendingLeases[record.JobId]=lease;retainLease=true;}throw;}
        finally{if(!retainLease)lease.Dispose();}
    }

    internal Ecp5OwnedJobStatus? Status(Guid jobId)
    {if(!Exists())return null;using var held=Lock(false);var r=ReadState().Jobs.SingleOrDefault(j=>j.JobId==jobId);if(r is null)return null;VerifyOwned(r);return StatusOf(r);}
    internal IReadOnlyList<Ecp5OwnedJobStatus> List(int offset=0,int limit=16)
    {Query(offset,limit);if(!Exists())return [];using var held=Lock(false);var s=ReadState();foreach(var r in s.Jobs)VerifyOwned(r);return s.Jobs.Skip(offset).Take(limit).Select(StatusOf).ToArray();}
    internal IReadOnlyList<Ecp5StageStatus> Stages(Guid jobId)
    {if(!Exists())throw Error("AbsentJob");using var held=Lock(false);var r=ReadState().Jobs.SingleOrDefault(j=>j.JobId==jobId)??throw Error("AbsentJob");VerifyOwned(r);return r.Stages.Select(Copy).ToArray();}
    internal Ecp5OwnedJobStatus? Cancel(Guid jobId)
    {if(!Exists())return null;using var held=Lock(false);var s=ReadState();var r=s.Jobs.SingleOrDefault(j=>j.JobId==jobId);if(r is null)return null;VerifyOwned(r);if(Active(r.Lifecycle)){r.CancelRequested=true;Save(s);}return StatusOf(r);}
    internal int Recover()
    {
        if(!Exists())return 0;using var held=Lock(false);var s=ReadState();int count=0;
        foreach(var r in s.Jobs.Where(j=>Active(j.Lifecycle)))
        {
            VerifyOwned(r);if(!SessionFree(r.JobId))continue;
            if(pendingLeases.TryRemove(r.JobId,out var own))
            {own.Dispose();r.Lifecycle="Failed";r.ProcessOutcome="TerminationUnconfirmed";r.Code="LateCleanupConfirmed";r.Verification="InvalidEvidence";r.Artifacts.Clear();count++;continue;}
            FileStream lease;try{lease=new(Path.Combine(Job(r.JobId),".lease"),FileMode.Open,FileAccess.ReadWrite,FileShare.None);}catch(IOException){continue;}
            using(lease){if(!SessionFree(r.JobId))continue;r.Lifecycle="Interrupted";r.ProcessOutcome="OwnerLost";r.Verification="InvalidEvidence";r.Code="OwnerLostNoReplay";r.Artifacts.Clear();count++;}
        }
        if(count>0){foreach(var r in s.Jobs.Where(j=>!Active(j.Lifecycle)))UpdateComparisonTerminal(s,r);Save(s);}return count;
    }
    internal EdaJobArtifactPage Artifacts(Guid jobId,int offset=0,int limit=16)
    {
        Query(offset,limit);if(!Exists())throw Error("AbsentJob");using var held=Lock(false);var r=ReadState().Jobs.SingleOrDefault(j=>j.JobId==jobId)??throw Error("AbsentJob");VerifyOwned(r);
        if(Active(r.Lifecycle)||r.Artifacts.Count==0)throw Error("EvidenceUnverified");var actual=VerifyArtifactSnapshot(r);
        return new(offset,actual.Count,actual.Skip(offset).Take(limit).ToArray(),offset+(long)limit<actual.Count);
    }
    internal void Cleanup(Guid jobId)
    {
        if(!Exists())return;using var held=Lock(false);var s=ReadState();var r=s.Jobs.SingleOrDefault(j=>j.JobId==jobId);if(r is null)return;VerifyOwned(r);if(Active(r.Lifecycle))throw Error("JobActive");
        var comparisonArchive=StoreVersion==170?VerifyComparisonArchive(s,jobId,CancellationToken.None):null;
        string job=Job(jobId);
        using(var lease=new FileStream(Path.Combine(job,".lease"),FileMode.Open,FileAccess.ReadWrite,FileShare.None))
        using(var session=new FileStream(Path.Combine(job,".session"),FileMode.Open,FileAccess.ReadWrite,FileShare.None))
        {
            var plan=ReadPlan(r);Scan(Path.Combine(job,"work"),profile.AllowedUniverse(plan),StoreBytes,false);Ecp5JobScratch.Check(Path.Combine(job,"scratch"),StoreBytes);CheckTop(r,plan,true);
            if(comparisonArchive is not null)VerifyArchiveSources(r,comparisonArchive,CancellationToken.None);
        }
        Directory.Delete(job,true);s.Jobs.Remove(r);Save(s);
    }

    private bool Exists(){RejectLinks(root);if(File.Exists(root))throw Error("UnownedRoot");return Directory.Exists(root);}
    private void Ensure()
    {
        RejectLinks(root);if(File.Exists(root))throw Error("UnownedRoot");
        if(Directory.Exists(root)&&!File.Exists(Path.Combine(root,"store.json"))&&Directory.EnumerateFileSystemEntries(root).Any(p=>Path.GetFileName(p)!=".lock"))throw Error("UnownedRoot");
        Directory.CreateDirectory(root);using var held=Lock(true);
        if(!File.Exists(Path.Combine(root,"store.json")))
        {if(Directory.EnumerateFileSystemEntries(root).Any(p=>Path.GetFileName(p)!=".lock"))throw Error("UnownedRoot");if(OperatingSystem.IsMacOS())File.SetUnixFileMode(root,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);Directory.CreateDirectory(Path.Combine(root,"jobs"));Save(new(){Version=StoreVersion,Scope=Guid.NewGuid(),OwnerId=options.OwnerId,ConfigurationHash=configurationHash,AttemptLedger=StoreVersion is 167 or 170?[]:null,ComparisonTerminals=StoreVersion==170?[]:null,ComparisonArchives=StoreVersion==170?new():null});}
        _=ReadState();
    }
    private FileStream Lock(bool create)
    {
        RejectLinks(root);string path=Path.Combine(root,".lock");RejectLinks(path);
        if(!create&&(!File.Exists(path)||!File.Exists(Path.Combine(root,"store.json"))))throw Error("UnownedRoot");var watch=Stopwatch.StartNew();
        while(true){try{if(File.Exists(path))Regular(path);return new(path,create?FileMode.OpenOrCreate:FileMode.Open,FileAccess.ReadWrite,FileShare.None);}catch(IOException)when(watch.ElapsedMilliseconds<LockMilliseconds){Thread.Sleep(5);}catch(IOException){throw Error("StoreBusy");}}
    }
    private void ValidateAdmission(State state,Ecp5OwnedAttemptRequest? attempt,Ecp5OwnedTaskInfo info)
    {
        if(StoreVersion==166){if(attempt is not null)throw Error("PhysicalProfile");return;}
        if(StoreVersion==170){ValidateComparisonAdmission(state,attempt,info);return;}
        if(attempt is null)throw Error("RouteAttemptPolicy");var ledger=state.AttemptLedger??throw Error("RouteAttemptLedger");
        if(ledger.Any(a=>a.KeyHash==Hash(Utf8.GetBytes(info.Key))))throw Error("RouteAttemptConsumedNoReplay");
        if(ledger.Any(a=>a.Scope!=attempt.Scope))throw Error("RouteAttemptScopeChanged");
        string[] candidates=attempt.Scope switch
        {"ComponentQualification"=>["A1"],"FixedComparison"=>["A1","B1","A2","B2"],_=>throw Error("RouteAttemptPolicy")};
        if(ledger.Count>=candidates.Length)throw Error("RouteAttemptLimit");
        if(attempt.Candidate!=candidates[ledger.Count])throw Error("RouteAttemptOrder");
    }
    private void ValidateLedger(State state)
    {
        if(StoreVersion==166){if(state.AttemptLedger is not null)throw Error("ControlData");return;}
        if(StoreVersion==170){ValidateComparisonLedger(state);return;}
        var ledger=state.AttemptLedger;if(ledger is null||ledger.Count>4||ledger.Any(a=>a is null)||ledger.Select(a=>a.KeyHash).Distinct(StringComparer.Ordinal).Count()!=ledger.Count||ledger.Select(a=>a.JobId).Distinct().Count()!=ledger.Count)throw Error("RouteAttemptLedger");
        string? scope=ledger.FirstOrDefault()?.Scope;
        string[] expected=scope switch{null=>[],"ComponentQualification"=>["A1"],"FixedComparison"=>["A1","B1","A2","B2"],_=>throw Error("RouteAttemptLedger")};
        if(ledger.Count>expected.Length)throw Error("RouteAttemptLedger");
        for(int n=0;n<ledger.Count;n++)
        {
            var row=ledger[n];if(row.Scope!=scope||row.Candidate!=expected[n]||!ValidHash(row.KeyHash)||!ValidHash(row.JobPlanHash)||row.JobId==Guid.Empty)throw Error("RouteAttemptLedger");
            var job=state.Jobs.SingleOrDefault(j=>j.JobId==row.JobId);if(job is not null&&(job.KeyHash!=row.KeyHash||job.JobPlanHash!=row.JobPlanHash))throw Error("RouteAttemptLedger");
        }
        if(state.Jobs.Any(j=>!ledger.Any(a=>a.JobId==j.JobId&&a.KeyHash==j.KeyHash&&a.JobPlanHash==j.JobPlanHash)))throw Error("RouteAttemptLedger");
    }
    private State ReadState()
    {
        var s=ReadControl<State>(Path.Combine(root,"store.json"),1048576);
        if(s.Version!=StoreVersion||s.OwnerId!=options.OwnerId||s.Scope==Guid.Empty||s.ConfigurationHash!=configurationHash||s.Jobs is null||s.Jobs.Count>MaxJobs||s.Jobs.Any(r=>r is null)||s.Jobs.Select(r=>r.JobId).Distinct().Count()!=s.Jobs.Count||s.Jobs.Select(r=>r.KeyHash).Distinct().Count()!=s.Jobs.Count)throw Error("ForeignStore");
        foreach(var r in s.Jobs)
            if(r.Scope!=s.Scope||r.OwnerId!=s.OwnerId||r.JobId==Guid.Empty||r.AttemptId==Guid.Empty||!profile.ValidName(r.CandidateId)||!ValidHash(r.JobPlanHash)||!ValidHash(r.ContentHash)||!ValidHash(r.KeyHash)||
                (r.Lifecycle is not("Running" or "Completed" or "Failed" or "Cancelled" or "Interrupted" or "CleanupPending")&&!(StoreVersion==170&&r.Lifecycle=="Reserved"))||r.Artifacts is null||r.Artifacts.Count>128||r.Stages is null||r.Stages.Count>5)throw Error("ControlData");
        if(s.Jobs.Count(j=>Active(j.Lifecycle))>1)throw Error("ControlData");
        ValidateLedger(s);
        DirectoryRoot(Path.Combine(root,"jobs"));foreach(string p in Directory.EnumerateFileSystemEntries(root))if(Path.GetFileName(p)is not("store.json" or ".lock" or "jobs")&&!(StoreVersion==170&&Path.GetFileName(p)=="archives"))throw Error("UnknownStoreState");
        foreach(string p in Directory.EnumerateFileSystemEntries(Path.Combine(root,"jobs")))if(!Guid.TryParseExact(Path.GetFileName(p),"D",out var id)||!s.Jobs.Any(j=>j.JobId==id))throw Error("RecoveryRequired");
        if(StoreVersion==170)CheckComparisonArchiveRoot(s);
        return s;
    }
    private JsonElement ReadPlan(Record r)
    {
        var p=CanonicalJson.Parse(Read(Path.Combine(Job(r.JobId),"plan.json"),profile.MaxPlanBytes),profile.MaxPlanBytes);CanonicalJson.VerifyIntegrity(p);
        profile.ValidateStoredPlan(p,r.JobPlanHash,r.OwnerId,r.CandidateId);return p;
    }
    private void VerifyOwned(Record r)
    {
        string job=Job(r.JobId);DirectoryRoot(job);if(ReadControl<Owner>(Path.Combine(job,"owner.json"),262144)!=OwnerOf(r))throw Error("OwnershipLost");
        var plan=ReadPlan(r);Regular(Path.Combine(job,".lease"));Regular(Path.Combine(job,".session"));DirectoryRoot(Path.Combine(job,"work"));DirectoryRoot(Path.Combine(job,"scratch"));CheckTop(r,plan,false);
    }
    private void CheckTop(Record r,JsonElement plan,bool controls)
    {
        var files=new HashSet<string>(["owner.json","plan.json",".lease",".session"],StringComparer.Ordinal);var dirs=new HashSet<string>(["work","scratch"],StringComparer.Ordinal);
        if(StoreVersion==170){dirs.Add("preflight");dirs.Add("controller");}
        foreach(var stage in plan.GetProperty("stages").EnumerateArray())if(stage.GetProperty("executionKind").GetString()=="GuardedProcess")dirs.Add("control-"+stage.GetProperty("id").GetString());
        foreach(string path in Directory.EnumerateFileSystemEntries(Job(r.JobId)))
        {
            string name=Path.GetFileName(path);
            if(files.Contains(name)){Regular(path);if(name is ".lease" or ".session"&&new FileInfo(path).Length!=0)throw Error("ControlData");}
            else if(dirs.Contains(name))
            {
                DirectoryRoot(path);
                if(controls&&name.StartsWith("control-",StringComparison.Ordinal))foreach(string entry in Directory.EnumerateFileSystemEntries(path))
                {Regular(entry);if(Path.GetFileName(entry)is not("guardian.py" or "command.json" or "exit.json" or "exit.tmp"))throw Error("UnownedArtifact");}
            }
            else throw Error("UnownedArtifact");
        }
    }
    private bool SessionFree(Guid id)
    {try{using var held=new FileStream(Path.Combine(Job(id),".session"),FileMode.Open,FileAccess.ReadWrite,FileShare.None);return StoreVersion!=170||PreflightSessionsFree(Job(id));}catch(IOException){return false;}}
    private IReadOnlyList<EdaJobArtifact> Snapshot(Record r,IReadOnlySet<string> allowed,Stopwatch? budget=null)
    {
        CheckBudget(budget);string work=Path.Combine(Job(r.JobId),"work");var actual=Scan(work,allowed,WorkBytes,false);CheckBudget(budget);
        if(actual.Count>128)throw Error("ArtifactLimit");var snapshot=new List<EdaJobArtifact>();
        foreach(var a in actual){CheckBudget(budget);snapshot.Add(a with{Sha256=HashFile(Path.Combine(work,a.LogicalPath),WorkBytes,budget)});}CheckBudget(budget);return snapshot;
    }
    private IReadOnlyList<EdaJobArtifact> VerifyArtifactSnapshot(Record r,Stopwatch? budget=null)
    {
        CheckBudget(budget);var allowed=profile.AllowedUniverse(ReadPlan(r));var actual=Snapshot(r,allowed,budget);
        if(r.Lifecycle=="Completed"&&(r.Verification!=profile.SuccessVerification||!actual.Select(a=>a.LogicalPath).ToHashSet(StringComparer.Ordinal).SetEquals(allowed)))throw Error("EvidenceUnverified");
        if(JsonSerializer.Serialize(actual,Json)!=JsonSerializer.Serialize(r.Artifacts,Json))throw Error("ArtifactChanged");return actual;
    }
    private long Footprint(State s,Stopwatch? budget=null)
    {
        long bytes=0;int entries=0;
        void Entry(string p){CheckBudget(budget);RejectLinks(p);if(++entries>16384)throw Error("StoreLimit");}
        void FileBytes(string p){CheckBudget(budget);Regular(p);bytes=checked(bytes+new FileInfo(p).Length);}
        void Walk(string p,int depth){if(depth>32)throw Error("StoreLimit");foreach(string e in Directory.EnumerateFileSystemEntries(p)){Entry(e);if(Directory.Exists(e))Walk(e,depth+1);else FileBytes(e);}}
        DirectoryRoot(root);var seen=new HashSet<Guid>();
        foreach(string p in Directory.EnumerateFileSystemEntries(root))
        {
            Entry(p);string name=Path.GetFileName(p);
            if(name is "store.json" or ".lock")FileBytes(p);
            else if(name=="jobs")
            {
                DirectoryRoot(p);foreach(string job in Directory.EnumerateFileSystemEntries(p))
                {
                    Entry(job);DirectoryRoot(job);if(!Guid.TryParseExact(Path.GetFileName(job),"D",out var id))throw Error("RecoveryRequired");
                    var r=s.Jobs.SingleOrDefault(j=>j.JobId==id)??throw Error("RecoveryRequired");seen.Add(id);VerifyOwned(r);
                    // Never recurse into an active writer's work/scratch/control.
                    // Immutable plan bytes are outside the dynamic reservation.
                    if(Active(r.Lifecycle))bytes=checked(bytes+ReservedBytes+Read(Path.Combine(job,"plan.json"),profile.MaxPlanBytes).LongLength);
                    else{CheckTop(r,ReadPlan(r),true);Walk(job,2);}
                }
            }
            else if(StoreVersion==170&&name=="archives"){DirectoryRoot(p);Walk(p,1);}
            else throw Error("UnknownStoreState");
        }
        if(seen.Count!=s.Jobs.Count)throw Error("OwnershipLost");CheckBudget(budget);return bytes;
    }
    private byte[] WrapPhysical(object value)=>Utf8.GetBytes(CanonicalJson.Canonical(CanonicalJson.Seal(CanonicalJson.Parse(JsonSerializer.Serialize(new{schema=ControlSchema,payload=value},Json)))));
    private T ReadControl<T>(string path,int max)
    {
        try{var p=CanonicalJson.Parse(Read(path,max),max);CanonicalJson.VerifyIntegrity(p);if(p.EnumerateObject().Count()!=3||p.GetProperty("schema").GetString()!=ControlSchema)throw Error("PhysicalControlVersion");
            var payload=p.GetProperty("payload");if(StoreVersion==166&&typeof(T)==typeof(State)&&payload.TryGetProperty("attemptLedger",out _))throw Error("ControlData");
            if(StoreVersion!=170&&typeof(T)==typeof(State)&&new[]{"comparisonTerminals","comparisonArchives","finalistSelection"}.Any(name=>payload.TryGetProperty(name,out _)))throw Error("ControlData");
            if(StoreVersion!=170&&typeof(T)==typeof(State)&&payload.GetProperty("jobs").EnumerateArray().Any(j=>new[]{"comparisonMeasurements","preflightBytes","preflightProofHash","preflightFiles"}.Any(name=>j.TryGetProperty(name,out _))))throw Error("ControlData");
            return JsonSerializer.Deserialize<T>(payload,Json)??throw Error("ControlData");}
        catch(Exception e)when(e is JsonException or InvalidOperationException or ProtocolContractException){throw Error("ControlData");}
    }
    private void Save(State s,Stopwatch? budget=null)
    {CheckBudget(budget);byte[] bytes=WrapPhysical(s);CheckBudget(budget);Atomic(Path.Combine(root,"store.json"),bytes,1048576);CheckBudget(budget);}
    private string HashFile(string path,long max,Stopwatch? budget)
    {
        CheckBudget(budget);Regular(path);using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(file.Length>max)throw Error("FileLimit");using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);byte[] buffer=new byte[8192];long bytes=0;int count;
        while(true){CheckBudget(budget);count=file.Read(buffer);CheckBudget(budget);if(count==0)break;bytes=checked(bytes+count);if(bytes>max)throw Error("FileLimit");hash.AppendData(buffer,0,count);}
        Regular(path);CheckBudget(budget);return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }
    private int ExecutionRemaining(long elapsed)=>Remaining(ExecutionMilliseconds,elapsed);
    private int FinalizationRemaining(long elapsed)=>Remaining(JobWallMilliseconds,elapsed);
    private void RequireJobTime(long elapsed){if(FinalizationRemaining(elapsed)==0)throw Error("JobWallLimit");}
    private static int Remaining(int deadline,long elapsed)=>elapsed<0?throw Error("JobClock"):elapsed>=deadline?0:deadline-(int)elapsed;
    private void CheckBudget(Stopwatch? budget){if(budget is not null)RequireJobTime(budget.ElapsedMilliseconds);}
    private string Job(Guid id){if(id==Guid.Empty)throw Error("JobIdentity");return Path.Combine(root,"jobs",id.ToString("D"));}
    private static void DirectoryRoot(string path){RejectLinks(path);if(!Directory.Exists(path))throw Error("UnownedFile");}
    private void Query(int offset,int limit){if(offset<0||limit<1||limit>profile.QueryLimit)throw Error("QueryLimit");}
    private static bool Active(string lifecycle)=>lifecycle is "Running" or "CleanupPending" or "Reserved";
    private static bool ValidHash(string? s)=>s is{Length:64}&&s.All(c=>char.IsAsciiHexDigit(c)&&!char.IsAsciiLetterUpper(c));
    private static void Key(string s){if(s is null||s.Length is <1 or >128||s.Any(char.IsControl))throw Error("TaskIdentity");}
    private static Ecp5StageStatus Copy(Ecp5StageStatus s)=>s with{Outputs=s.Outputs.ToArray(),Artifacts=s.Artifacts is null?null:Array.AsReadOnly(s.Artifacts.ToArray())};
    private static Owner OwnerOf(Record r)=>new(r.Scope,r.OwnerId,r.JobId,r.AttemptId,r.JobPlanHash,r.KeyHash,r.ContentHash,r.PreviousJobId,r.CandidateId);
    private Ecp5OwnedJobStatus StatusOf(Record r)
    {var flags=profile.StatusFlags(r.Lifecycle,r.Verification,r.Stages,r.Artifacts);return new(r.OwnerId,r.JobId,r.AttemptId,r.CandidateId,r.PreviousJobId,r.JobPlanHash,r.Lifecycle,r.ProcessOutcome,r.Verification,r.Code,r.ExitCode,r.Stages.Count,r.Artifacts.Count,flags.TimingEvaluated,flags.BitstreamProduced);}
    private sealed record Owner(Guid Scope,string OwnerId,Guid JobId,Guid AttemptId,string JobPlanHash,string KeyHash,string ContentHash,Guid? PreviousJobId,string CandidateId);
    private sealed class State
    {
        public int Version{get;set;}=166;public Guid Scope{get;set;}public string OwnerId{get;set;}="";public string ConfigurationHash{get;set;}="";public List<Record> Jobs{get;set;}=[];
        [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]public List<Ecp5OwnedAttemptEntry>? AttemptLedger{get;set;}
        [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]public List<Ecp5OwnedComparisonTerminal>? ComparisonTerminals{get;set;}
        [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]public Dictionary<Guid,string>? ComparisonArchives{get;set;}
        [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]public Ecp5OwnedComparisonSelection? FinalistSelection{get;set;}
    }
    private sealed class Record
    {
        public Guid Scope{get;set;}public string OwnerId{get;set;}="";public Guid JobId{get;set;}public Guid AttemptId{get;set;}public string CandidateId{get;set;}="";public Guid? PreviousJobId{get;set;}
        public string JobPlanHash{get;set;}="";public string ContentHash{get;set;}="";public string KeyHash{get;set;}="";
        public string Lifecycle{get;set;}="";public string ProcessOutcome{get;set;}="";public string Verification{get;set;}="";public string Code{get;set;}="";public int? ExitCode{get;set;}public bool CancelRequested{get;set;}
        public List<EdaJobArtifact> Artifacts{get;set;}=[];public List<Ecp5StageStatus> Stages{get;set;}=[];
        [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]public List<Ecp5PhysicalComparisonStageMeasurement>? ComparisonMeasurements{get;set;}
        [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]public long? PreflightBytes{get;set;}
        [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]public string? PreflightProofHash{get;set;}
        [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]public Dictionary<string,string>? PreflightFiles{get;set;}
    }
}
