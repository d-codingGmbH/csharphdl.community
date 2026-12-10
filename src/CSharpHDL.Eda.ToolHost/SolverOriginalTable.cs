using System.Buffers.Binary;
using System.Collections;
using System.Globalization;
using System.Text;
using CSharpHDL.Eda;

namespace CSharpHDL.Eda.ToolHost;

internal sealed record SolverCaptureIndex(int Iteration, int Rows, string FirstFs, string LastFs,
    long RawBytes, long IndexBytes, string IndexSha256, int DriverScale, int SenseScale);

/// <summary>Fixed-width time and byte offsets over the original solver text.</summary>
internal sealed class SolverOriginalTable(Stream input, CancellationToken token) : IEnumerable<string>
{
    private const int MaximumLineBytes = 256;
    internal const int EntryBytes = sizeof(ulong) + sizeof(long);
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private long offset;
    internal long CurrentOffset { get; private set; }
    internal int Rows { get; private set; }

    internal static string IndexFile(string root, int iteration) =>
        Path.Combine(root, "originals", iteration.ToString(Culture) + ".idx");

    internal static (SolverCaptureIndex, SolverCrossing[]) Build(string root, int iteration, Stream input,
        CancellationToken token, Func<SolverOriginalTable, Action<SolverAnalogOriginal>, SolverCrossing[]> inspect)
    {
        string path = IndexFile(root, iteration);
        EdaJobFiles.RejectLinks(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + ".building";
        var lines = new SolverOriginalTable(input, token);
        string? first = null, last = null;
        int driverScale = int.MinValue, senseScale = int.MinValue;
        bool created = false;
        try
        {
            SolverCrossing[] crossings;
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 32768))
            {
                created = true;
                crossings = inspect(lines, point =>
                {
                    Span<byte> data = stackalloc byte[EntryBytes];
                    BinaryPrimitives.WriteUInt64LittleEndian(data, ulong.Parse(point.TimeFs, Culture));
                    BinaryPrimitives.WriteInt64LittleEndian(data[sizeof(ulong)..], lines.CurrentOffset);
                    output.Write(data);
                    first ??= point.TimeFs;
                    last = point.TimeFs;
                    driverScale = Math.Max(driverScale,SolverRunTrace.ParseVoltage(point.DriverVolts).Scale);
                    senseScale = Math.Max(senseScale,SolverRunTrace.ParseVoltage(point.SenseVolts).Scale);
                });
                output.Flush(true);
            }
            token.ThrowIfCancellationRequested();
            using var index = EdaJobFiles.OpenBounded(temporary, (long)SolverLocalJobs.IndexedMaximumSteps * EntryBytes);
            long bytes = (long)lines.Rows * EntryBytes;
            if (index.Length != bytes || first is null || last is null) throw EdaJobFiles.Error("SolverIndexCoverage");
            string sha = EdaJobFiles.Hash(index, bytes, token);
            File.Move(temporary, path);
            return (new(iteration, lines.Rows, first, last, input.Length, bytes, sha, driverScale, senseScale), crossings);
        }
        finally
        {
            if (created && File.Exists(temporary)) File.Delete(temporary);
        }
    }

    /// <summary>Read the already validated rows for the small, optional derived acquisition schedule.</summary>
    internal static IEnumerable<SolverAnalogOriginal> Originals(FileStream raw, SolverCaptureIndex index, CancellationToken token)
    {
        raw.Position = 0;
        var lines = new SolverOriginalTable(raw, token);
        using var rows = lines.GetEnumerator();
        if (!rows.MoveNext()) throw EdaJobFiles.Error("SolverCaptureChanged");
        for (int ordinal = 0; ordinal < index.Rows; ordinal++)
        {
            if (!rows.MoveNext()) throw EdaJobFiles.Error("SolverCaptureChanged");
            string[] parts = Split(rows.Current);
            yield return new(ordinal, parts[0], parts[1], parts[2], "");
        }
    }

    internal static (ulong Time, long Offset) Entry(FileStream index, int ordinal)
    {
        Span<byte> bytes = stackalloc byte[EntryBytes];
        index.Position = checked((long)ordinal * EntryBytes);
        index.ReadExactly(bytes);
        return (BinaryPrimitives.ReadUInt64LittleEndian(bytes), BinaryPrimitives.ReadInt64LittleEndian(bytes[sizeof(ulong)..]));
    }

    internal static string[] OriginalAt(FileStream raw, long offset)
    {
        Span<byte> data = stackalloc byte[MaximumLineBytes];
        if (offset <= 0 || offset >= raw.Length) throw EdaJobFiles.Error("SolverIndexOffset");
        raw.Position = offset;
        int n = raw.ReadAtLeast(data, (int)Math.Min(raw.Length-offset,data.Length));
        int end = data[..n].IndexOf((byte)'\n');
        if (end < 0) throw EdaJobFiles.Error("SolverCaptureIncompleteLine");
        return Split(Decode(data[..end]));
    }

    public IEnumerator<string> GetEnumerator()
    {
        var buffer = new byte[32768];
        var line = new byte[MaximumLineBytes];
        int used = 0;
        bool header = true;
        int count;
        while ((count = input.Read(buffer)) != 0)
        {
            token.ThrowIfCancellationRequested();
            int start = 0;
            while (start < count)
            {
                int end = Array.IndexOf(buffer, (byte)'\n', start, count-start);
                int content = (end < 0 ? count : end)-start;
                if (content > line.Length-used-1) throw EdaJobFiles.Error("SolverCaptureLineLimit");
                Array.Copy(buffer,start,line,used,content);
                used += content;
                start += content;
                if (end < 0) continue;
                CurrentOffset = offset;
                offset += used+1;
                start++;
                if (!header) Rows++;
                header = false;
                string row = Decode(line.AsSpan(0,used));
                used = 0;
                yield return row;
            }
        }
        if (used != 0) throw EdaJobFiles.Error("SolverCaptureIncompleteLine");
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private static string[] Split(string row)
    {
        string[] columns = row.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (columns.Length != 3) throw EdaJobFiles.Error("ElectricalCaptureShape");
        return columns;
    }

    private static string Decode(ReadOnlySpan<byte> line)
    {
        try { return Utf8.GetString(line); }
        catch (DecoderFallbackException) { throw EdaJobFiles.Error("ElectricalCaptureShape"); }
    }
}
