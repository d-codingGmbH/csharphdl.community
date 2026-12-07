using System.Text.Json;
using CSharpHDL.Protocol;

namespace CSharpHDL.Eda;

/// <summary>Trusted caller context, supplied outside wire data. Only the exact request is permitted.</summary>
public sealed record EdaHardwareAuthorization(string PermissionId, string RequestHash, long ExpiresUnixMs);

/// <summary>Passive explicit-action contracts. No process, target, file, lease or action store is opened.</summary>
public static class EdaHardwareWire
{
    public const int MaxBytes = 65536;
    private static readonly JsonElement Schema = ReadSchema();
    public static JsonElement DescribeSchema() => Schema;
    public static EdaDocument Create(object payload) => Parse(CanonicalJson.Seal(CanonicalJson.Parse(JsonSerializer.Serialize(payload))));
    public static EdaDocument Parse(JsonElement value) => Parse(value.GetRawText());
    public static EdaDocument Parse(string json)
    {
        var d = CanonicalJson.Parse(json, MaxBytes);
        if (d.ValueKind != JsonValueKind.Object || !d.TryGetProperty("schema", out var kind) || kind.ValueKind != JsonValueKind.String ||
            kind.GetString() is not ("chdl.eda.hardware.request.v1" or "chdl.eda.hardware.inventory.v1" or "chdl.eda.hardware.query.v1" or "chdl.eda.hardware.status.v1"))
            throw Error("HardwareVersion", "Separate hardware-action v1 document required.");
        if (!ClosedJsonSchema.Matches(d, Schema, Schema)) throw Error("HardwareShape", "Closed bounded hardware-action document required.");
        CanonicalJson.VerifyIntegrity(d);
        switch (S(d, "schema"))
        {
            case "chdl.eda.hardware.request.v1":
                bool measure = S(d, "operation") == "measure";
                if (measure != (d.GetProperty("measurement").ValueKind == JsonValueKind.Object)) throw Error("HardwareMeasurement", "Only measurement requests require a measurement setup.");
                var limits = d.GetProperty("limits");
                if (!measure && limits.GetProperty("maxSamples").GetInt32() != 0) throw Error("HardwareMeasurement", "Programming requests cannot request samples.");
                if (measure)
                {
                    var m = d.GetProperty("measurement");
                    Unique(m.GetProperty("channels").EnumerateArray().Select(x => x.GetString()!));
                    if (m.GetProperty("sampleCount").GetInt32() > limits.GetProperty("maxSamples").GetInt32()) throw Error("HardwareLimit", "Requested samples exceed the supplied bound.");
                    // Decimal arithmetic avoids overflowing exact picosecond durations.
                    decimal durationPs = decimal.Parse(S(m, "samplePeriodPs"), System.Globalization.CultureInfo.InvariantCulture) * m.GetProperty("sampleCount").GetInt32();
                    if (durationPs > limits.GetProperty("wallTimeMs").GetInt64() * 1000000000m) throw Error("HardwareLimit", "Sampling duration exceeds the operation wall bound.");
                }
                break;
            case "chdl.eda.hardware.inventory.v1":
                Unique(d.GetProperty("devices").EnumerateArray().Select(x => S(x, "candidateId")));
                Unique(d.GetProperty("devices").EnumerateArray().Select(x => S(x.GetProperty("target"), "deviceId")));
                Unique(d.GetProperty("artifacts").EnumerateArray().Select(x => S(x, "candidateId")));
                break;
            case "chdl.eda.hardware.status.v1": ValidateStatus(d); break;
        }
        return new(d);
    }

    /// <summary>The adapter must construct freshInventory from authenticated current devices/tools and actual artifact bytes.</summary>
    public static void ValidateBeforeEffect(EdaDocument request, EdaHardwareAuthorization suppliedPermission, EdaDocument freshInventory, long nowUnixMs)
    {
        Require(request, "request"); Require(freshInventory, "inventory");
        var r = request.Data;
        if (nowUnixMs < 0 || suppliedPermission.ExpiresUnixMs <= nowUnixMs || suppliedPermission.PermissionId != S(r, "permissionId") || suppliedPermission.RequestHash != request.Identity)
            throw Error("HardwarePermission", "The supplied trusted permission does not admit this exact current request.");
        ValidateSelection(request, freshInventory);
    }

    public static void ValidateSelection(EdaDocument request, EdaDocument inventory)
    {
        Require(request, "request"); Require(inventory, "inventory");
        var r = request.Data;
        if (S(r, "expectedInventoryHash") != inventory.Identity) throw Error("HardwareStaleInventory", "Candidate inventory changed; explicit reselection is required.");
        foreach (var item in new[] { ("devices", "deviceCandidateId", "target"), ("artifacts", "artifactCandidateId", "artifact") })
        {
            var selected = inventory.Data.GetProperty(item.Item1).EnumerateArray().Where(x => S(x, "candidateId") == S(r, item.Item2)).ToArray();
            if (selected.Length != 1) throw Error("HardwareSelection", "Select exactly one retained device and one retained artifact candidate.");
            if (CanonicalJson.Canonical(selected[0].GetProperty(item.Item3)) != CanonicalJson.Canonical(r.GetProperty(item.Item3)))
                throw Error("HardwareStaleBinding", "Selected device/tool/artifact/goal lineage differs from fresh inventory.");
        }
    }

    /// <summary>Returns no launch instruction. A durable executor must return the original action record on a match.</summary>
    public static void ValidateSameAction(EdaDocument acceptedRequest, EdaDocument repeatedRequest)
    {
        Require(acceptedRequest, "request"); Require(repeatedRequest, "request");
        if (S(acceptedRequest.Data, "actionId") != S(repeatedRequest.Data, "actionId")) throw Error("HardwareActionId", "Different action IDs denote separate explicitly permitted actions.");
        if (acceptedRequest.Identity != repeatedRequest.Identity) throw Error("HardwareDuplicateConflict", "An accepted action ID cannot be reused with changed content.");
    }

    public static void ValidateForRequest(EdaDocument reply, EdaDocument request)
    {
        Require(request, "request");
        if (reply.Schema is not ("chdl.eda.hardware.status.v1" or "chdl.eda.hardware.query.v1")) throw Error("HardwareOperation", "Status or query required.");
        var d = reply.Data; var r = request.Data;
        if (S(d, "actionId") != S(r, "actionId") || S(d, "requestHash") != request.Identity) throw Error("HardwareForeignAction", "Action and complete request identity must match.");
        if (reply.Schema == "chdl.eda.hardware.status.v1" && S(d, "operation") != S(r, "operation")) throw Error("HardwareOperation", "A measurement cannot become programming.");
        if (reply.Schema == "chdl.eda.hardware.status.v1" && S(d, "operation") == "measure" && S(d, "outcome") == "Succeeded" &&
            S(d, "programReceiptHash") != S(r.GetProperty("measurement"), "programReceiptHash"))
            throw Error("HardwareForeignReceipt", "Samples must retain the exact programming receipt selected by the measurement request.");
        if (reply.Schema == "chdl.eda.hardware.query.v1")
        {
            var limits = r.GetProperty("limits");
            if (d.GetProperty("limit").GetInt32() > limits.GetProperty("maxQueryItems").GetInt32() || d.GetProperty("maxBytes").GetInt32() > limits.GetProperty("maxQueryBytes").GetInt32())
                throw Error("HardwareQueryLimit", "Query exceeds the retained request limits.");
        }
    }

    /// <summary>Pure side-effect state model; terminal actions cannot be restarted or rewritten.</summary>
    public static void ValidateTransition(EdaDocument before, EdaDocument after, EdaDocument request)
    {
        Require(before, "status"); Require(after, "status"); ValidateForRequest(before, request); ValidateForRequest(after, request);
        string a = S(before.Data, "lifecycle"), b = S(after.Data, "lifecycle");
        if (before.Identity == after.Identity) return;
        if (a == "Completed" || a == b || a == "EffectStarted" && b != "Completed" || a == "Accepted" && b is not ("EffectStarted" or "Completed"))
            throw Error("HardwareTransition", "Only a forward lifecycle transition or exact repeated record is permitted.");
        if (a == "Accepted" && b == "Completed" && S(after.Data, "effect") != "NotStarted")
            throw Error("HardwareTransition", "The durable start boundary must precede a possible physical effect.");
        if (a == "EffectStarted" && S(after.Data, "effect") == "NotStarted")
            throw Error("HardwareUncertainEffect", "After the durable start boundary, interruption cannot establish no effect.");
    }

    private static void ValidateStatus(JsonElement d)
    {
        string life = S(d, "lifecycle"), outcome = S(d, "outcome"), effect = S(d, "effect"), operation = S(d, "operation");
        bool receipt = d.GetProperty("programReceiptHash").ValueKind == JsonValueKind.String;
        bool observation = d.GetProperty("observationArtifactHash").ValueKind == JsonValueKind.String;
        bool diagnostic = d.GetProperty("diagnosticCode").ValueKind == JsonValueKind.String;
        string verification = S(d, "verificationOutcome");
        if ((life == "Completed") == (outcome == "Pending") || (life == "Accepted" && effect != "NotStarted") || (life == "EffectStarted" && effect != "Possible"))
            throw Error("HardwareLifecycle", "Lifecycle, outcome and possible-effect boundary disagree.");
        if (life != "Completed" && (receipt || observation || diagnostic || verification != "NotEvaluated")) throw Error("HardwareLifecycle", "Live records cannot claim terminal evidence.");
        if (life == "Completed")
        {
            if (outcome == "Succeeded")
            {
                if (effect != "Confirmed" || diagnostic || operation == "program" && (!receipt || observation || verification != "NotEvaluated") || operation == "measure" && (!receipt || !observation))
                    throw Error("HardwareSuccess", "Success requires operation-specific receipts; programming never proves observed behavior.");
            }
            else if (!diagnostic || effect == "Confirmed" || receipt || observation || verification != "NotEvaluated" || outcome == "Rejected" && effect != "NotStarted" || outcome == "UnknownAfterInterruption" && effect != "Possible")
                throw Error("HardwareOutcome", "Non-success preserves its diagnostic and honest possible-effect state.");
        }
    }

    private static void Require(EdaDocument d, string kind)
    { if (d.Schema != "chdl.eda.hardware." + kind + ".v1") throw Error("HardwareOperation", "Expected hardware " + kind + " document."); }
    private static void Unique(IEnumerable<string> values)
    { var a = values.ToArray(); if (a.Distinct(StringComparer.Ordinal).Count() != a.Length) throw Error("HardwareAmbiguous", "Candidate IDs, physical device identities and channels must be unique."); }
    private static string S(JsonElement d, string key) => d.GetProperty(key).GetString()!;
    private static EdaContractException Error(string code, string message) => new(code, message);
    private static JsonElement ReadSchema()
    {
        using var stream = typeof(EdaHardwareWire).Assembly.GetManifestResourceStream("EdaHardware.v1.json") ?? throw new InvalidOperationException("Hardware schema missing.");
        using var bytes = new MemoryStream(); stream.CopyTo(bytes); var schema = CanonicalJson.Parse(bytes.ToArray(), MaxBytes); ClosedJsonSchema.EnsureSupported(schema); return schema;
    }
}
