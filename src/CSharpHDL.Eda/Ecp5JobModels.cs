using CSharpHDL.Protocol;

namespace CSharpHDL.Eda;

public sealed record Ecp5JobPolicy(int ParallelJobs=2,int MaxJobs=16,long StoreBytes=536870912,
    long AggregateMemoryBytes=4294967296,int AggregateProcesses=16,int LockMilliseconds=2000);
/// <summary>Additional explicit limits of the executable job, separate from the passive per-tool budgets.</summary>
public sealed record Ecp5ExecutionLimits(int JobWallMilliseconds,int StageProcesses,long ScratchBytes,
    int MaxArtifacts=128,int MaxQueryItems=32);
public sealed record Ecp5JobOptions(string Root,string OwnerId,string PythonExecutable,string PythonHash,
    Ecp5JobRegistration? Registration,Ecp5JobPolicy Policy);
public sealed record Ecp5InstalledRoots(string OssRoot,string OssArchive,string OpenStaRoot,string DotnetRoot,string ManagedHostRoot);
public sealed record Ecp5ControlledLimits(int WallMilliseconds=5000,int TerminateMilliseconds=1000,
    long MemoryBytes=268435456,long StorageBytes=2097152,int StdoutBytes=65536,int StderrBytes=65536,int Processes=6);
public sealed record Ecp5JobStatus(string OwnerId,Guid JobId,Guid AttemptId,string CandidateId,Guid? PreviousJobId,
    string PassivePlanHash,string JobPlanHash,string Lifecycle,string ProcessOutcome,string VerificationOutcome,
    string Code,int? ExitCode,string RequestedScope,int CompletedStages,bool Qualified,int ArtifactCount);
public sealed record Ecp5StageStatus(string StageId,string ProcessCode,int? ExitCode,string Verification,
    string StdoutHash,string StderrHash,string[] Outputs,IReadOnlyList<Ecp5ProducedArtifact>? Artifacts=null);
public sealed record Ecp5ProducedArtifact(string ProducerStage,string LogicalPath,string Sha256,long Bytes);
public sealed record Ecp5StageEvent(Guid JobId,Guid AttemptId,Ecp5StageStatus Stage);

/// <summary>Only genuine library planning plus a retained request can create a native task.</summary>
public sealed class Ecp5SelectedTask
{
    internal Ecp5SelectedTask(Ecp5OfflineInput? input,string requestHash,EdaDocument? passive,EdaDocument executable,
        string key,string scope,Ecp5ExecutionLimits limits,Guid? previous,EdaLocalWorker? controlledWorker=null)
    {Input=input;RequestHash=requestHash;Passive=passive;Executable=executable;Key=key;Scope=scope;Limits=limits;Previous=previous;ControlledWorker=controlledWorker;}
    internal Ecp5OfflineInput? Input{get;}
    internal string RequestHash{get;}
    public EdaDocument? Passive{get;}
    public EdaDocument Executable{get;}
    internal string Key{get;}
    internal string Scope{get;}
    internal Ecp5ExecutionLimits Limits{get;}
    internal Guid? Previous{get;}
    internal EdaLocalWorker? ControlledWorker{get;}
    internal string ContentHash=>CanonicalJson.Hash(CanonicalJson.Parse(System.Text.Json.JsonSerializer.Serialize(new
        {passivePlanHash=Passive?.Identity,jobPlanHash=Executable.Identity,previousJobId=Previous})));
}
