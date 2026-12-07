using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using CSharpHDL.Protocol;
using static CSharpHDL.Eda.EdaJobFiles;

namespace CSharpHDL.Eda;

/// <summary>Explicit reviewed native/controlled job service. Construction and queries never start work.</summary>
public sealed class Ecp5LocalJobs
{
    private readonly Ecp5JobOptions options;
    private readonly string root,configurationHash;
    private readonly ConcurrentDictionary<Guid,FileStream> pendingLeases=new();
    /// <summary>Completed guarded-stage observation; callbacks cannot replace input/output verification.</summary>
    public event Action<Ecp5StageEvent>? StageCompleted;
    public Ecp5LocalJobs(Ecp5JobOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if(!Path.IsPathFullyQualified(options.Root)||!Path.IsPathFullyQualified(options.PythonExecutable)||!ValidHash(options.PythonHash)||!Name(options.OwnerId)||
            options.Policy is not{ParallelJobs:>=1 and <=2,MaxJobs:>=1 and <=16,StoreBytes:>=1048576 and <=1073741824,AggregateMemoryBytes:>=16777216 and <=17179869184,AggregateProcesses:>=2 and <=32,LockMilliseconds:>=1 and <=5000})throw Error("Configuration");
        this.options=options;root=Path.GetFullPath(options.Root);
        configurationHash=CanonicalJson.Hash(CanonicalJson.Parse(JsonSerializer.Serialize(new{schema="chdl.eda.ecp5-store-configuration.v1",ownerId=options.OwnerId,
            rootHash=Ecp5BoardBinding.HashText(root),pythonPathHash=Ecp5BoardBinding.HashText(options.PythonExecutable),options.PythonHash,registrationHash=options.Registration?.Identity,options.Policy},Json)));
    }
    public Ecp5SelectedTask Accept(Ecp5OfflineInput input,string independentlyRetainedRequestHash,string idempotencyKey,
        string requestedScope,Ecp5ExecutionLimits executionLimits)
    {
        Key(idempotencyKey);if(options.Registration is null)throw Error("SelectedRegistrationMissing");
        var passive=Ecp5OfflinePlanner.Generate(input,independentlyRetainedRequestHash);
        var executable=Ecp5ExecutablePlan.Generate(passive,options.Registration,requestedScope,executionLimits,options.Policy);
        return new(input,independentlyRetainedRequestHash,passive,executable,idempotencyKey,requestedScope,executionLimits,null);
    }
    /// <summary>Trusted local qualification workers only; cannot emit a native/timing/physical success.</summary>
    public Ecp5SelectedTask AcceptControlled(EdaLocalWorker worker,string idempotencyKey,Ecp5ControlledLimits limits)
    {
        Key(idempotencyKey);ValidateControlledWorker(worker);
        worker=worker with{Arguments=worker.Arguments.ToArray(),TrustedFiles=worker.TrustedFiles?.ToDictionary(p=>p.Key,p=>p.Value,StringComparer.Ordinal)};
        var execution=new Ecp5ExecutionLimits(limits.WallMilliseconds,limits.Processes,Math.Max(4096,limits.StorageBytes));
        var plan=Ecp5ExecutablePlan.Controlled(options.OwnerId,worker,limits,execution,options.Policy);
        return new(null,"not-applicable",null,plan,idempotencyKey,"ControlledLifecycle",execution,null,worker);
    }
    public Ecp5SelectedTask Retry(Guid oldJob,Ecp5SelectedTask freshTask,string newKey)
    {
        Key(newKey);var prior=Status(oldJob)??throw Error("AbsentJob");if(Active(prior.Lifecycle)||newKey==freshTask.Key)throw Error("RetryState");
        return new(freshTask.Input,freshTask.RequestHash,freshTask.Passive,freshTask.Executable,newKey,freshTask.Scope,freshTask.Limits,oldJob,freshTask.ControlledWorker);
    }
    public void Resume(Guid jobId)=>throw Error("CheckpointUnsupported");
    public async Task<Ecp5JobStatus> StartAsync(Ecp5SelectedTask task,CancellationToken cancellationToken=default)
    {
        ArgumentNullException.ThrowIfNull(task);cancellationToken.ThrowIfCancellationRequested();var total=Stopwatch.StartNew();
        using var admission=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);admission.CancelAfter(task.Limits.JobWallMilliseconds);
        await Task.Run(()=>Revalidate(task,admission.Token),admission.Token);
        int remaining=task.Limits.JobWallMilliseconds-(int)Math.Min(int.MaxValue,total.ElapsedMilliseconds);if(remaining<1)throw Error("AdmissionTimeLimit");
        var budget=Budget(task);if(budget.Memory>options.Policy.AggregateMemoryBytes||task.Limits.StageProcesses>options.Policy.AggregateProcesses||budget.Reserve>options.Policy.StoreBytes)throw Error("HostLimitsUnsupported");
        Ensure();Record record;FileStream lease;
        using(var held=Lock(true))
        {
            var state=ReadState();var existing=state.Jobs.SingleOrDefault(j=>j.KeyHash==Ecp5BoardBinding.HashText(task.Key));
            if(existing is not null)
            {if(existing.ContentHash!=task.ContentHash)throw Error("IdempotencyConflict");VerifyOwned(existing);if(!Active(existing.Lifecycle)&&existing.Artifacts.Count>0)VerifyArtifactSnapshot(existing);return StatusOf(existing);}
            if(state.Jobs.Count>=options.Policy.MaxJobs)throw Error("RetentionLimit");
            var active=state.Jobs.Where(j=>Active(j.Lifecycle)).ToArray();
            if(active.Length>=options.Policy.ParallelJobs||active.Sum(j=>j.MemoryBytes)+budget.Memory>options.Policy.AggregateMemoryBytes||active.Sum(j=>j.Processes)+task.Limits.StageProcesses>options.Policy.AggregateProcesses)throw Error("ResourceBusy");
            long planBytes=Encoding.UTF8.GetByteCount(task.Executable.Data.GetRawText())+(task.Passive is null?0L:Encoding.UTF8.GetByteCount(task.Passive.Data.GetRawText()));
            if(checked(Footprint(state)+budget.Reserve+planBytes)>options.Policy.StoreBytes)throw Error("StoreReserve");
            if(task.Previous is Guid previous&&!state.Jobs.Any(j=>j.JobId==previous&&!Active(j.Lifecycle)))throw Error("RetryState");
            string owner=task.Passive is null?options.OwnerId:Request(task.Passive).GetProperty("ownerId").GetString()!;
            if(owner!=options.OwnerId)throw Error("ForeignOwner");
            string candidate=task.Passive is null?task.Executable.Data.GetProperty("candidateId").GetString()!:Request(task.Passive).GetProperty("candidateId").GetString()!;
            record=new(){Scope=state.Scope,OwnerId=options.OwnerId,JobId=Guid.NewGuid(),AttemptId=Guid.NewGuid(),CandidateId=candidate,PreviousJobId=task.Previous,
                PassivePlanHash=task.Passive?.Identity??"not-applicable",JobPlanHash=task.Executable.Identity,ContentHash=task.ContentHash,KeyHash=Ecp5BoardBinding.HashText(task.Key),RequestedScope=task.Scope,
                Lifecycle="Running",ProcessOutcome="Pending",Verification="Pending",Code="Accepted",MemoryBytes=budget.Memory,Processes=task.Limits.StageProcesses,ReservedBytes=budget.Reserve,
                StorageBytes=budget.Storage,ScratchBytes=task.Limits.ScratchBytes,TerminateMilliseconds=budget.Terminate,MaxArtifacts=task.Limits.MaxArtifacts,MaxQueryItems=task.Limits.MaxQueryItems};
            string job=Job(record.JobId);Directory.CreateDirectory(job);Directory.CreateDirectory(Path.Combine(job,"work"));Directory.CreateDirectory(Path.Combine(job,"scratch"));
            Atomic(Path.Combine(job,"owner.json"),Wrap(OwnerOf(record)));
            Atomic(Path.Combine(job,"executable.json"),Encoding.UTF8.GetBytes(task.Executable.Data.GetRawText()),2097152);
            if(task.Passive is not null)Atomic(Path.Combine(job,"passive.json"),Encoding.UTF8.GetBytes(task.Passive.Data.GetRawText()),Ecp5OfflinePlanner.MaxPlanBytes);
            using(var session=new FileStream(Path.Combine(job,".session"),FileMode.CreateNew,FileAccess.ReadWrite,FileShare.ReadWrite)){}
            lease=new FileStream(Path.Combine(job,".lease"),FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None);state.Jobs.Add(record);
            try{Save(state);}catch{lease.Dispose();throw;}
        }
        Ecp5PipelineResult? result=null;bool retainLease=false;
        try
        {
            using var cancel=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            remaining=task.Limits.JobWallMilliseconds-(int)Math.Min(int.MaxValue,total.ElapsedMilliseconds);
            if(remaining<1)cancel.Cancel();else cancel.CancelAfter(remaining);
            void Observed(Ecp5StageStatus stage)
            {
                using(var held=Lock(false))
                {var current=ReadState();var r=current.Jobs.Single(j=>j.JobId==record.JobId);VerifyOwned(r);if(r.Stages.Any(s=>s.StageId==stage.StageId))throw Error("DuplicateStage");r.Stages.Add(stage);Save(current);}
                var copy=stage with{Outputs=stage.Outputs.ToArray(),Artifacts=stage.Artifacts is null?null:Array.AsReadOnly(stage.Artifacts.ToArray())};
                StageCompleted?.Invoke(new(record.JobId,record.AttemptId,copy));
            }
            var running=Task.Run(()=>Ecp5PipelineWorker.ExecuteAsync(options,task,record.JobId,record.AttemptId,Job(record.JobId),cancel.Token,Observed),CancellationToken.None);
            try
            {
                while(!running.IsCompleted)
                {
                    await Task.WhenAny(running,Task.Delay(20));
                    using var held=Lock(false);var r=ReadState().Jobs.Single(j=>j.JobId==record.JobId);VerifyOwned(r);if(r.CancelRequested)cancel.Cancel();
                }
            }
            finally{if(!running.IsCompleted)cancel.Cancel();result=await running;}
            using var finalLock=Lock(false);var state=ReadState();record=state.Jobs.Single(j=>j.JobId==record.JobId);VerifyOwned(record);
            if(!SessionFree(record.JobId))
            {record.Lifecycle="CleanupPending";record.ProcessOutcome="TerminationUnconfirmed";record.Verification="InvalidEvidence";record.Code="TerminationUnconfirmed";pendingLeases[record.JobId]=lease;retainLease=true;}
            else
            {
                record.Lifecycle=result.Lifecycle;record.ProcessOutcome=result.ProcessOutcome;record.Verification=result.Verification;record.Code=result.Code;record.ExitCode=result.ExitCode;record.Stages=result.Stages.ToList();
                if(record.CancelRequested||cancellationToken.IsCancellationRequested)
                {record.Lifecycle="Cancelled";record.Code="Cancelled";record.Verification="NotVerified";}
                else if(cancel.IsCancellationRequested)
                {record.Lifecycle="Failed";record.Code="JobWallLimit";record.Verification="NotVerified";}
                try
                {
                    Ecp5JobScratch.Check(Path.Combine(Job(record.JobId),"scratch"),record.ScratchBytes);
                    var actual=Scan(Path.Combine(Job(record.JobId),"work"),result.Allowed,record.StorageBytes,false);
                    if(actual.Count>record.MaxArtifacts)throw Error("ArtifactLimit");
                    record.Artifacts=actual.Select(a=>a with{Sha256=Hash(Read(Path.Combine(Job(record.JobId),"work",a.LogicalPath),record.StorageBytes))}).ToList();
                    foreach(var produced in result.Produced)
                        if(!record.Artifacts.Any(a=>a.LogicalPath==produced.LogicalPath&&a.Bytes==produced.Bytes&&a.Sha256==produced.Sha256))throw Error("ArtifactChanged");
                    if(Footprint(state)>options.Policy.StoreBytes)throw Error("StoreLimit");
                }
                catch(EdaJobException e){record.Code=e.Code;record.Verification="InvalidEvidence";record.Artifacts.Clear();}
            }
            if(!retainLease&&!record.CancelRequested&&!cancellationToken.IsCancellationRequested&&total.ElapsedMilliseconds>=task.Limits.JobWallMilliseconds)
            {record.Lifecycle="Failed";record.Code="JobWallLimit";record.Verification="NotVerified";}
            Save(state);return StatusOf(record);
        }
        catch
        {
            if(!SessionFree(record.JobId)){pendingLeases[record.JobId]=lease;retainLease=true;}
            throw;
        }
        finally{if(!retainLease)lease.Dispose();}
    }
    public Ecp5JobStatus? Status(Guid jobId)
    {if(!Exists())return null;using var held=Lock(false);var r=ReadState().Jobs.SingleOrDefault(j=>j.JobId==jobId);if(r is null)return null;VerifyOwned(r);return StatusOf(r);}
    public IReadOnlyList<Ecp5JobStatus> List(int offset=0,int limit=16)
    {if(offset<0||limit is <1 or >64)throw Error("QueryLimit");if(!Exists())return [];using var held=Lock(false);var state=ReadState();foreach(var r in state.Jobs)VerifyOwned(r);return state.Jobs.Skip(offset).Take(limit).Select(StatusOf).ToArray();}
    public IReadOnlyList<Ecp5StageStatus> Stages(Guid jobId)
    {if(!Exists())throw Error("AbsentJob");using var held=Lock(false);var r=ReadState().Jobs.SingleOrDefault(j=>j.JobId==jobId)??throw Error("AbsentJob");VerifyOwned(r);return r.Stages.Select(s=>s with{Outputs=s.Outputs.ToArray(),Artifacts=s.Artifacts?.ToArray()}).ToArray();}
    public Ecp5JobStatus? Cancel(Guid jobId)
    {if(!Exists())return null;using var held=Lock(false);var state=ReadState();var r=state.Jobs.SingleOrDefault(j=>j.JobId==jobId);if(r is null)return null;VerifyOwned(r);if(Active(r.Lifecycle)){r.CancelRequested=true;Save(state);}return StatusOf(r);}
    public int Recover()
    {
        if(!Exists())return 0;using var held=Lock(false);var state=ReadState();int count=0;
        foreach(var r in state.Jobs.Where(j=>Active(j.Lifecycle)))
        {
            VerifyOwned(r);if(!SessionFree(r.JobId))continue;
            if(pendingLeases.TryRemove(r.JobId,out var ownLease))
            {ownLease.Dispose();r.Lifecycle="Failed";r.Verification="InvalidEvidence";r.ProcessOutcome="TerminationUnconfirmed";r.Code="LateCleanupConfirmed";r.Artifacts.Clear();count++;continue;}
            FileStream lease;try{lease=new FileStream(Path.Combine(Job(r.JobId),".lease"),FileMode.Open,FileAccess.ReadWrite,FileShare.None);}catch(IOException){continue;}
            using(lease){if(!SessionFree(r.JobId))continue;r.Lifecycle="Interrupted";r.ProcessOutcome="OwnerLost";r.Verification="InvalidEvidence";r.Code="OwnerLostNoReplay";r.Artifacts.Clear();count++;}
        }
        if(count>0)Save(state);return count;
    }
    public EdaJobArtifactPage Artifacts(Guid jobId,int offset=0,int limit=16)
    {
        if(offset<0||limit is <1 or >64)throw Error("QueryLimit");if(!Exists())throw Error("AbsentJob");using var held=Lock(false);var r=ReadState().Jobs.SingleOrDefault(j=>j.JobId==jobId)??throw Error("AbsentJob");VerifyOwned(r);
        if(Active(r.Lifecycle)||r.Artifacts.Count==0)throw Error("EvidenceUnverified");if(limit>r.MaxQueryItems)throw Error("QueryLimit");
        var actual=VerifyArtifactSnapshot(r);
        return new(offset,actual.Count,actual.Skip(offset).Take(limit).ToArray(),offset+(long)limit<actual.Count);
    }
    public void Cleanup(Guid jobId)
    {
        if(!Exists())return;using var held=Lock(false);var state=ReadState();var r=state.Jobs.SingleOrDefault(j=>j.JobId==jobId);if(r is null)return;VerifyOwned(r);if(Active(r.Lifecycle))throw Error("JobActive");
        string job=Job(jobId);using(var lease=new FileStream(Path.Combine(job,".lease"),FileMode.Open,FileAccess.ReadWrite,FileShare.None))
        using(var session=new FileStream(Path.Combine(job,".session"),FileMode.Open,FileAccess.ReadWrite,FileShare.None))
        {
            var executable=Ecp5ExecutablePlan.ParseStored(Encoding.UTF8.GetString(Read(Path.Combine(job,"executable.json"),2097152)),r.JobPlanHash);
            var allowed=Ecp5PipelineWorker.AllowedUniverse(executable,r.PassivePlanHash=="not-applicable"?null:CanonicalJson.Parse(Read(Path.Combine(job,"passive.json"),Ecp5OfflinePlanner.MaxPlanBytes),Ecp5OfflinePlanner.MaxPlanBytes));
            // A quota failure may leave bounded owned partial files above its
            // execution allowance. Cleanup retains the global store scan cap.
            Scan(Path.Combine(job,"work"),allowed,options.Policy.StoreBytes,false);Ecp5JobScratch.Check(Path.Combine(job,"scratch"),options.Policy.StoreBytes);
            var tops=new HashSet<string>(["owner.json","executable.json",".lease",".session","work","scratch"],StringComparer.Ordinal);if(r.PassivePlanHash!="not-applicable")tops.Add("passive.json");
            foreach(var stage in executable.Data.GetProperty("stages").EnumerateArray())tops.Add("control-"+stage.GetProperty("id").GetString());
            foreach(string path in Directory.EnumerateFileSystemEntries(job))
            {
                string name=Path.GetFileName(path);if(!tops.Contains(name))throw Error("UnownedArtifact");
                if(name.StartsWith("control-",StringComparison.Ordinal))
                {RejectLinks(path);foreach(string file in Directory.EnumerateFileSystemEntries(path)){Regular(file);if(Path.GetFileName(file)is not("guardian.py" or "task.json" or "command.json" or "exit.json" or "exit.tmp"))throw Error("UnownedArtifact");}}
            }
        }
        Directory.Delete(job,true);state.Jobs.Remove(r);Save(state);
    }
    private void Revalidate(Ecp5SelectedTask task,CancellationToken token)
    {
        Ecp5ExecutablePlan.ValidateLimits(task.Limits);
        if(Ecp5JobRegistration.FileHash(options.PythonExecutable,134217728,token)!=options.PythonHash)throw Error("ExecutableChanged");
        if(task.ControlledWorker is{ } worker)
        {
            ValidateControlledWorker(worker);if(Ecp5JobRegistration.FileHash(worker.Executable,134217728,token)!=worker.ExecutableHash)throw Error("ExecutableChanged");
            foreach(var p in worker.TrustedFiles??new Dictionary<string,string>())if(Ecp5JobRegistration.FileHash(p.Key,1048576,token)!=p.Value)throw Error("WorkerInputChanged");
            var limits=JsonSerializer.Deserialize<Ecp5ControlledLimits>(task.Executable.Data.GetProperty("controlledLimits").GetRawText(),Json)??throw Error("ControlledLimits");
            if(Ecp5ExecutablePlan.Controlled(options.OwnerId,worker,limits,task.Limits,options.Policy).Identity!=task.Executable.Identity)throw Error("StaleExecutablePlan");
            return;
        }
        if(options.Registration is null||task.Input is null||task.Passive is null)throw Error("SelectedRegistrationMissing");
        Ecp5OfflinePlanner.ValidateForInputs(task.Passive,task.Input,task.RequestHash,token);
        if(Ecp5ExecutablePlan.Generate(task.Passive,options.Registration,task.Scope,task.Limits,options.Policy).Identity!=task.Executable.Identity)throw Error("StaleExecutablePlan");
        if(Request(task.Passive).GetProperty("ownerId").GetString()!=options.OwnerId)throw Error("ForeignOwner");
        options.Registration.Validate(task.Passive,token);
    }
    private static (long Memory,long Storage,int Terminate,long Reserve) Budget(Ecp5SelectedTask task)
    {
        var l=task.ControlledWorker is null?task.Passive!.Data.GetProperty("stages")[0].GetProperty("limits"):task.Executable.Data.GetProperty("controlledLimits");bool controlled=task.ControlledWorker is not null;
        long memory=l.GetProperty(controlled?"memoryBytes":"maxProcessRssBytes").GetInt64(),storage=l.GetProperty("storageBytes").GetInt64();
        int terminate=l.GetProperty(controlled?"terminateMilliseconds":"maxTerminateMilliseconds").GetInt32();
        long streams=controlled?l.GetProperty("stdoutBytes").GetInt64()+l.GetProperty("stderrBytes").GetInt64():l.GetProperty("maxToolStdoutBytes").GetInt64()+l.GetProperty("maxToolStderrBytes").GetInt64();
        return(memory,storage,terminate,checked(storage+task.Limits.ScratchBytes+streams+2097152));
    }
    private bool Exists(){RejectLinks(root);return Directory.Exists(root);}
    private void Ensure()
    {
        RejectLinks(root);if(File.Exists(root))throw Error("UnownedRoot");if(Directory.Exists(root)&&!File.Exists(Path.Combine(root,"store.json"))&&Directory.EnumerateFileSystemEntries(root).Any(p=>Path.GetFileName(p)!=".lock"))throw Error("UnownedRoot");
        Directory.CreateDirectory(root);using var held=Lock(true);
        if(!File.Exists(Path.Combine(root,"store.json")))
        {if(Directory.EnumerateFileSystemEntries(root).Any(p=>Path.GetFileName(p)!=".lock"))throw Error("UnownedRoot");if(OperatingSystem.IsMacOS())File.SetUnixFileMode(root,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);Directory.CreateDirectory(Path.Combine(root,"jobs"));Save(new(){Scope=Guid.NewGuid(),OwnerId=options.OwnerId,ConfigurationHash=configurationHash});}
        _=ReadState();
    }
    private FileStream Lock(bool create)
    {
        RejectLinks(root);string path=Path.Combine(root,".lock");RejectLinks(path);if(!create&&(!File.Exists(path)||!File.Exists(Path.Combine(root,"store.json"))))throw Error("UnownedRoot");var clock=Stopwatch.StartNew();
        while(true){try{if(File.Exists(path))Regular(path);return new(path,create?FileMode.OpenOrCreate:FileMode.Open,FileAccess.ReadWrite,FileShare.None);}catch(IOException)when(clock.ElapsedMilliseconds<options.Policy.LockMilliseconds){Thread.Sleep(5);}catch(IOException){throw Error("StoreBusy");}}
    }
    private State ReadState()
    {
        var state=ReadWrapped<State>(Path.Combine(root,"store.json"),1048576);
        if(state.Version!=160||state.OwnerId!=options.OwnerId||state.Scope==Guid.Empty||state.ConfigurationHash!=configurationHash||state.Jobs is null||state.Jobs.Count>options.Policy.MaxJobs||state.Jobs.Any(j=>j is null)||state.Jobs.Select(j=>j.JobId).Distinct().Count()!=state.Jobs.Count||state.Jobs.Select(j=>j.KeyHash).Distinct().Count()!=state.Jobs.Count)throw Error("ForeignStore");
        foreach(var r in state.Jobs)
            if(r.Scope!=state.Scope||r.OwnerId!=state.OwnerId||r.JobId==Guid.Empty||r.AttemptId==Guid.Empty||!Name(r.CandidateId)||!ValidHash(r.JobPlanHash)||!ValidHash(r.KeyHash)||!ValidHash(r.ContentHash)||r.PassivePlanHash!="not-applicable"&&!ValidHash(r.PassivePlanHash)||
                r.RequestedScope is not("ControlledLifecycle" or "SynthesisOnly" or "FullPipeline")||r.Lifecycle is not("Running" or "Completed" or "Failed" or "Cancelled" or "Interrupted" or "CleanupPending")||r.Artifacts is null||r.Artifacts.Count>128||r.Stages is null||r.Stages.Count>6||r.MemoryBytes<1||r.MemoryBytes>options.Policy.AggregateMemoryBytes||r.Processes is <2 or >16||r.ReservedBytes<1||r.ReservedBytes>options.Policy.StoreBytes||r.StorageBytes<4096||r.StorageBytes>options.Policy.StoreBytes||r.ScratchBytes<4096||r.TerminateMilliseconds is <1 or >10000||r.MaxArtifacts is <1 or >128||r.MaxQueryItems is <1 or >64)throw Error("ControlData");
        RejectLinks(Path.Combine(root,"jobs"));foreach(string p in Directory.EnumerateFileSystemEntries(root))if(Path.GetFileName(p)is not("store.json" or ".lock" or "jobs"))throw Error("UnknownStoreState");
        foreach(string p in Directory.EnumerateFileSystemEntries(Path.Combine(root,"jobs")))if(!Guid.TryParseExact(Path.GetFileName(p),"D",out var id)||!state.Jobs.Any(j=>j.JobId==id))throw Error("RecoveryRequired");return state;
    }
    private void VerifyOwned(Record r)
    {
        string job=Job(r.JobId);RejectLinks(job);if(ReadWrapped<Owner>(Path.Combine(job,"owner.json"))!=OwnerOf(r))throw Error("OwnershipLost");
        var executable=Ecp5ExecutablePlan.ParseStored(Encoding.UTF8.GetString(Read(Path.Combine(job,"executable.json"),2097152)),r.JobPlanHash);
        if(executable.Data.GetProperty("requestedScope").GetString()!=r.RequestedScope||(r.PassivePlanHash=="not-applicable")!=(executable.Data.GetProperty("executionClass").GetString()=="ControlledLifecycle"))throw Error("StoredExecutablePlan");
        var execution=executable.Data.GetProperty("executionLimits");
        if(execution.GetProperty("stageProcesses").GetInt32()!=r.Processes||execution.GetProperty("scratchBytes").GetInt64()!=r.ScratchBytes||execution.GetProperty("maxArtifacts").GetInt32()!=r.MaxArtifacts||execution.GetProperty("maxQueryItems").GetInt32()!=r.MaxQueryItems)throw Error("StoredReservationChanged");
        if(r.PassivePlanHash!="not-applicable")
        {var passive=CanonicalJson.Parse(Read(Path.Combine(job,"passive.json"),Ecp5OfflinePlanner.MaxPlanBytes),Ecp5OfflinePlanner.MaxPlanBytes);CanonicalJson.VerifyIntegrity(passive);if(CanonicalJson.Hash(passive,"recordIntegrity")!=r.PassivePlanHash)throw Error("StoredPassivePlanChanged");
            var limits=passive.GetProperty("stages")[0].GetProperty("limits");if(limits.GetProperty("maxProcessRssBytes").GetInt64()!=r.MemoryBytes||limits.GetProperty("storageBytes").GetInt64()!=r.StorageBytes||limits.GetProperty("maxTerminateMilliseconds").GetInt32()!=r.TerminateMilliseconds||r.ReservedBytes!=checked(r.StorageBytes+r.ScratchBytes+limits.GetProperty("maxToolStdoutBytes").GetInt64()+limits.GetProperty("maxToolStderrBytes").GetInt64()+2097152))throw Error("StoredReservationChanged");}
        else{var limits=executable.Data.GetProperty("controlledLimits");if(limits.GetProperty("memoryBytes").GetInt64()!=r.MemoryBytes||limits.GetProperty("storageBytes").GetInt64()!=r.StorageBytes||limits.GetProperty("terminateMilliseconds").GetInt32()!=r.TerminateMilliseconds||r.ReservedBytes!=checked(r.StorageBytes+r.ScratchBytes+limits.GetProperty("stdoutBytes").GetInt64()+limits.GetProperty("stderrBytes").GetInt64()+2097152))throw Error("StoredReservationChanged");}
        Regular(Path.Combine(job,".lease"));Regular(Path.Combine(job,".session"));RejectLinks(Path.Combine(job,"work"));RejectLinks(Path.Combine(job,"scratch"));
    }
    private bool SessionFree(Guid id)
    {try{using var held=new FileStream(Path.Combine(Job(id),".session"),FileMode.Open,FileAccess.ReadWrite,FileShare.None);return true;}catch(IOException){return false;}}
    private IReadOnlyList<EdaJobArtifact> VerifyArtifactSnapshot(Record r)
    {
        string job=Job(r.JobId),work=Path.Combine(job,"work");
        var executable=Ecp5ExecutablePlan.ParseStored(Encoding.UTF8.GetString(Read(Path.Combine(job,"executable.json"),2097152)),r.JobPlanHash);
        JsonElement? passive=null;
        if(r.PassivePlanHash!="not-applicable")
        {
            var parsed=CanonicalJson.Parse(Read(Path.Combine(job,"passive.json"),Ecp5OfflinePlanner.MaxPlanBytes),Ecp5OfflinePlanner.MaxPlanBytes);CanonicalJson.VerifyIntegrity(parsed);
            if(CanonicalJson.Hash(parsed,"recordIntegrity")!=r.PassivePlanHash)throw Error("StoredPassivePlanChanged");passive=parsed;
        }
        // Declared output directories can legitimately remain empty after a
        // failed process. Only the frozen actual file set may be returned.
        var allowed=Ecp5PipelineWorker.AllowedUniverse(executable,passive);
        var actual=Scan(work,allowed,r.StorageBytes,false).Select(a=>a with{Sha256=Hash(Read(Path.Combine(work,a.LogicalPath),r.StorageBytes))}).ToArray();
        if(JsonSerializer.Serialize(actual,Json)!=JsonSerializer.Serialize(r.Artifacts,Json))throw Error("ArtifactChanged");return actual;
    }
    private long Footprint(State state)
    {
        long total=0;int count=0;
        void Entry(string path){RejectLinks(path);if(++count>16384)throw Error("StoreLimit");}
        static void DirectoryRoot(string path){RejectLinks(path);if(!Directory.Exists(path))throw Error("UnownedFile");}
        void FileBytes(string path){Regular(path);total=checked(total+new FileInfo(path).Length);}
        void Walk(string dir,int depth)
        {
            if(depth>32)throw Error("StoreLimit");
            foreach(string path in Directory.EnumerateFileSystemEntries(dir))
            {Entry(path);if(Directory.Exists(path))Walk(path,depth+1);else FileBytes(path);}
        }
        void ActiveBytes(Record record,string job)
        {
            // The trusted writers bound dynamic work, scratch and stage controls
            // within ReservedBytes. Do not sample their changing descendants.
            // Immutable plans are additional exact bytes, outside that reserve.
            byte[] executableBytes=Read(Path.Combine(job,"executable.json"),2097152);
            var executable=Ecp5ExecutablePlan.ParseStored(Encoding.UTF8.GetString(executableBytes),record.JobPlanHash);
            long plans=executableBytes.LongLength;
            var files=new HashSet<string>(["owner.json","executable.json",".lease",".session"],StringComparer.Ordinal);
            if(record.PassivePlanHash!="not-applicable")
            {
                byte[] passiveBytes=Read(Path.Combine(job,"passive.json"),Ecp5OfflinePlanner.MaxPlanBytes);
                var passive=CanonicalJson.Parse(passiveBytes,Ecp5OfflinePlanner.MaxPlanBytes);CanonicalJson.VerifyIntegrity(passive);
                if(CanonicalJson.Hash(passive,"recordIntegrity")!=record.PassivePlanHash)throw Error("StoredPassivePlanChanged");
                plans=checked(plans+passiveBytes.LongLength);files.Add("passive.json");
            }
            var directories=new HashSet<string>(["work","scratch"],StringComparer.Ordinal);
            foreach(var stage in executable.Data.GetProperty("stages").EnumerateArray())directories.Add("control-"+stage.GetProperty("id").GetString());
            foreach(string path in Directory.EnumerateFileSystemEntries(job))
            {
                Entry(path);string name=Path.GetFileName(path);
                if(files.Contains(name))
                {Regular(path);if(name is ".lease" or ".session"&&new FileInfo(path).Length!=0)throw Error("ControlData");}
                else if(directories.Contains(name))DirectoryRoot(path);
                else throw Error("UnownedArtifact");
            }
            total=checked(total+record.ReservedBytes+plans);
        }
        DirectoryRoot(root);
        foreach(string path in Directory.EnumerateFileSystemEntries(root))
        {
            Entry(path);string name=Path.GetFileName(path);
            if(name is "store.json" or ".lock")FileBytes(path);
            else if(name=="jobs")
            {
                DirectoryRoot(path);var seen=new HashSet<Guid>();
                foreach(string job in Directory.EnumerateFileSystemEntries(path))
                {
                    Entry(job);DirectoryRoot(job);
                    if(!Guid.TryParseExact(Path.GetFileName(job),"D",out var id))throw Error("RecoveryRequired");
                    var record=state.Jobs.SingleOrDefault(j=>j.JobId==id)??throw Error("RecoveryRequired");seen.Add(id);VerifyOwned(record);
                    if(Active(record.Lifecycle))ActiveBytes(record,job);else Walk(job,2);
                }
                if(seen.Count!=state.Jobs.Count)throw Error("OwnershipLost");
            }
            else throw Error("UnknownStoreState");
        }
        return total;
    }
    private void Save(State s)=>Atomic(Path.Combine(root,"store.json"),Wrap(s),1048576);
    private string Job(Guid id){if(id==Guid.Empty)throw Error("JobIdentity");return Path.Combine(root,"jobs",id.ToString("D"));}
    private static bool Active(string state)=>state is "Running" or "CleanupPending";
    private static bool Name(string? s)=>s is{Length:>0 and <=128}&&s.All(c=>char.IsAsciiLetterOrDigit(c)||c is '_' or '-');
    private static bool ValidHash(string? s)=>s is{Length:64}&&s.All(c=>char.IsAsciiHexDigit(c)&&!char.IsAsciiLetterUpper(c));
    private static void Key(string k){if(k is null||k.Length is <1 or >128||k.Any(char.IsControl))throw Error("TaskIdentity");}
    private static void ValidateControlledWorker(EdaLocalWorker w)
    {if(w is null||!Name(w.Id)||!Name(w.ResourceKey)||!Path.IsPathFullyQualified(w.Executable)||!ValidHash(w.ExecutableHash)||w.Arguments is null||w.Arguments.Count>64||w.Arguments.Any(a=>a is null||a.Length>65536)||w.TrustedFiles is{Count:>16}||w.TrustedFiles?.Any(p=>!Path.IsPathFullyQualified(p.Key)||!ValidHash(p.Value))==true)throw Error("WorkerRegistry");}
    private static JsonElement Request(EdaDocument passive)=>CanonicalJson.Parse(passive.Data.GetProperty("files").EnumerateArray().Single(f=>f.GetProperty("logicalPath").GetString()=="planning/request.json").GetProperty("content").GetString()!,131072);
    private static Owner OwnerOf(Record r)=>new(r.Scope,r.OwnerId,r.JobId,r.AttemptId,r.PassivePlanHash,r.JobPlanHash,r.KeyHash,r.ContentHash,r.PreviousJobId,r.CandidateId);
    private static Ecp5JobStatus StatusOf(Record r)=>new(r.OwnerId,r.JobId,r.AttemptId,r.CandidateId,r.PreviousJobId,r.PassivePlanHash,r.JobPlanHash,r.Lifecycle,r.ProcessOutcome,r.Verification,r.Code,r.ExitCode,r.RequestedScope,r.Stages.Count,false,r.Artifacts.Count);
    private sealed record Owner(Guid Scope,string OwnerId,Guid JobId,Guid AttemptId,string PassivePlanHash,string JobPlanHash,string KeyHash,string ContentHash,Guid? PreviousJobId,string CandidateId);
    private sealed class State{public int Version{get;set;}=160;public Guid Scope{get;set;}public string OwnerId{get;set;}="";public string ConfigurationHash{get;set;}="";public List<Record> Jobs{get;set;}=[];}
    private sealed class Record
    {
        public Guid Scope{get;set;}public string OwnerId{get;set;}="";public Guid JobId{get;set;}public Guid AttemptId{get;set;}public string CandidateId{get;set;}="";public Guid? PreviousJobId{get;set;}
        public string PassivePlanHash{get;set;}="";public string JobPlanHash{get;set;}="";public string ContentHash{get;set;}="";public string KeyHash{get;set;}="";public string RequestedScope{get;set;}="";
        public string Lifecycle{get;set;}="";public string ProcessOutcome{get;set;}="";public string Verification{get;set;}="";public string Code{get;set;}="";public int? ExitCode{get;set;}public bool CancelRequested{get;set;}
        public long MemoryBytes{get;set;}public int Processes{get;set;}public long ReservedBytes{get;set;}public long StorageBytes{get;set;}public long ScratchBytes{get;set;}public int TerminateMilliseconds{get;set;}public int MaxArtifacts{get;set;}public int MaxQueryItems{get;set;}
        public List<EdaJobArtifact> Artifacts{get;set;}=[];public List<Ecp5StageStatus> Stages{get;set;}=[];
    }
}
