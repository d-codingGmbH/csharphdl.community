using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using CSharpHDL.ManagedKernels;
using CSharpHDL.Model;
using CSharpHDL.Protocol;
using CSharpHDL.Runner;
using CSharpHDL.Runner.Native;
using CSharpHDL.Runtime;
using CSharpHDL.Traces;

namespace CSharpHDL.Services.Projects;

public sealed partial class ProjectCatalog
{
    private sealed record TestDefinition(string Id, string InstanceId, string InstancePath, string SignalId, string Time, string Phase,
        RuntimeValue Expected, TraceSourceSpan DefinitionSource, TraceSourceSpan SignalSource);
    private sealed class TestJob
    {
        internal required string Id, RequestIdentity;
        internal required string[] CaseIds;
        internal required CancellationTokenSource Stop;
        internal readonly TaskCompletionSource<bool> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Work => Completion.Task;
        internal string State = "Queued";
        internal bool CancelRequested, Stale;
        internal JsonElement? Result;
        internal object? Error;
        internal NativeLocalRunner? Runner;
        internal NativeReply? Native;
        internal JsonElement? CaseResults;
        internal SuiteCapture? Capture;
    }
    private readonly object jobsGate = new();
    private readonly Dictionary<string, TestJob> jobs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TestDefinition> definitions = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource testsLifetime = new();
    private BlockingCollection<Action>? jobQueue;
    private Thread? jobWorker;
    private NativeDocument nativeRequest = null!;
    private string nativeContextIdentity = "", nativeMapIdentity = "";
    private string actualRootClockId = "";
    private JsonElement inputBindings, captureSignals;
    private SdkTestSuite? sdkSuite;
    private string testScheduleIdentity = "";

    private static RuntimeValue ReadRuntimeValue(JsonElement value) => new(new IrType(value.GetProperty("width").GetInt32(),
        value.GetProperty("signed").GetBoolean(), Enum.Parse<IrDomain>(value.GetProperty("domain").GetString()!, false)), value.GetProperty("bits").GetString()!);
    private static object Value(RuntimeValue value) => new { width = value.Type.Width, signed = value.Type.Signed, domain = value.Type.Domain.ToString(), bits = value.Bits };
    private static JsonElement Binding(JsonElement row) => JsonSerializer.SerializeToElement(new
    {
        storageId = row.GetProperty("storageId"), key = row.GetProperty("key"), instanceId = row.GetProperty("instanceId"), instancePath = row.GetProperty("instancePath"),
        canonicalCellId = row.GetProperty("canonicalCellId"), type = row.GetProperty("type"), source = row.GetProperty("source")
    }, Json);
    private void InitializeTests(ProjectPlan plan, JsonElement oracle, CancellationToken token)
    {
        var selectedTests = discovery.GetProperty("tests");
        if (options.SdkProject && selectedTests.GetArrayLength() == 0) return;
        nativeContextIdentity = plan.ContextIdentity; nativeMapIdentity = plan.MapIdentity;
        actualRootClockId = plan.Model.ClockId ?? throw ServiceWire.Error("ClockMapping", "This native profile requires an admitted canonical root clock.");
        var model = plan.Model.Model;
        var map = plan.Map.GetProperty("signals").EnumerateArray().ToDictionary(s => s.GetProperty("storageId").GetString()!, StringComparer.Ordinal);
        var cells = model.Storage.ToLookup(s => s.Instance, StringComparer.Ordinal);
        IrStorage Cell(string path, string member) => cells[path].Single(s => s.Key.EndsWith("." + member, StringComparison.Ordinal));
        var rootInputs = model.Storage.Where(s => s.Instance == model.Root && s.Kind == IrStorageKind.Input).ToArray();
        var inputNames = rootInputs.ToLookup(cell => cell.Instance + "." + cell.Key[(cell.Key.LastIndexOf('.') + 1)..], StringComparer.Ordinal);
        IrStorage Logical(string name)
        {
            var matches = inputNames[name];
            Need(matches.Count() == 1, "InputSelector", "An authored selector must name a unique concrete root input.");
            return matches.Single();
        }
        var seeds = new Dictionary<string, RuntimeValue>(StringComparer.Ordinal);
        var schedule = oracle.GetProperty("inputSchedule");
        if (options.SdkProject) Closed(schedule, "initialSeeds", "events");
        foreach (var row in schedule.GetProperty("initialSeeds").EnumerateObject())
        {
            var cell = Logical(row.Name);
            var value = ReadRuntimeValue(row.Value);
            Need(value.Type.Equals(cell.Type), "InputType", "The initial value must match the root input type.");
            seeds.Add(cell.Id, value);
        }
        Need((options.SdkProject || rootInputs.Length == 10) && seeds.Count == rootInputs.Length && rootInputs.All(s => seeds.ContainsKey(s.Id)),
            "InputSelection", "The authored schedule must seed all inputs of the selected root.");
        var events = new List<RuntimeInputEvent>();
        RuntimeTime? previous = null;
        int eventLimit = options.SdkProject ? 262144 : 4096;
        foreach (var row in schedule.GetProperty("events").EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            if (options.SdkProject) Closed(row, "time", "assignments");
            string stamp = row.GetProperty("time").GetString()!;
            var time = RuntimeTime.Parse(stamp);
            var assignments = row.GetProperty("assignments");
            if (options.SdkProject)
                Need(time.ToString() == stamp && (!previous.HasValue || previous.Value.CompareTo(time) < 0) && assignments.EnumerateObject().Any(),
                    "ScheduleOrder", "SDK schedules require consecutive ordered timestamp groups with an assignment.");
            foreach (var assignment in row.GetProperty("assignments").EnumerateObject())
            {
                Need(events.Count < eventLimit, "InputSelection", "The authored schedule exceeds its assignment budget.", TraceOperationResult.ResourceLimit);
                var cell = Logical(assignment.Name);
                var value = ReadRuntimeValue(assignment.Value);
                Need(value.Type.Equals(cell.Type), "InputType", "The event value must match the root input type.");
                events.Add(new("m25-event-" + events.Count.ToString(CultureInfo.InvariantCulture), time, cell.Id, value));
            }
            previous = time;
        }
        Need(events.Count > 0, "InputSelection", "A bounded complete authored event schedule is required.");
        string[] captured = options.SdkProject
            ? selectedTests.EnumerateArray().Select(t => t.GetProperty("signalId").GetString()!).Distinct(StringComparer.Ordinal).ToArray()
            : [Cell("top/Core/U", "Tx").Id, Cell("top/Witness", "Tx").Id, Cell("top/Witness", "b").Id,
                Cell("top/Witness", "d").Id, Cell("top/Witness", "s").Id, Cell("top/Witness", "t").Id, Cell("top", "K").Id];
        Array.Sort(captured, StringComparer.Ordinal);
        if (options.SdkProject)
            sdkSuite = new(plan.Model, seeds, events.ToLookup(e => e.Time), events.Count);
        if (plan.UsesNativeWire && events.Count <= 4096 && selectedTests.GetArrayLength() <= 64)
        {
            try { nativeRequest = NativeWire.RunRequest(nativeContextIdentity, events, seeds, captured); }
            catch (NativeContractException error) when (options.SdkProject && error.Outcome == TraceOperationResult.ResourceLimit) { }
        }
        testScheduleIdentity = nativeRequest?.Identity ?? oracleHash;
        inputBindings = JsonSerializer.SerializeToElement(map.Where(s => seeds.ContainsKey(s.Key)).Select(s => Binding(s.Value)).ToArray(), Json);
        captureSignals = JsonSerializer.SerializeToElement(captured.Select(id => Binding(map[id])).ToArray(), Json);
        var authoredCases = oracle.GetProperty("assertions").EnumerateArray().ToDictionary(a => a.GetProperty("id").GetString()!, StringComparer.Ordinal);
        foreach (var declared in selectedTests.EnumerateArray())
        {
            string id = declared.GetProperty("id").GetString()!;
            var authored = authoredCases[id];
            Need(authored.GetProperty("kind").GetString() == "ExactState", "CheckKind", "This authored profile requires exact-state comparisons.");
            string signalId = declared.GetProperty("signalId").GetString()!;
            var signal = map[signalId];
            definitions.Add(id, new(id, declared.GetProperty("instanceId").GetString()!, declared.GetProperty("instancePath").GetString()!, signalId,
                declared.GetProperty("time").GetString()!, declared.GetProperty("phase").GetString()!, ReadRuntimeValue(authored.GetProperty("expected")),
                TraceSourceSpan.FromJson(declared.GetProperty("definitionSource"), DefinitionBytes), TraceSourceSpan.FromJson(signal.GetProperty("source"), NativeLimits.MaximumSourceFileBytes)));
        }
    }
    private static bool Terminal(string state) => state is "Completed" or "Canceled" or "Errored" or "Stale" or "Released";
    private void EnsureDiscoveryAvailable()
    { lock (jobsGate) Need(jobs.Values.All(j => Terminal(j.State)), "OperationBusy", "A native test is active; cancel or finish it before refreshing discovery.", TraceOperationResult.ResourceLimit); }
    private void QuickCurrent(CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); var now = ReadState();
        Need(!now.Dirty && now.OwnerId == state.OwnerId && now.Generation == state.Generation, "StaleWorkspace", "Current workspace scope changed.", TraceOperationResult.Stale);
        Need(CurrentDefinitions(token),
            "StaleDefinition", "Authored definitions changed.", TraceOperationResult.Stale);
        currentProject.CheckPhysical(token);
    }
    private object TestOperation(string operation, JsonElement parameters, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested(); Need(!disposed, "DisposedHandle", "Test host is disposed.", TraceOperationResult.Unavailable);
        if (operation == "r1.test.start")
        {
            bool all = parameters.TryGetProperty("all", out var allValue);
            string[] selected;
            if (all)
            {
                Closed(parameters, "all");
                Need(options.SdkProject && allValue.ValueKind == JsonValueKind.True && definitions.Count > 0,
                    "CaseSelection", "Run All requires a registered SDK test suite.");
                selected = definitions.Keys.Order(StringComparer.Ordinal).ToArray();
            }
            else
            {
                Closed(parameters, "caseIds");
                var ids = parameters.GetProperty("caseIds");
                Need(ids.ValueKind == JsonValueKind.Array && ids.GetArrayLength() >= 1 &&
                    ids.GetArrayLength() <= (options.SdkProject ? MaxSdkCases : 2) && ids.EnumerateArray().All(v => v.ValueKind == JsonValueKind.String),
                    "CaseSelection", "Select a bounded set of authored case IDs.");
                selected = ids.EnumerateArray().Select(v => v.GetString()!).Order(StringComparer.Ordinal).ToArray();
                Need(selected.Distinct(StringComparer.Ordinal).Count() == selected.Length && selected.All(definitions.ContainsKey), "CaseSelection", "Select distinct registered case IDs.");
            }
            lock (jobsGate)
            {
                Need(jobs.Count < 2 && jobs.Values.All(j => Terminal(j.State)), "JobLimit", "One active job and two total retained jobs are allowed; explicitly release old terminal jobs.", TraceOperationResult.ResourceLimit);
                Guard(() => { QuickCurrent(cancellation); return true; });
                string identity = CanonicalJson.Hash(JsonSerializer.SerializeToElement(new { schema = "chdl.services.r1.test-intent.v1", resourceId = ResourceId,
                    contextId = Context.ContextId, nativeContextIdentity, oracleHash, caseIds = selected, backend = "interpreter", nativeRequestIdentity = testScheduleIdentity }, Json));
                var stop = CancellationTokenSource.CreateLinkedTokenSource(testsLifetime.Token); stop.CancelAfter(TimeSpan.FromSeconds(60));
                var job = new TestJob { Id = Guid.NewGuid().ToString("N"), RequestIdentity = identity, CaseIds = selected, Stop = stop };
                EnsureTestWorker(); jobs.Add(job.Id, job);
                if (!jobQueue!.TryAdd(() => RunTestWork(job)))
                {
                    jobs.Remove(job.Id); stop.Dispose();
                    throw ServiceWire.Error("JobLimit", "The bounded owned worker queue is full.", TraceOperationResult.ResourceLimit);
                }
                return new { job = JobView(job) };
            }
        }
        if (operation == "r1.test.artifact") Closed(parameters, "jobId", "kind");
        else if (operation == "r1.test.page") Closed(parameters, "jobId", "offset");
        else Closed(parameters, "jobId");
        Need(parameters.GetProperty("jobId").ValueKind == JsonValueKind.String, "JobIdentity", "An owned job token is required.");
        string id = parameters.GetProperty("jobId").GetString()!;
        lock (jobsGate)
        {
            Need(jobs.TryGetValue(id, out _), "UnknownJob", "Job does not belong to this host/context.", TraceOperationResult.ForeignContext); var job = jobs[id];
            TouchStale(job);
            if (operation == "r1.test.page")
            {
                Need(job.State == "Completed" && job.CaseResults.HasValue, "TestPageUnavailable",
                    "A completed owned suite is required.", job.Stale ? TraceOperationResult.Stale : TraceOperationResult.Unavailable);
                return Page(job.CaseResults!.Value, parameters.GetProperty("offset"), "cases", cancellation);
            }
            if (operation == "r1.test.cancel" && !Terminal(job.State)) { job.CancelRequested = true; job.Stop.Cancel(); job.State = "Canceling"; }
            if (operation == "r1.test.release")
            {
                Need(Terminal(job.State), "JobActive", "Cancel and wait for terminal state before release.", TraceOperationResult.ResourceLimit);
                CleanupNative(job); job.Result = null; job.Error = null; job.State = "Released"; jobs.Remove(job.Id); job.Stop.Dispose();
            }
            if (operation == "r1.test.artifact")
            {
                Need(parameters.GetProperty("kind").ValueKind == JsonValueKind.String && parameters.GetProperty("kind").GetString() == "archive", "ArtifactKind", "Only the owned complete archive is available.");
                Need(job.State == "Completed" && job.Native?.Archive != null, "ArtifactUnavailable", "A current completed owned archive is required.", TraceOperationResult.Unavailable);
                return new { artifact = new { schema = "chdl.services.r1.test-artifact.v1", kind = "archive", jobId = job.Id, requestIdentity = job.RequestIdentity,
                    contextId = Context.ContextId, archive = job.Native!.Archive!.Data } };
            }
            return new { job = JobView(job) };
        }
    }
    private static object JobView(TestJob job) => new { schema = "chdl.services.r1.test-job.v1", jobId = job.Id, requestIdentity = job.RequestIdentity,
        state = job.State, cancelRequested = job.CancelRequested, result = job.Result, error = job.Error };
    // Started only by an explicit test request. Reuse one owned thread, including its
    // bounded JSON serializer pools, instead of retaining large buffers on many pool threads.
    private void EnsureTestWorker()
    {
        if (jobWorker != null) return;
        var queue = new BlockingCollection<Action>(1);
        var worker = new Thread(() =>
        {
            foreach (var work in queue.GetConsumingEnumerable()) work();
        }) { IsBackground = true, Name = "CSharpHDL R1 native tests" };
        worker.Start(); jobQueue = queue; jobWorker = worker;
    }
    private void RunTestWork(TestJob job)
    {
        try { ExecuteTest(job); }
        catch (Exception)
        {
            lock (jobsGate)
            {
                job.State = "Errored"; job.Result = null;
                job.Error ??= new { code = "NativeWorkerFailed", message = "Owned native work stopped without publishing evaluated cases." };
            }
        }
        finally { job.Completion.TrySetResult(true); }
    }
    private T NativeWorkerCall<T>(Func<T> work, CancellationToken cancellation)
    {
        var completed = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (jobsGate)
        {
            Need(!disposed && jobs.Values.All(j => Terminal(j.State)), "OperationBusy", "Finish or cancel the active native test before opening its waveform.", TraceOperationResult.ResourceLimit);
            cancellation.ThrowIfCancellationRequested(); EnsureTestWorker();
            Need(jobQueue!.TryAdd(() => { try { cancellation.ThrowIfCancellationRequested(); completed.SetResult(work()); } catch (Exception error) { completed.SetException(error); } }),
                "OperationBusy", "The owned native worker is busy.", TraceOperationResult.ResourceLimit);
        }
        return completed.Task.GetAwaiter().GetResult();
    }
    private void TouchStale(TestJob job)
    {
        try { Guard(() => { QuickCurrent(CancellationToken.None); return true; }); }
        catch (ServiceContractException error)
        {
            job.Stale = true; job.CancelRequested = true; job.Error = new { code = error.Code, message = "The owned test's source/context is stale." };
            if (!Terminal(job.State)) { job.Stop.Cancel(); job.State = "Canceling"; }
            else { CleanupNative(job); job.Result = null; job.State = "Stale"; }
        }
    }
    private void ExecuteTest(TestJob job)
    {
        JsonElement? result = null; ServiceContractException? failure = null;
        try
        {
            lock (jobsGate) { if (!job.CancelRequested) job.State = "Running"; }
            CancellationToken token = job.Stop.Token; token.ThrowIfCancellationRequested();
            Guard(() => { QuickCurrent(token); currentProject.CheckCompilerInputs(token); return true; });
            if (nativeRequest == null) result = ExecuteSuite(job, token);
            else result = ExecuteWireTest(job, token);
            Guard(() => { QuickCurrent(token); currentProject.CheckCompilerInputs(token); return true; }); token.ThrowIfCancellationRequested();
        }
        catch (Exception error) when (Known(error)) { failure = Map(error); }
        finally
        {
            FinishTest(job, result, failure);
        }
    }

    private JsonElement ExecuteWireTest(TestJob job, CancellationToken token)
    {
        var runner = new NativeLocalRunner(workspace, new KernelExecutionSelection(backend: "interpreter")); job.Runner = runner;
        var native = runner.Execute(nativeRequest.Json, token); job.Native = native; token.ThrowIfCancellationRequested();
        if (native.Primary.Data.GetProperty("operationResult").GetString() != "Succeeded")
            throw new ServiceContractException(native.Primary.Data.GetProperty("code").GetString() ?? "NativeIncomplete", "The genuine native operation did not complete.",
                Enum.Parse<TraceOperationResult>(native.Primary.Data.GetProperty("operationResult").GetString()!));
        VerifyNative(native);
        return Evaluate(job, native, runner, token);
    }

    private void FinishTest(TestJob job, JsonElement? result, ServiceContractException? failure)
    {
        lock (jobsGate)
        {
            bool canceled = job.Stop.IsCancellationRequested;
            if (job.Stale || failure?.Outcome == TraceOperationResult.Stale) { job.Stale = true; job.State = "Stale"; result = null; }
            else if (canceled && (job.CancelRequested || disposed)) { job.State = "Canceled"; result = null; }
            else if (failure != null || canceled || result == null) { job.State = "Errored"; result = null; }
            else job.State = "Completed";
            if (result == null)
            {
                try { CleanupNative(job); }
                catch (Exception error) when (Known(error)) { failure = Map(error); job.State = "Errored"; }
                job.Error ??= new { code = failure?.Code ?? (canceled ? job.CancelRequested || disposed ? "Canceled" : "TestDeadline" : "NativeTestFailed"), message = "Owned native test did not publish evaluated cases." };
            }
            else job.Error = null;
            job.Result = result;
        }
    }
    private void VerifyNative(NativeReply native)
    {
        Need(native.Map != null && native.Archive != null && native.Receipt != null && native.BackendEvidence != null, "OwnedCapture", "Genuine complete native artifacts required.", TraceOperationResult.Incomplete);
        var primary = native.Primary.Data; var receipt = native.Receipt!.Data; var archive = native.Archive!.Data; var evidence = native.BackendEvidence!.Data;
        Need(primary.GetProperty("nativeCompletion").GetString() == "Completed" && !primary.GetProperty("goalEvaluated").GetBoolean() && primary.GetProperty("goalSatisfied").ValueKind == JsonValueKind.Null &&
            native.Map!.Identity == nativeMapIdentity && receipt.GetProperty("contextIdentity").GetString() == nativeContextIdentity &&
            receipt.GetProperty("resultIdentity").GetString() == native.Primary.Identity && receipt.GetProperty("mapIdentity").GetString() == native.Map.Identity &&
            receipt.GetProperty("archiveIdentity").GetString() == native.Archive.Identity && evidence.GetProperty("requestIdentity").GetString() == nativeRequest.Identity &&
            evidence.GetProperty("receiptIdentity").GetString() == native.Receipt.Identity && evidence.GetProperty("resultIdentity").GetString() == native.Primary.Identity &&
            evidence.GetProperty("archiveIdentity").GetString() == native.Archive.Identity && evidence.GetProperty("execution").GetProperty("Backend").GetString() == "interpreter",
            "OwnedClosure", "Native receipt/result/map/archive/backend closure differs.", TraceOperationResult.IntegrityMismatch);
        var capture = archive.GetProperty("capture");
        Need(capture.GetProperty("state").GetString() == "Complete" && capture.GetProperty("historyComplete").GetBoolean() && capture.GetProperty("nativeObservationComplete").GetBoolean() &&
            capture.GetProperty("retainedBytesComplete").GetBoolean() && capture.GetProperty("frameCount").GetInt32() == archive.GetProperty("frames").GetArrayLength(),
            "IncompleteCapture", "Test evaluation requires the actual complete unclipped capture.", TraceOperationResult.Incomplete);
        var selected = nativeRequest.Data.GetProperty("capture").GetProperty("signalIds").EnumerateArray().Select(s => s.GetString()!).ToHashSet(StringComparer.Ordinal);
        Need(selected.SetEquals(archive.GetProperty("signalIds").EnumerateArray().Select(s => s.GetString()!)), "CaptureSelection", "Actual capture selection differs.");
        foreach (var frame in archive.GetProperty("frames").EnumerateArray())
            Need(frame.GetProperty("isComplete").GetBoolean() && frame.GetProperty("samples").GetArrayLength() == selected.Count &&
                selected.SetEquals(frame.GetProperty("samples").EnumerateArray().Select(s => s.GetProperty("storageId").GetString()!)),
                "IncompleteCapture", "A required complete native signal frame is missing.", TraceOperationResult.Incomplete);
    }
    private static object Position(JsonElement frame, JsonElement sample) => new { frameOrdinal = frame.GetProperty("frameOrdinal").GetInt32(), sampleOrdinal = sample.GetProperty("sampleOrdinal").GetInt32(),
        time = frame.GetProperty("time").GetString(), delta = frame.GetProperty("delta").GetInt32(), phase = frame.GetProperty("phase").GetString(), isComplete = frame.GetProperty("isComplete").GetBoolean() };
    private JsonElement Evaluate(TestJob job, NativeReply native, NativeLocalRunner runner, CancellationToken token)
    {
        var archive = native.Archive!.Data; var frames = archive.GetProperty("frames").EnumerateArray().ToArray();
        var queried = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var group in job.CaseIds.Select(id => definitions[id]).GroupBy(d => d.Time, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            var request = NativeWire.QueryRequest(nativeContextIdentity, native.Receipt!, group.Select(d => d.SignalId).Distinct(StringComparer.Ordinal),
                RuntimeTime.Parse(group.Key), RuntimeTime.Parse(group.Key), 256, 131072);
            var query = runner.Execute(request.Json, token);
            Need(query.Primary.Data.GetProperty("operationResult").GetString() == "Succeeded" && query.BackendEvidence != null &&
                query.BackendEvidence.Data.GetProperty("runEvidenceIdentity").GetString() == native.BackendEvidence!.Identity &&
                query.BackendEvidence.Data.GetProperty("responseIdentity").GetString() == query.Primary.Identity,
                "OwnedQuery", "The same native owner did not verify the exact assertion window.", TraceOperationResult.Incomplete);
            queried.Add(group.Key, query.Primary.Data);
        }
        int failed = 0; var cases = new List<object>();
        foreach (string id in job.CaseIds)
        {
            token.ThrowIfCancellationRequested(); var definition = definitions[id];
            var matches = frames.Where(f => f.GetProperty("time").GetString() == definition.Time && f.GetProperty("phase").GetString() == definition.Phase)
                .SelectMany(f => f.GetProperty("samples").EnumerateArray().Where(s => s.GetProperty("storageId").GetString() == definition.SignalId).Select(s => (Frame: f, Sample: s))).ToArray();
            Need(matches.Length == 1, "AssertionObservation", "Each selected assertion requires one exact complete actual observation.", TraceOperationResult.Incomplete);
            var match = matches[0]; var actual = ReadRuntimeValue(match.Sample.GetProperty("value")); var position = Position(match.Frame, match.Sample);
            Need(queried[definition.Time].GetProperty("records").EnumerateArray().Count(r => r.GetProperty("storageId").GetString() == definition.SignalId &&
                JsonElement.DeepEquals(r.GetProperty("position"), JsonSerializer.SerializeToElement(position, Json)) && JsonElement.DeepEquals(r.GetProperty("value"), match.Sample.GetProperty("value"))) == 1,
                "OwnedCoordinates", "Assertion coordinates differ from the genuine owned query.", TraceOperationResult.IntegrityMismatch);
            var compared = RunnerAssertionEvaluator.Compare("ExactState", definition.Expected, actual); if (!compared.Passed) failed++;
            object? diagnostic = compared.Passed ? null : new { code = "CHDL_ASSERTION", message = "Authored expectation differs from this concrete native observation.",
                definitionSource = definition.DefinitionSource, relatedSource = definition.SignalSource, instanceId = definition.InstanceId, signalId = definition.SignalId };
            cases.Add(new { id, status = compared.Passed ? "Passed" : "Failed", instanceId = definition.InstanceId, instancePath = definition.InstancePath,
                signalId = definition.SignalId, time = definition.Time, phase = definition.Phase, expected = Value(definition.Expected), actual = Value(actual), position,
                definitionSource = definition.DefinitionSource, signalSource = definition.SignalSource, diagnostic });
        }
        if (options.SdkProject && options.Waveforms != null)
        {
            var recording = BuildNativeProjection(job, token);
            lock (jobsGate) nativeProjections.Add(job.Id, recording);
            return JsonSerializer.SerializeToElement(new { schema = "chdl.services.r1.test-result.v2", outcome = failed == 0 ? "Passed" : "AssertionFailed",
                contextId = Context.ContextId, sourceGeneration = Context.Identity.SourceGeneration, requestIdentity = job.RequestIdentity,
                nativeRequestIdentity = nativeRequest.Identity, oracleHash, backend = "interpreter", traceToken = Guid.NewGuid().ToString("N"),
                mapIdentity = native.Map!.Identity, archiveIdentity = native.Archive.Identity, cases, captureSignals, inputBindings,
                recording = new { recording.TraceHash, recording.IndexIdentity, recording.Samples, recording.From, recording.To, complete = true } }, Json);
        }
        var instanceBySignal = captureSignals.EnumerateArray().ToDictionary(s => s.GetProperty("storageId").GetString()!, s => s.GetProperty("instanceId").GetString()!, StringComparer.Ordinal);
        var observations = frames.Where(f => f.GetProperty("phase").GetString() is "PreCommit" or "Settled").SelectMany(frame => frame.GetProperty("samples").EnumerateArray().Select(sample => new
        { signalId = sample.GetProperty("storageId").GetString(), instanceId = instanceBySignal[sample.GetProperty("storageId").GetString()!], position = Position(frame, sample), value = sample.GetProperty("value") })).ToArray();
        var result = JsonSerializer.SerializeToElement(new { schema = "chdl.services.r1.test-result.v1", outcome = failed == 0 ? "Passed" : "AssertionFailed", contextId = Context.ContextId,
            sourceGeneration = Context.Identity.SourceGeneration, requestIdentity = job.RequestIdentity, nativeRequestIdentity = nativeRequest.Identity, oracleHash, backend = "interpreter",
            nativeRequest = nativeRequest.Data, nativeResult = native.Primary.Data, receipt = native.Receipt!.Data, backendEvidence = native.BackendEvidence!.Data,
            traceToken = Guid.NewGuid().ToString("N"), mapIdentity = native.Map!.Identity, archiveIdentity = native.Archive.Identity,
            cases, captureSignals, observations, inputBindings }, Json);
        Need(ProjectFiles.Utf8.GetByteCount(result.GetRawText()) <= 250000, "ResponseLimit", "Complete test result exceeds the bounded reply allocation.", TraceOperationResult.ResourceLimit);
        return result;
    }
    private void CleanupNative(TestJob job, CancellationToken cancellation = default)
    {
        DisposeJobWaveforms(job.Id);
        if (job.Native?.Receipt != null && job.Runner != null)
        {
            var reply = job.Runner.Execute(NativeWire.CleanupRequest(nativeContextIdentity, job.Native.Receipt).Json, cancellation);
            Need(reply.Primary.Data.GetProperty("operationResult").GetString() == "Succeeded", "NativeCleanup", "Owned native receipt could not be released.", TraceOperationResult.Unavailable);
        }
        job.Native = null; job.Runner = null;
        job.CaseResults = null; job.Capture = null;
    }
    private void DisposeTests()
    {
        var elapsed = Stopwatch.StartNew(); using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2)); Thread? worker;
        lock (jobsGate)
        {
            testsLifetime.Cancel(); foreach (var job in jobs.Values.Where(j => !Terminal(j.State))) { job.CancelRequested = true; job.Stop.Cancel(); }
            jobQueue?.CompleteAdding(); worker = jobWorker;
        }
        TimeSpan remaining = TimeSpan.FromSeconds(2) - elapsed.Elapsed;
        Need(worker == null || remaining > TimeSpan.Zero && worker.Join(remaining), "OwnedStop", "Owned native work did not stop within two seconds.", TraceOperationResult.Unavailable);
        lock (jobsGate)
        {
            Need(jobs.Values.All(j => j.Work.IsCompleted), "OwnedStop", "Owned native work did not complete its stop acknowledgment.", TraceOperationResult.Unavailable);
            foreach (var job in jobs.Values) { CleanupNative(job, deadline.Token); job.Stop.Dispose(); }
            jobs.Clear(); jobQueue?.Dispose(); testsLifetime.Dispose();
        }
        Need(elapsed.Elapsed <= TimeSpan.FromSeconds(2), "OwnedStop", "Owned native cleanup exceeded two seconds.", TraceOperationResult.Unavailable);
    }
}
