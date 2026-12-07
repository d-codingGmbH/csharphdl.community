using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using CSharpHDL.Model;

namespace CSharpHDL.Compiler
{
    // A verified M15 scalar seed is construction data only. Depth and memory facts
    // are installed together, and only full schema3 verification admits the result.
    internal static class MemoryProfileBuilder
    {
        internal static HardwareModel Build(HardwareModel scalar, ElaboratedDesign design, ElaborationOptions options, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var memory = design.MemoryMetadata ?? new MemoryModelMetadata();
            var metadata = scalar.Metadata; var old = metadata.Configuration;
            options.ProductionBudget.Reserve(scalar.Instances.First().Source, checked(2 * scalar.Instances.Count + old.Bindings.Count));
            var byPath = scalar.Instances.ToDictionary(i => i.Instance, StringComparer.Ordinal);
            var byId = scalar.Instances.ToDictionary(i => i.Id, StringComparer.Ordinal);
            var bindings = old.Bindings.Select(binding => {
                token.ThrowIfCancellationRequested();
                var owner = byId[binding.OwnerId];
                options.ProductionBudget.Reserve(binding.Source, binding.Dependencies.Count);
                var dependencies = new HashSet<string>(binding.Dependencies, StringComparer.Ordinal);
                if (binding.Kind == StructuredBindingKind.Width)
                {
                    options.ProductionBudget.Reserve(binding.Source, memory.DepthBindings.Count);
                    foreach (var depth in memory.DepthBindings.Where(d => d.Instance == owner.Instance))
                    {
                        if (binding.ArgumentDeclaration == "global::CSharpHDL.DepthAddress<" + depth.ArgumentDeclaration + ">" ||
                            binding.ArgumentDeclaration == "global::CSharpHDL.DepthCount<" + depth.ArgumentDeclaration + ">")
                        { options.ProductionBudget.Reserve(binding.Source); dependencies.Add(depth.Id); }
                    }
                }
                options.ProductionBudget.Reserve(binding.Source, 2 * dependencies.Count + 1);
                return new StructuredBinding(binding.Id, binding.OwnerId, binding.DeclarationKey, binding.Name, binding.Kind, binding.Value,
                    binding.Source, binding.TypeId, binding.ArgumentDeclaration, dependencies.OrderBy(x => x, StringComparer.Ordinal));
            }).ToArray();
            token.ThrowIfCancellationRequested();
            options.ProductionBudget.Reserve(null, bindings.Length + memory.DepthBindings.Count);
            var dependencyMap = bindings.ToDictionary(b => b.Id, b => b.Dependencies, StringComparer.Ordinal);
            foreach (var depth in memory.DepthBindings) { token.ThrowIfCancellationRequested(); dependencyMap.Add(depth.Id, depth.Dependencies); }
            IReadOnlyList<string> Closure(string path, IEnumerable<string> seed)
            {
                var result = new HashSet<string>(StringComparer.Ordinal); var pending = new Stack<string>();
                foreach (var id in seed) { token.ThrowIfCancellationRequested(); options.ProductionBudget.Reserve(null); pending.Push(id); }
                token.ThrowIfCancellationRequested(); options.ProductionBudget.Reserve(null, memory.DepthBindings.Count);
                foreach (var depth in memory.DepthBindings.Where(d => path == d.Instance || path.StartsWith(d.Instance + "/", StringComparison.Ordinal)))
                { options.ProductionBudget.Reserve(depth.Source); pending.Push(depth.Id); }
                while (pending.Count != 0)
                {
                    token.ThrowIfCancellationRequested(); options.ProductionBudget.Reserve(null);
                    var id = pending.Pop(); if (!result.Add(id)) continue;
                    if (dependencyMap.TryGetValue(id, out var dependencies)) foreach (var next in dependencies) { options.ProductionBudget.Reserve(null); pending.Push(next); }
                }
                options.ProductionBudget.Reserve(null, 2 * result.Count); return result.OrderBy(id => id, StringComparer.Ordinal).ToArray();
            }
            var elementPaths = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var element in scalar.Instances.Cast<IrElement>().Concat(scalar.Storage).Concat(scalar.Expressions).Concat(scalar.Processes)
                .Concat(scalar.Processes.SelectMany(p => p.Locals)).Concat(scalar.Processes.SelectMany(p => Statements(p.Body))).Concat(scalar.Connections))
            { token.ThrowIfCancellationRequested(); options.ProductionBudget.Reserve(element.Source); elementPaths.Add(element.Id, element.Instance); }
            foreach (var aggregate in metadata.Aggregates)
            { token.ThrowIfCancellationRequested(); options.ProductionBudget.Reserve(aggregate.Source); elementPaths.Add(aggregate.Id, byId[aggregate.InstanceId].Instance); }
            var origins = new List<StructuredElementOrigin>();
            foreach (var origin in metadata.Origins.Elements)
            {
                token.ThrowIfCancellationRequested();
                var ids = Closure(elementPaths[origin.ElementId], origin.BindingIds);
                options.ProductionBudget.Reserve(origin.Source, 1 + origin.ContextIds.Count + ids.Count);
                origins.Add(new StructuredElementOrigin(origin.Id, origin.ElementId, origin.DeclarationKey, origin.Source, origin.AggregateId, origin.MemberPath, origin.ContextIds, ids));
            }
            token.ThrowIfCancellationRequested();
            options.ProductionBudget.Reserve(null, scalar.Instances.Count);
            var instanceOrigins = origins.Where(o => byId.ContainsKey(o.ElementId)).ToDictionary(o => o.ElementId, StringComparer.Ordinal);
            foreach (var row in memory.Elements)
            {
                token.ThrowIfCancellationRequested(); var parent = instanceOrigins[byPath[row.Instance].Id];
                var seed = parent.BindingIds.AsEnumerable();
                if (row is MemoryImage image) seed = seed.Concat(image.ConstantBindingIds);
                if (row is MemoryDepthBinding depth) seed = seed.Concat(depth.Dependencies);
                var ids = Closure(row.Instance, seed);
                options.ProductionBudget.Reserve(row.Source, 1 + parent.ContextIds.Count + ids.Count);
                origins.Add(new StructuredElementOrigin(StructuredIdentity.Origin(row.Id, row.Key), row.Id, row.Key, row.Source,
                    contextIds: parent.ContextIds, bindingIds: ids));
            }
            token.ThrowIfCancellationRequested();
            options.ProductionBudget.Reserve(null, bindings.Length + old.Evaluations.Count + old.Streams.Count + old.Latencies.Count + old.Resources.Count +
                2 * (old.ClosedTypeArguments.Count + memory.DepthBindings.Count) + metadata.Types.Count + metadata.Aggregates.Count +
                metadata.Origins.Constructs.Count + metadata.Origins.Contexts.Count + origins.Count);
            var configuration = new StructuredConfiguration(old.RootMetadataName, IrProfile.M16, old.Limits, bindings, old.Evaluations,
                old.Streams, old.Latencies, old.Resources, old.ClosedTypeArguments.Concat(memory.DepthBindings.Select(d => d.Id)).OrderBy(id => id, StringComparer.Ordinal));
            var catalog = new StructuredModelMetadata(metadata.Types, metadata.Aggregates, configuration,
                new StructuredOrigins(metadata.Origins.Constructs, metadata.Origins.Contexts, origins));
            var model = new HardwareModel(scalar.Root, scalar.Sources, scalar.Instances, scalar.Storage, scalar.Expressions, scalar.Processes,
                scalar.Connections, IrProfile.M16, scalar.Id, catalog, memory);
            options.ProductionBudget.Reserve(null, design.Sources.Count);
            var findings = IrVerifier.Verify(model, design.Sources.ToDictionary(f => f.Path, StringComparer.Ordinal), token);
            if (findings.Count != 0) throw new InvalidIrException(findings);
            return model;
        }
        private static IEnumerable<IrStatement> Statements(IEnumerable<IrStatement> statements)
        {
            foreach (var statement in statements)
            {
                yield return statement;
                foreach (var child in Statements(statement.WhenTrue)) yield return child;
                foreach (var child in Statements(statement.WhenFalse)) yield return child;
            }
        }
    }
}
