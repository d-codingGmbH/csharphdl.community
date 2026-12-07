using System.Text.Json;
using CSharpHDL.Model;

namespace CSharpHDL.Vhdl;

/// <summary>Explicit R2 serialization envelope over the unchanged verified M31 native semantics.</summary>
public static class VhdlCompositionWire
{
    public const string Profile = "m32-r2-export-v1";
    public const string RequestSchema = "chdl.vhdl.m32.request.v1";
    public const string PlanSchema = "chdl.vhdl.m32.plan.v1";
    public const string MapSchema = "chdl.vhdl.m32.map.v1";
    public const string ManifestSchema = "chdl.vhdl.m32.manifest.v1";
    public const int MaxDocumentBytes = 4194304;
    public const int MaxModelBytes = 2097152;
    // The compiled-source fingerprint includes the closed envelope definition.
    // The selected envelope is additionally sealed by the configuration identity.
    public static string ImplementationHash => VhdlResolvedLogicWire.ImplementationHash;
    public static VhdlDocument Request(HardwareModel model, bool sourceComments = true)
        => VhdlResolvedLogicWire.Request(model, VhdlExportEnvelope.M32, sourceComments);
    public static JsonElement ModelIdentity(HardwareModel model, CancellationToken cancellationToken = default)
        => VhdlResolvedLogicWire.ModelIdentity(model, VhdlExportEnvelope.M32, cancellationToken);
    public static JsonElement Identity(JsonElement request) => VhdlResolvedLogicWire.Identity(request);
    public static JsonElement Capability() => VhdlResolvedLogicWire.Capability(VhdlExportEnvelope.M32);
    public static VhdlDocument Parse(string json, CancellationToken cancellationToken = default)
        => VhdlResolvedLogicWire.Parse(json, VhdlExportEnvelope.M32, cancellationToken);
}
