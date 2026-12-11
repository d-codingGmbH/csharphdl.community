namespace CSharpHDL.Runtime;

/// <summary>Session-owned exact queue. No public caller phase/time label can mint intake authority.</summary>
internal sealed class RuntimeEventQueue
{
    private readonly LoadedModel plan;
    private readonly string? rollingEventPrefix;
    private List<RuntimeInputEvent> pending = [];
    private HashSet<string> reservedIds = new(StringComparer.Ordinal);
    private HashSet<RuntimeTime> reservedTimes = [];
    private long queuedBits;
    private int m30RisingEdges;
    private bool started;
    private bool advanced;
    private bool terminal;
    private RuntimeStimulusIntake? intake;
    internal RuntimeEventQueue(LoadedModel plan, IEnumerable<RuntimeInputEvent> events, RuntimeWork work, CancellationToken token = default,
        string? rollingEventPrefix = null)
    {
        this.plan = plan;
        this.rollingEventPrefix=rollingEventPrefix;
        try { var stage = Stage(events, false, work, token); Publish(stage); }
        catch (RuntimeException error) { throw Locate(error); }
    }
    internal RuntimeTime CurrentTime { get; private set; }
    internal char? ClockHistory { get; private set; }
    private IReadOnlyDictionary<string, char> clockHistories = new Dictionary<string, char>();
    internal RuntimeEventBatch? ActiveBatch { get; private set; }
    internal bool IsTerminal => terminal;
    internal int Count => pending.Count;
    internal RuntimeTime? NextTime => pending.Count == 0 ? null : pending[0].Time;
    internal long QueuedBits => queuedBits;
    internal IReadOnlyList<RuntimeInputEvent> Pending => Array.AsReadOnly(pending.ToArray());
    internal IReadOnlyList<string> ReservedIds => Array.AsReadOnly(reservedIds.Order(StringComparer.Ordinal).ToArray());

    private RuntimeException Error(RuntimeFailure failure, string text, RuntimeInputEvent? item = null)
    {
        var storage = item is not null && plan.Bindings.TryGetValue(item.TargetId, out var binding) ? binding.Storage : null;
        return new(new RuntimeDiagnostic(failure, text, item?.Time ?? CurrentTime, modelId: plan.ModelId,
            elementId: storage?.Id, sources: storage is null ? [] : [storage.Source], instance: storage?.Instance ?? plan.Model.Root));
    }
    private void EnsureLive()
    { if (terminal) throw Error(RuntimeFailure.TerminalSession, "Event queue is terminal; create a fresh session."); }
    internal void Fail() { terminal = true; intake = null; }
    internal void Discard() { Fail(); pending.Clear(); reservedIds.Clear(); reservedTimes.Clear(); queuedBits = 0; ActiveBatch = null; ClockHistory = null; clockHistories = new Dictionary<string, char>(); }
    private void Fatal(RuntimeException error)
    { if (error.Failure is RuntimeFailure.Canceled or RuntimeFailure.ResourceLimit or RuntimeFailure.InternalFailure) Fail(); }
    private RuntimeException Locate(RuntimeException error, RuntimeTime? attemptedTime = null)
    {
        var d = error.Diagnostic;
        return new(new RuntimeDiagnostic(d.Failure, d.Message, d.Time ?? attemptedTime ?? CurrentTime, d.Delta, d.Budget,
            d.Processes, d.ChangedSignals, d.Sources, d.Instance ?? plan.Model.Root, d.Code, d.Findings, plan.ModelId, d.ElementId, d.Phase, d.BoundaryFailure));
    }

    internal void MarkStarted(RuntimeStorage bank, RuntimeWork work, CancellationToken token = default)
    {
        EnsureLive();
        if (started || !ReferenceEquals(bank.Model, plan)) throw Error(RuntimeFailure.InvalidPhase, "Queue startup requires its fresh owning bank.");
        try
        {
            work.Charge(1, token);
            var clock = plan.ClockId is { } id ? bank.Read(id).Bits[0] : (char?)null;
            var clocks = new Dictionary<string, char>(StringComparer.Ordinal);
            if (plan.ClockDomains.Count != 0)
                foreach (var clockId in plan.ClockIds) { work.Charge(1, token); clocks.Add(clockId, bank.Read(clockId).Bits[0]); }
            ClockHistory = clock; clockHistories = clocks; started = true;
        }
        catch (RuntimeException error) { Fatal(error); throw Locate(error); }
    }
    internal RuntimeStimulusIntake OpenIntake()
    {
        EnsureLive();
        if (!started || intake is not null || ActiveBatch is not null) throw Error(RuntimeFailure.InvalidPhase, "Host intake requires a started idle session boundary.");
        return intake = new RuntimeStimulusIntake(this);
    }
    internal void CloseIntake(RuntimeStimulusIntake permit)
    { if (ReferenceEquals(intake, permit)) intake = null; }

    internal void ScheduleFuture(IEnumerable<RuntimeInputEvent> events, RuntimeStimulusIntake permit, RuntimeWork work, CancellationToken token = default)
    {
        EnsureLive();
        if (permit is null || !ReferenceEquals(permit.Owner, this) || permit.Closed || !ReferenceEquals(intake, permit) || !started || ActiveBatch is not null)
            throw Error(RuntimeFailure.InvalidPhase, "Host event scheduling requires this session's active stimulus intake.");
        try { var stage = Stage(events, true, work, token); work.Charge(1, token); Publish(stage); }
        catch (RuntimeException error) { Fatal(error); throw Locate(error); }
    }

    private sealed record Staged(List<RuntimeInputEvent> Pending, HashSet<string> Ids, HashSet<RuntimeTime> Times, long Bits);
    private Staged Stage(IEnumerable<RuntimeInputEvent> events, bool futureOnly, RuntimeWork work, CancellationToken token)
    {
        work.Charge(0, token);
        var additions = new List<RuntimeInputEvent>();
        foreach (var item in events)
        {
            work.Charge(1, token);
            if (item is null) throw Error(RuntimeFailure.InvalidValue, "Event collection contains null.");
            if (!work.Sustained && additions.Count >= plan.Limits.MaxEvents - reservedIds.Count)
                throw Error(RuntimeFailure.ResourceLimit, "Lifetime event/ID budget exhausted.");
            additions.Add(item);
        }
        additions = additions.OrderBy(e => e.Time).ThenBy(e => e.TargetId, StringComparer.Ordinal).ThenBy(e => e.Id, StringComparer.Ordinal).ToList();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in reservedIds) { work.Charge(1, token); ids.Add(id); }
        var times = new HashSet<RuntimeTime>();
        foreach (var time in reservedTimes) { work.Charge(1, token); times.Add(time); }
        var writes = new HashSet<(RuntimeTime Time, string Target)>();
        foreach (var item in pending) { work.Charge(1, token); writes.Add((item.Time, item.TargetId)); }
        long bits = queuedBits;
        foreach (var item in additions)
        {
            work.Charge(1, token);
            if (futureOnly && item.Time.CompareTo(CurrentTime) <= 0) throw Error(RuntimeFailure.InvalidPhase, "New host events must be strictly future.", item);
            if (item.Time.CompareTo(CurrentTime) < 0 || advanced && item.Time == CurrentTime) throw Error(RuntimeFailure.InvalidTime, "Input event time regresses.", item);
            if (item.Id.Length > plan.Limits.MaxEventIdChars) throw Error(RuntimeFailure.ResourceLimit, "Event ID character budget exhausted.", item);
            if (!plan.Bindings.TryGetValue(item.TargetId, out var binding) || binding.OwnerKind != RuntimeOwnerKind.ExternalInput)
                throw Error(RuntimeFailure.InvalidPhase, "Event does not target an externally owned input.", item);
            if (!item.Value.Type.Equals(binding.Storage.Type)) throw Error(RuntimeFailure.TypeMismatch, "Event value differs from exact input type.", item);
            plan.ValidateM30Control(item.TargetId, item.Value, item.Time);
            if (!ids.Add(item.Id) || !writes.Add((item.Time, item.TargetId)))
                throw Error(RuntimeFailure.EventCollision, "Duplicate global event ID or target/time pair, including equal values.", item);
            if (times.Add(item.Time))
            {
                if (work.Sustained && times.Count > 1)
                    throw Error(RuntimeFailure.InvalidPhase, "Offer one complete input timestamp at a time.", item);
                if (!work.Sustained && times.Count > plan.Limits.MaxTimestamps)
                    throw Error(RuntimeFailure.ResourceLimit, "Lifetime distinct timestamp budget exhausted.", item);
            }
            if (!work.Sustained && item.Value.Type.Width > plan.Limits.MaxQueuedBits - bits)
                throw Error(RuntimeFailure.ResourceLimit, "Queued event payload budget exhausted.", item);
            bits += item.Value.Type.Width;
        }
        var next = new List<RuntimeInputEvent>();
        foreach (var item in pending) { work.Charge(1, token); next.Add(item); }
        foreach (var item in additions) { work.Charge(1, token); next.Add(item); }
        next = next.OrderBy(e => e.Time).ThenBy(e => e.TargetId, StringComparer.Ordinal).ThenBy(e => e.Id, StringComparer.Ordinal).ToList();
        work.Charge(1, token);
        return new(next, ids, times, bits);
    }
    private void Publish(Staged stage)
    { pending = stage.Pending; reservedIds = stage.Ids; reservedTimes = stage.Times; queuedBits = stage.Bits; }

    internal RuntimeEventBatch ApplyNext(RuntimeStorage bank, RuntimeWork work, CancellationToken token = default)
    {
        EnsureLive();
        if (!started || intake is not null || ActiveBatch is not null || !ReferenceEquals(bank.Model, plan))
            throw Error(RuntimeFailure.InvalidPhase, "Input batch requires its started idle owning session.");
        if (pending.Count == 0) throw Error(RuntimeFailure.InvalidPhase, "No explicit event remains; virtual time cannot advance.");
        var attemptedTime = pending[0].Time;
        try
        {
            work.Charge(0, token);
            var time = pending[0].Time;
            if (time.CompareTo(CurrentTime) < 0 || advanced && time == CurrentTime) throw Error(RuntimeFailure.InvalidTime, "Next event regresses virtual time.", pending[0]);
            var batch = new List<RuntimeInputEvent>(); var remainder = new List<RuntimeInputEvent>(); long removedBits = 0;
            foreach (var item in pending)
            {
                work.Charge(1, token);
                if (item.Time == time) { batch.Add(item); removedBits += item.Value.Type.Width; } else remainder.Add(item);
            }
            var prepared = bank.PrepareInputs(batch, work, token);
            int risingEdges = prepared.Clocks.Count(clock => clockHistories[clock.Key] == '0' && clock.Value == '1');
            if (!work.Sustained && risingEdges > 256 - m30RisingEdges)
                throw Error(RuntimeFailure.ResourceLimit, plan.Model.AsyncResets is null ? "M30 scenario exceeds its 256 aggregate root rising-edge budget."
                    : "Asynchronous register reset scenario exceeds its 256 aggregate root rising-edge budget.");
            work.Charge(plan.ClockDomains.Count, token);
            var active = plan.ActiveDomains(clockHistories, prepared.Clocks);
            var activations = plan.RegisterActivations(bank, prepared, active, work, token);
            var result = new RuntimeEventBatch(time, batch, ClockHistory, prepared.Clock, clockHistories, prepared.Clocks, active, activations);
            work.Charge(1, token);
            bank.PublishInputs(prepared);
            pending = remainder; queuedBits -= removedBits;
            if (work.Sustained)
            {
                reservedIds.Clear();
                reservedTimes.Clear();
            }
            else m30RisingEdges += risingEdges;
            if (rollingEventPrefix is not null)
            {
                // The owning transport generates monotonically unique bus event IDs.
                // Keep caller event IDs reserved even after they have been consumed.
                foreach (var item in batch)
                    if (item.Id.StartsWith(rollingEventPrefix,StringComparison.Ordinal)) reservedIds.Remove(item.Id);
                reservedTimes.Remove(time);
            }
            CurrentTime = time; ActiveBatch = result; advanced = true;
            return result;
        }
        catch (RuntimeException error) { Fatal(error); throw Locate(error, attemptedTime); }
    }

    internal void CompleteStep(RuntimeEventBatch batch)
    {
        EnsureLive();
        if (!ReferenceEquals(ActiveBatch, batch)) throw Error(RuntimeFailure.InvalidPhase, "Only the active input step can complete.");
        ClockHistory = batch.CurrentClock; clockHistories = batch.CurrentClocks; ActiveBatch = null;
    }
}
