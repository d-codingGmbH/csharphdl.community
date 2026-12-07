using System.Diagnostics;
using System.Text;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Protocol;
using CSharpHDL.Runtime;
using CSharpHDL.Traces;

namespace CSharpHDL.Runner.Native;

public sealed partial class NativeLocalRunner
{
    private NativeReply Run(JsonElement request,ConsumerBudget budget)
    {
        var plan=Current(Text(request,"contextIdentity"),budget);CheckCapacity();
        var storage=plan.Model.Model.Storage.ToDictionary(s=>s.Id,StringComparer.Ordinal);var seeds=new Dictionary<string,RuntimeValue>(StringComparer.Ordinal);
        foreach(var seed in request.GetProperty("inputSeeds").EnumerateArray())
        {
            budget.Check();string id=Text(seed,"storageId");if(!storage.TryGetValue(id,out var target))throw Error("InputNotFound","Seed target is absent.",TraceOperationResult.NotFound);
            if(!seeds.TryAdd(id,InputValue(seed.GetProperty("value"),target,plan,budget)))throw Error("DuplicateInput","Seed identities must be unique.");
        }
        var events=new List<RuntimeInputEvent>();
        foreach(var item in request.GetProperty("events").EnumerateArray())
        {
            budget.Check();string id=Text(item,"targetId");if(!storage.TryGetValue(id,out var target))throw Error("InputNotFound","Event target is absent.",TraceOperationResult.NotFound);
            events.Add(new(Text(item,"id"),RuntimeTime.Parse(Text(item,"time")),id,InputValue(item.GetProperty("value"),target,plan,budget)));
        }
        var policy=request.GetProperty("capture");var selected=Selection(policy,storage,budget);
        string run=Guid.NewGuid().ToString("D"),receipt=Guid.NewGuid().ToString("D"),inputIdentity=NativeWire.InputIdentity(request),policyIdentity=CanonicalJson.Hash(policy);
        var capture=new CapturePrefix(plan,policy,selected,ownerId,run,inputIdentity,policyIdentity,budget);RuntimeSessionResult native;RuntimeException? error=null;
        object backend;
        using(var session=executionSelection.OpenSession(plan.Model,events,seeds,budget.Token))
        {
            try{session.Start(budget.Token);while(session.PendingEventCount>0){budget.Check();session.Advance(budget.Token);}budget.Check();session.Complete();}
            catch(RuntimeException failure){error=failure;}
            native=session.ReadResult();foreach(var observation in native.Observations)capture.Consume(observation);
            backend=session.ExecutionEvidence;
        }
        if(error?.Failure==RuntimeFailure.Canceled)throw new OperationCanceledException(budget.Token);
        return Publish(plan,"run",run,receipt,inputIdentity,policyIdentity,capture.Finish(native.IsSuccessful),native.IsSuccessful,native.State,error,null,request,backend,budget);
    }
    private NativeReply FixedClock(JsonElement request,ConsumerBudget budget)
    {
        var plan=Current(Text(request,"contextIdentity"),budget);CheckCapacity();
        var storage=plan.Model.Model.Storage.ToDictionary(s=>s.Id,StringComparer.Ordinal);var policy=request.GetProperty("capture");var selected=Selection(policy,storage,budget);
        int rising=request.GetProperty("clock").GetProperty("risingEdges").GetInt32();
        string run=Guid.NewGuid().ToString("D"),receipt=Guid.NewGuid().ToString("D"),policyIdentity=CanonicalJson.Hash(policy);
        string inputIdentity=CanonicalJson.Hash(JsonSerializer.SerializeToElement(new{operation="fixedClock",clock=request.GetProperty("clock")}));
        var capture=new CapturePrefix(plan,policy,selected,ownerId,run,inputIdentity,policyIdentity,budget);RuntimeException? error=null;FixedClockStreamResult native;
        object backend;
        using(var stream=executionSelection.OpenFixedClockStream(plan.Model,new FixedClockStreamOptions(rising),budget.Token))
        {
            bool attemptedEpisode=false;
            try
            {
                attemptedEpisode=true;var startup=stream.Start(budget.Token);attemptedEpisode=false;
                foreach(var frame in startup)capture.Consume(frame);
                for(int i=0;i<2*rising;i++){budget.Check();attemptedEpisode=true;var episode=stream.Step(budget.Token);attemptedEpisode=false;foreach(var frame in episode)capture.Consume(frame);}
                budget.Check();stream.Complete();
            }
            catch(RuntimeException failure)
            {
                error=failure;
                // A failed Step replaces LatestEpisode with its actual incomplete
                // attempted episode; no prior history buffer is reconstructed.
                if(attemptedEpisode)foreach(var frame in stream.ReadResult().LatestEpisode)capture.Consume(frame);
            }
            native=stream.ReadResult();
            backend=stream.ExecutionEvidence;
        }
        if(error?.Failure==RuntimeFailure.Canceled)throw new OperationCanceledException(budget.Token);
        var execution=new{profile=FixedClockStreamOptions.ProfileId,requestedRisingEdges=rising,completedRisingEdges=native.RisingEdgesCompleted,completedHalfTransitions=native.HalfTransitionsCompleted,work=native.Work};
        return Publish(plan,"fixedClock",run,receipt,inputIdentity,policyIdentity,capture.Finish(native.IsSuccessful),native.IsSuccessful,native.State,error,execution,request,backend,budget);
    }
    private static string[] Selection(JsonElement policy,IReadOnlyDictionary<string,IrStorage> storage,ConsumerBudget budget)
    {
        var ids=policy.GetProperty("signalIds").EnumerateArray().Select(s=>s.GetString()!).ToArray();
        foreach(string id in ids){budget.Check();if(!storage.ContainsKey(id))throw Error("SignalNotFound","Capture signal is absent.",TraceOperationResult.NotFound);}return ids;
    }
    private NativeReply Publish(NativeRunPlan plan,string operation,string runId,string receiptId,string inputIdentity,string policyIdentity,NativeDocument archive,
        bool successful,RuntimeSessionState state,RuntimeException? error,object? execution,JsonElement request,object backend,ConsumerBudget budget)
    {
        string completion=successful?"Completed":state==RuntimeSessionState.Canceled?"Canceled":"Failed";
        var outcome=successful?TraceOperationResult.Succeeded:error?.Failure==RuntimeFailure.ResourceLimit?TraceOperationResult.ResourceLimit:TraceOperationResult.Incomplete;
        var result=NativeWire.Create(new{schema="chdl.runner.result.v4",operation,contextIdentity=plan.ContextIdentity,runId,ownerId,inputIdentity,capturePolicyIdentity=policyIdentity,
            operationResult=outcome.ToString(),nativeCompletion=completion,captureState=Text(archive.Data.GetProperty("capture"),"state"),execution,
            goalEvaluated=false,goalSatisfied=(bool?)null,mapIdentity=plan.Map.Identity,archiveIdentity=archive.Identity,receiptId,
            code=error?.Diagnostic.Code,message=error is null?null:"Native execution did not complete successfully."});
        var published=DateTimeOffset.UtcNow;var expires=published.AddHours(24);
        var receipt=NativeWire.Create(new{schema="chdl.trace.receipt.v4",contextIdentity=plan.ContextIdentity,receiptId,runId,ownerId,inputIdentity,capturePolicyIdentity=policyIdentity,
            mapIdentity=plan.Map.Identity,archiveIdentity=archive.Identity,resultIdentity=result.Identity,publishedUtc=published.ToString("O"),expiresUtc=expires.ToString("O")});
        var backendEvidence=new NativeBackendEvidence(JsonSerializer.SerializeToElement(new {
            schema="chdl.kernels.m21.m17-run-evidence.v1",requestIdentity=CanonicalJson.Hash(request),contextIdentity=plan.ContextIdentity,
            runId,receiptId,ownerId,inputIdentity,capturePolicyIdentity=policyIdentity,resultIdentity=result.Identity,
            mapIdentity=plan.Map.Identity,archiveIdentity=archive.Identity,receiptIdentity=receipt.Identity,execution=backend
        }));
        int evidenceBytes=Encoding.UTF8.GetByteCount(backendEvidence.Json);
        if(evidenceBytes>NativeConsumerLimits.ReceiptBytes)throw Error("BackendEvidenceLimit","Execution evidence exceeds its separate finite cap.",TraceOperationResult.ResourceLimit);
        long bytes=(long)Bytes(result)+Bytes(plan.Map)+Bytes(archive)+Bytes(receipt)+evidenceBytes;Recheck(plan,budget);
        lock(storeGate)
        {
            Prune();budget.Check();if(runs.Count>=NativeConsumerLimits.RetainedRuns||bytes>NativeConsumerLimits.StoreBytes-storeBytes)
                throw Error("StoreLimit","Complete owned artifacts exceed retained store limits.",TraceOperationResult.ResourceLimit);
            runs.Add(receiptId,new(result,plan.Map,archive,receipt,backendEvidence,bytes,expires,Stopwatch.GetTimestamp()));storeBytes+=bytes;
        }
        return new(result,plan.Map,archive,receipt,backendEvidence);
    }
    private static RuntimeValue InputValue(JsonElement data,IrStorage storage,NativeRunPlan plan,ConsumerBudget budget)
    {
        budget.Check(storage.Type.Width+1L);
        if(data.GetProperty("width").GetInt32()!=storage.Type.Width||data.GetProperty("signed").GetBoolean()!=storage.Type.Signed||Text(data,"domain")!=storage.Type.Domain.ToString())
            throw Error("InputType","Input data must preserve exact target type.");
        return new(storage.Type,Text(data,"bits"),plan.Model.Limits,budget.Token);
    }
    // Retains only a whole-frame prefix. Native counters/time continue after
    // clipping; fixed-clock episodes are consumed once, never accumulated.
    private sealed class CapturePrefix
    {
        private readonly NativeRunPlan plan;private readonly JsonElement policy;private readonly string[] ids;private readonly string owner,run,inputs,policyIdentity;private readonly ConsumerBudget budget;
        private readonly List<JsonElement> frames=new();private Dictionary<string,int>? positions;private long nativeFrames,nativeSamples,frameBytes;private int retainedSamples;
        private string? nativeFrom,nativeTo,retainedFrom,retainedTo,reason,cutoffTime;private bool allComplete=true;private int? cutoffOrdinal;
        internal CapturePrefix(NativeRunPlan plan,JsonElement policy,string[] ids,string owner,string run,string inputs,string policyIdentity,ConsumerBudget budget)
        {this.plan=plan;this.policy=policy;this.ids=ids;this.owner=owner;this.run=run;this.inputs=inputs;this.policyIdentity=policyIdentity;this.budget=budget;}
        internal void Consume(RuntimeObservation observation)
        {
            budget.Check();int ordinal=checked((int)nativeFrames++);nativeSamples=checked(nativeSamples+observation.Samples.Count);nativeFrom??=observation.Time.ToString();nativeTo=observation.Time.ToString();allComplete&=observation.IsComplete;
            if(reason is not null)return;
            void Clip(string why){reason=why;cutoffOrdinal=ordinal;cutoffTime=observation.Time.ToString();}
            if(frames.Count>=policy.GetProperty("maxFrames").GetInt32()){Clip("FrameLimit");return;}
            if(ids.Length>policy.GetProperty("maxSamples").GetInt32()-retainedSamples){Clip("SampleLimit");return;}
            if(positions is null){positions=new(StringComparer.Ordinal);for(int i=0;i<observation.Samples.Count;i++){budget.Check();positions.Add(observation.Samples[i].Storage.Id,i);}}
            var samples=new List<object>();
            foreach(string id in ids.Order(StringComparer.Ordinal))
            {
                budget.Check();if(!positions.TryGetValue(id,out int index)||index>=observation.Samples.Count||observation.Samples[index].Storage.Id!=id)
                    throw Error("NativeCapture","Native frame omitted or reordered a selected logical signal.",TraceOperationResult.Incomplete);
                var sample=observation.Samples[index];budget.Check(sample.Value.Type.Width+1L);
                samples.Add(new{sampleOrdinal=index,storageId=id,value=new{width=sample.Value.Type.Width,signed=sample.Value.Type.Signed,domain=sample.Value.Type.Domain.ToString(),bits=sample.Value.Bits}});
            }
            var frame=JsonSerializer.SerializeToElement(new{frameOrdinal=ordinal,time=observation.Time.ToString(),delta=observation.Delta,phase=observation.Phase.ToString(),isComplete=observation.IsComplete,samples});
            long size=Encoding.UTF8.GetByteCount(CanonicalJson.Canonical(frame));
            // Reserve a finite worst-case small envelope including future128-bit
            // times/counters before retaining another frame; final exact seal is checked.
            if(frameBytes+size+frames.Count+4096>policy.GetProperty("maxArchiveBytes").GetInt32()){Clip("ArchiveBytes");return;}
            frames.Add(frame);frameBytes+=size;retainedSamples+=samples.Count;retainedFrom??=observation.Time.ToString();retainedTo=observation.Time.ToString();
        }
        internal NativeDocument Finish(bool successful)
        {
            bool nativeComplete=successful&&allComplete,clipped=frames.Count<nativeFrames;
            string state=frames.Count==0?"NotCaptured":!nativeComplete?"Incomplete":clipped?"Truncated":"Complete";
            string? why=!nativeComplete?"NativeIncomplete":clipped?reason??"ArchiveBytes":null;
            var capture=new{state,nativeObservationComplete=nativeComplete,retainedBytesComplete=frames.Count>0&&!clipped,historyComplete=frames.Count>0&&nativeComplete&&!clipped,
                frameCount=frames.Count,sampleCount=retainedSamples,nativeFrameCount=nativeFrames,nativeSampleCount=nativeSamples,
                fromTime=retainedFrom,toTime=retainedTo,nativeFromTime=nativeFrom,nativeToTime=nativeTo,reason=why,
                cutoff=clipped?new{frameOrdinal=cutoffOrdinal??frames.Count,time=cutoffTime??nativeTo,reason=reason??"ArchiveBytes"}:null};
            var archive=NativeWire.Create(new{schema="chdl.trace.archive.v4",contextIdentity=plan.ContextIdentity,runId=run,ownerId=owner,inputIdentity=inputs,
                capturePolicy=policy,capturePolicyIdentity=policyIdentity,signalIds=ids,capture,frames});
            if(Bytes(archive)>policy.GetProperty("maxArchiveBytes").GetInt32())throw Error("ArchiveLimit","Capture envelope exceeds selected bytes.",TraceOperationResult.ResourceLimit);
            budget.Check(frameBytes);return archive;
        }
    }
}
