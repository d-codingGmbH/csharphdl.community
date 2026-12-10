using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CSharpHDL.Model;
using CSharpHDL.Protocol;

namespace CSharpHDL.Vhdl;

/// <summary>Additive closed expanded-M17 export data. Parsing never executes a model or qualifies a tool.</summary>
public static partial class VhdlNativeWire
{
    public const string Profile = "m17-expanded-vhdl-v4";
    public static string ImplementationHash { get; } = IrIdentity.Hash("m17-expanded-vhdl-v4\n" + VhdlWire.ImplementationHash + "\n" + IrProfile.M17.ContractHash);
    private const int LargeMapMaximumBytes = 64 * 1024 * 1024;
    private static readonly string[] Names = ["chdl.vhdl.request.v4", "chdl.vhdl.map.v4", "chdl.vhdl.manifest.v4", "chdl.vhdl.report.v4", "chdl.vhdl.plan.v4"];
    public static IReadOnlyList<string> SchemaNames { get; } = Array.AsReadOnly(Names);
    private static readonly JsonSerializerOptions JsonOptions = new()
    { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping, Converters = { new JsonStringEnumConverter() } };

    public static JsonElement Limits { get; } = LimitsData();
    private static JsonElement LimitsData()
    {
        var fields = VhdlWire.Limits.EnumerateObject().ToDictionary(p => p.Name, p => (object)p.Value, StringComparer.Ordinal);
        fields["maxModelBytes"] = 16777216; fields["maxMapBytes"] = 16777216; fields["maxModelElements"] = 65536; fields["maxGeneratedBytes"] = 4194304; fields["maxLoweringWork"] = 10000000; fields["maxWorkdirBytes"] = 67108864; fields["maxStorage"] = 8192; fields["maxProcesses"] = 256; fields["maxToolInputBytes"] = 8388608;
        fields["maxLoweringMilliseconds"] = 0;
        return JsonSerializer.SerializeToElement(fields, JsonOptions);
    }
    private static JsonElement ModelLimits(HardwareModel model, bool largeMap = false)
    {
        ArgumentNullException.ThrowIfNull(model);
        largeMap |= model.RegisterMetadata?.Limits.MaxBanks > 4;
        int instances = model.Instances.Count;
        int depth = model.Instances.Select(i => i.Instance.Count(c => c == '/') + 1).DefaultIfEmpty().Max();
        int processes = model.Processes.Count;
        if (!largeMap && instances <= Limits.GetProperty("maxInstances").GetInt32() &&
            depth <= Limits.GetProperty("maxInstanceDepth").GetInt32() &&
            processes <= Limits.GetProperty("maxProcesses").GetInt32())
            return Limits;

        var fields = Limits.EnumerateObject().ToDictionary(p => p.Name, p => (object)p.Value, StringComparer.Ordinal);
        fields["maxInstances"] = Math.Max(instances, Limits.GetProperty("maxInstances").GetInt32());
        fields["maxInstanceDepth"] = Math.Max(depth, Limits.GetProperty("maxInstanceDepth").GetInt32());
        fields["maxProcesses"] = Math.Max(processes, Limits.GetProperty("maxProcesses").GetInt32());
        if (largeMap) fields["maxMapBytes"] = LargeMapMaximumBytes;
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

    /// <summary>Requests a complete M17 export with a larger source-map byte envelope.</summary>
    public static VhdlDocument RequestLargeMap(HardwareModel model, bool sourceComments = true)
        => Request(model, sourceComments, ModelLimits(model, largeMap: true));

    public static VhdlDocument Request(HardwareModel model, bool sourceComments = true, JsonElement? limits = null)
    {
        var configuration = new { profile = Profile, dialect = "IEEE1076-2008", clockStrategy = "exact-event-last-value-v1",
            layout = "ReadableFlattened", sourceComments, initialization = "SourceOrUnknown", limits = limits ?? ModelLimits(model),
            domainProfile = "m09-native-01xz-v1", observationProfile = "m09-vhdl-observation-v1", libraryPolicy = "selected-fresh-work-v1" };
        return Create(new { schema = Names[0], operation = "export", resourceId = "m17-expanded", model = ModelIdentity(model),
            exporterImplementationHash = ImplementationHash, configuration, parameters = new { }, artifactId = (string?)null,
            toolProfileHash = (string?)null, comparison = (object?)null }, false);
    }

    public static JsonElement ModelIdentity(HardwareModel model, CancellationToken cancellationToken = default)
        => Boundary(() =>
        {
            Native(model, cancellationToken); var canonical = CanonicalIr.Serialize(model, cancellationToken);
            if (Encoding.UTF8.GetByteCount(canonical) > 16777216) throw Error("ModelBytes", "Native canonical artifact exceeds the M17 backend cap.", VhdlStatus.ResourceLimit);
            SelectedModel(model, canonical, ModelLimits(model), cancellationToken);
            return JsonSerializer.SerializeToElement(new { modelId = model.Id, contentHash = IrIdentity.Hash(canonical),
                sourceCatalogHash = CanonicalJson.Hash(Sources(model)), nativeConfigurationHash = model.ConfigurationHash,
                schemaVersion = model.Profile.Schema, profile = model.Profile.Id, semantics = model.Profile.Semantics, nativeRules = model.Profile.NativeRules,
                contractHash = model.Profile.ContractHash, frontendVersion = "m17-frontend-v1", rootMetadataName = model.Metadata.Configuration.RootMetadataName,
                catalogVersions = new { metadata = StructuredModelMetadata.MetadataVersion, types = StructuredModelMetadata.TypesVersion,
                    aggregates = StructuredModelMetadata.AggregatesVersion, configuration = NativeModelMetadata.ConfigurationVersion, origins = NativeModelMetadata.OriginsVersion,
                    memories = MemoryModelMetadata.MemoriesVersion, fifoContracts = MemoryModelMetadata.FifoContractsVersion, registers = NativeModelMetadata.RegistersVersion } }, JsonOptions);
        });
    public static JsonElement Identity(JsonElement request)
        => JsonSerializer.SerializeToElement(new { model = request.GetProperty("model"), exporterImplementationHash = ImplementationHash,
            configurationHash = CanonicalJson.Hash(request.GetProperty("configuration")), parametersHash = CanonicalJson.Hash(request.GetProperty("parameters")) }, JsonOptions);

    public static VhdlDocument Parse(string json, CancellationToken cancellationToken = default)
        => Boundary(() => { Check(cancellationToken); var value = CanonicalJson.Parse(json, LargeMapMaximumBytes); RawSize(value, Encoding.UTF8.GetByteCount(json)); return Validate(value, cancellationToken); });
    public static VhdlDocument Parse(ReadOnlyMemory<byte> json, CancellationToken cancellationToken = default)
        => Boundary(() => { Check(cancellationToken); var value = CanonicalJson.Parse(json, LargeMapMaximumBytes); RawSize(value, json.Length); return Validate(value, cancellationToken); });
    // Structured construction owns a new serialized value. Prove canonical
    // size before making its normalized copy; never copy an external DOM's
    // unbounded original whitespace via GetRawText.
    private static VhdlDocument ParseTrustedElement(JsonElement value)
    {
        _ = Size(value, Cap(Schema(value)), default);
        return Parse(CanonicalJson.Canonical(value));
    }
    public static VhdlDocument Create(object data, bool seal = true)
        => Boundary(() => { var value = JsonSerializer.SerializeToElement(data, JsonOptions); _ = Size(value, Cap(Schema(value)), default);
            return ParseTrustedElement(seal ? Seal(value) : value); });

    private static VhdlDocument Validate(JsonElement value, CancellationToken token)
    {
        Check(token); string schema = Schema(value);
        if (!Names.Contains(schema, StringComparer.Ordinal)) throw Error("SchemaVersion", "Unsupported Vhdl consumer schema/version.");
        _ = Size(value, Cap(schema), token); var budget = new Work(token); Walk(value, budget, countText: schema != Names[1]);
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
        Equal(Text(value, "operation"), "export"); Equal(Text(value, "resourceId", 128), "m17-expanded"); Model(value.GetProperty("model"));
        Equal(Text(value, "exporterImplementationHash"), ImplementationHash, "ForeignContext"); Configuration(value.GetProperty("configuration")); EmptyParameters(value.GetProperty("parameters"));
        foreach (string name in new[] { "artifactId", "toolProfileHash", "comparison" }) if (value.GetProperty(name).ValueKind != JsonValueKind.Null) throw Error("Operation", "This expanded export boundary does not claim a comparison service.");
        if (Size(value, 65536, default) > Number(value.GetProperty("configuration").GetProperty("limits"), "maxRequestBytes")) throw Error("RequestBytes", "Request exceeds its reduced byte cap.", VhdlStatus.ResourceLimit);
    }
    private static void Model(JsonElement value)
    {
        Fields(value, "modelId contentHash sourceCatalogHash nativeConfigurationHash schemaVersion profile semantics nativeRules contractHash frontendVersion rootMetadataName catalogVersions");
        foreach (string field in new[] { "modelId", "contentHash", "sourceCatalogHash", "nativeConfigurationHash" }) Hash(value, field);
        if (Number(value, "schemaVersion") != 4) throw Error("NativeProfile", "Exact M17 native tuple required.", VhdlStatus.UnsupportedModel);
        Equal(Text(value, "profile"), IrProfile.M17.Id); Equal(Text(value, "semantics"), IrProfile.M17.Semantics); Equal(Text(value, "nativeRules"), IrProfile.M17.NativeRules);
        Equal(Text(value, "contractHash"), IrProfile.M17.ContractHash); Equal(Text(value, "frontendVersion"), "m17-frontend-v1"); Text(value, "rootMetadataName", 4096);
        var versions = value.GetProperty("catalogVersions"); Fields(versions, "metadata types aggregates configuration origins memories fifoContracts registers");
        Equal(Text(versions, "metadata"), StructuredModelMetadata.MetadataVersion); Equal(Text(versions, "types"), StructuredModelMetadata.TypesVersion); Equal(Text(versions, "aggregates"), StructuredModelMetadata.AggregatesVersion);
        Equal(Text(versions, "configuration"), NativeModelMetadata.ConfigurationVersion); Equal(Text(versions, "origins"), NativeModelMetadata.OriginsVersion);
        Equal(Text(versions, "memories"), MemoryModelMetadata.MemoriesVersion); Equal(Text(versions, "fifoContracts"), MemoryModelMetadata.FifoContractsVersion); Equal(Text(versions, "registers"), NativeModelMetadata.RegistersVersion);
    }
    private static void Configuration(JsonElement value)
    {
        Fields(value, "profile dialect clockStrategy layout sourceComments initialization limits domainProfile observationProfile libraryPolicy"); Equal(Text(value, "profile"), Profile); Equal(Text(value, "dialect"), "IEEE1076-2008");
        Equal(Text(value, "clockStrategy"), "exact-event-last-value-v1"); Equal(Text(value, "layout"), "ReadableFlattened"); Bool(value, "sourceComments"); Equal(Text(value, "initialization"), "SourceOrUnknown");
        Equal(Text(value, "domainProfile"), "m09-native-01xz-v1"); Equal(Text(value, "observationProfile"), "m09-vhdl-observation-v1"); Equal(Text(value, "libraryPolicy"), "selected-fresh-work-v1");
        var limits = value.GetProperty("limits"); Fields(limits, string.Join(' ', Limits.EnumerateObject().Select(p => p.Name)));
        foreach (var cap in Limits.EnumerateObject())
        {
            if (cap.Name == "maxLoweringMilliseconds")
                Number(limits, cap.Name, 0, VhdlWire.Limits.GetProperty(cap.Name).GetInt32());
            else if (cap.Value.ValueKind == JsonValueKind.Number)
                Number(limits, cap.Name, 1, cap.Name switch
                {
                    "maxInstances" or "maxProcesses" => Limits.GetProperty("maxModelElements").GetInt32(),
                    "maxInstanceDepth" => StructuredLimits.M17MaximumHierarchyDepth,
                    "maxMapBytes" => LargeMapMaximumBytes,
                    _ => cap.Value.GetInt32()
                });
            else { string text = Text(limits, cap.Name, 39); var bound = VhdlTime.Parse(text); if (bound.Femtoseconds == 0 || bound.CompareTo(VhdlTime.Parse(cap.Value.GetString()!)) > 0) throw Error("Limits", "Caller limits may only reduce finite backend caps.", VhdlStatus.ResourceLimit); }
        }
        if (Number(limits, "maxInputEvents") < Number(limits, "maxInputBatches") || Number(limits, "maxOperationMilliseconds") < Number(limits, "maxCompileMilliseconds") ||
            Number(limits, "maxOperationMilliseconds") < Number(limits, "maxSimulationMilliseconds") || Number(limits, "maxStoreBytes") < Number(limits, "maxGeneratedBytes")) throw Error("Limits", "Reduced composed limits contradict.");
    }
    private static void IdentityData(JsonElement value)
    {
        Fields(value, "model exporterImplementationHash configurationHash parametersHash"); Model(value.GetProperty("model"));
        Hash(value, "exporterImplementationHash"); Equal(Text(value, "exporterImplementationHash"), ImplementationHash, "ForeignContext"); Hash(value, "configurationHash"); Hash(value, "parametersHash");
    }
    private static void EmptyParameters(JsonElement value) { if (value.ValueKind != JsonValueKind.Object || value.EnumerateObject().Any()) throw Error("Parameters", "The verified concrete native specialization is fixed."); }
    private static JsonElement Sources(HardwareModel model) => JsonSerializer.SerializeToElement(model.Sources.OrderBy(s => s.Path, StringComparer.Ordinal).Select(s => new { path = s.Path, hash = s.Hash, utf16Length = s.Utf16Length }).ToArray(), JsonOptions);
    private static void Native(HardwareModel model, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(model); Check(token);
        if (!IrProfile.IsM17(model.Profile) || model.Metadata is null || model.MemoryMetadata is null || model.RegisterMetadata is null) throw Error("NativeProfile", "The additive exporter requires the exact M17 native profile.", VhdlStatus.UnsupportedModel);
        var work = new Work(token); work.Add(model.Metadata.WorkCount); work.Add(model.Metadata.ItemCount); work.Add(model.MemoryMetadata.WorkCount); work.Add(model.MemoryMetadata.ItemCount); work.Add(model.RegisterMetadata.WorkCount); work.Add(model.RegisterMetadata.ItemCount);
        var findings = IrVerifier.Verify(model, cancellationToken: token, limits: new IrVerificationLimits(4096, 65536, 64));
        if (findings.Count != 0) throw new InvalidIrException(findings);
    }

    internal static void Fields(JsonElement value, string names)
    { if (value.ValueKind != JsonValueKind.Object) throw Error("Schema", "Closed object required."); var fields = names.Split(' ', StringSplitOptions.RemoveEmptyEntries); if (value.EnumerateObject().Count() != fields.Length || fields.Any(f => !value.TryGetProperty(f, out _))) throw Error("Schema", "Unknown or missing closed fields."); }
    internal static string Text(JsonElement value, string field, int max = 4096)
    { if (!value.TryGetProperty(field, out var v) || v.ValueKind != JsonValueKind.String) throw Error("Schema", "Required string field missing."); string s = v.GetString()!; if (s.Length is < 1 || s.Length > max || s.Any(char.IsControl)) throw Error("Schema", "Bounded nonempty string required."); return s; }
    private static string NativeText(JsonElement value, string field, int max)
    { if (!value.TryGetProperty(field, out var v) || v.ValueKind != JsonValueKind.String) throw Error("Schema", "Native text required."); var text = v.GetString()!; if (text.Length < 1 || text.Length > max || Encoding.UTF8.GetByteCount(text) > max) throw Error("ModelBytes", "Native text exceeds its byte cap.", VhdlStatus.ResourceLimit); return text; }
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
    internal static VhdlContractException VerificationFailure(InvalidIrException error)
    {
        var finding = error.Findings.FirstOrDefault();
        var status = error.Findings.Any(f => f.Code == "ResourceLimit") ? VhdlStatus.ResourceLimit : VhdlStatus.RejectedModel;
        string code = finding?.Code ?? "NativeIR";
        string detail = finding?.FormatDiagnostic(code, status.ToString()) ?? $"{code} ({status})";
        return Error(code, "Native catalog verification rejected export data. " + detail, status);
    }

    private static T Boundary<T>(Func<T> operation)
    {
        try { return operation(); }
        catch (ProtocolContractException e) { throw Error(e.Code, e.Message, e.Code == "PayloadLimit" ? VhdlStatus.ResourceLimit : e.Code == "Integrity" ? VhdlStatus.IntegrityMismatch : VhdlStatus.InvalidRequest); }
        catch (InvalidIrException e) { throw VerificationFailure(e); }
        catch (OperationCanceledException) { throw Error("Canceled", "Vhdl data operation canceled.", VhdlStatus.Canceled); }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException or OverflowException or JsonException) { throw Error("Schema", "Malformed closed Vhdl data."); }
    }
    private static int Cap(string schema) => schema switch { "chdl.vhdl.map.v4" => LargeMapMaximumBytes, "chdl.vhdl.plan.v4" => 16777216, "chdl.vhdl.report.v4" => 131072, _ => 65536 };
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
            case JsonValueKind.Number:
                // Canonical() normalizes -0; reject noncanonical integer tokens
                // first, matching the strict raw reader used by the factory.
                // Successful Int64 token parsing bounds this raw token to20chars.
                if (!value.TryGetInt64(out long integer)) throw Error("NumberEncoding", "Canonical bounded integer required.");
                string rawNumber = value.GetRawText();
                if (rawNumber != integer.ToString(System.Globalization.CultureInfo.InvariantCulture)) throw Error("NumberEncoding", "Canonical bounded integer required.");
                Add(rawNumber.Length); break;
            case JsonValueKind.True: Add(4); break; case JsonValueKind.False: Add(5); break; case JsonValueKind.Null: Add(4); break;
            default: throw Error("Schema", "Undefined JSON.");
        } return n;
    }
    private static long StringSize(string value, int cap, CancellationToken token)
    { long n = 2; for (int i = 0; i < value.Length; i++) { if ((i & 1023) == 0) Check(token); char c = value[i]; n += c is '"' or '\\' or '\b' or '\f' or '\n' or '\r' or '\t' ? 2 : c is < ' ' or > '~' ? 6 : 1; if (n > cap) throw Error("PayloadLimit", "Canonical string exceeds its schema cap.", VhdlStatus.ResourceLimit); } return n; }
    private static void Walk(JsonElement value, Work work, bool countText)
    {
        work.Add(1);
        // Map text has already consumed its canonical byte budget. The map
        // validator separately verifies its embedded IR and typed tables.
        if (countText && value.ValueKind == JsonValueKind.String) work.Add(value.GetString()!.Length);
        if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) Walk(item, work, countText);
        if (value.ValueKind != JsonValueKind.Object) return;
        foreach (var property in value.EnumerateObject())
        {
            work.Add(property.Name.Length);
            Walk(property.Value, work, countText);
        }
    }
    private sealed class Work(CancellationToken token)
    { private long count; internal void Add(long n) { Check(token); if (n < 0 || n > 10000000 - count) throw Error("ResourceLimit", "Export data work exceeds its finite cap.", VhdlStatus.ResourceLimit); count += n; } }
}
