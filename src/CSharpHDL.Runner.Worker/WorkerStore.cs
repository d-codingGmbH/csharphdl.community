using System.Diagnostics;
using System.Text;
using System.Text.Json;
using CSharpHDL.Traces;

namespace CSharpHDL.Runner.Worker;

internal sealed class WorkerStore
{
    private readonly LocalRunnerOptions options;
    private readonly string root;
    private readonly bool requireExisting;
    private static readonly HashSet<string> Files = new(StringComparer.Ordinal)
    { "owner.json", "record.json", "request.json", "progress.json", "capture.json", "native-result.json", "native-ready.json", "result.json", "inputs.json", "stop.json", "release.gate", "stdout.log", "stderr.log", "replay-origin.json", "trace-request.json", "trace-native.json", "backend-evidence.json" };
    internal WorkerStore(LocalRunnerOptions options, bool requireExisting = false)
    {
        this.options = options; this.requireExisting = requireExisting; options.Validate(); root = Path.GetFullPath(options.StoreRoot);
        if (requireExisting && (!File.Exists(Path.Combine(root, "store.json")) || !File.Exists(Path.Combine(root, ".lock"))))
            throw WorkerData.Error("IncompleteCapture", "Original replay store and its lock must already exist.");
        if (Directory.Exists(root) && !File.Exists(Path.Combine(root, "store.json")) && Directory.EnumerateFiles(root, "store.json.tmp.*").Any())
        {
            var initializing = Stopwatch.StartNew();
            while (!File.Exists(Path.Combine(root, "store.json")) && initializing.ElapsedMilliseconds < options.Limits.RunnerBudget("cleanupMs")) Thread.Sleep(10);
            if (!File.Exists(Path.Combine(root, "store.json"))) throw WorkerData.Error("Incomplete", "Interrupted store initialization is retained for explicit recovery.");
        }
        if (Directory.Exists(root) && !File.Exists(Path.Combine(root, "store.json")) && Directory.EnumerateFileSystemEntries(root).Any(p => Path.GetFileName(p) != ".lock" || Directory.Exists(p) || new FileInfo(p).Length != 0))
            throw WorkerData.Error("InvalidResource", "An existing nonempty unowned directory cannot become a runner store.");
        RejectLink(root); if (!requireExisting) Directory.CreateDirectory(root);
        using var held = Lock();
        string markerPath = Path.Combine(root, "store.json");
        if (!File.Exists(markerPath))
        {
            if (Directory.EnumerateFileSystemEntries(root).Any(p => Path.GetFileName(p) != ".lock")) throw WorkerData.Error("InvalidResource", "Unowned state appeared during store initialization.");
            if (options.Limits.RunnerBudget("maxStoreBytes") < 16_384) throw WorkerData.Error("ResourceLimit", "Store policy cannot retain its minimum owned metadata envelope.");
            var marker = new StoreMarker { Scope = Guid.NewGuid(), Transport = WorkerData.TransportIdentity, SourceResource = WorkerData.Hash(Path.GetFullPath(options.SourceRoot)), Policy = options.Policy.Clone(), ExecutionSelectionIdentity = RunnerExecutionEvidence.SelectionIdentity(options.ExecutionSelection) };
            WriteRoot("store.json", Wrap(marker), 16_384);
            Directory.CreateDirectory(Path.Combine(root, "runs"));
        }
        _ = Marker();
    }
    internal FileStream Lock()
    {
        var clock = Stopwatch.StartNew(); string path = Path.Combine(root, ".lock"); RejectLink(path);
        while (true)
        {
            try { return new FileStream(path, requireExisting ? FileMode.Open : FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (clock.ElapsedMilliseconds < options.Limits.RunnerBudget("cleanupMs")) { Thread.Sleep(10); }
            catch (IOException) { throw WorkerData.Error("ResourceLimit", "Owned store lock could not be acquired within its finite budget."); }
        }
    }
    internal StoreMarker Marker()
    {
        var marker = ReadWrapped<StoreMarker>(Path.Combine(root, "store.json"), 16_384);
        if (marker.Version != 1 || marker.Scope == Guid.Empty || marker.Transport != WorkerData.TransportIdentity ||
            marker.SourceResource != WorkerData.Hash(Path.GetFullPath(options.SourceRoot)) || RunnerJson.Canonical(marker.Policy) != RunnerJson.Canonical(options.Policy) ||
            marker.ExecutionSelectionIdentity != RunnerExecutionEvidence.SelectionIdentity(options.ExecutionSelection))
            throw WorkerData.Error("Conflict", "Owned store scope/tool/source/policy differs from this trusted configuration.");
        return marker;
    }
    internal string RunDirectory(Guid run)
    { if (run == Guid.Empty) throw WorkerData.Error("Identity", "A nonempty owned run ID is required."); return Path.Combine(root, "runs", run.ToString("D")); }
    internal string PathFor(Guid run, string file)
    {
        if (!Files.Contains(file)) throw WorkerData.Error("InvalidResource", "Only fixed owned runner artifacts may be selected.");
        string directory = RunDirectory(run); RejectLink(directory); string path = Path.Combine(directory, file); RejectLink(path); return path;
    }
    internal RunRecord Read(Guid run)
    {
        var marker = Marker(); var record = ReadWrapped<RunRecord>(PathFor(run, "record.json"), 262_144);
        var owner = ReadWrapped<RunOwner>(PathFor(run, "owner.json"), 4096);
        if (record.RunId != run || record.Scope != marker.Scope || record.Token == Guid.Empty || owner.Scope != marker.Scope || owner.RunId != run ||
            owner.AttemptId != record.AttemptId || owner.Token != record.Token || record.AttemptId == Guid.Empty)
            throw WorkerData.Error("OwnershipLost", "Run ownership marker and record do not agree.");
        return record;
    }
    internal IReadOnlyList<RunRecord> All()
    {
        string runs = Path.Combine(root, "runs"); RejectLink(runs);
        var records = new List<RunRecord>();
        foreach (string entry in Directory.EnumerateFileSystemEntries(runs).Order(StringComparer.Ordinal))
        {
            if (records.Count >= options.Limits.RunnerBudget("maxRetainedRuns")) throw WorkerData.Error("ResourceLimit", "Retained run count exceeds store policy.");
            if (!Directory.Exists(entry) || !Guid.TryParseExact(Path.GetFileName(entry), "D", out var id)) throw WorkerData.Error("InvalidResource", "Unknown state in owned run directory.");
            records.Add(Read(id));
        }
        return records;
    }
    internal void Create(RunRecord record, RunnerRequest request, JsonElement? replay = null)
    {
        var marker = Marker(); marker.Sequence++; record.Sequence = marker.Sequence;
        WriteRoot("store.json", Wrap(marker), 16_384);
        string directory = RunDirectory(record.RunId);
        if (Directory.Exists(directory)) throw WorkerData.Error("Conflict", "Run directory already exists.");
        Directory.CreateDirectory(directory);
        try
        {
            Write(record, "owner.json", Wrap(new RunOwner(record.Scope, record.RunId, record.AttemptId, record.Token)), 4096);
            Write(record, "request.json", request.Document.Data, request.Limits.RunnerBudget("maxRequestBytes"));
            if (options.TraceCaptureRequest is { } trace)
            {
                var envelope = TraceWire.Parse(trace); record.NativeTraceRequestHash = envelope.Identity;
                try { Write(record, "trace-request.json", envelope.Data, 65536); }
                catch (Exception e) when (e is IOException or RunnerContractException or UnauthorizedAccessException)
                { record.NativeTraceState = RunnerNativeCaptureState.Failed; record.NativeTraceCode = "TraceRequestUnavailable"; }
            }
            if (replay is { } receipt) WriteEnvelope(record, "replay-origin.json", receipt, RunnerReplay.MaxBundleBytes);
            Save(record);
        }
        catch
        {
            // Directory is freshly created and has not been published to a worker.
            var leftovers = Directory.EnumerateFiles(directory).ToArray();
            if (leftovers.All(p => Files.Contains(Path.GetFileName(p)))) { foreach (string p in leftovers) File.Delete(p); Directory.Delete(directory); }
            throw;
        }
    }
    internal void Save(RunRecord record) => Write(record, "record.json", Wrap(record), 262_144);
    internal RunnerRequest Request(RunRecord record, RunnerRegistry registry)
    {
        var request = RunnerWire.ParseRequest(ReadText(PathFor(record.RunId, "request.json"), 262_144), registry);
        if (request.Identity != record.RequestIdentity || WorkerData.Intent(request) != record.IntentIdentity) throw WorkerData.Error("OwnershipLost", "Stored request identity changed.");
        return request;
    }
    internal void WriteEnvelope(RunRecord record, string file, JsonElement payload, long max)
        => Write(record, file, Wrap(new WorkerEnvelope(record.Scope, record.RunId, record.AttemptId, record.Token, record.RequestIdentity, payload)), max);
    internal JsonElement? TraceRequest(RunRecord record)
    {
        if (record.NativeTraceRequestHash is null) return null;
        var document = TraceWire.Parse(ReadText(PathFor(record.RunId, "trace-request.json"), 65536));
        if (document.Schema != "chdl.trace.capture-request.v1" || document.Identity != record.NativeTraceRequestHash || document.Data.GetProperty("runnerRequestIdentity").GetString() != record.RequestIdentity)
            throw WorkerData.Error("OwnershipLost", "Owned capture envelope identity changed.");
        return document.Data;
    }
    internal void WriteTraceCandidate(RunRecord record, JsonElement data, RunnerInvocationReply reply)
    {
        // Do not let optional trace bytes consume the exact original terminal pair's publication reserve.
        long reserve = Encoding.UTF8.GetByteCount(reply.Document.Json) + (reply.CapturedInputs is null ? 0 : Encoding.UTF8.GetByteCount(reply.CapturedInputs.Json)) + 16384 + WorkerData.EmergencyReserve(options.Limits);
        long encoded = Encoding.UTF8.GetByteCount(RunnerJson.Canonical(data)) + 4096;
        if (encoded + reserve > options.Limits.RunnerBudget("maxStoreBytes") - DiskBytes()) throw WorkerData.Error("ResourceLimit", "Optional native trace would consume original terminal publication reserve.");
        WriteEnvelope(record, "trace-native.json", data, 1048576);
        record.NativeTraceHash = RunnerJson.Hash(data);
    }
    internal JsonElement? Envelope(RunRecord record, string file, long max)
    {
        string path = PathFor(record.RunId, file); if (!File.Exists(path)) return null;
        var value = ReadWrapped<WorkerEnvelope>(path, max);
        if (value.Scope != record.Scope || value.RunId != record.RunId || value.AttemptId != record.AttemptId || value.Token != record.Token || value.RequestIdentity != record.RequestIdentity)
            throw WorkerData.Error("OwnershipLost", "Worker transport envelope belongs to another scope/run/attempt.");
        return value.Payload.Clone();
    }
    internal void Write(RunRecord record, string file, JsonElement payload, long max) => Atomic(PathFor(record.RunId, file), RunnerJson.Canonical(payload), max);
    internal void Raw(RunRecord record, string file, string text, long max) => Atomic(PathFor(record.RunId, file), text, max);
    internal void RemoveDrafts(RunRecord record)
    {
        foreach (string file in new[] { "native-result.json", "progress.json", "capture.json", "native-ready.json", "stop.json", "release.gate" })
        { string path = PathFor(record.RunId, file); if (File.Exists(path)) File.Delete(path); }
    }
    internal void Publish(RunRecord record, RunnerInvocationReply reply, RunnerRequest request)
    {
        if (WorkerData.Terminal(Read(record.RunId))) return;
        if (!reply.Accepted || reply.CapturedInputs is null) throw WorkerData.Error("Incomplete", "A validated owned terminal pair is required.");
        RunnerWire.ValidateReplyIdentity(reply.Document, record.RunId.ToString("D"), record.AttemptId.ToString("D"), record.RequestIdentity);
        if (reply.ExecutionEvidence is { } execution)
        {
            RunnerExecutionEvidence.Validate(execution, reply, request);
            if (execution.GetProperty("selectionIdentity").GetString() != RunnerExecutionEvidence.SelectionIdentity(options.ExecutionSelection))
                throw WorkerData.Error("M21Evidence", "Actual backend evidence differs from the owned store execution selection.");
        }
        else if (options.ExecutionSelection is not null && reply.Outcome == "Passed")
            throw WorkerData.Error("Incomplete", "A selected M21 run cannot pass without actual backend evidence.");
        // Drop only unpublished owned drafts before reserving final storage.
        RemoveDrafts(record);
        Write(record, "inputs.json", reply.CapturedInputs.Data, request.Limits.RunnerBudget("maxCapturedInputBytes"));
        Write(record, "result.json", reply.Document.Data, request.Limits.RunnerBudget("maxResultBytes"));
        if (reply.ExecutionEvidence is { } backend)
        {
            WriteEnvelope(record, "backend-evidence.json", backend, RunnerExecutionEvidence.MaximumBytes + 4096);
            record.ExecutionEvidenceHash = RunnerJson.Hash(backend);
        }
        else
        {
            string missing = PathFor(record.RunId, "backend-evidence.json"); if (File.Exists(missing)) File.Delete(missing);
            record.ExecutionEvidenceHash = null;
        }
        record.Outcome = reply.Outcome; record.Lifecycle = WorkerData.Lifecycle(reply.Outcome);
        record.StopCause = reply.Document.Data.GetProperty("acceptedStopCause").ValueKind == JsonValueKind.Null ? null : reply.Document.Data.GetProperty("acceptedStopCause").GetString();
        record.ResultHash = reply.Document.Identity; record.InputHash = reply.CapturedInputs.Identity;
        Save(record); // This atomic state write is the sole terminal publication point.
    }
    internal RunnerDocument Result(RunRecord record, RunnerRegistry registry)
    {
        if (!WorkerData.Terminal(record) || record.ResultHash is null) throw WorkerData.Error("Incomplete", "No committed terminal result exists.");
        var doc = RunnerWire.Parse(ReadText(PathFor(record.RunId, "result.json"), 1_048_576), registry);
        if (doc.Identity != record.ResultHash) throw WorkerData.Error("Incomplete", "Committed result was truncated or changed.");
        RunnerWire.ValidateReplyIdentity(doc, record.RunId.ToString("D"), record.AttemptId.ToString("D"), record.RequestIdentity);
        return doc;
    }
    internal void DeleteTerminal(RunRecord record)
    {
        if (!WorkerData.Terminal(record) || WorkerData.Alive(record.SupervisorPid, record.SupervisorStartTicks) || WorkerData.Alive(record.NativePid, record.NativeStartTicks))
            throw WorkerData.Error("Incomplete", "Owned processes must exit before terminal artifacts are removed.");
        _ = Read(record.RunId); string directory = RunDirectory(record.RunId);
        var entries = Directory.EnumerateFileSystemEntries(directory).ToArray();
        foreach (string path in entries)
        {
            RejectLink(path); string name = Path.GetFileName(path);
            bool ownTemp = name.Contains(".tmp.", StringComparison.Ordinal) && Files.Contains(name[..name.IndexOf(".tmp.", StringComparison.Ordinal)]) && Guid.TryParseExact(name[(name.IndexOf(".tmp.", StringComparison.Ordinal) + 5)..], "N", out _);
            if (Directory.Exists(path) || !Files.Contains(name) && !ownTemp) throw WorkerData.Error("InvalidResource", "Unknown state prevents owned terminal cleanup.");
        }
        foreach (string path in entries) File.Delete(path);
        Directory.Delete(directory);
    }
    internal void Retain()
    {
        long cutoff = options.UtcTicks - TimeSpan.FromHours(options.Limits.RunnerBudget("retentionHours")).Ticks;
        foreach (var record in All())
            if (WorkerData.Terminal(record) && record.CreatedUtcTicks <= cutoff && !WorkerData.Alive(record.SupervisorPid, record.SupervisorStartTicks) && !WorkerData.Alive(record.NativePid, record.NativeStartTicks)) DeleteTerminal(record);
    }
    internal static void RejectLink(string path)
    { if ((File.Exists(path) || Directory.Exists(path)) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw WorkerData.Error("InvalidResource", "Symbolic/reparse links are not owned runner artifacts."); }
    internal static string ReadText(string path, long max)
    {
        RejectLink(path); using var file = File.OpenRead(path); if (file.Length > max) throw WorkerData.Error("PayloadLimit", "Owned artifact exceeds its declared byte budget.");
        using var data = new MemoryStream(); byte[] buffer = new byte[8192]; int count;
        while ((count = file.Read(buffer)) > 0) { if (count > max - data.Length) throw WorkerData.Error("PayloadLimit", "Owned artifact grew beyond its byte budget."); data.Write(buffer, 0, count); }
        return new UTF8Encoding(false, true).GetString(data.ToArray());
    }
    private static T ReadWrapped<T>(string path, long max)
    {
        var data = RunnerJson.Parse(ReadText(path, max), checked((int)max)); RunnerJson.VerifyIntegrity(data);
        if (data.GetProperty("schema").GetString() != "chdl.runner.local-record.v1" || data.EnumerateObject().Count() != 3)
            throw WorkerData.Error("Incomplete", "Unknown owned worker record format.");
        return WorkerData.Read<T>(data.GetProperty("payload"));
    }
    private static JsonElement Wrap<T>(T payload) => RunnerJson.Seal(WorkerData.Element(new { schema = "chdl.runner.local-record.v1", payload }));
    private void WriteRoot(string file, JsonElement data, long max) => Atomic(Path.Combine(root, file), RunnerJson.Canonical(data), max);
    private void Atomic(string path, string text, long max)
    {
        byte[] bytes = new UTF8Encoding(false, true).GetBytes(text);
        if (bytes.Length > max) throw WorkerData.Error("ResourceLimit", "Complete owned artifact exceeds its byte budget.");
        long total = DiskBytes();
        string name = Path.GetFileName(path);
        bool terminalMetadata = name is "store.json" or "record.json" or "owner.json" or "result.json" or "inputs.json";
        long ceiling = options.Limits.RunnerBudget("maxStoreBytes") - (terminalMetadata ? 0 : WorkerData.EmergencyReserve(options.Limits));
        if (bytes.Length > ceiling - total) throw WorkerData.Error("ResourceLimit", "Owned store has no room for complete atomic publication.");
        string temporary = path + ".tmp." + Guid.NewGuid().ToString("N");
        try { using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { stream.Write(bytes); stream.Flush(true); } File.Move(temporary, path, true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    internal long DiskBytes()
    {
        long total = 0;
        foreach (string entry in Directory.EnumerateFileSystemEntries(root))
        {
            RejectLink(entry); string name = Path.GetFileName(entry);
            if (!Directory.Exists(entry))
            {
                if (name is not (".lock" or "store.json") && !name.StartsWith("store.json.tmp.", StringComparison.Ordinal)) throw WorkerData.Error("InvalidResource", "Unknown state in owned store root.");
                total += new FileInfo(entry).Length; continue;
            }
            if (name != "runs") throw WorkerData.Error("InvalidResource", "Unknown directory in owned store root.");
            foreach (string directory in Directory.EnumerateFileSystemEntries(entry))
            {
                RejectLink(directory);
                if (!Directory.Exists(directory) || !Guid.TryParseExact(Path.GetFileName(directory), "D", out _)) throw WorkerData.Error("InvalidResource", "Unknown owned run directory.");
                foreach (string file in Directory.EnumerateFileSystemEntries(directory))
                { RejectLink(file); if (Directory.Exists(file)) throw WorkerData.Error("InvalidResource", "Nested directories are not runner artifacts."); total += new FileInfo(file).Length; }
            }
        }
        return total;
    }
    private sealed record RunOwner(Guid Scope, Guid RunId, Guid AttemptId, Guid Token);
}
