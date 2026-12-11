using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;

namespace CSharpHDL.Model
{
    public enum StructuredTypeKind { Scalar, Enum, Bundle }
    public enum StructuredAggregateKind { Scalar, Array }
    public enum StructuredConstructKind { Repeat, Select, Array, ProcessLoop }
    public enum StructuredBindingKind { Width, Integer, Boolean, Enum, String, Type }
    public enum StructuredStreamDirection { Source, Sink }

    // Closed immutable records. Only the verifier admits them as an executable catalog.
    public abstract class StructuredRecord { internal abstract void CountInto(StructuredCounter count); }
    internal sealed class StructuredCounter
    {
        internal long Items, Work;
        private readonly NativeLimits selected;
        private readonly CancellationToken token;
        private long producer;
        private IrSource selectedSource;
        internal StructuredCounter() { }
        internal StructuredCounter(NativeLimits selected, CancellationToken token = default(CancellationToken))
        { this.selected = selected ?? throw new ArgumentNullException(nameof(selected)); this.token = token; }
        internal void Item()
        {
            if (selected == null) { Items++; Work++; if (Items > 100000) Limit(); return; }
            token.ThrowIfCancellationRequested();
            if (Items >= Math.Min(1000000, selected.MaxCatalogItems) || Work >= Math.Min(67108864, selected.MaxDecodedWork)) M17Limit();
            Items++; Work++;
        }
        internal void Text(params string[] values)
        {
            foreach (var value in values) if (value != null)
            {
                if (selected == null) { Work += value.Length; if (Work > 16777216) Limit(); }
                else
                {
                    token.ThrowIfCancellationRequested();
                    if (value.Length > Math.Min(67108864, Math.Min(selected.MaxDecodedWork, selected.MaxTextCharacters)) - Work) M17Limit();
                    Work += value.Length;
                }
            }
        }
        internal void Copy()
        { token.ThrowIfCancellationRequested(); if (selected != null && producer >= Math.Min(1000000, selected.MaxProducerWork)) M17Limit(); producer++; }
        internal void Source(IrSource source) { if (source == null) return; if (selected != null) selectedSource = source; Item(); Text(source.Path, source.Hash, source.Declaration, source.Start.ToString(CultureInfo.InvariantCulture), source.Length.ToString(CultureInfo.InvariantCulture)); }
        internal void Records<T>(IEnumerable<T> records) where T : StructuredRecord { foreach (var record in records) record.CountInto(this); }
        internal void Strings(IEnumerable<string> values) { foreach (var value in values) { Item(); Text(value); } }
        internal void Indices(IEnumerable<int> values) { foreach (var value in values) { Item(); Text(value.ToString(CultureInfo.InvariantCulture)); } }
        internal static void Limit() { throw new InvalidIrException(new[] { new IrFinding("ResourceLimit", "M15 catalog exceeds its finite record/text budget.", "", null) }); }
        private void M17Limit() { throw new InvalidIrException(new[] { new IrFinding("ResourceLimit", "Selected M17 scalar catalog exceeds its finite record/text/copy budget.", "", selectedSource) }); }
    }
    internal static class StructuredData
    {
        internal static ReadOnlyCollection<T> Copy<T>(IEnumerable<T> values)
        {
            var result = new List<T>();
            foreach (var value in values ?? Enumerable.Empty<T>())
            {
                if (result.Count >= 100000) StructuredCounter.Limit();
                if (ReferenceEquals(value, null)) throw new ArgumentException("Null catalog entries are not permitted.");
                result.Add(value);
            }
            return result.AsReadOnly();
        }
        internal static ReadOnlyCollection<T> CopySelected<T>(IEnumerable<T> values, StructuredCounter count, Action<T> charge)
        {
            var result = new List<T>();
            foreach (var value in values ?? Enumerable.Empty<T>())
            {
                count.Copy();
                if (ReferenceEquals(value, null)) throw new ArgumentException("Null catalog entries are not permitted.", nameof(values));
                charge(value); result.Add(value);
            }
            return result.AsReadOnly();
        }
    }

    public sealed class StructuredLimits : StructuredRecord
    {
        public const int M17MaximumStructuralElements = 100000;
        public const int M17MaximumHierarchyDepth = 256;

        internal bool HasM17HierarchyBounds => MaxInstances > 0 && MaxInstances <= M17MaximumStructuralElements &&
            MaxHierarchyDepth > 0 && MaxHierarchyDepth <= M17MaximumHierarchyDepth &&
            MaxArrayLength >= 0 && MaxArrayLength <= M17MaximumStructuralElements;

        public StructuredLimits(int maxWidth = 1048576, int maxInstances = 256, int maxHierarchyDepth = 32, int maxArrayLength = 256,
            int maxExpansionWork = 100000, int maxElements = 100000, int maxDepth = 128, int maxCanonicalCharacters = 16777216,
            long maxRuntimeWork = 10000000, long maxStoredBits = 4194304)
        {
            MaxWidth = maxWidth; MaxInstances = maxInstances; MaxHierarchyDepth = maxHierarchyDepth; MaxArrayLength = maxArrayLength;
            MaxExpansionWork = maxExpansionWork; MaxElements = maxElements; MaxDepth = maxDepth; MaxCanonicalCharacters = maxCanonicalCharacters;
            MaxRuntimeWork = maxRuntimeWork; MaxStoredBits = maxStoredBits;
        }
        public int MaxWidth { get; } public int MaxInstances { get; } public int MaxHierarchyDepth { get; } public int MaxArrayLength { get; }
        public int MaxExpansionWork { get; } public int MaxElements { get; } public int MaxDepth { get; } public int MaxCanonicalCharacters { get; }
        public long MaxRuntimeWork { get; } public long MaxStoredBits { get; }
        internal override void CountInto(StructuredCounter c) { c.Item(); c.Text(MaxWidth.ToString(CultureInfo.InvariantCulture), MaxInstances.ToString(CultureInfo.InvariantCulture), MaxHierarchyDepth.ToString(CultureInfo.InvariantCulture), MaxArrayLength.ToString(CultureInfo.InvariantCulture), MaxExpansionWork.ToString(CultureInfo.InvariantCulture), MaxElements.ToString(CultureInfo.InvariantCulture), MaxDepth.ToString(CultureInfo.InvariantCulture), MaxCanonicalCharacters.ToString(CultureInfo.InvariantCulture), MaxRuntimeWork.ToString(CultureInfo.InvariantCulture), MaxStoredBits.ToString(CultureInfo.InvariantCulture)); }
    }
    public sealed class StructuredTypeDefinition : StructuredRecord
    {
        public StructuredTypeDefinition(string id, StructuredTypeKind kind, string declarationKey, IrType type, IrSource source = null, string trustedApiIdentity = null,
            IEnumerable<string> closedTypeArguments = null, string enumUnderlyingType = null, IEnumerable<StructuredEnumMember> enumMembers = null, IEnumerable<StructuredBundleMember> bundleMembers = null)
        { Id = id; Kind = kind; DeclarationKey = declarationKey; Type = type; Source = source; TrustedApiIdentity = trustedApiIdentity; ClosedTypeArguments = StructuredData.Copy(closedTypeArguments); EnumUnderlyingType = enumUnderlyingType; EnumMembers = StructuredData.Copy(enumMembers); BundleMembers = StructuredData.Copy(bundleMembers); }
        public string Id { get; } public StructuredTypeKind Kind { get; } public string DeclarationKey { get; } public IrType Type { get; } public IrSource Source { get; } public string TrustedApiIdentity { get; }
        public IReadOnlyList<string> ClosedTypeArguments { get; } public string EnumUnderlyingType { get; } public IReadOnlyList<StructuredEnumMember> EnumMembers { get; } public IReadOnlyList<StructuredBundleMember> BundleMembers { get; }
        internal override void CountInto(StructuredCounter c) { c.Item(); c.Text(Id, Kind.ToString(), DeclarationKey, TrustedApiIdentity, EnumUnderlyingType); c.Source(Source); c.Strings(ClosedTypeArguments); c.Records(EnumMembers); c.Records(BundleMembers); if (Type != null) c.Text(Type.Width.ToString(CultureInfo.InvariantCulture), Type.Signed ? "true" : "false", Type.Domain.ToString()); }
    }
    public sealed class StructuredEnumMember : StructuredRecord
    {
        public StructuredEnumMember(string key, string name, string encoding, IrSource source) { Key = key; Name = name; Encoding = encoding; Source = source; }
        public string Key { get; } public string Name { get; } public string Encoding { get; } public IrSource Source { get; }
        internal override void CountInto(StructuredCounter c) { c.Item(); c.Text(Key, Name, Encoding); c.Source(Source); }
    }
    public sealed class StructuredBundleMember : StructuredRecord
    {
        public StructuredBundleMember(string key, string name, string typeId, int high, int low, IrSource source) { Key = key; Name = name; TypeId = typeId; High = high; Low = low; Source = source; }
        public string Key { get; } public string Name { get; } public string TypeId { get; } public int High { get; } public int Low { get; } public IrSource Source { get; }
        internal override void CountInto(StructuredCounter c) { c.Item(); c.Text(Key, Name, TypeId, High.ToString(CultureInfo.InvariantCulture), Low.ToString(CultureInfo.InvariantCulture)); c.Source(Source); }
    }
    public sealed class StructuredAggregate : StructuredRecord
    {
        public StructuredAggregate(string id, string instanceId, string declarationKey, string typeId, IrSource source, string originId, StructuredAggregateKind kind,
            int? arrayLength = null, IEnumerable<int> indices = null, IEnumerable<StructuredAggregateLeaf> leaves = null)
        { Id = id; InstanceId = instanceId; DeclarationKey = declarationKey; TypeId = typeId; Source = source; OriginId = originId; Kind = kind; ArrayLength = arrayLength; Indices = StructuredData.Copy(indices); Leaves = StructuredData.Copy(leaves); }
        public string Id { get; } public string InstanceId { get; } public string DeclarationKey { get; } public string TypeId { get; } public IrSource Source { get; } public string OriginId { get; } public StructuredAggregateKind Kind { get; } public int? ArrayLength { get; }
        public IReadOnlyList<int> Indices { get; } public IReadOnlyList<StructuredAggregateLeaf> Leaves { get; }
        internal override void CountInto(StructuredCounter c) { c.Item(); c.Text(Id, InstanceId, DeclarationKey, TypeId, OriginId, Kind.ToString(), ArrayLength.HasValue ? ArrayLength.Value.ToString(CultureInfo.InvariantCulture) : null); c.Source(Source); c.Indices(Indices); c.Records(Leaves); }
    }
    public sealed class StructuredAggregateLeaf : StructuredRecord
    {
        public StructuredAggregateLeaf(string aggregateId, string storageId, string typeId, string memberPath, int high, int low, int? index = null)
        { AggregateId = aggregateId; StorageId = storageId; TypeId = typeId; MemberPath = memberPath; High = high; Low = low; Index = index; }
        public string AggregateId { get; } public string StorageId { get; } public string TypeId { get; } public string MemberPath { get; } public int High { get; } public int Low { get; } public int? Index { get; }
        internal override void CountInto(StructuredCounter c) { c.Item(); c.Text(AggregateId, StorageId, TypeId, MemberPath, High.ToString(CultureInfo.InvariantCulture), Low.ToString(CultureInfo.InvariantCulture), Index.HasValue ? Index.Value.ToString(CultureInfo.InvariantCulture) : null); }
    }
    public sealed class StructuredBinding : StructuredRecord
    {
        public StructuredBinding(string id, string ownerId, string declarationKey, string name, StructuredBindingKind kind, string value, IrSource source,
            string typeId = null, string argumentDeclaration = null, IEnumerable<string> dependencies = null)
        { Id = id; OwnerId = ownerId; DeclarationKey = declarationKey; Name = name; Kind = kind; Value = value; Source = source; TypeId = typeId; ArgumentDeclaration = argumentDeclaration; Dependencies = StructuredData.Copy(dependencies); }
        public string Id { get; } public string OwnerId { get; } public string DeclarationKey { get; } public string Name { get; } public StructuredBindingKind Kind { get; } public string Value { get; } public IrSource Source { get; } public string TypeId { get; } public string ArgumentDeclaration { get; } public IReadOnlyList<string> Dependencies { get; }
        internal override void CountInto(StructuredCounter c) { c.Item(); c.Text(Id, OwnerId, DeclarationKey, Name, Kind.ToString(), Value, TypeId, ArgumentDeclaration); c.Source(Source); c.Strings(Dependencies); }
    }
    public sealed class StructuredConstruct : StructuredRecord
    {
        public StructuredConstruct(string id, string ownerId, string declarationKey, StructuredConstructKind kind, string label, IrSource source)
        { Id = id; OwnerId = ownerId; DeclarationKey = declarationKey; Kind = kind; Label = label; Source = source; }
        public string Id { get; } public string OwnerId { get; } public string DeclarationKey { get; } public StructuredConstructKind Kind { get; } public string Label { get; } public IrSource Source { get; }
        internal override void CountInto(StructuredCounter c) { c.Item(); c.Text(Id, OwnerId, DeclarationKey, Kind.ToString(), Label); c.Source(Source); }
    }
    public sealed class StructuredConstructEvaluation : StructuredRecord
    {
        public const int MaximumCompactIterations = 16777216;
        public const string CompactContextBranch = "Compact";
        public StructuredConstructEvaluation(string constructId, int? start = null, int? count = null, int? step = null, int? end = null,
            bool? condition = null, string selectedBranch = null, IEnumerable<int> indices = null, IEnumerable<string> bindingIds = null)
            : this(constructId, start, count, step, end, condition, selectedBranch, indices, bindingIds, false) { }
        public StructuredConstructEvaluation(string constructId, int? start, int? count, int? step, int? end,
            bool? condition, string selectedBranch, IEnumerable<int> indices, IEnumerable<string> bindingIds, bool compact)
        { ConstructId = constructId; Start = start; Count = count; Step = step; End = end; Condition = condition; SelectedBranch = selectedBranch; Indices = StructuredData.Copy(indices); BindingIds = StructuredData.Copy(bindingIds); Compact = compact; }
        public bool Compact { get; }
        public string ConstructId { get; } public int? Start { get; } public int? Count { get; } public int? Step { get; } public int? End { get; } public bool? Condition { get; } public string SelectedBranch { get; }
        public string Direction => !Step.HasValue ? "None" : Step.Value > 0 ? "Ascending" : "Descending";
        public IReadOnlyList<int> Indices { get; } public IReadOnlyList<string> BindingIds { get; }
        internal override void CountInto(StructuredCounter c) { c.Item(); c.Text(ConstructId, Start.HasValue ? Start.Value.ToString(CultureInfo.InvariantCulture) : null, Count.HasValue ? Count.Value.ToString(CultureInfo.InvariantCulture) : null, Step.HasValue ? Step.Value.ToString(CultureInfo.InvariantCulture) : null, End.HasValue ? End.Value.ToString(CultureInfo.InvariantCulture) : null, Condition.HasValue ? (Condition.Value ? "true" : "false") : null, SelectedBranch, Direction); if (Compact) c.Text(CompactContextBranch); c.Indices(Indices); c.Strings(BindingIds); }
    }
    public sealed class StructuredOriginContext : StructuredRecord
    {
        public StructuredOriginContext(string id, string constructId, string parentContextId = null, int? index = null, string selectedBranch = null, IEnumerable<string> bindingIds = null)
        { Id = id; ConstructId = constructId; ParentContextId = parentContextId; Index = index; SelectedBranch = selectedBranch; BindingIds = StructuredData.Copy(bindingIds); }
        public string Id { get; } public string ConstructId { get; } public string ParentContextId { get; } public int? Index { get; } public string SelectedBranch { get; } public IReadOnlyList<string> BindingIds { get; }
        internal override void CountInto(StructuredCounter c) { c.Item(); c.Text(Id, ConstructId, ParentContextId, Index.HasValue ? Index.Value.ToString(CultureInfo.InvariantCulture) : null, SelectedBranch); c.Strings(BindingIds); }
    }
    public sealed class StructuredElementOrigin : StructuredRecord
    {
        public StructuredElementOrigin(string id, string elementId, string declarationKey, IrSource source, string aggregateId = null, string memberPath = null, IEnumerable<string> contextIds = null, IEnumerable<string> bindingIds = null)
        { Id = id; ElementId = elementId; DeclarationKey = declarationKey; Source = source; AggregateId = aggregateId; MemberPath = memberPath; ContextIds = StructuredData.Copy(contextIds); BindingIds = StructuredData.Copy(bindingIds); }
        public string Id { get; } public string ElementId { get; } public string DeclarationKey { get; } public IrSource Source { get; } public string AggregateId { get; } public string MemberPath { get; } public IReadOnlyList<string> ContextIds { get; } public IReadOnlyList<string> BindingIds { get; }
        internal override void CountInto(StructuredCounter c) { c.Item(); c.Text(Id, ElementId, DeclarationKey, AggregateId, MemberPath); c.Source(Source); c.Strings(ContextIds); c.Strings(BindingIds); }
    }
    public sealed class StructuredOrigins : StructuredRecord
    {
        public StructuredOrigins(IEnumerable<StructuredConstruct> constructs = null, IEnumerable<StructuredOriginContext> contexts = null, IEnumerable<StructuredElementOrigin> elements = null)
        { Constructs = StructuredData.Copy(constructs); Contexts = StructuredData.Copy(contexts); Elements = StructuredData.Copy(elements); }
        public StructuredOrigins(IEnumerable<StructuredConstruct> constructs, IEnumerable<StructuredOriginContext> contexts, IEnumerable<StructuredElementOrigin> elements,
            NativeLimits m17Limits, CancellationToken cancellationToken = default(CancellationToken))
        {
            var c = new StructuredCounter(m17Limits, cancellationToken);
            Constructs = StructuredData.CopySelected(constructs, c, value => value.CountInto(c));
            Contexts = StructuredData.CopySelected(contexts, c, value => value.CountInto(c));
            Elements = StructuredData.CopySelected(elements, c, value => value.CountInto(c));
        }
        public IReadOnlyList<StructuredConstruct> Constructs { get; } public IReadOnlyList<StructuredOriginContext> Contexts { get; } public IReadOnlyList<StructuredElementOrigin> Elements { get; }
        internal override void CountInto(StructuredCounter c) { c.Item(); c.Records(Constructs); c.Records(Contexts); c.Records(Elements); }
    }
    public sealed class StructuredStreamMetadata : StructuredRecord
    {
        public StructuredStreamMetadata(string id, string name, string instanceId, string dataId, string validId, string readyId, StructuredStreamDirection direction, string clockId, string resetId, IrSource source,
            string enableId = null, string stallId = null, string abortId = null, int capacity = 0, int cycles = 0, int initiationInterval = 1, string resetEdgeProfile = "exact-0-to-1;sync-active-high")
        { Id = id; Name = name; InstanceId = instanceId; DataId = dataId; ValidId = validId; ReadyId = readyId; Direction = direction; ClockId = clockId; ResetId = resetId; Source = source; EnableId = enableId; StallId = stallId; AbortId = abortId; Capacity = capacity; Cycles = cycles; InitiationInterval = initiationInterval; ResetEdgeProfile = resetEdgeProfile; }
        public string Id { get; } public string Name { get; } public string InstanceId { get; } public string DataId { get; } public string ValidId { get; } public string ReadyId { get; } public StructuredStreamDirection Direction { get; } public string ClockId { get; } public string ResetId { get; } public IrSource Source { get; } public string EnableId { get; } public string StallId { get; } public string AbortId { get; } public int Capacity { get; } public int Cycles { get; } public int InitiationInterval { get; } public string ResetEdgeProfile { get; }
        internal override void CountInto(StructuredCounter c) { c.Item(); c.Text(Id, Name, InstanceId, DataId, ValidId, ReadyId, Direction.ToString(), ClockId, ResetId, EnableId, StallId, AbortId, Capacity.ToString(CultureInfo.InvariantCulture), Cycles.ToString(CultureInfo.InvariantCulture), InitiationInterval.ToString(CultureInfo.InvariantCulture), ResetEdgeProfile); c.Source(Source); }
    }
    public sealed class StructuredLatencyMetadata : StructuredRecord
    {
        public StructuredLatencyMetadata(string instanceId, int cycles, int initiationInterval, IrSource source, string clockId = null, string resetId = null, string enableId = null, string stallId = null, string abortId = null, int capacity = 0)
        { InstanceId = instanceId; Cycles = cycles; InitiationInterval = initiationInterval; Source = source; ClockId = clockId; ResetId = resetId; EnableId = enableId; StallId = stallId; AbortId = abortId; Capacity = capacity; }
        public string InstanceId { get; } public int Cycles { get; } public int InitiationInterval { get; } public IrSource Source { get; } public string ClockId { get; } public string ResetId { get; } public string EnableId { get; } public string StallId { get; } public string AbortId { get; } public int Capacity { get; }
        internal override void CountInto(StructuredCounter c) { c.Item(); c.Text(InstanceId, Cycles.ToString(CultureInfo.InvariantCulture), InitiationInterval.ToString(CultureInfo.InvariantCulture), Capacity.ToString(CultureInfo.InvariantCulture), ClockId, ResetId, EnableId, StallId, AbortId); c.Source(Source); }
    }
    public sealed class StructuredResourceMetadata : StructuredRecord
    {
        public StructuredResourceMetadata(string instanceId, string kind, int maximum, IrSource source) { InstanceId = instanceId; Kind = kind; Maximum = maximum; Source = source; }
        public string InstanceId { get; } public string Kind { get; } public int Maximum { get; } public IrSource Source { get; }
        internal override void CountInto(StructuredCounter c) { c.Item(); c.Text(InstanceId, Kind, Maximum.ToString(CultureInfo.InvariantCulture)); c.Source(Source); }
    }
    public sealed class StructuredConfiguration : StructuredRecord
    {
        public StructuredConfiguration(string rootMetadataName, IrProfile profile, StructuredLimits limits, IEnumerable<StructuredBinding> bindings = null, IEnumerable<StructuredConstructEvaluation> evaluations = null,
            IEnumerable<StructuredStreamMetadata> streams = null, IEnumerable<StructuredLatencyMetadata> latencies = null, IEnumerable<StructuredResourceMetadata> resources = null, IEnumerable<string> closedTypeArguments = null)
        {
            RootMetadataName = rootMetadataName; Profile = profile; Limits = limits;
            if (IrProfile.IsM17(profile))
            {
                var c = new StructuredCounter(new NativeLimits()); c.Text(rootMetadataName);
                Bindings = StructuredData.CopySelected(bindings, c, value => value.CountInto(c));
                Evaluations = StructuredData.CopySelected(evaluations, c, value => value.CountInto(c));
                Streams = StructuredData.CopySelected(streams, c, value => value.CountInto(c));
                Latencies = StructuredData.CopySelected(latencies, c, value => value.CountInto(c));
                Resources = StructuredData.CopySelected(resources, c, value => value.CountInto(c));
                ClosedTypeArguments = StructuredData.CopySelected(closedTypeArguments, c, value => { c.Item(); c.Text(value); });
            }
            else
            { Bindings = StructuredData.Copy(bindings); Evaluations = StructuredData.Copy(evaluations); Streams = StructuredData.Copy(streams); Latencies = StructuredData.Copy(latencies); Resources = StructuredData.Copy(resources); ClosedTypeArguments = StructuredData.Copy(closedTypeArguments); }
        }
        public string RootMetadataName { get; } public IrProfile Profile { get; } public StructuredLimits Limits { get; } public IReadOnlyList<StructuredBinding> Bindings { get; } public IReadOnlyList<StructuredConstructEvaluation> Evaluations { get; } public IReadOnlyList<StructuredStreamMetadata> Streams { get; } public IReadOnlyList<StructuredLatencyMetadata> Latencies { get; } public IReadOnlyList<StructuredResourceMetadata> Resources { get; } public IReadOnlyList<string> ClosedTypeArguments { get; }
        internal override void CountInto(StructuredCounter c) { c.Item(); c.Text(RootMetadataName, Profile == null ? null : Profile.Id, Profile == null ? null : Profile.Semantics, Profile == null ? null : Profile.ContractHash, Profile == null ? null : Profile.NativeRules); if (Limits != null) Limits.CountInto(c); c.Records(Bindings); c.Records(Evaluations); c.Records(Streams); c.Records(Latencies); c.Records(Resources); c.Strings(ClosedTypeArguments); }
    }
    public sealed class StructuredModelMetadata
    {
        public const string TypesVersion = "chdl.native.types.v1", AggregatesVersion = "chdl.native.aggregates.v1", ConfigurationVersion = "chdl.native.configuration.v1", OriginsVersion = "chdl.native.origins.v1", MetadataVersion = "chdl.native.metadata.v1";
        public StructuredModelMetadata(IEnumerable<StructuredTypeDefinition> types, IEnumerable<StructuredAggregate> aggregates, StructuredConfiguration configuration, StructuredOrigins origins)
        {
            Types = StructuredData.Copy(types); Aggregates = StructuredData.Copy(aggregates); Configuration = configuration; Origins = origins;
            var count = new StructuredCounter(); count.Item(); count.Records(Types); count.Records(Aggregates); if (configuration != null) configuration.CountInto(count); if (origins != null) origins.CountInto(count); ItemCount = count.Items; WorkCount = count.Work;
        }
        public StructuredModelMetadata(IEnumerable<StructuredTypeDefinition> types, IEnumerable<StructuredAggregate> aggregates, StructuredConfiguration configuration, StructuredOrigins origins,
            NativeLimits m17Limits, CancellationToken cancellationToken = default(CancellationToken))
        {
            var count = new StructuredCounter(m17Limits, cancellationToken); count.Item();
            if (configuration != null) configuration.CountInto(count); if (origins != null) origins.CountInto(count);
            Types = StructuredData.CopySelected(types, count, value => value.CountInto(count));
            Aggregates = StructuredData.CopySelected(aggregates, count, value => value.CountInto(count));
            Configuration = configuration; Origins = origins; ItemCount = count.Items; WorkCount = count.Work;
        }
        public IReadOnlyList<StructuredTypeDefinition> Types { get; } public IReadOnlyList<StructuredAggregate> Aggregates { get; } public StructuredConfiguration Configuration { get; } public StructuredOrigins Origins { get; } public long ItemCount { get; }
        /// <summary>Decoded immutable record/value-text work. Artifact admission separately charges full consumed XML characters.</summary>
        public long WorkCount { get; }
        public string ConfigurationHash => IrIdentity.Hash(StructuredCanonical.Configuration(Configuration).ToString(System.Xml.Linq.SaveOptions.DisableFormatting));
    }
    public sealed class StructuredWidthBinding
    {
        public StructuredWidthBinding(string instance, string parameterKey, int width, string argumentDeclaration, IrSource source, IEnumerable<string> dependencies = null)
        { Instance = instance; ParameterKey = parameterKey; Width = width; ArgumentDeclaration = argumentDeclaration; Source = source; Dependencies = StructuredData.Copy(dependencies); }
        public string Instance { get; } public string ParameterKey { get; } public int Width { get; } public string ArgumentDeclaration { get; } public IrSource Source { get; } public IReadOnlyList<string> Dependencies { get; }
    }
    public sealed class StructuredDeclaredTypeBinding
    {
        public StructuredDeclaredTypeBinding(string elementId, string declarationKey, IrType type, IrSource source = null, string trustedApiIdentity = null, IEnumerable<string> closedTypeArguments = null)
        { ElementId = elementId; DeclarationKey = declarationKey; Type = type; Source = source; TrustedApiIdentity = trustedApiIdentity; ClosedTypeArguments = StructuredData.Copy(closedTypeArguments); }
        public string ElementId { get; } public string DeclarationKey { get; } public IrType Type { get; } public IrSource Source { get; } public string TrustedApiIdentity { get; } public IReadOnlyList<string> ClosedTypeArguments { get; }
    }
}
