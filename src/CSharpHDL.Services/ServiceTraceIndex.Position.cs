using System.Globalization;
using System.Text.Json;
using CSharpHDL.Traces;

namespace CSharpHDL.Services;

public sealed partial class ServiceTraceIndex
{
    /// <summary>Exact retained sample address; its numeric value is never a DAP handle.</summary>
    public ServiceTraceRecord ReadOrdinal(string ordinal, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        Need(!string.IsNullOrEmpty(ordinal) && ordinal.Length <= 39 && ordinal.All(char.IsAsciiDigit) &&
            (ordinal == "0" || ordinal[0] != '0') && UInt128.TryParse(ordinal, NumberStyles.None, CultureInfo.InvariantCulture, out _),
            "OrdinalEncoding", "Canonical exact ordinal required.");
        UInt128 address = UInt128.Parse(ordinal, CultureInfo.InvariantCulture);
        Need(address < Rows, "OrdinalNotCaptured", "Ordinal is not in this complete recording.", TraceOperationResult.NotCaptured);
        ulong wanted = (ulong)address;
        long read = CheckSource(readBudget: options.MaxReadBytes);
        var block = body.Blocks[checked((int)(wanted / 4096))];
        Need(block.Bytes <= options.MaxReadBytes - read, "ReadLimit", "Position verification exceeds the bounded read budget.", TraceOperationResult.ResourceLimit);
        byte[] bytes = new byte[block.Bytes];
        using (var input = new FileStream(tracePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.RandomAccess))
        {
            input.Position = block.Offset;
            try { input.ReadExactly(bytes); }
            catch (EndOfStreamException) { throw new ServiceContractException("TruncatedTrace", "Retained position block was truncated.", TraceOperationResult.Incomplete); }
        }
        TotalReadBytes += bytes.Length; read += bytes.Length;
        Need(Hash(bytes) == block.Hash, "BlockIntegrity", "Retained position block differs from its commitment.", TraceOperationResult.IntegrityMismatch);
        int at = 0; ulong expected = block.FirstOrdinal; ServiceTraceRow? found = null;
        while (at < bytes.Length)
        {
            cancellation.ThrowIfCancellationRequested(); int length = bytes.AsSpan(at).IndexOf((byte)10);
            Need(length >= 0 && length + 1 <= 4096, "TruncatedTrace", "Bounded complete position rows required.", TraceOperationResult.Incomplete);
            var row = ServiceTraceFormat.ParseRow(bytes.AsSpan(at, length), Header);
            Need(row.Ordinal == expected++, "TraceOrder", "Retained position ordering differs.");
            if (row.Ordinal == wanted) { found = row; break; }
            at += length + 1;
        }
        Need(found != null, "OrdinalNotCaptured", "Ordinal not found in its admitted block.", TraceOperationResult.NotCaptured);
        CheckSource(readBudget: options.MaxReadBytes - read); cancellation.ThrowIfCancellationRequested();
        var selected = found!.Value; var signal = Header.Signals[selected.SignalIndex];
        var sample = new ServiceSample(ordinal, new(selected.Time), signal.ClockDomainId, signal.ClockId, selected.Delta, selected.Phase,
            signal.InstanceId, signal.SignalId, signal.TypeId, new(signal.Width, signal.Signed, signal.ValueDomain, selected.Bits), signal.Source);
        string? label = null;
        var type = Header.Data.GetProperty("types").EnumerateArray().Single(t => t.GetProperty("id").GetString() == signal.TypeId);
        if (type.TryGetProperty("enumMembers", out var members))
            foreach (var member in members.EnumerateArray()) if (member.GetProperty("encoding").GetString() == selected.Bits) label = member.GetProperty("name").GetString();
        return new(JsonDocument.Parse(ServiceWire.SampleJson(sample)).RootElement.Clone(), signal.CanonicalCellId, "RecordedPosition", label);
    }
}
