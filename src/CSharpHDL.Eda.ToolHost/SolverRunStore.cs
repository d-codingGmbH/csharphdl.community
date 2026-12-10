using System.Diagnostics;
using System.Text.Json;
using CSharpHDL.Eda;
using CSharpHDL.Protocol;
using CSharpHDL.Traces;
using CSharpHDL.Traces.Mixed;
using static CSharpHDL.Eda.ToolHost.SolverCouplingContract;

namespace CSharpHDL.Eda.ToolHost;

internal sealed record SolverRunStatus(string Schema, Guid Owner, string PlanSha256, string Lifecycle, string Domain,
    string Convergence, string Verification, string Code, JsonElement Plan, JsonElement Diagnostics, SolverRunPublication? Publication);

internal sealed class SolverRunStore
{
    private const string StatusSchema = "chdl.ams.solver-run.status.v1";
    private const UnixFileMode PrivateDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private readonly string root;
    private readonly SolverRegistration registration;
    private readonly string planHash;
    private string StatusFile => FileAt("status.json");
    private string LeaseFile => FileAt(".lease");
    private string CancelFile => FileAt("cancel.json");

    internal SolverRunStore(string root, SolverRegistration registration, string planHash)
    {
        if (!SolverWorkerBindings.IsSha256(planHash)) throw EdaJobFiles.Error("SolverPlanIdentity");
        this.root = Path.GetFullPath(root);
        this.registration = registration;
        this.planHash = planHash;
        EdaJobFiles.RejectLinks(this.root);
        if (!OperatingSystem.IsMacOS() || !Directory.Exists(this.root) ||
            (File.GetUnixFileMode(this.root) & ~PrivateDirectory) != 0)
            throw EdaJobFiles.Error("SolverRunStore");
    }

    internal SolverRunStatus Status()
    {
        using var gate = Gate(create: false);
        return ReadStatus();
    }

    internal SolverRunStatus Cancel()
    {
        using var gate = Gate(create: false);
        var status = ReadStatus();
        if (status.Lifecycle != "Running") return status;
        if (!CancellationRequested())
            EdaJobFiles.Atomic(CancelFile, EdaJobFiles.Wrap(new CancelRecord(registration.Owner, planHash)));
        return status with { Code = "CancellationRequested" };
    }

    internal async Task<SolverRunStatus> StartAsync(SolverRunPlan plan, CancellationToken token)
    {
        if (plan.PlanSha256 != planHash) throw EdaJobFiles.Error("SolverPlanStale");
        token.ThrowIfCancellationRequested();
        FileStream lease;
        var accepted = new SolverRunStatus(StatusSchema, registration.Owner, planHash, "Running", "Valid",
            "Pending", "NotVerified", "Accepted", plan.Receipt, Encode(Array.Empty<object>()), null);
        using (Gate(create: true))
        {
            if (File.Exists(StatusFile)) return ReadStatus();
            if (Directory.EnumerateFileSystemEntries(root).Any(path => path != FileAt(".gate")))
                throw EdaJobFiles.Error("SolverForeignRunStore");
            lease = new FileStream(LeaseFile, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            try { WriteStatus(accepted); }
            catch { lease.Dispose(); throw; }
        }

        using (lease)
        using (var stop = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            SolverCouplingResult result;
            var engine = new SolverCoupling(new(FileAt("workers"), registration.Owner, registration.Roots, plan.Indexed));
            var running = plan.Indexed ? engine.RunIndexedAsync(plan.Circuit, RunKey, root, stop.Token) :
                engine.RunAsync(plan.Circuit, RunKey, stop.Token);
            try
            {
                while (!running.IsCompleted)
                {
                    await Task.WhenAny(running, Task.Delay(25));
                    if (CancellationRequested()) stop.Cancel();
                }
            }
            finally
            {
                if (!running.IsCompleted) stop.Cancel();
                result = await running;
            }
            var status = accepted with
            {
                Lifecycle = result.Lifecycle, Domain = result.Domain, Convergence = result.Convergence, Code = result.Code,
                Diagnostics = plan.Indexed ? Encode(result.Iterations.Select(row => new
                {
                    row.Number, row.ElectricalSha256, row.DigitalSha256, row.Crossings, row.Workers,
                    rowCount = row.ElectricalRowCount, eventCount = row.Digital.Count, row.Indexed
                })) : Encode(result.Iterations.Select(row => new
                {
                    row.Number, row.ElectricalSha256, row.DigitalSha256, row.Crossings, row.Workers,
                    rowCount = row.ElectricalRowCount, eventCount = row.Digital.Count
                }))
            };
            using (Gate(create: false))
            {
                if (stop.IsCancellationRequested || CancellationRequested())
                    status = status with { Lifecycle = "Cancelled", Code = "Cancelled" };
                else if (result.Lifecycle == "Completed")
                    status = Complete(status, plan, result, stop.Token);
                WriteStatus(status);
            }
            return status;
        }
    }

    internal JsonElement Query(string requestFile, CancellationToken token)
    {
        var status = Status();
        if (status is not { Lifecycle: "Completed", Domain: "Valid", Convergence: "Converged", Verification: "Verified", Publication: {} publication })
            throw EdaJobFiles.Error("SolverIncompleteRun");
        byte[] raw = EdaJobFiles.Read(FileAt("trace-provenance.json"), MaximumProvenanceBytes);
        if (EdaJobFiles.Hash(raw) != publication.ProvenanceSha256)
            throw EdaJobFiles.Error("SolverProvenanceChanged");
        var provenance = CanonicalJson.Parse(raw, MaximumProvenanceBytes);
        if (publication.Artifact.Schema == SolverIndexedTrace.PublicationSchema)
            return SolverIndexedTrace.Query(root, planHash, publication, provenance, requestFile, token);
        foreach (var original in provenance.GetProperty("observations").EnumerateArray())
        {
            byte[] capture = EdaJobFiles.Read(FileAt(original.GetProperty("path").GetString()!), 1_048_576);
            if (EdaJobFiles.Hash(capture) != original.GetProperty("sha256").GetString())
                throw EdaJobFiles.Error("SolverCaptureChanged");
        }
        byte[] request = EdaJobFiles.Read(requestFile, MixedTraceWire.MaximumRequestBytes);
        var query = CanonicalJson.Parse(request, MixedTraceWire.MaximumRequestBytes);
        if (!query.TryGetProperty("artifactId", out var artifact) || artifact.ValueKind != JsonValueKind.String ||
            artifact.GetString() != publication.Artifact.ArtifactId)
            throw EdaJobFiles.Error("SolverTraceStale");
        var result = new MixedTraceQuery(new(FileAt("trace"), () => publication.Artifact.Origin)).Invoke(request, token);
        return Encode(new { schema = "chdl.ams.solver-run.trace-result.v1", planSha256 = planHash,
            publication.ProvenanceSha256, provenance, result });
    }

    private SolverRunStatus Complete(SolverRunStatus status, SolverRunPlan plan, SolverCouplingResult result, CancellationToken token)
    {
        if (result.RequestSha256 != plan.CircuitSha256 || result.Convergence != "Converged" || result.Iterations.Count == 0)
            return status with { Lifecycle = "Incomplete", Code = "SolverResultBinding" };
        var capture = result.Iterations[^1];
        if (!SolverRunTrace.MeetsGoal(plan, capture))
            return status with { Verification = "Failed", Code = "SolverGoalFailed" };
        try
        {
            var publication = plan.Indexed ? SolverIndexedTrace.Publish(root, plan, capture, token) :
                SolverRunTrace.Publish(root, plan, capture, token);
            return status with { Verification = "Verified", Code = "SolverGoalVerified", Publication = publication };
        }
        catch (OperationCanceledException) { return status with { Lifecycle = "Cancelled", Code = "Cancelled" }; }
        catch (TraceContractException e) { return status with { Lifecycle = "Incomplete", Code = e.Code }; }
        catch (EdaJobException e) { return status with { Lifecycle = "Incomplete", Code = e.Code }; }
        catch (IOException) { return status with { Lifecycle = "Incomplete", Code = "SolverTraceStore" }; }
    }

    private SolverRunStatus ReadStatus()
    {
        EdaJobFiles.RejectLinks(StatusFile);
        if (!File.Exists(StatusFile)) throw EdaJobFiles.Error("UnknownRun");
        var status = EdaJobFiles.ReadWrapped<SolverRunStatus>(StatusFile);
        if (status.Schema != StatusSchema || status.Owner != registration.Owner) throw EdaJobFiles.Error("SolverForeignRunStore");
        if (status.PlanSha256 != planHash || status.Plan.GetProperty("planSha256").GetString() != planHash ||
            CanonicalJson.Hash(status.Plan, "planSha256") != planHash)
            throw EdaJobFiles.Error("SolverPlanStale");
        if (status.Lifecycle != "Running") return status;
        EdaJobFiles.Regular(LeaseFile);
        try
        {
            using var abandoned = new FileStream(LeaseFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return status with { Lifecycle = "Interrupted", Convergence = "Unknown", Code = "OwnerLostNoReplay" };
        }
        catch (IOException)
        {
            return CancellationRequested() ? status with { Code = "CancellationRequested" } : status;
        }
    }

    private sealed record CancelRecord(Guid Owner, string PlanSha256);

    private bool CancellationRequested()
    {
        EdaJobFiles.RejectLinks(CancelFile);
        if (!File.Exists(CancelFile)) return false;
        if (EdaJobFiles.ReadWrapped<CancelRecord>(CancelFile) != new CancelRecord(registration.Owner, planHash))
            throw EdaJobFiles.Error("SolverCancelBinding");
        return true;
    }

    private void WriteStatus(SolverRunStatus status) => EdaJobFiles.Atomic(StatusFile, EdaJobFiles.Wrap(status));
    private string FileAt(string relative) => Path.Combine(root, relative);

    private FileStream Gate(bool create)
    {
        string path = FileAt(".gate");
        EdaJobFiles.RejectLinks(path);
        if (!create && !File.Exists(path)) throw EdaJobFiles.Error("UnknownRun");
        if (create && !File.Exists(path) && Directory.EnumerateFileSystemEntries(root).Any(entry => entry != path) &&
            !File.Exists(path))
            throw EdaJobFiles.Error("SolverForeignRunStore");
        var timeout = Stopwatch.StartNew();
        while (true)
        {
            FileStream gate;
            try { gate = new(path, create ? FileMode.OpenOrCreate : FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (timeout.ElapsedMilliseconds < 2000) { Thread.Sleep(10); continue; }
            try { EdaJobFiles.Regular(path); return gate; }
            catch { gate.Dispose(); throw; }
        }
    }
}
