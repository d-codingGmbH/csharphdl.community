using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using CSharpHDL.Model;
using CSharpHDL.Runtime;

namespace CSharpHDL.Runner;

public sealed record RunnerCheckComparison(bool Passed, string Reason);

public sealed class RunnerRequiredCheck
{
    internal RunnerRequiredCheck(JsonElement row, IrStorage storage)
    {
        Id = row.GetProperty("id").GetString()!; Kind = row.GetProperty("kind").GetString()!; Storage = storage;
        var selector = row.GetProperty("selector");
        Time = new(RunnerWire.Time(selector.GetProperty("time").GetString()!)); Delta = selector.GetProperty("delta").GetInt32();
        Phase = Enum.Parse<RuntimePhase>(selector.GetProperty("phase").GetString()!, false);
        var v = row.GetProperty("expected"); Expected = new(new IrType(v.GetProperty("width").GetInt32(), v.GetProperty("signed").GetBoolean(),
            Enum.Parse<IrDomain>(v.GetProperty("domain").GetString()!, false)), v.GetProperty("bits").GetString()!);
        if (!row.GetProperty("required").GetBoolean() || selector.GetProperty("matches").GetInt32() != 1 || !selector.GetProperty("requireComplete").GetBoolean())
            throw RunnerJson.Error("CheckAuthority", "This bounded profile requires exactly one complete observation per required check.");
    }
    public string Id { get; }
    public string Kind { get; }
    public IrStorage Storage { get; }
    public RuntimeTime Time { get; }
    public int Delta { get; }
    public RuntimePhase Phase { get; }
    public RuntimeValue Expected { get; }
}

public sealed class RunnerCheckPlan
{
    internal RunnerCheckPlan(RunnerInputPlan input, IReadOnlyList<RunnerRequiredCheck> checks) { Input = input; Checks = checks; }
    public RunnerInputPlan Input { get; }
    public string Identity => Input.CheckPlanIdentity;
    public IReadOnlyList<RunnerRequiredCheck> Checks { get; }
}

/// <summary>Check completion only. Native completion, input capture and stop/failure precedence belong to the execution service.</summary>
public sealed class RunnerAssertionEvaluation
{
    internal RunnerAssertionEvaluation(JsonElement data)
    {
        Data = data.Clone();
        CheckOutcome = data.GetProperty("unevaluatedAssertionIds").GetArrayLength() > 0 ? "Incomplete" : Failed > 0 ? "AssertionFailed" : "Passed";
    }
    public JsonElement Data { get; }
    public int Required => Data.GetProperty("requiredAssertions").GetInt32();
    public int Evaluated => Data.GetProperty("evaluatedAssertions").GetInt32();
    public int Passed => Data.GetProperty("passedAssertions").GetInt32();
    public int Failed => Data.GetProperty("failedAssertions").GetInt32();
    public string CheckOutcome { get; }
}

internal static class RunnerCheckDefinitions
{
    internal static JsonElement Resolve(RunnerCaseMetadata metadata, JsonElement parameters, string seed)
    {
        metadata.ValidateParameters(parameters, seed);
        var rows = JsonNode.Parse(metadata.Data.GetProperty("assertionMetadata").GetRawText())!.AsArray();
        if (metadata.Data.GetProperty("variableSeed").GetBoolean())
        {
            int cycles = int.Parse(parameters.GetProperty("cycles").GetString()!, CultureInfo.InvariantCulture);
            var states = RunnerStimulus.Lcg64(ulong.Parse(seed, CultureInfo.InvariantCulture), cycles);
            int before = states.Take(cycles - 1).Count(s => (s >> 63) != 0) % 256;
            int after = states.Count(s => (s >> 63) != 0) % 256;
            for (int i = 1; i < 3; i++)
            {
                rows[i]!["selector"]!["time"] = (2 * cycles).ToString(CultureInfo.InvariantCulture);
                rows[i]!["expected"]!["bits"] = Convert.ToString(i == 1 ? before : after, 2).PadLeft(8, '0');
            }
        }
        return RunnerJson.Parse(rows.ToJsonString());
    }
}

/// <summary>Reads immutable returned data only. It has no session, driver, callback, reflection or source execution API.</summary>
public static class RunnerAssertionEvaluator
{
    public static RunnerCheckPlan CreatePlan(RunnerInputPlan input, RunnerRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(input); ArgumentNullException.ThrowIfNull(registry);
        RunnerWire.ValidateRequestAuthority(input.Request.Data, registry);
        var metadata = registry.Get(input.Request.CaseId!);
        var definitions = RunnerCheckDefinitions.Resolve(metadata, input.Request.Parameters, input.Request.Seed);
        var checks = new List<RunnerRequiredCheck>();
        foreach (var row in definitions.EnumerateArray())
        {
            var select = row.GetProperty("selector");
            var candidates = input.Model.Model.Storage.Where(s => s.Instance == select.GetProperty("instance").GetString() &&
                s.Key.EndsWith("." + select.GetProperty("storage").GetString(), StringComparison.Ordinal)).ToArray();
            if (candidates.Length != 1) throw RunnerJson.Error("CheckAuthority", "Required storage selector must resolve exactly once in the admitted model.");
            var check = new RunnerRequiredCheck(row, candidates[0]);
            if (check.Expected.Type.Width > input.Request.Limits.RunnerBudget("maxAssertionWidthBits"))
                throw RunnerJson.Error("ResourceLimit", "Complete expected assertion value exceeds its retained-width budget.");
            checks.Add(check);
        }
        if (checks.Count == 0 || checks.Count > input.Request.Limits.RunnerBudget("maxRequiredAssertions") ||
            !checks.Select(c => c.Id).SequenceEqual(metadata.RequiredAssertionIds))
            throw RunnerJson.Error("CheckAuthority", "A nonzero complete registered required-check plan is mandatory.");
        return new(input, checks.AsReadOnly());
    }

    public static RunnerCheckComparison Compare(string kind, RuntimeValue expected, RuntimeValue actual)
    {
        ArgumentNullException.ThrowIfNull(expected); ArgumentNullException.ThrowIfNull(actual);
        if (kind is not ("ExactState" or "KnownTrue")) throw RunnerJson.Error("CheckKind", "Unknown check kind.");
        if (kind == "KnownTrue" && (expected.Type.Width != 1 || expected.Type.Domain is not (IrDomain.Logic4 or IrDomain.Predicate) || expected.Bits != "1"))
            throw RunnerJson.Error("CheckAuthority", "KnownTrue requires an explicit scalar known-one goal.");
        if (!expected.Type.Equals(actual.Type)) return new(false, "TypeMismatch");
        if (kind == "KnownTrue") return actual.Bits switch { "1" => new(true, ""), "0" => new(false, "FalsePredicate"), _ => new(false, "UnknownPredicate") };
        return new(expected.Bits == actual.Bits, expected.Bits == actual.Bits ? "" : "ExactMismatch");
    }

    public static RunnerAssertionEvaluation Evaluate(RunnerCheckPlan plan, IReadOnlyList<RuntimeObservation> observations, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan); ArgumentNullException.ThrowIfNull(observations);
        var input = plan.Input; var limits = input.Request.Limits; var model = input.Model;
        if (observations.Count > limits.NativeBudget("maxObservations")) throw RunnerJson.Error("ResourceLimit", "Observation list exceeds its native capture budget.");
        long work = 0;
        void Charge(long amount = 1)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (amount > limits.NativeBudget("maxWork") - work) throw RunnerJson.Error("ResourceLimit", "Assertion evaluation exhausted its work budget.");
            work += amount;
        }
        var frames = new List<RuntimeObservation>();
        foreach (var frame in observations)
        {
            Charge();
            if (frame is null || frame.ModelId != model.ModelId || frame.ContentHash != model.ContentHash || frame.Identity.SourceMode != RuntimeSourceMode.CurrentCatalogVerified ||
                frame.Identity.Profile.ContractHash != IrProfile.ContractDigest || frame.Identity.Profile.NativeRules != IrProfile.NativeContract ||
                frame.Identity.Profile.Schema != 1 || frame.Identity.Profile.Id != "m02-v1" || frame.Identity.Profile.Semantics != "m01-v1" ||
                !frame.Identity.Sources.Select(s => (s.Path, s.Hash, s.Utf16Length)).OrderBy(s => s.Path, StringComparer.Ordinal)
                    .SequenceEqual(model.Model.Sources.Select(s => (s.Path, s.Hash, s.Utf16Length)).OrderBy(s => s.Path, StringComparer.Ordinal)))
                throw RunnerJson.Error("StaleObservation", "Observation model/profile/source identity differs from the admitted current model.");
            frames.Add(frame);
        }
        var records = new List<object>(); var missing = new List<string>(); int evaluated = 0, passed = 0, failed = 0;
        foreach (var check in plan.Checks)
        {
            Charge(); var matching = new List<RuntimeObservation>();
            foreach (var frame in frames)
            { Charge(); if (frame.Time == check.Time && frame.Delta == check.Delta && frame.Phase == check.Phase) matching.Add(frame); }
            object? actual = null; string status, reason;
            if (matching.Count != 1)
            { status = matching.Count == 0 ? "Missing" : "Incomplete"; reason = matching.Count == 0 ? "MissingObservation" : "AmbiguousObservation"; missing.Add(check.Id); }
            else
            {
                var frame = matching[0]; var samples = new List<RuntimeSample>();
                foreach (var candidate in frame.Samples) { Charge(); if (candidate.Storage.Id == check.Storage.Id) samples.Add(candidate); }
                if (samples.Count != 1)
                { status = "Incomplete"; reason = "MissingOrAmbiguousStorage"; missing.Add(check.Id); }
                else
                {
                    var sample = samples[0]; var s = sample.Storage;
                    if (s.Instance != check.Storage.Instance || s.Key != check.Storage.Key || s.Source.Path != check.Storage.Source.Path || s.Source.Hash != check.Storage.Source.Hash ||
                        s.Source.Start != check.Storage.Source.Start || s.Source.Length != check.Storage.Source.Length)
                        throw RunnerJson.Error("StaleObservation", "Selected sample's exact storage/source span differs from its required identity.");
                    if (sample.Value.Type.Width > limits.RunnerBudget("maxAssertionWidthBits")) throw RunnerJson.Error("ResourceLimit", "Complete actual assertion context exceeds its retained-width budget.");
                    Charge(sample.Value.Type.Width);
                    var source = model.Model.Sources.Single(f => f.Path == s.Source.Path);
                    actual = new { modelId = model.ModelId, contentHash = model.ContentHash, instance = s.Instance, storageId = s.Id,
                        source = new { path = s.Source.Path, hash = s.Source.Hash, utf16Length = source.Utf16Length, start = s.Source.Start, length = s.Source.Length },
                        time = frame.Time.ToString(), delta = frame.Delta, phase = frame.Phase.ToString(), isComplete = frame.IsComplete, value = RunnerInputSet.Value(sample.Value) };
                    if (!frame.IsComplete) { status = "Incomplete"; reason = "IncompleteOperation"; missing.Add(check.Id); }
                    else
                    {
                        var comparison = Compare(check.Kind, check.Expected, sample.Value);
                        status = comparison.Passed ? "Passed" : "Failed"; reason = comparison.Reason; evaluated++;
                        if (comparison.Passed) passed++; else if (++failed > limits.RunnerBudget("maxFailures"))
                            throw RunnerJson.Error("ResourceLimit", "Complete required failure contexts exceed their bounded collection budget.");
                    }
                }
            }
            records.Add(new { id = check.Id, kind = check.Kind, status, expected = RunnerInputSet.Value(check.Expected), actual, reason });
        }
        var data = RunnerJson.Parse(JsonSerializer.Serialize(new { requiredAssertions = plan.Checks.Count, evaluatedAssertions = evaluated, passedAssertions = passed,
            failedAssertions = failed, unevaluatedAssertionIds = missing, assertions = records }));
        if (System.Text.Encoding.UTF8.GetByteCount(data.GetRawText()) > limits.RunnerBudget("maxResultBytes"))
            throw RunnerJson.Error("ResourceLimit", "Complete assertion data exceeds its result byte budget; no clipped success is produced.");
        return new(data);
    }
}
