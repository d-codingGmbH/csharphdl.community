using System.Globalization;
using System.Text.Json;
using CSharpHDL.Protocol;
using CSharpHDL.Runner.Native;
using CSharpHDL.Runtime;
using CSharpHDL.Traces;

namespace CSharpHDL.Services.Projects;

public sealed class WaveformOptions
{
    public required string WorkRoot { get; init; }
    public IReadOnlyList<RecordingOptions> Recordings { get; init; } = [];
    public IReadOnlyList<MixedRecordingOptions> MixedRecordings { get; init; } = [];
}
public sealed class RecordingOptions
{
    public required string RecordingId { get; init; }
    public required ServiceTraceIndexOptions Index { get; init; }
    public required string ExpectedIndexIdentity { get; init; }
}

public sealed partial class ProjectCatalog
{
    private sealed record NativePoint(int FrameOrdinal, int SampleOrdinal, string Time, int Delta, string Phase, bool IsComplete);
    private sealed record WavePosition(string Ordinal, NativePoint NativePosition, string InstanceId, string SignalId, string ActualRootClockId);
    private sealed class NativeProjection
    {
        internal required string Root, Store, Source, TraceHash, IndexIdentity, From, To;
        internal required ulong Samples;
    }
    private sealed class WaveView
    {
        internal required string Id, Kind, From, To;
        internal string? JobId;
        internal required ServiceTraceIndex Index;
        internal required ServiceContext Context;
        internal required ServiceApplication Application;
        internal required JsonElement Provenance;
    }
    private readonly Dictionary<string, WaveView> waveViews = new(StringComparer.Ordinal);
    private readonly Dictionary<string, NativeProjection> nativeProjections = new(StringComparer.Ordinal);
    private const int WaveCacheBytes = 4194304;

    private object WaveOperation(string operation, JsonElement parameters, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested(); Need(!disposed, "DisposedHandle", "Waveform host is disposed.", TraceOperationResult.Unavailable);
        if (operation == "r1.wave.open")
        {
            Need(options.Waveforms != null, "WaveformsUnavailable", "No trusted waveform configuration is installed.", TraceOperationResult.Unsupported);
            string kind = WaveText(parameters, "kind");
            if (kind == "native") Closed(parameters, "kind", "jobId", "traceToken");
            else { Need(kind == "recording", "WaveKind", "Select a native owned run or registered recording."); Closed(parameters, "kind", "recordingId"); }
            lock (jobsGate) CheckWaveCapacity();
            return kind == "native" ? OpenNativeWave(parameters, cancellation) : OpenRecordedWave(parameters, cancellation);
        }
        if (operation == "r1.wave.close") Closed(parameters, "viewId");
        else Closed(parameters, "viewId", operation == "r1.wave.catalog" ? "offset" : "ordinals");
        string id = WaveText(parameters, "viewId");
        lock (jobsGate)
        {
            Need(waveViews.TryGetValue(id, out var found), "UnknownView", "Waveform view is foreign or closed.", TraceOperationResult.ForeignContext);
            var view = found!;
            if (operation == "r1.wave.close") { CloseWave(view); return new { viewId = id, closed = true }; }
            CheckWave(view, cancellation);
            if (operation == "r1.wave.catalog")
            {
                var offset = parameters.GetProperty("offset");
                Need(offset.ValueKind == JsonValueKind.Number && offset.TryGetInt32(out _), "CatalogPage", "Use an exact integer offset.");
                return view.Index.ReadCatalogPage(offset.GetInt32(), cancellation);
            }
            Need(view.JobId != null, "NativePositionsUnavailable", "Historical recordings have no native frame/sample coordinate join.", TraceOperationResult.Unsupported);
            var ordinals = parameters.GetProperty("ordinals");
            Need(ordinals.ValueKind == JsonValueKind.Array && ordinals.GetArrayLength() is >= 1 and <= 256 && ordinals.EnumerateArray().All(v => v.ValueKind == JsonValueKind.String),
                "PositionLimit", "Select one to256 unique canonical projection ordinals.", TraceOperationResult.ResourceLimit);
            string[] selected = ordinals.EnumerateArray().Select(v => v.GetString()!).ToArray();
            Need(selected.Distinct(StringComparer.Ordinal).Count() == selected.Length, "PositionSelection", "Projection ordinals must be unique.");
            var projection = nativeProjections[view.JobId!];
            Need(selected.All(o => CanonicalOrdinal(o) && ulong.Parse(o, CultureInfo.InvariantCulture) < projection.Samples),
                "PositionNotCaptured", "Projection ordinal is outside this exact owned recording.", TraceOperationResult.NotCaptured);
            var parent = jobs[view.JobId!];
            var confirmed = view.Index.ReadOrdinals(selected, cancellation);
            if (parent.Capture is { } capture)
            {
                var suitePositions = selected.Select((address, i) =>
                {
                    ulong ordinal = ulong.Parse(address, CultureInfo.InvariantCulture);
                    int frameIndex = checked((int)(ordinal / (ulong)capture.SignalIds.Length)), sampleIndex = (int)(ordinal % (ulong)capture.SignalIds.Length);
                    var frame = capture.Frames[frameIndex];
                    var sample = frame.Samples[sampleIndex];
                    var row = confirmed[i].Sample;
                    string time = frame.Time.ToString(), phase = frame.Phase.ToString(), signalId = sample.Storage.Id;
                    var value = row.GetProperty("value");
                    string bits = value.GetProperty("bits").GetString()!;
                    Need(row.GetProperty("signalId").GetString() == signalId && row.GetProperty("time").GetString() == time &&
                        row.GetProperty("phase").GetString() == phase && row.GetProperty("delta").GetInt32() == frame.Delta &&
                        value.GetProperty("bitOffset").GetInt32() == 0 && value.GetProperty("width").GetInt32() == sample.Value.Type.Width &&
                        sample.Value.Bits.EndsWith(bits, StringComparison.Ordinal),
                        "ProjectionIntegrity", "An indexed observation differs from its owned SDK sample.", TraceOperationResult.IntegrityMismatch);
                    return new WavePosition(address, new(frameIndex, sampleIndex, time, frame.Delta, phase, frame.IsComplete),
                        row.GetProperty("instanceId").GetString()!, signalId, actualRootClockId);
                }).ToArray();
                CheckWave(view, cancellation);
                return new { viewId = id, resourceId = view.Context.Identity.ResourceId, contextId = view.Context.ContextId, positions = suitePositions };
            }
            var archive = parent.Native!.Archive!.Data;
            int signals = archive.GetProperty("signalIds").GetArrayLength();
            var frames = archive.GetProperty("frames");
            var positions = selected.Select((address, i) =>
            {
                ulong ordinal = ulong.Parse(address, CultureInfo.InvariantCulture);
                var frame = frames[checked((int)(ordinal / (ulong)signals))];
                var sample = frame.GetProperty("samples")[(int)(ordinal % (ulong)signals)];
                var row = confirmed[i].Sample; string signalId = sample.GetProperty("storageId").GetString()!;
                Need(row.GetProperty("signalId").GetString() == signalId && row.GetProperty("time").GetString() == frame.GetProperty("time").GetString() &&
                    row.GetProperty("phase").GetString() == frame.GetProperty("phase").GetString() && row.GetProperty("delta").GetInt32() == frame.GetProperty("delta").GetInt32() &&
                    row.GetProperty("value").GetProperty("bits").GetString() == sample.GetProperty("value").GetProperty("bits").GetString(),
                    "ProjectionIntegrity", "An indexed observation differs from its owned native sample.", TraceOperationResult.IntegrityMismatch);
                return new WavePosition(address, new(frame.GetProperty("frameOrdinal").GetInt32(), sample.GetProperty("sampleOrdinal").GetInt32(), frame.GetProperty("time").GetString()!,
                    frame.GetProperty("delta").GetInt32(), frame.GetProperty("phase").GetString()!, frame.GetProperty("isComplete").GetBoolean()),
                    row.GetProperty("instanceId").GetString()!, signalId, actualRootClockId);
            }).ToArray();
            CheckWave(view, cancellation);
            return new { viewId = id, resourceId = view.Context.Identity.ResourceId, contextId = view.Context.ContextId,
                positions };
        }
    }
    private static bool CanonicalOrdinal(string text) => text.Length is > 0 and <= 20 && text.All(char.IsAsciiDigit) &&
        (text == "0" || text[0] != '0') && ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out _);
    private static string WaveText(JsonElement value, string field)
    {
        Need(value.ValueKind == JsonValueKind.Object && value.TryGetProperty(field, out var text) && text.ValueKind == JsonValueKind.String,
            "WaveShape", "A complete typed waveform selection is required.");
        string result = value.GetProperty(field).GetString()!;
        Need(result.Length is > 0 and <= 192 && !result.Any(char.IsControl), "WaveIdentity", "A bounded waveform identity is required."); return result;
    }
    private void CheckWaveScope()
    {
        Need(!disposed, "DisposedHandle", "Waveform host is disposed.", TraceOperationResult.Unavailable); var now = ReadState();
        Need(!now.Dirty && now.OwnerId == state.OwnerId && now.Generation == state.Generation,
            "StaleWorkspace", "Waveform workspace owner or generation changed.", TraceOperationResult.Stale);
    }
    private void CheckWave(WaveView view, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); Need(!disposed, "DisposedHandle", "Waveform host is disposed.", TraceOperationResult.Unavailable);
        Need(waveViews.TryGetValue(view.Id, out var registered) && ReferenceEquals(view, registered), "UnknownView", "Waveform view is foreign or closed.", TraceOperationResult.ForeignContext);
        if (view.JobId == null) return;
        Need(jobs.TryGetValue(view.JobId, out var parent) && parent.State == "Completed" && (parent.Native != null || parent.Capture != null) && parent.Result != null,
            "ReleasedRun", "The native parent run is released, incomplete or stale.", TraceOperationResult.Stale);
        try
        {
            CheckWaveScope(); QuickCurrent(token); currentProject.CheckCompilerInputs(token);
            if (parent!.Native != null) VerifyNative(parent.Native);
        }
        catch (Exception error) when (Known(error))
        {
            var mapped = Map(error);
            if (mapped.Outcome != TraceOperationResult.Canceled)
            { parent!.Stale = true; parent.State = "Stale"; parent.Result = null; CleanupNative(parent); }
            throw mapped;
        }
    }
    private object OpenNativeWave(JsonElement parameters, CancellationToken cancellation)
    {
        string jobId = WaveText(parameters, "jobId"), traceToken = WaveText(parameters, "traceToken");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation, testsLifetime.Token); deadline.CancelAfter(TimeSpan.FromSeconds(5));
        return NativeWorkerCall(() =>
        {
            lock (jobsGate)
            {
                CheckWaveScope(); CheckWaveCapacity();
                Need(jobs.TryGetValue(jobId, out var found), "UnknownJob", "Native run belongs to another host.", TraceOperationResult.ForeignContext); var job = found!;
                TouchStale(job);
                Need(job.State == "Completed" && job.Result != null && (job.Capture != null || job.Native != null && job.Runner != null),
                    "WaveRunUnavailable", "A current completed owned test run is required.", TraceOperationResult.Unavailable);
                Need(job.Result!.Value.GetProperty("traceToken").GetString() == traceToken, "ForeignTrace", "Trace token does not belong to this native run.", TraceOperationResult.ForeignContext);
                QuickCurrent(deadline.Token); currentProject.CheckCompilerInputs(deadline.Token);
                if (job.Capture != null) return OpenSuiteWave(job, traceToken, deadline.Token);
                VerifyNative(job.Native!);
                var capture = job.Native!.Archive!.Data.GetProperty("capture"); string first = capture.GetProperty("nativeFromTime").GetString()!;
                string signal = captureSignals[0].GetProperty("storageId").GetString()!;
                var query = job.Runner!.Execute(NativeWire.QueryRequest(nativeContextIdentity, job.Native.Receipt!, [signal], RuntimeTime.Parse(first), RuntimeTime.Parse(first), 256, 131072).Json, deadline.Token);
                if (query.Primary.Data.GetProperty("operationResult").GetString() != "Succeeded")
                    throw new ServiceContractException(query.Primary.Data.GetProperty("code").GetString() ?? "OwnedQuery", "The genuine owner rejected this native view.",
                        Enum.Parse<TraceOperationResult>(query.Primary.Data.GetProperty("operationResult").GetString()!));
                Need(query.BackendEvidence != null &&
                    query.BackendEvidence.Data.GetProperty("runEvidenceIdentity").GetString() == job.Native.BackendEvidence!.Identity,
                    "OwnedQuery", "The genuine owner did not validate this retained native view.", TraceOperationResult.Incomplete);
                if (!nativeProjections.TryGetValue(jobId, out var projection))
                { projection = BuildNativeProjection(job, deadline.Token); nativeProjections.Add(jobId, projection); }
                QuickCurrent(deadline.Token); currentProject.CheckCompilerInputs(deadline.Token);
                string id = Guid.NewGuid().ToString("N"), resource = "r1-wave/" + id;
                var index = ServiceTraceIndex.Open(IndexOptions(projection.Store, projection.Source, projection.TraceHash, resource, Context.Identity.SourceGeneration));
                try
                {
                    Need(index.IndexIdentity == projection.IndexIdentity, "ProjectionIntegrity", "Native normalized index changed.", TraceOperationResult.IntegrityMismatch);
                    var identity = Context.Identity with { ResourceId = resource, RunId = job.Native.Primary.Data.GetProperty("runId").GetString(),
                        AttemptId = null, TraceHash = projection.TraceHash, MapHash = job.Native.Map!.Identity,
                        ConfigurationHash = CanonicalJson.Hash(JsonSerializer.SerializeToElement(new { parent = Context.ContextId, job.RequestIdentity, projection.IndexIdentity, viewId = id })),
                        GeometryHash = index.Context.Identity.GeometryHash };
                    var context = new ServiceContext("m25-r1-native-window-v1", identity, "current", ["project.resolve", "source.resolve", "trace.open", "trace.window"], index.Context.Limits);
                    var provenance = JsonSerializer.SerializeToElement(new { kind = "native-owned", jobId, job.RequestIdentity, traceToken,
                        sourceGeneration = Context.Identity.SourceGeneration, nativeContextIdentity, nativeResultIdentity = job.Native.Primary.Identity,
                        receiptIdentity = job.Native.Receipt!.Identity, mapIdentity = job.Native.Map!.Identity, archiveIdentity = job.Native.Archive.Identity,
                        backendEvidenceIdentity = job.Native.BackendEvidence!.Identity, nativeCompletion = "Completed", goalEvaluated = false, goalSatisfied = (bool?)null,
                        testOutcome = job.Result.Value.GetProperty("outcome"), projection = new { kind = "normalized-witness-recording", nativeAuthority = false,
                            indexIdentity = projection.IndexIdentity, traceHash = projection.TraceHash, ordinalMeaning = "projection-row",
                            declarationMapping = "sha256-utf8-native-declaration-key-v1" }, domainMapping = DomainMapping() }, Json);
                    return RegisterWave(new WaveView { Id = id, Kind = "native", JobId = jobId, From = projection.From, To = projection.To,
                        Index = index, Context = context, Application = new(), Provenance = provenance }, deadline.Token);
                }
                catch { index.Dispose(); throw; }
            }
        }, deadline.Token);
    }

    private object OpenSuiteWave(TestJob job, string traceToken, CancellationToken token)
    {
        var projection = nativeProjections[job.Id];
        string id = Guid.NewGuid().ToString("N"), resource = "r1-wave/" + id;
        var index = ServiceTraceIndex.Open(IndexOptions(projection.Store, projection.Source, projection.TraceHash, resource, Context.Identity.SourceGeneration));
        try
        {
            Need(index.IndexIdentity == projection.IndexIdentity, "ProjectionIntegrity", "SDK recording index changed.", TraceOperationResult.IntegrityMismatch);
            var identity = index.Context.Identity with { ModelId = Context.Identity.ModelId, ContentHash = Context.Identity.ContentHash,
                RunId = job.Id, ConfigurationHash = CanonicalJson.Hash(JsonSerializer.SerializeToElement(new { parent = Context.ContextId, job.RequestIdentity, projection.IndexIdentity, viewId = id })) };
            var context = new ServiceContext("m25-r1-native-window-v1", identity, "current", ["project.resolve", "source.resolve", "trace.open", "trace.window"], index.Context.Limits);
            var provenance = JsonSerializer.SerializeToElement(new { kind = "native-owned", jobId = job.Id, job.RequestIdentity, traceToken,
                sourceGeneration = Context.Identity.SourceGeneration, nativeContextIdentity, mapIdentity = nativeMapIdentity,
                archiveIdentity = job.Capture!.Identity, nativeCompletion = "Completed", testOutcome = job.Result!.Value.GetProperty("outcome"),
                indexIdentity = projection.IndexIdentity, traceHash = projection.TraceHash,
                projection = new { nativeAuthority = false, indexIdentity = projection.IndexIdentity, traceHash = projection.TraceHash, ordinalMeaning = "projection-row" },
                domainMapping = DomainMapping(sdkSuite!.Model.ClockIds[0], true) }, Json);
            return RegisterWave(new() { Id = id, Kind = "native", JobId = job.Id, From = projection.From, To = projection.To,
                Index = index, Context = context, Application = new(), Provenance = provenance }, token);
        }
        catch { index.Dispose(); throw; }
    }

    private object DomainMapping() => DomainMapping(actualRootClockId, false);
    private static object DomainMapping(string actualRootClockId, bool wide) => new { schema = "chdl.services.r1.single-root-domain.v1",
        kind = "derived-single-canonical-root", actualRootClockId, projectedClockId = wide ? actualRootClockId : "r1-root-clock/" + actualRootClockId,
        projectedClockDomainId = (wide ? "native-root/" : "r1-root-domain/") + actualRootClockId, nativeProviderAssigned = false };
    private static ServiceTraceIndexOptions IndexOptions(string root, string source, string hash, string resource, string generation) => new()
    { Root = root, SourcePath = source, ExpectedTraceHash = hash, ResourceId = resource, SourceGeneration = generation,
        MaxCacheBytes = WaveCacheBytes, MaxReadBytes = 16777216, MaxStoreBytes = 16777216, MaxIndexBytes = 1048576, MaxBuildSeconds = 5 };
    private object OpenRecordedWave(JsonElement parameters, CancellationToken cancellation)
    {
        string recordingId = WaveText(parameters, "recordingId");
        lock (jobsGate)
        {
            Need(!disposed, "DisposedHandle", "Waveform host is disposed.", TraceOperationResult.Unavailable);
            CheckWaveCapacity();
            var configured = options.Waveforms!.Recordings;
            Need(configured.Count <= 16 && configured.Select(r => r.RecordingId).Distinct(StringComparer.Ordinal).Count() == configured.Count, "RecordingConfiguration", "Trusted recordings must have distinct bounded IDs.");
            var selected = configured.SingleOrDefault(r => r.RecordingId == recordingId);
            Need(selected != null, "UnknownRecording", "Recording ID is not registered by this host.", TraceOperationResult.ForeignContext);
            string id = Guid.NewGuid().ToString("N"), resource = "r1-wave/" + id; var original = selected!.Index;
            var index = ServiceTraceIndex.Open(new() { Root = original.Root, SourcePath = original.SourcePath, ExpectedTraceHash = original.ExpectedTraceHash,
                ResourceId = resource, SourceGeneration = original.SourceGeneration, MaxCacheBytes = Math.Min(WaveCacheBytes, original.MaxCacheBytes),
                MaxReadBytes = original.MaxReadBytes, MaxIndexBytes = original.MaxIndexBytes, MaxStoreBytes = original.MaxStoreBytes, MaxBuildSeconds = original.MaxBuildSeconds });
            try
            {
                Need(index.IndexIdentity == selected.ExpectedIndexIdentity, "RecordingIntegrity", "Ready recording index differs from its trusted pin.", TraceOperationResult.IntegrityMismatch);
                string from = index.FirstTime, to = index.LastTime;
                var provenance = JsonSerializer.SerializeToElement(new { kind = "recording", recordingId,
                    synthetic = index.Header.Data.GetProperty("synthetic").GetBoolean(), sourceMode = "historical", underlyingOutcome = "NotEvaluated",
                    indexIdentity = index.IndexIdentity, traceHash = index.TraceHash, nativeAuthority = false }, Json);
                return RegisterWave(new WaveView { Id = id, Kind = "recording", From = from, To = to, Index = index,
                    Context = index.Context with { Capabilities = new[] { "project.resolve", "source.resolve", "trace.open", "trace.window" } },
                    Application = new(), Provenance = provenance }, cancellation);
            }
            catch { index.Dispose(); throw; }
        }
    }
    private object RegisterWave(WaveView view, CancellationToken cancellation)
    {
        var bindings = view.Index.Header.Signals.Select(s => new ServiceSourceBinding(s.Source.Path, s.InstanceId, s.SignalId, s.Source));
        view.Application.Register(new(view.Context, new Dictionary<string, ServiceHandler>
        {
            ["trace.open"] = (_, _, token) =>
            {
                _ = view.Index.Query(new(view.From, view.From, [view.Index.Header.Signals[0].SignalId], 1), token); CheckWave(view, token);
                return new(new { indexIdentity = view.Index.IndexIdentity, traceHash = view.Index.TraceHash, rows = view.Index.Rows,
                    sourceBytes = view.Index.SourceBytes, header = view.Index.ClientHeader, integrity = "RegisteredFullHash" });
            },
            ["trace.window"] = (request, _, token) =>
            {
                var window = view.Index.Query(ServiceTraceIndex.WireWindow(request.Parameters), token);
                CheckWave(view, token); return new(window);
            }
        }, sources: bindings, currentWithCancellation: token => { CheckWave(view, token); return view.Context; },
            projectView: (_, token) => { CheckWave(view, token); return view.Index.ClientHeader; }));
        cancellation.ThrowIfCancellationRequested(); waveViews.Add(view.Id, view);
        try { CheckWave(view, cancellation); } catch { waveViews.Remove(view.Id); throw; }
        return new { view = new { schema = "chdl.services.r1.wave-view.v1", viewId = view.Id, kind = view.Kind, resourceId = view.Context.Identity.ResourceId,
            contextId = view.Context.ContextId, context = CanonicalJson.Parse(ServiceWire.ContextJson(view.Context), 262144), header = view.Index.ClientHeader,
            coverage = new { from = view.From, to = view.To }, provenance = view.Provenance,
            limits = new { maxViews = 2, maxRecords = 256, maxSignals = 32, maxCacheBytes = WaveCacheBytes } } };
    }
    private string DispatchWaveShared(string json, CancellationToken cancellation)
    {
        string? requestId = null, resourceId = null;
        try
        {
            var request = ServiceWire.ParseRequest(json); requestId = request.RequestId; resourceId = request.ResourceId;
            lock (jobsGate)
            {
                var view = waveViews.Values.SingleOrDefault(v => v.Context.Identity.ResourceId == request.ResourceId);
                Need(view != null, "UnknownView", "Waveform resource is foreign or closed.", TraceOperationResult.ForeignContext);
                return view!.Application.Dispatch(json, cancellation);
            }
        }
        catch (Exception error) when (Known(error))
        {
            var mapped = Map(error);
            return CanonicalJson.Canonical(CanonicalJson.Parse(JsonSerializer.Serialize(new { schema = "chdl.services.reply.v1", requestId, resourceId,
                contextId = (string?)null, outcome = mapped.Outcome.ToString(), underlyingOutcome = "NotEvaluated", data = (object?)null,
                continuation = (string?)null, error = new { code = mapped.Code, message = mapped.Message } }, Json), 262144));
        }
    }
    private NativeProjection BuildNativeProjection(TestJob job, CancellationToken cancellation)
    {
        string workRoot = Path.GetFullPath(options.Waveforms!.WorkRoot);
        Need(Path.IsPathFullyQualified(options.Waveforms.WorkRoot), "WaveConfiguration", "An absolute trusted waveform work root is required."); TraceFileBoundary.RejectLinks(workRoot);
        string root = Path.Combine(workRoot, "native-" + Guid.NewGuid().ToString("N")), source = Path.Combine(root, "source.ndjson"), store = Path.Combine(root, "index");
        Directory.CreateDirectory(root);
        try
        {
            var native = job.Native!; var map = native.Map!.Data; var archive = native.Archive!.Data;
            var ids = archive.GetProperty("signalIds").EnumerateArray().Select(v => v.GetString()!).ToHashSet(StringComparer.Ordinal);
            var signals = map.GetProperty("signals").EnumerateArray().Where(s => ids.Contains(s.GetProperty("storageId").GetString()!)).ToArray();
            var instances = map.GetProperty("instances").EnumerateArray().Where(i => signals.Any(s => s.GetProperty("instanceId").GetString() == i.GetProperty("instanceId").GetString())).ToArray();
            var types = map.GetProperty("types").EnumerateArray().Where(t => signals.Any(s => s.GetProperty("typeId").GetString() == t.GetProperty("id").GetString())).ToArray();
            string domain = "r1-root-domain/" + actualRootClockId, clock = "r1-root-clock/" + actualRootClockId;
            var paths = instances.Select(i => i.GetProperty("source").GetProperty("path").GetString()!).Concat(signals.Select(s => s.GetProperty("source").GetProperty("path").GetString()!)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            var signalById = signals.ToDictionary(s => s.GetProperty("storageId").GetString()!, StringComparer.Ordinal);
            ulong count = 0;
            foreach (var frame in archive.GetProperty("frames").EnumerateArray()) count += (ulong)frame.GetProperty("samples").GetArrayLength();
            Need(count > 0 && (options.SdkProject || count <= 4096), "ProjectionLimit", "The captured data must fit the selected projection profile.", TraceOperationResult.ResourceLimit);
            object Type(JsonElement type)
            {
                var layout = type.GetProperty("type"); string valueDomain = layout.GetProperty("domain").GetString()!;
                Need(type.GetProperty("kind").GetString() == "Scalar" && type.GetProperty("enumMembers").ValueKind == JsonValueKind.Array &&
                    type.GetProperty("enumMembers").GetArrayLength() == 0, "NativeType", "This scalar native projection does not invent enum metadata.", TraceOperationResult.Unsupported);
                string kind = valueDomain switch { "Bits4" => "Bits", "Logic4" => "Logic", "Predicate" => "Predicate",
                    _ => throw ServiceWire.Error("NativeType", "The native scalar value domain is unsupported.", TraceOperationResult.Unsupported) };
                return new { id = type.GetProperty("id").GetString(), kind, width = layout.GetProperty("width").GetInt32(), signed = layout.GetProperty("signed").GetBoolean(), valueDomain = layout.GetProperty("domain").GetString() };
            }
            var header = JsonSerializer.SerializeToElement(new { schema = ServiceTraceFormat.Schema, traceId = "r1-projection/" + job.Id, synthetic = true, timeUnit = "fs",
                sampleCount = count.ToString(CultureInfo.InvariantCulture), sourceWitnessOnly = true,
                sources = paths.Select(path => new { path, hash = snapshot.BufferSources[path].Hash, utf16Length = snapshot.Buffers[path].Length, text = snapshot.Buffers[path] }),
                clockDomains = new[] { new { clockDomainId = domain, synthetic = true } }, clocks = new[] { new { clockId = clock, clockDomainId = domain, synthetic = true } },
                instances = instances.Select(i => new { instanceId = i.GetProperty("instanceId").GetString(), path = i.GetProperty("path").GetString(),
                    declaration = ProjectFiles.HashBytes(ProjectFiles.Utf8.GetBytes(i.GetProperty("declarationKey").GetString()!)),
                    source = TraceSourceSpan.FromJson(i.GetProperty("source")), clockDomainId = domain, clockId = clock }), types = types.Select(Type),
                signals = signals.Select(s => new { signalId = s.GetProperty("storageId").GetString(), instanceId = s.GetProperty("instanceId").GetString(), instancePath = s.GetProperty("instancePath").GetString(),
                    canonicalCellId = s.GetProperty("canonicalCellId").GetString(), typeId = s.GetProperty("typeId").GetString(), width = s.GetProperty("type").GetProperty("width").GetInt32(),
                    signed = s.GetProperty("type").GetProperty("signed").GetBoolean(), valueDomain = s.GetProperty("type").GetProperty("domain").GetString(), source = TraceSourceSpan.FromJson(s.GetProperty("source")) }) }, Json);
            string headerJson = CanonicalJson.Canonical(header); Need(ProjectFiles.Utf8.GetByteCount(headerJson) + 1 <= 16384, "HeaderLimit", "Native captured metadata exceeds the unchanged16KiB header limit.", TraceOperationResult.ResourceLimit);
            using (var output = new FileStream(source, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                int maximum = options.SdkProject ? 14680064 : 2097152;
                void Write(object row) { cancellation.ThrowIfCancellationRequested(); byte[] bytes = ProjectFiles.Utf8.GetBytes(CanonicalJson.Canonical(JsonSerializer.SerializeToElement(row, Json)) + "\n"); output.Write(bytes); Need(output.Length <= maximum, "ProjectionLimit", "The native projection exceeds the selected file envelope.", TraceOperationResult.ResourceLimit); }
                output.Write(ProjectFiles.Utf8.GetBytes(headerJson + "\n")); ulong ordinal = 0;
                foreach (var frame in archive.GetProperty("frames").EnumerateArray()) foreach (var sample in frame.GetProperty("samples").EnumerateArray())
                {
                    string address = (ordinal++).ToString(CultureInfo.InvariantCulture), id = sample.GetProperty("storageId").GetString()!; var signal = signalById[id]; var value = sample.GetProperty("value");
                    Write(new { ordinal = address, time = frame.GetProperty("time").GetString(), clockDomainId = domain, clockId = clock, delta = frame.GetProperty("delta").GetInt32(), phase = frame.GetProperty("phase").GetString(),
                        instanceId = signal.GetProperty("instanceId").GetString(), signalId = id, typeId = signal.GetProperty("typeId").GetString(), width = value.GetProperty("width").GetInt32(),
                        signed = value.GetProperty("signed").GetBoolean(), valueDomain = value.GetProperty("domain").GetString(), bits = value.GetProperty("bits").GetString() });
                }
                output.Flush(true);
            }
            string hash = ProjectFiles.Hash(source, options.SdkProject ? 14680064 : 2097152);
            using var index = ServiceTraceIndex.Build(IndexOptions(store, source, hash, "r1-projection/" + job.Id, Context.Identity.SourceGeneration), cancellation);
            var capture = archive.GetProperty("capture");
            return new() { Root = root, Store = store, Source = source, TraceHash = hash, IndexIdentity = index.IndexIdentity, Samples = count,
                From = capture.GetProperty("nativeFromTime").GetString()!, To = capture.GetProperty("nativeToTime").GetString()! };
        }
        catch { Directory.Delete(root, true); throw; }
    }
    private void CloseWave(WaveView view) { waveViews.Remove(view.Id); view.Index.Dispose(); }
    private void DisposeJobWaveforms(string jobId)
    {
        lock (jobsGate)
        {
            foreach (var view in waveViews.Values.Where(v => v.JobId == jobId).ToArray()) CloseWave(view);
            if (nativeProjections.Remove(jobId, out var projection)) Directory.Delete(projection.Root, true);
        }
    }
    private void DisposeWaveforms()
    {
        lock (jobsGate)
        {
            foreach (var view in waveViews.Values.ToArray()) CloseWave(view);
            mixedWaveViews.Clear();
            foreach (var projection in nativeProjections.Values) Directory.Delete(projection.Root, true);
            nativeProjections.Clear();
        }
    }
}
