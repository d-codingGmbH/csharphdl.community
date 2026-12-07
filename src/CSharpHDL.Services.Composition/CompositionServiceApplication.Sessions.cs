using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Runtime;
using CSharpHDL.Traces;
using static CSharpHDL.Services.Composition.CompositionData;

namespace CSharpHDL.Services.Composition;

public sealed partial class CompositionServiceApplication
{
    private sealed class OwnedSession(RuntimeSession native, string scenarioId)
    {
        internal string Id { get; } = Guid.NewGuid().ToString("N");
        internal RuntimeSession Native { get; } = native;
        internal string ScenarioId { get; } = scenarioId;
        internal CancellationTokenSource Stop { get; } = new(TimeSpan.FromMinutes(5));
        internal Stopwatch Age { get; } = Stopwatch.StartNew();
        internal ulong Version = 1;
        internal string? Terminal;
        internal string? NativeTerminal;
        internal readonly Dictionary<string, string> BeforeClocks = new(StringComparer.Ordinal);
    }
    private OwnedSession? session;
    private Timer? timer;
    private OwnedSession Owned(string id)
    { Need(session is not null && session.Id == id, "ForeignSession", "The session does not belong to this service owner/evaluation.", TraceOperationResult.ForeignContext); return session!; }
    private OwnedSession Live(JsonElement parameters)
    {
        var owned = Owned(Text(parameters, "sessionId"));
        Need(owned.Terminal is null, "ClosedSession", "The owned native session is terminal.", TraceOperationResult.Stale);
        Need(Decimal(parameters, "expectedVersion") == owned.Version.ToString(CultureInfo.InvariantCulture), "StaleSessionVersion", "Exact native session version required.", TraceOperationResult.Stale);
        Need(owned.Age.ElapsedMilliseconds < 300000, "SessionExpired", "The five-minute owning session lease expired.", TraceOperationResult.ResourceLimit); return owned;
    }
    private void EndSession(string reason)
    {
        if (session is null || session.Terminal is not null) return;
        session.Terminal = reason; session.Stop.Cancel(); session.NativeTerminal = session.Native.State.ToString(); session.Native.Dispose(); session.Stop.Dispose();
    }
    private void Tick(object? _)
    { lock (gate) { if (!disposed && session is { Terminal: null } owned && owned.Age.ElapsedMilliseconds >= 300000) EndSession("Expired"); } }

    private object SessionReply(OwnedSession owned, object? frame, bool execution, string disposition, int steps = 0, bool matched = false)
        => new { schema = "chdl.services.m32.session-reply.v1", ownerId, generation = generation.ToString(CultureInfo.InvariantCulture), contextId,
            session = new { sessionId = owned.Id, version = owned.Version.ToString(CultureInfo.InvariantCulture), scenarioId = owned.ScenarioId,
                lifecycle = owned.Terminal ?? owned.Native.State.ToString(), nativeState = owned.Terminal is null ? owned.Native.State.ToString() : "Disposed",
                nativeTerminalState = owned.NativeTerminal, nativeDisposed = owned.Terminal is not null,
                cancelRequested = owned.Terminal == "Canceled", nativeCancellationObserved = owned.Native.State == RuntimeSessionState.Canceled,
                pendingEvents = owned.Terminal is null ? owned.Native.PendingEventCount : 0, frame, executionOccurred = execution,
                disposition, steps, stopMatched = matched, actualNativePaused = owned.Terminal is null && owned.Native.State == RuntimeSessionState.Paused,
                generalMixedKernelExecution = false } };

    private object Frame(OwnedSession owned, int frameOrdinal, IReadOnlyList<string>? selected = null)
    {
        var history = owned.Native.Observations;
        Need(frameOrdinal >= 0 && frameOrdinal < history.Count, "FrameNotFound", "The original native frame address is absent.", TraceOperationResult.NotFound);
        var frame = history[frameOrdinal];
        Need(frame.ModelId == snapshot.Loaded.ModelId && frame.ContentHash == snapshot.Loaded.ContentHash && frame.Identity.SourceMode == RuntimeSourceMode.CurrentCatalogVerified,
            "ForeignFrame", "Native frame identity does not belong to the current source-bound model.", TraceOperationResult.ForeignContext);
        var instances = snapshot.Loaded.Model.Instances.ToDictionary(i => i.Instance, StringComparer.Ordinal);
        var addresses = frame.Samples.Select((s, index) => new { storageId = s.Storage.Id, instanceId = instances[s.Storage.Instance].Id, sampleOrdinal = index }).ToArray();
        var ids = selected is null ? frame.Samples.Take(64).Select(s => s.Storage.Id).ToHashSet(StringComparer.Ordinal) : selected.ToHashSet(StringComparer.Ordinal);
        Need(ids.Count is > 0 and <= 64 && ids.All(id => frame.Samples.Any(s => s.Storage.Id == id)), "SignalSelection", "The selected complete native frame must contain every requested signal.");
        var samples = frame.Samples.Select((sample, ordinal) => (sample, ordinal)).Where(p => ids.Contains(p.sample.Storage.Id)).Select(p =>
        {
            var s = p.sample.Storage; var instance = instances[s.Instance];
            return new { sampleOrdinal = p.ordinal, key = s.Key, label = s.Key[(s.Key.LastIndexOf('.') + 1)..], instanceId = instance.Id,
                instancePath = s.Instance, storageId = s.Id, canonicalStorageId = snapshot.Loaded.Bindings[s.Id].CanonicalId,
                typeId = s.TypeId, value = new { width = p.sample.Value.Type.Width, signed = p.sample.Value.Type.Signed,
                    domain = p.sample.Value.Type.Domain.ToString(), bits = p.sample.Value.Bits }, domainBindings = domainBindings[s.Id], source = SourceData(s.Source) };
        }).ToArray();
        return new { schema = "chdl.services.m32.frame.v1", frameOrdinal, runtimeObservationOrdinal = frame.ObservationOrdinal,
            timeFs = frame.Time.ToString(), phase = frame.Phase.ToString(), delta = frame.Delta, isComplete = frame.IsComplete,
            episodeComplete = frame.IsComplete, activeDomainIds = frame.ActiveDomainIds, clockIds = frame.ClockIds,
            fullSampleCount = frame.Samples.Count, selectedSamplesOnly = true, sampleAddresses = addresses, samples };
    }
    private (RuntimeObservation Frame, RuntimeSample Sample) Position(OwnedSession owned, JsonElement value)
    {
        Closed(value, "frameOrdinal", "sampleOrdinal", "timeFs", "phase", "delta", "instanceId", "storageId", "domainId", "clockId");
        int ordinal = Number(value, "frameOrdinal", 0, 16383), sampleOrdinal = Number(value, "sampleOrdinal", 0, 255);
        var history = owned.Native.Observations;
        Need(ordinal < history.Count, "FrameNotFound", "No native frame exists at that exact original address.", TraceOperationResult.NotFound);
        var frame = history[ordinal]; Need(sampleOrdinal < frame.Samples.Count, "SampleNotFound", "No native sample exists at that exact full-frame address.", TraceOperationResult.NotFound);
        var sample = frame.Samples[sampleOrdinal]; var instance = snapshot.Loaded.Model.Instances.Single(i => i.Instance == sample.Storage.Instance);
        Need(Decimal(value, "timeFs") == frame.Time.ToString() && Text(value, "phase") == frame.Phase.ToString() && Number(value, "delta", 0, 32) == frame.Delta,
            "ForeignPosition", "Original native frame time, phase and delta must all match its address.", TraceOperationResult.ForeignContext);
        Need(Text(value, "storageId") == sample.Storage.Id && Text(value, "instanceId") == instance.Id,
            "ForeignSample", "Original sample ordinal, concrete instance and storage identity must all match.", TraceOperationResult.ForeignContext);
        string? domain = NullableText(value, "domainId"), clock = NullableText(value, "clockId");
        Need(domain is null && clock is null || domain is not null && clock is not null && domainBindings[sample.Storage.Id].Any(d => d.DomainId == domain && d.ClockId == clock),
            "ForeignDomainClock", "An optional domain/clock pair must be a genuine binding for this actual native sample.", TraceOperationResult.ForeignContext);
        return (frame, sample);
    }

    private object SessionOperation(string operation, JsonElement parameters, CancellationToken token)
    {
        if (operation == "m32.session.open")
        {
            Closed(parameters, "scenarioId"); Need(session is null || session.Terminal is not null, "SessionBusy", "Close the active owned session before opening another.", TraceOperationResult.ResourceLimit);
            Need(starts++ < 64, "SessionStartLimit", "The owning host has a finite start budget.", TraceOperationResult.ResourceLimit);
            string id = Text(parameters, "scenarioId"); var scenario = snapshot.Scenarios.SingleOrDefault(s => s.Id == id);
            Need(scenario is not null, "ScenarioNotFound", "Only an explicitly registered drive-only scenario can be opened.", TraceOperationResult.NotFound);
            var native = snapshot.Loaded.CreateSession(scenario!.Events, scenario.Seeds, token); var owned = new OwnedSession(native, id);
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, owned.Stop.Token); linked.CancelAfter(TimeSpan.FromSeconds(2));
                native.Start(linked.Token); host.CheckCurrent(snapshot, linked.Token); linked.Token.ThrowIfCancellationRequested();
                Need(native.Observations.Count is > 0 and <= 16384, "NativeCapture", "A genuine bounded startup history is required.");
                session = owned; timer ??= new Timer(Tick, null, 100, 100);
                return SessionReply(owned, Frame(owned, native.Observations.Count - 1), execution: true, disposition: "Opened");
            }
            catch { native.Dispose(); owned.Stop.Dispose(); throw; }
        }
        if (operation == "m32.session.advance")
        { Closed(parameters, "sessionId", "expectedVersion", "selector"); return Advance(Live(parameters), parameters.GetProperty("selector"), token); }
        if (operation == "m32.session.inspect")
        {
            Closed(parameters, "sessionId", "expectedVersion", "position", "signalIds"); var owned = Live(parameters); Position(owned, parameters.GetProperty("position"));
            var ids = Ids(parameters, "signalIds");
            return new { schema = "chdl.services.m32.inspection.v1", ownerId, generation = generation.ToString(CultureInfo.InvariantCulture), contextId,
                sessionId = owned.Id, version = owned.Version.ToString(CultureInfo.InvariantCulture), position = parameters.GetProperty("position").Clone(),
                frame = Frame(owned, Number(parameters.GetProperty("position"), "frameOrdinal", 0, 16383), ids) };
        }
        if (operation == "m32.session.window")
        {
            Closed(parameters, "sessionId", "expectedVersion", "fromFrame", "limit", "signalIds"); var owned = Live(parameters);
            int from = Number(parameters, "fromFrame", 0, 16383), limit = Number(parameters, "limit", 1, 256); var ids = Ids(parameters, "signalIds");
            int count = owned.Native.Observations.Count; Need(from < count, "FrameNotFound", "A native history address must exist.", TraceOperationResult.NotFound);
            int end = Math.Min(count, checked(from + limit)); var frames = Enumerable.Range(from, end - from).Select(n => Frame(owned, n, ids)).ToArray();
            return new { schema = "chdl.services.m32.window.v1", ownerId, generation = generation.ToString(CultureInfo.InvariantCulture), contextId,
                sessionId = owned.Id, version = owned.Version.ToString(CultureInfo.InvariantCulture), frames, fromFrame = from,
                nextFrame = end < count ? (int?)end : null, hasMore = end < count, completeHistory = owned.Native.PendingEventCount == 0 && owned.Native.State == RuntimeSessionState.Ready };
        }
        Need(operation == "m32.source.resolve", "UnsupportedOperation", "This closed operation is not implemented.", TraceOperationResult.Unsupported);
        Closed(parameters, "sessionId", "expectedVersion", "position", "storageId", "sourceHash"); var sourceOwned = Live(parameters); var actual = Position(sourceOwned, parameters.GetProperty("position"));
        Need(Text(parameters, "storageId") == actual.Sample.Storage.Id && Text(parameters, "sourceHash") == actual.Sample.Storage.Source.Hash,
            "StaleSourceSelection", "Current source navigation requires the exact actual native sample and saved source hash.", TraceOperationResult.Stale);
        return new { schema = "chdl.services.m32.source-binding.v1", ownerId, generation = generation.ToString(CultureInfo.InvariantCulture), contextId,
            sessionId = sourceOwned.Id, version = sourceOwned.Version.ToString(CultureInfo.InvariantCulture), position = parameters.GetProperty("position").Clone(),
            source = SourceData(actual.Sample.Storage.Source), file = FileData(snapshot.Files[actual.Sample.Storage.Source.Path]) };
    }

    private object Advance(OwnedSession owned, JsonElement selector, CancellationToken cancellation)
    {
        Closed(selector, "kind", "timeFs", "phase", "delta", "domainId", "clockId", "edge"); string kind = Text(selector, "kind");
        bool Nil(string name) => selector.GetProperty(name).ValueKind == JsonValueKind.Null;
        Need(kind is "observation" or "position" or "domain-edge", "SelectorKind", "Only a finite actual native selector is supported.", TraceOperationResult.Unsupported);
        string? stamp = null, phase = null, domainId = null, clockId = null, edge = null; int? delta = null;
        if (kind == "observation") Need(new[] { "timeFs", "phase", "delta", "domainId", "clockId", "edge" }.All(Nil), "Selector", "One native observation has no invented time/domain projection.");
        if (kind == "position")
        {
            stamp = Decimal(selector, "timeFs"); phase = Text(selector, "phase"); delta = Nil("delta") ? null : Number(selector, "delta", 0, 32);
            Need(Enum.GetNames<RuntimePhase>().Contains(phase, StringComparer.Ordinal) && Nil("domainId") && Nil("clockId") && Nil("edge"), "Selector", "Exact named native phase/time/delta position required.");
        }
        if (kind == "domain-edge")
        {
            domainId = Text(selector, "domainId"); clockId = Text(selector, "clockId"); edge = Text(selector, "edge");
            Need(edge is "rising" or "falling" or "either" && Nil("timeFs") && Nil("phase") && Nil("delta") && snapshot.Loaded.ClockDomains.Any(d => d.Id == domainId && d.ClockId == clockId),
                "ForeignDomainClock", "The exact realized domain and its actual canonical clock are required.", TraceOperationResult.ForeignContext);
        }
        using var deadline = new CancellationTokenSource(2000); using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, owned.Stop.Token, deadline.Token);
        int steps = 0;
        try
        {
            while (steps < 1024)
            {
                linked.Token.ThrowIfCancellationRequested();
                Need(owned.Native.PendingEventCount > 0 || owned.Native.State == RuntimeSessionState.Paused, "NoLaterPosition", "No later actual native observation remains for the selector.", TraceOperationResult.NotFound);
                var frame = owned.Native.AdvanceObservation(linked.Token); steps++; owned.Version++;
                var history = owned.Native.Observations; int ordinal = history.Count - 1;
                Need(ordinal >= 0 && ordinal < 16384 && ReferenceEquals(history[ordinal], frame), "NativeFrameAddress", "The yielded native observation must be the actual retained encounter frame.");
                if (frame.Phase == RuntimePhase.Before)
                    foreach (string id in snapshot.Loaded.ClockIds) owned.BeforeClocks[id] = frame.Samples.Single(s => s.Storage.Id == id).Value.Bits;
                bool matched = kind == "observation" || kind == "position" && frame.Time.ToString() == stamp && frame.Phase.ToString() == phase && (delta is null || frame.Delta == delta);
                if (kind == "domain-edge" && frame.Phase == RuntimePhase.Commit && owned.BeforeClocks.TryGetValue(clockId!, out string? before))
                {
                    string after = frame.Samples.Single(s => s.Storage.Id == clockId).Value.Bits;
                    string? actualEdge = before == "0" && after == "1" ? "rising" : before == "1" && after == "0" ? "falling" : null;
                    matched = actualEdge is not null && (edge == "either" || edge == actualEdge);
                    if (actualEdge == "rising") Need(frame.ActiveDomainIds.Contains(domainId!), "NativeDomainActivity", "Actual rising root edge must retain the selected realized domain.");
                }
                if (matched) { host.CheckCurrent(snapshot, linked.Token); return SessionReply(owned, Frame(owned, ordinal), execution: true, disposition: "Stopped", steps: steps, matched: true); }
                if (kind == "position" && frame.Time.CompareTo(RuntimeTime.Parse(stamp!)) > 0)
                    throw ServiceWire.Error("PositionNotFound", "The exact requested native position is absent.", TraceOperationResult.NotFound);
            }
            throw ServiceWire.Error("SearchLimit", "The finite actual observation search exhausted1024 frames.", TraceOperationResult.ResourceLimit);
        }
        catch (Exception error)
        {
            if (deadline.IsCancellationRequested && !cancellation.IsCancellationRequested && !owned.Stop.IsCancellationRequested)
            { EndSession("ResourceLimit"); throw ServiceWire.Error("StepDeadline", "The complete native step exceeded its two-second deadline.", TraceOperationResult.ResourceLimit); }
            if (error is RuntimeException || cancellation.IsCancellationRequested || owned.Stop.IsCancellationRequested) EndSession(cancellation.IsCancellationRequested ? "Canceled" : "Failed");
            throw;
        }
    }
}
