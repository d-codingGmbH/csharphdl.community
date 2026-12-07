using CSharpHDL.Model;
using CSharpHDL.Runtime;
using CSharpHDL.Traces;
using static CSharpHDL.Services.Composition.CompositionData;

namespace CSharpHDL.Services.Composition;

/// <summary>Logical domain provenance, never an instance-wide invented clock or a physical CDC decision.</summary>
internal static class CompositionDomainBindings
{
    internal static IReadOnlyDictionary<string, IReadOnlyList<CompositionDomainBinding>> Build(LoadedModel model, CancellationToken token)
    {
        var canonical = model.Bindings.Values.Select(b => b.CanonicalId).Distinct(StringComparer.Ordinal).ToDictionary(id => id,
            _ => new Dictionary<string, CompositionDomainBinding>(StringComparer.Ordinal), StringComparer.Ordinal);
        var clockedOwners = new HashSet<string>(StringComparer.Ordinal); int work = 0;
        void Charge() { token.ThrowIfCancellationRequested(); Need(++work <= 1000000, "DomainWork", "Domain provenance analysis exceeds its finite work bound.", TraceOperationResult.ResourceLimit); }
        void Add(string storage, RuntimeClockDomain domain, string role)
        {
            Charge(); string key = domain.Id + "/" + role;
            canonical[model.Bindings[storage].CanonicalId][key] = new(domain.Id, domain.ClockId, role);
        }
        var domains = model.ClockDomains.ToDictionary(d => d.Id, StringComparer.Ordinal);
        foreach (var binding in model.Bindings.Values)
        {
            Charge();
            if (model.ProcessDomains.TryGetValue(binding.OwnerId, out string? domain))
            { Add(binding.CanonicalId, domains[domain], "ClockedOwner"); clockedOwners.Add(binding.CanonicalId); }
        }
        foreach (var domain in model.ClockDomains)
        {
            Add(domain.ClockId, domain, "ClockControl"); Add(domain.ResetRequestId, domain, "ResetRequest"); Add(domain.EffectiveResetId, domain, "EffectiveReset");
            // The explicit native domain owns its effective-reset control. A
            // shared raw request does not reassign that control to every other
            // domain that also observes the request.
            clockedOwners.Add(model.Bindings[domain.EffectiveResetId].CanonicalId);
            foreach (string id in domain.ReleaseRegisters) Add(id, domain, "ResetReleaseRegister");
        }
        var edges = new HashSet<(string From, string To)>();
        foreach (var process in model.Model.Processes.Where(p => p.Kind == IrProcessKind.Combinational))
        {
            var locals = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var outputs = new List<(string Target, string[] Values)>();
            void Statements(IEnumerable<IrStatement> statements, string[] guards)
            {
                foreach (var s in statements)
                {
                    Charge();
                    if (s.Kind == IrStatementKind.AssignLocal)
                    { if (!locals.TryGetValue(s.Target, out var values)) locals[s.Target] = values = []; values.Add(s.Value); values.AddRange(guards); }
                    else if (s.Kind == IrStatementKind.Drive) outputs.Add((s.Target, guards.Append(s.Value).ToArray()));
                    else if (s.Kind == IrStatementKind.If) { var next = guards.Append(s.Value).ToArray(); Statements(s.WhenTrue, next); Statements(s.WhenFalse, next); }
                    else throw ServiceWire.Error("DomainStatement", "Only explicitly supported combinational dependency statements are admitted.", TraceOperationResult.Unsupported);
                }
            }
            Statements(process.Body, []);
            foreach (var output in outputs)
            {
                string target = model.Bindings[output.Target].CanonicalId;
                if (clockedOwners.Contains(target)) continue;
                var pending = new Stack<string>(output.Values); var seen = new HashSet<string>(StringComparer.Ordinal);
                while (pending.TryPop(out string? id))
                {
                    Charge(); if (!seen.Add(id)) continue;
                    if (locals.TryGetValue(id, out var values)) { foreach (string value in values) pending.Push(value); continue; }
                    var e = model.Expressions[id];
                    if (e.Op is IrOp.Read or IrOp.Q) { edges.Add((model.Bindings[e.Target].CanonicalId, target)); Need(edges.Count <= 65536, "DomainWork", "Domain dependency edge cap exhausted.", TraceOperationResult.ResourceLimit); }
                    else if (e.Op == IrOp.Local) pending.Push(e.Target);
                    foreach (string arg in e.Arguments) pending.Push(arg);
                }
            }
        }
        bool changed;
        do
        {
            changed = false;
            foreach (var (from, to) in edges)
            {
                Charge();
                foreach (var d in canonical[from].Values.ToArray())
                {
                    string key = d.DomainId + "/CombinationalDependency";
                    if (!canonical[to].ContainsKey(key)) { canonical[to].Add(key, new(d.DomainId, d.ClockId, "CombinationalDependency")); changed = true; }
                }
            }
        } while (changed);
        return model.Bindings.ToDictionary(p => p.Key,
            p => (IReadOnlyList<CompositionDomainBinding>)canonical[p.Value.CanonicalId].Values.OrderBy(d => d.DomainId, StringComparer.Ordinal).ThenBy(d => d.Role, StringComparer.Ordinal).ToArray(), StringComparer.Ordinal);
    }
}
