using System.Text;
using System.Text.Json;
using CSharpHDL.Protocol;
using CSharpHDL.Verification.Formal;

namespace CSharpHDL.Verification.Host;

/// <summary>Headless in-process composition. Only check starts the explicitly registered executor; no network listener.</summary>
public sealed class VerificationHost:IDisposable
{
    private sealed class Run(VerificationResource resource,string id,string requestIdentity)
    {
        internal readonly VerificationResource Resource=resource;
        internal readonly string Id=id,RequestIdentity=requestIdentity;
        internal readonly CancellationTokenSource Cancellation=new();
        internal string Lifecycle="Queued";
        internal bool CancelRequested,ExecutorEntered;
        internal VerificationExecutionResult? Result;
        internal string? Code;
    }
    private readonly object gate=new();private readonly Dictionary<string,VerificationResource> resources=new(StringComparer.Ordinal);
    private readonly Dictionary<string,Run> runs=new(StringComparer.Ordinal);private readonly Dictionary<string,Run> keys=new(StringComparer.Ordinal);
    private readonly IVerificationExecutor? executor;private bool disposed;
    public VerificationHost(IEnumerable<VerificationResource> registrations,IVerificationExecutor? executor=null)
    {
        ArgumentNullException.ThrowIfNull(registrations);this.executor=executor;
        foreach(var resource in registrations){VerificationHostWire.Require(resource is not null&&resources.Count<16&&resources.TryAdd(resource.Id,resource),"Registration","At most sixteen unique trusted resources are admitted.");}
    }
    public JsonElement Invoke(string json,CancellationToken cancellationToken=default)
    {
        string operation="invoke";Run? run=null;VerificationResource? resource=null;
        try
        {
            VerificationHostWire.Require(!disposed,"Disposed","Host lifetime has ended.","Unavailable");
            if(cancellationToken.IsCancellationRequested)return Reply(operation,"Canceled",code:"CanceledBeforeAdmission");
            var request=VerificationHostWire.ParseRequest(json);operation=request.GetProperty("operation").GetString()!;
            if(operation is "capabilities" or "describe")return Reply(operation,"Succeeded",data:new
            {kind="Capabilities",profileId=FifoVerification.ProfileId,schemaIds=new[]{VerificationHostWire.RequestSchema,VerificationHostWire.ReplySchema},operations=new[]{"capabilities","describe","check","status","cancel","query"},
                resources=resources.Values.OrderBy(r=>r.Id,StringComparer.Ordinal).Select(r=>new{resourceId=r.Id,r.ContextId,availability=executor is null?"Unavailable":r.Availability.ToString(),modelId=r.Context.GetProperty("modelId").GetString(),contentHash=r.Context.GetProperty("contentHash").GetString()}),
                limits=new{maxRows=64,maxSignals=16,maxBytes=262144,maxRuns=64,maxResources=16,maxRetainedRows=512,maxRetainedBytes=4194304},persistence="HostLifetimeOnly"});
            string resourceId=request.GetProperty("resourceId").GetString()!;
            VerificationHostWire.Require(resources.TryGetValue(resourceId,out resource),"ResourceNotFound","Resource is not registered.","NotFound");
            if(operation=="check")
            {
                MatchResource(resource!,request);Fresh(resource!);
                VerificationHostWire.Require(executor is not null&&resource!.Availability==FifoProofAvailability.Available,"ExecutorUnavailable","No available trusted executor is registered.","Unavailable");
                string identity=CanonicalJson.Hash(request),key=resource!.Id+"/"+request.GetProperty("clientKey").GetString();bool created=false;
                lock(gate)
                {
                    if(keys.TryGetValue(key,out run))VerificationHostWire.Require(run.RequestIdentity==identity,"ClientKeyConflict","Client key already binds another request.","ForeignContext");
                    else{VerificationHostWire.Require(runs.Count<64,"RunLimit","Host run retention limit reached.","ResourceLimit");run=new(resource,Guid.NewGuid().ToString("N"),identity);runs.Add(run.Id,run);keys.Add(key,run);created=true;}
                }
                if(created){var started=run!;_=Task.Run(()=>Execute(started));}
                lock(gate)return Reply(operation,run!.Lifecycle=="Terminal"?"Succeeded":"Accepted",run,accepted:true);
            }
            lock(gate)
            {
                VerificationHostWire.Require(runs.TryGetValue(request.GetProperty("runId").GetString()!,out run),"RunNotFound","Run is not retained in this host lifetime.","NotFound");
                VerificationHostWire.Require(ReferenceEquals(run!.Resource,resource)&&run.RequestIdentity==request.GetProperty("requestIdentity").GetString(),"RunJoin","Run/request/resource join differs.","ForeignContext");MatchResource(resource!,request);
            }
            // Cancellation targets the already admitted owned run even when its
            // current source has since changed; no new execution is admitted.
            if(operation!="cancel")Fresh(resource!);
            if(operation=="cancel")
            {
                bool cancel;lock(gate){cancel=run!.Lifecycle!="Terminal";if(cancel){run.CancelRequested=true;run.Lifecycle="CancelRequested";}}
                if(cancel)run!.Cancellation.Cancel();lock(gate)return Reply(operation,cancel?"Accepted":"Succeeded",run,accepted:true);
            }
            if(operation=="status"){lock(gate)return Reply(operation,run!.Lifecycle=="Terminal"?"Succeeded":"Incomplete",run,accepted:true,code:run.Lifecycle=="Terminal"?run.Code:"RunInProgress");}
            lock(gate)
            {
                VerificationHostWire.Require(run!.Lifecycle=="Terminal","RunInProgress","Query evidence is not terminal yet.","Incomplete");
                VerificationHostWire.Require(run.Result is not null&&run.Result.ExecutionIdentity==request.GetProperty("executionIdentity").GetString(),"ExecutionJoin","Query names a different terminal execution.","ForeignContext");
            }
            var result=run!.Result!;
            VerificationHostWire.Require(result.Retained&&resource!.EvidenceRetained(result.ExecutionIdentity),"EvidenceNotRetained","Current retained artifact closure is missing or changed.","NotRetained");
            return Query(request.GetProperty("selector"),operation,run);
        }
        catch(VerificationHostException error){lock(gate)return Reply(operation,error.Outcome,run,resource,code:error.Code,message:error.Message);}
        catch(ProtocolContractException error){lock(gate)return Reply(operation,error.Code=="PayloadLimit"?"ResourceLimit":"InvalidRequest",run,resource,code:error.Code,message:"Closed protocol validation failed.");}
        catch(Exception error)when(error is ArgumentException or InvalidOperationException or JsonException or KeyNotFoundException or IOException or UnauthorizedAccessException)
        {lock(gate)return Reply(operation,"Unavailable",run,resource,code:"InvocationData",message:"Trusted current source or retained evidence is unavailable or malformed.");}
    }
    private static void MatchResource(VerificationResource resource,JsonElement request)=>VerificationHostWire.Require(request.GetProperty("contextId").GetString()==resource.ContextId,"ContextJoin","Request belongs to another source/model/check/tool context.","ForeignContext");
    private static void Fresh(VerificationResource resource)=>VerificationHostWire.Require(resource.CurrentContextId()==resource.ContextId,"CurrentSourceStale","Current registered source/model/check/tool context changed.","Stale");
    private async Task Execute(Run run)
    {
        try
        {
            lock(gate)
            {
                if(run.CancelRequested){run.Result=Stopped(run,VerificationRunOutcome.Canceled,true);run.Lifecycle="Terminal";return;}
                run.Lifecycle="Running";run.ExecutorEntered=true;
            }
            var result=await executor!.ExecuteAsync(new(run.Id,run.RequestIdentity,run.Resource),run.Cancellation.Token).ConfigureAwait(false);
            VerificationHostWire.Require(result.ContextId==run.Resource.ContextId&&VerificationHostWire.IsHash(result.ExecutionIdentity),"ExecutorContext","Executor returned another context or invalid execution identity.","ForeignContext");
            VerificationHostWire.Require(Enum.IsDefined(result.RunOutcome)&&Enum.IsDefined(result.SafetyOutcome)&&Enum.IsDefined(result.Health)&&Enum.IsDefined(result.Applicability)&&Enum.IsDefined(result.Availability),"ExecutorResult","Typed terminal result is invalid.");
            VerificationHostWire.Require(Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(result.Rows,VerificationHostWire.Json))+Encoding.UTF8.GetByteCount(CanonicalJson.Canonical(result.Evidence))<=4194304,"RetainedLimit","Terminal evidence exceeds four MiB.","ResourceLimit");
            ValidateSources(run.Resource,result.Rows);
            lock(gate)
            {
                if(run.CancelRequested)result=new(result.ContextId,result.ExecutionIdentity,result.OwnedWorkStopped?VerificationRunOutcome.Canceled:VerificationRunOutcome.Unavailable,
                    FifoProofSafetyOutcome.Unknown,FifoProofHealthStatus.Unknown,result.Applicability,FifoProofAvailability.Unavailable,[],result.Evidence,result.OwnedWorkStopped,false);
                else if(!result.OwnedWorkStopped){run.Code="OwnedStopUnconfirmed";result=Stopped(run,VerificationRunOutcome.Unavailable,false);}
                else if(result.RunOutcome is VerificationRunOutcome.Canceled or VerificationRunOutcome.TimedOut or VerificationRunOutcome.Incomplete or VerificationRunOutcome.Unavailable or VerificationRunOutcome.ResourceLimit)
                    result=new(result.ContextId,result.ExecutionIdentity,result.RunOutcome,FifoProofSafetyOutcome.Unknown,FifoProofHealthStatus.Unknown,result.Applicability,result.Availability,result.Rows,result.Evidence,true,result.Retained);
                run.Result=result;run.Lifecycle="Terminal";
            }
        }
        catch(Exception error)
        {
            lock(gate){run.Code=error is VerificationHostException typed?typed.Code:"ExecutorIncomplete";run.Result=Stopped(run,VerificationRunOutcome.Unavailable,!run.ExecutorEntered);run.Lifecycle="Terminal";}
        }
    }
    private static VerificationExecutionResult Stopped(Run run,VerificationRunOutcome outcome,bool stopped)=>new(run.Resource.ContextId,
        CanonicalJson.Hash(JsonSerializer.SerializeToElement(new{run.Id,outcome=outcome.ToString(),stopped})),outcome,FifoProofSafetyOutcome.Unknown,FifoProofHealthStatus.Unknown,FifoProofApplicability.Applicable,FifoProofAvailability.Unavailable,[],JsonSerializer.SerializeToElement(new{stopConfirmed=stopped,executorEntered=run.ExecutorEntered}),stopped,false);
    private static void ValidateSources(VerificationResource resource,IReadOnlyList<VerificationQueryRow> rows)
    {
        var files=resource.Definitions.Where(r=>r.Source is not null).Select(r=>(r.Source!.Path,r.Source.Hash)).ToHashSet();
        foreach(var row in rows)
        {
            if(row.Source is not null)VerificationHostWire.Require(files.Contains((row.Source.Path,row.Source.Hash)),"ExecutorSource","Returned row belongs to another source catalog.","ForeignContext");
            if(row.Kind!=VerificationQueryKind.Counterexample){var definition=resource.Definitions.SingleOrDefault(d=>d.Id==row.Id&&d.Kind==row.Kind);VerificationHostWire.Require(definition is not null&&definition.Source==row.Source,"ExecutorSource","Property/assumption/bin source binding changed.","ForeignContext");}
            foreach(var value in row.Values)VerificationHostWire.Require(files.Contains((value.Source.Path,value.Source.Hash)),"ExecutorSource","Returned signal belongs to another source catalog.","ForeignContext");
        }
    }
    private JsonElement Query(JsonElement selector,string operation,Run run)
    {
        var result=run.Result!;var kind=Enum.Parse<VerificationQueryKind>(selector.GetProperty("kind").GetString()!);string? id=selector.GetProperty("id").GetString();
        int offset=selector.GetProperty("offset").GetInt32(),limit=selector.GetProperty("limit").GetInt32(),budget=selector.GetProperty("maxBytes").GetInt32();
        var selected=result.Rows.Where(r=>r.Kind==kind&&(id is null||r.Id==id)).OrderBy(r=>r.Index).ThenBy(r=>r.Id,StringComparer.Ordinal).ToArray();
        VerificationHostWire.Require(selected.Length>0,kind==VerificationQueryKind.Counterexample?"CounterexampleNotRetained":"SelectorNotFound","Requested evidence kind/ID is not retained.",kind==VerificationQueryKind.Counterexample?"NotRetained":"NotFound");
        VerificationHostWire.Require(offset<selected.Length,"SelectorOffset","Query offset is outside the retained selection.");
        string[] available=selected.SelectMany(r=>r.Values).Select(v=>v.SignalId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        string[] signals=selector.GetProperty("signalIds").EnumerateArray().Select(v=>v.GetString()!).ToArray();
        VerificationHostWire.Require(signals.All(s=>available.Contains(s,StringComparer.Ordinal)),"SignalSelector","Signal selector is outside this retained evidence.");
        if(signals.Length==0)signals=available;
        VerificationHostWire.Require(signals.Length<=16,"SignalLimit","Select at most sixteen retained signals explicitly.","ResourceLimit");
        var rows=new List<VerificationQueryRow>();
        for(int i=offset;i<selected.Length&&rows.Count<limit;i++)
        {
            rows.Add(selected[i] with{Values=Array.AsReadOnly(selected[i].Values.Where(v=>signals.Contains(v.SignalId,StringComparer.Ordinal)).ToArray())});
            var candidate=Window();if(Encoding.UTF8.GetByteCount(CanonicalJson.Canonical(candidate))>budget){rows.RemoveAt(rows.Count-1);break;}
        }
        VerificationHostWire.Require(rows.Count>0,"WindowByteLimit","The next complete source-linked row does not fit the requested byte envelope.","ResourceLimit");
        return Window();
        JsonElement Window()
        {
            bool complete=offset+rows.Count==selected.Length;bool unavailable=rows.Any(r=>r.Availability==FifoProofAvailability.Unavailable);
            return Reply(operation,unavailable?"Unavailable":complete?"Succeeded":"Incomplete",run,accepted:true,data:new
            {kind="Window",selector,rows,offset,totalRows=selected.Length,returnedRows=rows.Count,nextOffset=complete?(int?)null:offset+rows.Count,complete,
                selectedSignalIds=signals,availableSignalIds=available,evidenceRetained=true,evidenceIdentity=CanonicalJson.Hash(result.Evidence)});
        }
    }
    private static JsonElement Reply(string operation,string outcome,Run? run=null,VerificationResource? resource=null,object? data=null,bool accepted=false,string? code=null,string? message=null)
    {
        resource??=run?.Resource;var result=run?.Result;if(message?.Length>512)message=message[..512];if(operation.Length>32)operation="invoke";
        bool invalidScope=outcome is "NotRetained" or "Stale" or "ForeignContext" or "NotFound" or "InvalidRequest" or "Unavailable" or "ResourceLimit" or "Unsupported" or "Canceled";
        bool validPage=outcome=="Incomplete"&&data is not null;
        bool qualified=(outcome=="Succeeded"||validPage)&&result is{RunOutcome:VerificationRunOutcome.Passed,SafetyOutcome:FifoProofSafetyOutcome.Proved,Health:FifoProofHealthStatus.Healthy,Applicability:FifoProofApplicability.Applicable,Availability:FifoProofAvailability.Available,OwnedWorkStopped:true}&&
            resource!.Context.GetProperty("proofMode").GetString()=="base+inductionmax8"&&resource.Context.GetProperty("witnessBound").GetInt32()==8&&resource.Context.GetProperty("inductionMaximum").GetInt32()==8;
        return VerificationHostWire.Seal(new{schema=VerificationHostWire.ReplySchema,operation,operationResult=outcome,transportAccepted=accepted,resourceId=resource?.Id,contextId=resource?.ContextId,runId=run?.Id,requestIdentity=run?.RequestIdentity,executionIdentity=result?.ExecutionIdentity,
            lifecycle=run?.Lifecycle,cancelRequested=run?.CancelRequested??false,originalRunOutcome=result?.RunOutcome.ToString(),safetyOutcome=result?.SafetyOutcome.ToString(),health=result?.Health.ToString(),applicability=result?.Applicability.ToString(),availability=invalidScope?"Unavailable":result?.Availability.ToString(),isQualified=qualified,ownedWorkStopped=result?.OwnedWorkStopped,data,code,message});
    }
    public void Dispose(){Run[] active;lock(gate){if(disposed)return;disposed=true;active=runs.Values.Where(r=>r.Lifecycle!="Terminal").ToArray();foreach(var run in active){run.CancelRequested=true;run.Lifecycle="CancelRequested";}}foreach(var run in active)run.Cancellation.Cancel();}
}
