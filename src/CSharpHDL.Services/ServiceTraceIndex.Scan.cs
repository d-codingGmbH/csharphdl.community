using CSharpHDL.Traces;

namespace CSharpHDL.Services;

public sealed partial class ServiceTraceIndex
{
    // Sequential exports validate each block once. The request cache and page limits
    // remain in force for interactive consumers.
    internal void VisitRows(UInt128 from, UInt128 to, Action<ServiceTraceRow> visit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Need(from <= to && from >= TraceTime.Parse(body.Blocks[0].FirstTime).Femtoseconds &&
            to <= TraceTime.Parse(body.Blocks[^1].LastTime).Femtoseconds,
            "WindowNotCaptured", "The file projection must use complete recorded coverage.", TraceOperationResult.NotCaptured);
        CheckSource();
        using var stream = new FileStream(tracePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
        foreach (var block in body.Blocks)
        {
            token.ThrowIfCancellationRequested();
            if (TraceTime.Parse(block.FirstTime).Femtoseconds > to) break;
            if (TraceTime.Parse(block.LastTime).Femtoseconds < from) continue;
            byte[] bytes = new byte[block.Bytes];
            stream.Position = block.Offset;
            try { stream.ReadExactly(bytes); }
            catch (EndOfStreamException) { throw ServiceWire.Error("TruncatedTrace", "The retained block was truncated.", TraceOperationResult.Incomplete); }
            TotalReadBytes += bytes.Length;
            Need(Hash(bytes) == block.Hash, "BlockIntegrity", "The retained block differs from the index.", TraceOperationResult.IntegrityMismatch);
            int offset = 0;
            ulong ordinal = block.FirstOrdinal;
            while (offset < bytes.Length)
            {
                token.ThrowIfCancellationRequested();
                int length = bytes.AsSpan(offset).IndexOf((byte)'\n');
                Need(length is >= 0 and < 4096, "TruncatedTrace", "A complete bounded trace row is required.", TraceOperationResult.Incomplete);
                var row = ServiceTraceFormat.ParseRow(bytes.AsSpan(offset, length), Header);
                Need(row.Ordinal == ordinal++, "TraceOrder", "The retained row ordering differs from the index.");
                if (row.Time >= from && row.Time <= to) visit(row);
                offset += length + 1;
            }
            Need(ordinal - block.FirstOrdinal == (ulong)block.Count, "BlockCount", "The retained row count differs from the index.");
        }
        CheckSource();
        token.ThrowIfCancellationRequested();
    }
}
