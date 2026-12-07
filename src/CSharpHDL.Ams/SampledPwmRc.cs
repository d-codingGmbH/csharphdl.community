using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using CSharpHDL.Protocol;

namespace CSharpHDL.Ams;

public sealed record RcRational(string Numerator, string Denominator);
public sealed record RcVoltage(int Index, int FineTick, string TimeFs, string Phase, RcRational Value);
public sealed record PwmEdge(int FineTick, string TimeFs, string Phase, string Bits);

/// <summary>Selected grid-sampled PWM/RC reference in exact rational microvolts.</summary>
public static class SampledPwmRc
{
    public const string ProfileSha256 = "8669b2a55cc910516fb7aff7699b568852d8d0af41452091292af06ef2d554f4";
    private const int FineStep = 5_000_000;
    private const int LastTick = 16;
    private const int HighUv = 1_000_000;
    private const ulong OriginFs = 9007199257240999;
    private static readonly JsonSerializerOptions Wire = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectRequiredConstructorParameters = true };
    private sealed record Request(string Schema, string ProfileSha256, string StepFs, string InitialPhase);

    public static JsonElement Run(string requestJson)
    {
        JsonElement payload;
        Request? request;
        try
        {
            payload = CanonicalJson.Parse(requestJson, 2048);
            request = payload.Deserialize<Request>(Wire);
        }
        catch (Exception error) when (error is JsonException or ProtocolContractException)
        {
            throw Error("RefinementRequest", "/", "Expected a bounded, typed refinement input.");
        }
        if (request?.Schema != "chdl.ams.pwm-rc.request.v1" || request.ProfileSha256 != ProfileSha256)
            throw Error("RefinementProfile", "/profileSha256", "The declared refinement profile differs.");
        if (request.InitialPhase != "Sample")
            throw Error("SamplePhase", "/initialPhase", "The original voltage axis uses the acquisition phase.");
        int stride = request.StepFs switch { "5000000" => 1, "10000000" => 2,
            _ => throw Error("RefinementStep", "/stepFs", "Choose one of the two frozen sample steps.") };
        var voltages = new List<RcVoltage>();
        var edges = new List<PwmEdge>();
        string? previous = null;
        for (int tick = 0; tick <= LastTick; tick++)
        {
            string drive = Drive(tick) == HighUv ? "1" : "0";
            if (drive == previous) continue;
            edges.Add(new(tick, Stamp(tick), "Stimulus", drive));
            previous = drive;
        }
        long denominator = 1, numerator = 0;
        int retained = stride == 1 ? 3 : 9;
        int scale = stride == 1 ? 4 : 16;
        for (int tick = 0; tick <= LastTick; tick += stride)
        {
            long common = Gcd(numerator, denominator);
            voltages.Add(new(voltages.Count, tick, Stamp(tick), "Sample", new(Format(numerator / common), Format(denominator / common))));
            if (tick == LastTick) break;
            // Every declared digital edge lies on both original grids. The exact
            // RC solution over one step is a rational affine map of the previous point.
            numerator = checked(numerator * retained + Drive(tick) * denominator * (scale - retained));
            denominator = checked(denominator * scale);
        }
        return JsonSerializer.SerializeToElement(new
        {
            schema = "chdl.ams.pwm-rc.result.v1", profileSha256 = ProfileSha256,
            requestSha256 = CanonicalJson.Hash(payload), stepFs = request.StepFs, unit = "uV", phase = "Sample",
            inputMinimumUv = 0, inputMaximumUv = HighUv, originalCount = voltages.Count,
            samples = voltages, digitalStimulus = edges, derivedSamples = Array.Empty<RcVoltage>()
        }, Wire);
    }

    private static int Drive(int fineTick) => fineTick < LastTick && (fineTick & 4) == 0 ? HighUv : 0;
    private static string Stamp(int i) => (OriginFs + (ulong)i * FineStep).ToString(CultureInfo.InvariantCulture);
    private static string Format(long value) => value.ToString(CultureInfo.InvariantCulture);
    private static long Gcd(long numerator, long denominator)
    {
        while (denominator != 0) (numerator, denominator) = (denominator, numerator % denominator);
        return numerator;
    }
    private static SampledConverterException Error(string code, string location, string message) => new(code, location, message);
}
