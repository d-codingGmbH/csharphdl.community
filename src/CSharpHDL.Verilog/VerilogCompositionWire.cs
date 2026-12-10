using System.Text.Json;
using CSharpHDL.Model;

namespace CSharpHDL.Verilog;

/// <summary>Explicit M32 composition envelope over unchanged M31 native semantics.</summary>
public static class VerilogCompositionWire
{
    public const string Profile = "m32-r2-export-v1";
    public const string RequestSchema = "chdl.verilog.m32.request.v1";
    public const string PlanSchema = "chdl.verilog.m32.plan.v1";
    public const string MapSchema = "chdl.verilog.m32.map.v1";
    public const string ManifestSchema = "chdl.verilog.m32.manifest.v1";
    public const int MaxDocumentBytes = 4194304;
    public const int MaxModelBytes = 2097152;
    public static string ImplementationHash => VerilogResolvedLogicWire.ImplementationHash;
    public static JsonElement Capabilities => VerilogResolvedLogicWire.CapabilitiesFor(VerilogExportEnvelope.M32);
    public static VerilogDocument Request(HardwareModel model, bool sourceComments = true)
        => VerilogResolvedLogicWire.Request(model, sourceComments, VerilogExportEnvelope.M32);
    public static JsonElement ModelIdentity(HardwareModel model, CancellationToken cancellationToken = default)
        => VerilogResolvedLogicWire.ModelIdentity(model, VerilogExportEnvelope.M32, cancellationToken);
    public static JsonElement Identity(JsonElement request) => VerilogResolvedLogicWire.Identity(request);
    public static VerilogDocument Parse(string json, CancellationToken cancellationToken = default)
        => VerilogResolvedLogicWire.Parse(json, VerilogExportEnvelope.M32, cancellationToken);
    public const string LargeRequestSchema = "chdl.verilog.m32.request.v2";
    public const string LargeMapSchema = "chdl.verilog.m32.map.v2";
    public const string LargeManifestSchema = "chdl.verilog.m32.manifest.v2";
    public static VerilogDocument RequestLarge(HardwareModel model, bool sourceComments = true, CancellationToken cancellationToken = default)
        => VerilogResolvedLogicWire.Request(model, sourceComments, VerilogExportEnvelope.LargeComposition, cancellationToken);
    public static VerilogDocument ParseLarge(string json, CancellationToken cancellationToken = default)
        => VerilogResolvedLogicWire.Parse(json, VerilogExportEnvelope.LargeComposition, cancellationToken);
    public static VerilogDocument ParseLarge(ReadOnlyMemory<byte> utf8, CancellationToken cancellationToken = default)
        => VerilogResolvedLogicWire.ParseLarge(utf8, cancellationToken);
    internal static VerilogExportEnvelope Select(VerilogDocument request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Schema == LargeRequestSchema ? VerilogExportEnvelope.LargeComposition : VerilogExportEnvelope.M32;
    }
}
