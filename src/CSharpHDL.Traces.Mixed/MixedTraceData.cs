using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using CSharpHDL.Protocol;
using CSharpHDL.Traces;

namespace CSharpHDL.Traces.Mixed;

public sealed record MixedOrigin(string SourceSha256, string ModelSha256, string ConfigurationSha256);
public sealed record MixedSignalKey(string InstanceId, string SignalId);
public sealed record MixedRational(string Numerator, string Denominator);
public sealed record MixedSignal(MixedSignalKey Key, string Quantity, string? Unit, MixedRational? Precision,
    bool Continuous, int? Width, bool? Signed, string? LogicDomain);
public sealed record MixedAddress(MixedSignalKey Key, string TimeFs, string Phase, int Delta, string FrameOrdinal, string SampleOrdinal);
public sealed record MixedOriginalPoint(MixedAddress Address, MixedRational? Value, string? Bits);
public sealed record MixedGap(MixedSignalKey Key, string FromTimeFs, string UntilTimeFs);
public sealed record MixedTraceDocument(string Schema, string Profile, string ProfileSha256, MixedOrigin Origin, string FromTimeFs,
    string ToTimeFs, bool Complete, IReadOnlyList<MixedSignal> Signals, IReadOnlyList<MixedOriginalPoint> Points, IReadOnlyList<MixedGap> Gaps);

internal readonly record struct ExactRational(BigInteger Numerator, BigInteger Denominator) : IComparable<ExactRational>
{
    private static readonly BigInteger NumeratorMinimum = -(BigInteger.One << 127);
    private static readonly BigInteger NumeratorMaximum = (BigInteger.One << 127) - 1;
    private static readonly BigInteger DenominatorMaximum = (BigInteger.One << 128) - 1;

    internal static ExactRational Read(MixedRational? value)
    {
        if (value is null || !TryInteger(value.Numerator, out var numerator) || !TryInteger(value.Denominator, out var denominator) ||
            !Bounded(numerator, denominator) || BigInteger.GreatestCommonDivisor(BigInteger.Abs(numerator), denominator) != 1)
            throw MixedTraceWire.Error("SampleRational", "Use a reduced signed Int128 rational with a positive UInt128 denominator.");
        return new(numerator, denominator);
    }

    internal MixedRational Wire()
    {
        BigInteger gcd = BigInteger.GreatestCommonDivisor(BigInteger.Abs(Numerator), Denominator);
        BigInteger numerator = Numerator / gcd, denominator = Denominator / gcd;
        if (!Bounded(numerator, denominator)) throw MixedTraceWire.Error("PrecisionLimit", "Exact derived rational exceeds the retained representation.", TraceOperationResult.Unsupported);
        return new(numerator.ToString(CultureInfo.InvariantCulture), denominator.ToString(CultureInfo.InvariantCulture));
    }

    public int CompareTo(ExactRational other) => (Numerator * other.Denominator).CompareTo(other.Numerator * Denominator);
    internal ExactRational Scale(BigInteger numerator, BigInteger denominator) => new(Numerator * numerator, Denominator * denominator);
    internal ExactRational Add(ExactRational other) => new(Numerator * other.Denominator + other.Numerator * Denominator, Denominator * other.Denominator);
    internal ExactRational Subtract(ExactRational other) => Add(other.Scale(-1, 1));

    private static bool Bounded(BigInteger numerator, BigInteger denominator) =>
        numerator >= NumeratorMinimum && numerator <= NumeratorMaximum && denominator >= 1 && denominator <= DenominatorMaximum;
    private static bool TryInteger(string? text, out BigInteger value)
    {
        value = default;
        return text is { Length: >= 1 and <= 40 } && BigInteger.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value) &&
            value.ToString(CultureInfo.InvariantCulture) == text;
    }
}

/// <summary>One additive local trace profile. Digital v1 wire and runtime remain separate.</summary>
public static class MixedTraceWire
{
    public const string Profile = "mixed-original-trace-v1";
    public const string ProfileSha256 = "8669b2a55cc910516fb7aff7699b568852d8d0af41452091292af06ef2d554f4";
    public const string SolverProfile = "mixed-solver-originals-v1";
    public static JsonElement SolverProfileDeclaration { get; } = LoadSolverProfile();
    public static string SolverProfileSha256 { get; } = CanonicalJson.Hash(SolverProfileDeclaration);
    public const string ArtifactSchema = "chdl.trace.mixed.artifact.v1";
    public const string QuerySchema = "chdl.trace.mixed.query.v1";
    public const string MeasurementSchema = "chdl.trace.mixed.measurement.v1";
    public const int MaximumArtifactBytes = 4194304;
    public const int MaximumRequestBytes = 65536;
    public const int MaximumRecords = 4096;
    private static readonly string[] Phases = ["StartupSettled", "Before", "Stimulus", "Sample", "IntakeSettle",
        "PreCommit", "Evaluate", "Commit", "Propagate", "Settled"];
    internal static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectRequiredConstructorParameters = true };

    public static JsonElement Encode<T>(T value) => JsonSerializer.SerializeToElement(value, Json);
    internal static string? ProfileHash(string? profile) => profile switch
    {
        Profile => ProfileSha256,
        SolverProfile => SolverProfileSha256,
        _ => null
    };

    private static JsonElement LoadSolverProfile()
    {
        using var resource = typeof(MixedTraceWire).Assembly.GetManifestResourceStream("Mixed.SolverOriginals.v1.json")!;
        using var data = new MemoryStream();
        resource.CopyTo(data);
        return CanonicalJson.Parse(data.ToArray(), 4096);
    }

    public static JsonElement Capabilities() => Capabilities(Profile, ProfileSha256, ["publish", "query", "measure"]);

    public static JsonElement SolverQueryCapabilities() => Capabilities(SolverProfile, SolverProfileSha256, ["query", "measure"]);

    private static JsonElement Capabilities(string profile, string profileSha256, string[] operations) =>
        Encode(new { schema = "chdl.trace.mixed.capabilities.v1", profile, profileSha256, operations, exactTime = "UInt128Fs",
        digitalCompatibility = "chdl.trace.request.v1", maximumRecords = MaximumRecords, maximumPageRecords = 256,
        maximumPageBytes = 131072, maximumPages = 256, maximumGaps = 128, maximumDisplayRows = 2048,
        sourceModes = new[] { "CurrentCatalogVerified", "ArtifactBoundHistorical" }, implicitExecution = false });

    public static MixedOrigin ParseOrigin(ReadOnlyMemory<byte> data)
    {
        var origin = Parse<MixedOrigin>(data, 4096, "OriginShape").Value;
        ValidateOrigin(origin);
        return origin;
    }

    internal static (T Value, JsonElement Data) Parse<T>(ReadOnlyMemory<byte> bytes, int cap, string code) where T : class
    {
        try
        {
            var data = CanonicalJson.Parse(bytes, cap);
            T? value = data.Deserialize<T>(Json);
            return (value ?? throw Error(code, "An exact closed record is required."), data);
        }
        catch (ProtocolContractException error) when (error.Code == "PayloadLimit")
        { throw Error("ResourceLimit", "The encoded record exceeds its admitted byte budget.", TraceOperationResult.ResourceLimit); }
        catch (Exception error) when (error is JsonException or ProtocolContractException)
        { throw Error(code, "The record has missing, unknown or invalid fields."); }
    }

    internal static void ValidateOrigin(MixedOrigin? origin)
    {
        if (origin is null || !IsHash(origin.SourceSha256) || !IsHash(origin.ModelSha256) || !IsHash(origin.ConfigurationSha256))
            throw Error("OriginShape", "Source, model and configuration require exact SHA-256 identities.");
    }

    internal static bool IsHash(string? value) => value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    internal static bool IsId(string? value) => value is { Length: >= 1 and <= 128 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '-' or '_' or '.');
    internal static bool IsKey(MixedSignalKey? key) => key is not null && IsId(key.InstanceId) && IsId(key.SignalId);
    internal static int PhaseRank(string phase) => Array.IndexOf(Phases, phase);
    internal static UInt128 Time(string value) => TraceTime.Parse(value).Femtoseconds;
    internal static ulong Ordinal(string? value) => value is { Length: >= 1 and <= 20 } && ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var result) &&
        result.ToString(CultureInfo.InvariantCulture) == value ? result : throw Error("SampleOrdinal", "A canonical original coordinate is required.");
    internal static int UnitFactor(string quantity, string? unit) => (quantity, unit) switch
    {
        ("voltage", "V") => 1000000, ("voltage", "mV") => 1000, ("voltage", "uV") or ("binaryCode", "1") => 1,
        _ => throw Error("SampleUnit", "The requested unit is incompatible with this axis.", TraceOperationResult.Unsupported)
    };
    internal static TraceContractException Error(string code, string message, TraceOperationResult result = TraceOperationResult.InvalidRequest) => new(code, message, result);
}

internal sealed class MixedArtifact
{
    internal MixedTraceDocument Document { get; }
    internal JsonElement Data { get; }
    internal string Identity { get; }
    internal IReadOnlyDictionary<MixedSignalKey, MixedSignal> Signals { get; }
    internal UInt128 From { get; }
    internal UInt128 To { get; }

    private MixedArtifact(MixedTraceDocument document, JsonElement data, Dictionary<MixedSignalKey, MixedSignal> signals, UInt128 from, UInt128 to)
    { Document = document; Data = data; Identity = CanonicalJson.Hash(data); Signals = signals; From = from; To = to; }

    internal static MixedArtifact Read(ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        var (doc, data) = MixedTraceWire.Parse<MixedTraceDocument>(bytes, MixedTraceWire.MaximumArtifactBytes, "ArtifactShape");
        if (doc.Schema != MixedTraceWire.ArtifactSchema || MixedTraceWire.ProfileHash(doc.Profile) is not string profileHash || doc.ProfileSha256 != profileHash)
            throw MixedTraceWire.Error("UnsupportedProfile", "The exact declared mixed-trace profile is required.", TraceOperationResult.Unsupported);
        MixedTraceWire.ValidateOrigin(doc.Origin);
        UInt128 from = MixedTraceWire.Time(doc.FromTimeFs), to = MixedTraceWire.Time(doc.ToTimeFs);
        if (from > to) throw MixedTraceWire.Error("Window", "Artifact coverage is reversed.");
        if (doc.Signals is null || doc.Signals.Count is < 1 or > 32 || doc.Points is null || doc.Points.Count is < 1 or > MixedTraceWire.MaximumRecords ||
            doc.Gaps is null || doc.Gaps.Count > 128)
            throw MixedTraceWire.Error("ArtifactLimit", "Artifact exceeds the complete signal, record or gap budget.", TraceOperationResult.ResourceLimit);
        var signals = new Dictionary<MixedSignalKey, MixedSignal>();
        foreach (var signal in doc.Signals)
        {
            token.ThrowIfCancellationRequested();
            if (signal is null || !MixedTraceWire.IsKey(signal.Key) || !signals.TryAdd(signal.Key, signal))
                throw MixedTraceWire.Error("SignalIdentity", "Mixed signals require unique instance and channel identities.");
            if (signal.Quantity == "digital")
            {
                if (signal.Unit is not null || signal.Precision is not null || signal.Continuous || signal.Width is null || signal.Signed is null)
                    throw MixedTraceWire.Error("ValueType", "Digital traces retain the exact logic declaration without a numerical axis.");
                _ = new TraceValue(signal.Width.Value, signal.Signed.Value, signal.LogicDomain!, new string('0', Math.Clamp(signal.Width.Value, 0, 4096)));
            }
            else
            {
                if (signal.Width is not null || signal.Signed is not null || signal.LogicDomain is not null || signal.Quantity == "binaryCode" && signal.Continuous)
                    throw MixedTraceWire.Error("ValueType", "Numerical channels require an explicit valid declared axis.");
                _ = MixedTraceWire.UnitFactor(signal.Quantity, signal.Unit);
                if (signal.Unit != (signal.Quantity == "voltage" ? "uV" : "1") || ExactRational.Read(signal.Precision).Numerator <= 0)
                    throw MixedTraceWire.Error("AxisPrecision", "Use the canonical axis and a positive retained quantum.");
            }
        }
        var originalOrdinals = new HashSet<(ulong, ulong)>();
        (UInt128, int, int, ulong, ulong)? previous = null;
        foreach (var point in doc.Points)
        {
            token.ThrowIfCancellationRequested();
            if (point?.Address is null || !MixedTraceWire.IsKey(point.Address.Key) || !signals.TryGetValue(point.Address.Key, out var signal))
                throw MixedTraceWire.Error("SignalIdentity", "Point does not reference a declared instance and signal.");
            var a = point.Address;
            UInt128 time = MixedTraceWire.Time(a.TimeFs);
            int phase = MixedTraceWire.PhaseRank(a.Phase);
            ulong frame = MixedTraceWire.Ordinal(a.FrameOrdinal), sample = MixedTraceWire.Ordinal(a.SampleOrdinal);
            var order = (time, phase, a.Delta, frame, sample);
            if (phase < 0 || a.Delta < 0 || time < from || time > to || !originalOrdinals.Add((frame, sample)) ||
                previous.HasValue && previous.Value.CompareTo(order) >= 0)
                throw MixedTraceWire.Error("SampleOrder", "Original coordinates must be complete, unique and chronological within coverage.");
            previous = order;
            if (signal.Quantity == "digital")
            {
                bool acquired = doc.Profile == MixedTraceWire.SolverProfile && a.Key == new MixedSignalKey("hdl", "SENSE") &&
                    signal.LogicDomain == "Predicate";
                if (point.Value is not null || a.Phase == "Sample" && !acquired)
                    throw MixedTraceWire.Error("ValueType", "Digital observations preserve their original event phase.");
                _ = new TraceValue(signal.Width!.Value, signal.Signed!.Value, signal.LogicDomain!, point.Bits!);
            }
            else
            {
                if (point.Bits is not null || a.Phase is not ("Sample" or "Settled"))
                    throw MixedTraceWire.Error("ValueType", "Exact numerical samples belong to the declared acquisition or settled phase.");
                _ = ExactRational.Read(point.Value);
            }
        }
        var intervals = new Dictionary<MixedSignalKey, UInt128>();
        foreach (var gap in doc.Gaps)
        {
            token.ThrowIfCancellationRequested();
            if (gap is null || !MixedTraceWire.IsKey(gap.Key) || !signals.ContainsKey(gap.Key))
                throw MixedTraceWire.Error("SignalIdentity", "A gap must reference a declared signal.");
            UInt128 start = MixedTraceWire.Time(gap.FromTimeFs), end = MixedTraceWire.Time(gap.UntilTimeFs);
            if (start < from || start >= end || end > to || intervals.TryGetValue(gap.Key, out var prior) && start < prior ||
                doc.Points.Any(p => p.Address.Key == gap.Key && MixedTraceWire.Time(p.Address.TimeFs) is var time && time >= start && time < end))
                throw MixedTraceWire.Error("CaptureGap", "Gaps must be disjoint, ordered and contain no original samples.");
            intervals[gap.Key] = end;
        }
        return new(doc, data, signals, from, to);
    }
}
