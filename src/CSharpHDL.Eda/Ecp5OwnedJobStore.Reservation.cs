using System.Diagnostics;
using System.Text.Json;
using static CSharpHDL.Eda.EdaJobFiles;

namespace CSharpHDL.Eda;

internal sealed partial class Ecp5OwnedJobStore<TTask> where TTask:class
{
    internal sealed class Reservation:IDisposable
    {
        private readonly Ecp5OwnedJobStore<TTask> owner;
        internal readonly FileStream Lease;
        internal readonly TTask Task;
        internal readonly Stopwatch CandidateClock;
        internal bool Transferred,Finished;
        internal Ecp5OwnedJobStatus? AdmissionRejection;
        internal Guid JobId{get;}internal Guid AttemptId{get;}internal string JobPlanHash{get;}internal string CandidateId{get;}
        internal string JobRoot=>owner.Job(JobId);
        internal string PreflightRoot=>Path.Combine(JobRoot,"preflight");
        internal string ControllerRoot=>Path.Combine(JobRoot,"controller");
        internal Reservation(Ecp5OwnedJobStore<TTask> owner,TTask task,Guid jobId,Guid attemptId,string planHash,string candidateId,FileStream lease,Stopwatch candidateClock)
        {this.owner=owner;Task=task;Lease=lease;JobId=jobId;AttemptId=attemptId;JobPlanHash=planHash;CandidateId=candidateId;CandidateClock=candidateClock;}
        internal bool IsFor(Ecp5OwnedJobStore<TTask> value)=>ReferenceEquals(value,owner);
        internal int CandidateWallMilliseconds=>owner.profile.CandidateWallMilliseconds;
        public void Dispose(){if(!Transferred&&!Finished)owner.FailReservation(this,Ecp5PhysicalPreflightFailure.Controller);}
    }
    internal Reservation Reserve(TTask task,CancellationToken token)
    {
        var candidateClock=Stopwatch.StartNew();if(StoreVersion!=170)throw Error("ComparisonStoreRequired");ArgumentNullException.ThrowIfNull(task);token.ThrowIfCancellationRequested();profile.ValidateReservation(task);
        var info=profile.TaskInfo(task);Ensure();using var held=Lock(true);var state=ReadState();
        if(state.Jobs.Any(j=>j.KeyHash==Hash(Utf8.GetBytes(info.Key))))throw Error("ComparisonAttemptConsumedNoReplay");
        bool retentionExceeded=state.Jobs.Count>=MaxJobs;ValidateAdmission(state,profile.Attempt(task),info);
        if(state.Jobs.Any(j=>Active(j.Lifecycle)))throw Error("ResourceBusy");
        var record=new Record{Scope=state.Scope,OwnerId=options.OwnerId,JobId=Guid.NewGuid(),AttemptId=Guid.NewGuid(),CandidateId=info.Plan.Data.GetProperty("candidateId").GetString()!,JobPlanHash=info.Plan.Identity,
            ContentHash=info.ContentHash,KeyHash=Hash(Utf8.GetBytes(info.Key)),Lifecycle="Reserved",ProcessOutcome="NotStarted",Verification="Pending",Code="PreflightReserved",ComparisonMeasurements=[]};
        string job=Job(record.JobId);Directory.CreateDirectory(job);foreach(string d in new[]{"work","scratch","preflight","controller"})Directory.CreateDirectory(Path.Combine(job,d));
        Atomic(Path.Combine(job,"owner.json"),WrapPhysical(OwnerOf(record)));Atomic(Path.Combine(job,"plan.json"),Utf8.GetBytes(info.Plan.Data.GetRawText()),profile.MaxPlanBytes);
        using(var session=new FileStream(Path.Combine(job,".session"),FileMode.CreateNew,FileAccess.ReadWrite,FileShare.ReadWrite)){}
        var lease=new FileStream(Path.Combine(job,".lease"),FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None);state.Jobs.Add(record);
        var attempt=profile.Attempt(task)!;state.AttemptLedger!.Add(new(attempt.Scope,attempt.Candidate,record.KeyHash,record.JobPlanHash,record.JobId));
        try{Save(state);}catch{lease.Dispose();throw;}
        var reservation=new Reservation(this,task,record.JobId,record.AttemptId,record.JobPlanHash,record.CandidateId,lease,candidateClock);
        // The recognized scheduled slot and its genuine IDs are durable before
        // admission budgets. A failure cannot be retried under a replacement key.
        bool budgetExceeded;
        try{budgetExceeded=retentionExceeded||Footprint(state)>StoreBytes;}
        catch{reservation.Finished=true;lease.Dispose();throw;}
        if(budgetExceeded)
        {
            record.Lifecycle="Failed";record.ProcessOutcome="NotStarted";record.Verification="NotVerified";record.Code="PreflightFailed.AdmissionBudget";
            UpdateComparisonTerminal(state,record);reservation.AdmissionRejection=StatusOf(record);reservation.Finished=true;lease.Dispose();Save(state);
        }
        return reservation;
    }
    internal void CheckReservation(Reservation reservation,bool ended=false)
    {
        if(!reservation.IsFor(this)||reservation.Finished)throw Error("ComparisonReservationOwner");
        if(reservation.CandidateClock.ElapsedMilliseconds>=profile.CandidateWallMilliseconds)throw Error("CandidateWallLimit");
        using var held=Lock(false);var state=ReadState();var r=state.Jobs.SingleOrDefault(j=>j.JobId==reservation.JobId)??throw Error("AbsentJob");VerifyOwned(r);
        if(r.AttemptId!=reservation.AttemptId||r.JobPlanHash!=reservation.JobPlanHash||r.Lifecycle is not("Reserved" or "Running"))throw Error("ComparisonReservationState");
        if(r.CancelRequested)throw Error("Cancelled");
        const long controllerBytes=1048576;
        long preflightLimit=r.PreflightBytes is long frozen?frozen:WorkBytes-controllerBytes;
        Ecp5JobScratch.Check(reservation.PreflightRoot,preflightLimit);Ecp5JobScratch.Check(reservation.ControllerRoot,controllerBytes);CheckComparisonScratch(reservation.JobRoot);
        Ecp5JobScratch.Check(Path.Combine(reservation.JobRoot,"work"),r.PreflightBytes is long retained?WorkBytes-controllerBytes-retained:0);
        if(ended)
        {
            if(!SessionFree(r.JobId))throw Error("TerminationUnconfirmed");
            if(ComparisonWorkBytes(reservation.JobRoot)>WorkBytes)throw Error("CandidateWorkLimit");
        }
    }
    internal async Task<Ecp5OwnedJobStatus> StartReservedAsync(Reservation reservation,TTask task,string proofHash,IReadOnlyDictionary<string,string> preflightFiles,Stopwatch routeClock,CancellationToken token)
    {
        CheckReservation(reservation,true);if(reservation.Transferred)throw Error("ComparisonReservationConsumed");
        var info=profile.TaskInfo(task);if(info.Plan.Identity!=reservation.JobPlanHash)throw Error("ComparisonReservedPlanChanged");
        await Task.Run(()=>profile.Revalidate(task,token),token);CheckReservation(reservation,true);
        Record record;
        using(var held=Lock(false))
        {
            var state=ReadState();record=state.Jobs.Single(j=>j.JobId==reservation.JobId);if(record.Lifecycle!="Reserved")throw Error("ComparisonReservationState");
            record.Lifecycle="Running";record.Code="Accepted";record.PreflightProofHash=proofHash;
            record.PreflightBytes=ComparisonTreeBytes(reservation.PreflightRoot);record.PreflightFiles=new(preflightFiles,StringComparer.Ordinal);Save(state);
        }
        reservation.Transferred=true;using var stop=CancellationTokenSource.CreateLinkedTokenSource(token);
        int left=checked((int)(profile.CandidateWallMilliseconds-reservation.CandidateClock.ElapsedMilliseconds));if(left<1)stop.Cancel();else stop.CancelAfter(left);
        try{return await ExecuteAdmittedAsync(task,record,routeClock,reservation.Lease,stop.Token);}
        finally{reservation.Finished=true;}
    }
    internal Ecp5OwnedJobStatus FailReservation(Reservation reservation,Ecp5PhysicalPreflightFailure phase)
    {
        if(!reservation.IsFor(this)||reservation.Transferred||reservation.Finished)throw Error("ComparisonReservationOwner");
        if(!Enum.IsDefined(phase))throw Error("ComparisonPreflightPhase");using var held=Lock(false);var state=ReadState();var r=state.Jobs.Single(j=>j.JobId==reservation.JobId);VerifyOwned(r);
        if(r.Lifecycle!="Reserved")throw Error("ComparisonReservationState");
        if(!SessionFree(r.JobId))
        {r.Lifecycle="CleanupPending";r.ProcessOutcome="TerminationUnconfirmed";r.Verification="InvalidEvidence";r.Code="TerminationUnconfirmed";pendingLeases[r.JobId]=reservation.Lease;}
        else
        {r.Lifecycle="Failed";r.ProcessOutcome="NotStarted";r.Verification="NotVerified";r.Code="PreflightFailed."+phase;r.ExitCode=null;r.Stages.Clear();r.Artifacts.Clear();reservation.Lease.Dispose();UpdateComparisonTerminal(state,r);}
        reservation.Finished=true;Save(state);return StatusOf(r);
    }
    private static bool PreflightSessionsFree(string job)
    {
        int entries=0;bool free=true;
        void Walk(string dir,int depth)
        {
            if(depth>24)throw Error("CandidateFileLimit");DirectoryRoot(dir);
            foreach(string path in Directory.EnumerateFileSystemEntries(dir))
            {
                if(++entries>8192)throw Error("CandidateFileLimit");RejectLinks(path);
                if(Directory.Exists(path))Walk(path,depth+1);
                else if(Path.GetFileName(path)==".session")
                {Regular(path);try{using var held=new FileStream(path,FileMode.Open,FileAccess.ReadWrite,FileShare.None);}catch(IOException){free=false;}}
            }
        }
        string preflight=Path.Combine(job,"preflight");if(Directory.Exists(preflight))Walk(preflight,0);return free;
    }
    internal static long ComparisonTreeBytes(string root)
    {
        long bytes=0;int entries=0;void Walk(string dir,int depth)
        {if(depth>24)throw Error("CandidateFileLimit");DirectoryRoot(dir);foreach(string path in Directory.EnumerateFileSystemEntries(dir)){if(++entries>8192)throw Error("CandidateFileLimit");RejectLinks(path);if(Directory.Exists(path))Walk(path,depth+1);else{Regular(path);bytes=checked(bytes+new FileInfo(path).Length);}}}
        Walk(root,0);return bytes;
    }
    private static long ComparisonWorkBytes(string job)
    {
        long controller=ComparisonTreeBytes(Path.Combine(job,"controller"));if(controller>1048576)throw Error("CandidateControllerLimit");
        return checked(ComparisonTreeBytes(Path.Combine(job,"work"))+ComparisonTreeBytes(Path.Combine(job,"preflight"))+controller);
    }
    private static void CheckComparisonScratch(string job)
    {
        long bytes=Ecp5JobScratch.Measure(Path.Combine(job,"scratch"),ScratchBytes);
        void Add(string root)
        {RejectLinks(root);if(Directory.Exists(root))bytes=checked(bytes+Ecp5JobScratch.Measure(root,ScratchBytes));else if(File.Exists(root))throw Error("ScratchLimit");}
        Add(Path.Combine(job,"preflight","prepared-function","scratch"));
        string mappings=Path.Combine(job,"preflight","mapping-store","jobs");RejectLinks(mappings);
        if(Directory.Exists(mappings))
        {
            var roots=Directory.EnumerateFileSystemEntries(mappings).Take(2).ToArray();if(roots.Length>1)throw Error("ComparisonMappingJobLimit");
            foreach(string root in roots){DirectoryRoot(root);if(!Guid.TryParseExact(Path.GetFileName(root),"D",out _))throw Error("ComparisonMappingJobIdentity");Add(Path.Combine(root,"scratch"));}
        }
        else if(File.Exists(mappings))throw Error("ScratchLimit");
        if(bytes>ScratchBytes)throw Error("ScratchLimit");
    }
}
