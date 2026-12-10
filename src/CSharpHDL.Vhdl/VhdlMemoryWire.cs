using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CSharpHDL.Model;
using CSharpHDL.Protocol;

namespace CSharpHDL.Vhdl;

/// <summary>Additive closed expanded-M16 export data. Parsing never executes a model or qualifies a tool.</summary>
public static partial class VhdlMemoryWire
{
    public const string Profile = "m16-expanded-vhdl-v3";
    public static string ImplementationHash => VhdlWire.ImplementationHash;
    private static readonly string[] Names = ["chdl.vhdl.request.v3", "chdl.vhdl.map.v3", "chdl.vhdl.manifest.v3", "chdl.vhdl.report.v3", "chdl.vhdl.plan.v3"];
    public static IReadOnlyList<string> SchemaNames { get; } = Array.AsReadOnly(Names);
    private static readonly JsonSerializerOptions JsonOptions = new()
    { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping, Converters = { new JsonStringEnumConverter() } };

    private const int ExpandedMemoryMapBytes = 16 * 1024 * 1024;
    private const int ExpandedMemoryOutputBytes = 4 * 1024 * 1024;
    public static JsonElement Limits { get; } = LimitsData();
    private static JsonElement ExpandedLimits { get; } = LimitsData(expanded: true);
    private static JsonElement LimitsFor(HardwareModel model) => model.MemoryMetadata?.Limits.UsesExpandedGeometry == true ? ExpandedLimits : Limits;
    private static JsonElement LimitsData(bool expanded = false)
    {
        var fields = VhdlWire.Limits.EnumerateObject().ToDictionary(p => p.Name, p => (object)p.Value, StringComparer.Ordinal);
        fields["maxModelBytes"] = expanded ? ExpandedMemoryMapBytes : 2097152;
        fields["maxMapBytes"] = expanded ? ExpandedMemoryMapBytes : 2097152;
        fields["maxModelElements"] = expanded ? 65536 : 16384;
        if (expanded)
        {
            fields["maxGeneratedBytes"] = ExpandedMemoryOutputBytes;
            fields["maxLoweringWork"] = 16_777_216;
        }
        return JsonSerializer.SerializeToElement(fields, JsonOptions);
    }
    private static JsonElement Seal(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object || payload.TryGetProperty("recordIntegrity", out _)) throw Error("Integrity", "Unsealed object required.");
        var fields = payload.EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);
        fields.Add("recordIntegrity", JsonSerializer.SerializeToElement(new { algorithm = "sha256", payloadHash = CanonicalJson.Hash(payload) }));
        var sealedValue = JsonSerializer.SerializeToElement(fields, JsonOptions);
        _ = Size(sealedValue, Cap(Schema(payload)), default); return sealedValue;
    }

    public static VhdlDocument Request(HardwareModel model, bool sourceComments = true, JsonElement? limits = null)
    {
        var configuration = new { profile = Profile, dialect = "IEEE1076-2008", clockStrategy = "exact-event-last-value-v1",
            layout = "ReadableFlattened", sourceComments, initialization = "SourceOrUnknown", limits = limits ?? LimitsFor(model),
            domainProfile = "m09-native-01xz-v1", observationProfile = "m09-vhdl-observation-v1", libraryPolicy = "selected-fresh-work-v1" };
        return Create(new { schema = Names[0], operation = "export", resourceId = "m16-expanded", model = ModelIdentity(model),
            exporterImplementationHash = ImplementationHash, configuration, parameters = new { }, artifactId = (string?)null,
            toolProfileHash = (string?)null, comparison = (object?)null }, false);
    }

    public static JsonElement ModelIdentity(HardwareModel model, CancellationToken cancellationToken = default)
        => Boundary(() =>
        {
            Native(model, cancellationToken); var canonical = CanonicalIr.Serialize(model, cancellationToken);
            if (Encoding.UTF8.GetByteCount(canonical) > Number(LimitsFor(model), "maxModelBytes")) throw Error("ModelBytes", "Native canonical artifact exceeds the M16 backend cap.", VhdlStatus.ResourceLimit);
            SelectedModel(model, canonical, LimitsFor(model), cancellationToken);
            return JsonSerializer.SerializeToElement(new { modelId = model.Id, contentHash = IrIdentity.Hash(canonical),
                sourceCatalogHash = CanonicalJson.Hash(Sources(model)), nativeConfigurationHash = model.ConfigurationHash,
                schemaVersion = model.Profile.Schema, profile = model.Profile.Id, semantics = model.Profile.Semantics, nativeRules = model.Profile.NativeRules,
                contractHash = model.Profile.ContractHash, frontendVersion = "m16-frontend-v1", rootMetadataName = model.Metadata.Configuration.RootMetadataName,
                catalogVersions = new { metadata = StructuredModelMetadata.MetadataVersion, types = StructuredModelMetadata.TypesVersion,
                    aggregates = StructuredModelMetadata.AggregatesVersion, configuration = MemoryModelMetadata.ConfigurationVersion, origins = MemoryModelMetadata.OriginsVersion,
                    memories = MemoryModelMetadata.MemoriesVersion, fifoContracts = MemoryModelMetadata.FifoContractsVersion } }, JsonOptions);
        });
    public static JsonElement Identity(JsonElement request)
        => JsonSerializer.SerializeToElement(new { model = request.GetProperty("model"), exporterImplementationHash = ImplementationHash,
            configurationHash = CanonicalJson.Hash(request.GetProperty("configuration")), parametersHash = CanonicalJson.Hash(request.GetProperty("parameters")) }, JsonOptions);

    public static VhdlDocument Parse(string json, CancellationToken cancellationToken = default)
        => Boundary(() => { Check(cancellationToken); var value = CanonicalJson.Parse(json, ExpandedMemoryMapBytes); RawSize(value, Encoding.UTF8.GetByteCount(json)); return Validate(value, cancellationToken); });
    public static VhdlDocument Parse(ReadOnlyMemory<byte> json, CancellationToken cancellationToken = default)
        => Boundary(() => { Check(cancellationToken); var value = CanonicalJson.Parse(json, ExpandedMemoryMapBytes); RawSize(value, json.Length); return Validate(value, cancellationToken); });
    public static VhdlDocument Parse(JsonElement value, CancellationToken cancellationToken = default)
        => Boundary(() => { _ = Size(value, ExpandedMemoryMapBytes, cancellationToken); return Parse(value.GetRawText(), cancellationToken); });
    public static VhdlDocument Create(object data, bool seal = true)
        => Boundary(() => { var value = JsonSerializer.SerializeToElement(data, JsonOptions); _ = Size(value, Cap(Schema(value)), default);
            return Parse(seal ? Seal(value) : value); });

    private static VhdlDocument Validate(JsonElement value, CancellationToken token)
    {
        Check(token); string schema = Schema(value);
        if (!Names.Contains(schema, StringComparer.Ordinal)) throw Error("SchemaVersion", "Unsupported Vhdl consumer schema/version.");
        _ = Size(value, Cap(schema), token); var budget = new Work(token, Cap(schema)); Walk(value, budget);
        if (schema == Names[0]) { if (value.TryGetProperty("recordIntegrity", out _)) throw Error("Integrity", "Requests remain unsealed intent data."); RequestData(value); }
        else
        {
            Fields(value.GetProperty("recordIntegrity"), "algorithm payloadHash"); Equal(Text(value.GetProperty("recordIntegrity"), "algorithm"), "sha256"); Hash(value.GetProperty("recordIntegrity"), "payloadHash"); CanonicalJson.VerifyIntegrity(value);
            if (schema == Names[1]) Map(value, token); else if (schema == Names[2]) Manifest(value); else if (schema == Names[4]) Plan(value); else Report(value);
        }
        Check(token); return new(schema, value);
    }
    private static void RequestData(JsonElement value)
    {
        Fields(value, "schema operation resourceId model exporterImplementationHash configuration parameters artifactId toolProfileHash comparison");
        Equal(Text(value, "operation"), "export"); Equal(Text(value, "resourceId", 128), "m16-expanded"); Model(value.GetProperty("model"));
        Equal(Text(value, "exporterImplementationHash"), ImplementationHash, "ForeignContext"); Configuration(value.GetProperty("configuration")); EmptyParameters(value.GetProperty("parameters"));
        foreach (string name in new[] { "artifactId", "toolProfileHash", "comparison" }) if (value.GetProperty(name).ValueKind != JsonValueKind.Null) throw Error("Operation", "This expanded export boundary does not claim a comparison service.");
        if (Size(value, 65536, default) > Number(value.GetProperty("configuration").GetProperty("limits"), "maxRequestBytes")) throw Error("RequestBytes", "Request exceeds its reduced byte cap.", VhdlStatus.ResourceLimit);
    }
    private static void Model(JsonElement value)
    {
        Fields(value, "modelId contentHash sourceCatalogHash nativeConfigurationHash schemaVersion profile semantics nativeRules contractHash frontendVersion rootMetadataName catalogVersions");
        foreach (string field in new[] { "modelId", "contentHash", "sourceCatalogHash", "nativeConfigurationHash" }) Hash(value, field);
        if (Number(value, "schemaVersion") != 3) throw Error("NativeProfile", "Exact M16 native tuple required.", VhdlStatus.UnsupportedModel);
        Equal(Text(value, "profile"), IrProfile.M16.Id); Equal(Text(value, "semantics"), IrProfile.M16.Semantics); Equal(Text(value, "nativeRules"), IrProfile.M16.NativeRules);
        Equal(Text(value, "contractHash"), IrProfile.M16.ContractHash); Equal(Text(value, "frontendVersion"), "m16-frontend-v1"); Text(value, "rootMetadataName", 4096);
        var versions = value.GetProperty("catalogVersions"); Fields(versions, "metadata types aggregates configuration origins memories fifoContracts");
        Equal(Text(versions, "metadata"), StructuredModelMetadata.MetadataVersion); Equal(Text(versions, "types"), StructuredModelMetadata.TypesVersion); Equal(Text(versions, "aggregates"), StructuredModelMetadata.AggregatesVersion);
        Equal(Text(versions, "configuration"), MemoryModelMetadata.ConfigurationVersion); Equal(Text(versions, "origins"), MemoryModelMetadata.OriginsVersion);
        Equal(Text(versions, "memories"), MemoryModelMetadata.MemoriesVersion); Equal(Text(versions, "fifoContracts"), MemoryModelMetadata.FifoContractsVersion);
    }
    private static void Configuration(JsonElement value)
    {
        Fields(value, "profile dialect clockStrategy layout sourceComments initialization limits domainProfile observationProfile libraryPolicy"); Equal(Text(value, "profile"), Profile); Equal(Text(value, "dialect"), "IEEE1076-2008");
        Equal(Text(value, "clockStrategy"), "exact-event-last-value-v1"); Equal(Text(value, "layout"), "ReadableFlattened"); Bool(value, "sourceComments"); Equal(Text(value, "initialization"), "SourceOrUnknown");
        Equal(Text(value, "domainProfile"), "m09-native-01xz-v1"); Equal(Text(value, "observationProfile"), "m09-vhdl-observation-v1"); Equal(Text(value, "libraryPolicy"), "selected-fresh-work-v1");
        var limits = value.GetProperty("limits"); Fields(limits, string.Join(' ', Limits.EnumerateObject().Select(p => p.Name)));
        foreach (var cap in ExpandedLimits.EnumerateObject())
        {
            if (cap.Value.ValueKind == JsonValueKind.Number) Number(limits, cap.Name, 1, cap.Value.GetInt32());
            else { string text = Text(limits, cap.Name, 39); var bound = VhdlTime.Parse(text); if (bound.Femtoseconds == 0 || bound.CompareTo(VhdlTime.Parse(cap.Value.GetString()!)) > 0) throw Error("Limits", "Caller limits may only reduce finite backend caps.", VhdlStatus.ResourceLimit); }
        }
        if (Number(limits, "maxInputEvents") < Number(limits, "maxInputBatches") || Number(limits, "maxOperationMilliseconds") < Number(limits, "maxCompileMilliseconds") ||
            Number(limits, "maxOperationMilliseconds") < Number(limits, "maxSimulationMilliseconds") || Number(limits, "maxStoreBytes") < Number(limits, "maxGeneratedBytes")) throw Error("Limits", "Reduced composed limits contradict.");
    }
    private static void IdentityData(JsonElement value)
    {
        Fields(value, "model exporterImplementationHash configurationHash parametersHash"); Model(value.GetProperty("model"));
        Hash(value, "exporterImplementationHash"); Hash(value, "configurationHash"); Hash(value, "parametersHash");
    }
    private static void EmptyParameters(JsonElement value) { if (value.ValueKind != JsonValueKind.Object || value.EnumerateObject().Any()) throw Error("Parameters", "The verified concrete native specialization is fixed."); }
    private static JsonElement Sources(HardwareModel model) => JsonSerializer.SerializeToElement(model.Sources.OrderBy(s => s.Path, StringComparer.Ordinal).Select(s => new { path = s.Path, hash = s.Hash, utf16Length = s.Utf16Length }).ToArray(), JsonOptions);
    private static void Native(HardwareModel model, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(model); Check(token);
        if (!IrProfile.IsM16(model.Profile) || model.Metadata is null || model.MemoryMetadata is null) throw Error("NativeProfile", "The additive exporter requires the exact M16 native profile.", VhdlStatus.UnsupportedModel);
        var work = new Work(token); work.Add(model.Metadata.WorkCount); work.Add(model.Metadata.ItemCount); work.Add(model.MemoryMetadata.WorkCount); work.Add(model.MemoryMetadata.ItemCount);
        var findings = IrVerifier.Verify(model, cancellationToken: token, limits: new IrVerificationLimits(4096, Number(LimitsFor(model), "maxModelElements"), 64));
        if (findings.Count != 0) throw new InvalidIrException(findings);
    }

    internal static void Fields(JsonElement value, string names)
    { if (value.ValueKind != JsonValueKind.Object) throw Error("Schema", "Closed object required."); var fields = names.Split(' ', StringSplitOptions.RemoveEmptyEntries); if (value.EnumerateObject().Count() != fields.Length || fields.Any(f => !value.TryGetProperty(f, out _))) throw Error("Schema", "Unknown or missing closed fields."); }
    internal static string Text(JsonElement value, string field, int max = 4096)
    { if (!value.TryGetProperty(field, out var v) || v.ValueKind != JsonValueKind.String) throw Error("Schema", "Required string field missing."); string s = v.GetString()!; if (s.Length is < 1 || s.Length > max || s.Any(char.IsControl)) throw Error("Schema", "Bounded nonempty string required."); return s; }
    internal static int Number(JsonElement value, string field, int min = 0, int max = int.MaxValue)
    { if (!value.TryGetProperty(field, out var n) || !n.TryGetInt32(out int i) || i < min || i > max) throw Error("ResourceLimit", "Integer exceeds its finite closed bound.", VhdlStatus.ResourceLimit); return i; }
    private static bool Bool(JsonElement value, string field) { if (!value.TryGetProperty(field, out var b) || b.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw Error("Schema", "Boolean required."); return b.GetBoolean(); }
    internal static void Hash(JsonElement value, string field) { if (!VhdlWire.IsHash(Text(value, field, 64))) throw Error("Identity", "Lowercase SHA-256 identity required."); }
    internal static void Equal(string value, string expected, string code = "Schema") { if (value != expected) throw Error(code, "Exact bound value differs.", code == "ForeignContext" ? VhdlStatus.ForeignContext : VhdlStatus.InvalidRequest); }
    private static string Schema(JsonElement value) { if (value.ValueKind != JsonValueKind.Object) throw Error("Schema", "Document object required."); return Text(value, "schema", 128); }
    private static JsonElement Rows(JsonElement value, string field, int max)
    { if (!value.TryGetProperty(field, out var a) || a.ValueKind != JsonValueKind.Array) throw Error("Schema", "Array required."); if (a.GetArrayLength() > max) throw Error("ResourceLimit", "Array exceeds its finite cap.", VhdlStatus.ResourceLimit); return a; }
    internal static void Check(CancellationToken token) { if (token.IsCancellationRequested) throw Error("Canceled", "Vhdl data operation canceled.", VhdlStatus.Canceled); }
    internal static VhdlContractException Error(string code, string message, VhdlStatus status = VhdlStatus.InvalidRequest) => new(code, message, status);
    private static T Boundary<T>(Func<T> operation)
    {
        try { return operation(); }
        catch (ProtocolContractException e) { throw Error(e.Code, e.Message, e.Code == "PayloadLimit" ? VhdlStatus.ResourceLimit : e.Code == "Integrity" ? VhdlStatus.IntegrityMismatch : VhdlStatus.InvalidRequest); }
        catch (InvalidIrException e) { throw VhdlNativeWire.VerificationFailure(e); }
        catch (OperationCanceledException) { throw Error("Canceled", "Vhdl data operation canceled.", VhdlStatus.Canceled); }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException or OverflowException or JsonException) { throw Error("Schema", "Malformed closed Vhdl data."); }
    }
    private static int Cap(string schema) => schema switch { "chdl.vhdl.map.v3" or "chdl.vhdl.plan.v3" => ExpandedMemoryMapBytes, "chdl.vhdl.report.v3" => 131072, _ => 65536 };
    private static void RawSize(JsonElement value, int bytes)
    {
        string schema = Schema(value); if (!Names.Contains(schema, StringComparer.Ordinal)) return;
        int cap = Cap(schema);
        string? selectedName = schema == Names[0] ? "maxRequestBytes" : schema == Names[1] ? "maxMapBytes" : schema == Names[2] ? "maxManifestBytes" : null;
        if (selectedName is not null && value.TryGetProperty("configuration", out var configuration) && configuration.ValueKind == JsonValueKind.Object &&
            configuration.TryGetProperty("limits", out var limits) && limits.ValueKind == JsonValueKind.Object && limits.TryGetProperty(selectedName, out var selected) &&
            selected.TryGetInt32(out int number) && number > 0) cap = Math.Min(cap, number);
        if (bytes > cap) throw Error("PayloadLimit", "Raw document envelope exceeds its selected schema byte cap.", VhdlStatus.ResourceLimit);
    }
    private static long Size(JsonElement value, int cap, CancellationToken token, int depth = 0)
    {
        Check(token); if (depth > 32) throw Error("ResourceLimit", "JSON depth exceeds its finite cap.", VhdlStatus.ResourceLimit); long n = 0;
        void Add(long x) { if (x > cap - n) throw Error("PayloadLimit", "Canonical document exceeds its schema cap.", VhdlStatus.ResourceLimit); n += x; }
        switch (value.ValueKind)
        {
            case JsonValueKind.Object: Add(2); bool first = true; foreach (var p in value.EnumerateObject()) { if (!first) Add(1); first = false; Add(StringSize(p.Name, cap, token)); Add(1); Add(Size(p.Value, cap, token, depth + 1)); } break;
            case JsonValueKind.Array: Add(2); bool firstItem = true; foreach (var item in value.EnumerateArray()) { if (!firstItem) Add(1); firstItem = false; Add(Size(item, cap, token, depth + 1)); } break;
            case JsonValueKind.String: Add(StringSize(value.GetString()!, cap, token)); break;
            case JsonValueKind.Number: Add(value.GetRawText().Length); break;
            case JsonValueKind.True: Add(4); break; case JsonValueKind.False: Add(5); break; case JsonValueKind.Null: Add(4); break;
            default: throw Error("Schema", "Undefined JSON.");
        } return n;
    }
    private static long StringSize(string value, int cap, CancellationToken token)
    { long n = 2; for (int i = 0; i < value.Length; i++) { if ((i & 1023) == 0) Check(token); char c = value[i]; n += c is '"' or '\\' or '\b' or '\f' or '\n' or '\r' or '\t' ? 2 : c is < ' ' or > '~' ? 6 : 1; if (n > cap) throw Error("PayloadLimit", "Canonical string exceeds its schema cap.", VhdlStatus.ResourceLimit); } return n; }
    private static void Walk(JsonElement value, Work work)
    { work.Add(1); if (value.ValueKind == JsonValueKind.String) work.Add(value.GetString()!.Length); if (value.ValueKind == JsonValueKind.Array) foreach (var item in value.EnumerateArray()) Walk(item, work); if (value.ValueKind == JsonValueKind.Object) foreach (var p in value.EnumerateObject()) { work.Add(p.Name.Length); Walk(p.Value, work); } }
    private sealed class Work(CancellationToken token, int capacity = 2_000_000)
    { private long count; internal void Add(long n) { Check(token); if (n < 0 || n > capacity - count) throw Error("ResourceLimit", "Export data work exceeds its finite cap.", VhdlStatus.ResourceLimit); count += n; } }
}
