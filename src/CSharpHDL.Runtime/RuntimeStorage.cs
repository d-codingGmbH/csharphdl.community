using System.Collections.ObjectModel;
using CSharpHDL.Model;

namespace CSharpHDL.Runtime;

/// <summary>Isolated initialized value-bank data. Startup/step execution is supplied by later children.</summary>
public sealed partial class RuntimeStorage
{
    internal RuntimeStorage(LoadedModel model, IReadOnlyDictionary<string, RuntimeValue>? inputSeeds, CancellationToken token)
        : this(model, inputSeeds, token, null) { }

    internal RuntimeStorage(LoadedModel model, IReadOnlyDictionary<string, RuntimeValue>? inputSeeds,
        CancellationToken token, IRuntimeWaveEvaluator? waveEvaluator)
    {
        RuntimeValues.CheckCancellation(token);
        Model = model; this.waveEvaluator = waveEvaluator;
        bool m31 = IrProfile.IsM31(model.Model.Profile);
        if (m31 && waveEvaluator is not null)
            throw new RuntimeException(new RuntimeDiagnostic(RuntimeFailure.InvalidModel, "M31 resolution requires the explicitly admitted native interpreter backend.", code: "UnsupportedM31Backend", modelId: model.ModelId));
        if (model.Model.AsyncResets is not null && waveEvaluator is not null)
            throw new RuntimeException(new RuntimeDiagnostic(RuntimeFailure.InvalidModel, "Asynchronous register resets require the native interpreter backend.", code: "UnsupportedAsyncResetBackend", modelId: model.ModelId));
        var seeds = new Dictionary<string, RuntimeValue>(StringComparer.Ordinal);
        if (inputSeeds is not null)
        foreach (var pair in inputSeeds)
        {
            RuntimeValues.CheckCancellation(token);
            if (seeds.Count >= model.Limits.MaxModelElements) throw new RuntimeException(RuntimeFailure.ResourceLimit, "Input seeds exceed their count budget.");
            if (!model.Bindings.TryGetValue(pair.Key, out var binding) || binding.OwnerKind != RuntimeOwnerKind.ExternalInput)
                throw new RuntimeException(RuntimeFailure.InvalidPhase, "Initial input is undeclared or not externally owned.");
            if (pair.Value is null || !pair.Value.Type.Equals(binding.Storage.Type))
                throw new RuntimeException(RuntimeFailure.TypeMismatch, "Initial input type does not match verified storage.");
            seeds.Add(pair.Key, pair.Value);
        }
        var values = new Dictionary<string, RuntimeValue>(StringComparer.Ordinal);
        long work = 0, scalarBits = 0;
        foreach (var binding in model.Bindings.Values)
        {
            RuntimeValues.CheckCancellation(token);
            if (binding.CanonicalId != binding.Storage.Id) continue;
            var item = binding.Storage;
            if (item.Type.Width > model.Limits.MaxWork - work)
                throw new RuntimeException(RuntimeFailure.ResourceLimit, "Storage initialization exceeds its work budget.");
            work += item.Type.Width;
            scalarBits += item.Type.Width;
            if (m31 && item.Kind == IrStorageKind.Resolved) continue;
            if (seeds.TryGetValue(item.Id, out var seed)) { values.Add(item.Id, seed); continue; }
            string? initial = item.Initial;
            if (m31 && initial is null && (item.Type.Domain == IrDomain.Binary2 || item.Kind == IrStorageKind.Driver))
                throw ResolvedLogicRuntime.Locate(RuntimeValues.Invalid(item.Kind == IrStorageKind.Driver ? "MissingDriverInitial" : "UninitializedBinaryValue", "An ordinary Binary2 cell or declared driver requires an exact explicit Initial/Seed before any observation."), model, item);
            initial ??= new string(m31 && item.Type.Domain == IrDomain.StdLogic9 ? 'U' : 'X', item.Type.Width);
            values.Add(item.Id, RuntimeValue.ForProfile(model.Model.Profile, item.Type, initial, model.Limits, token));
        }
        if (m31)
        foreach (var net in model.Model.ResolutionMetadata.Nets.OrderBy(net => net.StorageId, StringComparer.Ordinal))
        {
            var item = model.Bindings[net.StorageId].Storage;
            long resolutionWork = (net.DriverIds.Count + 1L) * item.Type.Width;
            if (resolutionWork > model.Limits.MaxWork - work) throw new RuntimeException(RuntimeFailure.ResourceLimit, "Startup resolution exceeds its work budget.");
            work += resolutionWork;
            try { values.Add(net.StorageId, RuntimeValues.ResolveM31(item.Type, net.DriverIds.Select(id => values[id]).ToArray(), model.Limits, token)); }
            catch (RuntimeException error) { throw ResolvedLogicRuntime.Locate(error, model, item, sources: new[] { item.Source }.Concat(net.DriverIds.Select(id => model.Bindings[id].Storage.Source))); }
        }
        scalarBankBits = scalarBits;
        model.ValidateM30Controls(values);
        var memories = InitializeMemories(scalarBits, work, token);
        Publish(values, memories);
        InitialClock = model.ClockId is { } id ? Values[id].Bits[0] : null;
    }
    private readonly IRuntimeWaveEvaluator? waveEvaluator;
    // The evaluator only creates scalar proposals. This bank and the scheduler
    // retain all storage, memory, commit, rollback and observation authority.
    internal RuntimeProposalWave EvaluateProcesses(IEnumerable<IrProcess> selectedProcesses,
        RuntimeWork work, CancellationToken token, long retainedProposalBits = 0,
        RuntimeEvaluationStamp? evaluation = null, IReadOnlySet<string>? resetOwners = null)
        => waveEvaluator is null
            ? RuntimeInterpreter.EvaluateWave(Model, Values, selectedProcesses, work, token, retainedProposalBits + BoundaryBits, evaluation, resetOwners)
            : waveEvaluator.EvaluateWave(Model, Values, selectedProcesses, work, token, retainedProposalBits);

    public LoadedModel Model { get; }
    public char? InitialClock { get; }
    public RuntimeValue Read(string logicalStorageId)
    {
        if (!Model.Bindings.TryGetValue(logicalStorageId, out var binding))
            throw new RuntimeException(RuntimeFailure.InvalidValue, "Unknown logical storage identity.");
        return Values[binding.CanonicalId];
    }
    public IReadOnlyDictionary<string, RuntimeValue> SnapshotValues(CancellationToken cancellationToken = default)
    {
        RuntimeValues.CheckCancellation(cancellationToken);
        var copy = new Dictionary<string, RuntimeValue>(StringComparer.Ordinal);
        long bits = 0;
        foreach (var binding in Model.Bindings.Values)
        {
            RuntimeValues.CheckCancellation(cancellationToken);
            if (copy.Count >= Model.Limits.MaxWork || binding.Storage.Type.Width > Model.Limits.MaxObservationBits - bits)
                throw new RuntimeException(RuntimeFailure.ResourceLimit, "Value snapshot exceeds its work/payload budget.");
            bits += binding.Storage.Type.Width;
            copy.Add(binding.Storage.Id, Read(binding.Storage.Id));
        }
        return new ReadOnlyDictionary<string, RuntimeValue>(copy);
    }
}

public sealed partial class LoadedModel
{
    public RuntimeStorage CreateStorage(IReadOnlyDictionary<string, RuntimeValue>? inputSeeds = null, CancellationToken cancellationToken = default)
        => new(this, inputSeeds, cancellationToken);
}
