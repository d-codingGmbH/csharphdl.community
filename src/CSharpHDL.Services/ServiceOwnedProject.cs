using System.Text.Json;
using CSharpHDL.Protocol;
using CSharpHDL.Traces;

namespace CSharpHDL.Services;

public sealed class ServiceProjectOptions
{
    public required string ProjectId { get; init; }
    public required string ResourceId { get; init; }
    public required string WorkspaceRoot { get; init; }
    public required string ProjectPath { get; init; }
    public required TraceArtifactStore Store { get; init; }
    public required string ReceiptId { get; init; }
    public TraceInspectionMode SourceMode { get; init; } = TraceInspectionMode.CurrentCatalogVerified;
    public long Generation { get; init; } = 1;
    public Func<long>? CurrentGeneration { get; init; }
    public Func<bool>? HasUnsavedChanges { get; init; }
    public TimeProvider Clock { get; init; } = TimeProvider.System;
    public TimeSpan Lifetime { get; init; } = TimeSpan.FromMinutes(30);
}

/// <summary>Read-only adapter over an actual owned M06/M07 terminal closure. Opening never runs or replays.</summary>
public sealed class ServiceOwnedProject : IDisposable
{
    private readonly ServiceProjectOptions options;
    private readonly TraceOwnedSnapshot admitted;
    private readonly DateTimeOffset expires;
    private bool disposed;
    private ServiceOwnedProject(ServiceProjectOptions options, ServiceProjectMetadata metadata, TraceOwnedSnapshot snapshot)
    {
        this.options = options; Metadata = metadata; admitted = snapshot; expires = options.Clock.GetUtcNow() + options.Lifetime;
        var origin = snapshot.Origin.Identity;
        string catalog = origin.GetProperty("sourceCatalogHash").GetString()!;
        var identity = new ServiceIdentity(options.ProjectId, options.ResourceId,
            CanonicalJson.Hash(JsonSerializer.SerializeToElement(new { project = metadata.ProjectFileHash, nativeRequest = snapshot.Origin.Key.RequestIdentity })),
            origin.GetProperty("modelId").GetString()!, origin.GetProperty("contentHash").GetString()!, catalog,
            CanonicalJson.Hash(snapshot.Map.Data.GetProperty("sources")), options.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture),
            snapshot.Origin.Key.RunId.ToString("D"), snapshot.Origin.Key.AttemptId.ToString("D"), snapshot.Archive.Identity, snapshot.Map.Identity,
            CanonicalJson.Hash(JsonSerializer.SerializeToElement(new { instances = snapshot.Map.Data.GetProperty("instances"), signals = snapshot.Map.Data.GetProperty("signals") })));
        Context = ServiceWire.ParseContext(ServiceWire.ContextJson(new("m24-owned-m07-v1", identity,
            options.SourceMode == TraceInspectionMode.CurrentCatalogVerified ? "current" : "historical",
            new[] { "project.resolve", "source.resolve", "trace.open", "trace.validate" }, new ServiceLimits())));
    }
    public ServiceContext Context { get; }
    public ServiceProjectMetadata Metadata { get; }
    public static ServiceOwnedProject Open(ServiceProjectOptions options, CancellationToken cancellation = default)
    {
        ServiceWire.Require(options.Generation >= 0 && options.Lifetime > TimeSpan.Zero && options.Lifetime <= TimeSpan.FromHours(24) && Enum.IsDefined(options.SourceMode),
            "ProjectOptions", "Finite trusted generation, source mode and lifetime required.");
        if (options.SourceMode == TraceInspectionMode.CurrentCatalogVerified)
            ServiceWire.Require(options.HasUnsavedChanges?.Invoke() != true, "UnsavedSource", "Save or explicitly select historical source.", TraceOperationResult.Stale);
        var metadata = ServiceProjectMetadata.Read(options.WorkspaceRoot, options.ProjectPath);
        return new(options, metadata, options.Store.Open(options.ReceiptId, options.SourceMode, cancellation));
    }
    private TraceOwnedSnapshot Read(CancellationToken cancellation)
    {
        ServiceWire.Require(!disposed, "DisposedHandle", "Project handle is disposed.", TraceOperationResult.Unavailable);
        ServiceWire.Require(options.Clock.GetUtcNow() < expires, "ExpiredHandle", "Project handle expired.", TraceOperationResult.Unavailable);
        ServiceWire.Require(options.CurrentGeneration == null || options.CurrentGeneration() == options.Generation,
            "StaleGeneration", "Project generation changed; explicitly reopen and re-admit the owned artifact.", TraceOperationResult.Stale);
        ServiceWire.Require(options.SourceMode != TraceInspectionMode.CurrentCatalogVerified || options.HasUnsavedChanges?.Invoke() != true,
            "UnsavedSource", "Unsaved current source is unavailable for artifact-bound links.", TraceOperationResult.Stale);
        ServiceWire.Require(ServiceProjectMetadata.Read(options.WorkspaceRoot, options.ProjectPath).ProjectFileHash == Metadata.ProjectFileHash,
            "StaleConfiguration", "Project metadata changed.", TraceOperationResult.Stale);
        var snapshot = options.Store.Open(options.ReceiptId, options.SourceMode, cancellation);
        ServiceWire.Require(snapshot.Origin.OwnerId == admitted.Origin.OwnerId && snapshot.Origin.PublicationIdentity == admitted.Origin.PublicationIdentity &&
            snapshot.Archive.Identity == admitted.Archive.Identity && snapshot.Map.Identity == admitted.Map.Identity,
            "OwnedClosureChanged", "The exact owned terminal closure changed.", TraceOperationResult.ForeignContext);
        return snapshot;
    }
    public ServiceResource CreateResource()
    {
        var sources = admitted.Map.Data.GetProperty("signals").EnumerateArray().Select(s => new ServiceSourceBinding(
            s.GetProperty("source").GetProperty("path").GetString()!, s.GetProperty("instanceId").GetString()!,
            s.GetProperty("storageId").GetString()!, TraceSourceSpan.FromJson(s.GetProperty("source")))).ToArray();
        ServiceResult Inspect(ServiceRequest request, ServiceContext context, CancellationToken cancellation)
        {
            var snapshot = Read(cancellation);
            return new(new { receiptId = snapshot.Receipt.Identity, archiveId = snapshot.Archive.Identity, mapId = snapshot.Map.Identity,
                runId = snapshot.Origin.Key.RunId.ToString("D"), attemptId = snapshot.Origin.Key.AttemptId.ToString("D"),
                requestIdentity = snapshot.Origin.Key.RequestIdentity, originalResultIdentity = CanonicalJson.Hash(snapshot.Origin.OriginalResult),
                originalInputsIdentity = CanonicalJson.Hash(snapshot.Origin.OriginalInputs), snapshot.CurrentSourcesVerified,
                snapshot.OriginalGoalSatisfied, snapshot.ArtifactGoalSatisfied, identity = snapshot.Origin.Identity }, UnderlyingOutcome: snapshot.OriginalOutcome);
        }
        return new(Context, new Dictionary<string, ServiceHandler> { ["trace.open"] = Inspect, ["trace.validate"] = Inspect },
            sources: sources, projectView: (context, cancellation) =>
            {
                var snapshot = Read(cancellation);
                return new { metadata = Metadata, configuration = snapshot.Origin.OriginalResult.GetProperty("context"),
                    instances = snapshot.Map.Data.GetProperty("instances"), signals = snapshot.Map.Data.GetProperty("signals"),
                    sources = snapshot.Map.Data.GetProperty("sources"), originalOutcome = snapshot.OriginalOutcome,
                    snapshot.OriginalGoalSatisfied, snapshot.ArtifactGoalSatisfied, receiptId = snapshot.Receipt.Identity };
            }, currentWithCancellation: cancellation => { Read(cancellation); return Context; });
    }
    public void Dispose() => disposed = true;
}
