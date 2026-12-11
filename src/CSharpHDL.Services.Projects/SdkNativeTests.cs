using System.Security.Cryptography;
using System.Text.Json;
using CSharpHDL.Protocol;
using CSharpHDL.Runner;
using CSharpHDL.Runtime;
using CSharpHDL.Traces;

namespace CSharpHDL.Services.Projects;

public sealed partial class ProjectCatalog
{
    private sealed record SdkTestSuite(LoadedModel Model, IReadOnlyDictionary<string, RuntimeValue> Seeds,
        ILookup<RuntimeTime, RuntimeInputEvent> Schedule, int AssignmentCount);
    private sealed record SuiteCapture(IReadOnlyList<RuntimeObservation> Frames, string[] SignalIds, string Identity);
    private readonly record struct CaseCoordinate(string Time, string Phase, string Signal);

    private JsonElement ExecuteSuite(TestJob job, CancellationToken token)
    {
        var suite = sdkSuite!;
        var selected = job.CaseIds.Select(id => definitions[id]).ToArray();
        string[] signals = selected.Select(test => test.SignalId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        Need(signals.Length <= ServiceTraceFormat.MaxSignals, "CaptureSelection", "The selected tests exceed the native signal budget.", TraceOperationResult.ResourceLimit);
        var pending = selected.Select(test => new CaseCoordinate(test.Time, test.Phase, test.SignalId)).ToHashSet();
        var witnessed = new Dictionary<CaseCoordinate, (NativePoint Position, RuntimeValue Value)>();
        var frames = new List<RuntimeObservation>();
        long retainedSamples = 0, retainedBits = 0;
        using var commitment = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Observe(IReadOnlyList<RuntimeObservation> episode)
        {
            foreach (var frame in episode)
            {
                token.ThrowIfCancellationRequested();
                Need(frame.IsComplete && ReferenceEquals(frame.Identity, suite.Model.Identity) && frame.Samples.Count == signals.Length,
                    "IncompleteCapture", "The native episode did not produce its full selected frame.", TraceOperationResult.Incomplete);
                string time = frame.Time.ToString(), phase = frame.Phase.ToString();
                int ordinal = frames.Count;
                retainedSamples += signals.Length;
                Need(retainedSamples <= 262144, "SuiteCaptureLimit",
                    "SDK test observations exceeded the retained sample budget.", TraceOperationResult.ResourceLimit);
                for (int i = 0; i < signals.Length; i++)
                {
                    var sample = frame.Samples[i];
                    retainedBits += sample.Value.Type.Width;
                    Need(sample.Storage.Id == signals[i], "IncompleteCapture", "The selected native sample is missing.", TraceOperationResult.Incomplete);
                    Need(retainedBits <= 16777216, "SuiteCaptureLimit", "SDK test observations exceeded the retained bit budget.", TraceOperationResult.ResourceLimit);
                    var coordinate = new CaseCoordinate(time, phase, sample.Storage.Id);
                    if (pending.Contains(coordinate))
                        Need(witnessed.TryAdd(coordinate, (new(ordinal, i, time, frame.Delta, phase, true), sample.Value)),
                            "AssertionObservation", "The authored time and phase select multiple observations.", TraceOperationResult.Incomplete);
                }
                frames.Add(frame);
                // Include exact frame ordering, phase and typed values even when no waveform root is configured.
                commitment.AppendData(JsonSerializer.SerializeToUtf8Bytes(new { ordinal, time, frame.Delta, phase,
                    samples = frame.Samples.Select(sample => new { id = sample.Storage.Id, value = Value(sample.Value) }) }, Json));
                commitment.AppendData("\n"u8);
            }
        }

        using (var session = suite.Model.CreateSustainedSession(suite.Schedule[new RuntimeTime(0)], suite.Seeds, signals, token))
        {
            Observe(session.Start(token));
            if (session.HasPendingTimestamp) Observe(session.Advance(token));
            foreach (var episode in suite.Schedule)
            {
                token.ThrowIfCancellationRequested();
                if (episode.Key.Femtoseconds == 0) continue;
                session.ScheduleNext(episode, token);
                Observe(session.Advance(token));
            }
            session.Complete();
            Need(session.State == RuntimeSessionState.Completed && session.Failure == null && pending.Count == witnessed.Count,
                "AssertionObservation", "Each selected assertion requires one complete actual observation.", TraceOperationResult.Incomplete);
        }

        job.Capture = new(frames, signals, Convert.ToHexStringLower(commitment.GetHashAndReset()));
        NativeProjection? recording = null;
        if (options.Waveforms != null)
        {
            recording = BuildSuiteProjection(job, token);
            lock (jobsGate) nativeProjections.Add(job.Id, recording);
        }
        int failed = 0;
        var results = new List<object>(selected.Length);
        foreach (var test in selected)
        {
            token.ThrowIfCancellationRequested();
            var actual = witnessed[new(test.Time, test.Phase, test.SignalId)];
            bool passed = RunnerAssertionEvaluator.Compare("ExactState", test.Expected, actual.Value).Passed;
            if (!passed) failed++;
            var diagnostic = passed ? null : new { code = "CHDL_ASSERTION", message = "Authored expectation differs from this concrete native observation.",
                definitionSource = test.DefinitionSource, relatedSource = test.SignalSource, test.InstanceId, test.SignalId };
            results.Add(new { id = test.Id, status = passed ? "Passed" : "Failed", test.InstanceId, test.InstancePath,
                test.SignalId, test.Time, test.Phase, expected = Value(test.Expected), actual = Value(actual.Value), position = actual.Position,
                test.DefinitionSource, signalSource = test.SignalSource, diagnostic });
        }
        job.CaseResults = JsonSerializer.SerializeToElement(results, Json);
        return JsonSerializer.SerializeToElement(new { schema = "chdl.services.r1.test-result.v3", outcome = failed == 0 ? "Passed" : "AssertionFailed",
            contextId = Context.ContextId, sourceGeneration = Context.Identity.SourceGeneration, requestIdentity = job.RequestIdentity,
            nativeRequestIdentity = testScheduleIdentity, oracleHash, backend = "interpreter", traceToken = Guid.NewGuid().ToString("N"),
            mapIdentity = nativeMapIdentity, archiveIdentity = job.Capture.Identity, caseCount = selected.Length, failedCount = failed,
            assignmentCount = suite.AssignmentCount,
            recording = recording == null ? null : new { recording.TraceHash, recording.IndexIdentity, recording.Samples, recording.From, recording.To, complete = true } }, Json);
    }

    private NativeProjection BuildSuiteProjection(TestJob job, CancellationToken token)
    {
        string workRoot = options.Waveforms!.WorkRoot;
        Need(Path.IsPathFullyQualified(workRoot), "WaveConfiguration", "An absolute trusted waveform work root is required.");
        TraceFileBoundary.RejectLinks(workRoot);
        string root = Path.Combine(workRoot, "native-" + Guid.NewGuid().ToString("N"));
        string source = Path.Combine(root, "capture.trace"), store = Path.Combine(root, "index");
        Directory.CreateDirectory(root);
        try
        {
            var capture = job.Capture!;
            var receipt = NativeWaveformRecording.WriteCompleted(source, "r1-projection/" + job.Id, sdkSuite!.Model,
                capture.Frames, snapshot.Buffers, capture.SignalIds, token);
            using var index = ServiceTraceIndex.Build(IndexOptions(store, source, receipt.TraceHash, "r1-projection/" + job.Id,
                Context.Identity.SourceGeneration), token);
            return new() { Root = root, Store = store, Source = source, TraceHash = receipt.TraceHash, IndexIdentity = index.IndexIdentity,
                Samples = receipt.Samples, From = capture.Frames[0].Time.ToString(), To = capture.Frames[^1].Time.ToString() };
        }
        catch { Directory.Delete(root, true); throw; }
    }
}
