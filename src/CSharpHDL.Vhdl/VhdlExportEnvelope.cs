namespace CSharpHDL.Vhdl;

/// <summary>Closed immutable serialization policies; they do not change native semantics.</summary>
internal sealed class VhdlExportEnvelope
{
    internal static readonly VhdlExportEnvelope M31 = new(VhdlResolvedLogicWire.Profile, "m31", "m31-fixed-resolution", 1048576, 2097152);
    internal static readonly VhdlExportEnvelope M32 = new(VhdlCompositionWire.Profile, "m32", "m32-composition", 2097152, 4194304);
    internal static readonly VhdlExportEnvelope LargeComposition = new(VhdlCompositionWire.Profile, "m32", "m32-composition-large", 33554432, 100663296, true);
    private VhdlExportEnvelope(string profile, string family, string resourceId, int modelBytes, int documentBytes, bool large = false)
    {
        Profile = profile; ResourceId = resourceId; MaxModelBytes = modelBytes; MaxDocumentBytes = documentBytes; Large = large;
        RequestSchema = "chdl.vhdl." + family + ".request." + Version;
        PlanSchema = "chdl.vhdl." + family + ".plan." + Version;
        MapSchema = "chdl.vhdl." + family + ".map." + Version;
        ManifestSchema = "chdl.vhdl." + family + ".manifest." + Version;
    }
    internal bool Large { get; }
    internal string Version => Large ? "v2" : "v1";
    internal int Elements => Large ? 100000 : 8192;
    internal int Storage => Large ? 8192 : 256;
    internal int Processes => Large ? 2048 : 128;
    internal int GeneratedBytes => Large ? 50331648 : 1048576;
    internal string Profile { get; }
    internal string ResourceId { get; }
    internal string RequestSchema { get; }
    internal string PlanSchema { get; }
    internal string MapSchema { get; }
    internal string ManifestSchema { get; }
    internal int MaxModelBytes { get; }
    internal int MaxDocumentBytes { get; }
}
