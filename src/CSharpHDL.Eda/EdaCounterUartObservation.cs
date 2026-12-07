using System.Globalization;
using System.Text.Json;
using CSharpHDL.Protocol;

namespace CSharpHDL.Eda;

public sealed record EdaCounterUartObservationResult(string Outcome, string Code, bool GoalPassed,
    string GoalHash, string RawSha256, int SampleCount, long SampleRateHz,
    string? CompatibleRootClockHz, int LedTransitions, int? FirstCompleteFrameSample,
    IReadOnlyList<byte> FrameBytes, bool StartupInitializationObserved = false);

/// <summary>Independent arithmetic decoder of original uniform electrical samples, never DUT simulation.</summary>
public static class EdaCounterUartObservation
{
    private static readonly JsonElement GoalData = ReadGoal();
    public static JsonElement Goal => GoalData;
    public static string GoalHash => CanonicalJson.Hash(GoalData, "recordIntegrity");
    private const int Tolerance = 2, SymbolCycles = 217, FrameCycles = 2170, HalfLedCycles = 128;

    public static EdaCounterUartObservationResult Analyze(byte[] raw, long sampleRateHz, int declaredSamples,
        bool truncated = false, bool timebaseValid = true, CancellationToken token = default) =>
        Analyze(raw, sampleRateHz, declaredSamples, truncated, timebaseValid, token,
            GoalHash, SymbolCycles, 24750000, 25250000);

    /// <summary>Checks an Arty sample stream against the frozen reference arithmetic.
    /// The caller qualifies capture freshness, device lineage and instrument timebase separately.</summary>
    public static EdaCounterUartObservationResult AnalyzeArty(byte[] raw, long sampleRateHz, int declaredSamples,
        int instrumentTimebaseUncertaintyPpm, bool truncated = false, bool timebaseValid = true,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(raw);
        const long nominalClockHz = 100000000;
        const double oscillatorTolerance = 50d / 1000000;
        bool admissible = instrumentTimebaseUncertaintyPpm is >= 1 and <= 1000;
        double instrumentTolerance = admissible ? instrumentTimebaseUncertaintyPpm / 1000000d : 0;
        bool selectedCapture = sampleRateHz == 50000000 && declaredSamples == 700000;
        return Analyze(raw, sampleRateHz, declaredSamples, truncated || !selectedCapture,
            admissible && timebaseValid, token, VivadoReferencePlan.BoardHash, 869,
            nominalClockHz * (1 - oscillatorTolerance) / (1 + instrumentTolerance),
            nominalClockHz * (1 + oscillatorTolerance) / (1 - instrumentTolerance));
    }

    private static EdaCounterUartObservationResult Analyze(byte[] raw, long sampleRateHz, int declaredSamples,
        bool truncated, bool timebaseValid, CancellationToken token, string goalHash, int symbolCycles,
        double minimumClockHz, double maximumClockHz)
    {
        ArgumentNullException.ThrowIfNull(raw);
        string hash = EdaJobFiles.Hash(raw);
        EdaCounterUartObservationResult Fail(string outcome, string code, int edges = 0, double? clock = null) =>
            new(outcome, code, false, goalHash, hash, raw.Length, sampleRateHz,
                clock?.ToString("R", CultureInfo.InvariantCulture), edges, null, Array.Empty<byte>());
        if (truncated || raw.Length != declaredSamples) return Fail("Incomplete", "CaptureTruncated");
        if (!timebaseValid) return Fail("Incomplete", "TimebaseUnqualified");
        if (sampleRateHz is < 10000000 or > 500000000 || raw.Length is < 1 or > 16000000 ||
            (long)raw.Length * 1000 > sampleRateHz * 40) return Fail("Invalid", "CaptureLimit");
        var edges = new List<int>();
        for (int i = 0; i < raw.Length; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            if (raw[i] > 3) return Fail("Invalid", "SampleEncoding");
            if (i > 0 && (raw[i] & 1) != (raw[i - 1] & 1))
            {
                if (edges.Count == 20000) return Fail("Invalid", "TransitionLimit");
                edges.Add(i);
            }
        }
        if (edges.Count < 3) return Fail("Incomplete", "CounterTransitionsMissing", edges.Count);
        double samplesPerRoot = (edges[^1] - edges[0]) / (128.0 * (edges.Count - 1));
        double minimum = sampleRateHz / maximumClockHz, maximum = sampleRateHz / minimumClockHz;
        // Finite sampled edges allow a bounded compatible frequency interval. At a
        // declared boundary, use the boundary model and still check every residual.
        double spanError = 2.0 * Tolerance / (128.0 * (edges.Count - 1));
        if (samplesPerRoot + spanError < minimum || samplesPerRoot - spanError > maximum)
            return Fail("Failed", "ClockOutsideGoal", edges.Count, sampleRateHz / samplesPerRoot);
        samplesPerRoot = Math.Clamp(samplesPerRoot, minimum, maximum);
        double clockHz = sampleRateHz / samplesPerRoot;
        int frameCycles = 10 * symbolCycles;
        int frameStep = frameCycles % 256;
        double symbolSamples = symbolCycles * samplesPerRoot, frameSamples = frameCycles * samplesPerRoot;
        if (symbolSamples < 16) return Fail("Incomplete", "SampleResolution", edges.Count, clockHz);
        // One global fit; never refit individual frames or skip bad internal data.
        for (int i = 0; i < edges.Count; i++)
            if (Math.Abs(edges[i] - (edges[0] + i * HalfLedCycles * samplesPerRoot)) > Tolerance)
                return Fail("Failed", "CounterPeriod", edges.Count, clockHz);
        int minimumFrames = 129;
        if (raw.Length < minimumFrames * frameSamples) return Fail("Incomplete", "InsufficientFrames", edges.Count, clockHz);
        var candidates = new List<(int Start, byte First, byte[] Bytes)>();
        int considered = 0;
        for (int start = 1; start < raw.Length && start <= Math.Ceiling(frameSamples); start++)
        {
            if ((raw[start - 1] & 2) == 0 || (raw[start] & 2) != 0) continue;
            if (++considered > 128) return Fail("Invalid", "AlignmentLimit", edges.Count, clockHz);
            token.ThrowIfCancellationRequested();
            double centerStart = start - 0.5;
            int count = (int)Math.Floor((raw.Length - 1 - centerStart) / frameSamples);
            if (count < minimumFrames || count > 512) continue;
            var decoded = new byte[count]; bool valid = true;
            for (int n = 0; n < count && valid; n++)
            {
                double t = centerStart + n * frameSamples;
                int Sample(double position) => (raw[(int)Math.Round(position)] >> 1) & 1;
                if (Sample(t + 0.5 * symbolSamples) != 0 || Sample(t + 9.5 * symbolSamples) != 1) { valid = false; break; }
                byte value = 0;
                for (int b = 0; b < 8; b++) value |= (byte)(Sample(t + (1.5 + b) * symbolSamples) << b);
                decoded[n] = value;
                if ((value & 1) != 0 || n > 0 && value != (byte)((decoded[n - 1] + frameStep) & 255)) valid = false;
            }
            if (!valid || decoded.Distinct().Count() != 128) continue;
            byte initial = decoded[0];
            for (int i = 0; i < raw.Length && valid; i++)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                double r = (i - centerStart) / samplesPerRoot;
                long e = (long)Math.Floor(r);
                int led = (Mod(initial + e + 1, 256) >> 7) & 1;
                if ((raw[i] & 1) != led)
                {
                    double transition = Math.Round((r + initial + 1) / 128.0) * 128 - initial - 1;
                    if (Math.Abs(r - transition) * samplesPerRoot > Tolerance) { valid = false; break; }
                }
                int uart = Uart(r, initial);
                if (((raw[i] >> 1) & 1) != uart)
                {
                    double transition = Math.Round(r / symbolCycles) * symbolCycles;
                    if (Math.Abs(r - transition) * samplesPerRoot > Tolerance || Uart(transition - 0.5, initial) == Uart(transition + 0.5, initial))
                        valid = false;
                }
            }
            if (valid) candidates.Add((start, initial, decoded));
        }
        if (candidates.Count == 0) return Fail("Failed", "WaveformMismatch", edges.Count, clockHz);
        var selected = candidates[0];
        if (candidates.Any(c => c.First != selected.First || Math.Abs(c.Start - selected.Start) > 2 * Tolerance))
            return Fail("Ambiguous", "MultipleInterpretations", edges.Count, clockHz);
        return new("Passed", "CompleteCounterUartMatch", true, goalHash, hash, raw.Length, sampleRateHz,
            clockHz.ToString("R", CultureInfo.InvariantCulture), edges.Count, selected.Start, selected.Bytes);

        int Uart(double rootPosition, int initialByte)
        {
            long edge = (long)Math.Floor(rootPosition), frame = (long)Math.Floor(edge / (double)frameCycles);
            int symbol = Mod(edge, frameCycles) / symbolCycles;
            int value = Mod(initialByte + frame * frameStep, 256);
            return symbol == 0 ? 0 : symbol == 9 ? 1 : (value >> (symbol - 1)) & 1;
        }
    }
    private static int Mod(long value, int modulus) => (int)((value % modulus + modulus) % modulus);
    private static JsonElement ReadGoal()
    {
        using var stream = typeof(EdaCounterUartObservation).Assembly.GetManifestResourceStream("EdaHardware.ObservationGoal.v1.json") ?? throw new InvalidOperationException("Frozen observation goal missing.");
        using var b = new MemoryStream(); stream.CopyTo(b); var goal = CanonicalJson.Parse(b.ToArray(), 32768); CanonicalJson.VerifyIntegrity(goal);
        if (goal.GetProperty("schema").GetString() != "chdl-m14-counter-uart-observation-goal-v1" ||
            goal.GetProperty("referenceArithmetic").GetProperty("symbolSpanRootCycles").GetInt32() != SymbolCycles ||
            goal.GetProperty("referenceArithmetic").GetProperty("frameSpanRootCycles").GetInt32() != FrameCycles ||
            goal.GetProperty("referenceArithmetic").GetProperty("ledTransitionSpacingRootCycles").GetInt32() != HalfLedCycles ||
            goal.GetProperty("acceptance").GetProperty("minimumCompleteConsecutiveFrames").GetInt32() != 129 ||
            goal.GetProperty("phaseAndClockQualification").GetProperty("maximumTimingResidualSamplePositions").GetInt32() != Tolerance ||
            goal.GetProperty("samples").GetProperty("maximumDerivedCaptureDurationMilliseconds").GetInt32() != 40)
            throw new EdaContractException("ObservationGoalVersion", "A different goal requires a separately implemented observation profile.");
        return goal;
    }
}
