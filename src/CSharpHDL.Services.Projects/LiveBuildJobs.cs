using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using CSharpHDL.Protocol;
using CSharpHDL.Traces;

namespace CSharpHDL.Services.Projects;

/// <summary>Operator-owned local adapter registration. Serialized client requests cannot supply paths or commands.</summary>
public sealed class LiveBuildOptions
{
    public required string WorkRoot { get; init; }
    public required string PythonPath { get; init; }
    public required string PythonHash { get; init; }
    public required string GuardianPath { get; init; }
    public required string GuardianHash { get; init; }
    public required string ToolPath { get; init; }
    public required string ToolHash { get; init; }
    public required string ToolProfileId { get; init; }
    public required string ToolVersion { get; init; }
    public string Platform { get; init; } = "osx-arm64";
    public int MaximumRequestReceipts { get; init; } = 4096;
    public long MaximumRetainedBytes { get; init; } = 134217728;
    public IReadOnlyDictionary<string, string> ToolFiles { get; init; } = new Dictionary<string, string>();
    public required IReadOnlyList<LiveBuildTarget> Targets { get; init; }
}

public sealed class LiveBuildTarget
{
    public required string Id { get; init; }
    public required string RtlPath { get; init; }
    public required string RtlHash { get; init; }
    public required string Top { get; init; }
    public bool CancelOnly { get; init; }
}

public sealed partial class ProjectCatalog
{
    private sealed record BuildPlan(string Identity, string CommonIdentity, JsonElement Common, JsonElement Binding, LiveBuildTarget Target);
    private sealed record BuildArtifact(string LogicalPath, string Sha256, long Bytes);
    private sealed class BuildJob
    {
        internal required string Id, AttemptId, RequestIdentity, Key, Root;
        internal required BuildPlan Plan;
        internal string State = "Queued", Verification = "NotEvaluated", Code = "Queued";
        internal bool CancelRequested, ToolStarted, Stopped;
        internal int? ToolPid;
        internal JsonElement? Receipt;
        internal BuildArtifact[] Artifacts = [];
        internal Process? Guardian;
        internal Task Work = Task.CompletedTask;
        internal string Output => Path.Combine(Root, "output");
        internal string Cancel => Path.Combine(Root, "cancel");
    }
    private const string ReferenceRtl = "specs/eda/m13/rtl-qualification/reference.v";
    private const string ReferenceHash = "5ce286cd8d6828030533d3af701d77ea981cf559311ff4328ff2c389433f158a";
    private const string CancelRtl = "specs/services/m26/build/cancel-control.v";
    private const string CancelHash = "86a09cb5e1614934c5348dfe230bc74f52b003b36c7950be318d7e37a1228f4e";
    private const long BuildOutputBytes = 67108864;
    private const long BuildAttemptReserve = BuildOutputBytes + 1048576;
    private const long BuildStoreBytes = 134217728;
    private static readonly string[] BuildWrites = ["input.v", "script.ys", "netlist.json", "stat.json", "stdout.log", "stderr.log", "receipt.json"];
    private static readonly string[] BuildPrivateWrites = ["request.json", "cancel", "guardian-stdout.log", "guardian-stderr.log"];
    private readonly string buildOwner = Guid.NewGuid().ToString("N");
    private readonly Dictionary<string, BuildPlan> buildPlans = new(StringComparer.Ordinal);
    private readonly Dictionary<string, BuildJob> buildJobs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> buildRetiredKeys = new(StringComparer.Ordinal);
    private LiveBuildOptions? buildOptions;
    private string? buildProfileIdentity;

    private static object BuildLimits() => new { wallMilliseconds = 60000, terminateMilliseconds = 2000, memoryBytes = 1073741824L,
        cohortMemoryBytes = 2147483648L, outputBytes = BuildOutputBytes, stdoutBytes = 4194304, stderrBytes = 4194304, processes = 128 };
    private static object BuildPolicyLimits(LiveBuildOptions options) => new { wallMilliseconds = 60000, terminateMilliseconds = 2000, memoryBytes = 1073741824L,
        cohortMemoryBytes = 2147483648L, outputBytes = BuildOutputBytes, stdoutBytes = 4194304, stderrBytes = 4194304, processes = 128,
        retainedStoreBytes = options.MaximumRetainedBytes, maxArtifacts = 16, activeJobs = 1, retainedJobs = 2, idempotencyKeys = options.MaximumRequestReceipts };
    private static bool IsBuildOperation(string operation) => operation is "m26.build.plan" or "m26.build.capacity" or "m26.build.start" or "m26.build.status" or
        "m26.build.cancel" or "m26.build.artifacts" or "m26.build.release";
    private static bool BuildTerminal(string state) => state is "Completed" or "Canceled" or "TimedOut" or "ResourceLimit" or "Failed" or "Stale" or "StopUnconfirmed" or "Released";
    private void InitializeBuildRegistration()
    {
        if (options.Live?.Build is not { } selected) return;
        ArgumentNullException.ThrowIfNull(selected.ToolFiles); ArgumentNullException.ThrowIfNull(selected.Targets);
        Need(Path.IsPathFullyQualified(selected.WorkRoot) && selected.ToolFiles.Count <= 512 && selected.Targets.Count is >= 1 and <= 2,
            "BuildRegistration", "Bounded absolute operator registration required.");
        Need(selected.MaximumRequestReceipts is >= 1 and <= 16384 && selected.MaximumRetainedBytes is >= BuildAttemptReserve and <= BuildStoreBytes,
            "BuildRegistration", "Owner receipt and retained byte limits must fit the registered synthesis envelope.");
        TraceFileBoundary.RejectLinks(Path.GetFullPath(selected.WorkRoot));
        Need(selected.ToolProfileId is { Length: > 0 and <= 192 } && selected.ToolVersion is { Length: > 0 and <= 512 },
            "BuildRegistration", "Named actual tool profile required.");
        Need(selected.Platform is "osx-arm64" or "linux-arm64", "BuildRegistration", "Only explicitly selected macOS/Linux arm64 build profiles are supported.");
        Need(selected.Targets.Select(t => t.Id).Distinct(StringComparer.Ordinal).Count() == selected.Targets.Count && selected.Targets.Any(t => t.Id == "reference"),
            "BuildRegistration", "One reference and at most one named cancel control may be registered.");
        foreach (var target in selected.Targets)
            Need(target.Id == "reference" && target.RtlPath == ReferenceRtl && target.RtlHash == ReferenceHash && target.Top == "chdl_reference" && !target.CancelOnly ||
                target.Id == "cancel-control" && target.RtlPath == CancelRtl && target.RtlHash == CancelHash && target.Top == "chdl_cancel_control" && target.CancelOnly,
                "BuildRegistration", "Only the frozen reference and separately named cancellation RTL are supported.");
        foreach (string path in selected.ToolFiles.Keys.Append(selected.PythonPath).Append(selected.GuardianPath).Append(selected.ToolPath))
            Need(Path.IsPathFullyQualified(path), "BuildRegistration", "Tool locations are absolute operator inputs.");
        buildOptions = selected;
        buildProfileIdentity = CanonicalJson.Hash(JsonSerializer.SerializeToElement(new { selected.ToolProfileId, selected.ToolVersion,
            selected.PythonPath, selected.PythonHash, selected.GuardianPath, selected.GuardianHash, selected.ToolPath, selected.ToolHash,
            toolFiles = selected.ToolFiles.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => new { path = p.Key, sha256 = p.Value }),
            targets = selected.Targets.Select(t => new { t.Id, t.RtlPath, t.RtlHash, t.Top, t.CancelOnly }), limits = BuildLimits() }, Json));
    }
    private void CheckBuildCurrent(LiveBuildTarget target, CancellationToken token)
    {
        CheckLiveCurrent(token); var selected = buildOptions!;
        Need(RuntimeInformation.ProcessArchitecture == Architecture.Arm64 &&
            (selected.Platform == "osx-arm64" && OperatingSystem.IsMacOS() || selected.Platform == "linux-arm64" && OperatingSystem.IsLinux()),
            "UnsupportedBuildHost", "The actual OS/architecture differs from the explicitly registered build profile.", TraceOperationResult.Unsupported);
        Need(ProjectFiles.Hash(selected.PythonPath) == selected.PythonHash && ProjectFiles.Hash(selected.GuardianPath, 1048576) == selected.GuardianHash &&
            ProjectFiles.Hash(selected.ToolPath) == selected.ToolHash, "StaleBuildTool", "Registered Python, guardian or tool changed.", TraceOperationResult.Stale);
        foreach (var pin in selected.ToolFiles)
        { token.ThrowIfCancellationRequested(); Need(ProjectFiles.Hash(pin.Key, 134217728) == pin.Value, "StaleBuildTool", "Registered tool closure changed.", TraceOperationResult.Stale); }
        Need(ProjectFiles.Hash(ProjectFiles.WorkspacePath(options.WorkspaceRoot, target.RtlPath), 16777216) == target.RtlHash,
            "StaleBuildRtl", "Registered RTL export changed.", TraceOperationResult.Stale);
        token.ThrowIfCancellationRequested();
    }
    private object BuildDescription() => new { available = buildOptions != null, profileIdentity = buildProfileIdentity,
        targets = buildOptions?.Targets.Select(t => new { targetId = t.Id, t.Top, t.RtlPath, t.RtlHash, t.CancelOnly }),
        stage = "synthesis", platform = buildOptions?.Platform ?? "osx-arm64", pairMeaning = "Separate accepted reference RTL paired with the live R1 context; not the live R1 IR.",
        executionOccurred = false, toolAvailability = "NotProbedByDiscovery", goalEvaluated = false };
    private BuildPlan CreateBuildPlan(LiveBuildTarget target)
    {
        var selected = buildOptions!;
        var common = JsonSerializer.SerializeToElement(new { schema = "chdl.services.m26.build-manifest.v1",
            liveSource = new { modelId = liveModel!.ModelId, contentHash = liveModel.ContentHash, mapIdentity = nativeMapIdentity,
                sourceCatalogHash = Context.Identity.SourceCatalogHash, configurationHash = snapshot.CurrentConfigurationHash,
                sourceGeneration = Context.Identity.SourceGeneration, runtimeAssemblyHash = liveRuntimeHash },
            buildDesign = new { targetId = target.Id, rtlPath = target.RtlPath, rtlHash = target.RtlHash, top = target.Top,
                cancelOnly = target.CancelOnly, relationship = "separate-reference-paired-with-live-r1" }, exportHash = target.RtlHash,
            target = new { family = "ecp5", part = "LFE5U-45F", scope = "family-synthesis-only" }, stage = "synthesis", options = new { family = "ecp5" },
            constraints = new { }, constraintsHash = CanonicalJson.Hash(JsonSerializer.SerializeToElement(new { })),
            toolProfile = new { profileId = selected.ToolProfileId, version = selected.ToolVersion, platform = selected.Platform, toolHash = selected.ToolHash,
                closureHash = buildProfileIdentity, pythonHash = selected.PythonHash, guardianHash = selected.GuardianHash },
            writeSet = BuildWrites.Concat(["running.json", "running.pending"]).Select(p => "output/" + p).Concat(BuildPrivateWrites).Append("scratch/**").ToArray(), limits = BuildPolicyLimits(selected) }, Json);
        string commonIdentity = CanonicalJson.Hash(common);
        var binding = JsonSerializer.SerializeToElement(new { schema = "chdl.services.m26.build-plan-binding.v1", ownerId = buildOwner,
            contextId = liveContextId, commonManifestIdentity = commonIdentity }, Json);
        return new(CanonicalJson.Hash(binding), commonIdentity, common, binding, target);
    }
    private object BuildJobData(BuildJob job) => new { schema = "chdl.services.m26.build-job.v1", jobId = job.Id, attemptId = job.AttemptId,
        requestIdentity = job.RequestIdentity, planIdentity = job.Plan.Identity, manifestIdentity = job.Plan.CommonIdentity, idempotencyKey = job.Key,
        state = job.State, verification = job.Verification, code = job.Code, cancelRequested = job.CancelRequested, toolStarted = job.ToolStarted,
        toolPid = job.ToolPid, stopped = job.Stopped, receipt = job.Receipt, artifacts = job.Artifacts, goalEvaluated = false };
    private object BuildOperation(string operation, JsonElement parameters, CancellationToken token)
    {
        Need(buildOptions != null, "BuildUnavailable", "No actual tool adapter is registered.", TraceOperationResult.Unavailable);
        lock (jobsGate)
        {
            if (operation == "m26.build.capacity")
            {
                Closed(parameters);
                var retained = buildJobs.Values.Where(j => BuildTerminal(j.State) && j.Stopped).ToArray();
                return new { schema = "chdl.services.m26.build-capacity.v1", ownerId = buildOwner,
                    retainedJobs = retained.Length, activeJobs = buildJobs.Count - retained.Length,
                    requestReceipts = buildJobs.Count + buildRetiredKeys.Count, retiredReceipts = buildRetiredKeys.Count,
                    retainedBytes = retained.Sum(OwnedBuildBytes), reservedBytes = (buildJobs.Count - retained.Length) * BuildAttemptReserve,
                    maximumRequestReceipts = buildOptions!.MaximumRequestReceipts, maximumRetainedBytes = buildOptions.MaximumRetainedBytes };
            }
            if (operation == "m26.build.plan")
            {
                Closed(parameters, "targetId", "stage", "options", "constraints");
                string id = LiveText(parameters, "targetId"); var target = buildOptions!.Targets.SingleOrDefault(t => t.Id == id);
                Need(target != null, "UnknownBuildTarget", "Target is outside the frozen registration.", TraceOperationResult.Unsupported);
                Need(LiveText(parameters, "stage") == "synthesis", "UnsupportedBuildStage", "Only synthesis is registered.", TraceOperationResult.Unsupported);
                var arguments = parameters.GetProperty("options"); Closed(arguments, "family");
                Need(LiveText(arguments, "family") == "ecp5", "UnsupportedBuildOptions", "Only the frozen ECP5 option is supported.", TraceOperationResult.Unsupported);
                Closed(parameters.GetProperty("constraints")); CheckBuildCurrent(target!, token);
                var plan = CreateBuildPlan(target!); Need(buildPlans.Count < 4 || buildPlans.ContainsKey(plan.Identity), "BuildPlanLimit", "Retained passive plan count exhausted.", TraceOperationResult.ResourceLimit);
                buildPlans[plan.Identity] = plan;
                return new { schema = "chdl.services.m26.build-plan.v1", planIdentity = plan.Identity, commonManifestIdentity = plan.CommonIdentity, commonManifest = plan.Common, binding = plan.Binding };
            }
            if (operation == "m26.build.start")
            {
                Closed(parameters, "planIdentity", "idempotencyKey"); string identity = LiveText(parameters, "planIdentity"), key = LiveText(parameters, "idempotencyKey");
                Need(buildPlans.TryGetValue(identity, out var plan), "ForeignBuildPlan", "Plan is not retained by this owner/context.", TraceOperationResult.ForeignContext);
                CheckBuildCurrent(plan!.Target, token);
                var previous = buildJobs.Values.SingleOrDefault(j => j.Key == key);
                if (previous != null) { Need(previous.Plan.Identity == identity, "BuildIdempotencyConflict", "The same idempotency key names different content.", TraceOperationResult.InvalidRequest); return new { job = BuildJobData(previous), reused = true }; }
                if (buildRetiredKeys.TryGetValue(key, out string? retired))
                {
                    Need(retired == identity, "BuildIdempotencyConflict", "A retired key names different content.");
                    throw ServiceWire.Error("BuildIdempotencyRetired", "Explicit release retired this owner-scoped idempotency key.", TraceOperationResult.ForeignContext);
                }
                Need(buildRetiredKeys.Count + buildJobs.Count < buildOptions!.MaximumRequestReceipts, "BuildIdempotencyLimit",
                    "The registered owner lifetime receipt quota is full.", TraceOperationResult.ResourceLimit);
                Need(buildJobs.Count < 2 && buildJobs.Values.All(j => BuildTerminal(j.State) && j.Stopped), "BuildJobLimit", "One active/two retained jobs; release old terminal jobs.", TraceOperationResult.ResourceLimit);
                long retained = buildJobs.Values.Sum(OwnedBuildBytes);
                Need(retained <= buildOptions.MaximumRetainedBytes - BuildAttemptReserve, "BuildStoreLimit",
                    "The measured retained outputs and a complete attempt reserve must fit before admission.", TraceOperationResult.ResourceLimit);
                string jobId = Guid.NewGuid().ToString("N"), attempt = Guid.NewGuid().ToString("N");
                string request = CanonicalJson.Hash(JsonSerializer.SerializeToElement(new { schema = "chdl.services.m26.build-request.v1", ownerId = buildOwner,
                    contextId = liveContextId, jobId, attemptId = attempt, planIdentity = identity, commonManifestIdentity = plan.CommonIdentity, idempotencyKey = key }, Json));
                string root = Path.Combine(Path.GetFullPath(buildOptions!.WorkRoot), buildOwner, jobId); TraceFileBoundary.RejectLinks(root);
                Need(!Directory.Exists(root) && !File.Exists(root), "BuildOutputCollision", "Fresh owned output required.", TraceOperationResult.ForeignContext);
                var job = new BuildJob { Id = jobId, AttemptId = attempt, RequestIdentity = request, Key = key, Root = root, Plan = plan };
                buildJobs.Add(jobId, job); job.Work = Task.Run(() => RunBuild(job));
                return new { job = BuildJobData(job), reused = false };
            }
            if (operation == "m26.build.artifacts") Closed(parameters, "jobId", "artifactId", "offset", "limit"); else Closed(parameters, "jobId");
            string ownedId = LiveText(parameters, "jobId"); Need(buildJobs.TryGetValue(ownedId, out var owned), "ForeignBuildJob", "Job is not retained by this owner.", TraceOperationResult.ForeignContext);
            var current = owned!; RefreshBuildMarker(current);
            if (!BuildTerminal(current.State) && operation != "m26.build.cancel")
            {
                try { CheckBuildCurrent(current.Plan.Target, token); }
                catch (Exception error) when (Known(error)) { current.State = "Stale"; current.Code = Map(error).Code; CancelBuild(current); }
            }
            if (operation == "m26.build.cancel" && !BuildTerminal(current.State)) { current.CancelRequested = true; current.State = "Canceling"; current.Code = "CallerCancel"; CancelBuild(current); }
            if (operation == "m26.build.artifacts") return ReadBuildArtifact(current, parameters);
            if (operation == "m26.build.release")
            {
                Need(BuildTerminal(current.State) && current.Stopped, "BuildJobActive", "Wait for confirmed terminal drain before release.", TraceOperationResult.ResourceLimit);
                DeleteBuildRoot(current); current.Receipt = null; current.Artifacts = []; current.State = "Released";
                buildRetiredKeys.Add(current.Key, current.Plan.Identity); buildJobs.Remove(current.Id);
            }
            return new { job = BuildJobData(current) };
        }
    }
    private void CancelBuild(BuildJob job)
    {
        job.CancelRequested = true;
        if (Directory.Exists(job.Root)) { TraceFileBoundary.RejectLinks(job.Cancel); using var file = new FileStream(job.Cancel, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read); file.Flush(true); }
    }
    private void RefreshBuildMarker(BuildJob job)
    {
        string marker = Path.Combine(job.Output, "running.json"); if (!File.Exists(marker) || job.ToolStarted) return;
        var row = CanonicalJson.Parse(ProjectFiles.Read(marker, 65536), 65536);
        Need(row.GetProperty("schema").GetString() == "chdl.services.m26.build-running.v1" && row.GetProperty("ownerId").GetString() == buildOwner &&
            row.GetProperty("jobId").GetString() == job.Id && row.GetProperty("attemptId").GetString() == job.AttemptId &&
            row.GetProperty("requestIdentity").GetString() == job.RequestIdentity && row.GetProperty("manifestIdentity").GetString() == job.Plan.CommonIdentity,
            "BuildMarkerIdentity", "Owned actual-process marker differs.", TraceOperationResult.IntegrityMismatch);
        int pid = row.GetProperty("toolPid").GetInt32(); Need(pid > 0, "BuildMarkerPid", "Actual tool process identity required.", TraceOperationResult.IntegrityMismatch);
        job.ToolStarted = true; job.ToolPid = pid; if (job.State == "Queued") { job.State = "Running"; job.Code = "Running"; }
    }
    private async Task RunBuild(BuildJob job)
    {
        Process? process = null;
        try
        {
            lock (jobsGate)
            {
                if (disposed || job.CancelRequested) { job.State = "Canceled"; job.Code = "CallerCancel"; job.Stopped = true; return; }
            }
            CheckBuildCurrent(job.Plan.Target, CancellationToken.None);
            Directory.CreateDirectory(job.Root);
            if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux()) File.SetUnixFileMode(job.Root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var selected = buildOptions!; var target = job.Plan.Target;
            var request = new { schema = "chdl.services.m26.build-guardian.v1", ownerId = buildOwner, jobId = job.Id, attemptId = job.AttemptId,
                requestIdentity = job.RequestIdentity, manifestIdentity = job.Plan.CommonIdentity,
                input = new { path = ProjectFiles.WorkspacePath(options.WorkspaceRoot, target.RtlPath), sha256 = target.RtlHash, top = target.Top, cancelOnly = target.CancelOnly },
                tool = new { executable = selected.ToolPath, sha256 = selected.ToolHash, files = selected.ToolFiles.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => new { path = p.Key, sha256 = p.Value }) },
                outputRoot = job.Output, cancelPath = job.Cancel, limits = BuildLimits() };
            string requestFile = Path.Combine(job.Root, "request.json"); File.WriteAllText(requestFile, CanonicalJson.Canonical(JsonSerializer.SerializeToElement(request, Json)), ProjectFiles.Utf8);
            var start = new ProcessStartInfo(selected.PythonPath) { UseShellExecute = false, WorkingDirectory = job.Root,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            start.ArgumentList.Add(selected.GuardianPath); start.ArgumentList.Add("--request"); start.ArgumentList.Add(requestFile);
            var candidate = new Process { StartInfo = start };
            lock (jobsGate)
            {
                if (job.CancelRequested || disposed) { candidate.Dispose(); job.State = "Canceled"; job.Code = "CallerCancel"; job.Stopped = true; return; }
                try { Need(candidate.Start(), "BuildGuardianStart", "Owned guardian did not start.", TraceOperationResult.Unavailable); }
                catch { candidate.Dispose(); throw; }
                process = candidate; job.Guardian = process;
            }
            Task output = DrainBuildOutput(process.StandardOutput.BaseStream, Path.Combine(job.Root, "guardian-stdout.log"), job);
            Task error = DrainBuildOutput(process.StandardError.BaseStream, Path.Combine(job.Root, "guardian-stderr.log"), job);
            using var deadline = new CancellationTokenSource(65000);
            try { await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                lock (jobsGate) { CancelBuild(job); process.StandardInput.Close(); }
                using var drain = new CancellationTokenSource(2500); await process.WaitForExitAsync(drain.Token).ConfigureAwait(false);
            }
            await Task.WhenAll(output, error).ConfigureAwait(false);
            lock (jobsGate)
            {
                RefreshBuildMarker(job); AcceptBuildReceipt(job, process.ExitCode);
                try { CheckBuildCurrent(job.Plan.Target, CancellationToken.None); }
                catch (Exception stale) when (Known(stale)) { job.State = "Stale"; job.Verification = "NotEvaluated"; job.Code = Map(stale).Code; }
            }
        }
        catch (Exception failure)
        {
            lock (jobsGate)
            {
                if (process != null && !process.HasExited) { CancelBuild(job); try { process.StandardInput.Close(); } catch { } }
                job.Code = failure is ServiceContractException contract ? contract.Code : "BuildAdapterFailure";
                if (job.State != "Stale") job.State = process != null && !job.Stopped ? "StopUnconfirmed" : "Failed";
                job.Verification = "NotEvaluated"; job.Stopped |= process == null;
            }
        }
        finally
        {
            bool exited = process == null || process.HasExited;
            if (process != null && exited) { process.StandardInput.Close(); process.Dispose(); }
            lock (jobsGate) { if (exited) job.Guardian = null; }
        }
    }
    private async Task DrainBuildOutput(Stream input, string destination, BuildJob job)
    {
        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        byte[] buffer = new byte[4096]; int total = 0, count;
        while ((count = await input.ReadAsync(buffer).ConfigureAwait(false)) != 0)
        {
            total += count; if (total > 65536) { lock (jobsGate) CancelBuild(job); throw ServiceWire.Error("BuildGuardianOutputLimit", "Guardian diagnostics exceeded64KiB.", TraceOperationResult.ResourceLimit); }
            await output.WriteAsync(buffer.AsMemory(0, count)).ConfigureAwait(false);
        }
    }
    private void AcceptBuildReceipt(BuildJob job, int guardianExit)
    {
        string receiptFile = Path.Combine(job.Output, "receipt.json"); var receipt = CanonicalJson.Parse(ProjectFiles.Read(receiptFile, 65536), 65536);
        Closed(receipt, "schema", "ownerId", "jobId", "attemptId", "requestIdentity", "manifestIdentity", "state", "code", "toolStarted", "toolPid", "guardianPid", "processGroupId", "toolStart", "exitCode", "stopped", "seconds", "stopMilliseconds", "maxRssBytes", "maxCohortRssBytes", "maxProcesses", "arguments", "inputHash", "toolHash", "executableHash", "cancelRequested", "ownerLost", "artifacts", "processReceiptIntegrity");
        Need(receipt.GetProperty("schema").GetString() == "chdl.services.m26.build-receipt.v1" && receipt.GetProperty("ownerId").GetString() == buildOwner &&
            receipt.GetProperty("jobId").GetString() == job.Id && receipt.GetProperty("attemptId").GetString() == job.AttemptId && receipt.GetProperty("requestIdentity").GetString() == job.RequestIdentity &&
            receipt.GetProperty("manifestIdentity").GetString() == job.Plan.CommonIdentity && receipt.GetProperty("processReceiptIntegrity").GetString() == CanonicalJson.Hash(receipt, "processReceiptIntegrity") &&
            receipt.GetProperty("inputHash").GetString() == job.Plan.Target.RtlHash && receipt.GetProperty("toolHash").GetString() == buildOptions!.ToolHash,
            "BuildReceiptIdentity", "Actual process receipt differs from its accepted owner/attempt/manifest/inputs.", TraceOperationResult.IntegrityMismatch);
        bool nativeMatches = buildOptions!.Platform == "linux-arm64"
            ? receipt.GetProperty("executableHash").GetString() == buildOptions.ToolHash
            : buildOptions.ToolFiles.Any(p => p.Key != buildOptions.ToolPath && Path.GetFileName(p.Key) == "yosys" && p.Value == receipt.GetProperty("executableHash").GetString());
        Need(!receipt.GetProperty("toolStarted").GetBoolean() || nativeMatches,
            "BuildExecutableHash", "The actual native executable must match the registered Yosys image.", TraceOperationResult.IntegrityMismatch);
        Need(guardianExit == 0 && receipt.GetProperty("stopped").GetBoolean(), "BuildStopUnconfirmed", "Actual guardian and owned process drain must be confirmed.", TraceOperationResult.Incomplete);
        job.Stopped = true;
        var artifacts = new List<BuildArtifact>();
        foreach (var row in receipt.GetProperty("artifacts").EnumerateArray())
        {
            Closed(row, "logicalPath", "sha256", "bytes"); string name = row.GetProperty("logicalPath").GetString()!;
            Need(BuildWrites.Contains(name, StringComparer.Ordinal) && name != "receipt.json" && artifacts.All(a => a.LogicalPath != name), "BuildWriteSet", "Unexpected/duplicate actual output.", TraceOperationResult.IntegrityMismatch);
            string file = Path.Combine(job.Output, name); long bytes = row.GetProperty("bytes").GetInt64();
            Need(bytes >= 0 && bytes <= 67108864 && new FileInfo(file).Length == bytes && ProjectFiles.Hash(file) == row.GetProperty("sha256").GetString(),
                "BuildArtifactHash", "Actual retained output differs from its process receipt.", TraceOperationResult.IntegrityMismatch);
            artifacts.Add(new(name, row.GetProperty("sha256").GetString()!, bytes));
        }
        Need(artifacts.Count <= 16 && artifacts.Sum(a => a.Bytes) <= 67108864, "BuildStorageLimit", "Owned output budget exceeded.", TraceOperationResult.ResourceLimit);
        artifacts.Add(new("receipt.json", ProjectFiles.Hash(receiptFile, 65536), new FileInfo(receiptFile).Length));
        Need(artifacts.Sum(a => a.Bytes) <= 67108864, "BuildStorageLimit", "Complete retained artifacts include the receipt within64MiB.", TraceOperationResult.ResourceLimit);
        job.Artifacts = artifacts.ToArray(); job.Receipt = receipt.Clone(); job.Stopped = true;
        job.ToolStarted = receipt.GetProperty("toolStarted").GetBoolean(); job.ToolPid = receipt.GetProperty("toolPid").ValueKind == JsonValueKind.Null ? null : receipt.GetProperty("toolPid").GetInt32();
        string state = receipt.GetProperty("state").GetString()!; Need(state is "Completed" or "Canceled" or "TimedOut" or "ResourceLimit" or "Failed" or "StopUnconfirmed", "BuildReceiptState", "Unknown process disposition.", TraceOperationResult.IntegrityMismatch);
        bool stale = job.State == "Stale"; job.State = stale ? "Stale" : state; job.Code = receipt.GetProperty("code").GetString()!;
        if (!stale && state == "Completed" && !job.Plan.Target.CancelOnly)
        {
            Need(job.ToolStarted && receipt.GetProperty("exitCode").GetInt32() == 0 && job.Code == "ScopedSynthesisPassed", "BuildProcessCompletion", "Actual successful reference synthesis required.", TraceOperationResult.Incomplete);
            Need(new[] { "input.v", "script.ys", "netlist.json", "stat.json", "stdout.log", "stderr.log" }.All(name => artifacts.Any(a => a.LogicalPath == name)), "BuildOutputsMissing", "Complete synthesis outputs/logs required.", TraceOperationResult.Incomplete);
            var netlist = CanonicalJson.Parse(ProjectFiles.Read(Path.Combine(job.Output, "netlist.json"), 67108864), 67108864);
            var module = netlist.GetProperty("modules").GetProperty(job.Plan.Target.Top);
            Need(module.GetProperty("cells").EnumerateObject().Any() && new[] { "clk", "led", "uart_tx" }.All(p => module.GetProperty("ports").TryGetProperty(p, out _)), "BuildNetlist", "Actual nonempty selected reference module/ports required.", TraceOperationResult.Incomplete);
            var stat = CanonicalJson.Parse(ProjectFiles.Read(Path.Combine(job.Output, "stat.json"), 1048576), 1048576);
            Need(stat.GetProperty("modules").EnumerateObject().Any(p => p.Name.TrimStart('\\') == job.Plan.Target.Top && p.Value.GetProperty("num_cells").GetInt32() > 0), "BuildStatistics", "Actual selected synthesis statistics required.", TraceOperationResult.Incomplete);
            Need(ProjectFiles.Text(Path.Combine(job.Output, "stdout.log"), 4194304).Contains("Found and reported 0 problems.", StringComparison.Ordinal), "BuildCheck", "Actual structural check must report zero problems.", TraceOperationResult.Incomplete);
            job.Verification = "VerifiedSynthesis";
        }
    }
    private object ReadBuildArtifact(BuildJob job, JsonElement parameters)
    {
        Need(BuildTerminal(job.State) && job.Stopped, "BuildArtifactActive", "Only confirmed retained terminal outputs can be read.", TraceOperationResult.Incomplete);
        var artifact = parameters.GetProperty("artifactId"); var offset = parameters.GetProperty("offset"); var limit = parameters.GetProperty("limit");
        Need(offset.ValueKind == JsonValueKind.Number && offset.TryGetInt32(out int start) && start >= 0 && limit.ValueKind == JsonValueKind.Number && limit.TryGetInt32(out int count), "BuildArtifactRange", "Exact bounded integer artifact range required.");
        if (artifact.ValueKind == JsonValueKind.Null) { Need(offset.GetInt32() == 0 && limit.GetInt32() == 0, "BuildArtifactRange", "Inventory uses0/0."); return new { jobId = job.Id, artifacts = job.Artifacts, receipt = job.Receipt }; }
        string name = LiveText(parameters, "artifactId"); var selected = job.Artifacts.SingleOrDefault(a => a.LogicalPath == name);
        Need(selected != null && limit.GetInt32() is >= 1 and <= 65536 && offset.GetInt32() <= selected.Bytes, "BuildArtifactRange", "Owned artifact and bounded valid range required.");
        string path = Path.Combine(job.Output, name); byte[] snapshotBytes = ProjectFiles.Read(path, 67108864);
        Need(snapshotBytes.LongLength == selected!.Bytes && ProjectFiles.HashBytes(snapshotBytes) == selected.Sha256,
            "BuildArtifactHash", "Retained artifact snapshot changed.", TraceOperationResult.IntegrityMismatch);
        int wanted = (int)Math.Min(limit.GetInt32(), selected.Bytes - offset.GetInt32());
        int next = offset.GetInt32() + wanted; bool more = next < selected.Bytes;
        return new { jobId = job.Id, artifactId = name, offset = offset.GetInt32(), totalBytes = selected.Bytes, contentHash = selected.Sha256,
            encoding = "base64", content = Convert.ToBase64String(snapshotBytes.AsSpan(offset.GetInt32(), wanted)), hasMore = more, nextOffset = more ? (int?)next : null };
    }
    private static long OwnedBuildBytes(BuildJob job)
    {
        if (!Directory.Exists(job.Root)) return 0;
        TraceFileBoundary.RejectLinks(job.Root); long total = 0; int count = 0;
        foreach (string file in Directory.EnumerateFiles(job.Root).Concat(Directory.Exists(job.Output) ? Directory.EnumerateFiles(job.Output) : []).Concat(BuildScratch(job).Files))
        {
            TraceFileBoundary.RejectLinks(file); Need(++count <= 160, "BuildStoreLimit", "Unexpected retained owned file count.", TraceOperationResult.ResourceLimit);
            total = checked(total + new FileInfo(file).Length); Need(total <= BuildStoreBytes, "BuildStoreLimit", "Retained owned bytes exceed the store budget.", TraceOperationResult.ResourceLimit);
        }
        return total;
    }
    private static (string[] Files, string[] Directories) BuildScratch(BuildJob job)
    {
        string root = Path.Combine(job.Root, "scratch");
        TraceFileBoundary.RejectLinks(root);
        if (!Directory.Exists(root)) { Need(!File.Exists(root), "BuildScratchShape", "Owned scratch must be an ordinary directory.", TraceOperationResult.IntegrityMismatch); return ([], []); }
        var files = new List<string>(); var directories = new List<string>(); var pending = new Stack<(string Path, int Depth)>();
        pending.Push((root, 0)); long bytes = 0;
        while (pending.Count != 0)
        {
            var next = pending.Pop(); TraceFileBoundary.RejectLinks(next.Path);
            Need(next.Depth <= 8 && directories.Count < 129, "BuildScratchLimit", "Owned scratch exceeds depth/directory bounds.", TraceOperationResult.ResourceLimit);
            directories.Add(next.Path);
            foreach (string entry in Directory.EnumerateFileSystemEntries(next.Path))
            {
                TraceFileBoundary.RejectLinks(entry);
                if (Directory.Exists(entry)) { Need(pending.Count < 128, "BuildScratchLimit", "Owned scratch directory count exceeded.", TraceOperationResult.ResourceLimit); pending.Push((entry, next.Depth + 1)); }
                else
                {
                    Need(File.Exists(entry) && files.Count < 128, "BuildScratchLimit", "Owned scratch file count/type exceeded.", TraceOperationResult.ResourceLimit);
                    bytes = checked(bytes + new FileInfo(entry).Length); Need(bytes <= 67108864, "BuildScratchLimit", "Owned scratch payload exceeds64MiB.", TraceOperationResult.ResourceLimit); files.Add(entry);
                }
            }
        }
        return (files.ToArray(), directories.OrderByDescending(p => p.Length).ToArray());
    }
    private void DeleteBuildRoot(BuildJob job)
    {
        if (!Directory.Exists(job.Root)) return; TraceFileBoundary.RejectLinks(job.Root);
        if (Directory.Exists(job.Output))
        {
            TraceFileBoundary.RejectLinks(job.Output);
            foreach (string file in Directory.EnumerateFiles(job.Output))
            { TraceFileBoundary.RejectLinks(file); Need(BuildWrites.Concat(["running.json", "running.pending"]).Contains(Path.GetFileName(file), StringComparer.Ordinal), "BuildCleanupUnknown", "Unknown owned output is preserved.", TraceOperationResult.Incomplete); }
            Need(!Directory.EnumerateDirectories(job.Output).Any(), "BuildCleanupUnknown", "Unknown nested output is preserved.", TraceOperationResult.Incomplete);
        }
        foreach (string file in Directory.EnumerateFiles(job.Root))
        { TraceFileBoundary.RejectLinks(file); Need(BuildPrivateWrites.Contains(Path.GetFileName(file), StringComparer.Ordinal), "BuildCleanupUnknown", "Unknown owned metadata is preserved.", TraceOperationResult.Incomplete); }
        string scratchRoot = Path.Combine(job.Root, "scratch"); var scratch = BuildScratch(job);
        Need(Directory.EnumerateDirectories(job.Root).All(d => d == job.Output || d == scratchRoot), "BuildCleanupUnknown", "Unknown owned directory is preserved.", TraceOperationResult.Incomplete);
        if (Directory.Exists(job.Output)) { foreach (string file in Directory.EnumerateFiles(job.Output)) File.Delete(file); Directory.Delete(job.Output); }
        foreach (string file in scratch.Files) File.Delete(file); foreach (string directory in scratch.Directories) Directory.Delete(directory);
        foreach (string file in Directory.EnumerateFiles(job.Root)) File.Delete(file); Directory.Delete(job.Root);
    }
    private void DisposeBuildJobs()
    {
        BuildJob[] retained; lock (jobsGate) { retained = buildJobs.Values.ToArray(); foreach (var job in retained) if (!job.Stopped) CancelBuild(job); }
        foreach (var job in retained)
        {
            try { if (!job.Work.Wait(2500)) { lock (jobsGate) { try { job.Guardian?.StandardInput.Close(); } catch { } } job.Work.Wait(2500); } }
            catch { }
            lock (jobsGate) { if (!job.Stopped) { try { job.Guardian?.StandardInput.Close(); } catch { } } }
        }
    }
}
