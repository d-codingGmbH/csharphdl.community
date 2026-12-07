using System.Text.Json;
using CSharpHDL.Protocol;

namespace CSharpHDL.Eda;

public sealed class EdaJobException(string code, string message) : Exception(message)
{ public string Code { get; } = code; }

/// <summary>Trusted host registration, never accepted from a serialized user plan.</summary>
public sealed record EdaLocalWorker(string Id, string Executable, string ExecutableHash,
    IReadOnlyList<string> Arguments, string ResourceKey, IReadOnlyDictionary<string,string>? TrustedFiles=null);

public sealed record EdaJobPolicy(int ParallelJobs = 2, int ResourceSlots = 2,
    int MaxJobs = 16, long StoreBytes = 33554432, int LockMilliseconds = 2000);

public sealed record EdaJobOptions(string Root, Guid OwnerId, string PythonExecutable,
    string PythonHash, IReadOnlyList<EdaLocalWorker> Workers, EdaJobPolicy Policy);

public sealed record EdaJobStatus(Guid OwnerId, Guid JobId, Guid AttemptId, Guid CandidateId,
    Guid? PreviousJobId, string PlanHash, string Lifecycle, string Verification,
    string Code, int? ExitCode, bool Synthetic, bool Qualified, int ArtifactCount);

public sealed record EdaJobArtifact(string LogicalPath, string Sha256, long Bytes);
public sealed record EdaJobArtifactPage(int Offset, int TotalCount, IReadOnlyList<EdaJobArtifact> Items, bool HasMore);

/// <summary>Local trusted validation callback is not serialized or recoverable authority.</summary>
public sealed class EdaSyntheticTask
{
    internal EdaSyntheticTask(EdaDocument offline, string retainedIdentity, string workerId,
        string key, Action revalidate, Guid? previous)
    { Offline=offline; RetainedIdentity=retainedIdentity; WorkerId=workerId; Key=key; Revalidate=revalidate; Previous=previous; }
    internal EdaDocument Offline { get; }
    internal string RetainedIdentity { get; }
    internal string WorkerId { get; }
    internal string Key { get; }
    internal Action Revalidate { get; }
    internal Guid? Previous { get; }
    internal EdaDocument Plan => EdaWire.Parse(Offline.Data.GetProperty("plan"));
    internal string ContentHash => CanonicalJson.Hash(CanonicalJson.Parse(JsonSerializer.Serialize(new
        { offlineHash=Offline.Identity, workerId=WorkerId, previousJobId=Previous })));
}
