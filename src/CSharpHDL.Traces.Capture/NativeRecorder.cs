using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using CSharpHDL.Protocol;
using CSharpHDL.Runner;
using CSharpHDL.Runtime;

namespace CSharpHDL.Traces.Capture;

// Fixed trusted qualification controls, not fields accepted by a public capture request.
public enum NativeCaptureQualification { None, CancelBeforeCopy, CancelAfterFirstFrame, DeadlineBeforeCopy, WriterFailure, DiskFull }

/// <summary>Bounded actual observation producer. It never receives a running session or schedules/evaluates anything.</summary>
public sealed class NativeRecorder : IRunnerNativeCapture
{
    private readonly Guid owner;
    private readonly string producer;
    private readonly JsonElement envelope, policy;
    private readonly CancellationToken token;
    private readonly NativeCaptureQualification qualification;
    public NativeTraceCandidate? Candidate { get; private set; }
    public RunnerNativeCaptureNotice? Notice { get; private set; }

    public NativeRecorder(Guid owner, string producerIdentity, JsonElement captureRequest,
        CancellationToken cancellationToken = default, NativeCaptureQualification qualification = NativeCaptureQualification.None)
    {
        if (owner == Guid.Empty || !TraceWire.IsHash(producerIdentity) || !Enum.IsDefined(qualification)) throw new TraceContractException("CaptureConfiguration", "Trusted producer/owner identity required.");
        var parsed = TraceWire.Parse(captureRequest);
        if (parsed.Schema != "chdl.trace.capture-request.v1") throw new TraceContractException("Schema", "Explicit versioned capture envelope required.");
        this.owner = owner; producer = producerIdentity; envelope = parsed.Data; policy = envelope.GetProperty("capturePolicy").Clone(); token = cancellationToken; this.qualification = qualification;
    }

    public RunnerNativeCaptureNotice Capture(RunnerNativeSnapshot snapshot)
    {
        if (Candidate is not null || Notice is not null) throw new TraceContractException("CaptureLifecycle", "One immutable final read per recorder.");
        var clock = Stopwatch.StartNew(); long work = 0;
        try
        {
            if (snapshot.Request.Identity != envelope.GetProperty("runnerRequestIdentity").GetString()) throw new TraceContractException("CaptureRequest", "Observation does not match the explicit capture request.", TraceOperationResult.ForeignContext);
            if (qualification == NativeCaptureQualification.WriterFailure) throw new IOException("Labeled fixed writer failure.");
            if (snapshot.Storage.Count is < 1 or > 256 || snapshot.Bindings.Count != snapshot.Storage.Count || snapshot.Storage.Any(s => s.Type.Width > 4096)) throw new TraceContractException("CaptureModelLimit", "Native model exceeds finite signal/width map policy.", TraceOperationResult.ResourceLimit);
            // Conservative metadata preflight precedes materializing source/instance/storage DTO arrays.
            long metadataBound = 8192 + snapshot.Storage.Sum(s => 1024L + s.Key.Length * 6L + s.Instance.Length * 6L + s.Source.Path.Length * 6L)
                + snapshot.Native.Identity.Instances.Sum(i => 512L + i.Key.Length * 6L + i.Instance.Length * 6L);
            if (metadataBound > 262144) throw new TraceContractException("CaptureMapLimit", "Composed map metadata exceeds policy before allocation.", TraceOperationResult.ResourceLimit);
            var context = snapshot.Request.Data.GetProperty("expectedContext");
            if (snapshot.Native.Identity.ModelId != context.GetProperty("modelId").GetString() || snapshot.Native.Identity.ContentHash != context.GetProperty("contentHash").GetString() || snapshot.Native.Identity.Profile.ContractHash != context.GetProperty("nativeDigest").GetString()) throw new TraceContractException("NativeIdentity", "Actual native final read differs from request.", TraceOperationResult.ForeignContext);
            var identity = NativeTraceData.Identity(owner, snapshot.Request, snapshot.Ids, snapshot.InputIdentity, snapshot.CheckPlanIdentity, snapshot.DescriptorFrontend,
                RunnerIdentity.BuiltSdk, Environment.Version.ToString(), RuntimeInformation.ProcessArchitecture.ToString(), snapshot.Native.Identity.SourceMode.ToString(), producer, policy);
            var map = NativeTraceData.Map(identity, snapshot.Native.Identity, snapshot.Storage, snapshot.Bindings);
            var requested = policy.GetProperty("signalIds").EnumerateArray().Select(x => x.GetString()!).ToHashSet(StringComparer.Ordinal);
            var storage = snapshot.Storage.ToDictionary(s => s.Id, StringComparer.Ordinal);
            if (requested.Any(id => !storage.ContainsKey(id))) throw new TraceContractException("CaptureSignal", "Requested signal is not admitted native storage.", TraceOperationResult.NotFound);
            var selected = requested.OrderBy(x => x, StringComparer.Ordinal).ToArray();
            var phases = policy.GetProperty("phases").EnumerateArray().Select(x => x.GetString()!).ToHashSet(StringComparer.Ordinal);
            var frames = new List<JsonElement>(); int samples = 0, frameBytes = 0;
            bool retained = true, canceled = false; string? reason = null; object? cutoff = null;
            int maxFrames = Number("maxFrames"), maxSamples = Number("maxSamples"), maxWork = Number("maxWork"), maxMs = Number("maxMilliseconds");
            int byteCap = Math.Min(Number("maxArchiveBytes"), NativeTraceCandidate.MaxBytes - Encoding.UTF8.GetByteCount(map.Json) - 4096);
            object Position(RuntimeObservation f, int ordinal, int sample) => new { frameOrdinal = ordinal, sampleOrdinal = sample, time = f.Time.ToString(), delta = f.Delta, phase = f.Phase.ToString(), isComplete = f.IsComplete };
            TraceDocument Build()
            {
                bool nativeComplete = snapshot.Native.IsSuccessful;
                bool complete = nativeComplete && retained;
                string state = canceled ? "Canceled" : complete ? "Complete" : "Partial";
                string? why = complete ? null : reason ?? (snapshot.Native.Failure is { } failed ? "Native" + failed.Failure : "NativeIncomplete");
                return TraceWire.Create(new { schema = "chdl.trace.archive.v1", identity,
                    capture = new { state, reason = why, nativeObservationComplete = nativeComplete, retainedBytesComplete = retained, historyComplete = complete,
                        frameCount = frames.Count, sampleCount = samples, signalIds = selected,
                        fromTime = frames.Count == 0 ? null : frames[0].GetProperty("time").GetString(), toTime = frames.Count == 0 ? null : frames[^1].GetProperty("time").GetString(),
                        nativeFromTime = "0", nativeToTime = snapshot.Native.Time.ToString(), cutoff }, frames = frames.ToArray() });
            }
            // Reserve exact empty metadata plus finite changes in counts/bounds/cutoff before any frame copy.
            retained = false; reason = "CaptureByteLimit";
            int reserve = Encoding.UTF8.GetByteCount(Build().Json) + 1024;
            retained = true; reason = null;
            if (reserve > byteCap) throw new TraceContractException("CaptureHeaderLimit", "Complete archive metadata cannot fit its byte envelope.", TraceOperationResult.ResourceLimit);
            for (int ordinal = 0; ordinal < snapshot.Native.Observations.Count; ordinal++)
            {
                var f = snapshot.Native.Observations[ordinal];
                if (++work > maxWork) { retained = false; reason = "CaptureWorkLimit"; cutoff = Position(f, ordinal, 0); break; }
                if (token.IsCancellationRequested || qualification == NativeCaptureQualification.CancelBeforeCopy || qualification == NativeCaptureQualification.DeadlineBeforeCopy || clock.ElapsedMilliseconds >= maxMs)
                {
                    retained = false; canceled = token.IsCancellationRequested || qualification == NativeCaptureQualification.CancelBeforeCopy;
                    reason = canceled ? "CaptureCanceled" : "CaptureDeadline"; cutoff = Position(f, ordinal, 0); break;
                }
                if (phases.Count > 0 && !phases.Contains(f.Phase.ToString())) continue;
                int first = -1, count = 0; long cost = 256, estimate = 256;
                for (int j = 0; j < f.Samples.Count; j++)
                {
                    if (!requested.Contains(f.Samples[j].Storage.Id)) continue;
                    first = first < 0 ? j : first; count++; int width = f.Samples[j].Value.Type.Width;
                    cost += width + 64L; estimate += width + 256L;
                }
                bool stopCanceled = token.IsCancellationRequested || qualification == NativeCaptureQualification.CancelBeforeCopy || qualification == NativeCaptureQualification.CancelAfterFirstFrame && frames.Count > 0;
                if (stopCanceled || qualification == NativeCaptureQualification.DeadlineBeforeCopy || clock.ElapsedMilliseconds >= maxMs || work + cost > maxWork || frames.Count >= maxFrames || samples + count > maxSamples || estimate > byteCap - reserve - frameBytes)
                {
                    retained = false; canceled = stopCanceled;
                    reason = canceled ? "CaptureCanceled" : qualification == NativeCaptureQualification.DeadlineBeforeCopy || clock.ElapsedMilliseconds >= maxMs ? "CaptureDeadline" : work + cost > maxWork ? "CaptureWorkLimit" : frames.Count >= maxFrames ? "CaptureFrameLimit" : samples + count > maxSamples ? "CaptureSampleLimit" : "CaptureByteLimit";
                    cutoff = Position(f, ordinal, Math.Max(0, first)); break;
                }
                work += cost;
                var values = new List<object>(count);
                for (int j = 0; j < f.Samples.Count; j++)
                {
                    var sample = f.Samples[j]; if (!requested.Contains(sample.Storage.Id)) continue;
                    var v = sample.Value;
                    if (v.Type.Width != storage[sample.Storage.Id].Type.Width || v.Type.Signed != storage[sample.Storage.Id].Type.Signed || v.Type.Domain != storage[sample.Storage.Id].Type.Domain) throw new TraceContractException("NativeValueType", "Actual native sample type contradicts admitted storage.", TraceOperationResult.ForeignContext);
                    values.Add(new { sampleOrdinal = j, storageId = sample.Storage.Id, value = new { width = v.Type.Width, signed = v.Type.Signed, domain = v.Type.Domain.ToString(), bits = v.Bits } });
                }
                if (count != selected.Length) throw new TraceContractException("NativeSampleMissing", "Actual native frame is missing a declared selected signal.", TraceOperationResult.Incomplete);
                var frame = CanonicalJson.Parse(JsonSerializer.Serialize(new { frameOrdinal = ordinal, time = f.Time.ToString(), delta = f.Delta, phase = f.Phase.ToString(), isComplete = f.IsComplete, samples = values.ToArray() }));
                int bytes = Encoding.UTF8.GetByteCount(CanonicalJson.Canonical(frame)) + 1;
                if (bytes > byteCap - reserve - frameBytes) { retained = false; reason = "CaptureByteLimit"; cutoff = Position(f, ordinal, Math.Max(0, first)); break; }
                frames.Add(frame); samples += count; frameBytes += bytes;
            }
            var archive = Build();
            if (Encoding.UTF8.GetByteCount(archive.Json) > byteCap) throw new TraceContractException("CaptureByteLimit", "Complete archive exceeds its composed byte envelope.", TraceOperationResult.ResourceLimit);
            Candidate = new(archive, map);
            string stateName = archive.Data.GetProperty("capture").GetProperty("state").GetString()!;
            return Notice = new(stateName == "Complete" ? RunnerNativeCaptureState.Complete : stateName == "Canceled" ? RunnerNativeCaptureState.Canceled : RunnerNativeCaptureState.Partial, archive.Data.GetProperty("capture").GetProperty("reason").GetString());
        }
        catch (OperationCanceledException) { return Notice = new(RunnerNativeCaptureState.Canceled, "CaptureCanceled"); }
        catch (TraceContractException e) { return Notice = new(e.Outcome == TraceOperationResult.Canceled ? RunnerNativeCaptureState.Canceled : RunnerNativeCaptureState.Failed, e.Code); }
    }

    private int Number(string field) => policy.GetProperty(field).GetInt32();
}

/// <summary>Separate native observation transport, never replay input history or an owned publication token.</summary>
public sealed class NativeTraceCandidate
{
    public const int MaxBytes = 1032192;
    internal NativeTraceCandidate(TraceDocument archive, TraceDocument map)
    {
        Archive = archive; Map = map;
        Data = CanonicalJson.Parse(JsonSerializer.Serialize(new { schema = "chdl.trace.native-candidate.v1", archive = archive.Data, map = map.Data }), MaxBytes);
        if (Encoding.UTF8.GetByteCount(CanonicalJson.Canonical(Data)) > MaxBytes) throw new TraceContractException("CandidateLimit", "Composed observation transport exceeds policy.", TraceOperationResult.ResourceLimit);
        Identity = CanonicalJson.Hash(Data);
    }
    public TraceDocument Archive { get; }
    public TraceDocument Map { get; }
    public JsonElement Data { get; }
    public string Identity { get; }
    public static NativeTraceCandidate Parse(JsonElement value)
    {
        var data = CanonicalJson.Parse(value.GetRawText(), MaxBytes);
        if (data.ValueKind != JsonValueKind.Object || data.EnumerateObject().Count() != 3 || data.GetProperty("schema").GetString() != "chdl.trace.native-candidate.v1") throw new TraceContractException("CandidateVersion", "Known closed native transport required.", TraceOperationResult.Unsupported);
        var archive = TraceWire.Parse(data.GetProperty("archive")); var map = TraceWire.Parse(data.GetProperty("map"));
        if (archive.Schema != "chdl.trace.archive.v1" || map.Schema != "chdl.trace.map.v1" || CanonicalJson.Canonical(archive.Data.GetProperty("identity")) != CanonicalJson.Canonical(map.Data.GetProperty("identity"))) throw new TraceContractException("CandidateIdentity", "Native archive/map identity differs.", TraceOperationResult.ForeignContext);
        return new(archive, map);
    }
}
