using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Protocol;
using CSharpHDL.Runner.Native;
using CSharpHDL.Runtime;
using CSharpHDL.Traces;

namespace CSharpHDL.Services.Projects;

/// <summary>Trusted local registration; no wire-supplied schedules, paths or executables.</summary>
public sealed class LiveOptions
{
    public required string OraclePath { get; init; }
    public string? ProfilePath { get; init; }
    public bool Sustained { get; init; }
    public int MaximumObservations { get; init; } = 16384;
    public string TimeOffset { get; init; } = "0";
    public LiveBuildOptions? Build { get; init; }
}

public sealed partial class ProjectCatalog
{
    public const string LiveResourceId = "m26-r1-live-v1";
    private sealed record LiveSignal(string Label, JsonElement Map);
    private sealed class LiveOwned(RuntimeSession native)
    {
        internal readonly string Id = Guid.NewGuid().ToString("N");
        internal readonly RuntimeSession Native = native;
        internal readonly CancellationTokenSource Stop = new();
        internal readonly Stopwatch Age = Stopwatch.StartNew();
        internal long Heartbeat;
        internal ulong Version = 1;
        internal string? Terminal, NativeTerminal, FailureCode;
        internal char BeforeClock;
        internal string? Edge;
        internal bool CancelRequested, NativeCanceled;
        internal RuntimeObservation? CurrentObservation, PreviousObservation;
        internal SustainedInput? Input;
        internal LiveHistory? History;
        internal readonly Dictionary<string, LiveBreakpoint> Breakpoints = new(StringComparer.Ordinal);
    }
    private LoadedModel? liveModel;
    private RuntimeInputEvent[] liveEvents = [];
    private IReadOnlyDictionary<string, RuntimeValue> liveSeeds = new Dictionary<string, RuntimeValue>();
    private LiveSignal[] liveSignals = [];
    private JsonElement liveContext;
    private string? liveContextId, liveOracleFile, liveProfileFile, liveOracleHash, liveProfileHash, liveRuntimeHash;
    private string liveDomain = "", liveClockStorage = "";
    private LiveOwned? live;
    private Timer? liveTimer;
    private readonly string liveOwner = Guid.NewGuid().ToString("N");

    private void InitializeLive(ProjectPlan plan)
    {
        if (options.Live is not { } selected) return;
        if (selected.Sustained) { InitializeSustainedLive(plan,selected); return; }
        Need(selected.ProfilePath!=null,"LiveProfile","A trusted legacy profile is required.");
        Need(selected.MaximumObservations is >= 1 and <= 16384, "LiveLimit", "Trusted observation cap must be1..16384.");
        var offset = RuntimeTime.Parse(selected.TimeOffset);
        Need(offset.ToString() == selected.TimeOffset, "LiveTime", "Trusted event offset must be canonical UInt128.");
        liveOracleFile = ProjectFiles.WorkspacePath(options.WorkspaceRoot, selected.OraclePath);
        liveProfileFile = ProjectFiles.WorkspacePath(options.WorkspaceRoot, selected.ProfilePath!);
        byte[] oracleBytes = ProjectFiles.Read(liveOracleFile, 1048576), profileBytes = ProjectFiles.Read(liveProfileFile, 1048576);
        liveOracleHash = ProjectFiles.HashBytes(oracleBytes); liveProfileHash = ProjectFiles.HashBytes(profileBytes);
        var oracle = CanonicalJson.Parse(oracleBytes); var profile = CanonicalJson.Parse(profileBytes);
        Need(oracle.GetProperty("schema").GetString() == "chdl.services.m26.live-oracle.v1" && profile.GetProperty("schema").GetString() == "chdl.services.m26.host-profile.v1",
            "LiveProfile", "Exact trusted live oracle/profile required.");
        // Only source/input/event/selector declarations are consumed. Expected observations never evaluate state.
        foreach (var pin in oracle.GetProperty("model").GetProperty("sourcePins").EnumerateArray())
            Need(ProjectFiles.Hash(ProjectFiles.WorkspacePath(options.WorkspaceRoot, pin.GetProperty("path").GetString()!), 1048576) == pin.GetProperty("sha256").GetString(), "StaleLiveSource", "Live source differs from its authored input commitment.", TraceOperationResult.Stale);
        var limits = new RuntimeLimits(maxCanonicalChars: 67108864, maxObservations: selected.MaximumObservations,
            maxObservationBits: 268435456, maxWork: 1000000000, deltaBudget: 32);
        liveModel = RuntimeLoader.Load(plan.Snapshot.Descriptor, plan.Snapshot.Sources, limits);
        Need(liveModel.ModelId == plan.Model.ModelId && liveModel.ContentHash == plan.Model.ContentHash, "LiveModel", "Live loader must retain the actual admitted model.");
        var map = plan.Map.GetProperty("signals").EnumerateArray().ToArray();
        JsonElement Select(JsonElement row)
        {
            string path=row.GetProperty("instancePath").GetString()!;
            string declaration=row.GetProperty("declaration").GetString()!;
            const string formerRoot="global::R.M25Investigation.";
            // The frozen replay predates the rename of this concrete example root.
            if (path=="top" && declaration.StartsWith(formerRoot,StringComparison.Ordinal))
                declaration="global::R.UartInvestigation."+declaration[formerRoot.Length..];
            return map.Single(signal=>signal.GetProperty("instancePath").GetString()==path &&
                signal.GetProperty("source").GetProperty("declaration").GetString()==declaration);
        }
        var names = new Dictionary<string, IrStorage>(StringComparer.Ordinal); var seeds = new Dictionary<string, RuntimeValue>(StringComparer.Ordinal);
        foreach (var row in oracle.GetProperty("inputs").EnumerateArray())
        {
            var signal = Select(row); string id = signal.GetProperty("storageId").GetString()!;
            var binding = liveModel.Bindings[id]; var declared = row.GetProperty("type");
            Need(binding.OwnerKind == RuntimeOwnerKind.ExternalInput && binding.Storage.Instance == liveModel.Model.Root &&
                declared.GetProperty("width").GetInt32() == binding.Storage.Type.Width && declared.GetProperty("signed").GetBoolean() == binding.Storage.Type.Signed &&
                declared.GetProperty("domain").GetString() == binding.Storage.Type.Domain.ToString(), "LiveInput", "Live seeds must bind actual typed root external inputs.");
            names.Add(row.GetProperty("name").GetString()!, binding.Storage);
            seeds.Add(id, new RuntimeValue(binding.Storage.Type, row.GetProperty("seed").GetString()!));
        }
        Need(names.Count == 10 && liveModel.Model.Storage.Where(s => s.Instance == liveModel.Model.Root && s.Kind == IrStorageKind.Input).All(s => seeds.ContainsKey(s.Id)), "LiveInput", "Complete authored root input seed set required.");
        var events = new List<RuntimeInputEvent>();
        foreach (var row in oracle.GetProperty("events").EnumerateArray())
            foreach (var assignment in row.GetProperty("assignments").EnumerateObject())
            {
                Need(names.TryGetValue(assignment.Name, out var storage), "LiveInput", "Event target is outside the trusted input selection.");
                events.Add(new("m26-event-" + events.Count.ToString(CultureInfo.InvariantCulture), RuntimeTime.Parse(row.GetProperty("time").GetString()!).Add(offset),
                    storage!.Id, new RuntimeValue(storage.Type, assignment.Value.GetString()!)));
            }
        Need(events.Count is > 0 and <= 4096, "LiveInput", "Bounded authored schedule required.");
        liveEvents = events.ToArray(); liveSeeds = seeds;
        liveSignals = oracle.GetProperty("selectedSignals").EnumerateArray().Select(row => new LiveSignal(row.GetProperty("id").GetString()!, Select(row).Clone())).ToArray();
        Need(liveSignals.Length is >= 1 and <= 32 && liveSignals.Select(s => s.Map.GetProperty("storageId").GetString()).Distinct().Count() == liveSignals.Length, "LiveSignals", "Distinct actual selected signals required.");
        liveClockStorage = names["K"].Id;
        Need(liveModel.Bindings[liveClockStorage].CanonicalId == actualRootClockId, "LiveClock", "The selected input must be the actual native canonical clock.");
        liveDomain = "m26-single-root/" + actualRootClockId;
        liveRuntimeHash = ProjectFiles.Hash(typeof(RuntimeSession).Assembly.Location);
        InitializeBuildRegistration();
        liveContext = JsonSerializer.SerializeToElement(new { schema = "chdl.services.m26.context.v1", resourceId = LiveResourceId, owner = liveOwner,
            baseContextId = Context.ContextId, nativeContextIdentity, nativeMapIdentity, modelId = liveModel.ModelId, sourceGeneration = Context.Identity.SourceGeneration,
            snapshot.CurrentContentHash, snapshot.CurrentConfigurationHash, snapshot.SourceProducerFingerprint, runtimeAssemblyHash = liveRuntimeHash,
            oracleHash = liveOracleHash, profileHash = liveProfileHash, buildProfileIdentity, selected.MaximumObservations, selected.TimeOffset,
            limits = new { requestBytes = 65536, replyBytes = 262144, signals = 32, searchObservations = 1024, stepMilliseconds = 2000,
                conditionTerms = 16, breakpoints = 16, continueObservations = 1024, continueMilliseconds = 10000, sessionMilliseconds = 300000, leaseMilliseconds = 30000 } }, Json);
        liveContextId = CanonicalJson.Hash(liveContext);
    }
    private static string LiveText(JsonElement value, string name)
    {
        Need(value.TryGetProperty(name, out var row) && row.ValueKind == JsonValueKind.String, "LiveShape", "Exact typed live parameter required.");
        string text = row.GetString()!; Need(text.Length is > 0 and <= 192 && !text.Any(char.IsControl), "LiveShape", "Bounded live identity required."); return text;
    }
    private static ulong LiveVersion(JsonElement parameters)
    {
        string text = LiveText(parameters, "expectedVersion");
        Need(ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out ulong version) && version.ToString(CultureInfo.InvariantCulture) == text,
            "LiveVersion", "Canonical unsigned decimal version required."); return version;
    }
    private void CheckLiveCurrent(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        QuickCurrent(token); currentProject.CheckCompilerInputs(token);
        Need(ProjectFiles.Hash(liveOracleFile!, 1048576) == liveOracleHash &&
            (sustainedLive is not null || ProjectFiles.Hash(liveProfileFile!, 1048576) == liveProfileHash) &&
            ProjectFiles.Hash(typeof(RuntimeSession).Assembly.Location) == liveRuntimeHash, "StaleLiveProfile", "Live oracle/profile/runtime closure changed.", TraceOperationResult.Stale);
        if (sustainedLive is not null) CheckSustainedSchedule(sustainedLive);
        token.ThrowIfCancellationRequested();
    }
    private static ServiceContractException MapLive(Exception error, RuntimeSession native)
        => error is RuntimeException failure && native.State is RuntimeSessionState.Failed or RuntimeSessionState.Canceled
            ? new(failure.Diagnostic.Code, "The actual native live operation failed.",
                failure.Failure == RuntimeFailure.Canceled ? TraceOperationResult.Canceled :
                failure.Failure == RuntimeFailure.ResourceLimit ? TraceOperationResult.ResourceLimit : TraceOperationResult.Incomplete)
            : Map(error);
    private bool LiveActive => live != null && live.Terminal == null;
    private void EnsureNoLiveStart() => Need(!LiveActive, "LiveBusy", "Close the active live session before starting another native operation.", TraceOperationResult.ResourceLimit);
    private object LiveDescription() => new { schema = "chdl.services.m26.description.v1", resourceId = LiveResourceId, contextId = liveContextId, context = liveContext,
        liveAvailable = true, backend = "interpreter", domain = new { domainId = liveDomain, clockId = actualRootClockId, kind = "derived-single-canonical-root", nativeProviderAssigned = false },
        signals = liveSignals.Select(s => SignalData(s, null)), processes = LiveProcesses(), build = BuildDescription(), limits = liveContext.GetProperty("limits"),
        capabilities = new[] { "m26.describe", "m26.live.open", "m26.live.step", "m26.live.state", "m26.live.status", "m26.live.heartbeat", "m26.live.cancel", "m26.live.close",
            "m26.breakpoint.add", "m26.breakpoint.list", "m26.breakpoint.remove", "m26.condition.inspect", "m26.live.continue" }
            .Concat(buildOptions == null ? [] : new[] { "m26.build.plan", "m26.build.capacity", "m26.build.start", "m26.build.status", "m26.build.cancel", "m26.build.artifacts", "m26.build.release" })
            .Concat(sustainedLive is null ? [] : new[] { "m26.live.signalPage", "m26.live.history", "m26.live.pause" }),
        cancellation = sustainedLive is null ?
            "Synchronous requests; controls stop an idle boundary. In-flight CLI cancel is not advertised. Core tokens propagate to owning operations." :
            "Bounded continue slices yield a native boundary between requests. Pause and cancel take effect at that boundary.", executionOccurred = false };
    private object SignalData(LiveSignal selected, RuntimeValue? value, LiveBitSlice? slice = null)
    {
        var row = selected.Map; return new { label = selected.Label, signalId = row.GetProperty("storageId").GetString(), instanceId = row.GetProperty("instanceId").GetString(),
            instancePath = row.GetProperty("instancePath").GetString(), canonicalCellId = row.GetProperty("canonicalCellId").GetString(), type = row.GetProperty("type"),
            source = TraceSourceSpan.FromJson(row.GetProperty("source"), NativeLimits.MaximumSourceFileBytes), value = value == null ? null : LiveValue(value, slice) };
    }
    private object LiveView(LiveOwned owned, RuntimeObservation? observation, string[]? selected = null, bool execution = false, int steps = 0, bool matched = false, string disposition = "State", IReadOnlyDictionary<string,LiveBitSlice>? slices = null)
    {
        if (selected is null) slices=DefaultLiveSlices();
        var available=selected!=null && liveCatalog!=null ? selected.Select(id=>liveCatalog[id]) : liveSignals.AsEnumerable();
        object? data = observation == null ? null : new { schema = "chdl.services.m26.live-state.v1", time = observation.Time.ToString(), phase = observation.Phase.ToString(),
            absoluteDelta = observation.Delta, episodeComplete = owned.Native.State == RuntimeSessionState.Ready, observationComplete = observation.IsComplete,
            nativeState = owned.Native.State.ToString(), modelId = observation.ModelId, contentHash = observation.ContentHash, mapIdentity = nativeMapIdentity,
            sourceGeneration = Context.Identity.SourceGeneration, clockId = actualRootClockId, domainId = liveDomain,
            signals = available.Where(s => selected == null || selected.Contains(s.Map.GetProperty("storageId").GetString()!, StringComparer.Ordinal)).Select(s =>
                SignalData(s, observation.Samples.Single(v => v.Storage.Id == s.Map.GetProperty("storageId").GetString()).Value,
                    slices?.GetValueOrDefault(s.Map.GetProperty("storageId").GetString()!))).ToArray() };
        var view=new { schema = "chdl.services.m26.live-session.v1", sessionId = owned.Id, version = owned.Version.ToString(CultureInfo.InvariantCulture),
            lifecycle = owned.Terminal ?? owned.Native.State.ToString(), nativeState = owned.Native.State.ToString(), nativeTerminalState = owned.NativeTerminal,
            snapshot = data, executionOccurred = execution, steps, stopMatched = matched, disposition, pendingEvents = owned.Native.PendingEventCount,
            cancelRequested = owned.CancelRequested, nativeCancellationOccurred = owned.NativeCanceled, failureCode = owned.FailureCode };
        return owned.History is null ? view : AppendLive(view,"coverage",owned.History.Coverage(
            owned.Native.State==RuntimeSessionState.Paused?owned.Native.Observations.Count:0));
    }
    private void EndLive(LiveOwned owned, string terminal, string? code = null, bool cancel = false)
    {
        if (owned.Terminal != null) return;
        owned.CancelRequested |= cancel; owned.Stop.Cancel();
        if (cancel && (owned.Native.State is RuntimeSessionState.Ready or RuntimeSessionState.Paused) && (owned.Native.State == RuntimeSessionState.Paused || owned.Native.PendingEventCount > 0))
        {
            try { owned.Native.AdvanceObservation(owned.Stop.Token); }
            catch (RuntimeException error) { owned.NativeCanceled = error.Failure == RuntimeFailure.Canceled && owned.Native.State == RuntimeSessionState.Canceled; }
        }
        owned.NativeCanceled |= owned.Native.State == RuntimeSessionState.Canceled;
        owned.NativeTerminal = owned.Native.State.ToString(); owned.Terminal = terminal; owned.FailureCode = code; owned.Native.Dispose();
        owned.Input?.Dispose(); owned.Input=null;
        owned.Breakpoints.Clear(); owned.CurrentObservation = null; owned.PreviousObservation = null;
    }
    private void LiveTick(object? _)
    {
        lock (jobsGate)
        {
            if (disposed || live == null || live.Terminal != null) return;
            if (live.History is null && live.Age.ElapsedMilliseconds >= 300000) EndLive(live, "Expired", "SessionExpired", true);
            else if (live.Age.ElapsedMilliseconds - live.Heartbeat >= 30000) EndLive(live, "Expired", "OwnerLeaseExpired", true);
        }
    }
    private object LiveOperation(string operation, JsonElement parameters, CancellationToken cancellation)
    {
        lock (jobsGate)
        {
            cancellation.ThrowIfCancellationRequested(); Need(!disposed, "DisposedHandle", "Live host is disposed.", TraceOperationResult.Unavailable);
            if (operation == "m26.describe") { Closed(parameters); return LiveDescription(); }
            if (operation == "m26.live.signalPage") return LiveSignalPage(parameters,cancellation);
            if (IsBuildOperation(operation)) return BuildOperation(operation, parameters, cancellation);
            if (operation == "m26.live.open")
            {
                Closed(parameters); EnsureNoLiveStart(); Need(jobs.Values.All(j => Terminal(j.State)), "LiveBusy", "A native test is active.", TraceOperationResult.ResourceLimit);
                CheckLiveCurrent(cancellation); live?.Stop.Dispose();
                var native = sustainedLive is { } longRun ? liveModel!.CreateSustainedLiveSession(longRun.HistoryIds,liveSeeds,cancellation) :
                    liveModel!.CreateSession(liveEvents, liveSeeds, cancellation);
                var owned = new LiveOwned(native);
                try
                {
                    if (sustainedLive is not null)
                    {
                        Need(ProjectFiles.Hash(sustainedLive.SchedulePath,LiveScheduleBytes,cancellation)==sustainedLive.ScheduleSha256,
                            "StaleLiveSchedule","The registered input schedule changed.",TraceOperationResult.Stale);
                        CheckSustainedSchedule(sustainedLive);
                        owned.Input=new SustainedInput(sustainedLive);
                        owned.History=new LiveHistory(sustainedLive.RecordCapacity);
                    }
                    owned.Stop.CancelAfter(30000); using var opening = CancellationTokenSource.CreateLinkedTokenSource(cancellation, owned.Stop.Token);
                    var startup=native.Start(opening.Token);
                    owned.History?.Commit(startup);
                    var observation=ReadOwnedLive(owned,opening.Token); CheckLiveCurrent(cancellation);
                    owned.CurrentObservation=owned.History is null?observation:startup[^1];
                    live = owned; liveTimer ??= new Timer(LiveTick, null, 100, 100); return LiveView(owned, observation, execution: true, disposition: "Opened");
                }
                catch (Exception error)
                {
                    var mapped = Known(error) ? MapLive(error, native) : null;
                    owned.Input?.Dispose(); native.Dispose(); owned.Stop.Dispose();
                    if (mapped != null) throw mapped;
                    throw;
                }
            }
            Need(live != null && LiveText(parameters, "sessionId") == live.Id, "ForeignLiveSession", "Session is foreign or replaced.", TraceOperationResult.ForeignContext); var current = live!;
            if (operation is "m26.live.status" or "m26.live.heartbeat" or "m26.live.cancel" or "m26.live.close")
            {
                Closed(parameters, "sessionId");
                if (operation == "m26.live.cancel") EndLive(current, "Canceled", "Canceled", true);
                if (operation == "m26.live.close") { EndLive(current, "Closed"); current.Terminal = "Closed"; }
                if (current.Terminal == null)
                {
                    try { CheckLiveCurrent(cancellation); }
                    catch (Exception error) when (Known(error)) { EndLive(current, "Stale", Map(error).Code); }
                    if (operation == "m26.live.heartbeat" && current.Terminal == null)
                    {
                        if (current.History is not null) RenewSustained(current);
                        else { current.Heartbeat = current.Age.ElapsedMilliseconds; current.Stop.CancelAfter((int)Math.Min(30000, Math.Max(1, 300000 - current.Heartbeat))); }
                    }
                }
                return LiveView(current, null, disposition: operation[(operation.LastIndexOf('.') + 1)..]);
            }
            if (IsBreakpointOperation(operation)) return BreakpointOperation(operation, current, parameters, cancellation);
            if (operation is "m26.live.history" or "m26.live.pause")
            {
                Need(LiveVersion(parameters)==current.Version,"StaleLiveVersion","Live position version changed.",TraceOperationResult.Stale);
                if (operation=="m26.live.history")
                {
                    // Closed or cancelled sessions retain their committed window until replacement.
                    Need(current.Terminal!="Stale","StaleLiveSession","The live context was invalidated.",TraceOperationResult.Stale);
                    CheckLiveCurrent(cancellation);
                    return LiveHistoryPage(current,parameters,cancellation);
                }
                Closed(parameters,"sessionId","expectedVersion");
                Need(current.Terminal==null,"TerminalLiveSession","This live session is terminal.",TraceOperationResult.Unavailable);
                CheckLiveCurrent(cancellation); RenewSustained(current);
                return LiveView(current,ReadOwnedLive(current,cancellation),disposition:"Paused");
            }
            if (operation == "m26.live.step") Closed(parameters, "sessionId", "expectedVersion", "domainId", "clockId", "selector");
            else { Need(operation == "m26.live.state", "UnsupportedLiveOperation", "Operation is unavailable.", TraceOperationResult.Unsupported); ClosedLiveProjection(parameters, "sessionId", "expectedVersion", "projection", "signalIds"); }
            Need(LiveVersion(parameters) == current.Version, "StaleLiveVersion", "Live position version changed.", TraceOperationResult.Stale);
            Need(current.Terminal == null, "TerminalLiveSession", "This live session is terminal.", TraceOperationResult.Unavailable);
            string[]? selected = null; Dictionary<string,LiveBitSlice>? slices=null; string kind = "", phase = "", edge = ""; int? delta = null;
            if (operation == "m26.live.state")
            {
                Need(LiveText(parameters, "projection") == "native-state", "UnsupportedProjection", "Only the actual native bank is supported.", TraceOperationResult.Unsupported);
                selected=ReadLiveSignalIds(parameters);
                slices=ReadLiveSlices(parameters,selected);
            }
            else
            {
                Need(LiveText(parameters, "domainId") == liveDomain && LiveText(parameters, "clockId") == actualRootClockId, "ForeignLiveDomain", "Only the selected canonical root/domain may advance.", TraceOperationResult.ForeignContext);
                var selector = parameters.GetProperty("selector"); Closed(selector, "kind", "phase", "delta", "edge"); kind = LiveText(selector, "kind");
                bool Nil(string name) => selector.GetProperty(name).ValueKind == JsonValueKind.Null;
                Need(kind is "observation" or "phase" or "delta" or "clock" or "domain", "UnsupportedSelector", "Selector is unsupported.", TraceOperationResult.Unsupported);
                if (kind == "observation") Need(Nil("phase") && Nil("delta") && Nil("edge"), "LiveSelector", "Observation selector has no phase/delta/edge.");
                else if (kind is "clock" or "domain") { edge = LiveText(selector, "edge"); Need(Nil("phase") && Nil("delta") && (edge is "rising" or "falling" or "either"), "LiveSelector", "Exact edge selector required."); }
                else
                {
                    phase = LiveText(selector, "phase"); Need(ServiceWire.Phases.Contains(phase) && Nil("edge"), "LiveSelector", "Named native phase required.");
                    if (kind == "phase") Need(Nil("delta"), "LiveSelector", "Phase selector does not imply a delta.");
                    else { Need((phase is "IntakeSettle" or "Propagate") && selector.GetProperty("delta").ValueKind == JsonValueKind.Number && selector.GetProperty("delta").TryGetInt32(out int n) && n is >= 1 and <= 64, "LiveSelector", "Delta selector requires1..64 on a settling phase."); delta = selector.GetProperty("delta").GetInt32(); }
                }
            }
            using var deadline = new CancellationTokenSource(2000);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, current.Stop.Token, deadline.Token);
            var watch = Stopwatch.StartNew();
            try
            {
                CheckLiveCurrent(linked.Token);
                RenewSustained(current);
                if (current.History is not null) watch.Restart();
                if (operation == "m26.live.state") { var value = ReadOwnedLive(current,linked.Token,selected); CheckLiveCurrent(linked.Token); return LiveView(current, value, selected, slices:slices); }
                int steps = 0; RuntimeObservation? point = null;
                while (SliceAvailable(current,steps,watch) && watch.ElapsedMilliseconds < 2000)
                {
                    if (!PrepareLiveEvent(current,linked.Token))
                    { var value=current.History is null && point is not null?point:ReadOwnedLive(current,linked.Token); CheckLiveCurrent(linked.Token); return LiveView(current,value,execution:steps>0,steps:steps,disposition:"NoLaterEvent"); }
                    point=AdvanceOwnedLive(current,linked.Token); steps++;
                    bool matched = kind == "observation" || (kind is "phase" or "delta") && point.Phase.ToString() == phase && (delta == null || point.Delta == delta) ||
                        (kind is "clock" or "domain") && point.Phase == RuntimePhase.Commit && current.Edge != null && (edge == "either" || current.Edge == edge);
                    if (matched) { var value = ReadOwnedLive(current,linked.Token); CheckLiveCurrent(linked.Token); return LiveView(current, value, execution: true, steps: steps, matched: true, disposition: "Stopped"); }
                }
                linked.Token.ThrowIfCancellationRequested();
                if (current.History is not null) { CheckLiveCurrent(linked.Token); return LiveView(current,ReadOwnedLive(current,linked.Token),execution:steps>0,steps:steps,disposition:"Yielded"); }
                EndLive(current, "ResourceLimit", "LiveSearchLimit", true); throw ServiceWire.Error("LiveSearchLimit", "Finite live selector search exhausted.", TraceOperationResult.ResourceLimit);
            }
            catch (Exception error) when (Known(error))
            {
                if (deadline.IsCancellationRequested && !cancellation.IsCancellationRequested && !current.Stop.IsCancellationRequested)
                {
                    EndLive(current, "ResourceLimit", "LiveStepDeadline", true);
                    throw ServiceWire.Error("LiveStepDeadline", "The complete live operation exceeded its2s deadline.", TraceOperationResult.ResourceLimit);
                }
                var mapped = MapLive(error, current.Native);
                if (current.Terminal == null) EndLive(current,
                    mapped.Outcome == TraceOperationResult.ResourceLimit ? "ResourceLimit" :
                    current.Native.State == RuntimeSessionState.Failed ? "Failed" :
                    current.Native.State == RuntimeSessionState.Canceled || mapped.Outcome == TraceOperationResult.Canceled ? "Canceled" :
                    mapped.Outcome == TraceOperationResult.Stale ? "Stale" : "Failed", mapped.Code);
                throw mapped;
            }
        }
    }
    private string DispatchLive(JsonElement value, CancellationToken cancellation)
    {
        string? requestId = null;
        try
        {
            if (value.TryGetProperty("requestId", out var id) && id.ValueKind == JsonValueKind.String) requestId = id.GetString();
            Closed(value, "schema", "requestId", "operation", "resourceId", "expectedContextId", "parameters");
            Need(value.GetProperty("schema").ValueKind == JsonValueKind.String && value.GetProperty("schema").GetString() == "chdl.services.m26.request.v1", "UnsupportedLiveVersion", "Exact M26 request version required.", TraceOperationResult.Unsupported);
            Need(value.GetProperty("operation").ValueKind == JsonValueKind.String && value.GetProperty("resourceId").ValueKind == JsonValueKind.String && value.GetProperty("parameters").ValueKind == JsonValueKind.Object &&
                value.GetProperty("expectedContextId").ValueKind is JsonValueKind.Null or JsonValueKind.String, "LiveShape", "Complete typed live envelope required.");
            Need(requestId is { Length: > 0 and <= 192 } && !requestId.Any(char.IsControl), "RequestId", "Bounded live request identity required.");
            Need(value.GetProperty("resourceId").GetString() == LiveResourceId, "ForeignLiveResource", "Requested live resource is not registered.", TraceOperationResult.ForeignContext);
            Need(liveModel != null, "LiveUnavailable", "No trusted live profile is registered.", TraceOperationResult.Unavailable);
            string operation = value.GetProperty("operation").GetString()!;
            Need(operation is "m26.describe" or "m26.live.open" or "m26.live.step" or "m26.live.state" or "m26.live.status" or "m26.live.heartbeat" or "m26.live.cancel" or "m26.live.close" ||
                sustainedLive is not null && operation is ("m26.live.signalPage" or "m26.live.history" or "m26.live.pause") ||
                IsBreakpointOperation(operation) || IsBuildOperation(operation), "UnsupportedLiveOperation", "Operation is not implemented.", TraceOperationResult.Unsupported);
            var expected = value.GetProperty("expectedContextId");
            Need(operation == "m26.describe" && expected.ValueKind == JsonValueKind.Null || expected.ValueKind == JsonValueKind.String && expected.GetString() == liveContextId, "ForeignLiveContext", "Expected exact live context differs.", TraceOperationResult.ForeignContext);
            return EncodeLive(requestId, TraceOperationResult.Succeeded, LiveOperation(operation, value.GetProperty("parameters"), cancellation), null);
        }
        catch (Exception error) when (Known(error)) { var mapped = Map(error); return EncodeLive(requestId is { Length: <= 192 } ? requestId : null, mapped.Outcome, null, new { code = mapped.Code, message = mapped.Message }); }
    }
    private string EncodeLive(string? requestId, TraceOperationResult outcome, object? data, object? error)
    {
        string json = JsonSerializer.Serialize(new { schema = "chdl.services.m26.reply.v1", requestId, outcome = outcome.ToString(), contextId = liveContextId, data, error }, Json);
        Need(ProjectFiles.Utf8.GetByteCount(json) <= 262144, "LiveReplyLimit", "Live reply exceeds256KiB.", TraceOperationResult.ResourceLimit); return CanonicalJson.Canonical(CanonicalJson.Parse(json, 262144));
    }
    private void DisposeLive()
    { liveTimer?.Dispose(); DisposeBuildJobs(); lock (jobsGate) { if (live != null) { EndLive(live, "Closed"); live.Stop.Dispose(); } } }
}
