using CSharpHDL.Model;

namespace CSharpHDL.Runtime;

public sealed partial class RuntimeStorage
{
    internal (IReadOnlyList<string> Changed, RuntimeObservation Observation) CaptureSettleRound(
        IReadOnlyList<IrProcess> processes, RuntimeWork work, RuntimeCapture capture, RuntimeTime time,
        int delta, RuntimePhase phase, CancellationToken token)
    {
        var original = Volatile.Read(ref bank); int first = capture.Count;
        try
        {
            var changed = SettleRound(processes, work, token, new(time, delta, phase, capture.NextOrdinal));
            return (changed, capture.Record(this, time, delta, phase, work, token));
        }
        catch
        {
            if (IrProfile.IsM31(Model.Model.Profile))
            { Volatile.Write(ref bank, original); capture.RemoveSince(first); }
            throw;
        }
    }

    /// <summary>One shared complete round for whole-timestamp and cursor APIs.
    /// Driver+resolver publication is indivisible; sinks read that complete bank.
    /// A failed/canceled round restores its original immutable bank reference.</summary>
    internal IReadOnlyList<string> SettleRound(IReadOnlyList<IrProcess> processes, RuntimeWork work, CancellationToken token, RuntimeEvaluationStamp? evaluation = null)
    {
        if (!IrProfile.IsM31(Model.Model.Profile))
            return Commit(EvaluateProcesses(processes, work, token, RollbackBits), work, token);
        var original = Volatile.Read(ref bank);
        try
        {
            var catalog = Model.Model.ResolutionMetadata;
            var driverOwners = catalog.Drivers.Select(driver => driver.OwnerProcessId).ToHashSet(StringComparer.Ordinal);
            var drivers = processes.Where(process => driverOwners.Contains(process.Id)).ToArray();
            var sinks = processes.Where(process => !driverOwners.Contains(process.Id)).ToArray();
            work.Charge((long)processes.Count + catalog.ItemCount, token);
            var wave = EvaluateProcesses(drivers, work, token, RollbackBits, evaluation);
            var resolved = new Dictionary<string, RuntimeValue>(StringComparer.Ordinal);
            long proposalBits = RuntimeBoundarySample.Measure(wave.BoundarySamples.Values).Bits;
            foreach (var proposal in wave.Values)
            { work.Charge(1, token); resolved.Add(proposal.Key, proposal.Value); proposalBits += proposal.Value.Type.Width; }
            foreach (var driver in catalog.Drivers)
            {
                work.Charge(1, token);
                if (!wave.Values.ContainsKey(driver.StorageId))
                    throw ResolvedLogicRuntime.Locate(new RuntimeException(new RuntimeDiagnostic(RuntimeFailure.InvalidModel, "A selected driver owner omitted its fixed slot proposal.", code: "IncompleteDriverProposal")), Model, Model.Bindings[driver.StorageId].Storage, [driver.OwnerProcessId]);
            }
            foreach (var net in catalog.Nets.OrderBy(net => net.StorageId, StringComparer.Ordinal))
            {
                var storage = Model.Bindings[net.StorageId].Storage;
                work.Charge((net.DriverIds.Count + 1L) * storage.Type.Width, token);
                if (proposalBits + scalarBankBits + BoundaryBits + RollbackBits + (net.DriverIds.Count + 2L) * storage.Type.Width > Model.Limits.MaxStoredBits)
                    throw new RuntimeException(RuntimeFailure.ResourceLimit, "Prepared M31 driver/net proposals exceed the stored-bit budget.");
                try
                {
                    var value = RuntimeValues.ResolveM31Model(storage.Type, net.DriverIds.Select(id => wave.Values[id]).ToArray(), Model, token);
                    resolved.Add(net.StorageId, value); proposalBits += value.Type.Width;
                }
                catch (RuntimeException error)
                {
                    throw ResolvedLogicRuntime.Locate(error, Model, storage,
                        catalog.Drivers.Where(driver => driver.NetStorageId == net.StorageId).Select(driver => driver.OwnerProcessId),
                        new[] { storage.Source }.Concat(net.DriverIds.Select(id => Model.Bindings[id].Storage.Source)));
                }
            }
            // No cancellation point exists inside Commit's complete bank swap.
            Commit(new RuntimeProposalWave(Model, resolved, wave.ProcessIds, resolverPublication: true, boundarySamples: wave.BoundarySamples.Values), work, token);
            if (sinks.Length != 0)
            {
                long retained = ReferenceEquals(original, rollbackBank) ? 0 : scalarBankBits + original.BoundaryBits;
                var sinkWave = EvaluateProcesses(sinks, work, token, RollbackBits + retained, evaluation);
                Commit(sinkWave, work, token, extraRetainedBits: retained);
            }
            var changed = new List<string>();
            foreach (var value in Values)
            { work.Charge(1, token); if (!original.Values[value.Key].Equals(value.Value)) changed.Add(value.Key); }
            work.Charge(1, token);
            return Array.AsReadOnly(changed.Order(StringComparer.Ordinal).ToArray());
        }
        catch
        {
            // Preserve an enclosing edge checkpoint and its accounting. Only the
            // current round reference is restored; published dictionaries stay immutable.
            Volatile.Write(ref bank, original);
            throw;
        }
    }
}
