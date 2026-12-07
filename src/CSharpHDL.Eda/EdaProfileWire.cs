using System.Text.Json;
using CSharpHDL.Protocol;

namespace CSharpHDL.Eda;

/// <summary>Separate provisional input/report family. Never attests physical availability or timing.</summary>
public static class EdaProfileWire
{
    private static readonly JsonElement Schema = ReadSchema();
    public static JsonElement DescribeSchema() => Schema;
    public static EdaDocument Create(object payload) => Parse(CanonicalJson.Seal(CanonicalJson.Parse(JsonSerializer.Serialize(payload))).GetRawText());
    public static EdaDocument Parse(JsonElement value) => Parse(value.GetRawText());
    public static EdaDocument Parse(string json)
    {
        var root = CanonicalJson.Parse(json, EdaWire.MaxBytes);
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("schema", out var kind) || kind.ValueKind != JsonValueKind.String ||
            kind.GetString() is not ("chdl.eda.binding.v1" or "chdl.eda.requirements.v1" or "chdl.eda.profile-report.v1")) throw new EdaContractException("ProfileVersion", "Separate provisional profile v1 document required.");
        if (!ClosedJsonSchema.Matches(root, Schema, Schema)) throw new EdaContractException("ProfileShape", "Closed bounded profile document required.");
        CanonicalJson.VerifyIntegrity(root);
        if (kind.GetString() == "chdl.eda.profile-report.v1")
        {
            int count = root.GetProperty("diagnosticCount").GetInt32(), kept = root.GetProperty("diagnostics").GetArrayLength();
            bool truncated = root.GetProperty("diagnosticsTruncated").GetBoolean();
            int ports = root.GetProperty("bindingCount").GetInt32(), endpoints = root.GetProperty("endpointCount").GetInt32();
            int expectedPorts = root.GetProperty("declaredPortCount").GetInt32(), expectedEndpoints = root.GetProperty("declaredEndpointCount").GetInt32();
            if (count < kept || truncated != (count > kept) || ports != root.GetProperty("resolvedPorts").GetArrayLength() || endpoints != root.GetProperty("resolvedEndpoints").GetArrayLength() ||
                ports > expectedPorts || endpoints > expectedEndpoints || root.GetProperty("resolvedPorts").EnumerateArray().Select(x => x.GetString()).Distinct().Count() != ports ||
                root.GetProperty("resolvedEndpoints").EnumerateArray().Select(x => x.GetString()).Distinct().Count() != endpoints ||
                (root.GetProperty("outcome").GetString() == "ValidProvisional") != (count == 0) || count == 0 && (ports != expectedPorts || endpoints != expectedEndpoints))
                throw new EdaContractException("ProfileReport", "Report counts, truncation and provisional outcome do not reconcile.");
        }
        return new(root);
    }
    public static string InventoryHash(JsonElement timing)
    {
        var selectors = timing.GetProperty("selectors").EnumerateArray().Select(s => new { id = s.GetProperty("id").GetString(), expectedIds = s.GetProperty("expectedIds") });
        return CanonicalJson.Hash(CanonicalJson.Parse(JsonSerializer.Serialize(new { endpoints = timing.GetProperty("endpoints"), selectors, clockIds = timing.GetProperty("clockIds") })));
    }
    private static JsonElement ReadSchema()
    {
        using var stream = typeof(EdaProfileWire).Assembly.GetManifestResourceStream("EdaProfiles.v1.json") ?? throw new InvalidOperationException("EDA profile schema missing.");
        using var bytes = new MemoryStream(); stream.CopyTo(bytes); var value = CanonicalJson.Parse(bytes.ToArray(), 262144); ClosedJsonSchema.EnsureSupported(value); return value;
    }
}
