using System.Text.Json;
using CSharpHDL.Protocol;
using CSharpHDL.Runtime;
using CSharpHDL.Model;
using CSharpHDL.Traces;

namespace CSharpHDL.Runner.Clocked;

/// <summary>Explicit closed M30 formats. Existing M17/legacy wire readers are unchanged.</summary>
public static class ClockedWire
{
    public const string RunRequestSchema = "chdl.runner.m30.request.v1", RunReplySchema = "chdl.runner.m30.reply.v1",
        TraceRequestSchema = "chdl.trace.m30.request.v1", TraceReplySchema = "chdl.trace.m30.reply.v1", ArchiveSchema = "chdl.trace.m30.archive.v1";
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static ClockedDocument ParseRequest(string json)
    {
        var value = CanonicalJson.Parse(json, ClockedConsumerLimits.RequestBytes);
        if (value.ValueKind != JsonValueKind.Object) throw Error("ClosedShape", "An M30 request must be an object.");
        string schema = Text(value, "schema", 64), operation = Text(value, "operation", 16);
        if (schema == RunRequestSchema && operation == "run")
        {
            Fields(value, "schema requestId operation contextIdentity inputSeeds events signalIds maxFrames maxArchiveBytes");
            foreach (var seed in Rows(value, "inputSeeds", ClockedConsumerLimits.Signals))
            { Fields(seed, "storageId bits"); Hash(seed, "storageId"); Bits(seed); }
            foreach (var item in Rows(value, "events", 8192))
            { Fields(item, "id time targetId bits"); Text(item, "id", 128); Time(item, "time"); Hash(item, "targetId"); Bits(item); }
            Ids(value, "signalIds", ClockedConsumerLimits.Signals, true);
            Number(value, "maxFrames", 1, ClockedConsumerLimits.Frames); Number(value, "maxArchiveBytes", 1, ClockedConsumerLimits.ArchiveBytes);
        }
        else if (schema == TraceRequestSchema && operation == "query")
        {
            Fields(value, "schema requestId operation contextIdentity receiptId instanceId domainId clockId signalIds time delta phase maxBytes");
            Text(value, "receiptId", 128); Hash(value, "instanceId"); Hash(value, "domainId"); Hash(value, "clockId");
            Ids(value, "signalIds", ClockedConsumerLimits.QuerySignals, true); Time(value, "time"); Number(value, "delta", 0, 64);
            Phase(value);
            Number(value, "maxBytes", 1, ClockedConsumerLimits.ReplyBytes);
        }
        else if (schema == TraceRequestSchema && operation == "cleanup")
        { Fields(value, "schema requestId operation contextIdentity receiptId"); Text(value, "receiptId", 128); }
        else throw Error("SchemaVersion", "The schema/operation is outside the explicit M30 profile.", "Unsupported");
        Text(value, "requestId", 128); Hash(value, "contextIdentity");
        return new(value);
    }

    public static ClockedDocument RunRequest(string requestId, string contextIdentity, object[] inputSeeds, object[] events,
        IEnumerable<string> signalIds, int maxFrames = ClockedConsumerLimits.Frames, int maxArchiveBytes = ClockedConsumerLimits.ArchiveBytes)
        => ParseRequest(JsonSerializer.Serialize(new { schema = RunRequestSchema, requestId, operation = "run", contextIdentity,
            inputSeeds, events, signalIds = signalIds.ToArray(), maxFrames, maxArchiveBytes }, Options));

    public static ClockedDocument QueryRequest(string requestId, string contextIdentity, string receiptId, string instanceId,
        string domainId, string clockId, IEnumerable<string> signalIds, RuntimeTime time, int delta, RuntimePhase phase,
        int maxBytes = ClockedConsumerLimits.ReplyBytes)
        => ParseRequest(JsonSerializer.Serialize(new { schema = TraceRequestSchema, requestId, operation = "query", contextIdentity, receiptId,
            instanceId, domainId, clockId, signalIds = signalIds.ToArray(), time = time.ToString(), delta, phase = phase.ToString(), maxBytes }, Options));

    public static ClockedDocument CleanupRequest(string requestId, string contextIdentity, string receiptId)
        => ParseRequest(JsonSerializer.Serialize(new { schema = TraceRequestSchema, requestId, operation = "cleanup", contextIdentity, receiptId }, Options));

    public static ClockedDocument ParseReply(string json)
    {
        var value = CanonicalJson.Parse(json, ClockedConsumerLimits.ReplyBytes);
        Fields(value, "schema requestId operation outcome code message contextIdentity receiptId data");
        string operation = Text(value, "operation", 16), schema = Text(value, "schema", 64), outcome = Text(value, "outcome", 32);
        if (operation is not ("run" or "query" or "cleanup") || schema != (operation == "run" ? RunReplySchema : TraceReplySchema)) throw Error("SchemaVersion", "The reply schema and operation must select M30.");
        if (!Enum.GetNames<TraceOperationResult>().Contains(outcome, StringComparer.Ordinal)) throw Error("Outcome", "The operation outcome is unknown.");
        Text(value, "requestId", 128);
        if (value.GetProperty("contextIdentity").ValueKind != JsonValueKind.Null) Hash(value, "contextIdentity");
        if (value.GetProperty("receiptId").ValueKind != JsonValueKind.Null) Text(value, "receiptId", 128);
        if (outcome != "Succeeded")
        {
            Text(value, "code", 128); Text(value, "message", 4096);
            if (value.GetProperty("data").ValueKind != JsonValueKind.Null) throw Error("Outcome", "A failure cannot publish successful data.");
            return new(value);
        }
        if (value.GetProperty("code").ValueKind != JsonValueKind.Null || value.GetProperty("message").ValueKind != JsonValueKind.Null) throw Error("Outcome", "Successful operations have no failure diagnostic.");
        Hash(value, "contextIdentity"); Text(value, "receiptId", 128); var data = value.GetProperty("data");
        if (operation == "run")
        {
            Fields(data, "nativeCompletion goalEvaluated goalSatisfied inputIdentity archiveIdentity frameCount signalCount sourceGeneration");
            if (Text(data, "nativeCompletion") != "Completed" || data.GetProperty("goalEvaluated").ValueKind != JsonValueKind.False || data.GetProperty("goalSatisfied").ValueKind != JsonValueKind.Null)
                throw Error("Outcome", "Native execution does not establish goal success.");
            Hash(data, "inputIdentity"); Hash(data, "archiveIdentity"); Number(data, "frameCount", 1, ClockedConsumerLimits.Frames); Number(data, "signalCount", 1, ClockedConsumerLimits.Signals);
            if (data.GetProperty("sourceGeneration").ValueKind != JsonValueKind.Number || !data.GetProperty("sourceGeneration").TryGetInt64(out long generation) || generation < 0) throw Error("Generation", "A nonnegative source generation is required.");
        }
        else if (operation == "query")
        {
            Fields(data, "instanceId domainId clockId time delta phase domainActive activeDomainIds frameOrdinal values");
            Hash(data, "instanceId"); string domain = Hash(data, "domainId"); Hash(data, "clockId"); Time(data, "time"); Number(data, "delta", 0, 64); Phase(data);
            var active = Ids(data, "activeDomainIds", 64, false);
            if (data.GetProperty("domainActive").ValueKind != (active.Contains(domain, StringComparer.Ordinal) ? JsonValueKind.True : JsonValueKind.False)) throw Error("DomainState", "Active domain data must match the selected domain flag.");
            Number(data, "frameOrdinal", 0, ClockedConsumerLimits.Frames - 1);
            var values = Rows(data, "values", ClockedConsumerLimits.QuerySignals).ToArray();
            if (values.Length == 0 || values.Select(s => Hash(s, "storageId")).Distinct(StringComparer.Ordinal).Count() != values.Length) throw Error("Identity", "The selected values require unique actual identities.");
            foreach (var sample in values) Sample(sample);
        }
        else { Fields(data, "released"); if (data.GetProperty("released").ValueKind != JsonValueKind.True) throw Error("Release", "Successful cleanup must release the owned run."); }
        return new(value);
    }

    public static ClockedDocument ParseArchive(string json)
    {
        var value = CanonicalJson.Parse(json, ClockedConsumerLimits.ArchiveBytes);
        Fields(value, "schema contextIdentity receiptId inputIdentity nativeCompletion complete signalIds frames recordIntegrity");
        if (Text(value, "schema") != ArchiveSchema || Text(value, "nativeCompletion") != "Completed" || value.GetProperty("complete").ValueKind != JsonValueKind.True) throw Error("Completeness", "Only complete M30 native archives are supported.");
        Hash(value, "contextIdentity"); Text(value, "receiptId", 128); Hash(value, "inputIdentity");
        var integrity = value.GetProperty("recordIntegrity"); Fields(integrity, "algorithm payloadHash"); Hash(integrity, "payloadHash");
        if (Text(integrity, "algorithm") != "sha256") throw Error("Integrity", "SHA-256 record integrity is required.");
        CanonicalJson.VerifyIntegrity(value); var ids = Ids(value, "signalIds", ClockedConsumerLimits.Signals, true);
        if (!ids.SequenceEqual(ids.Order(StringComparer.Ordinal))) throw Error("Order", "Archive selection is in canonical identity order.");
        var frames = Rows(value, "frames", ClockedConsumerLimits.Frames).ToArray(); int ordinal = 0, samples = 0; UInt128 previous = 0;
        if (frames.Length == 0) throw Error("Completeness", "A completed run has startup observations.");
        foreach (var frame in frames)
        {
            Fields(frame, "ordinal time delta phase complete activeDomainIds clockIds samples");
            if (Number(frame, "ordinal", 0, ClockedConsumerLimits.Frames - 1) != ordinal++) throw Error("Order", "Frame ordinals must be complete and consecutive.");
            var time = Time(frame, "time"); if (time.Femtoseconds < previous) throw Error("Order", "Native virtual time cannot regress."); previous = time.Femtoseconds;
            Number(frame, "delta", 0, 64); Phase(frame);
            if (frame.GetProperty("complete").ValueKind != JsonValueKind.True) throw Error("Completeness", "Incomplete native frames cannot be successful history.");
            Ids(frame, "activeDomainIds", 64, false); Ids(frame, "clockIds", 2, true);
            var rows = Rows(frame, "samples", ClockedConsumerLimits.Signals).ToArray();
            if (!rows.Select(s => Hash(s, "storageId")).SequenceEqual(ids) || rows.Length > ClockedConsumerLimits.Samples - samples) throw Error("Completeness", "Every frame must retain the exact complete selected signal set.");
            samples += rows.Length; foreach (var sample in rows) Sample(sample);
        }
        return new(value);
    }

    private static void Phase(JsonElement value)
    { if (!Enum.GetNames<RuntimePhase>().Contains(Text(value, "phase", 32), StringComparer.Ordinal)) throw Error("Phase", "An exact native phase is required."); }
    private static void Sample(JsonElement sample)
    {
        Fields(sample, "storageId width signed domain bits"); Hash(sample, "storageId"); int width = Number(sample, "width", 1, 4096);
        string bits = Text(sample, "bits", 4096); Bits(sample);
        if (bits.Length != width || sample.GetProperty("signed").ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
            !Enum.TryParse<IrDomain>(Text(sample, "domain", 32), out var domain) || !Enum.GetNames<IrDomain>().Contains(Text(sample, "domain", 32), StringComparer.Ordinal) || domain == IrDomain.Predicate ||
            domain != IrDomain.Bits4 && (width != 1 || sample.GetProperty("signed").GetBoolean())) throw Error("Value", "A sample must retain its exact logical type and bits.");
    }

    internal static ClockedDocument Reply(string requestId, string operation, string outcome, string? code, string? message,
        string? contextIdentity, string? receiptId, object? data)
    {
        var value = JsonSerializer.SerializeToElement(new { schema = operation == "run" ? RunReplySchema : TraceReplySchema,
            requestId, operation, outcome, code, message, contextIdentity, receiptId, data }, Options);
        string json = CanonicalJson.Canonical(value);
        if (System.Text.Encoding.UTF8.GetByteCount(json) > ClockedConsumerLimits.ReplyBytes) throw Error("ReplyLimit", "The complete response exceeds its byte limit.", "ResourceLimit");
        return ParseReply(json);
    }

    internal static ClockedDocument Archive(string contextIdentity, string receiptId, string inputIdentity,
        string[] signalIds, IEnumerable<object> frames, int maximumBytes)
    {
        var value = JsonSerializer.SerializeToElement(new { schema = ArchiveSchema, contextIdentity, receiptId, inputIdentity,
            nativeCompletion = "Completed", complete = true, signalIds, frames = frames.ToArray() }, Options);
        var fields = value.EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);
        fields.Add("recordIntegrity", JsonSerializer.SerializeToElement(new { algorithm = "sha256", payloadHash = CanonicalJson.Hash(value) }));
        var sealedValue = JsonSerializer.SerializeToElement(fields); string json = CanonicalJson.Canonical(sealedValue);
        if (System.Text.Encoding.UTF8.GetByteCount(json) > maximumBytes) throw Error("ArchiveLimit", "The complete archive exceeds its byte limit.", "ResourceLimit");
        return ParseArchive(json);
    }

    internal static void Fields(JsonElement value, string fields)
    {
        var expected = fields.Split(' ').Order(StringComparer.Ordinal);
        if (value.ValueKind != JsonValueKind.Object || !value.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).SequenceEqual(expected))
            throw Error("ClosedShape", "The operation requires the exact closed field set.");
    }
    internal static string Text(JsonElement value, string name, int maximum = 4096)
    {
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(name, out var item) || item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 } text || text.Length > maximum || text.Any(char.IsControl))
            throw Error("Text", "A bounded nonempty text field is required: " + name);
        return text;
    }
    internal static string Hash(JsonElement value, string name)
    {
        string text = Text(value, name, 64);
        if (text.Length != 64 || text.Any(c => !(c is >= '0' and <= '9' or >= 'a' and <= 'f'))) throw Error("Identity", "An exact lowercase SHA-256 identity is required.");
        return text;
    }
    internal static int Number(JsonElement value, string name, int minimum, int maximum)
    {
        if (!value.TryGetProperty(name, out var item) || item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out int result) || result < minimum || result > maximum)
            throw Error("Limit", "An exact integer is outside its bound: " + name);
        return result;
    }
    internal static JsonElement.ArrayEnumerator Rows(JsonElement value, string name, int maximum)
    {
        if (!value.TryGetProperty(name, out var rows) || rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > maximum)
            throw Error("Rows", "An array exceeds its finite envelope: " + name);
        return rows.EnumerateArray();
    }
    internal static string[] Ids(JsonElement value, string name, int maximum, bool nonempty)
    {
        var result = Rows(value, name, maximum).Select(item => item.ValueKind == JsonValueKind.String ? item.GetString()! : "").ToArray();
        if (nonempty && result.Length == 0 || result.Distinct(StringComparer.Ordinal).Count() != result.Length ||
            result.Any(id => id.Length != 64 || id.Any(c => !(c is >= '0' and <= '9' or >= 'a' and <= 'f'))))
            throw Error("Identity", "A unique bounded array of actual identities is required: " + name);
        return result;
    }
    internal static RuntimeTime Time(JsonElement value, string name)
    {
        string text = Text(value, name, 39); RuntimeTime result = RuntimeTime.Parse(text);
        if (result.ToString() != text) throw Error("Time", "Times require canonical exact integer femtoseconds.");
        return result;
    }
    private static void Bits(JsonElement value)
    { if (Text(value, "bits", 4096).Any(c => c is not ('0' or '1' or 'X' or 'Z'))) throw Error("Value", "Exact 01XZ bits are required."); }
    internal static ClockedContractException Error(string code, string message, string outcome = "InvalidRequest") => new(code, message, outcome);
}
