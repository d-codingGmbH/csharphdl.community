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
            int limit = new NativeLimits().MaxCatalogItems;
            long used = 0;
            string instancePath = model.Root;
            string elementId = model.Id;
            IrSource source = model.Instances.FirstOrDefault()?.Source;
            void Charge(long count, string operation)
            {
                token.ThrowIfCancellationRequested();
                if (count > limit - used)
                    throw new InvalidIrException(new[] { new IrFinding("ResourceLimit",
                        FormattableString.Invariant($"M17 origin binding work in {instancePath} ({operation}) would reach {used + count} items after {used}; MaxCatalogItems is {limit}."),
                        elementId, source) });
                used += count;
            }

            var paths = new Dictionary<string, string>(StringComparer.Ordinal);
            var instances = new Dictionary<string, IrInstance>(StringComparer.Ordinal);
            foreach (var instance in model.Instances)
            {
                Charge(1, "index instances");
                instances.Add(instance.Id, instance);
            }
            foreach (var element in StructuredProfiles.Elements(model))
            {
                Charge(1, "index elements");
                paths.Add(element.Id, element.Instance);
            }
            foreach (var aggregate in aggregates)
            {
                Charge(1, "index aggregates");
                paths.Add(aggregate.Id, instances[aggregate.InstanceId].Instance);
            }

            var dependencies = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
            var bindingsByPath = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            void IndexBinding(string path, string id, IReadOnlyList<string> references)
            {
                dependencies.Add(id, references);
                if (!bindingsByPath.TryGetValue(path, out var owned))
                {
                    owned = new List<string>();
                    bindingsByPath.Add(path, owned);
                }
                owned.Add(id);
            }
            foreach (var binding in bindings)
            {
                Charge(1, "index scalar bindings");
                if (!instances.TryGetValue(binding.OwnerId ?? "", out var owner))
                    throw new InvalidIrException(new[] { new IrFinding("DanglingMetadataReference", "M17 binding owner instance is absent.", binding.Id, binding.Source) });
                IndexBinding(owner.Instance, binding.Id, binding.Dependencies);
            }
            foreach (var depth in memory.DepthBindings)
            {
                Charge(1, "index memory depth bindings");
                IndexBinding(depth.Instance, depth.Id, depth.Dependencies);
            }

            // Origins on one instance share the same scope. Add only the
            // explicit bindings and dependencies that its scope does not cover.
            var scopes = new Dictionary<string, OriginBindingScope>(StringComparer.Ordinal);
            var pending = new Stack<string>();
            void Include(IEnumerable<string> roots, HashSet<string> included, HashSet<string> covered)
            {
                void Add(string id)
                {
                    Charge(1, "visit a binding reference");
                    if ((covered == null || !covered.Contains(id)) && included.Add(id))
                        pending.Push(id);
                }
                foreach (var id in roots) Add(id);
                while (pending.Count != 0)
                {
                    Charge(1, "expand a binding");
                    if (dependencies.TryGetValue(pending.Pop(), out var references))
                        foreach (var id in references) Add(id);
                }
            }

            var result = new List<StructuredElementOrigin>();
            var extra = new HashSet<string>(StringComparer.Ordinal);
            foreach (var origin in origins)
            {
                elementId = origin.ElementId ?? "";
                source = origin.Source;
                if (!paths.TryGetValue(elementId, out instancePath))
                    throw new InvalidIrException(new[] { new IrFinding("DanglingMetadataReference", "M17 origin names an absent scalar/memory element.", elementId, source) });
                Charge(1, "materialize an origin");
                if (!scopes.TryGetValue(instancePath, out var scope))
                {
                    var scopedIds = new HashSet<string>(StringComparer.Ordinal);
                    string prefix = instancePath;
                    while (true)
                    {
                        Charge(1, "look up an instance scope");
                        if (bindingsByPath.TryGetValue(prefix, out var owned)) Include(owned, scopedIds, null);
                        int separator = prefix.LastIndexOf('/');
                        if (separator < 0) break;
                        prefix = prefix.Substring(0, separator);
                    }
                    Charge(scopedIds.Count, "retain a scope's bindings");
                    scope = new OriginBindingScope(scopedIds);
                    scopes.Add(instancePath, scope);
                }

                extra.Clear();
                Include(origin.BindingIds, extra, scope.Ids);
                Charge((long)scope.Ids.Count + extra.Count, "copy an origin's bindings");
                IEnumerable<string> ordered = scope.OrderedIds;
                if (extra.Count != 0)
                    ordered = ordered.Concat(extra).OrderBy(id => id, StringComparer.Ordinal);
                result.Add(new StructuredElementOrigin(origin.Id, origin.ElementId,
                    origin.DeclarationKey, origin.Source, origin.AggregateId, origin.MemberPath,
                    origin.ContextIds, ordered));
            }
            return result.AsReadOnly();
        }

        private sealed class OriginBindingScope
        {
            internal OriginBindingScope(HashSet<string> ids)
            {
                Ids = ids;
                OrderedIds = ids.OrderBy(id => id, StringComparer.Ordinal).ToArray();
            }

            internal HashSet<string> Ids { get; }
            internal string[] OrderedIds { get; }
        }
    }
}
