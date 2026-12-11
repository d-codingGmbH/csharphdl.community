using System.Globalization;
using System.Text.Json;
using CSharpHDL.Traces;

namespace CSharpHDL.Services;

public sealed partial class ServiceTraceIndex
{
    /// <summary>Exact retained sample address; its numeric value is never a DAP handle.</summary>
    public ServiceTraceRecord ReadOrdinal(string ordinal, CancellationToken cancellation = default) =>
        ReadOrdinals([ordinal], cancellation)[0];

    /// <summary>Verify at most one block read per group of requested exact positions.</summary>
    public IReadOnlyList<ServiceTraceRecord> ReadOrdinals(IReadOnlyList<string> ordinals, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        Need(ordinals.Count is >= 1 and <= 256, "PositionLimit", "Select one to 256 exact retained ordinals.", TraceOperationResult.ResourceLimit);
        var addresses = new Dictionary<ulong, int>();
        for (int i = 0; i < ordinals.Count; i++)
        {
            string ordinal = ordinals[i];
            Need(!string.IsNullOrEmpty(ordinal) && ordinal.Length <= 39 && ordinal.All(char.IsAsciiDigit) &&
                (ordinal == "0" || ordinal[0] != '0') && UInt128.TryParse(ordinal, NumberStyles.None, CultureInfo.InvariantCulture, out _),
                "OrdinalEncoding", "Canonical exact ordinal required.");
            UInt128 address = UInt128.Parse(ordinal, CultureInfo.InvariantCulture);
            Need(address < Rows, "OrdinalNotCaptured", "Ordinal is not in this complete recording.", TraceOperationResult.NotCaptured);
            Need(addresses.TryAdd((ulong)address, i), "PositionSelection", "Select distinct retained ordinals.");
        }
        long read = CheckSource(readBudget: options.MaxReadBytes);
        var records = new ServiceTraceRecord[ordinals.Count];
        using var input = new FileStream(tracePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.RandomAccess);
        foreach (var group in addresses.Keys.GroupBy(ordinal => ordinal / (ulong)RowsPerBlock))
        {
            var block = Blocks[checked((int)group.Key)];
            Need(block.Bytes <= options.MaxReadBytes - read, "ReadLimit", "Position verification exceeds the bounded read budget.", TraceOperationResult.ResourceLimit);
            byte[] bytes = new byte[block.Bytes]; input.Position = block.Offset;
            try { input.ReadExactly(bytes); }
            catch (EndOfStreamException) { throw new ServiceContractException("TruncatedTrace", "Retained position block was truncated.", TraceOperationResult.Incomplete); }
            TotalReadBytes += bytes.Length; read += bytes.Length;
            Need(Hash(bytes) == block.Hash, "BlockIntegrity", "Retained position block differs from its commitment.", TraceOperationResult.IntegrityMismatch);
            int at = 0; ulong expected = block.FirstOrdinal, last = group.Max();
            while (at < bytes.Length)
            {
                cancellation.ThrowIfCancellationRequested(); int length = bytes.AsSpan(at).IndexOf((byte)'\n');
                Need(length >= 0 && length + 1 <= MaxRowBytes, "TruncatedTrace", "Bounded complete position rows required.", TraceOperationResult.Incomplete);
                var row = ServiceTraceFormat.ParseRow(bytes.AsSpan(at, length), Header);
                Need(row.Ordinal == expected++, "TraceOrder", "Retained position ordering differs.");
                if (addresses.TryGetValue(row.Ordinal, out int index)) records[index] = ProjectRecord(row, "RecordedPosition", null, null);
                if (row.Ordinal == last) break;
                at += length + 1;
            }
        }
        Need(records.All(record => record != null), "OrdinalNotCaptured", "Ordinal not found in its admitted block.", TraceOperationResult.NotCaptured);
        CheckSource(readBudget: options.MaxReadBytes - read); cancellation.ThrowIfCancellationRequested();
        return Array.AsReadOnly(records);
    }

    private ServiceTraceRecord ProjectRecord(ServiceTraceRow row, string role, int? bitOffset, int? bitCount)
    {
        var signal = Header.Signals[row.SignalIndex];
        string ordinal = row.Ordinal.ToString(CultureInfo.InvariantCulture);
        string? label = null;
        var type = Header.Types[signal.TypeId];
        if (type.TryGetProperty("enumMembers", out var members))
            foreach (var member in members.EnumerateArray()) if (member.GetProperty("encoding").GetString() == row.Bits) label = member.GetProperty("name").GetString();
        if (!Header.IsWide)
        {
            var sample = new ServiceSample(ordinal, new(row.Time), signal.ClockDomainId,
                signal.ClockId, row.Delta, row.Phase, signal.InstanceId, signal.SignalId, signal.TypeId,
                new TraceValue(signal.Width, signal.Signed, signal.ValueDomain, row.Bits), signal.Source);
            return new(JsonDocument.Parse(ServiceWire.SampleJson(sample)).RootElement.Clone(), signal.CanonicalCellId, role, label);
        }
        int offset = bitOffset ?? 0, count = bitCount ?? Math.Min(128, signal.Width);
        var value = new { signal.Width, signal.Signed, signal.ValueDomain, bitOffset = offset,
            bits = row.Bits.Substring(signal.Width - offset - count, count) };
        var projection = JsonSerializer.SerializeToElement(new
        {
            schema = "chdl.services.sample.v2", ordinal, time = row.Time.ToString(CultureInfo.InvariantCulture), signal.ClockDomainId,
            signal.ClockId, row.Delta, row.Phase, signal.InstanceId, signal.SignalId, signal.TypeId, value, signal.Source
        }, Json);
        return new(projection, signal.CanonicalCellId, role, label);
    }
}
