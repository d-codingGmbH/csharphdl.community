using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CSharpHDL.Model;
using CSharpHDL.Runtime;
using CSharpHDL.ManagedKernels;

namespace CSharpHDL.Runner;

public sealed record RunnerInvocationIds(Guid RunId, Guid AttemptId, Guid? OriginAttemptId = null)
{
    internal void Validate()
    { if (RunId == Guid.Empty || AttemptId == Guid.Empty || OriginAttemptId == Guid.Empty) throw RunnerJson.Error("Identity", "Nonempty run/attempt identities required."); }
}

public sealed record RunnerExecutionCheckpoint(string Operation, int CompletedOperations, int CompletedTimestamps,
    bool WorkObserved, JsonElement? LastCompletedContext, string InputIdentity, bool InputCaptureComplete, JsonElement? NewlyAcceptedInputs = null);

public sealed class RunnerInvocationReply
{
    internal RunnerInvocationReply(RunnerDocument document, RunnerDocument? inputs, RunnerNativeCaptureNotice? nativeCapture = null)
        : this(document, inputs, nativeCapture, null) { }
    internal RunnerInvocationReply(RunnerDocument document, RunnerDocument? inputs, RunnerNativeCaptureNotice? nativeCapture, JsonElement? executionEvidence)
    { Document = document; CapturedInputs = inputs; NativeCapture = nativeCapture; ExecutionEvidence = executionEvidence?.Clone(); }
    public RunnerDocument Document { get; }
    public RunnerDocument? CapturedInputs { get; }
    public RunnerNativeCaptureNotice? NativeCapture { get; }
    /// <summary>Separate actual M21 execution evidence. It is not an extension of the closed M06 document.</summary>
    public JsonElement? ExecutionEvidence { get; }
    public bool Accepted => Document.Schema == "chdl.runner.result.v1";
    public string Outcome => Document.Data.GetProperty("outcome").GetString()!;
}

/// <summary>One explicit application lifecycle. Job transport/terminal persistence and hard watchdogs are separate adapters.</summary>
public sealed class RunnerApplication
{
    private readonly RunnerRegistry registry;
    private readonly IRunnerNativeCapture? nativeCapture;
    private readonly KernelExecutionSelection? executionSelection;
    public RunnerApplication(RunnerRegistry registry, IRunnerNativeCapture? nativeCapture = null)
        : this(registry, nativeCapture, null) { }
    public RunnerApplication(RunnerRegistry registry, IRunnerNativeCapture? nativeCapture, KernelExecutionSelection? executionSelection)
    { this.registry = registry ?? throw new ArgumentNullException(nameof(registry)); this.nativeCapture = nativeCapture; this.executionSelection = executionSelection; }

    public JsonElement Capabilities()
    {
        var data = JsonNode.Parse(registry.Capabilities().GetRawText())!.AsObject(); data.Remove("recordIntegrity");
        foreach (var operation in data["operations"]!.AsArray()) if (operation!["name"]!.GetValue<string>() == "run") operation["supported"] = true;
        data["prerequisiteAvailability"]!["reason"] = "Trusted factories are configured explicitly; current sources/model/tool inputs are revalidated during each invocation.";
        data["idempotencyScope"] = "In-process invocation has no retained store: each explicit call is fresh. A configured owned-store adapter must enforce scoped key/context idempotency.";
        return RunnerWire.Parse(RunnerJson.Seal(RunnerJson.Parse(data.ToJsonString())), registry).Data;
    }

    public RunnerInvocationReply Invoke(string json, Action<RunnerExecutionCheckpoint>? progress = null,
        CancellationToken cancellationToken = default, RunnerInvocationIds? invocationIds = null, RunnerReplayAdmission? replay = null)
    {
        RunnerRequest request;
        try
        {
            request = RunnerWire.ParseRequest(json, registry);
            if (request.Operation is not ("run" or "start")) return Reject("Unsupported", "Unsupported", "This application invocation executes explicit run/start requests.");
            invocationIds?.Validate();
            if (request.Data.TryGetProperty("replayArtifactHash", out _) != (replay is not null) || replay is not null && replay.ExecutionRequest.Identity != request.Identity)
                throw RunnerJson.Error("ReplayMismatch", "Captured-input execution requires the exact validated original receipt.");
            if (replay is not null && invocationIds is not null && invocationIds.OriginAttemptId != replay.OriginAttemptId)
                throw RunnerJson.Error("ReplayMismatch", "Fresh replay attempt must retain its actual origin attempt.");
        }
        catch (RunnerContractException error) { return Reject(Classify(error.Code), error.Code, error.Message); }
        var clock = Stopwatch.StartNew();
        using var tokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        tokenSource.CancelAfter(TimeSpan.FromMilliseconds(request.Limits.RunnerBudget("wallTimeMs")));
        var token = tokenSource.Token;
        string? stop = null;
        void CheckStop()
        {
            if (stop is null)
            {
                if (clock.Elapsed.TotalMilliseconds >= request.Limits.RunnerBudget("wallTimeMs")) stop = "Deadline";
                else if (cancellationToken.IsCancellationRequested) stop = "CallerCancel";
            }
            if (stop is not null) { tokenSource.Cancel(); throw new AcceptedStopException(); }
        }
        string? StopAfterError()
        {
            try { CheckStop(); } catch (AcceptedStopException) { }
            return stop;
        }

        RunnerInputPlan input; RunnerCheckPlan checks; string sourceHash, descriptorFrontend;
        try
        {
            CheckStop();
            var selectedProfile = RunnerIdentity.Resource("CSharpHDL.Runner.TestPlatform.v1.json");
            string runtime = selectedProfile.GetProperty("observedHost").GetProperty("testRuntime").GetString()![4..];
            if (RunnerIdentity.BuiltSdk != RunnerIdentity.Sdk || Environment.Version.ToString() != runtime || IrProfile.ContractDigest != RunnerIdentity.NativeDigest)
                throw RunnerJson.Error("MissingPrerequisite", "The selected stable SDK/runtime/native tool profile is unavailable.");
            var prepared = registry.PrepareTrustedCase(request, token);
            descriptorFrontend = prepared.Descriptor.FrontendVersion;
            CheckStop();
            if (RunnerJson.Hash(prepared.Specification) != request.Data.GetProperty("expectedContext").GetProperty("caseTemplateHash").GetString())
                throw RunnerJson.Error("StaleContext", "Prepared testbench data differs from registered case authority.");
            var model = RuntimeLoader.Load(prepared.Descriptor, prepared.CurrentSources, request.Limits.ToNativeLimits(), token);
            sourceHash = SourceCatalogHash(model);
            if (sourceHash != request.Data.GetProperty("expectedContext").GetProperty("sourceCatalogHash").GetString())
                throw RunnerJson.Error("StaleContext", "Actual admitted source catalog differs from the expected case context.");
            input = replay is null ? RunnerStimulus.Materialize(request, registry, model, token) : RunnerStimulus.MaterializeCaptured(request, registry, model, replay.Inputs, token);
            checks = RunnerAssertionEvaluator.CreatePlan(input, registry);
            // Conservative reserves reject an impossible envelope before allocating a run/session.
            long resultReserve = 16_384 + checks.Checks.Sum(c => 2048L + c.Expected.Type.Width * 2L);
            if (resultReserve > request.Limits.RunnerBudget("maxResultBytes") ||
                Encoding.UTF8.GetByteCount(input.PlannedData.GetRawText()) + 4096 > request.Limits.RunnerBudget("maxCapturedInputBytes"))
                throw RunnerJson.Error("ResourceLimit", "Declared output/input budgets cannot retain this case's complete bounded envelope.");
            CheckStop();
        }
        catch (AcceptedStopException) { return Reject(stop == "Deadline" ? "TimedOut" : "Canceled", stop!, "Invocation stopped before native session allocation.", stop); }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { StopAfterError(); return Reject(stop == "Deadline" ? "TimedOut" : "Canceled", stop ?? "Canceled", "Invocation stopped before native session allocation.", stop); }
        catch (RuntimeException error)
        {
            if (StopAfterError() is not null) return Reject(stop == "Deadline" ? "TimedOut" : "Canceled", stop!, "Invocation stopped during admission.", stop);
            return Reject(error.Failure == RuntimeFailure.ResourceLimit ? "ResourceLimit" : "Rejected", error.Diagnostic.Code, "Native current-model admission rejected the input.");
        }
        catch (RunnerContractException error)
        {
            if (StopAfterError() is not null) return Reject(stop == "Deadline" ? "TimedOut" : "Canceled", stop!, "Invocation stopped during preparation.", stop);
            return Reject(Classify(error.Code), error.Code, error.Message);
        }
        catch (Exception)
        {
            if (StopAfterError() is not null) return Reject(stop == "Deadline" ? "TimedOut" : "Canceled", stop!, "Invocation stopped during preparation.", stop);
            return Reject("InternalFailure", "PreparationFailed", "Trusted preparation failed; no native run was allocated.");
        }

        var ids = invocationIds ?? new RunnerInvocationIds(Guid.NewGuid(), Guid.NewGuid(), replay?.OriginAttemptId);
        RunnerStimulusSession? session = null; RuntimeSessionResult? native = null;
        KernelExecutionEvidence? executed = null;
        var emptyCapture = JsonNode.Parse(input.Capture([]).GetRawText())!;
        emptyCapture["inputSeeds"] = new JsonArray(); emptyCapture["events"] = new JsonArray();
        JsonElement captured = RunnerJson.Parse(emptyCapture.ToJsonString()); bool captureComplete = false, disposed = false;
        object? cause = null; string? failureOutcome = null;
        int operations = 0, timestamps = 0;
        JsonElement? lastContext = null; bool observedWork = false;
        string? priorInput = null;
        void Report(string operation, IReadOnlyList<RuntimeObservation> observations)
        {
            operations++; if (operation == "Advance") timestamps++;
            var frame = observations.LastOrDefault(o => o.IsComplete);
            if (frame is not null) { lastContext = Sample(frame, checks.Checks[0].Storage, input.Model); observedWork = true; }
            string inputIdentity = session!.InputIdentity;
            JsonElement? changed = inputIdentity != priorInput ? session.CapturedData : null; priorInput = inputIdentity;
            progress?.Invoke(new(operation, operations, timestamps, observedWork, lastContext, inputIdentity, session.InputCaptureComplete, changed));
            CheckStop();
        }
        RunnerNativeCaptureNotice? captureNotice = null;
        try
        {
            CheckStop(); session = executionSelection is null ? input.OpenSession(token) : input.OpenSession(executionSelection, token);
            Report("Start", session.Start(token));
            while (session.PendingEventCount > 0) { CheckStop(); Report("Advance", session.Advance(token)); }
            CheckStop(); session.Complete();
            Report("Complete", []);
        }
        catch (AcceptedStopException) { failureOutcome = stop == "Deadline" ? "TimedOut" : "Canceled"; cause = Diagnostic(stop!, "Accepted application stop.", false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { StopAfterError(); failureOutcome = stop == "Deadline" ? "TimedOut" : "Canceled"; cause = Diagnostic(stop ?? "CallerCancel", "Accepted application stop.", false); }
        catch (RuntimeException error)
        { failureOutcome = error.Failure == RuntimeFailure.ResourceLimit ? "ResourceLimit" : error.Failure == RuntimeFailure.InternalFailure ? "InternalFailure" : "RuntimeFailed"; cause = NativeDiagnostic(error.Diagnostic, input.Model); }
        catch (RunnerContractException error) { failureOutcome = Classify(error.Code); if (failureOutcome == "Rejected") failureOutcome = "Incomplete"; cause = Diagnostic(error.Code, error.Message, false); }
        catch (Exception) { failureOutcome = "InternalFailure"; cause = Diagnostic("ExecutionFailed", "Trusted execution/checkpoint failed.", false); }
        finally
        {
            if (session is not null)
            {
                try { native = session.ReadResult(); captured = session.CapturedData; captureComplete = session.InputCaptureComplete; executed = session.ExecutionEvidence; }
                catch (Exception) { failureOutcome ??= "InternalFailure"; cause ??= Diagnostic("ReadFailed", "Native result/capture could not be retained.", false); }
                // Optional observation is outside the original run/cause decision. It sees only immutable returned data.
                if (nativeCapture is not null)
                {
                    try
                    {
                        captureNotice = native is null ? new(RunnerNativeCaptureState.Unavailable, "NativeReadUnavailable") :
                            nativeCapture.Capture(new(request, ids, input.Model, native, session.InputIdentity, input.CheckPlanIdentity, descriptorFrontend));
                        captureNotice ??= new(RunnerNativeCaptureState.Failed, "CaptureNoticeMissing");
                    }
                    catch (Exception) { captureNotice = new(RunnerNativeCaptureState.Failed, "NativeCaptureFailed"); }
                }
                try { session.Dispose(); disposed = session.State == RuntimeSessionState.Disposed; }
                catch (Exception) { failureOutcome ??= "InternalFailure"; cause ??= Diagnostic("DisposeFailed", "Native disposal failed.", false); }
            }
        }
        if (executionSelection is not null && session is not null && executed is null)
        { failureOutcome ??= "Incomplete"; cause ??= Diagnostic("M21ExecutionEvidenceUnavailable", "Selected execution did not retain actual backend evidence.", false); }
        RunnerAssertionEvaluation evaluation;
        try { evaluation = RunnerAssertionEvaluator.Evaluate(checks, native?.Observations ?? [], CancellationToken.None); }
        catch (RunnerContractException error)
        {
            failureOutcome ??= Classify(error.Code) == "ResourceLimit" ? "ResourceLimit" : "Incomplete";
            cause ??= Diagnostic(error.Code, error.Message, false);
            evaluation = EmptyEvaluation(checks);
        }
        catch (Exception) { failureOutcome ??= "InternalFailure"; cause ??= Diagnostic("AssertionEvaluationFailed", "Required-check evaluation failed.", false); evaluation = EmptyEvaluation(checks); }

        RunnerInvocationReply Build()
        {
            string outcome = stop is not null ? stop == "Deadline" ? "TimedOut" : "Canceled" : failureOutcome ??
                (native?.IsSuccessful != true || !captureComplete || !disposed ? "Incomplete" : evaluation.CheckOutcome);
            object? primary = stop is not null ? Diagnostic(stop, "Accepted application stop.", false) : cause;
            if (outcome != "Passed" && primary is null) primary = Diagnostic(outcome, "Required native/input/check completion did not prove the goal.", evaluation.CheckOutcome != "Incomplete");
            string lifecycle = outcome switch { "Passed" or "AssertionFailed" => "Completed", "Canceled" => "Canceled", "TimedOut" => "TimedOut", _ => "Failed" };
            var capture = RunnerJson.Parse(JsonSerializer.Serialize(new
            {
                schema = "chdl.runner.replay.v1", originRunId = ids.RunId.ToString("D"), originAttemptId = ids.AttemptId.ToString("D"),
                context = captured.GetProperty("context"), parameters = request.Parameters, seed = request.Seed, generator = request.Data.GetProperty("generator"),
                limits = request.Limits.Data, limitsIdentity = request.Limits.Identity, requestIdentity = request.Identity,
                inputIdentity = RunnerWire.InputIdentity(captured), checkPlanIdentity = input.CheckPlanIdentity,
                inputSeeds = captured.GetProperty("inputSeeds"), events = captured.GetProperty("events"), intakes = captured.GetProperty("intakes"),
                referencedArtifacts = Array.Empty<object>(), inputCaptureComplete = captureComplete, originOutcome = outcome
            }));
            var replay = RunnerWire.Parse(RunnerJson.Seal(capture), registry);
            var result = RunnerJson.Parse(JsonSerializer.Serialize(new
            {
                schema = "chdl.runner.result.v1", runId = ids.RunId.ToString("D"), attemptId = ids.AttemptId.ToString("D"), originAttemptId = ids.OriginAttemptId?.ToString("D"),
                requestIdentity = request.Identity, context = request.Data.GetProperty("expectedContext"), parameters = request.Parameters, seed = request.Seed,
                generator = request.Data.GetProperty("generator"), inputIdentity = RunnerWire.InputIdentity(captured), checkPlanIdentity = input.CheckPlanIdentity,
                limits = request.Limits.Data, limitsIdentity = request.Limits.Identity, lifecycle, outcome, originalCause = primary,
                requiredAssertions = evaluation.Required, evaluatedAssertions = evaluation.Evaluated, passedAssertions = evaluation.Passed, failedAssertions = evaluation.Failed,
                unevaluatedAssertionIds = evaluation.Data.GetProperty("unevaluatedAssertionIds"), assertions = evaluation.Data.GetProperty("assertions"),
                diagnostics = cause is null ? Array.Empty<object>() : new[] { cause },
                artifacts = new[] { new { runId = ids.RunId.ToString("D"), attemptId = ids.AttemptId.ToString("D"), kind = "inputs", hash = replay.Identity, bytes = Encoding.UTF8.GetByteCount(replay.Json) } },
                inputCaptureComplete = captureComplete, runtimeExplicitCompletion = native?.IsSuccessful == true, acceptedStopCause = stop,
                admission = new { evidenceComplete = true, modelAdmitted = true, actualModelId = input.Model.ModelId, actualContentHash = input.Model.ContentHash,
                    actualSourceCatalogHash = sourceHash, sourceMode = input.Model.SourceMode.ToString(), nativeDigest = input.Model.Model.Profile.ContractHash,
                    builtSdk = RunnerIdentity.BuiltSdk, runtimeVersion = Environment.Version.ToString(), architecture = RuntimeInformation.ProcessArchitecture.ToString(),
                    nativeSessionCreated = session is not null, nativeSessionDisposed = disposed, nativeState = native?.State.ToString() ?? "NotCreated" }
            }));
            var document = RunnerWire.Parse(RunnerJson.Seal(result), registry);
            var reply = new RunnerInvocationReply(document, replay, captureNotice);
            return executed is null ? reply : RunnerExecutionEvidence.Attach(reply,
                RunnerExecutionEvidence.Capture(request, ids, input.Model, executed, sourceHash, document, replay));
        }
        try
        {
            var candidate = Build(); // A candidate is validated before the terminal decision.
            StopAfterError();
            return stop is null ? candidate : Build();
        }
        catch (RunnerContractException error)
        {
            // Explicit incomplete fallback retains the first native/stop cause and all missing required IDs.
            failureOutcome ??= error.Code is "ResourceLimit" or "PayloadLimit" ? "ResourceLimit" : "InternalFailure";
            cause ??= Diagnostic(error.Code, "Validated application result could not be published with complete context.", false);
            evaluation = EmptyEvaluation(checks);
            try { return Build(); }
            catch (Exception) { return Reject("InternalFailure", "ResultPublicationFailed", "No validated terminal result could be published."); }
        }
    }

    private sealed class AcceptedStopException : Exception;
    private RunnerInvocationReply Reject(string outcome, string code, string message, string? stop = null)
    {
        var data = RunnerJson.Parse(JsonSerializer.Serialize(new { schema = "chdl.runner.error.v1", operation = "run", code, message, goalSatisfied = false, outcome, acceptedStopCause = stop }));
        return new(RunnerWire.Parse(data, registry), null);
    }
    private static string Classify(string code) => code switch
    { "Unsupported" or "UnsupportedCase" => "Unsupported", "MissingPrerequisite" or "MetadataMissing" => "MissingPrerequisite", "ResourceLimit" or "PayloadLimit" => "ResourceLimit", "InternalFailure" => "InternalFailure", _ => "Rejected" };
    private static object Diagnostic(string code, string message, bool complete) => new { code, message, contextComplete = complete, nativeFailure = (string?)null, context = (object?)null };
    private static string SourceCatalogHash(LoadedModel model) => RunnerJson.Hash(RunnerJson.Parse(JsonSerializer.Serialize(model.Model.Sources.OrderBy(s => s.Path, StringComparer.Ordinal)
        .Select(s => new { path = s.Path, hash = s.Hash, utf16Length = s.Utf16Length }).ToArray())));
    private static object Source(IrSource span, LoadedModel model) => new { path = span.Path, hash = span.Hash,
        utf16Length = model.Model.Sources.Single(s => s.Path == span.Path).Utf16Length, start = span.Start, length = span.Length };
    private static object NativeDiagnostic(RuntimeDiagnostic d, LoadedModel model) => new
    {
        code = d.Code, message = d.Message, contextComplete = true, nativeFailure = d.Failure.ToString(),
        context = new { time = d.Time?.ToString(), delta = d.Delta, budget = d.Budget, phase = d.Phase?.ToString(), modelId = d.ModelId, instance = d.Instance, elementId = d.ElementId,
            processIds = d.Processes, changedSignalIds = d.ChangedSignals, sources = d.Sources.Select(s => Source(s, model)).ToArray() }
    };
    private static JsonElement? Sample(RuntimeObservation frame, IrStorage required, LoadedModel model)
    {
        var sample = frame.Samples.SingleOrDefault(s => s.Storage.Id == required.Id); if (sample is null) return null;
        return RunnerJson.Parse(JsonSerializer.Serialize(new { modelId = frame.ModelId, contentHash = frame.ContentHash, instance = sample.Storage.Instance, storageId = sample.Storage.Id,
            source = Source(sample.Storage.Source, model), time = frame.Time.ToString(), delta = frame.Delta, phase = frame.Phase.ToString(), isComplete = frame.IsComplete, value = RunnerInputSet.Value(sample.Value) }));
    }
    private static RunnerAssertionEvaluation EmptyEvaluation(RunnerCheckPlan plan) => new(RunnerJson.Parse(JsonSerializer.Serialize(new
    { requiredAssertions = plan.Checks.Count, evaluatedAssertions = 0, passedAssertions = 0, failedAssertions = 0, unevaluatedAssertionIds = plan.Checks.Select(c => c.Id).ToArray(), assertions = Array.Empty<object>() })));
}
