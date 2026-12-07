using System.Text.Json;
using CSharpHDL.Protocol;

namespace CSharpHDL.Verilog.Tools;

internal sealed partial class VerilogSimulator
{
    // Explicit trusted qualification entry only. No wire request supplies a
    // bench, executable, command arguments or external process authority.
    internal ToolProcessResult ExecuteM17(VerilogEmission emission,string bench,JsonElement limits,CancellationToken token,
        Action? onRuntimeStarted=null,Action<System.Diagnostics.Process>? onRuntimeLaunched=null,Action<ToolProcessResult>? onRuntimeCompleted=null,Action<string,bool,ReadOnlyMemory<byte>>? onToolOutput=null,OwnedProcessRunner? r1Runner=null)
        => ExecuteM17Core(emission,bench,limits,token,onRuntimeStarted,onRuntimeLaunched,onRuntimeCompleted,onToolOutput:onToolOutput,r1Runner:r1Runner);
    internal ToolProcessResult ExecuteM17Synthesis(VerilogEmission emission,string bench,JsonElement limits,CancellationToken token,
        Action? onRuntimeStarted=null,Action<System.Diagnostics.Process>? onRuntimeLaunched=null,Action<ToolProcessResult>? onRuntimeCompleted=null,Action<string,bool,ReadOnlyMemory<byte>>? onToolOutput=null,OwnedProcessRunner? r1Runner=null)
        => ExecuteM17Core(emission,bench,limits,token,onRuntimeStarted,onRuntimeLaunched,onRuntimeCompleted,synthesis:true,onToolOutput:onToolOutput,r1Runner:r1Runner);
    private ToolProcessResult ExecuteM17Core(VerilogEmission emission,string bench,JsonElement limits,CancellationToken token,
        Action? onRuntimeStarted=null,Action<System.Diagnostics.Process>? onRuntimeLaunched=null,Action<ToolProcessResult>? onRuntimeCompleted=null,bool synthesis=false,Action<string,bool,ReadOnlyMemory<byte>>? onToolOutput=null,OwnedProcessRunner? r1Runner=null)
    {
        ArgumentNullException.ThrowIfNull(emission);token.ThrowIfCancellationRequested();
        if(emission.Map.Schema!="chdl.verilog.map.v4" || emission.Manifest.Schema!="chdl.verilog.manifest.v4")
            throw new ToolFailure("SimulationProfile","Explicit M17 simulation requires the separate v4 emission pair.",VerilogStatus.UnsupportedModel);
        using var operation=CancellationTokenSource.CreateLinkedTokenSource(token);
        operation.CancelAfter(limits.GetProperty("maxOperationMilliseconds").GetInt32());
        var map=VerilogNativeWire.Parse(emission.Map.Json,operation.Token);
        var manifest=VerilogNativeWire.Parse(emission.Manifest.Json,operation.Token);
        if(CanonicalJson.Canonical(limits)!=CanonicalJson.Canonical(map.Data.GetProperty("configuration").GetProperty("limits")))
            throw new ToolFailure("SimulationLimits","Trusted tool limits must match the exact selected export configuration.",VerilogStatus.IntegrityMismatch);
        // Revalidate actual payload/map/manifest commitments before tool effects.
        _=new VerilogEmission(emission.Files,map,manifest);
        return ExecuteCore(emission,bench,limits,operation.Token,onRuntimeStarted,onRuntimeLaunched,synthesis,onRuntimeCompleted,onToolOutput,r1Runner);
    }
}
