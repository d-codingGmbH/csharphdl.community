using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CSharpHDL.Protocol;
using CSharpHDL.Traces;

namespace CSharpHDL.Traces.Mixed;

public sealed record MixedPublication(string Schema, string ArtifactId, string PayloadSha256,
    long PayloadBytes, MixedOrigin Origin, string ProfileSha256);
public sealed record MixedTraceCoverage(string Profile, string ArtifactId, MixedOrigin Origin, string FromTimeFs,
    string ToTimeFs, bool Complete, IReadOnlyList<MixedSignal> Signals);

/// <summary>Owned local publication and read boundary for numerical and mixed trace artifacts.</summary>
public sealed class MixedTraceStore
{
    private const int MaximumEntries = 16;
    private const long MaximumStoreBytes = 33_554_432;
    private const string PublicationSchema = "chdl.trace.mixed.publication.v1";
    private readonly string root;
    private readonly Func<MixedOrigin> readCurrent;

    public MixedTraceStore(string root, Func<MixedOrigin> readCurrent)
    {
        TraceFileBoundary.RejectLinks(root);
        this.root = Path.GetFullPath(root);
        this.readCurrent = readCurrent ?? throw new ArgumentNullException(nameof(readCurrent));
    }

    public MixedPublication Publish(ReadOnlyMemory<byte> data, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var artifact = MixedArtifact.Read(data, token);
        MatchCurrent(artifact.Document.Origin, TraceInspectionMode.CurrentCatalogVerified, token);
        EnsureRoot();
        string gate = Path.Combine(root, "publication.lock");
        TraceFileBoundary.RejectLinks(gate);
        using var held = new FileStream(gate, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (File.Exists(PublicationPath(artifact.Identity)))
        {
            _ = Open(artifact.Identity, TraceInspectionMode.CurrentCatalogVerified, token);
            return ReadPublication(artifact.Identity);
        }
        var entries = Directory.EnumerateFiles(root, "*.receipt.json").Take(MaximumEntries).ToArray();
        byte[] bytes = Encoding.UTF8.GetBytes(CanonicalJson.Canonical(artifact.Data));
        if (entries.Length >= MaximumEntries || bytes.Length > MixedTraceWire.MaximumArtifactBytes ||
            Footprint() + bytes.Length + 4096 > MaximumStoreBytes)
            throw MixedTraceWire.Error("StoreBudget", "The owned trace store has reached its publication limit.", TraceOperationResult.ResourceLimit);
        byte[] secret = ReadOwner(create: true);
        string payload = PayloadPath(artifact.Identity);
        var receipt = new MixedPublication(PublicationSchema, artifact.Identity, Digest(bytes), bytes.Length,
            artifact.Document.Origin, artifact.Document.ProfileSha256);
        if (File.Exists(payload))
        {
            if (Digest(ReadBounded(payload, MixedTraceWire.MaximumArtifactBytes, token)) != receipt.PayloadSha256)
                throw MixedTraceWire.Error("Incomplete", "Uncommitted trace payload differs from the publication candidate.", TraceOperationResult.Incomplete);
        }
        else WriteAtomic(payload, bytes, token);
        var body = MixedTraceWire.Encode(receipt);
        string mac = Convert.ToHexStringLower(HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes(CanonicalJson.Canonical(body))));
        var envelope = MixedTraceWire.Encode(new ControlRecord(receipt, mac));
        MatchCurrent(artifact.Document.Origin, TraceInspectionMode.CurrentCatalogVerified, token);
        WriteAtomic(PublicationPath(artifact.Identity), Encoding.UTF8.GetBytes(CanonicalJson.Canonical(envelope)), token);
        return receipt;
    }

    public MixedTraceCoverage Describe(string id, CancellationToken token = default)
    {
        var artifact = Open(id, TraceInspectionMode.CurrentCatalogVerified, token);
        var document = artifact.Document;
        MatchCurrent(document.Origin, TraceInspectionMode.CurrentCatalogVerified, token);
        return new(document.Profile, artifact.Identity, document.Origin, document.FromTimeFs, document.ToTimeFs,
            document.Complete, document.Signals);
    }

    internal MixedArtifact Open(string id, TraceInspectionMode mode, CancellationToken token)
    {
        if (!MixedTraceWire.IsHash(id) || !Enum.IsDefined(mode))
            throw MixedTraceWire.Error("ArtifactSelector", "An exact owned artifact identity and source mode are required.");
        EnsureRoot();
        token.ThrowIfCancellationRequested();
        var receipt = ReadPublication(id);
        MatchCurrent(receipt.Origin, mode, token);
        byte[] payload = ReadBounded(PayloadPath(id), MixedTraceWire.MaximumArtifactBytes, token);
        if (payload.Length != receipt.PayloadBytes || Digest(payload) != receipt.PayloadSha256)
            throw MixedTraceWire.Error("PayloadCommitment", "Published trace bytes differ from their owned commitment.", TraceOperationResult.IntegrityMismatch);
        var artifact = MixedArtifact.Read(payload, token);
        if (artifact.Identity != id || artifact.Document.Origin != receipt.Origin || artifact.Document.ProfileSha256 != receipt.ProfileSha256)
            throw MixedTraceWire.Error("OriginCommitment", "Admitted trace origin differs from the owned publication.", TraceOperationResult.IntegrityMismatch);
        return artifact;
    }

    internal void MatchCurrent(MixedOrigin origin, TraceInspectionMode mode, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (mode == TraceInspectionMode.ArtifactBoundHistorical) return;
        MixedOrigin current = readCurrent();
        token.ThrowIfCancellationRequested();
        MixedTraceWire.ValidateOrigin(current);
        if (current != origin)
            throw MixedTraceWire.Error("Stale", "Current source, model or configuration differs from the publication.", TraceOperationResult.Stale);
    }

    internal byte[] CursorKey() => ReadOwner(create: false);

    private MixedPublication ReadPublication(string artifactId)
    {
        string path = PublicationPath(artifactId);
        TraceFileBoundary.RejectLinks(path);
        if (!File.Exists(path)) throw MixedTraceWire.Error("NotFound", "The artifact is absent from the owned publication index.", TraceOperationResult.NotFound);
        var (entry, _) = MixedTraceWire.Parse<ControlRecord>(ReadBounded(path, 4096), 4096, "PublicationShape");
        var receipt = entry.Receipt;
        if (receipt?.Schema != PublicationSchema || receipt.ArtifactId != artifactId ||
            receipt.ProfileSha256 != MixedTraceWire.ProfileSha256 && receipt.ProfileSha256 != MixedTraceWire.SolverProfileSha256 ||
            !MixedTraceWire.IsHash(receipt.PayloadSha256) || receipt.PayloadBytes is < 1 or > MixedTraceWire.MaximumArtifactBytes ||
            !MixedTraceWire.IsHash(entry.Mac))
            throw MixedTraceWire.Error("PublicationCommitment", "The publication index record is invalid.", TraceOperationResult.IntegrityMismatch);
        MixedTraceWire.ValidateOrigin(receipt.Origin);
        string canonical = CanonicalJson.Canonical(MixedTraceWire.Encode(receipt));
        if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(entry.Mac), HMACSHA256.HashData(ReadOwner(false), Encoding.UTF8.GetBytes(canonical))))
            throw MixedTraceWire.Error("PublicationCommitment", "The publication index commitment changed.", TraceOperationResult.IntegrityMismatch);
        return receipt;
    }

    private byte[] ReadOwner(bool create)
    {
        string path = Path.Combine(root, "owner.key");
        TraceFileBoundary.RejectLinks(path);
        if (!File.Exists(path) && create)
        {
            byte[] key = RandomNumberGenerator.GetBytes(32);
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            stream.Write(key);
            stream.Flush(flushToDisk: true);
        }
        if (!File.Exists(path)) throw MixedTraceWire.Error("StoreOwner", "The trace publication owner is unavailable.", TraceOperationResult.Unavailable);
        byte[] bytes = ReadBounded(path, 32);
        if (bytes.Length != 32) throw MixedTraceWire.Error("StoreOwner", "The exact trace owner identity is required.", TraceOperationResult.IntegrityMismatch);
        return bytes;
    }

    private long Footprint() => Directory.EnumerateFiles(root).Where(name => name.EndsWith(".receipt.json", StringComparison.Ordinal) ||
        name.EndsWith(".trace.json", StringComparison.Ordinal)).Take(2 * MaximumEntries + 1).Sum(path =>
    {
        TraceFileBoundary.RejectLinks(path);
        return new FileInfo(path).Length;
    });

    private void EnsureRoot()
    {
        TraceFileBoundary.RejectLinks(root);
        if (!Directory.Exists(root)) throw MixedTraceWire.Error("StoreRoot", "Use an explicitly configured existing private trace store.", TraceOperationResult.Unavailable);
    }

    internal static byte[] ReadBounded(string path, int cap, CancellationToken token = default)
    {
        TraceFileBoundary.RejectLinks(path);
        token.ThrowIfCancellationRequested();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        long length = stream.Length;
        if (length < 1 || length > cap) throw MixedTraceWire.Error("ResourceLimit", "Input exceeds its finite byte envelope.", TraceOperationResult.ResourceLimit);
        var bytes = new byte[(int)length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw MixedTraceWire.Error("Stale", "Input changed during its bounded read.", TraceOperationResult.Stale);
        token.ThrowIfCancellationRequested();
        return bytes;
    }

    private static void WriteAtomic(string path, byte[] bytes, CancellationToken token)
    {
        TraceFileBoundary.RejectLinks(path);
        string staged = path + "." + Guid.NewGuid().ToString("N") + ".pending";
        using (var stream = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            try { stream.Write(bytes); stream.Flush(flushToDisk: true); }
            catch { stream.Dispose(); File.Delete(staged); throw; }
        }
        try { token.ThrowIfCancellationRequested(); File.Move(staged, path); }
        finally { if (File.Exists(staged)) File.Delete(staged); }
    }

    private string PublicationPath(string id) => Path.Combine(root, id + ".receipt.json");
    private string PayloadPath(string id) => Path.Combine(root, id + ".trace.json");
    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private sealed record ControlRecord(MixedPublication Receipt, string Mac);
}
