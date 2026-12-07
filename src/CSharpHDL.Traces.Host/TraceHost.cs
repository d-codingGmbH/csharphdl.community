using System.Diagnostics;
using System.Text;
using System.Text.Json;
using CSharpHDL.Protocol;
using CSharpHDL.Runner;
using CSharpHDL.Runner.Worker;
using CSharpHDL.Runtime;
using CSharpHDL.Traces.Runner;

namespace CSharpHDL.Traces.Host;

public sealed class TraceHostOptions
{
    public required LocalRunnerOptions Runner {get;init;}
    public required string TraceRoot {get;init;}
    public required string ExportRoot {get;init;}
}
public sealed record TraceHostReply(JsonElement Data,int ExitCode);

/// <summary>One explicit composition for local CLI and real tests. The shared services own all semantics.</summary>
public sealed class TraceHost
{
    private readonly TraceHostOptions options;
    private readonly LocalRunnerOptions original;
    private readonly RunnerRegistry registry;
    private readonly RunnerTraceAuthority authority;
    private readonly TraceArtifactStore traces;
    private readonly TraceVcdExportApplication exports;
    public TraceHost(TraceHostOptions options)
    {
        this.options=options??throw new ArgumentNullException(nameof(options));
        if(!Path.IsPathFullyQualified(options.TraceRoot)||!Path.IsPathFullyQualified(options.ExportRoot))throw new TraceContractException("Configuration","Trusted absolute trace/export roots required.");
        original=new(){StoreRoot=options.Runner.StoreRoot,SourceRoot=options.Runner.SourceRoot,DotnetPath=options.Runner.DotnetPath,Policy=options.Runner.Policy,EnableM07Cases=true,ExecutionSelection=options.Runner.ExecutionSelection};
        registry=original.RegistryForMetadata();authority=new(original);traces=new(new(){Root=options.TraceRoot,OriginAuthority=authority});exports=new(traces,new(){Root=options.ExportRoot});
    }
    public RunnerRegistry Registry=>registry;
    public JsonElement CreateRun(string caseId,string key,JsonElement? capture=null,string? seed=null,JsonElement? parameters=null,bool start=false)
    {
        var request=RunnerWire.CreateRequest(registry,caseId,key,seed,parameters,operation:start?"start":"run");return TraceHostWire.Create(start?"start":"run",request.Data,capture??TraceHostWire.Capture());
    }
    public JsonElement CreateReplay(Guid run,string key,JsonElement? capture=null)
    {
        var controller=LocalRunnerController.OpenExisting(original);return TraceHostWire.Create("replay",controller.ReplayRequest(run,key).Data,capture??TraceHostWire.Capture());
    }
    public JsonElement Control(string operation,Guid run)=>TraceHostWire.Create(operation,LocalRunnerController.OpenExisting(original).ControlRequest(operation,run).Data);
    /// <summary>Read the separately committed actual backend record, optionally joined to an already published current-source trace. This never executes or publishes a run.</summary>
    public JsonElement? InspectExecutionEvidence(Guid run,string? receiptId=null,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        var controller=LocalRunnerController.OpenExisting(original);
        var owned=controller.InspectExecutionEvidence(controller.ControlRequest("result",run).Document.Json);
        if(owned is null)return null;
        TraceOwnedSnapshot? snapshot=null;
        if(receiptId is not null)
        {
            snapshot=traces.Open(receiptId,TraceInspectionMode.CurrentCatalogVerified,token);
            var result=owned.Origin.Reply.Document.Data;
            if(snapshot.Origin.OwnerId!=owned.Origin.OwnerId||snapshot.Origin.PublicationIdentity!=owned.Origin.Identity||
                snapshot.Origin.Key.RunId!=run||snapshot.Origin.Key.AttemptId.ToString("D")!=result.GetProperty("attemptId").GetString()||
                snapshot.Origin.Key.RequestIdentity!=owned.Origin.Request.Identity||
                CanonicalJson.Hash(snapshot.Origin.OriginalResult)!=owned.Origin.Reply.Document.Identity||
                CanonicalJson.Hash(snapshot.Origin.OriginalInputs)!=owned.Origin.Reply.CapturedInputs!.Identity)
                throw new TraceContractException("M21EvidenceContext","Backend record and published trace belong to different owned terminal contexts.",TraceOperationResult.ForeignContext);
        }
        token.ThrowIfCancellationRequested();
        return CanonicalJson.Seal(CanonicalJson.Parse(JsonSerializer.Serialize(new
        {
            schema="chdl.trace.execution-evidence.m21.v1",ownerId=owned.Origin.OwnerId.ToString("D"),
            originIdentity=owned.Origin.Identity,backendEvidenceIdentity=owned.Identity,backendEvidence=owned.Data,
            receiptIdentity=snapshot?.Receipt.Identity,manifestIdentity=snapshot?.Manifest.Identity,
            archiveIdentity=snapshot?.Archive.Identity,mapIdentity=snapshot?.Map.Identity,
            traceIdentity=snapshot?.Origin.Identity,currentSourcesVerified=snapshot?.CurrentSourcesVerified
        })));
    }
    public TraceHostReply Invoke(string json,CancellationToken token=default)
    {
        string operation="invoke";
        try
        {
            if(json is null||json.Length>65536)throw new TraceContractException("RequestLimit","Trace invocation exceeds its finite input envelope.",TraceOperationResult.ResourceLimit);
            var raw=CanonicalJson.Parse(json,65536);
            if(raw.TryGetProperty("schema",out var schema)&&schema.GetString()=="chdl.trace.request.v1")return TraceOperation(TraceWire.Parse(raw),token);
            var request=TraceHostWire.Parse(json,registry);operation=request.GetProperty("operation").GetString()!;
            if(operation is "capabilities" or "cases")return new(Capabilities(operation),0);
            if(operation=="describe")return Reply(operation,TraceOperationResult.Succeeded,response:TraceHostWire.Describe());
            var runner=RunnerWire.ParseRequest(request.GetProperty("runner").GetRawText(),registry);
            if(operation is "run" or "start" or "replay")
            {
                Expire(token);RunnerReplayAdmission? replay=null;
                if(operation=="replay")
                {
                    var controller=LocalRunnerController.OpenExisting(original);var origin=runner.Data.GetProperty("origin");Guid run=Guid.Parse(origin.GetProperty("runId").GetString()!);
                    var pair=controller.ResultWithInputs(controller.ControlRequest("result",run).Document.Json);replay=RunnerReplay.Admit(runner.Document.Json,pair.Document.Json,pair.CapturedInputs!.Json,registry);
                }
                var execution=replay?.ExecutionRequest??runner;JsonElement? capture=null;
                if(request.GetProperty("capture").ValueKind!=JsonValueKind.Null)
                {
                    var policy=request.GetProperty("capture");var prepared=registry.PrepareTrustedCase(execution,token);var model=RuntimeLoader.Load(prepared.Descriptor,prepared.CurrentSources,execution.Limits.ToNativeLimits(),token);
                    capture=TraceWire.Create(new {schema="chdl.trace.capture-request.v1",runnerRequestIdentity=execution.Identity,capturePolicy=new {required=policy.GetProperty("required"),signalIds=model.Model.Storage.OrderBy(s=>s.Id,StringComparer.Ordinal).Select(s=>s.Id).ToArray(),phases=policy.GetProperty("phases"),maxFrames=policy.GetProperty("maxFrames"),maxSamples=policy.GetProperty("maxSamples"),maxArchiveBytes=policy.GetProperty("maxArchiveBytes"),maxWork=policy.GetProperty("maxWork"),maxMilliseconds=policy.GetProperty("maxMilliseconds")}},seal:false).Data;
                }
                var configured=new LocalRunnerOptions{StoreRoot=original.StoreRoot,SourceRoot=original.SourceRoot,DotnetPath=original.DotnetPath,Policy=original.Policy,EnableM07Cases=true,TraceCaptureRequest=capture,ExecutionSelection=original.ExecutionSelection};
                var owned=new LocalRunnerController(configured);var status=operation=="replay"?owned.Replay(runner.Document.Json):owned.Start(runner.Document.Json);
                if(operation=="start")return StatusReply(operation,status,token);
                var watch=Stopwatch.StartNew();while(status.Data.GetProperty("outcome").ValueKind==JsonValueKind.Null)
                {
                    if(token.IsCancellationRequested)status=owned.Cancel(WorkerHost.Query("cancel",status));
                    if(watch.ElapsedMilliseconds>420000)throw new TraceContractException("RunWait","Bounded owned runner wait did not publish a terminal.",TraceOperationResult.Incomplete);
                    Thread.Sleep(25);status=owned.Status(WorkerHost.Query("status",status));
                }
                return TerminalReply(operation,owned,status,token);
            }
            var existing=LocalRunnerController.OpenExisting(original);
            if(operation=="cleanup")
            {
                var status=existing.Status(ControlJson("status",runner));
                if(status.Data.GetProperty("outcome").ValueKind==JsonValueKind.Null)throw new TraceContractException("CleanupRunning","Explicit terminal/cancel completion is required before artifact cleanup.",TraceOperationResult.Incomplete);
                var key=Key(status);var removedExports=exports.CleanupRun(key,token);var removedTraces=traces.CleanupRun(key,token);var lateExports=exports.CleanupRun(key,token);var cleaned=existing.Cleanup(runner.Document.Json);
                return Reply(operation,TraceOperationResult.Succeeded,runner:CanonicalJson.Parse(cleaned.Json),cleanup:new{removedExports=removedExports.Concat(lateExports).Distinct(StringComparer.Ordinal).Count(),removedTraces=removedTraces.Count,originalRemoved=true});
            }
            var state=operation=="cancel"?existing.Cancel(runner.Document.Json):existing.Status(operation=="result"?ControlJson("status",runner):runner.Document.Json);
            return state.Data.GetProperty("outcome").ValueKind==JsonValueKind.Null?StatusReply(operation,state,token):TerminalReply(operation,existing,state,token);
        }
        catch(TraceContractException e){return Reply(operation,e.Outcome,code:e.Code,message:e.Message);}
        catch(RunnerContractException e){return Reply(operation,e.Code is "ResourceLimit" or "PayloadLimit"?TraceOperationResult.ResourceLimit:e.Code is "ForeignRun" or "OwnershipLost" or "Conflict"?TraceOperationResult.ForeignContext:e.Code=="MissingPrerequisite"?TraceOperationResult.Unavailable:TraceOperationResult.InvalidRequest,code:e.Code,message:e.Message);}
        catch(OperationCanceledException){return Reply(operation,TraceOperationResult.Canceled,code:"Canceled",message:"Trace invocation canceled.");}
        catch(ProtocolContractException e){return Reply(operation,e.Code=="PayloadLimit"?TraceOperationResult.ResourceLimit:TraceOperationResult.InvalidRequest,code:e.Code,message:"Closed invocation validation failed.");}
        catch(RuntimeException){return Reply(operation,TraceOperationResult.Stale,code:"ModelAdmission",message:"Current native design/source admission failed before trace invocation.");}
        catch(Exception e)when(e is JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException or FormatException or IOException or UnauthorizedAccessException){return Reply(operation,TraceOperationResult.InvalidRequest,code:"InvocationData",message:"Bounded invocation/resource data is unavailable or malformed.");}
    }
    private TraceHostReply TraceOperation(TraceDocument request,CancellationToken token)
    {
        string op=request.Data.GetProperty("operation").GetString()!;
        if(op=="capabilities")return new(Capabilities(op),0);
        if(op=="describe")return Reply(op,TraceOperationResult.Succeeded,response:TraceHostWire.Describe());
        if(op=="query"){var result=new TraceQueryApplication(traces).Query(request.Json,token);return new(result.Data,Exit(Enum.Parse<TraceOperationResult>(result.Data.GetProperty("operationResult").GetString()!)));}
        if(op=="context"){var result=new TraceAssertionContextApplication(traces,new RunnerAssertionAuthority(original)).Resolve(request.Json,token);return Reply(op,result.Outcome,response:result.Context?.Data,window:result.Window?.Data,code:result.Code,message:result.Diagnostic);}
        if(op=="export"){var result=exports.Export(request.Json,token);return Reply(op,result.Outcome,response:result.Artifact?.Sidecar.Data,code:result.Code,message:result.Diagnostic);}
        if(op=="inspect")
        {
            var snapshot=traces.Open(request.Data.GetProperty("receiptId").GetString()!,Enum.Parse<TraceInspectionMode>(request.Data.GetProperty("sourceMode").GetString()!),token);
            return Reply(op,TraceOperationResult.Succeeded,receipt:snapshot.Receipt.Data,manifest:snapshot.Manifest.Data,artifactGoal:snapshot.ArtifactGoalSatisfied,originalGoal:snapshot.OriginalGoalSatisfied);
        }
        throw new TraceContractException("Operation","Trace operation unsupported.",TraceOperationResult.Unsupported);
    }
    private void Expire(CancellationToken token){exports.CleanupExpired(token);traces.CleanupExpired(token);}
    private TraceHostReply StatusReply(string operation,RunnerDocument status,CancellationToken token)=>status.Data.GetProperty("outcome").ValueKind==JsonValueKind.Null?Reply(operation,TraceOperationResult.Succeeded,runner:Summary(status),accepted:true):TerminalReply(operation,LocalRunnerController.OpenExisting(original),status,token);
    private TraceHostReply TerminalReply(string operation,LocalRunnerController controller,RunnerDocument status,CancellationToken token)
    {
        var pair=controller.ResultWithInputs(WorkerHost.Query("result",status));var captured=controller.InspectNativeCapture(WorkerHost.Query("result",status));TraceOwnedSnapshot? snapshot=null;
        bool originalGoal=pair.Outcome=="Passed",required=captured.CaptureRequest?.GetProperty("capturePolicy").GetProperty("required").GetBoolean()??captured.Code!="CaptureNotRequested";
        try{if(captured.Candidate is not null)snapshot=traces.Publish(authority.PrepareCaptured(Key(status),token),token);}
        catch(TraceContractException e)
        {
            var failed=Reply(operation,e.Outcome,runner:Summary(pair.Document),accepted:true,originalGoal:originalGoal,artifactGoal:!required,combinedGoal:originalGoal&&!required,code:e.Code,message:e.Message);
            return failed with{ExitCode=OriginalExit(pair.Outcome,required?Exit(e.Outcome):0)};
        }
        bool artifact=snapshot?.ArtifactGoalSatisfied??(captured.Code=="CaptureNotRequested"&&!required);var outcome=snapshot is not null?(snapshot.Archive.Data.GetProperty("capture").GetProperty("state").GetString()=="Complete"?TraceOperationResult.Succeeded:TraceOperationResult.Incomplete):TraceOperationResult.NotCaptured;
        var reply=Reply(operation,outcome,runner:Summary(pair.Document),receipt:snapshot?.Receipt.Data,manifest:snapshot?.Manifest.Data,accepted:true,originalGoal:originalGoal,artifactGoal:artifact,combinedGoal:originalGoal&&artifact,code:snapshot is null?captured.Code:null);
        return reply with{ExitCode=OriginalExit(pair.Outcome,required&&!artifact?Exit(outcome):0)};
    }
    private static int OriginalExit(string outcome,int passedExit)=>outcome switch{"Passed"=>passedExit,"AssertionFailed"=>10,"RuntimeFailed"=>11,"Canceled"=>12,"TimedOut"=>13,"Incomplete"=>22,"ResourceLimit"=>23,_=>24};

    private static TraceRunKey Key(RunnerDocument status)=>new(Guid.Parse(status.Data.GetProperty("runId").GetString()!),Guid.Parse(status.Data.GetProperty("attemptId").GetString()!),status.Data.GetProperty("requestIdentity").GetString()!);
    private static string ControlJson(string operation,RunnerRequest request)=>JsonSerializer.Serialize(new{schema="chdl.runner.request.v1",operation,runId=request.Data.GetProperty("runId"),attemptId=request.Data.GetProperty("attemptId"),requestIdentity=request.Data.GetProperty("requestIdentity")});
    private static JsonElement Summary(RunnerDocument document)
    {
        var d=document.Data;
        if(document.Schema=="chdl.runner.result.v1")return CanonicalJson.Parse(JsonSerializer.Serialize(new{schema="chdl.trace.original-result-summary.v1",runId=d.GetProperty("runId"),attemptId=d.GetProperty("attemptId"),originAttemptId=d.GetProperty("originAttemptId"),requestIdentity=d.GetProperty("requestIdentity"),outcome=d.GetProperty("outcome"),originalCause=d.GetProperty("originalCause"),acceptedStopCause=d.GetProperty("acceptedStopCause"),requiredAssertions=d.GetProperty("requiredAssertions"),evaluatedAssertions=d.GetProperty("evaluatedAssertions"),passedAssertions=d.GetProperty("passedAssertions"),failedAssertions=d.GetProperty("failedAssertions"),resultIdentity=document.Identity,inputIdentity=d.GetProperty("inputIdentity"),checkPlanIdentity=d.GetProperty("checkPlanIdentity"),inputCaptureComplete=d.GetProperty("inputCaptureComplete"),runtimeExplicitCompletion=d.GetProperty("runtimeExplicitCompletion")}));
        return CanonicalJson.Parse(JsonSerializer.Serialize(new{schema="chdl.trace.status-summary.v1",runId=d.GetProperty("runId"),attemptId=d.GetProperty("attemptId"),requestIdentity=d.GetProperty("requestIdentity"),lifecycle=d.GetProperty("lifecycle"),outcome=d.GetProperty("outcome")}));
    }
    private JsonElement Capabilities(string operation)
    {
        var cases=registry.Capabilities().GetProperty("cases");return TraceHostWire.Seal(new{schema="chdl.trace.host-capability.v1",operation,profile="m07-native-trace-v1",sdk=RunnerIdentity.Sdk,nativeDigest=RunnerIdentity.NativeDigest,traceImplementationHash=TraceWire.ImplementationHash,operations=new[]{"capabilities","cases","describe","run","start","status","cancel","result","replay","cleanup","inspect","query","context","export"},cases,requestSchemas=new[]{"chdl.trace.invoke.v1","chdl.trace.request.v1"},runnerCompatibility="Closed unchanged M06 v1 embedded request and original result authority; separate explicit M07 profile",checkpointResumeUnsupported=true});
    }
    private static TraceHostReply Reply(string operation,TraceOperationResult outcome,JsonElement? runner=null,JsonElement? receipt=null,JsonElement? manifest=null,JsonElement? response=null,JsonElement? window=null,object? cleanup=null,bool accepted=false,bool? originalGoal=null,bool? artifactGoal=null,bool? combinedGoal=null,string? code=null,string? message=null)
    {
        if(message?.Length>512)message=message[..512];return new(TraceHostWire.Seal(new{schema="chdl.trace.host-reply.v1",operation,operationResult=outcome.ToString(),transportAccepted=accepted,originalGoalSatisfied=originalGoal,artifactGoalSatisfied=artifactGoal,combinedGoalSatisfied=combinedGoal,runner,receipt,manifest,response,window,cleanup,code,message}),Exit(outcome));
    }
    public static int Exit(TraceOperationResult outcome)=>outcome switch{TraceOperationResult.Succeeded=>0,TraceOperationResult.Incomplete=>30,TraceOperationResult.NotCaptured=>31,TraceOperationResult.NotFound=>32,TraceOperationResult.Stale=>33,TraceOperationResult.Unsupported=>34,TraceOperationResult.ResourceLimit=>35,TraceOperationResult.Canceled=>36,TraceOperationResult.Unavailable=>37,TraceOperationResult.ForeignContext=>38,TraceOperationResult.IntegrityMismatch=>39,_=>40};
}
