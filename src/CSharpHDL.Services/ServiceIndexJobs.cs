using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using CSharpHDL.Traces;

namespace CSharpHDL.Services;

public sealed class ServiceIndexJobsOptions
{
    public required string Root { get; init; }
    public required string DotnetPath { get; init; }
    public required string WorkerPath { get; init; }
}

public sealed record ServiceIndexJobStatus(string JobId, bool Acknowledged, bool Terminal, bool Stopped,
    int? ExitCode, string Outcome, long Bytes, ulong Rows, string? IndexIdentity, string? TraceHash,
    long SourceBytes, string? Diagnostic);

/// <summary>Trusted local process owner for finite trace indexing, never native execution authority.</summary>
public sealed class ServiceIndexJobs : IDisposable
{
    private sealed class Job
    {
        internal required string Id, Directory;
        internal required Process Process;
        internal required ServiceTraceIndexOptions Options;
        internal readonly TaskCompletionSource Cancel = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Monitor = Task.CompletedTask;
        internal bool Acknowledged, Terminal, Stopped;
        internal int? ExitCode;
        internal int OutputBytes, Flood;
        internal string Outcome = "Running";
        internal string? Diagnostic;
    }
    private static readonly JsonSerializerOptions Json = new()
    { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    private readonly ServiceIndexJobsOptions options;
    private readonly Dictionary<string, Job> jobs = new(StringComparer.Ordinal);
    private readonly object gate = new();
    private bool disposed;
    public ServiceIndexJobs(ServiceIndexJobsOptions options)
    {
        this.options = options;
        foreach (string path in new[] { options.Root, options.DotnetPath, options.WorkerPath }) TraceFileBoundary.RejectLinks(path);
        ServiceWire.Require(File.Exists(options.DotnetPath) && File.Exists(options.WorkerPath) && options.WorkerPath.EndsWith(".dll", StringComparison.Ordinal),
            "WorkerUnavailable", "Configured exact .NET host and worker DLL are required.", TraceOperationResult.Unavailable);
    }
    public ServiceIndexJobStatus Start(ServiceTraceIndexOptions build)
    {
        lock (gate)
        {
            ServiceWire.Require(!disposed, "DisposedHandle", "Job owner is disposed.", TraceOperationResult.Unavailable);
            ServiceWire.Require(jobs.Count < 16 && jobs.Values.All(j => j.Terminal && j.Stopped), "JobLimit", "One concurrent job and sixteen jobs per owner are allowed.", TraceOperationResult.ResourceLimit);
            ServiceWire.Require(build.MaxBuildSeconds is >= 1 and <= 180, "JobDeadline", "A finite build deadline is required.");
            string id = Guid.NewGuid().ToString("N"), directory = Path.Combine(options.Root, id);
            TraceFileBoundary.RejectLinks(directory); Directory.CreateDirectory(directory);
            byte[] config = JsonSerializer.SerializeToUtf8Bytes(build, Json);
            ServiceWire.Require(config.Length <= 65536, "JobConfiguration", "Job configuration exceeds its bound.", TraceOperationResult.ResourceLimit);
            File.WriteAllBytes(Path.Combine(directory, "config.json"), config);
            var start = new ProcessStartInfo(options.DotnetPath) { UseShellExecute = false, RedirectStandardOutput = true,
                RedirectStandardError = true, CreateNoWindow = true, WorkingDirectory = directory };
            foreach (string argument in new[] { options.WorkerPath, "build", Path.Combine(directory, "config.json"), Path.Combine(directory, "cancel"),
                Path.Combine(directory, "progress.json"), Path.Combine(directory, "result.json") }) start.ArgumentList.Add(argument);
            var process = new Process { StartInfo = start };
            try { process.Start(); }
            catch (System.ComponentModel.Win32Exception)
            { process.Dispose(); throw ServiceWire.Error("WorkerUnavailable", "Configured owned worker could not start.", TraceOperationResult.Unavailable); }
            catch { process.Dispose(); throw; }
            var job = new Job { Id = id, Directory = directory, Process = process, Options = build };
            jobs.Add(id, job); job.Monitor = Monitor(job); return Read(job);
        }
    }
    public ServiceIndexJobStatus Status(string id) { lock (gate) return Read(Find(id)); }
    public ServiceIndexJobStatus Cancel(string id)
    {
        lock (gate)
        {
            var job = Find(id);
            if (!job.Terminal) RequestStop(job);
            return Read(job);
        }
    }
    private Job Find(string id)
    {
        ServiceWire.Require(jobs.TryGetValue(id, out _), "UnknownJob", "Job is not owned by this session.", TraceOperationResult.ForeignContext);
        return jobs[id];
    }
    private void RequestStop(Job job)
    {
        try
        {
            string path = Path.Combine(job.Directory, "cancel"); TraceFileBoundary.RejectLinks(path);
            File.WriteAllBytes(path, []); job.Acknowledged = true;
        }
        finally { job.Cancel.TrySetResult(); }
    }
    private async Task Drain(Job job, Stream stream)
    {
        byte[] buffer = new byte[4096];
        try
        {
            int count;
            while ((count = await stream.ReadAsync(buffer).ConfigureAwait(false)) != 0)
                if (Interlocked.Add(ref job.OutputBytes, count) > 65536 && Interlocked.Exchange(ref job.Flood, 1) == 0)
                    lock (gate) { if (!job.Terminal) RequestStop(job); }
        }
        catch (IOException) { }
    }
    private async Task Monitor(Job job)
    {
        Task stdout = Drain(job, job.Process.StandardOutput.BaseStream), stderr = Drain(job, job.Process.StandardError.BaseStream);
        Task exited = job.Process.WaitForExitAsync();
        Task reason = await Task.WhenAny(exited, job.Cancel.Task, Task.Delay(TimeSpan.FromSeconds(job.Options.MaxBuildSeconds))).ConfigureAwait(false);
        if (reason != exited)
        {
            lock (gate)
            {
                try { if (!job.Acknowledged) RequestStop(job); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or TraceContractException)
                { job.Diagnostic = "CancelSignalUnavailable"; }
            }
            if (await Task.WhenAny(exited, Task.Delay(1750)).ConfigureAwait(false) != exited)
            {
                try { job.Process.Kill(); } catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                await Task.WhenAny(exited, Task.Delay(250)).ConfigureAwait(false);
            }
        }
        lock (gate)
        {
            job.Stopped = job.Process.HasExited; job.Terminal = true;
            job.ExitCode = job.Stopped ? job.Process.ExitCode : null;
            job.Outcome = job.Stopped ? "Fail" : "StopFailed";
            job.Diagnostic = job.Stopped ? "MissingResult" : "WorkerDidNotStop";
            if (job.Stopped && File.Exists(Path.Combine(job.Directory, "result.json")))
            {
                try
                {
                    var result = ReadDocument(job, "result.json");
                    string? outcome = result.GetProperty("outcome").GetString();
                    string? identity = result.GetProperty("indexIdentity").GetString();
                    long sourceBytes = result.GetProperty("sourceBytes").GetInt64(); _ = result.GetProperty("rows").GetUInt64();
                    bool pass = outcome == "Pass" && job.ExitCode == 0 && TraceWire.IsHash(identity!) && sourceBytes >= 0 &&
                        result.GetProperty("traceHash").GetString() == job.Options.ExpectedTraceHash;
                    job.Outcome = pass ? "Pass" : outcome == "Canceled" && job.ExitCode == 3 ? "Canceled" : "Fail";
                    job.Diagnostic = result.GetProperty("diagnostic").GetString();
                }
                catch (Exception error) when (error is JsonException or InvalidOperationException or IOException or UnauthorizedAccessException or
                    KeyNotFoundException or FormatException or OverflowException or ServiceContractException or TraceContractException)
                { job.Outcome = "Fail"; job.Diagnostic = "MalformedWorkerResult"; }
            }
            if (Volatile.Read(ref job.Flood) != 0) { job.Outcome = "Fail"; job.Diagnostic = "WorkerOutputLimit"; }
            else if (job.Stopped && job.Acknowledged && job.Outcome != "Pass") { job.Outcome = "Canceled"; job.Diagnostic ??= "BuildCanceled"; }
        }
        await Task.WhenAny(Task.WhenAll(stdout, stderr), Task.Delay(100)).ConfigureAwait(false);
    }
    private static JsonElement ReadDocument(Job job, string name)
    {
        string path = Path.Combine(job.Directory, name); TraceFileBoundary.RejectLinks(path);
        ServiceWire.Require(new FileInfo(path).Length <= 65536, "JobReportLimit", "Worker report exceeds its bound.", TraceOperationResult.ResourceLimit);
        using var stream = File.OpenRead(path);
        byte[] bytes = new byte[65537]; int length = 0, read;
        while (length < bytes.Length && (read = stream.Read(bytes, length, bytes.Length - length)) != 0) length += read;
        ServiceWire.Require(length <= 65536, "JobReportLimit", "Worker report exceeds its bound.", TraceOperationResult.ResourceLimit);
        using var document = JsonDocument.Parse(bytes.AsMemory(0, length));
        string[] expected = name == "progress.json" ? ["bytes", "rows"] : ["outcome", "indexIdentity", "traceHash", "rows", "sourceBytes", "diagnostic"];
        string[] fields = document.RootElement.EnumerateObject().Select(p => p.Name).ToArray();
        ServiceWire.Require(fields.Length == expected.Length && fields.Order(StringComparer.Ordinal).SequenceEqual(expected.Order(StringComparer.Ordinal)),
            "JobReportFields", "Exact worker report fields required.");
        return document.RootElement.Clone();
    }
    private static ServiceIndexJobStatus Read(Job job)
    {
        long bytes = 0, sourceBytes = 0; ulong rows = 0; string? identity = null, hash = null;
        try
        {
            if (File.Exists(Path.Combine(job.Directory, "progress.json")))
            { var p = ReadDocument(job, "progress.json"); bytes = p.GetProperty("bytes").GetInt64(); rows = p.GetProperty("rows").GetUInt64(); }
            if (job.Terminal && job.Outcome == "Pass")
            { var r = ReadDocument(job, "result.json"); identity = r.GetProperty("indexIdentity").GetString(); hash = r.GetProperty("traceHash").GetString(); sourceBytes = r.GetProperty("sourceBytes").GetInt64(); rows = r.GetProperty("rows").GetUInt64(); }
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or IOException or UnauthorizedAccessException or
            KeyNotFoundException or FormatException or OverflowException or ServiceContractException or TraceContractException)
        { if (job.Terminal) { job.Outcome = "Fail"; job.Diagnostic = "MalformedWorkerReport"; } }
        return new(job.Id, job.Acknowledged, job.Terminal, job.Stopped, job.ExitCode, job.Outcome, bytes, rows, identity, hash, sourceBytes, job.Diagnostic);
    }
    public void Dispose()
    {
        Task[] monitors;
        lock (gate)
        {
            if (disposed) return; disposed = true;
            foreach (var job in jobs.Values.Where(j => !j.Terminal)) RequestStop(job);
            monitors = jobs.Values.Select(j => j.Monitor).ToArray();
        }
        Task.WhenAll(monitors).Wait(TimeSpan.FromSeconds(3));
        lock (gate) foreach (var job in jobs.Values.Where(j => j.Stopped)) job.Process.Dispose();
    }
}
