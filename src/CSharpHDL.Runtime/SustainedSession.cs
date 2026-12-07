namespace CSharpHDL.Runtime;

public sealed partial class LoadedModel
{
    /// <summary>Creates a session that admits one input timestamp at a time and retains at most its latest episode.</summary>
    public SustainedSession CreateSustainedSession(IEnumerable<RuntimeInputEvent>? initialTimestamp = null,
        IReadOnlyDictionary<string, RuntimeValue>? inputSeeds = null, IEnumerable<string>? observedSignals = null,
        CancellationToken cancellationToken = default)
        => new(new ReferenceSession(this, initialTimestamp ?? [], inputSeeds, cancellationToken, null, observedSignals ?? []));
}

/// <summary>Native execution with caller-paced complete timestamps and no lifetime event, work or time budget.</summary>
public sealed class SustainedSession : IDisposable
{
    private readonly ReferenceSession session;

    internal SustainedSession(ReferenceSession session) => this.session = session;

    public RuntimeSessionState State => session.State;
    public RuntimeTime? LastCommittedTime => session.LastCommittedTime;
    public RuntimeDiagnostic? Failure => session.Failure;
    public bool HasPendingTimestamp => session.PendingEventCount != 0;

    public IReadOnlyList<RuntimeObservation> Start(CancellationToken cancellationToken = default) =>
        session.Start(cancellationToken);

    /// <summary>Supplies one timestamp beyond the last processed timestamp.</summary>
    public void ScheduleNext(IEnumerable<RuntimeInputEvent> events, CancellationToken cancellationToken = default) =>
        session.ScheduleFuture(events, cancellationToken);

    public IReadOnlyList<RuntimeObservation> Advance(CancellationToken cancellationToken = default) =>
        session.Advance(cancellationToken);

    public RuntimeValue ReadCommitted(string storageId, CancellationToken cancellationToken = default) =>
        session.ReadCommitted(storageId, cancellationToken);

    public void Complete() => session.Complete();
    public void Dispose() => session.Dispose();
}
