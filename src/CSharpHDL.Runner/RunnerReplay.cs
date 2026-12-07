using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using CSharpHDL.Runtime;

namespace CSharpHDL.Runner;

/// <summary>Validated immutable receipt consistency. The adapter must authenticate the owned origin store.</summary>
public sealed class RunnerReplayAdmission
{
    internal RunnerReplayAdmission(RunnerRequest replay, RunnerRequest execution, RunnerDocument result, RunnerDocument inputs)
    { ReplayRequest = replay; ExecutionRequest = execution; OriginResult = result; Inputs = inputs; }
    public RunnerRequest ReplayRequest { get; }
    public RunnerRequest ExecutionRequest { get; }
    public RunnerDocument OriginResult { get; }
    public RunnerDocument Inputs { get; }
    public Guid OriginAttemptId => Guid.Parse(Inputs.Data.GetProperty("originAttemptId").GetString()!);
    public JsonElement Bundle => RunnerJson.Parse(JsonSerializer.Serialize(new { request = ReplayRequest.Data, originResult = OriginResult.Data, originInputs = Inputs.Data }));
}

public static class RunnerReplay
{
    public const int MaxBundleBytes = 2_113_536;

    public static RunnerRequest CreateRequest(RunnerInvocationReply pair, RunnerRegistry registry, string key)
    {
        if (!pair.Accepted || pair.CapturedInputs is null) throw RunnerJson.Error("Incomplete", "Owned terminal result/input pair required.");
        var reference = pair.Document.Data.GetProperty("artifacts").EnumerateArray().Single(a => a.GetProperty("kind").GetString() == "inputs");
        return RunnerWire.ParseRequest(JsonSerializer.Serialize(new { schema = "chdl.runner.request.v1", operation = "replay", origin = reference,
            expectedContext = pair.Document.Data.GetProperty("context"), inputIdentity = pair.CapturedInputs.Data.GetProperty("inputIdentity").GetString(),
            idempotencyKey = key, resourceId = "repository" }), registry);
    }

    public static RunnerReplayAdmission Admit(string replayJson, string originalResultJson, string inputJson, RunnerRegistry registry)
    {
        var request = RunnerWire.ParseRequest(replayJson, registry);
        if (request.Operation != "replay") throw RunnerJson.Error("Operation", "Explicit replay request required.");
        var reference = request.Data.GetProperty("origin");
        if (reference.GetProperty("kind").GetString() != "inputs") throw RunnerJson.Error("IncompleteCapture", "Replay references the complete owned input artifact.");
        var original = RunnerWire.Parse(originalResultJson, registry);
        var pair = RunnerTerminalAuthority.ValidateCandidate(originalResultJson, inputJson, registry,
            new(Guid.Parse(reference.GetProperty("runId").GetString()!), Guid.Parse(reference.GetProperty("attemptId").GetString()!)), original.Data.GetProperty("requestIdentity").GetString()!);
        var inputs = pair.CapturedInputs!;
        if (!original.Data.GetProperty("inputCaptureComplete").GetBoolean() || !inputs.Data.GetProperty("inputCaptureComplete").GetBoolean())
            throw RunnerJson.Error("IncompleteCapture", "Missing accepted future inputs cannot be regenerated for a same-context replay.");
        if (reference.GetProperty("hash").GetString() != inputs.Identity || reference.GetProperty("bytes").GetInt32() != System.Text.Encoding.UTF8.GetByteCount(inputs.Json) ||
            request.Data.GetProperty("inputIdentity").GetString() != inputs.Data.GetProperty("inputIdentity").GetString() ||
            RunnerJson.Canonical(request.Data.GetProperty("expectedContext")) != RunnerJson.Canonical(inputs.Data.GetProperty("context")))
            throw RunnerJson.Error("ReplayMismatch", "Replay origin/content/context differs from the immutable receipt.");
        foreach (string name in new[] { "context", "parameters", "seed", "generator", "limits", "limitsIdentity", "checkPlanIdentity", "inputIdentity", "inputCaptureComplete" })
            if (RunnerJson.Canonical(original.Data.GetProperty(name)) != RunnerJson.Canonical(inputs.Data.GetProperty(name)))
                throw RunnerJson.Error("ReplayMismatch", "Original receipt and capture differ in semantic authority.");
        if (inputs.Data.GetProperty("originOutcome").GetString() != original.Data.GetProperty("outcome").GetString() || inputs.Data.GetProperty("referencedArtifacts").GetArrayLength() != 0)
            throw RunnerJson.Error("IncompleteCapture", "M06 requires a complete inline input closure and its original outcome.");
        var admission = original.Data.GetProperty("admission");
        if (admission.GetProperty("modelAdmitted").ValueKind != JsonValueKind.True || admission.GetProperty("nativeSessionCreated").ValueKind != JsonValueKind.True ||
            admission.GetProperty("builtSdk").GetString() != RunnerIdentity.BuiltSdk || admission.GetProperty("runtimeVersion").GetString() != Environment.Version.ToString() ||
            admission.GetProperty("architecture").GetString() != RuntimeInformation.ProcessArchitecture.ToString())
            throw RunnerJson.Error("ReplayMismatch", "Original actual model/tool/runtime admission is missing or differs from this selected host.");
        var execution = JsonNode.Parse(RunnerWire.CreateRequest(registry, request.CaseId!, request.Data.GetProperty("idempotencyKey").GetString()!,
            inputs.Data.GetProperty("seed").GetString(), inputs.Data.GetProperty("parameters"), new(inputs.Data.GetProperty("limits")), "start").Document.Json)!;
        execution["originRunId"] = reference.GetProperty("runId").GetString(); execution["originAttemptId"] = reference.GetProperty("attemptId").GetString();
        execution["replayArtifactHash"] = inputs.Identity;
        return new(request, RunnerWire.ParseRequest(execution.ToJsonString(), registry), original, inputs);
    }

    public static RunnerReplayAdmission FromBundle(JsonElement bundle, RunnerRegistry registry)
    {
        if (bundle.ValueKind != JsonValueKind.Object || bundle.EnumerateObject().Count() != 3 ||
            bundle.EnumerateObject().Any(p => p.Name is not ("request" or "originResult" or "originInputs"))) throw RunnerJson.Error("Schema", "Closed replay receipt bundle required.");
        return Admit(bundle.GetProperty("request").GetRawText(), bundle.GetProperty("originResult").GetRawText(), bundle.GetProperty("originInputs").GetRawText(), registry);
    }

    // No native session is created here. A worker repeats admission to guard a source change after this explicit preflight.
    public static void ValidateCurrent(RunnerReplayAdmission replay, RunnerRegistry registry, CancellationToken token = default)
    {
        var request = replay.ExecutionRequest;
        var data = registry.PrepareTrustedCase(request, token);
        if (RunnerJson.Hash(data.Specification) != request.Data.GetProperty("expectedContext").GetProperty("caseTemplateHash").GetString()) throw RunnerJson.Error("StaleContext", "Current case data differs.");
        var model = RuntimeLoader.Load(data.Descriptor, data.CurrentSources, request.Limits.ToNativeLimits(), token);
        _ = RunnerStimulus.MaterializeCaptured(request, registry, model, replay.Inputs, token);
    }
}
