using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CSharpHDL.Protocol;
using CSharpHDL.Traces;

namespace CSharpHDL.Services;

public sealed class ServiceTraceIndexOptions
{
    public required string Root { get; init; }
    public required string SourcePath { get; init; }
    public required string ExpectedTraceHash { get; init; }
    public string? ResourceId { get; init; }
    public string SourceGeneration { get; init; } = "1";
    public int MaxCacheBytes { get; init; } = 33554432;
    public int MaxReadBytes { get; init; } = 16777216;
    public long MaxStoreBytes { get; init; } = 12884901888;
    public int MaxIndexBytes { get; init; } = 67108864;
    public int MaxBuildSeconds { get; init; } = 180;
}
public sealed record ServiceTraceWindowRequest(string From, string To, IReadOnlyList<string> SignalIds,
    int Limit = 256, string? Cursor = null, bool CarryIn = false, string? InstanceId = null,
    string? ClockDomainId = null, string? Phase = null);
public sealed record ServiceTraceRecord(JsonElement Sample, string CanonicalCellId, string Role, string? EnumLabel);
public sealed record ServiceTraceWindow(string Integrity, string IndexIdentity, string TraceHash, string SourceGeneration,
    bool HasMore, string? Cursor, bool SelectionComplete, IReadOnlyList<ServiceTraceRecord> Records,
    long ReadBytes, long CacheBytes, int CacheHits, int CacheEvictions);

/// <summary>Owned streaming data index. Synthetic/imported recordings never gain native run authority.</summary>
public sealed partial class ServiceTraceIndex : IDisposable
{
    private sealed record Block(long Offset, int Bytes, ulong FirstOrdinal, int Count, string FirstTime, string LastTime,
        string Hash, long[] CarryBefore);
    private sealed record IndexBody(string Schema, string TraceHash, string SourceGeneration, long SourceBytes,
        long SourceWriteTicks, string HeaderJson, Block[] Blocks);
    private sealed record Ready(string Schema, string IndexIdentity, string TraceHash, string SourceGeneration);
    private sealed record ParsedBlock(ServiceTraceRow[] Rows, long Cost);
    private readonly ServiceTraceIndexOptions options;
    private readonly IndexBody body;
    private readonly ServiceContinuation continuations = new();
    private readonly Dictionary<string, (ParsedBlock Value, LinkedListNode<string> Node)> cache = new(StringComparer.Ordinal);
    private readonly LinkedList<string> lru = new();
    private readonly string tracePath, indexPath;
    private bool disposed;
    public string IndexIdentity { get; }
    public string TraceHash => body.TraceHash;
    public ulong Rows => Header.SampleCount;
    public long SourceBytes => body.SourceBytes;
    public ServiceTraceHeader Header { get; }
    public long CacheBytes { get; private set; }
    public int CacheHits { get; private set; }
    public int CacheEvictions { get; private set; }
    public long TotalReadBytes { get; private set; }
    public ServiceContext Context { get; }
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    private static readonly byte[] Newline = [10];
    private static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static void Need(bool value, string code, string message, TraceOperationResult result = TraceOperationResult.InvalidRequest)
        => ServiceWire.Require(value, code, message, result);

    private ServiceTraceIndex(ServiceTraceIndexOptions options, IndexBody body, string identity)
    {
        this.options = options; this.body = body; IndexIdentity = identity;
        tracePath = Path.Combine(options.Root, "committed", "trace.ndjson"); indexPath = Path.Combine(options.Root, "committed", "index.json");
        Header = ServiceTraceFormat.ParseHeader(Encoding.UTF8.GetBytes(body.HeaderJson));
        string sources = CanonicalJson.Hash(Header.Data.GetProperty("sources"));
        string geometry = CanonicalJson.Hash(JsonSerializer.SerializeToElement(new { indexIdentity = identity, instances = Header.Data.GetProperty("instances"), signals = Header.Data.GetProperty("signals") }));
        Context = new("m24-large-v1", new("recordings", options.ResourceId ?? Header.TraceId, identity, "recorded-data", body.TraceHash,
            sources, sources, body.SourceGeneration, null, null, body.TraceHash, Hash(Encoding.UTF8.GetBytes(body.HeaderJson)), geometry),
            "historical", new[] { "project.resolve", "source.resolve", "trace.open", "trace.window", "trace.validate" },
            new(MaxReadBytes: options.MaxReadBytes, MaxCacheBytes: Math.Max(1, options.MaxCacheBytes)));
        _ = ServiceWire.ContextJson(Context);
    }
    private static void ValidateOptions(ServiceTraceIndexOptions o)
    {
        if (o.ResourceId is not null) ServiceWire.RequireLogicalId(o.ResourceId);
        Need(Path.IsPathFullyQualified(o.Root) && Path.IsPathFullyQualified(o.SourcePath), "IndexConfiguration", "Trusted absolute index/source paths required.");
        TraceFileBoundary.RejectLinks(o.Root); TraceFileBoundary.RejectLinks(o.SourcePath);
        Need(o.ExpectedTraceHash.Length == 64 && o.ExpectedTraceHash.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') &&
            o.SourceGeneration.Length > 0 && o.SourceGeneration.All(char.IsAsciiDigit) && (o.SourceGeneration == "0" || o.SourceGeneration[0] != '0') && ulong.TryParse(o.SourceGeneration, out _),
            "IndexConfiguration", "Exact trace hash and canonical generation required.");
        Need(o.MaxCacheBytes is >= 1 and <= 33554432 && o.MaxReadBytes is >= 1 and <= 16777216 && o.MaxIndexBytes is >= 1 and <= 67108864 &&
            o.MaxStoreBytes is > 0 and <= 12884901888 && o.MaxBuildSeconds is >= 1 and <= 180, "IndexConfiguration", "Frozen index ceilings can only be lowered.");
    }
    public static ServiceTraceIndex Build(ServiceTraceIndexOptions options, CancellationToken cancellation = default, Action<long, ulong>? progress = null)
    {
        ValidateOptions(options); cancellation.ThrowIfCancellationRequested();
        Need(!Directory.Exists(options.Root) || !Directory.EnumerateFileSystemEntries(options.Root).Any(), "IndexExists", "A fresh empty store is required.");
        var source = new FileInfo(options.SourcePath);
        Need(source.Exists && source.Length is > 0 and <= 8589934592, "TraceSize", "Trace must fit the finite 8-GiB source envelope.", TraceOperationResult.ResourceLimit);
        Need(source.Length + 1048576 <= options.MaxStoreBytes, "StoreLimit", "Owned trace cannot fit the store.", TraceOperationResult.ResourceLimit);
        Directory.CreateDirectory(options.Root);
        string stage = Path.Combine(options.Root, ".staging-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(stage);
        string committed = Path.Combine(options.Root, "committed"); bool moved = false;
        var watch = Stopwatch.StartNew();
        using var allHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var rawBlock = new MemoryStream();
        var blocks = new List<Block>(); ServiceTraceHeader? header = null;
        long[] state = []; long[] before = []; ulong ordinal = 0; UInt128 previous = 0;
        long blockOffset = 0, bytesRead = 0; int count = 0; UInt128 first = 0, last = 0; string headerJson = "";
        void Check() { cancellation.ThrowIfCancellationRequested(); Need(watch.Elapsed.TotalSeconds <= options.MaxBuildSeconds, "IndexDeadline", "Index deadline exceeded.", TraceOperationResult.ResourceLimit); }
        void Flush()
        {
            if (count == 0) return;
            Need((long)(blocks.Count + 1) * (256 + state.Length * 24L) <= options.MaxIndexBytes, "IndexLimit", "Sparse index exceeds its byte envelope.", TraceOperationResult.ResourceLimit);
            blocks.Add(new(blockOffset, checked((int)rawBlock.Length), ordinal - (ulong)count, count,
                first.ToString(System.Globalization.CultureInfo.InvariantCulture), last.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Hash(rawBlock.GetBuffer().AsSpan(0, (int)rawBlock.Length)), before));
            rawBlock.SetLength(0); count = 0; progress?.Invoke(bytesRead, ordinal); Check();
        }
        try
        {
            using (var input = new FileStream(options.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1048576, FileOptions.SequentialScan))
            using (var output = new FileStream(Path.Combine(stage, "trace.ndjson"), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1048576))
            {
                Scan(input, (line, offset) =>
                {
                    Check();
                    if (header == null)
                    {
                        Need(line.Length + 1 <= 16384, "HeaderLimit", "Header exceeds 16 KiB including newline.", TraceOperationResult.ResourceLimit);
                        header = ServiceTraceFormat.ParseHeader(line); headerJson = Encoding.UTF8.GetString(line);
                        state = Enumerable.Repeat(-1L, header.Signals.Count * ServiceWire.Phases.Count).ToArray(); return;
                    }
                    Need(line.Length + 1 <= 4096, "SampleLimit", "Sample line exceeds 4 KiB.", TraceOperationResult.ResourceLimit);
                    var row = ServiceTraceFormat.ParseRow(line, header);
                    Need(row.Ordinal == ordinal && (ordinal == 0 || row.Time >= previous), "TraceOrder", "Contiguous ordinal and monotonic exact time required.");
                    Need(ordinal < header.SampleCount, "SampleCount", "More records than declared.");
                    if (count == 0) { blockOffset = offset; before = (long[])state.Clone(); first = row.Time; }
                    previous = row.Time; last = row.Time;
                    state[row.SignalIndex * ServiceWire.Phases.Count + PhaseIndex(row.Phase)] = checked((long)ordinal);
                    rawBlock.Write(line); rawBlock.WriteByte(10); count++; ordinal++;
                    if (count == 4096) Flush();
                }, chunk => { Need(bytesRead + chunk.Length <= source.Length, "TraceSize", "Input grew during indexing.", TraceOperationResult.Stale);
                    output.Write(chunk); allHash.AppendData(chunk); bytesRead += chunk.Length; Check(); });
                output.Flush(true);
            }
            Flush(); Check();
            Need(header != null && ordinal == header.SampleCount && ordinal > 0, "SampleCount", "Complete declared record count required.");
            string traceHash = Convert.ToHexStringLower(allHash.GetHashAndReset());
            Need(traceHash == options.ExpectedTraceHash, "TraceHash", "Complete source hash differs from registration.", TraceOperationResult.IntegrityMismatch);
            var owned = new FileInfo(Path.Combine(stage, "trace.ndjson"));
            var body = new IndexBody("chdl.services.index.v1", traceHash, options.SourceGeneration, owned.Length, owned.LastWriteTimeUtc.Ticks, headerJson, blocks.ToArray());
            byte[] index = JsonSerializer.SerializeToUtf8Bytes(body, Json);
            Need(index.Length <= options.MaxIndexBytes && owned.Length + index.Length + 4096 <= options.MaxStoreBytes,
                "StoreLimit", "Completed index/store exceeds its admitted envelope.", TraceOperationResult.ResourceLimit);
            File.WriteAllBytes(Path.Combine(stage, "index.json"), index); Check();
            string identity = Hash(index);
            Directory.Move(stage, committed); moved = true;
            string ready = Path.Combine(options.Root, "ready.json.partial");
            File.WriteAllBytes(ready, JsonSerializer.SerializeToUtf8Bytes(new Ready("chdl.services.index-ready.v1", identity, traceHash, options.SourceGeneration), Json));
            cancellation.ThrowIfCancellationRequested(); File.Move(ready, Path.Combine(options.Root, "ready.json"));
            return new(options, body, identity) { TotalReadBytes = bytesRead };
        }
        catch
        {
            if (Directory.Exists(stage)) Directory.Delete(stage, true);
            if (moved && !File.Exists(Path.Combine(options.Root, "ready.json")) && Directory.Exists(committed)) Directory.Delete(committed, true);
            File.Delete(Path.Combine(options.Root, "ready.json.partial")); throw;
        }
    }
    public static ServiceTraceIndex Open(ServiceTraceIndexOptions options)
    {
        ValidateOptions(options);
        string readyPath = Path.Combine(options.Root, "ready.json"), indexPath = Path.Combine(options.Root, "committed", "index.json");
        TraceFileBoundary.RejectLinks(readyPath); TraceFileBoundary.RejectLinks(indexPath);
        Need(File.Exists(readyPath) && new FileInfo(readyPath).Length <= 4096, "IndexNotReady", "No atomically published index is available.", TraceOperationResult.Incomplete);
        var readyBytes = ReadBounded(readyPath, 4096); _ = CanonicalJson.Parse(readyBytes, 4096);
        var ready = JsonSerializer.Deserialize<Ready>(readyBytes, Json)!;
        Need(ready.Schema == "chdl.services.index-ready.v1" && ready.TraceHash == options.ExpectedTraceHash && ready.SourceGeneration == options.SourceGeneration,
            "StaleIndex", "Index registration hash/generation differs.", TraceOperationResult.Stale);
        Need(File.Exists(indexPath) && new FileInfo(indexPath).Length <= options.MaxIndexBytes, "IndexLimit", "Index missing or oversized.", TraceOperationResult.ResourceLimit);
        byte[] bytes = ReadBounded(indexPath, options.MaxIndexBytes);
        Need(Hash(bytes) == ready.IndexIdentity, "IndexIntegrity", "Index differs from its publication commitment.", TraceOperationResult.IntegrityMismatch);
        var body = JsonSerializer.Deserialize<IndexBody>(bytes, Json)!;
        Need(body.Schema == "chdl.services.index.v1" && body.TraceHash == ready.TraceHash && body.SourceGeneration == ready.SourceGeneration,
            "IndexIntegrity", "Index identity differs from ready record.", TraceOperationResult.IntegrityMismatch);
        var result = new ServiceTraceIndex(options, body, ready.IndexIdentity) { TotalReadBytes = bytes.Length + readyBytes.Length };
        result.CheckSource(); return result;
    }
    private static int PhaseIndex(string phase)
    { for (int i = 0; i < ServiceWire.Phases.Count; i++) if (ServiceWire.Phases[i] == phase) return i; throw new ServiceContractException("Phase", "Unsupported phase."); }
    private long CheckSource(bool verifyIndex = true, long readBudget = long.MaxValue)
    {
        Need(!disposed, "DisposedIndex", "Index handle is disposed.", TraceOperationResult.Unavailable);
        TraceFileBoundary.RejectLinks(tracePath); TraceFileBoundary.RejectLinks(indexPath);
        var info = new FileInfo(tracePath);
        Need(info.Exists && info.Length == body.SourceBytes && info.LastWriteTimeUtc.Ticks == body.SourceWriteTicks,
            "StaleTrace", "Owned source metadata changed.", TraceOperationResult.Stale);
        Need(File.Exists(indexPath) && new FileInfo(indexPath).Length <= options.MaxIndexBytes,
            "StaleIndex", "Published index changed.", TraceOperationResult.Stale);
        if (!verifyIndex) return 0;
        Need(new FileInfo(indexPath).Length <= readBudget, "ReadLimit", "Index verification exceeds remaining window bytes.", TraceOperationResult.ResourceLimit);
        byte[] index = ReadBounded(indexPath, options.MaxIndexBytes, readBudget); TotalReadBytes += index.Length;
        Need(Hash(index) == IndexIdentity, "StaleIndex", "Published index changed.", TraceOperationResult.Stale);
        return index.Length;
    }
    private static byte[] ReadBounded(string path, int maxBytes, long readBudget = long.MaxValue)
    {
        using var stream = File.OpenRead(path); long length = stream.Length;
        Need(length <= maxBytes && length <= readBudget, "ReadLimit", "File exceeds its admitted read envelope.", TraceOperationResult.ResourceLimit);
        byte[] bytes = new byte[checked((int)length)];
        try { stream.ReadExactly(bytes); } catch (EndOfStreamException) { throw new ServiceContractException("TruncatedIndex", "Index truncated during bounded read.", TraceOperationResult.Incomplete); }
        Need(stream.Length == length, "StaleIndex", "Index length changed during read.", TraceOperationResult.Stale); return bytes;
    }
    private delegate void LineReader(ReadOnlySpan<byte> bytes, long offset);
    private delegate void ChunkReader(ReadOnlySpan<byte> bytes);
    private static void Scan(Stream stream, LineReader line, ChunkReader? chunk = null)
    {
        byte[] buffer = new byte[1048576], tail = new byte[16384]; int pending = 0; long offset = 0, lineOffset = 0;
        int read;
        while ((read = stream.Read(buffer)) != 0)
        {
            chunk?.Invoke(buffer.AsSpan(0, read)); int at = 0;
            while (at < read)
            {
                int newline = buffer.AsSpan(at, read - at).IndexOf((byte)10);
                int length = newline < 0 ? read - at : newline;
                Need(pending + length <= tail.Length, "LineLimit", "Bounded complete NDJSON lines required.", TraceOperationResult.ResourceLimit);
                if (pending != 0 || newline < 0) { buffer.AsSpan(at, length).CopyTo(tail.AsSpan(pending)); pending += length; }
                if (newline < 0) break;
                if (pending == 0) line(buffer.AsSpan(at, length), lineOffset); else { line(tail.AsSpan(0, pending), lineOffset); pending = 0; }
                at += length + 1; lineOffset = offset + at;
            }
            offset += read;
        }
        Need(pending == 0, "TruncatedTrace", "Trace ends with an incomplete record.", TraceOperationResult.Incomplete);
    }
    public void Dispose() { disposed = true; cache.Clear(); lru.Clear(); CacheBytes = 0; }
}
