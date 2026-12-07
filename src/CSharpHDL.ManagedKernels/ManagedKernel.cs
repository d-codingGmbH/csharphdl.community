using CSharpHDL.Model;
using CSharpHDL.Runtime;

namespace CSharpHDL.ManagedKernels;

/// <summary>Immutable specialized process code. Mutable hardware data exists only in individual waves/sessions.</summary>
public sealed partial class ManagedKernel : IRuntimeWaveEvaluator
{
    private readonly IReadOnlyDictionary<IrProcess, CompiledProcess> compiled;
    internal ManagedKernel(ManagedKernelPlan plan, CompiledProcess[] processes)
    {
        Plan = plan;
        compiled = new System.Collections.ObjectModel.ReadOnlyDictionary<IrProcess, CompiledProcess>(
            processes.ToDictionary(p => p.Bound.Metadata));
    }
    public ManagedKernelPlan Plan { get; }
    public LoadedModel Model => Plan.Model;
    public string Identity => Plan.Identity;
    public string GeneratorIdentity => Plan.GeneratorIdentity;

    RuntimeProposalWave IRuntimeWaveEvaluator.EvaluateWave(LoadedModel plan,
        IReadOnlyDictionary<string, RuntimeValue> snapshot, IEnumerable<IrProcess> selectedProcesses,
        RuntimeWork work, CancellationToken token, long retainedProposalBits)
        => EvaluateWave(plan, snapshot, selectedProcesses, work, token, retainedProposalBits);

    internal RuntimeProposalWave EvaluateWave(LoadedModel plan,
        IReadOnlyDictionary<string, RuntimeValue> snapshot, IEnumerable<IrProcess> selectedProcesses,
        RuntimeWork work, CancellationToken token = default, long retainedProposalBits = 0)
        => EvaluateWaveCore(plan, snapshot, selectedProcesses, work, token, retainedProposalBits, null);

    internal RuntimeProposalWave EvaluateMeasuredWave(LoadedModel plan,
        IReadOnlyDictionary<string, RuntimeValue> snapshot, IEnumerable<IrProcess> selectedProcesses,
        RuntimeWork work, CancellationToken token, long retainedProposalBits, KernelExecutionMeter meter)
        => EvaluateWaveCore(plan, snapshot, selectedProcesses, work, token, retainedProposalBits, meter);

    private RuntimeProposalWave EvaluateWaveCore(LoadedModel plan,
        IReadOnlyDictionary<string, RuntimeValue> snapshot, IEnumerable<IrProcess> selectedProcesses,
        RuntimeWork work, CancellationToken token, long retainedProposalBits, KernelExecutionMeter? meter)
    {
        ValidateBinding(plan);
        meter?.WaveStarted();
        try
        {
            var result = new KernelFrame(this, plan, snapshot, work, token, retainedProposalBits, meter).Run(selectedProcesses);
            meter?.WaveCompleted();
            return result;
        }
        catch (RuntimeException error) when (error.Diagnostic.ModelId is null)
        {
            var d = error.Diagnostic;
            throw new RuntimeException(new RuntimeDiagnostic(d.Failure, d.Message, d.Time, d.Delta, d.Budget,
                d.Processes, d.ChangedSignals, d.Sources, d.Instance, d.Code, d.Findings, plan.ModelId, d.ElementId));
        }
    }

    internal bool TryProcess(IrProcess process, out CompiledProcess value)
        => compiled.TryGetValue(process, out value!);

    internal void ValidateBinding(LoadedModel plan)
    {
        if (ReferenceEquals(plan, Model)) return;
        // FixedClockStream has exactly one trusted clone: same immutable model,
        // bindings and expressions, with only max-observation retention tightened.
        bool same = plan is not null && ReferenceEquals(plan.Model, Model.Model) &&
            ReferenceEquals(plan.Bindings, Model.Bindings) && ReferenceEquals(plan.Expressions, Model.Expressions) &&
            plan.ModelId == Model.ModelId && plan.ContentHash == Model.ContentHash &&
            plan.SourceMode == Model.SourceMode && plan.ClockId == Model.ClockId;
        if (same)
        {
            var a = Model.Limits; var b = plan!.Limits;
            same = b.MaxObservations == Math.Min(a.MaxObservations, FixedClockStreamOptions.MaximumEpisodeObservations) &&
                b.MaxWidth == a.MaxWidth && b.MaxModelElements == a.MaxModelElements && b.MaxDepth == a.MaxDepth &&
                b.MaxCanonicalChars == a.MaxCanonicalChars && b.MaxStoredBits == a.MaxStoredBits &&
                b.MaxEvents == a.MaxEvents && b.MaxTimestamps == a.MaxTimestamps &&
                b.MaxObservationBits == a.MaxObservationBits && b.MaxWork == a.MaxWork &&
                b.DeltaBudget == a.DeltaBudget && b.MaxDiagnostics == a.MaxDiagnostics &&
                b.MaxQueuedBits == a.MaxQueuedBits && b.MaxEventIdChars == a.MaxEventIdChars &&
                b.MaxDiagnosticChars == a.MaxDiagnosticChars;
        }
        if (!same)
            throw KernelDiagnostics.Error(RuntimeFailure.InvalidModel, "KernelPlanMismatch",
                "The kernel belongs to a different loaded model or execution-limit context.", plan ?? Model);
    }
}

internal sealed class CompiledProcess
{
    internal CompiledProcess(BoundProcess bound, Action<KernelFrame> body) { Bound = bound; Body = body; }
    internal BoundProcess Bound { get; }
    internal Action<KernelFrame> Body { get; }
}
