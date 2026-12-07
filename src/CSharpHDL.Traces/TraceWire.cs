using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using CSharpHDL.Protocol;

namespace CSharpHDL.Traces;

/// <summary>Closed local-only trace wire boundary. No filesystem, runtime, process, test or IDE dependency.</summary>
public static class TraceWire
{
    public const string Profile = "m07-native-trace-v1";
    private static readonly string[] Kinds = ["archive", "map", "manifest", "receipt", "request", "capture-request", "response", "context", "export", "capability"];
    private static readonly JsonElement Bundle = Resource("CSharpHDL.Traces.Schemas.contracts.v1.json");
    private static readonly JsonElement Policy = Resource("CSharpHDL.Traces.Limits.v1.json").GetProperty("limits").Clone();
    private static readonly IReadOnlyList<string> Names = Array.AsReadOnly(Kinds.Select(k => "chdl.trace." + k + ".v1").ToArray());
    public static IReadOnlyList<string> SchemaNames => Names;
    public static JsonElement Limits => Policy;
    public static string ImplementationHash { get; } = typeof(TraceWire).Assembly.GetCustomAttributesData().Single(a =>
        a.AttributeType == typeof(AssemblyMetadataAttribute) && a.ConstructorArguments[0].Value as string == "CSharpHDL.Traces.InputFingerprint.v1")
        .ConstructorArguments[1].Value!.ToString()!.ToLowerInvariant();
    private static readonly JsonSerializerOptions Serialization = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private static JsonElement Resource(string name)
    {
        using var stream = typeof(TraceWire).Assembly.GetManifestResourceStream(name) ?? throw Error("MetadataMissing", "Compiled trace metadata missing.");
        if (stream.Length > 262144) throw Error("ResourceLimit", "Compiled metadata exceeds finite budget.", TraceOperationResult.ResourceLimit);
        using var buffer = new MemoryStream(); stream.CopyTo(buffer);
        return CanonicalJson.Parse(buffer.ToArray(), 262144);
    }

    public static JsonElement Describe() => Bundle;

    public static TraceDocument Parse(string json, int maxBytes = 1048576, CancellationToken cancellationToken = default)
    {
        try { CheckCancellation(cancellationToken); return Validate(CanonicalJson.Parse(json, Math.Min(maxBytes, 1048576)), cancellationToken); }
        catch (ProtocolContractException e) { throw ProtocolError(e); }
    }

    public static TraceDocument Parse(ReadOnlyMemory<byte> utf8, int maxBytes = 1048576, CancellationToken cancellationToken = default)
    {
        try { CheckCancellation(cancellationToken); return Validate(CanonicalJson.Parse(utf8, Math.Min(maxBytes, 1048576)), cancellationToken); }
        catch (ProtocolContractException e) { throw ProtocolError(e); }
    }

    public static TraceDocument Parse(JsonElement value, CancellationToken cancellationToken = default)
    {
        if (value.ValueKind == JsonValueKind.Undefined) throw Error("MalformedJson", "Undefined trace data.");
        return Parse(value.GetRawText(), cancellationToken: cancellationToken);
    }

    public static TraceDocument Create(object data, bool seal = true)
    {
        var value = CanonicalJson.Parse(JsonSerializer.Serialize(data, Serialization));
        return Parse(seal ? CanonicalJson.Seal(value) : value);
    }

    private static TraceDocument Validate(JsonElement value, CancellationToken token)
    {
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("schema", out var s) || s.ValueKind != JsonValueKind.String)
            throw Error("Schema", "Known trace schema identity required.");
        string schema = s.GetString()!;
        int index = Array.IndexOf(Names.ToArray(), schema);
        if (index < 0) throw Error("SchemaVersion", "Unsupported trace schema/version.", TraceOperationResult.Unsupported);
        string kind = Kinds[index];
        int cap = kind switch { "archive" => 1048576, "map" => 262144, "receipt" or "context" => 32768, "response" => 131072, _ => 65536 };
        if (Encoding.UTF8.GetByteCount(value.GetRawText()) > cap || Encoding.UTF8.GetByteCount(CanonicalJson.Canonical(value)) > cap) throw Error("PayloadLimit", "Input or canonical document exceeds its schema byte budget.", TraceOperationResult.ResourceLimit);
        ClosedJsonSchema.EnsureSupported(Bundle);
        if (!ClosedJsonSchema.Matches(value, Bundle.GetProperty("$defs").GetProperty(kind), Bundle))
            throw Error("Schema", "Payload violates its closed bounded trace schema.");
        if (kind is not ("request" or "capture-request")) CanonicalJson.VerifyIntegrity(value);
        Walk(value, token);
        switch (kind)
        {
            case "archive": Archive(value); break;
            case "map": Map(value); break;
            case "manifest":
                foreach (string field in new[] { "nativeArchive", "sourceInstanceMap", "originalRunResult", "originalInputs" }) ReferenceKind(value.GetProperty(field), field);
                if (CanonicalJson.Hash(value.GetProperty("capturePolicy")) != value.GetProperty("identity").GetProperty("traceCapturePolicyHash").GetString()) throw Error("Identity", "Capture policy identity differs.");
                break;
            case "receipt":
                ReferenceKind(value.GetProperty("manifest"), "manifest"); ReferenceKind(value.GetProperty("originalRunResult"), "originalRunResult");
                if (!DateTimeOffset.TryParseExact(Text(value, "publishedUtc"), "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var published) ||
                    !DateTimeOffset.TryParseExact(Text(value, "expiresUtc"), "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var expires) ||
                    published.Offset != TimeSpan.Zero || expires.Offset != TimeSpan.Zero || expires <= published || expires - published > TimeSpan.FromHours(24)) throw Error("Retention", "Canonical UTC publication/finite expiry required.");
                break;
            case "response": Response(value); break;
            case "context": Context(value); break;
            case "export": Export(value); break;
            case "capability":
                Unique(value.GetProperty("operations"), "name");
                if (!value.GetProperty("supportedSchemas").EnumerateArray().Select(x => x.GetString()!).SequenceEqual(Names) || CanonicalJson.Canonical(value.GetProperty("limits")) != CanonicalJson.Canonical(Policy)) throw Error("Capability", "Schema/limit metadata differs from compiled profile.");
                break;
        }
        CheckCancellation(token);
        return new(schema, value);
    }

    private static void Walk(JsonElement value, CancellationToken token)
    {
        CheckCancellation(token);
        if (value.ValueKind == JsonValueKind.Array) { foreach (var item in value.EnumerateArray()) Walk(item, token); return; }
        if (value.ValueKind != JsonValueKind.Object) return;
        foreach (var property in value.EnumerateObject())
        {
            // Parameter names are data, not nested protocol field authority.
            if (property.Name == "parameters") continue;
            if (property.Value.ValueKind == JsonValueKind.String)
            {
                if (property.Name is "time" or "fromTime" or "toTime" or "nativeFromTime" or "nativeToTime" or "requestedFromTime" or "requestedToTime" or "returnedFromTime" or "returnedToTime" or "windowBeforeFs" or "windowAfterFs") _ = TraceTime.Parse(property.Value.GetString()!);
                if (property.Name is "path" or "instancePath") CheckPath(property.Value.GetString()!);
                if (property.Name is "cursor" or "nextCursor" && Encoding.UTF8.GetByteCount(property.Value.GetString()!) > 4096) throw Error("CursorLimit", "Cursor exceeds its UTF-8 byte budget.", TraceOperationResult.ResourceLimit);
            }
            Walk(property.Value, token);
        }
        Range(value, "fromTime", "toTime"); Range(value, "requestedFromTime", "requestedToTime"); Range(value, "returnedFromTime", "returnedToTime");
        Range(value, "nativeFromTime", "nativeToTime");
        IntRange(value, "deltaFrom", "deltaTo"); IntRange(value, "frameOrdinalFrom", "frameOrdinalTo");
        if (value.TryGetProperty("width", out var width) && value.TryGetProperty("domain", out var domain))
        {
            string bits = value.TryGetProperty("bits", out var b) ? b.GetString()! : new string('0', width.GetInt32());
            _ = new TraceValue(width.GetInt32(), value.GetProperty("signed").GetBoolean(), domain.GetString()!, bits);
        }
        if (value.TryGetProperty("sourceUtf16Length", out _)) _ = TraceSourceSpan.FromJson(value);
        if (value.TryGetProperty("originRunId", out var origin) && (origin.ValueKind == JsonValueKind.Null) != (value.GetProperty("originAttemptId").ValueKind == JsonValueKind.Null)) throw Error("Identity", "Both origin identities are required together.");
        if (value.TryGetProperty("seed", out var seed) && !ulong.TryParse(seed.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out _)) throw Error("Seed", "Exact UInt64 seed required.");
        if (value.TryGetProperty("state", out _) && value.TryGetProperty("retainedBytesComplete", out _)) Capture(value);
        if (value.TryGetProperty("kind", out var referenceKind) && value.TryGetProperty("byteLength", out var bytes))
        {
            int limit = referenceKind.GetString() switch { "sourceInstanceMap" => 262144, "manifest" => 65536, "ownedTraceReceipt" or "assertionContext" => 32768, "vcd" => 2097152, _ => 1048576 };
            if (bytes.GetInt32() > limit) throw Error("ReferenceLimit", "Referenced payload exceeds its kind budget.", TraceOperationResult.ResourceLimit);
        }
    }

    private static void Capture(JsonElement c)
    {
        bool complete = Bool(c, "nativeObservationComplete") && Bool(c, "retainedBytesComplete") && Bool(c, "historyComplete");
        string state = Text(c, "state"); int frames = Number(c, "frameCount"), samples = Number(c, "sampleCount");
        if (state == "Complete" && (!complete || c.GetProperty("cutoff").ValueKind != JsonValueKind.Null) || state != "Complete" && complete || Bool(c, "historyComplete") && !Bool(c, "nativeObservationComplete")) throw Error("Completeness", "Capture axes contradict state.");
        if (frames == 0 ? samples != 0 || c.GetProperty("fromTime").ValueKind != JsonValueKind.Null || c.GetProperty("toTime").ValueKind != JsonValueKind.Null : c.GetProperty("fromTime").ValueKind == JsonValueKind.Null || c.GetProperty("toTime").ValueKind == JsonValueKind.Null) throw Error("Coverage", "Frame count and capture bounds differ.");
        if (state == "NotCaptured" && (frames != 0 || samples != 0 || Bool(c, "nativeObservationComplete") || Bool(c, "retainedBytesComplete") || Bool(c, "historyComplete"))) throw Error("Completeness", "NotCaptured cannot claim retained observations.");
        if (state != "Complete" && c.GetProperty("reason").ValueKind == JsonValueKind.Null) throw Error("Completeness", "Incomplete capture needs a reason.");
        bool nativeBounds = c.GetProperty("nativeFromTime").ValueKind == JsonValueKind.String && c.GetProperty("nativeToTime").ValueKind == JsonValueKind.String;
        if ((c.GetProperty("nativeFromTime").ValueKind == JsonValueKind.Null) != (c.GetProperty("nativeToTime").ValueKind == JsonValueKind.Null) || Bool(c, "nativeObservationComplete") && !nativeBounds || state == "NotCaptured" && nativeBounds) throw Error("Coverage", "Native coverage and capture state differ.");
        if (frames > 0 && (!nativeBounds || Time(c, "fromTime") < Time(c, "nativeFromTime") || Time(c, "toTime") > Time(c, "nativeToTime"))) throw Error("Coverage", "Retained frame bounds exceed actual native coverage.");
    }

    private static void Archive(JsonElement a)
    {
        var frames = a.GetProperty("frames").EnumerateArray().ToArray(); var c = a.GetProperty("capture");
        if (frames.Length != Number(c, "frameCount")) throw Error("CaptureCount", "Frame cardinality differs.");
        int total = 0, priorFrameOrdinal = -1; UInt128 previous = 0; var types = new Dictionary<string, string>(StringComparer.Ordinal);
        var selected = c.GetProperty("signalIds").EnumerateArray().Select(x => x.GetString()!).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        for (int i = 0; i < frames.Length; i++)
        {
            var f = frames[i]; var t = Time(f, "time");
            if (Number(f, "frameOrdinal") <= priorFrameOrdinal || i > 0 && t < previous) throw Error("NativeOrder", "Original native frame encounter order required.");
            previous = t; priorFrameOrdinal = Number(f, "frameOrdinal"); int priorSampleOrdinal = -1; string? priorStorage = null;
            foreach (var sample in f.GetProperty("samples").EnumerateArray())
            {
                string id = Text(sample, "storageId"); var v = sample.GetProperty("value");
                string type = Number(v, "width") + ":" + Bool(v, "signed") + ":" + Text(v, "domain");
                if (Number(sample, "sampleOrdinal") <= priorSampleOrdinal || priorStorage is not null && StringComparer.Ordinal.Compare(priorStorage, id) >= 0 || types.TryGetValue(id, out var old) && old != type) throw Error("NativeOrder", "Stable ordinal samples and exact types required.");
                priorSampleOrdinal = Number(sample, "sampleOrdinal"); priorStorage = id; types[id] = type; total++;
            }
            if (!f.GetProperty("samples").EnumerateArray().Select(x => Text(x, "storageId")).SequenceEqual(selected)) throw Error("CaptureSelection", "Every retained frame needs all selected whole values.");
            if (!Bool(f, "isComplete") && Bool(c, "nativeObservationComplete")) throw Error("Completeness", "Incomplete native frame cannot become complete capture.");
        }
        if (total != Number(c, "sampleCount") || total > 32768) throw Error("CaptureCount", "Sample cardinality differs or exceeds budget.");
        if (frames.Length > 0 && (Time(c, "fromTime") != Time(frames[0], "time") || Time(c, "toTime") != Time(frames[^1], "time"))) throw Error("Coverage", "Capture bounds differ from actual retained frames.");
    }

    private static void Map(JsonElement m)
    {
        Unique(m.GetProperty("sources"), "path"); Unique(m.GetProperty("instances"), "instanceId"); Unique(m.GetProperty("instances"), "path"); Unique(m.GetProperty("signals"), "storageId");
        var sources = m.GetProperty("sources").EnumerateArray().ToDictionary(s => Text(s, "path"), StringComparer.Ordinal);
        var instances = m.GetProperty("instances").EnumerateArray().ToDictionary(s => Text(s, "instanceId"), StringComparer.Ordinal);
        var signals = m.GetProperty("signals").EnumerateArray().ToDictionary(s => Text(s, "storageId"), StringComparer.Ordinal);
        void Source(JsonElement source)
        {
            if (!sources.TryGetValue(Text(source, "path"), out var admitted) || Text(admitted, "hash") != Text(source, "hash") || Number(admitted, "utf16Length") != Number(source, "sourceUtf16Length")) throw Error("SourceSpan", "Mapped source not in admitted catalog.");
        }
        foreach (var instance in instances.Values) Source(instance.GetProperty("source"));
        foreach (var signal in signals.Values)
        {
            Source(signal.GetProperty("source"));
            if (!instances.TryGetValue(Text(signal, "instanceId"), out var instance) || Text(instance, "path") != Text(signal, "instancePath") || !signals.TryGetValue(Text(signal, "canonicalCellId"), out var cell) || CanonicalJson.Canonical(signal.GetProperty("type")) != CanonicalJson.Canonical(cell.GetProperty("type"))) throw Error("MapIdentity", "Instance/canonical cell mapping differs.");
        }
    }

    private static void Response(JsonElement r)
    {
        var signalRows = r.GetProperty("signals").EnumerateArray().ToArray();
        Unique(r.GetProperty("signals"), "storageId");
        var mapped = signalRows.ToDictionary(s => Text(s, "storageId"), StringComparer.Ordinal);
        foreach (var id in r.GetProperty("noPriorSignalIds").EnumerateArray()) if (!mapped.ContainsKey(id.GetString()!)) throw Error("QuerySource", "Missing prior state must name a selected source signal.");
        foreach (var record in r.GetProperty("records").EnumerateArray())
        {
            if (!mapped.TryGetValue(Text(record, "storageId"), out var signal)) throw Error("QuerySource", "Every record needs its bounded exact signal/source context.");
            var value = record.GetProperty("value"); var type = signal.GetProperty("type");
            if (Number(value,"width") != Number(type,"width") || Bool(value,"signed") != Bool(type,"signed") || Text(value,"domain") != Text(type,"domain")) throw Error("QueryType", "Response value differs from its exact source signal type.");
        }
        var c = r.GetProperty("coverage"); bool more = Bool(c, "hasMore"), page = Bool(c, "pageComplete"), selected = Bool(c, "selectionComplete"); int n = r.GetProperty("records").GetArrayLength();
        if (more != (c.GetProperty("nextCursor").ValueKind == JsonValueKind.String) || more && page || more && n == 0 || more && Text(c, "truncation") is not ("PageLimit" or "ByteLimit")) throw Error("Paging", "Honest finite continuation/completeness required.");
        if (n == 0 ? c.GetProperty("returnedFromTime").ValueKind != JsonValueKind.Null || c.GetProperty("returnedToTime").ValueKind != JsonValueKind.Null : c.GetProperty("returnedFromTime").ValueKind == JsonValueKind.Null || c.GetProperty("returnedToTime").ValueKind == JsonValueKind.Null) throw Error("Coverage", "Returned records and bounds differ.");
        bool identified = r.GetProperty("identity").ValueKind != JsonValueKind.Null;
        if (identified != (r.GetProperty("originalOutcome").ValueKind != JsonValueKind.Null) || identified != (r.GetProperty("originalGoalSatisfied").ValueKind != JsonValueKind.Null) || identified != (r.GetProperty("artifactGoalSatisfied").ValueKind != JsonValueKind.Null) || !identified && (signalRows.Length != 0 || n != 0 || r.GetProperty("capture").ValueKind != JsonValueKind.Null || r.GetProperty("receiptId").ValueKind != JsonValueKind.Null || r.GetProperty("contextReference").ValueKind != JsonValueKind.Null || r.GetProperty("exportReference").ValueKind != JsonValueKind.Null)) throw Error("OriginalOutcome", "Unadmitted operations cannot fabricate original run/artifact truth.");
        if (Text(r, "operationResult") == "Succeeded" && (!identified || !selected || !more && !page)) throw Error("Completeness", "Successful selection must be admitted and complete.");
        var positions = r.GetProperty("records").EnumerateArray().Select(x => x.GetProperty("position")).ToArray();
        foreach (var record in r.GetProperty("records").EnumerateArray())
        {
            var p = record.GetProperty("position"); var t = Time(p, "time");
            if (Text(record, "role") == "CarriedIn" ? t >= Time(c, "requestedFromTime") || !Bool(p, "isComplete") : t < Time(c, "requestedFromTime") || t > Time(c, "requestedToTime")) throw Error("Coverage", "Record role and original time contradict requested coverage.");
        }
        if (positions.Length > 0 && (Time(c, "returnedFromTime") != Time(positions[0], "time") || Time(c, "returnedToTime") != Time(positions[^1], "time"))) throw Error("Coverage", "Returned bounds differ from actual records.");
        for (int i = 1; i < positions.Length; i++) if (Number(positions[i], "frameOrdinal") < Number(positions[i-1], "frameOrdinal") || Number(positions[i], "frameOrdinal") == Number(positions[i-1], "frameOrdinal") && Number(positions[i], "sampleOrdinal") <= Number(positions[i-1], "sampleOrdinal")) throw Error("NativeOrder", "Response order/positions must be unique native order.");
        if (r.GetProperty("contextReference").ValueKind != JsonValueKind.Null) ReferenceKind(r.GetProperty("contextReference"), "assertionContext");
        if (r.GetProperty("exportReference").ValueKind != JsonValueKind.Null) ReferenceKind(r.GetProperty("exportReference"), "vcd");
    }

    private static void Context(JsonElement c)
    {
        if(c.TryGetProperty("originalAssertion",out var fact))
        {
            string[] fields=["origin","checkIdentity","selector","sourceResolution","originalOutcome","originalGoalSatisfied","originalCause","originalAssertion","joinState","references","assumptions","completion"];
            if(fields.Any(f=>!c.TryGetProperty(f,out _)))throw Error("AssertionContext","Complete original authority/join fields required.");
            bool joined=Text(c,"joinState")=="Joined";
            if(joined!=(c.GetProperty("actual").ValueKind==JsonValueKind.Object) || joined!=(c.GetProperty("missingReason").ValueKind==JsonValueKind.Null))throw Error("AssertionJoin","Exact trace join and absence reason differ.");
            string evaluation=Text(fact,"status") switch {"Passed"=>"Passed","Failed"=>"Failed",_=>"Unevaluated"};
            if(Text(c,"evaluationState")!=evaluation || CanonicalJson.Canonical(c.GetProperty("expected"))!=CanonicalJson.Canonical(fact.GetProperty("expected")) || Bool(c,"originalGoalSatisfied")!=(Text(c,"originalOutcome")=="Passed"))throw Error("AssertionFact","Original immutable evaluation/expectation/goal differs.");
            if(joined && (evaluation=="Unevaluated" || !Bool(c.GetProperty("actual").GetProperty("position"),"isComplete") || CanonicalJson.Canonical(c.GetProperty("actual").GetProperty("value"))!=CanonicalJson.Canonical(fact.GetProperty("actualValue"))))throw Error("AssertionJoin","Only exact complete original facts can be joined.");
            var selector=c.GetProperty("selector");
            if(Text(c,"sourceResolution")!=(Text(c,"sourceMode")=="CurrentCatalogVerified"?"CurrentDesignVerified":"FrozenDesignBound"))throw Error("SourceResolution","Original source mode and current/frozen design attestation differ.");
            if(Text(fact,"factOrigin")=="OriginalUnevaluatedSet" && (Text(fact,"status")!="Unevaluated" || fact.GetProperty("actualValue").ValueKind!=JsonValueKind.Null || fact.GetProperty("observedSelector").ValueKind!=JsonValueKind.Null))throw Error("AssertionAbsence","Original unevaluated IDs cannot become observed facts.");
            if(evaluation!="Unevaluated" && (fact.GetProperty("actualValue").ValueKind!=JsonValueKind.Object || fact.GetProperty("observedSelector").ValueKind!=JsonValueKind.Object || !Bool(fact.GetProperty("observedSelector"),"isComplete")))throw Error("AssertionFact","An evaluated original assertion requires its exact complete observed fact.");
            if(joined)
            {
                var actual=c.GetProperty("actual");var position=actual.GetProperty("position");
                if(Text(actual,"storageId")!=Text(selector,"storageId") || Text(position,"time")!=Text(selector,"time") || Number(position,"delta")!=Number(selector,"delta") || Text(position,"phase")!=Text(selector,"phase"))throw Error("AssertionJoin","Near-time/phase/storage observations cannot replace the exact original selector.");
            }
            bool identified=c.GetProperty("identity").ValueKind==JsonValueKind.Object;
            if(identified!=(c.GetProperty("receiptId").ValueKind==JsonValueKind.String) || !identified && (joined || c.GetProperty("window").ValueKind!=JsonValueKind.Null))throw Error("AssertionOrigin","No trace identity/window may be fabricated for an original-only context.");
            if(identified)
            {
                var identity=c.GetProperty("identity");var origin=c.GetProperty("origin");var checks=c.GetProperty("checkIdentity");
                foreach(var name in new[]{"ownerId","runId","attemptId","requestIdentity"})if(Text(origin,name)!=Text(identity,name))throw Error("AssertionOrigin","Trace and original assertion origin identities differ.");
                foreach(var name in new[]{"inputIdentity","checkPlanIdentity","checkSpecHash","goalHash","modelId","contentHash","sourceCatalogHash","runnerImplementationHash"})if(Text(checks,name)!=Text(identity,name))throw Error("AssertionIdentity","Trace and immutable original check/design context differ.");
            }
            var refs=c.GetProperty("references");ReferenceKind(refs.GetProperty("originalResult"),"originalRunResult");ReferenceKind(refs.GetProperty("originalInputs"),"originalInputs");
            foreach(var p in new[]{("sourceInstanceMap","sourceInstanceMap"),("nativeArchive","nativeArchive")})if(refs.GetProperty(p.Item1).ValueKind!=JsonValueKind.Null)ReferenceKind(refs.GetProperty(p.Item1),p.Item2);
        }
        else
        {
            bool missing=Text(c,"evaluationState")=="Unevaluated";
            if(c.GetProperty("identity").ValueKind!=JsonValueKind.Object || c.GetProperty("receiptId").ValueKind!=JsonValueKind.String || c.GetProperty("window").ValueKind!=JsonValueKind.Object || missing!=(c.GetProperty("actual").ValueKind==JsonValueKind.Null) || missing!=(c.GetProperty("missingReason").ValueKind!=JsonValueKind.Null))throw Error("AssertionContext","Legacy constructed context shape cannot fabricate origin authority.");
        }
        if ((c.GetProperty("excerpt").ValueKind == JsonValueKind.Null) != (c.GetProperty("excerptStartUtf16").ValueKind == JsonValueKind.Null) || Text(c, "sourceMode") == "ArtifactBoundHistorical" && c.GetProperty("excerpt").ValueKind != JsonValueKind.Null) throw Error("SourceContext", "Only explicitly verified current source excerpts are admitted.");
        if (c.GetProperty("excerpt").ValueKind == JsonValueKind.String)
        {
            int start = Number(c, "excerptStartUtf16"), length = Text(c, "excerpt").Length;
            if (length > 512 || start > Number(c.GetProperty("source"), "sourceUtf16Length") || length > Number(c.GetProperty("source"), "sourceUtf16Length") - start) throw Error("SourceContext", "Excerpt exceeds exact UTF-16 source bounds.");
        }
    }

    private static void Export(JsonElement e)
    {
        var options = e.GetProperty("options"); int scale = Number(options, "scaleFs");
        Unique(e.GetProperty("signals"), "storageId"); Unique(e.GetProperty("signals"), "vcdCode");
        foreach (var signal in e.GetProperty("signals").EnumerateArray())
            foreach (var component in signal.GetProperty("vcdPath").EnumerateArray().Select(x => x.GetString()!))
                if (component.Length is < 1 or > 128 || component.Any(c => c is < '!' or > '~' or '\\')) throw Error("VcdName", "Qualified bounded ASCII component required.");
        if (!e.GetProperty("signals").EnumerateArray().Select(x => Text(x, "storageId")).OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(options.GetProperty("signalIds").EnumerateArray().Select(x => x.GetString()!).OrderBy(x => x, StringComparer.Ordinal))) throw Error("VcdProjection", "Export signal map differs from selected identities.");
        if(e.TryGetProperty("nativeSignals",out var nativeSignals))
        {
            string[] fields=["sourceMode","nativeSignals","sourceInstanceMap","nativeArchive","omittedDimensions"];
            if(fields.Any(f=>!e.TryGetProperty(f,out _)))throw Error("VcdSource","Complete native source/projection linkage required.");
            Unique(nativeSignals,"storageId");
            if(!nativeSignals.EnumerateArray().Select(s=>Text(s,"storageId")).Order(StringComparer.Ordinal).SequenceEqual(options.GetProperty("signalIds").EnumerateArray().Select(s=>s.GetString()!).Order(StringComparer.Ordinal)))throw Error("VcdSource","Selected native source/type map differs from export options.");
            ReferenceKind(e.GetProperty("sourceInstanceMap"),"sourceInstanceMap");ReferenceKind(e.GetProperty("nativeArchive"),"nativeArchive");
        }
        var omitted = e.GetProperty("omittedFrameOrdinals").EnumerateArray().Select(x => x.GetInt32()).ToHashSet();
        int previousOrdinal = -1; UInt128 priorTime = 0; bool first = true;
        foreach (var f in e.GetProperty("selectedFrames").EnumerateArray())
        {
            UInt128 t = Time(f, "time"); int ordinal = Number(f, "frameOrdinal");
            if (t % (uint)scale != 0 || t / (uint)scale > 9223372036854775807 || !first && t <= priorTime || ordinal <= previousOrdinal || omitted.Contains(ordinal) || Text(f, "phase") is not ("StartupSettled" or "Settled")) throw Error("VcdProjection", "Exact qualified settled projection required.");
            first = false; priorTime = t; previousOrdinal = ordinal;
        }
        var accounted = omitted.Concat(e.GetProperty("selectedFrames").EnumerateArray().Select(x => Number(x, "frameOrdinal"))).OrderBy(x => x).ToArray();
        if (accounted.Length != Number(e, "sourceFrameCount") || accounted.Distinct().Count() != accounted.Length) throw Error("VcdProjection", "Every retained original frame must be selected or explicitly omitted.");
        if (!Bool(e, "projectionComplete") && !Bool(options, "allowPartial") && e.GetProperty("file").ValueKind != JsonValueKind.Null || Bool(e, "projectionComplete") && !Bool(e, "nativeCaptureComplete") || Text(e, "operationResult") == "Succeeded" && e.GetProperty("file").ValueKind == JsonValueKind.Null) throw Error("Completeness", "VCD publication/capture/projection claims contradict.");
        if (e.GetProperty("file").ValueKind != JsonValueKind.Null) ReferenceKind(e.GetProperty("file"), "vcd");
    }

    public static TraceDocument Capabilities()
    {
        string[] passive = ["capabilities", "describe", "validate"];
        string[] future = ["inspect", "capture", "query", "context", "export"];
        return Create(new { schema = "chdl.trace.capability.v1", profile = Profile, implementationHash = ImplementationHash,
            supportedSchemas = Names, operations = passive.Select(n => new { name = n, supported = true, executesNative = false, description = "Passive compiled contract metadata/validation." })
                .Concat(future.Select(n => new { name = n, supported = false, executesNative = false, description = "Contract defined; application implementation not yet available." })).ToArray(),
            limits = Policy, vcdProfile = "m07-vcd-settled-final-fs-v1", sourceModes = new[] { "CurrentCatalogVerified", "ArtifactBoundHistorical" },
            description = "Strict local contracts only. Metadata/parsing does not simulate, replay, read a checkout or attest owned artifacts." });
    }

    public static bool IsHash(string value) => value is not null && value.Length == 64 && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    public static void CheckPath(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > 512 || path.Contains('\\') || path.Contains(':') || path.Any(char.IsControl) || path.Split('/').Any(p => p is "" or "." or "..")) throw Error("LogicalPath", "Portable logical relative path required; no normalization is applied.");
    }
    private static void ReferenceKind(JsonElement reference, string kind) { if (Text(reference, "kind") != kind) throw Error("ReferenceKind", "Reference kind differs from its declared edge."); }
    private static void Unique(JsonElement array, string key) { if (array.EnumerateArray().Select(x => Text(x, key)).Distinct(StringComparer.Ordinal).Count() != array.GetArrayLength()) throw Error("DuplicateIdentity", "Logical identities must be unique."); }
    private static void Range(JsonElement value, string from, string to)
    {
        if (value.TryGetProperty(from, out var a) && a.ValueKind == JsonValueKind.String && value.TryGetProperty(to, out var b) && b.ValueKind == JsonValueKind.String && TraceTime.Parse(a.GetString()!).CompareTo(TraceTime.Parse(b.GetString()!)) > 0) throw Error("Window", "Closed range endpoints must be ordered.");
    }
    private static void IntRange(JsonElement value, string from, string to)
    {
        if (!value.TryGetProperty(from, out var a)) return;
        var b = value.GetProperty(to);
        if (a.ValueKind == JsonValueKind.Null ^ b.ValueKind == JsonValueKind.Null || a.ValueKind == JsonValueKind.Number && a.GetInt32() > b.GetInt32()) throw Error("Window", "Both ordered optional selector bounds required.");
    }
    private static string Text(JsonElement value, string key) => value.GetProperty(key).GetString()!;
    private static int Number(JsonElement value, string key) => value.GetProperty(key).GetInt32();
    private static bool Bool(JsonElement value, string key) => value.GetProperty(key).GetBoolean();
    private static UInt128 Time(JsonElement value, string key) => TraceTime.Parse(Text(value, key)).Femtoseconds;
    private static void CheckCancellation(CancellationToken token) { if (token.IsCancellationRequested) throw Error("Canceled", "Contract validation canceled.", TraceOperationResult.Canceled); }
    private static TraceContractException Error(string code, string message, TraceOperationResult outcome = TraceOperationResult.InvalidRequest) => new(code, message, outcome);
    private static TraceContractException ProtocolError(ProtocolContractException e) => Error(e.Code, e.Message, e.Code switch { "PayloadLimit" => TraceOperationResult.ResourceLimit, "Integrity" => TraceOperationResult.IntegrityMismatch, _ => TraceOperationResult.InvalidRequest });
}
