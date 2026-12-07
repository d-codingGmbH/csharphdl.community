using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using CSharpHDL.Protocol;

namespace CSharpHDL.Traces;

public enum TraceInspectionMode { CurrentCatalogVerified, ArtifactBoundHistorical }
// Trusted fixed qualification configuration, never a serialized operation or client authority.
public enum TraceStoreQualification { None, InterruptBeforeCommit }

public sealed class TraceStoreOptions
{
    public required string Root { get; init; }
    public required ITraceOriginAuthority OriginAuthority { get; init; }
    public TimeProvider Clock { get; init; } = TimeProvider.System;
    public TraceStoreQualification Qualification { get; init; }
}

/// <summary>Immutable fully admitted closure; raw parsed data cannot construct it.</summary>
public sealed class TraceOwnedSnapshot
{
    internal TraceOwnedSnapshot(TraceOrigin origin, TraceDocument archive, TraceDocument map, TraceDocument manifest, TraceDocument receipt, TraceInspectionMode mode)
    { Origin = origin; Archive = archive; Map = map; Manifest = manifest; Receipt = receipt; SourceMode = mode; }
    public TraceOrigin Origin { get; }
    public TraceDocument Archive { get; }
    public TraceDocument Map { get; }
    public TraceDocument Manifest { get; }
    public TraceDocument Receipt { get; }
    public TraceInspectionMode SourceMode { get; }
    public bool CurrentSourcesVerified => SourceMode == TraceInspectionMode.CurrentCatalogVerified;
    public bool ArtifactGoalSatisfied => Receipt.Data.GetProperty("artifactGoalSatisfied").GetBoolean();
    public string OriginalOutcome => Origin.OriginalResult.GetProperty("outcome").GetString()!;
    // Original result passed the M06 owned terminal validator before this token existed.
    public bool OriginalGoalSatisfied => OriginalOutcome == "Passed";
}

/// <summary>Finite local store. Its independent control index pins publication; payload checksums alone grant no authority.</summary>
public sealed class TraceArtifactStore
{
    private const int MaxStore = 33554432, MaxEntries = 16, MaxOperationMs = 5000;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly string[] PayloadFiles = ["archive.json", "map.json", "manifest.json", "receipt.json", "original-result.json", "original-inputs.json"];
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    private readonly TraceStoreOptions options;
    private readonly string root;

    public TraceArtifactStore(TraceStoreOptions options)
    {
        this.options = options ?? throw new ArgumentNullException(nameof(options));
        if (!Path.IsPathFullyQualified(options.Root) || options.OriginAuthority is null || options.Clock is null || !Enum.IsDefined(options.Qualification)) throw Error("Configuration", "Explicit trusted local trace configuration required.");
        root = Path.GetFullPath(options.Root); // No store/source access or initialization in construction/discovery.
    }

    public TraceDocument Capabilities()
    {
        var data = JsonNode.Parse(TraceWire.Capabilities().Json)!.AsObject(); data.Remove("recordIntegrity");
        foreach (var operation in data["operations"]!.AsArray()) if (operation!["name"]!.GetValue<string>() == "inspect") operation["supported"] = true;
        data["description"] = "Configured owned closure inspection; current-source admission happens only during explicit operations. Capture/query/context/export are not yet configured.";
        return TraceWire.Parse(CanonicalJson.Seal(CanonicalJson.Parse(data.ToJsonString())));
    }

    public TraceOwnedSnapshot Publish(TracePublication publication, CancellationToken cancellationToken = default)
        => Controlled(() => PublishCore(publication, cancellationToken));

    private TraceOwnedSnapshot PublishCore(TracePublication publication, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(publication);
        var budget = new Budget(cancellationToken);
        var current = options.OriginAuthority.Read(publication.Origin.Key, publication.CapturePolicy, cancellationToken); budget.Check();
        SameOrigin(publication.Origin, current);
        var actualMap = options.OriginAuthority.BuildCurrentMap(current, cancellationToken); budget.Check();
        if (actualMap.Identity != publication.Map.Identity) throw Error("SourceMapMismatch", "Draft map differs from actual current verified model/source.", TraceOperationResult.Stale);
        ValidatePayloads(current, publication.Archive, publication.Map);
        if (CanonicalJson.Hash(publication.CapturePolicy) != current.Identity.GetProperty("traceCapturePolicyHash").GetString()) throw Error("PolicyIdentity", "Capture policy differs from original draft.", TraceOperationResult.ForeignContext);

        EnsureRoot(); using var held = Lock(true, budget);
        var state = File.Exists(Path.Combine(root, "store.json")) ? ReadState() : Initialize(current.OwnerId);
        if (state.OriginOwnerId != current.OwnerId) throw Error("ForeignStore", "Trace resource is bound to a different original store.", TraceOperationResult.ForeignContext);
        foreach (string child in new[] { "objects", "staging" }) { string path = Path.Combine(root, child); TraceFileBoundary.RejectLinks(path); Directory.CreateDirectory(path); }
        ValidateCapturePolicy(publication.Archive, publication.Map, publication.CapturePolicy);
        foreach (var old in state.Entries)
        {
            if (old.OriginPublication != current.PublicationIdentity) continue;
            // Idempotence compares real immutable content, not a caller-supplied filename/key.
            var existing = OpenLocked(state, old, TraceInspectionMode.CurrentCatalogVerified, budget);
            if (existing.Archive.Identity == publication.Archive.Identity && existing.Map.Identity == publication.Map.Identity && CanonicalJson.Canonical(existing.Manifest.Data.GetProperty("capturePolicy")) == CanonicalJson.Canonical(publication.CapturePolicy)) return existing;
        }
        if (state.Entries.Count >= MaxEntries) throw Error("RetentionLimit", "Retained trace count reached; cleanup is explicit.", TraceOperationResult.ResourceLimit);
        DateTimeOffset now = options.Clock.GetUtcNow().ToUniversalTime(), expiry = current.ExpiresUtc < now.AddHours(24) ? current.ExpiresUtc : now.AddHours(24);
        if (expiry <= now) throw Error("Expired", "Original retained run has expired.", TraceOperationResult.Unavailable);
        var payload = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["archive.json"] = Utf8.GetBytes(publication.Archive.Json), ["map.json"] = Utf8.GetBytes(publication.Map.Json),
            ["original-result.json"] = Utf8.GetBytes(CanonicalJson.Canonical(current.OriginalResult)), ["original-inputs.json"] = Utf8.GetBytes(CanonicalJson.Canonical(current.OriginalInputs))
        };
        var archiveRef = Reference("nativeArchive", payload["archive.json"]); var mapRef = Reference("sourceInstanceMap", payload["map.json"]);
        var resultRef = Reference("originalRunResult", payload["original-result.json"]); var inputsRef = Reference("originalInputs", payload["original-inputs.json"]);
        var manifest = TraceWire.Create(new { schema = "chdl.trace.manifest.v1", identity = current.Identity, capture = publication.Archive.Data.GetProperty("capture"), capturePolicy = publication.CapturePolicy,
            nativeArchive = archiveRef, sourceInstanceMap = mapRef, originalRunResult = resultRef, originalInputs = inputsRef });
        payload["manifest.json"] = Utf8.GetBytes(manifest.Json);
        bool goal = !publication.CapturePolicy.GetProperty("required").GetBoolean() || publication.Archive.Data.GetProperty("capture").GetProperty("state").GetString() == "Complete";
        var receipt = TraceWire.Create(new { schema = "chdl.trace.receipt.v1", identity = current.Identity, manifest = Reference("manifest", payload["manifest.json"]), originalRunResult = resultRef,
            artifactGoalSatisfied = goal, publishedUtc = now.ToString("O", CultureInfo.InvariantCulture), expiresUtc = expiry.ToString("O", CultureInfo.InvariantCulture) });
        payload["receipt.json"] = Utf8.GetBytes(receipt.Json);
        var entry = new CommitEntry { ReceiptId = receipt.Identity, ManifestId = manifest.Identity, RunId = current.Key.RunId, AttemptId = current.Key.AttemptId,
            RequestIdentity = current.Key.RequestIdentity, OriginPublication = current.PublicationIdentity, ExpiresUtcTicks = expiry.UtcTicks };
        state.Entries.Add(entry);
        byte[] index = Wrap(state);
        if (index.Length > 65536 || Footprint(budget) + payload.Values.Sum(p => (long)p.Length) + index.Length > MaxStore) throw Error("StoreBudget", "Composed retained/staging/index byte reserve exceeds store policy.", TraceOperationResult.ResourceLimit);
        string stage = Path.Combine(root, "staging", Guid.NewGuid().ToString("N")), final = ObjectDirectory(receipt.Identity);
        Directory.CreateDirectory(stage); bool staged = true;
        try
        {
            foreach (var pair in payload) { budget.Check(); WriteNew(Path.Combine(stage, pair.Key), pair.Value); }
            // Recheck the original terminal commitment immediately before publication. Cleanup/expiry cannot become cached success.
            var checkedOrigin = options.OriginAuthority.Read(current.Key, publication.CapturePolicy, cancellationToken); budget.Check(); SameOrigin(current, checkedOrigin);
            TraceFileBoundary.RejectLinks(final);
            if (Directory.Exists(final)) throw Error("UnpublishedCollision", "An existing uncommitted candidate requires explicit recovery.", TraceOperationResult.Incomplete);
            Directory.Move(stage, final); staged = false;
            if (options.Qualification == TraceStoreQualification.InterruptBeforeCommit) throw Error("InterruptedPublication", "Qualification interruption before the owned control-index commit.", TraceOperationResult.Incomplete);
            budget.Check(); WriteIndex(index); // Sole trusted publication point. A complete directory alone is not published.
            return new(current, publication.Archive, publication.Map, manifest, receipt, TraceInspectionMode.CurrentCatalogVerified);
        }
        finally { if (staged && Directory.Exists(stage)) DeleteKnownDirectory(stage); }
    }

    public TraceOwnedSnapshot Open(string receiptId, TraceInspectionMode sourceMode = TraceInspectionMode.CurrentCatalogVerified, CancellationToken cancellationToken = default)
        => Controlled(() => OpenCore(receiptId, sourceMode, cancellationToken));

    public IReadOnlyList<string> ReceiptsForRun(TraceRunKey key,CancellationToken cancellationToken=default)
        => Controlled(() =>
        {
            if(!Directory.Exists(root))return (IReadOnlyList<string>)Array.Empty<string>();
            var budget=new Budget(cancellationToken);using var held=Lock(false,budget);var state=ReadState();
            return Array.AsReadOnly(state.Entries.Where(e=>e.RunId==key.RunId&&e.AttemptId==key.AttemptId&&e.RequestIdentity==key.RequestIdentity).Select(e=>e.ReceiptId).ToArray());
        });
    public IReadOnlyList<string> CleanupRun(TraceRunKey key,CancellationToken cancellationToken=default)
        => CleanupWhere(e=>e.RunId==key.RunId&&e.AttemptId==key.AttemptId&&e.RequestIdentity==key.RequestIdentity,cancellationToken);
    public IReadOnlyList<string> CleanupExpired(CancellationToken cancellationToken=default)
        => CleanupWhere(e=>e.ExpiresUtcTicks<=options.Clock.GetUtcNow().UtcTicks,cancellationToken);
    private IReadOnlyList<string> CleanupWhere(Func<CommitEntry,bool> select,CancellationToken token)
        => Controlled(() =>
        {
            TraceFileBoundary.RejectLinks(root);if(!Directory.Exists(root))return (IReadOnlyList<string>)Array.Empty<string>();
            var budget=new Budget(token);using var held=Lock(false,budget);var state=ReadState();var selected=state.Entries.Where(select).ToArray();
            foreach(var entry in selected)
            {
                budget.Check();string directory=ObjectDirectory(entry.ReceiptId);TraceFileBoundary.RejectLinks(directory);
                if(!Directory.Exists(directory))continue;
                foreach(string file in Directory.EnumerateFileSystemEntries(directory)){TraceFileBoundary.RejectLinks(file);if(!File.Exists(file)||!PayloadFiles.Contains(Path.GetFileName(file),StringComparer.Ordinal))throw Error("RecoveryRequired","Unknown owned payload state is preserved; cleanup was not applied.",TraceOperationResult.Incomplete);}
            }
            if(selected.Length==0)return (IReadOnlyList<string>)Array.Empty<string>();
            var ids=selected.Select(e=>e.ReceiptId).ToHashSet(StringComparer.Ordinal);state.Entries.RemoveAll(e=>ids.Contains(e.ReceiptId));budget.Check();WriteIndex(Wrap(state)); // Revoke trusted references before deletion.
            foreach(var entry in selected){budget.Check();string directory=ObjectDirectory(entry.ReceiptId);if(Directory.Exists(directory))DeleteKnownDirectory(directory);}
            return Array.AsReadOnly(selected.Select(e=>e.ReceiptId).ToArray());
        });

    private TraceOwnedSnapshot OpenCore(string receiptId, TraceInspectionMode sourceMode, CancellationToken cancellationToken)
    {
        if (!TraceWire.IsHash(receiptId) || !Enum.IsDefined(sourceMode)) throw Error("ArtifactSelector", "Admitted immutable receipt ID/source mode required.");
        var budget = new Budget(cancellationToken); using var held = Lock(false, budget); var state = ReadState();
        var entry = state.Entries.SingleOrDefault(e => e.ReceiptId == receiptId) ?? throw Error("NotFound", "Receipt is not published in this owned resource.", TraceOperationResult.NotFound);
        return OpenLocked(state, entry, sourceMode, budget);
    }

    private TraceOwnedSnapshot OpenLocked(StoreState state, CommitEntry entry, TraceInspectionMode mode, Budget budget)
    {
        budget.Check();
        if (entry.ExpiresUtcTicks <= options.Clock.GetUtcNow().UtcTicks) throw Error("Expired", "Owned trace or original lifetime has expired.", TraceOperationResult.Unavailable);
        string directory = ObjectDirectory(entry.ReceiptId); TraceFileBoundary.RejectLinks(directory);
        var receipt = ReadDocument(directory, "receipt.json", entry.ReceiptId, 32768, "chdl.trace.receipt.v1");
        if (DateTimeOffset.ParseExact(receipt.Data.GetProperty("expiresUtc").GetString()!, "O", CultureInfo.InvariantCulture).UtcTicks != entry.ExpiresUtcTicks) throw Error("ExpiryCommitment", "Receipt lifetime differs from owned publication index.", TraceOperationResult.IntegrityMismatch);
        var manifestRef = receipt.Data.GetProperty("manifest");
        if (manifestRef.GetProperty("sha256").GetString() != entry.ManifestId) throw Error("ManifestCommitment", "Manifest differs from the independent owned publication index.", TraceOperationResult.IntegrityMismatch);
        var manifest = ReadReference(directory, "manifest.json", manifestRef, 65536, "chdl.trace.manifest.v1"); budget.Check();
        var archive = ReadReference(directory, "archive.json", manifest.Data.GetProperty("nativeArchive"), 1048576, "chdl.trace.archive.v1");
        var map = ReadReference(directory, "map.json", manifest.Data.GetProperty("sourceInstanceMap"), 262144, "chdl.trace.map.v1");
        var originalResult = ReadBytesReference(directory, "original-result.json", manifest.Data.GetProperty("originalRunResult"), 1048576);
        var originalInputs = ReadBytesReference(directory, "original-inputs.json", manifest.Data.GetProperty("originalInputs"), 1048576); budget.Check();
        var origin = options.OriginAuthority.Read(new(entry.RunId, entry.AttemptId, entry.RequestIdentity), manifest.Data.GetProperty("capturePolicy"), budget.Token); budget.Check();
        if (origin.OwnerId != state.OriginOwnerId || origin.PublicationIdentity != entry.OriginPublication || origin.ExpiresUtc.UtcTicks < entry.ExpiresUtcTicks ||
            !originalResult.AsSpan().SequenceEqual(Utf8.GetBytes(CanonicalJson.Canonical(origin.OriginalResult))) || !originalInputs.AsSpan().SequenceEqual(Utf8.GetBytes(CanonicalJson.Canonical(origin.OriginalInputs))))
            throw Error("OriginalCommitment", "Stored payloads or receipt differ from the actual owned terminal run/input commitment.", TraceOperationResult.ForeignContext);
        ValidatePayloads(origin, archive, map);
        ValidateCapturePolicy(archive, map, manifest.Data.GetProperty("capturePolicy"));
        foreach (var doc in new[] { manifest, receipt }) if (CanonicalJson.Canonical(doc.Data.GetProperty("identity")) != CanonicalJson.Canonical(origin.Identity)) throw Error("Identity", "Manifest/receipt run/design/source/tool identity differs.", TraceOperationResult.ForeignContext);
        if (CanonicalJson.Canonical(manifest.Data.GetProperty("capture")) != CanonicalJson.Canonical(archive.Data.GetProperty("capture")) ||
            CanonicalJson.Canonical(receipt.Data.GetProperty("originalRunResult")) != CanonicalJson.Canonical(manifest.Data.GetProperty("originalRunResult"))) throw Error("Closure", "Manifest/receipt payload graph contradicts.", TraceOperationResult.IntegrityMismatch);
        bool goal = !manifest.Data.GetProperty("capturePolicy").GetProperty("required").GetBoolean() || archive.Data.GetProperty("capture").GetProperty("state").GetString() == "Complete";
        if (goal != receipt.Data.GetProperty("artifactGoalSatisfied").GetBoolean()) throw Error("ArtifactGoal", "Artifact goal contradicts required capture completeness.", TraceOperationResult.IntegrityMismatch);
        if (mode == TraceInspectionMode.CurrentCatalogVerified)
        {
            var actual = options.OriginAuthority.BuildCurrentMap(origin, budget.Token); budget.Check();
            if (actual.Identity != map.Identity) throw Error("CurrentSourceStale", "Current source/design map differs from captured admitted identity.", TraceOperationResult.Stale);
        }
        budget.Check(); return new(origin, archive, map, manifest, receipt, mode);
    }

    private static void SameOrigin(TraceOrigin expected, TraceOrigin current)
    {
        if (expected.OwnerId != current.OwnerId || expected.Key != current.Key || expected.PublicationIdentity != current.PublicationIdentity || CanonicalJson.Canonical(expected.Identity) != CanonicalJson.Canonical(current.Identity))
            throw Error("OriginalChanged", "Original owned run/attempt/result/input commitment changed.", TraceOperationResult.ForeignContext);
    }

    private static void ValidatePayloads(TraceOrigin origin, TraceDocument archive, TraceDocument map)
    {
        if (archive.Schema != "chdl.trace.archive.v1" || map.Schema != "chdl.trace.map.v1") throw Error("Schema", "Admitted native archive/map required.");
        foreach (var doc in new[] { archive, map }) if (CanonicalJson.Canonical(doc.Data.GetProperty("identity")) != CanonicalJson.Canonical(origin.Identity)) throw Error("PayloadIdentity", "Archive/map does not belong to the exact admitted origin.", TraceOperationResult.ForeignContext);
        var signals = map.Data.GetProperty("signals").EnumerateArray().ToDictionary(s => s.GetProperty("storageId").GetString()!, StringComparer.Ordinal);
        var ordinal = signals.Keys.OrderBy(s => s, StringComparer.Ordinal).Select((s, i) => (s, i)).ToDictionary(x => x.s, x => x.i, StringComparer.Ordinal);
        foreach (var id in archive.Data.GetProperty("capture").GetProperty("signalIds").EnumerateArray()) if (!signals.ContainsKey(id.GetString()!)) throw Error("SignalIdentity", "Captured logical storage is not in admitted map.", TraceOperationResult.ForeignContext);
        foreach (var frame in archive.Data.GetProperty("frames").EnumerateArray()) foreach (var sample in frame.GetProperty("samples").EnumerateArray())
        {
            if (!signals.TryGetValue(sample.GetProperty("storageId").GetString()!, out var signal)) throw Error("SignalIdentity", "Native sample is foreign to map.", TraceOperationResult.ForeignContext);
            if (sample.GetProperty("sampleOrdinal").GetInt32() != ordinal[sample.GetProperty("storageId").GetString()!]) throw Error("SampleAddress", "Captured sample lost its original native storage ordinal.", TraceOperationResult.ForeignContext);
            var type = signal.GetProperty("type"); var value = sample.GetProperty("value");
            foreach (string field in new[] { "width", "signed", "domain" }) if (CanonicalJson.Canonical(type.GetProperty(field)) != CanonicalJson.Canonical(value.GetProperty(field))) throw Error("SignalType", "Native sample type differs from actual admitted storage.", TraceOperationResult.ForeignContext);
        }
    }

    private static void ValidateCapturePolicy(TraceDocument archive, TraceDocument map, JsonElement policy)
    {
        var requested = policy.GetProperty("signalIds").EnumerateArray().Select(s => s.GetString()!).OrderBy(s => s, StringComparer.Ordinal).ToArray();
        var mapped = map.Data.GetProperty("signals").EnumerateArray().Select(s => s.GetProperty("storageId").GetString()!).ToHashSet(StringComparer.Ordinal);
        if (requested.Any(s => !mapped.Contains(s))) throw Error("CaptureSelection", "Capture policy contains foreign storage.", TraceOperationResult.ForeignContext);
        var c = archive.Data.GetProperty("capture");
        var captured = c.GetProperty("signalIds").EnumerateArray().Select(s => s.GetString()!).OrderBy(s => s, StringComparer.Ordinal).ToArray();
        if (captured.Any(s => !requested.Contains(s, StringComparer.Ordinal)) || c.GetProperty("state").GetString() == "Complete" && !requested.SequenceEqual(captured)) throw Error("CaptureSelection", "Capture completeness does not cover the requested logical signals.", TraceOperationResult.Incomplete);
        var phases = policy.GetProperty("phases").EnumerateArray().Select(p => p.GetString()!).ToHashSet(StringComparer.Ordinal);
        if (phases.Count > 0 && archive.Data.GetProperty("frames").EnumerateArray().Any(f => !phases.Contains(f.GetProperty("phase").GetString()!))) throw Error("CaptureSelection", "Archive contains a phase outside declared capture policy.", TraceOperationResult.Incomplete);
    }

    private void EnsureRoot()
    {
        TraceFileBoundary.RejectLinks(root);
        if (File.Exists(root)) throw Error("ResourcePath", "Trace resource is not a directory.", TraceOperationResult.ForeignContext);
        if (Directory.Exists(root) && !File.Exists(Path.Combine(root, "store.json")) && Directory.EnumerateFileSystemEntries(root).Any(p => Path.GetFileName(p) != ".lock" || !File.Exists(p) || new FileInfo(p).Length != 0))
            throw Error("UnownedDirectory", "An existing nonempty directory cannot become a trace store.", TraceOperationResult.ForeignContext);
        Directory.CreateDirectory(root);
    }
    private StoreState Initialize(Guid owner)
    {
        if (Directory.EnumerateFileSystemEntries(root).Any(p => Path.GetFileName(p) != ".lock")) throw Error("UnownedDirectory", "An existing nonempty directory cannot become a trace store.", TraceOperationResult.ForeignContext);
        var state = new StoreState { StoreId = Guid.NewGuid(), OriginOwnerId = owner, ResourceBinding = Hash(Utf8.GetBytes(root)) };
        WriteIndex(Wrap(state)); Directory.CreateDirectory(Path.Combine(root, "objects")); Directory.CreateDirectory(Path.Combine(root, "staging")); return state;
    }
    private FileStream Lock(bool create, Budget budget)
    {
        TraceFileBoundary.RejectLinks(root); string path = Path.Combine(root, ".lock"); TraceFileBoundary.RejectLinks(path);
        if (!create && (!Directory.Exists(root) || !File.Exists(path) || !File.Exists(Path.Combine(root, "store.json")))) throw Error("Unavailable", "Owned trace resource is absent/unpublished.", TraceOperationResult.Unavailable);
        while (true)
        {
            budget.Check();
            try { return new FileStream(path, create ? FileMode.OpenOrCreate : FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { Thread.Sleep(10); }
        }
    }
    // Existing random control resource ID is private to the owned local root, not a portable payload identity.
    // Cursor authentication is read-only and survives a fresh client process; it grants no artifact authority.
    internal string CursorAuthentication(JsonElement descriptor, CancellationToken token)
        => Controlled(() =>
        {
            var budget = new Budget(token); using var held = Lock(false, budget); var state = ReadState(); budget.Check();
            byte[] bytes = Utf8.GetBytes(CanonicalJson.Canonical(descriptor));
            if (bytes.Length > 2048) throw Error("CursorLimit", "Cursor descriptor exceeds its finite budget.", TraceOperationResult.ResourceLimit);
            return Convert.ToHexString(HMACSHA256.HashData(state.StoreId.ToByteArray(), bytes)).ToLowerInvariant();
        });

    private StoreState ReadState()
    {
        var value = CanonicalJson.Parse(ReadBounded(Path.Combine(root, "store.json"), 65536), 65536); CanonicalJson.VerifyIntegrity(value);
        if (value.ValueKind != JsonValueKind.Object || value.EnumerateObject().Count() != 3 || value.GetProperty("schema").GetString() != "chdl.trace.local-store.v1") throw Error("StoreVersion", "Unsupported owned trace control format.", TraceOperationResult.Unsupported);
        var payload = value.GetProperty("payload");
        string[] fields = ["version", "storeId", "originOwnerId", "resourceBinding", "entries"];
        if (payload.ValueKind != JsonValueKind.Object || payload.EnumerateObject().Count() != fields.Length || fields.Any(f => !payload.TryGetProperty(f, out _)) || payload.GetProperty("entries").ValueKind != JsonValueKind.Array) throw Error("StoreState", "Complete owned control fields required.", TraceOperationResult.IntegrityMismatch);
        string[] entryFields = ["receiptId", "manifestId", "runId", "attemptId", "requestIdentity", "originPublication", "expiresUtcTicks"];
        foreach (var entry in payload.GetProperty("entries").EnumerateArray()) if (entry.ValueKind != JsonValueKind.Object || entry.EnumerateObject().Count() != entryFields.Length || entryFields.Any(f => !entry.TryGetProperty(f, out _))) throw Error("StoreState", "Complete owned entry fields required.", TraceOperationResult.IntegrityMismatch);
        var state = JsonSerializer.Deserialize<StoreState>(value.GetProperty("payload").GetRawText(), Json) ?? throw Error("StoreState", "Owned control state absent.");
        if (state.Version != 1) throw Error("StoreVersion", "Unsupported owned trace control version.", TraceOperationResult.Unsupported);
        if (state.StoreId == Guid.Empty || state.OriginOwnerId == Guid.Empty || state.ResourceBinding != Hash(Utf8.GetBytes(root))) throw Error("ForeignStore", "Owned trace resource/physical binding differs from trusted configuration.", TraceOperationResult.ForeignContext);
        if (state.Entries.Count > MaxEntries || state.Entries.Select(e => e.ReceiptId).Distinct(StringComparer.Ordinal).Count() != state.Entries.Count || state.Entries.Any(e => !TraceWire.IsHash(e.ReceiptId) || !TraceWire.IsHash(e.ManifestId) || !TraceWire.IsHash(e.RequestIdentity) || !TraceWire.IsHash(e.OriginPublication) || e.RunId == Guid.Empty || e.AttemptId == Guid.Empty || e.ExpiresUtcTicks < 1 || e.ExpiresUtcTicks > DateTime.MaxValue.Ticks)) throw Error("StoreState", "Owned control identities/count/lifetime are malformed.", TraceOperationResult.IntegrityMismatch);
        return state;
    }
    private string ObjectDirectory(string id)
    {
        if (!TraceWire.IsHash(id)) throw Error("ArtifactSelector", "Exact content-bound object identity required.");
        return Path.Combine(root, "objects", id);
    }
    private static object Reference(string kind, byte[] data) => new { kind, id = Hash(data), sha256 = Hash(data), byteLength = data.Length };
    private TraceDocument ReadReference(string directory, string file, JsonElement reference, int limit, string schema)
    {
        byte[] bytes = ReadBytesReference(directory, file, reference, limit); var document = TraceWire.Parse(bytes);
        if (document.Schema != schema) throw Error("SchemaVersion", "Referenced schema differs from its graph edge.", TraceOperationResult.Unsupported);
        return document;
    }
    private TraceDocument ReadDocument(string directory, string file, string hash, int limit, string schema)
    {
        var bytes = ReadBounded(Path.Combine(directory, file), limit);
        if (Hash(bytes) != hash) throw Error("OwnedCommitment", "Receipt bytes differ from independent owned index.", TraceOperationResult.IntegrityMismatch);
        var document = TraceWire.Parse(bytes);
        if (document.Schema != schema) throw Error("SchemaVersion", "Receipt schema unsupported.", TraceOperationResult.Unsupported);
        return document;
    }
    private static byte[] ReadBytesReference(string directory, string file, JsonElement reference, int limit)
    {
        int count = reference.GetProperty("byteLength").GetInt32();
        if (count < 1 || count > limit || reference.GetProperty("id").GetString() != reference.GetProperty("sha256").GetString()) throw Error("ReferenceBudget", "Content-addressed reference identity/byte budget differs.", TraceOperationResult.IntegrityMismatch);
        byte[] bytes = ReadBounded(Path.Combine(directory, file), limit);
        if (bytes.Length != count || Hash(bytes) != reference.GetProperty("sha256").GetString()) throw Error("ReferenceIntegrity", "Referenced payload is missing/truncated/changed.", TraceOperationResult.IntegrityMismatch);
        return bytes;
    }
    private static byte[] ReadBounded(string path, int limit)
    {
        TraceFileBoundary.RejectLinks(path);
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length > limit) throw Error("PayloadLimit", "Owned file exceeds declared budget.", TraceOperationResult.ResourceLimit);
            using var data = new MemoryStream(); byte[] buffer = new byte[8192]; int count;
            while ((count = file.Read(buffer)) > 0) { if (count > limit - data.Length) throw Error("PayloadLimit", "Owned file grew beyond budget.", TraceOperationResult.ResourceLimit); data.Write(buffer, 0, count); }
            TraceFileBoundary.RejectLinks(path); return data.ToArray();
        }
        catch (IOException) { throw Error("PayloadUnavailable", "Owned payload is missing/inaccessible.", TraceOperationResult.Unavailable); }
    }
    private static void WriteNew(string path, byte[] bytes)
    { TraceFileBoundary.RejectLinks(path); using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None); file.Write(bytes); file.Flush(true); }
    private void WriteIndex(byte[] bytes)
    {
        if (bytes.Length > 65536) throw Error("IndexBudget", "Owned control index exceeds budget.", TraceOperationResult.ResourceLimit);
        string target = Path.Combine(root, "store.json"), stage = target + ".tmp." + Guid.NewGuid().ToString("N");
        TraceFileBoundary.RejectLinks(target);
        try { WriteNew(stage, bytes); File.Move(stage, target, true); }
        finally { if (File.Exists(stage)) File.Delete(stage); }
    }
    private static byte[] Wrap(StoreState state) => Utf8.GetBytes(CanonicalJson.Canonical(CanonicalJson.Seal(CanonicalJson.Parse(JsonSerializer.Serialize(new { schema = "chdl.trace.local-store.v1", payload = state }, Json)))));
    private long Footprint(Budget budget)
    {
        long total = 0; int directories = 0;
        foreach (string path in Directory.EnumerateFileSystemEntries(root))
        {
            budget.Check(); TraceFileBoundary.RejectLinks(path); string name = Path.GetFileName(path);
            if (name is ".lock" or "store.json") { if (!File.Exists(path)) throw Error("StoreState", "Unexpected control directory."); total += new FileInfo(path).Length; continue; }
            if (name is not ("objects" or "staging") || !Directory.Exists(path)) throw Error("UnknownOwnedState", "Unknown root state is preserved for explicit recovery.", TraceOperationResult.Incomplete);
            foreach (string directory in Directory.EnumerateFileSystemEntries(path))
            {
                budget.Check(); TraceFileBoundary.RejectLinks(directory);
                if (++directories > MaxEntries * 2 || !Directory.Exists(directory) || name == "objects" && !TraceWire.IsHash(Path.GetFileName(directory)) || name == "staging" && !Guid.TryParseExact(Path.GetFileName(directory), "N", out _)) throw Error("StoreBudget", "Unknown/excess candidate directories require explicit recovery.", TraceOperationResult.ResourceLimit);
                foreach (string file in Directory.EnumerateFileSystemEntries(directory))
                {
                    budget.Check(); TraceFileBoundary.RejectLinks(file);
                    if (!File.Exists(file) || !PayloadFiles.Contains(Path.GetFileName(file), StringComparer.Ordinal)) throw Error("UnknownOwnedState", "Unknown candidate state is preserved.", TraceOperationResult.Incomplete);
                    total += new FileInfo(file).Length;
                    if (total > MaxStore) throw Error("StoreBudget", "Retained owned bytes exceed policy.", TraceOperationResult.ResourceLimit);
                }
            }
        }
        return total;
    }
    private static void DeleteKnownDirectory(string path)
    {
        TraceFileBoundary.RejectLinks(path); var files = Directory.EnumerateFileSystemEntries(path).Take(PayloadFiles.Length+1).ToArray();
        if (files.Any(p => !File.Exists(p) || !PayloadFiles.Contains(Path.GetFileName(p), StringComparer.Ordinal))) throw Error("RecoveryRequired", "Unexpected stage content is retained for recovery.", TraceOperationResult.Incomplete);
        foreach (var file in files) { TraceFileBoundary.RejectLinks(file); File.Delete(file); } Directory.Delete(path);
    }
    private static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
    private static TraceContractException Error(string code, string message, TraceOperationResult outcome = TraceOperationResult.InvalidRequest) => new(code, message, outcome);
    private static T Controlled<T>(Func<T> operation)
    {
        try { return operation(); }
        catch (TraceContractException) { throw; }
        catch (OperationCanceledException) { throw Error("Canceled", "Owned trace operation canceled.", TraceOperationResult.Canceled); }
        catch (ProtocolContractException e) { throw Error(e.Code, "Owned record validation failed: " + e.Message, e.Code == "PayloadLimit" ? TraceOperationResult.ResourceLimit : TraceOperationResult.IntegrityMismatch); }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException or FormatException)
        { throw Error("CorruptOwnedState", "Owned control/payload metadata is malformed.", TraceOperationResult.IntegrityMismatch); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { throw Error("ResourceUnavailable", "Owned resource operation could not complete.", TraceOperationResult.Unavailable); }
    }
    private sealed class Budget(CancellationToken token)
    {
        private readonly Stopwatch clock = Stopwatch.StartNew();
        internal CancellationToken Token => token;
        internal void Check()
        {
            if (token.IsCancellationRequested) throw Error("Canceled", "Owned trace operation canceled.", TraceOperationResult.Canceled);
            if (clock.ElapsedMilliseconds >= MaxOperationMs) throw Error("Deadline", "Owned trace operation exceeded its finite budget.", TraceOperationResult.ResourceLimit);
        }
    }
    private sealed class StoreState
    {
        public int Version { get; set; } = 1;
        public Guid StoreId { get; set; }
        public Guid OriginOwnerId { get; set; }
        public string ResourceBinding { get; set; } = "";
        public List<CommitEntry> Entries { get; set; } = [];
    }
    private sealed class CommitEntry
    {
        public string ReceiptId { get; set; } = "";
        public string ManifestId { get; set; } = "";
        public Guid RunId { get; set; }
        public Guid AttemptId { get; set; }
        public string RequestIdentity { get; set; } = "";
        public string OriginPublication { get; set; } = "";
        public long ExpiresUtcTicks { get; set; }
    }
}
