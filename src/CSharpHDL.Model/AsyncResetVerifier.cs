using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace CSharpHDL.Model
{
    internal static class AsyncResetVerifier
    {
        internal static IReadOnlyList<IrFinding> Verify(HardwareModel model,
            IReadOnlyDictionary<string, IrProcess> processes, IReadOnlyDictionary<string, IrStorage> storage,
            IReadOnlyDictionary<string, string> owners, IReadOnlyDictionary<string, string> incoming,
            IReadOnlyDictionary<string, IrSourceFile> sources, HashSet<string> clocks,
            CancellationToken token, IrVerificationLimits limits)
        {
            var findings = new List<IrFinding>();
            var root = model.Instances.Single(i => i.Instance == model.Root);
            void Error(string code, string message, IrElement at, IrSource source = null) =>
                findings.Add(new IrFinding(code, message, at.Id, source ?? at.Source));

            var rows = model.AsyncResets?.Processes;
            if (rows == null || rows.Count == 0 || clocks.Count == 0)
            {
                Error("MissingAsyncResetCatalog", "The asynchronous profile requires a nonempty clocked process catalog.", root);
                return findings;
            }
            if (rows.Count > 256 || rows.Sum(r => (long)r.Values.Count + 1) > limits.MaxElements)
            {
                Error("ResourceLimit", "Asynchronous register reset metadata exceeds its bounded process or value inventory.", root);
                return findings;
            }

            var clocked = new HashSet<string>(processes.Values.Where(p => p.Kind == IrProcessKind.Clocked).Select(p => p.Id), StringComparer.Ordinal);
            var domains = new Dictionary<(string Instance, string Domain), string>();
            var resetRoots = new HashSet<string>(StringComparer.Ordinal);
            var coverage = owners.Where(pair => storage[pair.Key].Kind == IrStorageKind.Register)
                .ToLookup(pair => pair.Value, pair => pair.Key, StringComparer.Ordinal);
            var rootCache = new Dictionary<string, string>(StringComparer.Ordinal);
            string Root(string id)
            {
                var path = new HashSet<string>(StringComparer.Ordinal);
                string result = id;
                while (incoming.TryGetValue(result, out var next))
                {
                    token.ThrowIfCancellationRequested();
                    if (rootCache.TryGetValue(result, out var cached)) { result = cached; break; }
                    if (!path.Add(result)) return null;
                    result = next;
                }
                foreach (var item in path) rootCache[item] = result;
                return result;
            }
            bool ValidSource(IrSource source, IrElement at) =>
                source.Declaration == at.Key && sources.TryGetValue(source.Path, out var file) && file.Hash == source.Hash &&
                source.Start >= 0 && source.Length > 0 && (long)source.Start + source.Length <= file.Utf16Length;

            foreach (var row in rows)
            {
                token.ThrowIfCancellationRequested();
                if (!processes.TryGetValue(row.ProcessId, out var process) || !clocked.Remove(row.ProcessId))
                {
                    Error("InvalidAsyncResetOwner", "Catalog rows must name distinct clocked processes.", root);
                    continue;
                }
                var source = ValidSource(row.Source, process) ? row.Source : process.Source;
                if (source != row.Source)
                    Error("InvalidAsyncResetSource", "Process control annotation requires its current bound source span.", process);
                if (row.ClockId != process.Clock || !ValidDomain(row.Domain))
                {
                    Error("InvalidAsyncResetDomain", "The process requires an explicit domain name and its actual clock.", process, source);
                    continue;
                }
                var clockRoot = Root(row.ClockId);
                var key = (process.Instance, row.Domain);
                if (domains.TryGetValue(key, out var previous) && previous != clockRoot)
                    Error("InvalidAsyncResetDomain", "A domain in one instance must name one unique root clock.", process, source);
                else domains[key] = clockRoot;

                if (row.ResetId == null)
                {
                    if (row.ActiveLow || row.Values.Count != 0)
                        Error("InvalidAsyncResetControl", "A reset port is required for polarity or register reset values.", process, source);
                    continue;
                }
                string resetRoot = Root(row.ResetId);
                if (!storage.TryGetValue(row.ResetId, out var local) || local.Instance != process.Instance ||
                    local.Kind != IrStorageKind.Input || !local.Type.Equals(IrType.Logic) ||
                    resetRoot == null || !storage.TryGetValue(resetRoot, out var port) || port.Instance != model.Root ||
                    port.Kind != IrStorageKind.Input || !port.Type.Equals(IrType.Logic) || clocks.Contains(resetRoot))
                    Error("InvalidAsyncResetControl", "Reset must bind a same-instance Logic4 input forwarded from a non-clock root input.", process, source);
                else resetRoots.Add(resetRoot);

                var remaining = new HashSet<string>(coverage[row.ProcessId], StringComparer.Ordinal);
                if (remaining.Count == 0)
                    Error("AsyncResetCoverage", "An asynchronous process must own at least one register.", process, source);
                foreach (var value in row.Values)
                {
                    token.ThrowIfCancellationRequested();
                    if (!remaining.Remove(value.RegisterId))
                    {
                        Error("InvalidAsyncResetOwner", "Reset values name unique actual registers of their clocked owner.", process, source);
                        continue;
                    }
                    var register = storage[value.RegisterId];
                    if (!ValidSource(value.Source, register))
                        Error("InvalidAsyncResetSource", "Reset value requires its current bound register annotation span.", register);
                    if (value.Bits.Length != register.Type.Width || value.Bits.Any(c => c != '0' && c != '1'))
                        Error("InvalidAsyncResetValue", "Reset value must be an exact-width binary pattern.", register, value.Source);
                }
                foreach (var missing in remaining.OrderBy(id => id, StringComparer.Ordinal))
                    Error("AsyncResetCoverage", "Each register of an asynchronous process needs an exact reset value.", storage[missing]);
            }
            if (domains.Count > 64)
                Error("ResourceLimit", "The instance-qualified asynchronous clock domain count exceeds 64.", root);
            foreach (var missing in clocked.OrderBy(id => id, StringComparer.Ordinal))
                Error("InvalidAsyncResetDomain", "Each clocked process must have an explicit clock domain binding.", processes[missing]);
            foreach (var expression in model.Expressions.Where(e => e.Op == IrOp.Read || e.Op == IrOp.Q))
            {
                token.ThrowIfCancellationRequested();
                var id = Root(expression.Target);
                if (clocks.Contains(id) || resetRoots.Contains(id))
                    Error("AsyncResetControlAsData", "Event control inputs cannot be used in ordinary data expressions in this profile.", expression);
            }
            return findings;
        }

        private static bool ValidDomain(string name) =>
            name.Length > 0 && name.Length <= 64 && name.All(c => char.IsLetterOrDigit(c) || c == '_' || c == '-');
    }
}
