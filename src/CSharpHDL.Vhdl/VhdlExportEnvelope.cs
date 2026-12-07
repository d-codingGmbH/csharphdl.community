namespace CSharpHDL.Vhdl;

/// <summary>Closed immutable serialization policies; they do not change native semantics.</summary>
internal sealed class VhdlExportEnvelope
{
    internal static readonly VhdlExportEnvelope M31 = new(VhdlResolvedLogicWire.Profile, "m31", "m31-fixed-resolution", 1048576, 2097152);
    internal static readonly VhdlExportEnvelope M32 = new(VhdlCompositionWire.Profile, "m32", "m32-composition", 2097152, 4194304);
    private VhdlExportEnvelope(string profile, string family, string resourceId, int modelBytes, int documentBytes)
    {
        Profile = profile; ResourceId = resourceId; MaxModelBytes = modelBytes; MaxDocumentBytes = documentBytes;
        RequestSchema = "chdl.vhdl." + family + ".request.v1";
        PlanSchema = "chdl.vhdl." + family + ".plan.v1";
        MapSchema = "chdl.vhdl." + family + ".map.v1";
        ManifestSchema = "chdl.vhdl." + family + ".manifest.v1";
    }
    internal string Profile { get; }
    internal string ResourceId { get; }
    internal string RequestSchema { get; }
    internal string PlanSchema { get; }
    internal string MapSchema { get; }
    internal string ManifestSchema { get; }
    internal int MaxModelBytes { get; }
    internal int MaxDocumentBytes { get; }
}
