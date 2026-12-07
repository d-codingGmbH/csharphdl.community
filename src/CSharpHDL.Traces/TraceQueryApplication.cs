using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CSharpHDL.Protocol;

namespace CSharpHDL.Traces;

public sealed class TraceQueryLimits
{
    public int MaxWork { get; init; } = 2_000_000;
    public int MaxMilliseconds { get; init; } = 5000;
    public int MaxPages { get; init; } = 256;
    internal void Validate()
    {
        if (MaxWork is < 1 or > 2_000_000 || MaxMilliseconds is < 1 or > 5000 || MaxPages is < 1 or > 256)
            throw new TraceContractException("QueryConfiguration", "Trusted query limits can only lower the finite profile.");
    }
}

/// <summary>Read-only finite selections from owned admitted archives. No simulator/factory/session dependency.</summary>
public sealed class TraceQueryApplication
{
    private readonly TraceArtifactStore store;
    private readonly TraceQueryLimits limits;
    public TraceQueryApplication(TraceArtifactStore store, TraceQueryLimits? limits = null)
    { this.store = store ?? throw new ArgumentNullException(nameof(store)); this.limits = limits ?? new(); this.limits.Validate(); }

    public TraceDocument Capabilities()
    {
        var data = JsonNode.Parse(TraceWire.Capabilities().Json)!.AsObject(); data.Remove("recordIntegrity");
        foreach (var op in data["operations"]!.AsArray()) if (op!["name"]!.GetValue<string>() == "query") op["supported"] = true;
        data["description"] = "Configured read-only owned native window queries; exact source attestation occurs only during explicit operations.";
        return TraceWire.Parse(CanonicalJson.Seal(CanonicalJson.Parse(data.ToJsonString())));
    }

    public TraceDocument Query(string json, CancellationToken cancellationToken = default)
    {
        string requestId = new('0',64), modeName = "CurrentCatalogVerified", fromText = "0", toText = "0";
        TraceOwnedSnapshot? snapshot = null;
        var clock = Stopwatch.StartNew(); long work = 0;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(limits.MaxMilliseconds);
        void Charge(long amount = 1)
        {
            if (cancellationToken.IsCancellationRequested) throw Error("Canceled", "Query canceled.", TraceOperationResult.Canceled);
            if (budget.IsCancellationRequested || clock.ElapsedMilliseconds >= limits.MaxMilliseconds || amount > limits.MaxWork - work)
                throw Error("QueryBudget", "Query exhausted its finite work/time envelope.", TraceOperationResult.ResourceLimit);
            work += amount;
        }
        TraceDocument Response(TraceOperationResult result,string? diagnostic,JsonElement[] records,JsonElement[] signals,string[] noPrior,bool complete,bool pageComplete,bool more,string? cursor,string truncation)
            => TraceWire.Create(new { schema="chdl.trace.response.v1",operation="query",requestIdentity=requestId,receiptId=snapshot?.Receipt.Identity,sourceMode=modeName,
                identity=snapshot?.Origin.Identity,operationResult=result.ToString(),diagnostic,originalOutcome=snapshot?.OriginalOutcome,originalGoalSatisfied=snapshot?.OriginalGoalSatisfied,
                artifactGoalSatisfied=snapshot?.ArtifactGoalSatisfied,capture=snapshot?.Archive.Data.GetProperty("capture"),
                coverage=new {requestedFromTime=fromText,requestedToTime=toText,returnedFromTime=records.Length==0?null:records[0].GetProperty("position").GetProperty("time").GetString(),
                    returnedToTime=records.Length==0?null:records[^1].GetProperty("position").GetProperty("time").GetString(),selectionComplete=complete,pageComplete,hasMore=more,nextCursor=cursor,truncation},
                signals,noPriorSignalIds=noPrior,records,contextReference=(object?)null,exportReference=(object?)null });
        TraceDocument Failure(TraceContractException error)
        {
            if (budget.IsCancellationRequested && !cancellationToken.IsCancellationRequested) error=Error("QueryBudget","Query exhausted its finite work/time envelope.",TraceOperationResult.ResourceLimit);
            string diagnostic=error.Code+": "+error.Message; if(diagnostic.Length>512)diagnostic=diagnostic[..512];
            // Invalid/unadmitted requests do not manufacture run truth. Errors have their own bounded envelope.
            var result=Response(error.Outcome,diagnostic,[],[],[],false,false,false,null,error.Outcome==TraceOperationResult.Canceled?"Canceled":"None");
            if(Encoding.UTF8.GetByteCount(result.Json)>32768){snapshot=null;result=Response(error.Outcome,diagnostic,[],[],[],false,false,false,null,error.Outcome==TraceOperationResult.Canceled?"Canceled":"None");}
            return result;
        }
        try
        {
            if (json is null || json.Length>65536) throw Error("RequestLimit","Query input exceeds the bounded request envelope.",TraceOperationResult.ResourceLimit);
            Charge();
            var raw=CanonicalJson.Parse(json,65536);
            if(raw.ValueKind==JsonValueKind.Object && raw.TryGetProperty("query",out var proposed) && proposed.ValueKind==JsonValueKind.Object && proposed.TryGetProperty("phases",out var proposedPhases) && proposedPhases.ValueKind==JsonValueKind.Array)
                foreach(var p in proposedPhases.EnumerateArray()) if(p.ValueKind==JsonValueKind.String && p.GetString() is not ("Before" or "Stimulus" or "IntakeSettle" or "PreCommit" or "Evaluate" or "Commit" or "Propagate" or "Settled" or "StartupSettled")) throw Error("UnsupportedPhase","Requested native phase is outside the supported profile.",TraceOperationResult.Unsupported);
            var request=TraceWire.Parse(raw);requestId=request.Identity;
            var data=request.Data;
            if(request.Schema!="chdl.trace.request.v1" || data.GetProperty("operation").GetString()!="query") throw Error("Operation","Explicit closed trace query request required.",TraceOperationResult.Unsupported);
            modeName=data.GetProperty("sourceMode").GetString()!;var mode=Enum.Parse<TraceInspectionMode>(modeName);
            var query=data.GetProperty("query");fromText=query.GetProperty("fromTime").GetString()!;toText=query.GetProperty("toTime").GetString()!;
            UInt128 from=TraceTime.Parse(fromText).Femtoseconds,to=TraceTime.Parse(toText).Femtoseconds;
            snapshot=store.Open(data.GetProperty("receiptId").GetString()!,mode,budget.Token);Charge();
            var archive=snapshot.Archive.Data;var capture=archive.GetProperty("capture");var policy=snapshot.Manifest.Data.GetProperty("capturePolicy");
            string state=capture.GetProperty("state").GetString()!;
            if(state=="NotCaptured")throw Error("NotCaptured","This original run did not capture native history.",TraceOperationResult.NotCaptured);
            if(state=="Complete" && capture.GetProperty("nativeFromTime").ValueKind==JsonValueKind.String && (to<TraceTime.Parse(capture.GetProperty("nativeFromTime").GetString()!).Femtoseconds || from>TraceTime.Parse(capture.GetProperty("nativeToTime").GetString()!).Femtoseconds))
                throw Error("WindowNotCaptured","Requested interval lies wholly outside the actual native capture coverage.",TraceOperationResult.NotCaptured);
            var ids=query.GetProperty("signalIds").EnumerateArray().Select(x=>x.GetString()!).ToHashSet(StringComparer.Ordinal);
            var instanceIds=query.GetProperty("instanceIds").EnumerateArray().Select(x=>x.GetString()!).ToHashSet(StringComparer.Ordinal);
            var map=snapshot.Map.Data.GetProperty("signals").EnumerateArray().ToDictionary(s=>s.GetProperty("storageId").GetString()!,StringComparer.Ordinal);
            if(ids.Any(id=>!map.ContainsKey(id)))throw Error("SignalNotFound","Selected storage does not exist in the admitted native map.",TraceOperationResult.NotFound);
            var instances=snapshot.Map.Data.GetProperty("instances").EnumerateArray().Select(x=>x.GetProperty("instanceId").GetString()!).ToHashSet(StringComparer.Ordinal);
            if(instanceIds.Any(id=>!instances.Contains(id)))throw Error("InstanceNotFound","Selected instance does not exist in the admitted map.",TraceOperationResult.NotFound);
            var signals=ids.Select(id=>map[id]).Where(s=>instanceIds.Count==0||instanceIds.Contains(s.GetProperty("instanceId").GetString()!)).OrderBy(s=>s.GetProperty("storageId").GetString(),StringComparer.Ordinal).ToArray();
            if(signals.Length==0)throw Error("SelectionNotFound","Signal and instance selectors have no compatible native storage.",TraceOperationResult.NotFound);
            ids=signals.Select(s=>s.GetProperty("storageId").GetString()!).ToHashSet(StringComparer.Ordinal);
            var captured=capture.GetProperty("signalIds").EnumerateArray().Select(x=>x.GetString()!).ToHashSet(StringComparer.Ordinal);
            var phases=query.GetProperty("phases").EnumerateArray().Select(x=>x.GetString()!).ToHashSet(StringComparer.Ordinal);
            var recordedPhases=policy.GetProperty("phases").EnumerateArray().Select(x=>x.GetString()!).ToHashSet(StringComparer.Ordinal);
            if(ids.Any(id=>!captured.Contains(id)) || recordedPhases.Count>0 && (phases.Count==0 || phases.Any(p=>!recordedPhases.Contains(p))))
                throw Error("SelectionNotCaptured","The requested signals/phases were outside the original capture policy.",TraceOperationResult.NotCaptured);
            var normalized=JsonNode.Parse(query.GetRawText())!.AsObject();normalized.Remove("cursor");
            string binding=CanonicalJson.Hash(CanonicalJson.Parse(JsonSerializer.Serialize(new {profile=TraceWire.Profile,receipt=snapshot.Receipt.Identity,archive=snapshot.Archive.Identity,identity=snapshot.Origin.Identity,sourceMode=modeName,query=normalized,limits.MaxWork,limits.MaxMilliseconds,limits.MaxPages})));
            int offset=0,page=0;
            JsonElement Descriptor(int next,int number)=>CanonicalJson.Parse(JsonSerializer.Serialize(new {schema="chdl.trace.cursor.v1",binding,offset=next,page=number}));
            string Cursor(int next,int number)
            {
                var descriptor=Descriptor(next,number);string mac=store.CursorAuthentication(descriptor,budget.Token);
                return Convert.ToBase64String(Encoding.UTF8.GetBytes(CanonicalJson.Canonical(CanonicalJson.Parse(JsonSerializer.Serialize(new {descriptor,mac})))));
            }
            if(query.GetProperty("cursor").ValueKind==JsonValueKind.String)
            {
                string token=query.GetProperty("cursor").GetString()!;
                JsonElement cursor;
                try{cursor=CanonicalJson.Parse(Convert.FromBase64String(token),4096);}catch(Exception e)when(e is FormatException or ProtocolContractException){throw Error("Cursor","Malformed bounded continuation cursor.");}
                if(cursor.EnumerateObject().Count()!=2 || !cursor.TryGetProperty("descriptor",out var descriptor) || !cursor.TryGetProperty("mac",out var mac))throw Error("Cursor","Closed continuation token required.");
                if(descriptor.ValueKind!=JsonValueKind.Object||descriptor.EnumerateObject().Count()!=4||!descriptor.TryGetProperty("schema",out var version)||version.GetString()!="chdl.trace.cursor.v1")throw Error("CursorVersion","Unsupported cursor profile.",TraceOperationResult.Unsupported);
                if(descriptor.GetProperty("binding").GetString()!=binding)throw Error("CursorContext","Cursor is stale for this immutable resource/selection/profile.",TraceOperationResult.Stale);
                offset=descriptor.GetProperty("offset").GetInt32();page=descriptor.GetProperty("page").GetInt32();
                if(offset<1||offset>32768||page<1||page>=limits.MaxPages||mac.ValueKind!=JsonValueKind.String||!TraceWire.IsHash(mac.GetString()!))throw Error("Cursor","Cursor position/page is outside its finite profile.");
                string actual=store.CursorAuthentication(descriptor,budget.Token);
                if(!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(actual),Convert.FromHexString(mac.GetString()!)))throw Error("CursorAuthentication","Cursor continuation was changed or belongs to a different owned resource.",TraceOperationResult.ForeignContext);
            }
            bool Bounds(JsonElement frame,string lo,string hi,string field)
            {
                if(query.GetProperty(lo).ValueKind==JsonValueKind.Null)return true;
                int value=frame.GetProperty(field).GetInt32();return value>=query.GetProperty(lo).GetInt32()&&value<=query.GetProperty(hi).GetInt32();
            }
            var records=new List<JsonElement>();var prior=new Dictionary<string,JsonElement>(StringComparer.Ordinal);bool carry=query.GetProperty("carryIn").GetBoolean();
            foreach(var frame in archive.GetProperty("frames").EnumerateArray())
            {
                Charge();UInt128 time=TraceTime.Parse(frame.GetProperty("time").GetString()!).Femtoseconds;
                if(time>to)break;
                if(phases.Count>0&&!phases.Contains(frame.GetProperty("phase").GetString()!) || !Bounds(frame,"deltaFrom","deltaTo","delta") || !Bounds(frame,"frameOrdinalFrom","frameOrdinalTo","frameOrdinal"))continue;
                bool completeFrame=frame.GetProperty("isComplete").GetBoolean();if(!completeFrame&&!query.GetProperty("includeIncomplete").GetBoolean())continue;
                foreach(var sample in frame.GetProperty("samples").EnumerateArray())
                {
                    Charge();string id=sample.GetProperty("storageId").GetString()!;if(!ids.Contains(id))continue;
                    Charge(sample.GetProperty("value").GetProperty("width").GetInt32());
                    JsonElement Record(string role)=>CanonicalJson.Parse(JsonSerializer.Serialize(new {position=new {frameOrdinal=frame.GetProperty("frameOrdinal"),sampleOrdinal=sample.GetProperty("sampleOrdinal"),time=frame.GetProperty("time"),delta=frame.GetProperty("delta"),phase=frame.GetProperty("phase"),isComplete=completeFrame},storageId=id,value=sample.GetProperty("value"),role}));
                    if(time<from){if(carry&&completeFrame)prior[id]=Record("CarriedIn");}
                    else records.Add(Record("InWindow"));
                }
            }
            if(carry)records.InsertRange(0,prior.Values.OrderBy(r=>r.GetProperty("position").GetProperty("frameOrdinal").GetInt32()).ThenBy(r=>r.GetProperty("position").GetProperty("sampleOrdinal").GetInt32()));
            Charge(records.Count);
            var noPrior=carry?ids.Where(id=>!prior.ContainsKey(id)).Order(StringComparer.Ordinal).ToArray():Array.Empty<string>();
            if(offset>records.Count)throw Error("CursorPosition","Cursor lies beyond the exact selected sequence.",TraceOperationResult.Stale);
            bool selectionComplete=state=="Complete"&&capture.GetProperty("nativeFromTime").ValueKind==JsonValueKind.String&&from>=TraceTime.Parse(capture.GetProperty("nativeFromTime").GetString()!).Femtoseconds&&to<=TraceTime.Parse(capture.GetProperty("nativeToTime").GetString()!).Femtoseconds;
            int count=Math.Min(query.GetProperty("maxRecords").GetInt32(),records.Count-offset),maxBytes=query.GetProperty("maxBytes").GetInt32();
            TraceDocument Build(int take)
            {
                bool more=offset+take<records.Count;if(more&&page+1>=limits.MaxPages)throw Error("PageBudget","Selection cannot complete inside the finite page budget.",TraceOperationResult.ResourceLimit);
                string? next=more?Cursor(offset+take,page+1):null;
                return Response(selectionComplete?TraceOperationResult.Succeeded:TraceOperationResult.Incomplete,selectionComplete?null:"CaptureGap: native history does not completely cover the requested interval.",records.Skip(offset).Take(take).ToArray(),signals,noPrior,selectionComplete,!more,more,next,more?(take<count?"ByteLimit":"PageLimit"):selectionComplete?"None":"CaptureGap");
            }
            TraceDocument result=Build(count);
            if(Encoding.UTF8.GetByteCount(result.Json)>maxBytes)
            {
                int low=0,high=count;
                while(low<high){int mid=(low+high+1)/2;var probe=Build(mid);int bytes=Encoding.UTF8.GetByteCount(probe.Json);Charge(bytes);if(bytes<=maxBytes)low=mid;else high=mid-1;}
                if(low==0)throw Error("ResponseBudget","The complete envelope and first selected record cannot fit; no empty continuation is issued.",TraceOperationResult.ResourceLimit);
                result=Build(low);
            }
            Charge(Encoding.UTF8.GetByteCount(result.Json));
            var rechecked=store.Open(snapshot.Receipt.Identity,mode,budget.Token);
            if(rechecked.Archive.Identity!=snapshot.Archive.Identity)throw Error("ArtifactChanged","Owned archive changed during query.",TraceOperationResult.Stale);
            Charge();return result;
        }
        catch(TraceContractException error){return Failure(error);}
        catch(OperationCanceledException){return Failure(Error("Canceled","Query canceled.",TraceOperationResult.Canceled));}
        catch(ProtocolContractException error){return Failure(Error(error.Code,"Bounded query data validation failed.",error.Code=="PayloadLimit"?TraceOperationResult.ResourceLimit:TraceOperationResult.InvalidRequest));}
        catch(Exception error)when(error is JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException or FormatException or OverflowException)
        {return Failure(Error("QueryData","Malformed bounded query/cursor data."));}
    }
    private static TraceContractException Error(string code,string message,TraceOperationResult outcome=TraceOperationResult.InvalidRequest)=>new(code,message,outcome);
}
