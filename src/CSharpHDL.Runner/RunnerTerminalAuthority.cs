using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CSharpHDL.Runner;

/// <summary>Non-executing publication helpers for an adapter's accepted stop/failure. They cannot manufacture success.</summary>
public static class RunnerTerminalAuthority
{
    /// <summary>Consistency only; the adapter must independently prove owned transport/publication.</summary>
    public static RunnerInvocationReply ValidateCandidate(string resultJson, string inputJson, RunnerRegistry registry, RunnerInvocationIds ids, string requestIdentity)
    {
        ids.Validate(); var result = RunnerWire.Parse(resultJson, registry); var input = RunnerWire.Parse(inputJson, registry);
        if (result.Schema != "chdl.runner.result.v1" || input.Schema != "chdl.runner.replay.v1") throw RunnerJson.Error("Incomplete", "Complete terminal result/input pair required.");
        RunnerWire.ValidateReplyIdentity(result, ids.RunId.ToString("D"), ids.AttemptId.ToString("D"), requestIdentity);
        if (input.Data.GetProperty("originRunId").GetString() != ids.RunId.ToString("D") || input.Data.GetProperty("originAttemptId").GetString() != ids.AttemptId.ToString("D") ||
            input.Data.GetProperty("requestIdentity").GetString() != requestIdentity || input.Data.GetProperty("inputIdentity").GetString() != result.Data.GetProperty("inputIdentity").GetString() ||
            !result.Data.GetProperty("artifacts").EnumerateArray().Any(a => a.GetProperty("kind").GetString() == "inputs" && a.GetProperty("hash").GetString() == input.Identity &&
                a.GetProperty("bytes").GetInt32() == Encoding.UTF8.GetByteCount(input.Json)))
            throw RunnerJson.Error("ForeignRun", "Candidate input/result ownership/content identities differ.");
        return new(result, input);
    }
    public static RunnerInvocationReply AcceptStop(RunnerInvocationReply candidate, RunnerRegistry registry, string stop)
    {
        if (stop is not ("CallerCancel" or "Deadline")) throw RunnerJson.Error("Lifecycle", "Known accepted stop required.");
        if (!candidate.Accepted || candidate.CapturedInputs is null) throw RunnerJson.Error("Incomplete", "A validated native candidate is required for stop rebinding.");
        var result = JsonNode.Parse(candidate.Document.Json)!.AsObject(); result.Remove("recordIntegrity");
        var input = JsonNode.Parse(candidate.CapturedInputs.Json)!.AsObject(); input.Remove("recordIntegrity");
        string outcome = stop == "Deadline" ? "TimedOut" : "Canceled";
        input["originOutcome"] = outcome;
        var replay = RunnerWire.Parse(RunnerJson.Seal(RunnerJson.Parse(input.ToJsonString())), registry);
        if (result["originalCause"] is { } prior)
            result["diagnostics"]!.AsArray().Add(prior.DeepClone());
        result["outcome"] = outcome; result["lifecycle"] = outcome; result["acceptedStopCause"] = stop;
        result["originalCause"] = JsonNode.Parse(JsonSerializer.Serialize(Cause(stop, "Accepted application stop before terminal publication.")));
        foreach (var artifact in result["artifacts"]!.AsArray())
        {
            if (artifact!["kind"]!.GetValue<string>() != "inputs") continue;
            artifact["hash"] = replay.Identity; artifact["bytes"] = Encoding.UTF8.GetByteCount(replay.Json);
        }
        return new(RunnerWire.Parse(RunnerJson.Seal(RunnerJson.Parse(result.ToJsonString())), registry), replay);
    }

    public static RunnerInvocationReply Failure(RunnerRequest request, RunnerRegistry registry, RunnerInvocationIds ids,
        string outcome, string code, string message, RunnerExecutionCheckpoint? lastCompleted = null,
        JsonElement? acceptedInput = null, bool inputComplete = false)
    {
        if (outcome is not ("Canceled" or "TimedOut" or "ResourceLimit" or "Incomplete" or "InternalFailure" or "Unsupported" or "MissingPrerequisite"))
            throw RunnerJson.Error("Lifecycle", "Publication fallback may produce only explicit nonpassing outcomes.");
        ids.Validate(); RunnerWire.ValidateRequestAuthority(request.Data, registry);
        var context = request.Data.GetProperty("expectedContext");
        string checkIdentity = RunnerWire.RequiredCheckPlanIdentity(context, request.Parameters, request.Seed);
        var empty = RunnerJson.Parse(JsonSerializer.Serialize(new { context, parameters = request.Parameters, seed = request.Seed, generator = request.Data.GetProperty("generator"),
            limitsIdentity = request.Limits.Identity, checkPlanIdentity = checkIdentity, inputSeeds = Array.Empty<object>(), events = Array.Empty<object>(), intakes = Array.Empty<object>() }));
        var captured = acceptedInput ?? empty;
        string inputIdentity = RunnerWire.InputIdentity(captured);
        bool known = lastCompleted?.WorkObserved == true && lastCompleted.LastCompletedContext is { } frame &&
            frame.GetProperty("modelId").GetString() == context.GetProperty("modelId").GetString() &&
            frame.GetProperty("contentHash").GetString() == context.GetProperty("contentHash").GetString() && frame.GetProperty("isComplete").GetBoolean();
        var replayData = RunnerJson.Parse(JsonSerializer.Serialize(new
        {
            schema = "chdl.runner.replay.v1", originRunId = ids.RunId.ToString("D"), originAttemptId = ids.AttemptId.ToString("D"), context,
            parameters = request.Parameters, seed = request.Seed, generator = request.Data.GetProperty("generator"), limits = request.Limits.Data,
            limitsIdentity = request.Limits.Identity, requestIdentity = request.Identity, inputIdentity, checkPlanIdentity = checkIdentity,
            inputSeeds = captured.GetProperty("inputSeeds"), events = captured.GetProperty("events"), intakes = captured.GetProperty("intakes"),
            referencedArtifacts = Array.Empty<object>(), inputCaptureComplete = acceptedInput.HasValue && inputComplete, originOutcome = outcome
        }));
        var replay = RunnerWire.Parse(RunnerJson.Seal(replayData), registry);
        var required = registry.Get(request.CaseId!).RequiredAssertionIds;
        var data = RunnerJson.Parse(JsonSerializer.Serialize(new
        {
            schema = "chdl.runner.result.v1", runId = ids.RunId.ToString("D"), attemptId = ids.AttemptId.ToString("D"), originAttemptId = ids.OriginAttemptId?.ToString("D"),
            requestIdentity = request.Identity, context, parameters = request.Parameters, seed = request.Seed, generator = request.Data.GetProperty("generator"),
            inputIdentity, checkPlanIdentity = checkIdentity, limits = request.Limits.Data, limitsIdentity = request.Limits.Identity,
            lifecycle = outcome is "Canceled" or "TimedOut" ? outcome : "Failed", outcome, originalCause = Cause(code, message),
            requiredAssertions = required.Count, evaluatedAssertions = 0, passedAssertions = 0, failedAssertions = 0, unevaluatedAssertionIds = required,
            assertions = Array.Empty<object>(), diagnostics = Array.Empty<object>(),
            artifacts = new[] { new { runId = ids.RunId.ToString("D"), attemptId = ids.AttemptId.ToString("D"), kind = "inputs", hash = replay.Identity, bytes = Encoding.UTF8.GetByteCount(replay.Json) } },
            inputCaptureComplete = acceptedInput.HasValue && inputComplete, runtimeExplicitCompletion = false,
            acceptedStopCause = outcome == "Canceled" ? "CallerCancel" : outcome == "TimedOut" ? "Deadline" : null,
            admission = new { evidenceComplete = false, modelAdmitted = known ? (bool?)true : null,
                actualModelId = known ? context.GetProperty("modelId").GetString() : null, actualContentHash = known ? context.GetProperty("contentHash").GetString() : null,
                actualSourceCatalogHash = known ? context.GetProperty("sourceCatalogHash").GetString() : null, sourceMode = known ? "CurrentCatalogVerified" : null,
                nativeDigest = known ? RunnerIdentity.NativeDigest : null, builtSdk = RunnerIdentity.BuiltSdk, runtimeVersion = Environment.Version.ToString(),
                architecture = RuntimeInformation.ProcessArchitecture.ToString(), nativeSessionCreated = known ? (bool?)true : null,
                nativeSessionDisposed = (bool?)null, nativeState = "Unknown" }
        }));
        return new(RunnerWire.Parse(RunnerJson.Seal(data), registry), replay);
    }

    private static object Cause(string code, string message) => new { code, message, contextComplete = false, nativeFailure = (string?)null, context = (object?)null };
}
