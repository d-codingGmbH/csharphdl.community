using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using CSharpHDL.Model;
using Microsoft.CodeAnalysis.CSharp;

namespace CSharpHDL.Compiler
{
    public sealed class NativeGeneratedSpanMap
    {
        public NativeGeneratedSpanMap(int start, int length, string originalDeclarationKey, string role)
        { Start = start; Length = length; OriginalDeclarationKey = originalDeclarationKey; Role = role; }
        public int Start { get; } public int Length { get; }
        public string OriginalDeclarationKey { get; } public string Role { get; }
    }
    public sealed class NativeGeneratedSource
    {
        public NativeGeneratedSource(string role, string relativePath, string text, string bankDeclarationKey,
            IEnumerable<NativeGeneratedSpanMap> spanMap = null)
        {
            long characters = 0;
            void ChargeText(string value)
            {
                if (value == null) return;
                if (value.Length > 67108864 - characters) throw Limit();
                characters += value.Length;
            }
            if (text != null && (text.Length > 1048576 || new UTF8Encoding(false, true).GetByteCount(text) > 1048576)) throw Limit();
            ChargeText(role); ChargeText(relativePath); ChargeText(text); ChargeText(bankDeclarationKey);
            var maps = new List<NativeGeneratedSpanMap>();
            foreach (var map in spanMap ?? Enumerable.Empty<NativeGeneratedSpanMap>())
            {
                if (maps.Count >= 100000) throw Limit();
                if (map == null) throw new ArgumentException("Null generated span mappings are not permitted.", nameof(spanMap));
                ChargeText(map.OriginalDeclarationKey); ChargeText(map.Role); maps.Add(map);
            }
            Role = role; RelativePath = relativePath; Text = text; BankDeclarationKey = bankDeclarationKey;
            SpanMap = maps.AsReadOnly();
        }
        public string Role { get; } public string RelativePath { get; } public string Text { get; }
        public string BankDeclarationKey { get; } public IReadOnlyList<NativeGeneratedSpanMap> SpanMap { get; }
        internal static IReadOnlyList<NativeGeneratedSource> Copy(IEnumerable<NativeGeneratedSource> sources)
        {
            var result = new List<NativeGeneratedSource>(); long bytes = 0;
            foreach (var source in sources ?? Enumerable.Empty<NativeGeneratedSource>())
            {
                if (result.Count >= NativeLimits.MaximumRegisterArtifacts) throw Limit();
                if (source == null) throw new ArgumentException("Null generated sources are not permitted.", nameof(sources));
                int size = source.Text == null ? 0 : new UTF8Encoding(false, true).GetByteCount(source.Text);
                if (size > NativeLimits.MaximumGeneratedRegisterBytes - bytes) throw Limit();
                bytes += size; result.Add(source);
            }
            return result.AsReadOnly();
        }
        private static InvalidIrException Limit() => new InvalidIrException(new[] {
            new IrFinding("ResourceLimit", "M17 generated source snapshots exceed their finite file/span/text budget before copying.", "", null) });
    }
    public sealed class NativeWordPlan
    {
        internal NativeWordPlan(string declarationKey, string name, IrSource source, int byteOffset,
            NativeRegisterAccess access, uint reset, uint writeMask, uint maximum, string valueName,
            string hardwareSetName, string readDataName, string readValidName, string readPopName,
            string writeReadyName, string writePushName, string writeDataName, string fifoWidthTypeName)
        {
            DeclarationKey = declarationKey; Name = name; Source = source; ByteOffset = byteOffset;
            Access = access; Reset = reset; WriteMask = writeMask; Maximum = maximum; ValueName = valueName;
            HardwareSetName = hardwareSetName; ReadDataName = readDataName; ReadValidName = readValidName;
            ReadPopName = readPopName; WriteReadyName = writeReadyName; WritePushName = writePushName;
            WriteDataName = writeDataName; FifoWidthTypeName = fifoWidthTypeName;
            BackingName = "__chdl_r_" + IrIdentity.Hash(declarationKey);
        }
        public string DeclarationKey { get; } public string Name { get; } public IrSource Source { get; }
        public int ByteOffset { get; } public NativeRegisterAccess Access { get; }
        public uint Reset { get; } public uint WriteMask { get; } public uint Maximum { get; }
        public string ValueName { get; } public string HardwareSetName { get; }
        public string ReadDataName { get; } public string ReadValidName { get; } public string ReadPopName { get; }
        public string WriteReadyName { get; } public string WritePushName { get; } public string WriteDataName { get; }
        public string FifoWidthTypeName { get; } public string BackingName { get; }
    }
    public sealed class NativeBankPlan
    {
        internal NativeBankPlan(string declarationKey, string closedTypeKey, string instancePath,
            string namespaceName, string typeDeclaration, IrSource source, IReadOnlyDictionary<string, string> names,
            string dataWidthTypeName, string addressWidthTypeName, string strobesWidthTypeName,
            IEnumerable<NativeWordPlan> words, string busProfile)
        {
            DeclarationKey = declarationKey; DefinitionTypeKey = declarationKey; ClosedTypeKey = closedTypeKey;
            BusProfile = busProfile;
            InstancePath = instancePath; NamespaceName = namespaceName; TypeDeclaration = typeDeclaration; Source = source;
            ClockName = names["Clock"]; ResetName = names["Reset"]; RequestValidName = names["RequestValid"];
            RequestReadyName = names["RequestReady"]; RequestWriteName = names["RequestWrite"]; AddressName = names["Address"];
            WriteDataName = names["WriteData"]; WriteStrobesName = names["WriteStrobes"]; ResponseValidName = names["ResponseValid"];
            ResponseReadyName = names["ResponseReady"]; ReadDataName = names["ReadData"]; ErrorName = names["Error"];
            DataWidthTypeName = dataWidthTypeName; AddressWidthTypeName = addressWidthTypeName; StrobesWidthTypeName = strobesWidthTypeName;
            Words = Array.AsReadOnly(words.OrderBy(w => w.ByteOffset).ThenBy(w => w.DeclarationKey, StringComparer.Ordinal).ToArray());
            string folder = "generated/registers/" + IrIdentity.Hash(declarationKey) + "/";
            DecoderPath = folder + "Decoder.g.cs"; HostPath = folder + "Host.g.cs"; DocumentationPath = folder + "Registers.md";
        }
        public string DeclarationKey { get; } public string DefinitionTypeKey { get; } public string ClosedTypeKey { get; }
        public string InstancePath { get; } public string NamespaceName { get; } public string TypeDeclaration { get; }
        public string BusProfile { get; }
        public IrSource Source { get; } public IReadOnlyList<NativeWordPlan> Words { get; }
        public string ClockName { get; } public string ResetName { get; } public string RequestValidName { get; }
        public string RequestReadyName { get; } public string RequestWriteName { get; } public string AddressName { get; }
        public string WriteDataName { get; } public string WriteStrobesName { get; } public string ResponseValidName { get; }
        public string ResponseReadyName { get; } public string ReadDataName { get; } public string ErrorName { get; }
        public string DataWidthTypeName { get; } public string AddressWidthTypeName { get; } public string StrobesWidthTypeName { get; }
        internal string RootDeclarationKey { get; set; }
        internal IReadOnlyList<string> SharedContractHashes { get; set; }
        // These literals exceed an unsigned bus word and must be bound at a generated use site.
        internal const ulong ContractWordPlaceholder = 0x4348444C00000000UL;
        internal uint ContractWord(int index)
        {
            uint value = 0;
            for (int i = 0; i < 4; i++)
                value |= uint.Parse(ContractSha256.Substring(index * 8 + i * 2, 2),
                    System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture) << (8 * i);
            return value;
        }
        public string CanonicalProjectionJson { get; internal set; } public string ContractSha256 { get; internal set; }
        public string DecoderPath { get; } public string HostPath { get; } public string DocumentationPath { get; }
    }
    public sealed class NativeRegisterGenerationPlan
    {
        internal NativeRegisterGenerationPlan(IEnumerable<NativeBankPlan> banks, IEnumerable<NativeGeneratedSource> sources,
            IEnumerable<FrontendFinding> findings)
        { Banks = Array.AsReadOnly(banks.ToArray()); Sources = Array.AsReadOnly(sources.ToArray()); Findings = Array.AsReadOnly(findings.ToArray()); }
        public IReadOnlyList<NativeBankPlan> Banks { get; } public IReadOnlyList<NativeGeneratedSource> Sources { get; }
        public IReadOnlyList<FrontendFinding> Findings { get; }
    }
    internal sealed class NativePreparedCompilation
    {
        internal NativePreparedCompilation(CSharpCompilation compilation, NativeRegisterGenerationPlan plan)
        { AnalysisCompilation = compilation; Plan = plan; }
        internal CSharpCompilation AnalysisCompilation { get; } internal NativeRegisterGenerationPlan Plan { get; }
    }
}
