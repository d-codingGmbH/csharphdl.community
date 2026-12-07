using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CSharpHDL.Model;
using CSharpHDL.Protocol;

namespace CSharpHDL.Verilog;

/// <summary>Closed local data contracts. No source loading, native execution, filesystem or EDA operation.</summary>
public static class VerilogWire
{
    public const string Profile = "m08-verilog-2001-v1";
    private static readonly string[] Kinds = ["request", "diagnostic", "manifest", "map", "receipt", "comparison", "validation", "capability"];
    private static readonly JsonElement Bundle = ReadResource("CSharpHDL.Verilog.Contracts.v1.json");
    private static readonly Lazy<JsonElement> AsyncResetBundle = new(() => CreateSpecializedBundle(false));
    private static readonly Lazy<JsonElement> FixedPointBundle = new(() => CreateSpecializedBundle(true));
    internal const string AsyncResetProfile = "async-register-reset-verilog-v1";
    internal const string AsyncResetClockStrategy = "binary-controls-and-atomic-assertion-v1";
    private static readonly string[] AsyncResetKinds = ["request", "map", "manifest"];
    internal static string AsyncResetSchema(string kind) => "chdl.verilog.async-reset." + kind + ".v1";

    internal const string FixedPointProfile = "fixed-point-verilog-v1";
    internal static string SpecializedSchema(string kind, bool fixedPoint) =>
        fixedPoint ? "chdl.verilog.fixed-point." + kind + ".v1" : AsyncResetSchema(kind);

    private static JsonElement CreateSpecializedBundle(bool fixedPoint)
    {
        var root = JsonNode.Parse(Bundle.GetRawText())!.AsObject();
        var definitions = root["$defs"]!;
        var model = definitions["model"]!["properties"]!;
        var profile = fixedPoint ? IrProfile.FixedPoint : IrProfile.AsyncRegisterReset;
        model["nativeSchema"]!["const"] = profile.Schema;
        model["irProfile"]!["const"] = profile.Id;
        model["semantics"]!["const"] = profile.Semantics;
        model["nativeDigest"]!["const"] = profile.ContractHash;
        var configuration = definitions["configuration"]!["properties"]!;
        configuration["profile"]!["const"] = fixedPoint ? FixedPointProfile : AsyncResetProfile;
        if (!fixedPoint) configuration["clockStrategy"]!["const"] = AsyncResetClockStrategy;
        foreach (var kind in AsyncResetKinds)
            definitions[kind]!["properties"]!["schema"]!["const"] = SpecializedSchema(kind, fixedPoint);
        var bundle = CanonicalJson.Parse(root.ToJsonString(), 262144);
        ClosedJsonSchema.EnsureSupported(bundle);
        return bundle;
    }
    private static readonly JsonElement Policy = ReadResource("CSharpHDL.Verilog.Limits.v1.json").GetProperty("limits").Clone();
    private static readonly IReadOnlyList<string> Names = Array.AsReadOnly(Kinds.Select(k => "chdl.verilog." + k + ".v1").ToArray());
    private static readonly JsonSerializerOptions Serialization = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    public static string ImplementationHash { get; } = typeof(VerilogWire).Assembly.GetCustomAttributesData().Single(a =>
        a.AttributeType == typeof(AssemblyMetadataAttribute) && a.ConstructorArguments[0].Value as string == "CSharpHDL.Verilog.InputFingerprint.v1")
        .ConstructorArguments[1].Value!.ToString()!.ToLowerInvariant();
    public static IReadOnlyList<string> SchemaNames => Names;
    public static JsonElement Limits => Policy;
    public static JsonElement Describe() => Bundle;

    static VerilogWire() => ClosedJsonSchema.EnsureSupported(Bundle);

    private static JsonElement ReadResource(string name)
    {
        using var stream = typeof(VerilogWire).Assembly.GetManifestResourceStream(name) ?? throw Error("MetadataMissing", "Compiled export metadata missing.");
        if (stream.Length > 262144) throw Error("ResourceLimit", "Compiled metadata exceeds its budget.", VerilogStatus.ResourceLimit);
        using var buffer = new MemoryStream(); stream.CopyTo(buffer);
        return CanonicalJson.Parse(buffer.ToArray(), 262144);
    }

    public static VerilogDocument Parse(string json, CancellationToken cancellationToken = default)
    {
        try { CheckCancellation(cancellationToken); return Validate(CanonicalJson.Parse(json), cancellationToken); }
        catch (ProtocolContractException e) { throw ProtocolError(e); }
    }
    public static VerilogDocument Parse(ReadOnlyMemory<byte> json, CancellationToken cancellationToken = default)
    {
        try { CheckCancellation(cancellationToken); return Validate(CanonicalJson.Parse(json), cancellationToken); }
        catch (ProtocolContractException e) { throw ProtocolError(e); }
    }
    public static VerilogDocument Parse(JsonElement value, CancellationToken cancellationToken = default)
    {
        if (value.ValueKind == JsonValueKind.Undefined) throw Error("MalformedJson", "Undefined export data.");
        return Parse(value.GetRawText(), cancellationToken);
    }
    public static VerilogDocument Create(object data, bool seal = true)
    {
        var value = CanonicalJson.Parse(JsonSerializer.Serialize(data, Serialization));
        return Parse(seal ? CanonicalJson.Seal(value) : value);
    }

    public static VerilogDocument CreateAsyncRegisterResetRequest(HardwareModel model, string buildInputFingerprint,
        CancellationToken cancellationToken = default) => CreateSpecializedRequest(model, buildInputFingerprint, false, cancellationToken);

    public static VerilogDocument CreateFixedPointRequest(HardwareModel model, string buildInputFingerprint,
        CancellationToken cancellationToken = default) => CreateSpecializedRequest(model, buildInputFingerprint, true, cancellationToken);

    private static VerilogDocument CreateSpecializedRequest(HardwareModel model, string buildInputFingerprint,
        bool fixedPoint, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(model);
        var profile = model.Profile;
        if (fixedPoint ? !IrProfile.IsFixedPoint(profile) : !IrProfile.IsAsyncRegisterReset(profile))
            throw Error("NativeProfile", "The exact selected native profile is required.", VerilogStatus.UnsupportedModel);
        var sources = JsonSerializer.SerializeToElement(model.Sources.OrderBy(s => s.Path, StringComparer.Ordinal)
            .Select(s => new { path = s.Path, hash = s.Hash, utf16Length = s.Utf16Length }));
        return CreateSpecialized(new
        {
            schema = SpecializedSchema("request", fixedPoint), operation = "export", resourceId = "repository",
            model = new
            {
                nativeSchema = profile.Schema, irProfile = profile.Id, semantics = profile.Semantics, nativeDigest = profile.ContractHash,
                modelId = model.Id, contentHash = IrIdentity.Hash(CanonicalIr.Serialize(model, cancellationToken)),
                sourceCatalogHash = CanonicalJson.Hash(sources), buildInputFingerprint
            },
            exporterImplementationHash = ImplementationHash,
            configuration = new
            {
                profile = fixedPoint ? FixedPointProfile : AsyncResetProfile, dialect = "IEEE1364-2001", clockStrategy = fixedPoint ? "exact-history-case-equality-v1" : AsyncResetClockStrategy,
                layout = "ReadableFlattened", sourceComments = true, initialization = "SourceOrUnknown",
                limits = Limits
            },
            parameters = new { }, artifactId = (string?)null, toolProfileHash = (string?)null, comparison = (object?)null
        }, seal: false, fixedPoint, cancellationToken);
    }

    public static VerilogDocument ParseAsyncRegisterReset(string json, CancellationToken cancellationToken = default)
    {
        try { CheckCancellation(cancellationToken); return Validate(CanonicalJson.Parse(json), cancellationToken, asyncReset: true); }
        catch (ProtocolContractException e) { throw ProtocolError(e); }
    }

    public static VerilogDocument ParseFixedPoint(string json, CancellationToken cancellationToken = default)
    {
        try { CheckCancellation(cancellationToken); return Validate(CanonicalJson.Parse(json), cancellationToken, fixedPoint: true); }
        catch (ProtocolContractException e) { throw ProtocolError(e); }
    }

    internal static VerilogDocument CreateSpecialized(object data, bool seal, bool fixedPoint, CancellationToken token = default)
    {
        var value = CanonicalJson.Parse(JsonSerializer.Serialize(data, Serialization));
        return Validate(seal ? CanonicalJson.Seal(value) : value, token, asyncReset: !fixedPoint, fixedPoint: fixedPoint);
    }

    private static VerilogDocument Validate(JsonElement value, CancellationToken token, bool asyncReset = false, bool fixedPoint = false)
    {
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("schema", out var schema) || schema.ValueKind != JsonValueKind.String)
            throw Error("Schema", "Known export schema required.");
        bool specialized = asyncReset || fixedPoint;
        var kinds = specialized ? AsyncResetKinds : Kinds;
        int index = Array.IndexOf(kinds.Select(k => specialized ? SpecializedSchema(k, fixedPoint) : "chdl.verilog." + k + ".v1").ToArray(), schema.GetString());
        if (index < 0) throw Error("SchemaVersion", "Unsupported export schema/version.");
        string kind = kinds[index];
        int cap = kind switch { "map" => 1048576, "comparison" => 131072, "receipt" or "diagnostic" or "validation" => 32768, _ => 65536 };
        if (Encoding.UTF8.GetByteCount(value.GetRawText()) > cap || Encoding.UTF8.GetByteCount(CanonicalJson.Canonical(value)) > cap)
            throw Error("PayloadLimit", "Input or canonical export record exceeds its byte budget.", VerilogStatus.ResourceLimit);
        var bundle = fixedPoint ? FixedPointBundle.Value : asyncReset ? AsyncResetBundle.Value : Bundle;
        if (!ClosedJsonSchema.Matches(value, bundle.GetProperty("$defs").GetProperty(kind), bundle))
            throw Error("Schema", "Payload violates its closed bounded export schema.");
        if (specialized && kind == "request" && Text(value, "operation") != "export")
            throw Error("RequestState", "The selected exporter supports source export requests.");
        if (kind != "request") CanonicalJson.VerifyIntegrity(value);
        Walk(value, token);
        switch (kind)
        {
            case "request": Request(value); break;
            case "manifest": Manifest(value); break;
            case "map": Map(value); break;
            case "receipt": Receipt(value); break;
            case "comparison": Comparison(value); break;
            case "validation":
                bool valid = Text(value, "status") == "Validated";
                if (valid && (!Bool(value, "strictDialectChecked") || !Bool(value, "compilerExecuted")) || valid == Present(value, "diagnostic"))
                    throw Error("ValidationState", "Validation status, compiler/dialect evidence and diagnostic contradict.");
                break;
            case "capability":
                if (!value.GetProperty("supportedSchemas").EnumerateArray().Select(x => x.GetString()!).SequenceEqual(Names) ||
                    CanonicalJson.Canonical(value.GetProperty("limits")) != CanonicalJson.Canonical(Policy) || Text(value, "exporterImplementationHash") != ImplementationHash ||
                    Bool(value, "comparisonAvailable") && (!Bool(value, "exportAvailable") || !Bool(value, "dialectValidationAvailable") || Text(value, "simulatorPrerequisite") != "Qualified"))
                    throw Error("Capability", "Capability schemas, compiled identity, limits or prerequisites contradict.");
                break;
        }
        CheckCancellation(token);
        return new(schema.GetString()!, value);
    }

    private static void Walk(JsonElement value, CancellationToken token)
    {
        CheckCancellation(token);
        if (value.ValueKind == JsonValueKind.Array) { foreach (var item in value.EnumerateArray()) Walk(item, token); return; }
        if (value.ValueKind != JsonValueKind.Object) return;
        foreach (var field in value.EnumerateObject())
        {
            if (field.Name == "parameters") continue;
            if (field.Value.ValueKind == JsonValueKind.String)
            {
                if (field.Name is "path" or "file") CheckPath(field.Value.GetString()!);
                if (field.Name == "time") _ = VerilogTime.Parse(field.Value.GetString()!);
                if (field.Name == "seed" && !ulong.TryParse(field.Value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out _))
                    throw Error("Seed", "Exact UInt64 seed required.");
            }
            Walk(field.Value, token);
        }
        if (value.TryGetProperty("width", out var width) && value.TryGetProperty("domain", out var domain))
        {
            if (domain.GetString() != "Bits4" && (width.GetInt32() != 1 || Bool(value, "signed"))) throw Error("ValueType", "Scalar/predicate type differs.");
            if (value.TryGetProperty("bits", out _)) _ = VerilogValue.FromJson(value);
        }
        if (value.TryGetProperty("sourceUtf16Length", out var length))
        {
            int start = Number(value, "start"), count = Number(value, "length");
            if (start > length.GetInt32() || count > length.GetInt32() - start) throw Error("SourceSpan", "Original UTF-16 span exceeds its exact catalog length.");
        }
        if (value.TryGetProperty("fileByteLength", out var bytes))
        {
            int start = Number(value, "startByte"), count = Number(value, "lengthBytes");
            if (start > bytes.GetInt32() || count > bytes.GetInt32() - start || Number(value, "line") > bytes.GetInt32() + 1 || Number(value, "column") > bytes.GetInt32() + 1)
                throw Error("GeneratedSpan", "Generated byte range/coordinate exceeds its file.");
        }
        if (value.TryGetProperty("original", out var original))
        {
            ReferenceKind(original.GetProperty("result"), "nativeResult"); ReferenceKind(original.GetProperty("inputs"), "nativeInputs");
        }
    }

    private static void Request(JsonElement value)
    {
        string op = Text(value, "operation");
        if ((op == "export") == Present(value, "artifactId") || (op == "compare") != Present(value, "comparison") ||
            (op is "validate" or "compare") != Present(value, "toolProfileHash") ||
            op == "compare" && Text(value, "toolProfileHash") != Text(value.GetProperty("comparison"), "toolProfileHash"))
            throw Error("RequestState", "Operation, artifact reference and comparison context contradict.");
        if (Text(value, "exporterImplementationHash") != ImplementationHash)
            throw Error("ForeignContext", "Request targets a different compiled export implementation.", VerilogStatus.ForeignContext);
        var limits = value.GetProperty("configuration").GetProperty("limits");
        if (Number(limits, "maxInputEvents") < Number(limits, "maxInputBatches") || Number(limits, "maxOperationMilliseconds") < Number(limits, "maxCompileMilliseconds") ||
            Number(limits, "maxOperationMilliseconds") < Number(limits, "maxSimulationMilliseconds") || Number(limits, "maxStoreBytes") < Number(limits, "maxGeneratedBytes"))
            throw Error("Limits", "Composed request budgets contradict.");
        if (op == "compare" && (Number(value.GetProperty("comparison"), "requiredSamples") > Number(limits, "maxObservationRecords") ||
            Number(value.GetProperty("comparison"), "requiredSamples") > Number(limits, "maxChecks")))
            throw Error("Limits", "Fixed comparison goal exceeds the requested finite budget.", VerilogStatus.ResourceLimit);
    }

    private static void Catalog(JsonElement document)
    {
        var sources = document.GetProperty("sources"); Unique(sources, "path");
        if (!sources.EnumerateArray().Select(s => Text(s, "path")).SequenceEqual(sources.EnumerateArray().Select(s => Text(s, "path")).Order(StringComparer.Ordinal)))
            throw Error("CatalogOrder", "Source catalog must use ordinal path order.");
        if (CanonicalJson.Hash(sources) != document.GetProperty("identity").GetProperty("model").GetProperty("sourceCatalogHash").GetString())
            throw Error("SourceIdentity", "Source catalog differs from exact model context.");
        var files = document.GetProperty("files"); Unique(files, "path");
        if (!files.EnumerateArray().Select(f => Text(f, "path")).SequenceEqual(files.EnumerateArray().Select(f => Text(f, "path")).Order(StringComparer.Ordinal)))
            throw Error("FileOrder", "Generated catalog must use ordinal path order.");
        if (files.EnumerateArray().Select(f => Text(f, "path")).Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.GetArrayLength() ||
            files.EnumerateArray().Any(f => !Text(f, "path").EndsWith(".v", StringComparison.Ordinal)) || files.EnumerateArray().Sum(f => (long)Number(f, "byteLength")) > 1048576)
            throw Error("FileSet", "Generated files collide, lack .v identity or exceed the aggregate byte cap.");
    }
    private static void Manifest(JsonElement value)
    {
        Catalog(value); ReferenceKind(value.GetProperty("map"), "map");
        var identity = value.GetProperty("identity");
        if (CanonicalJson.Hash(value.GetProperty("configuration")) != Text(identity, "configurationHash") || CanonicalJson.Hash(value.GetProperty("parameters")) != Text(identity, "parametersHash") ||
            ComputeArtifactSetHash(value) != Text(value, "artifactSetHash")) throw Error("ArtifactIdentity", "Manifest configuration, parameters or closure identity differs.");
    }
    public static string ComputeArtifactSetHash(JsonElement manifest)
        => CanonicalJson.Hash(CanonicalJson.Parse(JsonSerializer.Serialize(new { identity = manifest.GetProperty("identity"), sources = manifest.GetProperty("sources"), files = manifest.GetProperty("files"), map = manifest.GetProperty("map") })));

    private static void Map(JsonElement value)
    {
        Catalog(value);
        var sources = value.GetProperty("sources").EnumerateArray().ToDictionary(s => Text(s, "path"), StringComparer.Ordinal);
        var files = value.GetProperty("files").EnumerateArray().ToDictionary(s => Text(s, "path"), StringComparer.Ordinal);
        var instances = value.GetProperty("instances"); Unique(instances, "instanceId"); Unique(instances, "path");
        var ids = instances.EnumerateArray().Select(i => Text(i, "instanceId")).ToHashSet(StringComparer.Ordinal);
        void Source(JsonElement source)
        {
            if (!sources.TryGetValue(Text(source, "path"), out var entry) || Text(entry, "hash") != Text(source, "hash") || Number(entry, "utf16Length") != Number(source, "sourceUtf16Length"))
                throw Error("SourceSpan", "Map span differs from original current-source catalog.");
        }
        foreach (var instance in instances.EnumerateArray()) Source(instance.GetProperty("source"));
        var mappings = value.GetProperty("mappings");
        // One element may map several generated ranges; an identical range must not be repeated.
        if (mappings.EnumerateArray().Select(m => Text(m, "elementId") + ":" + CanonicalJson.Canonical(m.GetProperty("generated"))).Distinct(StringComparer.Ordinal).Count() != mappings.GetArrayLength())
            throw Error("MapDuplicate", "Repeated generated element/range mapping.");
        foreach (var mapping in mappings.EnumerateArray())
        {
            Source(mapping.GetProperty("source"));
            var generated = mapping.GetProperty("generated");
            if (!ids.Contains(Text(mapping, "instanceId")) || !files.TryGetValue(Text(generated, "file"), out var file) || Text(file, "sha256") != Text(generated, "hash") || Number(file, "byteLength") != Number(generated, "fileByteLength"))
                throw Error("MapIdentity", "Generated file or original instance binding differs.");
            bool storage = Text(mapping, "kind") == "Storage", typed = Text(mapping, "kind") is "Storage" or "Expression" or "Local";
            if (typed != Present(mapping, "type") || storage != Present(mapping, "canonicalCellId") || storage && Text(mapping.GetProperty("type"), "domain") == "Predicate")
                throw Error("MapType", "Storage type/alias metadata contradicts native storage.");
        }
    }

    private static void Receipt(JsonElement value)
    {
        ReferenceKind(value.GetProperty("manifest"), "manifest");
        if (!DateTimeOffset.TryParseExact(Text(value, "publishedUtc"), "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var published) ||
            !DateTimeOffset.TryParseExact(Text(value, "expiresUtc"), "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var expires) ||
            published.Offset != TimeSpan.Zero || expires.Offset != TimeSpan.Zero || expires <= published || expires - published > TimeSpan.FromHours(24))
            throw Error("Retention", "Canonical UTC publication and positive bounded lifetime required.");
    }

    private static void Comparison(JsonElement value)
    {
        int required = Number(value, "requiredSamples"), compared = Number(value, "comparedSamples"), mismatches = Number(value, "mismatchCount");
        var records = value.GetProperty("records"); Unique(records, "checkId");
        if (required != Number(value.GetProperty("context"), "requiredSamples") || compared > required || mismatches > compared)
            throw Error("ComparisonCount", "Fixed original sample counts contradict.");
        foreach (var record in records.EnumerateArray())
        {
            string state = Text(record, "state"); bool actual = Present(record, "actual");
            if (actual != (state != "Unevaluated")) throw Error("ComparisonRecord", "Sample evaluation state/actual value differs.");
            if (!actual) continue;
            var expected = VerilogValue.FromJson(record.GetProperty("expected")); var observed = VerilogValue.FromJson(record.GetProperty("actual"));
            if (!expected.Type.Equals(observed.Type) || (state == "Match") != (expected.Bits == observed.Bits))
                throw Error("ComparisonRecord", "Sample type/value and declared equality state contradict.");
        }
        int observedMismatches = records.EnumerateArray().Count(r => Text(r, "state") == "Mismatch");
        if (observedMismatches > mismatches || records.EnumerateArray().Count(r => Text(r, "state") != "Unevaluated") > compared)
            throw Error("ComparisonCount", "Record counts exceed declared actual comparisons.");
        string status = Text(value, "status");
        if (status is "Equivalent" or "NotEquivalent")
        {
            if (Text(value, "nativeOutcome") != "Completed" || !Bool(value, "nativeGoalSatisfied") || compared != required || records.GetArrayLength() == 0 ||
                records.EnumerateArray().Any(r => Text(r, "state") == "Unevaluated" || VerilogTime.Parse(Text(r, "time")).Femtoseconds > (UInt128)long.MaxValue) ||
                (status == "Equivalent") != (mismatches == 0) || status == "NotEquivalent" && observedMismatches == 0 || Present(value, "diagnostic") ||
                (!Bool(value, "contextClipped") && (records.GetArrayLength() != compared || observedMismatches != mismatches)))
                throw Error("ComparisonState", "Complete comparison lacks original success, exact profile times/counts or meaningful fixed witnesses.");
        }
        else if (!Present(value, "diagnostic")) throw Error("ComparisonState", "Non-success comparison requires its bounded reason.");
    }

    public static VerilogDocument Capabilities(bool exportAvailable = false, bool dialectValidationAvailable = false, bool comparisonAvailable = false,
        string simulatorPrerequisite = "NotInspected", string currentSourceAdmission = "NotAdmitted", bool inspectionAvailable = false)
        => Create(new { schema = "chdl.verilog.capability.v1", profile = Profile, exporterImplementationHash = ImplementationHash, supportedSchemas = Names,
            contractValidationAvailable = true, exportAvailable, dialectValidationAvailable, comparisonAvailable, inspectionAvailable, simulatorPrerequisite, currentSourceAdmission, limits = Policy });

    public static bool IsHash(string value) => value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    public static void CheckPath(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > 512 || path.Contains('\\') || path.Contains(':') || path.Any(char.IsControl) || path.Split('/').Any(p => p.Length == 0 || p is "." or ".."))
            throw Error("Path", "Normalized logical relative path required.");
    }
    private static void Unique(JsonElement rows, string field)
    {
        if (rows.EnumerateArray().Select(r => Text(r, field)).Distinct(StringComparer.Ordinal).Count() != rows.GetArrayLength()) throw Error("DuplicateIdentity", "Repeated " + field + ".");
    }
    private static void ReferenceKind(JsonElement value, string kind)
    {
        int cap = kind switch { "manifest" => 65536, "receipt" => 32768, _ => 1048576 };
        if (Text(value, "kind") != kind || Number(value, "byteLength") > cap || Text(value, "id") != Text(value, "sha256"))
            throw Error("ReferenceKind", "Referenced payload kind/size/content identity differs.");
    }
    internal static string Text(JsonElement value, string field) => value.GetProperty(field).GetString()!;
    private static int Number(JsonElement value, string field) => value.GetProperty(field).GetInt32();
    private static bool Bool(JsonElement value, string field) => value.GetProperty(field).GetBoolean();
    private static bool Present(JsonElement value, string field) => value.GetProperty(field).ValueKind != JsonValueKind.Null;
    internal static void CheckCancellation(CancellationToken token) { if (token.IsCancellationRequested) throw Error("Canceled", "Explicit export operation canceled.", VerilogStatus.Canceled); }
    private static VerilogContractException ProtocolError(ProtocolContractException error) => new(error.Code, error.Message,
        error.Code == "Integrity" ? VerilogStatus.IntegrityMismatch : error.Code == "PayloadLimit" ? VerilogStatus.ResourceLimit : VerilogStatus.InvalidRequest);
    private static VerilogContractException Error(string code, string message, VerilogStatus status = VerilogStatus.InvalidRequest) => new(code, message, status);
}
