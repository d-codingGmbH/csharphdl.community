using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using CSharpHDL.Traces;

namespace CSharpHDL.Services;

public sealed partial class ServiceTraceIndex
{
    private const int BlockEntryBytes = 80;
    private const int PostingPageBytes = 4096;
    private const string BlockFile = "blocks.bin";
    private const string PostingFile = "positions.bin";
    private sealed record PostingRange(int Offset, int Count);
    private sealed record Segments(int BlockBytes, string BlockHash, int PostingBytes, string[] PostingHashes, PostingRange[] Slots);

    // One monotonically increasing block number per signal/phase present in
    // that block. No per-sample positions or per-block carry matrices.
    private sealed class PostingWriter(string stage, int slots, Action check)
    {
        private const int BufferEntries = PostingPageBytes / sizeof(int);
        private readonly int[] counts = new int[slots];
        private readonly int[] pending = new int[slots];
        private readonly byte[][] buffers = new byte[slots][];
        private string Part(int slot) => Path.Combine(stage, "positions-" + slot.ToString(CultureInfo.InvariantCulture) + ".part");
        internal long Bytes { get; private set; }

        internal void AddBlock(HashSet<int> selected, int block)
        {
            foreach (int slot in selected)
            {
                byte[] buffer = buffers[slot] ??= new byte[PostingPageBytes];
                BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(pending[slot] * sizeof(int)), block);
                pending[slot]++; counts[slot]++; Bytes += sizeof(int);
                if (pending[slot] == BufferEntries) Flush(slot);
            }
            selected.Clear();
        }

        private void Flush(int slot)
        {
            if (pending[slot] == 0) return;
            using var stream = new FileStream(Part(slot), FileMode.Append, FileAccess.Write, FileShare.None);
            stream.Write(buffers[slot].AsSpan(0, pending[slot] * sizeof(int)));
            pending[slot] = 0;
        }

        internal (PostingRange[] Slots, string[] Hashes) Finish()
        {
            string file = Path.Combine(stage, PostingFile);
            var ranges = new PostingRange[slots];
            using var output = new FileStream(file, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536);
            int offset = 0;
            for (int slot = 0; slot < slots; slot++)
            {
                check();
                ranges[slot] = new(offset, counts[slot]); offset += counts[slot];
                if (counts[slot] == 0) continue;
                Flush(slot);
                string part = Part(slot);
                using (var input = File.OpenRead(part))
                {
                    Need(input.Length == counts[slot] * sizeof(int), "IndexIntegrity", "Posting staging length differs.");
                    input.CopyTo(output);
                }
                File.Delete(part);
            }
            output.Flush(true); output.Position = 0;
            var hashes = new List<string>();
            byte[] page = new byte[PostingPageBytes];
            long remaining = Bytes;
            while (remaining > 0)
            {
                check();
                int size = (int)Math.Min(page.Length, remaining);
                output.ReadExactly(page.AsSpan(0, size));
                hashes.Add(Hash(page.AsSpan(0, size))); remaining -= size;
            }
            return (ranges, hashes.ToArray());
        }
    }

    private static string WriteBlocks(string stage, List<Block> blocks, Action check)
    {
        using var output = new FileStream(Path.Combine(stage, BlockFile), FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> row = stackalloc byte[BlockEntryBytes];
        foreach (Block block in blocks)
        {
            check();
            BinaryPrimitives.WriteInt64LittleEndian(row, block.Offset);
            BinaryPrimitives.WriteInt32LittleEndian(row[8..], block.Bytes);
            BinaryPrimitives.WriteInt32LittleEndian(row[12..], block.Count);
            BinaryPrimitives.WriteUInt128LittleEndian(row[16..], TraceTime.Parse(block.FirstTime).Femtoseconds);
            BinaryPrimitives.WriteUInt128LittleEndian(row[32..], TraceTime.Parse(block.LastTime).Femtoseconds);
            Convert.FromHexString(block.Hash).CopyTo(row[48..]);
            output.Write(row); hash.AppendData(row);
        }
        output.Flush(true);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private Block[] OpenBlocks(string directory, Segments segments)
    {
        ulong count = (Rows - 1) / WideBlockRows + 1;
        Need(count <= (ulong)(options.MaxIndexBytes / BlockEntryBytes) &&
            segments.BlockBytes == checked((int)count * BlockEntryBytes) && segments.PostingBytes > 0 &&
            segments.PostingBytes % sizeof(int) == 0 &&
            (long)segments.PostingBytes + segments.BlockBytes <= options.MaxIndexBytes,
            "IndexIntegrity", "Bounded segmented dimensions differ from the recording.", TraceOperationResult.IntegrityMismatch);
        string blockPath = Path.Combine(directory, BlockFile);
        RequireIndexFile(blockPath, segments.BlockBytes);
        byte[] raw = ReadBounded(blockPath, segments.BlockBytes);
        Need(Hash(raw) == segments.BlockHash, "IndexIntegrity", "Block catalog differs from its commitment.", TraceOperationResult.IntegrityMismatch);
        TotalReadBytes += raw.Length;
        var blocks = new Block[(int)count];
        long nextOffset = 0; UInt128 previousTime = 0;
        for (int i = 0; i < blocks.Length; i++)
        {
            var row = raw.AsSpan(i * BlockEntryBytes, BlockEntryBytes);
            long offset = BinaryPrimitives.ReadInt64LittleEndian(row);
            int size = BinaryPrimitives.ReadInt32LittleEndian(row[8..]);
            int rows = BinaryPrimitives.ReadInt32LittleEndian(row[12..]);
            UInt128 first = BinaryPrimitives.ReadUInt128LittleEndian(row[16..]);
            UInt128 last = BinaryPrimitives.ReadUInt128LittleEndian(row[32..]);
            ulong ordinal = (ulong)i * WideBlockRows;
            Need((i == 0 ? offset > 0 : offset == nextOffset) &&
                size > 0 && rows == (int)Math.Min((ulong)WideBlockRows, Rows - ordinal) &&
                size <= rows * MaxRowBytes && offset <= SourceBytes - size && first >= previousTime && last >= first,
                "IndexIntegrity", "Block ranges are inconsistent.", TraceOperationResult.IntegrityMismatch);
            blocks[i] = new(offset, size, ordinal, rows, first.ToString(CultureInfo.InvariantCulture),
                last.ToString(CultureInfo.InvariantCulture), Convert.ToHexStringLower(row[48..]), []);
            nextOffset = offset + size; previousTime = last;
        }
        Need(nextOffset == SourceBytes, "IndexIntegrity", "Block catalog omits recorded bytes.", TraceOperationResult.IntegrityMismatch);
        return blocks;
    }

    private static FileInfo RequireIndexFile(string path, int bytes)
    {
        TraceFileBoundary.RejectLinks(path);
        var info = new FileInfo(path);
        Need(info.Exists && info.Length == bytes, "TruncatedIndex", "A committed index segment is absent or has changed length.",
            TraceOperationResult.Incomplete);
        return info;
    }

    private void ValidateDirectory(Segments segments)
    {
        Need(segments.Slots != null && segments.Slots.Length == Header.Signals.Count * ServiceWire.Phases.Count &&
            segments.PostingHashes != null && segments.PostingHashes.Length == (segments.PostingBytes - 1) / PostingPageBytes + 1 &&
            segments.PostingHashes.All(h => h is { Length: 64 } && h.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')),
            "IndexIntegrity", "Exact posting directory required.", TraceOperationResult.IntegrityMismatch);
        int next = 0, entries = segments.PostingBytes / sizeof(int);
        foreach (var range in segments.Slots!)
        {
            Need(range != null && range.Offset == next && range.Count >= 0 && range.Count <= Math.Min(Blocks.Length, entries - next),
                "IndexIntegrity", "Posting ranges overlap or escape the index.", TraceOperationResult.IntegrityMismatch);
            next += range!.Count;
        }
        Need(next == entries, "IndexIntegrity", "Posting directory is incomplete.", TraceOperationResult.IntegrityMismatch);
    }

    private sealed class PostingReader : IDisposable
    {
        private readonly ServiceTraceIndex owner;
        private readonly Segments segments;
        private readonly Action<int> charge;
        private readonly FileStream stream;
        private readonly Dictionary<int, byte[]> pages = new();
        internal PostingReader(ServiceTraceIndex owner, Action<int> charge)
        {
            this.owner = owner; this.charge = charge; segments = owner.body.Segmented!;
            _ = RequireIndexFile(owner.postingPath, segments.PostingBytes);
            stream = new FileStream(owner.postingPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.RandomAccess);
        }

        private byte[] ReadPage(int index, bool retain)
        {
            if (retain && pages.TryGetValue(index, out var cached)) return cached;
            int offset = index * PostingPageBytes;
            int size = Math.Min(PostingPageBytes, segments.PostingBytes - offset);
            charge(size);
            byte[] page = new byte[size]; stream.Position = offset;
            try { stream.ReadExactly(page); }
            catch (EndOfStreamException) { throw ServiceWire.Error("TruncatedIndex", "A position page was truncated.", TraceOperationResult.Incomplete); }
            owner.TotalReadBytes += size;
            Need(Hash(page) == segments.PostingHashes[index], "PositionIntegrity", "A position page differs from its commitment.", TraceOperationResult.IntegrityMismatch);
            if (retain) pages.Add(index, page);
            return page;
        }

        internal int Block(int slot, int position)
        {
            int offset = (segments.Slots[slot].Offset + position) * sizeof(int);
            byte[] page = ReadPage(offset / PostingPageBytes, true);
            int block = BinaryPrimitives.ReadInt32LittleEndian(page.AsSpan(offset % PostingPageBytes));
            Need(block >= 0 && block < owner.Blocks.Length, "PositionIntegrity", "Posting names an unknown block.", TraceOperationResult.IntegrityMismatch);
            return block;
        }

        internal int LowerBound(int slot, int block)
        {
            int lower = 0, upper = segments.Slots[slot].Count;
            while (lower < upper)
            {
                int middle = lower + (upper - lower) / 2;
                if (Block(slot, middle) < block) lower = middle + 1;
                else upper = middle;
            }
            return lower;
        }

        internal IEnumerable<int> MatchingBlocks(IEnumerable<int> slots, int first)
        {
            var queue = new PriorityQueue<(int Slot, int Position), int>();
            foreach (int slot in slots) Enqueue(slot, LowerBound(slot, first));
            while (queue.TryDequeue(out var item, out int block))
            {
                Enqueue(item.Slot, item.Position + 1);
                while (queue.TryPeek(out _, out int next) && next == block)
                {
                    var duplicate = queue.Dequeue();
                    Enqueue(duplicate.Slot, duplicate.Position + 1);
                }
                yield return block;
            }
            void Enqueue(int slot, int position)
            {
                if (position < segments.Slots[slot].Count) queue.Enqueue((slot, position), Block(slot, position));
            }
        }

        internal void VerifyAll(CancellationToken token)
        {
            for (int i = 0; i < segments.PostingHashes.Length; i++)
            { token.ThrowIfCancellationRequested(); _ = ReadPage(i, false); }
        }
        public void Dispose() => stream.Dispose();
    }
}
