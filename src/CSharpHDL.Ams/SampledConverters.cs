using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CSharpHDL.Protocol;

namespace CSharpHDL.Ams;

public sealed class SampledConverterException(string code, string location, string message) : Exception(message)
{
    public string Code { get; } = code;
    public string Location { get; } = location;
}

public sealed record ConverterSample(int Index, string SampleIdentity, string SampleTimeFs, string ObservedTimeFs,
    int OriginalValue, int EffectiveValue, int ClampedValue, int Value, int ReconstructedUv, bool Clipped,
    string? Bits, bool? Control, string? NoiseState, int? NoiseUv, int? QuantizationErrorUv);

public sealed record ConverterSchedule(string EpochFs, string PeriodFs, string PhaseFs, int LatencyCycles,
    string LatencyFs, string SamplePhase, string ObservedPhase, string InitialOutput);

public sealed record ConverterAxis(string Quantity, string Unit, int Precision, int Minimum, int Maximum);

public sealed record ConverterResult(string Schema, string Profile, string ProfileSha256, string Model,
    string Source, string Channel, string RequestSha256, string OriginalStreamSha256, string? Seed,
    ConverterAxis Input, ConverterAxis Output, ConverterSchedule Time, IReadOnlyList<ConverterSample> Samples)
{
    public string SampleKind => "Original";
    public string DerivedPolicy => "SeparateFromOriginalSamples";
}

/// <summary>Deterministic local AMS-0 samples with integer microvolt and exact femtosecond axes.</summary>
public static partial class SampledConverters
{
    public const int MaximumRequestBytes = 131_072;
    public const int MaximumResultBytes = 8_388_608;
    public const int MaximumSamples = 4096;
    public const string RequestSchema = "chdl.ams.sampled-converter.request.v1";
    public const string ResultSchema = "chdl.ams.sampled-converter.result.v1";
    public const string ProfileId = "sampled-converters-v1";
    public const string ProfileSha256 = "4f27e55652c2e17a7c2c1c4b8b1028db24d76456dc05c5db60a0f54709b5ba4e";
    private const string EpochFs = "9007199254740999";
    private const string PeriodFs = "10000000";
    private const string PhaseFs = "2500000";
    private const int StepUv = 4096;
    private const int NoiseAmplitudeUv = 250;
    private static readonly JsonSerializerOptions WireOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly Lazy<JsonElement> Wire = new(ReadWire);

    public static ConverterResult Run(string json, CancellationToken cancellationToken = default) =>
        Evaluate(Admit(json, cancellationToken), cancellationToken);

    internal static AdmittedRequest Admit(string json, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        JsonElement request;
        try { request = CanonicalJson.Parse(json, MaximumRequestBytes); }
        catch (ProtocolContractException error)
        {
            throw Error(error.Code, "/", "Expected a bounded, canonical JSON request.");
        }
        return AdmitParsed(request, cancellationToken);
    }

    public static void WriteResult(ConverterResult result, Stream output)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(output);
        if (result.Samples.Count is < 1 or > MaximumSamples)
            throw Error("ResultBudget", "/samples", "The sample receipt exceeds its sample budget.");
        var payload = JsonSerializer.SerializeToElement(result, WireOptions);
        if (!ClosedJsonSchema.Matches(payload, Wire.Value.GetProperty("$defs").GetProperty("result"), Wire.Value))
            throw Error("ResultShape", "/", "The result does not match the sample receipt schema.");
        var bytes = Encoding.UTF8.GetBytes(CanonicalJson.Canonical(payload));
        if (bytes.Length > MaximumResultBytes)
            throw Error("ResultBudget", "/", "The sample receipt exceeds its byte budget.");
        output.Write(bytes);
    }

    internal sealed record AdmittedRequest(string Model, string Source, bool Adc, ConverterAxis Input, ConverterAxis Output,
        string? Seed, uint NoiseState, string RequestSha256, IReadOnlyList<int> Values, int UnitFactor);

    private static AdmittedRequest AdmitParsed(JsonElement request, CancellationToken token)
    {
        var definitions = Wire.Value.GetProperty("$defs");
        if (request.ValueKind == JsonValueKind.Object && request.TryGetProperty("samples", out var array) &&
            array.ValueKind == JsonValueKind.Array && array.GetArrayLength() is < 1 or > MaximumSamples)
            throw Error("SampleBudget", "/samples", "Submit between one and 4096 original samples.");
        if (!ClosedJsonSchema.Matches(request, definitions.GetProperty("request"), Wire.Value))
            throw Error("RequestShape", "/", "The sample request has an unknown field, missing field or invalid field type.");

        string Text(string name) => request.GetProperty(name).GetString()!;
        string model = Text("model"), source = Text("source");
        bool adc = model == "uniform-adc-8";
        if (!adc && model != "uniform-dac-8") throw Error("Model", "/model", "Choose a registered sampled converter.");
        var time = request.GetProperty("time");
        RequireTime(time, "epochFs", EpochFs);
        RequireTime(time, "periodFs", PeriodFs);
        RequireTime(time, "phaseFs", PhaseFs);

        var input = adc ? new ConverterAxis("voltage", "uV", 1, -1048576, 2097152) : new ConverterAxis("binaryCode", "1", 1, -256, 511);
        var output = adc ? new ConverterAxis("binaryCode", "1", 1, 0, 255) : new ConverterAxis("voltage", "uV", 1, 0, 1044480);
        string unit = request.GetProperty("input").GetProperty("unit").GetString()!;
        int factor = (adc, unit) switch { (true, "V") => 1000000, (true, "mV") => 1000, (true, "uV") or (false, "1") => 1, _ => 0 };
        if (factor == 0) throw Error("Unit", "/input/unit", "Use one of the model's admitted exact units.");
        string? seed = request.GetProperty("seed").GetString();
        uint state = 0;
        if (seed is not null && (!adc || !uint.TryParse(seed, NumberStyles.None, CultureInfo.InvariantCulture, out state) ||
            state == 0 || state.ToString(CultureInfo.InvariantCulture) != seed))
            throw Error("NoiseSeed", "/seed", "ADC noise accepts a nonzero UInt32 decimal seed. DAC noise is unavailable.");

        var originals = request.GetProperty("samples");
        var values = new int[originals.GetArrayLength()];
        int index = 0;
        foreach (var sample in originals.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            values[index] = ReadValue(sample.GetString()!, factor, input, (uint)index);
            index++;
        }

        return new(model, source, adc, input, output, seed, state, CanonicalJson.Hash(request), Array.AsReadOnly(values), factor);
    }

    internal static ConverterResult Evaluate(AdmittedRequest admitted, CancellationToken token)
    {
        var (model, source, adc, input, output, seed, state, requestSha256, values, _) = admitted;
        var stream = JsonSerializer.SerializeToElement(new
        {
            schema = "chdl.ams.original-converter-stream.v1", source, quantity = input.Quantity, unit = input.Unit,
            epochFs = EpochFs, periodFs = PeriodFs, phaseFs = PhaseFs, values
        });
        string streamIdentity = CanonicalJson.Hash(stream);
        var schedule = Schedule(adc);
        var epoch = UInt128.Parse(EpochFs, CultureInfo.InvariantCulture);
        var period = UInt128.Parse(PeriodFs, CultureInfo.InvariantCulture);
        var phase = UInt128.Parse(PhaseFs, CultureInfo.InvariantCulture);
        var latencyFs = UInt128.Parse(schedule.LatencyFs, CultureInfo.InvariantCulture);
        var samples = new ConverterSample[values.Count];
        for (int index = 0; index < samples.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            string identity = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
                streamIdentity + "\n" + index.ToString(CultureInfo.InvariantCulture))));
            UInt128 at = epoch + phase + period * (uint)index;
            var point = EvaluateSample(adc, seed != null, ref state, values[index]);
            samples[index] = new(index, identity, Format(at), Format(at + latencyFs), point.OriginalValue,
                point.EffectiveValue, point.ClampedValue, point.Value, point.ReconstructedUv, point.Clipped, point.Bits,
                point.Control, point.NoiseState, point.NoiseUv, point.QuantizationErrorUv);
        }
        token.ThrowIfCancellationRequested();
        return new(ResultSchema, ProfileId, ProfileSha256, model, source, adc ? "voltage" : "reconstructed",
            requestSha256, streamIdentity, seed, input, output, schedule, Array.AsReadOnly(samples));
    }

    private static ConverterSchedule Schedule(bool adc)
    {
        int latency = adc ? 1 : 2;
        UInt128 latencyFs = UInt128.Parse(PeriodFs, CultureInfo.InvariantCulture) * (uint)latency;
        return new(EpochFs, PeriodFs, PhaseFs, latency, Format(latencyFs), "sample", "settled",
            "AbsentUntilFirstSettledObservation");
    }

    private readonly record struct SampleNumbers(int OriginalValue, int EffectiveValue, int ClampedValue, int Value,
        int ReconstructedUv, bool Clipped, string? Bits, bool? Control, string? NoiseState, int? NoiseUv, int? QuantizationErrorUv);

    private static SampleNumbers EvaluateSample(bool adc, bool noiseEnabled, ref uint state, int original)
    {
        if (!adc)
        {
            int code = Math.Clamp(original, 0, 255);
            int voltage = code * StepUv;
            return new(original, code, code, voltage, voltage, original != code, null, null, null, null, null);
        }

        int noise = 0;
        string? noiseState = null;
        if (noiseEnabled)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            noise = (int)(state % (2 * NoiseAmplitudeUv + 1)) - NoiseAmplitudeUv;
            noiseState = state.ToString(CultureInfo.InvariantCulture);
        }
        int effective = original + noise;
        int limited = Math.Clamp(effective, 0, 1048575);
        int adcCode = limited / StepUv;
        int reconstructed = adcCode * StepUv;
        return new(original, effective, limited, adcCode, reconstructed, limited != effective,
            Convert.ToString(adcCode, 2).PadLeft(8, '0'), adcCode >= 128, noiseState, noise, limited - reconstructed);
    }

    private static int ReadValue(string text, int factor, ConverterAxis axis, ulong index)
    {
        string location = "/samples/" + index.ToString(CultureInfo.InvariantCulture);
        bool negative = text.StartsWith('-');
        var value = text.AsSpan(negative ? 1 : 0);
        int point = value.IndexOf('.');
        var whole = point < 0 ? value : value[..point];
        var fraction = point < 0 ? ReadOnlySpan<char>.Empty : value[(point + 1)..];
        if (whole.IsEmpty || whole.Length > 1 && whole[0] == '0' || point >= 0 && fraction.IsEmpty)
            throw Error("NumericValue", location, "Use a finite canonical decimal without leading zeroes or exponents.");
        BigInteger numerator = 0;
        foreach (char digit in whole) numerator = AddDigit(numerator, digit, location);
        foreach (char digit in fraction) numerator = AddDigit(numerator, digit, location);
        if (negative && numerator.IsZero) throw Error("NumericValue", location, "Negative zero is unavailable.");
        if (negative) numerator = -numerator;
        BigInteger canonical = BigInteger.DivRem(numerator * factor, BigInteger.Pow(10, fraction.Length), out var remainder);
        if (!remainder.IsZero) throw Error("Precision", location, "The input must be representable as an integer in its canonical unit.");
        if (canonical < axis.Minimum || canonical > axis.Maximum) throw Error("InputRange", location, "Value is outside the declared model input range.");
        return (int)canonical;
    }

    private static BigInteger AddDigit(BigInteger value, char digit, string location)
    {
        if (!char.IsAsciiDigit(digit)) throw Error("NumericValue", location, "Only finite decimal digits are admitted.");
        return value * 10 + (digit - '0');
    }

    private static void RequireTime(JsonElement time, string key, string value)
    {
        if (time.GetProperty(key).GetString() != value) throw Error("SampleSchedule", "/time/" + key, "The exact declared sample schedule is required.");
    }

    private static string Format(UInt128 value) => value.ToString(CultureInfo.InvariantCulture);
    private static SampledConverterException Error(string code, string location, string message) => new(code, location, message);

    private static JsonElement ReadWire()
    {
        var assembly = typeof(SampledConverters).Assembly;
        using var profile = assembly.GetManifestResourceStream("Ams.SampledConverterProfile.v1.json")!;
        if (Convert.ToHexStringLower(SHA256.HashData(profile)) != ProfileSha256)
            throw Error("ProfileIdentity", "/", "The compiled sample profile identity differs.");
        using var schema = assembly.GetManifestResourceStream("Ams.SampledConverterWire.v1.json")!;
        using var reader = new StreamReader(schema, new UTF8Encoding(false, true));
        var result = CanonicalJson.Parse(reader.ReadToEnd(), 65536);
        ClosedJsonSchema.EnsureSupported(result);
        return result;
    }
}
