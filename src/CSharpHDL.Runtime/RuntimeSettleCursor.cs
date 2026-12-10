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
            if (selected.Count == 0) { Completed = true; return; }
            if (startDelta > int.MaxValue - bank.Model.Limits.DeltaBudget)
                throw new RuntimeException(RuntimeFailure.ResourceLimit, "Absolute delta range is exhausted.");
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
                throw RuntimeSettler.NonConvergence(bank.Model, processes, changed, time, AbsoluteDelta,
                    phase, bank.Model.Limits.DeltaBudget);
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
            bank.Model.ModelId, d.ElementId, d.Phase ?? phase, d.BoundaryFailure) { SettlingSummary = d.SettlingSummary });
    }
}
