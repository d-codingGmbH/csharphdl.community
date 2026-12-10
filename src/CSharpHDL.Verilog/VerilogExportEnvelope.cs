namespace CSharpHDL.Verilog;

// Closed deployment policies. Requests cannot construct or enlarge an envelope.
// Both policies lower the same native M31 semantics and retain every data/HDL,
// node, depth, work, deadline and cancellation guard.
internal sealed class VerilogExportEnvelope
{
    internal static readonly VerilogExportEnvelope M31 = new("m31", VerilogResolvedLogicWire.Profile, "m31-scalar", 1048576, 2097152);
    internal static readonly VerilogExportEnvelope M32 = new("m32", VerilogCompositionWire.Profile, "m32-composition", 2097152, 4194304);
    internal static readonly VerilogExportEnvelope LargeComposition = new("m32", VerilogCompositionWire.Profile, "m32-composition-large", 33554432, 100663296, true);
    private VerilogExportEnvelope(string family, string profile, string resourceId, int modelBytes, int documentBytes, bool large = false)
    { Family = family; Profile = profile; ResourceId = resourceId; ModelBytes = modelBytes; DocumentBytes = documentBytes; Large = large; }
    internal string Family { get; }
    internal bool Large { get; }
    internal string Version => Large ? "v2" : "v1";
    internal int Elements => Large ? 100000 : 8192;
    internal int Storage => Large ? 8192 : 256;
    internal int Processes => Large ? 2048 : 128;
    internal int GeneratedBytes => Large ? 50331648 : 1048576;
    internal string Profile { get; }
    internal string ResourceId { get; }
    internal int ModelBytes { get; }
    internal int DocumentBytes { get; }
    internal string RequestSchema => "chdl.verilog." + Family + ".request." + Version;
    internal string PlanSchema => "chdl.verilog." + Family + ".plan." + Version;
    internal string MapSchema => "chdl.verilog." + Family + ".map." + Version;
    internal string ManifestSchema => "chdl.verilog." + Family + ".manifest." + Version;
}
