using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CSharpHDL.Protocol;
using CSharpHDL.Model;
using CSharpHDL.Verification.Formal;
using CSharpHDL.Verification.Host;

namespace CSharpHDL.Verification.Application;

public sealed record VerificationApplicationOptions(string PythonExecutable, string RepositoryRoot,
    string ToolsRoot, string PreparedFixturesRoot, string StoreRoot);

/// <summary>Trusted local routes. JSON clients never provide paths or executable arguments.</summary>
public sealed class FifoVerificationExecutor : IVerificationExecutor
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
    private readonly VerificationApplicationOptions options;
    private readonly ConcurrentDictionary<string, string> work = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Retained> retained = new(StringComparer.Ordinal);
    private sealed record FilePin(string Path, long Bytes, string Sha256);
    private sealed record Retained(string Root, IReadOnlyList<FilePin> Files);
    private sealed record Route(FifoVerificationExecutor Owner, string Variant, JsonElement Context, string ContextId,
        IReadOnlyList<VerificationQueryRow> Definitions, IReadOnlyList<FilePin> Snapshot, bool Pause);

    public FifoVerificationExecutor(VerificationApplicationOptions options)
    {
        this.options = options with { RepositoryRoot = Path.GetFullPath(options.RepositoryRoot),
            PythonExecutable = Path.GetFullPath(options.PythonExecutable), ToolsRoot = Path.GetFullPath(options.ToolsRoot),
            PreparedFixturesRoot = Path.GetFullPath(options.PreparedFixturesRoot), StoreRoot = Path.GetFullPath(options.StoreRoot) };
        if (!File.Exists(this.options.PythonExecutable) || !Directory.Exists(this.options.ToolsRoot) ||
            !Directory.Exists(this.options.PreparedFixturesRoot) ||
            !this.options.StoreRoot.StartsWith(Path.Combine(this.options.RepositoryRoot, "artifacts") + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new ArgumentException("Existing trusted tools/fixtures and private repository artifact store required.");
        Directory.CreateDirectory(this.options.StoreRoot);
    }

    public VerificationResource Register(string id, string variant, JsonElement context, bool pauseForCancellation = false)
    {
        if (variant is not ("original" or "mutant")) throw new ArgumentException("Closed actual-source variant required.");
        var admitted = FifoProofHealth.Context(context);
        var index = Load(Path.Combine(options.PreparedFixturesRoot, "index.json"));
        var entry = index.GetProperty("cases").EnumerateArray().Single(c => c.GetProperty("id").GetString() == variant);
        string caseRoot = Safe(options.PreparedFixturesRoot, entry.GetProperty("directory").GetString()!);
        string manifestPath = Safe(options.PreparedFixturesRoot, entry.GetProperty("manifest").GetProperty("path").GetString()!);
        Verify(manifestPath, entry.GetProperty("manifest"));
        var manifest = Load(manifestPath); var paths = new List<string> { Path.Combine(options.PreparedFixturesRoot, "index.json"), manifestPath };
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var p in manifest.GetProperty("files").EnumerateObject())
        {
            string path = Safe(caseRoot, p.Value.GetProperty("path").GetString()!); Verify(path, p.Value);
            files.Add(p.Name, path); paths.Add(path);
        }
        foreach (string name in new[] { "modelId", "contentHash", "sourceIdentity", "adapterIdentity", "contractHash" })
            if (manifest.GetProperty(name).GetString() != context.GetProperty(name).GetString()) throw new ArgumentException("Registered actual source/model context differs.");
        var adapter = Load(files["adapter"]); var roles = adapter.GetProperty("roles");
        VerificationSource Role(string role) => Source(roles.GetProperty(role).GetProperty("source"));
        var ir = CanonicalIr.Deserialize(File.ReadAllText(files["canonicalIr"]));
        var driver = ir.Processes.SelectMany(p => p.Body).Single(s => s.Kind == IrStatementKind.Drive &&
            s.Target == roles.GetProperty("outputData").GetProperty("canonicalId").GetString()).Source;
        var driverSource = new VerificationSource(driver.Path, driver.Hash, driver.Start, driver.Length, driver.Declaration);
        var definitions = new List<VerificationQueryRow>();
        foreach (string property in FifoVerification.PropertyIds)
        {
            var source = property is "m22.prop.capacity" or "m22.prop.count-step" ? Role("count") :
                property is "m22.prop.data-order" or "m22.prop.stalled-output" ? driverSource : Role("outputValid");
            definitions.Add(new(property, VerificationQueryKind.Property, 0, "Defined", source, null, null, null, []));
        }
        string[] assumptionRoles = ["clock", "inputData", "reset", "inputValid"];
        for (int n = 0; n < FifoProofHealth.RequiredAssumptionIds.Count; n++)
            definitions.Add(new(FifoProofHealth.RequiredAssumptionIds[n], VerificationQueryKind.Assumption, 0, "Defined", Role(assumptionRoles[n]), null, null, null, []));
        string[] coverRoles = ["reset", "inputReady", "outputValid", "count", "count", "count", "inputValid", "outputValid"];
        for (int n = 0; n < FifoProofHealth.RequiredCoverIds.Count; n++)
            definitions.Add(new(FifoProofHealth.RequiredCoverIds[n], VerificationQueryKind.Coverage, 0, "Defined", Role(coverRoles[n]), null, null, null, []));
        foreach (string name in new[] { "host-worker.py", "host-worker-guardian.py", "run-health.py", "run-formal.py", "probe-commands.py" })
            paths.Add(Path.Combine(options.RepositoryRoot, "tools/verification/m22", name));
        foreach (string name in new[] { "fifo-contract-v1.json", "formal/health-observer.sv", "tool-probe-profile-v1.json" })
            paths.Add(Path.Combine(options.RepositoryRoot, "specs/verification/m22", name));
        var toolProfile = Load(Path.Combine(options.RepositoryRoot, "specs/verification/m22/tool-probe-profile-v1.json"));
        paths.AddRange(toolProfile.GetProperty("toolFiles").EnumerateArray().Select(p => Safe(options.ToolsRoot, p.GetProperty("path").GetString()!)));
        var route = new Route(this, variant, admitted.Definition, admitted.Identity, definitions.AsReadOnly(),
            paths.Distinct(StringComparer.Ordinal).Select(Pin).ToArray(), pauseForCancellation);
        return new(id, admitted.Definition, route.Definitions, route,
            currentContextId: () => route.Snapshot.All(Matches) ? route.ContextId : new string('0', 64),
            evidenceRetained: IsRetained);
    }

    public JsonElement ReadProgress(string runId)
    {
        if (!work.TryGetValue(runId, out string? root)) return Element(new { state = "NotStarted", runId });
        try { return Load(Path.Combine(root, "progress.json")); }
        catch (IOException) { return Element(new { state = "Starting", runId, workRoot = root }); }
        catch (JsonException) { return Element(new { state = "Starting", runId, workRoot = root }); }
    }

    public async Task<VerificationExecutionResult> ExecuteAsync(VerificationExecutionRequest request, CancellationToken cancellationToken)
    {
        if (request.Resource.Handle is not Route route || !ReferenceEquals(route.Owner, this)) throw new ArgumentException("Executor-owned trusted registration required.");
        if (!route.Snapshot.All(Matches)) return Unavailable(route, "SourceContextChanged", false);
        if (cancellationToken.IsCancellationRequested) return new(route.ContextId, Hash(request.RunId), VerificationRunOutcome.Canceled,
            FifoProofSafetyOutcome.Unavailable, FifoProofHealthStatus.Unknown, FifoProofApplicability.Applicable,
            FifoProofAvailability.Unavailable, [], Element(new { canceledBeforeWork = true }), true, false);
        string root = Path.Combine(options.StoreRoot, Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        if (!work.TryAdd(request.RunId, root)) throw new InvalidOperationException("Fresh run identity required.");
        string input = Path.Combine(root, "request.json");
        WriteNew(input, new { schema = "chdl.verification.m22.application-worker-request.v1", request.RunId,
            request.RequestIdentity, context = route.Context, contextId = route.ContextId, variant = route.Variant,
            prepared = options.PreparedFixturesRoot, tools = options.ToolsRoot, pause = route.Pause });
        var info = new ProcessStartInfo(options.PythonExecutable) { WorkingDirectory = root, UseShellExecute = false,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        info.ArgumentList.Add("-B"); info.ArgumentList.Add(Path.Combine(options.RepositoryRoot, "tools/verification/m22/host-worker.py"));
        info.ArgumentList.Add("--request"); info.ArgumentList.Add(input);
        info.Environment.Clear();
        foreach (var p in new Dictionary<string, string> { ["PATH"] = "/usr/bin:/bin", ["HOME"] = root, ["TMPDIR"] = root,
            ["LANG"] = "C.UTF-8", ["PYTHONNOUSERSITE"] = "1", ["PYTHONDONTWRITEBYTECODE"] = "1" }) info.Environment[p.Key] = p.Value;
        using var process = new Process { StartInfo = info };
        bool launched = false;
        try
        {
            if (!process.Start()) return Unavailable(route, "WorkerStartFailed", false);
            launched = true;
            using var registration = cancellationToken.Register(() => { try { File.WriteAllText(Path.Combine(root, "cancel"), "cancel\n"); } catch (IOException) { } });
            var stdout = Capture(process.StandardOutput); var stderr = Capture(process.StandardError);
            await Task.WhenAny(process.WaitForExitAsync(), Task.Delay(130_000));
            if (!process.HasExited)
            {
                File.WriteAllText(Path.Combine(root, "cancel"), "deadline\n");
                await Task.WhenAny(process.WaitForExitAsync(), Task.Delay(6000));
                if (!process.HasExited)
                { process.Kill(); await process.WaitForExitAsync(); return Unavailable(route, "TerminationUnconfirmed", false); }
            }
            registration.Dispose();
            WriteNew(Path.Combine(root, "worker.stdout"), await stdout, raw: true);
            WriteNew(Path.Combine(root, "worker.stderr"), await stderr, raw: true);
            string receiptPath = Path.Combine(root, "receipt.json");
            if (!File.Exists(receiptPath)) return Unavailable(route, "StopReceiptUnavailable", false);
            var receipt = Load(receiptPath);
            if (receipt.GetProperty("runId").GetString() != request.RunId || receipt.GetProperty("requestIdentity").GetString() != request.RequestIdentity ||
                receipt.GetProperty("contextId").GetString() != route.ContextId || !receipt.GetProperty("allOwnedGroupsStopped").GetBoolean())
                return Unavailable(route, "TerminationUnconfirmed", false);
            var pins = receipt.GetProperty("artifacts").EnumerateArray().Select(p =>
                new FilePin(Safe(root, p.GetProperty("path").GetString()!), p.GetProperty("bytes").GetInt64(), p.GetProperty("sha256").GetString()!)).ToList();
            pins.Add(Pin(receiptPath)); pins.Add(Pin(Path.Combine(root, "worker.stdout"))); pins.Add(Pin(Path.Combine(root, "worker.stderr")));
            if (!pins.All(Matches)) return Unavailable(route, "RetainedArtifactMismatch", true);
            string identity = Hash(request.RunId + request.RequestIdentity + route.ContextId + Pin(receiptPath).Sha256);
            retained.TryAdd(identity, new(root, pins.AsReadOnly()));
            string status = receipt.GetProperty("status").GetString()!;
            JsonElement Evidence() => Element(new { schema = "chdl.verification.m22.application-evidence.v1", request.RunId,
                request.RequestIdentity, contextId = route.ContextId, receipt = Relative(Pin(receiptPath), root),
                commands = receipt.GetProperty("commands").EnumerateArray().Select(c => new {
                    label = c.GetProperty("label").GetString(), status = c.GetProperty("status").GetString(),
                    exitCode = c.GetProperty("exitCode").ValueKind == JsonValueKind.Number ? c.GetProperty("exitCode").GetInt32() : (int?)null,
                    elapsedSeconds = c.GetProperty("seconds").GetRawText(), ownedGroupStopped = c.GetProperty("ownedGroupStopped").GetBoolean(),
                    started = c.GetProperty("started").ValueKind == JsonValueKind.Object ? new {
                        guardianPid = c.GetProperty("started").GetProperty("guardianPid").GetInt32(),
                        childPid = c.GetProperty("started").GetProperty("childPid").GetInt32(),
                        paused = c.GetProperty("started").GetProperty("paused").GetBoolean() } : null }), allOwnedGroupsStopped = true,
                artifacts = pins.Select(p => Relative(p, root)), testOnlyOwnershipHandoff = route.Pause,
                coordinates = "SAT.PreClock/SAT.SameOfferPost;time is VCD ordinal,never native femtoseconds or Settled" });
            if (status != "Completed" || cancellationToken.IsCancellationRequested)
                return new(route.ContextId, identity, cancellationToken.IsCancellationRequested || status == "Canceled" ? VerificationRunOutcome.Canceled :
                    status == "TimedOut" ? VerificationRunOutcome.TimedOut : status == "ResourceLimit" ? VerificationRunOutcome.ResourceLimit : VerificationRunOutcome.Unavailable,
                    FifoProofSafetyOutcome.Unavailable, FifoProofHealthStatus.Unknown, FifoProofApplicability.Applicable,
                    FifoProofAvailability.Unavailable, [], Evidence(), true);
            if (!route.Snapshot.All(Matches))
                return new(route.ContextId, identity, VerificationRunOutcome.Unavailable, FifoProofSafetyOutcome.Unavailable,
                    FifoProofHealthStatus.Unknown, FifoProofApplicability.Applicable, FifoProofAvailability.Unavailable,
                    [], Element(new { reason = "SourceContextChanged", stopEvidence = Evidence() }), true);
            var healthRequest = receipt.GetProperty("healthRequest"); var admitted = FifoProofHealth.Context(healthRequest.GetProperty("context"));
            var observations = healthRequest.GetProperty("evidence").Deserialize<FifoProofHealthEvidence[]>(Json)!;
            var health = FifoProofHealth.Evaluate(admitted, observations);
            WriteNew(Path.Combine(root, "health-result.json"), health);
            pins.Add(Pin(Path.Combine(root, "health-result.json"))); retained[identity] = new(root, pins.AsReadOnly());
            var rows = route.Definitions.Select(d => d with { Outcome = d.Kind switch {
                VerificationQueryKind.Property => route.Variant == "original" ? "Proved" : d.Id == "m22.prop.data-order" ? "Failed" : "Unknown",
                VerificationQueryKind.Assumption => health.Consistency.ToString(),
                _ => health.RequiredCoverBins.Single(b => b.Id == d.Id).Outcome.ToString() },
                WitnessHash = d.Kind == VerificationQueryKind.Coverage ? health.RequiredCoverBins.Single(b => b.Id == d.Id).WitnessHash : null }).ToList();
            foreach (var row in receipt.GetProperty("queryRows").EnumerateArray())
                rows.Add(new(row.GetProperty("id").GetString()!, VerificationQueryKind.Counterexample, row.GetProperty("index").GetInt32(),
                    row.TryGetProperty("outcome", out var outcome) ? outcome.GetString()! : "Observed", Source(row.GetProperty("source")),
                    row.GetProperty("phase").GetString(), row.GetProperty("time").GetString(), null,
                    row.GetProperty("values").Deserialize<VerificationValue[]>(Json)!, WitnessHash: row.GetProperty("witnessHash").GetString()));
            return new(route.ContextId, identity, health.IsQualified ? VerificationRunOutcome.Passed : VerificationRunOutcome.Failed,
                health.SafetyOutcome, health.Health, health.Applicability, health.Availability, rows, Evidence(), true);
        }
        catch (Exception error) when (error is IOException or JsonException or InvalidOperationException or ArgumentException)
        {
            if (launched && !process.HasExited)
            {
                try { File.WriteAllText(Path.Combine(root, "cancel"), "owner-error\n"); process.StandardInput.Close(); }
                catch (IOException) { }
                await Task.WhenAny(process.WaitForExitAsync(), Task.Delay(6000));
                if (!process.HasExited) { process.Kill(); await process.WaitForExitAsync(); }
            }
            return Unavailable(route, error.GetType().Name, false);
        }
    }

    private bool IsRetained(string identity) => retained.TryGetValue(identity, out var value) && value.Files.All(Matches);
    private static VerificationExecutionResult Unavailable(Route route, string reason, bool stopped) => new(route.ContextId,
        Hash(reason + route.ContextId), VerificationRunOutcome.Unavailable, FifoProofSafetyOutcome.Unavailable,
        FifoProofHealthStatus.Unknown, FifoProofApplicability.Applicable, FifoProofAvailability.Unavailable, [], Element(new { reason }), stopped, false);
    private static async Task<string> Capture(StreamReader reader)
    {
        var text = new StringBuilder(); char[] buffer = new char[4096]; int count;
        while ((count = await reader.ReadAsync(buffer)) > 0)
        { if (text.Length + count > 1_048_576) throw new InvalidOperationException("Worker stream cap"); text.Append(buffer, 0, count); }
        return text.ToString();
    }
    private static JsonElement Element(object value) => JsonSerializer.SerializeToElement(value, Json);
    private static JsonElement Load(string path)
    { if (new FileInfo(path).Length > 2_097_152) throw new IOException("Bounded immutable JSON required."); using var doc = JsonDocument.Parse(File.ReadAllBytes(path)); return doc.RootElement.Clone(); }
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    private static FilePin Pin(string path)
    { using var stream = File.OpenRead(path); return new(path, stream.Length, Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant()); }
    private static bool Matches(FilePin p)
    { try { var q = Pin(p.Path); return q.Bytes == p.Bytes && q.Sha256 == p.Sha256; } catch (IOException) { return false; } }
    private static object Relative(FilePin p, string root) => new { path = Path.GetRelativePath(root, p.Path).Replace('\\', '/'), bytes = p.Bytes, sha256 = p.Sha256 };
    private static string Safe(string root, string relative)
    { if (Path.IsPathRooted(relative) || relative.Replace('\\', '/').Split('/').Any(p => p is ".." or "." or "")) throw new ArgumentException("Logical relative artifact required."); return Path.Combine(root, relative); }
    private static void Verify(string path, JsonElement expected)
    { var p = Pin(path); if (p.Bytes != expected.GetProperty("bytes").GetInt64() || p.Sha256 != expected.GetProperty("sha256").GetString()) throw new ArgumentException("Trusted fixture pin differs."); }
    private static VerificationSource Source(JsonElement source) => new(source.GetProperty("path").GetString()!, source.GetProperty("hash").GetString()!,
        source.GetProperty("start").GetInt32(), source.GetProperty("length").GetInt32(), source.GetProperty("declaration").GetString()!);
    private static void WriteNew(string path, object value, bool raw = false)
    { using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write); var bytes = Encoding.UTF8.GetBytes(raw ? (string)value : JsonSerializer.Serialize(value, Json)); stream.Write(bytes); }
}
