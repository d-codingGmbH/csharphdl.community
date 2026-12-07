using System.Globalization;
using System.Reflection;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Protocol;
using CSharpHDL.Runner;
using CSharpHDL.Runner.Cases;
using CSharpHDL.Runner.Models;
using CSharpHDL.Runner.Worker;
using CSharpHDL.Runtime;
using CSharpHDL.Traces.Capture;

namespace CSharpHDL.Traces.Runner;

/// <summary>Explicit owned M06 origin + independently configured current logical-source resource. No execution/replay.</summary>
public sealed class RunnerTraceAuthority : ITraceOriginAuthority
{
    private readonly LocalRunnerOptions originOptions;
    private readonly string currentSourceRoot;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static string AdapterFingerprint { get; } = typeof(RunnerTraceAuthority).Assembly.GetCustomAttributesData().Single(a =>
        a.AttributeType == typeof(AssemblyMetadataAttribute) && a.ConstructorArguments[0].Value as string == "CSharpHDL.Runner.InputFingerprint.v1").ConstructorArguments[1].Value!.ToString()!.ToLowerInvariant();
    public static string ImplementationHash => CanonicalJson.Hash(CanonicalJson.Parse(JsonSerializer.Serialize(new[] { TraceWire.ImplementationHash, AdapterFingerprint, BuiltInRunnerCases.ImplementationIdentity })));

    public RunnerTraceAuthority(LocalRunnerOptions originOptions, string? currentSourceRoot = null)
    {
        this.originOptions = originOptions ?? throw new ArgumentNullException(nameof(originOptions));
        this.currentSourceRoot = Path.GetFullPath(currentSourceRoot ?? originOptions.SourceRoot);
        if (!Path.IsPathFullyQualified(currentSourceRoot ?? originOptions.SourceRoot)) throw new ArgumentException("Trusted absolute current source resource required.");
    }

    public TraceOrigin Read(TraceRunKey key, JsonElement capturePolicy, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TraceFileBoundary.RejectLinks(originOptions.StoreRoot);
        TraceFileBoundary.RejectLinks(Path.Combine(originOptions.StoreRoot, "runs", key.RunId.ToString("D")));
        try
        {
            var controller = LocalRunnerController.OpenExisting(originOptions);
            var query = JsonSerializer.Serialize(new { schema = "chdl.runner.request.v1", operation = "result", runId = key.RunId.ToString("D"), attemptId = key.AttemptId.ToString("D"), requestIdentity = key.RequestIdentity });
            var owned = controller.InspectTerminal(query);
            cancellationToken.ThrowIfCancellationRequested();
            var result = owned.Reply.Document.Data; var inputs = owned.Reply.CapturedInputs!.Data; var context = result.GetProperty("context"); var admission = result.GetProperty("admission");
            if (admission.GetProperty("modelAdmitted").ValueKind != JsonValueKind.True || admission.GetProperty("nativeSessionCreated").ValueKind != JsonValueKind.True || admission.GetProperty("nativeSessionDisposed").ValueKind != JsonValueKind.True)
                throw new TraceContractException("OriginalAdmission", "Original run has no admitted/disposed native identity for trace provenance.", TraceOperationResult.Unavailable);
            var descriptor = RunnerModelData.All.SingleOrDefault(d => d.ContentHash == context.GetProperty("contentHash").GetString())
                ?? throw new TraceContractException("DescriptorUnavailable", "Exact compiled original descriptor unavailable.", TraceOperationResult.Unsupported);
            var identity = NativeTraceData.Identity(owned.OwnerId, owned.Request,
                new(Guid.Parse(result.GetProperty("runId").GetString()!), Guid.Parse(result.GetProperty("attemptId").GetString()!),
                    result.GetProperty("originAttemptId").ValueKind == JsonValueKind.Null ? null : Guid.Parse(result.GetProperty("originAttemptId").GetString()!)),
                result.GetProperty("inputIdentity").GetString()!, result.GetProperty("checkPlanIdentity").GetString()!, descriptor.FrontendVersion,
                admission.GetProperty("builtSdk").GetString()!, admission.GetProperty("runtimeVersion").GetString()!, admission.GetProperty("architecture").GetString()!,
                admission.GetProperty("sourceMode").GetString()!, owned.ProducerImplementationIdentity, capturePolicy);
            return new(owned.OwnerId, key, identity, result, inputs, owned.Identity, owned.CreatedUtc, owned.ExpiresUtc);
        }
        catch (RunnerContractException e)
        {
            throw new TraceContractException(e.Code, "Owned original terminal validation failed: " + e.Message, e.Code switch
            { "ForeignRun" or "OwnershipLost" => TraceOperationResult.ForeignContext, "Conflict" => TraceOperationResult.Stale, "ResourceLimit" or "PayloadLimit" => TraceOperationResult.ResourceLimit, "Expired" => TraceOperationResult.Unavailable, _ => TraceOperationResult.Incomplete });
        }
        catch (IOException) { throw new TraceContractException("OriginUnavailable", "Original committed result/input bytes are missing or unavailable.", TraceOperationResult.Unavailable); }
    }

    public TraceDocument BuildCurrentMap(TraceOrigin origin, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var registry = originOptions.EnableM07Cases ? TraceCases.Register(new GuardedSources(currentSourceRoot)) : BuiltInRunnerCases.Register(RunnerRegistry.BuiltIn, new GuardedSources(currentSourceRoot));
        var metadata = registry.Get(origin.Identity.GetProperty("caseId").GetString()!);
        if (metadata.Context.GetProperty("contentHash").GetString() != origin.Identity.GetProperty("contentHash").GetString() || metadata.Context.GetProperty("implementationHash").GetString() != origin.Identity.GetProperty("runnerImplementationHash").GetString())
            throw new TraceContractException("CurrentDesignStale", "Current registered design/tool identity differs from the owned original.", TraceOperationResult.Stale);
        var request = RunnerWire.CreateRequest(registry, metadata.Id, "trace-map-admission", origin.OriginalResult.GetProperty("seed").GetString(), origin.OriginalResult.GetProperty("parameters"), new RunnerLimits(origin.OriginalResult.GetProperty("limits")));
        try
        {
            var prepared = registry.PrepareTrustedCase(request, cancellationToken);
            var model = RuntimeLoader.Load(prepared.Descriptor, prepared.CurrentSources, request.Limits.ToNativeLimits(), cancellationToken);
            if (model.ModelId != origin.Identity.GetProperty("modelId").GetString() || model.ContentHash != origin.Identity.GetProperty("contentHash").GetString() || model.Identity.SourceMode != RuntimeSourceMode.CurrentCatalogVerified)
                throw new TraceContractException("CurrentDesignStale", "Actual admitted current model differs from original.", TraceOperationResult.Stale);
            return NativeTraceData.Map(origin.Identity, model.Identity, model.Model.Storage, model.Bindings);
        }
        catch (RunnerContractException e) { throw new TraceContractException(e.Code, "Current source/design admission failed: " + e.Message, e.Code == "ResourceLimit" ? TraceOperationResult.ResourceLimit : TraceOperationResult.Stale); }
        catch (RuntimeException e) { throw new TraceContractException(e.Diagnostic.Code ?? "CurrentModel", "Current native model/source admission failed.", e.Failure == RuntimeFailure.ResourceLimit ? TraceOperationResult.ResourceLimit : TraceOperationResult.Stale); }
    }

    /// <summary>Honest pre-recorder publication: no re-simulation/backfilled observations, required capture goal remains false.</summary>
    public TracePublication PrepareUncaptured(TraceRunKey key, JsonElement policy, CancellationToken cancellationToken = default)
    {
        _ = TraceWire.Create(new { schema = "chdl.trace.capture-request.v1", runnerRequestIdentity = key.RequestIdentity, capturePolicy = policy }, seal: false);
        var origin = Read(key, policy, cancellationToken); var map = BuildCurrentMap(origin, cancellationToken);
        var archive = TraceWire.Create(new { schema = "chdl.trace.archive.v1", identity = origin.Identity,
            capture = new { state = "NotCaptured", reason = "NativeCaptureNotConfigured", nativeObservationComplete = false, retainedBytesComplete = false, historyComplete = false, frameCount = 0, sampleCount = 0,
                signalIds = Array.Empty<string>(), fromTime = (string?)null, toTime = (string?)null, nativeFromTime = (string?)null, nativeToTime = (string?)null, cutoff = (object?)null }, frames = Array.Empty<object>() });
        return new(origin, archive, map, policy);
    }

    public TracePublication PrepareCaptured(TraceRunKey key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested(); TraceFileBoundary.RejectLinks(Path.Combine(originOptions.StoreRoot, "runs", key.RunId.ToString("D")));
        var query = JsonSerializer.Serialize(new { schema = "chdl.runner.request.v1", operation = "result", runId = key.RunId.ToString("D"), attemptId = key.AttemptId.ToString("D"), requestIdentity = key.RequestIdentity });
        var captured = LocalRunnerController.OpenExisting(originOptions).InspectNativeCapture(query);
        if (captured.CaptureRequest is not { } request || captured.Candidate is not { } data) throw new TraceContractException(captured.Code ?? "CaptureUnavailable", "Original native observations were not retained; replay cannot backfill this run.", captured.State == RunnerNativeCaptureState.Canceled ? TraceOperationResult.Canceled : TraceOperationResult.Unavailable);
        var policy = request.GetProperty("capturePolicy"); var origin = Read(key, policy, cancellationToken);
        var candidate = NativeTraceCandidate.Parse(data);
        if (CanonicalJson.Canonical(candidate.Archive.Data.GetProperty("identity")) != CanonicalJson.Canonical(origin.Identity)) throw new TraceContractException("CapturedContext", "Actual observation context differs from owned committed original.", TraceOperationResult.ForeignContext);
        return new(origin, candidate.Archive, candidate.Map, policy);
    }

    internal sealed class GuardedSources(string root) : IRunnerSourceCatalog
    {
        public IReadOnlyDictionary<string, IrSourceFile> ReadCurrent(JsonElement declaredSources, CancellationToken token)
        {
            TraceFileBoundary.RejectLinks(root);
            foreach (var s in declaredSources.EnumerateArray()) { TraceWire.CheckPath(s.GetProperty("path").GetString()!); TraceFileBoundary.RejectLinks(Path.Combine(root, s.GetProperty("path").GetString()!)); }
            var current = new FileRunnerSourceCatalog(root).ReadCurrent(declaredSources, token);
            foreach (var s in declaredSources.EnumerateArray()) TraceFileBoundary.RejectLinks(Path.Combine(root, s.GetProperty("path").GetString()!));
            return current;
        }
    }
}
