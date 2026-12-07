using System.Text.Json;
using CSharpHDL.Protocol;

namespace CSharpHDL.Vhdl.Tools;

public sealed partial class VhdlValidator
{
    // Explicit trusted qualification only; parsing never supplies a bench,
    // executable, command arguments or owned validation receipt authority.
    internal VhdlSimulationResult SimulateM16(VhdlEmission emission,string bench,JsonElement limits,CancellationToken token,
        Action<System.Diagnostics.Process>? onRuntimeLaunched=null)
    {
        ArgumentNullException.ThrowIfNull(emission);token.ThrowIfCancellationRequested();
        if(emission.Map.Schema!="chdl.vhdl.map.v3"||emission.Manifest.Schema!="chdl.vhdl.manifest.v3")
            throw new ToolFailure("SimulationProfile","Explicit M16 simulation requires the separate v3 emission pair.",VhdlStatus.UnsupportedModel);
        using var operation=CancellationTokenSource.CreateLinkedTokenSource(token);
        operation.CancelAfter(limits.GetProperty("maxOperationMilliseconds").GetInt32());
        var map=VhdlMemoryWire.Parse(emission.Map.Json,operation.Token);var manifest=VhdlMemoryWire.Parse(emission.Manifest.Json,operation.Token);
        if(CanonicalJson.Canonical(limits)!=CanonicalJson.Canonical(map.Data.GetProperty("configuration").GetProperty("limits")))
            throw new ToolFailure("SimulationLimits","Trusted tool limits must match the exact selected export configuration.",VhdlStatus.IntegrityMismatch);
        _=new VhdlEmission(emission.Files,map,manifest);
        return SimulateCore(emission,bench,limits,operation.Token,onRuntimeLaunched);
    }
}
