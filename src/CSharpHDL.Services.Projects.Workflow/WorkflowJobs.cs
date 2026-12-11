using System.Text.Json;
using CSharpHDL.Traces;

namespace CSharpHDL.Services.Projects.Workflow;

public sealed partial class WorkflowCatalog
{
    private const long StoreLimit = 671088640;
    private const int RetainedJobLimit = 16;
    private const int RequestReceiptLimit = 4096;
    private readonly Dictionary<string, Job> jobs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Intent, string Job)> keys = new(StringComparer.Ordinal);
    private sealed class Job
    {
        internal required string Id, Kind, Context, SourceIdentity, RequestIdentity, Root;
        internal required WorkflowProject? Project;
        internal readonly CancellationTokenSource Cancellation = new();
        internal Task Task = Task.CompletedTask;
        internal string State = "Queued", Code = "NotEvaluated";
        internal bool Stopped, CancelRequested;
        internal object? Build;
        internal object? Result;
        internal WorkflowNativeTest? Native;
        internal Artifact[] Artifacts = [];
    }
    private sealed record Artifact(string Id, string Sha256, long Bytes);

    private void NoActiveJob() => Need(jobs.Values.All(j => j.Task.IsCompleted && j.Stopped), "JobActiveOrStopUnconfirmed");

    private object? Replay(string kind, string key, string intent, WorkflowProject project)
    {
        if (!keys.TryGetValue(key, out var existing)) return null;
        Need(existing.Intent == RequestIntent(kind, intent, project), "IdempotencyConflict");
        return new { job = JobView(jobs[existing.Job]), reused = true };
    }

    private string RequestIntent(string kind, string intent, WorkflowProject project) =>
        Identity(new { kind, intent, contextId, source = project.CommonSourceIdentity });

    private object Start(string kind, string key, string intent, WorkflowProject project, Func<Job, CancellationToken, Task<object>> work,
        object? build = null)
    {
        if (Replay(kind, key, intent, project) is { } replay) return replay;
        string requestIntent = RequestIntent(kind, intent, project);
        Need(keys.Count < RequestReceiptLimit, "RequestReceiptLimit");
        Need(jobs.Values.Count(j => j.State != "Released") < RetainedJobLimit, "JobRetentionLimit");
        NoActiveJob();
        long reservation = kind == "build" ? 537919488 : kind == "export" ? 67108864 : 16777216;
        Need(MeasureOwner() <= StoreLimit - reservation, "StoreLimit");
        string id = Guid.NewGuid().ToString("N"); string root = Path.Combine(ownerRoot, "job-" + id);
        var job = new Job { Id = id, Kind = kind, Context = contextId!, SourceIdentity = project.CommonSourceIdentity,
            RequestIdentity = Identity(new { schema = "chdl.services.m29.job-binding.v1", ownerId, contextId, jobId = id, key, requestIntent }),
            Project = project, Root = root, Build = build };
        Directory.CreateDirectory(root); jobs.Add(id, job); keys.Add(key, (requestIntent, id));
        job.Cancellation.CancelAfter(TimeSpan.FromSeconds(kind == "build" ? 1200 : kind == "export" ? 60 : 30));
        job.Task = Task.Run(async () =>
        {
            try
            {
                lock (gate) job.State = "Running";
                var result = await work(job, job.Cancellation.Token).ConfigureAwait(false);
                _ = project.ReadCurrent(job.Cancellation.Token);
                var artifacts = Inventory(job.Root, kind == "build" ? 537919488 : reservation);
                lock (gate)
                {
                    job.Cancellation.Token.ThrowIfCancellationRequested();
                    Need(!retired && current == project && contextId == job.Context, "StaleContext");
                    job.Artifacts = artifacts; job.Result = result; job.State = "Completed"; job.Code = "Completed"; job.Stopped = true;
                }
            }
            catch (Exception error) when (error is not OutOfMemoryException and not StackOverflowException)
            {
                var mapped = Map(error);
                lock (gate)
                {
                    job.Code = mapped.Code;
                    job.Stopped = mapped.Code is not ("StopUnconfirmed" or "TerminationUnconfirmed" or "ProcessOwnership" or
                        "GuardianLost" or "GuardianFault" or "FunctionalGuardIncomplete");
                    job.State = !job.Stopped ? "StopUnconfirmed" : mapped.Outcome == "Canceled" ?
                        job.CancelRequested || retired || disposed ? "Canceled" : "TimedOut" : mapped.Outcome == "Stale" ? "Stale" : "Failed";
                    try { job.Artifacts = Inventory(job.Root, reservation); }
                    catch (Exception inventoryError) when (inventoryError is IOException or UnauthorizedAccessException or ServiceContractException)
                    { job.Artifacts = []; job.Code = "ArtifactInventoryUnavailable"; }
                }
            }
        });
        return new { job = JobView(job), reused = false };
    }

    private object JobControl(string operation, JsonElement expected, JsonElement parameters, CancellationToken token)
    {
        string[] fields = operation == "m29.artifacts" ? ["jobId", "offset", "limit"] :
            operation == "m29.artifact.read" ? ["jobId", "artifactId", "offset", "limit"] : ["jobId"];
        Closed(parameters, fields); var job = OwnedJob(Id(parameters.GetProperty("jobId")), expected);
        if (operation == "m29.job.cancel")
        {
            if (!job.Task.IsCompleted && job.State is "Queued" or "Running" or "Canceling")
            { job.CancelRequested = true; job.State = "Canceling"; job.Cancellation.Cancel(); }
        }
        else if (operation == "m29.job.release")
        {
            Release(job, token);
        }
        else if (operation == "m29.artifacts")
        {
            Need(job.Task.IsCompleted && job.State is not ("Released" or "Releasing"), "ArtifactsUnavailable");
            int offset = parameters.GetProperty("offset").GetInt32(), limit = parameters.GetProperty("limit").GetInt32();
            Need(offset >= 0 && offset <= job.Artifacts.Length && limit is >= 1 and <= 32, "ArtifactRange");
            var selected = job.Artifacts.Skip(offset).Take(limit).Select(a => new { artifactId = a.Id, sha256 = a.Sha256, bytes = a.Bytes }).ToArray();
            return new { jobId = job.Id, total = job.Artifacts.Length, artifacts = selected,
                nextOffset = offset + selected.Length, hasMore = offset + selected.Length < job.Artifacts.Length,
                current = false, retainedArtifactsGrantAuthority = false };
        }
        else if (operation == "m29.artifact.read")
        {
            Need(job.Task.IsCompleted && job.State is not ("Released" or "Releasing"), "ArtifactsUnavailable");
            string artifactId = parameters.GetProperty("artifactId").GetString()!;
            var artifact = job.Artifacts.SingleOrDefault(a => a.Id == artifactId); Need(artifact != null, "ForeignArtifact");
            long offset = parameters.GetProperty("offset").GetInt64(); int limit = parameters.GetProperty("limit").GetInt32();
            Need(offset >= 0 && offset <= artifact!.Bytes && limit is >= 1 and <= 65536, "ArtifactRange");
            string path = Path.Combine(job.Root, artifactId); TraceFileBoundary.RejectLinks(path);
            Need(HashArtifact(path, artifact.Bytes) == artifact.Sha256, "ArtifactChanged");
            using var file = File.OpenRead(path); Need(file.Length == artifact.Bytes, "ArtifactChanged"); file.Position = offset;
            var bytes = new byte[(int)Math.Min(limit, artifact.Bytes - offset)]; file.ReadExactly(bytes);
            Need(file.Length == artifact.Bytes && new FileInfo(path).Length == artifact.Bytes, "ArtifactChanged");
            return new { jobId = job.Id, artifactId, contentHash = artifact.Sha256, offset, totalBytes = artifact.Bytes,
                encoding = "base64", content = Convert.ToBase64String(bytes), nextOffset = offset + bytes.Length,
                hasMore = offset + bytes.Length < artifact.Bytes, current = false, retainedArtifactGrantsAuthority = false };
        }
        return new { job = JobView(job) };
    }

    private void Release(Job job, CancellationToken token)
    {
        if (job.State == "Released") return;
        Need(job.Task.IsCompleted && job.Stopped, "StopUnconfirmed");
        job.Native?.Release(token);
        job.Native = null;
        job.State = "Releasing";
        Need(job.Root == Path.Combine(ownerRoot, "job-" + job.Id), "ForeignOutput");
        TraceFileBoundary.RejectLinks(job.Root);
        if (Directory.Exists(job.Root))
        {
            // Validate the still-owned tree even after a partially completed release.
            void CheckTree(string directory, int depth)
            {
                Need(depth <= 32, "ArtifactDepth");
                foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    token.ThrowIfCancellationRequested();
                    TraceFileBoundary.RejectLinks(entry);
                    if (Directory.Exists(entry)) CheckTree(entry, depth + 1);
                }
            }
            CheckTree(job.Root, 0);
            token.ThrowIfCancellationRequested();
            Directory.Delete(job.Root, recursive: true);
        }
        job.Cancellation.Dispose();
        job.Artifacts = [];
        job.Project = null;
        job.Result = null;
        job.Task = Task.CompletedTask;
        job.State = "Released";
    }

    private Job OwnedJob(string id, JsonElement expected)
    {
        Need(jobs.TryGetValue(id, out var job) && expected.ValueKind == JsonValueKind.String && expected.GetString() == job.Context, "ForeignJob");
        return job!;
    }
    private object JobView(Job job) => new { schema = "chdl.services.m29.job.v1", jobId = job.Id, ownerId,
        contextId = job.Context, sourceIdentity = job.SourceIdentity, requestIdentity = job.RequestIdentity,
        kind = job.Kind, state = job.State, code = job.Code, executionStopped = job.Stopped,
        cancelRequested = job.CancelRequested, contextRegistered = !retired && current == job.Project && contextId == job.Context,
        build = job.Build, result = job.Result, artifactCount = job.Artifacts.Length, retainedArtifactsGrantAuthority = false, deviceActions = 0 };

    private static void WriteFiles(string root, IReadOnlyDictionary<string, byte[]> files)
    {
        Need(files.Count is > 0 and <= 64 && files.Values.Sum(b => (long)b.Length) <= 67108864, "ArtifactLimit");
        foreach (var pair in files)
        {
            Need(pair.Key.Length is > 0 and <= 256 && !Path.IsPathRooted(pair.Key) && !pair.Key.Contains('\\') &&
                !pair.Key.Split('/').Any(p => p is "" or "." or ".."), "ArtifactPath");
            string path = Path.Combine(root, pair.Key); TraceFileBoundary.RejectLinks(path); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write); output.Write(pair.Value);
        }
    }
    private static Artifact[] Inventory(string root, long maximum)
    {
        long total = 0; var rows = new List<Artifact>();
        void Walk(string directory, int depth)
        {
            Need(depth <= 32, "ArtifactDepth"); TraceFileBoundary.RejectLinks(directory);
            foreach (string path in Directory.EnumerateFileSystemEntries(directory))
            {
                TraceFileBoundary.RejectLinks(path);
                if (Directory.Exists(path)) { Walk(path, depth + 1); continue; }
                long bytes = new FileInfo(path).Length; total += bytes;
                Need(rows.Count < 4096 && total <= maximum, "ArtifactLimit");
                rows.Add(new(Path.GetRelativePath(root, path).Replace('\\', '/'), HashArtifact(path, bytes), bytes));
            }
        }
        Walk(root, 0); return rows.OrderBy(r => r.Id, StringComparer.Ordinal).ToArray();
    }
    private static string HashArtifact(string path, long bytes)
    {
        Need(bytes <= 134217728, "ArtifactFileLimit"); using var file = File.OpenRead(path); Need(file.Length == bytes, "ArtifactChanged");
        string hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(file));
        Need(file.Length == bytes && new FileInfo(path).Length == bytes, "ArtifactChanged"); return hash;
    }
    private long MeasureOwner()
    {
        long total = 0; int entries = 0;
        void Walk(string root, int depth)
        {
            Need(depth <= 32, "StoreDepth"); TraceFileBoundary.RejectLinks(root);
            foreach (string path in Directory.EnumerateFileSystemEntries(root))
            {
                Need(++entries <= 32768, "StoreEntries"); TraceFileBoundary.RejectLinks(path);
                if (Directory.Exists(path)) Walk(path, depth + 1);
                else { total += new FileInfo(path).Length; Need(total <= StoreLimit, "StoreLimit"); }
            }
        }
        Walk(ownerRoot, 0); return total;
    }

    public async ValueTask DisposeAsync()
    {
        Job[] owned;
        int released;
        lock (gate)
        {
            if (disposed) return; disposed = true; retired = true;
            owned = jobs.Values.Where(j => j.State != "Released").ToArray();
            released = jobs.Count - owned.Length;
            foreach (var job in owned.Where(j => !j.Task.IsCompleted)) job.Cancellation.Cancel();
        }
        bool stopped = false;
        try
        {
            await Task.WhenAll(owned.Select(j => j.Task)).WaitAsync(TimeSpan.FromSeconds(20)).ConfigureAwait(false);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            foreach (var job in owned) if (job.Stopped) job.Native?.Release(deadline.Token);
            stopped = owned.All(j => j.Stopped);
        }
        finally
        {
            string record = JsonSerializer.Serialize(new { schema = "chdl.services.m29.transport-cleanup.v1", ownerId,
                processId = Environment.ProcessId,
                startedUtc = System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime().ToString("O"),
                stopped, disposition = stopped ? "Confirmed" : "StopUnconfirmed", jobs = owned.Select(JobView), releasedJobs = released, deviceActions = 0 }, Json);
            string path = Path.Combine(ownerRoot, "transport-cleanup.json");
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write); var bytes = System.Text.Encoding.UTF8.GetBytes(record); file.Write(bytes); file.Flush(true);
        }
        if (!stopped) throw Error("StopUnconfirmed", TraceOperationResult.Unavailable);
    }
}
