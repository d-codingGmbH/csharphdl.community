using System.Text.Json;
using System.Text.Json.Nodes;
using CSharpHDL.ManagedKernels;
using CSharpHDL.Runtime;

namespace CSharpHDL.Runner;

/// <summary>
/// Separate bounded actual-backend data. Validation is consistency only; owned
/// worker publication is a separate authority. Closed M06/M07 schemas are unchanged.
/// </summary>
public static class RunnerExecutionEvidence
{
    public const string Schema = "chdl.runner.execution-evidence.m21.v1";
    public const int MaximumBytes = 32768;
    public static string? SelectionIdentity(KernelExecutionSelection? selection)
    {
        if (selection is null) return null;
        _ = new KernelExecutionSelection(selection.ProfileId, selection.Backend);
        return RunnerJson.Hash(RunnerJson.Parse(JsonSerializer.Serialize(new { profileId = selection.ProfileId, backend = selection.Backend })));
    }

    internal static JsonElement Capture(RunnerRequest request, RunnerInvocationIds ids, LoadedModel model,
        KernelExecutionEvidence execution, string sourceCatalogHash, RunnerDocument result, RunnerDocument inputs)
    {
        var selection = new KernelExecutionSelection(execution.ProfileId, execution.Backend);
        var payload = RunnerJson.Parse(JsonSerializer.Serialize(new
        {
            schema = Schema, selectionIdentity = SelectionIdentity(selection), profileId = execution.ProfileId, backend = execution.Backend,
            runId = ids.RunId.ToString("D"), attemptId = ids.AttemptId.ToString("D"), requestIdentity = request.Identity,
            contextIdentity = RunnerJson.Hash(request.Data.GetProperty("expectedContext")), modelId = model.ModelId,
            contentHash = model.ContentHash, sourceCatalogHash, sourceMode = model.SourceMode.ToString(),
            inputIdentity = result.Data.GetProperty("inputIdentity"), checkPlanIdentity = result.Data.GetProperty("checkPlanIdentity"),
            limitsIdentity = request.Limits.Identity, nativeResultIdentity = result.Identity, publishedResultIdentity = result.Identity,
            nativeInputsIdentity = inputs.Identity, publishedInputsIdentity = inputs.Identity,
            execution = new
            {
                execution.ProfileId, execution.Backend, execution.ModelId, execution.ContentHash,
                sourceMode = execution.SourceMode.ToString(), execution.KernelIdentity, execution.RecipeIdentity,
                execution.GeneratorIdentity, execution.CompilationOutcome, execution.CompilationCount, execution.GeneratedProcessCount,
                execution.WaveInvocations, execution.CompletedWaves, execution.ProcessInvocations, execution.CompletedProcesses,
                execution.RuntimeMaxObservations, execution.KernelMaxObservations
            }
        }), MaximumBytes);
        // Normalize only this additive document's naming; original wire records retain their own canonical representation.
        var node = JsonNode.Parse(payload.GetRawText())!.AsObject();
        var actual = node["execution"]!.AsObject();
        foreach (var field in actual.ToArray())
        {
            string key = char.ToLowerInvariant(field.Key[0]) + field.Key[1..];
            if (key == field.Key) continue; actual.Remove(field.Key); actual[key] = field.Value;
        }
        var sealedEvidence=RunnerJson.Seal(RunnerJson.Parse(node.ToJsonString(), MaximumBytes));
        ValidateNative(sealedEvidence,new(result,inputs));
        return sealedEvidence;
    }

    /// <summary>Consistent data attachment only; this does not mint owned run authority.</summary>
    public static RunnerInvocationReply Attach(RunnerInvocationReply reply, JsonElement evidence)
    {
        Validate(evidence, reply);
        return new(reply.Document, reply.CapturedInputs, reply.NativeCapture, evidence);
    }

    /// <summary>Retain native identities while binding an accepted stop to its exact final terminal pair.</summary>
    public static RunnerInvocationReply BindPublication(JsonElement evidence, RunnerInvocationReply native, RunnerInvocationReply published)
    {
        ValidateNative(evidence, native);
        var node = JsonNode.Parse(evidence.GetRawText())!.AsObject(); node.Remove("recordIntegrity");
        node["publishedResultIdentity"] = published.Document.Identity;
        node["publishedInputsIdentity"] = published.CapturedInputs?.Identity ?? throw RunnerJson.Error("Incomplete", "Published inputs are required.");
        return Attach(published, RunnerJson.Seal(RunnerJson.Parse(node.ToJsonString(), MaximumBytes)));
    }

    /// <summary>Require the exact original native pair before any authorized accepted-stop publication remap.</summary>
    public static void ValidateNative(JsonElement evidence, RunnerInvocationReply native)
    {
        Validate(evidence, native);
        if(evidence.GetProperty("nativeResultIdentity").GetString()!=native.Document.Identity||
            evidence.GetProperty("nativeInputsIdentity").GetString()!=native.CapturedInputs!.Identity)
            throw RunnerJson.Error("M21Evidence", "Exact original native result/input identities required before publication.");
    }

    public static void Validate(JsonElement evidence, RunnerInvocationReply reply, RunnerRequest? request = null)
    {
        try { ValidateCore(evidence, reply, request); }
        catch (RunnerContractException) { throw; }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException or RuntimeException)
        { throw RunnerJson.Error("M21Evidence", "Malformed or unsupported separate execution evidence."); }
    }

    private static void ValidateCore(JsonElement evidence, RunnerInvocationReply reply, RunnerRequest? request)
    {
        var d = RunnerJson.Parse(evidence.GetRawText(), MaximumBytes); RunnerJson.VerifyIntegrity(d);
        string[] names = ["schema","selectionIdentity","profileId","backend","runId","attemptId","requestIdentity","contextIdentity","modelId","contentHash","sourceCatalogHash","sourceMode","inputIdentity","checkPlanIdentity","limitsIdentity","nativeResultIdentity","publishedResultIdentity","nativeInputsIdentity","publishedInputsIdentity","execution","recordIntegrity"];
        if (d.ValueKind != JsonValueKind.Object || d.EnumerateObject().Count() != names.Length || names.Any(n => !d.TryGetProperty(n,out _)) ||
            d.GetProperty("schema").GetString() != Schema || !reply.Accepted || reply.CapturedInputs is null)
            throw RunnerJson.Error("M21Evidence", "Closed separate execution evidence and terminal pair required.");
        string S(string name) => d.GetProperty(name).GetString()!;
        var selected = new KernelExecutionSelection(S("profileId"), S("backend"));
        if (S("selectionIdentity") != SelectionIdentity(selected)) throw RunnerJson.Error("M21Evidence", "Execution selection identity differs.");
        var result = reply.Document.Data; var context = result.GetProperty("context");
        foreach (string name in new[] { "runId","attemptId","requestIdentity","inputIdentity","checkPlanIdentity","limitsIdentity" })
            if (S(name) != result.GetProperty(name).GetString()) throw RunnerJson.Error("M21Evidence", "Execution evidence belongs to a different terminal context.");
        if (S("publishedResultIdentity") != reply.Document.Identity || S("publishedInputsIdentity") != reply.CapturedInputs.Identity ||
            S("contextIdentity") != RunnerJson.Hash(context) || S("modelId") != context.GetProperty("modelId").GetString() ||
            S("contentHash") != context.GetProperty("contentHash").GetString() || S("sourceCatalogHash") != context.GetProperty("sourceCatalogHash").GetString() ||
            S("sourceMode") != RuntimeSourceMode.CurrentCatalogVerified.ToString() || request is not null && request.Identity != S("requestIdentity"))
            throw RunnerJson.Error("M21Evidence", "Execution evidence source/model/result binding changed.");
        foreach (string name in new[] { "nativeResultIdentity","nativeInputsIdentity","publishedResultIdentity","publishedInputsIdentity" })
            if (!Hash(S(name))) throw RunnerJson.Error("M21Evidence", "Exact native and publication hashes required.");
        var a = d.GetProperty("execution");
        string[] fields = ["profileId","backend","modelId","contentHash","sourceMode","kernelIdentity","recipeIdentity","generatorIdentity","compilationOutcome","compilationCount","generatedProcessCount","waveInvocations","completedWaves","processInvocations","completedProcesses","runtimeMaxObservations","kernelMaxObservations"];
        if (a.ValueKind != JsonValueKind.Object || a.EnumerateObject().Count() != fields.Length || fields.Any(n => !a.TryGetProperty(n,out _)))
            throw RunnerJson.Error("M21Evidence", "Exact actual execution snapshot required.");
        foreach (string name in new[] { "profileId","backend","modelId","contentHash","sourceMode" })
            if (a.GetProperty(name).GetString() != S(name)) throw RunnerJson.Error("M21Evidence", "Actual execution differs from bound context.");
        long Count(string name)
        { if (!a.GetProperty(name).TryGetInt64(out long n) || n < 0) throw RunnerJson.Error("M21Evidence", "Nonnegative actual counters required."); return n; }
        if (Count("completedWaves") > Count("waveInvocations") || Count("completedProcesses") > Count("processInvocations"))
            throw RunnerJson.Error("M21Evidence", "Completed execution exceeds actual invocations.");
        long compilationCount = Count("compilationCount"); _ = Count("generatedProcessCount");
        if (Count("generatedProcessCount") == 0 && Count("processInvocations") != 0)
            throw RunnerJson.Error("M21Evidence", "An execution with no generated delegates cannot invoke them.");
        if (Count("runtimeMaxObservations") < 1 || a.GetProperty("kernelMaxObservations").ValueKind != JsonValueKind.Null && Count("kernelMaxObservations") < 1)
            throw RunnerJson.Error("M21Evidence", "Actual observation budget context required.");
        string outcome = a.GetProperty("compilationOutcome").GetString()!;
        if (selected.Backend == "interpreter")
        {
            if (outcome != "NotRequested" || compilationCount != 0 || Count("waveInvocations") != 0 || Count("processInvocations") != 0 || Count("generatedProcessCount") != 0 || a.GetProperty("kernelMaxObservations").ValueKind != JsonValueKind.Null ||
                new[] { "kernelIdentity","recipeIdentity","generatorIdentity" }.Any(n => a.GetProperty(n).ValueKind != JsonValueKind.Null))
                throw RunnerJson.Error("M21Evidence", "Interpreter execution cannot claim compiled kernel effects.");
        }
        else if (outcome is not ("Compiled" or "ReusedCompiledObject") || compilationCount != (outcome == "Compiled" ? 1 : 0) ||
            new[] { "kernelIdentity","recipeIdentity","generatorIdentity" }.Any(n => !Hash(a.GetProperty(n).GetString())) ||
            a.GetProperty("kernelIdentity").GetString() != a.GetProperty("recipeIdentity").GetString())
            throw RunnerJson.Error("M21Evidence", "Managed execution requires its actual compilation and recipe identity.");
    }
    private static bool Hash(string? text) => text is { Length:64 } && text.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}
