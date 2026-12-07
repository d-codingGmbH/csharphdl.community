namespace CSharpHDL.Runtime;

/// <summary>Immutable deliberate stimulus data; target ownership/type is checked against the admitted plan.</summary>
public sealed class RuntimeInputEvent
{
    public RuntimeInputEvent(string id, RuntimeTime time, string targetId, RuntimeValue value)
    {
        ArgumentNullException.ThrowIfNull(id); ArgumentNullException.ThrowIfNull(targetId); ArgumentNullException.ThrowIfNull(value);
        if (id.Length is < 1 or > 4096 || id.Any(char.IsControl)) throw new RuntimeException(RuntimeFailure.InvalidValue, "Event ID must be a bounded nonempty ordinal identity without control characters.");
        for (int i = 0; i < id.Length; i++)
            if (char.IsSurrogate(id[i]) && (!char.IsHighSurrogate(id[i]) || i + 1 >= id.Length || !char.IsLowSurrogate(id[++i])))
                throw new RuntimeException(RuntimeFailure.InvalidValue, "Event ID contains malformed Unicode.");
        if (targetId.Length > 128) throw new RuntimeException(RuntimeFailure.InvalidPhase, "Event target is not a native logical input identity.");
        Id = id; Time = time; TargetId = targetId; Value = value;
    }
    public string Id { get; }
    public RuntimeTime Time { get; }
    public string TargetId { get; }
    public RuntimeValue Value { get; }
}

public sealed class RuntimeEventBatch
{
    internal RuntimeEventBatch(RuntimeTime time, IEnumerable<RuntimeInputEvent> events, char? previousClock, char? currentClock)
        : this(time, events, previousClock, currentClock, new Dictionary<string, char>(), new Dictionary<string, char>(), []) { }
    internal RuntimeEventBatch(RuntimeTime time, IEnumerable<RuntimeInputEvent> events, char? previousClock, char? currentClock,
        IReadOnlyDictionary<string, char> previousClocks, IReadOnlyDictionary<string, char> currentClocks, IReadOnlyList<string> activeDomainIds,
        IReadOnlyList<RuntimeRegisterActivation>? registerActivations = null)
    {
        Time = time; Events = Array.AsReadOnly(events.ToArray()); PreviousClock = previousClock; CurrentClock = currentClock;
        PreviousClocks = new System.Collections.ObjectModel.ReadOnlyDictionary<string, char>(new Dictionary<string, char>(previousClocks, StringComparer.Ordinal));
        CurrentClocks = new System.Collections.ObjectModel.ReadOnlyDictionary<string, char>(new Dictionary<string, char>(currentClocks, StringComparer.Ordinal));
        ActiveDomainIds = Array.AsReadOnly(activeDomainIds.ToArray());
        RegisterActivations = registerActivations ?? Array.Empty<RuntimeRegisterActivation>();
    }
    public RuntimeTime Time { get; }
    public IReadOnlyList<RuntimeInputEvent> Events { get; }
    public char? PreviousClock { get; }
    public char? CurrentClock { get; }
    public IReadOnlyDictionary<string, char> PreviousClocks { get; }
    public IReadOnlyDictionary<string, char> CurrentClocks { get; }
    public IReadOnlyList<string> ActiveDomainIds { get; }
    internal IReadOnlyList<RuntimeRegisterActivation> RegisterActivations { get; }
}

internal sealed class RuntimeStimulusIntake : IDisposable
{
    internal RuntimeStimulusIntake(RuntimeEventQueue owner) => Owner = owner;
    internal RuntimeEventQueue Owner { get; }
    internal bool Closed { get; private set; }
    public void Dispose() { if (!Closed) { Owner.CloseIntake(this); Closed = true; } }
}
