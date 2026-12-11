using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using CSharpHDL.Protocol;
using CSharpHDL.Verilog.Physical;
using static CSharpHDL.Eda.EdaJobFiles;

namespace CSharpHDL.Eda;

/// <summary>Passive Vivado plan for the exact Arty counter and TX interface.</summary>
public sealed class VivadoReferencePlan
{
    public const string Profile = "arty-a7-100-reve-xc7a100tcsg324-1";
    internal const string ReferenceSchema = "chdl.eda.vivado-arty-reference-plan.v1";
    internal const string LargeSourceSchema = "chdl.eda.vivado-arty-reference-plan.v2";
    internal const int ReferencePlanBytes = 32_768;
    internal const int LargePlanBytes = 1_048_576;
    internal const string BoardHash = "9662c82887478df61308256784f36f7bcd4ad0a956099b242fc23a57aa9c954e";
    internal const string BitstreamPath = "build/reference.bit";
    private const string ArtySourcePath = "specs/eda/m33/arty-reference/CounterUart.cs";
    private const string ArtySourceHash = "6f9780b7ac2289a2a71fd4afa53aeb88f63308a678482a80d5604ff9c5f797d5";
    private const string ArtyExportIdentity = "bbf02680034a20c9092e962ed54013b986e559c3a47f79f697add9f76b4aef0e";
    private static readonly string[] PortDeclarations =
        ["input wire [0:0] clk;", "output wire [0:0] led;", "output wire [0:0] uart_tx;"];

    public JsonElement Document { get; }
    public string Identity { get; }
    public IReadOnlyDictionary<string, string> Material { get; }

    private VivadoReferencePlan(JsonElement document, Dictionary<string, string> material)
    {
        Document = document;
        Identity = CanonicalJson.Hash(document);
        Material = new ReadOnlyDictionary<string, string>(material);
    }

    public static VivadoReferencePlan Prepare(PhysicalVerilogResult export, string expectedExportIdentity,
        string expectedInstallationClosureSha256) =>
        Prepare(export, expectedExportIdentity, expectedInstallationClosureSha256, pack: false);

    public static VivadoReferencePlan PrepareArtySmoke(PhysicalVerilogResult export, string expectedExportIdentity,
        string expectedInstallationClosureSha256) =>
        Prepare(export, expectedExportIdentity, expectedInstallationClosureSha256, pack: true);

    private static VivadoReferencePlan Prepare(PhysicalVerilogResult export, string expectedExportIdentity,
        string expectedInstallationClosureSha256, bool pack)
    {
        ArgumentNullException.ThrowIfNull(export);
        var provenance = export.Provenance;
        if (!export.Success || export.Verilog is not string rtl || provenance is null ||
            provenance.ExportIdentity != expectedExportIdentity ||
            export.VerilogSha256 != Hash(Encoding.UTF8.GetBytes(rtl))) throw Error("VivadoExportIdentity");
        if (expectedInstallationClosureSha256 is not { Length: 64 } ||
            expectedInstallationClosureSha256.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
            throw Error("VivadoInstallationPin");
        if (pack && (provenance.ExportIdentity != ArtyExportIdentity ||
            provenance.SourceIdentities is not [{ Path: ArtySourcePath, RawSha256: ArtySourceHash }]))
            throw Error("VivadoArtyReferenceSource");

        int port = 0;
        foreach (var line in rtl.AsSpan().EnumerateLines())
        {
            if (!line.StartsWith("input wire ", StringComparison.Ordinal) &&
                !line.StartsWith("output wire ", StringComparison.Ordinal)) continue;
            if (port == PortDeclarations.Length || !line.SequenceEqual(PortDeclarations[port++]))
                throw Error("VivadoReferenceInterface");
        }
        if (export.TopModuleName != "chdl_reference" || port != PortDeclarations.Length)
            throw Error("VivadoReferenceInterface");
        var material = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["rtl/design.v"] = rtl,
            ["constraints/board.xdc"] = pack ? BoardConstraints + ArtyConfiguration : BoardConstraints,
            ["scripts/map.tcl"] = Map,
            ["scripts/route.tcl"] = Route,
            ["scripts/timing.tcl"] = Timing
        };
        var stages = new List<object>
        {
            Stage("map", "scripts/map.tcl", ["rtl/design.v", "constraints/board.xdc"], ["build/mapped.dcp", "reports/mapped-utilization.rpt"]),
            Stage("route", "scripts/route.tcl", ["build/mapped.dcp"], ["build/routed.dcp", "reports/routed-utilization.rpt", "reports/route-status.rpt"]),
            Stage("timing", "scripts/timing.tcl", ["build/routed.dcp"], ["reports/timing-summary.rpt", "reports/timing-coverage.rpt", "reports/exceptions.rpt", "reports/timing-endpoints.tsv", "reports/ports.tsv", "reports/observation-paths.tsv"])
        };
        if (pack)
        {
            material.Add("scripts/pack.tcl", Pack);
            stages.Add(Stage("pack", "scripts/pack.tcl", ["build/routed.dcp"], ["reports/bitstream-drc.rpt", BitstreamPath]));
        }
        bool largeSource = export.ProfileId == PhysicalVerilogProfile.LargeId;
        var plan = CanonicalJson.Seal(CanonicalJson.Parse(JsonSerializer.Serialize(new
        {
            schema = largeSource ? LargeSourceSchema : ReferenceSchema,
            profile = Profile,
            boardSha256 = BoardHash,
            part = "xc7a100tcsg324-1",
            top = export.TopModuleName,
            source = new { export.VerilogSha256, export.ModelContentHash, provenance.ExportIdentity, provenance.SourceIdentities },
            installation = new { version = "2026.2", build = 6713330, closureFormat = "chdl.eda.vivado-installation.v2", expectedClosureSha256 = expectedInstallationClosureSha256 },
            constraints = new
            {
                clock = new { port = "clk", nativePort = "clk[0]", pin = "E3", periodPs = 10000, setupUncertaintyPs = 600, holdUncertaintyPs = 600 },
                observationPorts = new[] { new { name = "led", nativePort = "led[0]", pin = "G13" }, new { name = "uart_tx", nativePort = "uart_tx[0]", pin = "B11" } },
                observationInterface = "Asynchronous electrical observation. Neither port has an external capture clock.",
                synchronousIo = Array.Empty<string>(),
                exceptions = Array.Empty<string>()
            },
            timing = new { units = "ps", corners = new[] { "Slow", "Fast" }, setupMinPs = 0, holdMinPs = 0 },
            resources = new { logicalLuts = 512, registers = 128, carry4 = 64, blockRam = 0, dsp = 0, pllOrMmcm = 0 },
            sources = material.Select(entry => new { path = entry.Key, sha256 = Hash(Encoding.UTF8.GetBytes(entry.Value)), bytes = Encoding.UTF8.GetByteCount(entry.Value) }).ToArray(),
            stages,
            requiresVerifiedLocalInstallation = true,
            physicalQualified = false,
            programmingAuthority = false
        }), largeSource ? LargePlanBytes - 256 : LargePlanBytes));
        return new(plan, material);
    }

    private static object Stage(string name, string script, string[] inputs, string[] outputs) =>
        new { name, script, inputArtifacts = inputs, outputArtifacts = outputs, maxThreads = 2 };

    private const string BoardConstraints = """
        set_property -dict { PACKAGE_PIN E3 IOSTANDARD LVCMOS33 } [get_ports clk]
        set_property -dict { PACKAGE_PIN G13 IOSTANDARD LVCMOS33 } [get_ports led]
        set_property -dict { PACKAGE_PIN B11 IOSTANDARD LVCMOS33 } [get_ports uart_tx]
        create_clock -name root -period 10.000 [get_ports clk]
        set_clock_uncertainty -setup 0.600 [get_clocks root]
        set_clock_uncertainty -hold 0.600 [get_clocks root]
        """ + "\n";

    private const string ArtyConfiguration = """
        set_property CFGBVS VCCO [current_design]
        set_property CONFIG_VOLTAGE 3.3 [current_design]
        """ + "\n";

    private const string Map = """
        set_param general.maxThreads 2
        read_verilog rtl/design.v
        read_xdc constraints/board.xdc
        synth_design -top chdl_reference -part xc7a100tcsg324-1
        report_utilization -file reports/mapped-utilization.rpt
        write_checkpoint build/mapped.dcp
        """ + "\n";

    private const string Route = """
        set_param general.maxThreads 2
        open_checkpoint build/mapped.dcp
        opt_design
        place_design
        route_design
        write_checkpoint build/routed.dcp
        report_utilization -file reports/routed-utilization.rpt
        report_route_status -file reports/route-status.rpt
        """ + "\n";

    private const string Pack = """
        set_param general.maxThreads 2
        open_checkpoint build/routed.dcp
        if {[get_property PART [current_design]] ne "xc7a100tcsg324-1"} { error "CHDL_ROUTED_PART" }
        if {[get_property CFGBVS [current_design]] ne "VCCO" ||
                [get_property CONFIG_VOLTAGE [current_design]] != 3.3} { error "CHDL_CONFIG_BANK" }
        report_drc -no_waivers -file reports/bitstream-drc.rpt
        if {[llength [get_drc_violations]] != 0} { error "CHDL_DRC_VIOLATIONS" }
        write_bitstream build/reference.bit
        """ + "\n";

    private const string Timing = """
        set_param general.maxThreads 2
        open_checkpoint build/routed.dcp
        if {[get_property PART [current_design]] ne "xc7a100tcsg324-1"} { error "CHDL_ROUTED_PART" }
        if {[lsort [get_property NAME [get_ports]]] ne {{clk[0]} {led[0]} {uart_tx[0]}}} { error "CHDL_ROUTED_PORTS" }
        set ports [open reports/ports.tsv {WRONLY CREAT EXCL}]
        set observations [dict create]
        foreach {name direction site} {clk IN E3 led OUT G13 uart_tx OUT B11} {
            set port [get_ports $name]
            set native [format {%s[0]} $name]
            if {[llength $port] != 1 || [get_property NAME $port] ne $native ||
                    [get_property DIRECTION $port] ne $direction || [get_property PACKAGE_PIN $port] ne $site ||
                    [get_property IOSTANDARD $port] ne "LVCMOS33"} { error "CHDL_PORT_BINDING $name" }
            puts $ports "$name\t$native\t$direction\t$site\tLVCMOS33"
            if {$direction eq "OUT"} { dict set observations $name $port }
        }
        close $ports
        set clocks [get_clocks]
        if {[llength $clocks] != 1 || [get_property NAME $clocks] ne "root" ||
                [get_property PERIOD $clocks] != 10.0} { error "CHDL_ROUTED_CLOCKS" }
        config_timing_corners -corner Slow -delay_type min_max
        config_timing_corners -corner Fast -delay_type min_max
        report_timing_summary -delay_type min_max -report_unconstrained -check_timing_verbose -file reports/timing-summary.rpt
        check_timing -verbose -file reports/timing-coverage.rpt
        report_exceptions -file reports/exceptions.rpt
        set observation [open reports/observation-paths.tsv {WRONLY CREAT EXCL}]
        dict for {name port} $observations {
            set native [get_property NAME $port]
            foreach mode {min max} {
                set constrained [get_timing_paths -to $port -delay_type $mode -no_report_unconstrained -max_paths 1]
                set paths [get_timing_paths -to $port -delay_type $mode -max_paths 1]
                if {[llength $constrained] || [llength $paths] != 1 ||
                        [get_property ENDPOINT_PIN $paths] ne $native ||
                        [get_property SLACK $paths] ne ""} {
                    error "CHDL_OBSERVATION_COVERAGE $name $mode"
                }
                puts $observation "$name\t$native\t$mode\tUnconstrainedObservation"
            }
        }
        close $observation
        set endpoints [all_registers -data_pins]
        if {[llength $endpoints] < 1 || [llength $endpoints] > 128} { error "CHDL_ENDPOINT_COUNT" }
        set inventory [open reports/timing-endpoints.tsv {WRONLY CREAT EXCL}]
        foreach {corner other} {Slow Fast Fast Slow} {
            config_timing_corners -corner $corner -delay_type min_max
            config_timing_corners -corner $other -delay_type none
            foreach endpoint $endpoints {
                foreach {kind mode} {setup max hold min} {
                    set path [get_timing_paths -to $endpoint -delay_type $mode -no_report_unconstrained -max_paths 1]
                    if {[llength $path] != 1 || [get_property ENDPOINT_PIN $path] ne $endpoint ||
                            [get_property CORNER $path] ne $corner || [get_property STARTPOINT_CLOCK $path] ne "root" ||
                            [get_property ENDPOINT_CLOCK $path] ne "root"} { error "CHDL_MISSING_ENDPOINT $endpoint $corner $kind" }
                    set slack [get_property SLACK $path]
                    if {![string is double -strict $slack] || ![expr {abs($slack) < Inf}]} { error "CHDL_BAD_SLACK" }
                    set origin [get_property STARTPOINT_PIN $path]
                    if {![regexp {^[[:alnum:]_./\[\]-]+$} $origin] || ![regexp {^[[:alnum:]_./\[\]-]+$} $endpoint]} {
                        error "CHDL_INVALID_ENDPOINT_NAME"
                    }
                    puts $inventory "$corner\t$kind\t$origin\t$endpoint\t$slack"
                }
            }
        }
        close $inventory
        """ + "\n";
}
