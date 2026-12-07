using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Runtime;
using CSharpHDL.ManagedKernels;

namespace CSharpHDL.Runner;

public sealed record RunnerInputSeed(string TargetId, RuntimeValue Value);

public sealed class RunnerFutureIntake
{
    public RunnerFutureIntake(string after, RuntimeTime afterTime, IEnumerable<RuntimeInputEvent> events)
    {
        if (after is not ("Start" or "Advance")) throw RunnerJson.Error("InvalidPhase", "Intake follows an explicit Start or Advance operation.");
        After = after; AfterTime = afterTime;
        // Trusted iterators are additionally bounded by the owning worker watchdog in the runner.
        var copy = new List<RuntimeInputEvent>();
        foreach (var item in events)
        {
            if (copy.Count >= 4096) throw RunnerJson.Error("ResourceLimit", "Intake exceeds the finite event profile.");
            copy.Add(item ?? throw RunnerJson.Error("InvalidInput", "Null event is not admitted."));
        }
        Events = copy.AsReadOnly();
    }
    public string After { get; }
    public RuntimeTime AfterTime { get; }
    public IReadOnlyList<RuntimeInputEvent> Events { get; }
}

/// <summary>Bounded concrete data, not goal authority. Native admission and submission remain explicit.</summary>
public sealed class RunnerInputSet
{
    private RunnerInputSet(IReadOnlyList<RunnerInputSeed> seeds, IReadOnlyList<RuntimeInputEvent> events, IReadOnlyList<RunnerFutureIntake> intakes)
    { Seeds = seeds; Events = events; Intakes = intakes; }
    public IReadOnlyList<RunnerInputSeed> Seeds { get; }
    public IReadOnlyList<RuntimeInputEvent> Events { get; }
    public IReadOnlyList<RunnerFutureIntake> Intakes { get; }

    public static RunnerInputSet Normalize(LoadedModel model, RunnerLimits limits, IEnumerable<RunnerInputSeed> seeds,
        IEnumerable<RuntimeInputEvent> events, IEnumerable<RunnerFutureIntake> intakes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model); ArgumentNullException.ThrowIfNull(limits);
        var native = limits.ToNativeLimits();
        if (JsonSerializer.Serialize(native) != JsonSerializer.Serialize(model.Limits))
            throw RunnerJson.Error("LimitsIdentity", "Admitted native model and concrete input budgets differ.");
        long work = 0, storedBits = 0, eventBits = 0;
        int eventCount = 0;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var times = new HashSet<RuntimeTime>();
        var writes = new HashSet<(RuntimeTime, string)>();
        void Charge(long amount = 1)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (amount > native.MaxWork - work) throw RunnerJson.Error("ResourceLimit", "Stimulus normalization exhausted its work budget.");
            work += amount;
        }
        void Target(string id, RuntimeValue value)
        {
            Charge();
            if (id is null || value is null || !model.Bindings.TryGetValue(id, out var binding) || binding.OwnerKind != RuntimeOwnerKind.ExternalInput)
                throw RunnerJson.Error("InputOwnership", "Stimulus targets only canonical externally owned native inputs.");
            if (!value.Type.Equals(binding.Storage.Type)) throw RunnerJson.Error("InputType", "Stimulus must preserve the exact native domain/width/sign.");
            Charge(value.Type.Width);
        }
        List<RuntimeInputEvent> Events(IEnumerable<RuntimeInputEvent> input, RuntimeTime? after)
        {
            var copy = new List<RuntimeInputEvent>();
            foreach (var item in input)
            {
                Charge();
                if (item is null) throw RunnerJson.Error("InvalidInput", "Null event is not admitted.");
                if (++eventCount > native.MaxEvents) throw RunnerJson.Error("ResourceLimit", "Lifetime input event budget exceeded.");
                Target(item.TargetId, item.Value);
                if (item.Time.Femtoseconds > limits.VirtualHorizon || after.HasValue && item.Time.CompareTo(after.Value) <= 0)
                    throw RunnerJson.Error("ExactTime", "Event exceeds its horizon or is not strictly future intake.");
                if (item.Id.Length > native.MaxEventIdChars || item.Id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')))
                    throw RunnerJson.Error("EventId", "Event ID must use the bounded wire identity alphabet.");
                if (!ids.Add(item.Id) || !writes.Add((item.Time, item.TargetId)))
                    throw RunnerJson.Error("EventCollision", "Event ID or target/time is duplicated across the full planned closure.");
                if (times.Add(item.Time) && times.Count > native.MaxTimestamps) throw RunnerJson.Error("ResourceLimit", "Lifetime timestamp budget exceeded.");
                if (item.Value.Type.Width > native.MaxQueuedBits - eventBits) throw RunnerJson.Error("ResourceLimit", "Whole planned input payload exceeds its conservative bit budget.");
                eventBits += item.Value.Type.Width; copy.Add(item);
            }
            return copy.OrderBy(e => e.Time).ThenBy(e => e.TargetId, StringComparer.Ordinal).ThenBy(e => e.Id, StringComparer.Ordinal).ToList();
        }
        var seedCopy = new List<RunnerInputSeed>(); var seeded = new HashSet<string>(StringComparer.Ordinal);
        foreach (var seed in seeds)
        {
            Charge();
            if (seed is null || seedCopy.Count >= native.MaxModelElements) throw RunnerJson.Error("ResourceLimit", "Input seed budget exceeded.");
            Target(seed.TargetId, seed.Value);
            if (!seeded.Add(seed.TargetId)) throw RunnerJson.Error("EventCollision", "Input seed targets must be unique.");
            if (seed.Value.Type.Width > native.MaxStoredBits - storedBits) throw RunnerJson.Error("ResourceLimit", "Seed payload exceeds its bit budget.");
            storedBits += seed.Value.Type.Width; seedCopy.Add(seed);
        }
        var eventCopy = Events(events, null); var intakeCopy = new List<RunnerFutureIntake>();
        var availableTimes = eventCopy.Select(e => e.Time).ToHashSet();
        RuntimeTime? previous = null; bool previousAdvance = false;
        foreach (var intake in intakes)
        {
            Charge();
            if (intake is null || intakeCopy.Count >= native.MaxTimestamps) throw RunnerJson.Error("ResourceLimit", "Input intake budget exceeded.");
            bool advance = intake.After == "Advance";
            if (!advance && (intake.AfterTime.Femtoseconds != 0 || intakeCopy.Count != 0) ||
                advance && !availableTimes.Contains(intake.AfterTime) || previous.HasValue &&
                (intake.AfterTime.CompareTo(previous.Value) < 0 || intake.AfterTime == previous.Value && (!advance || previousAdvance)))
                throw RunnerJson.Error("InvalidPhase", "Planned intake must follow an attainable, ordered idle native operation.");
            var accepted = Events(intake.Events, intake.AfterTime);
            foreach (var e in accepted) availableTimes.Add(e.Time);
            intakeCopy.Add(new(intake.After, intake.AfterTime, accepted)); previous = intake.AfterTime; previousAdvance = advance;
        }
        var result = new RunnerInputSet(seedCopy.OrderBy(s => s.TargetId, StringComparer.Ordinal).ToList().AsReadOnly(), eventCopy.AsReadOnly(), intakeCopy.AsReadOnly());
        if (System.Text.Encoding.UTF8.GetByteCount(RunnerJson.Canonical(result.Data())) > limits.RunnerBudget("maxCapturedInputBytes"))
            throw RunnerJson.Error("ResourceLimit", "Complete concrete input exceeds its captured byte budget.");
        return result;
    }

    internal static object Value(RuntimeValue v) => new { domain = v.Type.Domain.ToString(), width = v.Type.Width, signed = v.Type.Signed, bits = v.Bits };
    internal static object Event(RuntimeInputEvent e) => new { id = e.Id, time = e.Time.ToString(), target = e.TargetId, value = Value(e.Value) };
    internal static object Intake(RunnerFutureIntake i) => new { after = i.After, afterTime = i.AfterTime.ToString(), events = i.Events.Select(Event).ToArray() };
    public JsonElement Data() => RunnerJson.Parse(JsonSerializer.Serialize(new
    {
        inputSeeds = Seeds.Select(s => new { target = s.TargetId, value = Value(s.Value) }).ToArray(),
        events = Events.Select(Event).ToArray(), intakes = Intakes.Select(Intake).ToArray()
    }));
}

public sealed class RunnerInputPlan
{
    internal RunnerInputPlan(RunnerRequest request, LoadedModel model, RunnerInputSet inputs)
    {
        Request = request; Model = model; Inputs = inputs;
        CheckPlanIdentity = RunnerWire.RequiredCheckPlanIdentity(request.Data.GetProperty("expectedContext"), request.Parameters, request.Seed);
        PlannedData = Capture(inputs.Intakes);
        PlannedIdentity = RunnerWire.InputIdentity(PlannedData);
        if (System.Text.Encoding.UTF8.GetByteCount(PlannedData.GetRawText()) > request.Limits.RunnerBudget("maxCapturedInputBytes"))
            throw RunnerJson.Error("ResourceLimit", "Complete input/context closure exceeds its captured byte budget.");
    }
    public RunnerRequest Request { get; }
    public LoadedModel Model { get; }
    public RunnerInputSet Inputs { get; }
    public string CheckPlanIdentity { get; }
    public string PlannedIdentity { get; }
    public JsonElement PlannedData { get; }
    internal JsonElement Capture(IEnumerable<RunnerFutureIntake> acceptedIntakes)
    {
        var data = Inputs.Data();
        return RunnerJson.Parse(JsonSerializer.Serialize(new
        {
            context = Request.Data.GetProperty("expectedContext"), parameters = Request.Parameters, seed = Request.Seed,
            generator = Request.Data.GetProperty("generator"), limitsIdentity = Request.Limits.Identity, checkPlanIdentity = CheckPlanIdentity,
            inputSeeds = data.GetProperty("inputSeeds"), events = data.GetProperty("events"), intakes = acceptedIntakes.Select(RunnerInputSet.Intake).ToArray()
        }));
    }
    public RunnerStimulusSession OpenSession(CancellationToken cancellationToken = default) => new(this, cancellationToken);
    public RunnerStimulusSession OpenSession(KernelExecutionSelection executionSelection, CancellationToken cancellationToken = default)
        => new(this, executionSelection ?? throw new ArgumentNullException(nameof(executionSelection)), cancellationToken);
}

/// <summary>Explicit preparation from compiled registered data. No ambient randomness or model-description calls.</summary>
public static class RunnerStimulus
{
    /// <summary>Concrete data admission only; a replay adapter must separately validate its owned original receipt.</summary>
    public static RunnerInputPlan MaterializeCaptured(RunnerRequest request, RunnerRegistry registry, LoadedModel model, RunnerDocument capture, CancellationToken token = default)
    {
        RunnerWire.ValidateRequestAuthority(request.Data, registry);
        var document = RunnerWire.Parse(capture.Json, registry);
        if (document.Schema != "chdl.runner.replay.v1" || !document.Data.GetProperty("inputCaptureComplete").GetBoolean()) throw RunnerJson.Error("IncompleteCapture", "Complete captured stimuli required.");
        var data = document.Data;
        foreach (string field in new[] { "parameters", "seed", "generator" })
            if (RunnerJson.Canonical(data.GetProperty(field)) != RunnerJson.Canonical(request.Data.GetProperty(field))) throw RunnerJson.Error("ReplayMismatch", "Captured request parameters differ.");
        if (RunnerJson.Canonical(data.GetProperty("context")) != RunnerJson.Canonical(request.Data.GetProperty("expectedContext")) ||
            data.GetProperty("limitsIdentity").GetString() != request.Limits.Identity || model.ModelId != data.GetProperty("context").GetProperty("modelId").GetString() ||
            model.ContentHash != data.GetProperty("context").GetProperty("contentHash").GetString() || model.SourceMode != RuntimeSourceMode.CurrentCatalogVerified)
            throw RunnerJson.Error("ReplayMismatch", "Captured model/current-source/limit authority differs.");
        RuntimeValue Value(JsonElement v) => new(new IrType(v.GetProperty("width").GetInt32(), v.GetProperty("signed").GetBoolean(), Enum.Parse<IrDomain>(v.GetProperty("domain").GetString()!, false)), v.GetProperty("bits").GetString()!);
        RuntimeInputEvent Event(JsonElement e) => new(e.GetProperty("id").GetString()!, new(RunnerWire.Time(e.GetProperty("time").GetString()!)), e.GetProperty("target").GetString()!, Value(e.GetProperty("value")));
        var seeds = data.GetProperty("inputSeeds").EnumerateArray().Select(s => new RunnerInputSeed(s.GetProperty("target").GetString()!, Value(s.GetProperty("value"))));
        var events = data.GetProperty("events").EnumerateArray().Select(Event);
        var intakes = data.GetProperty("intakes").EnumerateArray().Select(i => new RunnerFutureIntake(i.GetProperty("after").GetString()!, new(RunnerWire.Time(i.GetProperty("afterTime").GetString()!)), i.GetProperty("events").EnumerateArray().Select(Event)));
        var plan = new RunnerInputPlan(request, model, RunnerInputSet.Normalize(model, request.Limits, seeds, events, intakes, token));
        if (plan.PlannedIdentity != data.GetProperty("inputIdentity").GetString()) throw RunnerJson.Error("InputIdentity", "Captured normalization changed the recorded concrete closure.");
        return plan;
    }
    public static IReadOnlyList<ulong> Lcg64(ulong seed, int cycles)
    {
        if (cycles is < 1 or > 256) throw RunnerJson.Error("Parameters", "Generator cycles must be 1..256.");
        var states = new ulong[cycles];
        for (int i = 0; i < cycles; i++) { seed = unchecked(6364136223846793005UL * seed + 1442695040888963407UL); states[i] = seed; }
        return Array.AsReadOnly(states);
    }

    public static RunnerInputPlan Materialize(RunnerRequest request, RunnerRegistry registry, LoadedModel model, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request); ArgumentNullException.ThrowIfNull(registry); ArgumentNullException.ThrowIfNull(model);
        cancellationToken.ThrowIfCancellationRequested();
        RunnerWire.ValidateRequestAuthority(request.Data, registry);
        if (request.Operation is not ("run" or "start") || request.CaseId is null) throw RunnerJson.Error("Operation", "Stimulus requires an explicit registered run/start request.");
        var metadata = registry.Get(request.CaseId);
        if (model.ModelId != metadata.Context.GetProperty("modelId").GetString() || model.ContentHash != metadata.Context.GetProperty("contentHash").GetString() ||
            model.SourceMode != RuntimeSourceMode.CurrentCatalogVerified)
            throw RunnerJson.Error("StaleContext", "Stimulus requires the current-source-verified registered native model.");
        var spec = registry.GetCaseSpecification(request);
        IrStorage Storage(string symbolic)
        {
            int split = symbolic.LastIndexOf('.');
            if (split < 1) throw RunnerJson.Error("InputOwnership", "Qualified native input target required.");
            var candidates = model.Model.Storage.Where(s => s.Instance == symbolic[..split] && s.Key.EndsWith("." + symbolic[(split + 1)..], StringComparison.Ordinal)).ToArray();
            if (candidates.Length != 1) throw RunnerJson.Error("InputOwnership", "Symbolic input must identify exactly one native storage.");
            return candidates[0];
        }
        static RuntimeValue Typed(JsonElement v) => new(new IrType(v.GetProperty("width").GetInt32(), v.GetProperty("signed").GetBoolean(),
            Enum.Parse<IrDomain>(v.GetProperty("domain").GetString()!, false)), v.GetProperty("bits").GetString()!);
        RuntimeInputEvent Event(JsonElement e) => new(e.GetProperty("id").GetString()!, new RuntimeTime(RunnerWire.Time(e.GetProperty("time").GetString()!)),
            Storage(e.GetProperty("target").GetString()!).Id, Typed(e.GetProperty("value")));
        var seeds = spec.GetProperty("inputSeeds").EnumerateObject().Select(s => new RunnerInputSeed(Storage(s.Name).Id, Typed(s.Value))).ToArray();
        var events = new List<RuntimeInputEvent>();
        if (metadata.Data.GetProperty("variableSeed").GetBoolean())
        {
            int cycles = int.Parse(request.Parameters.GetProperty("cycles").GetString()!, CultureInfo.InvariantCulture);
            var states = Lcg64(ulong.Parse(request.Seed, CultureInfo.InvariantCulture), cycles);
            RuntimeInputEvent E(string id, int time, string name, string bits) => new(id, new RuntimeTime((UInt128)time), Storage("top." + name).Id, new RuntimeValue(IrType.Logic, bits));
            events.Add(E("reset-clock", 0, "Clock", "1")); events.Add(E("reset", 0, "Reset", "1"));
            for (int i = 1; i <= cycles; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                events.Add(E("low-" + i.ToString(CultureInfo.InvariantCulture), 2 * i - 1, "Clock", "0"));
                events.Add(E("enable-" + i.ToString(CultureInfo.InvariantCulture), 2 * i - 1, "Enable", (states[i - 1] >> 63).ToString(CultureInfo.InvariantCulture)));
                if (i == 1) events.Add(E("deassert", 1, "Reset", "0"));
                events.Add(E("high-" + i.ToString(CultureInfo.InvariantCulture), 2 * i, "Clock", "1"));
            }
        }
        else events.AddRange(spec.GetProperty("events").EnumerateArray().Select(Event));
        var intakes = spec.GetProperty("intakeActions").EnumerateArray().Select(i => new RunnerFutureIntake(i.GetProperty("after").GetString()!,
            new RuntimeTime(i.TryGetProperty("afterTime", out var t) ? RunnerWire.Time(t.GetString()!) : 0), i.GetProperty("events").EnumerateArray().Select(Event))).ToArray();
        return new(request, model, RunnerInputSet.Normalize(model, request.Limits, seeds, events, intakes, cancellationToken));
    }
}

/// <summary>Owned submission boundary: capture changes only after native atomic admission succeeds.</summary>
public sealed class RunnerStimulusSession : IDisposable
{
    private readonly RunnerInputPlan plan;
    private readonly RuntimeSession session;
    private readonly List<RunnerFutureIntake> accepted = [];
    private JsonElement captured;
    private string identity;
    private int busy;
    internal RunnerStimulusSession(RunnerInputPlan plan, CancellationToken token)
        : this(plan, null, token) { }
    internal RunnerStimulusSession(RunnerInputPlan plan, KernelExecutionSelection? executionSelection, CancellationToken token)
    {
        this.plan = plan;
        var seeds = new ReadOnlyDictionary<string, RuntimeValue>(plan.Inputs.Seeds.ToDictionary(s => s.TargetId, s => s.Value, StringComparer.Ordinal));
        session = executionSelection is null ? plan.Model.CreateSession(plan.Inputs.Events, seeds, token) : executionSelection.OpenSession(plan.Model, plan.Inputs.Events, seeds, token);
        captured = plan.Capture([]); identity = RunnerWire.InputIdentity(captured);
    }
    public RuntimeSessionState State => session.State;
    public KernelExecutionEvidence? ExecutionEvidence => (session as KernelRuntimeSession)?.ExecutionEvidence;
    public RuntimeTime CurrentTime => session.CurrentTime;
    public int PendingEventCount => session.PendingEventCount;
    public bool InputCaptureComplete => accepted.Count == plan.Inputs.Intakes.Count;
    public JsonElement CapturedData { get { Enter(); try { return captured; } finally { Exit(); } } }
    public string InputIdentity { get { Enter(); try { return identity; } finally { Exit(); } } }
    private void Enter() { if (Interlocked.CompareExchange(ref busy, 1, 0) != 0) throw RunnerJson.Error("InvalidPhase", "Concurrent/reentrant stimulus operations are unsupported."); }
    private void Exit() => Volatile.Write(ref busy, 0);
    private IReadOnlyList<RuntimeObservation> Operate(string operation, CancellationToken token)
    {
        Enter();
        try
        {
            var observations = operation == "Start" ? session.Start(token) : session.Advance(token);
            if (accepted.Count < plan.Inputs.Intakes.Count)
            {
                var intake = plan.Inputs.Intakes[accepted.Count];
                if (intake.AfterTime.CompareTo(session.CurrentTime) < 0 || intake.AfterTime == session.CurrentTime && intake.After == "Start" && operation != "Start")
                    throw RunnerJson.Error("IncompleteCapture", "Declared future intake boundary was missed.");
                if (intake.After == operation && intake.AfterTime == session.CurrentTime)
                {
                    // The native operation has returned Ready; only its owning session can grant intake.
                    session.ScheduleFuture(intake.Events, token);
                    accepted.Add(intake);
                    captured = plan.Capture(accepted); identity = RunnerWire.InputIdentity(captured);
                }
            }
            return observations;
        }
        finally { Exit(); }
    }
    public IReadOnlyList<RuntimeObservation> Start(CancellationToken token = default) => Operate("Start", token);
    public IReadOnlyList<RuntimeObservation> Advance(CancellationToken token = default) => Operate("Advance", token);
    public void Complete()
    {
        Enter();
        try { if (!InputCaptureComplete) throw RunnerJson.Error("IncompleteCapture", "Not every declared future intake was accepted."); session.Complete(); }
        finally { Exit(); }
    }
    public RuntimeSessionResult ReadResult() { Enter(); try { return session.ReadResult(); } finally { Exit(); } }
    public void Dispose() { Enter(); try { session.Dispose(); } finally { Exit(); } }
}
