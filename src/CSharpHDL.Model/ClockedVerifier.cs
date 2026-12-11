using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace CSharpHDL.Model
{
    internal static class ClockedVerifier
    {
        internal static IReadOnlyList<IrFinding> Verify(HardwareModel model, CancellationToken token, IrVerificationLimits limits)
            => VerifyCore(model, token, limits, false);
        internal static IReadOnlyList<IrFinding> VerifyM31(HardwareModel model, CancellationToken token, IrVerificationLimits limits)
            => VerifyCore(model, token, limits, true);
        private static IReadOnlyList<IrFinding> VerifyCore(HardwareModel model, CancellationToken token, IrVerificationLimits limits, bool allowCombinational)
        {
            var findings = new List<IrFinding>(); var metadata = model.ClockMetadata;
            void Error(string code, string message, IrElement at = null) => findings.Add(new IrFinding(code, message, at?.Id ?? model.Id, at?.Source ?? model.Instances.FirstOrDefault()?.Source));
            if (metadata == null) { Error("MissingClockDomains", "M30 requires explicit domain and process ownership catalogs."); return findings; }
            bool emptyCombinational = allowCombinational && !model.Processes.Any(p => p.Kind == IrProcessKind.Clocked) && metadata.Domains.Count == 0 && metadata.ProcessDomains.Count == 0;
            int instanceCap = allowCombinational ? MultiClockMetadata.MaximumResolvedInstances : 64;
            int domainCap = allowCombinational ? MultiClockMetadata.MaximumResolvedDomains : 64;
            int bindingCap = allowCombinational ? MultiClockMetadata.MaximumResolvedProcessBindings : 256;
            if (!allowCombinational && (model.Instances.Count > instanceCap || metadata.Domains.Count > domainCap ||
                metadata.ProcessDomains.Count > bindingCap || metadata.Domains.Count == 0))
            { Error("ResourceLimit", "M30 domain/instance/process inventory exceeds its finite bounds."); return findings; }
            if (model.Instances.Count > instanceCap || metadata.Domains.Count > domainCap || metadata.ProcessDomains.Count > bindingCap)
            {
                Error("ResourceLimit", FormattableString.Invariant(
                    $"Clock inventory has {model.Instances.Count}/{instanceCap} instances, {metadata.Domains.Count}/{domainCap} domains and {metadata.ProcessDomains.Count}/{bindingCap} bindings."));
                return findings;
            }
            if (metadata.Domains.Count == 0 && !emptyCombinational)
            { Error("InvalidClockDomain", "The clocked profile requires an explicit domain."); return findings; }
            if (emptyCombinational) return findings;
            var storage = model.Storage.ToDictionary(s => s.Id, StringComparer.Ordinal);
            var processes = model.Processes.ToDictionary(p => p.Id, StringComparer.Ordinal);
            var instances = new HashSet<string>(model.Instances.Select(i => i.Instance), StringComparer.Ordinal);
            var incoming = model.Connections.ToDictionary(c => c.To, c => c.From, StringComparer.Ordinal);
            string Root(string id) { var seen = new HashSet<string>(StringComparer.Ordinal); string next; while (id != null && incoming.TryGetValue(id, out next) && seen.Add(id)) id = next; return id; }
            var domains = new Dictionary<string, MultiClockDomain>(StringComparer.Ordinal); var keys = new HashSet<string>(StringComparer.Ordinal);
            var sources = model.Sources.ToDictionary(f => f.Path, StringComparer.Ordinal);
            var roots = new HashSet<string>(StringComparer.Ordinal); var stages = new HashSet<string>(StringComparer.Ordinal);
            bool Endpoint(string id, MultiClockDomain d, IrStorageKind kind)
            { IrStorage cell; return id != null && storage.TryGetValue(id, out cell) && cell.Instance == d.Instance && cell.Kind == kind && cell.Type.Equals(IrType.Logic); }
            foreach (var d in metadata.Domains)
            {
                token.ThrowIfCancellationRequested();
                if (d == null) { Error("InvalidClockDomain", "Null domain row is not admitted."); continue; }
                if (string.IsNullOrEmpty(d.Key) || d.Key.Length > 64 || d.Key.Any(c => !(char.IsLetterOrDigit(c) || c == '_' || c == '-')) || !instances.Contains(d.Instance) ||
                    d.Id != IrIdentity.Element("clock-domain", d.Instance, d.Key) || !keys.Add(d.Instance + "/" + d.Key) || domains.ContainsKey(d.Id))
                { Error("InvalidClockDomain", "Domain identity/key must be unique in its actual instance.", d); continue; }
                domains.Add(d.Id, d);
                IrSourceFile file = null;
                if (d.Source?.Path != null) sources.TryGetValue(d.Source.Path, out file);
                if (file == null || file.Hash != d.Source.Hash || d.Source.Start < 0 || d.Source.Length <= 0 || (long)d.Source.Start + d.Source.Length > file.Utf16Length || string.IsNullOrEmpty(d.Source.Declaration))
                    Error("InvalidClockDomainSource", "Domain must retain a real current source span.", d);
                if (!Endpoint(d.ClockId, d, IrStorageKind.Input) || !Endpoint(d.ResetRequestId, d, IrStorageKind.Input) ||
                    !(Endpoint(d.EffectiveResetId, d, IrStorageKind.Signal) || Endpoint(d.EffectiveResetId, d, IrStorageKind.Output)))
                    Error("InvalidClockDomainEndpoint", "Clock/request must be local Logic4 inputs; effective reset must be a local Logic4 signal/output.", d);
                IrStorage root;
                if (!storage.TryGetValue(Root(d.ClockId) ?? "", out root) || root.Instance != model.Root || root.Kind != IrStorageKind.Input || !root.Type.Equals(IrType.Logic))
                    Error("InvalidClockDomainEndpoint", "Clock must forward to an actual root Logic4 input.", d);
                else roots.Add(root.Id);
                IrStorage requestRoot;
                if (!storage.TryGetValue(Root(d.ResetRequestId) ?? "", out requestRoot) || requestRoot.Instance != model.Root || requestRoot.Kind != IrStorageKind.Input || !requestRoot.Type.Equals(IrType.Logic)) Error("InvalidClockDomainEndpoint", "Reset request must forward to a root Logic4 input.", d);
                if (Root(d.ClockId) == Root(d.ResetRequestId) || d.ClockId == d.EffectiveResetId || d.ResetRequestId == d.EffectiveResetId)
                    Error("InvalidClockDomainEndpoint", "Clock, reset request and effective reset have distinct ownership.", d);
                if (d.ReleaseRegisters.Count != 2 && d.ReleaseRegisters.Count != 3) Error("InvalidResetRelease", "Only two or three explicit release stages are supported.", d);
                foreach (var id in d.ReleaseRegisters) if (!Endpoint(id, d, IrStorageKind.Register) || !stages.Add(id)) Error("InvalidResetRelease", "Release stages must be unique local Logic4 registers.", d);
            }
            int maximum = allowCombinational ? MultiClockMetadata.MaximumResolvedRoots : 2;
            if (roots.Count < 1 || roots.Count > maximum) Error("UnsupportedClockDomain", "The model requires independent explicit roots within its profile limit.");
            var bindings = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var binding in metadata.ProcessDomains)
            {
                token.ThrowIfCancellationRequested(); IrProcess p; MultiClockDomain d;
                if (binding == null || !processes.TryGetValue(binding.ProcessId ?? "", out p) || p.Kind != IrProcessKind.Clocked ||
                    !domains.TryGetValue(binding.DomainId ?? "", out d) || p.Instance != d.Instance || Root(p.Clock) != Root(d.ClockId) || bindings.ContainsKey(p.Id))
                { Error("InvalidProcessDomain", "Each clocked process requires exactly one matching same-instance domain and canonical clock."); continue; }
                bindings.Add(p.Id, d.Id);
            }
            foreach (var p in model.Processes.Where(p => p.Kind == IrProcessKind.Clocked)) if (!bindings.ContainsKey(p.Id)) Error("InvalidProcessDomain", "Clocked process lacks its domain binding.", p);
            IEnumerable<IrStatement> Statements(IEnumerable<IrStatement> rows) => rows.SelectMany(s => new[] { s }.Concat(Statements(s.WhenTrue)).Concat(Statements(s.WhenFalse)));
            var writers = model.Processes.SelectMany(p => Statements(p.Body).Where(s => s.Kind == IrStatementKind.Next).Select(s => new { s.Target, Process = p.Id })).GroupBy(s => s.Target, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Select(v => v.Process).Distinct(StringComparer.Ordinal).ToArray(), StringComparer.Ordinal);
            var ownedDomains = new HashSet<string>(bindings.Values, StringComparer.Ordinal);
            foreach (var d in domains.Values)
            {
                if (!ownedDomains.Contains(d.Id)) Error("InvalidClockDomain", "Declared domain has no clocked process owner.", d);
                foreach (var stage in d.ReleaseRegisters)
                { string[] owner; string domain; if (!writers.TryGetValue(stage, out owner) || owner.Length != 1 || !bindings.TryGetValue(owner[0], out domain) || domain != d.Id) Error("InvalidResetRelease", "Release register must be written by this domain's clocked process.", d); }
            }
            return findings;
        }
    }
}
