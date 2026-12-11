namespace CSharpHDL.Runtime;

/// <summary>Session-owned bounded data capture, without observer callbacks or reentrant drives.</summary>
internal sealed class RuntimeCapture
{
    private readonly LoadedModel plan;
    private readonly List<RuntimeObservation> observations = [];
    private readonly RuntimeBinding[]? selected;
    private long retainedBits;
    private int firstOrdinal;
    internal RuntimeCapture(LoadedModel plan) => this.plan = plan;
    internal RuntimeCapture(LoadedModel plan, IEnumerable<string> selectedSignals) : this(plan)
    {
        selected = selectedSignals.Distinct(StringComparer.Ordinal).Select(id =>
            plan.Bindings.TryGetValue(id, out var binding) ? binding
                : throw new RuntimeException(RuntimeFailure.InvalidValue, "Unknown selected signal.")).ToArray();
    }
    internal IReadOnlyList<string> ActiveDomainIds { get; set; } = Array.Empty<string>();
    internal IReadOnlyList<RuntimeRegisterActivation> RegisterActivations { get; set; } = Array.Empty<RuntimeRegisterActivation>();
    internal IReadOnlyList<RuntimeObservation> Observations => Array.AsReadOnly(observations.ToArray());
    internal int Count => observations.Count;
    internal int NextOrdinal => checked(firstOrdinal + Count);
    internal RuntimeObservation? Last => observations.Count == 0 ? null : observations[^1];
    internal IReadOnlyList<RuntimeObservation> Since(int index) => Array.AsReadOnly(observations.Skip(index).ToArray());
    internal IReadOnlyList<RuntimeObservation> CompleteSince(int index, RuntimeWork work, CancellationToken token)
    {
        var complete = new List<RuntimeObservation>();
        for (int i = index; i < observations.Count; i++) { work.Charge(1, token); complete.Add(observations[i].WithCompletion(true)); }
        var result = Array.AsReadOnly(complete.ToArray());
        work.Charge(1, token);
        for (int i = 0; i < complete.Count; i++) observations[index + i] = complete[i];
        return result;
    }
    internal void MarkIncompleteSince(int index)
    {
        for (int i = index; i < observations.Count; i++)
            if (observations[i].IsComplete) observations[i] = observations[i].WithCompletion(false);
    }
    internal void Clear() { observations.Clear(); retainedBits = 0; ActiveDomainIds = Array.Empty<string>(); RegisterActivations = Array.Empty<RuntimeRegisterActivation>(); }
    internal void RetireEpisode()
    {
        firstOrdinal=NextOrdinal;
        Clear();
    }
    internal void RemoveSince(int index)
    {
        for (int i = index; i < observations.Count; i++)
        {
            foreach (var sample in observations[i].Samples) retainedBits -= sample.Value.Type.Width;
            retainedBits -= observations[i].BoundaryPayloadBits;
        }
        observations.RemoveRange(index, observations.Count - index);
    }
    internal void RemoveUnpublishedSuccess(int startIndex)
    {
        if (observations.Count <= startIndex || observations[^1].Phase is not (RuntimePhase.Settled or RuntimePhase.StartupSettled)) return;
        retainedBits -= observations[^1].Samples.Sum(s => (long)s.Value.Type.Width) + observations[^1].BoundaryPayloadBits;
        observations.RemoveAt(observations.Count - 1);
    }

    internal RuntimeObservation Record(RuntimeStorage bank, RuntimeTime time, int delta, RuntimePhase phase, RuntimeWork work, CancellationToken token = default)
    {
        try { return RecordCore(bank, time, delta, phase, work, token); }
        catch (RuntimeException error)
        {
            var d = error.Diagnostic;
            throw new RuntimeException(new RuntimeDiagnostic(d.Failure, d.Message, time, delta >= 0 ? delta : null, d.Budget,
                d.Processes, d.ChangedSignals, d.Sources, d.Instance ?? plan.Model.Root, d.Code, d.Findings, plan.ModelId, d.ElementId, d.Phase ?? phase, d.BoundaryFailure));
        }
    }

    internal RuntimeObservation Snapshot(RuntimeStorage bank, RuntimeTime time, int delta, RuntimePhase phase,
        bool complete, RuntimeWork work, CancellationToken token, IReadOnlyList<RuntimeBinding>? selectedBindings = null)
    {
        try
        {
            work.Charge(0, token);
            if (delta < 0 || !Enum.IsDefined(phase)) throw new RuntimeException(RuntimeFailure.InvalidPhase, "Invalid snapshot delta/phase.");
            if (!ReferenceEquals(bank.Model, plan)) throw new RuntimeException(RuntimeFailure.InvalidModel, "Snapshot belongs to another plan.");
            long bits = 0;
            var bindings = (IEnumerable<RuntimeBinding>?)selectedBindings ?? plan.Bindings.Values;
            foreach (var binding in bindings)
            {
                work.Charge(1, token);
                if (binding.Storage.Type.Width > plan.Limits.MaxObservationBits - bits)
                    throw new RuntimeException(RuntimeFailure.ResourceLimit, "Snapshot payload exceeds its bit budget.");
                bits += binding.Storage.Type.Width;
            }
            if (selectedBindings is null) ChargeBoundaries(bank, bits, 0, work, token);
            var samples = new List<RuntimeSample>();
            foreach (var binding in bindings)
            {
                work.Charge(binding.Storage.Type.Width, token);
                samples.Add(new RuntimeSample(binding.Storage, bank.Read(binding.Storage.Id)));
            }
            work.Charge(ActiveDomainIds.Count + RegisterActivations.Count, token);
            var snapshot = new RuntimeObservation(plan.ModelId, plan.ContentHash, time, delta, phase, samples, plan.Limits, plan.Identity, complete, ActiveDomainIds,
                selectedBindings is null ? bank.BoundarySamples.Values : null, Last?.ObservationOrdinal ?? 0, RegisterActivations);
            work.Charge(1, token);
            return snapshot;
        }
        catch (RuntimeException error)
        {
            var d = error.Diagnostic;
            throw new RuntimeException(new RuntimeDiagnostic(d.Failure, d.Message, time, delta >= 0 ? delta : null, d.Budget,
                d.Processes, d.ChangedSignals, d.Sources, d.Instance ?? plan.Model.Root, d.Code, d.Findings, plan.ModelId, d.ElementId, d.Phase ?? phase, d.BoundaryFailure));
        }
    }

    private RuntimeObservation RecordCore(RuntimeStorage bank, RuntimeTime time, int delta, RuntimePhase phase, RuntimeWork work, CancellationToken token)
    {
        work.Charge(0, token);
        if (delta < 0 || !Enum.IsDefined(phase)) throw new RuntimeException(RuntimeFailure.InvalidPhase, "Invalid captured delta/phase.");
        if (!ReferenceEquals(bank.Model, plan)) throw new RuntimeException(RuntimeFailure.InvalidModel, "Capture belongs to another plan.");
        if (!work.Sustained && observations.Count >= plan.Limits.MaxObservations)
            throw new RuntimeException(RuntimeFailure.ResourceLimit, "Observation count budget exhausted.");
        long bits = 0;
        var bindings = (IEnumerable<RuntimeBinding>?)selected ?? plan.Bindings.Values;
        foreach (var binding in bindings)
        {
            work.Charge(1, token);
            if (!work.Sustained && binding.Storage.Type.Width > plan.Limits.MaxObservationBits - retainedBits - bits)
                throw new RuntimeException(RuntimeFailure.ResourceLimit, "Retained observation payload exceeds its bit budget.");
            bits += binding.Storage.Type.Width;
        }
        if (!work.Sustained)
        {
            ChargeBoundaries(bank, bits, retainedBits, work, token);
            bits += bank.BoundaryBits;
        }
        var samples = new List<RuntimeSample>();
        foreach (var binding in bindings)
        {
            work.Charge(binding.Storage.Type.Width, token);
            samples.Add(new RuntimeSample(binding.Storage, bank.Read(binding.Storage.Id)));
        }
        work.Charge(ActiveDomainIds.Count + RegisterActivations.Count, token);
        if (firstOrdinal>int.MaxValue-1-Count)
            throw new RuntimeException(RuntimeFailure.ResourceLimit, "Observation ordinal budget exhausted.");
        var observation = new RuntimeObservation(plan.ModelId, plan.ContentHash, time, delta, phase, samples, plan.Limits, plan.Identity, isComplete: false, activeDomainIds: ActiveDomainIds, boundarySamples: work.Sustained ? null : bank.BoundarySamples.Values, observationOrdinal: NextOrdinal, registerActivations: RegisterActivations);
        work.Charge(1, token);
        if (selected is not { Length: 0 })
        { observations.Add(observation); retainedBits += bits; }
        return observation;
    }

    private void ChargeBoundaries(RuntimeStorage bank, long scalarBits, long retained, RuntimeWork work, CancellationToken token)
    {
        work.Charge(bank.BoundaryRecords + bank.BoundaryBits, token);
        if (bank.BoundaryRecords > plan.Limits.MaxModelElements || bank.BoundaryBits > plan.Limits.MaxObservationBits - retained - scalarBits)
            throw new RuntimeException(RuntimeFailure.ResourceLimit, "Complete boundary receipt/context capture exceeds its record or payload budget.");
    }
}
