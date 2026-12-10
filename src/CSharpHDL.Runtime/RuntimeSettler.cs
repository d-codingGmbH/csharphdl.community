using CSharpHDL.Model;

namespace CSharpHDL.Runtime;

internal readonly record struct RuntimeSettleResult(int Rounds, int AbsoluteDelta);

internal static class RuntimeSettler
{
    internal static RuntimeSettleResult Start(RuntimeStorage bank, RuntimeWork work, RuntimeCapture capture, CancellationToken token = default)
    {
        var result = Run(bank, new RuntimeTime(0), 0, RuntimePhase.Propagate, work, capture, token);
        capture.Record(bank, new RuntimeTime(0), result.AbsoluteDelta, RuntimePhase.StartupSettled, work, token);
        return result;
    }

    internal static RuntimeSettleResult Run(RuntimeStorage bank, RuntimeTime time, int startDelta, RuntimePhase phase,
        RuntimeWork work, RuntimeCapture capture, CancellationToken token = default)
    {
        var plan = bank.Model; var limits = plan.Limits;
        if (startDelta < 0 || phase is not (RuntimePhase.Propagate or RuntimePhase.IntakeSettle))
            throw new RuntimeException(RuntimeFailure.InvalidPhase, "Settling requires a nonnegative absolute start delta and an owned settling phase.");
        int absolute = startDelta;
        try
        {
            work.Charge(0, token);
            var processes = new List<IrProcess>();
            foreach (var p in plan.Model.Processes)
            {
                work.Charge(1, token);
                if (p.Kind == IrProcessKind.Combinational) processes.Add(p);
            }
            if (processes.Count == 0) return new(0, startDelta);
            if (!work.Sustained && startDelta > int.MaxValue - limits.DeltaBudget)
                throw new RuntimeException(RuntimeFailure.ResourceLimit, "Absolute delta range is exhausted.");
            // Combinational rounds only read memories and publish immutable scalar banks.
            // A repeated scalar state in this one fixed phase has identical future rounds.
            var checkpoint = work.Sustained ? bank.Values : null;
            long period = 1, steps = 0;
            for (int round = 1; ; round++)
            {
                if (round > int.MaxValue - startDelta)
                    throw new RuntimeException(new RuntimeDiagnostic(RuntimeFailure.InvalidTime,
                        "Absolute delta range is exhausted.", code: "DeltaOverflow"));
                absolute = startDelta + round;
                var (changed, _) = bank.CaptureSettleRound(processes, work, capture, time, absolute, phase, token);
                if (changed.Count == 0) return new(round, absolute);
                bool repeats = checkpoint is not null && SameState(checkpoint, bank.Values, token);
                if (repeats || !work.Sustained && round == limits.DeltaBudget)
                {
                    throw NonConvergence(plan, processes, changed, time, absolute, phase,
                        work.Sustained ? null : limits.DeltaBudget, repeats);
                }
                if (checkpoint is not null && ++steps == period)
                {
                    checkpoint = bank.Values;
                    period *= 2;
                    steps = 0;
                }
                if (absolute == int.MaxValue)
                    throw new RuntimeException(new RuntimeDiagnostic(RuntimeFailure.InvalidTime,
                        "Absolute delta range is exhausted.", code: "DeltaOverflow"));
            }
        }
        catch (RuntimeException error)
        {
            var d = error.Diagnostic;
            throw new RuntimeException(new RuntimeDiagnostic(d.Failure, d.Message, time, absolute, d.Budget ?? (work.Sustained ? null : limits.DeltaBudget),
                d.Processes, d.ChangedSignals, d.Sources, d.Instance ?? plan.Model.Root, d.Code, d.Findings,
                plan.ModelId, d.ElementId, d.Phase ?? phase, d.BoundaryFailure) { SettlingSummary = d.SettlingSummary });
        }
    }

    internal static RuntimeException NonConvergence(LoadedModel plan, IReadOnlyList<IrProcess> processes,
        IReadOnlyList<string> changed, RuntimeTime time, int delta, RuntimePhase phase, int? budget, bool repeats = false)
    {
        int limit = Math.Min(plan.Limits.MaxDiagnostics, 256);
        var selected = new SortedSet<IrProcess>(Comparer<IrProcess>.Create((left, right) =>
            StringComparer.Ordinal.Compare(left.Id, right.Id)));
        foreach (var process in processes)
        {
            if (selected.Count == limit && StringComparer.Ordinal.Compare(process.Id, selected.Max!.Id) >= 0)
                continue;
            selected.Add(process);
            if (selected.Count > limit) selected.Remove(selected.Max!);
        }

        // The atomic round returns distinct changed cells in ordinal order.
        var signals = changed.Take(limit).ToArray();
        var sources = selected.Select(p => p.Source)
            .Concat(signals.Select(id => plan.Bindings[id].Storage.Source)).Take(limit).ToArray();
        int sourceCount = checked(processes.Count + changed.Count);
        var summary = new RuntimeSettlingSummary(processes.Count, processes.Count - selected.Count,
            changed.Count, changed.Count - signals.Length, sourceCount, sourceCount - sources.Length);
        string message = repeats ? "Combinational storage repeated without advancing time."
            : "The final permitted combinational round still changed storage.";
        if (summary.OmittedSources > 0)
            message += FormattableString.Invariant($" Processes: {summary.TotalProcesses} ({summary.OmittedProcesses} omitted), changed signals: {summary.TotalChangedSignals} ({summary.OmittedChangedSignals} omitted), source entries: {summary.TotalSources} ({summary.OmittedSources} omitted).");
        if (message.Length > plan.Limits.MaxDiagnosticChars)
            message = message[..plan.Limits.MaxDiagnosticChars];
        return new RuntimeException(new RuntimeDiagnostic(RuntimeFailure.NonConvergence, message, time, delta, budget,
            selected.Select(p => p.Id), signals, sources, instance: plan.Model.Root, modelId: plan.ModelId, phase: phase)
            { SettlingSummary = summary });
    }

    private static bool SameState(Dictionary<string, RuntimeValue> checkpoint, Dictionary<string, RuntimeValue> current, CancellationToken token)
    {
        foreach (var (id, value) in checkpoint)
        {
            RuntimeValues.CheckCancellation(token);
            if (!value.Equals(current[id])) return false;
        }
        return true;
    }
}
