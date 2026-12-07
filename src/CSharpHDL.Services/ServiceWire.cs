using System.Globalization;
using System.Text.Json;
using CSharpHDL.Protocol;
using CSharpHDL.Traces;

namespace CSharpHDL.Services;

/// <summary>Closed, bounded data contracts. No host, filesystem or execution capability is accepted here.</summary>
public static class ServiceWire
{
    public const string RequestSchema = "chdl.services.request.v1";
    public const string SampleSchema = "chdl.services.sample.v1";
    public const string ContextSchema = "chdl.services.context.v1";
    public const string EnumSchema = "chdl.services.enum.v1";
    public static IReadOnlyList<string> Operations { get; } = Array.AsReadOnly(new[]
    { "capabilities", "project.list", "project.resolve", "source.resolve", "trace.open", "trace.window",
      "trace.status", "trace.cancel", "trace.validate", "trace.exchange", "debug.open", "debug.select", "debug.inspect", "debug.close" });
    public static IReadOnlyList<string> Phases { get; } = Array.AsReadOnly(new[]
    { "Before", "Stimulus", "IntakeSettle", "PreCommit", "Evaluate", "Commit", "Propagate", "Settled", "StartupSettled" });
    private static readonly JsonSerializerOptions Serialization = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly JsonElement Bundle = ReadBundle();

    private static JsonElement ReadBundle()
    {
        using var stream = typeof(ServiceWire).Assembly.GetManifestResourceStream("CSharpHDL.Services.Schemas.contracts.v1.json")
            ?? throw new InvalidOperationException("Compiled service schemas missing.");
        if (stream.Length > 262144) throw new InvalidOperationException("Compiled service schema exceeds its bound.");
        using var bytes = new MemoryStream(); stream.CopyTo(bytes);
        var schema = CanonicalJson.Parse(bytes.ToArray(), 262144); ClosedJsonSchema.EnsureSupported(schema); return schema;
    }

    public static JsonElement DescribeSchemas() => Bundle.Clone();
    public static ServiceContractException Error(string code, string message,
        TraceOperationResult outcome = TraceOperationResult.InvalidRequest) => new(code, message, outcome);
    public static void Require(bool condition, string code, string message,
        TraceOperationResult outcome = TraceOperationResult.InvalidRequest)
    { if (!condition) throw Error(code, message, outcome); }

    private static T Guard<T>(Func<T> action)
    {
        try { return action(); }
        catch (ServiceContractException) { throw; }
        catch (ProtocolContractException e)
        { throw Error(e.Code, e.Message, e.Code == "PayloadLimit" ? TraceOperationResult.ResourceLimit : TraceOperationResult.InvalidRequest); }
        catch (TraceContractException e) { throw Error(e.Code, e.Message, e.Outcome); }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException or FormatException or OverflowException or KeyNotFoundException or NullReferenceException)
        { throw Error("Schema", "Malformed typed service data."); }
    }

    private static JsonElement Document(string json, string version, string definition, int maxBytes = 65536)
    {
        var value = CanonicalJson.Parse(json, maxBytes);
        Require(value.ValueKind == JsonValueKind.Object && value.TryGetProperty("schema", out var s) &&
            s.ValueKind == JsonValueKind.String && s.GetString() == version,
            "UnsupportedVersion", "The exact service schema/version is required.", TraceOperationResult.Unsupported);
        Require(ClosedJsonSchema.Matches(value, Bundle.GetProperty("$defs").GetProperty(definition), Bundle),
            "Schema", "Closed bounded service data required.");
        return value;
    }

    private static string Text(JsonElement v, string name) => v.GetProperty(name).GetString()!;
    private static string? NullableText(JsonElement v, string name)
        => v.GetProperty(name).ValueKind == JsonValueKind.Null ? null : Text(v, name);
    private static string Encode(object data) => CanonicalJson.Canonical(CanonicalJson.Parse(JsonSerializer.Serialize(data, Serialization), 262144));
    private static void Id(string value)
    {
        Require(!string.IsNullOrEmpty(value) && value.Length <= 192 && !value.Any(char.IsControl) &&
            !value.Any(char.IsWhiteSpace) && !value.Contains('\\') && !value.Contains(':') &&
            !value.StartsWith('/') && !value.Split('/').Any(s => s is "." or ".." or ""),
            "LogicalIdentity", "A bounded logical identity, not an arbitrary path or URI, is required.");
    }
    internal static void RequireLogicalId(string value) => Id(value);
    private static void Unsigned(string text, bool wide = false)
    {
        Require(text.Length > 0 && (text == "0" || text[0] != '0') && text.All(c => c is >= '0' and <= '9'),
            "UnsignedEncoding", "Canonical unsigned decimal string required.");
        Require(wide ? UInt128.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out _) :
            ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out _),
            "UnsignedRange", "Unsigned decimal value exceeds its admitted range.");
    }
    private static void Identifiers(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
            foreach (var p in value.EnumerateObject())
            {
                if (p.Name.EndsWith("Id", StringComparison.Ordinal) && p.Value.ValueKind == JsonValueKind.String) Id(p.Value.GetString()!);
                Identifiers(p.Value);
            }
        else if (value.ValueKind == JsonValueKind.Array) foreach (var item in value.EnumerateArray()) Identifiers(item);
    }
    private static TraceSourceSpan Source(JsonElement value)
        => new(Text(value, "path"), Text(value, "hash"), value.GetProperty("sourceUtf16Length").GetInt32(),
            value.GetProperty("start").GetInt32(), value.GetProperty("length").GetInt32());

    public static ServiceRequest ParseRequest(string json) => Guard(() =>
    {
        var v = Document(json, RequestSchema, "request"); Identifiers(v);
        string operation = Text(v, "operation");
        Require(Operations.Contains(operation, StringComparer.Ordinal), "UnsupportedOperation", "Unknown service operation.", TraceOperationResult.Unsupported);
        var p = v.GetProperty("parameters");
        Require(ClosedJsonSchema.Matches(p, Bundle.GetProperty("$defs").GetProperty("parameters").GetProperty("properties").GetProperty(operation), Bundle),
            "Parameters", "Closed operation-specific parameters required.");
        foreach (var field in p.EnumerateObject())
        {
            if (field.Value.ValueKind == JsonValueKind.String && (field.Name is "from" or "to" or "originTime")) _ = TraceTime.Parse(field.Value.GetString()!);
            if (field.Name is "ordinal" or "sourceGeneration") Unsigned(field.Value.GetString()!, field.Name == "ordinal");
            if (field.Name == "signalIds") foreach (var id in field.Value.EnumerateArray()) Id(id.GetString()!);
        }
        if (p.TryGetProperty("from", out var from) && p.TryGetProperty("to", out var to))
            Require(TraceTime.Parse(from.GetString()!).CompareTo(TraceTime.Parse(to.GetString()!)) <= 0,
                "WindowOrder", "Inclusive window start must not follow its end.");
        return new ServiceRequest(Text(v, "requestId"), operation, Text(v, "resourceId"), NullableText(v, "expectedContextId"), p.Clone());
    });

    public static string RequestJson(ServiceRequest request) => Guard(() =>
    {
        string json = Encode(new { schema = RequestSchema, request.RequestId, request.Operation, request.ResourceId,
            request.ExpectedContextId, request.Parameters }); _ = ParseRequest(json); return json;
    });

    public static ServiceSample ParseSample(string json) => Guard(() =>
    {
        var v = Document(json, SampleSchema, "sample", 262144); Identifiers(v); Unsigned(Text(v, "ordinal"), true);
        var bits = v.GetProperty("value");
        return new ServiceSample(Text(v, "ordinal"), TraceTime.Parse(Text(v, "time")), Text(v, "clockDomainId"),
            Text(v, "clockId"), v.GetProperty("delta").GetInt32(), Text(v, "phase"), Text(v, "instanceId"),
            Text(v, "signalId"), Text(v, "typeId"), new TraceValue(bits.GetProperty("width").GetInt32(),
                bits.GetProperty("signed").GetBoolean(), Text(bits, "valueDomain"), Text(bits, "bits")), Source(v.GetProperty("source")));
    });
    public static string SampleJson(ServiceSample sample) => Guard(() =>
    {
        string json = Encode(new { schema = SampleSchema, sample.Ordinal, time = sample.Time.ToString(), sample.ClockDomainId,
            sample.ClockId, sample.Delta, sample.Phase, sample.InstanceId, sample.SignalId, sample.TypeId,
            value = new { sample.Value.Width, sample.Value.Signed, valueDomain = sample.Value.Domain, sample.Value.Bits }, sample.Source });
        _ = ParseSample(json); return json;
    });

    public static ServiceContext ParseContext(string json) => Guard(() =>
    {
        var v = Document(json, ContextSchema, "context", 262144); Identifiers(v); var i = v.GetProperty("identity");
        Unsigned(Text(i, "sourceGeneration"));
        var capabilities = v.GetProperty("capabilities").EnumerateArray().Select(x => x.GetString()!).ToArray();
        Require(capabilities.All(c => Operations.Contains(c, StringComparer.Ordinal)), "Capability", "Only known profile operations are admitted.");
        var l = v.GetProperty("limits");
        return new ServiceContext(Text(v, "profileId"), new ServiceIdentity(Text(i, "projectId"), Text(i, "resourceId"),
            Text(i, "configurationHash"), Text(i, "modelId"), Text(i, "contentHash"), Text(i, "sourceCatalogHash"),
            Text(i, "sourceHash"), Text(i, "sourceGeneration"), NullableText(i, "runId"), NullableText(i, "attemptId"),
            NullableText(i, "traceHash"), NullableText(i, "mapHash"), Text(i, "geometryHash")), Text(v, "sourceMode"),
            Array.AsReadOnly(capabilities), new ServiceLimits(l.GetProperty("maxRequestBytes").GetInt32(), l.GetProperty("maxResponseBytes").GetInt32(),
                l.GetProperty("maxRecords").GetInt32(), l.GetProperty("maxSignals").GetInt32(), l.GetProperty("maxCursorBytes").GetInt32(),
                l.GetProperty("maxReadBytes").GetInt32(), l.GetProperty("maxCacheBytes").GetInt32()));
    });
    public static string ContextJson(ServiceContext context) => Guard(() =>
    {
        string json = Encode(new { schema = ContextSchema, context.ProfileId, context.Identity, context.SourceMode, context.Capabilities, context.Limits });
        _ = ParseContext(json); return json;
    });
    public static string ContextId(ServiceContext context) => CanonicalJson.Hash(CanonicalJson.Parse(ContextJson(context), 262144));

    public static ServiceEnumType ParseEnum(string json) => Guard(() =>
    {
        var v = Document(json, EnumSchema, "enum", 262144); Identifiers(v); var declaration = Source(v.GetProperty("declaration"));
        var members = v.GetProperty("members").EnumerateArray().Select(m => new ServiceEnumMember(Text(m, "name"), Text(m, "encoding"), Source(m.GetProperty("source")))).ToArray();
        int width = v.GetProperty("width").GetInt32(); bool signed = v.GetProperty("signed").GetBoolean();
        Require(members.Select(m => m.Name).Distinct(StringComparer.Ordinal).Count() == members.Length &&
            members.Select(m => m.Encoding).Distinct(StringComparer.Ordinal).Count() == members.Length,
            "EnumBinding", "Enum names and encodings must be unique.");
        foreach (var member in members)
        {
            Id(member.Name);
            _ = new TraceValue(width, signed, "Bits4", member.Encoding);
            Require(member.Encoding.All(c => c is '0' or '1') && member.Source.Path == declaration.Path &&
                member.Source.Hash == declaration.Hash && member.Source.SourceUtf16Length == declaration.SourceUtf16Length,
                "EnumSource", "Enum members must match their declaration source identity.");
        }
        return new ServiceEnumType(Text(v, "typeId"), width, signed, declaration, Array.AsReadOnly(members));
    });
    public static string EnumJson(ServiceEnumType type) => Guard(() =>
    {
        string json = Encode(new { schema = EnumSchema, type.TypeId, type.Width, type.Signed, type.Declaration, type.Members });
        _ = ParseEnum(json); return json;
    });
    public static string? BindEnum(ServiceEnumType type, ServiceSample sample) => Guard(() =>
    {
        type = ParseEnum(EnumJson(type));
        Require(type.TypeId == sample.TypeId && type.Width == sample.Value.Width && type.Signed == sample.Value.Signed &&
            sample.Value.Domain == "Bits4", "EnumBinding", "Enum layout/type does not match the selected signal.");
        return type.Members.SingleOrDefault(m => m.Encoding == sample.Value.Bits)?.Name;
    });
}
