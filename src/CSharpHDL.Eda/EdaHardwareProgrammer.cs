using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using CSharpHDL.Protocol;

namespace CSharpHDL.Eda;

/// <summary>Trusted host adapter, never created from a serialized request.</summary>
public interface IEdaHardwareProgrammerAdapter
{
    EdaDocument Revalidate(EdaDocument request, CancellationToken token);
    Task<EdaHardwareProgramExecution> ProgramAsync(EdaDocument request, string actionDirectory, CancellationToken token);
}

public sealed record EdaHardwareProgramExecution(string Code, int? ExitCode, byte[] Stdout, byte[] Stderr,
    bool CompletionVerified, bool TerminationConfirmed, EdaHardwareObservationPayload? Observation = null);
public sealed record EdaHardwareProgrammerOptions(string Root, string LeaseRoot, Guid OwnerId,
    int MaxActions = 32, long StoreBytes = 1073741824);
public sealed record EdaHardwareActionRecord(Guid AttemptId, EdaDocument Request, EdaDocument Status);
public sealed record EdaHardwareBytes(string Sha256, long Offset, long TotalBytes, byte[] Bytes, bool Truncated, long? NextOffset);

/// <summary>Explicit macOS action journal. Construction/query/replay never launches an adapter.</summary>
public sealed class EdaHardwareProgrammer
{
    private readonly EdaHardwareProgrammerOptions options;
    private readonly IEdaHardwareProgrammerAdapter adapter;
    private readonly string root, leaseRoot;
    private readonly string operation;
    public EdaHardwareProgrammer(EdaHardwareProgrammerOptions options, IEdaHardwareProgrammerAdapter adapter)
        : this(options, adapter, "program") { }
    internal EdaHardwareProgrammer(EdaHardwareProgrammerOptions options, IEdaHardwareProgrammerAdapter adapter, string operation)
    {
        ArgumentNullException.ThrowIfNull(options); ArgumentNullException.ThrowIfNull(adapter);
        if (!Path.IsPathFullyQualified(options.Root) || !Path.IsPathFullyQualified(options.LeaseRoot) || options.OwnerId == Guid.Empty ||
            options.MaxActions is < 1 or > 64 || options.StoreBytes is < 1048576 or > 1073741824) throw Error("HardwareConfiguration");
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.Root)); leaseRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.LeaseRoot));
        if (root.Equals(leaseRoot, StringComparison.OrdinalIgnoreCase) || root.StartsWith(leaseRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || leaseRoot.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw Error("HardwareConfiguration");
        this.options = options; this.adapter = adapter; this.operation = operation;
    }

    public EdaHardwareActionRecord? Status(Guid actionId)
    {
        CheckId(actionId); if (!Directory.Exists(root)) return null;
        CheckOwner(); return ReadAction(actionId);
    }

    public Task<EdaHardwareActionRecord> ProgramAsync(EdaDocument request, EdaHardwareAuthorization permission,
        CancellationToken token = default)
    {
        if (operation != "program") throw Error("HardwareOperation");
        return RunAsync(request, permission, token);
    }
    internal Task<EdaHardwareActionRecord> MeasureAsync(EdaDocument request, EdaHardwareAuthorization permission, CancellationToken token)
    {
        if (operation != "measure") throw Error("HardwareOperation");
        return RunAsync(request, permission, token);
    }
    private async Task<EdaHardwareActionRecord> RunAsync(EdaDocument request, EdaHardwareAuthorization permission, CancellationToken token)
    {
        _ = EdaHardwareWire.Parse(request.Data);
        if (request.Schema != "chdl.eda.hardware.request.v1" || S(request.Data, "operation") != operation) throw Error("HardwareOperation");
        Guid actionId = request.Data.GetProperty("actionId").GetGuid(); CheckId(actionId);
        // Durable duplicate lookup precedes fresh permission checks: inspecting an old
        // action with an expired permission must never create a second physical effect.
        Ensure(); using var storeLock = Lock(Path.Combine(root, ".lock")); CheckOwner();
        var existing = ReadAction(actionId);
        if (existing is not null) { EdaHardwareWire.ValidateSameAction(existing.Request, request); return existing; }
        token.ThrowIfCancellationRequested();
        if (permission.PermissionId != S(request.Data, "permissionId") || permission.RequestHash != request.Identity ||
            permission.ExpiresUnixMs <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
            throw new EdaContractException("HardwarePermission", "Exact current external permission required before target admission.");
        CancellationToken userToken = token;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(request.Data.GetProperty("limits").GetProperty("wallTimeMs").GetInt32());
        token = deadline.Token;
        string deviceId = S(request.Data.GetProperty("target"), "deviceId");
        using var targetLock = TargetLock(deviceId);
        CheckPriorSession(targetLock);
        string? currentConfiguration = ConfigurationReceipt(targetLock);
        if (operation == "measure" && (currentConfiguration is null || currentConfiguration != S(request.Data.GetProperty("measurement"), "programReceiptHash")))
            throw Error("HardwareStaleConfiguration");
        var inventory = adapter.Revalidate(request, token);
        EdaHardwareWire.ValidateBeforeEffect(request, permission, inventory, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        long reserve = request.Data.GetProperty("artifact").GetProperty("bytes").GetInt64() +
            request.Data.GetProperty("limits").GetProperty("maxOutputBytes").GetInt64() + 2097152; // 1MiB scratch plus bounded journal/control/temporary publication.
        if (Directory.EnumerateDirectories(root).Count() >= options.MaxActions || Footprint() + reserve > options.StoreBytes) throw Error("HardwareRetentionLimit");
        string dir = ActionPath(actionId); Directory.CreateDirectory(dir); Directory.CreateDirectory(Path.Combine(dir, "control")); Directory.CreateDirectory(Path.Combine(dir, "work"));
        Guid attemptId = Guid.NewGuid();
        Save(Path.Combine(dir, "request.json"), Encoding.UTF8.GetBytes(request.Data.GetRawText()));
        Save(Path.Combine(dir, "attempt.json"), EdaJobFiles.Wrap(new { options.OwnerId, actionId, attemptId, requestHash = request.Identity }));
        using (var session = new FileStream(Path.Combine(dir, ".session"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite)) session.Flush(true);
        FlushDirectory(dir); FlushDirectory(root);
        var accepted = MakeStatus(request, "Accepted", "Pending", "NotStarted", null, null);
        SaveStatus(dir, accepted);
        // The global lease remembers the guardian's session lock. On owner death a
        // different store cannot write until that exact guardian is gone. No stale PID.
        WriteLease(targetLock, Path.Combine(dir, ".session"), false, currentConfiguration);
        bool started = false, terminationConfirmed = false;
        try
        {
            token.ThrowIfCancellationRequested();
            inventory = adapter.Revalidate(request, token);
            EdaHardwareWire.ValidateBeforeEffect(request, permission, inventory, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            var starting = MakeStatus(request, "EffectStarted", "Pending", "Possible", null, null);
            // A guardian can itself be killed while a native child survives. A free
            // session lock alone therefore never clears an unconfirmed start.
            WriteLease(targetLock, Path.Combine(dir, ".session"), true, operation == "program" ? null : currentConfiguration);
            EdaHardwareWire.ValidateTransition(accepted, starting, request); SaveStatus(dir, starting); started = true;
            EdaHardwareProgramExecution execution = await adapter.ProgramAsync(request, dir, token);
            terminationConfirmed = execution.TerminationConfirmed;
            int cap = request.Data.GetProperty("limits").GetProperty("maxOutputBytes").GetInt32();
            long observationBytes = execution.Observation is null ? 0 : (long)execution.Observation.RawCapture.Length + execution.Observation.Samples.Length;
            bool outputLimit = (long)execution.Stdout.Length + execution.Stderr.Length + observationBytes > cap;
            byte[] stdout = execution.Stdout.Take(cap).ToArray();
            byte[] stderr = execution.Stderr.Take(Math.Max(0, cap - stdout.Length)).ToArray();
            WriteNew(Path.Combine(dir, "stdout.bin"), stdout); WriteNew(Path.Combine(dir, "stderr.bin"), stderr);
            if (operation == "program" && execution.Observation is not null) throw Error("HardwareOperation");
            if (execution.Observation is { } original)
            {
                int room = Math.Max(0, cap - stdout.Length - stderr.Length);
                byte[] capture = original.RawCapture.Take(room).ToArray(); room -= capture.Length;
                byte[] samples = original.Samples.Take(room).ToArray();
                WriteNew(Path.Combine(dir, "capture.bin"), capture); WriteNew(Path.Combine(dir, "samples.bin"), samples);
            }
            bool success = execution.CompletionVerified && execution.TerminationConfirmed && execution.ExitCode == 0 &&
                execution.Code == (operation == "program" ? "ProgrammerCompleted" : "MeasurementCompleted") && !outputLimit;
            EdaCounterUartObservationResult? observation = null;
            bool actualHardware = false;
            if (success && operation == "measure")
            {
                var payload = execution.Observation ?? throw Error("HardwareObservationMissing");
                EdaHardwareWire.ValidateSelection(request, adapter.Revalidate(request, token));
                actualHardware = EdaHardwareMeasurement.ValidatePayload(request, payload);
                observation = EdaCounterUartObservation.Analyze(payload.Samples, payload.SampleRateHz,
                    request.Data.GetProperty("measurement").GetProperty("sampleCount").GetInt32(),
                    payload.Metadata.GetProperty("truncated").GetBoolean(), payload.Metadata.GetProperty("timebaseValid").GetBoolean(), token);
            }
            string? receiptHash = null;
            if (success)
            {
                var receipt = CanonicalJson.Seal(CanonicalJson.Parse(JsonSerializer.Serialize(new
                {
                    schema = operation == "program" ? "chdl.eda.hardware.program-receipt.v1" : "chdl.eda.hardware.observation-receipt.v1", actionId, attemptId, requestHash = request.Identity,
                    target = request.Data.GetProperty("target"), artifact = request.Data.GetProperty("artifact"),
                    programmerCompletionVerified = true, exitCode = execution.ExitCode, terminationConfirmed = execution.TerminationConfirmed,
                    stdoutSha256 = EdaJobFiles.Hash(stdout), stderrSha256 = EdaJobFiles.Hash(stderr),
                    observedHardwareBehavior = actualHardware, originalCaptureSha256 = execution.Observation is { } p ? EdaJobFiles.Hash(p.RawCapture) : null,
                    samplesSha256 = execution.Observation is { } q ? EdaJobFiles.Hash(q.Samples) : null,
                    metadata = execution.Observation?.Metadata, observation,
                    completedUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                })));
                byte[] bytes = Encoding.UTF8.GetBytes(CanonicalJson.Canonical(receipt)); receiptHash = EdaJobFiles.Hash(bytes);
                WriteNew(Path.Combine(dir, "receipt.json"), bytes);
            }
            string outcome = success ? "Succeeded" : !execution.TerminationConfirmed ? "UnknownAfterInterruption" :
                execution.Code == "Cancelled" ? deadline.IsCancellationRequested && !userToken.IsCancellationRequested ? "TimedOut" : "Canceled" : execution.Code == "WallLimit" ? "TimedOut" : "Failed";
            string? diagnostic = success ? null : outputLimit ? "output-limit" : outcome == "UnknownAfterInterruption" ? "termination-unconfirmed" : "programmer-failed";
            string verification = observation is null || !actualHardware ? "NotEvaluated" : observation.GoalPassed ? "Passed" : observation.Outcome == "Failed" ? "Failed" : "Incomplete";
            var terminal = MakeStatus(request, "Completed", outcome, success ? "Confirmed" : "Possible",
                success && operation == "measure" ? currentConfiguration : receiptHash, diagnostic,
                success && operation == "measure" ? receiptHash : null, verification);
            EdaHardwareWire.ValidateTransition(starting, terminal, request); SaveStatus(dir, terminal);
            if (execution.TerminationConfirmed) WriteLease(targetLock, Path.Combine(dir, ".session"), false,
                operation == "program" ? success ? receiptHash : null : currentConfiguration);
            return new(attemptId, request, terminal);
        }
        catch (Exception error)
        {
            // This also covers an adapter throwing after a possible driver call.
            // It never erases the start boundary or retries the effective operation.
            var current = ReadAction(actionId)!;
            if (S(current.Status.Data, "lifecycle") != "Completed")
            {
                string outcome = started ? !terminationConfirmed ? "UnknownAfterInterruption" : error is OperationCanceledException ? userToken.IsCancellationRequested ? "Canceled" : "TimedOut" : "Failed" :
                    error is OperationCanceledException ? userToken.IsCancellationRequested ? "Canceled" : "TimedOut" : "Rejected";
                var terminal = MakeStatus(request, "Completed", outcome, started ? "Possible" : "NotStarted", null,
                    started ? "adapter-interrupted" : error is OperationCanceledException ? "caller-cancel" : "preflight-rejected");
                EdaHardwareWire.ValidateTransition(current.Status, terminal, request); SaveStatus(dir, terminal);
                if (terminationConfirmed) WriteLease(targetLock, Path.Combine(dir, ".session"), false, operation == "measure" ? currentConfiguration : null);
            }
            throw;
        }
    }

    /// <summary>Explicit reconciliation only; no replay, PID kill or programming.</summary>
    public EdaHardwareActionRecord Recover(Guid actionId)
    {
        CheckId(actionId); CheckOwner(); using var held = Lock(Path.Combine(root, ".lock"));
        var record = ReadAction(actionId) ?? throw Error("HardwareAbsentAction");
        if (S(record.Status.Data, "lifecycle") == "Completed") return record;
        using var target = TargetLock(S(record.Request.Data.GetProperty("target"), "deviceId")); CheckPriorSession(target, true);
        using var session = Lock(Path.Combine(ActionPath(actionId), ".session"), false);
        bool started = S(record.Status.Data, "lifecycle") == "EffectStarted";
        var terminal = MakeStatus(record.Request, "Completed", started ? "UnknownAfterInterruption" : "Canceled",
            started ? "Possible" : "NotStarted", null, started ? "owner-lost" : "owner-lost-before-start");
        EdaHardwareWire.ValidateTransition(record.Status, terminal, record.Request); SaveStatus(ActionPath(actionId), terminal);
        return record with { Status = terminal };
    }

    /// <summary>Explicit trusted host reconciliation, never a wire-supplied assertion or automatic retry.</summary>
    public void ReconcileTermination(Guid actionId, Func<EdaHardwareActionRecord, CancellationToken, bool> verifyNoEffectiveWorker,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(verifyNoEffectiveWorker); token.ThrowIfCancellationRequested(); CheckId(actionId); CheckOwner();
        using var held = Lock(Path.Combine(root, ".lock"));
        var record = ReadAction(actionId) ?? throw Error("HardwareAbsentAction");
        using var target = TargetLock(S(record.Request.Data.GetProperty("target"), "deviceId"));
        var prior = ReadLease(target) ?? throw Error("HardwareLeaseData");
        string sessionPath = Path.Combine(ActionPath(actionId), ".session");
        if (S(prior, "session") != sessionPath) throw Error("HardwareLeaseMismatch");
        CheckPriorSession(target, true);
        if (!prior.GetProperty("quarantined").GetBoolean()) return;
        if (!verifyNoEffectiveWorker(record, token)) throw Error("HardwareTerminationUnconfirmed");
        token.ThrowIfCancellationRequested();
        // The trusted host must establish that no effective worker remains, even
        // if the guardian died. Neither a dead PID nor a free session is proof.
        WriteLease(target, sessionPath, false, ConfigurationReceipt(target));
    }

    public EdaJobArtifactPage Artifacts(Guid actionId, int offset, int limit)
    {
        var record = Status(actionId) ?? throw Error("HardwareAbsentAction");
        if (offset < 0 || limit < 1 || limit > record.Request.Data.GetProperty("limits").GetProperty("maxQueryItems").GetInt32()) throw Error("HardwareQueryLimit");
        var names = ArtifactNames.Where(n => File.Exists(Path.Combine(ActionPath(actionId), n))).ToArray();
        if (offset > names.Length) throw Error("HardwareQueryLimit");
        var items = names.Skip(offset).Take(limit)
            .Select(n => { byte[] b = EdaJobFiles.Read(Path.Combine(ActionPath(actionId), n), 16777216); return new EdaJobArtifact(n, EdaJobFiles.Hash(b), b.Length); }).ToArray();
        var page = new EdaJobArtifactPage(offset, names.Length, items, offset + items.Length < names.Length);
        if (JsonSerializer.SerializeToUtf8Bytes(page).Length > record.Request.Data.GetProperty("limits").GetProperty("maxQueryBytes").GetInt32())
            throw Error("HardwareQueryLimit");
        return page;
    }

    public EdaHardwareBytes ReadArtifact(Guid actionId, string name, long offset, int limit)
    {
        var record = Status(actionId) ?? throw Error("HardwareAbsentAction");
        if (!ArtifactNames.Contains(name, StringComparer.Ordinal) || offset < 0 || limit < 1 ||
            limit > record.Request.Data.GetProperty("limits").GetProperty("maxQueryBytes").GetInt32()) throw Error("HardwareQueryLimit");
        byte[] bytes = EdaJobFiles.Read(Path.Combine(ActionPath(actionId), name), 16777216);
        if (offset > bytes.LongLength) throw Error("HardwareQueryLimit");
        byte[] slice = bytes.AsSpan((int)offset, (int)Math.Min(limit, bytes.LongLength - offset)).ToArray();
        long next = offset + slice.Length; bool truncated = next < bytes.LongLength;
        return new(EdaJobFiles.Hash(bytes), offset, bytes.LongLength, slice, truncated, truncated ? next : null);
    }

    private static readonly string[] ArtifactNames = ["stdout.bin", "stderr.bin", "receipt.json", "capture.bin", "samples.bin"];
    private string ActionPath(Guid actionId) => Path.Combine(root, actionId.ToString("D"));
    private EdaHardwareActionRecord? ReadAction(Guid actionId)
    {
        string dir = ActionPath(actionId); EdaJobFiles.RejectLinks(dir); if (!Directory.Exists(dir)) return null;
        if (!File.Exists(Path.Combine(dir, "status.json"))) throw Error("HardwareIncompleteJournal");
        var request = EdaHardwareWire.Parse(Encoding.UTF8.GetString(EdaJobFiles.Read(Path.Combine(dir, "request.json"), EdaHardwareWire.MaxBytes)));
        var status = EdaHardwareWire.Parse(Encoding.UTF8.GetString(EdaJobFiles.Read(Path.Combine(dir, "status.json"), EdaHardwareWire.MaxBytes)));
        EdaHardwareWire.ValidateForRequest(status, request);
        var attempt = EdaJobFiles.Payload(Path.Combine(dir, "attempt.json"));
        if (attempt.GetProperty("ownerId").GetGuid() != options.OwnerId || attempt.GetProperty("actionId").GetGuid() != actionId ||
            S(attempt, "requestHash") != request.Identity || request.Data.GetProperty("actionId").GetGuid() != actionId) throw Error("HardwareForeignAction");
        Guid attemptId = attempt.GetProperty("attemptId").GetGuid(); CheckId(attemptId);
        if (S(status.Data, "outcome") == "Succeeded")
        {
            byte[] receipt = EdaJobFiles.Read(Path.Combine(dir, "receipt.json"), EdaHardwareWire.MaxBytes);
            if (EdaJobFiles.Hash(receipt) != S(status.Data, S(status.Data, "operation") == "program" ? "programReceiptHash" : "observationArtifactHash")) throw Error("HardwareReceiptChanged");
            var value = CanonicalJson.Parse(receipt, EdaHardwareWire.MaxBytes); CanonicalJson.VerifyIntegrity(value);
            if (S(value, "requestHash") != request.Identity || value.GetProperty("attemptId").GetGuid() != attemptId || value.GetProperty("actionId").GetGuid() != actionId)
                throw Error("HardwareForeignAction");
            var boundFiles = new List<(string File, string Hash)> { ("stdout.bin", "stdoutSha256"), ("stderr.bin", "stderrSha256") };
            if (S(status.Data, "operation") == "measure")
                boundFiles.AddRange(new[] { ("capture.bin", "originalCaptureSha256"), ("samples.bin", "samplesSha256") });
            foreach (var artifact in boundFiles)
                if (EdaJobFiles.Hash(EdaJobFiles.Read(Path.Combine(dir, artifact.File), 16777216)) != S(value, artifact.Hash))
                    throw Error("HardwareArtifactChanged");
        }
        return new(attemptId, request, status);
    }
    private void Ensure()
    {
        if (!OperatingSystem.IsMacOS()) throw Error("HardwareHostUnqualified");
        EdaJobFiles.RejectLinks(root); EdaJobFiles.RejectLinks(leaseRoot);
        Directory.CreateDirectory(root); Directory.CreateDirectory(leaseRoot);
        using var held = Lock(Path.Combine(root, ".lock"));
        string owner = Path.Combine(root, "owner.json");
        if (!File.Exists(owner))
        {
            if (Directory.EnumerateFileSystemEntries(root).Any(p => Path.GetFileName(p) != ".lock")) throw Error("HardwareUnownedStore");
            WriteNew(owner, EdaJobFiles.Wrap(new { options.OwnerId, operation, leaseRootHash = EdaPlannerWire.HashText(leaseRoot) })); FlushDirectory(Path.GetDirectoryName(root)!);
        }
        CheckOwner();
    }
    private void CheckOwner()
    {
        var d = EdaJobFiles.Payload(Path.Combine(root, "owner.json"));
        if (d.GetProperty("ownerId").GetGuid() != options.OwnerId || S(d, "leaseRootHash") != EdaPlannerWire.HashText(leaseRoot)) throw Error("HardwareForeignOwner");
        if ((d.TryGetProperty("operation", out var op) ? op.GetString() : "program") != operation) throw Error("HardwareOperation");
    }
    private FileStream TargetLock(string deviceId) => Lock(Path.Combine(leaseRoot, EdaPlannerWire.HashText(deviceId) + ".lease"));
    private static FileStream Lock(string path, bool create = true)
    {
        EdaJobFiles.RejectLinks(path); if (File.Exists(path)) EdaJobFiles.Regular(path);
        try { return new FileStream(path, create ? FileMode.OpenOrCreate : FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { throw Error("HardwareLeaseBusy"); }
    }
    private static JsonElement? ReadLease(FileStream lease)
    {
        if (lease.Length == 0) return null; if (lease.Length > 16384) throw Error("HardwareLeaseData");
        lease.Position = 0; using var b = new MemoryStream(); lease.CopyTo(b);
        var d = CanonicalJson.Parse(b.ToArray(), 16384); CanonicalJson.VerifyIntegrity(d);
        if (!d.TryGetProperty("session", out var p) || p.ValueKind != JsonValueKind.String || !Path.IsPathFullyQualified(p.GetString()!) ||
            !d.TryGetProperty("quarantined", out var q) || q.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw Error("HardwareLeaseData");
        return d;
    }
    private static void CheckPriorSession(FileStream lease, bool allowQuarantine = false)
    {
        var d = ReadLease(lease); if (d is null) return;
        // Missing history cannot establish safe termination: fail closed.
        using var prior = Lock(S(d.Value, "session"), false);
        if (!allowQuarantine && d.Value.GetProperty("quarantined").GetBoolean()) throw Error("HardwareTerminationUnconfirmed");
    }
    private static string? ConfigurationReceipt(FileStream lease)
    {
        var d = ReadLease(lease);
        if (d is null || !d.Value.TryGetProperty("programReceiptHash", out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: 64 } h || h.Any(c => !char.IsAsciiHexDigitLower(c))) throw Error("HardwareLeaseData");
        return value.GetString();
    }
    private static void WriteLease(FileStream lease, string session, bool quarantined, string? programReceiptHash = null)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(CanonicalJson.Canonical(CanonicalJson.Seal(CanonicalJson.Parse(JsonSerializer.Serialize(new { session, quarantined, programReceiptHash })))));
        lease.Position = 0; lease.SetLength(0); lease.Write(bytes); lease.Flush(true); FlushDirectory(Path.GetDirectoryName(lease.Name)!);
    }
    private long Footprint()
    {
        long total = 0; int entries = 0;
        void Walk(string directory, int depth)
        {
            if (depth > 8) throw Error("HardwareRetentionLimit");
            foreach (string p in Directory.EnumerateFileSystemEntries(directory))
            {
                if (++entries > 2048) throw Error("HardwareRetentionLimit"); EdaJobFiles.RejectLinks(p);
                if (Directory.Exists(p)) Walk(p, depth + 1);
                else { EdaJobFiles.Regular(p); total = checked(total + new FileInfo(p).Length); }
            }
        }
        Walk(root, 0);
        return total;
    }
    private static EdaDocument MakeStatus(EdaDocument request, string life, string outcome, string effect, string? receipt, string? diagnostic,
        string? observation = null, string verification = "NotEvaluated") => EdaHardwareWire.Create(new
    {
        schema = "chdl.eda.hardware.status.v1", actionId = S(request.Data, "actionId"), requestHash = request.Identity,
        operation = S(request.Data, "operation"), lifecycle = life, outcome, effect, programReceiptHash = receipt,
        observationArtifactHash = observation, verificationOutcome = verification, diagnosticCode = diagnostic
    });
    private static void SaveStatus(string dir, EdaDocument status) => Save(Path.Combine(dir, "status.json"), Encoding.UTF8.GetBytes(status.Data.GetRawText()));
    private static void Save(string path, byte[] bytes) { EdaJobFiles.Atomic(path, bytes); FlushDirectory(Path.GetDirectoryName(path)!); }
    private static void WriteNew(string path, byte[] bytes)
    {
        EdaJobFiles.RejectLinks(path); using (var f = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { f.Write(bytes); f.Flush(true); }
        FlushDirectory(Path.GetDirectoryName(path)!);
    }
    [DllImport("libc", EntryPoint = "open", SetLastError = true)] private static extern int OpenDirectory(string path, int flags);
    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)] private static extern int Sync(int fd);
    [DllImport("libc", EntryPoint = "close")] private static extern int Close(int fd);
    private static void FlushDirectory(string path)
    {
        int fd = OpenDirectory(path, 0); if (fd < 0) throw Error("HardwareDurability");
        try { if (Sync(fd) != 0) throw Error("HardwareDurability"); } finally { Close(fd); }
    }
    private static void CheckId(Guid id) { if (id == Guid.Empty) throw Error("HardwareActionId"); }
    private static string S(JsonElement d, string key) => d.GetProperty(key).GetString()!;
    private static EdaJobException Error(string code) => EdaJobFiles.Error(code);
}
