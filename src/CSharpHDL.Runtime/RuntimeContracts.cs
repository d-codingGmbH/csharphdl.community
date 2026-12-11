using System.Collections.ObjectModel;
using System.Globalization;
using CSharpHDL.Model;

namespace CSharpHDL.Runtime;

public enum RuntimePhase { Before, Stimulus, IntakeSettle, PreCommit, Evaluate, Commit, Propagate, Settled, StartupSettled }
public enum RuntimeSessionState { New, Ready, Running, Completed, Failed, Canceled, Disposed, Paused }
public enum RuntimeFailure
{
    InvalidModel, InvalidOptions, InvalidValue, TypeMismatch, InvalidTime, InvalidPhase,
    EventCollision, InvalidDeltaBudget, NonConvergence, Canceled, ResourceLimit, InternalFailure, TerminalSession
}

/// <summary>Exact unsigned integer femtoseconds; parsing/unit conversion are explicit, never ambient time.</summary>
public readonly partial record struct RuntimeTime(UInt128 Femtoseconds) : IComparable<RuntimeTime>
{
    public int CompareTo(RuntimeTime other) => Femtoseconds.CompareTo(other.Femtoseconds);
    public override string ToString() => Femtoseconds.ToString(CultureInfo.InvariantCulture);
}

public sealed class RuntimeException : Exception
{
    public RuntimeException(RuntimeFailure failure, string message) : this(new RuntimeDiagnostic(failure, message)) { }
    public RuntimeException(RuntimeDiagnostic diagnostic) : base(diagnostic?.Message ?? throw new ArgumentNullException(nameof(diagnostic))) => Diagnostic = diagnostic;
    public RuntimeDiagnostic Diagnostic { get; }
    public RuntimeFailure Failure => Diagnostic.Failure;
}

/// <summary>Totals and omitted entries in a bounded nonconvergence report.</summary>
public sealed record RuntimeSettlingSummary(
    int TotalProcesses, int OmittedProcesses,
    int TotalChangedSignals, int OmittedChangedSignals,
    int TotalSources, int OmittedSources);

/// <summary>Immutable bounded failure context, distinct from a successful settled observation.</summary>
public sealed class RuntimeDiagnostic
{
    public RuntimeDiagnostic(RuntimeFailure failure, string message, RuntimeTime? time = null,
        int? delta = null, int? budget = null, IEnumerable<string>? processes = null,
        IEnumerable<string>? changedSignals = null, IEnumerable<IrSource>? sources = null,
        string? instance = null, string? code = null, IEnumerable<IrFinding>? findings = null,
        string? modelId = null, string? elementId = null, RuntimePhase? phase = null, RuntimeBoundarySample? boundaryFailure = null)
    {
        if (!Enum.IsDefined(failure)) throw new ArgumentOutOfRangeException(nameof(failure));
        ArgumentNullException.ThrowIfNull(message);
        if (message.Length > 4096 || (instance?.Length ?? 0) > 4096 || (code?.Length ?? 0) > 128 || delta < 0 || budget < 1)
            throw new ArgumentException("Invalid or over-budget diagnostic context.");
        if (modelId is not null && !RuntimeData.IsHash(modelId) || elementId is not null && !RuntimeData.IsHash(elementId))
            throw new ArgumentException("Invalid diagnostic model/element identity.");
        if (phase is { } selectedPhase && !Enum.IsDefined(selectedPhase)) throw new ArgumentException("Invalid diagnostic phase.");
        if (boundaryFailure is not null && boundaryFailure.Result.IsSuccess) throw new ArgumentException("A boundary failure cannot contain a successful conversion.");
        Failure = failure; Message = message; Time = time; Delta = delta; Budget = budget;
        Processes = RuntimeData.Copy(processes ?? [], 256).Order(StringComparer.Ordinal).Distinct(StringComparer.Ordinal).ToList().AsReadOnly();
        ChangedSignals = RuntimeData.Copy(changedSignals ?? [], 256).Order(StringComparer.Ordinal).Distinct(StringComparer.Ordinal).ToList().AsReadOnly();
        if (Processes.Any(s => s.Length > 128) || ChangedSignals.Any(s => s.Length > 128))
            throw new ArgumentException("Diagnostic identities exceed their bound.");
        Sources = RuntimeData.Copy(sources ?? [], 256);
        Findings = RuntimeData.Copy(findings ?? [], 256);
        Instance = instance; Code = code ?? failure.ToString(); ModelId = modelId; ElementId = elementId; Phase = phase;
        BoundaryFailure = boundaryFailure;
    }

    public RuntimeFailure Failure { get; }
    public string Code { get; }
    public string Message { get; }
    public RuntimeTime? Time { get; }
    public int? Delta { get; }
    public int? Budget { get; }
    public IReadOnlyList<string> Processes { get; }
    public IReadOnlyList<string> ChangedSignals { get; }
    public IReadOnlyList<IrSource> Sources { get; }
    public IReadOnlyList<IrFinding> Findings { get; }
    public string? Instance { get; }
    public string? ModelId { get; }
    public string? ElementId { get; }
    public RuntimePhase? Phase { get; }
    public RuntimeBoundarySample? BoundaryFailure { get; }
    public RuntimeSettlingSummary? SettlingSummary { get; internal init; }
}

public sealed class RuntimeSample
{
    internal RuntimeSample(IrStorage storage, RuntimeValue value)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(value);
        if (!storage.Type.Equals(value.Type)) throw new RuntimeException(RuntimeFailure.TypeMismatch, "Observation sample type differs from storage.");
        Storage = storage; Value = value;
    }
    public IrStorage Storage { get; }
    public RuntimeValue Value { get; }
}

public sealed class RuntimeObservation
{
    internal RuntimeObservation(string modelId, string contentHash, RuntimeTime time, int delta,
        RuntimePhase phase, IEnumerable<RuntimeSample> samples, RuntimeLimits limits,
        RuntimeModelIdentity? identity = null, bool isComplete = true, IReadOnlyList<string>? activeDomainIds = null,
        IEnumerable<RuntimeBoundarySample>? boundarySamples = null, int observationOrdinal = 0)
        : this(modelId, contentHash, time, delta, phase, samples, limits, identity, isComplete,
            activeDomainIds, boundarySamples, observationOrdinal, null) { }
    internal RuntimeObservation(string modelId, string contentHash, RuntimeTime time, int delta,
        RuntimePhase phase, IEnumerable<RuntimeSample> samples, RuntimeLimits limits,
        RuntimeModelIdentity? identity, bool isComplete, IReadOnlyList<string>? activeDomainIds,
        IEnumerable<RuntimeBoundarySample>? boundarySamples, int observationOrdinal,
        IReadOnlyList<RuntimeRegisterActivation>? registerActivations)
    {
        if (!RuntimeData.IsHash(modelId) || !RuntimeData.IsHash(contentHash) || delta < 0 || observationOrdinal < 0 || !Enum.IsDefined(phase))
            throw new RuntimeException(RuntimeFailure.InvalidValue, "Invalid observation identity/phase/delta.");
        var copy = RuntimeData.Copy(samples, limits.MaxModelElements);
        long bits = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var sample in copy)
        {
            if (!seen.Add(sample.Storage.Id)) throw new RuntimeException(RuntimeFailure.InvalidValue, "Duplicate observation storage.");
            if (sample.Value.Type.Width > limits.MaxObservationBits - bits)
                throw new RuntimeException(RuntimeFailure.ResourceLimit, "Observation payload exceeds the bit budget.");
            bits += sample.Value.Type.Width;
        }
        ModelId = modelId; ContentHash = contentHash; Time = time; Delta = delta; Phase = phase;
        ObservationOrdinal = observationOrdinal;
        Samples = copy.OrderBy(s => s.Storage.Id, StringComparer.Ordinal).ToList().AsReadOnly();
        Identity = identity ?? new RuntimeModelIdentity(modelId, contentHash, IrProfile.Current, RuntimeSourceMode.FrozenArtifact);
        if (Identity.ModelId != modelId || Identity.ContentHash != contentHash)
            throw new RuntimeException(RuntimeFailure.InvalidModel, "Observation metadata identity differs from its frame.");
        BoundarySamples = Array.AsReadOnly(RuntimeData.Copy(boundarySamples ?? [], Identity.MaxBoundarySamples)
            .OrderBy(sample => sample.ExpressionId, StringComparer.Ordinal).ToArray());
        var boundaryUsage = RuntimeBoundarySample.Measure(BoundarySamples);
        BoundaryPayloadBits = boundaryUsage.Bits;
        if (boundaryUsage.Bits > limits.MaxObservationBits - bits || boundaryUsage.Records > limits.MaxModelElements)
            throw new RuntimeException(RuntimeFailure.ResourceLimit, "Complete observation boundary receipts exceed the selected finite payload/record caps.");
        if (BoundarySamples.Any(sample => !sample.Result.IsSuccess || sample.ModelId != modelId || sample.ContentHash != contentHash || sample.EvaluationObservationOrdinal > observationOrdinal) ||
            BoundarySamples.Select(sample => sample.ExpressionId).Distinct(StringComparer.Ordinal).Count() != BoundarySamples.Count ||
            BoundarySamples.Count != 0 && !IrProfile.IsM31(Identity.Profile))
            throw new RuntimeException(RuntimeFailure.InvalidModel, "Observation boundary samples must be successful evaluations bound to its actual M31 model.");
        ActiveDomainIds = activeDomainIds ?? Array.Empty<string>();
        RegisterActivations = registerActivations ?? Array.Empty<RuntimeRegisterActivation>();
        if (ActiveDomainIds.Count > 64 || ActiveDomainIds.Any(id => !Identity.ClockDomains.Any(domain => domain.Id == id)) ||
            !ActiveDomainIds.SequenceEqual(ActiveDomainIds.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)))
            throw new RuntimeException(RuntimeFailure.InvalidModel, "Observation names an invalid or unordered active domain.");
        IsComplete = isComplete;
    }
    private RuntimeObservation(RuntimeObservation source, bool complete)
    { ModelId = source.ModelId; ContentHash = source.ContentHash; Time = source.Time; Delta = source.Delta; Phase = source.Phase; ObservationOrdinal = source.ObservationOrdinal; Samples = source.Samples; Identity = source.Identity; ActiveDomainIds = source.ActiveDomainIds; BoundarySamples = source.BoundarySamples; BoundaryPayloadBits = source.BoundaryPayloadBits; RegisterActivations = source.RegisterActivations; IsComplete = complete; }
    internal RuntimeObservation WithCompletion(bool complete) => new(this, complete);
    public string ModelId { get; }
    public string ContentHash { get; }
    public RuntimeTime Time { get; }
    public int Delta { get; }
    public RuntimePhase Phase { get; }
    [System.Text.Json.Serialization.JsonIgnore]
    public int ObservationOrdinal { get; }
    public IReadOnlyList<RuntimeSample> Samples { get; }
    public IReadOnlyList<RuntimeBoundarySample> BoundarySamples { get; }
    internal long BoundaryPayloadBits { get; }
    public RuntimeModelIdentity Identity { get; }
    public IReadOnlyList<string> ActiveDomainIds { get; }
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<RuntimeRegisterActivation> RegisterActivations { get; }
    public IReadOnlyList<string> ClockIds => Identity.ClockIds;
    /// <summary>True only when the owning operation finished; false for retained failed-operation data.</summary>
    public bool IsComplete { get; }
}

/// <summary>Immutable plan boundary; only the verified loader in the runtime may construct one.</summary>
public sealed partial class LoadedModel
{
    internal LoadedModel(HardwareModel model, string contentHash, RuntimeLimits limits,
        RuntimeSourceMode sourceMode, IReadOnlyDictionary<string, RuntimeBinding> bindings,
        IReadOnlyDictionary<string, IrExpression> expressions, string? clockId)
    {
        Model = model; ContentHash = contentHash; Limits = limits; SourceMode = sourceMode; Bindings = bindings; Expressions = expressions; ClockId = clockId;
        AsyncResetProcesses = new ReadOnlyDictionary<string, AsyncResetProcess>((model.AsyncResets?.Processes ?? [])
            .ToDictionary(r => r.ProcessId, StringComparer.Ordinal));
        var domains = (model.ClockMetadata?.Domains ?? []).Select(d => new RuntimeClockDomain(d, bindings)).ToList();
        var owners = (model.ClockMetadata?.ProcessDomains ?? []).ToDictionary(p => p.ProcessId, p => p.DomainId, StringComparer.Ordinal);
        foreach (var process in model.Processes.OrderBy(p => p.Id, StringComparer.Ordinal))
        {
            if (!AsyncResetProcesses.TryGetValue(process.Id, out var row)) continue;
            var domain = new RuntimeClockDomain(process, row, bindings[row.ClockId].CanonicalId);
            owners.Add(process.Id, domain.Id);
            domains.Add(domain);
        }
        ClockDomains = Array.AsReadOnly(domains.GroupBy(d => d.Id, StringComparer.Ordinal).Select(g => g.First()).OrderBy(d => d.Id, StringComparer.Ordinal).ToArray());
        ProcessDomains = new ReadOnlyDictionary<string, string>(owners);
        ClockIds = Array.AsReadOnly((UsesDomainEvents ? ClockDomains.Select(d => d.ClockId)
            : clockId is null ? [] : new[] { clockId }).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray());
        clockControls = UsesDomainEvents
            ? ClockIds.Concat(ClockDomains.Select(d => d.ResetRequestId).Where(id => id.Length != 0))
                .Concat(AsyncResetProcesses.Values.Where(r => r.ResetId is not null).Select(r => bindings[r.ResetId!].CanonicalId)).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        Identity = new RuntimeModelIdentity(model.Id, contentHash, model.Profile, sourceMode, model.Processes, model.Sources, model.Instances, ClockDomains,
            model.ResolutionMetadata?.Large == true);
        InitializeMemoryAccounting();
        InitializeBoundaryBindings();
    }
    public HardwareModel Model { get; }
    public string ModelId => Model.Id;
    public string ContentHash { get; }
    public RuntimeLimits Limits { get; }
    public RuntimeSourceMode SourceMode { get; }
    public IReadOnlyDictionary<string, RuntimeBinding> Bindings { get; }
    public IReadOnlyDictionary<string, IrExpression> Expressions { get; }
    public string? ClockId { get; }
    public RuntimeModelIdentity Identity { get; }
}

/// <summary>Explicit isolated native execution; creation requires an admitted LoadedModel.</summary>
public abstract class RuntimeSession : IDisposable
{
    internal RuntimeSession(LoadedModel model) => Model = model ?? throw new ArgumentNullException(nameof(model));
    public LoadedModel Model { get; }
    public abstract RuntimeSessionState State { get; }
    public abstract RuntimeTime CurrentTime { get; }
    public abstract RuntimePhase? Phase { get; }
    public abstract RuntimeDiagnostic? Failure { get; }
    public abstract int PendingEventCount { get; }
    public abstract IReadOnlyList<RuntimeObservation> Observations { get; }
    public abstract IReadOnlyList<RuntimeObservation> Start(CancellationToken cancellationToken = default);
    public abstract IReadOnlyList<RuntimeObservation> Advance(CancellationToken cancellationToken = default);
    /// <summary>Advance to one genuine native observation boundary, without executing beyond it.</summary>
    public virtual RuntimeObservation AdvanceObservation(CancellationToken cancellationToken = default)
        => throw new RuntimeException(RuntimeFailure.InvalidPhase, "This session implementation does not support observation stepping.");
    /// <summary>Read the current native bank without advancing or appending a captured observation.</summary>
    public virtual RuntimeObservation ReadLiveSnapshot(CancellationToken cancellationToken = default)
        => throw new RuntimeException(RuntimeFailure.InvalidPhase, "This session implementation does not expose a live snapshot.");
    /// <summary>Read a concrete subset of the current native bank at its last live observation.</summary>
    public virtual RuntimeObservation ReadLiveSignals(IReadOnlyCollection<string> signalIds, CancellationToken cancellationToken = default)
        => throw new RuntimeException(RuntimeFailure.InvalidPhase, "This session implementation does not support a selected snapshot.");
    public abstract void ScheduleFuture(IEnumerable<RuntimeInputEvent> events, CancellationToken cancellationToken = default);
    public abstract void Complete();
    public abstract RuntimeSessionResult ReadResult();
    public virtual RuntimeValue ReadMemoryWord(string memoryId, int address, CancellationToken cancellationToken = default)
        => throw new RuntimeException(RuntimeFailure.InvalidValue, "This session implementation does not expose native memory inspection.");
    public abstract void Dispose();
}

internal static class RuntimeData
{
    internal static bool IsHash(string text) => text is not null && text.Length == 64 && text.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    internal static ReadOnlyCollection<T> Copy<T>(IEnumerable<T> values, int maxCount)
    {
        ArgumentNullException.ThrowIfNull(values);
        var copy = new List<T>();
        foreach (var value in values)
        {
            if (value is null) throw new ArgumentException("Null collection item.", nameof(values));
            if (copy.Count >= maxCount) throw new RuntimeException(RuntimeFailure.ResourceLimit, "Collection exceeds its declared budget.");
            copy.Add(value);
        }
        return copy.AsReadOnly();
    }
}
