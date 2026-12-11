using System.Collections.ObjectModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CSharpHDL.Protocol;
using CSharpHDL.Traces;

namespace CSharpHDL.Services;

public sealed record ServiceTraceSignal(string SignalId, string InstanceId, string InstancePath,
    string CanonicalCellId, string TypeId, int Width, bool Signed, string ValueDomain,
    TraceSourceSpan Source, string ClockDomainId, string ClockId);

public readonly record struct ServiceTraceRow(ulong Ordinal, UInt128 Time, int Delta,
    string Phase, int SignalIndex, string Bits);

/// <summary>Validated declaration data; it does not attest native execution or source ownership.</summary>
public sealed class ServiceTraceHeader
{
    internal ServiceTraceHeader(JsonElement data, ulong count, ServiceTraceSignal[] signals, bool wide)
    {
        Data = data; SampleCount = count; Signals = Array.AsReadOnly(signals); IsWide = wide;
        SignalIndices = new ReadOnlyDictionary<string, int>(signals.Select((s, i) => (s.SignalId, i))
            .ToDictionary(p => p.SignalId, p => p.i, StringComparer.Ordinal));
        Encodings = wide ? [] : signals.Select(s => new ServiceTraceEncoding(s)).ToArray();
        Types = data.GetProperty("types").EnumerateArray().ToDictionary(t => t.GetProperty("id").GetString()!, StringComparer.Ordinal);
    }
    public JsonElement Data { get; }
    public string TraceId => Data.GetProperty("traceId").GetString()!;
    public string TracerId => TraceId;
    public bool IsWide { get; }
    internal bool IsMultiRoot => IsWide && Data.GetProperty("schema").GetString() == ServiceTraceFormat.MultiRootCatalogSchema;
    public ulong SampleCount { get; }
    public IReadOnlyList<ServiceTraceSignal> Signals { get; }
    public IReadOnlyDictionary<string, int> SignalIndices { get; }
    internal ServiceTraceEncoding[] Encodings { get; }
    internal IReadOnlyDictionary<string, JsonElement> Types { get; }
}

internal sealed class ServiceTraceEncoding(ServiceTraceSignal signal)
{
    internal readonly byte[] SignalId = Encoding.UTF8.GetBytes(signal.SignalId);
    internal readonly byte[] InstanceId = Encoding.UTF8.GetBytes(signal.InstanceId);
    internal readonly byte[] TypeId = Encoding.UTF8.GetBytes(signal.TypeId);
    internal readonly byte[] DomainId = Encoding.UTF8.GetBytes(signal.ClockDomainId);
    internal readonly byte[] ClockId = Encoding.UTF8.GetBytes(signal.ClockId);
    internal readonly byte[] ValueDomain = Encoding.UTF8.GetBytes(signal.ValueDomain);
}

/// <summary>Finite streaming recording format; no JsonDocument/schema work occurs per sample.</summary>
public static partial class ServiceTraceFormat
{
    public const string Schema = "chdl.services.trace.ndjson.v1";
    private static readonly byte[][] PhaseBytes = ServiceWire.Phases.Select(Encoding.UTF8.GetBytes).ToArray();
    private static ServiceContractException Invalid(string message, string code = "TraceFormat") => new(code, message);
    private static void Need(bool condition, string message)
    { if (!condition) throw Invalid(message); }
    private static void Closed(JsonElement value, params string[] names)
    {
        Need(value.ValueKind == JsonValueKind.Object && value.EnumerateObject().Count() == names.Length &&
            names.All(name => value.TryGetProperty(name, out _)), "Closed complete recording declaration required.");
    }
    private static JsonElement.ArrayEnumerator Array(JsonElement value, string name, int maximum = 256)
    {
        var a = value.GetProperty(name);
        Need(a.ValueKind == JsonValueKind.Array && a.GetArrayLength() is > 0 && a.GetArrayLength() <= maximum,
            "Declaration collection exceeds its finite bound.");
        return a.EnumerateArray();
    }
    private static string Text(JsonElement value, string name) => value.GetProperty(name).GetString()!;
    private static string Id(JsonElement value, string name)
    {
        string id = Text(value, name);
        Need(!string.IsNullOrEmpty(id) && id.Length <= 192 && !id.Any(char.IsControl) && !id.Any(char.IsWhiteSpace) &&
            !id.Contains(':') && !id.Contains('\\') && !id.Split('/').Any(p => p is "" or "." or ".."),
            "Portable logical recording identity required.");
        return id;
    }
    private static TraceSourceSpan Source(JsonElement value, Dictionary<string, (string Hash, string Text)> sources)
    {
        Closed(value, "path", "hash", "sourceUtf16Length", "start", "length");
        var span = TraceSourceSpan.FromJson(value);
        Need(sources.TryGetValue(span.Path, out var source) && source.Hash == span.Hash && source.Text.Length == span.SourceUtf16Length,
            "Source span must bind an exact retained UTF16 source witness.");
        return span;
    }

    public static ServiceTraceHeader ParseHeader(ReadOnlySpan<byte> utf8) => ParseDeclaration(utf8, false);

    public static ServiceTraceHeader ParseCatalog(ReadOnlySpan<byte> utf8) => ParseDeclaration(utf8, true);

    private static ServiceTraceHeader ParseDeclaration(ReadOnlySpan<byte> utf8, bool wide)
    {
        try
        {
            var value = CanonicalJson.Parse(utf8.ToArray(), wide ? MaxCatalogBytes : 16384);
            Closed(value, "schema", "traceId", "synthetic", "timeUnit", "sampleCount", "sourceWitnessOnly", "sources",
                "clockDomains", "clocks", "instances", "types", "signals");
            string schema = Text(value, "schema");
            if (wide ? schema is not (CatalogSchema or MultiRootCatalogSchema) : schema != Schema)
                throw new ServiceContractException("UnsupportedVersion", "Exact recording schema required.", TraceOperationResult.Unsupported);
            bool multiRoot = schema == MultiRootCatalogSchema;
            _ = Id(value, "traceId");
            bool synthetic = value.GetProperty("synthetic").GetBoolean();
            Need(Text(value, "timeUnit") == "fs" && value.GetProperty("sourceWitnessOnly").GetBoolean(), "Exact fs source-witness recording required.");
            string countText = Text(value, "sampleCount");
            Need(countText.Length > 0 && countText.Length <= 20 && countText[0] != '0' &&
                countText.All(c => c is >= '0' and <= '9') && ulong.TryParse(countText, NumberStyles.None, CultureInfo.InvariantCulture, out _),
                "Positive canonical sample count required.");
            ulong count = ulong.Parse(countText, CultureInfo.InvariantCulture);
            var sources = new Dictionary<string, (string Hash, string Text)>(StringComparer.Ordinal);
            foreach (var source in Array(value, "sources", 32))
            {
                Closed(source, "path", "hash", "utf16Length", "text");
                string path = Text(source, "path"), hash = Text(source, "hash"), text = Text(source, "text");
                TraceWire.CheckPath(path);
                Need(text.Length == source.GetProperty("utf16Length").GetInt32() && text.Length <= 1048576 &&
                    TraceWire.IsHash(hash) && Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant() == hash &&
                    sources.TryAdd(path, (hash, text)), "Unique exact text/hash/UTF16 source witnesses required.");
            }
            var domains = new HashSet<string>(StringComparer.Ordinal);
            foreach (var domain in Array(value, "clockDomains", 32))
            {
                Closed(domain, "clockDomainId", "synthetic");
                Need(domain.GetProperty("synthetic").GetBoolean() == synthetic && domains.Add(Id(domain, "clockDomainId")), "Unique consistent clock domains required.");
            }
            var clocks = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var clock in Array(value, "clocks", 64))
            {
                Closed(clock, "clockId", "clockDomainId", "synthetic");
                string domain = Id(clock, "clockDomainId");
                Need(clock.GetProperty("synthetic").GetBoolean() == synthetic && domains.Contains(domain) &&
                    clocks.TryAdd(Id(clock, "clockId"), domain), "Clock must bind a unique declared domain.");
            }
            if (multiRoot) Need(!synthetic && clocks.Count > 1, "A multi-root recording requires actual independent root clocks.");
            var instances = new Dictionary<string, (string Path, string Domain, string Clock)>(StringComparer.Ordinal);
            var paths = new HashSet<string>(StringComparer.Ordinal);
            foreach (var instance in Array(value, "instances"))
            {
                Closed(instance, "instanceId", "path", "declaration", "source", "clockDomainId", "clockId");
                string path = Text(instance, "path"), domain = Id(instance, "clockDomainId"), clock = Id(instance, "clockId");
                TraceWire.CheckPath(path); _ = Id(instance, "declaration"); _ = Source(instance.GetProperty("source"), sources);
                Need(clocks.TryGetValue(clock, out var boundDomain) && boundDomain == domain && paths.Add(path) &&
                    instances.TryAdd(Id(instance, "instanceId"), (path, domain, clock)), "Unique concrete instance and consistent clock binding required.");
            }
            var types = new Dictionary<string, (int Width, bool Signed, string Domain)>(StringComparer.Ordinal);
            foreach (var type in Array(value, "types"))
            {
                string kind = Text(type, "kind");
                if (kind == "Enum") Closed(type, "id", "kind", "width", "signed", "valueDomain", "enumMembers");
                else Closed(type, "id", "kind", "width", "signed", "valueDomain");
                int width = type.GetProperty("width").GetInt32(); bool signed = type.GetProperty("signed").GetBoolean();
                string domain = Text(type, "valueDomain");
                Need(kind switch { "Bits" or "Enum" => domain == "Bits4", "Logic" => domain == "Logic4", "Predicate" => domain == "Predicate", _ => false },
                    "Nominal type kind and value domain disagree.");
                if (wide) Need(width is >= 1 and <= MaxWidth && (domain == "Bits4" || width == 1 && !signed) &&
                    (kind != "Enum" || width <= 4096), "Invalid wide recording type layout.");
                else _ = new TraceValue(width, signed, domain, new string('0', Math.Clamp(width, 0, 4096)));
                if (kind == "Enum")
                {
                    var names = new HashSet<string>(StringComparer.Ordinal); var encodings = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var member in Array(type, "enumMembers"))
                    {
                        Closed(member, "name", "encoding"); string encoding = Text(member, "encoding");
                        Need(names.Add(Id(member, "name")) && encodings.Add(encoding) && encoding.Length == width && encoding.All(c => c is '0' or '1'),
                            "Enum members need unique names and exact binary encodings.");
                    }
                }
                Need(types.TryAdd(Id(type, "id"), (width, signed, domain)), "Duplicate nominal type identity.");
            }
            var signals = new List<ServiceTraceSignal>(); var signalIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var signal in Array(value, "signals", wide ? MaxSignals : 256))
            {
                if (multiRoot)
                    Closed(signal, "signalId", "instanceId", "instancePath", "canonicalCellId", "typeId", "width", "signed", "valueDomain", "source", "clockDomainId", "clockId");
                else Closed(signal, "signalId", "instanceId", "instancePath", "canonicalCellId", "typeId", "width", "signed", "valueDomain", "source");
                string id = Id(signal, "signalId"), instanceId = Id(signal, "instanceId"), typeId = Id(signal, "typeId");
                Need(signalIds.Add(id) && instances.ContainsKey(instanceId) && types.ContainsKey(typeId), "Signal must bind a unique ID, concrete instance and nominal type.");
                var instance = instances[instanceId]; var type = types[typeId];
                Need(Text(signal, "instancePath") == instance.Path && signal.GetProperty("width").GetInt32() == type.Width &&
                    signal.GetProperty("signed").GetBoolean() == type.Signed && Text(signal, "valueDomain") == type.Domain,
                    "Signal layout or instance declaration differs from its referenced metadata.");
                string domain = multiRoot ? Id(signal, "clockDomainId") : instance.Domain;
                string clock = multiRoot ? Id(signal, "clockId") : instance.Clock;
                Need(clocks.TryGetValue(clock, out var boundDomain) && boundDomain == domain, "Signal must bind an exact recorded clock root.");
                signals.Add(new(id, instanceId, instance.Path, Id(signal, "canonicalCellId"), typeId, type.Width, type.Signed,
                    type.Domain, Source(signal.GetProperty("source"), sources), domain, clock));
            }
            return new ServiceTraceHeader(value, count, signals.ToArray(), wide);
        }
        catch (ServiceContractException) { throw; }
        catch (ProtocolContractException error) { throw new ServiceContractException(error.Code, error.Message, error.Code == "PayloadLimit" ? TraceOperationResult.ResourceLimit : TraceOperationResult.InvalidRequest); }
        catch (TraceContractException error) { throw new ServiceContractException(error.Code, error.Message, error.Outcome); }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException or FormatException or OverflowException or KeyNotFoundException or NullReferenceException)
        { throw Invalid("Malformed recording declaration."); }
    }

    // Only escaped JSON strings take an allocation here; ordinary fixture identity tokens remain spans.
    private static ReadOnlySpan<byte> String(Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.String) throw Invalid("String token required.");
        return reader.ValueIsEscaped ? Encoding.UTF8.GetBytes(reader.GetString()!) : reader.ValueSpan;
    }
    private static UInt128 Unsigned(ref Utf8JsonReader reader, bool wide)
    {
        var text = String(reader);
        foreach (byte digit in text) if (digit is < (byte)'0' or > (byte)'9') throw Invalid("ASCII decimal digits required.", "UnsignedEncoding");
        if (text.IsEmpty || text.Length > (wide ? 39 : 20) || text.Length > 1 && text[0] == '0' ||
            !UInt128.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var result) || !wide && result > ulong.MaxValue)
            throw Invalid("Canonical bounded unsigned decimal string required.", "UnsignedEncoding");
        return result;
    }
    private static int Integer(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out int result) || result < 0) throw Invalid("Nonnegative canonical integer required.");
        foreach (byte c in reader.ValueSpan) if (c is < (byte)'0' or > (byte)'9') throw Invalid("Canonical integer token required.");
        return result;
    }
    private static int Field(ref Utf8JsonReader reader)
    {
        // Length dispatch avoids checking all thirteen field names for every token.
        if (!reader.ValueIsEscaped)
            return reader.ValueSpan.Length switch
            {
                4 => reader.ValueTextEquals("time"u8) ? 1 : reader.ValueTextEquals("bits"u8) ? 12 : -1,
                5 => reader.ValueTextEquals("delta"u8) ? 4 : reader.ValueTextEquals("phase"u8) ? 5 : reader.ValueTextEquals("width"u8) ? 9 : -1,
                6 => reader.ValueTextEquals("typeId"u8) ? 8 : reader.ValueTextEquals("signed"u8) ? 10 : -1,
                7 => reader.ValueTextEquals("ordinal"u8) ? 0 : reader.ValueTextEquals("clockId"u8) ? 3 : -1,
                8 => reader.ValueTextEquals("signalId"u8) ? 7 : -1,
                10 => reader.ValueTextEquals("instanceId"u8) ? 6 : -1,
                11 => reader.ValueTextEquals("valueDomain"u8) ? 11 : -1,
                13 => reader.ValueTextEquals("clockDomainId"u8) ? 2 : -1,
                _ => -1
            };
        string name = reader.GetString()!;
        return name switch { "ordinal" => 0, "time" => 1, "clockDomainId" => 2, "clockId" => 3, "delta" => 4,
            "phase" => 5, "instanceId" => 6, "signalId" => 7, "typeId" => 8, "width" => 9, "signed" => 10, "valueDomain" => 11, "bits" => 12, _ => -1 };
    }
    public static ServiceTraceRow ParseRow(ReadOnlySpan<byte> utf8, ServiceTraceHeader header)
    {
        if (header.IsWide) return ParseFrame(utf8, header);
        if (utf8.Length > 4096) throw new ServiceContractException("PayloadLimit", "Recording row exceeds 4096 bytes.", TraceOperationResult.ResourceLimit);
        try
        {
            var reader = new Utf8JsonReader(utf8, new JsonReaderOptions { MaxDepth = 2 });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw Invalid("Recording row must be one closed object.");
            int mask = 0, delta = 0, width = 0; ulong ordinal = 0; UInt128 time = 0; bool signed = false; string? phase = null;
            ReadOnlySpan<byte> domain = default, clock = default, instance = default, signal = default, type = default, valueDomain = default, bits = default;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName) throw Invalid("Recording field name required.");
                int field = Field(ref reader);
                if (field < 0) throw Invalid("Unknown recording row field.");
                if ((mask & (1 << field)) != 0) throw Invalid("Duplicate recording row field.", "DuplicateField");
                mask |= 1 << field;
                if (!reader.Read()) throw Invalid("Truncated recording row.");
                switch (field)
                {
                    case 0: ordinal = (ulong)Unsigned(ref reader, false); break;
                    case 1: time = Unsigned(ref reader, true); break;
                    case 2: domain = String(reader); break;
                    case 3: clock = String(reader); break;
                    case 4: delta = Integer(ref reader); break;
                    case 5:
                        var phaseText = String(reader);
                        for (int i = 0; i < PhaseBytes.Length; i++) if (phaseText.SequenceEqual(PhaseBytes[i])) { phase = ServiceWire.Phases[i]; break; }
                        if (phase is null) throw Invalid("Unknown recording phase.");
                        break;
                    case 6: instance = String(reader); break;
                    case 7: signal = String(reader); break;
                    case 8: type = String(reader); break;
                    case 9: width = Integer(ref reader); break;
                    case 10:
                        if (reader.TokenType is not (JsonTokenType.True or JsonTokenType.False)) throw Invalid("Boolean signedness required.");
                        signed = reader.TokenType == JsonTokenType.True; break;
                    case 11: valueDomain = String(reader); break;
                    case 12: bits = String(reader); break;
                }
            }
            if (mask != 8191 || reader.TokenType != JsonTokenType.EndObject || reader.Read()) throw Invalid("Complete closed row required.");
            int signalIndex = -1;
            for (int i = 0; i < header.Encodings.Length; i++) if (signal.SequenceEqual(header.Encodings[i].SignalId)) { signalIndex = i; break; }
            if (signalIndex < 0) throw Invalid("Unknown recording signal identity.");
            var encoding = header.Encodings[signalIndex]; var declaration = header.Signals[signalIndex];
            if (!domain.SequenceEqual(encoding.DomainId) || !clock.SequenceEqual(encoding.ClockId) || !instance.SequenceEqual(encoding.InstanceId) ||
                !type.SequenceEqual(encoding.TypeId) || !valueDomain.SequenceEqual(encoding.ValueDomain) || width != declaration.Width ||
                signed != declaration.Signed || bits.Length != width) throw Invalid("Recording value/instance/clock/type differs from declared signal.");
            foreach (byte bit in bits)
                if (bit is not ((byte)'0' or (byte)'1' or (byte)'X' or (byte)'Z') || declaration.ValueDomain == "Predicate" && bit is not ((byte)'0' or (byte)'1'))
                    throw Invalid("Recording value must preserve its exact 01XZ domain.");
            return new ServiceTraceRow(ordinal, time, delta, phase!, signalIndex, Encoding.UTF8.GetString(bits));
        }
        catch (ServiceContractException) { throw; }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException or FormatException or OverflowException or NullReferenceException)
        { throw Invalid("Malformed recording row."); }
    }
}
