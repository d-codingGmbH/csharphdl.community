using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace CSharpHDL.Model
{
    /// <summary>Selected schema4 construction helpers. No returned incomplete
    /// catalog is executable or serializable before full register admission.</summary>
    public static class NativeProfiles
    {
        public static HardwareModel CatalogDeclaredModel(HardwareModel draft,
            IEnumerable<StructuredWidthBinding> widthBindings, StructuredLimits limits,
            IEnumerable<StructuredDeclaredTypeBinding> typeBindings, CancellationToken token,
            IEnumerable<StructuredBinding> constantBindings, StructuredDeclaredCatalog catalog,
            MemoryModelMetadata memory)
            => StructuredProfiles.CatalogM17(draft, widthBindings, limits, typeBindings,
                token, constantBindings, catalog, memory);

        internal static IReadOnlyList<StructuredElementOrigin> CompleteMemoryOrigins(HardwareModel model,
            IReadOnlyList<StructuredAggregate> aggregates, IReadOnlyList<StructuredBinding> bindings,
            IReadOnlyList<StructuredElementOrigin> origins, MemoryModelMetadata memory, CancellationToken token)
        {
            var budget = new NativeCounter(null, new NativeLimits(), token);
            var paths = new Dictionary<string, string>(StringComparer.Ordinal);
            var instances = new Dictionary<string, IrInstance>(StringComparer.Ordinal);
            foreach (var i in model.Instances) { budget.Item(); instances.Add(i.Id, i); }
            foreach (var e in StructuredProfiles.Elements(model)) { budget.Item(); paths.Add(e.Id, e.Instance); }
            foreach (var a in aggregates) { budget.Item(); paths.Add(a.Id, instances[a.InstanceId].Instance); }
            var dependencies = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
            foreach (var b in bindings) { budget.Item(); dependencies.Add(b.Id, b.Dependencies); }
            foreach (var d in memory.DepthBindings) { budget.Item(); dependencies.Add(d.Id, d.Dependencies); }
            var result = new List<StructuredElementOrigin>();
            foreach (var origin in origins)
            {
                budget.Item(); var pending = new Stack<string>(); var seen = new HashSet<string>(StringComparer.Ordinal);
                string path;
                if (!paths.TryGetValue(origin.ElementId ?? "", out path))
                    throw new InvalidIrException(new[] { new IrFinding("DanglingMetadataReference", "M17 origin names an absent scalar/memory element.", origin.ElementId ?? "", origin.Source) });
                foreach (var id in origin.BindingIds) { budget.Item(); pending.Push(id); }
                foreach (var binding in bindings)
                {
                    budget.Item(); IrInstance declared;
                    if (!instances.TryGetValue(binding.OwnerId ?? "", out declared))
                        throw new InvalidIrException(new[] { new IrFinding("DanglingMetadataReference", "M17 binding owner instance is absent.", binding.Id, binding.Source) });
                    var owner = declared.Instance;
                    if (path == owner || path.StartsWith(owner + "/", StringComparison.Ordinal)) pending.Push(binding.Id);
                }
                foreach (var depth in memory.DepthBindings)
                {
                    budget.Item();
                    if (path == depth.Instance || path.StartsWith(depth.Instance + "/", StringComparison.Ordinal)) pending.Push(depth.Id);
                }
                while (pending.Count != 0)
                {
                    budget.Item(); var id = pending.Pop(); if (!seen.Add(id)) continue;
                    IReadOnlyList<string> next;
                    if (dependencies.TryGetValue(id, out next)) foreach (var item in next) { budget.Item(); pending.Push(item); }
                }
                budget.Item(); result.Add(new StructuredElementOrigin(origin.Id, origin.ElementId,
                    origin.DeclarationKey, origin.Source, origin.AggregateId, origin.MemberPath,
                    origin.ContextIds, seen.OrderBy(id => id, StringComparer.Ordinal)));
            }
            return result.AsReadOnly();
        }
    }
}
