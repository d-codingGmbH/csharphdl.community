using System.Globalization;
using System.Numerics;
using CSharpHDL.Eda;
using CSharpHDL.Protocol;
using CSharpHDL.Traces.Mixed;
using static CSharpHDL.Eda.ToolHost.SolverCouplingContract;

namespace CSharpHDL.Eda.ToolHost;

internal sealed record SolverRunPublication(MixedPublication Artifact, string ProvenanceSha256);

internal static class SolverRunTrace
{
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;
    private static readonly MixedSignalKey Driver = new("spice", "driver");
    private static readonly MixedSignalKey Output = new("spice", "out");

    internal static bool MeetsGoal(SolverRunPlan plan, SolverIteration observed)
    {
        if (plan.SampleGoal is {} expected && (observed.Acquisitions is not {} actual || expected.Count != actual.Count ||
            !expected.Zip(actual).All(pair => Stamp(plan.Circuit.EpochFs + pair.First.TimeFs) == pair.Second.TimeFs &&
                pair.First.Bits == pair.Second.Bits)))
            return false;
        return observed.Crossings.Count == plan.Goal.Count && observed.Crossings.Zip(plan.Goal).All(pair =>
        {
            ulong relative = ulong.Parse(pair.First.DeliveryTimeFs, Culture) - plan.Circuit.EpochFs;
            return pair.First.High == pair.Second.High &&
                relative >= pair.Second.EarliestFs && relative <= pair.Second.LatestFs;
        });
    }

    internal static SolverRunPublication Publish(string root, SolverRunPlan plan, SolverIteration observed, CancellationToken token)
    {
        int voltageCount = plan.IncludeDriverTrace ? 2 : 1;
        if (voltageCount * observed.Electrical.Count + observed.Digital.Count > MixedTraceWire.MaximumRecords)
            throw EdaJobFiles.Error("SolverTraceBudget");
        var points = new List<MixedOriginalPoint>();
        var signals = new List<MixedSignal>();
        if (plan.IncludeDriverTrace) AddVoltage(Driver, "0", row => row.DriverVolts);
        AddVoltage(Output, "1", row => row.SenseVolts);
        foreach (string signal in new[] { "DRIVE", "SENSE", "CONTROL" })
        {
            var key = new MixedSignalKey("hdl", signal);
            signals.Add(new(key, "digital", null, null, false, 1, false, "Predicate"));
            points.AddRange(observed.Digital.Where(row => row.Signal == signal).Select(row =>
                new MixedOriginalPoint(new(key, row.TimeFs, row.Phase, checked((int)row.Delta), "2", Stamp((ulong)row.Ordinal)), null, row.Bits)));
        }
        var ordered = points.OrderBy(point => ulong.Parse(point.Address.TimeFs, Culture))
            .ThenBy(point => point.Address.Phase == "Sample" ? 0 : 1)
            .ThenBy(point => point.Address.Delta)
            .ThenBy(point => point.Address.FrameOrdinal, StringComparer.Ordinal)
            .ThenBy(point => ulong.Parse(point.Address.SampleOrdinal, Culture)).ToArray();
        var trace = new MixedTraceDocument(MixedTraceWire.ArtifactSchema, MixedTraceWire.SolverProfile, MixedTraceWire.SolverProfileSha256,
            plan.Origin, Stamp(plan.Circuit.EpochFs), Stamp(plan.Circuit.EpochFs + plan.Circuit.StopFs), true, signals, ordered, []);

        var wire = MixedTraceWire.Encode(trace);
        byte[] traceBytes = Bytes(wire);
        string artifactId = CanonicalJson.Hash(wire);
        var provenanceData = Encode(new
        {
            schema = "chdl.ams.solver-run.trace-provenance.v1", plan.PlanSha256, trace.Origin,
            artifactId, artifactSha256 = EdaJobFiles.Hash(traceBytes),
            traceProfileSha256 = trace.ProfileSha256, timeProjection = SolverCoupling.Profile.GetProperty("rounding"),
            epochFs = trace.FromTimeFs, stopFs = Stamp(plan.Circuit.StopFs), iteration = observed.Number,
            observations = new[]
            {
                new { path = WorkerPath(observed.Number, "spice") + "/work/electrical.tsv", sha256 = observed.ElectricalSha256,
                    rawOrdinals = "ZeroBasedRowsAfterHeader", frames = plan.IncludeDriverTrace ? new[] { "0", "1" } : new[] { "1" },
                    rawTime = "RelativeDecimalSeconds" },
                new { path = WorkerPath(observed.Number, "hdl") + "/control/stdout.log", sha256 = observed.DigitalSha256,
                    rawOrdinals = "ZeroBasedOutputRows", frames = new[] { "2" }, rawTime = "RelativeIntegerFs" }
            },
            voltage = new { rawUnit = "V", originalUnit = "uV", precision = "SmallestRetainedDecimalQuantumPerChannel" },
            crossings = observed.Crossings
        });
        if (observed.Acquisitions is not null)
        {
            var fields = provenanceData.EnumerateObject().ToDictionary(item => item.Name, item => item.Value, StringComparer.Ordinal);
            fields.Add("acquisitions", Encode(new { origin = "Derived", method = "LinearFromTwoOriginals", rows = observed.Acquisitions }));
            provenanceData = Encode(fields);
        }
        byte[] provenance = Bytes(provenanceData);
        EdaJobFiles.Atomic(Path.Combine(root, "trace-provenance.json"), provenance, MaximumProvenanceBytes);
        string traceRoot = Path.Combine(root, "trace");
        Directory.CreateDirectory(traceRoot);
        var published = new MixedTraceStore(traceRoot, () => plan.Origin).Publish(traceBytes, token);
        return new(published, EdaJobFiles.Hash(provenance));

        void AddVoltage(MixedSignalKey key, string frame, Func<SolverAnalogOriginal, string> select)
        {
            int scale = int.MinValue;
            foreach (var row in observed.Electrical)
            {
                var (mantissa, digits) = ParseVoltage(select(row));
                scale = Math.Max(scale, digits);
                points.Add(new(new(key, row.TimeFs, "Sample", 0, frame, Stamp((ulong)row.Ordinal)), Fraction(mantissa, digits), null));
            }
            signals.Add(new(key, "voltage", "uV", Fraction(BigInteger.One, scale), true, null, null, null));
        }
    }

    internal static (BigInteger Mantissa, int Scale) ParseVoltage(string text)
    {
        int exponentAt = text.IndexOf('e', StringComparison.OrdinalIgnoreCase);
        int point = text.IndexOf('.', StringComparison.Ordinal);
        if (point < 0 || exponentAt <= point ||
            !BigInteger.TryParse(text[..exponentAt].Remove(point, 1), NumberStyles.AllowLeadingSign, Culture, out var mantissa) ||
            !int.TryParse(text[(exponentAt + 1)..], NumberStyles.AllowLeadingSign, Culture, out int exponent) ||
            exponent is < -100 or > 100)
            throw EdaJobFiles.Error("SolverTracePrecision");
        int scale = exponentAt - point - 1 - exponent - 6;
        if (scale is < -38 or > 38) throw EdaJobFiles.Error("SolverTracePrecision");
        return (mantissa, scale);
    }

    internal static MixedRational Fraction(BigInteger mantissa, int scale)
    {
        var numerator = scale < 0 ? mantissa * BigInteger.Pow(10, -scale) : mantissa;
        var denominator = BigInteger.Pow(10, Math.Max(0, scale));
        var divisor = BigInteger.GreatestCommonDivisor(BigInteger.Abs(numerator), denominator);
        return new((numerator / divisor).ToString(Culture), (denominator / divisor).ToString(Culture));
    }
}
