using CSharpHDL.Model;

namespace CSharpHDL.Runtime;

public sealed partial class LoadedModel
{
    /// <summary>Creates a live session retaining only the selected observations of the current timestamp.</summary>
    public RuntimeSession CreateSustainedLiveSession(IReadOnlyCollection<string> observedSignals,
        IReadOnlyDictionary<string, RuntimeValue>? inputSeeds = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(observedSignals);
        if (observedSignals.Count == 0) throw new ArgumentException("Select at least one captured signal.", nameof(observedSignals));
        return new ReferenceSession(this, [], inputSeeds, cancellationToken, null, observedSignals);
    }
}

internal sealed partial class ReferenceSession
{
    private enum LiveStage { Before, Stimulus, Intake, PreCommit, Evaluate, Commit, Propagate, Settled }
    private sealed class LiveEpisode(RuntimeTime time, int start)
    {
        internal RuntimeTime Time { get; } = time;
        internal int Start { get; } = start;
        internal LiveStage Stage;
        internal int Delta, CheckpointFrames;
        internal RuntimeEventBatch? Batch;
        internal RuntimeSettleCursor? Settler;
        internal RuntimeBank? Checkpoint;
    }
    private LiveEpisode? liveEpisode;

    public override RuntimeObservation AdvanceObservation(CancellationToken cancellationToken = default)
    {
        Enter();
        try
        {
            if (liveEpisode is null)
            {
                Require(RuntimeSessionState.Ready);
                var time = queue.NextTime ?? throw Error(RuntimeFailure.InvalidPhase, "No explicit input timestamp remains.");
                if (work.Sustained) capture.Clear();
                liveEpisode = new(time, capture.Count);
            }
            else Require(RuntimeSessionState.Paused);
            SetState(RuntimeSessionState.Running);
            try { return AdvanceLive(cancellationToken); }
            catch (RuntimeException error) { throw FailLive(error); }
            catch (OutOfMemoryException) when (work.Sustained) { throw FailLive(AllocationFailed()); }
            catch (Exception) { throw FailLive(Internal()); }
        }
        finally { Exit(); }
    }

    private RuntimeObservation AdvanceLive(CancellationToken token)
    {
        var episode = liveEpisode!;
        RuntimeObservation Record(RuntimePhase phase)
        {
            Volatile.Write(ref position, new(episode.Time, phase));
            return capture.Record(bank, episode.Time, episode.Delta, phase, work, token);
        }
        RuntimeObservation Pause(RuntimeObservation observation)
        { SetState(RuntimeSessionState.Paused); return observation; }
        while (true)
        {
            switch (episode.Stage)
            {
                case LiveStage.Before:
                {
                    if (work.Sustained) episode.Checkpoint = bank.SaveBank();
                    capture.ActiveDomainIds = Array.Empty<string>();
                    capture.RegisterActivations = Array.Empty<RuntimeRegisterActivation>();
                    var observation = Record(RuntimePhase.Before); episode.Stage = LiveStage.Stimulus;
                    return Pause(observation);
                }
                case LiveStage.Stimulus:
                {
                    Volatile.Write(ref position, new(episode.Time, RuntimePhase.Stimulus));
                    episode.Batch = queue.ApplyNext(bank, work, token);
                    capture.ActiveDomainIds = episode.Batch.ActiveDomainIds;
                    capture.RegisterActivations = episode.Batch.RegisterActivations;
                    var observation = Record(RuntimePhase.Stimulus); episode.Stage = LiveStage.Intake;
                    return Pause(observation);
                }
                case LiveStage.Intake:
                case LiveStage.Propagate:
                {
                    bool intake = episode.Stage == LiveStage.Intake;
                    var phase = intake ? RuntimePhase.IntakeSettle : RuntimePhase.Propagate;
                    Volatile.Write(ref position, new(episode.Time, phase));
                    episode.Settler ??= new(bank, episode.Time, episode.Delta, phase, work, capture, token);
                    if (episode.Settler.Completed)
                    {
                        episode.Delta = episode.Settler.AbsoluteDelta; episode.Settler = null;
                        episode.Stage = intake ? LiveStage.PreCommit : LiveStage.Settled;
                        continue;
                    }
                    var observation = episode.Settler.Advance(token); episode.Delta = episode.Settler.AbsoluteDelta;
                    if (episode.Settler.Completed)
                    { episode.Settler = null; episode.Stage = intake ? LiveStage.PreCommit : LiveStage.Settled; }
                    return Pause(observation);
                }
                case LiveStage.PreCommit:
                {
                    var observation = Record(RuntimePhase.PreCommit); episode.Stage = LiveStage.Evaluate;
                    return Pause(observation);
                }
                case LiveStage.Evaluate:
                {
                    Volatile.Write(ref position, new(episode.Time, RuntimePhase.Evaluate));
                    if (!work.Sustained && (IrProfile.IsM16(Model.Model.Profile) || IrProfile.IsM17(Model.Model.Profile) || Model.UsesDomainEvents))
                    { episode.Checkpoint = bank.SaveBank(); episode.CheckpointFrames = capture.Count; }
                    var observation = Record(RuntimePhase.Evaluate); episode.Stage = LiveStage.Commit;
                    return Pause(observation);
                }
                case LiveStage.Commit:
                {
                    var active = Model.ActiveProcesses(episode.Batch!, clocked, work, token);
                    if (Model.UsesDomainEvents ? active.Count != 0 : episode.Batch!.PreviousClock == '0' && episode.Batch.CurrentClock == '1')
                    {
                        // Proposal evaluation belongs to Evaluate; only the complete publication is Commit.
                        // Keep legacy failure-phase attribution while yielding no point inside either operation.
                        Volatile.Write(ref position, new(episode.Time, RuntimePhase.Evaluate));
                        var wave = bank.PrepareClocked(active, work, token, new(episode.Time, episode.Delta, RuntimePhase.Evaluate, capture.Count), episode.Batch!.RegisterActivations);
                        Volatile.Write(ref position, new(episode.Time, RuntimePhase.Commit));
                        bank.CommitClocked(wave, work, token);
                    }
                    var observation = Record(RuntimePhase.Commit); episode.Stage = LiveStage.Propagate;
                    return Pause(observation);
                }
                case LiveStage.Settled:
                {
                    _ = Record(RuntimePhase.Settled);
                    var complete = capture.CompleteSince(episode.Start, work, token);
                    queue.CompleteStep(episode.Batch!); bank.ReleaseCheckpoint(); liveEpisode = null;
                    if (work.Sustained) Volatile.Write(ref lastCommitted, new(episode.Time, RuntimePhase.Settled));
                    SetState(RuntimeSessionState.Ready); return complete[^1];
                }
                default: throw Error(RuntimeFailure.InternalFailure, "Unknown live execution boundary.");
            }
        }
    }

    private RuntimeException FailLive(RuntimeException error)
    {
        var episode = liveEpisode!;
        if (episode.Checkpoint is not null)
        { bank.RestoreBank(episode.Checkpoint); capture.RemoveSince(episode.CheckpointFrames); }
        liveEpisode = null;
        return Terminal(error, episode.Time, episode.Start);
    }

    public override RuntimeObservation ReadLiveSnapshot(CancellationToken cancellationToken = default)
        => ReadLiveSelection(null, cancellationToken);

    public override RuntimeObservation ReadLiveSignals(IReadOnlyCollection<string> signalIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(signalIds);
        var bindings = signalIds.Select(id => Model.Bindings.TryGetValue(id, out var binding) ? binding :
            throw Error(RuntimeFailure.InvalidValue, "Unknown live signal.")).ToArray();
        return ReadLiveSelection(bindings, cancellationToken);
    }

    private RuntimeObservation ReadLiveSelection(IReadOnlyList<RuntimeBinding>? selected, CancellationToken cancellationToken)
    {
        Enter();
        try
        {
            if (State != RuntimeSessionState.Paused) Require(RuntimeSessionState.Ready);
            var last = capture.Last ?? throw Error(RuntimeFailure.InvalidPhase, "No native observation boundary exists.");
            try { return capture.Snapshot(bank, last.Time, last.Delta, last.Phase, State == RuntimeSessionState.Ready, work, cancellationToken, selected); }
            catch (RuntimeException error)
            { throw liveEpisode is not null ? FailLive(error) : Terminal(error, CurrentTime, capture.Count); }
            catch (Exception)
            { throw liveEpisode is not null ? FailLive(Internal()) : Terminal(Internal(), CurrentTime, capture.Count); }
        }
        finally { Exit(); }
    }
}
