using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace CSharpHDL.Model
{
    internal static class ResolvedLogicVerifier
    {
        internal static IReadOnlyList<IrFinding> Verify(HardwareModel model, CancellationToken token, IrVerificationLimits limits)
        {
            var findings = new List<IrFinding>(); var metadata = model.ResolutionMetadata;
            void Error(string code, string message, IrElement at = null) => findings.Add(new IrFinding(code, message, at?.Id ?? model.Id, at?.Source ?? model.Instances.FirstOrDefault()?.Source));
            if (metadata == null) { Error("MissingResolutionMetadata", "Exact M31 requires a complete fixed resolution catalog, including an empty one."); return findings; }
            var storage = model.Storage.ToDictionary(s => s.Id, StringComparer.Ordinal);
            var processes = model.Processes.ToDictionary(p => p.Id, StringComparer.Ordinal);
            var nets = new Dictionary<string, ResolvedLogicResolvedNet>(StringComparer.Ordinal);
            var drivers = new Dictionary<string, ResolvedLogicDriver>(StringComparer.Ordinal);
            var memberships = new HashSet<string>(StringComparer.Ordinal);
            bool Electrical(IrType type) => type != null && !type.Signed && type.Width >= 1 && type.Width <= 8 &&
                (type.Domain == IrDomain.Logic4 || type.Domain == IrDomain.Bits4 || ResolvedLogicTypes.IsNewDomain(type.Domain));
            bool Source(IrElement at) => at.Source != null && at.Source.Length > 0;
            foreach (var net in metadata.Nets)
            {
                token.ThrowIfCancellationRequested(); IrStorage cell;
                if (!storage.TryGetValue(net.StorageId, out cell) || cell.Kind != IrStorageKind.Resolved || !nets.TryAddCompat(net.StorageId, net))
                { Error("InvalidResolvedNet", "Each catalog net references exactly one actual Resolved storage cell.", cell); continue; }
                if (!Electrical(cell.Type)) Error("InvalidResolutionType", "Resolved values require an unsigned selected electrical domain and width1..8.", cell);
                if (cell.Initial != null) Error("InvalidResolvedInitial", "Resolved startup derives from its fixed slots, not a caller initial.", cell);
                if (!Source(cell)) Error("InvalidSource", "Resolved declarations retain an actual nonempty source span.", cell);
                var local = new HashSet<string>(StringComparer.Ordinal);
                foreach (var id in net.DriverIds)
                    if (!local.Add(id) || !memberships.Add(id)) Error("InvalidDriverBinding", "A fixed driver occurs exactly once in exactly one net's complete membership.", cell);
            }
            foreach (var driver in metadata.Drivers)
            {
                token.ThrowIfCancellationRequested(); IrStorage cell, target; IrProcess owner;
                if (!storage.TryGetValue(driver.StorageId, out cell) || cell.Kind != IrStorageKind.Driver || !drivers.TryAddCompat(driver.StorageId, driver))
                { Error("InvalidDriverBinding", "Every slot row references exactly one actual Driver cell.", cell); continue; }
                if (!nets.TryGetValue(driver.NetStorageId, out var net) || !storage.TryGetValue(driver.NetStorageId, out target) ||
                    !net.DriverIds.Contains(driver.StorageId, StringComparer.Ordinal) || target.Instance != cell.Instance ||
                    !target.Type.Equals(cell.Type) || target.TypeId != cell.TypeId)
                    Error("InvalidDriverBinding", "Driver target, same-instance exact type and fixed membership must all agree.", cell);
                if (!Electrical(cell.Type)) Error("InvalidResolutionType", "Driver values require an unsigned selected electrical domain and width1..8.", cell);
                if (cell.Initial == null || !ResolvedLogicTypes.IsLiteral(cell.Type, cell.Initial)) Error("InvalidDriverInitial", "Every declared driver requires its explicit exact typed initial contribution.", cell);
                if (!Source(cell)) Error("InvalidSource", "Driver declarations retain an actual nonempty source span.", cell);
                if (!processes.TryGetValue(driver.OwnerProcessId, out owner) || owner.Kind != IrProcessKind.Combinational || owner.Instance != cell.Instance)
                    Error("InvalidDriverOwner", "Driver owner must be its actual same-instance combinational process.", cell);
            }
            foreach (var cell in model.Storage)
            {
                if (cell.Kind == IrStorageKind.Resolved && !nets.ContainsKey(cell.Id)) Error("InvalidResolvedNet", "Resolved storage is missing from the complete catalog.", cell);
                if (cell.Kind == IrStorageKind.Driver && !drivers.ContainsKey(cell.Id)) Error("InvalidDriverBinding", "Driver storage is missing from the complete catalog.", cell);
            }
            foreach (var id in memberships) if (!drivers.ContainsKey(id)) Error("InvalidDriverBinding", "Net membership contains an unknown or uncataloged driver.");
            IEnumerable<IrStatement> Statements(IEnumerable<IrStatement> rows) => rows.SelectMany(s => new[] { s }.Concat(Statements(s.WhenTrue)).Concat(Statements(s.WhenFalse)));
            var writers = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            foreach (var process in model.Processes)
                foreach (var statement in Statements(process.Body).Where(s => s.Kind == IrStatementKind.Drive || s.Kind == IrStatementKind.Next || s.Kind == IrStatementKind.Release))
                {
                    token.ThrowIfCancellationRequested();
                    if (!writers.TryGetValue(statement.Target, out var owners)) writers[statement.Target] = owners = new HashSet<string>(StringComparer.Ordinal);
                    owners.Add(process.Id);
                    if (storage[statement.Target].Kind == IrStorageKind.Driver && (!drivers.TryGetValue(statement.Target, out var driver) || driver.OwnerProcessId != process.Id))
                        Error("InvalidDriverOwner", "Actual slot proposal is not made by its catalog owner.", statement);
                }
            foreach (var driver in drivers.Values)
                if (!writers.TryGetValue(driver.StorageId, out var owners) || owners.Count != 1 || !owners.Contains(driver.OwnerProcessId))
                    Error("InvalidDriverOwner", "Every slot has exactly one actual proposing owner; metadata cannot manufacture a writer.", storage[driver.StorageId]);
            foreach (var net in nets.Values)
                if (writers.ContainsKey(net.StorageId)) Error("InvalidResolvedOwner", "Only the resolver owns a resolved net; processes cannot write it.", storage[net.StorageId]);

            // Driver environments are deliberately closed: every source read is
            // an external input (possibly forwarded from one), an old register
            // Q, or local data assembled from those. Ordinary signals/outputs
            // cannot hide a resolved dependency behind another process/local.
            var incoming = model.Connections.ToDictionary(c => c.To, c => c.From, StringComparer.Ordinal);
            string Canonical(string id)
            { var seen = new HashSet<string>(StringComparer.Ordinal); while (incoming.TryGetValue(id, out var next) && seen.Add(id)) id = next; return id; }
            var ownerIds = new HashSet<string>(drivers.Values.Select(d => d.OwnerProcessId), StringComparer.Ordinal);
            foreach (var expression in model.Expressions.Where(e => ownerIds.Contains(e.Process)))
            {
                token.ThrowIfCancellationRequested();
                if (expression.Op != IrOp.Read && expression.Op != IrOp.Q) continue;
                var target = storage[Canonical(expression.Target)];
                if (expression.Op == IrOp.Q && target.Kind == IrStorageKind.Register) continue;
                if (expression.Op == IrOp.Read && target.Kind == IrStorageKind.Input) continue;
                Error(target.Kind == IrStorageKind.Resolved ? "ResolvedFeedback" : "InvalidDriverDependency",
                    "Driver processes may read only genuine external inputs, old register Q and their own locals; signals/outputs/resolved/driver reads cannot hide feedback.", expression);
            }
            if (findings.Count > 256) return new[] { new IrFinding("ResourceLimit", "Complete M31 resolution findings exceed256; no success prefix is available.", model.Id, model.Instances.FirstOrDefault()?.Source) };
            return findings;
        }

        private static bool TryAddCompat<T>(this Dictionary<string, T> values, string id, T value)
        { if (values.ContainsKey(id)) return false; values.Add(id, value); return true; }
    }
}
