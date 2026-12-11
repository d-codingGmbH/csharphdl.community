using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Xml.Linq;

namespace CSharpHDL.Model
{
    public enum NativeRegisterAccess { ReadOnly = 0, ReadWrite = 1, WriteOneToClear = 2, FifoData = 3 }

    public sealed class NativeBusEndpoints
    {
        public NativeBusEndpoints(string requestValidId, string requestReadyId, string requestWriteId, string addressId,
            string writeDataId, string writeStrobesId, string responseValidId, string responseReadyId, string readDataId, string errorId)
        {
            new NativeCounter().Text(requestValidId, requestReadyId, requestWriteId, addressId, writeDataId, writeStrobesId,
                responseValidId, responseReadyId, readDataId, errorId);
            RequestValidId = requestValidId; RequestReadyId = requestReadyId; RequestWriteId = requestWriteId; AddressId = addressId;
            WriteDataId = writeDataId; WriteStrobesId = writeStrobesId; ResponseValidId = responseValidId;
            ResponseReadyId = responseReadyId; ReadDataId = readDataId; ErrorId = errorId;
        }
        public string RequestValidId { get; } public string RequestReadyId { get; } public string RequestWriteId { get; }
        public string AddressId { get; } public string WriteDataId { get; } public string WriteStrobesId { get; }
        public string ResponseValidId { get; } public string ResponseReadyId { get; } public string ReadDataId { get; } public string ErrorId { get; }
        internal void CountInto(NativeCounter c) { c.Item(); c.Text(RequestValidId, RequestReadyId, RequestWriteId, AddressId, WriteDataId, WriteStrobesId, ResponseValidId, ResponseReadyId, ReadDataId, ErrorId); }
    }
    public sealed class NativeFifoEndpoints
    {
        public NativeFifoEndpoints(string readDataId, string readValidId, string readPopId, string writeReadyId, string writePushId, string writeDataId)
        {
            new NativeCounter().Text(readDataId, readValidId, readPopId, writeReadyId, writePushId, writeDataId);
            ReadDataId = readDataId; ReadValidId = readValidId; ReadPopId = readPopId;
            WriteReadyId = writeReadyId; WritePushId = writePushId; WriteDataId = writeDataId;
        }
        public string ReadDataId { get; } public string ReadValidId { get; } public string ReadPopId { get; }
        public string WriteReadyId { get; } public string WritePushId { get; } public string WriteDataId { get; }
        internal void CountInto(NativeCounter c) { c.Item(); c.Text(ReadDataId, ReadValidId, ReadPopId, WriteReadyId, WritePushId, WriteDataId); }
    }
    public sealed class NativeRegisterBank : IrElement
    {
        public const string ElementKind = "register-bank";
        public const string BusVersion = "r1-reg32-v1";
        public const string WideBusVersion = "reg32-addr16-v1";
        public const int ContractWords = 8;
        public const int LegacyWords = 32;
        public const int WideWords = 264;
        public NativeRegisterBank(string instance, string key, IrSource source, string busProfile, string clockId, string resetId,
            NativeBusEndpoints bus, IEnumerable<string> wordIds, IEnumerable<string> artifactIds, string contractId,
            string originId = null, string id = null)
            : base(ElementKind, instance, NativeData.Key(instance, key, source, id), source, id)
        {
            var c = new NativeCounter(source); c.Text(busProfile, clockId, resetId, contractId, originId); bus?.CountInto(c);
            WordIds = NativeData.Text(wordIds, WordCapacity(busProfile), c); ArtifactIds = NativeData.Text(artifactIds, 32, c);
            BusProfile = busProfile; ClockId = clockId; ResetId = resetId; Bus = bus; ContractId = contractId; OriginId = originId;
        }
        public string BusProfile { get; } public string ClockId { get; } public string ResetId { get; } public NativeBusEndpoints Bus { get; }
        public int AddressBits => AddressWidth(BusProfile);
        public static int AddressWidth(string profile) => profile == BusVersion ? 8 : profile == WideBusVersion ? 16 : 0;
        public static int WordCapacity(string profile) => profile == WideBusVersion ? WideWords : LegacyWords;
        public IReadOnlyList<string> WordIds { get; } public IReadOnlyList<string> ArtifactIds { get; }
        public string ContractId { get; } public string OriginId { get; }
        public string RequestValidId => Bus?.RequestValidId; public string RequestReadyId => Bus?.RequestReadyId;
        public string RequestWriteId => Bus?.RequestWriteId; public string AddressId => Bus?.AddressId;
        public string WriteDataId => Bus?.WriteDataId; public string WriteStrobesId => Bus?.WriteStrobesId;
        public string ResponseValidId => Bus?.ResponseValidId; public string ResponseReadyId => Bus?.ResponseReadyId;
        public string ReadDataId => Bus?.ReadDataId; public string ErrorId => Bus?.ErrorId;
    }
    public sealed class NativeRegisterWord : IrElement
    {
        public const string ElementKind = "register-word";
        public NativeRegisterWord(string instance, string key, IrSource source, string bankId, int byteOffset, int width,
            NativeRegisterAccess access, string resetBits, uint writeMask, uint maximum, string valueId = null,
            string backingStorageId = null, string hardwareSetId = null, NativeFifoEndpoints fifo = null,
            int? contractWordIndex = null, string originId = null, string id = null)
            : base(ElementKind, instance, NativeData.Key(instance, key, source, id), source, id)
        {
            var c = new NativeCounter(source); c.Text(bankId, resetBits, valueId, backingStorageId, hardwareSetId, originId); fifo?.CountInto(c);
            BankId = bankId; ByteOffset = byteOffset; Width = width; Access = access; ResetBits = resetBits;
            WriteMask = writeMask; Maximum = maximum; ValueId = valueId; BackingStorageId = backingStorageId;
            HardwareSetId = hardwareSetId; Fifo = fifo; ContractWordIndex = contractWordIndex; OriginId = originId;
        }
        public string BankId { get; } public int ByteOffset { get; } public int Width { get; } public NativeRegisterAccess Access { get; }
        public string ResetBits { get; } public uint WriteMask { get; } public uint Maximum { get; } public string ValueId { get; }
        public string BackingStorageId { get; } public string HardwareSetId { get; } public NativeFifoEndpoints Fifo { get; }
        public int? ContractWordIndex { get; } public string OriginId { get; }
        public string ReadDataId => Fifo?.ReadDataId; public string ReadValidId => Fifo?.ReadValidId; public string ReadPopId => Fifo?.ReadPopId;
        public string WriteReadyId => Fifo?.WriteReadyId; public string WritePushId => Fifo?.WritePushId; public string WriteDataId => Fifo?.WriteDataId;
    }
    /// <summary>Original declaration and actual generated span are distinct data, never fabricated interchangeable locations.</summary>
    public sealed class NativeGeneratedSpanAssociation
    {
        public NativeGeneratedSpanAssociation(string elementId, string declarationKey, IrSource declarationSource, IrSource generatedSource, string role)
        {
            var c = new NativeCounter(declarationSource); c.Item(); c.Text(elementId, declarationKey, role); c.Source(declarationSource); c.Source(generatedSource);
            ElementId = elementId; DeclarationKey = declarationKey; DeclarationSource = declarationSource; GeneratedSource = generatedSource; Role = role;
        }
        public string ElementId { get; } public string DeclarationKey { get; }
        public IrSource DeclarationSource { get; } public IrSource GeneratedSource { get; } public string Role { get; }
        internal void CountInto(NativeCounter c) { c.Item(); c.Text(ElementId, DeclarationKey, Role); c.Source(DeclarationSource); c.Source(GeneratedSource); }
    }
    public sealed class NativeGeneratedArtifact : IrElement
    {
        public const string ElementKind = "register-generated-artifact";
        public NativeGeneratedArtifact(string instance, string key, IrSource source, string role, string relativePath,
            string utf8Content, string sha256, IEnumerable<string> declarationKeys = null,
            IEnumerable<NativeGeneratedSpanAssociation> spans = null, string originId = null, string id = null)
            : base(ElementKind, instance, NativeData.Key(instance, key, source, id), source, id)
        {
            var c = new NativeCounter(source); c.Text(role, relativePath, sha256, originId);
            c.Generated(utf8Content); DeclarationKeys = NativeData.Text(declarationKeys, NativeRegisterBank.WideWords, c);
            Spans = NativeData.Copy(spans, 100000, c, value => value.CountInto(c));
            Role = role; RelativePath = relativePath; Utf8Content = utf8Content; Sha256 = sha256; OriginId = originId;
            Utf8ByteLength = utf8Content == null ? 0 : new UTF8Encoding(false, true).GetByteCount(utf8Content);
        }
        public string Role { get; } public string RelativePath { get; } public string Utf8Content { get; }
        public string Sha256 { get; } public int Utf8ByteLength { get; }
        public IReadOnlyList<string> DeclarationKeys { get; } public IReadOnlyList<NativeGeneratedSpanAssociation> Spans { get; }
        public string OriginId { get; }
    }
    public sealed class NativeRegisterContract : IrElement
    {
        public const string ElementKind = "register-contract-id";
        public const string ProjectionVersion = "RegisterContractProjection-v1";
        public const string WideProjectionVersion = "RegisterContractProjection-v2";
        public const string WordEncoding = "Digest-address-ascending bytes grouped as little-endian UInt32";
        public NativeRegisterContract(string instance, string key, IrSource source, string bankId, string canonicalProjectionJson,
            string sha256, IEnumerable<string> wordIds, int firstOffset = 0, int wordBits = 32, string originId = null, string id = null)
            : base(ElementKind, instance, NativeData.Key(instance, key, source, id), source, id)
        {
            var c = new NativeCounter(source); c.Text(bankId, canonicalProjectionJson, sha256, originId);
            WordIds = NativeData.Text(wordIds, 8, c); BankId = bankId; CanonicalProjectionJson = canonicalProjectionJson;
            Sha256 = sha256; FirstOffset = firstOffset; WordBits = wordBits; OriginId = originId;
        }
        public string BankId { get; } public string CanonicalProjectionJson { get; } public string Sha256 { get; }
        public IReadOnlyList<string> WordIds { get; } public int FirstOffset { get; } public int WordBits { get; }
        public string OriginId { get; }
    }
    /// <summary>Bound immutable neutral data. Full verification, not construction or parsing, admits a selected model.</summary>
    public sealed class NativeModelMetadata
    {
        public const string RegistersVersion = "chdl.native.registers.v1", ConfigurationVersion = "chdl.native.configuration.v3", OriginsVersion = "chdl.native.origins.v3";
        public NativeModelMetadata(IEnumerable<NativeRegisterBank> banks = null, IEnumerable<NativeRegisterWord> words = null,
            IEnumerable<NativeGeneratedArtifact> artifacts = null, IEnumerable<NativeRegisterContract> contracts = null,
            NativeLimits limits = null, CancellationToken token = default(CancellationToken))
        {
            Limits = limits ?? new NativeLimits(); var c = new NativeCounter(null, Limits, token); Limits.CountInto(c);
            var elements = new List<IrElement>();
            Banks = NativeData.Rows(banks, NativeLimits.MaximumBanks, c, elements);
            int wordCapacity = Banks.Any(b => b.BusProfile == NativeRegisterBank.WideBusVersion)
                ? NativeRegisterBank.WideWords : NativeRegisterBank.LegacyWords;
            Words = NativeData.Rows(words, NativeLimits.MaximumBanks * wordCapacity, c, elements);
            Artifacts = NativeData.Rows(artifacts, NativeLimits.MaximumRegisterArtifacts, c, elements);
            Contracts = NativeData.Rows(contracts, NativeLimits.MaximumBanks, c, elements);
            Elements = elements.AsReadOnly(); RowCount = elements.Count;
            ItemCount = c.Items; WorkCount = c.Work; TextCharacters = c.Characters; ProducerWork = c.Producer;
        }
        public IReadOnlyList<NativeRegisterBank> Banks { get; } public IReadOnlyList<NativeRegisterWord> Words { get; }
        public IReadOnlyList<NativeGeneratedArtifact> Artifacts { get; } public IReadOnlyList<NativeRegisterContract> Contracts { get; }
        public NativeLimits Limits { get; } public IReadOnlyList<IrElement> Elements { get; } public int RowCount { get; }
        public long ItemCount { get; } public long WorkCount { get; } public long TextCharacters { get; } public long ProducerWork { get; }
        public string ConfigurationHash(StructuredConfiguration scalar, MemoryModelMetadata memory)
            => ConfigurationHash(scalar, memory, CancellationToken.None);
        public string ConfigurationHash(StructuredConfiguration scalar, MemoryModelMetadata memory, CancellationToken token)
        {
            if (scalar == null) throw new ArgumentNullException(nameof(scalar));
            if (memory == null) throw new ArgumentNullException(nameof(memory));
            token.ThrowIfCancellationRequested();
            var canonical = NativeBoundedEncoding.Write(NativeCanonical.Configuration(scalar, memory, this),
                Math.Min(67108864, scalar.Limits.MaxCanonicalCharacters), token);
            var hash = IrIdentity.Hash(canonical);
            token.ThrowIfCancellationRequested();
            return hash;
        }
    }

    internal static class NativeData
    {
        internal static string Key(string instance, string key, IrSource source, string id)
        {
            var c = new NativeCounter(source); c.Text(instance, key, id); c.Source(source);
            // Charge identity construction's length-prefix/UTF8 working copies before the base constructor hashes.
            c.Text(instance, key, instance, key); return key;
        }
        internal static ReadOnlyCollection<T> Copy<T>(IEnumerable<T> values, int cap, NativeCounter c, Action<T> charge) where T : class
        {
            var result = new List<T>();
            foreach (var value in values ?? Enumerable.Empty<T>())
            {
                c.Check(); if (result.Count >= cap) throw c.Limit();
                if (ReferenceEquals(value, null)) throw new ArgumentException("Null M17 entries are not permitted.", nameof(values));
                c.Copy(); charge(value); result.Add(value);
            }
            return result.AsReadOnly();
        }
        internal static ReadOnlyCollection<string> Text(IEnumerable<string> values, int cap, NativeCounter c)
            => Copy(values, cap, c, value => c.Reference(value));
        internal static ReadOnlyCollection<T> Rows<T>(IEnumerable<T> values, int cap, NativeCounter c, List<IrElement> elements) where T : IrElement
            => Copy(values, cap, c, value => { c.Row(value); c.Copy(); elements.Add(value); });
    }
    internal sealed class NativeCounter
    {
        internal long Items, Work, Characters, Producer, GeneratedBytes;
        private readonly long maxItems, maxWork, maxText, maxProducer, maxGenerated, maxFile;
        private readonly CancellationToken token; private IrSource source;
        internal NativeCounter(IrSource source = null, NativeLimits limits = null, CancellationToken token = default(CancellationToken))
        {
            limits = limits ?? new NativeLimits(); this.source = source; this.token = token;
            maxItems = Math.Min(1000000, limits.MaxCatalogItems); maxWork = Math.Min(67108864, limits.MaxDecodedWork);
            maxText = Math.Min(67108864, limits.MaxTextCharacters); maxProducer = Math.Min(1000000, limits.MaxProducerWork);
            maxGenerated = Math.Min(NativeLimits.MaximumGeneratedRegisterBytes, limits.MaxGeneratedTotalBytes); maxFile = Math.Min(1048576, limits.MaxGeneratedFileBytes);
        }
        internal void Check() => token.ThrowIfCancellationRequested();
        internal InvalidIrException Limit() => new InvalidIrException(new[] { new IrFinding("ResourceLimit", "M17 immutable data exceeds its selected finite record/text/copy budget.", "", source) });
        internal void Item() { Check(); if (Items >= maxItems || Work >= maxWork) throw Limit(); Items++; Work++; }
        internal void Copy() { Check(); if (Producer >= maxProducer) throw Limit(); Producer++; }
        internal void Text(params string[] values)
        {
            foreach (var value in values)
            { Check(); if (value == null) continue; if (value.Length > maxText - Characters || value.Length > maxWork - Work) throw Limit(); Characters += value.Length; Work += value.Length; }
        }
        internal void Source(IrSource value)
        { if (value == null) return; source = value; Item(); Text(value.Path, value.Hash, value.Declaration, N(value.Start), N(value.Length)); }
        internal void Reference(string value) { Item(); Text(value); }
        internal void Generated(string content)
        {
            Check(); if (content == null) return;
            if (content.Length > maxFile) throw Limit();
            long bytes = new UTF8Encoding(false, true).GetByteCount(content);
            if (bytes > maxFile || bytes > maxGenerated - GeneratedBytes) throw Limit();
            GeneratedBytes += bytes; Text(content);
        }
        internal void Row(IrElement row)
        {
            source = row.Source; Item(); Text(row.Id, row.Instance, row.Key); Source(row.Source);
            if (row is NativeRegisterBank bank)
            { Text(bank.BusProfile, bank.ClockId, bank.ResetId, bank.ContractId, bank.OriginId); bank.Bus?.CountInto(this); foreach (var id in bank.WordIds) Reference(id); foreach (var id in bank.ArtifactIds) Reference(id); }
            else if (row is NativeRegisterWord word)
            { Text(word.BankId, N(word.ByteOffset), N(word.Width), word.Access.ToString(), word.ResetBits, N(word.WriteMask), N(word.Maximum), word.ValueId, word.BackingStorageId, word.HardwareSetId, word.ContractWordIndex.HasValue ? N(word.ContractWordIndex.Value) : null, word.OriginId); word.Fifo?.CountInto(this); }
            else if (row is NativeGeneratedArtifact artifact)
            { Text(artifact.Role, artifact.RelativePath, artifact.Sha256, artifact.OriginId); Generated(artifact.Utf8Content); foreach (var key in artifact.DeclarationKeys) Reference(key); foreach (var span in artifact.Spans) { Copy(); span.CountInto(this); } }
            else if (row is NativeRegisterContract contract)
            { Text(contract.BankId, contract.CanonicalProjectionJson, contract.Sha256, N(contract.FirstOffset), N(contract.WordBits), contract.OriginId); foreach (var id in contract.WordIds) Reference(id); }
        }
        internal static string N(long value) => value.ToString(CultureInfo.InvariantCulture);
    }
}
