using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;
using System.Threading;

namespace CSharpHDL.Model
{
    public enum MemoryKind { Ram, Rom }
    public enum MemoryCollisionPolicy { ReadFirst = 0, WriteFirst = 1, NoChange = 2 }
    public enum MemoryImagePolicy { ExplicitWords, ProfileDefaultX }

    /// <summary>Immutable requests within the supported logical memory envelope.</summary>
    public sealed class MemoryLimits
    {
        public const int MaximumWordWidth = 256;
        public const int MaximumDepth = 65536;
        public const int MaximumFifoDepth = 4096;
        public const int MaximumLegacyMemories = 16;
        public const int MaximumLegacyPorts = 32;
        public const int MaximumNativeMemories = 128;
        public const int MaximumNativePorts = 256;
        public const int MaximumWordSlots = 65536;
        public const int MaximumImageWords = 65536;
        public const long MaximumBits = 4L * 1024 * 1024;
        public const int MaximumNativeWordSlots = 16 * MaximumDepth;
        public const long MaximumNativeMemoryBits = 64L * 1024 * 1024;
        public const long MaximumNativeImageBits = 32L * 1024 * 1024;
        public const long MaximumNativeStoredBits = 256L * 1024 * 1024;
        public static MemoryLimits Expanded { get; } = new MemoryLimits(MaximumWordWidth, MaximumDepth, MaximumFifoDepth,
            maxWordSlots: MaximumWordSlots, maxMemoryBits: MaximumBits, maxImageWords: MaximumImageWords, maxImageBits: MaximumBits);
        public static MemoryLimits ExpandedForNativeComposition { get; } = new MemoryLimits(MaximumWordWidth, MaximumDepth, MaximumFifoDepth,
            maxWordSlots: MaximumWordSlots, maxMemoryBits: MaximumBits, maxImageWords: MaximumImageWords, maxImageBits: MaximumBits,
            maxCatalogItems: 1_000_000, maxProducerWork: 1_000_000, maxDecodedWork: 67_108_864, maxTextCharacters: 67_108_864);
        public static MemoryLimits LargeNativeAggregate { get; } = new MemoryLimits(MaximumWordWidth, MaximumDepth, MaximumFifoDepth,
            maxWordSlots: MaximumNativeWordSlots, maxMemoryBits: MaximumNativeMemoryBits, maxImageWords: MaximumNativeWordSlots,
            maxImageBits: MaximumNativeImageBits, maxCatalogItems: 1_000_000, maxProducerWork: 1_000_000,
            maxDecodedWork: 67_108_864, maxTextCharacters: 67_108_864);

        public MemoryLimits(int maxWordWidth = 32, int maxMemoryDepth = 1024, int maxFifoDepth = 64,
            int maxMemories = MaximumLegacyMemories, int maxPorts = MaximumLegacyPorts, int maxWordSlots = 16384, long maxMemoryBits = 262144,
            int maxImageWords = 16384, long maxImageBits = 262144, int maxCatalogItems = 100000,
            int maxProducerWork = 100000, long maxDecodedWork = 4194304, long maxTextCharacters = 4194304)
        {
            MaxWordWidth = maxWordWidth; MaxMemoryDepth = maxMemoryDepth; MaxFifoDepth = maxFifoDepth;
            MaxMemories = maxMemories; MaxPorts = maxPorts; MaxWordSlots = maxWordSlots; MaxMemoryBits = maxMemoryBits;
            MaxImageWords = maxImageWords; MaxImageBits = maxImageBits; MaxCatalogItems = maxCatalogItems;
            MaxProducerWork = maxProducerWork; MaxDecodedWork = maxDecodedWork; MaxTextCharacters = maxTextCharacters;
        }
        public int MaxWordWidth { get; } public int MaxMemoryDepth { get; } public int MaxFifoDepth { get; }
        public int MaxMemories { get; } public int MaxPorts { get; } public int MaxWordSlots { get; }
        public long MaxMemoryBits { get; } public int MaxImageWords { get; } public long MaxImageBits { get; }
        public int MaxCatalogItems { get; } public int MaxProducerWork { get; }
        public long MaxDecodedWork { get; } public long MaxTextCharacters { get; }
        public bool UsesExpandedGeometry => MaxWordWidth > 32 || MaxMemoryDepth > 1024 || MaxFifoDepth > 64 ||
            MaxWordSlots > 16384 || MaxMemoryBits > 262144 || MaxImageWords > 16384 || MaxImageBits > 262144;
        public bool UsesLargeNativeAggregate => MaxWordSlots > MaximumWordSlots || MaxMemoryBits > MaximumBits ||
            MaxImageWords > MaximumImageWords || MaxImageBits > MaximumBits;
        public MemoryLimits WithExpandedNativeCatalog() => new MemoryLimits(MaxWordWidth, MaxMemoryDepth, MaxFifoDepth,
            MaximumNativeMemories, MaximumNativePorts, MaxWordSlots, MaxMemoryBits, MaxImageWords, MaxImageBits,
            MaxCatalogItems, MaxProducerWork, MaxDecodedWork, MaxTextCharacters);
        internal void CountInto(MemoryCounter count)
        {
            count.Item();
            count.Text(N(MaxWordWidth), N(MaxMemoryDepth), N(MaxFifoDepth), N(MaxMemories), N(MaxPorts),
                N(MaxWordSlots), N(MaxMemoryBits), N(MaxImageWords), N(MaxImageBits), N(MaxCatalogItems),
                N(MaxProducerWork), N(MaxDecodedWork), N(MaxTextCharacters));
        }
        private static string N(long value) => value.ToString(CultureInfo.InvariantCulture);
    }

    public sealed class MemoryDefinition : IrElement
    {
        public const string ElementKind = "memory";
        public MemoryDefinition(string instance, string key, IrSource source, MemoryKind kind, string wordTypeId,
            int depth, string depthBindingId, string imageId, string readPortId, string writePortId = null,
            string originId = null, string id = null) : base(ElementKind, instance, key, source, id)
        { Kind = kind; WordTypeId = wordTypeId; Depth = depth; DepthBindingId = depthBindingId; ImageId = imageId; ReadPortId = readPortId; WritePortId = writePortId; OriginId = originId; }
        public MemoryKind Kind { get; } public string WordTypeId { get; } public int Depth { get; }
        public string DepthBindingId { get; } public string ImageId { get; } public string ReadPortId { get; }
        public string WritePortId { get; } public string OriginId { get; }
    }

    public sealed class MemoryReadPort : IrElement
    {
        public const string ElementKind = "memory-read-port";
        public MemoryReadPort(string instance, string key, IrSource source, string memoryId, string clockId,
            string resetId, string enableId, string addressId, string resultRegisterId, int latencyCycles = 1,
            MemoryCollisionPolicy? collisionMode = null, string originId = null, string id = null)
            : base(ElementKind, instance, key, source, id)
        { MemoryId = memoryId; ClockId = clockId; ResetId = resetId; EnableId = enableId; AddressId = addressId; ResultRegisterId = resultRegisterId; LatencyCycles = latencyCycles; CollisionMode = collisionMode; OriginId = originId; }
        public string MemoryId { get; } public string ClockId { get; } public string ResetId { get; }
        public string EnableId { get; } public string AddressId { get; } public string ResultRegisterId { get; }
        public int LatencyCycles { get; } public MemoryCollisionPolicy? CollisionMode { get; } public string OriginId { get; }
    }

    public sealed class MemoryWritePort : IrElement
    {
        public const string ElementKind = "memory-write-port";
        public MemoryWritePort(string instance, string key, IrSource source, string memoryId, string clockId,
            string resetId, string enableId, string addressId, string dataId, string originId = null, string id = null)
            : base(ElementKind, instance, key, source, id)
        { MemoryId = memoryId; ClockId = clockId; ResetId = resetId; EnableId = enableId; AddressId = addressId; DataId = dataId; OriginId = originId; }
        public string MemoryId { get; } public string ClockId { get; } public string ResetId { get; }
        public string EnableId { get; } public string AddressId { get; } public string DataId { get; } public string OriginId { get; }
    }

    public sealed class MemoryImage : IrElement
    {
        public const string ElementKind = "memory-image";
        public const string ImageEncoding = "AddressAscendingMsb01xz";
        public MemoryImage(string instance, string key, IrSource source, string memoryId, MemoryImagePolicy policy,
            IEnumerable<string> imageWords = null, IEnumerable<IrSource> wordUseSources = null,
            IEnumerable<string> constantBindingIds = null, string originId = null, string id = null)
            : this(instance, key, source, memoryId, policy, imageWords, wordUseSources, constantBindingIds, originId, id, null) { }
        public MemoryImage(string instance, string key, IrSource source, string memoryId, MemoryImagePolicy policy,
            IEnumerable<string> imageWords, IEnumerable<IrSource> wordUseSources, IEnumerable<string> constantBindingIds,
            string originId, string id, NativeLimits m17Limits, CancellationToken cancellationToken = default(CancellationToken))
            : base(ElementKind, instance, key, source, id)
        {
            MemoryId = memoryId; Policy = policy; OriginId = originId;
            var budget = new MemoryCounter(source, m17Limits, cancellationToken);
            ImageWords = MemoryData.CopyText(imageWords, MemoryLimits.MaximumImageWords, source, budget);
            WordUseSources = MemoryData.CopySources(wordUseSources, MemoryLimits.MaximumImageWords, source, budget);
            ConstantBindingIds = MemoryData.CopyText(constantBindingIds, m17Limits == null ? 100000 : 1000000, source, budget);
        }
        public string MemoryId { get; } public MemoryImagePolicy Policy { get; }
        public string Encoding => Pages.Count == 0 ? ImageEncoding : MemoryImagePage.Encoding;
        public IReadOnlyList<string> ImageWords { get; } public IReadOnlyList<IrSource> WordUseSources { get; }
        public IReadOnlyList<MemoryImagePage> Pages { get; } = Array.Empty<MemoryImagePage>();
        public IReadOnlyList<string> ConstantBindingIds { get; } public string OriginId { get; }

        public static MemoryImage FromPages(string instance, string key, IrSource source, string memoryId,
            IEnumerable<MemoryImagePage> pages, string originId, string id, NativeLimits limits,
            CancellationToken token = default(CancellationToken)) =>
            new MemoryImage(instance, key, source, memoryId, pages, originId, id, limits, token);

        private MemoryImage(string instance, string key, IrSource source, string memoryId,
            IEnumerable<MemoryImagePage> pages, string originId, string id, NativeLimits limits, CancellationToken token)
            : base(ElementKind, instance, key, source, id)
        {
            MemoryId = memoryId; Policy = MemoryImagePolicy.ExplicitWords; OriginId = originId;
            if (pages == null) throw new ArgumentNullException(nameof(pages));
            var budget = new MemoryCounter(source, limits, token);
            var all = new List<MemoryImagePage>();
            int count = 0;
            foreach (var page in pages)
            {
                budget.Item();
                if (page == null || count > MemoryLimits.MaximumDepth - page.Count ||
                    (all.Count > 0 && (all[all.Count - 1].Count != MemoryImagePage.WordsPerPage || page.Width != all[0].Width)))
                    throw new InvalidIrException(new[] { new IrFinding("InvalidMemoryImage", "Memory pages must cover ordered whole pages of one width.", id, source) });
                budget.Text(page.Text); budget.Source(page.Source);
                count += page.Count; all.Add(page);
            }
            if (count == 0) throw new InvalidIrException(new[] { new IrFinding("InvalidMemoryImage", "A paged image requires at least one page.", id, source) });
            Pages = all.AsReadOnly();
            ImageWords = new PagedMemoryWords(Pages, count);
            WordUseSources = Array.Empty<IrSource>(); ConstantBindingIds = Array.Empty<string>();
        }
    }

    public sealed class MemoryFifoContract : IrElement
    {
        public const string ElementKind = "fifo-contract";
        public const string BinaryPriorityGuard = "m16-fifo-binary-priority-v1";
        public MemoryFifoContract(string instance, string key, IrSource source, string instanceId, string memoryId,
            string inputStreamId, string outputStreamId, string resetId, string flushId, string abortId, int capacity,
            int latencyCycles = 1, int initiationInterval = 1, string domainGuard = BinaryPriorityGuard,
            string originId = null, string id = null) : base(ElementKind, instance, key, source, id)
        { InstanceId = instanceId; MemoryId = memoryId; InputStreamId = inputStreamId; OutputStreamId = outputStreamId; ResetId = resetId; FlushId = flushId; AbortId = abortId; Capacity = capacity; LatencyCycles = latencyCycles; InitiationInterval = initiationInterval; DomainGuard = domainGuard; OriginId = originId; }
        public string InstanceId { get; } public string MemoryId { get; } public string InputStreamId { get; }
        public string OutputStreamId { get; } public string ResetId { get; } public string FlushId { get; }
        public string AbortId { get; } public int Capacity { get; } public int LatencyCycles { get; }
        public int InitiationInterval { get; } public string DomainGuard { get; } public string OriginId { get; }
    }

    public sealed class MemoryDepthBinding : IrElement
    {
        public const string ElementKind = "memory-depth-binding";
        public MemoryDepthBinding(string instance, string key, IrSource source, int depth, string argumentDeclaration,
            string originId = null, IEnumerable<string> dependencies = null, string id = null)
            : this(instance, key, source, depth, argumentDeclaration, originId, dependencies, id, null) { }
        public MemoryDepthBinding(string instance, string key, IrSource source, int depth, string argumentDeclaration,
            string originId, IEnumerable<string> dependencies, string id, NativeLimits m17Limits,
            CancellationToken cancellationToken = default(CancellationToken))
            : base(ElementKind, instance, key, source, id)
        { Depth = depth; ArgumentDeclaration = argumentDeclaration; OriginId = originId; Dependencies = MemoryData.CopyText(dependencies,
            m17Limits == null ? 100000 : 1000000, source, new MemoryCounter(source, m17Limits, cancellationToken)); }
        public int Depth { get; } public string ArgumentDeclaration { get; } public string OriginId { get; }
        public IReadOnlyList<string> Dependencies { get; }
    }

    /// <summary>Bound immutable construction data; only the full verifier admits an executable model.</summary>
    public sealed class MemoryModelMetadata
    {
        public const string MemoriesVersion = "chdl.native.memories.v1", FifoContractsVersion = "chdl.native.fifo-contracts.v1",
            ConfigurationVersion = "chdl.native.configuration.v2", OriginsVersion = "chdl.native.origins.v2";
        public const string LargeMemoriesVersion = "chdl.native.memories.v2";
        public MemoryModelMetadata(IEnumerable<MemoryDefinition> memories = null, IEnumerable<MemoryReadPort> readPorts = null,
            IEnumerable<MemoryWritePort> writePorts = null, IEnumerable<MemoryImage> images = null,
            IEnumerable<MemoryFifoContract> fifoContracts = null, IEnumerable<MemoryDepthBinding> depthBindings = null,
            MemoryLimits limits = null)
        {
            Limits = limits ?? new MemoryLimits();
            var count = new MemoryCounter(); Limits.CountInto(count);
            var rows = new List<IrElement>();
            Memories = MemoryData.CopyRows(memories, MemoryLimits.MaximumLegacyMemories, count, rows);
            ReadPorts = MemoryData.CopyRows(readPorts, MemoryLimits.MaximumLegacyMemories, count, rows);
            WritePorts = MemoryData.CopyRows(writePorts, MemoryLimits.MaximumLegacyMemories, count, rows);
            Images = MemoryData.CopyRows(images, MemoryLimits.MaximumLegacyMemories, count, rows);
            FifoContracts = MemoryData.CopyRows(fifoContracts, MemoryLimits.MaximumLegacyMemories, count, rows);
            DepthBindings = MemoryData.CopyRows(depthBindings, 100000, count, rows);
            Elements = rows.AsReadOnly(); RowCount = rows.Count;
            ItemCount = count.Items; WorkCount = count.Work; TextCharacters = count.Characters;
            ProducerWork = count.Producer;
        }
        public MemoryModelMetadata(IEnumerable<MemoryDefinition> memories, IEnumerable<MemoryReadPort> readPorts,
            IEnumerable<MemoryWritePort> writePorts, IEnumerable<MemoryImage> images, IEnumerable<MemoryFifoContract> fifoContracts,
            IEnumerable<MemoryDepthBinding> depthBindings, MemoryLimits limits, NativeLimits m17Limits,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (m17Limits == null) throw new ArgumentNullException(nameof(m17Limits));
            Limits = limits ?? new MemoryLimits(maxCatalogItems: Math.Min(1000000, m17Limits.MaxCatalogItems),
                maxProducerWork: Math.Min(1000000, m17Limits.MaxProducerWork), maxDecodedWork: Math.Min(67108864, m17Limits.MaxDecodedWork),
                maxTextCharacters: Math.Min(67108864, m17Limits.MaxTextCharacters));
            var effective = new NativeLimits(maxCatalogItems: Math.Min(m17Limits.MaxCatalogItems, Limits.MaxCatalogItems),
                maxProducerWork: Math.Min(m17Limits.MaxProducerWork, Limits.MaxProducerWork),
                maxDecodedWork: Math.Min(m17Limits.MaxDecodedWork, Limits.MaxDecodedWork),
                maxTextCharacters: Math.Min(m17Limits.MaxTextCharacters, Limits.MaxTextCharacters));
            var count = new MemoryCounter(null, effective, cancellationToken); Limits.CountInto(count);
            var rows = new List<IrElement>();
            Memories = MemoryData.CopyRows(memories, MemoryLimits.MaximumNativeMemories, count, rows);
            ReadPorts = MemoryData.CopyRows(readPorts, MemoryLimits.MaximumNativePorts, count, rows);
            WritePorts = MemoryData.CopyRows(writePorts, MemoryLimits.MaximumNativePorts - ReadPorts.Count, count, rows);
            Images = MemoryData.CopyRows(images, MemoryLimits.MaximumNativeMemories, count, rows);
            FifoContracts = MemoryData.CopyRows(fifoContracts, MemoryLimits.MaximumNativeMemories, count, rows);
            DepthBindings = MemoryData.CopyRows(depthBindings, 1000000, count, rows);
            Elements = rows.AsReadOnly(); RowCount = rows.Count; ItemCount = count.Items; WorkCount = count.Work;
            TextCharacters = count.Characters; ProducerWork = count.Producer;
        }
        public IReadOnlyList<MemoryDefinition> Memories { get; } public IReadOnlyList<MemoryReadPort> ReadPorts { get; }
        public IReadOnlyList<MemoryWritePort> WritePorts { get; } public IReadOnlyList<MemoryImage> Images { get; }
        public IReadOnlyList<MemoryFifoContract> FifoContracts { get; } public IReadOnlyList<MemoryDepthBinding> DepthBindings { get; }
        public MemoryLimits Limits { get; } public IReadOnlyList<IrElement> Elements { get; } public int RowCount { get; }
        public long ItemCount { get; } public long WorkCount { get; } public long TextCharacters { get; } public long ProducerWork { get; }
        public string ConfigurationHash(StructuredConfiguration scalarConfiguration)
        {
            if (scalarConfiguration == null) throw new ArgumentNullException(nameof(scalarConfiguration));
            return IrIdentity.Hash(MemoryCanonical.Configuration(scalarConfiguration, this).ToString(SaveOptions.DisableFormatting));
        }
    }

    internal static class MemoryData
    {
        private static ReadOnlyCollection<T> Copy<T>(IEnumerable<T> values, int cap, IrSource source, Action<T> charge) where T : class
        {
            var result = new List<T>();
            foreach (var value in values ?? Enumerable.Empty<T>())
            {
                if (result.Count >= cap) throw MemoryCounter.Limit(source ?? (value is IrElement row ? row.Source : null));
                if (ReferenceEquals(value, null)) throw new ArgumentException("Null M16 collection entries are not permitted.", nameof(values));
                charge(value);
                result.Add(value);
            }
            return result.AsReadOnly();
        }
        internal static ReadOnlyCollection<string> CopyText(IEnumerable<string> values, int cap, IrSource source, MemoryCounter budget = null)
        {
            var count = budget ?? new MemoryCounter(source);
            return Copy(values, cap, source, value => count.Reference(value));
        }
        internal static ReadOnlyCollection<IrSource> CopySources(IEnumerable<IrSource> values, int cap, IrSource source, MemoryCounter budget)
            => Copy(values, cap, source, value => budget.Source(value));
        internal static ReadOnlyCollection<T> CopyRows<T>(IEnumerable<T> values, int cap, MemoryCounter budget, List<IrElement> rows) where T : IrElement
            => Copy(values, cap, null, value => { budget.Row(value); rows.Add(value); });
    }

    internal sealed class MemoryCounter
    {
        internal long Items, Work, Characters, Producer;
        private IrSource source;
        private readonly NativeLimits selected;
        private readonly CancellationToken token;
        internal MemoryCounter(IrSource source = null, NativeLimits selected = null, CancellationToken token = default(CancellationToken))
        { this.source = source; this.selected = selected; this.token = token; }
        private long MaxItems => selected == null ? 100000 : Math.Min(1000000, selected.MaxCatalogItems);
        private long MaxWork => selected == null ? 4194304 : Math.Min(67108864, selected.MaxDecodedWork);
        private long MaxText => selected == null ? 4194304 : Math.Min(67108864, selected.MaxTextCharacters);
        private long MaxProducer => selected == null ? 100000 : Math.Min(1000000, selected.MaxProducerWork);
        internal static InvalidIrException Limit(IrSource source)
            => new InvalidIrException(new[] { new IrFinding("ResourceLimit", "M16 immutable catalog exceeds its finite record/text/producer budget.", "", source) });
        internal void Item()
        {
            token.ThrowIfCancellationRequested();
            if (Items >= MaxItems || Work >= MaxWork || Producer >= MaxProducer) throw Limit(source);
            Items++; Work++; Producer++;
        }
        internal void Text(params string[] values)
        {
            foreach (var value in values)
            {
                if (value == null) continue;
                token.ThrowIfCancellationRequested();
                if (value.Length > MaxText - Characters || value.Length > MaxWork - Work) throw Limit(source);
                Characters += value.Length; Work += value.Length;
            }
        }
        internal void Source(IrSource value)
        {
            if (value == null) return;
            source = value; Item(); Text(value.Path, value.Hash, value.Declaration, N(value.Start), N(value.Length));
        }
        private void References(IEnumerable<string> values)
        { foreach (var value in values) Reference(value); }
        internal void Reference(string value) { Item(); Text(value); }
        internal void Row(IrElement row)
        {
            source = row.Source; Item();
            // The immutable aggregate also owns one cached reference per row.
            if (Producer >= MaxProducer) throw Limit(source); Producer++;
            Text(row.Id, row.Instance, row.Key); Source(row.Source);
            if (row is MemoryDefinition memory)
                Text(memory.Kind.ToString(), memory.WordTypeId, N(memory.Depth), memory.DepthBindingId, memory.ImageId, memory.ReadPortId, memory.WritePortId, memory.OriginId);
            else if (row is MemoryReadPort read)
                Text(read.MemoryId, read.ClockId, read.ResetId, read.EnableId, read.AddressId, read.ResultRegisterId, N(read.LatencyCycles), read.CollisionMode?.ToString(), read.OriginId);
            else if (row is MemoryWritePort write)
                Text(write.MemoryId, write.ClockId, write.ResetId, write.EnableId, write.AddressId, write.DataId, write.OriginId);
            else if (row is MemoryImage image)
            {
                Text(image.MemoryId, image.Policy.ToString(), image.Encoding, image.OriginId);
                if (image.Pages.Count == 0)
                {
                    References(image.ImageWords);
                    foreach (var use in image.WordUseSources) Source(use);
                }
                else
                    foreach (var page in image.Pages) { Item(); Text(page.Text); Source(page.Source); }
                References(image.ConstantBindingIds);
            }
            else if (row is MemoryFifoContract fifo)
                Text(fifo.InstanceId, fifo.MemoryId, fifo.InputStreamId, fifo.OutputStreamId, fifo.ResetId, fifo.FlushId, fifo.AbortId,
                    N(fifo.Capacity), N(fifo.LatencyCycles), N(fifo.InitiationInterval), fifo.DomainGuard, fifo.OriginId);
            else if (row is MemoryDepthBinding depth)
            { Text(N(depth.Depth), depth.ArgumentDeclaration, depth.OriginId); References(depth.Dependencies); }
        }
        private static string N(long value) => value.ToString(CultureInfo.InvariantCulture);
    }

    // Only the new selected-M16 model constructor uses this shared top-level
    // producer ledger. Nested immutable bodies/arguments are charged before
    // the model retains their owning process/expression.
    internal sealed class MemoryTopCopyBudget
    {
        private const long MaxRecords = 100000, MaxText = 16777216;
        private long records, characters;
        private IrSource source;
        private string element = "";
        internal MemoryTopCopyBudget(string root, string id, IrProfile profile)
        { Text(root, id, profile.Id, profile.Semantics, profile.ContractHash, profile.NativeRules); }
        private void Charge(long rows, long text)
        {
            if (rows < 0 || text < 0 || rows > MaxRecords - records || text > MaxText - characters)
                throw new InvalidIrException(new[] { new IrFinding("ResourceLimit", "M16 scalar/source construction exceeds its shared 100000-record/16777216-character budget.", element, source) });
            records += rows; characters += text;
        }
        internal void Text(params string[] values)
        { foreach (var value in values) if (value != null) Charge(0, value.Length); }
        internal void File(IrSourceFile file)
        {
            Charge(1, 0); Text(file.Path, file.Hash);
            // Source bytes are external, but their declared text still has the
            // frozen source-catalog bound before this model retains the row.
            if (file.Utf16Length > 0) Charge(0, file.Utf16Length);
        }
        internal void Element(IrElement value)
        {
            element = value.Id; source = value.Source; Charge(1, 0); Text(value.Id, value.Instance, value.Key);
            if (source != null)
            { Charge(1, 0); Text(source.Path, source.Hash, source.Declaration); }
        }
        internal void References(IEnumerable<string> values)
        { foreach (var value in values) { Charge(1, 0); Text(value); } }
        internal void Process(IrProcess value)
        {
            Element(value); Text(value.Clock);
            foreach (var local in value.Locals) { Element(local); Text(local.TypeId); }
            Statements(value.Body, 0);
        }
        private void Statements(IReadOnlyList<IrStatement> values, int depth)
        {
            if (values.Count == 0) return;
            if (depth > 128) throw MemoryCounter.Limit(source);
            foreach (var value in values)
            {
                Element(value); Text(value.Value, value.Target);
                Statements(value.WhenTrue, depth + 1); Statements(value.WhenFalse, depth + 1);
            }
        }
        internal ReadOnlyCollection<T> Copy<T>(IEnumerable<T> values, Action<T> charge) where T : class
        {
            var result = new List<T>();
            foreach (var value in values ?? Enumerable.Empty<T>())
            {
                if (ReferenceEquals(value, null)) throw new ArgumentException("Null M16 model entries are not permitted.", nameof(values));
                charge(value);
                result.Add(value);
            }
            return result.AsReadOnly();
        }
    }
}
