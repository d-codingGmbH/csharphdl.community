using System.Text.Json;
using System.Text;
using System.Text.RegularExpressions;

namespace CSharpHDL.Runner;

/// <summary>Validator for the fixed bundled schema vocabulary; never resolves external schemas.</summary>
internal static class RunnerSchema
{
    private static readonly IReadOnlyDictionary<string, JsonElement> Schemas = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
    {
        ["chdl.runner.request.v1"] = Load("request"), ["chdl.runner.status.v1"] = Load("status"),
        ["chdl.runner.result.v1"] = Load("result"), ["chdl.runner.replay.v1"] = Load("replay"),
        ["chdl.runner.capability.v1"] = Load("capability"), ["chdl.runner.error.v1"] = Load("error"), ["chdl.runner.ack.v1"] = Load("ack")
    };

    private static JsonElement Load(string kind)
    {
        var value = RunnerIdentity.Resource("CSharpHDL.Runner.Schemas." + kind + ".v1.json");
        CSharpHDL.Protocol.ClosedJsonSchema.EnsureSupported(value);
        return value;
    }

    internal static string Validate(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("schema", out var version) || version.ValueKind != JsonValueKind.String)
            throw RunnerJson.Error("Schema", "A known schema identity is required.");
        string name = version.GetString()!;
        if (!Schemas.TryGetValue(name, out var schema)) throw RunnerJson.Error("SchemaVersion", "Unsupported runner schema/version.");
        if (!CSharpHDL.Protocol.ClosedJsonSchema.Matches(value, schema, schema)) throw RunnerJson.Error("Schema", "Payload violates its closed bounded runner schema.");
        return name;
    }

}
