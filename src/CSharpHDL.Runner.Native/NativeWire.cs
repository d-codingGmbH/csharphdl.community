using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Protocol;
using CSharpHDL.Runtime;
using CSharpHDL.Traces;

namespace CSharpHDL.Runner.Native;

/// <summary>Closed additive data contracts. A parsed or sealed document never grants owned-run authority.</summary>
public static partial class NativeWire
{
    public const string AdapterProfile = "m17-local-headless-v1";
    private static readonly JsonSerializerOptions Serialization = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly string[] NewSchemas = ["chdl.runner.request.v4", "chdl.runner.result.v4", "chdl.trace.map.v4", "chdl.trace.archive.v4",
        "chdl.trace.receipt.v4", "chdl.trace.request.v4", "chdl.trace.response.v4", "chdl.trace.context.v4"];
    public static IReadOnlyList<string> SchemaNames { get; } = Array.AsReadOnly(NewSchemas);
    public static string ImplementationHash { get; } = typeof(NativeWire).Assembly.GetCustomAttributesData().Single(a =>
        a.AttributeType == typeof(AssemblyMetadataAttribute) && a.ConstructorArguments.Count == 2 &&
        a.ConstructorArguments[0].Value as string == "CSharpHDL.Runner.InputFingerprint.v1").ConstructorArguments[1].Value!.ToString()!.ToLowerInvariant();

    public static NativeDocument Parse(string json, CancellationToken cancellationToken = default)
        => Boundary(() =>
        {
            Check(cancellationToken); var value = CanonicalJson.Parse(json, NativeConsumerLimits.MapBytes);
            RawSize(value, Encoding.UTF8.GetByteCount(json)); return Validate(value, cancellationToken);
        });
    // Structured construction owns the serialized value. Prove its
    // canonical size before a bounded normalized copy, then retain every
    // duplicate/number/Unicode check of the public strict raw reader.
    // This must never be used to normalize an external receipt envelope.
    private static ReadOnlyMemory<byte> EncodeCanonical(JsonElement value,CancellationToken token=default)
    {
        int size=checked((int)CanonicalSize(value,Cap(Schema(value)),token));
        using var stream=new MemoryStream(size);
        CanonicalJson.WriteCanonicalUtf8(value,stream);
        return stream.GetBuffer().AsMemory(0,checked((int)stream.Length));
    }
    private static NativeDocument ParseReceiptFragment(JsonElement value,CancellationToken token)
    {
        // Request() is reached only after the entire parent has passed its
        // raw64KiB request cap. Its original receipt copy is therefore bounded;
        // preserve that whitespace so the receipt's32KiB raw cap still applies.
        Check(token);return Parse(value.GetRawText(),token);
    }
    public static NativeDocument Parse(ReadOnlyMemory<byte> utf8, CancellationToken cancellationToken = default)
        => Boundary(() =>
        {
            Check(cancellationToken); var value = CanonicalJson.Parse(utf8, NativeConsumerLimits.MapBytes);
            RawSize(value, utf8.Length); return Validate(value, cancellationToken);
        });

    public static NativeDocument Create(object data, bool seal = true)
        => Parse(EncodeTrusted(data,seal));

    // End the owned serializer DOM and construction frame before strict Parse builds and
    // verifies the native map. Only the bounded canonical byte buffer crosses that boundary.
    private static ReadOnlyMemory<byte> EncodeTrusted(object data,bool seal)
        => Boundary(() =>
        {
            using var payload = JsonSerializer.SerializeToDocument(data, Serialization);
            var value = payload.RootElement;
            int cap = Cap(Schema(value)); CheckSize(value, cap);
            if(!seal)return EncodeCanonical(value);
            return EncodeSealed(value,cap);
        });

    // CanonicalJson.Seal retains its original 1MiB envelope. Only the new
    // schema4 map admits 16MiB; preserve the old shared helper unchanged.
    private static ReadOnlyMemory<byte> EncodeSealed(JsonElement payload, int cap, CancellationToken token=default)
    {
        if (payload.ValueKind != JsonValueKind.Object || payload.TryGetProperty("recordIntegrity", out _))
            throw Error("Integrity", "Seal requires an object without an existing integrity field.");
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in payload.EnumerateObject())
            if (!fields.TryAdd(property.Name, property.Value))
                throw Error("DuplicateField", "Duplicate JSON fields are not admitted.");
        fields.Add("recordIntegrity", JsonSerializer.SerializeToElement(new { algorithm = "sha256", payloadHash = CanonicalJson.Hash(payload) }));
        long size=2;bool first=true;
        void Add(long count)
        {
            if(count>cap-size)throw Error("PayloadLimit","Canonical sealed document exceeds its schema byte cap.",TraceOperationResult.ResourceLimit);
            size+=count;
        }
        foreach(var field in fields)
        {
            Check(token);if(!first)Add(1);first=false;
            Add(StringSize(field.Key,cap,token));Add(1);Add(CanonicalSize(field.Value,cap,token,1));
        }
        using var stream=new MemoryStream(checked((int)size));
        stream.WriteByte((byte)'{');first=true;
        foreach(var field in fields.OrderBy(p=>p.Key,StringComparer.Ordinal))
        {
            Check(token);if(!first)stream.WriteByte((byte)',');first=false;
            CanonicalJson.WriteCanonicalUtf8(JsonSerializer.SerializeToElement(field.Key),stream);
            stream.WriteByte((byte)':');CanonicalJson.WriteCanonicalUtf8(field.Value,stream);
        }
        stream.WriteByte((byte)'}');
        return stream.GetBuffer().AsMemory(0,checked((int)stream.Length));
    }

    public static NativeDocument RunRequest(string contextIdentity, IEnumerable<RuntimeInputEvent> events,
        IReadOnlyDictionary<string, RuntimeValue> seeds, IEnumerable<string> signalIds, int maxFrames = NativeConsumerLimits.Frames,
        int maxSamples = NativeConsumerLimits.Samples, int maxArchiveBytes = NativeConsumerLimits.ArchiveBytes)
    {
        ArgumentNullException.ThrowIfNull(events); ArgumentNullException.ThrowIfNull(seeds); ArgumentNullException.ThrowIfNull(signalIds);
        var stimulus = Bounded(events, 4096).Select(e => new { id = e.Id, time = e.Time.ToString(), targetId = e.TargetId, value = ValueJson(e.Value) }).ToArray();
        var inputSeeds = Bounded(seeds, NativeConsumerLimits.Signals);
        return Create(new { schema = NewSchemas[0], operation = "run", contextIdentity,
            inputSeeds = inputSeeds.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => new { storageId = p.Key, value = ValueJson(p.Value) }).ToArray(),
            events = stimulus, capture = new { signalIds = Bounded(signalIds, NativeConsumerLimits.Signals), maxFrames, maxSamples, maxArchiveBytes } }, false);
    }
    public static NativeDocument FixedClockRequest(string contextIdentity,int risingEdges,IEnumerable<string> signalIds,
        int maxFrames=NativeConsumerLimits.Frames,int maxSamples=NativeConsumerLimits.Samples,int maxArchiveBytes=NativeConsumerLimits.ArchiveBytes)
        =>Create(new{schema=NewSchemas[0],operation="fixedClock",contextIdentity,clock=new{profile=FixedClockStreamOptions.ProfileId,risingEdges},
            capture=new{signalIds=Bounded(signalIds,NativeConsumerLimits.Signals),maxFrames,maxSamples,maxArchiveBytes}},false);
    public static NativeDocument QueryRequest(string contextIdentity, NativeDocument receipt, IEnumerable<string> signalIds,
        RuntimeTime from, RuntimeTime to, int maxRecords = 128, int maxBytes = 65536)
        => Create(new { schema = NewSchemas[5], operation = "query", contextIdentity, receipt = receipt.Data,
            signalIds = Bounded(signalIds, NativeConsumerLimits.QuerySignals), fromTime = from.ToString(), toTime = to.ToString(), maxRecords, maxBytes }, false);
    public static NativeDocument NavigateRequest(string contextIdentity, NativeDocument receipt, string instanceId, string targetKind, string targetId)
        => Create(new { schema = NewSchemas[5], operation = "navigate", contextIdentity, receipt = receipt.Data, instanceId, targetKind, targetId }, false);
    public static NativeDocument CleanupRequest(string contextIdentity, NativeDocument receipt)
        => Create(new { schema = NewSchemas[5], operation = "cleanup", contextIdentity, receipt = receipt.Data }, false);

    private static NativeDocument Validate(JsonElement value, CancellationToken token)
    {
        Check(token); string schema = Schema(value);
        if (!NewSchemas.Contains(schema, StringComparer.Ordinal)) throw Error("SchemaVersion", "Unsupported consumer schema/version.", TraceOperationResult.Unsupported);
        // Both public Parse paths already enforce the original raw envelope before this method.
        _=CanonicalSize(value, Cap(schema), token);
        var work = new WireWork(token); Walk(value, work);
        bool request = schema is "chdl.runner.request.v4" or "chdl.trace.request.v4";
        if (request)
        { if (value.TryGetProperty("recordIntegrity", out _)) throw Error("Integrity", "Requests are unsealed intent data."); }
        else
        {
            Fields(value.GetProperty("recordIntegrity"), "algorithm payloadHash");
            Equal(Text(value.GetProperty("recordIntegrity"), "algorithm"), "sha256", "Integrity");
            Hash(value.GetProperty("recordIntegrity"), "payloadHash"); CanonicalJson.VerifyIntegrity(value);
        }
        switch (schema)
        {
            case "chdl.runner.request.v4": Run(value); break;
            case "chdl.runner.result.v4": Result(value); break;
            case "chdl.trace.request.v4": Request(value, token); break;
            case "chdl.trace.map.v4": Map(value, token); break;
            case "chdl.trace.archive.v4": Archive(value, token); break;
            case "chdl.trace.receipt.v4": Receipt(value); break;
            case "chdl.trace.response.v4": Response(value, token); break;
            case "chdl.trace.context.v4": Navigation(value); break;
        }
        Check(token); return new(schema, value);
    }

    private static void Run(JsonElement value)
    {
        if(Text(value,"operation")=="fixedClock")
        {
            Fields(value,"schema operation contextIdentity clock capture");Hash(value,"contextIdentity");
            var clock=value.GetProperty("clock");Fields(clock,"profile risingEdges");Equal(Text(clock,"profile"),FixedClockStreamOptions.ProfileId);
            Number(clock,"risingEdges",1,NativeConsumerLimits.MaximumClockEdges);CapturePolicy(value.GetProperty("capture"));return;
        }
        Fields(value, "schema operation contextIdentity inputSeeds events capture"); Equal(Text(value, "operation"), "run"); Hash(value, "contextIdentity");
        var seeds = Rows(value, "inputSeeds", NativeConsumerLimits.Signals); var seenSeeds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var seed in seeds.EnumerateArray())
        { Fields(seed, "storageId value"); Hash(seed, "storageId"); Value(seed.GetProperty("value")); if (!seenSeeds.Add(Text(seed, "storageId"))) throw Error("DuplicateIdentity", "Input seed targets must be unique."); }
        var events = Rows(value, "events", 4096); var ids = new HashSet<string>(StringComparer.Ordinal); var collisions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in events.EnumerateArray())
        {
            Fields(e, "id time targetId value"); string id = Text(e, "id", 128); Hash(e, "targetId"); Time(e, "time"); Value(e.GetProperty("value"));
            if (!ids.Add(id) || !collisions.Add(Text(e, "time") + "/" + Text(e, "targetId"))) throw Error("EventCollision", "Event IDs and target/time positions must be unique.");
        }
        CapturePolicy(value.GetProperty("capture"));
    }
    private static void Request(JsonElement value, CancellationToken token)
    {
        string operation = Text(value, "operation");
        Fields(value, operation switch
        {
            "query" => "schema operation contextIdentity receipt signalIds fromTime toTime maxRecords maxBytes",
            "navigate" => "schema operation contextIdentity receipt instanceId targetKind targetId",
            "cleanup" => "schema operation contextIdentity receipt",
            _ => throw Error("Operation", "Unsupported trace operation.", TraceOperationResult.Unsupported)
        });
        Hash(value, "contextIdentity"); var receipt = ParseReceiptFragment(value.GetProperty("receipt"), token);
        Equal(receipt.Schema, "chdl.trace.receipt.v4");
        Equal(Text(value, "contextIdentity"), Text(receipt.Data, "contextIdentity"), "ForeignContext");
        if (operation == "query")
        { Ids(value, "signalIds", NativeConsumerLimits.QuerySignals, true); Range(value, "fromTime", "toTime"); Number(value, "maxRecords", 1, NativeConsumerLimits.QueryRecords); Number(value, "maxBytes", 1, NativeConsumerLimits.ResponseBytes); }
        if (operation == "navigate")
        { Hash(value, "instanceId"); Hash(value, "targetId"); Choice(value, "targetKind", "element", "context", "generated"); }
    }
    private static void CapturePolicy(JsonElement value)
    {
        Fields(value, "signalIds maxFrames maxSamples maxArchiveBytes"); Ids(value, "signalIds", NativeConsumerLimits.Signals, true);
        Number(value, "maxFrames", 1, NativeConsumerLimits.Frames); Number(value, "maxSamples", 1, NativeConsumerLimits.Samples);
        Number(value, "maxArchiveBytes", 1, NativeConsumerLimits.ArchiveBytes);
    }

    internal static JsonElement InputIdentityData(JsonElement request) => JsonSerializer.SerializeToElement(new
        { inputSeeds = request.GetProperty("inputSeeds"), events = request.GetProperty("events") }, Serialization);
    internal static string InputIdentity(JsonElement request) => CanonicalJson.Hash(InputIdentityData(request));
    internal static object ValueJson(RuntimeValue value) => new { width = value.Type.Width, signed = value.Type.Signed, domain = value.Type.Domain.ToString(), bits = value.Bits };
    internal static RuntimeValue ReadValue(JsonElement value)
    { Value(value); return new(new IrType(Number(value, "width"), Bool(value, "signed"), Enum.Parse<IrDomain>(Text(value, "domain"))), Text(value, "bits")); }
    private static void Value(JsonElement value)
    { Fields(value, "width signed domain bits"); Number(value,"width",1,NativeConsumerLimits.Width); _ = TraceValue.FromJson(value); }
    private static void Type(JsonElement value)
    {
        Fields(value, "width signed domain"); int width = Number(value, "width", 1, 4096); bool signed = Bool(value, "signed"); Choice(value, "domain", "Bits4", "Logic4", "Predicate");
        if (Text(value, "domain") != "Bits4" && (width != 1 || signed)) throw Error("ValueType", "Scalar domain width/sign is inconsistent.");
    }
    internal static object TypeJson(IrType type) => new { width = type.Width, signed = type.Signed, domain = type.Domain.ToString() };
    internal static object SourceJson(IrSource source, IReadOnlyDictionary<string, IrSourceFile> files) => new
        { path = source.Path, hash = source.Hash, sourceUtf16Length = files[source.Path].Utf16Length, start = source.Start, length = source.Length, declaration = source.Declaration };
    private static void Source(JsonElement source)
    {
        Fields(source, "path hash sourceUtf16Length start length declaration");
        _ = TraceSourceSpan.FromJson(source, NativeLimits.MaximumSourceFileBytes);
        Text(source, "declaration", 16384);
    }
    internal static string Text(JsonElement value, string field, int max = 4096)
    {
        if (!value.TryGetProperty(field, out var item) || item.ValueKind != JsonValueKind.String) throw Error("Schema", "Required string field is absent or has the wrong type.");
        string text = item.GetString()!; if (text.Length is < 1 || text.Length > max || text.Any(char.IsControl)) throw Error("Schema", "String field exceeds its finite contract."); return text;
    }
    internal static int Number(JsonElement value, string field, int min = 0, int max = int.MaxValue)
    {
        if (!value.TryGetProperty(field, out var n) || !n.TryGetInt32(out int number) || number < min || number > max)
            throw Error("ResourceLimit", "Integer is outside its finite contract.", TraceOperationResult.ResourceLimit); return number;
    }
    internal static bool Bool(JsonElement value, string field)
    { if (!value.TryGetProperty(field, out var b) || b.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw Error("Schema", "Boolean field required."); return b.GetBoolean(); }
    private static string Schema(JsonElement value)
    { if (value.ValueKind != JsonValueKind.Object) throw Error("Schema", "A closed document object is required."); return Text(value, "schema", 128); }
    internal static void Fields(JsonElement value, string names)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Error("Schema", "Object required.");
        var fields = names.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (value.EnumerateObject().Count() != fields.Length || fields.Any(f => !value.TryGetProperty(f, out _))) throw Error("Schema", "Unknown or missing fields in closed document.");
    }
    internal static void Equal(string actual, string expected, string code = "Schema")
    { if (actual != expected) throw Error(code, "Exact bound value differs.", code == "ForeignContext" ? TraceOperationResult.ForeignContext : TraceOperationResult.InvalidRequest); }
    private static void Choice(JsonElement value, string field, params string[] choices)
    { if (!choices.Contains(Text(value, field), StringComparer.Ordinal)) throw Error("Schema", "Unknown closed enum value."); }
    internal static void Hash(JsonElement value, string field)
    { if (!TraceWire.IsHash(Text(value, field, 64))) throw Error("Identity", "Exact lowercase SHA-256 identity required."); }
    private static void GuidId(JsonElement value, string field)
    { string id = Text(value, field, 36); if (!Guid.TryParseExact(id, "D", out var parsed) || parsed == Guid.Empty || parsed.ToString("D") != id) throw Error("Identity", "Canonical nonempty opaque owner/run/receipt identity required."); }
    private static JsonElement Rows(JsonElement value, string field, int max)
    { if (!value.TryGetProperty(field, out var a) || a.ValueKind != JsonValueKind.Array) throw Error("Schema", "Array field required."); if (a.GetArrayLength() > max) throw Error("ResourceLimit", "Array exceeds its finite cap.", TraceOperationResult.ResourceLimit); return a; }
    private static void Ids(JsonElement value, string field, int max, bool nonempty = false)
    {
        var a = Rows(value, field, max); if (nonempty && a.GetArrayLength() == 0) throw Error("Schema", "An explicit nonempty signal selection is required.");
        var seen = new HashSet<string>(StringComparer.Ordinal); foreach (var id in a.EnumerateArray())
            if (id.ValueKind != JsonValueKind.String || !TraceWire.IsHash(id.GetString()!) || !seen.Add(id.GetString()!)) throw Error("Identity", "Signal/context identities must be exact and unique.");
    }
    internal static UInt128 Time(JsonElement value, string field) => TraceTime.Parse(Text(value, field, 39)).Femtoseconds;
    private static void Range(JsonElement value, string from, string to)
    { if (Time(value, from) > Time(value, to)) throw Error("Window", "Closed exact time bounds must be ordered."); }
    internal static void Check(CancellationToken token)
    { if (token.IsCancellationRequested) throw Error("Canceled", "Consumer operation canceled.", TraceOperationResult.Canceled); }
    internal static NativeContractException Error(string code, string message, TraceOperationResult outcome = TraceOperationResult.InvalidRequest) => new(code, message, outcome);
    private static T Boundary<T>(Func<T> operation)
    {
        try { return operation(); }
        catch (ProtocolContractException e) { throw Error(e.Code, e.Message, e.Code == "PayloadLimit" ? TraceOperationResult.ResourceLimit : e.Code == "Integrity" ? TraceOperationResult.IntegrityMismatch : TraceOperationResult.InvalidRequest); }
        catch (TraceContractException e) { throw Error(e.Code, e.Message, e.Outcome); }
        catch (RuntimeException e) { throw Error(e.Diagnostic.Code, "Native admission rejected consumer data.",
            e.Failure == RuntimeFailure.Canceled ? TraceOperationResult.Canceled : e.Failure == RuntimeFailure.ResourceLimit ? TraceOperationResult.ResourceLimit :
            e.Diagnostic.Code.Contains("Stale", StringComparison.Ordinal) ? TraceOperationResult.Stale : TraceOperationResult.InvalidRequest); }
        catch (InvalidIrException e) { string code = e.Findings.FirstOrDefault()?.Code ?? "InvalidModel"; throw Error(code, "Native catalog verification rejected consumer data.",
            code == "ResourceLimit" ? TraceOperationResult.ResourceLimit : code == "StaleSource" ? TraceOperationResult.Stale : TraceOperationResult.InvalidRequest); }
        catch (OperationCanceledException) { throw Error("Canceled", "Consumer operation canceled.", TraceOperationResult.Canceled); }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException or OverflowException or JsonException)
        { throw Error("Schema", "Malformed closed consumer data."); }
    }
    private static T[] Bounded<T>(IEnumerable<T> values, int maximum)
    {
        ArgumentNullException.ThrowIfNull(values); var result = new List<T>(); foreach (var value in values)
        { if (value is null) throw Error("Schema", "Null collection item."); if (result.Count >= maximum) throw Error("ResourceLimit", "Collection exceeds its finite cap.", TraceOperationResult.ResourceLimit); result.Add(value); } return result.ToArray();
    }
    private static int Cap(string schema) => schema switch
    { "chdl.trace.map.v4" => NativeConsumerLimits.MapBytes, "chdl.trace.archive.v4" => NativeConsumerLimits.ArchiveBytes,
      "chdl.trace.context.v4" => NativeConsumerLimits.ContextBytes, "chdl.trace.receipt.v4" => NativeConsumerLimits.ReceiptBytes,
      "chdl.runner.result.v4" or "chdl.trace.response.v4" => NativeConsumerLimits.ResponseBytes, _ => NativeConsumerLimits.RequestBytes };
    private static void RawSize(JsonElement value, int bytes)
    { string schema = Schema(value); if (NewSchemas.Contains(schema, StringComparer.Ordinal) && bytes > Cap(schema)) throw Error("PayloadLimit", "Raw document envelope exceeds its schema byte cap.", TraceOperationResult.ResourceLimit); }
    private static void CheckSize(JsonElement value, int cap)
    { _ = CanonicalSize(value, cap); if (Encoding.UTF8.GetByteCount(value.GetRawText()) > cap) throw Error("PayloadLimit", "Raw document exceeds its schema byte cap.", TraceOperationResult.ResourceLimit); }
    private static long CanonicalSize(JsonElement value, int cap, CancellationToken token = default, int depth = 0)
    {
        Check(token); if (depth > 32) throw Error("ResourceLimit", "JSON exceeds the finite depth cap.", TraceOperationResult.ResourceLimit);
        long n = 0;
        void Add(long count) { if (count > cap - n) throw Error("PayloadLimit", "Canonical document exceeds its schema byte cap.", TraceOperationResult.ResourceLimit); n += count; }
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                Add(2); bool firstProperty = true;
                foreach (var p in value.EnumerateObject()) { Check(token); if (!firstProperty) Add(1); firstProperty = false; Add(StringSize(p.Name, cap, token)); Add(1); Add(CanonicalSize(p.Value, cap, token, depth + 1)); } break;
            case JsonValueKind.Array:
                Add(2); bool firstItem = true;
                foreach (var item in value.EnumerateArray()) { if (!firstItem) Add(1); firstItem = false; Add(CanonicalSize(item, cap, token, depth + 1)); } break;
            case JsonValueKind.String: Add(StringSize(value.GetString()!, cap, token)); break;
            case JsonValueKind.Number:
                // Canonical() would normalize -0. Check the original token
                // first; a successful Int64 token has at most20characters.
                if(!value.TryGetInt64(out long integer))throw Error("NumberEncoding","Canonical bounded integer required.");
                string rawNumber=value.GetRawText();
                if(rawNumber!=integer.ToString(CultureInfo.InvariantCulture))throw Error("NumberEncoding","Canonical bounded integer required.");
                Add(rawNumber.Length);break;
            case JsonValueKind.True: Add(4); break;
            case JsonValueKind.False: Add(5); break;
            case JsonValueKind.Null: Add(4); break;
            default: throw Error("MalformedJson", "Undefined JSON.");
        }
        return n;
    }
    private static long StringSize(string text, int cap, CancellationToken token)
    {
        long n = 2; for (int i = 0; i < text.Length; i++)
        { if ((i & 1023) == 0) Check(token); char c = text[i]; n += c is '"' or '\\' or '\b' or '\f' or '\n' or '\r' or '\t' ? 2 : c is < ' ' or > '~' ? 6 : 1;
            if (n > cap) throw Error("PayloadLimit", "Canonical string exceeds its schema byte cap.", TraceOperationResult.ResourceLimit); }
        return n;
    }
    private static void Walk(JsonElement value, WireWork work)
    {
        work.Add(1); if (value.ValueKind == JsonValueKind.String) work.Add(value.GetString()!.Length);
        if (value.ValueKind == JsonValueKind.Object) foreach (var p in value.EnumerateObject()) { work.Add(p.Name.Length); Walk(p.Value, work); }
        if (value.ValueKind == JsonValueKind.Array) foreach (var item in value.EnumerateArray()) Walk(item, work);
    }
    private sealed class WireWork(CancellationToken token)
    { private long used; internal void Add(long n) { Check(token); if (n > NativeConsumerLimits.Work - used) throw Error("ResourceLimit", "Consumer data work exceeds its finite cap.", TraceOperationResult.ResourceLimit); used += n; } }
}
