using System.Text.Json;
using CSharpHDL.Protocol;

namespace CSharpHDL.Vhdl.Tools;

public sealed partial class VhdlValidator
{
    // Explicit trusted qualification only; parsing never supplies a bench,
    // executable, command arguments or owned validation receipt authority.
    internal VhdlSimulationResult SimulateM17(VhdlEmission emission,string bench,JsonElement limits,CancellationToken token,
        Action<System.Diagnostics.Process>? onRuntimeLaunched=null,Action<ToolProcessResult>? onRuntimeCompleted=null,Action<string,bool,ReadOnlyMemory<byte>>? onToolOutput=null,OwnedProcessRunner? r1Runner=null)
        => SimulateM17Core(emission,bench,limits,token,onRuntimeLaunched,onRuntimeCompleted,onToolOutput:onToolOutput,r1Runner:r1Runner);
    internal VhdlSimulationResult SimulateM17Synthesis(VhdlEmission emission,string bench,JsonElement limits,CancellationToken token,
        Action<System.Diagnostics.Process>? onRuntimeLaunched=null,Action<ToolProcessResult>? onRuntimeCompleted=null,Action<string,bool,ReadOnlyMemory<byte>>? onToolOutput=null,OwnedProcessRunner? r1Runner=null)
        => SimulateM17Core(emission,bench,limits,token,onRuntimeLaunched,onRuntimeCompleted,synthesis:true,onToolOutput:onToolOutput,r1Runner:r1Runner);
    private VhdlSimulationResult SimulateM17Core(VhdlEmission emission,string bench,JsonElement limits,CancellationToken token,
        Action<System.Diagnostics.Process>? onRuntimeLaunched=null,Action<ToolProcessResult>? onRuntimeCompleted=null,bool synthesis=false,Action<string,bool,ReadOnlyMemory<byte>>? onToolOutput=null,OwnedProcessRunner? r1Runner=null)
    {
        ArgumentNullException.ThrowIfNull(emission);token.ThrowIfCancellationRequested();
        if(emission.Map.Schema!="chdl.vhdl.map.v4"||emission.Manifest.Schema!="chdl.vhdl.manifest.v4")
            throw new ToolFailure("SimulationProfile","Explicit M17 simulation requires the separate v4 emission pair.",VhdlStatus.UnsupportedModel);
        using var operation=CancellationTokenSource.CreateLinkedTokenSource(token);
        operation.CancelAfter(limits.GetProperty("maxOperationMilliseconds").GetInt32());
        var map=VhdlNativeWire.Parse(emission.Map.Json,operation.Token);var manifest=VhdlNativeWire.Parse(emission.Manifest.Json,operation.Token);
        if(CanonicalJson.Canonical(limits)!=CanonicalJson.Canonical(map.Data.GetProperty("configuration").GetProperty("limits")))
            throw new ToolFailure("SimulationLimits","Trusted tool limits must match the exact selected export configuration.",VhdlStatus.IntegrityMismatch);
        _=new VhdlEmission(emission.Files,map,manifest);
        if (synthesis && (!bench.Contains("chdl_m17_synthesis", StringComparison.Ordinal) || !bench.Contains("generic map", StringComparison.OrdinalIgnoreCase))) throw new ToolFailure("SynthesisBench", "The trusted binary bench must declare and forward the fixed M17 synthesis generic.", VhdlStatus.UnsupportedModel);
        return SimulateCore(emission,bench,limits,operation.Token,onRuntimeLaunched,synthesis,onRuntimeCompleted,onToolOutput,r1Runner);
    }
}
