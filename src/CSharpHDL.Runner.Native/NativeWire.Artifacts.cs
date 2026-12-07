using System.Globalization;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Protocol;
using CSharpHDL.Runtime;
using CSharpHDL.Traces;

namespace CSharpHDL.Runner.Native;

public static partial class NativeWire
{
    private static void Result(JsonElement value)
    {
        Fields(value, "schema operation contextIdentity ownerId runId inputIdentity capturePolicyIdentity operationResult nativeCompletion captureState execution goalEvaluated goalSatisfied mapIdentity archiveIdentity receiptId code message recordIntegrity");
        Owned(value); Operation(value); Choice(value,"operation","run","fixedClock"); Choice(value, "nativeCompletion", "Completed", "Failed", "Canceled"); CaptureState(value, "captureState");
        var execution=value.GetProperty("execution");
        if(Text(value,"operation")=="run")
        {if(execution.ValueKind!=JsonValueKind.Null)throw Error("Schema","Explicit event runs cannot invent fixed-clock execution fields.");}
        else
        {
            Fields(execution,"profile requestedRisingEdges completedRisingEdges completedHalfTransitions work");
            Equal(Text(execution,"profile"),FixedClockStreamOptions.ProfileId);
            int requested=Number(execution,"requestedRisingEdges",1,NativeConsumerLimits.MaximumClockEdges);
            int half=Number(execution,"completedHalfTransitions",0,2*requested),rising=Number(execution,"completedRisingEdges",0,requested);
            if(rising!=(half+1)/2||!execution.GetProperty("work").TryGetInt64(out long work)||work<0||work>1000000000)
                throw Error("Execution","Fixed-clock counters differ from the exact native horizon.");
            if(Text(value,"nativeCompletion")=="Completed"&&(half!=2*requested||rising!=requested))throw Error("Execution","Completed streaming requires the whole requested horizon.");
        }
        foreach (string field in new[] { "mapIdentity", "archiveIdentity" }) Hash(value, field); GuidId(value, "receiptId");
        if (Bool(value, "goalEvaluated") || value.GetProperty("goalSatisfied").ValueKind != JsonValueKind.Null)
            throw Error("Goal", "Unregistered model execution cannot invent assertion-goal evaluation.");
        if (Text(value, "operationResult") == "Succeeded" && Text(value, "nativeCompletion") != "Completed")
            throw Error("Completeness", "Successful execution requires actual native completion.");
    }
    private static void Receipt(JsonElement value)
    {
        Fields(value, "schema contextIdentity ownerId receiptId runId inputIdentity capturePolicyIdentity mapIdentity archiveIdentity resultIdentity publishedUtc expiresUtc recordIntegrity");
        Owned(value); GuidId(value, "receiptId"); foreach (string f in new[] { "mapIdentity", "archiveIdentity", "resultIdentity" }) Hash(value, f);
        DateTimeOffset Read(string field)
        {
            string text = Text(value, field, 64);
            if (!DateTimeOffset.TryParseExact(text, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) || t.Offset != TimeSpan.Zero || t.ToString("O", CultureInfo.InvariantCulture) != text)
                throw Error("Retention", "Canonical UTC retention time required."); return t;
        }
        var published = Read("publishedUtc"); var expires = Read("expiresUtc");
        if (expires <= published || expires - published > TimeSpan.FromHours(24)) throw Error("Retention", "Receipt retention must be positive and at most 24 hours.");
    }
    private static void Owned(JsonElement value)
    { Hash(value, "contextIdentity"); GuidId(value, "ownerId"); GuidId(value, "runId"); Hash(value, "inputIdentity"); Hash(value, "capturePolicyIdentity"); }
    private static void CaptureState(JsonElement value, string field) => Choice(value, field, "Complete", "Truncated", "Incomplete", "NotCaptured");
    private static void Operation(JsonElement value)
    {
        string name = Text(value, "operationResult");
        if (!Enum.GetNames<TraceOperationResult>().Contains(name, StringComparer.Ordinal)) throw Error("Schema", "Unknown operation outcome.");
        var result = Enum.Parse<TraceOperationResult>(name);
        NullableText(value, "code", 128); NullableText(value, "message", 4096);
        if (result == TraceOperationResult.Succeeded && (value.GetProperty("code").ValueKind != JsonValueKind.Null || value.GetProperty("message").ValueKind != JsonValueKind.Null))
            throw Error("Outcome", "A successful operation cannot carry an error diagnostic.");
        if (result != TraceOperationResult.Succeeded && value.GetProperty("code").ValueKind != JsonValueKind.String) throw Error("Outcome", "An unsuccessful operation requires its diagnostic code.");
    }

    private static void Archive(JsonElement value, CancellationToken token)
    {
        Fields(value, "schema contextIdentity ownerId runId inputIdentity capturePolicy capturePolicyIdentity signalIds capture frames recordIntegrity");
        Owned(value); CapturePolicy(value.GetProperty("capturePolicy"));
        if (Text(value, "capturePolicyIdentity") != CanonicalJson.Hash(value.GetProperty("capturePolicy"))) throw Error("Identity", "Capture policy hash differs.");
        Ids(value, "signalIds", NativeConsumerLimits.Signals, true);
        var selected = value.GetProperty("signalIds").EnumerateArray().Select(s => s.GetString()!).OrderBy(s => s, StringComparer.Ordinal).ToArray();
        var policy = value.GetProperty("capturePolicy");
        if (!selected.SequenceEqual(policy.GetProperty("signalIds").EnumerateArray().Select(s => s.GetString()!).OrderBy(s => s, StringComparer.Ordinal))) throw Error("CaptureSelection", "Archive selection differs from its exact capture policy.");
        CheckSize(value, Number(policy, "maxArchiveBytes", 1, NativeConsumerLimits.ArchiveBytes));
        var capture = value.GetProperty("capture"); Capture(capture);
        var frames = Rows(value, "frames", Math.Min(Number(policy, "maxFrames"), NativeConsumerLimits.Frames));
        int count = 0, previousOrdinal = -1; UInt128 previousTime = 0; var types = new Dictionary<string, string>(StringComparer.Ordinal);
        JsonElement first = default, last = default;
        foreach (var frame in frames.EnumerateArray())
        {
            Check(token); Fields(frame, "frameOrdinal time delta phase isComplete samples");
            int ordinal = Number(frame, "frameOrdinal"); UInt128 time = Time(frame, "time"); FramePosition(frame);
            if (ordinal != previousOrdinal + 1 || previousOrdinal >= 0 && time < previousTime) throw Error("NativeOrder", "Retained whole-frame prefixes require consecutive ordinals starting at zero and nondecreasing native time.");
            previousOrdinal = ordinal; previousTime = time; if (first.ValueKind == JsonValueKind.Undefined) first = frame; last = frame;
            int sampleOrdinal = -1; string? previousId = null; var sampleIds = new List<string>();
            foreach (var sample in Rows(frame, "samples", NativeConsumerLimits.Signals).EnumerateArray())
            {
                Check(token); Fields(sample, "sampleOrdinal storageId value"); int n = Number(sample, "sampleOrdinal"); Hash(sample, "storageId"); Value(sample.GetProperty("value"));
                string id = Text(sample, "storageId"), type = CanonicalJson.Canonical(sample.GetProperty("value"), "bits");
                if (n <= sampleOrdinal || previousId is not null && StringComparer.Ordinal.Compare(previousId, id) >= 0 || types.TryGetValue(id, out var old) && old != type)
                    throw Error("NativeOrder", "Original sample order and exact stable value types required.");
                sampleOrdinal = n; previousId = id; types[id] = type; sampleIds.Add(id);
                if (++count > Number(policy, "maxSamples") || count > NativeConsumerLimits.Samples) throw Error("ResourceLimit", "Capture exceeds its whole-sample cap.", TraceOperationResult.ResourceLimit);
            }
            if (!sampleIds.SequenceEqual(selected)) throw Error("CaptureSelection", "Every retained frame contains all selected whole logical values.");
            if (!Bool(frame, "isComplete") && Bool(capture, "nativeObservationComplete")) throw Error("Completeness", "Incomplete native frames cannot become complete observations.");
        }
        if (frames.GetArrayLength() != Number(capture, "frameCount") || count != Number(capture, "sampleCount")) throw Error("CaptureCount", "Capture counts must match exact retained frames and samples.");
        if (frames.GetArrayLength() != 0 && (Time(capture, "fromTime") != Time(first, "time") || Time(capture, "toTime") != Time(last, "time"))) throw Error("Coverage", "Retained bounds must match actual frames.");
        if (capture.GetProperty("cutoff").ValueKind == JsonValueKind.Object && frames.GetArrayLength() != 0 &&
            (Number(capture.GetProperty("cutoff"), "frameOrdinal") <= Number(last, "frameOrdinal") || Time(capture.GetProperty("cutoff"), "time") < Time(last, "time")))
            throw Error("Coverage", "Capture cutoff must follow retained original frames.");
    }
    private static void Capture(JsonElement value)
    {
        Fields(value, "state nativeObservationComplete retainedBytesComplete historyComplete frameCount sampleCount nativeFrameCount nativeSampleCount fromTime toTime nativeFromTime nativeToTime reason cutoff");
        CaptureState(value, "state"); string state = Text(value, "state"); bool native = Bool(value, "nativeObservationComplete"), retained = Bool(value, "retainedBytesComplete"), history = Bool(value, "historyComplete");
        int frames = Number(value, "frameCount", 0, NativeConsumerLimits.Frames), samples = Number(value, "sampleCount", 0, NativeConsumerLimits.Samples);
        if(!value.GetProperty("nativeFrameCount").TryGetInt64(out long nativeFrames)||nativeFrames<frames||
            !value.GetProperty("nativeSampleCount").TryGetInt64(out long nativeSamples)||nativeSamples<samples||
            nativeFrames>262144L*65536L||nativeSamples>262144L*65536L*8192L)
            throw Error("CaptureCount","Bounded native counters must include every retained frame/sample.");
        if(history&&(nativeFrames!=frames||nativeSamples<samples))throw Error("CaptureCount","Complete history cannot omit native frames.");
        bool bounds = OptionalRange(value, "fromTime", "toTime"), nativeBounds = OptionalRange(value, "nativeFromTime", "nativeToTime"); NullableText(value, "reason", 128);
        if (frames == 0 ? samples != 0 || bounds : !bounds || samples < frames) throw Error("Coverage", "Retained counts and exact time bounds differ.");
        if (state == "Complete" ? !native || !retained || !history || value.GetProperty("cutoff").ValueKind != JsonValueKind.Null || value.GetProperty("reason").ValueKind != JsonValueKind.Null : native && retained && history || value.GetProperty("reason").ValueKind != JsonValueKind.String)
            throw Error("Completeness", "Capture state contradicts independent completion axes.");
        if (history && !native || native && !nativeBounds || bounds && (!nativeBounds || Time(value, "fromTime") < Time(value, "nativeFromTime") || Time(value, "toTime") > Time(value, "nativeToTime")))
            throw Error("Coverage", "Capture history exceeds actual native observation coverage.");
        if (history && (!bounds || Time(value, "fromTime") != Time(value, "nativeFromTime") || Time(value, "toTime") != Time(value, "nativeToTime")))
            throw Error("Coverage", "Complete retained history must cover the exact native observation bounds.");
        if (state == "NotCaptured" && (frames != 0 || retained || history)) throw Error("Completeness", "NotCaptured cannot claim retained history.");
        var cutoff = value.GetProperty("cutoff");
        if (cutoff.ValueKind != JsonValueKind.Null)
        { Fields(cutoff, "frameOrdinal time reason"); Number(cutoff, "frameOrdinal"); Time(cutoff, "time"); Text(cutoff, "reason", 128); }
    }
    private static void FramePosition(JsonElement frame)
    { Number(frame, "frameOrdinal"); Time(frame, "time"); Number(frame, "delta"); Choice(frame, "phase", Enum.GetNames<RuntimePhase>()); Bool(frame, "isComplete"); }

    private static void Response(JsonElement value, CancellationToken token)
    {
        Fields(value, "schema operation operationResult code message contextIdentity receiptId runId signals records coverage capture released recordIntegrity");
        Choice(value, "operation", "run", "fixedClock", "query", "navigate", "cleanup"); Operation(value);
        bool contextBound = NullableHash(value, "contextIdentity"), identified = NullableGuid(value, "receiptId");
        if (NullableGuid(value, "runId") != identified || identified && !contextBound) throw Error("Identity", "Owned run/receipt identities must be present together and bind an exact context.");
        var signals = Rows(value, "signals", NativeConsumerLimits.QuerySignals); var records = Rows(value, "records", NativeConsumerLimits.QueryRecords);
        var mapped = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var signal in signals.EnumerateArray()) { Signal(signal); if (!mapped.TryAdd(Text(signal, "storageId"), signal)) throw Error("DuplicateIdentity", "Query signals must be unique."); }
        foreach (var record in records.EnumerateArray())
        {
            Check(token); Fields(record, "storageId role position value"); Hash(record, "storageId"); Choice(record, "role", "CarriedIn", "InWindow");
            var position = record.GetProperty("position"); Fields(position, "frameOrdinal sampleOrdinal time delta phase isComplete"); FramePosition(position); Number(position, "sampleOrdinal"); Value(record.GetProperty("value"));
            if (!mapped.TryGetValue(Text(record, "storageId"), out var signal) || CanonicalJson.Canonical(signal.GetProperty("type")) != CanonicalJson.Canonical(record.GetProperty("value"), "bits"))
                throw Error("QueryType", "Every record retains its exact selected logical signal and type.");
        }
        if (!identified && (signals.GetArrayLength() != 0 || records.GetArrayLength() != 0 || value.GetProperty("coverage").ValueKind != JsonValueKind.Null || value.GetProperty("capture").ValueKind != JsonValueKind.Null))
            throw Error("Identity", "Unadmitted operations cannot invent original artifact data.");
        string operation = Text(value, "operation"); bool succeeded = Text(value, "operationResult") == "Succeeded";
        if (operation == "query" && succeeded)
        {
            if (!identified || mapped.Count == 0 || value.GetProperty("released").ValueKind != JsonValueKind.Null) throw Error("Coverage", "Successful queries require exact admitted complete selection.");
            Capture(value.GetProperty("capture")); Equal(Text(value.GetProperty("capture"), "state"), "Complete", "Completeness");
            var coverage = value.GetProperty("coverage"); Fields(coverage, "selectionComplete requestedFromTime requestedToTime returnedFromTime returnedToTime noPriorSignalIds");
            if (!Bool(coverage, "selectionComplete")) throw Error("Completeness", "This adapter supports complete-only bounded queries.");
            Range(coverage, "requestedFromTime", "requestedToTime"); bool returned = OptionalRange(coverage, "returnedFromTime", "returnedToTime");
            if (Time(coverage, "requestedFromTime") < Time(value.GetProperty("capture"), "nativeFromTime") || Time(coverage, "requestedToTime") > Time(value.GetProperty("capture"), "nativeToTime"))
                throw Error("Coverage", "Complete query windows must remain within actually captured native coverage.");
            Ids(coverage, "noPriorSignalIds", NativeConsumerLimits.QuerySignals);
            if (records.GetArrayLength() == 0 ? returned : !returned) throw Error("Coverage", "Returned records and bounds differ.");
            foreach (var id in coverage.GetProperty("noPriorSignalIds").EnumerateArray()) if (!mapped.ContainsKey(id.GetString()!)) throw Error("QuerySource", "Missing prior state must name a selected logical signal.");
            UInt128? first = null, last = null; var carried = new HashSet<string>(StringComparer.Ordinal); var positions = new HashSet<string>(StringComparer.Ordinal);
            foreach (var record in records.EnumerateArray())
            {
                var position = record.GetProperty("position"); UInt128 time = Time(position, "time");
                if (Text(record, "role") == "CarriedIn" ? time >= Time(coverage, "requestedFromTime") || !carried.Add(Text(record, "storageId")) : time < Time(coverage, "requestedFromTime") || time > Time(coverage, "requestedToTime")) throw Error("Window", "Query record role differs from its exact original position.");
                string identity = Text(record, "storageId") + "/" + Number(position, "frameOrdinal") + "/" + Number(position, "sampleOrdinal");
                if (!positions.Add(identity)) throw Error("NativeOrder", "A query cannot duplicate original sample positions.");
                first = !first.HasValue || time < first ? time : first; last = !last.HasValue || time > last ? time : last;
            }
            if (first.HasValue && (Time(coverage, "returnedFromTime") != first || Time(coverage, "returnedToTime") != last)) throw Error("Coverage", "Returned bounds differ from actual records.");
            var noPrior = coverage.GetProperty("noPriorSignalIds").EnumerateArray().Select(id => id.GetString()!).ToHashSet(StringComparer.Ordinal);
            if (noPrior.Any(carried.Contains) || mapped.Keys.Any(id => !carried.Contains(id) && !noPrior.Contains(id)))
                throw Error("Coverage", "Carried-in and no-prior signals must be the exact disjoint partition of the selected signals.");
        }
        else
        {
            if (signals.GetArrayLength() != 0 || records.GetArrayLength() != 0 || value.GetProperty("coverage").ValueKind != JsonValueKind.Null || value.GetProperty("capture").ValueKind != JsonValueKind.Null)
                throw Error("Outcome", "Nonquery or unsuccessful responses cannot publish a successful partial selection.");
            if (operation == "cleanup" && succeeded)
            { if (!identified || !Bool(value, "released")) throw Error("Outcome", "Successful cleanup releases an exact owned receipt."); }
            else if (value.GetProperty("released").ValueKind != JsonValueKind.Null) throw Error("Outcome", "Only successful cleanup reports released ownership.");
            if (operation is "navigate" or "run" or "fixedClock" && succeeded) throw Error("Schema", "Successful navigation and execution use their explicit primary document.");
        }
    }

    private static void Signal(JsonElement signal)
    {
        Fields(signal, "storageId key instanceId instancePath kind canonicalCellId typeId type aggregateId memberPath index originId contextIds bindingIds source");
        foreach (string f in new[] { "storageId", "instanceId", "canonicalCellId", "typeId", "aggregateId", "originId" }) Hash(signal, f);
        Text(signal, "key", 16384); TraceWire.CheckPath(Text(signal, "instancePath")); Choice(signal, "kind", "Input", "Output", "Signal", "Register"); Type(signal.GetProperty("type"));
        if (signal.GetProperty("memberPath").ValueKind != JsonValueKind.String || signal.GetProperty("memberPath").GetString()!.Length > 4096) throw Error("Schema", "Bounded member path required.");
        if (signal.GetProperty("index").ValueKind != JsonValueKind.Null) Number(signal, "index", 0, 255);
        Ids(signal, "contextIds", 128); Ids(signal, "bindingIds", 100000); Source(signal.GetProperty("source"));
    }
    private static void Navigation(JsonElement value)
    {
        Fields(value, "schema operationResult code message contextIdentity receiptId runId instanceId targetKind targetId sourceRole source contextIds bindingIds selection recordIntegrity");
        Operation(value); Equal(Text(value, "operationResult"), "Succeeded"); Hash(value, "contextIdentity"); GuidId(value, "receiptId"); GuidId(value, "runId");
        Hash(value, "instanceId"); Hash(value, "targetId"); Choice(value, "targetKind", "element", "context", "generated"); Choice(value,"sourceRole","Original","Decoder","Host","Documentation"); Source(value.GetProperty("source"));
        Ids(value, "contextIds", 128); Ids(value, "bindingIds", 100000);
        var selection = value.GetProperty("selection"); Fields(selection, "selectedTextHash excerpt excerptComplete generation"); Hash(selection, "selectedTextHash");
        if (!selection.GetProperty("generation").TryGetInt64(out long generation) || generation < 0) throw Error("Schema", "Nonnegative current workspace generation required.");
        var excerpt = selection.GetProperty("excerpt"); if (excerpt.ValueKind != JsonValueKind.String || excerpt.GetString()!.Length > NativeConsumerLimits.SourceExcerptUtf16) throw Error("ResourceLimit", "Source excerpt exceeds its UTF-16 cap.", TraceOperationResult.ResourceLimit);
        string text = excerpt.GetString()!; int length = Number(value.GetProperty("source"), "length"); bool complete = Bool(selection, "excerptComplete");
        if (complete != (length <= NativeConsumerLimits.SourceExcerptUtf16) || complete && (text.Length != length || IrIdentity.Hash(text) != Text(selection, "selectedTextHash")) || !complete && (length <= text.Length || text.Length == 0))
            throw Error("SourceSelection", "Exact full selection hash and honest bounded excerpt required.");
    }
    private static bool OptionalRange(JsonElement value, string from, string to)
    {
        bool a = value.GetProperty(from).ValueKind != JsonValueKind.Null, b = value.GetProperty(to).ValueKind != JsonValueKind.Null;
        if (a != b) throw Error("Coverage", "Optional exact time bounds must appear together."); if (a) Range(value, from, to); return a;
    }
    private static string? NullableText(JsonElement value, string field, int max)
        => value.GetProperty(field).ValueKind == JsonValueKind.Null ? null : Text(value, field, max);
    private static bool NullableHash(JsonElement value, string field)
    { if (value.GetProperty(field).ValueKind == JsonValueKind.Null) return false; Hash(value, field); return true; }
    private static bool NullableGuid(JsonElement value, string field)
    { if (value.GetProperty(field).ValueKind == JsonValueKind.Null) return false; GuidId(value, field); return true; }
}
