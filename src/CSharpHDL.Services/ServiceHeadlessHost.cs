using System.Text.Json;
using CSharpHDL.Protocol;
using CSharpHDL.Traces;

namespace CSharpHDL.Services;

public sealed class ServiceHeadlessOptions
{
    public required ServiceTraceIndexOptions Index { get; init; }
    public required string WorkRoot { get; init; }
    public ServiceIndexJobsOptions? Jobs { get; init; }
    public ServiceTraceIndexOptions? JobBuild { get; init; }
    public ServiceFormatToolsOptions? Formats { get; init; }
    public IReadOnlyList<ServiceImportRegistration> Imports { get; init; } = [];
    public int DebugSessionLifetimeSeconds { get; init; } = 1800;
}

/// <summary>Trusted startup composition. Wire operations cannot select files, hosts or arbitrary processes.</summary>
public sealed class ServiceHeadlessHost : IDisposable
{
    private readonly List<IDisposable> owned = [];
    private bool disposed;
    public ServiceHeadlessHost(ServiceHeadlessOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ServiceWire.Require((options.Jobs == null) == (options.JobBuild == null), "HostConfiguration", "Job owner and explicit build inputs must be configured together.");
        ServiceWire.Require(options.DebugSessionLifetimeSeconds is >= 1 and <= 1800, "DebugSessionLifetime", "Recorded session lifetime must be 1..1800 seconds.");
        TraceFileBoundary.RejectLinks(options.WorkRoot);
        ServiceWire.Require(!File.Exists(options.WorkRoot), "HostConfiguration", "Work root must be a trusted directory.");
        Application = new ServiceApplication();
        try
        {
            var index = ServiceTraceIndex.Open(options.Index); Own(index);
            Application.Register(index.CreateResource());
            Application.Register(new ServiceRecordedDebug(index, sessionLifetimeSeconds: options.DebugSessionLifetimeSeconds).CreateResource());
            if (options.Jobs != null)
            {
                foreach (string path in new[] { options.Jobs.Root, options.Jobs.DotnetPath, options.Jobs.WorkerPath, options.JobBuild!.Root, options.JobBuild.SourcePath })
                    TraceFileBoundary.RejectLinks(path);
                var jobs = new ServiceIndexJobs(options.Jobs); Own(jobs);
                RegisterJobs(index, jobs, options.JobBuild!);
            }
            ServiceExchangeResources.Register(Application, index, options.WorkRoot, options.Formats, options.Imports, Own);
        }
        catch (Exception startup)
        {
            try { Dispose(); }
            catch (Exception cleanup) { throw new AggregateException("Host startup and owned cleanup failed.", startup, cleanup); }
            throw;
        }
    }
    public ServiceApplication Application { get; }
    public string Dispatch(string json, CancellationToken cancellation = default) => Application.Dispatch(json, cancellation);
    private void Own(IDisposable resource) => owned.Add(resource);
    private void RegisterJobs(ServiceTraceIndex index, ServiceIndexJobs jobs, ServiceTraceIndexOptions build)
    {
        string configuration = CanonicalJson.Hash(JsonSerializer.SerializeToElement(new
        {
            profile = "m24-index-jobs-v1", traceHash = build.ExpectedTraceHash, sourceGeneration = build.SourceGeneration,
            build.MaxBuildSeconds, build.MaxCacheBytes, build.MaxReadBytes, build.MaxStoreBytes, build.MaxIndexBytes
        }));
        string emptySources = CanonicalJson.Hash(JsonSerializer.SerializeToElement(Array.Empty<object>()));
        var identity = new ServiceIdentity("recordings", "m24-index-jobs-v1", configuration, "recorded-index-build", build.ExpectedTraceHash,
            emptySources, emptySources, build.SourceGeneration, null, null, build.ExpectedTraceHash, null,
            CanonicalJson.Hash(JsonSerializer.SerializeToElement(new { configuration, parentContextId = index.Context.ContextId })));
        var context = new ServiceContext("m24-index-jobs-v1", identity, "historical", new[] { "trace.open", "trace.status", "trace.cancel" }, index.Context.Limits);
        static ServiceResult Result(ServiceIndexJobStatus status) => new(status, status.Outcome switch
        {
            "Running" or "Pass" => TraceOperationResult.Succeeded, "Canceled" => TraceOperationResult.Canceled,
            _ => TraceOperationResult.Incomplete
        });
        // No current provider: status reports only this owner's existing opaque jobs.
        Application.Register(new(context, new Dictionary<string, ServiceHandler>
        {
            ["trace.open"] = (request, current, token) =>
            {
                token.ThrowIfCancellationRequested(); var started = jobs.Start(build);
                if (token.IsCancellationRequested) { jobs.Cancel(started.JobId); token.ThrowIfCancellationRequested(); }
                return Result(started);
            },
            ["trace.status"] = (request, current, token) =>
            { token.ThrowIfCancellationRequested(); return Result(jobs.Status(request.Parameters.GetProperty("jobId").GetString()!)); },
            ["trace.cancel"] = (request, current, token) =>
            { token.ThrowIfCancellationRequested(); return Result(jobs.Cancel(request.Parameters.GetProperty("jobId").GetString()!)); }
        }));
    }
    public void Dispose()
    {
        if (disposed) return; disposed = true;
        List<Exception>? failures = null;
        for (int i = owned.Count - 1; i >= 0; i--)
            try { owned[i].Dispose(); } catch (Exception error) { (failures ??= []).Add(error); }
        owned.Clear();
        if (failures != null) throw new AggregateException("Owned headless resources did not all dispose cleanly.", failures);
    }
}
