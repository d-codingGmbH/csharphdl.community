using System.Globalization;
using System.Text.Json;

namespace CSharpHDL.Runner;

public sealed class RunnerDocument
{
    internal RunnerDocument(string schema, JsonElement value) { Schema = schema; Data = value.Clone(); Identity = RunnerJson.Hash(Data); }
    public string Schema { get; }
    public JsonElement Data { get; }
    public string Identity { get; }
    public string Json => RunnerJson.Canonical(Data);
}

public sealed class RunnerRequest
{
    internal RunnerRequest(RunnerDocument document) => Document = document;
    public RunnerDocument Document { get; }
    public JsonElement Data => Document.Data;
    public string Identity => Document.Identity;
    public string Operation => Data.GetProperty("operation").GetString()!;
    public string? CaseId => Data.TryGetProperty("expectedContext", out var context) ? context.GetProperty("caseId").GetString() : null;
    public string Seed => Data.GetProperty("seed").GetString()!;
    public JsonElement Parameters => Data.GetProperty("parameters");
    public RunnerLimits Limits => new(Data.GetProperty("limits"));
}

/// <summary>Closed bounded schemas plus identity/count/lifecycle invariants. Parsing does not execute or attest a native run.</summary>
public static class RunnerWire
{
    public static RunnerDocument Parse(string json, RunnerRegistry? registry = null, int maxBytes = 1_048_576)
        => ParseValidated(RunnerJson.Parse(json, maxBytes), registry);

    public static RunnerDocument Parse(JsonElement value, RunnerRegistry? registry = null)
    {
        if (value.ValueKind == JsonValueKind.Undefined) throw RunnerJson.Error("MalformedJson", "Undefined JSON data is not admitted.");
        return ParseValidated(RunnerJson.Parse(value.GetRawText()), registry);
    }

    private static RunnerDocument ParseValidated(JsonElement value, RunnerRegistry? registry)
    {
        registry ??= RunnerRegistry.BuiltIn;
        string schema = RunnerSchema.Validate(value);
        if (schema == "chdl.runner.request.v1" && System.Text.Encoding.UTF8.GetByteCount(value.GetRawText()) > 262_144)
            throw RunnerJson.Error("PayloadLimit", "Request payload exceeds the qualified byte budget.");
        ValidateScalars(value);
        if (schema is not ("chdl.runner.request.v1" or "chdl.runner.error.v1")) RunnerJson.VerifyIntegrity(value);
        if (schema == "chdl.runner.request.v1") ValidateRequestAuthority(value, registry);
        if (schema == "chdl.runner.result.v1") ValidateResult(value, registry);
        if (schema == "chdl.runner.status.v1") ValidateStatus(value);
        if (schema == "chdl.runner.replay.v1") ValidateReplay(value, registry);
        if (schema == "chdl.runner.capability.v1")
        {
            var operations = value.GetProperty("operations").EnumerateArray().Select(o => o.GetProperty("name").GetString()!).ToArray();
            if (operations.Distinct(StringComparer.Ordinal).Count() != 9) throw RunnerJson.Error("Capability", "Operation metadata must be unique and complete.");
            var cases = value.GetProperty("cases").EnumerateArray().ToArray();
            if (cases.Select(c => c.GetProperty("context").GetProperty("caseId").GetString()).Distinct(StringComparer.Ordinal).Count() != cases.Length)
                throw RunnerJson.Error("Capability", "Case metadata identities are duplicated.");
            foreach (var c in cases)
            {
                var metadata = Context(c.GetProperty("context"), registry);
                if (!c.GetProperty("requiredAssertionIds").EnumerateArray().Select(x => x.GetString()!).SequenceEqual(metadata.RequiredAssertionIds) ||
                    RunnerJson.Canonical(c.GetProperty("defaultLimits")) != RunnerJson.Canonical(metadata.DefaultLimits.Data) ||
                    c.GetProperty("factoryAvailable").GetBoolean() != metadata.FactoryAvailable)
                    throw RunnerJson.Error("Capability", "Case metadata does not match its registered authority.");
            }
            _ = new RunnerLimits(value.GetProperty("limits"));
        }
        if (schema == "chdl.runner.error.v1" && value.TryGetProperty("outcome", out var rejectedOutcome))
        {
            string? actualStop = value.TryGetProperty("acceptedStopCause", out var rejectedStop) && rejectedStop.ValueKind == JsonValueKind.String ? rejectedStop.GetString() : null;
            string? expectedStop = rejectedOutcome.GetString() switch { "Canceled" => "CallerCancel", "TimedOut" => "Deadline", _ => null };
            if (actualStop != expectedStop) throw RunnerJson.Error("Lifecycle", "Rejected stop outcomes retain their distinct accepted cause.");
        }
        return new(schema, value);
    }

    public static RunnerRequest ParseRequest(string json, RunnerRegistry? registry = null)
    {
        var document = Parse(json, registry, 262_144);
        if (document.Schema != "chdl.runner.request.v1") throw RunnerJson.Error("Schema", "A request schema is required.");
        return new(document);
    }

    public static RunnerRequest CreateRequest(RunnerRegistry registry, string caseId, string idempotencyKey,
        string? seed = null, JsonElement? parameters = null, RunnerLimits? limits = null, string operation = "run")
    {
        var metadata = registry.Get(caseId);
        return ParseRequest(JsonSerializer.Serialize(new
        {
            schema = "chdl.runner.request.v1", operation, expectedContext = metadata.Context,
            parameters = parameters ?? metadata.Parameters, seed = seed ?? metadata.DefaultSeed, generator = metadata.Generator,
            limits = (limits ?? metadata.DefaultLimits).Data, idempotencyKey, resourceId = "repository"
        }), registry);
    }

    internal static void ValidateRequestAuthority(JsonElement value, RunnerRegistry registry)
    {
        string operation = value.GetProperty("operation").GetString()!;
        if (operation is "run" or "start")
        {
            var metadata = Context(value.GetProperty("expectedContext"), registry);
            if (value.TryGetProperty("originRunId", out _) != value.TryGetProperty("originAttemptId", out _))
                throw RunnerJson.Error("Identity", "Fresh restart must identify both owned parent run and attempt.");
            if (value.TryGetProperty("replayArtifactHash", out _) && !value.TryGetProperty("originRunId", out _))
                throw RunnerJson.Error("Identity", "Captured-input execution requires its identified origin.");
            metadata.ValidateParameters(value.GetProperty("parameters"), value.GetProperty("seed").GetString()!);
            if (RunnerJson.Canonical(value.GetProperty("generator")) != RunnerJson.Canonical(metadata.Generator))
                throw RunnerJson.Error("Generator", "Generator identity differs from the registered case.");
            var limits = new RunnerLimits(value.GetProperty("limits"));
            if (metadata.RequiredAssertionIds.Count > limits.RunnerBudget("maxRequiredAssertions") ||
                System.Text.Encoding.UTF8.GetByteCount(value.GetRawText()) > limits.RunnerBudget("maxRequestBytes"))
                throw RunnerJson.Error("ResourceLimit", "Request/check plan exceeds its declared finite budget.");
        }
        else if (operation == "replay") _ = Context(value.GetProperty("expectedContext"), registry);
    }

    public static void ValidateReplyIdentity(RunnerDocument document, string runId, string attemptId, string requestIdentity)
    {
        if (!document.Data.TryGetProperty("runId", out var run) || run.GetString() != runId ||
            document.Data.GetProperty("attemptId").GetString() != attemptId || document.Data.GetProperty("requestIdentity").GetString() != requestIdentity)
            throw RunnerJson.Error("ForeignRun", "Reply identity differs from the requested run/attempt/input context.");
    }

    public static UInt128 Time(string text)
    {
        if (!UInt128.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value.ToString(CultureInfo.InvariantCulture) != text)
            throw RunnerJson.Error("ExactTime", "Canonical unsigned UInt128 femtoseconds required.");
        return value;
    }

    private static RunnerCaseMetadata Context(JsonElement context, RunnerRegistry registry)
    {
        var metadata = registry.Get(context.GetProperty("caseId").GetString()!);
        if (RunnerJson.Canonical(context) != RunnerJson.Canonical(metadata.Context))
            throw RunnerJson.Error("StaleContext", "Source/model/native/check/goal/implementation context differs from its registered authority.");
        return metadata;
    }

    private static void ValidateStatus(JsonElement value)
    {
        string lifecycle = value.GetProperty("lifecycle").GetString()!;
        var outcome = value.GetProperty("outcome");
        bool terminal = lifecycle is not ("Queued" or "Running");
        if (terminal != (outcome.ValueKind == JsonValueKind.String) || terminal != (value.GetProperty("terminalResultReference").ValueKind == JsonValueKind.Object))
            throw RunnerJson.Error("Lifecycle", "Nonterminal status cannot claim a goal result; terminal status requires its result reference.");
        if (terminal) ValidateLifecycle(lifecycle, outcome.GetString()!, value.GetProperty("acceptedStopCause"));
        var sample = value.GetProperty("lastCompletedContext");
        if (sample.ValueKind == JsonValueKind.Object && !sample.GetProperty("isComplete").GetBoolean())
            throw RunnerJson.Error("IncompleteContext", "Status checkpoints must describe completed operations.");
        if (terminal)
        {
            var artifact = value.GetProperty("terminalResultReference");
            if (artifact.GetProperty("kind").GetString() != "result" || artifact.GetProperty("runId").GetString() != value.GetProperty("runId").GetString() || artifact.GetProperty("attemptId").GetString() != value.GetProperty("attemptId").GetString())
                throw RunnerJson.Error("ForeignRun", "Terminal status references a foreign result.");
        }
    }

    private static void ValidateResult(JsonElement value, RunnerRegistry registry)
    {
        var metadata = Context(value.GetProperty("context"), registry);
        metadata.ValidateParameters(value.GetProperty("parameters"), value.GetProperty("seed").GetString()!);
        if (RunnerJson.Canonical(value.GetProperty("generator")) != RunnerJson.Canonical(metadata.Generator))
            throw RunnerJson.Error("Generator", "Result generator identity differs from the registered case.");
        var limits = new RunnerLimits(value.GetProperty("limits"));
        if (limits.Identity != value.GetProperty("limitsIdentity").GetString()) throw RunnerJson.Error("LimitsIdentity", "Limits content identity differs.");
        if (value.GetProperty("checkPlanIdentity").GetString() != RequiredCheckPlanIdentity(value.GetProperty("context"), value.GetProperty("parameters"), value.GetProperty("seed").GetString()!))
            throw RunnerJson.Error("CheckIdentity", "Concrete check plan differs from its registered recipe/parameter/seed authority.");
        string outcome = value.GetProperty("outcome").GetString()!;
        ValidateLifecycle(value.GetProperty("lifecycle").GetString()!, outcome, value.GetProperty("acceptedStopCause"));
        var admission = value.GetProperty("admission");
        var expectedContext = value.GetProperty("context");
        bool? Boolean(string name) => admission.GetProperty(name).ValueKind == JsonValueKind.Null ? null : admission.GetProperty(name).GetBoolean();
        bool? admitted = Boolean("modelAdmitted"); bool evidence = admission.GetProperty("evidenceComplete").GetBoolean();
        if (admitted == true && (admission.GetProperty("actualModelId").GetString() != expectedContext.GetProperty("modelId").GetString() ||
            admission.GetProperty("actualContentHash").GetString() != expectedContext.GetProperty("contentHash").GetString() ||
            admission.GetProperty("actualSourceCatalogHash").GetString() != expectedContext.GetProperty("sourceCatalogHash").GetString() ||
            admission.GetProperty("sourceMode").GetString() != "CurrentCatalogVerified" || admission.GetProperty("nativeDigest").GetString() != RunnerIdentity.NativeDigest))
            throw RunnerJson.Error("AdmissionIdentity", "Actual admitted model/source identity differs from its expected context.");
        if (admitted != true && (evidence || new[] { "actualModelId", "actualContentHash", "actualSourceCatalogHash", "sourceMode", "nativeDigest" }.Any(k => admission.GetProperty(k).ValueKind != JsonValueKind.Null)))
            throw RunnerJson.Error("AdmissionIdentity", "Unavailable native admission cannot claim verified actual identities.");
        bool? created = Boolean("nativeSessionCreated"), disposed = Boolean("nativeSessionDisposed");
        string nativeState = admission.GetProperty("nativeState").GetString()!;
        if (evidence && (admitted != true || created is null || disposed is null || nativeState == "Unknown") ||
            created == false && (disposed == true || nativeState != "NotCreated") || created == true && nativeState == "NotCreated" ||
            created is null && (disposed is not null || nativeState != "Unknown") ||
            value.GetProperty("runtimeExplicitCompletion").GetBoolean() != (nativeState == "Completed") ||
            outcome is "Passed" or "AssertionFailed" && (!evidence || admitted != true || created != true || disposed != true || nativeState != "Completed" || !value.GetProperty("inputCaptureComplete").GetBoolean()))
            throw RunnerJson.Error("AdmissionLifecycle", "Actual native lifecycle/disposal does not support the claimed completion.");
        var assertions = value.GetProperty("assertions").EnumerateArray().ToArray();
        if (metadata.RequiredAssertionIds.Count > limits.RunnerBudget("maxRequiredAssertions") ||
            System.Text.Encoding.UTF8.GetByteCount(value.GetRawText()) > limits.RunnerBudget("maxResultBytes") ||
            value.GetProperty("artifacts").GetArrayLength() > limits.RunnerBudget("maxArtifactReferences"))
            throw RunnerJson.Error("ResourceLimit", "Result exceeds its declared count/payload budget.");
        var ids = assertions.Select(a => a.GetProperty("id").GetString()!).ToArray();
        var missing = value.GetProperty("unevaluatedAssertionIds").EnumerateArray().Select(x => x.GetString()!).ToArray();
        var required = metadata.RequiredAssertionIds.ToHashSet(StringComparer.Ordinal);
        if (ids.Distinct(StringComparer.Ordinal).Count() != ids.Length || ids.Any(id => !required.Contains(id)) || missing.Any(id => !required.Contains(id)))
            throw RunnerJson.Error("AssertionCardinality", "Assertions must be unique registered required identities.");
        int evaluated = 0, passed = 0, failed = 0;
        var unevaluated = required.Except(ids, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        var resolvedChecks = RunnerCheckDefinitions.Resolve(metadata, value.GetProperty("parameters"), value.GetProperty("seed").GetString()!);
        foreach (var assertion in assertions)
        {
            var declared = resolvedChecks.EnumerateArray().Single(a => a.GetProperty("id").GetString() == assertion.GetProperty("id").GetString());
            if (assertion.GetProperty("expected").GetProperty("width").GetInt32() > limits.RunnerBudget("maxAssertionWidthBits"))
                throw RunnerJson.Error("ResourceLimit", "Exact assertion context exceeds its retained-width budget.");
            if (declared.GetProperty("kind").GetString() != assertion.GetProperty("kind").GetString() ||
                RunnerJson.Canonical(declared.GetProperty("expected")) != RunnerJson.Canonical(assertion.GetProperty("expected")))
                throw RunnerJson.Error("CheckIdentity", "Assertion kind/expected value differs from its fixed registered goal.");
            string status = assertion.GetProperty("status").GetString()!;
            if (status is "Passed" or "Failed")
            {
                evaluated++; if (status == "Passed") passed++; else failed++;
                var actual = assertion.GetProperty("actual");
                if (actual.ValueKind != JsonValueKind.Object || !actual.GetProperty("isComplete").GetBoolean() ||
                    actual.GetProperty("modelId").GetString() != value.GetProperty("context").GetProperty("modelId").GetString() ||
                    actual.GetProperty("contentHash").GetString() != value.GetProperty("context").GetProperty("contentHash").GetString())
                    throw RunnerJson.Error("IncompleteContext", "Evaluated assertion requires complete matching model data.");
                var source = actual.GetProperty("source");
                var select = declared.GetProperty("selector");
                if (!metadata.Sources.EnumerateArray().Any(s => s.GetProperty("path").GetString() == source.GetProperty("path").GetString() &&
                    s.GetProperty("hash").GetString() == source.GetProperty("hash").GetString() && s.GetProperty("utf16Length").GetInt32() == source.GetProperty("utf16Length").GetInt32()) ||
                    actual.GetProperty("instance").GetString() != select.GetProperty("instance").GetString() || actual.GetProperty("phase").GetString() != select.GetProperty("phase").GetString() ||
                    actual.GetProperty("delta").GetInt32() != select.GetProperty("delta").GetInt32() || actual.GetProperty("time").GetString() != select.GetProperty("time").GetString())
                    throw RunnerJson.Error("SourceContext", "Evaluated assertion context differs from its exact registered selector/source.");
                if (status == "Passed")
                {
                    var actualValue = actual.GetProperty("value");
                    if (RunnerJson.Canonical(assertion.GetProperty("expected")) != RunnerJson.Canonical(actualValue) ||
                        assertion.GetProperty("kind").GetString() == "KnownTrue" && (actualValue.GetProperty("bits").GetString() != "1" || actualValue.GetProperty("domain").GetString() is not ("Logic4" or "Predicate")))
                        throw RunnerJson.Error("ContradictorySuccess", "Passed assertion contradicts its exact typed value/unknown policy.");
                }
            }
            else unevaluated.Add(assertion.GetProperty("id").GetString()!);
        }
        if (value.GetProperty("requiredAssertions").GetInt32() != required.Count || value.GetProperty("evaluatedAssertions").GetInt32() != evaluated ||
            value.GetProperty("passedAssertions").GetInt32() != passed || value.GetProperty("failedAssertions").GetInt32() != failed || !unevaluated.SetEquals(missing))
            throw RunnerJson.Error("AssertionCardinality", "Result counts/unevaluated identities do not match the complete required plan.");
        if (failed > limits.RunnerBudget("maxFailures")) throw RunnerJson.Error("ResourceLimit", "Retained failures exceed the declared context budget.");
        if (outcome == "Passed" && (evaluated != required.Count || passed != required.Count || failed != 0 || missing.Length != 0 ||
            !value.GetProperty("inputCaptureComplete").GetBoolean() || !value.GetProperty("runtimeExplicitCompletion").GetBoolean() || value.GetProperty("originalCause").ValueKind != JsonValueKind.Null))
            throw RunnerJson.Error("ContradictorySuccess", "Passed requires explicit native completion, complete input and every positive required assertion.");
        if (outcome == "AssertionFailed" && (failed == 0 || unevaluated.Count != 0) || outcome == "Incomplete" && unevaluated.Count == 0 && value.GetProperty("inputCaptureComplete").GetBoolean() && value.GetProperty("runtimeExplicitCompletion").GetBoolean())
            throw RunnerJson.Error("Outcome", "Goal outcome contradicts completed/unevaluated assertions.");
        if (outcome != "Passed" && value.GetProperty("originalCause").ValueKind != JsonValueKind.Object)
            throw RunnerJson.Error("Outcome", "A nonpassing terminal outcome retains its original cause.");
        var artifacts = value.GetProperty("artifacts").EnumerateArray().ToArray();
        if (artifacts.Any(a => a.GetProperty("runId").GetString() != value.GetProperty("runId").GetString() || a.GetProperty("attemptId").GetString() != value.GetProperty("attemptId").GetString()))
            throw RunnerJson.Error("ForeignRun", "Result artifact references must belong to this run/attempt.");
        if (value.GetProperty("inputCaptureComplete").GetBoolean() && !artifacts.Any(a => a.GetProperty("kind").GetString() == "inputs"))
            throw RunnerJson.Error("IncompleteCapture", "A complete input closure requires its owned content-bound artifact reference.");
    }

    private static void ValidateReplay(JsonElement value, RunnerRegistry registry)
    {
        var metadata = Context(value.GetProperty("context"), registry);
        metadata.ValidateParameters(value.GetProperty("parameters"), value.GetProperty("seed").GetString()!);
        if (RunnerJson.Canonical(value.GetProperty("generator")) != RunnerJson.Canonical(metadata.Generator))
            throw RunnerJson.Error("Generator", "Replay generator identity differs from the registered case.");
        var limits = new RunnerLimits(value.GetProperty("limits"));
        if (limits.Identity != value.GetProperty("limitsIdentity").GetString()) throw RunnerJson.Error("LimitsIdentity", "Replay limits identity differs.");
        if (value.GetProperty("checkPlanIdentity").GetString() != RequiredCheckPlanIdentity(value.GetProperty("context"), value.GetProperty("parameters"), value.GetProperty("seed").GetString()!))
            throw RunnerJson.Error("CheckIdentity", "Replay check plan differs from its registered recipe/parameter/seed authority.");
        if (System.Text.Encoding.UTF8.GetByteCount(value.GetRawText()) > limits.RunnerBudget("maxCapturedInputBytes"))
            throw RunnerJson.Error("ResourceLimit", "Replay closure exceeds its declared captured-input budget.");
        var ids = new HashSet<string>(StringComparer.Ordinal); var ties = new HashSet<(string, string)>();
        void Events(JsonElement events, UInt128? after)
        {
            foreach (var e in events.EnumerateArray())
            {
                string id = e.GetProperty("id").GetString()!, time = e.GetProperty("time").GetString()!, target = e.GetProperty("target").GetString()!;
                UInt128 tick = Time(time);
                if (!ids.Add(id) || !ties.Add((time, target))) throw RunnerJson.Error("EventCollision", "Replay event IDs and target/time pairs are unique for the entire input closure.");
                if (tick > limits.VirtualHorizon || after.HasValue && tick <= after.Value) throw RunnerJson.Error("ExactTime", "Replay future intake/horizon is invalid.");
            }
        }
        Events(value.GetProperty("events"), null);
        foreach (var intake in value.GetProperty("intakes").EnumerateArray()) Events(intake.GetProperty("events"), Time(intake.GetProperty("afterTime").GetString()!));
        if (ids.Count > limits.NativeBudget("maxEvents")) throw RunnerJson.Error("ResourceLimit", "Replay lifetime input count exceeds its budget.");
        var seeds = value.GetProperty("inputSeeds").EnumerateArray().Select(s => s.GetProperty("target").GetString()!).ToArray();
        if (seeds.Distinct(StringComparer.Ordinal).Count() != seeds.Length) throw RunnerJson.Error("EventCollision", "Input seed targets are unique.");
        if (value.GetProperty("inputIdentity").GetString() != InputIdentity(value))
            throw RunnerJson.Error("InputIdentity", "Replay input/seed/check/limit context content differs from its recorded identity.");
    }

    public static string InputIdentity(JsonElement value)
    {
        string[] fields = ["context", "parameters", "seed", "generator", "limitsIdentity", "checkPlanIdentity", "inputSeeds", "events", "intakes"];
        return RunnerJson.Hash(RunnerJson.Parse("{" + string.Join(',', fields.Select(f => RunnerJson.Quote(f) + ":" + RunnerJson.Canonical(value.GetProperty(f)))) + "}"));
    }

    internal static string RequiredCheckPlanIdentity(JsonElement context, JsonElement parameters, string seed)
        => RunnerJson.Hash(RunnerJson.Parse(JsonSerializer.Serialize(new { checkSpecHash = context.GetProperty("checkSpecHash").GetString(), parameters, seed })));

    private static void ValidateLifecycle(string lifecycle, string outcome, JsonElement stop)
    {
        string expected = outcome switch { "Passed" or "AssertionFailed" => "Completed", "Canceled" => "Canceled", "TimedOut" => "TimedOut", _ => "Failed" };
        if (lifecycle != expected || outcome == "Canceled" && stop.GetString() != "CallerCancel" || outcome == "TimedOut" && stop.GetString() != "Deadline" ||
            outcome is not ("Canceled" or "TimedOut") && stop.ValueKind != JsonValueKind.Null)
            throw RunnerJson.Error("Lifecycle", "Lifecycle, goal outcome and accepted stop cause are distinct but consistent.");
    }

    private static void ValidateScalars(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array) { foreach (var item in value.EnumerateArray()) ValidateScalars(item); return; }
        if (value.ValueKind != JsonValueKind.Object) return;
        if (value.TryGetProperty("bits", out var bits))
        {
            int width = value.GetProperty("width").GetInt32(); string domain = value.GetProperty("domain").GetString()!;
            if (bits.GetString()!.Length != width || domain is "Logic4" or "Predicate" && (width != 1 || value.GetProperty("signed").GetBoolean()) || domain == "Predicate" && bits.GetString()!.Any(c => c is not ('0' or '1')))
                throw RunnerJson.Error("ValueType", "Exact typed state/width/sign/domain is inconsistent.");
        }
        if (value.TryGetProperty("path", out var path) && value.TryGetProperty("utf16Length", out var length))
        {
            string text = path.GetString()!;
            if (text.StartsWith('/') || text.Contains('\\') || text.Contains(':') || text.Split('/').Any(s => s is "" or "." or "..") || text.Any(char.IsControl) ||
                (long)value.GetProperty("start").GetInt32() + value.GetProperty("length").GetInt32() > length.GetInt32())
                throw RunnerJson.Error("SourceContext", "Source path/UTF16 span is not a bounded logical identity.");
        }
        foreach (var property in value.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.String && property.Name is "time" or "afterTime" or "maxVirtualTime") _ = Time(property.Value.GetString()!);
            if (property.Value.ValueKind == JsonValueKind.String && property.Name is "seed" or "defaultSeed")
            {
                string text = property.Value.GetString()!;
                if (!ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out ulong seed) || seed.ToString(CultureInfo.InvariantCulture) != text)
                    throw RunnerJson.Error("Seed", "Canonical unsigned UInt64 seed required.");
            }
            if (property.Value.ValueKind == JsonValueKind.String && property.Name is "runId" or "attemptId" or "originRunId" or "originAttemptId")
                if (!Guid.TryParseExact(property.Value.GetString(), "D", out var id) || id == Guid.Empty) throw RunnerJson.Error("Identity", "A nonempty opaque run/attempt identifier is required.");
            ValidateScalars(property.Value);
        }
    }
}
