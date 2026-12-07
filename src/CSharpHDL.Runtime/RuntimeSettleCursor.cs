using CSharpHDL.Model;

namespace CSharpHDL.Runtime;

/// <summary>One owned combinational episode, paused only between complete atomic rounds.</summary>
internal sealed class RuntimeSettleCursor
{
    private readonly RuntimeStorage bank;
    private readonly RuntimeWork work;
    private readonly RuntimeCapture capture;
    private readonly RuntimeTime time;
    private readonly RuntimePhase phase;
    private readonly int startDelta;
    private readonly IReadOnlyList<IrProcess> processes;
    private readonly string[] ids;
    private int round;
    internal int AbsoluteDelta { get; private set; }
    internal bool Completed { get; private set; }

    internal RuntimeSettleCursor(RuntimeStorage bank, RuntimeTime time, int startDelta, RuntimePhase phase,
        RuntimeWork work, RuntimeCapture capture, CancellationToken token)
    {
        this.bank = bank; this.time = time; this.startDelta = startDelta; this.phase = phase; this.work = work; this.capture = capture;
        AbsoluteDelta = startDelta;
        try
        {
            if (startDelta < 0 || phase is not (RuntimePhase.IntakeSettle or RuntimePhase.Propagate))
                throw new RuntimeException(RuntimeFailure.InvalidPhase, "Settling requires a nonnegative absolute start delta and an owned settling phase.");
            work.Charge(0, token);
            var selected = new List<IrProcess>();
            foreach (var process in bank.Model.Model.Processes)
            {
                work.Charge(1, token);
                if (process.Kind == IrProcessKind.Combinational) selected.Add(process);
            }
            processes = selected;
            ids = selected.Select(p => p.Id).Order(StringComparer.Ordinal).ToArray();
            if (selected.Count == 0) { Completed = true; return; }
            if (startDelta > int.MaxValue - bank.Model.Limits.DeltaBudget)
                throw new RuntimeException(RuntimeFailure.ResourceLimit, "Absolute delta range is exhausted.");
            var owned = new HashSet<string>(ids, StringComparer.Ordinal); int possible = 0;
            foreach (var binding in bank.Model.Bindings.Values)
            {
                work.Charge(1, token);
                if (binding.OwnerKind == RuntimeOwnerKind.Process && owned.Contains(binding.OwnerId)) possible++;
            }
            if ((long)selected.Count + possible > Math.Min(bank.Model.Limits.MaxDiagnostics, 256))
                throw new RuntimeException(RuntimeFailure.ResourceLimit, "Complete settling diagnostic context exceeds its count budget.");
        }
        catch (RuntimeException error) { throw Locate(error); }
    }

    internal RuntimeObservation Advance(CancellationToken token)
    {
        if (Completed) throw new RuntimeException(RuntimeFailure.InvalidPhase, "This settling episode is complete.");
        try
        {
            AbsoluteDelta = checked(startDelta + ++round);
            var (changed, observation) = bank.CaptureSettleRound(processes, work, capture, time, AbsoluteDelta, phase, token);
            if (changed.Count == 0) Completed = true;
            else if (round == bank.Model.Limits.DeltaBudget)
            {
                var sources = processes.OrderBy(p => p.Id, StringComparer.Ordinal).Select(p => p.Source)
                    .Concat(changed.Select(id => bank.Model.Bindings[id].Storage.Source));
                throw new RuntimeException(new RuntimeDiagnostic(RuntimeFailure.NonConvergence,
                    "The final permitted combinational round still changed storage.", time, AbsoluteDelta, bank.Model.Limits.DeltaBudget,
                    ids, changed, sources, instance: bank.Model.Model.Root, modelId: bank.Model.ModelId));
            }
            return observation;
        }
        catch (RuntimeException error) { throw Locate(error); }
    }

    private RuntimeException Locate(RuntimeException error)
    {
        var d = error.Diagnostic;
        return new(new RuntimeDiagnostic(d.Failure, d.Message, time, AbsoluteDelta, d.Budget ?? bank.Model.Limits.DeltaBudget,
            d.Processes, d.ChangedSignals, d.Sources, d.Instance ?? bank.Model.Model.Root, d.Code, d.Findings,
            bank.Model.ModelId, d.ElementId, d.Phase ?? phase, d.BoundaryFailure));
    }
}
