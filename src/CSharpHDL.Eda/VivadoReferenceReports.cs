using System.Globalization;
using System.Text.RegularExpressions;
using static CSharpHDL.Eda.EdaJobFiles;

namespace CSharpHDL.Eda;

public sealed record VivadoStageResources(string Stage, int LogicalLuts, int Registers, int Carry4, int SliceLuts,
    IReadOnlyDictionary<string, int> Primitives);
public sealed record VivadoEndpointTiming(string Corner, string Check, string Clock, string Source, string Endpoint, decimal SlackPs);
public sealed record VivadoIoObservation(string Port, string NativePort, string Pin, string Classification, decimal? MinDelayPs, decimal? MaxDelayPs);
public sealed record VivadoReferenceMetrics(IReadOnlyList<VivadoStageResources> Resources, IReadOnlyList<VivadoEndpointTiming> Endpoints,
    IReadOnlyList<VivadoIoObservation> Io, int RouteNets, int TimingExceptions, decimal WorstSetupPs, decimal WorstHoldPs,
    bool MeetsTiming, bool MeetsResources);

internal static class VivadoReferenceReports
{
    private const string Part = "xc7a100tcsg324-1";
    private const string Decimal = @"-?[0-9]{1,8}(?:\.[0-9]{1,9})?";
    private static readonly string[] Checks = ["no_clock", "constant_clock", "pulse_width_clock", "unconstrained_internal_endpoints",
        "no_input_delay", "no_output_delay", "multiple_clock", "generated_clocks", "loops", "partial_input_delay", "partial_output_delay", "latch_loops"];

    internal static VivadoReferenceMetrics Read(IReadOnlyDictionary<string, string> report)
    {
        string Body(string role) => report.TryGetValue(role, out string? text) && text is { Length: > 0 and <= 2_097_152 }
            ? text.Replace("\r\n", "\n", StringComparison.Ordinal) : throw Error("VivadoReportMissingOrOversize");
        var mapped = Utilization(Body("mapped-utilization.rpt"), "Synthesized");
        var routed = Utilization(Body("routed-utilization.rpt"), "Routed");
        var resources = new[] { mapped, routed };
        string route = Body("route-status.rpt");
        int Nets(string name) => Count(One(route, @"^ +# of " + name + @"\.+ : +([0-9]+) :$", "VivadoRouteStatus").Groups[1].Value);
        int routeNets = Nets("routable nets");
        if (routeNets == 0 || Nets("fully routed nets") != routeNets || Nets("nets with routing errors") != 0) throw Error("VivadoIncompleteRoute");

        string timing = Body("timing-summary.rpt");
        string coverage = Body("timing-coverage.rpt");
        string exceptions = Body("exceptions.rpt");
        foreach (string raw in new[] { timing, coverage, exceptions }) Header(raw, "Routed", "7a100t-csg324", checkSpeed: true);
        _ = One(exceptions, @"^No valid timing exceptions found\.$", "VivadoTimingExceptions");
        _ = One(timing, @"^root +\{0\.000 5\.000\} +10\.000 +100\.000 *$", "VivadoRootClock");
        foreach (string corner in new[] { "Slow", "Fast" }) _ = One(timing, "^  " + corner + @" +Yes +Yes *$", "VivadoTimingCorners");

        string[] expectedPorts = ["clk\tclk[0]\tIN\tE3\tLVCMOS33", "led\tled[0]\tOUT\tG13\tLVCMOS33", "uart_tx\tuart_tx[0]\tOUT\tB11\tLVCMOS33"];
        if (!Lines(Body("ports.tsv")).SequenceEqual(expectedPorts, StringComparer.Ordinal)) throw Error("VivadoPortReceipt");
        var io = new[] { new VivadoIoObservation("led", "led[0]", "G13", "UnconstrainedObservation", null, null),
            new VivadoIoObservation("uart_tx", "uart_tx[0]", "B11", "UnconstrainedObservation", null, null) };
        string[] observedPaths = Lines(Body("observation-paths.tsv"));
        if (!observedPaths.SequenceEqual(io.SelectMany(p => new[] { $"{p.Port}\t{p.NativePort}\tmin\t{p.Classification}", $"{p.Port}\t{p.NativePort}\tmax\t{p.Classification}" }), StringComparer.Ordinal))
            throw Error("VivadoIoPathCoverage");
        string[] expectedChecks = Checks.Select(n => n + ":" + (n == "no_output_delay" ? "2" : "0")).ToArray();
        var checkRows = Matches(coverage, @"^\d+\. checking ([a-z_]+) \(([0-9]+)\)$")
            .Select(m => m.Groups[1].Value + ":" + m.Groups[2].Value);
        if (!checkRows.SequenceEqual(expectedChecks.Concat(expectedChecks), StringComparer.Ordinal)) throw Error("VivadoConstraintCoverage");
        var unmatchedPorts = One(coverage, @"^ There are 2 ports with no output delay specified\. \(HIGH\)\n\n((?:[A-Za-z0-9_]+\[0\]\n){2})", "VivadoIoReportPortSet");
        if (!Lines(unmatchedPorts.Groups[1].Value).Order(StringComparer.Ordinal).SequenceEqual(io.Select(p => p.NativePort))) throw Error("VivadoIoReportPortSet");

        var paths = new List<VivadoEndpointTiming>();
        var keys = new HashSet<(string Corner, string Check, string Endpoint)>();
        foreach (string line in Lines(Body("timing-endpoints.tsv")))
        {
            string[] fields = line.Split('\t');
            if (fields.Length != 5 || paths.Count >= 512 || fields[0] is not ("Slow" or "Fast") || fields[1] is not ("setup" or "hold") ||
                Matches(fields[2], @"\A[A-Za-z0-9_.\/\[\]-]{1,512}/C\z").Count != 1 ||
                Matches(fields[3], @"\A[A-Za-z0-9_.\/\[\]-]{1,512}/(?:D|CE|R|S)\z").Count != 1 ||
                !keys.Add((fields[0], fields[1], fields[3]))) throw Error("VivadoEndpointRecord");
            paths.Add(new(fields[0], fields[1], "root", fields[2], fields[3], Picoseconds(fields[4])));
        }
        int endpointCount = keys.Select(p => p.Endpoint).Distinct(StringComparer.Ordinal).Count();
        if (endpointCount == 0 || paths.Count != endpointCount * 4) throw Error("VivadoEndpointCoverage");
        var summary = One(timing, $@"^ +({Decimal}) +{Decimal} +([0-9]+) +([0-9]+) +({Decimal}) +{Decimal} +([0-9]+) +([0-9]+) +{Decimal} +{Decimal} +[0-9]+ +[0-9]+ *$", "VivadoTimingSummary");
        decimal setup = paths.Where(p => p.Check == "setup").Min(p => p.SlackPs);
        decimal hold = paths.Where(p => p.Check == "hold").Min(p => p.SlackPs);
        if (Count(summary.Groups[3].Value) != endpointCount || Count(summary.Groups[6].Value) != endpointCount ||
            setup != Picoseconds(summary.Groups[1].Value) || hold != Picoseconds(summary.Groups[4].Value)) throw Error("VivadoTimingSummaryCoverage");
        bool withinTiming = setup >= 0 && hold >= 0 && Count(summary.Groups[2].Value) == 0 && Count(summary.Groups[5].Value) == 0;
        return new(resources, paths.AsReadOnly(), io, routeNets, 0, setup, hold, withinTiming,
            resources.All(r => r.LogicalLuts <= 512 && r.Registers <= 128 && r.Carry4 <= 64));
    }

    private static VivadoStageResources Utilization(string body, string stage)
    {
        Header(body, stage, Part, checkSpeed: false);
        var primitiveRows = One(body, @"^\| Ref Name \| Used \| Functional Category \|\n\+[-+]+\+\n((?:\|[^\n]+\n)+)\+[-+]+\+$", "VivadoPrimitiveTable");
        var primitives = new Dictionary<string, int>(StringComparer.Ordinal);
        int luts = 0, registers = 0;
        foreach (string line in Lines(primitiveRows.Groups[1].Value))
        {
            string[] values = line.Split('|', StringSplitOptions.TrimEntries);
            if (values.Length != 5 || values[3].Length == 0) throw Error("VivadoPrimitiveTable");
            string name = values[1];
            int count = Count(values[2]);
            if (!primitives.TryAdd(name, count)) throw Error("VivadoPrimitiveTable");
            if (name.Length == 4 && name.StartsWith("LUT", StringComparison.Ordinal) && name[3] is >= '1' and <= '6') luts += count;
            else if (name is "FDRE" or "FDSE") registers += count;
            else if (name is not ("CARRY4" or "OBUF" or "IBUF" or "BUFG" or "MUXF7" or "MUXF8" or "VCC" or "GND"))
                throw Error("VivadoUnclassifiedPrimitive");
        }
        int sliceLuts = Count(One(body, @"^\| Slice LUTs\*? +\| +([0-9]+) +\|", "VivadoSliceLuts").Groups[1].Value);
        return new(stage, luts, registers, primitives.GetValueOrDefault("CARRY4"), sliceLuts, primitives.AsReadOnly());
    }

    private static void Header(string report, string state, string part, bool checkSpeed)
    {
        _ = One(report, @"^\| Tool Version +: Vivado v\.2026\.2 \(win64\) Build 6713330 .+$", "VivadoReportVersion");
        _ = One(report, @"^\| Design +: chdl_reference *$", "VivadoReportTop");
        _ = One(report, @"^\| Design State +: " + state + " *$", "VivadoReportStage");
        _ = One(report, @"^\| Device +: " + part + " *$", "VivadoReportPart");
        if (checkSpeed) _ = One(report, @"^\| Speed File +: -1  PRODUCTION .+$", "VivadoReportSpeed");
    }

    private static string[] Lines(string text) => text.TrimEnd('\n').Split('\n');
    private static int Count(string value) => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n is >= 0 and <= 1_000_000
        ? n : throw Error("VivadoReportCount");

    private static decimal Picoseconds(string value) => Matches(value, "\\A" + Decimal + "\\z").Count == 1
        ? decimal.Parse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture) * 1000
        : throw Error("VivadoTimingValue");

    private static MatchCollection Matches(string text, string pattern) =>
        Regex.Matches(text, pattern, RegexOptions.Multiline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static Match One(string text, string pattern, string code)
    {
        MatchCollection matches = Matches(text, pattern);
        if (matches.Count != 1) throw Error(code);
        return matches[0];
    }
}
