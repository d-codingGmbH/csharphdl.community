using CSharpHDL.Model;
using CSharpHDL.Runtime;

namespace CSharpHDL.Runner;

public sealed record SustainedClockOptions(RuntimeTime HalfPeriod, RuntimeTime? FirstRising = null);

public sealed record SustainedClockCoverage(string ClockId, string HalfPeriodFs, string FirstRisingFs,
    ulong CommittedTransitions, ulong RisingEdges);

public static partial class SustainedRunner
{
    /// <summary>Drive the canonical binary root clock and merge optional caller-paced input timestamps.</summary>
    public static SustainedRunResult RunFixedClock(LoadedModel model, SustainedClockOptions clock,
        Func<CancellationToken, IEnumerable<IReadOnlyList<RuntimeInputEvent>>>? input = null,
        IReadOnlyDictionary<string, RuntimeValue>? seeds = null, IEnumerable<string>? finalSignals = null,
        RuntimeTime? until = null, TimeSpan? deadline = null, CancellationToken cancellationToken = default,
        SustainedTraceRecorder? recording = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(clock);
        RuntimeTime first = clock.FirstRising ?? clock.HalfPeriod;
        if (clock.HalfPeriod.Femtoseconds == 0 || first.Femtoseconds == 0)
            throw new RuntimeException(RuntimeFailure.InvalidOptions, "Fixed-clock rising time and half period must be positive.");
        if (until == null && deadline == null && !cancellationToken.CanBeCanceled)
            throw new RuntimeException(RuntimeFailure.InvalidOptions, "Supply a horizon, deadline or cancellation for a sustained fixed clock.");
        if (model.ClockId is not string clockId || !model.Bindings.TryGetValue(clockId, out var port) ||
            port.OwnerKind != RuntimeOwnerKind.ExternalInput ||
            port.Storage.Type is not { Width: 1, Domain: IrDomain.Logic4, Signed: false })
            throw new RuntimeException(new RuntimeDiagnostic(RuntimeFailure.InvalidModel,
                "A sustained fixed clock requires a scalar external canonical Logic4 clock.", code: "FixedClockInput"));
        var low = new RuntimeValue(port.Storage.Type, "0", model.Limits);
        var high = new RuntimeValue(port.Storage.Type, "1", model.Limits);
        var initial = new Dictionary<string, RuntimeValue>(seeds ?? new Dictionary<string, RuntimeValue>(), StringComparer.Ordinal);
        if (initial.TryGetValue(clockId, out var seed) && !low.Equals(seed))
            throw new RuntimeException(RuntimeFailure.InvalidOptions, "The generated clock starts at binary zero.");
        initial[clockId] = low;
        var execution = Run(model, token => ClockTimestamps(model, input, clockId, low, high, first, clock.HalfPeriod, until, token),
            initial, finalSignals, until, deadline, cancellationToken, recording);
        ulong transitions = 0;
        if (execution.LastCommittedFs is { } time)
        {
            UInt128 last = RuntimeTime.Parse(time).Femtoseconds;
            if (last >= first.Femtoseconds)
                transitions = checked((ulong)((last - first.Femtoseconds) / clock.HalfPeriod.Femtoseconds + 1));
        }
        return execution with
        {
            Code = execution.Status == "Completed" && until != null ? "RequestedHorizon" : execution.Code,
            Clock = new(clockId, clock.HalfPeriod.ToString(), first.ToString(), transitions, transitions / 2 + transitions % 2)
        };
    }

    private static IEnumerable<IReadOnlyList<RuntimeInputEvent>> ClockTimestamps(LoadedModel model,
        Func<CancellationToken, IEnumerable<IReadOnlyList<RuntimeInputEvent>>>? inputs, string clockId, RuntimeValue low, RuntimeValue high,
        RuntimeTime first, RuntimeTime halfPeriod, RuntimeTime? until, CancellationToken token)
    {
        using var source = (inputs?.Invoke(token) ?? []).GetEnumerator();
        RuntimeTime? previousInput = null;
        bool ReadInput()
        {
            token.ThrowIfCancellationRequested();
            if (!source.MoveNext()) return false;
            if (source.Current is not { Count: > 0 } batch || batch[0] == null)
                throw new RuntimeException(RuntimeFailure.InvalidValue, "An input timestamp must contain at least one write.");
            var time = batch[0].Time;
            if (previousInput.HasValue && time.CompareTo(previousInput.Value) <= 0)
                throw new RuntimeException(RuntimeFailure.InvalidTime, "Supplemental input timestamps must strictly increase.");
            foreach (var write in batch)
            {
                token.ThrowIfCancellationRequested();
                if (write == null || write.Time != time || write.Id == "chdl.fixed-clock" ||
                    model.Bindings.TryGetValue(write.TargetId, out var target) && target.CanonicalId == clockId)
                    throw new RuntimeException(RuntimeFailure.InvalidValue, "A supplemental timestamp cannot drive or replace the generated clock.");
            }
            previousInput = time;
            return true;
        }
        bool haveInput = ReadInput(), rising = true;
        RuntimeTime? tick = first;
        while (haveInput || tick.HasValue)
        {
            token.ThrowIfCancellationRequested();
            if (tick is { } next && until is { } horizon && next.CompareTo(horizon) > 0) tick = null;
            if (haveInput && until is { } end && previousInput!.Value.CompareTo(end) > 0) haveInput = false;
            if (haveInput && (tick == null || previousInput!.Value.CompareTo(tick.Value) < 0))
            {
                yield return source.Current;
                haveInput = ReadInput();
                continue;
            }
            if (tick is not { } edge) yield break;
            var generated = new RuntimeInputEvent("chdl.fixed-clock", edge, clockId, rising ? high : low);
            bool combine = haveInput && previousInput == edge;
            yield return combine ? source.Current.Append(generated).ToArray() : [generated];
            if (combine) haveInput = ReadInput();
            rising = !rising;
            if (halfPeriod.Femtoseconds > UInt128.MaxValue - edge.Femtoseconds)
            {
                if (until.HasValue) tick = null;
                else throw new RuntimeException(new RuntimeDiagnostic(RuntimeFailure.InvalidTime,
                    "The next generated clock transition exceeds UInt128 femtoseconds.", time: edge, code: "ClockTimeOverflow"));
            }
            else tick = edge.Add(halfPeriod);
        }
    }
}
