using System.Text.Json;
using CSharpHDL.Runtime;

namespace CSharpHDL.Runner;

/// <summary>Finite qualified envelope around the unchanged native budgets.</summary>
public sealed class RunnerLimits
{
    private static readonly JsonElement Definition = RunnerIdentity.Resource("CSharpHDL.Runner.Limits.v1.json");
    public static RunnerLimits Defaults { get; } = new(RunnerJson.Parse(JsonSerializer.Serialize(new
    {
        runner = Definition.GetProperty("runnerDefaults"), native = Definition.GetProperty("nativeDefaults")
    })));

    public RunnerLimits(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object || data.EnumerateObject().Count() != 2 ||
            !data.TryGetProperty("runner", out var runner) || !data.TryGetProperty("native", out var native))
            throw RunnerJson.Error("Limits", "Complete runner/native budget objects are required.");
        foreach (var pair in new[] { (runner, "runnerDefaults"), (native, "nativeDefaults") })
        {
            var expected = Definition.GetProperty(pair.Item2);
            if (pair.Item1.ValueKind != JsonValueKind.Object || pair.Item1.EnumerateObject().Count() != expected.EnumerateObject().Count())
                throw RunnerJson.Error("Limits", "Budget fields must exactly match the qualified profile.");
            foreach (var field in expected.EnumerateObject())
            {
                if (!pair.Item1.TryGetProperty(field.Name, out var value)) throw RunnerJson.Error("Limits", "A required finite budget is missing.");
                if (field.Name == "maxVirtualTime")
                { _ = RunnerWire.Time(value.GetString()!); continue; }
                long cap = field.Name == "wallTimeMs" ? Definition.GetProperty("runnerDefaults").GetProperty("maxWallTimeMs").GetInt64() : field.Value.GetInt64();
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out long integer) || integer < 1 || integer > cap)
                    throw RunnerJson.Error("Limits", "Budget exceeds the positive finite qualified profile.");
            }
        }
        if (runner.GetProperty("wallTimeMs").GetInt64() > runner.GetProperty("maxWallTimeMs").GetInt64() ||
            runner.GetProperty("pollIntervalMs").GetInt64() > runner.GetProperty("cancelGraceMs").GetInt64())
            throw RunnerJson.Error("Limits", "Wall/poll/grace budget combination is inconsistent.");
        Data = data.Clone();
    }

    public JsonElement Data { get; }
    public string Identity => RunnerJson.Hash(Data);
    public long RunnerBudget(string name) => Data.GetProperty("runner").GetProperty(name).GetInt64();
    public long NativeBudget(string name) => Data.GetProperty("native").GetProperty(name).GetInt64();
    public UInt128 VirtualHorizon => RunnerWire.Time(Data.GetProperty("runner").GetProperty("maxVirtualTime").GetString()!);
    public RunnerLimits WithNativeOverrides(JsonElement overrides)
    {
        var native = Data.GetProperty("native").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone(), StringComparer.Ordinal);
        foreach (var property in overrides.EnumerateObject())
        {
            if (!native.ContainsKey(property.Name)) throw RunnerJson.Error("Limits", "Unknown native budget override.");
            native[property.Name] = property.Value.Clone();
        }
        return new(RunnerJson.Parse(JsonSerializer.Serialize(new { runner = Data.GetProperty("runner"), native })));
    }
    public RuntimeLimits ToNativeLimits() => new(
        maxWidth: (int)NativeBudget("maxWidth"), maxModelElements: (int)NativeBudget("maxModelElements"), maxDepth: (int)NativeBudget("maxDepth"),
        maxCanonicalChars: (int)NativeBudget("maxCanonicalChars"), maxStoredBits: NativeBudget("maxStoredBits"), maxEvents: (int)NativeBudget("maxEvents"),
        maxTimestamps: (int)NativeBudget("maxTimestamps"), maxObservations: (int)NativeBudget("maxObservations"), maxObservationBits: NativeBudget("maxObservationBits"),
        maxWork: NativeBudget("maxWork"), deltaBudget: (int)NativeBudget("deltaBudget"), maxDiagnostics: (int)NativeBudget("maxDiagnostics"),
        maxQueuedBits: NativeBudget("maxQueuedBits"), maxEventIdChars: (int)NativeBudget("maxEventIdChars"), maxDiagnosticChars: (int)NativeBudget("maxDiagnosticChars"));
}
