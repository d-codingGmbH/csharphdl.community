using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CSharpHDL.Protocol;

namespace CSharpHDL.Ams;

public sealed record ConverterStreamReceipt(string Schema, string Status, string? RequestHeaderSha256, string CommittedSamples,
    string? LastSampleTimeFs, string? LastObservedTimeFs, ulong CommittedBytes, string ContentSha256, bool Compared,
    string? Code, string? Location);

public static partial class SampledConverters
{
    public const string StreamRequestSchema = "chdl.ams.sampled-converter.stream-request.v2";
    public const string StreamObservationSchema = "chdl.ams.sampled-converter.stream-observations.v2";
    public const string StreamResultSchema = "chdl.ams.sampled-converter.stream-result.v2";
    public const string StreamReceiptSchema = "chdl.ams.sampled-converter.stream-receipt.v2";
    private const int StreamLineBytes = 8192;
    private static readonly UTF8Encoding StreamUtf8 = new(false, true);
    private static readonly JsonSerializerOptions StreamWire = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private sealed record StreamRequest(string Schema, string Model, string Source, JsonElement Input, JsonElement Time,
        string? Seed, string SampleCount);
    private sealed record StreamSample(string Index, string Value);
    private sealed record ObservationHeader(string Schema, string RequestHeaderSha256, string ProfileSha256, string Route);
    private sealed record Observation(string Index, string SampleIdentity, string SampleTimeFs, string ObservedTimeFs,
        string Phase, int LatencyCycles, int Value, string? Bits, bool? Control);

    /// <summary>Evaluates and optionally compares a bounded-record NDJSON stream. The caller owns all streams.</summary>
    public static ConverterStreamReceipt RunStream(Stream input, Stream output, Stream? observations = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        if (!input.CanRead || !output.CanWrite || observations is { CanRead: false } ||
            ReferenceEquals(input, output) || ReferenceEquals(input, observations) || ReferenceEquals(output, observations))
            throw new ArgumentException("Distinct readable inputs and a writable output are required.");

        var source = new StreamLines(input);
        var observed = observations == null ? null : new StreamLines(observations);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        ulong written = 0, bytes = 0;
        string? headerHash = null, lastSample = null, lastObserved = null, route = null, failure = null, location = null;
        var committed = (Samples: 0UL, Bytes: 0UL, SampleTime: (string?)null, ObservedTime: (string?)null,
            Hash: Convert.ToHexStringLower(SHA256.HashData(Array.Empty<byte>())));
        try
        {
            const string headerLocation = "/header";
            var header = Next(source, headerLocation, cancellationToken);
            var request = Decode<StreamRequest>(header, headerLocation);
            if (request.Schema != StreamRequestSchema || !ulong.TryParse(request.SampleCount, NumberStyles.None,
                    CultureInfo.InvariantCulture, out ulong count) || count == 0 || count.ToString(CultureInfo.InvariantCulture) != request.SampleCount)
                throw Error("StreamHeader", headerLocation, "Exact stream schema and a positive canonical sample count are required.");
            var legacy = JsonSerializer.SerializeToElement(new
            {
                schema = RequestSchema, request.Model, request.Source, request.Input, request.Time, request.Seed, samples = new[] { "0" }
            }, WireOptions);
            var configuration = AdmitParsed(legacy, cancellationToken);
            headerHash = CanonicalJson.Hash(header);
            if (observed != null)
            {
                var observationHeader = Decode<ObservationHeader>(Next(observed, "/observations/header", cancellationToken), "/observations/header");
                if (observationHeader.Schema != StreamObservationSchema || observationHeader.RequestHeaderSha256 != headerHash ||
                    observationHeader.ProfileSha256 != ProfileSha256 || observationHeader.Route is not ("native" or "verilog" or "vhdl" or "independent"))
                    throw Error("ObservationContext", "/observations/header", "The observation stream must bind the exact converter request and profile.");
                route = observationHeader.Route;
            }

            var schedule = Schedule(configuration.Adc);
            var first = UInt128.Parse(schedule.EpochFs, CultureInfo.InvariantCulture) + UInt128.Parse(schedule.PhaseFs, CultureInfo.InvariantCulture);
            var period = UInt128.Parse(schedule.PeriodFs, CultureInfo.InvariantCulture);
            var latency = UInt128.Parse(schedule.LatencyFs, CultureInfo.InvariantCulture);
            Publish(new
            {
                schema = StreamResultSchema, requestHeaderSha256 = headerHash, profileSha256 = ProfileSha256, request.Model,
                request.Source, request.Seed, request.SampleCount, configuration.Input, configuration.Output, time = schedule,
                sampleKind = "Original", derivedPolicy = "SeparateFromOriginalSamples", comparisonRoute = route
            });

            uint state = configuration.NoiseState;
            while (written < count)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string index = written.ToString(CultureInfo.InvariantCulture);
                string at = "/samples/" + index;
                var row = Decode<StreamSample>(Next(source, at, cancellationToken), at);
                if (row.Index != index) throw Error("SampleIndex", at, "Expected the next contiguous original sample ordinal.");
                if (row.Value is not { Length: >= 1 and <= 24 }) throw Error("NumericValue", at, "Expected a bounded exact decimal string.");
                int original = ReadValue(row.Value, configuration.UnitFactor, configuration.Input, written);
                string identity = Convert.ToHexStringLower(SHA256.HashData(StreamUtf8.GetBytes(
                    headerHash + "\n" + index + "\n" + original.ToString(CultureInfo.InvariantCulture))));
                UInt128 stamp = checked(first + period * written);
                string sampleTime = Format(stamp), observedTime = Format(checked(stamp + latency));
                var point = EvaluateSample(configuration.Adc, configuration.Seed != null, ref state, original);
                if (observed != null)
                {
                    var capture = Decode<Observation>(Next(observed, at, cancellationToken), at);
                    CompareStreamSample(capture, point, index, identity, sampleTime, observedTime, schedule, at);
                }
                Publish(new { index, sampleIdentity = identity, sampleTimeFs = sampleTime, observedTimeFs = observedTime,
                    phase = schedule.ObservedPhase, schedule.LatencyCycles, values = point });
                lastSample = sampleTime;
                lastObserved = observedTime;
                written++;
                if (written % 4096 == 0) CommitOutput();
            }
            if (source.Read(cancellationToken) != null || observed?.Read(cancellationToken) != null)
                throw Error("SampleCount", "/samples", "The streams contain records beyond the declared coverage.");
        }
        catch (SampledConverterException error) { failure = error.Code; location = error.Location; }
        catch (OperationCanceledException) { failure = "Canceled"; location = "/samples"; }
        catch (IOException) { failure = "StreamIo"; location = "/"; }
        catch (OverflowException) { failure = "StreamRange"; location = "/samples"; }
        try { CommitOutput(); }
        catch (IOException) { failure = "StreamIo"; location = "/"; }
        return new(StreamReceiptSchema, failure == null ? "Completed" : "Incomplete", headerHash,
            committed.Samples.ToString(CultureInfo.InvariantCulture), committed.SampleTime, committed.ObservedTime,
            committed.Bytes, committed.Hash, route != null, failure, location);

        void CommitOutput()
        {
            output.Flush();
            committed = (written, bytes, lastSample, lastObserved, Convert.ToHexStringLower(hash.GetCurrentHash()));
        }

        void Publish<T>(T row)
        {
            cancellationToken.ThrowIfCancellationRequested();
            byte[] data = JsonSerializer.SerializeToUtf8Bytes(row, StreamWire);
            if (data.Length >= StreamLineBytes) throw Error("StreamLineLimit", "/", "A converter output record exceeds its finite byte bound.");
            Span<byte> line = stackalloc byte[StreamLineBytes];
            data.CopyTo(line);
            line[data.Length] = (byte)'\n';
            line = line[..(data.Length + 1)];
            output.Write(line);
            hash.AppendData(line);
            bytes = checked(bytes + (uint)line.Length);
        }
    }

    private static void CompareStreamSample(Observation capture, SampleNumbers expected, string index, string identity,
        string sampleTime, string observedTime, ConverterSchedule schedule, string location)
    {
        if (capture.Index != index || capture.SampleIdentity != identity)
            throw Error("SampleIdentity", location, "The observation does not match the next original sample.");
        if (capture.SampleTimeFs != sampleTime || capture.ObservedTimeFs != observedTime)
            throw Error("SampleTime", location, "The observation differs at femtosecond precision.");
        if (capture.LatencyCycles != schedule.LatencyCycles || capture.Phase != schedule.ObservedPhase)
            throw Error("SampleLatency", location, "The observation latency or phase differs.");
        if (capture.Value != expected.Value || capture.Bits != expected.Bits || capture.Control != expected.Control)
            throw Error("SampleValue", location, "The model value, raw bits or control differs.");
        if (expected.NoiseUv is < -250 or > 250 || expected.QuantizationErrorUv is < 0 or > 4095)
            throw Error("NumericalError", location, "Noise or quantization exceeds the exact ADC comparison goal.");
    }

    private static JsonElement Next(StreamLines reader, string location, CancellationToken token)
    {
        string? line = reader.Read(token);
        if (line == null) throw Error("IncompleteStream", location, "The stream ended before its declared coverage.");
        try { return CanonicalJson.Parse(line, StreamLineBytes); }
        catch (ProtocolContractException) { throw Error("StreamShape", location, "A complete closed JSON record is required."); }
    }

    private static T Decode<T>(JsonElement element, string location) where T : class
    {
        try { return element.Deserialize<T>(StreamWire) ?? throw Error("StreamShape", location, "A record object is required."); }
        catch (JsonException) { throw Error("StreamShape", location, "A complete closed JSON record is required."); }
    }

    private sealed class StreamLines(Stream input)
    {
        private readonly byte[] buffer = new byte[65536], line = new byte[StreamLineBytes];
        private int offset, length;

        internal string? Read(CancellationToken token)
        {
            int used = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (offset == length)
                {
                    length = input.Read(buffer);
                    offset = 0;
                    if (length == 0)
                    {
                        if (used == 0) return null;
                        throw Error("IncompleteStream", "/", "The last record has no newline terminator.");
                    }
                }
                var available = buffer.AsSpan(offset, length - offset);
                int newline = available.IndexOf((byte)'\n');
                int take = newline < 0 ? available.Length : newline;
                if (take > line.Length - used - 1) throw Error("StreamLineLimit", "/", "A record exceeds its finite byte bound.");
                available[..take].CopyTo(line.AsSpan(used));
                used += take;
                offset += take;
                if (newline < 0) continue;
                offset++;
                try { return StreamUtf8.GetString(line, 0, used); }
                catch (DecoderFallbackException) { throw Error("StreamEncoding", "/", "Complete UTF-8 is required."); }
            }
        }
    }
}
