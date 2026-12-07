namespace CSharpHDL.Runtime;

internal sealed class RuntimePreparedInputs
{
    internal RuntimePreparedInputs(Dictionary<string, RuntimeValue> values, char? clock, IReadOnlyDictionary<string, char> clocks) { Values = values; Clock = clock; Clocks = clocks; }
    internal Dictionary<string, RuntimeValue> Values { get; }
    internal char? Clock { get; }
    internal IReadOnlyDictionary<string, char> Clocks { get; }
}

public sealed partial class RuntimeStorage
{
    internal RuntimePreparedInputs PrepareInputs(IReadOnlyList<RuntimeInputEvent> events, RuntimeWork work, CancellationToken token)
    {
        long bankBits = 0, eventBits = 0;
        foreach (var value in Values.Values) { work.Charge(1, token); bankBits += value.Type.Width; }
        bankBits += BoundaryBits;
        var targets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in events)
        {
            work.Charge(1, token);
            if (!Model.Bindings.TryGetValue(item.TargetId, out var binding) || binding.OwnerKind != RuntimeOwnerKind.ExternalInput || !targets.Add(item.TargetId))
                throw new RuntimeException(RuntimeFailure.InvalidPhase, "Input install requires distinct externally owned input targets.");
            if (!binding.Storage.Type.Equals(item.Value.Type)) throw new RuntimeException(RuntimeFailure.TypeMismatch, "Input install differs from the exact declared type.");
            eventBits += item.Value.Type.Width;
        }
        long memoryBits = Model.MemoryBits + Model.MemoryImageBits + RollbackBits;
        if (memoryBits > Model.Limits.MaxStoredBits - bankBits || bankBits > Model.Limits.MaxStoredBits - memoryBits - bankBits ||
            eventBits > Model.Limits.MaxStoredBits - memoryBits - bankBits - bankBits)
            throw new RuntimeException(RuntimeFailure.ResourceLimit, "Input install's old/new/event payload exceeds its bit budget.");
        var next = new Dictionary<string, RuntimeValue>(StringComparer.Ordinal);
        foreach (var item in Values) { work.Charge(1, token); next.Add(item.Key, item.Value); }
        foreach (var item in events) { work.Charge(item.Value.Type.Width, token); next[item.TargetId] = item.Value; }
        Model.ValidateM30Controls(next);
        var clocks = new Dictionary<string, char>(StringComparer.Ordinal);
        if (Model.ClockDomains.Count != 0)
            foreach (var id in Model.ClockIds) { work.Charge(1, token); clocks.Add(id, next[id].Bits[0]); }
        return new(next, Model.ClockId is { } clock ? next[clock].Bits[0] : null, clocks);
    }
    // Only a prepared, completely validated bank is published; there is no user callback/cancellation point here.
    internal void PublishInputs(RuntimePreparedInputs prepared) => Publish(prepared.Values, Memories);
}
