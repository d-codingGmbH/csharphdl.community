using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Threading;

namespace CSharpHDL.Model
{
    internal static class StructuredVerifier
    {
        internal static IReadOnlyList<IrFinding> Verify(HardwareModel model, CancellationToken token, IrVerificationLimits requested, NativeAuditBudget budget = null)
        {
            try { return new Audit(model, token, requested, budget).Run(); }
            catch (NativeBudgetException error) { return new[] { error.Finding(model, "structured audit") }; }
            catch (WorkLimitException error)
            {
                return new[] { new IrFinding("ResourceLimit", "M15 catalog work " + error.Total.ToString(CultureInfo.InvariantCulture) +
                    " (decoded metadata " + error.Decoded.ToString(CultureInfo.InvariantCulture) + ", additional verification " +
                    (error.Total - error.Decoded).ToString(CultureInfo.InvariantCulture) + ") exceeds the effective expansion-work cap " +
                    error.Limit.ToString(CultureInfo.InvariantCulture) + ".", model.Id, model.Instances.FirstOrDefault()?.Source) };
            }
        }
        private sealed class WorkLimitException : Exception
        {
            internal WorkLimitException(long decoded, long total, long limit) { Decoded = decoded; Total = total; Limit = limit; }
            internal long Decoded { get; } internal long Total { get; } internal long Limit { get; }
        }
        private sealed class Audit
        {
            private readonly HardwareModel model; private readonly CancellationToken token; private readonly IrVerificationLimits requested; private readonly NativeAuditBudget shared;
            private bool M17 => IrProfile.IsM17(model.Profile);
            private bool MemoryProfile => IrProfile.IsM16(model.Profile) || M17;
            private readonly List<IrFinding> findings = new List<IrFinding>(); private readonly HashSet<string> ids = new HashSet<string>(StringComparer.Ordinal);
            private readonly Dictionary<string, IrElement> elements = new Dictionary<string, IrElement>(StringComparer.Ordinal);
            private readonly Dictionary<string, IrInstance> instances = new Dictionary<string, IrInstance>(StringComparer.Ordinal);
            private readonly Dictionary<string, StructuredTypeDefinition> types = new Dictionary<string, StructuredTypeDefinition>(StringComparer.Ordinal);
            private readonly Dictionary<string, StructuredAggregate> aggregates = new Dictionary<string, StructuredAggregate>(StringComparer.Ordinal);
            private readonly Dictionary<string, StructuredBinding> bindings = new Dictionary<string, StructuredBinding>(StringComparer.Ordinal);
            private readonly Dictionary<string, object> bindingReferences = new Dictionary<string, object>(StringComparer.Ordinal);
            private readonly Dictionary<string, StructuredConstruct> constructs = new Dictionary<string, StructuredConstruct>(StringComparer.Ordinal);
            private readonly Dictionary<string, StructuredConstructEvaluation> evaluations = new Dictionary<string, StructuredConstructEvaluation>(StringComparer.Ordinal);
            private readonly HashSet<string> inactiveRepeats = new HashSet<string>(StringComparer.Ordinal);
            private readonly Dictionary<string, StructuredOriginContext> contexts = new Dictionary<string, StructuredOriginContext>(StringComparer.Ordinal);
            private readonly Dictionary<string, StructuredElementOrigin> origins = new Dictionary<string, StructuredElementOrigin>(StringComparer.Ordinal);
            private readonly Dictionary<string, StructuredAggregateLeaf> leaves = new Dictionary<string, StructuredAggregateLeaf>(StringComparer.Ordinal);
            private readonly Dictionary<string, IrSourceFile> files; private StructuredLimits limits; private long arrayCount, work, decodedWork;
            internal Audit(HardwareModel model, CancellationToken token, IrVerificationLimits requested, NativeAuditBudget budget)
            { this.model = model; this.token = token; this.requested = requested; shared = IrProfile.IsM17(model.Profile) ? budget ?? new NativeAuditBudget(model, token) : null; shared?.Check(model.Sources.Count); files = model.Sources.ToDictionary(f => f.Path, StringComparer.Ordinal); }
            private void Check() { token.ThrowIfCancellationRequested(); if (shared != null) { shared.Check(); work++; } else if (limits != null && ++work > limits.MaxExpansionWork) throw new WorkLimitException(decodedWork, work, limits.MaxExpansionWork); }
            private void Error(string code, string message, string id = null, IrSource source = null) => findings.Add(new IrFinding(code, message, id ?? model.Id, source ?? model.Instances.FirstOrDefault()?.Source));
            private void Register(string id, string kind, IrSource source = null)
            { Check(); if (!Hash(id)) Error("InvalidMetadataIdentity", kind + " requires a canonical logical ID.", id, source); else if (!ids.Add(id)) Error("DuplicateMetadataId", "Catalog IDs must be globally unique.", id, source); }
            private static bool Hash(string id) => id != null && id.Length == 64 && id.All(c => c >= '0' && c <= '9' || c >= 'a' && c <= 'f');
            private static bool Text(string value) => !string.IsNullOrEmpty(value) && value.Length <= 4096 && !value.Any(char.IsControl);
            private static bool Identifier(string value) => Text(value) && value.All(c => char.IsLetterOrDigit(c) || c == '_' || CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark || CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.ConnectorPunctuation) && !char.IsDigit(value[0]);
            private static bool Under(string child, string parent) => child == parent || child.StartsWith(parent + "/", StringComparison.Ordinal);
            private void Source(IrSource source, string id)
            {
                Check(); IrSourceFile file;
                if (source == null || !Text(source.Declaration)) { Error("InvalidSource", "Catalog provenance requires a bound declaration and source.", id, source); return; }
                if (!files.TryGetValue(source.Path, out file) || file.Hash != source.Hash) Error("StaleSource", "Catalog source is absent or stale.", id, source);
                else if (source.Start < 0 || source.Length < 0 || (long)source.Start + source.Length > file.Utf16Length) Error("InvalidSpan", "Catalog source lies outside its exact UTF-16 text.", id, source);
            }
            private bool Physical(IrType type, string id)
            {
                if (!ResolvedLogicTypes.IsAdmittedType(model.Profile, type))
                { Error("InvalidTypeCatalog", "Catalog has an invalid physical type.", id); return false; }
                if (type.Width > Math.Min(limits.MaxWidth, requested.MaxWidth)) { Error("ResourceLimit", "Catalog width exceeds the effective cap.", id); return false; }
                return true;
            }
            internal IReadOnlyList<IrFinding> Run()
            {
                Check(); var metadata = model.Metadata;
                if (metadata == null || metadata.Configuration == null || metadata.Configuration.Limits == null || metadata.Origins == null)
                { Error("MissingMetadata", "M15 requires atomic type, aggregate, configuration and origin catalogs."); return findings; }
                limits = metadata.Configuration.Limits;
                bool resolved = IrProfile.IsM31(model.Profile);
                bool largeMemory = M17 && model.MemoryMetadata != null && model.MemoryMetadata.Limits.UsesLargeNativeAggregate;
                if (!ValidLimits(limits, M17 || IrProfile.IsM30(model.Profile) || resolved, M17, resolved, largeMemory)) { Error("InvalidConfiguration", "Effective limits must be in the selected profile bounds."); return findings; }
                decodedWork = metadata.WorkCount; work = M17 ? 0 : decodedWork;
                if (!M17 && decodedWork > limits.MaxExpansionWork)
                {
                    Error("ResourceLimit", "M15 decoded metadata work " + decodedWork.ToString(CultureInfo.InvariantCulture) +
                        " exceeds the effective expansion-work cap " + limits.MaxExpansionWork.ToString(CultureInfo.InvariantCulture) + "; no executable-element catalog verification was started.");
                    return findings;
                }
                foreach (var element in StructuredProfiles.Elements(model)) { Check(); elements.Add(element.Id, element); ids.Add(element.Id); if (element is IrInstance) instances.Add(element.Id, (IrInstance)element); }
                var memoryItems = MemoryProfile && model.MemoryMetadata != null ? model.MemoryMetadata.ItemCount - model.MemoryMetadata.RowCount : 0;
                if ((M17 ? elements.Count + (long)model.Sources.Count > Math.Min(limits.MaxElements, requested.MaxElements) || metadata.ItemCount > model.RegisterMetadata.Limits.MaxCatalogItems || metadata.WorkCount > model.RegisterMetadata.Limits.MaxDecodedWork : elements.Count + (long)model.Sources.Count + metadata.ItemCount + memoryItems > Math.Min(limits.MaxElements, requested.MaxElements) || metadata.WorkCount > limits.MaxExpansionWork) || model.Instances.Count > limits.MaxInstances)
                { Error("ResourceLimit", "Complete model/catalog records or metadata work exceed the effective cap."); return findings; }
                foreach (var instance in model.Instances) if (instance.Instance.Substring(model.Root.Length).Count(c => c == '/') + 1 > limits.MaxHierarchyDepth) Error("ResourceLimit", "Hierarchy exceeds its effective depth.", instance.Id, instance.Source);
                var root = model.Instances.Single(i => i.Instance == model.Root);
                var rootName = root.Key.StartsWith("global::", StringComparison.Ordinal) ? root.Key.Substring(8) : root.Key;
                if (!(M17 ? IrProfile.IsM17(metadata.Configuration.Profile) : MemoryProfile ? IrProfile.IsM16(metadata.Configuration.Profile) : IrProfile.IsM31(model.Profile) ? IrProfile.IsM31(metadata.Configuration.Profile) : IrProfile.IsM30(model.Profile) ? IrProfile.IsM30(metadata.Configuration.Profile) : IrProfile.IsM15(metadata.Configuration.Profile)) || metadata.Configuration.RootMetadataName != rootName) Error("InvalidConfiguration", "Configuration tuple/root does not match the executable model.");
                foreach (var t in metadata.Types) { Register(t.Id, "Type", t.Source); if (t.Id != null && !types.ContainsKey(t.Id)) types.Add(t.Id, t); }
                foreach (var t in metadata.Types) Type(t);
                foreach (var t in metadata.Types) TypeCycle(t.Id, new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal), 0);
                foreach (var element in elements.Values)
                {
                    Check(); var physical = StructuredProfiles.PhysicalType(element); if (physical == null) continue;
                    StructuredTypeDefinition type; var id = StructuredProfiles.TypeId(element);
                    if (id == null || !types.TryGetValue(id, out type)) Error("DanglingMetadataReference", "Every typed element requires a catalog type ID.", element.Id, element.Source);
                    else if (!physical.Equals(type.Type)) Error("InvalidTypeCatalog", "Executable physical type and catalog type differ.", element.Id, element.Source);
                }
                if (findings.Count != 0) return findings;
                NominalRelations();
                var heights = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var expression in model.Expressions) ExpressionHeight(expression.Id, heights);
                if (findings.Count != 0) return findings;
                foreach (var a in metadata.Aggregates) { Register(a.Id, "Aggregate", a.Source); if (a.Id != null && !aggregates.ContainsKey(a.Id)) aggregates.Add(a.Id, a); }
                foreach (var a in metadata.Aggregates) Aggregate(a);
                if (leaves.Count != model.Storage.Count || model.Storage.Any(s => !leaves.ContainsKey(s.Id))) Error("InvalidAggregate", "Aggregate leaves must form a complete bijection with executable storage.");
                if (findings.Count != 0) return findings;
                foreach (var b in metadata.Configuration.Bindings) { Register(b.Id, "Binding", b.Source); if (b.Id != null && !bindings.ContainsKey(b.Id)) bindings.Add(b.Id, b); }
                foreach (var b in bindings) bindingReferences.Add(b.Key, b.Value);
                if (MemoryProfile) foreach (var b in model.MemoryMetadata.DepthBindings)
                    if (b.Id != null && !bindingReferences.ContainsKey(b.Id)) bindingReferences.Add(b.Id, b);
                foreach (var b in metadata.Configuration.Bindings) Binding(b);
                foreach (var b in bindingReferences) DependencyCycle(b.Key, new HashSet<string>(StringComparer.Ordinal), 0);
                References(metadata.Configuration.ClosedTypeArguments, bindingReferences, "closed type argument", model.Id);
                var closedArguments = bindings.Values.Where(b => b.Kind == StructuredBindingKind.Width || b.Kind == StructuredBindingKind.Type).Select(b => b.Id);
                if (MemoryProfile) closedArguments = closedArguments.Concat(model.MemoryMetadata.DepthBindings.Select(b => b.Id));
                if (!new HashSet<string>(metadata.Configuration.ClosedTypeArguments, StringComparer.Ordinal).SetEquals(closedArguments)) Error("InvalidConfiguration", "Closed argument closure must contain exactly the actual width/type bindings" + (MemoryProfile ? " and depth bindings." : "."));
                if (findings.Count != 0) return findings;
                foreach (var c in metadata.Origins.Constructs) { Register(c.Id, "Construct", c.Source); if (c.Id != null && !constructs.ContainsKey(c.Id)) constructs.Add(c.Id, c); }
                foreach (var c in metadata.Origins.Constructs) Construct(c);
                var declaredConstructs = new Dictionary<Tuple<string, string, StructuredConstructKind>, StructuredConstruct>();
                foreach (var c in metadata.Origins.Constructs)
                {
                    Check(); var key = Tuple.Create(c.OwnerId, c.DeclarationKey, c.Kind);
                    if (declaredConstructs.ContainsKey(key)) Error("InvalidConfiguration", "A declaration has at most one construct of each kind.", c.Id, c.Source);
                    else declaredConstructs.Add(key, c);
                }
                if (findings.Count != 0) return findings;
                // Index the complete evaluation set before interpreting paired
                // Repeat/Select declarations; canonical row order has no meaning.
                foreach (var e in metadata.Configuration.Evaluations) { Check(); if (e.ConstructId == null || evaluations.ContainsKey(e.ConstructId)) Error("DuplicateMetadataId", "Every construct has one actual evaluation.", e.ConstructId); else evaluations.Add(e.ConstructId, e); }
                if (!new HashSet<string>(constructs.Keys, StringComparer.Ordinal).SetEquals(evaluations.Keys)) Error("InvalidConfiguration", "Construct definitions and evaluations must match exactly.");
                if (findings.Count != 0) return findings;
                foreach (var c in metadata.Origins.Constructs.Where(c => c.Kind == StructuredConstructKind.Repeat))
                {
                    Check(); StructuredConstruct selection;
                    if (declaredConstructs.TryGetValue(Tuple.Create(c.OwnerId, c.DeclarationKey, StructuredConstructKind.Select), out selection) && evaluations[selection.Id].Condition == false) inactiveRepeats.Add(c.Id);
                }
                foreach (var e in metadata.Configuration.Evaluations) Evaluation(e);
                if (findings.Count != 0) return findings;
                foreach (var c in metadata.Origins.Contexts) { Register(c.Id, "Context"); if (c.Id != null && !contexts.ContainsKey(c.Id)) contexts.Add(c.Id, c); }
                foreach (var c in metadata.Origins.Contexts) Context(c);
                if (findings.Count != 0) return findings;
                foreach (var o in metadata.Origins.Elements)
                {
                    Register(o.Id, "Origin", o.Source);
                    if (o.ElementId == null || origins.ContainsKey(o.ElementId)) Error("DuplicateMetadataId", "Every element has one exact origin.", o.ElementId, o.Source);
                    else origins.Add(o.ElementId, o);
                    if (!M17) Origin(o);
                }
                if (M17)
                {
                    var instanceIds = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var instance in instances.Values) { Check(); instanceIds.Add(instance.Instance, instance.Id); }
                    foreach (var origin in metadata.Origins.Elements) Origin(origin, instanceIds);
                }
                if (!new HashSet<string>(elements.Keys.Concat(aggregates.Keys), StringComparer.Ordinal).SetEquals(origins.Keys)) Error("InvalidOrigin", "Origin closure must cover exactly the executable elements and aggregates.");
                foreach (var a in metadata.Aggregates)
                { StructuredElementOrigin origin; if (!origins.TryGetValue(a.Id, out origin) || origin.Id != a.OriginId || !StructuredProfiles.SameSource(origin.Source, a.Source)) Error("InvalidOrigin", "Aggregate origin does not bind its exact declaration.", a.Id, a.Source); }
                if (findings.Count != 0) return findings;
                OriginClosure();
                Metadata();
                if (arrayCount > limits.MaxArrayLength) Error("ResourceLimit", "Aggregate active array/repeat length exceeds its cap.");
                if ((metadata.Aggregates.Any(a => a.ArrayLength == 0) || evaluations.Values.Any(e => e.Count == 0)) && !model.Storage.Any(s => s.Kind == IrStorageKind.Output)) Error("InvalidAggregate", "Zero elaboration requires an otherwise observable driven parent.");
                return findings;
            }
            private static bool ValidLimits(StructuredLimits l, bool extended, bool nativeHierarchy, bool resolved, bool largeMemory)
                => l.MaxWidth > 0 && l.MaxWidth <= 1048576 &&
                    (nativeHierarchy ? l.HasM17HierarchyBounds :
                    l.MaxInstances > 0 && l.MaxInstances <= (resolved ? MultiClockMetadata.MaximumResolvedInstances : 256) && l.MaxHierarchyDepth > 0 && l.MaxHierarchyDepth <= 32 && l.MaxArrayLength >= 0 && l.MaxArrayLength <= 256) && l.MaxExpansionWork > 0 && l.MaxExpansionWork <= (resolved ? 67108864 : extended ? 1000000 : 100000) && l.MaxElements > 0 && l.MaxElements <= 100000 && l.MaxDepth > 0 && l.MaxDepth <= 128 && l.MaxCanonicalCharacters > 0 && l.MaxCanonicalCharacters <= (extended ? 67108864 : 16777216) && l.MaxRuntimeWork > 0 && l.MaxRuntimeWork <= (extended ? 1000000000 : 10000000) && l.MaxStoredBits > 0 && l.MaxStoredBits <= (largeMemory ? MemoryLimits.MaximumNativeStoredBits : 4194304);
            private void Type(StructuredTypeDefinition t)
            {
                Check(); if (!Text(t.DeclarationKey) || t.Id != StructuredIdentity.Type(t.DeclarationKey, t.ClosedTypeArguments) || t.ClosedTypeArguments.Any(a => !Text(a))) Error("InvalidMetadataIdentity", "Type identity must bind its declaration and ordered closed arguments.", t.Id, t.Source);
                if (!Enum.IsDefined(typeof(StructuredTypeKind), t.Kind)) { Error("InvalidTypeCatalog", "Unknown catalog type kind.", t.Id, t.Source); return; }
                if (!Physical(t.Type, t.Id)) return;
                if ((t.Source == null) == (t.TrustedApiIdentity == null)) Error("InvalidTypeCatalog", "Type requires exactly one real source or trusted API identity.", t.Id, t.Source);
                if (t.Source != null) Source(t.Source, t.Id);
                if (t.TrustedApiIdentity != null)
                {
                    var slash = t.TrustedApiIdentity.IndexOf('/');
                    if (!Text(t.TrustedApiIdentity) || slash <= 0 || slash != t.TrustedApiIdentity.LastIndexOf('/') || t.TrustedApiIdentity.IndexOf('\\') >= 0 || !t.TrustedApiIdentity.Substring(0, slash).All(c => char.IsLetterOrDigit(c) || c == '_' || c == '.' || c == '-')) Error("InvalidTypeCatalog", "Trusted identity names an actual assembly/member without a machine path.", t.Id);
                }
                if (t.Kind == StructuredTypeKind.Scalar)
                { if (t.EnumUnderlyingType != null || t.EnumMembers.Count != 0 || t.BundleMembers.Count != 0) Error("InvalidTypeCatalog", "Scalar catalog rows cannot carry aggregate/enum data.", t.Id); return; }
                if (t.Type.Domain != IrDomain.Bits4 || t.Type.Signed || t.Source == null) Error("InvalidTypeCatalog", "Enums/bundles require real source and unsigned packed Bits4 metadata.", t.Id, t.Source);
                if (t.Kind == StructuredTypeKind.Enum)
                {
                    if (!new[] { "System.SByte", "System.Byte", "System.Int16", "System.UInt16", "System.Int32", "System.UInt32", "System.Int64", "System.UInt64" }.Contains(t.EnumUnderlyingType, StringComparer.Ordinal) || t.BundleMembers.Count != 0) Error("InvalidTypeCatalog", "Enum has an unsupported underlying type or bundle fields.", t.Id);
                    int underlyingBits;
                    switch (t.EnumUnderlyingType)
                    {
                        case "System.SByte": underlyingBits = 7; break; case "System.Byte": underlyingBits = 8; break;
                        case "System.Int16": underlyingBits = 15; break; case "System.UInt16": underlyingBits = 16; break;
                        case "System.Int32": underlyingBits = 31; break; case "System.UInt32": underlyingBits = 32; break;
                        case "System.Int64": underlyingBits = 63; break; case "System.UInt64": underlyingBits = 64; break;
                        default: underlyingBits = 0; break;
                    }
                    var names = new HashSet<string>(StringComparer.Ordinal); var keys = new HashSet<string>(StringComparer.Ordinal); var values = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var m in t.EnumMembers)
                    { Check(); Source(m.Source, t.Id); if (!Identifier(m.Name) || !Text(m.Key) || !names.Add(m.Name) || !keys.Add(m.Key) || !values.Add(m.Encoding) || !Unsigned(m.Encoding, Math.Min(t.Type.Width, underlyingBits))) Error("InvalidTypeCatalog", "Enum encodings/names/keys must be unique, canonical and fit both packed width and CLR underlying type.", t.Id, m.Source); }
                }
                else
                {
                    if (t.EnumUnderlyingType != null || t.EnumMembers.Count != 0 || t.BundleMembers.Count == 0) Error("InvalidTypeCatalog", "Bundle requires only a nonempty member table.", t.Id);
                    long next = t.Type.Width; string previous = null; var keys = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var m in t.BundleMembers)
                    {
                        Check(); Source(m.Source, t.Id); StructuredTypeDefinition member;
                        if (!Identifier(m.Name) || !Text(m.Key) || !keys.Add(m.Key) || previous != null && StringComparer.Ordinal.Compare(previous, m.Name) >= 0) Error("InvalidTypeCatalog", "Bundle members must have unique keys and ordinal name order.", t.Id, m.Source);
                        if (!types.TryGetValue(m.TypeId ?? "", out member)) Error("DanglingMetadataReference", "Bundle member type is absent.", t.Id, m.Source);
                        else { if (member.Type != null && member.Type.Domain == IrDomain.Predicate) Error("InvalidTypeCatalog", "CLR Predicate cannot be a bundle value member.", t.Id, m.Source); next -= member.Type == null ? 0 : member.Type.Width; if (m.High != next + (member.Type == null ? 0 : member.Type.Width) - 1 || m.Low != next) Error("InvalidTypeCatalog", "Bundle intervals must completely and contiguously cover the packed width.", t.Id, m.Source); }
                        previous = m.Name;
                    }
                    if (next != 0) Error("InvalidTypeCatalog", "Bundle member widths do not sum to its packed width.", t.Id);
                }
            }
            private static bool Unsigned(string text, int width)
            {
                if (string.IsNullOrEmpty(text) || text.Length > 4096 || text.Length > 1 && text[0] == '0' || text.Any(c => c < '0' || c > '9')) return false;
                BigInteger value; return BigInteger.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value < (BigInteger.One << width);
            }
            private void TypeCycle(string id, HashSet<string> active, HashSet<string> seen, int depth)
            { Check(); StructuredTypeDefinition t; if (!types.TryGetValue(id ?? "", out t) || seen.Contains(id)) return; if (depth > limits.MaxDepth) { Error("ResourceLimit", "Type graph exceeds its depth cap.", id); return; } if (!active.Add(id)) { Error("InvalidTypeCatalog", "Recursive bundle graph is forbidden.", id); return; } foreach (var m in t.BundleMembers) TypeCycle(m.TypeId, active, seen, depth + 1); active.Remove(id); seen.Add(id); }
            private void NominalRelations()
            {
                foreach (var e in model.Expressions)
                {
                    Check(); var args = e.Arguments.Select(id => (IrExpression)elements[id]).ToArray(); var type = types[e.TypeId];
                    bool same = args.All(a => a.TypeId == e.TypeId); bool scalar = type.Kind == StructuredTypeKind.Scalar && args.All(a => types[a.TypeId].Kind == StructuredTypeKind.Scalar);
                    switch (e.Op)
                    {
                        case IrOp.Read: case IrOp.Q: case IrOp.Local: if (e.TypeId != StructuredProfiles.TypeId(elements[e.Target])) Error("NominalTypeMismatch", "Read/local must retain its target's exact nominal type.", e.Id, e.Source); break;
                        case IrOp.Not: case IrOp.And: case IrOp.Or: case IrOp.Xor: case IrOp.Add: case IrOp.Subtract:
                            if (!scalar || !same) Error("NominalTypeMismatch", "Scalar operation requires exact nominal operand/result types.", e.Id, e.Source); break;
                        case IrOp.LessThan: case IrOp.GreaterThanOrEqual:
                            if (!scalar || args[0].TypeId != args[1].TypeId) Error("NominalTypeMismatch", "Ordering requires matching scalar nominal operand types.", e.Id, e.Source); break;
                        case IrOp.MultiplyFull: case IrOp.MultiplyNarrow:
                            if (!scalar) Error("NominalTypeMismatch", "Multiplication accepts scalar bitvectors with explicit operand/result widths, never enums or bundles.", e.Id, e.Source); break;
                        case IrOp.ShiftLeft: case IrOp.LogicalShiftRight: case IrOp.ArithmeticShiftRight:
                            if (!scalar || e.TypeId != args[0].TypeId) Error("NominalTypeMismatch", "Shifts preserve the exact data type and use an independently typed scalar unsigned count.", e.Id, e.Source); break;
                        case IrOp.Equal: case IrOp.ExactEqual: if (args[0].TypeId != args[1].TypeId || type.Kind != StructuredTypeKind.Scalar) Error("NominalTypeMismatch", "Equality requires matching nominal operand types.", e.Id, e.Source); break;
                        case IrOp.Mux: if (args[1].TypeId != args[2].TypeId || e.TypeId != args[1].TypeId || types[args[0].TypeId].Kind != StructuredTypeKind.Scalar) Error("NominalTypeMismatch", "Mux branches/result must share the exact nominal type.", e.Id, e.Source); break;
                        case IrOp.AsSigned: case IrOp.AsUnsigned: if (!scalar || !type.ClosedTypeArguments.SequenceEqual(types[args[0].TypeId].ClosedTypeArguments, StringComparer.Ordinal)) Error("NominalTypeMismatch", "Reinterpretation preserves its actual width parameter.", e.Id, e.Source); break;
                        case IrOp.Slice: case IrOp.Concat: case IrOp.ZeroExtend: case IrOp.SignExtend: case IrOp.Truncate: case IrOp.Is0: case IrOp.Is1: case IrOp.IsX: case IrOp.IsZ: if (!scalar) Error("NominalTypeMismatch", "Explicit scalar operations cannot coerce nominal enums/bundles.", e.Id, e.Source); break;
                        case IrOp.BinaryToLogic4: case IrOp.BinaryToStdLogic9: case IrOp.Logic4ToBinary: case IrOp.Logic4ToStdLogic9: case IrOp.StdLogic9ToBinary: case IrOp.StdLogic9ToLogic4:
                            var source = types[args[0].TypeId];
                            if (!scalar || source.ClosedTypeArguments.Count != type.ClosedTypeArguments.Count || source.ClosedTypeArguments.Count > 1 ||
                                !source.ClosedTypeArguments.SequenceEqual(type.ClosedTypeArguments, StringComparer.Ordinal) ||
                                source.ClosedTypeArguments.Count == 0 && (args[0].Type.Width != 1 || e.Type.Width != 1) ||
                                (args[0].Type.Domain == IrDomain.Bits4 || e.Type.Domain == IrDomain.Bits4) && source.ClosedTypeArguments.Count != 1)
                                Error("NominalTypeMismatch", "A boundary preserves scalar/vector shape and its exact one closed width argument; enums/bundles/signed carriers are excluded.", e.Id, e.Source);
                            break;
                    }
                }
                foreach (var p in model.Processes) StatementTypes(p.Body, 0);
                foreach (var c in model.Connections) if (StructuredProfiles.TypeId(elements[c.From]) != StructuredProfiles.TypeId(elements[c.To])) Error("NominalTypeMismatch", "Connections preserve the exact nominal port type.", c.Id, c.Source);
            }
            private void StatementTypes(IEnumerable<IrStatement> body, int depth)
            { if (depth > limits.MaxDepth) { Error("ResourceLimit", "Statement graph exceeds its effective depth."); return; } foreach (var s in body) { Check(); if (s.Kind != IrStatementKind.If && s.Kind != IrStatementKind.Release && StructuredProfiles.TypeId(elements[s.Target]) != StructuredProfiles.TypeId(elements[s.Value])) Error("NominalTypeMismatch", "Writes preserve the destination's exact nominal type.", s.Id, s.Source); StatementTypes(s.WhenTrue, depth + 1); StatementTypes(s.WhenFalse, depth + 1); } }
            private int ExpressionHeight(string id, Dictionary<string, int> heights)
            { Check(); int height; if (heights.TryGetValue(id, out height)) return height; var expression = (IrExpression)elements[id]; height = expression.Arguments.Count == 0 ? 0 : expression.Arguments.Max(a => ExpressionHeight(a, heights)) + 1; if (height > limits.MaxDepth) Error("ResourceLimit", "Expression graph exceeds its effective depth.", id, expression.Source); heights.Add(id, height); return height; }
            private sealed class Leaf { internal string Path, Type; internal int High, Low; }
            private void Flatten(string typeId, string path, int offset, List<Leaf> output, int depth)
            { Check(); if (depth > limits.MaxDepth || output.Count >= limits.MaxElements) { Error("ResourceLimit", "Aggregate expansion exceeds its finite cap.", typeId); return; } var type = types[typeId]; if (type.Kind != StructuredTypeKind.Bundle) { output.Add(new Leaf { Path = path, Type = typeId, High = offset + type.Type.Width - 1, Low = offset }); return; } foreach (var member in type.BundleMembers) Flatten(member.TypeId, path.Length == 0 ? member.Name : path + "." + member.Name, offset + member.Low, output, depth + 1); }
            private void Aggregate(StructuredAggregate a)
            {
                Check(); Source(a.Source, a.Id); IrInstance owner; StructuredTypeDefinition type;
                if (!instances.TryGetValue(a.InstanceId ?? "", out owner) || !types.TryGetValue(a.TypeId ?? "", out type)) { Error("DanglingMetadataReference", "Aggregate instance/type is absent.", a.Id, a.Source); return; }
                if (!Text(a.DeclarationKey) || a.Id != StructuredIdentity.Aggregate(owner.Instance, a.DeclarationKey) || !Enum.IsDefined(typeof(StructuredAggregateKind), a.Kind)) Error("InvalidMetadataIdentity", "Aggregate identity must bind its actual field/instance.", a.Id, a.Source);
                int count = 1;
                if (a.Kind == StructuredAggregateKind.Scalar)
                { if (a.ArrayLength.HasValue || a.Indices.Count != 0) Error("InvalidAggregate", "Scalar aggregates cannot carry array indices.", a.Id, a.Source); }
                else
                {
                    if (!a.ArrayLength.HasValue || a.ArrayLength < 0) { Error("InvalidAggregate", "Array length is invalid.", a.Id, a.Source); return; }
                    if (a.ArrayLength > limits.MaxArrayLength) { Error("ResourceLimit", "Array length exceeds the selected aggregate budget.", a.Id, a.Source); return; }
                    count = a.ArrayLength.Value; arrayCount += count;
                    if (!a.Indices.SequenceEqual(Enumerable.Range(0, count))) Error("InvalidAggregate", "Storage arrays retain the exact 0..length-1 index set.", a.Id, a.Source);
                }
                var expected = new List<Leaf>(); Flatten(a.TypeId, "", 0, expected, 0);
                if ((long)count * expected.Count != a.Leaves.Count) { Error("InvalidAggregate", "Aggregate is missing or duplicates packed leaves.", a.Id, a.Source); return; }
                int at = 0;
                for (int index = 0; index < count; index++) foreach (var spec in expected)
                {
                    Check(); var leaf = a.Leaves[at++]; IrElement storage;
                    if (leaf.AggregateId != a.Id || leaf.MemberPath != spec.Path || leaf.TypeId != spec.Type || leaf.High != spec.High || leaf.Low != spec.Low || leaf.Index != (a.Kind == StructuredAggregateKind.Array ? (int?)index : null)) Error("InvalidAggregate", "Leaf index/member/type/interval differs from the complete packed layout.", a.Id, a.Source);
                    if (!elements.TryGetValue(leaf.StorageId ?? "", out storage) || !(storage is IrStorage) || storage.Instance != owner.Instance || StructuredProfiles.TypeId(storage) != leaf.TypeId) Error("DanglingMetadataReference", "Aggregate leaf must bind exact executable storage in its instance.", a.Id, a.Source);
                    else if (leaves.ContainsKey(leaf.StorageId)) Error("InvalidAggregate", "Storage is owned by more than one aggregate leaf.", a.Id, a.Source); else leaves.Add(leaf.StorageId, leaf);
                }
            }
            private HashSet<string> References<T>(IEnumerable<string> references, IReadOnlyDictionary<string, T> candidates, string kind, string id)
            {
                // Candidate dictionaries were already registered and charged once.
                // Each actual reference pays for its lookup and duplicate check;
                // rebuilding the complete candidate set per origin is unnecessary.
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var reference in references)
                {
                    Check();
                    if (reference == null || !candidates.ContainsKey(reference)) Error("DanglingMetadataReference", "Missing " + kind + " reference.", id);
                    else if (!seen.Add(reference)) Error("DuplicateMetadataId", "Repeated " + kind + " reference.", id);
                }
                return seen;
            }
            private void Binding(StructuredBinding b)
            {
                Check(); Source(b.Source, b.Id); IrInstance owner;
                if (!instances.TryGetValue(b.OwnerId ?? "", out owner)) Error("DanglingMetadataReference", "Binding owner instance is absent.", b.Id, b.Source);
                else if (!Text(b.DeclarationKey) || b.Id != StructuredIdentity.Binding(owner.Instance, b.DeclarationKey)) Error("InvalidMetadataIdentity", "Binding identity must bind its actual owner/declaration.", b.Id, b.Source);
                if (!Identifier(b.Name) || !Enum.IsDefined(typeof(StructuredBindingKind), b.Kind)) Error("InvalidConfiguration", "Binding name/kind is invalid.", b.Id, b.Source);
                References(b.Dependencies, bindingReferences, "dependency binding", b.Id);
                BigInteger number = BigInteger.Zero; bool integer = b.Value != null && b.Value.Length <= 4096 && BigInteger.TryParse(b.Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out number) && number.ToString(CultureInfo.InvariantCulture) == b.Value;
                if (b.Kind == StructuredBindingKind.Width && (!integer || !int.TryParse(b.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var width) || width < 1 || width > limits.MaxWidth || !Text(b.ArgumentDeclaration) || b.TypeId != null)) Error("InvalidConfiguration", "Width binding requires its real argument declaration and positive exact width.", b.Id, b.Source);
                if (b.Kind == StructuredBindingKind.Integer && (!integer || number < long.MinValue || number > ulong.MaxValue || b.TypeId != null || b.ArgumentDeclaration != null)) Error("InvalidConfiguration", "Integral binding must be canonical admitted CLR integral constant data.", b.Id, b.Source);
                if (b.Kind == StructuredBindingKind.Boolean && (b.Value != "true" && b.Value != "false" || b.TypeId != null || b.ArgumentDeclaration != null)) Error("InvalidConfiguration", "Boolean binding must be exact constant data.", b.Id, b.Source);
                // Kind=String and an absent value attribute is the typed null
                // constant; empty text and the literal "null" remain distinct.
                if (b.Kind == StructuredBindingKind.String && (b.Value != null && b.Value.Any(c => char.IsControl(c) && c != '\t' && c != '\r' && c != '\n') || b.TypeId != null || b.ArgumentDeclaration != null)) Error("InvalidConfiguration", "String binding must be representable constant data.", b.Id, b.Source);
                if (b.Kind == StructuredBindingKind.Enum || b.Kind == StructuredBindingKind.Type)
                {
                    StructuredTypeDefinition t; if (!types.TryGetValue(b.TypeId ?? "", out t)) Error("DanglingMetadataReference", "Nominal binding type is absent.", b.Id, b.Source);
                    else if (b.Kind == StructuredBindingKind.Enum && (t.Kind != StructuredTypeKind.Enum || !t.EnumMembers.Any(m => m.Encoding == b.Value)) || b.Kind == StructuredBindingKind.Type && (b.Value != null || !Text(b.ArgumentDeclaration))) Error("InvalidConfiguration", "Nominal binding value disagrees with its type.", b.Id, b.Source);
                }
            }
            private void DependencyCycle(string id, HashSet<string> active, int depth)
            { Check(); object value; if (!bindingReferences.TryGetValue(id ?? "", out value)) return; if (depth > limits.MaxDepth) { Error("ResourceLimit", "Binding graph exceeds its depth cap.", id); return; } if (!active.Add(id)) { Error("InvalidConfiguration", "Binding dependency cycle.", id); return; } var b = value as StructuredBinding; foreach (var dependency in b != null ? b.Dependencies : ((MemoryDepthBinding)value).Dependencies) DependencyCycle(dependency, active, depth + 1); active.Remove(id); }
            private void Construct(StructuredConstruct c)
            { Source(c.Source, c.Id); IrInstance owner; if (!instances.TryGetValue(c.OwnerId ?? "", out owner)) Error("DanglingMetadataReference", "Construct owner is absent.", c.Id, c.Source); else if (!Text(c.DeclarationKey) || !Identifier(c.Label) || !Enum.IsDefined(typeof(StructuredConstructKind), c.Kind) || c.Id != StructuredIdentity.Construct(owner.Instance, c.DeclarationKey, c.Kind, c.Label)) Error("InvalidMetadataIdentity", "Construct must bind its actual field/kind/label.", c.Id, c.Source); }
            private void Evaluation(StructuredConstructEvaluation e)
            {
                Check(); StructuredConstruct c; if (!constructs.TryGetValue(e.ConstructId ?? "", out c)) { Error("DanglingMetadataReference", "Evaluation construct is absent.", e.ConstructId); return; }
                References(e.BindingIds, bindingReferences, "construct binding", c.Id);
                if (e.Compact)
                {
                    CompactRange(c, e);
                    return;
                }
                if (c.Kind == StructuredConstructKind.Select)
                { if (!e.Condition.HasValue || e.Start.HasValue || e.Count.HasValue || e.Step.HasValue || e.End.HasValue || e.Indices.Count != 0 || e.SelectedBranch != (e.Condition == true ? c.Label : null)) Error("InvalidConfiguration", "Selection must retain its exact condition and selected branch.", c.Id, c.Source); return; }
                bool inactive = inactiveRepeats.Contains(c.Id);
                if (!e.Start.HasValue || !e.Count.HasValue || !e.Step.HasValue || e.Count < 0 || e.Step == 0 || e.Condition.HasValue || e.SelectedBranch != null ||
                    (inactive ? e.Indices.Count != 0 : e.Count != e.Indices.Count || e.Count > limits.MaxExpansionWork))
                { Error("InvalidConfiguration", "Range evaluation requires finite exact bounds/indices.", c.Id, c.Source); return; }
                if (c.Kind == StructuredConstructKind.Repeat && !inactive) arrayCount += e.Count.Value;
                if (c.Kind == StructuredConstructKind.Array && (e.Start != 0 || e.Step != 1 || e.End.HasValue)) Error("InvalidConfiguration", "Array evaluation must retain its canonical index range.", c.Id, c.Source);
                if (c.Kind != StructuredConstructKind.ProcessLoop && e.End.HasValue || c.Kind == StructuredConstructKind.ProcessLoop && !e.End.HasValue) Error("InvalidConfiguration", "Only process loops require an exclusive end bound.", c.Id, c.Source);
                if (inactive)
                {
                    // An unselected field retains its literal metadata without
                    // expanding or spending active capacity. Int32 inputs make
                    // this last-index calculation safe in Int64 even at extremes.
                    long last = (long)e.Start.Value + (long)Math.Max(0, e.Count.Value - 1) * e.Step.Value;
                    if (last < int.MinValue || last > int.MaxValue) Error("InvalidConfiguration", "Inactive repeat arithmetic overflows Int32.", c.Id, c.Source);
                    return;
                }
                try
                {
                    int value = e.Start.Value;
                    for (int i = 0; i < e.Count.Value; i++)
                    { Check(); if (e.Indices[i] != value || c.Kind == StructuredConstructKind.ProcessLoop && !(e.Step > 0 ? value < e.End : value > e.End)) Error("InvalidConfiguration", "Range index differs from checked bound evaluation.", c.Id, c.Source); if (i + 1 < e.Count.Value || c.Kind == StructuredConstructKind.ProcessLoop) value = checked(value + e.Step.Value); }
                    if (c.Kind == StructuredConstructKind.ProcessLoop && (e.Step > 0 ? value < e.End : value > e.End)) Error("InvalidConfiguration", "Process loop omitted required iterations.", c.Id, c.Source);
                }
                catch (OverflowException) { Error("InvalidConfiguration", "Range arithmetic overflows Int32.", c.Id, c.Source); }
            }
            private void CompactRange(StructuredConstruct construct, StructuredConstructEvaluation evaluation)
            {
                if (!M17 || construct.Kind != StructuredConstructKind.ProcessLoop || !evaluation.Start.HasValue || !evaluation.End.HasValue ||
                    !evaluation.Step.HasValue || evaluation.Step == 0 || !evaluation.Count.HasValue || evaluation.Count <= 0 ||
                    evaluation.Count > StructuredConstructEvaluation.MaximumCompactIterations || evaluation.Indices.Count != 0 ||
                    evaluation.Condition.HasValue || evaluation.SelectedBranch != null)
                { Error("InvalidConfiguration", "Compact process loops require complete finite range bounds.", construct.Id, construct.Source); return; }
                long start = evaluation.Start.Value, end = evaluation.End.Value, step = evaluation.Step.Value;
                long distance = step > 0 ? end - start : start - end;
                long magnitude = Math.Abs(step);
                long count = distance > 0 ? (distance + magnitude - 1) / magnitude : 0;
                long after = start + count * step;
                if (count != evaluation.Count.Value || after < int.MinValue || after > int.MaxValue)
                    Error("InvalidConfiguration", "Compact process loop count or final Int32 update differs from its bounds.", construct.Id, construct.Source);
            }
            private void Context(StructuredOriginContext c)
            {
                Check(); StructuredConstruct definition; StructuredConstructEvaluation evaluation;
                if (!constructs.TryGetValue(c.ConstructId ?? "", out definition) || !evaluations.TryGetValue(c.ConstructId ?? "", out evaluation)) { Error("DanglingMetadataReference", "Context construct/evaluation is absent.", c.Id); return; }
                if (c.Id != StructuredIdentity.Context(c.ConstructId, c.ParentContextId, c.Index, c.SelectedBranch)) Error("InvalidMetadataIdentity", "Context identity differs from its actual parent/index/branch.", c.Id);
                References(c.BindingIds, bindingReferences, "context binding", c.Id);
                if (definition.Kind == StructuredConstructKind.Select)
                { if (evaluation.Condition != true || c.Index.HasValue || c.SelectedBranch != evaluation.SelectedBranch) Error("InvalidOrigin", "An inactive selection cannot own a live context.", c.Id); }
                else if (evaluation.Compact)
                { if (c.Index.HasValue || c.SelectedBranch != StructuredConstructEvaluation.CompactContextBranch) Error("InvalidOrigin", "Compact origin must describe the entire range.", c.Id); }
                else if (inactiveRepeats.Contains(definition.Id) || !c.Index.HasValue || !evaluation.Indices.Contains(c.Index.Value) || c.SelectedBranch != null) Error("InvalidOrigin", "Context index is not an actual evaluated iteration.", c.Id);
                var current = c; var seen = new HashSet<string>(StringComparer.Ordinal);
                long logicalIterations = 1;
                while (current != null)
                {
                    Check();
                    if (!seen.Add(current.Id)) { Error("InvalidOrigin", "Context parent cycle.", c.Id); break; }
                    if (seen.Count > limits.MaxDepth) { Error("ResourceLimit", "Origin contexts exceed the depth cap.", c.Id); break; }
                    if (evaluation.Compact && evaluations.TryGetValue(current.ConstructId, out var ancestor) && ancestor.Compact && ancestor.Count > 0)
                    {
                        logicalIterations *= ancestor.Count.Value;
                        if (logicalIterations > StructuredConstructEvaluation.MaximumCompactIterations)
                        { Error("ResourceLimit", "Nested compact loop product exceeds its finite range.", c.Id); break; }
                    }
                    if (current.ParentContextId == null) break;
                    if (!contexts.TryGetValue(current.ParentContextId, out current)) { Error("DanglingMetadataReference", "Context parent is absent.", c.Id); break; }
                }
            }
            private void Origin(StructuredElementOrigin o, IReadOnlyDictionary<string, string> instanceIds = null)
            {
                Check(); Source(o.Source, o.Id); IrElement element; StructuredAggregate aggregate = null; string instance;
                if (elements.TryGetValue(o.ElementId ?? "", out element))
                { instance = element.Instance; if (o.DeclarationKey != element.Key || !StructuredProfiles.SameSource(o.Source, element.Source)) Error("InvalidOrigin", "Element origin must retain its exact original source/declaration.", o.Id, o.Source); }
                else if (aggregates.TryGetValue(o.ElementId ?? "", out aggregate))
                { instance = instances.ContainsKey(aggregate.InstanceId) ? instances[aggregate.InstanceId].Instance : ""; if (o.DeclarationKey != aggregate.DeclarationKey || !StructuredProfiles.SameSource(o.Source, aggregate.Source)) Error("InvalidOrigin", "Aggregate origin must retain its exact original source/declaration.", o.Id, o.Source); }
                else { Error("DanglingMetadataReference", "Origin element is absent.", o.Id, o.Source); return; }
                if (o.Id != StructuredIdentity.Origin(o.ElementId, o.DeclarationKey)) Error("InvalidMetadataIdentity", "Origin logical identity is inconsistent.", o.Id, o.Source);
                var actualBindings = References(o.BindingIds, bindingReferences, "origin binding", o.Id);
                if (instanceIds != null)
                {
                    // Reuse the validated membership set while this origin is in scope.
                    // The owner index is complete even when its row comes later.
                    var owner = BindingOwner(element, aggregate, instanceIds);
                    if (owner != null && origins.TryGetValue(owner, out var ownerOrigin))
                        CheckBindingPrefix(ownerOrigin, o, actualBindings);
                }
                References(o.ContextIds, contexts, "origin context", o.Id);
                // Connections are declared in the containing module while their
                // actual endpoints can enter a generated child. One real endpoint
                // must justify the complete structural prefix, never a mixture
                // of unrelated endpoint/sibling contexts.
                var connection = element as IrConnection;
                if (connection != null) instance = ConnectionContextInstance(connection, o, instance);
                string parent = null;
                foreach (var contextId in o.ContextIds)
                {
                    Check(); StructuredOriginContext context; StructuredConstruct construct;
                    if (!contexts.TryGetValue(contextId ?? "", out context) || !constructs.TryGetValue(context.ConstructId, out construct)) continue;
                    var owner = instances[construct.OwnerId].Instance;
                    if (context.ParentContextId != parent || !Under(instance, owner)) Error("InvalidOrigin", "Origin contexts must be ordered outer-to-inner and belong to the actual instance ancestry.", o.Id, o.Source);
                    if ((construct.Kind == StructuredConstructKind.Repeat || construct.Kind == StructuredConstructKind.Select) && !StructuralContext(instance, owner, construct, context)) Error("InvalidOrigin", "Structural origin disagrees with its actual generated instance block/index/branch.", o.Id, o.Source);
                    if (construct.Kind == StructuredConstructKind.Array)
                    {
                        StructuredAggregateLeaf leaf; StructuredAggregate array;
                        if (!(element is IrStorage) || !leaves.TryGetValue(o.ElementId, out leaf) || !aggregates.TryGetValue(leaf.AggregateId, out array) || array.Kind != StructuredAggregateKind.Array || array.InstanceId != construct.OwnerId || array.DeclarationKey != construct.DeclarationKey || leaf.Index != context.Index) Error("InvalidOrigin", "Array context must address an actual storage leaf at its declared index.", o.Id, o.Source);
                    }
                    if (construct.Kind == StructuredConstructKind.ProcessLoop && !(element is IrExpression) && !(element is IrLocal) && !(element is IrStatement)) Error("InvalidOrigin", "Process-loop contexts cannot invent instances, processes, storage or connections.", o.Id, o.Source);
                    parent = context.Id;
                }
                if (o.AggregateId != null)
                {
                    StructuredAggregateLeaf leaf;
                    if (!aggregates.ContainsKey(o.AggregateId) || o.ElementId == o.AggregateId && o.MemberPath != "" || o.ElementId != o.AggregateId && (!leaves.TryGetValue(o.ElementId, out leaf) || leaf.AggregateId != o.AggregateId || leaf.MemberPath != o.MemberPath)) Error("InvalidOrigin", "Origin aggregate/member address does not match its actual leaf.", o.Id, o.Source);
                }
                else if (o.MemberPath != null || leaves.ContainsKey(o.ElementId)) Error("InvalidOrigin", "Every storage leaf retains its aggregate/member origin address.", o.Id, o.Source);
            }
            private static string IndexText(int index) => index < 0 ? "n" + (-(long)index).ToString(CultureInfo.InvariantCulture) : "p" + index.ToString(CultureInfo.InvariantCulture);
            private string ConnectionContextInstance(IrConnection connection, StructuredElementOrigin origin, string declaredInstance)
            {
                foreach (var endpointId in new[] { connection.From, connection.To })
                {
                    Check(); IrElement endpoint;
                    if (!elements.TryGetValue(endpointId, out endpoint) || !(endpoint is IrStorage) || !Under(endpoint.Instance, declaredInstance)) continue;
                    bool matches = true;
                    foreach (var id in origin.ContextIds)
                    {
                        Check(); StructuredOriginContext context; StructuredConstruct construct;
                        if (!contexts.TryGetValue(id ?? "", out context) || !constructs.TryGetValue(context.ConstructId, out construct)) { matches = false; break; }
                        if ((construct.Kind == StructuredConstructKind.Repeat || construct.Kind == StructuredConstructKind.Select) && !StructuralContext(endpoint.Instance, instances[construct.OwnerId].Instance, construct, context)) { matches = false; break; }
                    }
                    if (matches) return endpoint.Instance;
                }
                return declaredInstance;
            }
            private static bool StructuralContext(string instance, string owner, StructuredConstruct construct, StructuredOriginContext context)
            {
                if (instance == owner || !Under(instance, owner)) return false;
                var tail = instance.Substring(owner.Length + 1); var slash = tail.IndexOf('/'); var segment = slash < 0 ? tail : tail.Substring(0, slash);
                if (construct.Kind == StructuredConstructKind.Select) return segment.EndsWith("~s~" + context.SelectedBranch, StringComparison.Ordinal);
                if (!context.Index.HasValue) return false;
                var marker = "~b~" + construct.Label + "~i~" + IndexText(context.Index.Value); int at = segment.IndexOf(marker, StringComparison.Ordinal);
                if (at < 0) return false;
                var suffix = segment.Substring(at + marker.Length);
                return suffix.Length == 0 || suffix.StartsWith("~s~", StringComparison.Ordinal);
            }
            private void OriginClosure()
            {
                foreach (var element in elements.Values)
                {
                    Check(); var origin = origins[element.Id]; var owner = model.Instances.Single(i => i.Instance == element.Instance); var ownerOrigin = origins[owner.Id];
                    if (!(element is IrInstance) && !origin.ContextIds.Take(ownerOrigin.ContextIds.Count).SequenceEqual(ownerOrigin.ContextIds, StringComparer.Ordinal)) Error("InvalidOrigin", "Every element retains its instance's complete structural origin prefix.", origin.Id, origin.Source);
                    if (MemoryProfile && !M17 && !(element is IrInstance)) BindingPrefix(ownerOrigin, origin);
                    if (!(element is IrInstance) || element.Instance == model.Root) continue;
                    int slash = element.Instance.LastIndexOf('/'); var parent = model.Instances.Single(i => i.Instance == element.Instance.Substring(0, slash)); var parentOrigin = origins[parent.Id];
                    if (!origin.ContextIds.Take(parentOrigin.ContextIds.Count).SequenceEqual(parentOrigin.ContextIds, StringComparer.Ordinal)) Error("InvalidOrigin", "Child instances retain the full parent context prefix.", origin.Id, origin.Source);
                    if (MemoryProfile && !M17) BindingPrefix(parentOrigin, origin);
                    var parts = element.Instance.Substring(slash + 1).Split('~'); int at = 1;
                    if (!Identifier(parts[0])) { Error("InvalidOrigin", "Instance segment has no bound identifier.", origin.Id, origin.Source); continue; }
                    if (parts.Length > at && parts[at] == "b")
                    {
                        if (parts.Length < at + 4 || !Identifier(parts[at + 1]) || parts[at + 2] != "i") { Error("InvalidOrigin", "Generated repeat segment is malformed.", origin.Id, origin.Source); continue; }
                        var label = parts[at + 1]; var index = parts[at + 3];
                        if (!origin.ContextIds.Any(id => contexts[id].Index.HasValue && IndexText(contexts[id].Index.Value) == index && constructs[contexts[id].ConstructId].Kind == StructuredConstructKind.Repeat && constructs[contexts[id].ConstructId].OwnerId == parent.Id && constructs[contexts[id].ConstructId].Label == label)) Error("InvalidOrigin", "Generated repeat instance lacks its actual repeat/index origin.", origin.Id, origin.Source);
                        at += 4;
                    }
                    if (parts.Length > at && parts[at] == "s")
                    {
                        if (parts.Length < at + 2 || !Identifier(parts[at + 1])) { Error("InvalidOrigin", "Selected instance segment is malformed.", origin.Id, origin.Source); continue; }
                        var branch = parts[at + 1];
                        if (!origin.ContextIds.Any(id => contexts[id].SelectedBranch == branch && constructs[contexts[id].ConstructId].Kind == StructuredConstructKind.Select && constructs[contexts[id].ConstructId].OwnerId == parent.Id)) Error("InvalidOrigin", "Selected instance lacks its actual selected-branch origin.", origin.Id, origin.Source);
                        at += 2;
                    }
                    if (at != parts.Length) Error("InvalidOrigin", "Unknown generated instance suffix.", origin.Id, origin.Source);
                }
                foreach (var aggregate in aggregates.Values)
                {
                    Check(); var origin = origins[aggregate.Id]; var ownerOrigin = origins[aggregate.InstanceId];
                    if (!origin.ContextIds.Take(ownerOrigin.ContextIds.Count).SequenceEqual(ownerOrigin.ContextIds, StringComparer.Ordinal)) Error("InvalidOrigin", "Every aggregate retains its instance's complete structural origin prefix.", origin.Id, origin.Source);
                    if (MemoryProfile && !M17) BindingPrefix(ownerOrigin, origin);
                    if (aggregate.Kind != StructuredAggregateKind.Array) continue;
                    Check(); var declarations = constructs.Values.Where(c => c.Kind == StructuredConstructKind.Array && c.OwnerId == aggregate.InstanceId && c.DeclarationKey == aggregate.DeclarationKey).ToArray();
                    if (declarations.Length != 1 || !evaluations.ContainsKey(declarations[0].Id) || evaluations[declarations[0].Id].Count != aggregate.ArrayLength)
                    { Error("InvalidOrigin", "Every array retains its exact source construct and evaluated length.", aggregate.Id, aggregate.Source); continue; }
                    var construct = declarations[0];
                    foreach (var leaf in aggregate.Leaves)
                    { Check(); if (!origins[leaf.StorageId].ContextIds.Any(id => contexts[id].ConstructId == construct.Id && contexts[id].Index == leaf.Index)) Error("InvalidOrigin", "Array leaf lacks its actual source-index context.", leaf.StorageId, aggregate.Source); }
                }
            }
            private string BindingOwner(IrElement element, StructuredAggregate aggregate, IReadOnlyDictionary<string, string> instanceIds)
            {
                if (element == null) return aggregate.InstanceId;
                if (!(element is IrInstance)) return instanceIds[element.Instance];
                if (element.Instance == model.Root) return null;
                int parentEnd = element.Instance.LastIndexOf('/');
                return instanceIds[element.Instance.Substring(0, parentEnd)];
            }
            private void BindingPrefix(StructuredElementOrigin owner, StructuredElementOrigin origin)
            {
                var actual = new HashSet<string>(StringComparer.Ordinal);
                foreach (var id in origin.BindingIds) { Check(); actual.Add(id); }
                CheckBindingPrefix(owner, origin, actual);
            }
            private void CheckBindingPrefix(StructuredElementOrigin owner, StructuredElementOrigin origin, HashSet<string> actual)
            {
                foreach (var id in owner.BindingIds)
                { Check(); if (!actual.Contains(id)) Error("InvalidOrigin", "Every M16 element/aggregate retains its complete actual instance/parent binding closure.", origin.Id, origin.Source); }
            }
            private IrStorage Port(string id, string owner, IrStorageKind kind, bool logic, string at)
            { Check(); IrElement element; if (id == null || !elements.TryGetValue(id, out element) || !(element is IrStorage) || !instances.ContainsKey(owner) || element.Instance != instances[owner].Instance || ((IrStorage)element).Kind != kind || logic && !((IrStorage)element).Type.Equals(IrType.Logic)) { Error("InvalidConfiguration", "Metadata control/port must resolve its exact owner, direction and type.", at); return null; } return (IrStorage)element; }
            private void Controls(string owner, string clock, string reset, string enable, string stall, string abort, bool required, string at)
            { if (required || clock != null) Port(clock, owner, IrStorageKind.Input, true, at); if (required || reset != null) Port(reset, owner, IrStorageKind.Input, true, at); if (enable != null) Port(enable, owner, IrStorageKind.Input, true, at); if (stall != null) Port(stall, owner, IrStorageKind.Input, true, at); if (abort != null) Port(abort, owner, IrStorageKind.Input, true, at); }
            private IEnumerable<string> BundlePaths(string typeId, string prefix = "", int depth = 0)
            {
                Check();
                if (depth > limits.MaxDepth) { Error("ResourceLimit", "Bundle metadata expansion exceeds the effective depth cap.", typeId); yield break; }
                var type = types[typeId];
                if (prefix.Length == 0 || type.Kind == StructuredTypeKind.Bundle) yield return prefix;
                if (type.Kind != StructuredTypeKind.Bundle) yield break;
                foreach (var member in type.BundleMembers)
                    foreach (var path in BundlePaths(member.TypeId, prefix.Length == 0 ? member.Name : prefix + "." + member.Name, depth + 1)) yield return path;
            }
            private bool StreamValue(string address, string owner, List<string> storage, string at)
            {
                // A derived address names an existing complete value/sub-bundle,
                // never additional storage or a second aggregate owning its leaves.
                foreach (var aggregate in aggregates.Values)
                {
                    foreach (int? index in aggregate.Kind == StructuredAggregateKind.Scalar ? new int?[] { null } : aggregate.Indices.Select(i => (int?)i))
                    foreach (var path in BundlePaths(aggregate.TypeId))
                    {
                        Check();
                        if (address != StructuredIdentity.AggregateValue(aggregate.Id, index, path)) continue;
                        if (aggregate.InstanceId != owner) Error("InvalidConfiguration", "Stream data value belongs to a different instance.", at);
                        storage.AddRange(aggregate.Leaves.Where(l => l.Index == index &&
                            (path.Length == 0 || l.MemberPath.StartsWith(path + ".", StringComparison.Ordinal))).Select(l => l.StorageId));
                        if (storage.Count == 0) Error("InvalidConfiguration", "Stream data must address one nonempty actual value.", at);
                        return true;
                    }
                }
                return false;
            }
            private void Metadata()
            {
                var metadata = model.Metadata.Configuration; var usedPorts = new HashSet<string>(StringComparer.Ordinal); var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var s in metadata.Streams)
                {
                    Register(s.Id, "Stream", s.Source); Source(s.Source, s.Id); IrInstance owner;
                    if (!instances.TryGetValue(s.InstanceId ?? "", out owner)) { Error("DanglingMetadataReference", "Stream instance is absent.", s.Id, s.Source); continue; }
                    if (!Identifier(s.Name) || !names.Add(s.InstanceId + "/" + s.Name) || s.Id != IrIdentity.Element("stream", owner.Instance, s.Name) || !Enum.IsDefined(typeof(StructuredStreamDirection), s.Direction) || s.Capacity < 0 || s.Cycles < 0 || s.InitiationInterval < 1 || s.ResetEdgeProfile != "exact-0-to-1;sync-active-high") Error("InvalidConfiguration", "Stream declaration is invalid or conflicting.", s.Id, s.Source);
                    var direction = s.Direction == StructuredStreamDirection.Source ? IrStorageKind.Output : IrStorageKind.Input;
                    var data = new List<string>(); StructuredAggregate aggregate;
                    if (aggregates.TryGetValue(s.DataId ?? "", out aggregate)) { if (aggregate.InstanceId != s.InstanceId || aggregate.Kind != StructuredAggregateKind.Scalar && aggregate.ArrayLength != 1) Error("InvalidConfiguration", "Stream data must be one complete admitted value.", s.Id, s.Source); data.AddRange(aggregate.Leaves.Select(l => l.StorageId)); }
                    else if (!StreamValue(s.DataId, s.InstanceId, data, s.Id)) data.Add(s.DataId);
                    foreach (var id in data) { Port(id, s.InstanceId, direction, false, s.Id); if (id == null || !usedPorts.Add(id)) Error("InvalidConfiguration", "A port leaf belongs to at most one stream role.", s.Id, s.Source); }
                    Port(s.ValidId, s.InstanceId, direction, true, s.Id); Port(s.ReadyId, s.InstanceId, direction == IrStorageKind.Output ? IrStorageKind.Input : IrStorageKind.Output, true, s.Id);
                    if (!usedPorts.Add(s.ValidId) || !usedPorts.Add(s.ReadyId)) Error("InvalidConfiguration", "Stream role leaves overlap.", s.Id, s.Source);
                    Controls(s.InstanceId, s.ClockId, s.ResetId, s.EnableId, s.StallId, s.AbortId, true, s.Id);
                }
                var latencyOwners = new HashSet<string>(StringComparer.Ordinal);
                foreach (var l in metadata.Latencies)
                { Check(); Source(l.Source, l.InstanceId); if (!instances.ContainsKey(l.InstanceId ?? "") || !latencyOwners.Add(l.InstanceId) || l.Cycles < 0 || l.Capacity < 0 || l.InitiationInterval < 1) Error("InvalidConfiguration", "Latency declaration is invalid or duplicated.", l.InstanceId, l.Source); Controls(l.InstanceId, l.ClockId, l.ResetId, l.EnableId, l.StallId, l.AbortId, l.Cycles > 0, l.InstanceId); }
                var resourceKeys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var r in metadata.Resources)
                { Check(); Source(r.Source, r.InstanceId); if (!instances.ContainsKey(r.InstanceId ?? "") || !new[] { "logic", "dsp", "ram" }.Contains(r.Kind, StringComparer.Ordinal) || r.Maximum < 0 || !resourceKeys.Add(r.InstanceId + "/" + r.Kind)) Error("InvalidConfiguration", "Resource declaration is invalid or duplicated.", r.InstanceId, r.Source); }
            }
        }
    }
}
