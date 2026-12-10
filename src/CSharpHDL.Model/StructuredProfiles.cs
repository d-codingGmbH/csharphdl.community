using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;

namespace CSharpHDL.Model
{
    public static class StructuredIdentity
    {
        private static string Part(string value) => (value ?? "").Length.ToString(CultureInfo.InvariantCulture) + ":" + (value ?? "");
        public static string Type(string declarationKey, IEnumerable<string> arguments = null) => IrIdentity.Element("type", "types", Part(declarationKey) + string.Concat((arguments ?? Enumerable.Empty<string>()).Select(Part)));
        public static string Aggregate(string instance, string declarationKey) => IrIdentity.Element("aggregate", instance, declarationKey);
        /// <summary>Addresses one actual indexed value or nested bundle in a declared aggregate.</summary>
        public static string AggregateValue(string aggregateId, int? index = null, string memberPath = null)
            => !index.HasValue && string.IsNullOrEmpty(memberPath) ? aggregateId : IrIdentity.Element("aggregate-value", aggregateId,
                Part(index.HasValue ? index.Value.ToString(CultureInfo.InvariantCulture) : null) + Part(memberPath ?? ""));
        public static string AggregateElement(string instance, string declarationKey, int index)
            => AggregateValue(Aggregate(instance, declarationKey), index);
        public static string Binding(string instance, string declarationKey) => IrIdentity.Element("binding", instance, declarationKey);
        public static string Construct(string instance, string declarationKey, StructuredConstructKind kind, string label) => IrIdentity.Element("construct", instance, Part(declarationKey) + Part(kind.ToString()) + Part(label));
        public static string Context(string constructId, string parentContextId = null, int? index = null, string selectedBranch = null) => IrIdentity.Element("context", constructId, Part(parentContextId) + Part(index.HasValue ? index.Value.ToString(CultureInfo.InvariantCulture) : null) + Part(selectedBranch));
        public static string Origin(string elementId, string declarationKey) => IrIdentity.Element("origin", elementId, declarationKey);
    }

    public static class StructuredProfiles
    {
        /// <summary>Catalogs verified legacy declarations or an explicitly selected uncataloged M15 draft, then performs full admission. Structural origin requires actual compiler facts.</summary>
        public static HardwareModel UpgradeDeclaredModel(HardwareModel legacyModel, IEnumerable<StructuredWidthBinding> widthBindings = null,
            StructuredLimits limits = null, IEnumerable<StructuredDeclaredTypeBinding> typeBindings = null, CancellationToken cancellationToken = default(CancellationToken))
            => UpgradeDeclaredModel(legacyModel, widthBindings, limits, typeBindings, cancellationToken, null);
        public static HardwareModel UpgradeDeclaredModel(HardwareModel legacyModel, IEnumerable<StructuredWidthBinding> widthBindings,
            StructuredLimits limits, IEnumerable<StructuredDeclaredTypeBinding> typeBindings, CancellationToken cancellationToken, IEnumerable<StructuredBinding> constantBindings)
            => UpgradeDeclaredModel(legacyModel, widthBindings, limits, typeBindings, cancellationToken, constantBindings, null);
        public static HardwareModel UpgradeDeclaredModel(HardwareModel legacyModel, IEnumerable<StructuredWidthBinding> widthBindings,
            StructuredLimits limits, IEnumerable<StructuredDeclaredTypeBinding> typeBindings, CancellationToken cancellationToken,
            IEnumerable<StructuredBinding> constantBindings, StructuredDeclaredCatalog catalog)
            => UpgradeCore(legacyModel, widthBindings, limits, typeBindings, cancellationToken, constantBindings, catalog, false, null);

        public static HardwareModel CatalogResolvedComposition(HardwareModel draft, IEnumerable<StructuredWidthBinding> widths,
            StructuredLimits limits, IEnumerable<StructuredDeclaredTypeBinding> types, CancellationToken token,
            IEnumerable<StructuredBinding> constants, StructuredDeclaredCatalog catalog)
            => UpgradeCore(draft, widths, limits, types, token, constants, catalog, false, null, scaleComposition: true);

        internal static HardwareModel CatalogM17(HardwareModel draft, IEnumerable<StructuredWidthBinding> widthBindings,
            StructuredLimits limits, IEnumerable<StructuredDeclaredTypeBinding> typeBindings, CancellationToken token,
            IEnumerable<StructuredBinding> constants, StructuredDeclaredCatalog catalog, MemoryModelMetadata memory)
            => UpgradeCore(draft, widthBindings, limits, typeBindings, token, constants, catalog, true, memory);

        private static HardwareModel UpgradeCore(HardwareModel legacyModel, IEnumerable<StructuredWidthBinding> widthBindings,
            StructuredLimits limits, IEnumerable<StructuredDeclaredTypeBinding> typeBindings, CancellationToken cancellationToken,
            IEnumerable<StructuredBinding> constantBindings, StructuredDeclaredCatalog catalog, bool m17, MemoryModelMetadata memory,
            bool scaleComposition = false)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (legacyModel == null) throw new ArgumentNullException(nameof(legacyModel));
            if (m17)
            {
                if (!IrProfile.IsM17(legacyModel.Profile) || legacyModel.Metadata != null || legacyModel.RegisterMetadata != null)
                    throw Failure("InvalidDeclarationContext", "M17 construction requires an uncataloged schema4 scalar draft.", legacyModel);
                memory = memory ?? new MemoryModelMetadata();
                limits = limits ?? NativeLimits.CreateScalarLimits();
                // Preflight all new input facts before dictionary insertion,
                // identity concatenation/hashing or catalog cloning. The old
                // public bridge keeps its exact copying and admission path.
                var input = new StructuredCounter(new NativeLimits(), cancellationToken);
                typeBindings = StructuredData.CopySelected(typeBindings, input, fact => {
                    input.Item(); input.Source(fact.Source);
                    input.Text(fact.ElementId, fact.DeclarationKey, fact.TrustedApiIdentity);
                    input.Strings(fact.ClosedTypeArguments);
                    // Identity length-prefix/concatenation and UTF8 work are
                    // charged before M15Identity.Type can allocate them.
                    input.Text(fact.DeclarationKey, fact.DeclarationKey);
                    input.Strings(fact.ClosedTypeArguments); input.Strings(fact.ClosedTypeArguments);
                    input.Copy();
                });
                widthBindings = StructuredData.CopySelected(widthBindings, input, fact => {
                    input.Item(); input.Source(fact.Source);
                    input.Text(fact.Instance, fact.ParameterKey, fact.ArgumentDeclaration,
                        fact.Width.ToString(CultureInfo.InvariantCulture));
                    input.Strings(fact.Dependencies);
                    input.Text(fact.Instance, fact.ParameterKey, fact.Instance, fact.ParameterKey);
                    input.Copy();
                });
                constantBindings = StructuredData.CopySelected(constantBindings, input, binding => {
                    binding.CountInto(input); input.Copy();
                });
                if (catalog != null)
                {
                    void Records(IEnumerable<StructuredRecord> records)
                    { foreach (var record in records) { input.Copy(); record.CountInto(input); } }
                    Records(catalog.Types); Records(catalog.Aggregates);
                    catalog.Origins.CountInto(input);
                    Records(catalog.Evaluations); Records(catalog.Streams);
                    Records(catalog.Latencies); Records(catalog.Resources); Records(catalog.Bindings);
                }
                legacyModel = new HardwareModel(legacyModel.Root, legacyModel.Sources, legacyModel.Instances,
                    legacyModel.Storage, legacyModel.Expressions, legacyModel.Processes, legacyModel.Connections,
                    IrProfile.M17, legacyModel.Id, null, memory, null);
            }
            var m30 = IrProfile.IsM30(legacyModel.Profile);
            var m31 = IrProfile.IsM31(legacyModel.Profile);
            var selectedM15 = IrProfile.IsM15(legacyModel.Profile) || m30 || m31;
            var failures = m17 ? IrVerifier.VerifyUncatalogedM17Declarations(legacyModel, cancellationToken) : selectedM15 ? IrVerifier.VerifyUncatalogedDeclarations(legacyModel, cancellationToken)
                : IrVerifier.Verify(legacyModel, cancellationToken: cancellationToken);
            if (failures.Count != 0) throw new InvalidIrException(failures);
            if (legacyModel.Profile.Schema != 1 && !selectedM15 && !m17) throw Failure("UnsupportedProfile", "UpgradeDeclaredModel requires verified legacy declarations or an explicitly selected M15 draft.", legacyModel);
            var supplied = new Dictionary<string, StructuredDeclaredTypeBinding>(StringComparer.Ordinal);
            foreach (var fact in StructuredData.Copy(typeBindings))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (fact.ElementId == null || supplied.ContainsKey(fact.ElementId)) throw Failure("DuplicateMetadataId", "Type binding must name one unique typed element.", legacyModel);
                supplied.Add(fact.ElementId, fact);
            }
            var types = new Dictionary<string, StructuredTypeDefinition>(StringComparer.Ordinal);
            var references = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var element in Elements(legacyModel))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var physical = PhysicalType(element);
                if (physical == null) continue;
                StructuredDeclaredTypeBinding fact;
                if (!supplied.TryGetValue(element.Id, out fact))
                {
                    // A legacy neutral model has no original width-marker symbol. Name
                    // the real neutral API type, without claiming recovered nominal facts.
                    var key = "CSharpHDL.Model.IrType/" + physical.Domain + "/" + physical.Width.ToString(CultureInfo.InvariantCulture) + "/" + (physical.Signed ? "signed" : "unsigned");
                    fact = new StructuredDeclaredTypeBinding(element.Id, key, physical, trustedApiIdentity: "CSharpHDL.Model/IrType");
                }
                if (fact.Type == null || !physical.Equals(fact.Type)) throw Failure("InvalidTypeCatalog", "Bound type differs from the exact executable type.", legacyModel, element);
                var id = StructuredIdentity.Type(fact.DeclarationKey, fact.ClosedTypeArguments);
                var type = new StructuredTypeDefinition(id, StructuredTypeKind.Scalar, fact.DeclarationKey, fact.Type, fact.Source, fact.TrustedApiIdentity, fact.ClosedTypeArguments);
                StructuredTypeDefinition previous;
                if (types.TryGetValue(id, out previous))
                {
                    if (!previous.Type.Equals(type.Type) || previous.TrustedApiIdentity != type.TrustedApiIdentity || !SameSource(previous.Source, type.Source))
                        throw Failure("InvalidTypeCatalog", "The same nominal type has conflicting bound definitions.", legacyModel, element);
                }
                else types.Add(id, type);
                references.Add(element.Id, id);
            }
            if (supplied.Keys.Any(id => !references.ContainsKey(id))) throw Failure("DanglingMetadataReference", "Type binding refers to no typed element.", legacyModel);
            var declaredTypes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var type in catalog == null ? Enumerable.Empty<StructuredTypeDefinition>() : catalog.Types)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (type.Id == null || !declaredTypes.Add(type.Id)) throw Failure("DuplicateMetadataId", "Declared type catalog repeats an identity.", legacyModel);
                StructuredTypeDefinition previous;
                if (types.TryGetValue(type.Id, out previous) &&
                    (type.Type == null || !previous.Type.Equals(type.Type) || previous.DeclarationKey != type.DeclarationKey ||
                     previous.TrustedApiIdentity != type.TrustedApiIdentity || !SameSource(previous.Source, type.Source) ||
                     !previous.ClosedTypeArguments.SequenceEqual(type.ClosedTypeArguments, StringComparer.Ordinal)))
                    throw Failure("InvalidTypeCatalog", "Declared type conflicts with the exact compiler-bound element type.", legacyModel);
                types[type.Id] = type;
            }
            var storage = legacyModel.Storage.Select(s => new IrStorage(s.Instance, s.Key, s.Source, s.Kind, s.Type, s.Initial, s.Id, references[s.Id])).ToArray();
            var expressions = legacyModel.Expressions.Select(e => new IrExpression(e.Instance, e.Key, e.Source, e.Process, e.Op, e.Type, e.Arguments, e.Target, e.Bits, e.High, e.Low, e.Id, references[e.Id])).ToArray();
            var processes = legacyModel.Processes.Select(p => new IrProcess(p.Instance, p.Key, p.Source, p.Kind, p.Trigger, p.Clock,
                p.Locals.Select(l => new IrLocal(l.Instance, l.Key, l.Source, l.Type, l.Id, references[l.Id])), p.Body, p.Id)).ToArray();
            var instances = legacyModel.Instances.ToDictionary(i => i.Instance, StringComparer.Ordinal);
            var declaredAggregates = catalog == null ? Array.Empty<StructuredAggregate>() : catalog.Aggregates;
            var coveredStorage = new HashSet<string>(StringComparer.Ordinal);
            foreach (var aggregate in declaredAggregates) foreach (var leaf in aggregate.Leaves)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (leaf.StorageId == null || !coveredStorage.Add(leaf.StorageId))
                    throw Failure("InvalidAggregate", "Declared aggregate leaves overlap or have no storage identity.", legacyModel);
            }
            var aggregates = storage.Where(s => !coveredStorage.Contains(s.Id)).Select(s =>
            {
                var id = StructuredIdentity.Aggregate(s.Instance, s.Key);
                return new StructuredAggregate(id, instances[s.Instance].Id, s.Key, s.TypeId, s.Source, StructuredIdentity.Origin(id, s.Key), StructuredAggregateKind.Scalar,
                    leaves: new[] { new StructuredAggregateLeaf(id, s.Id, s.TypeId, "", s.Type.Width - 1, 0) });
            }).Concat(declaredAggregates).ToArray();
            var leafAggregates = new Dictionary<string, StructuredAggregate>(StringComparer.Ordinal);
            var leafPaths = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var aggregate in aggregates) foreach (var leaf in aggregate.Leaves)
            {
                cancellationToken.ThrowIfCancellationRequested();
                leafAggregates.Add(leaf.StorageId, aggregate); leafPaths.Add(leaf.StorageId, leaf.MemberPath);
            }
            var bindings = new List<StructuredBinding>(StructuredData.Copy(constantBindings));
            if (catalog != null) bindings.AddRange(catalog.Bindings);
            foreach (var fact in StructuredData.Copy(widthBindings))
            {
                cancellationToken.ThrowIfCancellationRequested();
                IrInstance owner;
                if (fact.Instance == null || !instances.TryGetValue(fact.Instance, out owner) || string.IsNullOrEmpty(fact.ParameterKey)) throw Failure("DanglingMetadataReference", "Width binding owner/declaration is absent.", legacyModel);
                var separator = fact.ParameterKey == null ? -1 : fact.ParameterKey.LastIndexOf('.');
                bindings.Add(new StructuredBinding(StructuredIdentity.Binding(fact.Instance, fact.ParameterKey), owner.Id, fact.ParameterKey,
                    separator < 0 ? fact.ParameterKey : fact.ParameterKey.Substring(separator + 1), StructuredBindingKind.Width,
                    fact.Width.ToString(CultureInfo.InvariantCulture), fact.Source, argumentDeclaration: fact.ArgumentDeclaration, dependencies: fact.Dependencies));
            }
            var origins = DeclaredOrigins(legacyModel, aggregates, leafAggregates, leafPaths, bindings, catalog, limits, cancellationToken, m17);
            if (m17) origins = NativeProfiles.CompleteMemoryOrigins(legacyModel, aggregates, bindings, origins, memory, cancellationToken);
            var root = instances[legacyModel.Root];
            var name = root.Key.StartsWith("global::", StringComparison.Ordinal) ? root.Key.Substring(8) : root.Key;
            var configuration = new StructuredConfiguration(name, m17 ? IrProfile.M17 : m31 ? IrProfile.M31 : m30 ? IrProfile.M30 : IrProfile.M15, limits ?? new StructuredLimits(), bindings,
                catalog?.Evaluations, catalog?.Streams, catalog?.Latencies, catalog?.Resources,
                bindings.Where(b => b.Kind == StructuredBindingKind.Width || b.Kind == StructuredBindingKind.Type).Select(b => b.Id)
                    .Concat(m17 ? memory.DepthBindings.Select(d => d.Id) : Enumerable.Empty<string>()).OrderBy(id => id, StringComparer.Ordinal));
            var selected = m17 ? new NativeLimits() : null;
            var originCatalog = m17 ? new StructuredOrigins(catalog?.Origins.Constructs, catalog?.Origins.Contexts, origins, selected, cancellationToken)
                : new StructuredOrigins(catalog?.Origins.Constructs, catalog?.Origins.Contexts, origins);
            var metadata = m17 ? new StructuredModelMetadata(types.Values, aggregates, configuration, originCatalog, selected, cancellationToken)
                : new StructuredModelMetadata(types.Values, aggregates, configuration, originCatalog);
            if (scaleComposition && m31 && metadata.WorkCount > configuration.Limits.MaxExpansionWork)
            {
                var previous = configuration.Limits;
                var expanded = new StructuredLimits(previous.MaxWidth, previous.MaxInstances, previous.MaxHierarchyDepth,
                    previous.MaxArrayLength, (int)Math.Min(67108864L, metadata.WorkCount * 2), previous.MaxElements,
                    previous.MaxDepth, 33554432, previous.MaxRuntimeWork, previous.MaxStoredBits);
                configuration = new StructuredConfiguration(name, configuration.Profile, expanded, configuration.Bindings,
                    configuration.Evaluations, configuration.Streams, configuration.Latencies, configuration.Resources, configuration.ClosedTypeArguments);
                metadata = new StructuredModelMetadata(types.Values, aggregates, configuration, originCatalog);
            }
            var model = m17 ? new HardwareModel(legacyModel.Root, legacyModel.Sources, legacyModel.Instances, storage, expressions, processes, legacyModel.Connections, IrProfile.M17, legacyModel.Id, metadata, memory, null)
                : new HardwareModel(legacyModel.Root, legacyModel.Sources, legacyModel.Instances, storage, expressions, processes, legacyModel.Connections, m31 ? IrProfile.M31 : m30 ? IrProfile.M30 : IrProfile.M15, legacyModel.Id, metadata, null, null, legacyModel.ClockMetadata, legacyModel.ResolutionMetadata);
            // This new result is deliberately incomplete: register catalog and
            // its actual generated provenance must be installed before admission.
            if (m17) return model;
            failures = IrVerifier.Verify(model, cancellationToken: cancellationToken);
            if (failures.Count != 0) throw new InvalidIrException(failures);
            return model;
        }
        private sealed class OriginPrefix
        {
            internal OriginPrefix(IReadOnlyList<string> contexts, IReadOnlyList<string> bindings) { Contexts = contexts; Bindings = bindings; }
            internal IReadOnlyList<string> Contexts { get; } internal IReadOnlyList<string> Bindings { get; }
        }
        private static IReadOnlyList<StructuredElementOrigin> DeclaredOrigins(HardwareModel model, IReadOnlyList<StructuredAggregate> aggregates,
            IReadOnlyDictionary<string, StructuredAggregate> leafAggregates, IReadOnlyDictionary<string, string> leafPaths,
            IReadOnlyList<StructuredBinding> bindings, StructuredDeclaredCatalog catalog, StructuredLimits limits, CancellationToken token, bool m17 = false)
        {
            int cap = m17 ? 1000000 : 100000;
            if (limits != null && limits.MaxExpansionWork > 0) cap = Math.Min(cap, limits.MaxExpansionWork);
            if (!m17 && limits != null && limits.MaxElements > 0) cap = Math.Min(cap, limits.MaxElements);
            long used = 0;
            void Charge(long count, string element, IrSource source)
            {
                token.ThrowIfCancellationRequested();
                if (count < 0 || count > cap - used) throw new InvalidIrException(new[] { new IrFinding("ResourceLimit", "Declared origin inheritance exceeds its cumulative record/reference budget.", element, source) });
                used += count;
            }
            var overrides = new Dictionary<string, StructuredElementOrigin>(StringComparer.Ordinal);
            foreach (var origin in catalog == null ? Enumerable.Empty<StructuredElementOrigin>() : catalog.Origins.Elements)
            {
                Charge(1L + origin.ContextIds.Count + origin.BindingIds.Count, origin.ElementId, origin.Source);
                if (origin.ElementId == null || overrides.ContainsKey(origin.ElementId)) throw Failure("DuplicateMetadataId", "Declared origins repeat an element.", model);
                overrides.Add(origin.ElementId, origin);
            }
            var contexts = new Dictionary<string, StructuredOriginContext>(StringComparer.Ordinal);
            foreach (var context in catalog == null ? Enumerable.Empty<StructuredOriginContext>() : catalog.Origins.Contexts)
            {
                Charge(1, context.Id, model.Instances.First().Source);
                if (context.Id == null || contexts.ContainsKey(context.Id)) throw Failure("DuplicateMetadataId", "Declared contexts repeat an identity.", model);
                contexts.Add(context.Id, context);
            }
            var byPath = new Dictionary<string, IrInstance>(StringComparer.Ordinal);
            var byId = new Dictionary<string, IrInstance>(StringComparer.Ordinal);
            foreach (var instance in model.Instances)
            { Charge(1, instance.Id, instance.Source); byPath.Add(instance.Instance, instance); byId.Add(instance.Id, instance); }
            var ownBindings = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var binding in bindings)
            {
                Charge(1, binding.Id, binding.Source); List<string> list;
                if (!ownBindings.TryGetValue(binding.OwnerId ?? "", out list)) { list = new List<string>(); ownBindings.Add(binding.OwnerId ?? "", list); }
                list.Add(binding.Id);
            }
            var prefixes = new Dictionary<string, OriginPrefix>(StringComparer.Ordinal);
            foreach (var instance in model.Instances.OrderBy(i => i.Instance.Count(c => c == '/')).ThenBy(i => i.Instance, StringComparer.Ordinal))
            {
                Charge(1, instance.Id, instance.Source);
                OriginPrefix parent = null;
                if (instance.Instance != model.Root)
                {
                    var path = instance.Instance.Substring(0, instance.Instance.LastIndexOf('/'));
                    parent = prefixes[byPath[path].Id];
                }
                StructuredElementOrigin supplied;
                bool explicitOrigin = overrides.TryGetValue(instance.Id, out supplied);
                // An ordinary descendant inherits only already supplied ancestor facts.
                // A generated child's own context is never reconstructed from its name.
                var prefix = explicitOrigin ? supplied.ContextIds : parent == null ? Array.Empty<string>() : parent.Contexts;
                var applicable = new List<string>(); var seen = new HashSet<string>(StringComparer.Ordinal);
                void Include(IEnumerable<string> values)
                {
                    foreach (var value in values)
                    {
                        Charge(1, instance.Id, instance.Source);
                        if (seen.Add(value)) { Charge(1, instance.Id, instance.Source); applicable.Add(value); }
                    }
                }
                if (parent != null) Include(parent.Bindings);
                List<string> local;
                if (ownBindings.TryGetValue(instance.Id, out local)) Include(local.OrderBy(id => id, StringComparer.Ordinal));
                if (explicitOrigin) Include(supplied.BindingIds);
                foreach (var contextId in prefix)
                {
                    Charge(1, instance.Id, instance.Source); StructuredOriginContext context;
                    if (contexts.TryGetValue(contextId, out context)) Include(context.BindingIds);
                    // Unknown/malformed explicit references remain present so full
                    // verification rejects them; they are never silently repaired.
                }
                Charge(applicable.Count, instance.Id, instance.Source);
                prefixes.Add(instance.Id, new OriginPrefix(prefix, applicable.ToArray()));
            }
            var result = new List<StructuredElementOrigin>(); var included = new HashSet<string>(StringComparer.Ordinal);
            foreach (var element in Elements(model))
            {
                Charge(1, element.Id, element.Source); StructuredElementOrigin supplied;
                if (overrides.TryGetValue(element.Id, out supplied)) result.Add(supplied);
                else
                {
                    var prefix = prefixes[byPath[element.Instance].Id]; StructuredAggregate aggregate;
                    bool isLeaf = leafAggregates.TryGetValue(element.Id, out aggregate);
                    Charge((long)prefix.Contexts.Count + prefix.Bindings.Count, element.Id, element.Source);
                    result.Add(new StructuredElementOrigin(StructuredIdentity.Origin(element.Id, element.Key), element.Id, element.Key, element.Source,
                        isLeaf ? aggregate.Id : null, isLeaf ? leafPaths[element.Id] : null, prefix.Contexts, prefix.Bindings));
                }
                included.Add(element.Id);
            }
            foreach (var aggregate in aggregates)
            {
                Charge(1, aggregate.Id, aggregate.Source); StructuredElementOrigin supplied;
                if (overrides.TryGetValue(aggregate.Id, out supplied)) result.Add(supplied);
                else
                {
                    IrInstance instance;
                    if (!byId.TryGetValue(aggregate.InstanceId ?? "", out instance)) throw new InvalidIrException(new[] { new IrFinding("DanglingMetadataReference", "Aggregate origin owner is absent.", aggregate.Id, aggregate.Source) });
                    var prefix = prefixes[instance.Id]; Charge((long)prefix.Contexts.Count + prefix.Bindings.Count, aggregate.Id, aggregate.Source);
                    result.Add(new StructuredElementOrigin(aggregate.OriginId, aggregate.Id, aggregate.DeclarationKey, aggregate.Source, aggregate.Id, "", prefix.Contexts, prefix.Bindings));
                }
                included.Add(aggregate.Id);
            }
            // Retain foreign supplied rows too: the full closure verifier must
            // reject them rather than a convenience adapter dropping evidence.
            foreach (var supplied in overrides.Values) if (!included.Contains(supplied.ElementId)) { Charge(1, supplied.ElementId, supplied.Source); result.Add(supplied); }
            return result;
        }
        internal static IEnumerable<IrElement> Elements(HardwareModel model)
        {
            foreach (var element in model.Instances) yield return element;
            foreach (var element in model.Storage) yield return element;
            foreach (var element in model.Expressions) yield return element;
            foreach (var process in model.Processes)
            {
                yield return process;
                foreach (var local in process.Locals) yield return local;
                foreach (var statement in Statements(process.Body)) yield return statement;
            }
            foreach (var element in model.Connections) yield return element;
            if ((IrProfile.IsM16(model.Profile) || IrProfile.IsM17(model.Profile)) && model.MemoryMetadata != null)
                foreach (var element in model.MemoryMetadata.Elements) yield return element;
            if (IrProfile.IsM17(model.Profile) && model.RegisterMetadata != null)
                foreach (var element in model.RegisterMetadata.Elements) yield return element;
        }
        private static IEnumerable<IrStatement> Statements(IEnumerable<IrStatement> body)
        { foreach (var statement in body) { yield return statement; foreach (var child in Statements(statement.WhenTrue)) yield return child; foreach (var child in Statements(statement.WhenFalse)) yield return child; } }
        internal static IrType PhysicalType(IrElement element) => element is IrStorage ? ((IrStorage)element).Type : element is IrExpression ? ((IrExpression)element).Type : element is IrLocal ? ((IrLocal)element).Type : null;
        internal static string TypeId(IrElement element) => element is IrStorage ? ((IrStorage)element).TypeId : element is IrExpression ? ((IrExpression)element).TypeId : element is IrLocal ? ((IrLocal)element).TypeId : null;
        internal static bool SameSource(IrSource a, IrSource b) => a == null ? b == null : b != null && a.Path == b.Path && a.Hash == b.Hash && a.Start == b.Start && a.Length == b.Length && a.Declaration == b.Declaration;
        private static InvalidIrException Failure(string code, string message, HardwareModel model, IrElement at = null) => new InvalidIrException(new[] { new IrFinding(code, message, at == null ? model.Id : at.Id, at == null ? model.Instances.FirstOrDefault()?.Source : at.Source) });
    }
}
