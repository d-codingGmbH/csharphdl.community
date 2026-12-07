using System.Text.Json;
using CSharpHDL.Protocol;

namespace CSharpHDL.Verilog.Tools;

internal sealed partial class VerilogSimulator
{
    // Explicit trusted qualification entry only. No wire request supplies a
    // bench, executable, command arguments or external process authority.
    internal ToolProcessResult ExecuteM16(VerilogEmission emission,string bench,JsonElement limits,CancellationToken token,
        Action? onRuntimeStarted=null,Action<System.Diagnostics.Process>? onRuntimeLaunched=null)
    {
        ArgumentNullException.ThrowIfNull(emission);token.ThrowIfCancellationRequested();
        if(emission.Map.Schema!="chdl.verilog.map.v3" || emission.Manifest.Schema!="chdl.verilog.manifest.v3")
            throw new ToolFailure("SimulationProfile","Explicit M16 simulation requires the separate v3 emission pair.",VerilogStatus.UnsupportedModel);
        using var operation=CancellationTokenSource.CreateLinkedTokenSource(token);
        operation.CancelAfter(limits.GetProperty("maxOperationMilliseconds").GetInt32());
        var map=VerilogMemoryWire.Parse(emission.Map.Json,operation.Token);
        var manifest=VerilogMemoryWire.Parse(emission.Manifest.Json,operation.Token);
        if(CanonicalJson.Canonical(limits)!=CanonicalJson.Canonical(map.Data.GetProperty("configuration").GetProperty("limits")))
            throw new ToolFailure("SimulationLimits","Trusted tool limits must match the exact selected export configuration.",VerilogStatus.IntegrityMismatch);
        // Revalidate actual payload/map/manifest commitments before tool effects.
        _=new VerilogEmission(emission.Files,map,manifest);
        return ExecuteCore(emission,bench,limits,operation.Token,onRuntimeStarted,onRuntimeLaunched);
    }
}
