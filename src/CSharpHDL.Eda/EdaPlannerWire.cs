using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CSharpHDL.Protocol;

namespace CSharpHDL.Eda;

public static class EdaPlannerWire
{
    private static readonly JsonElement Schema = Read();
    public static EdaDocument Create(object data) => Parse(CanonicalJson.Seal(CanonicalJson.Parse(JsonSerializer.Serialize(data))).GetRawText());
    public static EdaDocument Parse(JsonElement value) => Parse(value.GetRawText());
    public static EdaDocument Parse(string json)
    {
        var d = CanonicalJson.Parse(json, EdaWire.MaxBytes);
        if (d.ValueKind != JsonValueKind.Object || !d.TryGetProperty("schema", out var s) || s.ValueKind != JsonValueKind.String || s.GetString() is not ("chdl.eda.offline-request.v1" or "chdl.eda.offline-plan.v1"))
            throw new EdaContractException("PlannerVersion", "Separate offline planner v1 record required.");
        if (!ClosedJsonSchema.Matches(d, Schema, Schema)) throw new EdaContractException("PlannerShape", "Closed bounded offline planner record required.");
        CanonicalJson.VerifyIntegrity(d);
        if (s.GetString() == "chdl.eda.offline-plan.v1")
        {
            var plan = EdaWire.Parse(d.GetProperty("plan"));
            if (d.GetProperty("planHash").GetString() != plan.Identity || plan.Data.GetProperty("profileState").GetString() == "Qualified") throw new EdaContractException("PlannerQualification", "Offline provisional plan identity/state differs.");
            var stages = d.GetProperty("stages").EnumerateArray().ToArray(); var expected = plan.Data.GetProperty("stages").EnumerateArray().ToArray();
            if (stages.Length != expected.Length) throw new EdaContractException("PlannerStages", "Vector/stage inventory differs.");
            for (int i = 0; i < stages.Length; i++)
            {
                foreach (string field in new[] { "id", "toolId", "toolHash" }) if (stages[i].GetProperty(field).GetString() != expected[i].GetProperty(field).GetString()) throw new EdaContractException("PlannerStages", "Vector/tool/stage differs from the sealed plan.");
                if (stages[i].GetProperty("constraintsHash").GetString() != plan.Data.GetProperty("context").GetProperty("constraintsHash").GetString() ||
                    CanonicalJson.Canonical(stages[i].GetProperty("expectedOutputs")) != CanonicalJson.Canonical(expected[i].GetProperty("expectedOutputs"))) throw new EdaContractException("PlannerStages", "Vector constraints/output set differs.");
            }
            var files = d.GetProperty("files").EnumerateArray().ToArray();
            if (files.Select(f => f.GetProperty("logicalPath").GetString()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Length) throw new EdaContractException("PlannerFile", "Generated file identities collide.");
            foreach (var file in files)
            {
                EdaOfflinePlanner.CheckPath(file.GetProperty("logicalPath").GetString()!);
                var bytes = Encoding.UTF8.GetBytes(file.GetProperty("content").GetString()!);
                if (bytes.Length != file.GetProperty("bytes").GetInt32() || HashText(file.GetProperty("content").GetString()!) != file.GetProperty("sha256").GetString()) throw new EdaContractException("PlannerFile", "Generated file bytes/hash differ from content.");
            }
            var reasons = d.GetProperty("blockedReasons").EnumerateArray().Select(x => x.GetString()).ToArray();
            if (reasons.Distinct().Count() != reasons.Length || !reasons.Contains("board-unverified") || !reasons.Contains("tool-profile-unverified") || !reasons.Contains("timing-unqualified")) throw new EdaContractException("PlannerQualification", "Offline planning must retain all actual-qualification gates.");
        }
        return new(d);
    }
    internal static string HashText(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    private static JsonElement Read()
    {
        using var stream = typeof(EdaPlannerWire).Assembly.GetManifestResourceStream("EdaPlanner.v1.json") ?? throw new InvalidOperationException("EDA planner schema missing.");
        using var bytes = new MemoryStream(); stream.CopyTo(bytes); var value = CanonicalJson.Parse(bytes.ToArray(), 262144); ClosedJsonSchema.EnsureSupported(value); return value;
    }
}
