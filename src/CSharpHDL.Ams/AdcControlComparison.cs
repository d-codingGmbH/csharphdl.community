using System.Text.Json;
using System.Text.Json.Serialization;
using CSharpHDL.Protocol;

namespace CSharpHDL.Ams;

public sealed record AdcRegistration(string Model, string ModelId, string DescriptorHash, string Instance, string SourceSha256);
public sealed record AdcComparisonGoal(int NoiseMaximumUv, int QuantizationMaximumUv, string TimeToleranceFs, int BitTolerance, int LatencyCycles);
public sealed record AdcHardwarePoint(string SampleIdentity, string SampleTimeFs, string ObservedTimeFs,
    string Phase, int LatencyCycles, string RawBits, string Control);
public sealed record AdcHardwareCapture(string Schema, string Route, string ProfileSha256, AdcRegistration Registration,
    string Source, string OriginalStreamSha256, string RequestSha256, string Unit, int SourceWidth, int FractionBits,
    int TargetWidth, int TargetFractionBits, AdcComparisonGoal Goal, IReadOnlyList<AdcHardwarePoint> Samples);
public sealed record AdcComparedPoint(int Index, string SampleIdentity, string OriginalTimeFs, string ObservedTimeFs,
    string Phase, int OriginalUv, int EffectiveUv, bool Clipped, int ExpectedCode, string ExpectedBits, string RawHardwareBits,
    int ReconstructedUv, bool Control, int NoiseUv, int QuantizationErrorUv);
public sealed record AdcComparisonResult(string Schema, string Route, string Source, string ProfileSha256, string OriginalStreamSha256,
    string RequestSha256, string HardwareCaptureSha256, AdcRegistration Registration, string? Seed, AdcComparisonGoal Goal,
    ConverterAxis ValidInput, ConverterSchedule Time, string Unit, string SampleKind, string DerivedPolicy, IReadOnlyList<AdcComparedPoint> Samples);

/// <summary>Exact original-point agreement precedes any numerical error evaluation.</summary>
public static class AdcControlComparison
{
    public const string CaptureSchema = "chdl.ams.adc-control.hardware-capture.v1";
    public const string ResultSchema = "chdl.ams.adc-control.comparison.v1";
    public const int MaximumCaptureBytes = 2_097_152;
    public static AdcComparisonGoal Goal { get; } = new(250, 4095, "0", 0, 1);
    public static AdcRegistration Registration { get; } = new(
        "CSharpHDL.Qualification.FixedPoints.AdcControlWitness",
        "c5ba2e286379a5788d7f167cd85a4e3b7faeaff0ea423f905cf51e6a2cc80b6a",
        "4d67f4e7b6da8aadcc83fb153d5ea178268cfa5dbf11de3a163ff0b67e906071",
        "e377046f245b124835a7b17e50482a40185a1740fd518919159df7ff022ef5a7",
        "ecb4eb8d3319c4993c39cb2636d29611f6342294c385292b1a646bff19c4f084");
    private static readonly JsonSerializerOptions Wire = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectRequiredConstructorParameters = true };

    public static AdcComparisonResult Compare(ConverterResult reference, string captureJson,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reference);
        cancellationToken.ThrowIfCancellationRequested();
        JsonElement payload;
        AdcHardwareCapture? capture;
        try
        {
            payload = CanonicalJson.Parse(captureJson, MaximumCaptureBytes);
            capture = payload.Deserialize<AdcHardwareCapture>(Wire);
        }
        catch (Exception error) when (error is JsonException or ProtocolContractException)
        {
            throw Error("CaptureShape", "/", "Expected a bounded, typed hardware capture.");
        }
        if (capture?.Schema != CaptureSchema || capture.Samples is null || capture.Registration is null ||
            capture.Route is not ("native" or "verilog" or "vhdl"))
            throw Error("CaptureShape", "/", "The captured route, registration and original sample set are required.");
        if (reference.Model != "uniform-adc-8" || reference.ProfileSha256 != SampledConverters.ProfileSha256 ||
            capture.ProfileSha256 != reference.ProfileSha256)
            throw Error("SampleProfile", "/profileSha256", "The exact selected ADC profile is required.");
        if (capture.Goal != Goal) throw Error("ComparisonGoal", "/goal", "The immutable comparison goal differs.");
        if (capture.Source != reference.Source || capture.OriginalStreamSha256 != reference.OriginalStreamSha256 ||
            capture.RequestSha256 != reference.RequestSha256 || capture.Registration != Registration)
            throw Error("SampleIdentity", "/registration", "Capture, reference request and registered source identities differ.");
        if (capture.Unit != reference.Input.Unit) throw Error("SampleUnit", "/unit", "Canonical input unit differs.");
        if (capture.SourceWidth != 23 || capture.FractionBits != 12 || capture.TargetWidth != 8 || capture.TargetFractionBits != 0)
            throw Error("SampleScale", "/fractionBits", "The selected source and target scales differ.");
        if (capture.Samples.Count != reference.Samples.Count || capture.Samples.Count is < 1 or > SampledConverters.MaximumSamples)
            throw Error("SampleIdentity", "/samples", "The captured set does not contain every original sample exactly once.");

        for (int i = 0; i < reference.Samples.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var expected = reference.Samples[i];
            var actual = capture.Samples[i];
            string location = "/samples/" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (actual is null || actual.SampleIdentity != expected.SampleIdentity)
                throw Error("SampleIdentity", location, "An original point is missing, replaced or out of order.");
            if (actual.LatencyCycles != reference.Time.LatencyCycles)
                throw Error("SampleLatency", location, "Captured cycle latency differs.");
            if (actual.Phase != reference.Time.ObservedPhase)
                throw Error("SamplePhase", location, "Expected the exact settled observation phase.");
            if (actual.SampleTimeFs != expected.SampleTimeFs || actual.ObservedTimeFs != expected.ObservedTimeFs)
                throw Error("SampleTime", location, "Acquisition or settled time differs at femtosecond precision.");
            if (actual.RawBits != expected.Bits || actual.Control != (expected.Control == true ? "1" : "0"))
                throw Error("HardwareBits", location, "The raw ADC code or its control bit differs.");
        }
        var rows = new AdcComparedPoint[capture.Samples.Count];
        for (int i = 0; i < rows.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var expected = reference.Samples[i];
            var actual = capture.Samples[i];
            int reconstructed = Convert.ToInt32(actual.RawBits, 2) * 4096;
            int noise = expected.EffectiveValue - expected.OriginalValue;
            int error = expected.ClampedValue - reconstructed;
            if (Math.Abs(noise) > Goal.NoiseMaximumUv || error < 0 || error > Goal.QuantizationMaximumUv)
                throw Error("NumericalError", "/samples", "Noise or quantization exceeds its separately declared envelope.");
            rows[i] = new(i, actual.SampleIdentity, expected.SampleTimeFs, actual.ObservedTimeFs, actual.Phase,
                expected.OriginalValue, expected.EffectiveValue, expected.Clipped, expected.Value, expected.Bits!, actual.RawBits,
                reconstructed, actual.Control == "1", noise, error);
        }
        return new(ResultSchema, capture.Route, reference.Source, reference.ProfileSha256, reference.OriginalStreamSha256,
            reference.RequestSha256, CanonicalJson.Hash(payload), capture.Registration, reference.Seed, Goal, reference.Input,
            reference.Time, reference.Input.Unit, "Original", "SeparateFromOriginalSamples", Array.AsReadOnly(rows));
    }

    public static void WriteResult(AdcComparisonResult result, Stream output)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(output);
        if (result.Samples.Count is < 1 or > SampledConverters.MaximumSamples)
            throw Error("ResultBudget", "/samples", "The comparison exceeds the sample budget.");
        var payload = JsonSerializer.SerializeToElement(result, Wire);
        var bytes = System.Text.Encoding.UTF8.GetBytes(CanonicalJson.Canonical(payload));
        if (bytes.Length > SampledConverters.MaximumResultBytes)
            throw Error("ResultBudget", "/", "The comparison exceeds its byte budget.");
        output.Write(bytes);
    }

    private static SampledConverterException Error(string code, string location, string message) => new(code, location, message);
}
