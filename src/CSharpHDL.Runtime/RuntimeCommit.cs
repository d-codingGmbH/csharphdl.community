using CSharpHDL.Model;

namespace CSharpHDL.Runtime;

public sealed partial class RuntimeStorage
{
    /// <summary>Validate/build the complete next bank before one atomic reference swap.</summary>
    internal IReadOnlyList<string> Commit(RuntimeProposalWave wave, RuntimeWork work, CancellationToken token = default, RuntimeMemoryWave? memory = null, long extraRetainedBits = 0)
    {
        work.Charge(0, token);
        RuntimeException Invalid(string code, string message, IrElement? element = null)
            => new(new RuntimeDiagnostic(RuntimeFailure.InvalidModel, message, code: code, modelId: Model.ModelId,
                elementId: element?.Id, sources: element?.Source is { } source ? [source] : [], instance: element?.Instance));
        if (wave.ModelId != Model.ModelId || wave.ContentHash != Model.ContentHash)
            throw Invalid("WaveIdentityMismatch", "Proposal wave belongs to different admitted content.");
        var owners = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in wave.ProcessIds)
        {
            work.Charge(1, token);
            if (!owners.Add(id)) throw Invalid("InvalidProcess", "Commit contains duplicate process ownership.");
        }
        var processes = new Dictionary<string, IrProcess>(StringComparer.Ordinal);
        foreach (var p in Model.Model.Processes) { work.Charge(1, token); processes.Add(p.Id, p); }
        if (owners.Any(id => !processes.ContainsKey(id))) throw Invalid("InvalidProcess", "Commit names an undeclared process.");
        long bits = 0;
        foreach (var value in Values.Values) { work.Charge(1, token); bits += value.Type.Width; }
        bits += BoundaryBits;
        long live = bits;
        Reserve(Model.MemoryBits); Reserve(Model.MemoryImageBits); Reserve(RollbackBits);
        Reserve(extraRetainedBits);
        void Reserve(long count)
        {
            if (count > Model.Limits.MaxStoredBits - live)
                throw new RuntimeException(RuntimeFailure.ResourceLimit, "Commit's old/new/proposal payload exceeds the bit budget.");
            live += count;
        }
        Reserve(bits);
        foreach (var item in wave.Values)
        {
            work.Charge(1, token);
            if (!Model.Bindings.TryGetValue(item.Key, out var binding) || binding.CanonicalId != item.Key ||
                !(binding.OwnerKind == RuntimeOwnerKind.Process && owners.Contains(binding.OwnerId) &&
                  (binding.Storage.Kind is IrStorageKind.Register or IrStorageKind.Signal or IrStorageKind.Output || IrProfile.IsM31(Model.Model.Profile) && binding.Storage.Kind == IrStorageKind.Driver) ||
                  IrProfile.IsM31(Model.Model.Profile) && wave.ResolverPublication && binding.OwnerKind == RuntimeOwnerKind.Resolver && binding.Storage.Kind == IrStorageKind.Resolved && Model.Model.ResolutionMetadata.Nets.Any(net => net.StorageId == item.Key)))
                throw Invalid("IllegalOwner", "Proposal does not target a selected process's canonical cell.", binding?.Storage);
            if (item.Value is null || !item.Value.Type.Equals(binding.Storage.Type))
                throw new RuntimeException(new RuntimeDiagnostic(RuntimeFailure.TypeMismatch, "Proposal type differs from verified storage.",
                    code: "TypeMismatch", modelId: Model.ModelId, elementId: binding.Storage.Id, sources: [binding.Storage.Source], instance: binding.Storage.Instance));
            Reserve(item.Value.Type.Width);
        }
        foreach (var binding in Model.Bindings.Values)
        {
            work.Charge(1, token);
            if (binding.OwnerKind == RuntimeOwnerKind.Process && owners.Contains(binding.OwnerId) &&
                processes[binding.OwnerId].Kind == IrProcessKind.Combinational &&
                !wave.Values.ContainsKey(binding.CanonicalId))
                throw Invalid("IncompleteAssignment", "Commit lacks a selected combinational owner's output.", binding.Storage);
        }
        IReadOnlyDictionary<string, RuntimeBoundarySample> nextBoundaries = BoundarySamples;
        if (wave.BoundarySamples.Count != 0)
        {
            if (!IrProfile.IsM31(Model.Model.Profile)) throw Invalid("UnsupportedBoundaryProfile", "Legacy waves cannot publish boundary receipts.");
            var merged = new Dictionary<string, RuntimeBoundarySample>(StringComparer.Ordinal);
            foreach (var existing in BoundarySamples) { work.Charge(1, token); merged.Add(existing.Key, existing.Value); }
            HashSet<RuntimeBoundaryContext>? contexts = null;
            foreach (var sample in wave.BoundarySamples.Values)
            {
                bool includeContext = !sample.SharesContext || (contexts ??= []).Add(sample.Context);
                work.Charge(includeContext ? sample.Records : sample.ReceiptRecords, token);
                Reserve(includeContext ? sample.StoredBits : sample.ReceiptBits);
                if (!sample.Result.IsSuccess || sample.Result.Value is null || sample.ModelId != Model.ModelId || sample.ContentHash != Model.ContentHash ||
                    !owners.Contains(sample.ProcessId) || !Model.BoundaryBindings.TryGetValue(sample.ExpressionId, out var boundary) ||
                    boundary.Name != sample.Name || boundary.Mode != sample.Result.Mode || boundary.Xmap != sample.Result.Xmap ||
                    !Model.Expressions.TryGetValue(sample.ExpressionId, out var expression) || expression.Process != sample.ProcessId || expression.Instance != sample.Instance ||
                    !expression.Type.Equals(sample.Result.Value.Type))
                    throw Invalid("BoundaryPublicationIdentity", "Boundary receipt must be a successful evaluation of this selected process's verified source call.");
                merged[sample.ExpressionId] = sample;
            }
            int maxBoundaries = Model.Identity.MaxBoundarySamples;
            if (merged.Count > maxBoundaries) throw new RuntimeException(RuntimeFailure.ResourceLimit, $"Committed boundary receipt count exceeds {maxBoundaries}.");
            nextBoundaries = new System.Collections.ObjectModel.ReadOnlyDictionary<string, RuntimeBoundarySample>(merged);
        }
        if (memory is not null)
        {
            Reserve(memory.ProposalBits);
            foreach (var memoryResult in memory.Results)
            {
                work.Charge(1, token);
                if (!Model.Bindings.TryGetValue(memoryResult.Key, out var binding) || binding.CanonicalId != memoryResult.Key ||
                    binding.OwnerKind != RuntimeOwnerKind.Memory || !memoryResult.Value.Type.Equals(binding.Storage.Type) || wave.Values.ContainsKey(memoryResult.Key))
                    throw Invalid("IllegalMemoryOwner", "Memory proposal must target its dedicated canonical readQ.", binding?.Storage);
            }
            foreach (var write in memory.Writes.Values)
            {
                work.Charge(1, token);
                var declaration = Model.Model.MemoryMetadata.Memories.Single(m => m.Id == write.MemoryId);
                var words = Memories[declaration.Id];
                if (write.Address < 0 || write.Address >= words.Length || !write.Value.Type.Equals(words.WordType))
                    throw Invalid("InvalidMemoryProposal", "Memory write differs from the admitted word/address declaration.", declaration);
                Reserve(words.CopyBits(write.Address));
            }
        }
        var next = new Dictionary<string, RuntimeValue>(StringComparer.Ordinal);
        foreach (var item in Values) { work.Charge(1, token); next.Add(item.Key, item.Value); }
        var changed = new List<string>();
        foreach (var item in wave.Values)
        {
            work.Charge(item.Value.Type.Width, token);
            if (!Values[item.Key].Equals(item.Value)) changed.Add(item.Key);
            next[item.Key] = item.Value;
        }
        var nextMemories = Memories;
        if (memory is not null)
        {
            work.Charge(Memories.Count, token);
            nextMemories = new Dictionary<string, RuntimeMemoryState>(StringComparer.Ordinal);
            foreach (var entry in Memories) { work.Charge(1, token); nextMemories.Add(entry.Key, entry.Value); }
            foreach (var write in memory.Writes.Values)
            {
                nextMemories[write.MemoryId] = Memories[write.MemoryId].Write(write.Address, write.Value, work, token);
            }
            foreach (var entry in memory.Results)
            {
                work.Charge(entry.Value.Type.Width, token);
                if (!Values[entry.Key].Equals(entry.Value)) changed.Add(entry.Key);
                next[entry.Key] = entry.Value;
            }
        }
        var result = Array.AsReadOnly(changed.Order(StringComparer.Ordinal).ToArray());
        work.Charge(1, token);
        // No cancellation/allocation/callback boundary inside publication of the complete bank.
        Publish(next, nextMemories, nextBoundaries);
        return result;
    }
}
