using System.Globalization;
using System.Text;
using System.Text.Json;
using CSharpHDL.Traces.Capture;
using CSharpHDL.Runtime;

namespace CSharpHDL.Runner.Worker;

public static class WorkerHost
{
    public static int RunHost(string[] args)
    {
        bool control = args.Length > 0 && args[0] is "control" or "qualify-owner";
        if (!control) { Console.SetOut(TextWriter.Null); Console.SetError(TextWriter.Null); }
        try
        {
            if (args.Length < 2) throw WorkerData.Error("InvalidOptions", "Explicit fixed worker mode and trusted configuration required.");
            var options = WorkerData.Decode(args[1]);
            if (args[0] == "qualify-owner")
            {
                if (args.Length != 5 || options.Qualification != RunnerWorkerQualification.HoldAfterStart || !Guid.TryParseExact(args[2], "D", out var controlledRun) ||
                    !Guid.TryParseExact(args[3], "D", out var controlledToken) || !int.TryParse(args[4], out var sentinel) || sentinel < 2)
                    throw WorkerData.Error("Unsupported", "Only the labeled owned identity-guard qualification control is permitted.");
                var controlledStore = new WorkerStore(options);
                using (controlledStore.Lock())
                {
                    var current = controlledStore.Read(controlledRun); CheckOwner(current, controlledToken);
                    if (WorkerData.Terminal(current) || current.Progress?.WorkObserved != true) throw WorkerData.Error("Incomplete", "Identity qualification requires visible actual owned work.");
                    current.SupervisorPid = sentinel; current.SupervisorStartTicks = 1; controlledStore.Save(current);
                }
                Console.WriteLine("{\"qualification\":\"owned-process-identity-mismatch\",\"applied\":true}"); return 0;
            }
            if (control)
            {
                if (args.Length != 2) throw WorkerData.Error("InvalidOptions", "Unexpected control arguments.");
                string requestText = ReadRequest(); var registry = options.Registry(); var request = RunnerWire.ParseRequest(requestText, registry);
                RunnerDocument result;
                if (request.Operation is "capabilities" or "cases") result = RunnerWire.Parse(LocalRunnerController.Capabilities(options, request.Operation), registry);
                else
                {
                    var controller = new LocalRunnerController(options);
                    result = request.Operation switch
                    {
                        "start" => controller.Start(requestText), "status" => controller.Status(requestText), "cancel" => controller.Cancel(requestText),
                        "result" => controller.Result(requestText), "cleanup" => controller.Cleanup(requestText),
                        "replay" => controller.Replay(requestText),
                        "run" => RunToCompletion(controller, requestText),
                        _ => throw WorkerData.Error("Unsupported", "Replay/checkpoint execution is not configured by this adapter.")
                    };
                }
                Console.WriteLine(result.Json);
                return result.Schema == "chdl.runner.result.v1" && result.Data.GetProperty("outcome").GetString() != "Passed" ? 10 : 0;
            }
            if (args.Length < 4 || !Guid.TryParseExact(args[2], "D", out var run) || !Guid.TryParseExact(args[3], "D", out var token)) throw WorkerData.Error("Identity", "Owned worker run/token identity required.");
            if (args[0] == "supervise" && args.Length == 4) return WorkerSupervisor.Run(options, run, token);
            if (args[0] == "execute" && args.Length == 6 && int.TryParse(args[4], NumberStyles.None, CultureInfo.InvariantCulture, out var parent) && long.TryParse(args[5], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks))
                return Execute(options, run, token, parent, ticks);
            throw WorkerData.Error("Unsupported", "Unknown fixed local worker mode.");
        }
        catch (Exception error)
        {
            if (control)
            {
                string code = error is RunnerContractException c ? c.Code : error is RuntimeException runtime ? runtime.Diagnostic.Code : "InternalFailure";
                string outcome = code switch { "Unsupported" or "UnsupportedCase" => "Unsupported", "MissingPrerequisite" => "MissingPrerequisite", "ResourceLimit" or "PayloadLimit" => "ResourceLimit", "Incomplete" or "IncompleteCapture" or "OwnershipLost" => "Incomplete", "InternalFailure" => "InternalFailure", _ => "Rejected" };
                Console.WriteLine(RunnerJson.Canonical(WorkerData.Element(new { schema = "chdl.runner.error.v1", operation = "run", code,
                    message = error is RunnerContractException known ? known.Message : "Local worker/control failed without a validated result.", goalSatisfied = false, outcome, acceptedStopCause = (string?)null })));
            }
            return 20;
        }
    }
    private static string ReadRequest()
    {
        using var input = Console.OpenStandardInput(); using var output = new MemoryStream(); byte[] buffer = new byte[8192]; int read;
        while ((read = input.Read(buffer)) > 0) { if (read > 262_144 - output.Length) throw WorkerData.Error("PayloadLimit", "Control request exceeds its byte budget."); output.Write(buffer, 0, read); }
        return new UTF8Encoding(false, true).GetString(output.ToArray());
    }
    public static string Query(string operation, RunnerDocument status) => RunnerJson.Canonical(WorkerData.Element(new
    { schema = "chdl.runner.request.v1", operation, runId = status.Data.GetProperty("runId").GetString(), attemptId = status.Data.GetProperty("attemptId").GetString(), requestIdentity = status.Data.GetProperty("requestIdentity").GetString() }));
    private static RunnerDocument RunToCompletion(LocalRunnerController controller, string request)
    {
        var status = controller.Start(request); var clock = System.Diagnostics.Stopwatch.StartNew();
        while (status.Data.GetProperty("outcome").ValueKind == JsonValueKind.Null)
        {
            if (clock.ElapsedMilliseconds > 420_000) throw WorkerData.Error("Incomplete", "Bounded local job did not publish within the maximum configured queue/execution envelope.");
            Thread.Sleep(50); status = controller.Status(Query("status", status));
        }
        return controller.Result(Query("result", status));
    }

    private static int Execute(LocalRunnerOptions options, Guid run, Guid token, int parent, long parentTicks)
    {
        var store = new WorkerStore(options); var registry = options.Registry(); RunRecord record; RunnerRequest request;
        using (store.Lock())
        {
            record = store.Read(run); CheckOwner(record, token);
            if (!WorkerData.Alive(parent, parentTicks) || record.SupervisorPid != parent || record.SupervisorStartTicks != parentTicks || WorkerData.Terminal(record)) return 51;
            request = store.Request(record, registry);
            store.WriteEnvelope(record, "native-ready.json", WorkerData.Element(new { ready = true, pid = Environment.ProcessId, profile = WorkerData.TransportIdentity }), 16_384);
        }
        using var caller = new CancellationTokenSource(); using var done = new ManualResetEvent(false);
        var monitor = new Thread(() =>
        {
            while (!done.WaitOne((int)request.Limits.RunnerBudget("pollIntervalMs")))
            {
                if (!WorkerData.Alive(parent, parentTicks)) Environment.Exit(52); // Self-exit only; a reused parent PID grants no authority.
                try
                {
                    using var held = store.Lock(); var current = store.Read(run); CheckOwner(current, token);
                    if (WorkerData.Terminal(current)) Environment.Exit(53);
                    if (current.StopCause is not null || current.AbortCode is not null) caller.Cancel();
                }
                catch (Exception) { Environment.Exit(54); }
            }
        }) { IsBackground = true, Name = "chdl-owned-parent-stop-monitor" };
        monitor.Start();
        try
        {
            RunnerReplayAdmission? replay = null;
            if (request.Data.TryGetProperty("replayArtifactHash", out _))
            {
                using var held = store.Lock();
                var bundle = store.Envelope(record, "replay-origin.json", RunnerReplay.MaxBundleBytes) ?? throw WorkerData.Error("IncompleteCapture", "Owned replay receipt is missing.");
                replay = RunnerReplay.FromBundle(bundle, registry);
                if (replay.ExecutionRequest.Identity != request.Identity) throw WorkerData.Error("ReplayMismatch", "Owned replay receipt differs from the accepted execution request.");
            }
            NativeRecorder? nativeRecorder = null;
            if (record.NativeTraceRequestHash is not null)
            {
                try
                {
                    using var held = store.Lock();
                    var captureRequest = store.TraceRequest(record);
                    if (captureRequest is { } envelope) nativeRecorder = new(record.Scope, WorkerData.TransportIdentity, envelope, qualification: options.TraceQualification);
                }
                catch (Exception) { /* Explicit failed trace notice below; native run/check policy is unchanged. */ }
            }
            var reply = new RunnerApplication(registry, nativeRecorder, options.ExecutionSelection).Invoke(request.Document.Json, checkpoint =>
            {
                using (store.Lock())
                {
                    var current = store.Read(run); CheckOwner(current, token);
                    if (WorkerData.Terminal(current)) { caller.Cancel(); caller.Token.ThrowIfCancellationRequested(); }
                    if (checkpoint.NewlyAcceptedInputs is { } inputs)
                        store.WriteEnvelope(current, "capture.json", WorkerData.Element(new { data = inputs, complete = checkpoint.InputCaptureComplete }), request.Limits.RunnerBudget("maxCapturedInputBytes"));
                    store.WriteEnvelope(current, "progress.json", WorkerData.Element(checkpoint with { NewlyAcceptedInputs = null }), 262_144);
                }
                if (checkpoint.Operation != "Start") return;
                switch (record.Qualification)
                {
                    case RunnerWorkerQualification.HoldAfterStart:
                        while (!File.Exists(store.PathFor(run, "release.gate")) && !caller.Token.WaitHandle.WaitOne((int)request.Limits.RunnerBudget("pollIntervalMs"))) { }
                        caller.Token.ThrowIfCancellationRequested(); break;
                    case RunnerWorkerQualification.IgnoreStopAfterStart: while (true) Thread.Sleep(50);
                    case RunnerWorkerQualification.CrashAfterStart: Environment.Exit(31); break;
                    case RunnerWorkerQualification.TruncateAfterStart:
                        using (store.Lock()) store.Raw(record, "native-result.json", "{", 16_384);
                        Environment.Exit(32); break;
                    case RunnerWorkerQualification.FloodAfterStart:
                        // Fixed finite labeled noise; exceeding the declared stream budget must fail, never silently clip success.
                        using (var output = Console.OpenStandardOutput()) { byte[] data = Encoding.ASCII.GetBytes(new string('x', checked((int)request.Limits.RunnerBudget("maxWorkerStdoutBytes") + 4096))); output.Write(data); output.Flush(); }
                        break;
                    case RunnerWorkerQualification.FloodErrorAfterStart:
                        using (var output = Console.OpenStandardError()) { byte[] data = Encoding.ASCII.GetBytes(new string('e', checked((int)request.Limits.RunnerBudget("maxWorkerStderrBytes") + 4096))); output.Write(data); output.Flush(); }
                        break;
                }
            }, caller.Token, new(record.RunId, record.AttemptId, record.OriginAttemptId), replay);
            using (store.Lock())
            {
                var current = store.Read(run); CheckOwner(current, token);
                if (WorkerData.Terminal(current)) return 55;
                store.WriteEnvelope(current, "native-result.json", WorkerData.Element(new { document = reply.Document.Data, capturedInputs = reply.CapturedInputs?.Data, executionEvidence = reply.ExecutionEvidence }), 1_048_576);
                if (current.NativeTraceRequestHash is not null)
                {
                    try
                    {
                        if (options.TraceQualification == NativeCaptureQualification.DiskFull) throw new IOException("Labeled native trace disk-full boundary.");
                        if (nativeRecorder?.Candidate is { } candidate)
                        {
                            store.WriteTraceCandidate(current, candidate.Data, reply);
                            current.NativeTraceState = reply.NativeCapture?.State ?? RunnerNativeCaptureState.Unavailable;
                            current.NativeTraceCode = reply.NativeCapture?.Code;
                        }
                        else
                        {
                            current.NativeTraceState = reply.NativeCapture?.State ?? RunnerNativeCaptureState.Unavailable;
                            current.NativeTraceCode = reply.NativeCapture?.Code ?? "NativeCaptureUnavailable";
                        }
                    }
                    catch (Exception)
                    { current.NativeTraceHash = null; current.NativeTraceState = RunnerNativeCaptureState.Failed; current.NativeTraceCode = "NativeTraceWriteFailed"; }
                    store.Save(current);
                }
            }
            return 0;
        }
        catch (RunnerContractException error) when (error.Code is "ResourceLimit" or "PayloadLimit")
        {
            using var held = store.Lock(); var current = store.Read(run); CheckOwner(current, token);
            if (!WorkerData.Terminal(current)) { current.AbortCode = "StoreBudget"; if (current.StopTimestamp == 0) current.StopTimestamp = System.Diagnostics.Stopwatch.GetTimestamp(); store.Save(current); }
            return 22;
        }
        finally { done.Set(); monitor.Join((int)request.Limits.RunnerBudget("cleanupMs")); }
    }
    internal static void CheckOwner(RunRecord record, Guid token)
    { if (record.Token != token || token == Guid.Empty) throw WorkerData.Error("OwnershipLost", "Fixed worker launch does not own this run."); }
}
