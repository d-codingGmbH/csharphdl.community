using System.Text;
using System.Text.Json;
using CSharpHDL.Protocol;
using CSharpHDL.Runner.Worker;
using CSharpHDL.Traces;
using CSharpHDL.Traces.Host;

if (args.Length > 0 && args[0].StartsWith("mixed-", StringComparison.Ordinal))
    return MixedTraceCli.Run(args);

// Trusted physical configuration stays outside the portable, closed request.
try
{
    if(args.Length==1&&args[0]=="--help"){Console.Error.WriteLine("Trace profile m07-native-trace-v1: capabilities | cases | describe | run | start | replay | status | cancel | result | cleanup | invoke.\n--source-root ABS --store ABS --traces ABS --exports ABS --dotnet ABS\nrun/start: --case ID --key ID [--seed UINT64]; control/replay: --run GUID [--key ID]; invoke: --request FILE|-\nSee docs/traces/cli.md.");return 0;}
    if(args.Length==0)throw new ArgumentException();string op=args[0];
    var flags=new Dictionary<string,string>(StringComparer.Ordinal);string[] allowed=["source-root","store","traces","exports","dotnet","case","key","seed","run","request"];
    for(int i=1;i<args.Length;i+=2){if(!args[i].StartsWith("--")||i+1>=args.Length||!allowed.Contains(args[i][2..])||!flags.TryAdd(args[i][2..],args[i+1]))throw new ArgumentException();}
    string[] local=op switch {"run" or "start"=>["case","key","seed"],"replay"=>["run","key"],"status" or "cancel" or "result" or "cleanup"=>["run"],"invoke"=>["request"],_=>[]};
    if(flags.Keys.Any(k=>!new[]{"source-root","store","traces","exports","dotnet"}.Contains(k)&&!local.Contains(k)))throw new ArgumentException();
    bool metadata=op is "capabilities" or "cases" or "describe";
    string Get(string key)=>flags.TryGetValue(key,out var value)?value:metadata?Path.Combine(AppContext.BaseDirectory,"unused-"+key):throw new ArgumentException();
    var host=new TraceHost(new(){Runner=new(){SourceRoot=Get("source-root"),StoreRoot=Get("store"),DotnetPath=flags.GetValueOrDefault("dotnet",Environment.ProcessPath!)},TraceRoot=Get("traces"),ExportRoot=Get("exports")});
    JsonElement request;
    if(op=="invoke")
    {
        string file=Get("request");using var input=file=="-"?Console.OpenStandardInput():File.OpenRead(file);using var data=new MemoryStream();byte[] buffer=new byte[4096];int n;
        while((n=input.Read(buffer))>0){if(data.Length+n>65536)throw new TraceContractException("RequestLimit","Invocation exceeds its finite input envelope.",TraceOperationResult.ResourceLimit);data.Write(buffer,0,n);}request=CanonicalJson.Parse(data.ToArray(),65536);
    }
    else if(metadata)request=CanonicalJson.Parse(JsonSerializer.Serialize(new{schema="chdl.trace.invoke.v1",operation=op}));
    else if(op is "run" or "start")request=host.CreateRun(Get("case"),Get("key"),seed:flags.GetValueOrDefault("seed"),start:op=="start");
    else if(op=="replay")request=host.CreateReplay(Guid.Parse(Get("run")),Get("key"));
    else if(op is "status" or "cancel" or "result" or "cleanup")request=host.Control(op,Guid.Parse(Get("run")));
    else throw new ArgumentException();
    using var stop=new CancellationTokenSource();ConsoleCancelEventHandler handler=(_,e)=>{e.Cancel=true;stop.Cancel();};Console.CancelKeyPress+=handler;
    try{var reply=host.Invoke(request.GetRawText(),stop.Token);Console.WriteLine(CanonicalJson.Canonical(reply.Data));return reply.ExitCode;}finally{Console.CancelKeyPress-=handler;}
}
catch(Exception e)when(e is ArgumentException or IOException or UnauthorizedAccessException or CSharpHDL.Runner.RunnerContractException or ProtocolContractException or TraceContractException)
{
    string code=e is CSharpHDL.Runner.RunnerContractException r?r.Code:e is TraceContractException t?t.Code:e is ProtocolContractException p?p.Code:"CliArguments";
    var outcome=e is TraceContractException known?known.Outcome:code is "OwnershipLost" or "ForeignRun" or "Conflict"?TraceOperationResult.ForeignContext:code is "MissingPrerequisite" or "Expired"?TraceOperationResult.Unavailable:code is "PayloadLimit" or "ResourceLimit"?TraceOperationResult.ResourceLimit:TraceOperationResult.InvalidRequest;
    Console.WriteLine(CanonicalJson.Canonical(TraceHostWire.Error(code,"Explicit invocation configuration or bounded request is invalid/unavailable.",outcome)));return TraceHost.Exit(outcome);
}
