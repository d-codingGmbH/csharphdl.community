using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using CSharpHDL.Protocol;
using CSharpHDL.Traces;

namespace CSharpHDL.Services;

public sealed record ServiceVcdSignalBinding(string SignalId, string VcdPath, int Width);
public sealed record ServiceVcdFileReceipt(string ContentHash, long ContentBytes, ulong Frames,
    ulong Samples, string From, string To, IReadOnlyList<string> Losses)
{
    public IReadOnlyList<ServiceVcdSignalBinding> SignalBindings { get; init; } = Array.Empty<ServiceVcdSignalBinding>();
}

public static partial class ServiceVcd
{
    private const long MaximumFileBytes = 8589934592;
    internal const int MaximumWideFileSignals = 256;
    private static readonly string[] WideFileLosses = [.. DeclaredLosses, "clock-root assignment and logical signal identities outside the export receipt"];

    /// <summary>Import a pinned plain 1fs VCD into a complete, indexable recording.</summary>
    public static ServiceVcdFileReceipt ImportFile(string input, string expectedHash, string output,
        bool acknowledgeLoss, CancellationToken token = default)
        => ImportFile(input, expectedHash, output, "0", acknowledgeLoss, token);

    /// <summary>Import a pinned plain 1fs VCD at an explicit physical time origin.</summary>
    public static ServiceVcdFileReceipt ImportFile(string input, string expectedHash, string output, string origin,
        bool acknowledgeLoss, CancellationToken token = default) => Guard(() =>
    {
        Need(acknowledgeLoss, "LossAcknowledgement", "Import requires explicit loss acknowledgement.");
        UInt128 originTime = TraceTime.Parse(origin).Femtoseconds;
        Need(Path.IsPathFullyQualified(input) && TraceWire.IsHash(expectedHash), "VcdInput", "An absolute pinned VCD input is required.");
        TraceFileBoundary.RejectLinks(input);
        ulong frames = 0, samples = 0, first = 0, last = 0;
        using var source = new FileStream(input, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
        Need(source.Length is > 0 and <= MaximumFileBytes, "FormatLimit", "VCD file exceeds its finite file envelope.", TraceOperationResult.ResourceLimit);
        Variable[] Pass(Action<int, Frame> record)
        {
            source.Position = 0;
            using var sha = SHA256.Create();
            using var hashing = new CryptoStream(source, sha, CryptoStreamMode.Read, leaveOpen: true);
            using var reader = new StreamReader(hashing, Utf8, detectEncodingFromByteOrderMarks: false, bufferSize: 65536, leaveOpen: true);
            var word = new StringBuilder(128);
            var buffer = new char[32768]; int length = 0, offset = 0;
            int ReadChar()
            {
                if (offset == length)
                {
                    token.ThrowIfCancellationRequested();
                    length = reader.Read(buffer); offset = 0;
                    if (length == 0) return -1;
                    Need(source.Position <= MaximumFileBytes, "FormatLimit", "VCD input grew beyond its finite envelope.", TraceOperationResult.ResourceLimit);
                }
                return buffer[offset++];
            }
            string? Next()
            {
                int ch;
                do { ch = ReadChar(); } while (ch >= 0 && char.IsWhiteSpace((char)ch));
                if (ch < 0) return null;
                word.Clear();
                do
                {
                    Need(word.Length < 4097, "VcdToken", "A VCD token exceeds its finite width.", TraceOperationResult.ResourceLimit);
                    word.Append((char)ch); ch = ReadChar();
                } while (ch >= 0 && !char.IsWhiteSpace((char)ch));
                return word.ToString();
            }
            var definitions = ParseTokens(Next, record);
            Need(Convert.ToHexStringLower(sha.Hash!) == expectedHash, "VcdHash", "VCD input differs from its pinned hash.", TraceOperationResult.IntegrityMismatch);
            token.ThrowIfCancellationRequested();
            return definitions;
        }
        var variables = Pass((count, frame) =>
        {
            if (frames++ == 0) first = frame.Time;
            last = frame.Time; samples += (ulong)count;
            Need(originTime <= UInt128.MaxValue - last, "RelativeTimeRange", "Imported physical time exceeds UInt128.");
        });
        var header = SyntheticHeader(variables, expectedHash, "imported-" + expectedHash[..24]);
        header["sampleCount"] = samples.ToString(CultureInfo.InvariantCulture);
        string headerText = CanonicalJson.Canonical(CanonicalJson.Parse(header.ToJsonString(), 16384));
        var parsed = ServiceTraceFormat.ParseHeader(Utf8.GetBytes(headerText));
        return PublishFile(output, write =>
        {
            write(headerText);
            ulong ordinal = 0;
            var confirmed = Pass((count, frame) =>
            {
                Need(count == parsed.Signals.Count && ordinal + (ulong)count <= samples, "VcdChanged", "VCD changed between parsing passes.", TraceOperationResult.Stale);
                for (int i = 0; i < count; i++) write(SampleRow(parsed.Signals[i], ordinal++, originTime + frame.Time, frame.Values[i]));
            });
            Need(ordinal == samples && confirmed.Length == variables.Length, "VcdChanged", "VCD coverage changed between parsing passes.", TraceOperationResult.Stale);
            return (frames, samples, (originTime + first).ToString(CultureInfo.InvariantCulture), (originTime + last).ToString(CultureInfo.InvariantCulture));
        }, token) with
        {
            SignalBindings = Array.AsReadOnly(variables.Select((variable, i) =>
                new ServiceVcdSignalBinding(parsed.Signals[i].SignalId, variable.Path, variable.Width)).ToArray())
        };
    });

    /// <summary>Export complete final states from a verified index to a plain 1fs VCD.</summary>
    public static ServiceVcdFileReceipt ExportFile(ServiceTraceIndex index, ServiceTraceWindowRequest request, string origin,
        string output, bool acknowledgeLoss, CancellationToken token = default)
        => ExportFile(index, request, origin, output, acknowledgeLoss, MaximumFileBytes, token);

    internal static ServiceVcdFileReceipt ExportFile(ServiceTraceIndex index, ServiceTraceWindowRequest request, string origin,
        string output, bool acknowledgeLoss, long maximumBytes, CancellationToken token) => Guard(() =>
    {
        Need(acknowledgeLoss, "LossAcknowledgement", "Export requires explicit loss acknowledgement.");
        Need(request.Cursor == null && !request.CarryIn && request.Phase == null &&
            (!index.Header.IsWide || request.BitOffset == null && request.BitCount == null) &&
            request.SignalIds.Count >= 1 && request.SignalIds.Count <= (index.Header.IsWide ? MaximumWideFileSignals : 32) &&
            request.SignalIds.Distinct(StringComparer.Ordinal).Count() == request.SignalIds.Count,
            "ProjectionSelection", "Select complete, distinct signals within the file projection profile.");
        UInt128 from = TraceTime.Parse(request.From).Femtoseconds, to = TraceTime.Parse(request.To).Femtoseconds;
        UInt128 baseTime = TraceTime.Parse(origin).Femtoseconds;
        Need(from >= baseTime && to >= from && to - baseTime <= long.MaxValue, "RelativeTimeRange", "Relative 1-fs ticks must fit signed 64 bits.");
        var indices = request.SignalIds.Select(id =>
        {
            Need(index.Header.SignalIndices.TryGetValue(id, out int n), "UnknownSignal", "Signal is not in the recording.");
            return n;
        }).Where(n => (request.InstanceId == null || request.InstanceId == index.Header.Signals[n].InstanceId) &&
            (request.ClockDomainId == null || request.ClockDomainId == index.Header.Signals[n].ClockDomainId)).ToArray();
        Need(indices.Length > 0 && (!index.Header.IsWide || indices.Length == request.SignalIds.Count),
            "EmptySelection", "Selectors do not identify the complete requested signal set.");
        var signals = indices.Select(n => index.Header.Signals[n]).ToArray();
        var paths = signals.Select(s => s.InstancePath.Split('/').Select(Name).Append(Name(s.SignalId.Split('/')[^1])).ToArray()).ToArray();
        Need(paths.Select(p => string.Join('/', p)).Distinct(StringComparer.Ordinal).Count() == paths.Length, "VcdNameCollision", "Distinct logical signals must have distinct exported hierarchy names.");
        var position = indices.Select((signal, n) => (signal, n)).ToDictionary(p => p.signal, p => p.n);
        return PublishFile(output, write =>
        {
            write("$version CSharpHDL file projection $end"); write("$timescale 1fs $end");
            string[] scope = [];
            foreach (int i in Enumerable.Range(0, signals.Length).OrderBy(i => string.Join('/', paths[i]), StringComparer.Ordinal))
            {
                string[] desired = paths[i][..^1]; int common = 0;
                while (common < scope.Length && common < desired.Length && scope[common] == desired[common]) common++;
                for (int n = common; n < scope.Length; n++) write("$upscope $end");
                for (int n = common; n < desired.Length; n++) write("$scope module " + desired[n] + " $end");
                write($"$var wire {signals[i].Width.ToString(CultureInfo.InvariantCulture)} {Code(i)} {paths[i][^1]} $end");
                scope = desired;
            }
            foreach (string _ in scope) write("$upscope $end");
            write("$enddefinitions $end");
            ulong frames = 0;
            UInt128? time = null, first = null;
            var bits = new string?[signals.Length];
            void Flush()
            {
                if (time == null) return;
                Need(bits.All(b => b != null), "MissingSettledFrame", "Every projected timestamp requires complete settled selected state.", TraceOperationResult.Incomplete);
                write("#" + (time.Value - baseTime).ToString(CultureInfo.InvariantCulture));
                for (int i = 0; i < bits.Length; i++) write("b" + bits[i]!.ToLowerInvariant() + " " + Code(i));
                frames++; first ??= time;
                Array.Clear(bits);
            }
            index.VisitRows(from, to, row =>
            {
                if (!position.TryGetValue(row.SignalIndex, out int i)) return;
                if (time != row.Time) { Flush(); time = row.Time; }
                if (row.Phase is "Settled" or "StartupSettled") bits[i] = row.Bits;
            }, token);
            Flush(); Need(frames != 0, "MissingSettledFrame", "No settled selected state occurred inside the requested window.", TraceOperationResult.Incomplete);
            return (frames, checked(frames * (ulong)signals.Length), first!.Value.ToString(CultureInfo.InvariantCulture), time!.Value.ToString(CultureInfo.InvariantCulture));
        }, token, maximumBytes) with
        {
            Losses = Array.AsReadOnly(index.Header.IsWide ? WideFileLosses : DeclaredLosses),
            SignalBindings = Array.AsReadOnly(signals.Select((signal, i) =>
                new ServiceVcdSignalBinding(signal.SignalId, string.Join('/', paths[i]), signal.Width)).ToArray())
        };
    });

    private static ServiceVcdFileReceipt PublishFile(string output, Func<Action<string>, (ulong Frames, ulong Samples, string From, string To)> fill,
        CancellationToken token, long maximumBytes = MaximumFileBytes)
    {
        Need(Path.IsPathFullyQualified(output), "VcdOutput", "An absolute fresh output path is required.");
        TraceFileBoundary.RejectLinks(output); token.ThrowIfCancellationRequested();
        Need(!File.Exists(output), "VcdOutput", "The requested output already exists.");
        string temporary = output + ".partial-" + Guid.NewGuid().ToString("N"); long length = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        try
        {
            (ulong frames, ulong samples, string from, string to) receipt;
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
            {
                receipt = fill(line =>
                {
                    token.ThrowIfCancellationRequested();
                    byte[] bytes = Utf8.GetBytes(line + "\n");
                    length += bytes.Length;
                    Need(length <= maximumBytes, "FormatLimit", "Projection exceeds its finite file envelope.", TraceOperationResult.ResourceLimit);
                    hash.AppendData(bytes); stream.Write(bytes);
                });
                stream.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested(); TraceFileBoundary.RejectLinks(output);
            File.Move(temporary, output);
            return new(Convert.ToHexStringLower(hash.GetHashAndReset()), length, receipt.frames, receipt.samples, receipt.from, receipt.to,
                Array.AsReadOnly(DeclaredLosses));
        }
        finally { File.Delete(temporary); }
    }
}
