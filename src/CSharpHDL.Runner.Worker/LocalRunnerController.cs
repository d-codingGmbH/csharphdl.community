using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CSharpHDL.Traces.Capture;

namespace CSharpHDL.Runner.Worker;

/// <summary>Explicit local adapter. Clients inspect records; only a supervisor owns native process handles.</summary>
public sealed class LocalRunnerController
{
    private readonly LocalRunnerOptions options;
    private readonly WorkerStore store;
    private readonly RunnerRegistry registry;
    public LocalRunnerController(LocalRunnerOptions options)
        : this(options, false) { }
    private LocalRunnerController(LocalRunnerOptions options, bool originalReadOnly)
    { this.options = options; store = new(options, originalReadOnly); registry = options.Registry(); }
    /// <summary>Explicit existing-store access; never initializes an absent origin.</summary>
    public static LocalRunnerController OpenExisting(LocalRunnerOptions options) => new(options, true);
    public RunnerRegistry Registry => registry;

    public RunnerRequest ControlRequest(string operation, Guid runId)
    {
        using var held = store.Lock();
        var record = store.Read(runId);
        return RunnerWire.ParseRequest(JsonSerializer.Serialize(new { schema = "chdl.runner.request.v1", operation,
            runId = record.RunId.ToString("D"), attemptId = record.AttemptId.ToString("D"), requestIdentity = record.RequestIdentity }), registry);
    }

    public static JsonElement Capabilities(LocalRunnerOptions options, string operation = "capabilities")
    {
        var registry = options.Registry();
        var data = JsonNode.Parse(registry.Capabilities(operation).GetRawText())!.AsObject(); data.Remove("recordIntegrity");
        foreach (var row in data["operations"]!.AsArray()) row!["supported"] = true;
        data["restartReplaySupport"]!["available"] = true;
        data["limits"] = JsonNode.Parse(options.Policy.GetRawText());
        data["prerequisiteAvailability"]!["reason"] = "Explicit trusted local worker/store configuration; current source/model/tool admission is revalidated during actual execution.";
        data["idempotencyScope"] = "Exact canonical request/key within this marker-owned retained store and fixed source/tool/policy scope; changed payload conflicts, guarantee ends with explicit/expired cleanup.";
        return RunnerWire.Parse(RunnerJson.Seal(RunnerJson.Parse(data.ToJsonString())), registry).Data;
    }

    public RunnerDocument Start(string json)
    {
        var request = RunnerWire.ParseRequest(json, registry);
        if (request.Data.TryGetProperty("replayArtifactHash", out _)) throw WorkerData.Error("ReplayMismatch", "Replay authority is admitted only through the owned replay operation.");
        return StartRequest(request, null);
    }

    public RunnerRequest ReplayRequest(Guid origin, string key, LocalRunnerOptions? originOptions = null)
    {
        var source = originOptions is null ? this : new LocalRunnerController(originOptions, true);
        return RunnerReplay.CreateRequest(source.ReadOrigin(origin), registry, key);
    }

    public RunnerDocument Replay(string json, LocalRunnerOptions? originOptions = null)
    {
        var request = RunnerWire.ParseRequest(json, registry);
        if (request.Operation != "replay") throw WorkerData.Error("Operation", "Explicit replay request required.");
        var source = originOptions is null ? this : new LocalRunnerController(originOptions, true);
        var origin = request.Data.GetProperty("origin");
        var pair = source.ReadOrigin(Guid.Parse(origin.GetProperty("runId").GetString()!));
        var admission = RunnerReplay.Admit(json, pair.Document.Json, pair.CapturedInputs!.Json, registry);
        using var budget = new CancellationTokenSource(TimeSpan.FromMilliseconds(admission.ExecutionRequest.Limits.RunnerBudget("wallTimeMs")));
        try { RunnerReplay.ValidateCurrent(admission, registry, budget.Token); }
        catch (OperationCanceledException) when (budget.IsCancellationRequested)
        { throw WorkerData.Error("ResourceLimit", "Replay preflight exhausted its finite validation envelope before job admission."); }
        catch (CSharpHDL.Runtime.RuntimeException error)
        { throw WorkerData.Error(error.Failure == CSharpHDL.Runtime.RuntimeFailure.ResourceLimit ? "ResourceLimit" : "ReplayMismatch", "Current native model/source admission rejected replay before job creation."); }
        return StartRequest(admission.ExecutionRequest, admission);
    }

    private RunnerInvocationReply ReadOrigin(Guid run)
    {
        try { using var held = store.Lock(); return PublishedPair(store.Read(run)); }
        catch (IOException) { throw WorkerData.Error("IncompleteCapture", "Owned original receipt/input bytes are unavailable; no replay was admitted."); }
    }

    private RunnerDocument StartRequest(RunnerRequest request, RunnerReplayAdmission? replay)
    {
        if (request.Operation is not ("run" or "start")) throw WorkerData.Error("Unsupported", "Explicit run/start request required.");
        if (options.TraceCaptureRequest is { } trace && trace.GetProperty("runnerRequestIdentity").GetString() != request.Identity) throw WorkerData.Error("Conflict", "Trace envelope does not bind this exact M06 execution request.");
        string[] global = ["maxConcurrentRuns", "maxQueuedRuns", "maxRetainedRuns", "retentionHours", "maxStoreBytes", "maxAttemptsPerRun"];
        if (global.Any(k => request.Limits.RunnerBudget(k) != options.Limits.RunnerBudget(k))) throw WorkerData.Error("Conflict", "Request global limits differ from configured owned-store policy.");
        var spec = registry.GetCaseSpecification(request);
        long reserve = 16_384 + spec.GetProperty("assertions").EnumerateArray().Sum(c => 2048L + c.GetProperty("expected").GetProperty("width").GetInt32() * 2L);
        if (request.Limits.RunnerBudget("maxResultBytes") < reserve) throw WorkerData.Error("ResourceLimit", "Result budget cannot retain the bounded terminal envelope.");
        if (request.Limits.RunnerBudget("maxCapturedInputBytes") < 16_384)
            throw WorkerData.Error("ResourceLimit", "Capture budget cannot retain the minimum complete nonpassing receipt envelope.");
        using var held = store.Lock(); store.Retain(); Reconcile();
        var records = store.All(); string key = WorkerData.Hash(request.Data.GetProperty("idempotencyKey").GetString()!);
        var existing = records.SingleOrDefault(r => r.KeyHash == key);
        if (existing is not null)
        {
            if (existing.RequestIdentity != request.Identity) throw WorkerData.Error("Conflict", "Retained idempotency key belongs to a different full request.");
            if (options.TraceCaptureRequest is { } capture && RunnerJson.Hash(capture) != existing.NativeTraceRequestHash) throw WorkerData.Error("Conflict", "Existing run has a different/no observation capture intent; an explicit new run/replay is required.");
            return StatusRecord(existing);
        }
        if (records.Count >= options.Limits.RunnerBudget("maxRetainedRuns")) throw WorkerData.Error("ResourceLimit", "Retained record limit reached; cleanup is explicit.");
        int active = records.Count(HoldsSlot), queued = records.Count(r => !WorkerData.Terminal(r) && r.Lifecycle == "Queued");
        if (active >= options.Limits.RunnerBudget("maxConcurrentRuns") && queued >= options.Limits.RunnerBudget("maxQueuedRuns")) throw WorkerData.Error("ResourceLimit", "Bounded running and queue capacity exhausted.");
        Guid? originAttempt = null;
        if (replay is not null) originAttempt = replay.OriginAttemptId;
        else if (request.Data.TryGetProperty("originRunId", out var origin))
        {
            var parent = store.Read(Guid.Parse(origin.GetString()!));
            if (!WorkerData.Terminal(parent) || parent.AttemptId.ToString("D") != request.Data.GetProperty("originAttemptId").GetString() || parent.IntentIdentity != WorkerData.Intent(request))
                throw WorkerData.Error("Conflict", "Explicit fresh restart requires an owned terminal parent with unchanged semantic context.");
            originAttempt = parent.AttemptId;
        }
        var marker = store.Marker(); bool running = active < options.Limits.RunnerBudget("maxConcurrentRuns") && queued == 0;
        if (!running && queued >= options.Limits.RunnerBudget("maxQueuedRuns")) throw WorkerData.Error("ResourceLimit", "Bounded queue capacity exhausted.");
        var record = new RunRecord { RunId = Guid.NewGuid(), AttemptId = Guid.NewGuid(), OriginAttemptId = originAttempt, Scope = marker.Scope, Token = Guid.NewGuid(),
            RequestIdentity = request.Identity, KeyHash = key, IntentIdentity = WorkerData.Intent(request), CreatedUtcTicks = options.UtcTicks,
            Lifecycle = running ? "Running" : "Queued", StartedTimestamp = running ? Stopwatch.GetTimestamp() : 0, Qualification = options.Qualification };
        store.Create(record, request, replay?.Bundle);
        try
        {
            using var process = OwnedWorkerProcess.Launch(options, "supervise", record, null);
            record.SupervisorPid = process.Id; record.SupervisorStartTicks = process.StartTicks; store.Save(record);
        }
        catch (Exception)
        { record.NativeExitConfirmed = true; PublishFailure(record, "MissingPrerequisite", "WorkerLaunchFailed", "The owned supervisor could not be launched."); }
        return StatusRecord(store.Read(record.RunId));
    }

    public RunnerDocument Status(string json)
    {
        var query = Query(json, "status"); using var held = store.Lock(); Reconcile(); return StatusRecord(Owned(query));
    }
    public RunnerDocument Cancel(string json)
    {
        var query = Query(json, "cancel"); using var held = store.Lock(); Reconcile(); var record = Owned(query);
        if (!WorkerData.Terminal(record))
        {
            AcceptStop(record, true); store.Save(record);
            if (record.Lifecycle == "Queued") PublishFailure(record, "Canceled", "CallerCancel", "Caller canceled an unstarted queued job.");
        }
        return StatusRecord(store.Read(record.RunId));
    }
    public RunnerDocument Result(string json)
        => ResultWithInputs(json).Document;

    public RunnerInvocationReply ResultWithInputs(string json)
    {
        var query = Query(json, "result"); using var held = store.Lock(); Reconcile(); var record = Owned(query); return PublishedPair(record);
    }
    /// <summary>Read a committed origin without reconciling, starting, replaying or changing terminal truth.</summary>
    public RunnerOwnedTerminal InspectTerminal(string json)
    {
        var query = Query(json, "result"); using var held = store.Lock(); var record = Owned(query);
        return InspectTerminalRecord(record);
    }
    private RunnerOwnedTerminal InspectTerminalRecord(RunRecord record)
    {
        if (!WorkerData.Terminal(record)) throw WorkerData.Error("Incomplete", "No committed terminal origin exists.");
        var expires = new DateTimeOffset(new DateTime(record.CreatedUtcTicks, DateTimeKind.Utc)).AddHours(options.Limits.RunnerBudget("retentionHours"));
        if (options.UtcTicks >= expires.UtcTicks) throw WorkerData.Error("Expired", "Original retained run lifetime has expired.");
        var reply = PublishedPair(record); var request = store.Request(record, registry);
        return new(record.Scope, request, reply, new(new DateTime(record.CreatedUtcTicks, DateTimeKind.Utc)), expires);
    }
    public RunnerOwnedNativeCapture InspectNativeCapture(string json)
    {
        var query = Query(json, "result"); using var held = store.Lock(); var record = Owned(query);
        var origin = InspectTerminalRecord(record);
        if (record.NativeTraceRequestHash is null) return new(origin, RunnerNativeCaptureState.Unavailable, "CaptureNotRequested", null, null);
        if (record.NativeTraceHash is null) return new(origin, record.NativeTraceState ?? RunnerNativeCaptureState.Unavailable, record.NativeTraceCode ?? "CaptureUnavailable", store.TraceRequest(record), null);
        var capture = store.TraceRequest(record) ?? throw WorkerData.Error("IncompleteCapture", "Original native capture envelope unavailable.");
        var data = store.Envelope(record, "trace-native.json", 1048576) ?? throw WorkerData.Error("IncompleteCapture", "Owned native observation candidate unavailable.");
        if (RunnerJson.Hash(data) != record.NativeTraceHash) throw WorkerData.Error("OwnershipLost", "Committed native observation candidate changed.");
        var candidate = NativeTraceCandidate.Parse(data);
        var identity = candidate.Archive.Data.GetProperty("identity");
        if (identity.GetProperty("ownerId").GetString() != record.Scope.ToString("D") || identity.GetProperty("runId").GetString() != record.RunId.ToString("D") || identity.GetProperty("attemptId").GetString() != record.AttemptId.ToString("D") ||
            identity.GetProperty("requestIdentity").GetString() != record.RequestIdentity || identity.GetProperty("inputIdentity").GetString() != origin.Reply.Document.Data.GetProperty("inputIdentity").GetString() || identity.GetProperty("traceImplementationHash").GetString() != origin.ProducerImplementationIdentity)
            throw WorkerData.Error("ForeignRun", "Native observation candidate belongs to another original run/context.");
        return new(origin, record.NativeTraceState ?? RunnerNativeCaptureState.Unavailable, record.NativeTraceCode, capture, candidate.Data);
    }
    /// <summary>Read separately owned actual backend data without starting, compiling, replaying or reconciling a run.</summary>
    public RunnerOwnedExecutionEvidence? InspectExecutionEvidence(string json)
    {
        var query = Query(json, "result"); using var held = store.Lock(); var record = Owned(query);
        var origin = InspectTerminalRecord(record);
        return origin.Reply.ExecutionEvidence is { } evidence ? new(origin, evidence) : null;
    }
    public RunnerDocument Cleanup(string json)
    {
        var query = Query(json, "cleanup"); var clock = Stopwatch.StartNew();
        while (true)
        {
            using (store.Lock())
            {
                Reconcile(); var record = Owned(query);
                if (!WorkerData.Terminal(record)) throw WorkerData.Error("Incomplete", "An active job cannot be removed.");
                if (!WorkerData.Alive(record.SupervisorPid, record.SupervisorStartTicks) && !WorkerData.Alive(record.NativePid, record.NativeStartTicks))
                {
                    store.DeleteTerminal(record);
                    return RunnerWire.Parse(RunnerJson.Seal(WorkerData.Element(new { schema = "chdl.runner.ack.v1", operation = "cleanup", acknowledged = true, goalSatisfied = false,
                        runId = record.RunId.ToString("D"), attemptId = record.AttemptId.ToString("D"), requestIdentity = record.RequestIdentity })), registry);
                }
            }
            if (clock.ElapsedMilliseconds >= options.Limits.RunnerBudget("cleanupMs")) throw WorkerData.Error("Incomplete", "Owned worker exit is not yet confirmed; cleanup was not applied.");
            Thread.Sleep((int)options.Limits.RunnerBudget("pollIntervalMs"));
        }
    }

    internal RunnerRequest Query(string json, string operation)
    { var q = RunnerWire.ParseRequest(json, registry); if (q.Operation != operation) throw WorkerData.Error("Unsupported", "Wrong local control operation."); return q; }
    private RunRecord Owned(RunnerRequest query)
    {
        var record = store.Read(Guid.Parse(query.Data.GetProperty("runId").GetString()!));
        if (record.AttemptId.ToString("D") != query.Data.GetProperty("attemptId").GetString() || record.RequestIdentity != query.Data.GetProperty("requestIdentity").GetString())
            throw WorkerData.Error("ForeignRun", "Control request does not identify this owned run/attempt/request.");
        return record;
    }
    internal static bool HoldsSlot(RunRecord r) => !WorkerData.Terminal(r) && r.Lifecycle == "Running" || WorkerData.Terminal(r) && WorkerData.Alive(r.NativePid, r.NativeStartTicks);
    internal void AcceptStop(RunRecord record, bool caller)
    {
        if (record.StopCause is not null || WorkerData.Terminal(record)) return;
        var request = store.Request(record, registry);
        if (record.Lifecycle == "Running" && WorkerData.Milliseconds(record.StartedTimestamp) >= request.Limits.RunnerBudget("wallTimeMs")) record.StopCause = "Deadline";
        else if (caller) record.StopCause = "CallerCancel";
        if (record.StopCause is not null) record.StopTimestamp = Stopwatch.GetTimestamp();
    }
    internal void Reconcile()
    {
        foreach (var record in store.All())
        {
            if (WorkerData.Terminal(record)) continue;
            if (!WorkerData.Alive(record.SupervisorPid, record.SupervisorStartTicks))
            {
                record.NativeExitConfirmed = !WorkerData.Alive(record.NativePid, record.NativeStartTicks);
                PublishFailure(record, record.StopCause == "Deadline" ? "TimedOut" : record.StopCause == "CallerCancel" ? "Canceled" : "InternalFailure",
                    "WorkerOwnershipLost", "Owned supervisor exited or its process identity no longer matches; no stored PID was stopped.");
            }
        }
    }
    internal RunnerInvocationReply PublishedPair(RunRecord record)
    {
        var result = store.Result(record, registry);
        string inputs = WorkerStore.ReadText(store.PathFor(record.RunId, "inputs.json"), 1_048_576);
        var pair = RunnerTerminalAuthority.ValidateCandidate(result.Json, inputs, registry, new(record.RunId, record.AttemptId, record.OriginAttemptId), record.RequestIdentity);
        if (pair.CapturedInputs!.Identity != record.InputHash) throw WorkerData.Error("Incomplete", "Committed input artifact changed or is missing.");
        if (record.ExecutionEvidenceHash is { } expected)
        {
            var data = store.Envelope(record, "backend-evidence.json", RunnerExecutionEvidence.MaximumBytes + 4096)
                ?? throw WorkerData.Error("Incomplete", "Committed backend evidence is unavailable.");
            if (RunnerJson.Hash(data) != expected) throw WorkerData.Error("OwnershipLost", "Committed backend evidence changed.");
            pair = RunnerExecutionEvidence.Attach(pair, data);
            if (data.GetProperty("selectionIdentity").GetString() != RunnerExecutionEvidence.SelectionIdentity(options.ExecutionSelection))
                throw WorkerData.Error("M21Evidence", "Committed backend differs from this retained store scope.");
        }
        else if (options.ExecutionSelection is not null && pair.Outcome == "Passed")
            throw WorkerData.Error("Incomplete", "A selected M21 terminal has no actual backend evidence.");
        return pair;
    }
    internal RunnerDocument StatusRecord(RunRecord record)
    {
        RunnerInvocationReply? terminal = WorkerData.Terminal(record) ? PublishedPair(record) : null;
        var progress = record.Progress;
        var status = WorkerData.Element(new
        {
            schema = "chdl.runner.status.v1", runId = record.RunId.ToString("D"), attemptId = record.AttemptId.ToString("D"), requestIdentity = record.RequestIdentity,
            inputIdentity = terminal?.Document.Data.GetProperty("inputIdentity").GetString() ?? progress?.InputIdentity, lifecycle = record.Lifecycle,
            outcome = record.Outcome, acceptedStopCause = record.StopCause, lastCompletedContext = progress?.LastCompletedContext,
            progress = new { completedOperations = progress?.CompletedOperations ?? 0, completedTimestamps = progress?.CompletedTimestamps ?? 0, workObserved = progress?.WorkObserved ?? false },
            terminalResultReference = terminal is null ? null : new { runId = record.RunId.ToString("D"), attemptId = record.AttemptId.ToString("D"), kind = "result",
                hash = terminal.Document.Identity, bytes = Encoding.UTF8.GetByteCount(terminal.Document.Json) }
        });
        return RunnerWire.Parse(RunnerJson.Seal(status), registry);
    }
    internal void PublishFailure(RunRecord record, string outcome, string code, string message)
    {
        if (record.StopCause is not null)
        { outcome = record.StopCause == "Deadline" ? "TimedOut" : "Canceled"; code = record.StopCause; message = "Accepted application stop; complete worker result/context is unavailable."; }
        var request = store.Request(record, registry); JsonElement? accepted = null; bool complete = false;
        try
        {
            var capture = store.Envelope(record, "capture.json", 1_048_576);
            if (capture is { } c) { accepted = c.GetProperty("data").Clone(); complete = c.GetProperty("complete").GetBoolean(); }
        }
        catch (Exception) { /* Explicit incomplete fallback; never a passing clipped capture. */ }
        var reply = RunnerTerminalAuthority.Failure(request, registry, new(record.RunId, record.AttemptId, record.OriginAttemptId), outcome, code, message, record.Progress, accepted, complete);
        try { store.Publish(record, reply, request); }
        catch (RunnerContractException error) when (error.Code is "ResourceLimit" or "PayloadLimit")
        {
            foreach (string file in new[] { "stdout.log", "stderr.log" }) { string path = store.PathFor(record.RunId, file); if (File.Exists(path)) File.Delete(path); }
            var minimum = RunnerTerminalAuthority.Failure(request, registry, new(record.RunId, record.AttemptId, record.OriginAttemptId), record.StopCause is null ? "ResourceLimit" : outcome,
                record.StopCause ?? "StoreBudget", "Complete terminal evidence exceeded the store budget; input context is explicitly incomplete.", record.Progress);
            store.Publish(record, minimum, request);
        }
    }
}
