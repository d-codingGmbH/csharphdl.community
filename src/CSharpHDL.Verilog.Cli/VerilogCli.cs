using System.Text;
using System.Text.Json;
using CSharpHDL.Protocol;
using CSharpHDL.Verilog.Application;
using CSharpHDL.Verilog.Artifacts;
using CSharpHDL.Verilog.Comparison;
using CSharpHDL.Verilog.Host;
using CSharpHDL.Verilog.Source;
using CSharpHDL.Verilog.Tools;

namespace CSharpHDL.Verilog.Cli;

public static class VerilogCli
{
    public static int Run(string[] args,TextReader input,TextWriter output,CancellationToken cancellationToken=default)
    {
        JsonElement result;
        try{result=Dispatch(args,input,cancellationToken);}
        catch(VerilogContractException e){result=Error(e.Status,e.Code,e.Message);}
        catch(VerilogAdmissionException e){result=Error(e.Status,e.Code,e.Message);}
        catch(OperationCanceledException){result=Error(cancellationToken.IsCancellationRequested?VerilogStatus.Canceled:VerilogStatus.TimedOut,"Stopped","Explicit command was canceled or exceeded its deadline.");}
        catch(ProtocolContractException e){result=Error(e.Code=="PayloadLimit"?VerilogStatus.ResourceLimit:VerilogStatus.InvalidRequest,e.Code,"Closed bounded UTF-8 JSON input/report required.");}
        catch(Exception e)when(e is ArgumentException or DecoderFallbackException or JsonException){result=Error(VerilogStatus.InvalidRequest,"Arguments","Known command/options and complete bounded UTF-8 data required.");}
        catch(Exception e)when(e is IOException or UnauthorizedAccessException){result=Error(VerilogStatus.Incomplete,"LocalIO","Explicit local input/output evidence was unavailable.");}
        catch(Exception){result=Error(VerilogStatus.Incomplete,"InternalEvidence","No complete validated command result was available.");}
        string json=CanonicalJson.Canonical(result);if(Encoding.UTF8.GetByteCount(json)>262144){result=Error(VerilogStatus.ResourceLimit,"OutputBudget","Complete command output exceeds its fixed transport cap.");json=CanonicalJson.Canonical(result);}output.WriteLine(json);output.Flush();return Exit(result);
    }
    private static JsonElement Dispatch(string[] args,TextReader input,CancellationToken token)
    {
        if(args.Length<1||args.Length>33||args.Any(a=>a.Length>8192))throw Invalid();string command=args[0];var allowed=command switch
        {
            "describe"=>Array.Empty<string>(),"capabilities" or "catalog"=>new[]{"--source"},
            "request"=>new[]{"--source","--model","--limits"},
            "export"=>new[]{"--source","--store","--model","--limits"},
            "validate"=>new[]{"--source","--store","--work","--tools","--model","--artifact","--limits"},
            "inspect"=>new[]{"--source","--store","--model","--artifact","--limits"},
            "invoke"=>new[]{"--source","--store","--work","--tools","--request"},
            "compare"=>new[]{"--source","--store","--work","--tools","--case","--model","--plan","--evidence","--limits"},
            "qualify-wrong"=>new[]{"--source","--store","--work","--tools","--candidate"},_=>throw Invalid()
        };
        var options=new Dictionary<string,string>(StringComparer.Ordinal);for(int i=1;i<args.Length;i+=2){if(i+1==args.Length||!allowed.Contains(args[i],StringComparer.Ordinal)||!options.TryAdd(args[i],args[i+1])||args[i+1].Length==0)throw Invalid();}
        string Required(string key)=>options.TryGetValue(key,out var value)?value:throw Invalid();string PathOption(string key,string fallback)=>Path.GetFullPath(options.TryGetValue(key,out var value)?value:fallback);
        if(command=="describe")return VerilogApplicationWire.Describe();
        var sources=new VerilogSourceFactory(PathOption("--source","."));var store=new VerilogArtifactStore(new(){Root=PathOption("--store","artifacts/verilog/store"),Sources=sources});var tools=new VerilogToolOptions(){ToolsRoot=PathOption("--tools","artifacts/toolchains/hdl"),WorkRoot=PathOption("--work","artifacts/verilog/work")};var app=new VerilogLocalApplication(store,sources,tools);
        if(command=="capabilities")return app.Host.Capabilities().Data;if(command=="catalog")return VerilogApplicationWire.Catalog(sources,app.Host.Capabilities());
        JsonElement? limits=options.TryGetValue("--limits",out var limitsPath)?CanonicalJson.Parse(ReadFile(limitsPath,token),65536):null;
        if(command=="compare")
        {
            if(!options.TryGetValue("--plan",out var planPath))
            {
                if(options.ContainsKey("--model")||options.ContainsKey("--evidence"))throw Invalid();
                return VerilogWorkflow.Run(Required("--case"),sources,store,tools,limits,token);
            }
            if(options.ContainsKey("--case"))throw Invalid();
            const int maxPlanBytes=4*1024*1024;
            string modelName=Required("--model"),evidenceDirectory=Path.GetFullPath(Required("--evidence"));
            var plan=CanonicalJson.Parse(ReadFile(planPath,token,maxPlanBytes),maxPlanBytes);
            return VerilogWorkflow.RunAuthored(modelName,plan,evidenceDirectory,sources,store,tools,limits,token);
        }
        if(command=="qualify-wrong")return VerilogApplicationWire.Parse(CanonicalJson.Seal(VerilogWrongTranslationQualification.Run(sources,store,tools,Path.GetFullPath(Required("--candidate")),token)));
        if(command=="invoke")return app.Host.Invoke(Required("--request")=="-"?Read(input,token):ReadFile(Required("--request"),token),token);
        string model=Required("--model");if(command=="request")return sources.CreateRequest(model,selectedLimits:limits).Data;
        var request=sources.CreateRequest(model,command,command=="export"?null:Required("--artifact"),toolProfileHash:command=="validate"?VerilogToolProfile.Identity:null,selectedLimits:limits);return app.Host.Execute(request,token).Data;
    }
    private static string ReadFile(string path,CancellationToken token,int maximum=65536){using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);if(stream.Length>maximum)throw new VerilogContractException("InputBudget","Complete JSON input exceeds its fixed byte cap.",VerilogStatus.ResourceLimit);using var reader=new StreamReader(stream,new UTF8Encoding(false,true),false);return Read(reader,token,maximum);}
    private static string Read(TextReader reader,CancellationToken token,int maximum=65536){using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);deadline.CancelAfter(30000);var text=new StringBuilder();var buffer=new char[4096];int n;while((n=reader.ReadAsync(buffer.AsMemory(),deadline.Token).AsTask().WaitAsync(deadline.Token).GetAwaiter().GetResult())!=0){if(n>maximum-text.Length)throw new VerilogContractException("InputBudget","Complete JSON input exceeds its finite cap.",VerilogStatus.ResourceLimit);text.Append(buffer,0,n);}string result=text.ToString();if(new UTF8Encoding(false,true).GetByteCount(result)>maximum)throw new VerilogContractException("InputBudget","Complete UTF-8 input exceeds its finite byte cap.",VerilogStatus.ResourceLimit);return result;}
    public static int Exit(JsonElement result)
    {
        if(!result.TryGetProperty("status",out var status))return 0;return status.GetString() switch
        {
            "Exported" or "Validated" or "Equivalent"=>0,"NotEquivalent"=>10,"UnsupportedModel" or "UnsupportedComparison"=>20,"RejectedModel"=>21,"InvalidRequest"=>2,"MissingTool"=>30,"ToolMismatch"=>31,"CompileFailed"=>40,"DialectRejected"=>41,"ToolFailed"=>42,"Canceled"=>50,"TimedOut"=>51,"ResourceLimit"=>52,"Incomplete"=>60,"InvalidResult"=>61,"Unavailable"=>62,"ForeignContext"=>63,"IntegrityMismatch"=>64,"OwnershipMismatch"=>65,"NativeNonSuccess"=>66,"StaleSource"=>67,_=>60
        };
    }
    private static VerilogContractException Invalid()=>new("CliArguments","Use a known explicit command, unique permitted options and required selectors.");
    private static JsonElement Error(VerilogStatus status,string code,string message)=>VerilogWire.Create(new{schema="chdl.verilog.diagnostic.v1",requestIdentity=new string('0',64),operation="compare",status=status.ToString(),diagnostics=new[]{new{code,message,elementId=(string?)null,instanceId=(string?)null,source=(object?)null,generated=(object?)null,contextComplete=false}}}).Data;
}
