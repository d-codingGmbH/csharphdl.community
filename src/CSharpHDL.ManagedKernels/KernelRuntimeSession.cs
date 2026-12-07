using CSharpHDL.Runtime;

namespace CSharpHDL.ManagedKernels;

/// <summary>Normal native session behavior plus separately scoped engine evidence.</summary>
public sealed class KernelRuntimeSession : RuntimeSession
{
    private readonly RuntimeSession session;
    private readonly KernelExecutionMeter? meter;
    private readonly string compilationOutcome;
    private readonly int compilationCount;
    internal KernelRuntimeSession(RuntimeSession session, ManagedKernelPlan? kernelPlan,
        KernelExecutionMeter? meter, string compilationOutcome, int compilationCount) : base(session.Model)
    {
        this.session = session; KernelPlan = kernelPlan; this.meter = meter;
        this.compilationOutcome = compilationOutcome; this.compilationCount = compilationCount;
    }
    public ManagedKernelPlan? KernelPlan { get; }
    public KernelExecutionEvidence ExecutionEvidence => new(
        KernelPlan is null ? KernelExecutionSelection.InterpreterBackend : KernelExecutionSelection.ManagedKernelBackend,
        Model, KernelPlan, compilationOutcome, compilationCount, meter);
    public override RuntimeSessionState State => session.State;
    public override RuntimeTime CurrentTime => session.CurrentTime;
    public override RuntimePhase? Phase => session.Phase;
    public override RuntimeDiagnostic? Failure => session.Failure;
    public override int PendingEventCount => session.PendingEventCount;
    public override IReadOnlyList<RuntimeObservation> Observations => session.Observations;
    public override IReadOnlyList<RuntimeObservation> Start(CancellationToken cancellationToken = default)
        => session.Start(cancellationToken);
    public override IReadOnlyList<RuntimeObservation> Advance(CancellationToken cancellationToken = default)
        => session.Advance(cancellationToken);
    public override void ScheduleFuture(IEnumerable<RuntimeInputEvent> events, CancellationToken cancellationToken = default)
        => session.ScheduleFuture(events, cancellationToken);
    public override void Complete() => session.Complete();
    public override RuntimeSessionResult ReadResult() => session.ReadResult();
    public override RuntimeValue ReadMemoryWord(string memoryId, int address, CancellationToken cancellationToken = default)
        => session.ReadMemoryWord(memoryId, address, cancellationToken);
    public override void Dispose() => session.Dispose();
}

/// <summary>The existing finite fixed-clock stream with a separately owned compiled backend.</summary>
public sealed class KernelFixedClockStream : IDisposable
{
    private readonly FixedClockStream stream;
    private readonly KernelExecutionMeter? meter;
    private readonly string compilationOutcome;
    private readonly int compilationCount;
    internal KernelFixedClockStream(FixedClockStream stream, ManagedKernelPlan? kernelPlan,
        KernelExecutionMeter? meter, string compilationOutcome, int compilationCount)
    {
        this.stream = stream; KernelPlan = kernelPlan; this.meter = meter;
        this.compilationOutcome = compilationOutcome; this.compilationCount = compilationCount;
    }
    public ManagedKernelPlan? KernelPlan { get; }
    public KernelExecutionEvidence ExecutionEvidence => new(
        KernelPlan is null ? KernelExecutionSelection.InterpreterBackend : KernelExecutionSelection.ManagedKernelBackend,
        Model, KernelPlan, compilationOutcome, compilationCount, meter);
    public string ProfileId => stream.ProfileId;
    public LoadedModel Model => stream.Model;
    public FixedClockStreamOptions Options => stream.Options;
    public RuntimeSessionState State => stream.State;
    public RuntimeTime CurrentTime => stream.CurrentTime;
    public RuntimePhase? Phase => stream.Phase;
    public RuntimeDiagnostic? Failure => stream.Failure;
    public IReadOnlyList<RuntimeObservation> LatestEpisode => stream.LatestEpisode;
    public RuntimeObservation? Latest => stream.Latest;
    public IReadOnlyList<RuntimeObservation> Start(CancellationToken cancellationToken = default)
        => stream.Start(cancellationToken);
    public IReadOnlyList<RuntimeObservation> Step(CancellationToken cancellationToken = default)
        => stream.Step(cancellationToken);
    public void Complete() => stream.Complete();
    public FixedClockStreamResult ReadResult() => stream.ReadResult();
    public RuntimeValue ReadMemoryWord(string memoryId, int address, CancellationToken cancellationToken = default)
        => stream.ReadMemoryWord(memoryId, address, cancellationToken);
    public void Dispose() => stream.Dispose();
}
