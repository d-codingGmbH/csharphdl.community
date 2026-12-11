using System;
using System.Collections.Generic;
using System.Linq;
using CSharpHDL.Model;

namespace CSharpHDL.Compiler
{
    public sealed class ElaborationOptions
    {
        // Retain the original three-argument signature for already compiled callers.
        public ElaborationOptions(string sourceRoot, int maxInstances, int maxDepth)
            : this(sourceRoot, maxInstances, maxDepth, null) { }
        public ElaborationOptions(string sourceRoot = null, int maxInstances = 256, int maxDepth = 32, string profile = null)
            : this(sourceRoot, maxInstances, maxDepth, profile, null) { }
        private ElaborationOptions(string sourceRoot, int maxInstances, int maxDepth, string profile, StructuredProductionBudget budget)
        {
            if (maxInstances < 1 || maxDepth < 1) throw new ArgumentOutOfRangeException(nameof(maxInstances));
            SourceRoot = sourceRoot; MaxInstances = maxInstances; MaxDepth = maxDepth;
            Profile = string.IsNullOrEmpty(profile) ? IrProfile.Current.Id : profile;
            ProductionBudget = budget;
        }
        /// <summary>Uses the normal source project bounds for the selected hardware profile.</summary>
        public static ElaborationOptions ForProject(string sourceRoot, string profile)
            => profile == IrProfile.M17.Id
                ? new ElaborationOptions(sourceRoot, StructuredLimits.M17MaximumStructuralElements, StructuredLimits.M17MaximumHierarchyDepth, profile)
                : profile == IrProfile.M31.Id
                    ? new ElaborationOptions(sourceRoot, MultiClockMetadata.MaximumResolvedInstances, profile: profile)
                : new ElaborationOptions(sourceRoot, profile: profile);

        internal int AggregateArrayLimit => IsM17 ? StructuredLimits.M17MaximumStructuralElements : 256;
        public string SourceRoot { get; }
        public int MaxInstances { get; }
        public int MaxDepth { get; }
        public string Profile { get; }
        public bool IsM15 => Profile == "m15-v1";
        public bool IsM16 => Profile == "m16-v1";
        public bool IsM17 => Profile == "m17-v1";
        public bool IsM30 => Profile == "m30-v1";
        public bool IsM31 => Profile == "m31-v1";
        public bool UsesFixedPoint => Profile == IrProfile.FixedPoint.Id;
        public bool UsesAsyncRegisterReset => Profile == IrProfile.AsyncRegisterReset.Id;
        public bool UsesClockDomains => IsM30 || IsM31;
        public bool UsesMemoryCore => IsM16 || IsM17;
        public bool UsesM15Core => IsM15 || UsesMemoryCore || IsM30 || IsM31;
        public bool IsSupportedProfile => Profile == IrProfile.Current.Id || UsesM15Core || UsesAsyncRegisterReset || UsesFixedPoint;
        internal StructuredProductionBudget ProductionBudget { get; }
        internal NativeRegisterGenerationPlan RegisterPlan { get; private set; }
        internal ElaborationOptions WithRegisterPlan(NativeRegisterGenerationPlan plan)
        { var result = new ElaborationOptions(SourceRoot, MaxInstances, MaxDepth, Profile, ProductionBudget); result.RegisterPlan = plan; return result; }
        internal ElaborationOptions ForAnalysis()
            => UsesM15Core ? new ElaborationOptions(SourceRoot, MaxInstances, MaxDepth, Profile, new StructuredProductionBudget(IsM17 || IsM30 || IsM31, IsM17)) : this;
    }

    public sealed class FrontendFinding
    {
        public FrontendFinding(string code, string message, IrSource source, string compilerDiagnostic = null, string ruleId = null, IEnumerable<IrSource> additionalSources = null)
        { Code = code; Message = message; Source = source; CompilerDiagnostic = compilerDiagnostic; RuleId = ruleId; AdditionalSources = Array.AsReadOnly((additionalSources ?? Enumerable.Empty<IrSource>()).ToArray()); }
        public string Code { get; }
        public string Message { get; }
        public IrSource Source { get; }
        public string CompilerDiagnostic { get; }
        public string RuleId { get; }
        public IReadOnlyList<IrSource> AdditionalSources { get; }
    }

    public sealed class IntrinsicUse
    {
        public IntrinsicUse(string signature, IrSource source) { Signature = signature; Source = source; }
        public string Signature { get; }
        public IrSource Source { get; }
    }

    public sealed class ElaboratedWidth
    {
        public ElaboratedWidth(string instance, string parameterKey, int width)
            : this(instance, parameterKey, width, null, null, null, null) { }
        public ElaboratedWidth(string instance, string parameterKey, int width, string argumentDeclaration,
            IrSource source, IrSource argumentSource, string trustedApiIdentity)
            : this(instance, parameterKey, width, argumentDeclaration, source, argumentSource, trustedApiIdentity, null) { }
        public ElaboratedWidth(string instance, string parameterKey, int width, string argumentDeclaration,
            IrSource source, IrSource argumentSource, string trustedApiIdentity, IEnumerable<string> dependencyDeclarations)
        {
            Instance = instance; ParameterKey = parameterKey; Width = width; ArgumentDeclaration = argumentDeclaration;
            Source = source; ArgumentSource = argumentSource; TrustedApiIdentity = trustedApiIdentity;
            DependencyDeclarations = Array.AsReadOnly((dependencyDeclarations ?? Enumerable.Empty<string>()).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray());
        }
        public string Instance { get; }
        public string ParameterKey { get; }
        public int Width { get; }
        public string ArgumentDeclaration { get; }
        public IrSource Source { get; }
        public IrSource ArgumentSource { get; }
        public string TrustedApiIdentity { get; }
        public IReadOnlyList<string> DependencyDeclarations { get; }
    }

    public sealed class ElaboratedConstant
    {
        public ElaboratedConstant(string declarationKey, string name, StructuredBindingKind kind, string value, IrSource source,
            IEnumerable<string> dependencyDeclarations)
            : this(declarationKey, name, kind, value, source, dependencyDeclarations, null) { }
        public ElaboratedConstant(string declarationKey, string name, StructuredBindingKind kind, string value, IrSource source,
            IEnumerable<string> dependencyDeclarations, string typeId)
        {
            DeclarationKey = declarationKey; Name = name; Kind = kind; Value = value; Source = source;
            TypeId = typeId;
            DependencyDeclarations = Array.AsReadOnly(dependencyDeclarations.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray());
        }
        public string DeclarationKey { get; }
        public string Name { get; }
        public StructuredBindingKind Kind { get; }
        public string Value { get; }
        public string TypeId { get; }
        public IrSource Source { get; }
        public IReadOnlyList<string> DependencyDeclarations { get; }
    }

    public sealed class ElaboratedLocal
    {
        public ElaboratedLocal(string instance, string key, string name, string typeKey, IrType hardwareType, IrSource source)
        { Id = IrIdentity.Element("local", instance, key); Key = key; Name = name; TypeKey = typeKey; HardwareType = hardwareType; Source = source; }
        public string Id { get; }
        public string Key { get; }
        public string Name { get; }
        public string TypeKey { get; }
        public IrType HardwareType { get; }
        public IrSource Source { get; }
    }

    /// <summary>Bound declaration inventory; expressions/process bodies are lowered in the compiler.</summary>
    public sealed class ElaboratedProcess
    {
        public ElaboratedProcess(string instance, string key, IrSource source, IrSource body, IrProcessKind kind, string clock,
            IEnumerable<ElaboratedLocal> locals, IEnumerable<IntrinsicUse> intrinsics)
            : this(instance, key, source, body, kind, clock, locals, intrinsics, null) { }
        internal ElaboratedProcess(string instance, string key, IrSource source, IrSource body, IrProcessKind kind, string clock,
            IEnumerable<ElaboratedLocal> locals, IEnumerable<IntrinsicUse> intrinsics, AsyncResetProcess resetBinding)
        {
            Instance = instance; Key = key; Id = IrIdentity.Element("process", instance, key); Source = source; Body = body; Kind = kind; Clock = clock;
            Locals = Array.AsReadOnly(locals.ToArray()); Intrinsics = Array.AsReadOnly(intrinsics.ToArray());
            ResetBinding = resetBinding;
        }
        public string Id { get; }
        public string Instance { get; }
        public string Key { get; }
        public IrSource Source { get; }
        public IrSource Body { get; }
        public IrProcessKind Kind { get; }
        public string Clock { get; }
        public IReadOnlyList<ElaboratedLocal> Locals { get; }
        public IReadOnlyList<IntrinsicUse> Intrinsics { get; }
        internal AsyncResetProcess ResetBinding { get; }
    }

    public sealed class ResolvedLogicSourceDriverBinding
    {
        public ResolvedLogicSourceDriverBinding(string storageId, string netStorageId) { StorageId = storageId; NetStorageId = netStorageId; }
        public string StorageId { get; }
        public string NetStorageId { get; }
    }

    /// <summary>Symbol-free structural discovery, not a verified executable process IR or generated descriptor.</summary>
    public sealed class ElaboratedDesign
    {
        public ElaboratedDesign(string root, IEnumerable<IrSourceFile> sources, IEnumerable<IrInstance> instances, IEnumerable<IrStorage> storage,
            IEnumerable<ElaboratedProcess> processes, IEnumerable<IrConnection> connections, IEnumerable<ElaboratedWidth> widths = null)
            : this(root, sources, instances, storage, processes, connections, widths, null, IrProfile.Current.Id) { }
        public ElaboratedDesign(string root, IEnumerable<IrSourceFile> sources, IEnumerable<IrInstance> instances, IEnumerable<IrStorage> storage,
            IEnumerable<ElaboratedProcess> processes, IEnumerable<IrConnection> connections, IEnumerable<ElaboratedWidth> widths,
            IEnumerable<StructuredDeclaredTypeBinding> typeBindings, string profile)
            : this(root, sources, instances, storage, processes, connections, widths, typeBindings, profile, null) { }
        public ElaboratedDesign(string root, IEnumerable<IrSourceFile> sources, IEnumerable<IrInstance> instances, IEnumerable<IrStorage> storage,
            IEnumerable<ElaboratedProcess> processes, IEnumerable<IrConnection> connections, IEnumerable<ElaboratedWidth> widths,
            IEnumerable<StructuredDeclaredTypeBinding> typeBindings, string profile, IEnumerable<ElaboratedConstant> constants)
            : this(root, sources, instances, storage, processes, connections, widths, typeBindings, profile, constants, null, null, null, null) { }
        public ElaboratedDesign(string root, IEnumerable<IrSourceFile> sources, IEnumerable<IrInstance> instances, IEnumerable<IrStorage> storage,
            IEnumerable<ElaboratedProcess> processes, IEnumerable<IrConnection> connections, IEnumerable<ElaboratedWidth> widths,
            IEnumerable<StructuredDeclaredTypeBinding> typeBindings, string profile, IEnumerable<ElaboratedConstant> constants,
            IEnumerable<ElaboratedValueShape> valueTypes, IEnumerable<ElaboratedStorageValue> storageValues,
            IEnumerable<ElaboratedStorageArray> storageArrays, StructuredDeclaredCatalog catalog)
            : this(root, sources, instances, storage, processes, connections, widths, typeBindings, profile, constants, valueTypes, storageValues, storageArrays, catalog, null) { }
        public ElaboratedDesign(string root, IEnumerable<IrSourceFile> sources, IEnumerable<IrInstance> instances, IEnumerable<IrStorage> storage,
            IEnumerable<ElaboratedProcess> processes, IEnumerable<IrConnection> connections, IEnumerable<ElaboratedWidth> widths,
            IEnumerable<StructuredDeclaredTypeBinding> typeBindings, string profile, IEnumerable<ElaboratedConstant> constants,
            IEnumerable<ElaboratedValueShape> valueTypes, IEnumerable<ElaboratedStorageValue> storageValues,
            IEnumerable<ElaboratedStorageArray> storageArrays, StructuredDeclaredCatalog catalog, MemoryModelMetadata memoryMetadata, MultiClockMetadata clockMetadata = null)
            : this(root, sources, instances, storage, processes, connections, widths, typeBindings, profile, constants, valueTypes, storageValues, storageArrays, catalog, memoryMetadata, clockMetadata, null) { }
        public ElaboratedDesign(string root, IEnumerable<IrSourceFile> sources, IEnumerable<IrInstance> instances, IEnumerable<IrStorage> storage,
            IEnumerable<ElaboratedProcess> processes, IEnumerable<IrConnection> connections, IEnumerable<ElaboratedWidth> widths,
            IEnumerable<StructuredDeclaredTypeBinding> typeBindings, string profile, IEnumerable<ElaboratedConstant> constants,
            IEnumerable<ElaboratedValueShape> valueTypes, IEnumerable<ElaboratedStorageValue> storageValues,
            IEnumerable<ElaboratedStorageArray> storageArrays, StructuredDeclaredCatalog catalog, MemoryModelMetadata memoryMetadata, MultiClockMetadata clockMetadata,
            IEnumerable<ResolvedLogicSourceDriverBinding> resolutionBindings)
            : this(root, sources, instances, storage, processes, connections, widths, typeBindings, profile, constants,
                valueTypes, storageValues, storageArrays, catalog, memoryMetadata, clockMetadata, resolutionBindings, null) { }
        internal ElaboratedDesign(string root, IEnumerable<IrSourceFile> sources, IEnumerable<IrInstance> instances, IEnumerable<IrStorage> storage,
            IEnumerable<ElaboratedProcess> processes, IEnumerable<IrConnection> connections, IEnumerable<ElaboratedWidth> widths,
            IEnumerable<StructuredDeclaredTypeBinding> typeBindings, string profile, IEnumerable<ElaboratedConstant> constants,
            IEnumerable<ElaboratedValueShape> valueTypes, IEnumerable<ElaboratedStorageValue> storageValues,
            IEnumerable<ElaboratedStorageArray> storageArrays, StructuredDeclaredCatalog catalog, MemoryModelMetadata memoryMetadata, MultiClockMetadata clockMetadata,
            IEnumerable<ResolvedLogicSourceDriverBinding> resolutionBindings, IEnumerable<AsyncRegisterValue> resetValues)
        {
            Root = root; Sources = Array.AsReadOnly(sources.OrderBy(x => x.Path, StringComparer.Ordinal).ToArray());
            Instances = Array.AsReadOnly(instances.OrderBy(x => x.Id, StringComparer.Ordinal).ToArray());
            Storage = Array.AsReadOnly(storage.OrderBy(x => x.Id, StringComparer.Ordinal).ToArray());
            Processes = Array.AsReadOnly(processes.OrderBy(x => x.Id, StringComparer.Ordinal).ToArray());
            Connections = Array.AsReadOnly(connections.OrderBy(x => x.Id, StringComparer.Ordinal).ToArray());
            Widths = Array.AsReadOnly((widths ?? Enumerable.Empty<ElaboratedWidth>()).OrderBy(x => x.Instance, StringComparer.Ordinal).ThenBy(x => x.ParameterKey, StringComparer.Ordinal).ToArray());
            TypeBindings = Array.AsReadOnly((typeBindings ?? Enumerable.Empty<StructuredDeclaredTypeBinding>()).ToArray());
            Profile = profile;
            Constants = Array.AsReadOnly((constants ?? Enumerable.Empty<ElaboratedConstant>()).OrderBy(x => x.DeclarationKey, StringComparer.Ordinal).ToArray());
            ValueTypes = Array.AsReadOnly((valueTypes ?? Enumerable.Empty<ElaboratedValueShape>()).OrderBy(x => x.TypeId, StringComparer.Ordinal).ToArray());
            StorageValues = Array.AsReadOnly((storageValues ?? Enumerable.Empty<ElaboratedStorageValue>()).ToArray());
            StorageArrays = Array.AsReadOnly((storageArrays ?? Enumerable.Empty<ElaboratedStorageArray>()).ToArray());
            Catalog = catalog ?? new StructuredDeclaredCatalog(); MemoryMetadata = memoryMetadata; ClockMetadata = clockMetadata;
            ResolutionBindings = Array.AsReadOnly((resolutionBindings ?? Enumerable.Empty<ResolvedLogicSourceDriverBinding>()).OrderBy(b => b.StorageId, StringComparer.Ordinal).ToArray());
            ResetValues = Array.AsReadOnly((resetValues ?? Enumerable.Empty<AsyncRegisterValue>()).ToArray());
        }
        public string Root { get; }
        public IReadOnlyList<IrSourceFile> Sources { get; }
        public IReadOnlyList<IrInstance> Instances { get; }
        public IReadOnlyList<IrStorage> Storage { get; }
        public IReadOnlyList<ElaboratedProcess> Processes { get; }
        public IReadOnlyList<IrConnection> Connections { get; }
        public IReadOnlyList<ElaboratedWidth> Widths { get; }
        public IReadOnlyList<StructuredDeclaredTypeBinding> TypeBindings { get; }
        public string Profile { get; }
        internal IReadOnlyList<AsyncRegisterValue> ResetValues { get; }
        public IReadOnlyList<ElaboratedConstant> Constants { get; }
        public IReadOnlyList<ElaboratedValueShape> ValueTypes { get; }
        public IReadOnlyList<ElaboratedStorageValue> StorageValues { get; }
        public IReadOnlyList<ElaboratedStorageArray> StorageArrays { get; }
        public StructuredDeclaredCatalog Catalog { get; }
        public MemoryModelMetadata MemoryMetadata { get; }
        public MultiClockMetadata ClockMetadata { get; }
        public IReadOnlyList<ResolvedLogicSourceDriverBinding> ResolutionBindings { get; }
    }

    public sealed class ElaborationResult
    {
        public ElaborationResult(ElaboratedDesign design, IEnumerable<FrontendFinding> findings)
        { Findings = Array.AsReadOnly(findings.ToArray()); Design = Findings.Count == 0 ? design : null; }
        public ElaboratedDesign Design { get; }
        public IReadOnlyList<FrontendFinding> Findings { get; }
        public bool Success => Design != null && Findings.Count == 0;
    }
}
