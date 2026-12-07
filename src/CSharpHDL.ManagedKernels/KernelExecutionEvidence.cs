using CSharpHDL.Model;
using CSharpHDL.Runtime;

namespace CSharpHDL.ManagedKernels;

/// <summary>
/// One immutable, coherent snapshot of this run's actual compiled-code use.
/// Invocation/completion counts describe backend calls, not successful hardware goals.
/// </summary>
public sealed class KernelExecutionEvidence
{
    internal KernelExecutionEvidence(string backend, LoadedModel model, ManagedKernelPlan? kernelPlan,
        string compilationOutcome, int compilationCount, KernelExecutionMeter? meter)
    {
        ProfileId = KernelExecutionSelection.CurrentProfileId; Backend = backend;
        ModelId = model.ModelId; ContentHash = model.ContentHash; SourceMode = model.SourceMode;
        KernelIdentity = kernelPlan?.Identity; RecipeIdentity = kernelPlan?.Identity;
        GeneratorIdentity = kernelPlan?.GeneratorIdentity; CompilationOutcome = compilationOutcome;
        CompilationCount = compilationCount; GeneratedProcessCount = kernelPlan?.ProcessCount ?? 0;
        RuntimeMaxObservations = model.Limits.MaxObservations;
        KernelMaxObservations = kernelPlan?.Model.Limits.MaxObservations;
        var counts = meter?.Snapshot() ?? default;
        WaveInvocations = counts.Waves; CompletedWaves = counts.CompletedWaves;
        ProcessInvocations = counts.Processes; CompletedProcesses = counts.CompletedProcesses;
    }
    public string ProfileId { get; }
    public string Backend { get; }
    public string ModelId { get; }
    public string ContentHash { get; }
    public RuntimeSourceMode SourceMode { get; }
    public string? KernelIdentity { get; }
    public string? RecipeIdentity { get; }
    public string? GeneratorIdentity { get; }
    public string CompilationOutcome { get; }
    /// <summary>Explicit ManagedKernelCompiler.Compile invocations for this opening; not a JIT-method count.</summary>
    public int CompilationCount { get; }
    public int GeneratedProcessCount { get; }
    public long WaveInvocations { get; }
    public long CompletedWaves { get; }
    public long ProcessInvocations { get; }
    public long CompletedProcesses { get; }
    public int RuntimeMaxObservations { get; }
    public int? KernelMaxObservations { get; }
}

internal readonly record struct KernelExecutionCounts(long Waves, long CompletedWaves,
    long Processes, long CompletedProcesses);

// One meter belongs to exactly one opened session/stream. It never lives in the
// shared kernel and exposes no callback or mechanism for hardware mutation.
internal sealed class KernelExecutionMeter
{
    private readonly object gate = new();
    private long waves, completedWaves, processes, completedProcesses;
    internal void WaveStarted() { lock (gate) waves++; }
    internal void WaveCompleted() { lock (gate) completedWaves++; }
    internal void ProcessStarted() { lock (gate) processes++; }
    internal void ProcessCompleted() { lock (gate) completedProcesses++; }
    internal KernelExecutionCounts Snapshot()
    { lock (gate) return new(waves, completedWaves, processes, completedProcesses); }
}

internal sealed class MeasuredKernelEvaluator : IRuntimeWaveEvaluator
{
    private readonly ManagedKernel kernel;
    private readonly KernelExecutionMeter meter;
    internal MeasuredKernelEvaluator(ManagedKernel kernel, KernelExecutionMeter meter)
    { this.kernel = kernel; this.meter = meter; }
    public RuntimeProposalWave EvaluateWave(LoadedModel plan, IReadOnlyDictionary<string, RuntimeValue> snapshot,
        IEnumerable<IrProcess> selectedProcesses, RuntimeWork work, CancellationToken token = default,
        long retainedProposalBits = 0)
        => kernel.EvaluateMeasuredWave(plan, snapshot, selectedProcesses, work, token, retainedProposalBits, meter);
}
