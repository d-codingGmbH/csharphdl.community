using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CSharpHDL.Protocol;

namespace CSharpHDL.Traces;

/// <summary>Bounded application result. Context and optional window are individually closed versioned documents.</summary>
public sealed record TraceAssertionContextReply(TraceOperationResult Outcome,TraceDocument? Context,TraceDocument? Window,string? Code,string? Diagnostic);

/// <summary>Resolve an original owned assertion fact; optional exact trace join never rewrites that original evaluation.</summary>
public sealed class TraceAssertionContextApplication
{
    private readonly TraceArtifactStore store;
    private readonly ITraceAssertionAuthority authority;
    public TraceAssertionContextApplication(TraceArtifactStore store,ITraceAssertionAuthority authority)
    {this.store=store??throw new ArgumentNullException(nameof(store));this.authority=authority??throw new ArgumentNullException(nameof(authority));}

    public TraceDocument Capabilities()
    {
        var data=JsonNode.Parse(TraceWire.Capabilities().Json)!.AsObject();data.Remove("recordIntegrity");
        foreach(var operation in data["operations"]!.AsArray())if(operation!["name"]!.GetValue<string>()=="context")operation["supported"]=true;
        data["description"]="Configured passive original assertion context; actual origin/source/trace admission occurs only during explicit resolution.";
        return TraceWire.Parse(CanonicalJson.Seal(CanonicalJson.Parse(data.ToJsonString())));
    }

    public TraceAssertionContextReply Resolve(string json,CancellationToken cancellationToken=default)
    {
        using var budget=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);budget.CancelAfter(5000);var clock=Stopwatch.StartNew();long work=0;
        void Charge(long amount=1)
        {
            if(cancellationToken.IsCancellationRequested)throw Error("Canceled","Assertion context lookup canceled.",TraceOperationResult.Canceled);
            if(budget.IsCancellationRequested||clock.ElapsedMilliseconds>=5000||amount>2000000-work)throw Error("ContextBudget","Assertion context lookup exhausted its finite work/time envelope.",TraceOperationResult.ResourceLimit);
            work+=amount;
        }
        try
        {
            if(json is null||json.Length>65536)throw Error("RequestLimit","Context request exceeds its finite input envelope.",TraceOperationResult.ResourceLimit);
            var request=TraceWire.Parse(json,cancellationToken:budget.Token);
            if(request.Schema!="chdl.trace.request.v1"||request.Data.GetProperty("operation").GetString()!="context")throw Error("Operation","Explicit context request required.",TraceOperationResult.Unsupported);
            Charge();var data=request.Data;var mode=Enum.Parse<TraceInspectionMode>(data.GetProperty("sourceMode").GetString()!);string assertionId=data.GetProperty("assertionId").GetString()!;
            TraceOwnedSnapshot? snapshot=null;TraceRunKey key;
            if(data.TryGetProperty("receiptId",out var receipt))
            {snapshot=store.Open(receipt.GetString()!,mode,budget.Token);key=snapshot.Origin.Key;}
            else
            {
                var origin=data.GetProperty("origin");key=new(Guid.Parse(origin.GetProperty("runId").GetString()!),Guid.Parse(origin.GetProperty("attemptId").GetString()!),origin.GetProperty("requestIdentity").GetString()!);
            }
            var original=authority.Read(key,assertionId,mode,data.GetProperty("maxExcerptUtf16").GetInt32(),budget.Token);Charge();
            if(original.Key!=key || snapshot is not null&&(original.OwnerId!=snapshot.Origin.OwnerId||original.PublicationIdentity!=snapshot.Origin.PublicationIdentity||CanonicalJson.Canonical(original.OriginalResult)!=CanonicalJson.Canonical(snapshot.Origin.OriginalResult)||CanonicalJson.Canonical(original.OriginalInputs)!=CanonicalJson.Canonical(snapshot.Origin.OriginalInputs)))
                throw Error("AssertionOrigin","Original assertion and admitted trace belong to different immutable origins.",TraceOperationResult.ForeignContext);
            if(snapshot is not null)
            {
                var signals=snapshot.Map.Data.GetProperty("signals").EnumerateArray().Where(s=>s.GetProperty("storageId").GetString()==original.Signal.GetProperty("storageId").GetString()).ToArray();
                if(signals.Length!=1||CanonicalJson.Canonical(signals[0])!=CanonicalJson.Canonical(original.Signal))throw Error("AssertionMap","Original required storage/instance/source differs from admitted trace map.",TraceOperationResult.ForeignContext);
            }
            var fact=original.Assertion;string status=fact.GetProperty("status").GetString()!,evaluation=status switch{"Passed"=>"Passed","Failed"=>"Failed",_=>"Unevaluated"};
            var rawActual=fact.GetProperty("actual");JsonElement? observed=rawActual.ValueKind==JsonValueKind.Object?CanonicalJson.Parse(JsonSerializer.Serialize(new {time=rawActual.GetProperty("time"),delta=rawActual.GetProperty("delta"),phase=rawActual.GetProperty("phase"),storageId=rawActual.GetProperty("storageId"),instancePath=rawActual.GetProperty("instance"),isComplete=rawActual.GetProperty("isComplete")})):null;
            JsonElement? actualValue=rawActual.ValueKind==JsonValueKind.Object?rawActual.GetProperty("value"):null;
            string join=evaluation=="Unevaluated"?(fact.GetProperty("reason").GetString()=="AmbiguousObservation"?"Ambiguous":status=="Missing"?"NoMatchingObservation":"Incomplete"):snapshot is null?"NotCaptured":snapshot.Archive.Data.GetProperty("capture").GetProperty("state").GetString()=="NotCaptured"?"NotCaptured":"NoMatchingObservation";
            JsonElement? exact=null;
            if(snapshot is not null&&evaluation!="Unevaluated"&&join!="NotCaptured")
            {
                var matches=new List<JsonElement>();var selector=original.Selector;
                foreach(var frame in snapshot.Archive.Data.GetProperty("frames").EnumerateArray())
                {
                    Charge();if(frame.GetProperty("time").GetString()!=selector.GetProperty("time").GetString()||frame.GetProperty("delta").GetInt32()!=selector.GetProperty("delta").GetInt32()||frame.GetProperty("phase").GetString()!=selector.GetProperty("phase").GetString())continue;
                    foreach(var sample in frame.GetProperty("samples").EnumerateArray())
                    {
                        Charge();if(sample.GetProperty("storageId").GetString()!=selector.GetProperty("storageId").GetString())continue;
                        matches.Add(CanonicalJson.Parse(JsonSerializer.Serialize(new {position=new {frameOrdinal=frame.GetProperty("frameOrdinal"),sampleOrdinal=sample.GetProperty("sampleOrdinal"),time=frame.GetProperty("time"),delta=frame.GetProperty("delta"),phase=frame.GetProperty("phase"),isComplete=frame.GetProperty("isComplete")},storageId=sample.GetProperty("storageId"),value=sample.GetProperty("value"),role="InWindow"})));
                    }
                }
                if(matches.Count>1)join="Ambiguous";
                else if(matches.Count==1)
                {
                    var candidate=matches[0];
                    if(!candidate.GetProperty("position").GetProperty("isComplete").GetBoolean())join="Incomplete";
                    else if(actualValue is null||CanonicalJson.Canonical(candidate.GetProperty("value"))!=CanonicalJson.Canonical(actualValue.Value))throw Error("AssertionSample","Exact original fact and native trace value differ.",TraceOperationResult.IntegrityMismatch);
                    else{join="Joined";exact=candidate;}
                }
                else if(snapshot.Archive.Data.GetProperty("capture").GetProperty("state").GetString()!="Complete")join="Incomplete";
            }
            if(snapshot is null&&original.OriginalResult.GetProperty("admission").GetProperty("nativeSessionDisposed").ValueKind!=JsonValueKind.True)join="Unavailable";
            JsonElement? windowQuery=null;TraceDocument? window=null;
            if(snapshot is not null)
            {
                UInt128 time=TraceTime.Parse(original.Selector.GetProperty("time").GetString()!).Femtoseconds,before=TraceTime.Parse(data.GetProperty("windowBeforeFs").GetString()!).Femtoseconds,after=TraceTime.Parse(data.GetProperty("windowAfterFs").GetString()!).Femtoseconds;
                string from=(before>time?UInt128.Zero:time-before).ToString(System.Globalization.CultureInfo.InvariantCulture),to=(after>UInt128.MaxValue-time?UInt128.MaxValue:time+after).ToString(System.Globalization.CultureInfo.InvariantCulture);
                windowQuery=CanonicalJson.Parse(JsonSerializer.Serialize(new {fromTime=from,toTime=to,signalIds=new[]{original.Signal.GetProperty("storageId").GetString()!},instanceIds=new[]{original.Signal.GetProperty("instanceId").GetString()!},phases=Array.Empty<string>(),includeIncomplete=true,deltaFrom=(int?)null,deltaTo=(int?)null,frameOrdinalFrom=(int?)null,frameOrdinalTo=(int?)null,carryIn=true,maxRecords=128,maxBytes=65536,cursor=(string?)null}));
                var windowRequest=TraceWire.Create(new {schema="chdl.trace.request.v1",operation="query",resourceId="repository",receiptId=snapshot.Receipt.Identity,sourceMode=mode.ToString(),query=windowQuery},seal:false);
                window=new TraceQueryApplication(store).Query(windowRequest.Json,budget.Token);
            }
            var result=original.OriginalResult;var context=result.GetProperty("context");var cause=result.GetProperty("originalCause");
            JsonElement? summary=null;
            if(cause.ValueKind==JsonValueKind.Object)
            {
                string message=cause.GetProperty("message").GetString()!;if(message.Length>512)message=message[..512];
                summary=CanonicalJson.Parse(JsonSerializer.Serialize(new {code=cause.GetProperty("code"),message,nativeFailure=cause.GetProperty("nativeFailure"),causeHash=CanonicalJson.Hash(cause)}));
            }
            object Reference(string kind,JsonElement value){byte[] bytes=Encoding.UTF8.GetBytes(CanonicalJson.Canonical(value));string hash=CanonicalJson.Hash(value);return new {kind,id=hash,sha256=hash,byteLength=bytes.Length};}
            var document=TraceWire.Create(new {schema="chdl.trace.context.v1",identity=snapshot?.Origin.Identity,receiptId=snapshot?.Receipt.Identity,assertionId,evaluationState=evaluation,expected=fact.GetProperty("expected"),actual=exact,missingReason=join=="Joined"?null:join,
                sourceMode=mode.ToString(),source=original.Signal.GetProperty("source"),excerpt=original.Excerpt,excerptStartUtf16=original.ExcerptStartUtf16,window=windowQuery,
                origin=new {ownerId=original.OwnerId.ToString("D"),runId=key.RunId.ToString("D"),attemptId=key.AttemptId.ToString("D"),requestIdentity=key.RequestIdentity,publicationIdentity=original.PublicationIdentity},
                checkIdentity=new {inputIdentity=result.GetProperty("inputIdentity"),checkPlanIdentity=result.GetProperty("checkPlanIdentity"),checkSpecHash=context.GetProperty("checkSpecHash"),goalHash=context.GetProperty("goalHash"),modelId=context.GetProperty("modelId"),contentHash=context.GetProperty("contentHash"),sourceCatalogHash=context.GetProperty("sourceCatalogHash"),runnerImplementationHash=context.GetProperty("implementationHash")},
                selector=original.Selector,sourceResolution=original.SourceResolution,originalOutcome=result.GetProperty("outcome"),originalGoalSatisfied=result.GetProperty("outcome").GetString()=="Passed",originalCause=summary,
                originalAssertion=new {factOrigin=original.FactOrigin,kind=fact.GetProperty("kind"),status,expected=fact.GetProperty("expected"),actualValue,observedSelector=observed,reason=fact.GetProperty("reason"),factHash=CanonicalJson.Hash(fact)},joinState=join,
                references=new {originalResult=Reference("originalRunResult",result),originalInputs=Reference("originalInputs",original.OriginalInputs),sourceInstanceMap=snapshot?.Manifest.Data.GetProperty("sourceInstanceMap"),nativeArchive=snapshot?.Manifest.Data.GetProperty("nativeArchive")},
                assumptions=original.Assumptions,completion=original.Completion});Charge(Encoding.UTF8.GetByteCount(document.Json));
            // Neither a historical snapshot nor an earlier source read authorizes later current navigation.
            var current=authority.Read(key,assertionId,mode,data.GetProperty("maxExcerptUtf16").GetInt32(),budget.Token);Charge();
            if(current.PublicationIdentity!=original.PublicationIdentity||CanonicalJson.Canonical(current.Signal)!=CanonicalJson.Canonical(original.Signal)||current.Excerpt!=original.Excerpt||current.ExcerptStartUtf16!=original.ExcerptStartUtf16)throw Error("AssertionChanged","Original/source authority changed during context lookup.",TraceOperationResult.Stale);
            if(snapshot is not null){var checkedTrace=store.Open(snapshot.Receipt.Identity,mode,budget.Token);if(checkedTrace.Archive.Identity!=snapshot.Archive.Identity)throw Error("TraceChanged","Trace authority changed during assertion lookup.",TraceOperationResult.Stale);}
            Charge();var outcome=join switch {"Joined"=>TraceOperationResult.Succeeded,"NotCaptured"=>TraceOperationResult.NotCaptured,"Unavailable"=>TraceOperationResult.Unavailable,_=>TraceOperationResult.Incomplete};
            if(window is not null&&window.Data.GetProperty("operationResult").GetString()!="Succeeded"&&outcome==TraceOperationResult.Succeeded)outcome=Enum.Parse<TraceOperationResult>(window.Data.GetProperty("operationResult").GetString()!);
            return new(outcome,document,window,null,null);
        }
        catch(TraceContractException e){return Failed(e.Outcome,e.Code,e.Message);}
        catch(OperationCanceledException){return Failed(TraceOperationResult.Canceled,"Canceled","Assertion context lookup canceled.");}
        catch(ProtocolContractException e){return Failed(e.Code=="PayloadLimit"?TraceOperationResult.ResourceLimit:TraceOperationResult.InvalidRequest,e.Code,"Bounded context document validation failed.");}
        catch(Exception e)when(e is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or ArgumentException or OverflowException){return Failed(TraceOperationResult.InvalidRequest,"ContextData","Malformed bounded assertion context data.");}
        TraceAssertionContextReply Failed(TraceOperationResult outcome,string code,string message)
        {
            if(budget.IsCancellationRequested&&!cancellationToken.IsCancellationRequested){outcome=TraceOperationResult.ResourceLimit;code="ContextBudget";message="Assertion context lookup exhausted its finite work/time envelope.";}
            if(message.Length>512)message=message[..512];return new(outcome,null,null,code,message);
        }
    }
    private static TraceContractException Error(string code,string message,TraceOperationResult outcome=TraceOperationResult.InvalidRequest)=>new(code,message,outcome);
}
