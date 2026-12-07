using System.Text;
using System.Text.Json;

namespace CSharpHDL.Verilog.Tools;

/// <summary>Trusted comparison adapter only. No wire request can supply bench source, commands or arguments.</summary>
internal sealed partial class VerilogSimulator(VerilogToolOptions options)
{
    private readonly PinnedTools tools=new(options);
    internal ToolProcessResult Execute(VerilogEmission emission,string bench,JsonElement limits,CancellationToken token,Action? onRuntimeStarted=null,Action<System.Diagnostics.Process>? onRuntimeLaunched=null)
    {
        if(emission.Map.Schema is not ("chdl.verilog.map.v1" or "chdl.verilog.map.v2"))
            throw new ToolFailure("SimulationProfile","The legacy simulator entry accepts only v1/v2 emissions.",VerilogStatus.UnsupportedModel);
        return ExecuteCore(emission,bench,limits,token,onRuntimeStarted,onRuntimeLaunched);
    }
    private ToolProcessResult ExecuteCore(VerilogEmission emission,string bench,JsonElement limits,CancellationToken token,Action? onRuntimeStarted=null,Action<System.Diagnostics.Process>? onRuntimeLaunched=null,bool m17Synthesis=false,Action<ToolProcessResult>? onRuntimeCompleted=null,Action<string,bool,ReadOnlyMemory<byte>>? onToolOutput=null,OwnedProcessRunner? r1Runner=null)
    {
        int L(string name)=>limits.GetProperty(name).GetInt32();token.ThrowIfCancellationRequested();tools.Verify(token);
        byte[] harness=new UTF8Encoding(false,true).GetBytes(bench);if(harness.Length<1||harness.Length+emission.Files.Sum(f=>(long)f.ByteLength)>L("maxToolInputBytes"))throw new ToolFailure("SimulationInput","Complete DUT and trusted bench exceed the selected tool input cap.",VerilogStatus.ResourceLimit);
        using var work=new OwnedToolWorkspace(options.WorkRoot);work.ReserveToolTemporaryDirectory();foreach(var file in emission.Files)work.Write(file.Path,file.GetBytes());work.Write("harness.v",harness);work.Expect("image.vvp");
        if(Directory.EnumerateFiles(work.Path,"*",SearchOption.AllDirectories).Sum(p=>new FileInfo(p).Length)>L("maxWorkdirBytes"))throw new ToolFailure("SimulationWorkdir","Complete staged DUT/bench exceed the selected work cap.",VerilogStatus.ResourceLimit);
        ToolProcessResult Run(string executable,IEnumerable<string> args,int duration,Action? onStarted=null,Action<System.Diagnostics.Process>? onLaunched=null)
        {
            try{return OwnedToolProcess.Run(executable,args,work.Path,duration,L("maxToolStdoutBytes"),L("maxToolStderrBytes"),L("maxWorkdirBytes"),L("maxTerminateMilliseconds"),token,onStarted,onLaunched,(isError,bytes)=>onToolOutput?.Invoke(executable==tools.Compiler?"compile":"runtime",isError,bytes),r1Runner:r1Runner);}
            catch(ToolFailure e)when(e.Code is "TerminationUnconfirmed" or "ProcessOwnership"){work.PreserveForRecovery();throw;}
        }
        var flags=VerilogToolProfile.Simulator.GetProperty("compilerFlags").EnumerateArray().Select(f=>f.GetString()!).ToArray();var compile=Run(tools.Compiler,new[]{"-B",Path.Combine(tools.Prefix,"lib/ivl")}.Concat(flags).Concat(m17Synthesis?new[]{"-DSYNTHESIS"}:Array.Empty<string>()).Concat(new[]{"-t","vvp","-s","chdl_m08_tb","-o","image.vvp"}).Concat(emission.Files.Select(f=>f.Path)).Append("harness.v"),L("maxCompileMilliseconds"));
        if(compile.ExitCode!=0||compile.Error.Length!=0){string detail=compile.Error.Replace(work.Path,"<owned>",StringComparison.Ordinal);throw new ToolFailure("HarnessCompile","Actual strict DUT/harness compilation failed: "+detail[..Math.Min(detail.Length,L("maxExcerptUtf16"))],(compile.ExitCode<0||compile.ExitCode>=128)?VerilogStatus.ToolFailed:VerilogStatus.CompileFailed);}
        if(!File.Exists(Path.Combine(work.Path,"image.vvp"))||new FileInfo(Path.Combine(work.Path,"image.vvp")).Length<1)throw new ToolFailure("SimulationImage","Complete compiled simulator image unavailable.",VerilogStatus.Incomplete);
        tools.Verify(token);var runtime=Run(tools.Runtime,VerilogToolProfile.Simulator.GetProperty("runtimeFlags").EnumerateArray().Select(f=>f.GetString()!).Concat(new[]{"-M",Path.Combine(tools.Prefix,"lib/ivl"),"image.vvp"}),L("maxSimulationMilliseconds"),onRuntimeStarted,onRuntimeLaunched);tools.Verify(token);onRuntimeCompleted?.Invoke(runtime);
        if(runtime.ExitCode!=0||runtime.Error.Length!=0){string detail=(runtime.Error.Length!=0?runtime.Error:runtime.Output).Replace(work.Path,"<owned>",StringComparison.Ordinal);throw new ToolFailure("SimulatorFailed","Actual external simulator failed (exit "+runtime.ExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture)+"): "+detail[..Math.Min(detail.Length,L("maxExcerptUtf16"))]+(detail.Length>L("maxExcerptUtf16")?" [truncated]":""),VerilogStatus.ToolFailed);}return runtime;
    }
}
