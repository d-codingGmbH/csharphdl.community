namespace CSharpHDL.Verilog;

// Closed deployment policies. Requests cannot construct or enlarge an envelope.
// Both policies lower the same native M31 semantics and retain every data/HDL,
// node, depth, work, deadline and cancellation guard.
internal sealed class VerilogExportEnvelope
{
    internal static readonly VerilogExportEnvelope M31 = new("m31", VerilogResolvedLogicWire.Profile, "m31-scalar", 1048576, 2097152);
    internal static readonly VerilogExportEnvelope M32 = new("m32", VerilogCompositionWire.Profile, "m32-composition", 2097152, 4194304);
    private VerilogExportEnvelope(string family, string profile, string resourceId, int modelBytes, int documentBytes)
    { Family = family; Profile = profile; ResourceId = resourceId; ModelBytes = modelBytes; DocumentBytes = documentBytes; }
    internal string Family { get; }
    internal string Profile { get; }
    internal string ResourceId { get; }
    internal int ModelBytes { get; }
    internal int DocumentBytes { get; }
    internal string RequestSchema => "chdl.verilog." + Family + ".request.v1";
    internal string PlanSchema => "chdl.verilog." + Family + ".plan.v1";
    internal string MapSchema => "chdl.verilog." + Family + ".map.v1";
    internal string ManifestSchema => "chdl.verilog." + Family + ".manifest.v1";
}
