using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CSharpHDL.Protocol;
using CSharpHDL.Traces;

namespace CSharpHDL.Services;

public static partial class ServiceTraceFormat
{
    public const string WideSchema = "chdl.services.trace.ndjson.v2";
    public const string CatalogSchema = "chdl.services.trace.catalog.v2";
    public const string MultiRootSchema = "chdl.services.trace.ndjson.v3";
    public const string MultiRootCatalogSchema = "chdl.services.trace.catalog.v3";
    public const int MaxCatalogBytes = 2097152;
    public const int MaxSignals = 2048;
    public const int MaxWidth = 16384;
    public const int MaxFrameBytes = 8192;
    public const int MaxSliceBits = 256;
    private const int ChunkBits = 1024;
    private const int MaxCaptureBytes = 67108864;
    private const string Symbols = "01XZ";

    internal static (string Hash, string Schema)? CatalogCommitment(ReadOnlySpan<byte> prefix)
    {
        // The v1 declaration shares the initial framing and keeps its exact parser.
        JsonDocument document;
        try { document = JsonDocument.Parse(prefix.ToArray()); }
        catch (JsonException) { return null; }
        using var owned = document;
        var value = document.RootElement;
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("schema", out var schema) ||
            schema.ValueKind != JsonValueKind.String || schema.GetString() is not (WideSchema or MultiRootSchema)) return null;
        Closed(value, "schema", "catalogSha256");
        var commitment = value.GetProperty("catalogSha256");
        Need(commitment.ValueKind == JsonValueKind.String && TraceWire.IsHash(commitment.GetString()!), "An exact wide catalog commitment is required.");
        return (commitment.GetString()!, schema.GetString() == MultiRootSchema ? MultiRootCatalogSchema : CatalogSchema);
    }

    /// <summary>Write a committed declaration followed by complete, lossless sample frames.</summary>
    public static void WriteWide(Stream stream, JsonElement catalog, IEnumerable<ServiceTraceRow> rows,
        CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        var bytes = Encoding.UTF8.GetBytes(CanonicalJson.Canonical(catalog));
        var header = ParseCatalog(bytes);
        WriteDeclaration(stream, header, bytes);
        ulong count = WriteFrames(stream, header, rows, MaxCaptureBytes, DeclarationBytes(header, bytes), cancellation);
        Need(count == header.SampleCount, "The complete declared sample count is required.");
        cancellation.ThrowIfCancellationRequested();
    }

    /// <summary>Spool complete observations, then commit the exact row count before publishing the archive.</summary>
    public static ulong WriteWideIncremental(Stream destination, Stream spool, Func<ulong, JsonElement> catalog,
        IEnumerable<ServiceTraceRow> rows, long maximumBytes, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        Need(!ReferenceEquals(destination, spool) && spool.CanRead && spool.CanWrite && spool.CanSeek &&
            spool.Length == 0 && spool.Position == 0, "A fresh seekable recording spool is required.");
        Need(maximumBytes is > 0 and <= int.MaxValue, "An explicit bounded recording allocation is required.");
        byte[] provisional = Encoding.UTF8.GetBytes(CanonicalJson.Canonical(catalog(ulong.MaxValue)));
        var layout = ParseCatalog(provisional);
        int reserved = DeclarationBytes(layout, provisional);
        ulong count = WriteFrames(spool, layout, rows, maximumBytes, reserved, cancellation);
        cancellation.ThrowIfCancellationRequested();
        byte[] declaration = Encoding.UTF8.GetBytes(CanonicalJson.Canonical(catalog(count)));
        var complete = ParseCatalog(declaration);
        var provisionalFields = layout.Data.EnumerateObject().Where(field => field.Name != "sampleCount");
        Need(complete.SampleCount == count && provisionalFields.All(field =>
            JsonElement.DeepEquals(field.Value, complete.Data.GetProperty(field.Name))), "The committed declaration differs from the capture layout.");
        Need(DeclarationBytes(complete, declaration) <= reserved, "The finalized declaration exceeds its reserved extent.");
        WriteDeclaration(destination, complete, declaration);
        spool.Position = 0;
        byte[] buffer = new byte[65536];
        int read;
        while ((read = spool.Read(buffer)) != 0)
        {
            cancellation.ThrowIfCancellationRequested();
            destination.Write(buffer.AsSpan(0, read));
        }
        cancellation.ThrowIfCancellationRequested();
        return count;
    }

    private static byte[] Prefix(ServiceTraceHeader header, byte[] catalog) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        schema = header.IsMultiRoot ? MultiRootSchema : WideSchema,
        catalogSha256 = Convert.ToHexStringLower(SHA256.HashData(catalog))
    });

    private static int DeclarationBytes(ServiceTraceHeader header, byte[] catalog) => Prefix(header, catalog).Length + catalog.Length + 2;

    private static void WriteDeclaration(Stream stream, ServiceTraceHeader header, byte[] catalog)
    {
        stream.Write(Prefix(header, catalog));
        stream.WriteByte(10);
        stream.Write(catalog);
        stream.WriteByte(10);
    }

    private static ulong WriteFrames(Stream stream, ServiceTraceHeader header, IEnumerable<ServiceTraceRow> rows,
        long maximum, long length, CancellationToken cancellation)
    {
        ulong ordinal = 0;
        UInt128 lastTime = 0;
        foreach (var row in rows)
        {
            cancellation.ThrowIfCancellationRequested();
            Need(row.Ordinal == ordinal && ordinal < header.SampleCount && row.Time >= lastTime &&
                row.Delta >= 0 && ServiceWire.Phases.Contains(row.Phase), "Exact contiguous frame positions are required.");
            Need(row.SignalIndex >= 0 && row.SignalIndex < header.Signals.Count, "Unknown wide recording signal.");
            var signal = header.Signals[row.SignalIndex];
            Need(row.Bits.Length == signal.Width, "Frame width differs from its catalog.");
            var chunks = new List<string>((signal.Width + ChunkBits - 1) / ChunkBits);
            for (int at = 0; at < signal.Width; at += ChunkBits)
                chunks.Add(Pack(row.Bits.AsSpan(at, Math.Min(ChunkBits, signal.Width - at)), signal.ValueDomain == "Predicate"));
            byte[] line = JsonSerializer.SerializeToUtf8Bytes(new
            {
                ordinal = row.Ordinal.ToString(CultureInfo.InvariantCulture), time = row.Time.ToString(CultureInfo.InvariantCulture),
                delta = row.Delta, phase = row.Phase, signal = row.SignalIndex,
                chunks = header.IsMultiRoot ? (object)chunks.Select((data, index) => new { index, data }) : chunks
            });
            length += line.Length + 1L;
            if (length > maximum || line.Length + 1 > MaxFrameBytes)
                throw new ServiceContractException("CaptureLimit", "Wide capture exceeds its write budget.", TraceOperationResult.ResourceLimit);
            stream.Write(line);
            stream.WriteByte(10);
            ordinal++;
            lastTime = row.Time;
        }
        return ordinal;
    }

    private static string Pack(ReadOnlySpan<char> bits, bool predicate)
    {
        Span<byte> packed = stackalloc byte[(bits.Length + 3) / 4];
        packed.Clear();
        for (int i = 0; i < bits.Length; i++)
        {
            int symbol = Symbols.IndexOf(bits[i]);
            Need(symbol >= 0 && (!predicate || symbol <= 1), "Invalid recorded four-state symbol.");
            packed[i / 4] |= (byte)(symbol << (6 - 2 * (i % 4)));
        }
        return Convert.ToBase64String(packed);
    }

    private static ulong ReadOrdinal(string value)
    {
        Need(ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out ulong ordinal) &&
            ordinal.ToString(CultureInfo.InvariantCulture) == value, "Canonical recording ordinal required.");
        return ordinal;
    }

    private static ServiceTraceRow ParseFrame(ReadOnlySpan<byte> utf8, ServiceTraceHeader header)
    {
        if (utf8.Length + 1 > MaxFrameBytes) throw new ServiceContractException("SampleLimit", "Wide frame exceeds 8 KiB.", TraceOperationResult.ResourceLimit);
        try
        {
            using var document = JsonDocument.Parse(utf8.ToArray(), new JsonDocumentOptions { MaxDepth = 3 });
            var frame = document.RootElement;
            Closed(frame, "ordinal", "time", "delta", "phase", "signal", "chunks");
            ulong ordinal = ReadOrdinal(Text(frame, "ordinal"));
            string tick = Text(frame, "time");
            var time = TraceTime.Parse(tick);
            int delta = frame.GetProperty("delta").GetInt32(), signalIndex = frame.GetProperty("signal").GetInt32();
            string phase = Text(frame, "phase");
            Need(tick == time.ToString() && delta >= 0 && ServiceWire.Phases.Contains(phase) && signalIndex >= 0 && signalIndex < header.Signals.Count,
                "Exact time, phase, delta and signal identity required.");
            var signal = header.Signals[signalIndex];
            var chunks = frame.GetProperty("chunks");
            Need(chunks.ValueKind == JsonValueKind.Array && chunks.GetArrayLength() == (signal.Width + ChunkBits - 1) / ChunkBits,
                "Incomplete or excessive value chunks.");
            string bits = string.Create(signal.Width, (chunks, predicate: signal.ValueDomain == "Predicate", header.IsMultiRoot), (destination, state) =>
            {
                Span<byte> decoded = stackalloc byte[ChunkBits / 4];
                int at = 0;
                foreach (var chunk in state.chunks.EnumerateArray())
                {
                    int count = Math.Min(ChunkBits, destination.Length - at);
                    int byteCount = (count + 3) / 4;
                    JsonElement payload = chunk;
                    if (state.IsMultiRoot)
                    {
                        Closed(chunk, "index", "data");
                        Need(chunk.GetProperty("index").GetInt32() == at / ChunkBits, "Missing, duplicate or reordered value chunk.");
                        payload = chunk.GetProperty("data");
                    }
                    string encoded = payload.GetString()!;
                    Need(encoded != null && encoded.Length == ((byteCount + 2) / 3) * 4 &&
                        Convert.TryFromBase64String(encoded, decoded, out int actual) && actual == byteCount &&
                        Convert.ToBase64String(decoded[..byteCount]) == encoded, "Malformed or truncated value chunk.");
                    int padding = byteCount * 4 - count;
                    Need((decoded[byteCount - 1] & ((1 << (padding * 2)) - 1)) == 0, "Nonzero value chunk padding.");
                    for (int i = 0; i < count; i++)
                    {
                        int symbol = (decoded[i / 4] >> (6 - 2 * (i % 4))) & 3;
                        Need(!state.predicate || symbol <= 1, "Predicate frame must be binary.");
                        destination[at + i] = Symbols[symbol];
                    }
                    at += count;
                }
            });
            return new(ordinal, time.Femtoseconds, delta, phase, signalIndex, bits);
        }
        catch (TraceContractException error) { throw new ServiceContractException(error.Code, error.Message, error.Outcome); }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException or ArgumentException or OverflowException or NullReferenceException)
        { throw Invalid("Malformed wide sample frame."); }
    }
}
