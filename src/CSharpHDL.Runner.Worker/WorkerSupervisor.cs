using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace CSharpHDL.Runner.Worker;

internal static class WorkerSupervisor
{
    internal static int Run(LocalRunnerOptions options, Guid run, Guid token)
    {
        var controller = new LocalRunnerController(options); var store = new WorkerStore(options); var registry = controller.Registry;
        var self = WorkerData.Self(); OwnedWorkerProcess? native = null; Task? output = null, error = null;
        int streamFault = 0; long launchTimestamp = 0;
        try
        {
            while (true)
            {
                bool readyToPublish = false;
                RunRecord record; RunnerRequest request;
                using (store.Lock())
                {
                    record = store.Read(run); WorkerHost.CheckOwner(record, token);
                    if (WorkerData.Terminal(record)) return 0;
                    if (record.SupervisorPid != self.Pid || record.SupervisorStartTicks != self.Ticks) throw WorkerData.Error("OwnershipLost", "Supervisor launch identity changed.");
                    request = store.Request(record, registry);
                    if (record.Lifecycle == "Queued")
                    {
                        var all = store.All();
                        if (all.Count(LocalRunnerController.HoldsSlot) < options.Limits.RunnerBudget("maxConcurrentRuns") &&
                            !all.Any(r => !WorkerData.Terminal(r) && r.Lifecycle == "Queued" && r.Sequence < record.Sequence))
                        { record.Lifecycle = "Running"; record.StartedTimestamp = Stopwatch.GetTimestamp(); store.Save(record); }
                    }
                    if (record.Lifecycle == "Running")
                    {
                        controller.AcceptStop(record, false);
                        if (native is null && record.StopCause is null)
                        {
                            native = OwnedWorkerProcess.Launch(options, "execute", record, self); launchTimestamp = Stopwatch.GetTimestamp();
                            record.NativePid = native.Id; record.NativeStartTicks = native.StartTicks;
                            record.NativeLaunchCount++;
                            output = Drain(native.Output, "stdout.log", request.Limits.RunnerBudget("maxWorkerStdoutBytes"));
                            error = Drain(native.Error, "stderr.log", request.Limits.RunnerBudget("maxWorkerStderrBytes"));
                        }
                        if (Volatile.Read(ref streamFault) != 0 && record.AbortCode is null)
                        { record.AbortCode = "WorkerOutputLimit"; if (record.StopTimestamp == 0) record.StopTimestamp = Stopwatch.GetTimestamp(); }
                        var progress = store.Envelope(record, "progress.json", 262_144);
                        if (progress is { } p)
                        {
                            var next = WorkerData.Read<RunnerExecutionCheckpoint>(p);
                            if (record.Progress is not null && next.CompletedOperations < record.Progress.CompletedOperations) throw WorkerData.Error("Incomplete", "Worker progress regressed.");
                            record.Progress = next with { NewlyAcceptedInputs = null };
                        }
                        store.Save(record);
                        if (record.Qualification == RunnerWorkerQualification.CrashSupervisorAfterStart && record.Progress?.WorkObserved == true) Environment.Exit(35);
                        if (native is null)
                        {
                            record.NativeExitConfirmed = true;
                            controller.PublishFailure(record, record.StopCause == "Deadline" ? "TimedOut" : "Canceled", record.StopCause!, "Accepted stop before native launch."); return 0;
                        }
                        if (native.HasExited)
                        {
                            record.NativeExitConfirmed = true;
                            if (record.Qualification is RunnerWorkerQualification.HoldBeforePublication or RunnerWorkerQualification.InterruptBeforeCommit && record.StopCause is null && record.AbortCode is null && !File.Exists(store.PathFor(run, "release.gate")))
                            { store.Save(record); }
                            else { store.Save(record); readyToPublish = true; }
                        }
                        else
                        {
                            bool ready = store.Envelope(record, "native-ready.json", 16_384) is not null;
                            if (!ready && WorkerData.Milliseconds(launchTimestamp) >= request.Limits.RunnerBudget("workerStartupMs") && record.AbortCode is null)
                            { record.AbortCode = "WorkerStartupUnavailable"; if (record.StopTimestamp == 0) record.StopTimestamp = Stopwatch.GetTimestamp(); store.Save(record); }
                        }
                    }
                }
                if (readyToPublish)
                {
                    bool drained = Task.WaitAll(new[] { output ?? Task.CompletedTask, error ?? Task.CompletedTask }, (int)request.Limits.RunnerBudget("cleanupMs"));
                    using var held = store.Lock(); var current = store.Read(run); WorkerHost.CheckOwner(current, token);
                    if (WorkerData.Terminal(current)) return 0;
                    controller.AcceptStop(current, false);
                    if (!drained || Volatile.Read(ref streamFault) != 0) current.AbortCode ??= "WorkerOutputLimit";
                    Finish(controller, store, current, request, registry); return 0;
                }
                if (native is not null && !native.HasExited && (record.StopCause is not null || record.AbortCode is not null) &&
                    WorkerData.Milliseconds(record.StopTimestamp) >= request.Limits.RunnerBudget("cancelGraceMs"))
                {
                    bool exit = native.StopAndConfirm((int)request.Limits.RunnerBudget("cleanupMs"));
                    using var held = store.Lock(); var current = store.Read(run); WorkerHost.CheckOwner(current, token);
                    if (!WorkerData.Terminal(current))
                    {
                        current.NativeForceTerminated = true; current.NativeExitConfirmed = exit;
                        controller.PublishFailure(current, current.StopCause == "Deadline" ? "TimedOut" : current.StopCause == "CallerCancel" ? "Canceled" :
                            current.AbortCode == "WorkerStartupUnavailable" ? "MissingPrerequisite" : "ResourceLimit", current.StopCause ?? current.AbortCode ?? "WorkerCleanupFailed",
                            exit ? "Owned noncooperative worker was stopped after bounded grace; native disposal/result is unconfirmed." : "Owned worker exit could not be confirmed; artifacts remain retained.");
                    }
                    return exit ? 0 : 21;
                }
                Thread.Sleep((int)options.Limits.RunnerBudget("pollIntervalMs"));
            }
        }
        catch (Exception failure)
        {
            if (native is not null && !native.HasExited)
            { try { native.StopAndConfirm((int)options.Limits.RunnerBudget("cleanupMs")); } catch (Exception) { } }
            using var held = store.Lock(); var record = store.Read(run); WorkerHost.CheckOwner(record, token);
            if (!WorkerData.Terminal(record))
            {
                record.NativeExitConfirmed = native is null || native.HasExited;
                string code = failure is RunnerContractException c ? c.Code : "SupervisorFailed";
                controller.PublishFailure(record, code is "ResourceLimit" or "PayloadLimit" ? "ResourceLimit" : "InternalFailure", code, "Owned supervisor failed without a validated terminal result.");
            }
            return 20;
        }
        finally
        {
            if (native is not null)
            {
                if (!native.HasExited) { try { native.StopAndConfirm((int)options.Limits.RunnerBudget("cleanupMs")); } catch (Exception) { } }
                try { Task.WaitAll(new[] { output ?? Task.CompletedTask, error ?? Task.CompletedTask }, (int)options.Limits.RunnerBudget("cleanupMs")); } catch (Exception) { }
                native.Dispose();
            }
        }

        Task Drain(Stream stream, string name, long cap) => Task.Run(async () =>
        {
            using var retained = new MemoryStream(); byte[] buffer = new byte[8192];
            try
            {
                int count;
                while ((count = await stream.ReadAsync(buffer)) > 0)
                {
                    if (count > cap - retained.Length) { Interlocked.Exchange(ref streamFault, 1); continue; }
                    if (Volatile.Read(ref streamFault) != 0) continue;
                    retained.Write(buffer, 0, count);
                    using var held = store.Lock(); var record = store.Read(run); WorkerHost.CheckOwner(record, token);
                    if (!WorkerData.Terminal(record)) store.Raw(record, name, Encoding.UTF8.GetString(retained.ToArray()), cap);
                }
            }
            catch (Exception) { Interlocked.Exchange(ref streamFault, 1); }
        });
    }

    private static void Finish(LocalRunnerController controller, WorkerStore store, RunRecord record, RunnerRequest request, RunnerRegistry registry)
    {
        if (record.AbortCode is not null)
        { controller.PublishFailure(record, record.AbortCode == "WorkerStartupUnavailable" ? "MissingPrerequisite" : "ResourceLimit", record.AbortCode, "Owned worker exhausted a declared startup/output/store budget."); return; }
        var data = store.Envelope(record, "native-result.json", 1_048_576);
        if (data is null) { controller.PublishFailure(record, "InternalFailure", "WorkerExitedWithoutResult", "Owned worker exited without a complete validated result."); return; }
        try
        {
            var document = data.Value.GetProperty("document");
            if (document.GetProperty("schema").GetString() == "chdl.runner.error.v1")
            {
                var error = RunnerWire.Parse(document, registry);
                string outcome = error.Data.GetProperty("outcome").GetString()!;
                controller.PublishFailure(record, outcome is "ResourceLimit" or "MissingPrerequisite" or "Unsupported" or "InternalFailure" ? outcome : "Incomplete",
                    error.Data.GetProperty("code").GetString()!, "Native preparation was rejected; no verified native session/result was produced."); return;
            }
            var candidate = RunnerTerminalAuthority.ValidateCandidate(document.GetRawText(), data.Value.GetProperty("capturedInputs").GetRawText(), registry,
                new(record.RunId, record.AttemptId, record.OriginAttemptId), record.RequestIdentity);
            JsonElement? execution = data.Value.TryGetProperty("executionEvidence", out var evidence) && evidence.ValueKind != JsonValueKind.Null ? evidence.Clone() : null;
            var nativeCandidate = candidate;
            if (execution is { } actual) RunnerExecutionEvidence.ValidateNative(actual, candidate);
            controller.AcceptStop(record, false);
            if (record.StopCause is not null) candidate = RunnerTerminalAuthority.AcceptStop(candidate, registry, record.StopCause);
            if (execution is { } selected) candidate = RunnerExecutionEvidence.BindPublication(selected, nativeCandidate, candidate);
            if (record.Qualification == RunnerWorkerQualification.InterruptBeforeCommit)
            {
                store.Write(record, "inputs.json", candidate.CapturedInputs!.Data, request.Limits.RunnerBudget("maxCapturedInputBytes"));
                store.Write(record, "result.json", candidate.Document.Data, request.Limits.RunnerBudget("maxResultBytes"));
                Environment.Exit(36); // Labeled failure after complete files, before the sole atomic terminal record.
            }
            store.Publish(record, candidate, request);
        }
        catch (RunnerContractException error)
        { controller.PublishFailure(record, error.Code is "ResourceLimit" or "PayloadLimit" ? "ResourceLimit" : "Incomplete", "WorkerResultIncomplete", "Owned worker output failed complete identity/schema/content validation."); }
    }
}
