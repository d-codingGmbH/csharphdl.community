using CSharpHDL.Model;

namespace CSharpHDL.Runtime;

public sealed partial class LoadedModel
{
    public RuntimeSession CreateSession(IEnumerable<RuntimeInputEvent>? events = null,
        IReadOnlyDictionary<string, RuntimeValue>? inputSeeds = null, CancellationToken cancellationToken = default)
        => new ReferenceSession(this, events ?? [], inputSeeds, cancellationToken);
}

/// <summary>Synchronous native phases. No worker, callbacks, ambient time or user hardware activation.</summary>
internal sealed partial class ReferenceSession : RuntimeSession
{
    private readonly RuntimeStorage bank;
    private readonly RuntimeEventQueue queue;
    private readonly RuntimeWork work;
    private readonly RuntimeCapture capture;
    private readonly IReadOnlyList<IrProcess> clocked;
    private readonly bool retainLatestEpisode;
    private int busy;
    private int state = (int)RuntimeSessionState.New;
    private RuntimeDiagnostic? failure;
    private sealed record Position(RuntimeTime Time, RuntimePhase? Phase);
    private Position position = new(new RuntimeTime(0), null);
    private Position? lastCommitted;

    internal ReferenceSession(LoadedModel model, IEnumerable<RuntimeInputEvent> events,
        IReadOnlyDictionary<string, RuntimeValue>? seeds, CancellationToken token)
        : this(model, events, seeds, token, null) { }

    internal ReferenceSession(LoadedModel model, IEnumerable<RuntimeInputEvent> events,
        IReadOnlyDictionary<string, RuntimeValue>? seeds, CancellationToken token,
        IRuntimeWaveEvaluator? waveEvaluator, IEnumerable<string>? sustainedSignals = null, string? rollingEventPrefix = null) : base(model)
    {
        retainLatestEpisode=rollingEventPrefix is not null;
        bank = new RuntimeStorage(model, seeds, token, waveEvaluator);
        work = new RuntimeWork(model.Limits, sustainedSignals is not null);
        foreach (var value in bank.Values.Values) work.Charge(value.Type.Width, token);
        bank.ChargeMemoryInitialization(work, token);
        queue = new RuntimeEventQueue(model, events, work, token, rollingEventPrefix);
        capture = sustainedSignals is null ? new RuntimeCapture(model) : new RuntimeCapture(model, sustainedSignals);
        var selected = new List<IrProcess>();
        foreach (var process in model.Model.Processes)
        { work.Charge(1, token); if (process.Kind == IrProcessKind.Clocked) selected.Add(process); }
        clocked = Array.AsReadOnly(selected.OrderBy(p => p.Id, StringComparer.Ordinal).ToArray());
    }
    public override RuntimeSessionState State => (RuntimeSessionState)Volatile.Read(ref state);
    public override RuntimeTime CurrentTime => Volatile.Read(ref position).Time;
    public override RuntimePhase? Phase => Volatile.Read(ref position).Phase;
    public override RuntimeDiagnostic? Failure => Volatile.Read(ref failure);
    internal RuntimeTime? LastCommittedTime => Volatile.Read(ref lastCommitted)?.Time;
    public override int PendingEventCount => queue.Count;
    public override IReadOnlyList<RuntimeObservation> Observations
    {
        get { Enter(); try { return capture.Observations; } finally { Exit(); } }
    }
    private void Enter()
    {
        if (Interlocked.CompareExchange(ref busy, 1, 0) != 0)
            throw Error(RuntimeFailure.InvalidPhase, "Concurrent or reentrant session operations are not allowed.");
    }
    private void Exit() => Volatile.Write(ref busy, 0);
    private RuntimeException Error(RuntimeFailure kind, string text)
        => new(new RuntimeDiagnostic(kind, text, CurrentTime, modelId: Model.ModelId, instance: Model.Model.Root));
    private void Require(RuntimeSessionState expected)
    {
        if (State is RuntimeSessionState.Failed or RuntimeSessionState.Canceled or RuntimeSessionState.Completed or RuntimeSessionState.Disposed)
            throw Error(RuntimeFailure.TerminalSession, "Session is terminal; create a fresh session.");
        if (State != expected) throw Error(RuntimeFailure.InvalidPhase, "Session operation is not legal at this lifecycle boundary.");
    }
    private void At(RuntimePhase phase) => Volatile.Write(ref position, new(queue.CurrentTime, phase));
    private void SetState(RuntimeSessionState value) => Volatile.Write(ref state, (int)value);
    private RuntimeException Terminal(RuntimeException error, RuntimeTime attemptedTime, int startIndex)
    {
        capture.RemoveUnpublishedSuccess(startIndex); capture.MarkIncompleteSince(startIndex); queue.Fail();
        var d = work.Sustained ? error.Diagnostic : Bounded(error.Diagnostic);
        var located = new RuntimeDiagnostic(d.Failure, d.Message, d.Time ?? attemptedTime, d.Delta, d.Budget,
            d.Processes, d.ChangedSignals, d.Sources, d.Instance ?? Model.Model.Root, d.Code, d.Findings, Model.ModelId, d.ElementId, d.Phase ?? Phase, d.BoundaryFailure)
            { SettlingSummary = d.SettlingSummary };
        Volatile.Write(ref failure, located);
        Volatile.Write(ref position, new(queue.CurrentTime, null));
        SetState(d.Failure == RuntimeFailure.Canceled ? RuntimeSessionState.Canceled : RuntimeSessionState.Failed);
        return new RuntimeException(located);
    }
    private RuntimeException Internal(RuntimePhase? phase = null)
        => new(new RuntimeDiagnostic(RuntimeFailure.InternalFailure, "Internal native execution failed.", phase: phase));
    private static RuntimeException AllocationFailed()
        => new(new RuntimeDiagnostic(RuntimeFailure.ResourceLimit, "Native execution could not allocate live state.", code: "AllocationFailed"));
    private RuntimeDiagnostic Bounded(RuntimeDiagnostic diagnostic)
    {
        var l = Model.Limits;
        if (diagnostic.Message.Length <= l.MaxDiagnosticChars && diagnostic.Findings.All(f => f.Message.Length <= l.MaxDiagnosticChars) &&
            diagnostic.Processes.Count <= l.MaxDiagnostics && diagnostic.ChangedSignals.Count <= l.MaxDiagnostics &&
            diagnostic.Sources.Count <= l.MaxDiagnostics && diagnostic.Findings.Count <= l.MaxDiagnostics &&
            (diagnostic.BoundaryFailure is not { } boundary || boundary.StoredBits <= Math.Min(l.MaxStoredBits, l.MaxObservationBits) &&
             (boundary.SharesContext ? boundary.ReceiptRecords <= l.MaxDiagnostics && boundary.Context.Records <= l.MaxModelElements :
                 boundary.Records <= l.MaxDiagnostics) && boundary.DiagnosticTextCharacters <= l.MaxDiagnosticChars)) return diagnostic;
        // Explicit whole-diagnostic resource rejection, never a truncated semantic finding.
        return new RuntimeDiagnostic(RuntimeFailure.ResourceLimit, "", diagnostic.Time, diagnostic.Delta, diagnostic.Budget,
            code: "DiagnosticBudget", modelId: Model.ModelId, phase: diagnostic.Phase ?? Phase);
    }

    public override IReadOnlyList<RuntimeObservation> Start(CancellationToken cancellationToken = default)
    {
        Enter();
        try
        {
            Require(RuntimeSessionState.New); int start = capture.Count; SetState(RuntimeSessionState.Running); At(RuntimePhase.Propagate);
            try
            {
                var startup = Model.RegisterActivations(bank, null, [], work, cancellationToken);
                capture.RegisterActivations = startup;
                if (startup.Count != 0)
                {
                    var active = startup.Select(e => clocked.Single(p => p.Id == e.ProcessId)).ToArray();
                    var wave = bank.PrepareClocked(active, work, cancellationToken, registerActivations: startup);
                    bank.CommitClocked(wave, work, cancellationToken);
                }
                RuntimeSettler.Start(bank, work, capture, cancellationToken);
                queue.MarkStarted(bank, work, cancellationToken);
                var finalPosition = new Position(queue.CurrentTime, RuntimePhase.StartupSettled);
                var result = capture.CompleteSince(start, work, cancellationToken);
                if (work.Sustained) Volatile.Write(ref lastCommitted, finalPosition);
                if (retainLatestEpisode) work.ResetEpisode();
                Volatile.Write(ref position, finalPosition); SetState(RuntimeSessionState.Ready);
                return result;
            }
            catch (RuntimeException error) { throw Terminal(error, new RuntimeTime(0), start); }
            catch (OutOfMemoryException) when (work.Sustained) { throw Terminal(AllocationFailed(), new RuntimeTime(0), start); }
            catch (Exception) { throw Terminal(Internal(), new RuntimeTime(0), start); }
        }
        finally { Exit(); }
    }

    public override IReadOnlyList<RuntimeObservation> Advance(CancellationToken cancellationToken = default)
    {
        Enter();
        try
        {
            Require(RuntimeSessionState.Ready);
            var time = queue.NextTime ?? throw Error(RuntimeFailure.InvalidPhase, "No explicit input timestamp remains.");
            if (retainLatestEpisode) capture.RetireEpisode();
            if (work.Sustained) capture.Clear();
            int start = capture.Count; SetState(RuntimeSessionState.Running);
            RuntimeBank? edgeCheckpoint = null; int checkpointFrames = 0;
            try
            {
                if (work.Sustained) edgeCheckpoint = bank.SaveBank();
                capture.ActiveDomainIds = Array.Empty<string>();
                capture.RegisterActivations = Array.Empty<RuntimeRegisterActivation>();
                At(RuntimePhase.Before); capture.Record(bank, time, 0, RuntimePhase.Before, work, cancellationToken);
                At(RuntimePhase.Stimulus);
                var batch = queue.ApplyNext(bank, work, cancellationToken);
                capture.ActiveDomainIds = batch.ActiveDomainIds;
                capture.RegisterActivations = batch.RegisterActivations;
                At(RuntimePhase.Stimulus); capture.Record(bank, time, 0, RuntimePhase.Stimulus, work, cancellationToken);
                At(RuntimePhase.IntakeSettle);
                var intake = RuntimeSettler.Run(bank, time, 0, RuntimePhase.IntakeSettle, work, capture, cancellationToken);
                int delta = intake.AbsoluteDelta;
                At(RuntimePhase.PreCommit); capture.Record(bank, time, delta, RuntimePhase.PreCommit, work, cancellationToken);
                if (!work.Sustained && (IrProfile.IsM16(Model.Model.Profile) || IrProfile.IsM17(Model.Model.Profile) || Model.UsesDomainEvents))
                { edgeCheckpoint = bank.SaveBank(); checkpointFrames = capture.Count; }
                At(RuntimePhase.Evaluate); capture.Record(bank, time, delta, RuntimePhase.Evaluate, work, cancellationToken);
                var active = Model.ActiveProcesses(batch, clocked, work, cancellationToken);
                if (Model.UsesDomainEvents ? active.Count != 0 : batch.PreviousClock == '0' && batch.CurrentClock == '1')
                {
                    var wave = bank.PrepareClocked(active, work, cancellationToken, new(time, delta, RuntimePhase.Evaluate, capture.NextOrdinal), batch.RegisterActivations);
                    At(RuntimePhase.Commit);
                    bank.CommitClocked(wave, work, cancellationToken);
                }
                At(RuntimePhase.Commit); capture.Record(bank, time, delta, RuntimePhase.Commit, work, cancellationToken);
                At(RuntimePhase.Propagate);
                var propagation = RuntimeSettler.Run(bank, time, delta, RuntimePhase.Propagate, work, capture, cancellationToken);
                At(RuntimePhase.Settled); capture.Record(bank, time, propagation.AbsoluteDelta, RuntimePhase.Settled, work, cancellationToken);
                var finalPosition = new Position(queue.CurrentTime, RuntimePhase.Settled);
                var result = capture.CompleteSince(start, work, cancellationToken);
                queue.CompleteStep(batch);
                bank.ReleaseCheckpoint();
                if (work.Sustained) Volatile.Write(ref lastCommitted, finalPosition);
                if (retainLatestEpisode) work.ResetEpisode();
                Volatile.Write(ref position, finalPosition);
                SetState(RuntimeSessionState.Ready);
                return result;
            }
            catch (RuntimeException error)
            {
                if (edgeCheckpoint is not null) { bank.RestoreBank(edgeCheckpoint); capture.RemoveSince(checkpointFrames); }
                throw Terminal(error, time, start);
            }
            catch (OutOfMemoryException) when (work.Sustained)
            {
                if (edgeCheckpoint is not null) { bank.RestoreBank(edgeCheckpoint); capture.RemoveSince(checkpointFrames); }
                throw Terminal(AllocationFailed(), time, start);
            }
            catch (Exception)
            {
                if (edgeCheckpoint is not null) { bank.RestoreBank(edgeCheckpoint); capture.RemoveSince(checkpointFrames); }
                throw Terminal(Internal(), time, start);
            }
        }
        finally { Exit(); }
    }

    public override void ScheduleFuture(IEnumerable<RuntimeInputEvent> events, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(events);
        Enter();
        try
        {
            Require(RuntimeSessionState.Ready);
            if (work.Sustained && queue.Count != 0)
                throw Error(RuntimeFailure.InvalidPhase, "Advance the pending input timestamp before supplying another.");
            var prior = Volatile.Read(ref position); int start = capture.Count;
            try
            {
                using var permit = queue.OpenIntake(); At(RuntimePhase.Stimulus);
                queue.ScheduleFuture(events, permit, work, cancellationToken);
                Volatile.Write(ref position, prior);
            }
            catch (RuntimeException error)
            {
                var bounded = Bounded(error.Diagnostic);
                if (bounded.Phase is null)
                    bounded = new RuntimeDiagnostic(bounded.Failure, bounded.Message, bounded.Time, bounded.Delta, bounded.Budget,
                        bounded.Processes, bounded.ChangedSignals, bounded.Sources, bounded.Instance, bounded.Code, bounded.Findings,
                        Model.ModelId, bounded.ElementId, RuntimePhase.Stimulus);
                Volatile.Write(ref position, prior);
                if (bounded.Failure is RuntimeFailure.Canceled or RuntimeFailure.ResourceLimit or RuntimeFailure.InternalFailure)
                    throw Terminal(new RuntimeException(bounded), CurrentTime, start);
                throw new RuntimeException(bounded);
            }
            catch (OperationCanceledException error) when (cancellationToken.IsCancellationRequested && error.CancellationToken == cancellationToken)
            { Volatile.Write(ref position, prior); throw Terminal(new RuntimeException(new RuntimeDiagnostic(RuntimeFailure.Canceled, "Host input intake canceled.", phase: RuntimePhase.Stimulus)), CurrentTime, start); }
            catch (OutOfMemoryException) when (work.Sustained)
            { Volatile.Write(ref position, prior); throw Terminal(AllocationFailed(), CurrentTime, start); }
            catch (Exception) { Volatile.Write(ref position, prior); throw Terminal(Internal(RuntimePhase.Stimulus), CurrentTime, start); }
        }
        finally { Exit(); }
    }

    public override void Dispose()
    {
        Enter();
        try
        {
            if (State != RuntimeSessionState.Disposed)
            { liveEpisode = null; queue.Discard(); bank.ReleaseCheckpoint(); bank.ClearBanks(); capture.Clear(); Volatile.Write(ref position, new(CurrentTime, null)); SetState(RuntimeSessionState.Disposed); }
        }
        finally { Exit(); }
    }

    public override void Complete()
    {
        Enter();
        try
        {
            Require(RuntimeSessionState.Ready);
            if (queue.Count != 0) throw Error(RuntimeFailure.InvalidPhase, "Explicit input work remains; session cannot complete.");
            SetState(RuntimeSessionState.Completed);
        }
        finally { Exit(); }
    }

    public override RuntimeValue ReadMemoryWord(string memoryId, int address, CancellationToken cancellationToken = default)
    {
        Enter();
        try { return bank.ReadMemoryWord(memoryId, address, cancellationToken); }
        finally { Exit(); }
    }

    internal RuntimeValue ReadCommitted(string storageId, CancellationToken token)
    {
        Enter();
        try
        {
            RuntimeValues.CheckCancellation(token);
            if (LastCommittedTime is null || State == RuntimeSessionState.Disposed)
                throw Error(RuntimeFailure.InvalidPhase, "The session has no available committed state.");
            return bank.Read(storageId);
        }
        finally { Exit(); }
    }

    public override RuntimeSessionResult ReadResult()
    {
        Enter();
        try { return new RuntimeSessionResult(Model.Identity, State, CurrentTime, Phase, capture.Observations, Failure); }
        finally { Exit(); }
    }
}
