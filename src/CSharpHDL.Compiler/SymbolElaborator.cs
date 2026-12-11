using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using CSharpHDL.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace CSharpHDL.Compiler
{
    public static partial class SymbolElaborator
    {
        public static ElaborationResult Elaborate(CSharpCompilation compilation, string rootMetadataName, ElaborationOptions options = null, CancellationToken cancellationToken = default(CancellationToken))
            => ElaborateInAnalysis(compilation, rootMetadataName, (options ?? new ElaborationOptions()).ForAnalysis(), cancellationToken);
        internal static ElaborationResult ElaborateInAnalysis(CSharpCompilation compilation, string rootMetadataName, ElaborationOptions options, CancellationToken cancellationToken)
        {
            try
            {
                if (options.IsM17 && options.RegisterPlan == null)
                {
                    var prepared = NativeGenerationPlanner.Prepare(compilation, options, cancellationToken, rootMetadataName);
                    if (prepared.Plan.Findings.Count != 0) return new ElaborationResult(null, prepared.Plan.Findings);
                    compilation = prepared.AnalysisCompilation; options = options.WithRegisterPlan(prepared.Plan);
                }
                return new Session(compilation, options, cancellationToken).Run(rootMetadataName);
            }
            catch (StructuredProductionLimitException error) { return new ElaborationResult(null, new[] { error.Finding }); }
        }

        private sealed class Scope
        {
            public IrInstance Instance;
            public INamedTypeSymbol Type;
            public string Path;
            public Dictionary<IFieldSymbol, IrStorage> Fields = new Dictionary<IFieldSymbol, IrStorage>(SymbolEqualityComparer.Default);
            public Dictionary<IFieldSymbol, List<ElaboratedStorageValue>> Values = new Dictionary<IFieldSymbol, List<ElaboratedStorageValue>>(SymbolEqualityComparer.Default);
            public Dictionary<IFieldSymbol, int> Arrays = new Dictionary<IFieldSymbol, int>(SymbolEqualityComparer.Default);
            public Dictionary<string, Scope> Children = new Dictionary<string, Scope>(StringComparer.Ordinal);
            public Dictionary<string, Dictionary<int, Scope>> RepeatedChildren = new Dictionary<string, Dictionary<int, Scope>>(StringComparer.Ordinal);
            public List<string> ContextIds = new List<string>();
            public List<string> BindingIds = new List<string>();
            public List<RepeatFrame> Repeats = new List<RepeatFrame>();
            public Dictionary<ITypeParameterSymbol, ITypeSymbol> Parameters = new Dictionary<ITypeParameterSymbol, ITypeSymbol>(SymbolEqualityComparer.Default);
        }

        private sealed class Pending
        {
            public Scope Parent;
            public Scope Child;
            public AttributeData Attribute;
            public SyntaxNode Site;
        }
        private sealed class Endpoint
        {
            public ElaboratedValueShape Shape;
            public string Prefix;
            public IReadOnlyList<ElaboratedStorageLeaf> Leaves;
        }

        private sealed partial class Session
        {
            private readonly CSharpCompilation compilation;
            private readonly ElaborationOptions options;
            private readonly CancellationToken token;
            private ApiSymbols api;
            private StructuredValueDiscovery values;
            private readonly List<FrontendFinding> findings = new List<FrontendFinding>();
            private readonly Dictionary<SyntaxTree, IrSourceFile> files = new Dictionary<SyntaxTree, IrSourceFile>();
            private readonly Dictionary<string, IrSourceFile> paths = new Dictionary<string, IrSourceFile>(StringComparer.Ordinal);
            private readonly Dictionary<string, Scope> scopes = new Dictionary<string, Scope>(StringComparer.Ordinal);
            private readonly List<IrInstance> instances = new List<IrInstance>();
            private readonly List<IrStorage> storage = new List<IrStorage>();
            private readonly List<AsyncRegisterValue> resetValues = new List<AsyncRegisterValue>();
            private readonly List<ElaboratedProcess> processes = new List<ElaboratedProcess>();
            private readonly List<IrConnection> connections = new List<IrConnection>();
            private readonly HashSet<string> incoming = new HashSet<string>(StringComparer.Ordinal);
            private readonly HashSet<string> rejectedChildInputs = new HashSet<string>(StringComparer.Ordinal);
            private readonly List<ElaboratedWidth> widths = new List<ElaboratedWidth>();
            private readonly List<StructuredDeclaredTypeBinding> typeBindings = new List<StructuredDeclaredTypeBinding>();
            private readonly Dictionary<string, ElaboratedConstant> constants = new Dictionary<string, ElaboratedConstant>(StringComparer.Ordinal);
            private readonly List<ElaboratedStorageValue> storageValues = new List<ElaboratedStorageValue>();
            private readonly List<ElaboratedStorageArray> storageArrays = new List<ElaboratedStorageArray>();
            private readonly List<StructuredAggregate> aggregates = new List<StructuredAggregate>();
            private readonly List<StructuredConstruct> constructs = new List<StructuredConstruct>();
            private readonly List<StructuredConstructEvaluation> evaluations = new List<StructuredConstructEvaluation>();
            private readonly List<StructuredOriginContext> contexts = new List<StructuredOriginContext>();
            private readonly List<StructuredElementOrigin> origins = new List<StructuredElementOrigin>();
            private int arrayLength;
            private readonly List<Pending> pending = new List<Pending>();
            private readonly HashSet<ISymbol> trackedConstants = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            private readonly Queue<IFieldSymbol> constantQueue = new Queue<IFieldSymbol>();
            private bool drainingConstants;
            private readonly bool declarationsOnly;
            internal readonly List<NativeBankPlan> RegisterBanks = new List<NativeBankPlan>();

            public Session(CSharpCompilation compilation, ElaborationOptions options, CancellationToken token, bool declarationsOnly = false)
            { this.compilation = compilation ?? throw new ArgumentNullException(nameof(compilation)); this.options = options; this.token = token; this.declarationsOnly = declarationsOnly; }

            public ElaborationResult Run(string rootName)
            {
                token.ThrowIfCancellationRequested();
                var root = compilation.GetTypeByMetadataName(rootName);
                var rootSite = root?.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(token);
                if (!options.IsSupportedProfile)
                { Error("UnsupportedProfile", "Requested hardware profile is not supported.", rootSite, rootName); return Finish(); }
                int maxInstances = options.IsM17 ? StructuredLimits.M17MaximumStructuralElements :
                    options.IsM31 ? MultiClockMetadata.MaximumResolvedInstances : 256;
                if (options.UsesM15Core && (options.MaxInstances > maxInstances ||
                    options.MaxDepth > (options.IsM17 ? StructuredLimits.M17MaximumHierarchyDepth : 32)))
                { Error("ResourceLimit", "The selected hierarchy budget exceeds the hardware profile bounds.", rootSite, rootName); return Finish(); }
                foreach (var diagnostic in declarationsOnly ? Enumerable.Empty<Diagnostic>() : compilation.GetDiagnostics(token).Where(d => d.Severity == DiagnosticSeverity.Error))
                {
                    var site = diagnostic.Location.SourceTree?.GetRoot(token).FindNode(diagnostic.Location.SourceSpan, getInnermostNodeForTie: true);
                    findings.Add(new FrontendFinding("CSharpCompilation", "The ordinary C# compilation contains errors.", site == null ? null : Source(site, rootName), diagnostic.Id));
                }
                if (findings.Count != 0) return Finish();
                api = ApiSymbols.Create(compilation, options.Profile);
                if (api == null) { Error("UnsupportedApi", "The selected abstraction assembly/reference contract is required.", rootSite, rootName); return Finish(); }
                if (options.UsesM15Core) values = new StructuredValueDiscovery(compilation, api, options, token, Source, TrackAttribute,
                    operation => TrackConstants(operation), finding => findings.Add(finding), ComputedWidth);
                if (root == null || api.Attribute(root, "ModuleAttribute") == null) { Error("NotHardwareModule", "Root must bind to the trusted module attribute.", rootSite, rootName); return Finish(); }
                if (root.Arity != 0) { Error("OpenSpecialization", "A root must be a closed nongeneric declaration; generic modules are closed by instance fields.", rootSite, rootName); return Finish(); }
                var resolutionUse = ResolvedLogicProfileGate.Find(compilation, api, options, token);
                if (resolutionUse != null) findings.Add(resolutionUse);
                var forbiddenUse = MemoryProfileGate.Find(compilation, api, options, token);
                if (forbiddenUse != null) findings.Add(forbiddenUse);
                if (findings.Count != 0) return Finish();
                Build(root, "top", new List<INamedTypeSymbol>(), rootSite);
                if (options.UsesMemoryCore) CompleteMemories();
                if (options.IsM17 && declarationsOnly) BindRegisterBanks();
                foreach (var item in pending) Connect(item);
                foreach (var input in storage.Where(s => s.Instance != "top" && s.Kind == IrStorageKind.Input))
                    if (!(options.UsesM15Core ? incoming.Contains(input.Id) || rejectedChildInputs.Contains(input.Id) : connections.Any(c => c.To == input.Id))) findings.Add(new FrontendFinding("DanglingConnection", "Every child input requires one explicit connection.", input.Source));
                CheckClocks();
                token.ThrowIfCancellationRequested();
                return Finish();
            }

            private ElaborationResult Finish()
            {
                token.ThrowIfCancellationRequested();
                if (options.UsesM15Core && values != null && constantQueue.Count != 0 && !drainingConstants) DrainConstants();
                var clockMetadata = options.UsesClockDomains && findings.Count == 0 ? M30Domains() : null;
                if (options.UsesM15Core && values != null && constantQueue.Count != 0 && !drainingConstants) DrainConstants();
                var resolutionBindings = options.IsM31 && findings.Count == 0 ? ResolvedLogicDriverTargets() : null;
                var shapes = values == null ? Enumerable.Empty<ElaboratedValueShape>() : values.Shapes;
                var catalog = options.UsesM15Core ? new StructuredDeclaredCatalog(types: shapes.Select(s => s.Definition), aggregates: aggregates,
                    origins: options.IsM17 ? new StructuredOrigins(constructs, contexts, origins, new NativeLimits(), token) : new StructuredOrigins(constructs, contexts, origins), evaluations: evaluations) : null;
                return new ElaborationResult(findings.Count == 0 ? new ElaboratedDesign("top", files.Values, instances, storage, processes, connections, widths, typeBindings, options.Profile, constants.Values,
                    shapes, storageValues, storageArrays, catalog, options.UsesMemoryCore && findings.Count == 0 ? MemoryCatalog() : null, clockMetadata, resolutionBindings, resetValues) : null,
                    findings.OrderBy(f => f.Source?.Path, StringComparer.Ordinal).ThenBy(f => f.Source?.Start ?? -1).ThenBy(f => f.Code, StringComparer.Ordinal));
            }

            private Scope Build(INamedTypeSymbol type, string path, List<INamedTypeSymbol> ancestry, SyntaxNode site,
                IReadOnlyList<string> contextIds = null, IReadOnlyList<string> bindingIds = null, IReadOnlyList<RepeatFrame> repeats = null)
            {
                token.ThrowIfCancellationRequested();
                if (options.UsesM15Core) values.GuardType(type, Source(site, "M15/type-use"));
                if (instances.Count >= options.MaxInstances || ancestry.Count >= options.MaxDepth)
                {
                    Error("ResourceLimit", FormattableString.Invariant($"Adding {path} would use {instances.Count + 1} instances and {ancestry.Count + 1} levels; the selected limits are {options.MaxInstances} instances and {options.MaxDepth} levels."), site, ApiSymbols.TypeKey(type));
                    return null;
                }
                if (ancestry.Any(t => SymbolEqualityComparer.Default.Equals(t.OriginalDefinition, type.OriginalDefinition))) { Error("CyclicHierarchy", "Recursive module hierarchy is not admitted.", site, ApiSymbols.TypeKey(type)); return null; }
                if (scopes.ContainsKey(path)) { Error("DuplicateInstance", "Elaborated instance paths must be unique.", site, ApiSymbols.TypeKey(type)); return null; }
                Reserve(null, type.DeclaringSyntaxReferences.Length);
                var declarations = type.DeclaringSyntaxReferences.Select(r => r.GetSyntax(token)).ToArray();
                if (declarations.Length == 0 || declarations.Any(d => !(d is ClassDeclarationSyntax) || !compilation.ContainsSyntaxTree(d.SyntaxTree)) || type.BaseType?.SpecialType != SpecialType.System_Object || type.Interfaces.Length != 0 || type.IsAbstract || type.ContainingType != null || type.TypeArguments.Any(ContainsOpen))
                { Error("UnsupportedStructure", "Only finite source-declared plain module classes and closed width specializations are admitted.", site, ApiSymbols.TypeKey(type)); return null; }
                if (api.Attribute(type, "ModuleAttribute") == null) { Error("NotHardwareModule", "Instance type must bind to the trusted module attribute.", site, ApiSymbols.TypeKey(type)); return null; }
                if (!options.UsesClockDomains && type.GetAttributes().Any(api.IsM30Attribute))
                { Error("UnsupportedClockDomain", "ClockDomain requires explicit m30-v1 selection.", site, ApiSymbols.TypeKey(type)); return null; }
                if (options.UsesClockDomains && type.GetAttributes().Any(a => api.IsM17Type(a.AttributeClass)))
                { Error("UnsupportedProfile", "M30 scalar domain selection excludes register-bank catalogs.", site, ApiSymbols.TypeKey(type)); return null; }
                if (!options.UsesM15Core && type.GetAttributes().Any(api.IsM15Attribute))
                { Error("UnsupportedStructure", "M15 declaration metadata requires the explicitly selected M15 profile.", site, ApiSymbols.TypeKey(type)); return null; }
                if (type.TypeParameters.Any(p => !p.HasValueTypeConstraint || !p.ConstraintTypes.Any(t => api.IsWidthInterface(t) || options.UsesMemoryCore && api.IsDepthInterface(t))))
                { Error("UnsupportedStructure", "Module generic parameters are restricted to struct/IWidth-constrained width markers.", site, ApiSymbols.TypeKey(type)); return null; }
                ReserveCopy(null, (long)(contextIds?.Count ?? 0) + 2L * (bindingIds?.Count ?? 0) + (repeats?.Count ?? 0));
                var scope = new Scope { Type = type, Path = path,
                    ContextIds = (contextIds ?? new string[0]).ToList(),
                    BindingIds = (bindingIds ?? new string[0]).Distinct(StringComparer.Ordinal).ToList(),
                    Repeats = (repeats ?? new RepeatFrame[0]).ToList() };
                ReserveCopy(null, type.TypeParameters.Length);
                for (int i = 0; i < type.TypeParameters.Length; i++) scope.Parameters.Add(type.OriginalDefinition.TypeParameters[i], type.TypeArguments[i]);
                activeScope = scope;
                foreach (var parameter in scope.Parameters)
                {
                    if (options.UsesMemoryCore && parameter.Key.ConstraintTypes.Any(api.IsDepthInterface))
                    {
                        var depthSite = StructuredTypeFacts.WidthArgumentSite(type, site, parameter.Key.Ordinal, compilation, token);
                        if (Depth(parameter.Value, scope.Path, ApiSymbols.DeclarationKey(parameter.Key), depthSite, true) == null) return null;
                        continue;
                    }
                    var width = Width(parameter.Value, scope, site, true);
                    if (width == null) return null;
                    if (options.UsesM15Core)
                    {
                        var bindingSite = StructuredTypeFacts.WidthArgumentSite(type, site, parameter.Key.Ordinal, compilation, token);
                        var bindingSource = Source(bindingSite, ApiSymbols.DeclarationKey(parameter.Key));
                        var dependencies = WidthDependencies(parameter.Value);
                        ReserveCopy(bindingSource, 1L + 3L * dependencies.Count);
                        widths.Add(new ElaboratedWidth(path, ApiSymbols.DeclarationKey(parameter.Key), width.Value,
                            ApiSymbols.TypeKey(parameter.Value), Source(bindingSite, ApiSymbols.DeclarationKey(parameter.Key)),
                            StructuredTypeFacts.WidthSource(parameter.Value, api, compilation, options, token), StructuredTypeFacts.MetadataIdentity(parameter.Value), dependencies));
                    }
                    else widths.Add(new ElaboratedWidth(path, ApiSymbols.DeclarationKey(parameter.Key), width.Value));
                }
                scopes.Add(path, scope);
                foreach (var declaration in declarations) Source(declaration, ApiSymbols.DeclarationKey(type));
                if (options.UsesM15Core) foreach (var attribute in type.GetAttributes().Where(a => a.AttributeClass != null &&
                    (api.IsType(a.AttributeClass, "StreamAttribute") || api.IsType(a.AttributeClass, "HardwareLatencyAttribute") || api.IsType(a.AttributeClass, "HardwareResourceAttribute") || options.UsesMemoryCore && api.IsType(a.AttributeClass, "FifoContractAttribute") || options.IsM17 && api.IsType(a.AttributeClass, "RegisterBankAttribute"))))
                    TrackAttribute(attribute, ApiSymbols.DeclarationKey(type));
                var primary = declarations.OrderBy(d => Source(d, ApiSymbols.DeclarationKey(type)).Path, StringComparer.Ordinal).ThenBy(d => d.SpanStart).First();
                Reserve(Source(primary, ApiSymbols.DeclarationKey(type)));
                var instance = new IrInstance(path, ApiSymbols.TypeKey(type), Source(primary, ApiSymbols.DeclarationKey(type)));
                instances.Add(instance);
                scope.Instance = instance;
                if (options.UsesM15Core)
                {
                    foreach (var width in widths.Where(w => w.Instance == path))
                    { ReserveCopy(instance.Source, 1); scope.BindingIds.Add(StructuredIdentity.Binding(path, width.ParameterKey)); }
                    ReserveCopy(instance.Source, 1L + scope.ContextIds.Count + scope.BindingIds.Count);
                    origins.Add(new StructuredElementOrigin(StructuredIdentity.Origin(instance.Id, instance.Key), instance.Id, instance.Key, instance.Source,
                        contextIds: scope.ContextIds, bindingIds: scope.BindingIds));
                }
                var members = type.GetMembers();
                Reserve(Source(primary, ApiSymbols.DeclarationKey(type)), members.Length);
                var fields = members.OfType<IFieldSymbol>().Where(f => !f.IsImplicitlyDeclared).OrderBy(f => f.Name, StringComparer.Ordinal).ToArray();
                foreach (var field in fields)
                {
                    activeScope = scope;
                    token.ThrowIfCancellationRequested();
                    var syntax = field.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(token);
                    var key = ApiSymbols.DeclarationKey(field);
                    var resetValue = api.Attribute(field, "AsyncResetValueAttribute");
                    if (resetValue != null && !options.UsesAsyncRegisterReset)
                    {
                        Error("UnsupportedResetOrEdge", "Register reset values require the asynchronous register reset profile.", resetValue.ApplicationSyntaxReference?.GetSyntax(token) ?? syntax, key);
                        continue;
                    }
                    if (field.IsConst)
                    {
                        if (resetValue != null) Error("InvalidAsyncResetValue", "Only scalar registers can declare an asynchronous reset value.", resetValue.ApplicationSyntaxReference?.GetSyntax(token) ?? syntax, key);
                        continue; // Roslyn constant data, never an executed evaluator.
                    }
                    if (!options.UsesM15Core && field.GetAttributes().Any(api.IsM15Attribute))
                    { Error("UnsupportedStructure", "M15 field metadata requires the explicitly selected M15 profile.", syntax, key); continue; }
                    if (field.IsStatic || syntax is VariableDeclaratorSyntax variable && variable.Initializer != null)
                    { Error("DynamicElaboration", "Hardware fields are uninitialized declarations; static state/initializers are not elaborators.", syntax, key); continue; }
                    if (!options.UsesM15Core && field.Type is IArrayTypeSymbol) { Error("UnsupportedMemory", "Array-backed hardware/hierarchy is outside the bounded profile.", syntax, key); continue; }
                    var instanceAttribute = api.Attribute(field, "InstanceAttribute");
                    if (options.UsesM15Core)
                    {
                        if (options.IsM17 && RegisterField(field, syntax, key)) continue;
                        if (options.UsesMemoryCore && MemoryField(scope, field, syntax, key)) continue;
                        if (instanceAttribute != null) BuildStructuralField(scope, field, syntax, key, instanceAttribute, ancestry);
                        else if (api.Attribute(field, "RepeatAttribute") != null || api.Attribute(field, "SelectAttribute") != null)
                            Error("InvalidStructure", "Repeat and Select require an explicit Instance declaration.", syntax, key);
                        else BuildValueField(scope, field, syntax, key);
                        continue;
                    }
                    if (instanceAttribute != null)
                    {
                        if (resetValue != null)
                        {
                            Error("InvalidAsyncResetValue", "Only scalar registers can declare an asynchronous reset value.", resetValue.ApplicationSyntaxReference?.GetSyntax(token) ?? syntax, key);
                            continue;
                        }
                        TrackAttribute(instanceAttribute, key);
                        if (!(field.Type is INamedTypeSymbol childType)) { Error("InvalidStructure", "Instance requires a closed module type.", syntax, key); continue; }
                        var name = instanceAttribute.ConstructorArguments.FirstOrDefault().Value as string ?? field.Name;
                        if (!Segment(name)) { Error("InvalidStructure", "Instance name must be one identifier segment.", syntax, key); continue; }
                        var child = Build(childType, path + "/" + name, ancestry.Concat(new[] { type }).ToList(), syntax);
                        if (child != null)
                        {
                            scope.Children.Add(field.Name, child);
                            foreach (var attribute in field.GetAttributes().Where(a => a.AttributeClass != null && api.IsType(a.AttributeClass, "ConnectAttribute")))
                            {
                                Reserve(Source(attribute.ApplicationSyntaxReference?.GetSyntax(token) ?? syntax, key));
                                pending.Add(new Pending { Parent = scope, Child = child, Attribute = attribute, Site = attribute.ApplicationSyntaxReference?.GetSyntax(token) ?? syntax });
                            }
                        }
                        continue;
                    }
                    IrStorageKind? kind = api.IsType(field.Type, "Input`1") ? IrStorageKind.Input : api.IsType(field.Type, "Output`1") ? IrStorageKind.Output :
                        api.IsType(field.Type, "Signal`1") ? IrStorageKind.Signal : api.IsType(field.Type, "Register`1") ? IrStorageKind.Register : (IrStorageKind?)null;
                    if (kind == null) { Error("UnsupportedType", "Module fields must be trusted hardware declarations or explicit instances.", syntax, key); continue; }
                    if (api.Attribute(field, "ConnectAttribute") != null) Error("InvalidStructure", "Connections belong on child instance fields.", syntax, key);
                    var valueType = ValueType(((INamedTypeSymbol)field.Type).TypeArguments[0], scope, syntax, true);
                    if (valueType == null) continue;
                    var initialAttribute = api.Attribute(field, "InitialAttribute");
                    TrackAttribute(initialAttribute, key);
                    string initial = initialAttribute?.ConstructorArguments.FirstOrDefault().Value as string;
                    if (initialAttribute != null && (kind != IrStorageKind.Register || initial == null || initial.Length != valueType.Width || initial.Any(c => "01XZ".IndexOf(c) < 0)))
                        Error("InvalidInitialization", "Only registers may have an exact same-width 01XZ initial pattern.", syntax, key);
                    var item = new IrStorage(path, key, Source(syntax, key), kind.Value, valueType, initial);
                    Reserve(item.Source);
                    scope.Fields.Add((IFieldSymbol)field.OriginalDefinition, item); storage.Add(item);
                    if (resetValue != null)
                    {
                        var attributeSite = resetValue.ApplicationSyntaxReference?.GetSyntax(token) ?? syntax;
                        var bits = resetValue.ConstructorArguments.FirstOrDefault().Value as string;
                        if (kind != IrStorageKind.Register || bits == null || bits.Length != valueType.Width || bits.Any(c => c != '0' && c != '1'))
                            Error("InvalidAsyncResetValue", "Only scalar registers can declare an exact-width binary reset value.", attributeSite, key);
                        else
                        {
                            TrackAttribute(resetValue, key);
                            resetValues.Add(new AsyncRegisterValue(item.Id, bits, Source(attributeSite, key)));
                        }
                    }
                    if (options.UsesM15Core) AddTypeBinding(StructuredTypeFacts.ForElement(item.Id,
                        ((INamedTypeSymbol)field.Type).TypeArguments[0], valueType, path, widths, api, compilation, options, token), item.Source);
                }
                foreach (var constructor in type.GetMembers().OfType<IMethodSymbol>().Where(m => !m.IsImplicitlyDeclared && (m.MethodKind == MethodKind.Constructor || m.MethodKind == MethodKind.StaticConstructor)))
                    Error("DynamicElaboration", "User constructors are not hardware elaboration procedures and are never invoked.", constructor.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(token), ApiSymbols.DeclarationKey(type));
                foreach (var method in type.GetMembers().OfType<IMethodSymbol>().Where(m => !m.IsImplicitlyDeclared))
                { activeScope = scope; if (declarationsOnly) ScanRegisterProcessConstants(scope, method); else Process(scope, method); }
                return scope;
            }

            private void BuildValueField(Scope scope, IFieldSymbol field, SyntaxNode syntax, string key)
            {
                var array = field.Type as IArrayTypeSymbol;
                var arrayAttribute = api.Attribute(field, "HardwareArrayAttribute");
                int? length = null;
                if (array != null)
                {
                    if (array.Rank != 1 || array.ElementType is IArrayTypeSymbol || arrayAttribute == null)
                    { Error("UnsupportedMemory", "Storage arrays require one-dimensional uninitialized HardwareArray token declarations.", syntax, key); return; }
                    TrackAttribute(arrayAttribute, key);
                    if (arrayAttribute.ConstructorArguments.Length != 1 || !(arrayAttribute.ConstructorArguments[0].Value is int count) || count < 0)
                    { Error("InvalidStructure", "HardwareArray length must be a nonnegative bound Int32 constant.", syntax, key); return; }
                    if (count > options.AggregateArrayLimit - arrayLength)
                    { Error("ResourceLimit", FormattableString.Invariant($"Adding {key} would use {(long)arrayLength + count} array elements; the active array/repeat limit is {options.AggregateArrayLimit}."), syntax, key); return; }
                    length = count; arrayLength += count;
                }
                else if (arrayAttribute != null)
                { Error("InvalidStructure", "HardwareArray metadata belongs only to an array of storage tokens.", syntax, key); return; }
                var tokenType = (array == null ? field.Type : array.ElementType) as INamedTypeSymbol;
                IrStorageKind? kind = api.IsType(tokenType, "Input`1") ? IrStorageKind.Input : api.IsType(tokenType, "Output`1") ? IrStorageKind.Output :
                    api.IsType(tokenType, "Signal`1") ? IrStorageKind.Signal : api.IsType(tokenType, "Register`1") ? IrStorageKind.Register :
                    options.IsM31 && api.IsType(tokenType, "Resolved`1") ? IrStorageKind.Resolved : options.IsM31 && api.IsType(tokenType, "Driver`1") ? IrStorageKind.Driver : (IrStorageKind?)null;
                if (!kind.HasValue) { Error("UnsupportedType", "Module fields require genuine storage tokens or explicit child declarations.", syntax, key); return; }
                if (api.Attribute(field, "ConnectAttribute") != null) Error("InvalidStructure", "Connections belong on child instance fields.", syntax, key);
                var shape = values.Resolve(tokenType.TypeArguments[0], scope.Parameters, syntax, true);
                if (shape == null) return;
                var declaration = syntax.AncestorsAndSelf().OfType<FieldDeclarationSyntax>().FirstOrDefault();
                var fieldSource = Source((shape.Definition.Kind != StructuredTypeKind.Scalar || length.HasValue) && declaration != null ? declaration : syntax, key);
                var initialAttribute = api.Attribute(field, "InitialAttribute"); TrackAttribute(initialAttribute, key);
                string initial = initialAttribute?.ConstructorArguments.FirstOrDefault().Value as string;
                var zero = options.UsesMemoryCore ? api.Attribute(field, "InitialZeroAttribute") : null;
                if (zero != null)
                {
                    TrackAttribute(zero, key);
                    if (initialAttribute != null || kind != IrStorageKind.Register || length.HasValue || !api.IsType(tokenType.TypeArguments[0], "Bits`1") || shape.Definition.Kind != StructuredTypeKind.Scalar)
                    { Error("InvalidInitialization", "InitialZero requires an ordinary scalar Register<Bits<W>> without Initial.", syntax, key); return; }
                    options.ProductionBudget.TextLength(fieldSource, shape.PackedType.Width);
                    initial = new string('0', shape.PackedType.Width);
                }
                if (options.IsM31 && (kind == IrStorageKind.Driver || kind == IrStorageKind.Resolved) && (length.HasValue || shape.Definition.Kind != StructuredTypeKind.Scalar || shape.PackedType.Width > 8 || shape.PackedType.Signed))
                { Error("ResolutionStructure", "Resolved/Driver handles require scalar unsigned width1..8 fields; arrays and bundles are not selected handle bindings.", syntax, key); return; }
                if (options.IsM31)
                {
                    var driverFor = api.Attribute(field, "DriverForAttribute");
                    if ((kind == IrStorageKind.Driver) != (driverFor != null))
                    { Error("DriverBinding", "Every Driver and only a Driver declares one genuine DriverFor target.", syntax, key); return; }
                    TrackAttribute(driverFor, key);
                    bool newDomain = shape.PackedType.Domain == IrDomain.Binary2 || shape.PackedType.Domain == IrDomain.StdLogic9;
                    string alphabet = shape.PackedType.Domain == IrDomain.Binary2 ? "01" : shape.PackedType.Domain == IrDomain.StdLogic9 ? "UX01ZWLH-" : "01XZ";
                    bool valid = initial != null && initial.Length == shape.PackedType.Width && initial.All(c => alphabet.IndexOf(c) >= 0);
                    if (kind == IrStorageKind.Resolved && initialAttribute != null || kind == IrStorageKind.Driver && !valid || initialAttribute != null && (!valid || kind != IrStorageKind.Register && kind != IrStorageKind.Driver && !newDomain))
                    { Error("InvalidInitialization", "Resolved startup derives from slots; Driver initial is mandatory and ordinary new-domain Initial retains exact typed symbols.", syntax, key); return; }
                }
                else if (initialAttribute != null && (kind != IrStorageKind.Register || initial == null || initial.Length != shape.PackedType.Width || initial.Any(c => "01XZ".IndexOf(c) < 0)))
                { Error("InvalidInitialization", "Register initialization must have the complete exact packed element width and 01XZ states.", syntax, key); return; }
                int countValues = length ?? 1;
                long countLeaves = (long)countValues * shape.Leaves.Count;
                if (countLeaves > 100000) { Error("ResourceLimit", "Storage leaf expansion exceeds its finite cap.", syntax, key); return; }
                Reserve(fieldSource, (int)countLeaves);
                string aggregateId = StructuredIdentity.Aggregate(scope.Path, key);
                var aggregateLeaves = new List<StructuredAggregateLeaf>(); var fieldValues = new List<ElaboratedStorageValue>();
                var owner = scope.Instance;
                string[] bindingIds = MetadataBindings(arrayAttribute);
                string constructId = length.HasValue ? StructuredIdentity.Construct(scope.Path, key, StructuredConstructKind.Array, field.Name) : null;
                for (int index = 0; index < countValues; index++)
                {
                    token.ThrowIfCancellationRequested();
                    var leaves = new List<ElaboratedStorageLeaf>();
                    string contextId = length.HasValue ? StructuredIdentity.Context(constructId, scope.ContextIds.LastOrDefault(), index: index) : null;
                    if (length.HasValue) { ReserveCopy(fieldSource, 1L + bindingIds.Length); contexts.Add(new StructuredOriginContext(contextId, constructId, scope.ContextIds.LastOrDefault(), index: index, bindingIds: bindingIds)); }
                    foreach (var leaf in shape.Leaves)
                    {
                        string leafKey = key + (length.HasValue ? "[" + index.ToString(CultureInfo.InvariantCulture) + "]" : "") +
                            (leaf.MemberPath.Length == 0 ? "" : "/" + leaf.MemberPath);
                        var leafSource = leaf.Source ?? fieldSource;
                        string bits = initial == null ? null : initial.Substring(shape.PackedType.Width - 1 - leaf.High, leaf.Type.Width);
                        Reserve(leafSource); options.ProductionBudget.Text(leafSource, leafKey, bits);
                        var storageLeaf = new IrStorage(scope.Path, leafKey, leafSource, kind.Value, leaf.Type, bits);
                        storage.Add(storageLeaf);
                        var leafShape = values.FindById(leaf.TypeId);
                        AddTypeBinding(StructuredTypeFacts.ForShape(storageLeaf.Id, leafShape), leafSource);
                        Reserve(leafSource); leaves.Add(new ElaboratedStorageLeaf(leaf.MemberPath, storageLeaf, leaf.TypeId));
                        Reserve(leafSource); aggregateLeaves.Add(new StructuredAggregateLeaf(aggregateId, storageLeaf.Id, leaf.TypeId, leaf.MemberPath, leaf.High, leaf.Low, length.HasValue ? (int?)index : null));
                        if (length.HasValue)
                        {
                            ReserveCopy(leafSource, 2L + scope.ContextIds.Count + 2L * (scope.BindingIds.Count + (long)bindingIds.Length));
                            origins.Add(new StructuredElementOrigin(StructuredIdentity.Origin(storageLeaf.Id, leafKey), storageLeaf.Id, leafKey, leafSource,
                                aggregateId, leaf.MemberPath, scope.ContextIds.Concat(new[] { contextId }), scope.BindingIds.Concat(bindingIds).Distinct(StringComparer.Ordinal)));
                        }
                    }
                    ReserveCopy(fieldSource, 1L + leaves.Count);
                    var value = new ElaboratedStorageValue(scope.Path, key, length.HasValue ? (int?)index : null, shape.TypeId, fieldSource, leaves);
                    fieldValues.Add(value); storageValues.Add(value);
                }
                scope.Values.Add((IFieldSymbol)field.OriginalDefinition, fieldValues);
                if (!length.HasValue && shape.Leaves.Count == 1 && shape.Leaves[0].MemberPath.Length == 0)
                    scope.Fields.Add((IFieldSymbol)field.OriginalDefinition, fieldValues[0].Leaves[0].Storage);
                ReserveCopy(fieldSource, 1L + aggregateLeaves.Count + (length ?? 0));
                aggregates.Add(new StructuredAggregate(aggregateId, owner.Id, key, shape.TypeId, fieldSource, StructuredIdentity.Origin(aggregateId, key),
                    length.HasValue ? StructuredAggregateKind.Array : StructuredAggregateKind.Scalar, length,
                    length.HasValue ? Enumerable.Range(0, length.Value) : null, aggregateLeaves));
                if (length.HasValue)
                {
                    scope.Arrays.Add((IFieldSymbol)field.OriginalDefinition, length.Value);
                    Reserve(fieldSource); storageArrays.Add(new ElaboratedStorageArray(scope.Path, key, length.Value, shape.TypeId, fieldSource));
                    var origin = Source(arrayAttribute.ApplicationSyntaxReference?.GetSyntax(token) ?? syntax, key);
                    Reserve(origin); constructs.Add(new StructuredConstruct(constructId, owner.Id, key, StructuredConstructKind.Array, field.Name, origin));
                    ReserveCopy(origin, 1L + length.Value + bindingIds.Length); evaluations.Add(new StructuredConstructEvaluation(constructId, start: 0, count: length.Value, step: 1,
                        indices: Enumerable.Range(0, length.Value), bindingIds: bindingIds));
                }
            }

            private IrType ValueType(ITypeSymbol type, Scope scope, SyntaxNode site, bool report)
            {
                if (options.UsesM15Core)
                {
                    var shape = values.Resolve(type, scope.Parameters, site, report, predicate: !report);
                    return shape?.PackedType;
                }
                type = Substitute(type, scope);
                if (api.IsType(type, "Logic4")) return IrType.Logic;
                if (type.SpecialType == SpecialType.System_Boolean) return report ? FailType("Hardware storage cannot use CLR bool.", site) : IrType.Boolean;
                if (type is INamedTypeSymbol named && (api.IsType(named, "Bits`1") || api.IsType(named, "SignedBits`1")))
                {
                    var width = Width(named.TypeArguments[0], scope, site, report);
                    return width == null ? null : new IrType(width.Value, api.IsType(named, "SignedBits`1"));
                }
                if (report) return FailType("Only trusted Logic4/Bits/SignedBits values are hardware types.", site);
                return null;
            }
            private int? Width(ITypeSymbol type, Scope scope, SyntaxNode site, bool report)
            {
                var width = Substitute(type, scope) as INamedTypeSymbol;
                if (options.UsesMemoryCore && (api.IsType(width, "DepthAddress`1") || api.IsType(width, "DepthCount`1")))
                    return ComputedWidth(CloseM16(width, scope.Parameters), site, report);
                var attribute = width == null ? null : api.Attribute(width, "BitWidthAttribute");
                if (width == null || width.TypeKind != TypeKind.Struct || width.IsGenericType || !width.AllInterfaces.Any(api.IsWidthInterface) || attribute == null ||
                    attribute.ConstructorArguments.Length != 1 || !(attribute.ConstructorArguments[0].Value is int bits) || bits <= 0 || width.GetMembers().Any(m => !m.IsImplicitlyDeclared))
                { if (report) Error("InvalidWidth", "Width requires an empty nongeneric value marker with trusted positive constant BitWidth metadata.", site, ApiSymbols.TypeKey(type)); return null; }
                if (bits > 1048576) { if (report) Error("ResourceLimit", "Width exceeds the prototype bit budget.", site, ApiSymbols.TypeKey(type)); return null; }
                foreach (var declaration in width.DeclaringSyntaxReferences.Where(d => compilation.ContainsSyntaxTree(d.SyntaxTree))) Source(declaration.GetSyntax(token), ApiSymbols.DeclarationKey(width));
                TrackAttribute(attribute, ApiSymbols.DeclarationKey(width));
                return bits;
            }
            private IrType FailType(string message, SyntaxNode site) { Error("UnsupportedType", message, site, "type"); return null; }
            private static ITypeSymbol Substitute(ITypeSymbol type, Scope scope) => type is ITypeParameterSymbol parameter && scope.Parameters.TryGetValue(parameter, out var value) ? value : type;
            private static bool ContainsOpen(ITypeSymbol type) => type is ITypeParameterSymbol || type is INamedTypeSymbol n && n.TypeArguments.Any(ContainsOpen);
            private static bool Segment(string name) => SyntaxFacts.IsValidIdentifier(name) || SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None;

            private IrSource Source(SyntaxNode node, string declaration)
            {
                if (node == null) return null;
                token.ThrowIfCancellationRequested();
                var tree = node.SyntaxTree;
                if (!files.TryGetValue(tree, out var file))
                {
                    if (options.IsM17)
                        file = options.ProductionBudget.NativeSources.Read(tree, options.SourceRoot, token);
                    else
                    {
                        options.ProductionBudget?.SourceText(tree, tree.GetText(token).Length);
                        var text = tree.GetText(token).ToString();
                        string path;
                        try { path = SourcePaths.Relative(tree.FilePath, options.SourceRoot); }
                        catch (ArgumentException)
                        {
                            path = "outside-source-root";
                            findings.Add(new FrontendFinding("InvalidSourcePath", "Source must have a normalized relative path or lie under the declared source root.", new IrSource(path, IrIdentity.Hash(text), node.SpanStart, node.Span.Length, declaration)));
                        }
                        file = IrSourceFile.FromText(path, text);
                    }
                    Reserve(new IrSource(file.Path, file.Hash, node.SpanStart, node.Span.Length, declaration));
                    files.Add(tree, file);
                    if (paths.ContainsKey(file.Path)) findings.Add(new FrontendFinding("DuplicateSource", "Source identities must be unique.", new IrSource(file.Path, file.Hash, node.SpanStart, node.Span.Length, declaration)));
                    else paths.Add(file.Path, file);
                }
                var result = new IrSource(file.Path, file.Hash, node.SpanStart, node.Span.Length, declaration);
                Reserve(result);
                options.ProductionBudget?.Text(result, result.Path, result.Hash, result.Declaration);
                return result;
            }
            private void Reserve(IrSource source, int count = 1) => options.ProductionBudget?.Reserve(source, count);
            private void ReserveCopy(IrSource source, long count)
            {
                token.ThrowIfCancellationRequested();
                Reserve(source, count > int.MaxValue ? int.MaxValue : checked((int)count));
            }
            private void AddTypeBinding(StructuredDeclaredTypeBinding binding, IrSource elementSource)
            {
                Reserve(elementSource);
                options.ProductionBudget.Text(elementSource, binding.DeclarationKey, binding.TrustedApiIdentity);
                foreach (var argument in binding.ClosedTypeArguments) options.ProductionBudget.Text(elementSource, argument);
                typeBindings.Add(binding);
            }
            private void Error(string code, string message, SyntaxNode site, string declaration) => findings.Add(new FrontendFinding(code, message, Source(site, declaration)));

            private void Process(Scope scope, IMethodSymbol method)
            {
                var clocked = api.Attribute(method, "ClockedAttribute");
                var combinational = api.Attribute(method, "CombinationalAttribute");
                if (clocked == null && combinational == null) return;
                activeScope = scope;
                token.ThrowIfCancellationRequested();
                var syntax = method.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(token) as MethodDeclarationSyntax;
                var key = ApiSymbols.DeclarationKey(method);
                if (method.IsAsync) { findings.Add(new FrontendFinding("UnsupportedDelay", "Async/timed processes are outside the native profile.", Source(syntax, key), ruleId: "M01-REJ-DELAY")); return; }
                if (syntax == null || method.MethodKind != MethodKind.Ordinary || method.IsStatic || method.IsGenericMethod || method.IsAsync || !method.ReturnsVoid || method.Parameters.Length != 0 || method.IsAbstract || method.PartialDefinitionPart != null || method.PartialImplementationPart != null || syntax.Body == null && syntax.ExpressionBody == null || clocked != null && combinational != null)
                { Error("UnsupportedProcess", "Process must be one ordinary instance void method without parameters, generics, async or partial method bodies.", syntax, key); return; }
                string clock = null;
                AsyncResetProcess resetBinding = null;
                if (clocked != null)
                {
                    TrackAttribute(clocked, key);
                    if (!options.UsesClockDomains && !options.UsesAsyncRegisterReset && clocked.NamedArguments.Any(a => a.Key == "Domain" && a.Value.Value != null))
                    { Error("UnsupportedClockDomain", "Domain selection requires m30-v1.", syntax, key); return; }
                    if (clocked.NamedArguments.Any(pair => pair.Key == "Edge" && !Equals(pair.Value.Value, 0) ||
                        !options.UsesAsyncRegisterReset && (pair.Key == "AsynchronousReset" && pair.Value.Value != null || pair.Key == "ActiveLowReset" && Equals(pair.Value.Value, true))))
                    { findings.Add(new FrontendFinding("UnsupportedResetOrEdge", "Only native rising edges and explicit synchronous active-high reset expressions are admitted.", Source(clocked.ApplicationSyntaxReference?.GetSyntax(token) ?? syntax, key), ruleId: "M01-REJ-RESET")); return; }
                    var name = clocked.ConstructorArguments.FirstOrDefault().Value as string;
                    var field = scope.Fields.FirstOrDefault(pair => pair.Key.Name == name).Value;
                    if (field == null || field.Kind != IrStorageKind.Input || !field.Type.Equals(IrType.Logic)) Error("InvalidTrigger", "Clocked metadata must resolve to this module's Logic4 input.", syntax, key);
                    else clock = field.Id;
                    if (options.UsesAsyncRegisterReset && clock != null)
                    {
                        var site = clocked.ApplicationSyntaxReference?.GetSyntax(token) ?? syntax;
                        string domain = clocked.NamedArguments.FirstOrDefault(a => a.Key == "Domain").Value.Value as string;
                        if (string.IsNullOrEmpty(domain))
                        { Error("InvalidAsyncResetDomain", "Each selected clocked process requires an explicit domain name.", site, key); return; }
                        var resetArgument = clocked.NamedArguments.FirstOrDefault(a => a.Key == "AsynchronousReset");
                        string resetId = null;
                        bool activeLow = Equals(clocked.NamedArguments.FirstOrDefault(a => a.Key == "ActiveLowReset").Value.Value, true);
                        if (resetArgument.Key != null)
                        {
                            string resetName = resetArgument.Value.Value as string;
                            var reset = scope.Fields.FirstOrDefault(pair => pair.Key.Name == resetName).Value;
                            if (reset == null || reset.Kind != IrStorageKind.Input || !reset.Type.Equals(IrType.Logic))
                            { Error("InvalidAsyncResetControl", "AsynchronousReset must name a local Logic4 input.", site, key); return; }
                            resetId = reset.Id;
                        }
                        else if (activeLow)
                        { Error("InvalidAsyncResetControl", "ActiveLowReset requires an asynchronous reset input.", site, key); return; }
                        resetBinding = new AsyncResetProcess(IrIdentity.Element("process", scope.Path, key), domain, clock, Source(site, key), resetId, activeLow);
                    }
                }
                var semantic = compilation.GetSemanticModel(syntax.SyntaxTree);
                var locals = new List<ElaboratedLocal>();
                foreach (var variable in syntax.DescendantNodes().OfType<VariableDeclaratorSyntax>())
                {
                    token.ThrowIfCancellationRequested();
                    if (!(semantic.GetDeclaredSymbol(variable, token) is ILocalSymbol local)) continue;
                    var localKey = key + "/local/" + locals.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + local.Name;
                    var item = new ElaboratedLocal(scope.Path, localKey, local.Name,
                        options.UsesM15Core ? StructuredTypeFacts.ClosedTypeKey(local.Type, scope.Path, widths, depths) : ApiSymbols.TypeKey(local.Type),
                        ValueType(local.Type, scope, variable, false), Source(variable, localKey));
                    Reserve(item.Source);
                    locals.Add(item);
                }
                var intrinsics = new List<IntrinsicUse>();
                var operation = semantic.GetOperation(syntax, token);
                if (operation == null) { Error("UnsupportedProcess", "Process body could not be bound.", syntax, key); return; }
                var processSource = options.IsM17 ? Source(syntax, key) : null;
                var work = new Stack<IOperation>(); work.Push(operation);
                while (work.Count != 0)
                {
                    token.ThrowIfCancellationRequested();
                    var current = work.Pop();
                    if (current is INameOfOperation) continue; // already a compiler constant, never a member invocation.
                    if (current is IInvocationOperation call)
                    {
                        if (!api.IsIntrinsic(call.TargetMethod))
                        {
                            bool descriptionCall = api.Attribute(call.TargetMethod, "ClockedAttribute") != null || api.Attribute(call.TargetMethod, "CombinationalAttribute") != null;
                            Error(descriptionCall ? "DescriptionCall" : "HostOperation", "Only genuine selected hardware intrinsic overloads may be called in a process.", call.Syntax, key); continue;
                        }
                        var intrinsicSource = Source(call.Syntax, key);
                        Reserve(intrinsicSource);
                        string signature = call.TargetMethod.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                        options.ProductionBudget?.Text(intrinsicSource, signature);
                        intrinsics.Add(new IntrinsicUse(signature, intrinsicSource));
                        if (!call.TargetMethod.ReturnsVoid && call.TargetMethod.ReturnType.SpecialType != SpecialType.System_Boolean) ValueType(call.TargetMethod.ReturnType, scope, call.Syntax, true);
                        if (HandleMethod(call.TargetMethod.Name))
                        {
                            var handle = call.Arguments.FirstOrDefault(a => a.Parameter?.Ordinal == 0)?.Value;
                            while (handle is IConversionOperation conversion && conversion.IsImplicit) handle = conversion.Operand;
                            if (!OwnHandle(handle, scope)) Error("InvalidHandle", options.UsesM15Core ? "Hardware handles must bind directly to a declared member or admitted fixed-array element of this instance." : "Hardware handles must bind directly to a declared member of this instance.", call.Syntax, key);
                        }
                    }
                    else if (api.TryValueOperator(current, out _, out var valueOperator))
                    {
                        var intrinsicSource = Source(current.Syntax, key);
                        Reserve(intrinsicSource);
                        string signature = valueOperator.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                        options.ProductionBudget?.Text(intrinsicSource, signature);
                        intrinsics.Add(new IntrinsicUse(signature, intrinsicSource));
                        ValueType(valueOperator.ReturnType, scope, current.Syntax, true);
                    }
                    else if (current is IPropertyReferenceOperation property)
                    {
                        if (!api.IsLiteral(property.Property)) { Error("HostOperation", "User/host property getters are not description evaluators.", property.Syntax, key); continue; }
                        var intrinsicSource = Source(property.Syntax, key);
                        Reserve(intrinsicSource);
                        string signature = property.Property.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                        options.ProductionBudget?.Text(intrinsicSource, signature);
                        intrinsics.Add(new IntrinsicUse(signature, intrinsicSource));
                    }
                    else if (current is IFieldReferenceOperation constant && constant.Field.IsConst) TrackConstant(constant.Field);
                    else if (current is IFieldReferenceOperation field)
                    {
                        if (options.UsesM15Core && api.Attribute(field.Field.ContainingType, "BundleAttribute") != null)
                        {
                            values.Resolve(field.Field.ContainingType, scope.Parameters, field.Syntax, true);
                        }
                        else
                        {
                        if (!OwnField(field, scope)) { Error("InvalidHandle", "Process field reference is outside its declared instance storage.", field.Syntax, key); continue; }
                        var argument = field.Parent as IArgumentOperation;
                        bool arrayHandle = options.UsesM15Core && field.Parent is IArrayElementReferenceOperation element && ReferenceEquals(element.ArrayReference, field) && OwnHandle(element, scope);
                        if (!arrayHandle && (argument == null || argument.Parameter?.Ordinal != 0 || !(argument.Parent is IInvocationOperation parentCall) || !api.IsIntrinsic(parentCall.TargetMethod) || !HandleMethod(parentCall.TargetMethod.Name)))
                            Error("InvalidHandle", "Use explicit Read/Q/Next/Drive; tokens cannot be copied or assigned as CLR state.", field.Syntax, key);
                        }
                    }
                    else if (current is IConversionOperation cast && cast.OperatorMethod != null || current is IBinaryOperation binary && binary.OperatorMethod != null ||
                        current is IUnaryOperation unary && unary.OperatorMethod != null || current is ICompoundAssignmentOperation compound && compound.OperatorMethod != null ||
                        current is IIncrementOrDecrementOperation increment && increment.OperatorMethod != null)
                    { Error("HostOperation", "User-defined operators and conversions are executable methods, not trusted intrinsics.", current.Syntax, key); continue; }
                    else if (current is IObjectCreationOperation creation)
                    {
                        bool literal = options.UsesM15Core && creation.Arguments.Length == 0 && creation.Constructor != null &&
                            creation.Constructor.IsImplicitlyDeclared && creation.Initializer != null &&
                            values.Resolve(creation.Type, scope.Parameters, creation.Syntax, true)?.Definition.Kind == StructuredTypeKind.Bundle;
                        if (!literal) { Error("HostOperation", options.UsesM15Core ? "Only complete admitted bundle struct literals avoid the arbitrary-construction rejection." : "Object/delegate/dynamic/exception/host lifetime operations are outside a hardware process.", current.Syntax, key); continue; }
                    }
                    else if (current is IAnonymousFunctionOperation || current is IDelegateCreationOperation || current is IDynamicInvocationOperation || current is IDynamicMemberReferenceOperation || current is IDynamicObjectCreationOperation || current is IDynamicIndexerAccessOperation || current.Type?.TypeKind == TypeKind.Dynamic || current is IThrowOperation || current is ILockOperation || current is IUsingOperation || current is IInterpolatedStringOperation interpolated && !interpolated.ConstantValue.HasValue)
                    { Error("HostOperation", "Object/delegate/dynamic/exception/host lifetime operations are outside a hardware process.", current.Syntax, key); continue; }
                    else if (current is IArrayElementReferenceOperation indexed)
                    {
                        var argument = indexed.Parent as IArgumentOperation;
                        if (!options.UsesM15Core || !OwnHandle(indexed, scope) || argument == null || argument.Parameter?.Ordinal != 0 ||
                            !(argument.Parent is IInvocationOperation parentCall) || !api.IsIntrinsic(parentCall.TargetMethod) || !HandleMethod(parentCall.TargetMethod.Name))
                            Error("UnsupportedMemory", options.UsesM15Core ? "Array access requires a direct admitted constant/static-loop hardware handle." : "Array-backed hardware operations are not admitted.", current.Syntax, key);
                    }
                    else if (current is IArrayCreationOperation)
                    { Error("UnsupportedMemory", "Array-backed hardware operations are not admitted.", current.Syntax, key); continue; }
                    else if (current is IAwaitOperation)
                    { Error("UnsupportedDelay", "Timed/async process operations are not admitted.", current.Syntax, key); continue; }
                    else if (current is ILoopOperation && (!options.UsesM15Core || !(current is IForLoopOperation)))
                    { Error("UnsupportedProcess", "The bounded process grammar has no loops.", current.Syntax, key); continue; }
                    var children = current.ChildOperations;
                    // Raw compiler operations are visited and charged, but only
                    // retained facts need an individual source location.
                    if (options.UsesM15Core) Reserve(processSource ?? Source(current.Syntax, key), children.Count);
                    foreach (var child in children.Reverse()) work.Push(child);
                }
                var body = (SyntaxNode)syntax.Body ?? syntax.ExpressionBody.Expression;
                Reserve(processSource ?? Source(syntax, key));
                processes.Add(new ElaboratedProcess(scope.Path, key, processSource ?? Source(syntax, key), Source(body, key), clocked == null ? IrProcessKind.Combinational : IrProcessKind.Clocked, clock, locals, intrinsics, resetBinding));
            }

            private static bool HandleMethod(string name) => name == "Read" || name == "Q" || name == "Next" || name == "Drive" || name == "Release";
            private static bool OwnField(IFieldReferenceOperation field, Scope scope) => (scope.Fields.ContainsKey((IFieldSymbol)field.Field.OriginalDefinition) || scope.Values.ContainsKey((IFieldSymbol)field.Field.OriginalDefinition)) &&
                field.Instance is IInstanceReferenceOperation receiver && receiver.ReferenceKind == InstanceReferenceKind.ContainingTypeInstance;
            private bool OwnHandle(IOperation operation, Scope scope)
            {
                while (operation is IConversionOperation conversion && conversion.IsImplicit) operation = conversion.Operand;
                var field = operation as IFieldReferenceOperation;
                if (field != null) return OwnField(field, scope);
                var array = operation as IArrayElementReferenceOperation;
                var owner = array?.ArrayReference as IFieldReferenceOperation;
                int length;
                if (!options.UsesM15Core || array == null || array.Indices.Length != 1 || owner == null || !OwnField(owner, scope) || !scope.Arrays.TryGetValue((IFieldSymbol)owner.Field.OriginalDefinition, out length)) return false;
                var index = array.Indices[0];
                if (index.ConstantValue.HasValue)
                {
                    long number;
                    if (index.ConstantValue.Value is char character) return character < length;
                    return long.TryParse(Convert.ToString(index.ConstantValue.Value, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out number) && number >= 0 && number < length;
                }
                while (index is IConversionOperation converted && converted.OperatorMethod == null && Integral(converted.Type) && Integral(converted.Operand.Type)) index = converted.Operand;
                var local = index as ILocalReferenceOperation;
                var declaration = local?.Local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(token);
                return declaration is VariableDeclaratorSyntax variable && variable.Parent?.Parent is ForStatementSyntax;
            }
            private static bool Integral(ITypeSymbol type) => type != null && (type.SpecialType == SpecialType.System_SByte || type.SpecialType == SpecialType.System_Byte ||
                type.SpecialType == SpecialType.System_Int16 || type.SpecialType == SpecialType.System_UInt16 || type.SpecialType == SpecialType.System_Int32 ||
                type.SpecialType == SpecialType.System_UInt32 || type.SpecialType == SpecialType.System_Int64 || type.SpecialType == SpecialType.System_UInt64 || type.SpecialType == SpecialType.System_Char);

            private void Connect(Pending item)
            {
                token.ThrowIfCancellationRequested();
                TrackAttribute(item.Attribute, item.Child.Path);
                if (options.UsesM15Core) { ConnectValue(item); return; }
                var arguments = item.Attribute.ConstructorArguments;
                if (arguments.Length != 2 || !(arguments[0].Value is string port) || !(arguments[1].Value is string endpoint))
                { Error("InvalidStructure", "Connections require two constant field-path strings.", item.Site, item.Child.Path); return; }
                var childPort = item.Child.Fields.FirstOrDefault(pair => pair.Key.Name == port).Value;
                var parts = endpoint.Split('.');
                var scope = item.Parent;
                if (parts.Length == 0 || parts.Any(part => !Segment(part))) { Error("DanglingConnection", "Endpoint must be a declared field path.", item.Site, item.Child.Path); return; }
                for (int i = 0; i < parts.Length - 1; i++)
                {
                    if (!scope.Children.TryGetValue(parts[i], out var child)) { Error("DanglingConnection", "Endpoint instance path is not declared.", item.Site, item.Child.Path); return; }
                    scope = child;
                }
                var other = scope.Fields.FirstOrDefault(pair => pair.Key.Name == parts[parts.Length - 1]).Value;
                if (childPort == null || other == null) { Error("DanglingConnection", "Connection port is not declared.", item.Site, item.Child.Path); return; }
                var from = childPort.Kind == IrStorageKind.Input ? other : childPort;
                var to = childPort.Kind == IrStorageKind.Input ? childPort : other;
                bool direction = from.Kind == IrStorageKind.Output && to.Kind == IrStorageKind.Input ||
                    from.Kind == IrStorageKind.Input && to.Kind == IrStorageKind.Input && to.Instance.StartsWith(from.Instance + "/", StringComparison.Ordinal) ||
                    from.Kind == IrStorageKind.Output && to.Kind == IrStorageKind.Output && from.Instance.StartsWith(to.Instance + "/", StringComparison.Ordinal);
                if ((childPort.Kind != IrStorageKind.Input && childPort.Kind != IrStorageKind.Output) || !direction || !from.Type.Equals(to.Type))
                { Error("PortMismatch", "Only same-type directed port connections are admitted.", item.Site, item.Child.Path); return; }
                if (connections.Any(c => c.To == to.Id)) { Error("DuplicateConnection", "A port has more than one incoming connection.", item.Site, item.Child.Path); return; }
                var key = ApiSymbols.TypeKey(item.Parent.Type) + "/connect/" + item.Child.Path + "/" + port;
                Reserve(Source(item.Site, key));
                connections.Add(new IrConnection(item.Parent.Path, key, Source(item.Site, key), from.Id, to.Id));
            }

            private void ConnectValue(Pending item)
            {
                var arguments = item.Attribute.ConstructorArguments;
                if (arguments.Length != 2 || !(arguments[0].Value is string port) || !(arguments[1].Value is string path))
                { Error("InvalidStructure", "Connections require two constant declared port paths.", item.Site, item.Child.Path); return; }
                var child = ResolveEndpoint(item.Child, port, item.Child); var other = ResolveEndpoint(item.Parent, path, item.Child);
                if (child == null || other == null)
                { Error("DanglingConnection", "Connection path must resolve actual scalar/array/member ports.", item.Site, item.Child.Path); return; }
                string binding = $"Connection on child '{item.Child.Path}' between child port '{port}' and parent-relative endpoint '{path}'";
                void Reject(string reason)
                {
                    Error("PortMismatch", binding + " " + reason, item.Site, item.Child.Path);
                    foreach (var leaf in child.Leaves)
                        if (leaf.Storage.Kind == IrStorageKind.Input) rejectedChildInputs.Add(leaf.Storage.Id);
                }
                if (child.Shape.TypeId != other.Shape.TypeId || child.Leaves.Count != other.Leaves.Count)
                { Reject($"has different nominal types ('{child.Shape.Definition.DeclarationKey}' and '{other.Shape.Definition.DeclarationKey}')."); return; }
                foreach (var childLeaf in child.Leaves)
                {
                    string role = RelativeMember(childLeaf.MemberPath, child.Prefix);
                    var otherLeaf = other.Leaves.Single(l => RelativeMember(l.MemberPath, other.Prefix) == role);
                    var portStorage = childLeaf.Storage;
                    var from = portStorage.Kind == IrStorageKind.Input ? otherLeaf.Storage : portStorage;
                    var to = portStorage.Kind == IrStorageKind.Input ? portStorage : otherLeaf.Storage;
                    bool direction = from.Kind == IrStorageKind.Output && to.Kind == IrStorageKind.Input && from.Instance != to.Instance &&
                            !from.Instance.StartsWith(to.Instance + "/", StringComparison.Ordinal) && !to.Instance.StartsWith(from.Instance + "/", StringComparison.Ordinal) ||
                        from.Kind == IrStorageKind.Input && to.Kind == IrStorageKind.Input && to.Instance.StartsWith(from.Instance + "/", StringComparison.Ordinal) ||
                        from.Kind == IrStorageKind.Output && to.Kind == IrStorageKind.Output && from.Instance.StartsWith(to.Instance + "/", StringComparison.Ordinal);
                    if (portStorage.Kind != IrStorageKind.Input && portStorage.Kind != IrStorageKind.Output)
                    { Reject($"requires an input or output for the child port, which is {portStorage.Kind}."); return; }
                    if (!direction)
                    {
                        Reject(from.Kind == IrStorageKind.Output && to.Kind == IrStorageKind.Input && from.Instance == to.Instance
                            ? "cannot connect an output to an input of the same instance. A child input can use an ancestor input or an output from a separate branch of the hierarchy."
                            : $"has an unsupported direction or scope ({from.Kind} on '{from.Instance}' to {to.Kind} on '{to.Instance}').");
                        return;
                    }
                    if (!from.Type.Equals(to.Type))
                    { Reject($"has incompatible physical port types at member '{role}'."); return; }
                    if (!incoming.Add(to.Id)) { Error("DuplicateConnection", "A port leaf has more than one incoming connection.", item.Site, item.Child.Path); return; }
                    string key = ApiSymbols.TypeKey(item.Parent.Type) + "/connect/" + item.Child.Path + "/" + port + (role.Length == 0 ? "" : "/" + role);
                    var origin = Source(item.Site, key); Reserve(origin);
                    var connection = new IrConnection(item.Parent.Path, key, origin, from.Id, to.Id);
                    connections.Add(connection);
                    if (item.Child.ContextIds.Count != 0)
                    {
                        ReserveCopy(origin, 1L + item.Child.ContextIds.Count + item.Child.BindingIds.Count);
                        origins.Add(new StructuredElementOrigin(StructuredIdentity.Origin(connection.Id, key), connection.Id, key, origin,
                            contextIds: item.Child.ContextIds, bindingIds: item.Child.BindingIds));
                    }
                }
            }
            private Endpoint ResolveEndpoint(Scope scope, string path, Scope environment)
            {
                ReserveEndpointParts(path);
                var parts = path.Split('.');
                if (parts.Length == 0) return null;
                for (int at = 0; at < parts.Length; at++)
                {
                    string name; int? index;
                    if (!PathPart(parts[at], environment, out name, out index)) return null;
                    Scope child;
                    if (!index.HasValue && scope.Children.TryGetValue(name, out child)) { scope = child; continue; }
                    Dictionary<int, Scope> repeated;
                    if (index.HasValue && scope.RepeatedChildren.TryGetValue(name, out repeated))
                    { if (!repeated.TryGetValue(index.Value, out child)) return null; scope = child; continue; }
                    var entry = scope.Values.FirstOrDefault(p => p.Key.Name == name);
                    if (entry.Key == null || scope.Arrays.ContainsKey(entry.Key) != index.HasValue) return null;
                    var value = entry.Value.SingleOrDefault(v => v.Index == index);
                    if (value == null) return null;
                    var shape = values.FindById(value.TypeId);
                    string prefix = "";
                    for (int member = at + 1; member < parts.Length; member++)
                    {
                        string memberName; int? memberIndex;
                        if (!PathPart(parts[member], environment, out memberName, out memberIndex) || memberIndex.HasValue || shape.Definition.Kind != StructuredTypeKind.Bundle) return null;
                        var declared = shape.Definition.BundleMembers.SingleOrDefault(m => m.Name == memberName);
                        if (declared == null) return null;
                        shape = values.FindById(declared.TypeId);
                        prefix += (prefix.Length == 0 ? "" : ".") + memberName;
                    }
                    ReserveCopy(value.Source, value.Leaves.Count);
                    return new Endpoint { Shape = shape, Prefix = prefix,
                        Leaves = value.Leaves.Where(l => prefix.Length == 0 || l.MemberPath == prefix || l.MemberPath.StartsWith(prefix + ".", StringComparison.Ordinal)).ToArray() };
                }
                return null;
            }
            private static string RelativeMember(string path, string prefix) => prefix.Length == 0 ? path : path == prefix ? "" : path.Substring(prefix.Length + 1);

            private void CheckClocks()
            {
                var incoming = connections.ToDictionary(c => c.To, c => c.From, StringComparer.Ordinal);
                var roots = new HashSet<string>(StringComparer.Ordinal);
                foreach (var process in processes.Where(p => p.Kind == IrProcessKind.Clocked && p.Clock != null))
                {
                    token.ThrowIfCancellationRequested();
                    string clock = process.Clock;
                    var seen = new HashSet<string>(StringComparer.Ordinal);
                    while (incoming.TryGetValue(clock, out var parent) && seen.Add(clock)) clock = parent;
                    var root = storage.FirstOrDefault(s => s.Id == clock);
                    if (root == null || root.Kind != IrStorageKind.Input || root.Instance != "top") findings.Add(new FrontendFinding("InvalidTrigger", "Clock must forward from one root Logic4 input.", process.Source));
                    roots.Add(clock);
                }
                int maximum = options.IsM31 ? MultiClockMetadata.MaximumResolvedRoots : options.UsesClockDomains || options.UsesAsyncRegisterReset ? 2 : 1;
                if (roots.Count > maximum) findings.Add(new FrontendFinding("UnsupportedClockDomain",
                    "Independent native clock roots exceed the selected profile limit.", processes.First(p => p.Kind == IrProcessKind.Clocked).Source));
            }

            private void TrackAttribute(AttributeData attribute, string key)
            {
                var syntax = attribute?.ApplicationSyntaxReference?.GetSyntax(token) as AttributeSyntax;
                if (syntax == null || !compilation.ContainsSyntaxTree(syntax.SyntaxTree)) return;
                Source(syntax, key);
                if (syntax.ArgumentList == null) return;
                var semantic = compilation.GetSemanticModel(syntax.SyntaxTree);
                foreach (var argument in syntax.ArgumentList.Arguments) TrackConstants(semantic.GetOperation(argument.Expression, token));
            }

            private void TrackConstant(IFieldSymbol field)
            {
                if (options.UsesM15Core && trackedConstants.Count >= 100000 && !trackedConstants.Contains(field.OriginalDefinition))
                {
                    Error("ResourceLimit", "M15 compiler-constant closure exceeds its finite element budget.",
                        field.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(token), ApiSymbols.DeclarationKey(field));
                    return;
                }
                if (!trackedConstants.Contains(field.OriginalDefinition)) Reserve(null);
                if (trackedConstants.Add(field.OriginalDefinition)) constantQueue.Enqueue(field);
                if (drainingConstants || options.UsesM15Core && values != null && values.IsResolving) return;
                DrainConstants();
            }

            private void DrainConstants()
            {
                drainingConstants = true;
                try
                {
                    while (constantQueue.Count != 0)
                    {
                        token.ThrowIfCancellationRequested();
                        var current = constantQueue.Dequeue();
                        foreach (var declaration in current.DeclaringSyntaxReferences.Where(d => compilation.ContainsSyntaxTree(d.SyntaxTree)))
                        {
                            var syntax = declaration.GetSyntax(token);
                            Source(syntax, ApiSymbols.DeclarationKey(current));
                            if (syntax is VariableDeclaratorSyntax variable && variable.Initializer != null)
                            {
                                var operation = compilation.GetSemanticModel(syntax.SyntaxTree).GetOperation(variable.Initializer.Value, token);
                                if (options.UsesM15Core) RecordConstant(current, variable.Initializer.Value, operation);
                                TrackConstants(operation);
                            }
                            else if (options.UsesM15Core && syntax is EnumMemberDeclarationSyntax member && member.EqualsValue != null)
                            {
                                var operation = compilation.GetSemanticModel(syntax.SyntaxTree).GetOperation(member.EqualsValue.Value, token);
                                RecordConstant(current, member.EqualsValue.Value, operation);
                                TrackConstants(operation);
                            }
                        }
                    }
                }
                finally { drainingConstants = false; }
            }

            private void TrackConstants(IOperation operation)
            {
                if (operation == null) return;
                var work = new Stack<IOperation>(); work.Push(operation);
                while (work.Count != 0)
                {
                    token.ThrowIfCancellationRequested();
                    var current = work.Pop();
                    if (options.UsesM15Core && current is INameOfOperation) continue;
                    if (current is IFieldReferenceOperation field && field.Field.IsConst) TrackConstant(field.Field);
                    foreach (var child in current.ChildOperations) { Reserve(null); work.Push(child); }
                }
            }

            private void RecordConstant(IFieldSymbol field, SyntaxNode initializer, IOperation operation)
            {
                string key = ApiSymbols.DeclarationKey(field);
                if (constants.ContainsKey(key)) return;
                StructuredBindingKind kind;
                string value; string typeId = null;
                if (field.Type.TypeKind == TypeKind.Enum && api.Attribute(field.Type, "BitWidthAttribute") != null)
                {
                    var shape = values.Resolve(api.TypeSymbol("EnumBits`1").Construct(field.Type), scopes["top"].Parameters, initializer, true);
                    if (shape == null) return;
                    kind = StructuredBindingKind.Enum; typeId = shape.TypeId; value = Convert.ToString(field.ConstantValue, CultureInfo.InvariantCulture);
                }
                else if (field.ConstantValue is bool boolean) { kind = StructuredBindingKind.Boolean; value = boolean ? "true" : "false"; }
                else if (field.Type.SpecialType == SpecialType.System_String)
                { kind = StructuredBindingKind.String; value = field.ConstantValue as string; }
                else if (field.ConstantValue is char character) { kind = StructuredBindingKind.Integer; value = ((int)character).ToString(CultureInfo.InvariantCulture); }
                else if (field.ConstantValue is sbyte || field.ConstantValue is byte || field.ConstantValue is short ||
                    field.ConstantValue is ushort || field.ConstantValue is int || field.ConstantValue is uint ||
                    field.ConstantValue is long || field.ConstantValue is ulong)
                { kind = StructuredBindingKind.Integer; value = Convert.ToString(field.ConstantValue, CultureInfo.InvariantCulture); }
                else
                {
                    Error("UnsupportedType", "Named M15 compiler constants require integral, Boolean or string data.", initializer, key);
                    return;
                }
                var source = Source(initializer, key);
                Reserve(source);
                options.ProductionBudget.Text(source, key, field.Name, value);
                constants.Add(key, new ElaboratedConstant(key, field.Name, kind, value, source, ConstantDependencies(operation), typeId));
            }

            private IReadOnlyList<string> WidthDependencies(ITypeSymbol width)
            {
                return AttributeDependencies(api.Attribute(width, "BitWidthAttribute"));
            }
            private IReadOnlyList<string> AttributeDependencies(AttributeData attribute)
            {
                var syntax = attribute?.ApplicationSyntaxReference?.GetSyntax(token) as AttributeSyntax;
                if (syntax?.ArgumentList == null || !compilation.ContainsSyntaxTree(syntax.SyntaxTree)) return new string[0];
                var semantic = compilation.GetSemanticModel(syntax.SyntaxTree);
                var dependencies = new HashSet<string>(StringComparer.Ordinal);
                foreach (var argument in syntax.ArgumentList.Arguments)
                    foreach (var dependency in ConstantDependencies(semantic.GetOperation(argument.Expression, token)))
                    { ReserveCopy(null, 1); dependencies.Add(dependency); }
                ReserveCopy(null, 2L * dependencies.Count);
                return dependencies.OrderBy(x => x, StringComparer.Ordinal).ToArray();
            }

            private IEnumerable<string> ConstantDependencies(IOperation operation)
            {
                var result = new HashSet<string>(StringComparer.Ordinal);
                if (operation == null) return result;
                var work = new Stack<IOperation>(); work.Push(operation);
                while (work.Count != 0)
                {
                    token.ThrowIfCancellationRequested();
                    var current = work.Pop();
                    if (current is INameOfOperation) continue;
                    var field = current as IFieldReferenceOperation;
                    if (field != null && field.Field.IsConst && field.Field.DeclaringSyntaxReferences.Any(d => compilation.ContainsSyntaxTree(d.SyntaxTree)))
                    {
                        string key = ApiSymbols.DeclarationKey(field.Field);
                        if (!result.Contains(key)) { Reserve(null); options.ProductionBudget?.Text(null, key); }
                        result.Add(key);
                    }
                    foreach (var child in current.ChildOperations) { Reserve(null); work.Push(child); }
                }
                return result;
            }
        }
    }
}
