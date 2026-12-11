using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Protocol;

namespace CSharpHDL.Verilog;

public enum VerilogStatus
{
    Exported, Validated, Equivalent, NotEquivalent, InvalidRequest, UnsupportedModel, RejectedModel, StaleSource,
    UnsupportedComparison, MissingTool, ToolMismatch, DialectRejected, CompileFailed, ToolFailed, NativeNonSuccess,
    ForeignContext, InvalidResult, Canceled, TimedOut, ResourceLimit, IntegrityMismatch, OwnershipMismatch, Incomplete, Unavailable
}

public sealed class VerilogContractException(string code, string message, VerilogStatus status = VerilogStatus.InvalidRequest) : Exception(message)
{
    public string Code { get; } = code;
    public VerilogStatus Status { get; } = status;
}

/// <summary>Native logical time; foreign-profile representability is a separate comparison admission gate.</summary>
public readonly record struct VerilogTime(UInt128 Femtoseconds) : IComparable<VerilogTime>
{
    public static VerilogTime Parse(string text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > 39 || text.Length > 1 && text[0] == '0' ||
            text.Any(c => c is < '0' or > '9') || !UInt128.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
            throw new VerilogContractException("InvalidTime", "Canonical UInt128 decimal femtoseconds required.");
        return new(value);
    }
    public int CompareTo(VerilogTime other) => Femtoseconds.CompareTo(other.Femtoseconds);
    public override string ToString() => Femtoseconds.ToString(CultureInfo.InvariantCulture);
}

public sealed record VerilogValue
{
    public VerilogValue(int width, bool signed, string domain, string bits)
    {
        if (width is < 1 or > 4096 || bits is null || bits.Length != width || bits.Any(c => c is not ('0' or '1' or 'X' or 'Z')) ||
            domain is not ("Bits4" or "Logic4" or "Predicate") || domain != "Bits4" && (width != 1 || signed) ||
            domain == "Predicate" && bits.Any(c => c is not ('0' or '1')))
            throw new VerilogContractException("ValueType", "Exact width/sign/domain/01XZ value required.");
        Width = width; Signed = signed; Domain = domain; Bits = bits;
    }
    public int Width { get; }
    public bool Signed { get; }
    public string Domain { get; }
    public string Bits { get; }
    public IrType Type => new(Width, Signed, Enum.Parse<IrDomain>(Domain));
    public static VerilogValue FromJson(JsonElement value) => new(value.GetProperty("width").GetInt32(), value.GetProperty("signed").GetBoolean(), value.GetProperty("domain").GetString()!, value.GetProperty("bits").GetString()!);
}

/// <summary>Immutable schema-validated data. Its checksum alone grants no model, tool or publication authority.</summary>
public sealed class VerilogDocument
{
    internal VerilogDocument(string schema, JsonElement data, CancellationToken token = default)
    { Schema = schema; Data = data.Clone(); Identity = CanonicalJson.Hash(Data, null, token); }
    public string Schema { get; }
    public JsonElement Data { get; }
    public string Identity { get; }
    public string Json => CanonicalJson.Canonical(Data);
    public void WriteTo(Stream output) => WriteTo(output, default);
    public void WriteTo(Stream output, CancellationToken token) => CanonicalJson.WriteCanonicalUtf8(Data, output, null, token);
    public string GenerateOriginAvailability => Schema is "chdl.verilog.map.v2" or "chdl.verilog.map.v3" or "chdl.verilog.map.v4" or "chdl.verilog.m30.map.v1" or "chdl.verilog.m31.map.v1" or "chdl.verilog.m32.map.v1" or VerilogCompositionWire.LargeMapSchema or VerilogNativeWire.LargeMapSchema ? "Available" : "Unavailable";
}

/// <summary>Pure emitted bytes; no filesystem path resolution, process launch or publication.</summary>
public sealed class GeneratedVerilogFile
{
    private readonly byte[] bytes;
    public GeneratedVerilogFile(string path, ReadOnlySpan<byte> content) : this(path, content, 1048576) { }
    public static GeneratedVerilogFile ForM17(string path, ReadOnlySpan<byte> content) => new(path, content, 4194304);
    public static GeneratedVerilogFile ForLargeM17(string path, ReadOnlySpan<byte> content)
        => new(path, content, VerilogNativeWire.LargeGeneratedBytes);

    internal static GeneratedVerilogFile ForLargeM17(string path, StringBuilder content, int byteLength, CancellationToken token)
        => new(path, GeneratedUtf8Text.Encode(content, byteLength, VerilogNativeWire.LargeGeneratedBytes, token));

    private GeneratedVerilogFile(string path, (byte[] Bytes, string Sha256) content)
    {
        VerilogWire.CheckPath(path);
        if (!path.EndsWith(".v", StringComparison.Ordinal))
            throw new VerilogContractException("GeneratedFile", "The generated filename has the wrong extension.");
        Path = path;
        (bytes, Hash) = content;
    }

    internal static GeneratedVerilogFile ForLargeComposition(string path, ReadOnlySpan<byte> content) => new(path, content, 50331648);
    private GeneratedVerilogFile(string path, ReadOnlySpan<byte> content, int maximumBytes)
    {
        VerilogWire.CheckPath(path);
        if (!path.EndsWith(".v", StringComparison.Ordinal) || (content.Length < 1 || content.Length > maximumBytes) ||
            content.IndexOf((byte)0) >= 0)
            throw new VerilogContractException("GeneratedFile", "Bounded nonempty .v payload required.");
        try { _ = new UTF8Encoding(false, true).GetCharCount(content); }
        catch (DecoderFallbackException) { throw new VerilogContractException("GeneratedEncoding", "Valid UTF-8 generated text required."); }
        Path = path; bytes = content.ToArray(); Hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }
    public string Path { get; }
    public string Hash { get; }
    public int ByteLength => bytes.Length;
    public byte[] GetBytes() => (byte[])bytes.Clone();
    internal ReadOnlySpan<byte> Content => bytes;
    public void WriteTo(Stream output) => output.Write(bytes);
}

/// <summary>Only the neutral admission implementation may construct this; it is never deserialized from a request.</summary>
public sealed class VerifiedVerilogModel
{
    internal VerifiedVerilogModel(HardwareModel model, JsonElement identity, VerilogExportPlan plan, JsonElement configuration, VerilogExportEnvelope? envelope = null) { Model = model; Identity = identity.Clone(); Plan = plan; Configuration = configuration.Clone(); Envelope = envelope; }
    internal VerilogExportEnvelope? Envelope { get; }
    public HardwareModel Model { get; }
    public JsonElement Identity { get; }
    public VerilogExportPlan Plan { get; }
    public JsonElement Configuration { get; }
}

public interface IVerilogModelAdmission
{
    VerifiedVerilogModel Admit(HardwareModel model, IReadOnlyDictionary<string, IrSourceFile> currentSources,
        VerilogDocument request, CancellationToken cancellationToken = default);
}

public sealed class VerilogEmission
{
    public VerilogEmission(IEnumerable<GeneratedVerilogFile> files, VerilogDocument map, VerilogDocument manifest)
    {
        // V4 reconstructs only a finite complete closure, before copying payload inventories.
        bool m17 = VerilogNativeWire.IsMap(map.Schema);
        bool large = map.Schema == VerilogNativeWire.LargeMapSchema;
        int maximumBytes = large ? VerilogNativeWire.LargeGeneratedBytes : m17 ? 4194304 :
            map.Schema == VerilogCompositionWire.LargeMapSchema ? 50331648 : 1048576;
        var copy = m17 ? M17Files(files, maximumBytes) : files.ToArray();
        if (copy.Length is < 1 or > 64 || copy.Any(f => f is null) || copy.Select(f => f.Path).Distinct(StringComparer.Ordinal).Count() != copy.Length ||
            copy.Sum(f => (long)f.ByteLength) > maximumBytes ||
            !(map.Schema == "chdl.verilog.map.v1" && manifest.Schema == "chdl.verilog.manifest.v1" ||
              map.Schema == "chdl.verilog.map.v2" && manifest.Schema == "chdl.verilog.manifest.v2" ||
              map.Schema == "chdl.verilog.map.v3" && manifest.Schema == "chdl.verilog.manifest.v3" ||
              map.Schema == "chdl.verilog.map.v4" && manifest.Schema == "chdl.verilog.manifest.v4" ||
              large && manifest.Schema == VerilogNativeWire.LargeManifestSchema ||
              map.Schema == "chdl.verilog.m30.map.v1" && manifest.Schema == "chdl.verilog.m30.manifest.v1" ||
              map.Schema == "chdl.verilog.m31.map.v1" && manifest.Schema == "chdl.verilog.m31.manifest.v1" ||
              map.Schema == VerilogWire.AsyncResetSchema("map") && manifest.Schema == VerilogWire.AsyncResetSchema("manifest") ||
              map.Schema == VerilogWire.SpecializedSchema("map", true) && manifest.Schema == VerilogWire.SpecializedSchema("manifest", true) ||
              map.Schema == "chdl.verilog.m32.map.v1" && manifest.Schema == "chdl.verilog.m32.manifest.v1" ||
              map.Schema == VerilogCompositionWire.LargeMapSchema && manifest.Schema == VerilogCompositionWire.LargeManifestSchema))
            throw new VerilogContractException("Emission", "Complete bounded distinct emission data required.");
        Files = Array.AsReadOnly(copy); Map = map; Manifest = manifest;
        var actualFiles = CanonicalJson.Parse(JsonSerializer.Serialize(copy.OrderBy(f => f.Path, StringComparer.Ordinal).Select(f => new { path = f.Path, sha256 = f.Hash, byteLength = f.ByteLength }).ToArray()));
        if (CanonicalJson.Canonical(actualFiles) != CanonicalJson.Canonical(map.Data.GetProperty("files")) ||
            CanonicalJson.Canonical(actualFiles) != CanonicalJson.Canonical(manifest.Data.GetProperty("files")) ||
            map.Identity != manifest.Data.GetProperty("map").GetProperty("sha256").GetString() ||
            map.Identity != manifest.Data.GetProperty("map").GetProperty("id").GetString() ||
            (map.Schema == VerilogWire.AsyncResetSchema("map") || map.Schema == VerilogWire.SpecializedSchema("map", true) || map.Schema is "chdl.verilog.map.v3" or "chdl.verilog.map.v4" or "chdl.verilog.m30.map.v1" or "chdl.verilog.m31.map.v1" or "chdl.verilog.m32.map.v1" or VerilogCompositionWire.LargeMapSchema or VerilogNativeWire.LargeMapSchema ? CanonicalJson.CountCanonicalUtf8(map.Data) : map.Json.Length) != manifest.Data.GetProperty("map").GetProperty("byteLength").GetInt32() ||
            CanonicalJson.Canonical(map.Data.GetProperty("identity")) != CanonicalJson.Canonical(manifest.Data.GetProperty("identity")))
            throw new VerilogContractException("EmissionIdentity", "Map/manifest do not bind the exact emitted payloads.");
        var lineStarts = copy.ToDictionary(file => file.Path, file =>
        {
            var starts = new List<int> { 0 };
            var payload = file.Content;
            for (int i = 0; i < payload.Length; i++) if (payload[i] == (byte)'\n') starts.Add(i + 1);
            return starts.ToArray();
        }, StringComparer.Ordinal);
        foreach (var row in map.Data.GetProperty("mappings").EnumerateArray())
        {
            var generated = row.GetProperty("generated");
            var starts = lineStarts[generated.GetProperty("file").GetString()!];
            int offset = generated.GetProperty("startByte").GetInt32(), index = Array.BinarySearch(starts, offset);
            if (index < 0) index = ~index - 1;
            int line = index + 1, column = offset - starts[index] + 1;
            if (line != generated.GetProperty("line").GetInt32() || column != generated.GetProperty("column").GetInt32())
                throw new VerilogContractException("GeneratedCoordinate", "Generated byte and line/byte-column coordinates differ.");
        }
    }
    private static GeneratedVerilogFile[] M17Files(IEnumerable<GeneratedVerilogFile> files, int maximumBytes)
    {
        ArgumentNullException.ThrowIfNull(files); var result = new List<GeneratedVerilogFile>(); long bytes = 0;
        foreach (var file in files)
        {
            if (file is null || result.Count >= 64 || file.ByteLength > maximumBytes - bytes)
                throw new VerilogContractException("Emission", "V4 complete file closure exceeds its finite count/byte cap.", VerilogStatus.ResourceLimit);
            bytes += file.ByteLength; result.Add(file);
        }
        return result.ToArray();
    }
    public IReadOnlyList<GeneratedVerilogFile> Files { get; }
    public VerilogDocument Map { get; }
    public VerilogDocument Manifest { get; }
}

/// <summary>Neutral pure lowering/emission port. I/O and foreign simulation belong to host adapters.</summary>
public interface IVerilogEmitter
{
    VerilogEmission Emit(VerifiedVerilogModel model, VerilogDocument request, CancellationToken cancellationToken = default);
}
