using System.Diagnostics;
using System.Text;
using System.Text.Json;
using CSharpHDL.Protocol;
using CSharpHDL.Traces;

namespace CSharpHDL.Services;

public sealed partial class ServiceTraceIndex
{
    public ServiceTraceWindow Query(ServiceTraceWindowRequest request, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested(); var watch = Stopwatch.StartNew();
        UInt128 from, to;
        try { from = TraceTime.Parse(request.From).Femtoseconds; to = TraceTime.Parse(request.To).Femtoseconds; }
        catch (TraceContractException error) { throw new ServiceContractException(error.Code, error.Message, error.Outcome); }
        Need(from <= to && request.Limit is >= 1 and <= 256 && request.SignalIds.Count is >= 1 and <= 32 &&
            request.SignalIds.Distinct(StringComparer.Ordinal).Count() == request.SignalIds.Count, "WindowLimit", "Ordered time, 1..256 records and 1..32 unique signals required.");
        Need(from >= TraceTime.Parse(body.Blocks[0].FirstTime).Femtoseconds && to <= TraceTime.Parse(body.Blocks[^1].LastTime).Femtoseconds,
            "WindowNotCaptured", "Window extends outside complete recorded coverage.", TraceOperationResult.NotCaptured);
        Need(request.Phase == null || ServiceWire.Phases.Contains(request.Phase), "Phase", "Unsupported phase.");
        if (request.InstanceId != null) Need(Header.Signals.Any(s => s.InstanceId == request.InstanceId), "UnknownInstance", "Instance is not in the recording.");
        if (request.ClockDomainId != null) Need(Header.Signals.Any(s => s.ClockDomainId == request.ClockDomainId), "UnknownDomain", "Clock domain is not in the recording.");
        var selected = request.SignalIds.Select(id =>
        {
            Need(Header.SignalIndices.TryGetValue(id, out int n), "UnknownSignal", "Signal is not in the recording."); return n;
        }).Where(n => (request.InstanceId == null || Header.Signals[n].InstanceId == request.InstanceId) &&
            (request.ClockDomainId == null || Header.Signals[n].ClockDomainId == request.ClockDomainId)).ToHashSet();
        Need(selected.Count > 0, "EmptySelection", "Selectors do not identify any compatible signal.");
        string queryIdentity = CanonicalJson.Hash(JsonSerializer.SerializeToElement(new { request.From, request.To,
            signalIds = request.SignalIds.Order(StringComparer.Ordinal), request.Limit, request.CarryIn, request.InstanceId, request.ClockDomainId, request.Phase }));
        ulong next = request.Cursor == null ? 0 : ulong.Parse(continuations.Read(request.Cursor, Context.ContextId, queryIdentity), System.Globalization.CultureInfo.InvariantCulture);
        Need(next <= Rows, "CursorPosition", "Continuation is beyond this recording.");
        long read = CheckSource(readBudget: options.MaxReadBytes);
        Need(read <= options.MaxReadBytes, "ReadLimit", "Index verification exceeds the window byte limit.", TraceOperationResult.ResourceLimit);
        void Check() { cancellation.ThrowIfCancellationRequested(); Need(watch.ElapsedMilliseconds <= 5000, "QueryDeadline", "Window exceeded its finite deadline.", TraceOperationResult.ResourceLimit); }
        var seen = new Dictionary<int, ParsedBlock>();
        ParsedBlock Load(int blockIndex)
        {
            Check(); if (seen.TryGetValue(blockIndex, out var found)) return found;
            var block = body.Blocks[blockIndex];
            Need(block.Bytes <= options.MaxReadBytes - read, "ReadLimit", "Requested blocks exceed the bounded window read budget.", TraceOperationResult.ResourceLimit);
            byte[] bytes = new byte[block.Bytes];
            using (var stream = new FileStream(tracePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.RandomAccess))
            { stream.Seek(block.Offset, SeekOrigin.Begin); try { stream.ReadExactly(bytes); } catch (EndOfStreamException) { throw new ServiceContractException("TruncatedTrace", "Owned source was truncated.", TraceOperationResult.Incomplete); } }
            read += bytes.Length; TotalReadBytes += bytes.Length;
            Need(Hash(bytes) == block.Hash, "BlockIntegrity", "Requested source block differs from its complete index.", TraceOperationResult.IntegrityMismatch);
            Check();
            string cacheKey = TraceHash + ":" + IndexIdentity + ":" + body.SourceGeneration + ":" + queryIdentity + ":" + request.Cursor + ":" + blockIndex;
            if (cache.TryGetValue(cacheKey, out var cached))
            { CacheHits++; lru.Remove(cached.Node); lru.AddFirst(cached.Node); seen.Add(blockIndex, cached.Value); return cached.Value; }
            var rows = new List<ServiceTraceRow>(block.Count); int at = 0;
            while (at < bytes.Length)
            {
                int length = bytes.AsSpan(at).IndexOf((byte)10);
                Need(length >= 0 && length + 1 <= 4096, "TruncatedTrace", "Complete bounded block rows required.", TraceOperationResult.Incomplete);
                var row = ServiceTraceFormat.ParseRow(bytes.AsSpan(at, length), Header);
                Need(row.Ordinal == block.FirstOrdinal + (ulong)rows.Count, "TraceOrder", "Block record ordering differs from the index.");
                rows.Add(row); at += length + 1;
            }
            Need(rows.Count == block.Count, "BlockCount", "Block record count differs from the index.");
            long cost = bytes.Length + rows.Sum(r => 128L + r.Bits.Length * 2L) + cacheKey.Length * 2L + 64;
            var parsed = new ParsedBlock(rows.ToArray(), cost);
            if (cost <= options.MaxCacheBytes)
            {
                while (CacheBytes + cost > options.MaxCacheBytes && lru.Last != null)
                { string victim = lru.Last.Value; CacheBytes -= cache[victim].Value.Cost; cache.Remove(victim); lru.RemoveLast(); CacheEvictions++; }
                var node = lru.AddFirst(cacheKey); cache.Add(cacheKey, (parsed, node)); CacheBytes += cost;
            }
            seen.Add(blockIndex, parsed); return parsed;
        }
        bool Match(ServiceTraceRow row) => selected.Contains(row.SignalIndex) && (request.Phase == null || row.Phase == request.Phase);
        int start = Array.FindIndex(body.Blocks, b => TraceTime.Parse(b.LastTime).Femtoseconds >= from);
        var candidates = new List<(ServiceTraceRow Row, string Role)>();
        if (request.CarryIn)
        {
            int boundary = start < 0 ? body.Blocks.Length - 1 : start;
            var prior = new Dictionary<int, ServiceTraceRow>();
            var block = body.Blocks[boundary];
            foreach (int signal in selected)
            {
                long ordinal = -1;
                for (int phase = 0; phase < ServiceWire.Phases.Count; phase++)
                    if (request.Phase == null || ServiceWire.Phases[phase] == request.Phase)
                        ordinal = Math.Max(ordinal, block.CarryBefore[signal * ServiceWire.Phases.Count + phase]);
                if (ordinal >= 0)
                {
                    int b = checked((int)((ulong)ordinal / 4096));
                    prior[signal] = Load(b).Rows[checked((int)((ulong)ordinal - body.Blocks[b].FirstOrdinal))];
                }
            }
            foreach (var row in Load(boundary).Rows)
            { if (row.Time >= from) break; if (Match(row)) prior[row.SignalIndex] = row; }
            candidates.AddRange(prior.Values.Where(r => r.Ordinal >= next).OrderBy(r => r.Ordinal).Select(r => (r, "CarriedIn")));
        }
        if (start >= 0)
        {
            int resume = checked((int)Math.Min((ulong)body.Blocks.Length, next / 4096));
            for (int block = Math.Max(start, resume); block < body.Blocks.Length; block++)
            {
                if (TraceTime.Parse(body.Blocks[block].FirstTime).Femtoseconds > to) break;
                foreach (var row in Load(block).Rows)
                {
                    Check(); if (row.Time > to) break;
                    if (row.Time >= from && row.Ordinal >= next && Match(row)) candidates.Add((row, "InWindow"));
                    if (candidates.Count > request.Limit) break;
                }
                if (candidates.Count > request.Limit) break;
            }
        }
        Check(); read += CheckSource(readBudget: options.MaxReadBytes - read);
        Need(read <= options.MaxReadBytes, "ReadLimit", "Index/block verification exceeds the read limit.", TraceOperationResult.ResourceLimit);
        var returned = candidates.Take(request.Limit).ToArray(); bool more = candidates.Count > request.Limit;
        string? cursor = more ? continuations.Create(Context.ContextId, queryIdentity, checked(returned[^1].Row.Ordinal + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)) : null;
        var records = returned.Select(pair =>
        {
            var row = pair.Row; var signal = Header.Signals[row.SignalIndex];
            var sample = new ServiceSample(row.Ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture), new TraceTime(row.Time), signal.ClockDomainId,
                signal.ClockId, row.Delta, row.Phase, signal.InstanceId, signal.SignalId, signal.TypeId,
                new TraceValue(signal.Width, signal.Signed, signal.ValueDomain, row.Bits), signal.Source);
            string? label = null;
            var type = Header.Data.GetProperty("types").EnumerateArray().Single(t => t.GetProperty("id").GetString() == signal.TypeId);
            if (type.TryGetProperty("enumMembers", out var members))
                foreach (var member in members.EnumerateArray()) if (member.GetProperty("encoding").GetString() == row.Bits) label = member.GetProperty("name").GetString();
            return new ServiceTraceRecord(JsonDocument.Parse(ServiceWire.SampleJson(sample)).RootElement.Clone(), signal.CanonicalCellId, pair.Role, label);
        }).ToArray();
        bool covered = from >= TraceTime.Parse(body.Blocks[0].FirstTime).Femtoseconds && to <= TraceTime.Parse(body.Blocks[^1].LastTime).Femtoseconds;
        var result = new ServiceTraceWindow("VerifiedWindow", IndexIdentity, TraceHash, body.SourceGeneration, more, cursor, covered,
            Array.AsReadOnly(records), read, CacheBytes, CacheHits, CacheEvictions);
        Need(Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(result, Json)) <= 262144, "ResponseLimit", "Typed window exceeds the response byte ceiling.", TraceOperationResult.ResourceLimit);
        return result;
    }
    public string Validate(CancellationToken cancellation = default)
    {
        CheckSource(); using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        using var input = File.OpenRead(tracePath); byte[] buffer = new byte[1048576]; int count;
        while ((count = input.Read(buffer)) != 0) { cancellation.ThrowIfCancellationRequested(); TotalReadBytes += count; hash.AppendData(buffer.AsSpan(0, count)); }
        Need(Convert.ToHexStringLower(hash.GetHashAndReset()) == TraceHash, "TraceHash", "Full trace validation failed.", TraceOperationResult.IntegrityMismatch);
        CheckSource(); return "FullArtifactVerified";
    }
    public ServiceResource CreateResource()
    {
        var bindings = Header.Signals.Select(s => new ServiceSourceBinding(s.Source.Path, s.InstanceId, s.SignalId, s.Source));
        return new(Context, new Dictionary<string, ServiceHandler>
        {
            ["trace.open"] = (r, c, token) => { CheckSource(); return new(new { IndexIdentity, TraceHash, Rows, SourceBytes, header = Header.Data, integrity = "RegisteredFullHash" }); },
            ["trace.validate"] = (r, c, token) => new(new { integrity = Validate(token), IndexIdentity, TraceHash }),
            ["trace.window"] = (r, c, token) =>
            {
                var p = r.Parameters; string? Optional(string n) => p.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                var q = new ServiceTraceWindowRequest(p.GetProperty("from").GetString()!, p.GetProperty("to").GetString()!,
                    p.GetProperty("signalIds").EnumerateArray().Select(v => v.GetString()!).ToArray(), p.GetProperty("limit").GetInt32(), Optional("cursor"),
                    p.TryGetProperty("carryIn", out var carry) && carry.GetBoolean(), Optional("instanceId"), Optional("clockDomainId"), Optional("phase"));
                return new(Query(q, token));
            }
        }, sources: bindings, currentWithCancellation: token => { token.ThrowIfCancellationRequested(); CheckSource(false); return Context; },
            projectView: (c, token) => { CheckSource(); return Header.Data; });
    }
}
