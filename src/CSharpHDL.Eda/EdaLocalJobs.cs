using System.Diagnostics;
using System.Text.Json;
using CSharpHDL.Protocol;
using static CSharpHDL.Eda.EdaJobFiles;

namespace CSharpHDL.Eda;

/// <summary>Explicit local synthetic job service, behind the trusted adapter boundary.
/// Construction/status are passive. No public FPGA executor is registered here.</summary>
public sealed class EdaLocalJobs
{
    private readonly EdaJobOptions options;
    private readonly string root;
    private readonly string configurationHash;
    private readonly IReadOnlyDictionary<string,EdaLocalWorker> workers;
    public EdaLocalJobs(EdaJobOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if(options.OwnerId==Guid.Empty||!Path.IsPathFullyQualified(options.Root)||!Path.IsPathFullyQualified(options.PythonExecutable)
            ||options.Policy is not{ParallelJobs:>=1 and <=2,ResourceSlots:>=1 and <=2,MaxJobs:>=1 and <=16,StoreBytes:>=1048576 and <=33554432,LockMilliseconds:>=1 and <=5000})throw Error("Configuration");
        if(options.Workers.Count>32||options.Workers.Select(w=>w.Id).Distinct(StringComparer.Ordinal).Count()!=options.Workers.Count)throw Error("WorkerRegistry");
        this.options=options with{Workers=options.Workers.Select(w=>w with{Arguments=w.Arguments.ToArray(),TrustedFiles=w.TrustedFiles?.ToDictionary(p=>p.Key,p=>p.Value,StringComparer.Ordinal)}).ToArray()};
        workers=this.options.Workers.ToDictionary(w=>w.Id,StringComparer.Ordinal);root=Path.GetFullPath(options.Root);
        foreach(var worker in workers.Values)
            if(!Path.IsPathFullyQualified(worker.Executable)||worker.Arguments.Count>64||worker.Arguments.Any(a=>a is null||a.Length>65536)||!ValidHash(worker.ExecutableHash)||worker.Id.Length is <1 or >64||worker.ResourceKey.Length is <1 or >64
                ||worker.TrustedFiles is{Count:>16}||worker.TrustedFiles?.Any(p=>!Path.IsPathFullyQualified(p.Key)||!ValidHash(p.Value))==true)throw Error("WorkerRegistry");
        if(!ValidHash(options.PythonHash))throw Error("Configuration");
        configurationHash=CanonicalJson.Hash(CanonicalJson.Parse(JsonSerializer.Serialize(new{ownerId=options.OwnerId,rootHash=EdaPlannerWire.HashText(root),options.PythonExecutable,options.PythonHash,workers=this.options.Workers,options.Policy},Json)));
    }
    public static EdaSyntheticTask AcceptSynthetic(EdaDocument offline,string retainedIdentity,string workerId,string idempotencyKey,Action freshValidation)
    {
        ArgumentNullException.ThrowIfNull(freshValidation);
        if(offline.Schema!="chdl.eda.offline-plan.v1"||offline.Identity!=retainedIdentity||idempotencyKey.Length is <1 or >128||idempotencyKey.Any(char.IsControl))throw Error("TaskIdentity");
        _=EdaPlannerWire.Parse(offline.Data);
        return new(offline,retainedIdentity,workerId,idempotencyKey,freshValidation,null);
    }
    public EdaSyntheticTask Retry(Guid oldJob,EdaSyntheticTask newlyValidatedTask,string newKey)
    {
        var prior=Status(oldJob)??throw Error("AbsentJob");
        if(prior.Lifecycle is "Running" or "Accepted"||newKey==newlyValidatedTask.Key||newKey.Length is <1 or >128||newKey.Any(char.IsControl))throw Error("RetryState");
        return new(newlyValidatedTask.Offline,newlyValidatedTask.RetainedIdentity,newlyValidatedTask.WorkerId,newKey,newlyValidatedTask.Revalidate,oldJob);
    }
    public void Resume(Guid jobId)=>throw Error("CheckpointUnsupported");
    public void StartFpga(EdaDocument request,EdaDocument retainedPlan,JsonElement freshlyVerifiedContext,string qualifiedEvidenceHash)
    {
        EdaCapabilities.ValidateStartContext(request,retainedPlan,freshlyVerifiedContext,qualifiedEvidenceHash);
        throw Error("FpgaExecutionUnavailable"); // Even forged metadata cannot register a real tool adapter.
    }
    public async Task<EdaJobStatus> StartAsync(EdaSyntheticTask task,CancellationToken cancellationToken=default)
    {
        ArgumentNullException.ThrowIfNull(task);cancellationToken.ThrowIfCancellationRequested();
        task.Revalidate();if(task.Offline.Identity!=task.RetainedIdentity)throw Error("StaleTask");
        if(!workers.TryGetValue(task.WorkerId,out var worker))throw Error("WorkerUnavailable");
        var plan=task.Plan;if(plan.Data.GetProperty("ownerId").GetGuid()!=options.OwnerId)throw Error("ForeignOwner");
        var limits=plan.Data.GetProperty("limits");ValidateLimits(limits);
        if(!OperatingSystem.IsMacOS())throw Error("HostUnqualified");
        var paths=plan.Data.GetProperty("writeSet").EnumerateArray().Select(x=>x.GetString()!).ToHashSet(StringComparer.Ordinal);
        if(paths.Count>limits.GetProperty("maxArtifacts").GetInt32())throw Error("ArtifactLimit");
        foreach(string path in paths)EdaOfflinePlanner.CheckPath(path);
        Ensure();Record record;FileStream lease;
        using(var held=Lock(true))
        {
            var state=ReadState();var existing=state.Jobs.SingleOrDefault(j=>j.KeyHash==EdaPlannerWire.HashText(task.Key));
            if(existing is not null)
            {
                if(existing.ContentHash!=task.ContentHash)throw Error("IdempotencyConflict");
                VerifyOwned(existing);return StatusOf(existing);
            }
            if(state.Jobs.Count>=options.Policy.MaxJobs)throw Error("RetentionLimit");
            var active=state.Jobs.Where(j=>j.Lifecycle=="Running").ToArray();
            int parallel=active.Select(j=>j.ParallelLimit).Append(limits.GetProperty("parallelJobs").GetInt32()).Append(options.Policy.ParallelJobs).Min();
            int license=limits.GetProperty("licenseSlots").GetInt32();
            if(active.Length+1>parallel || license+active.Where(j=>j.ResourceKey==worker.ResourceKey).Sum(j=>j.LicenseSlots)>options.Policy.ResourceSlots)throw Error("ResourceBusy");
            if(task.Previous is { } previous && !state.Jobs.Any(j=>j.JobId==previous&&j.Lifecycle!="Running"))throw Error("RetryState");
            long reserve=limits.GetProperty("storageBytes").GetInt64()+limits.GetProperty("stdoutBytes").GetInt64()+limits.GetProperty("stderrBytes").GetInt64()+1048576;
            if(Footprint()+active.Sum(j=>j.ReservedBytes)+reserve>options.Policy.StoreBytes)throw Error("StoreReserve");
            record=new(){OwnerId=options.OwnerId,Scope=state.Scope,JobId=Guid.NewGuid(),AttemptId=Guid.NewGuid(),CandidateId=plan.Data.GetProperty("candidateId").GetGuid(),PreviousJobId=task.Previous,
                PlanHash=plan.Identity,OfflineHash=task.Offline.Identity,ContentHash=task.ContentHash,KeyHash=EdaPlannerWire.HashText(task.Key),WorkerId=worker.Id,ResourceKey=worker.ResourceKey,Lifecycle="Running",Verification="Pending",Code="Accepted",ReservedBytes=reserve,ParallelLimit=limits.GetProperty("parallelJobs").GetInt32(),LicenseSlots=license};
            string job=Job(record.JobId);Directory.CreateDirectory(job);Directory.CreateDirectory(Path.Combine(job,"work"));Directory.CreateDirectory(Path.Combine(job,"control"));
            Atomic(Path.Combine(job,"owner.json"),Wrap(new Owner(record.Scope,record.OwnerId,record.JobId,record.AttemptId,record.PlanHash,record.OfflineHash)));
            Atomic(Path.Combine(job,"offline.json"),System.Text.Encoding.UTF8.GetBytes(task.Offline.Data.GetRawText()),EdaWire.MaxBytes);
            Atomic(Path.Combine(job,"control","task.json"),JsonSerializer.SerializeToUtf8Bytes(new{synthetic=true,record.OwnerId,record.JobId,record.AttemptId,record.PlanHash,plan=plan.Data},Json));
            lease=new FileStream(Path.Combine(job,".lease"),FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None);
            using(var session=new FileStream(Path.Combine(job,".session"),FileMode.CreateNew,FileAccess.ReadWrite,FileShare.ReadWrite)){}
            state.Jobs.Add(record);
            try{Save(state);}catch{lease.Dispose();throw;} // Uncommitted trees are retained for explicit recovery.
        }
        using(lease)
        {
            EdaJobProcessExit? result=null;string code;
            try
            {
                using var cancel=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var running=EdaJobProcess.Run(options,worker,Path.Combine(Job(record.JobId),"control"),Path.Combine(Job(record.JobId),"work"),limits,paths,cancel.Token);
                try
                {
                    while(!running.IsCompleted)
                    {
                        await Task.WhenAny(running,Task.Delay(20));
                        using var held=Lock(false);var current=ReadState().Jobs.Single(j=>j.JobId==record.JobId);VerifyOwned(current);
                        if(current.CancelRequested)cancel.Cancel();
                    }
                }
                finally
                {
                    // Store/ownership failures must also await owned process cleanup.
                    if(!running.IsCompleted)cancel.Cancel();
                    result=await running;
                }
                code=result.Code;
            }
            catch(OperationCanceledException){code="Cancelled";}
            catch(EdaJobException e){code=e.Code;}
            catch(Exception e)when(e is IOException or JsonException or UnauthorizedAccessException or System.ComponentModel.Win32Exception){code="WorkerIO";}
            using var finalLock=Lock(false);var final=ReadState();record=final.Jobs.Single(j=>j.JobId==record.JobId);VerifyOwned(record);
            if(record.CancelRequested&&code=="ProcessCompleted")code="Cancelled";
            record.ExitCode=result?.ExitCode;record.Code=code;record.Lifecycle=code=="ProcessCompleted"?"Completed":code=="Cancelled"?"Cancelled":"Failed";
            if(result is not null)
            {
                Atomic(Path.Combine(Job(record.JobId),"control","stdout.log"),result.Output,16777216);
                Atomic(Path.Combine(Job(record.JobId),"control","stderr.log"),result.Error,16777216);
            }
            if(code=="ProcessCompleted")
            {
                try
                {
                    record.Artifacts=Scan(Path.Combine(Job(record.JobId),"work"),paths,limits.GetProperty("storageBytes").GetInt64(),true).ToList();
                    VerifyEvidence(record,plan);record.Verification="SyntheticVerified";
                }
                catch(Exception e)when(e is EdaJobException or ProtocolContractException or JsonException or IOException or InvalidOperationException)
                {record.Code=e is EdaJobException failure?failure.Code:"MalformedEvidence";record.Verification="Invalid";record.Artifacts.Clear();}
            }
            try
            {
                if(Footprint()>options.Policy.StoreBytes) {record.Code="StoreLimit";record.Verification="Invalid";record.Artifacts.Clear();}
            }
            catch(EdaJobException e){record.Code=e.Code;record.Verification="Invalid";record.Artifacts.Clear();}
            Save(final);return StatusOf(record);
        }
    }
    public EdaJobStatus? Status(Guid jobId)
    {
        if(!Exists())return null;using var held=Lock(false);var r=ReadState().Jobs.SingleOrDefault(j=>j.JobId==jobId);
        if(r is null)return null;VerifyOwned(r);return StatusOf(r);
    }
    public IReadOnlyList<EdaJobStatus> List(int offset=0,int limit=16)
    {
        if(offset<0||limit is <1 or >64)throw Error("QueryLimit");if(!Exists())return [];
        using var held=Lock(false);var s=ReadState();foreach(var r in s.Jobs)VerifyOwned(r);
        return s.Jobs.Skip(offset).Take(limit).Select(StatusOf).ToArray();
    }
    public EdaJobStatus? Cancel(Guid jobId)
    {
        if(!Exists())return null;using var held=Lock(false);var s=ReadState();var r=s.Jobs.SingleOrDefault(j=>j.JobId==jobId);if(r is null)return null;
        VerifyOwned(r);if(r.Lifecycle=="Running"){r.CancelRequested=true;Save(s);}return StatusOf(r);
    }
    public int Recover()
    {
        if(!Exists())return 0;using var held=Lock(false);var s=ReadState();int count=0;
        foreach(var r in s.Jobs.Where(j=>j.Lifecycle=="Running"))
        {
            VerifyOwned(r);FileStream lease;
            try{lease=new FileStream(Path.Combine(Job(r.JobId),".lease"),FileMode.Open,FileAccess.ReadWrite,FileShare.None);}catch(IOException){continue;}
            using(lease)
            {
                FileStream session;
                try{session=new FileStream(Path.Combine(Job(r.JobId),".session"),FileMode.Open,FileAccess.ReadWrite,FileShare.None);}catch(IOException){continue;}
                using(session){r.Lifecycle="Interrupted";r.Verification="Invalid";r.Code="OwnerLostNoReplay";r.Artifacts.Clear();count++;}
            }
        }
        if(count>0)Save(s);return count;
    }
    public EdaJobArtifactPage Artifacts(Guid jobId,int offset=0,int limit=1)
    {
        if(offset<0||limit is <1 or >64)throw Error("QueryLimit");if(!Exists())throw Error("AbsentJob");
        using var held=Lock(false);var r=ReadState().Jobs.SingleOrDefault(j=>j.JobId==jobId)??throw Error("AbsentJob");VerifyOwned(r);
        if(r.Verification!="SyntheticVerified")throw Error("EvidenceUnverified");
        var offline=EdaPlannerWire.Parse(System.Text.Encoding.UTF8.GetString(Read(Path.Combine(Job(jobId),"offline.json"),EdaWire.MaxBytes)));
        if(limit>offline.Data.GetProperty("plan").GetProperty("limits").GetProperty("maxQueryItems").GetInt32())throw Error("QueryLimit");
        var allowed=EdaWire.Parse(offline.Data.GetProperty("plan")).Data.GetProperty("writeSet").EnumerateArray().Select(x=>x.GetString()!).ToHashSet(StringComparer.Ordinal);
        var actual=Scan(Path.Combine(Job(jobId),"work"),allowed,16777216,true);
        if(JsonSerializer.Serialize(actual,Json)!=JsonSerializer.Serialize(r.Artifacts,Json))throw Error("ArtifactChanged");
        return new(offset,actual.Count,actual.Skip(offset).Take(limit).ToArray(),offset+(long)limit<actual.Count);
    }
    public void Cleanup(Guid jobId)
    {
        if(!Exists())return;using var held=Lock(false);var state=ReadState();var r=state.Jobs.SingleOrDefault(j=>j.JobId==jobId);if(r is null)return;
        VerifyOwned(r);if(r.Lifecycle=="Running")throw Error("JobActive");
        string job=Job(jobId);using(var lease=new FileStream(Path.Combine(job,".lease"),FileMode.Open,FileAccess.ReadWrite,FileShare.None))
        using(var session=new FileStream(Path.Combine(job,".session"),FileMode.Open,FileAccess.ReadWrite,FileShare.None))
        {
            var offline=EdaPlannerWire.Parse(System.Text.Encoding.UTF8.GetString(Read(Path.Combine(job,"offline.json"),EdaWire.MaxBytes)));
            var allowed=EdaWire.Parse(offline.Data.GetProperty("plan")).Data.GetProperty("writeSet").EnumerateArray().Select(x=>x.GetString()!).ToHashSet(StringComparer.Ordinal);
            Scan(Path.Combine(job,"work"),allowed,33554432,false);
            var known=new HashSet<string>(["guardian.py","task.json","command.json","exit.json","stdout.log","stderr.log"],StringComparer.Ordinal);
            foreach(string p in Directory.EnumerateFileSystemEntries(Path.Combine(job,"control"))){Regular(p);if(!known.Contains(Path.GetFileName(p)))throw Error("UnownedArtifact");}
            var top=new HashSet<string>(["owner.json","offline.json",".lease",".session","work","control"],StringComparer.Ordinal);
            if(Directory.EnumerateFileSystemEntries(job).Any(p=>!top.Contains(Path.GetFileName(p))))throw Error("UnownedArtifact");
        }
        // Validation and deletion stay under the store lock; cooperating workers
        // have finished and the exclusive attempt lease was obtained above.
        Directory.Delete(job,true);state.Jobs.Remove(r);Save(state);
    }
    private void VerifyEvidence(Record r,EdaDocument plan)
    {
        foreach(var check in plan.Data.GetProperty("requirements").EnumerateArray())
        {
            string path=check.GetProperty("reportPath").GetString()!;var d=CanonicalJson.Parse(Read(Path.Combine(Job(r.JobId),"work",path),65536),65536);
            string[] fields=["schema","synthetic","planHash","attemptId","checkId","passed"];
            if(d.ValueKind!=JsonValueKind.Object||d.EnumerateObject().Count()!=fields.Length||fields.Any(f=>!d.TryGetProperty(f,out _))
                ||d.GetProperty("schema").GetString()!="chdl.eda.synthetic-evidence.v1"||!d.GetProperty("synthetic").GetBoolean()
                ||d.GetProperty("planHash").GetString()!=r.PlanHash||d.GetProperty("attemptId").GetGuid()!=r.AttemptId
                ||d.GetProperty("checkId").GetString()!=check.GetProperty("id").GetString()||!d.GetProperty("passed").GetBoolean())throw Error("MalformedEvidence");
        }
    }
    private bool Exists(){RejectLinks(root);return Directory.Exists(root);}
    private void Ensure()
    {
        RejectLinks(root);if(File.Exists(root))throw Error("UnownedRoot");
        if(Directory.Exists(root)&&!File.Exists(Path.Combine(root,"store.json"))&&Directory.EnumerateFileSystemEntries(root).Any(p=>Path.GetFileName(p)!=".lock"))throw Error("UnownedRoot");
        Directory.CreateDirectory(root);
        using var held=Lock(true);
        if(!File.Exists(Path.Combine(root,"store.json")))
        {
            if(Directory.EnumerateFileSystemEntries(root).Any(p=>Path.GetFileName(p)!=".lock"))throw Error("UnownedRoot");
            if(OperatingSystem.IsMacOS())File.SetUnixFileMode(root,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            Directory.CreateDirectory(Path.Combine(root,"jobs"));Save(new(){OwnerId=options.OwnerId,Scope=Guid.NewGuid(),ConfigurationHash=configurationHash});
        }
        _=ReadState();
    }
    private FileStream Lock(bool create)
    {
        RejectLinks(root);string p=Path.Combine(root,".lock");RejectLinks(p);
        if(!create&&(!File.Exists(p)||!File.Exists(Path.Combine(root,"store.json"))))throw Error("UnownedRoot");
        var clock=Stopwatch.StartNew();
        while(true)
        {
            try{if(File.Exists(p))Regular(p);return new(p,create?FileMode.OpenOrCreate:FileMode.Open,FileAccess.ReadWrite,FileShare.None);}
            catch(IOException)when(clock.ElapsedMilliseconds<options.Policy.LockMilliseconds){Thread.Sleep(5);}
            catch(IOException){throw Error("StoreBusy");}
        }
    }
    private State ReadState()
    {
        var s=ReadWrapped<State>(Path.Combine(root,"store.json"));
        if(s.Version!=1||s.OwnerId!=options.OwnerId||s.Scope==Guid.Empty||s.ConfigurationHash!=configurationHash||s.Jobs is null||s.Jobs.Count>options.Policy.MaxJobs
            ||s.Jobs.Any(j=>j is null)
            ||s.Jobs.Select(j=>j.JobId).Distinct().Count()!=s.Jobs.Count||s.Jobs.Select(j=>j.KeyHash).Distinct().Count()!=s.Jobs.Count)throw Error("ForeignStore");
        foreach(var r in s.Jobs)if(r.Scope!=s.Scope||r.OwnerId!=s.OwnerId||r.JobId==Guid.Empty||r.AttemptId==Guid.Empty||r.CandidateId==Guid.Empty
            ||!ValidHash(r.PlanHash)||!ValidHash(r.OfflineHash)||!ValidHash(r.ContentHash)||!ValidHash(r.KeyHash)||r.Artifacts is null||r.Artifacts.Count>32||r.Artifacts.Any(a=>a is null)
            ||r.ReservedBytes<1048576||r.ReservedBytes>options.Policy.StoreBytes||r.ParallelLimit is <1 or >2||r.LicenseSlots<0||r.LicenseSlots>options.Policy.ResourceSlots
            ||r.Lifecycle is not("Running" or "Completed" or "Failed" or "Cancelled" or "Interrupted")||r.Verification is not("Pending" or "Invalid" or "SyntheticVerified")
            ||string.IsNullOrEmpty(r.WorkerId)||!workers.TryGetValue(r.WorkerId,out var w)||w.ResourceKey!=r.ResourceKey||r.Verification=="SyntheticVerified"&&(r.Lifecycle!="Completed"||r.ExitCode!=0||r.Code!="ProcessCompleted"))throw Error("ControlData");
        RejectLinks(Path.Combine(root,"jobs"));
        foreach(string entry in Directory.EnumerateFileSystemEntries(root))if(Path.GetFileName(entry) is not("store.json" or ".lock" or "jobs"))throw Error("UnknownStoreState");
        foreach(string entry in Directory.EnumerateFileSystemEntries(Path.Combine(root,"jobs")))
            if(!Guid.TryParseExact(Path.GetFileName(entry),"D",out var id)||!s.Jobs.Any(j=>j.JobId==id))throw Error("RecoveryRequired");
        return s;
    }
    private void VerifyOwned(Record r)
    {
        string job=Job(r.JobId);RejectLinks(job);var o=ReadWrapped<Owner>(Path.Combine(job,"owner.json"));
        if(o!=new Owner(r.Scope,r.OwnerId,r.JobId,r.AttemptId,r.PlanHash,r.OfflineHash))throw Error("OwnershipLost");
        var offline=EdaPlannerWire.Parse(System.Text.Encoding.UTF8.GetString(Read(Path.Combine(job,"offline.json"),EdaWire.MaxBytes)));
        if(offline.Identity!=r.OfflineHash||offline.Data.GetProperty("planHash").GetString()!=r.PlanHash||offline.Data.GetProperty("plan").GetProperty("candidateId").GetGuid()!=r.CandidateId)throw Error("StaleStoredPlan");
        Regular(Path.Combine(job,".lease"));Regular(Path.Combine(job,".session"));RejectLinks(Path.Combine(job,"control"));RejectLinks(Path.Combine(job,"work"));
    }
    private string Job(Guid id){if(id==Guid.Empty)throw Error("JobIdentity");return Path.Combine(root,"jobs",id.ToString("D"));}
    private void Save(State s)=>Atomic(Path.Combine(root,"store.json"),Wrap(s));
    private long Footprint()
    {
        long bytes=0;int count=0;
        void Walk(string dir,int depth)
        {
            if(depth>20)throw Error("StoreLimit");foreach(string p in Directory.EnumerateFileSystemEntries(dir))
            {RejectLinks(p);if(++count>8192)throw Error("StoreLimit");if(Directory.Exists(p))Walk(p,depth+1);else{Regular(p);bytes+=new FileInfo(p).Length;}}
        }
        Walk(root,0);return bytes;
    }
    private void ValidateLimits(JsonElement l)
    {
        // Host policy limits are checked, never silently clamped in an accepted task.
        if(l.GetProperty("processCount").GetInt32()<2||l.GetProperty("storageBytes").GetInt64()>16777216
            ||l.GetProperty("parallelJobs").GetInt32()>options.Policy.ParallelJobs||l.GetProperty("licenseSlots").GetInt32()>options.Policy.ResourceSlots)throw Error("HostLimitsUnsupported");
    }
    private static EdaJobStatus StatusOf(Record r)=>new(r.OwnerId,r.JobId,r.AttemptId,r.CandidateId,r.PreviousJobId,r.PlanHash,r.Lifecycle,r.Verification,r.Code,r.ExitCode,true,false,r.Artifacts.Count);
    private static bool ValidHash(string? value)=>value is{Length:64}&&value.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private sealed record Owner(Guid Scope,Guid OwnerId,Guid JobId,Guid AttemptId,string PlanHash,string OfflineHash);
    private sealed class State
    {
        public int Version{get;set;}=1;public Guid OwnerId{get;set;}public Guid Scope{get;set;}public string ConfigurationHash{get;set;}="";public List<Record> Jobs{get;set;}=[];
    }
    private sealed class Record
    {
        public Guid OwnerId{get;set;}public Guid Scope{get;set;}public Guid JobId{get;set;}public Guid AttemptId{get;set;}public Guid CandidateId{get;set;}public Guid? PreviousJobId{get;set;}
        public string PlanHash{get;set;}="";public string OfflineHash{get;set;}="";public string ContentHash{get;set;}="";public string KeyHash{get;set;}="";
        public string WorkerId{get;set;}="";public string ResourceKey{get;set;}="";public string Lifecycle{get;set;}="";public string Verification{get;set;}="";public string Code{get;set;}="";
        public int? ExitCode{get;set;}public bool CancelRequested{get;set;}public List<EdaJobArtifact> Artifacts{get;set;}=[];
        public long ReservedBytes{get;set;}public int ParallelLimit{get;set;}public int LicenseSlots{get;set;}
    }
}
