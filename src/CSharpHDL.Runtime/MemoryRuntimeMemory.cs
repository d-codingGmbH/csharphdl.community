using CSharpHDL.Model;

namespace CSharpHDL.Runtime;

// Scalar and memory state always cross a publication boundary through this one reference.
// Word arrays are immutable after construction; a changed memory receives a fresh array.
internal sealed class RuntimeBank
{
    internal RuntimeBank(Dictionary<string, RuntimeValue> values, Dictionary<string, RuntimeValue[]> memories,
        IReadOnlyDictionary<string, RuntimeBoundarySample>? boundaries = null)
    {
        Values = values; Memories = memories;
        Boundaries = boundaries ?? new System.Collections.ObjectModel.ReadOnlyDictionary<string, RuntimeBoundarySample>(new Dictionary<string, RuntimeBoundarySample>(StringComparer.Ordinal));
        BoundaryBits = Boundaries.Values.Sum(sample => sample.StoredBits);
    }
    internal Dictionary<string, RuntimeValue> Values { get; }
    internal Dictionary<string, RuntimeValue[]> Memories { get; }
    internal IReadOnlyDictionary<string, RuntimeBoundarySample> Boundaries { get; }
    internal long BoundaryBits { get; }
}

internal readonly record struct RuntimeClockWave(RuntimeProposalWave Scalar, RuntimeMemoryWave? Memory);
internal sealed record RuntimeMemoryWrite(string MemoryId, int Address, RuntimeValue Value);
internal sealed class RuntimeMemoryWave
{
    internal Dictionary<string, RuntimeValue> Results { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, RuntimeMemoryWrite> Writes { get; } = new(StringComparer.Ordinal);
    internal long ProposalBits { get; set; }
}

public sealed partial class LoadedModel
{
    private long memoryBits, memoryImageBits, memoryInitializationWork;
    internal long MemoryBits => memoryBits;
    internal long MemoryImageBits => memoryImageBits;
    internal long MemoryInitializationWork => memoryInitializationWork;
    internal void InitializeMemoryAccounting()
    {
        if (Model.MemoryMetadata is not { } metadata) return;
        foreach (var memory in metadata.Memories)
        {
            long bits = (long)memory.Depth * Model.Metadata.Types.Single(t => t.Id == memory.WordTypeId).Type.Width;
            memoryBits = checked(memoryBits + bits);
            memoryInitializationWork = checked(memoryInitializationWork + bits + memory.Depth + 1L);
        }
        foreach (var image in metadata.Images) foreach (var word in image.ImageWords) memoryImageBits = checked(memoryImageBits + word.Length);
    }
}

public sealed partial class RuntimeStorage
{
    private RuntimeBank bank = new(new(StringComparer.Ordinal), new(StringComparer.Ordinal));
    private RuntimeBank? rollbackBank;
    private long scalarBankBits;
    internal long RollbackBits => rollbackBank is not null && !ReferenceEquals(rollbackBank, Volatile.Read(ref bank))
        ? scalarBankBits + Model.MemoryBits + rollbackBank.BoundaryBits : 0;
    internal Dictionary<string, RuntimeValue> Values => Volatile.Read(ref bank).Values;
    private Dictionary<string, RuntimeValue[]> Memories => Volatile.Read(ref bank).Memories;
    internal long BoundaryBits => Volatile.Read(ref bank).BoundaryBits;
    internal IReadOnlyDictionary<string, RuntimeBoundarySample> BoundarySamples => Volatile.Read(ref bank).Boundaries;
    internal void Publish(Dictionary<string, RuntimeValue> values, Dictionary<string, RuntimeValue[]> memories,
        IReadOnlyDictionary<string, RuntimeBoundarySample>? boundaries = null)
        => Volatile.Write(ref bank, new RuntimeBank(values, memories, boundaries ?? Volatile.Read(ref bank).Boundaries));
    internal void ClearBanks() => Volatile.Write(ref bank, new RuntimeBank(new(StringComparer.Ordinal), new(StringComparer.Ordinal)));
    internal RuntimeBank SaveBank()
    { var saved = Volatile.Read(ref bank); rollbackBank = saved; return saved; }
    internal void ReleaseCheckpoint() => rollbackBank = null;
    // The saved dictionaries/arrays have never been mutated after publication.
    // Rollback itself has no allocation, callback, cancellation or budget boundary.
    internal void RestoreBank(RuntimeBank saved) { Volatile.Write(ref bank, saved); rollbackBank = null; }
    internal void ChargeMemoryInitialization(RuntimeWork work, CancellationToken token) => work.Charge(Model.MemoryInitializationWork, token);
    /// <summary>Bounded read-only native-state inspection. This does not capture or copy a memory bank.</summary>
    public RuntimeValue ReadMemoryWord(string memoryId, int address, CancellationToken cancellationToken = default)
    {
        RuntimeValues.CheckCancellation(cancellationToken);
        var snapshot = Volatile.Read(ref bank);
        if (memoryId is null || !snapshot.Memories.TryGetValue(memoryId, out var words))
            throw new RuntimeException(RuntimeFailure.InvalidValue, "Unknown memory identity.");
        if (address < 0 || address >= words.Length)
            throw new RuntimeException(RuntimeFailure.InvalidValue, "Memory inspection address is outside its declared depth.");
        return words[address];
    }

    private Dictionary<string, RuntimeValue[]> InitializeMemories(long scalarBits, long used, CancellationToken token)
    {
        var result = new Dictionary<string, RuntimeValue[]>(StringComparer.Ordinal);
        var metadata = Model.Model.MemoryMetadata;
        if (metadata is null) return result;
        long bits = Model.MemoryBits;
        if (scalarBits > Model.Limits.MaxStoredBits - bits || Model.MemoryImageBits > Model.Limits.MaxStoredBits - bits - scalarBits)
            throw new RuntimeException(RuntimeFailure.ResourceLimit, "Memory initialization exceeds the combined scalar/image/bank payload budget.");
        void Charge(long count)
        {
            RuntimeValues.CheckCancellation(token);
            if (count < 0 || count > Model.Limits.MaxWork - used)
                throw new RuntimeException(RuntimeFailure.ResourceLimit, "Memory initialization exceeds its work budget.");
            used += count;
        }
        foreach (var memory in metadata.Memories)
        {
            Charge(memory.Depth + 1L);
            var type = Model.Model.Metadata.Types.Single(t => t.Id == memory.WordTypeId).Type;
            var image = metadata.Images.Single(i => i.Id == memory.ImageId);
            var words = new RuntimeValue[memory.Depth];
            for (int index = 0; index < words.Length; index++)
            {
                Charge(type.Width);
                var text = image.Policy == MemoryImagePolicy.ExplicitWords ? image.ImageWords[index] : new string('X', type.Width);
                words[index] = new RuntimeValue(type, text, Model.Limits, token);
            }
            result.Add(memory.Id, words);
        }
        return result;
    }
    private RuntimeException MemoryError(string code, string message, IrElement row, string? endpoint = null)
    {
        var sources = endpoint is not null && Model.Bindings.TryGetValue(endpoint, out var binding)
            ? new[] { row.Source, binding.Storage.Source } : new[] { row.Source };
        return new RuntimeException(new RuntimeDiagnostic(RuntimeFailure.InvalidValue, message, code: code,
            modelId: Model.ModelId, elementId: row.Id, sources: sources, instance: row.Instance));
    }
    private RuntimeMemoryWave ProposeMemories(RuntimeWork work, CancellationToken token)
    {
        var proposal = new RuntimeMemoryWave();
        var metadata = Model.Model.MemoryMetadata;
        if (metadata is null) return proposal;
        var old = Volatile.Read(ref bank);
        long baseline = Model.MemoryBits + Model.MemoryImageBits + RollbackBits;
        foreach (var value in old.Values.Values) { work.Charge(1, token); baseline += value.Type.Width; }
        RuntimeValue ReadEndpoint(string id) => old.Values[Model.Bindings[id].CanonicalId];
        bool Binary(string id, string code, IrElement row)
        {
            work.Charge(1, token); char state = ReadEndpoint(id).Bits[0];
            if (state is not ('0' or '1')) throw MemoryError(code, "A relevant sampled memory control must be exactly binary.", row, id);
            return state == '1';
        }
        int Address(string id, MemoryDefinition memory, IrElement row)
        {
            var value = ReadEndpoint(id); work.Charge(value.Type.Width, token);
            int address = 0;
            foreach (var state in value.Bits)
            {
                if (state is not ('0' or '1')) throw MemoryError("MemoryAddressUnknown", "Enabled memory address contains X/Z.", row, id);
                address = checked(address * 2 + (state == '1' ? 1 : 0));
            }
            if (address >= memory.Depth) throw MemoryError("MemoryAddressOutOfRange", "Enabled memory address lies outside its declared depth.", row, id);
            return address;
        }
        void Reserve(int width)
        {
            work.Charge(width + 1L, token);
            if (baseline > Model.Limits.MaxStoredBits - proposal.ProposalBits || width > Model.Limits.MaxStoredBits - baseline - proposal.ProposalBits)
                throw new RuntimeException(RuntimeFailure.ResourceLimit, "Memory proposals exceed the combined live payload budget.");
            proposal.ProposalBits += width;
        }
        foreach (var memory in metadata.Memories)
        {
            work.Charge(1, token);
            var read = metadata.ReadPorts.Single(r => r.Id == memory.ReadPortId);
            var qId = Model.Bindings[read.ResultRegisterId].CanonicalId;
            var q = old.Values[qId];
            // Reset is validated before every lower-priority port input.
            if (Binary(read.ResetId, "MemoryResetUnknown", read))
            {
                Reserve(q.Type.Width);
                proposal.Results.Add(qId, new RuntimeValue(q.Type, new string('0', q.Type.Width), Model.Limits, token));
                continue;
            }
            bool re = Binary(read.EnableId, "MemoryEnableUnknown", read);
            var write = memory.WritePortId is null ? null : metadata.WritePorts.Single(w => w.Id == memory.WritePortId);
            bool we = write is not null && Binary(write.EnableId, "MemoryEnableUnknown", write);
            // Both enables are validated before any enabled address is consumed.
            int ra = re ? Address(read.AddressId, memory, read) : 0;
            int wa = we ? Address(write!.AddressId, memory, write) : 0;
            RuntimeValue? data = we ? ReadEndpoint(write!.DataId) : null;
            if (we)
            {
                Reserve(data!.Type.Width);
                proposal.Writes.Add(memory.Id, new RuntimeMemoryWrite(memory.Id, wa, data));
            }
            if (re)
            {
                RuntimeValue result = old.Memories[memory.Id][ra];
                if (we && ra == wa)
                    result = read.CollisionMode switch { MemoryCollisionPolicy.WriteFirst => data!, MemoryCollisionPolicy.NoChange => q, _ => result };
                Reserve(result.Type.Width); proposal.Results.Add(qId, result);
            }
        }
        return proposal;
    }

    // This validates only the declared sampled input domain. Queue state and
    // transfers remain the ordinary source's scalar processes and RAM ports.
    private void ValidateFifoDomains(RuntimeWork work, CancellationToken token)
    {
        var metadata = Model.Model.MemoryMetadata;
        if (metadata is null || metadata.FifoContracts.Count == 0) return;
        var snapshot = Volatile.Read(ref bank);
        foreach (var fifo in metadata.FifoContracts)
        {
            work.Charge(1, token);
            bool Binary(string endpoint)
            {
                work.Charge(1, token);
                char state = snapshot.Values[Model.Bindings[endpoint].CanonicalId].Bits[0];
                if (state is not ('0' or '1'))
                    throw MemoryError("FifoControlUnknown", "A relevant sampled FIFO control or handshake must be exactly binary.", fifo, endpoint);
                return state == '1';
            }
            // A known higher clear masks every lower-priority decision/input.
            if (Binary(fifo.ResetId)) continue;
            if (Binary(fifo.FlushId)) continue;
            if (Binary(fifo.AbortId)) continue;
            var streams = Model.Model.Metadata.Configuration.Streams;
            work.Charge(2L * streams.Count, token);
            var input = streams.Single(s => s.Id == fifo.InputStreamId);
            var output = streams.Single(s => s.Id == fifo.OutputStreamId);
            _ = Binary(input.ValidId);
            _ = Binary(output.ReadyId);
        }
    }

    // Both native session routes use this exact rising-edge boundary.
    internal RuntimeClockWave PrepareClocked(IReadOnlyList<IrProcess> clocked, RuntimeWork work, CancellationToken token,
        RuntimeEvaluationStamp? evaluation = null, IReadOnlyList<RuntimeRegisterActivation>? registerActivations = null)
    {
        ValidateRegisterDomains(work, token);
        ValidateFifoDomains(work, token);
        var memory = Model.Model.MemoryMetadata is null ? null : ProposeMemories(work, token);
        IReadOnlySet<string>? resetOwners = null;
        if (registerActivations is { Count: > 0 })
        {
            work.Charge(registerActivations.Count, token);
            resetOwners = registerActivations.Where(e => e.Reason != RuntimeRegisterEvent.Clock).Select(e => e.ProcessId).ToHashSet(StringComparer.Ordinal);
        }
        var scalar = EvaluateProcesses(clocked, work, token, (memory?.ProposalBits ?? 0) + RollbackBits, evaluation, resetOwners);
        return new RuntimeClockWave(scalar, memory);
    }
    internal void CommitClocked(RuntimeClockWave wave, RuntimeWork work, CancellationToken token)
        => Commit(wave.Scalar, work, token, wave.Memory);
}
