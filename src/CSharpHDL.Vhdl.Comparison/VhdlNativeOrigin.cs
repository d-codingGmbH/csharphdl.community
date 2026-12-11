using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CSharpHDL.Model;
using CSharpHDL.Comparison;
using CSharpHDL.Protocol;
using CSharpHDL.Runtime;
using CSharpHDL.Vhdl.Source;
using CSharpHDL.Vhdl.Tools;

namespace CSharpHDL.Vhdl.Comparison;

internal sealed record NativeCheck(string Id,string StorageId,string Time,string Phase,VhdlValue Expected,VhdlValue? Observed);

/// <summary>Actual immutable original. Only the explicit native lifecycle can mint it; JSON hashes cannot.</summary>
public sealed class VhdlNativeOrigin
{
    internal VhdlNativeOrigin(VerifiedVhdlModel model,VhdlDocument export,JsonElement definition,JsonElement inputs,RuntimeSessionResult? native,string outcome,IReadOnlyList<NativeCheck> checks,bool goal)
    {
        Model=model;ExportRequest=export;Definition=definition.Clone();CapturedInputs=inputs.Clone();Native=native;Outcome=outcome;GoalSatisfied=goal;Checks=Array.AsReadOnly(checks.ToArray());CreatedUtc=DateTimeOffset.UtcNow;ExpiresUtc=CreatedUtc.AddSeconds(export.Data.GetProperty("configuration").GetProperty("limits").GetProperty("maxStoreAgeSeconds").GetInt32());
        var owner=Guid.NewGuid();var run=Guid.NewGuid();var attempt=Guid.NewGuid();
        Authored=definition.TryGetProperty("schema",out var schema)&&schema.GetString()==AuthoredSimulatorPlan.Schema;
        var records=checks.Select(c=>new{checkId=c.Id,c.StorageId,c.Time,c.Phase,expected=Value(c.Expected),observed=c.Observed is null?null:Value(c.Observed)});
        Result=Data(new{schema="chdl.vhdl.native-result.v1",runId=run,attemptId=attempt,model=export.Data.GetProperty("model"),runtimeImplementationHash=NativeRuntimeHash(),runtimeVersion=Environment.Version.ToString(),nativeOutcome=outcome,nativeGoalSatisfied=goal,originalFailure=native?.Failure?.Failure.ToString(),originalFailureCode=native?.Failure?.Code,originalDiagnostic=FailureData(native?.Failure),nativeTrace=TraceIdentity(native),concreteInputsHash=CanonicalJson.Hash(inputs),caseDefinitionHash=CanonicalJson.Hash(definition),nativeFrameCount=native?.Observations.Count??0,records=Authored?null:records});
        if(Authored)
        {
            var result=JsonNode.Parse(Result.GetRawText())!.AsObject();
            result["schema"]="chdl.vhdl.native-result.v2";
            result.Remove("records");
            result["recordCount"]=checks.Count;
            result["recordsHash"]=CanonicalJson.Hash(JsonSerializer.SerializeToElement(records));
            Result=Data(result);
        }
        if(Encoding.UTF8.GetByteCount(Result.GetRawText())>1048576||Encoding.UTF8.GetByteCount(inputs.GetRawText())>1048576)throw Error("NativeEnvelope","Complete native original/input envelope exceeds its fixed bound.",VhdlStatus.ResourceLimit);
        Original=Data(new{resourceId=export.Data.GetProperty("resourceId").GetString(),ownerId=owner,runId=run,attemptId=attempt,result=Reference("nativeResult",Result),inputs=Reference("nativeInputs",inputs)});
        Context=Data(new{caseId=definition.GetProperty("id").GetString(),trustedPlanIdentity=CanonicalJson.Hash(definition),concreteInputsHash=CanonicalJson.Hash(inputs),checkSpecHash=CanonicalJson.Hash(definition.GetProperty("expected")),goalHash=CanonicalJson.Hash(definition.GetProperty("requiredCheckIds")),assumptionsHash=CanonicalJson.Hash(VhdlComparisonCases.Observation),observationProfile="m09-vhdl-observation-v1",observationProfileHash=CanonicalJson.Hash(Data(new{native=VhdlComparisonCases.Observation,foreign=VhdlEmitter.Environment})),toolProfileHash=VhdlToolProfile.Identity,seed=definition.GetProperty("seed").GetString(),requiredSamples=checks.Count,original=Original});
    }
    private static string NativeRuntimeHash(){string path=typeof(RuntimeLoader).Assembly.Location;if(new FileInfo(path).Length>8388608)throw Error("NativeImplementation","Native runtime implementation exceeds its bound.",VhdlStatus.ResourceLimit);return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();}
    private static object? FailureData(RuntimeDiagnostic? d)=>d is null?null:new{failure=d.Failure.ToString(),d.Code,d.Message,time=d.Time?.ToString(),d.Delta,d.Budget,d.Processes,d.ChangedSignals,d.Sources,d.Instance,d.ModelId,d.ElementId,phase=d.Phase?.ToString(),d.Findings};
    private static object Frame(RuntimeObservation f)=>new{time=f.Time.ToString(),f.Delta,phase=f.Phase.ToString(),f.IsComplete,f.ModelId,f.ContentHash,samples=f.Samples.Select(s=>new{storageId=s.Storage.Id,instance=s.Storage.Instance,type=new{width=s.Value.Type.Width,signed=s.Value.Type.Signed,domain=s.Value.Type.Domain.ToString()},bits=s.Value.Bits})};
    private static object? TraceIdentity(RuntimeSessionResult? native)
    {
        if(native is null)return null;using var hash=System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);long bytes=0;
        void Append(string text){byte[] data=Encoding.UTF8.GetBytes(text);if(data.Length>33554432-bytes)throw Error("NativeTrace","Complete original trace commitment exceeds its fixed 32 MiB streaming cap.",VhdlStatus.ResourceLimit);bytes+=data.Length;hash.AppendData(data);}
        Append("[");bool first=true;foreach(var f in native.Observations){if(!first)Append(",");first=false;Append(CanonicalJson.Canonical(Data(Frame(f))));}Append("]");return new{encoding="canonical-json-frame-array-v1",sha256=Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant(),byteLength=bytes,frameCount=native.Observations.Count};
    }
    public RuntimeSessionResult? NativeResult=>Native;
    internal bool Authored { get; }
    internal VerifiedVhdlModel Model{get;}public VhdlDocument ExportRequest{get;}internal JsonElement Definition{get;}internal IReadOnlyList<NativeCheck> Checks{get;}internal RuntimeSessionResult? Native{get;}
    public JsonElement CapturedInputs{get;}public JsonElement Result{get;}public JsonElement Original{get;}public JsonElement Context{get;}public string Outcome{get;}public bool GoalSatisfied{get;}public DateTimeOffset CreatedUtc{get;}public DateTimeOffset ExpiresUtc{get;}
    internal static JsonElement Data(object value)=>CanonicalJson.Parse(JsonSerializer.Serialize(value));
    internal static object Value(VhdlValue v)=>new{width=v.Width,signed=v.Signed,domain=v.Domain,bits=v.Bits};
    private static object Reference(string kind,JsonElement value){string text=CanonicalJson.Canonical(value),hash=CanonicalJson.Hash(value);return new{kind,id=hash,sha256=hash,byteLength=Encoding.UTF8.GetByteCount(text)};}
    internal static VhdlContractException Error(string code,string message,VhdlStatus status)=>new(code,message,status);
}

/// <summary>Compiled fixed plans only. Catalog reads never touch sources, execute native hardware or probe tools.</summary>
public static class VhdlComparisonCases
{
    internal static JsonElement Definitions{get;}=Resource("Cases.json");
    internal static JsonElement Models{get;}=Resource("Models.json");
    internal static JsonElement Observation{get;}=Resource("Observation.json");
    public static IReadOnlyList<string> Names{get;}=Array.AsReadOnly(Definitions.GetProperty("cases").EnumerateArray().Select(c=>c.GetProperty("id").GetString()!).ToArray());
    public static int RequiredSamples(string caseId)=>Definition(caseId).GetProperty("requiredSampleRecords").GetInt32();
    public static string ObservationIdentity=>CanonicalJson.Hash(CanonicalJson.Parse(JsonSerializer.Serialize(new{native=Observation,foreign=VhdlEmitter.Environment})));
    internal static JsonElement Resource(string name)
    {using var stream=typeof(VhdlComparisonCases).Assembly.GetManifestResourceStream(name)??throw new InvalidOperationException("Compiled comparison metadata unavailable.");if(stream.Length>2097152)throw new InvalidOperationException("Compiled comparison metadata budget.");using var data=new MemoryStream();stream.CopyTo(data);return CanonicalJson.Parse(data.ToArray(),2097152);}
    internal static string Selector(IrStorage s)=>(s.Instance=="top"?"":s.Instance[4..]+"/")+s.Key[(s.Key.LastIndexOf('.')+1)..];
    public static string ModelName(string caseId)
    {var row=Definition(caseId);return Models.GetProperty("models").EnumerateArray().Single(m=>m.GetProperty("id").GetString()==row.GetProperty("model").GetString()).GetProperty("root").GetString()!;}
    internal static JsonElement Definition(string id)=>Definitions.GetProperty("cases").EnumerateArray().SingleOrDefault(c=>c.GetProperty("id").GetString()==id) is var row&&row.ValueKind==JsonValueKind.Object?row:throw VhdlNativeOrigin.Error("UnknownCase","Comparison requires a fixed compiled nonempty case.",VhdlStatus.UnsupportedComparison);
}

/// <summary>Explicit original native run, using the existing Runtime loader/session and immutable returned observations.</summary>
public sealed class VhdlNativeRunner(VhdlSourceFactory sources)
{
    private readonly VhdlSourceFactory sources=sources??throw new ArgumentNullException(nameof(sources));
    public VhdlNativeOrigin Run(string caseId,JsonElement? selectedLimits=null,CancellationToken cancellationToken=default)
        =>RunCore(VhdlComparisonCases.Definition(caseId),selectedLimits,cancellationToken);
    internal VhdlNativeOrigin RunDefinitionForQualification(JsonElement definition,CancellationToken token)
        =>RunCore(definition,null,token);
    public VhdlNativeOrigin RunAuthored(string modelName,JsonElement plan,JsonElement? selectedLimits=null,
        CancellationToken cancellationToken=default)
    {
        var request=sources.CreateRequest(modelName,selectedLimits:selectedLimits);
        var definition=AuthoredSimulatorPlan.Read(plan,request.Data.GetProperty("parameters"),cancellationToken);
        return RunCore(definition,selectedLimits,cancellationToken,request);
    }
    private VhdlNativeOrigin RunCore(JsonElement definition,JsonElement? selectedLimits,CancellationToken cancellationToken,
        VhdlDocument? authoredRequest=null)
    {
        string caseId=definition.GetProperty("id").GetString()!;
        var request=authoredRequest??sources.CreateRequest(
            VhdlComparisonCases.Models.GetProperty("models").EnumerateArray().Single(m=>m.GetProperty("id").GetString()==
                definition.GetProperty("model").GetString()).GetProperty("root").GetString()!,selectedLimits:selectedLimits);var limits=request.Data.GetProperty("configuration").GetProperty("limits");int L(string key)=>limits.GetProperty(key).GetInt32();
        if(authoredRequest is not null)
        {
            int required=definition.GetProperty("requiredSampleRecords").GetInt32();
            if(required>L("maxChecks")||required>L("maxObservationRecords"))
                throw VhdlNativeOrigin.Error("Checks","Authored checks exceed the selected comparison budget.",VhdlStatus.ResourceLimit);
        }
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);deadline.CancelAfter(L("maxOperationMilliseconds"));var token=deadline.Token;var input=sources.Load(request,token);var cells=input.Model.Storage.ToDictionary(VhdlComparisonCases.Selector,StringComparer.Ordinal);var seeds=new Dictionary<string,RuntimeValue>(StringComparer.Ordinal);var events=new List<RuntimeInputEvent>();
        RuntimeValue Value(JsonElement value,IrStorage cell){var v=VhdlValue.FromJson(value);if(!v.Type.Equals(cell.Type))throw VhdlNativeOrigin.Error("InputType","Fixed captured native input type differs.",VhdlStatus.ForeignContext);return new(cell.Type,v.Bits,cancellationToken:token);}
        IrStorage Target(string name){if(!cells.TryGetValue(name,out var c)||c.Kind!=IrStorageKind.Input||c.Instance!="top"||input.Plan.Storage[c.Id].IsAlias)throw VhdlNativeOrigin.Error("InputOwner","Captured stimulus must target a declared canonical external root input.",VhdlStatus.UnsupportedComparison);return c;}
        foreach(var p in definition.GetProperty("initialInputs").EnumerateObject()){var c=Target(p.Name);seeds.Add(c.Id,Value(p.Value,c));}
        var batches=definition.GetProperty("stimulus");if(batches.GetArrayLength()>L("maxInputBatches"))throw VhdlNativeOrigin.Error("InputBatches","Fixed input batches exceed the selected budget.",VhdlStatus.ResourceLimit);
        foreach(var batch in batches.EnumerateArray())foreach(var e in batch.GetProperty("events").EnumerateArray()){token.ThrowIfCancellationRequested();if(events.Count>=L("maxInputEvents"))throw VhdlNativeOrigin.Error("InputEvents","Complete fixed inputs exceed the selected budget.",VhdlStatus.ResourceLimit);var c=Target(e.GetProperty("target").GetString()!);events.Add(new(e.GetProperty("id").GetString()!,RuntimeTime.Parse(batch.GetProperty("time").GetString()!),c.Id,Value(e.GetProperty("value"),c)));}
        object V(RuntimeValue value)=>VhdlNativeOrigin.Value(new(value.Type.Width,value.Type.Signed,value.Type.Domain.ToString(),value.Bits));
        // Freeze the full concrete closure before creating either native or foreign execution.
        var captured=VhdlNativeOrigin.Data(new{schema="chdl.vhdl.native-inputs.v1",caseId,model=request.Data.GetProperty("model"),parameters=definition.GetProperty("parameters"),seed=definition.GetProperty("seed").GetString(),generator=definition.GetProperty("seedPolicy").GetString(),limits,initialInputs=seeds.OrderBy(p=>p.Key,StringComparer.Ordinal).Select(p=>new{targetId=p.Key,value=V(p.Value)}),events=events.Select(e=>new{id=e.Id,time=e.Time.ToString(),targetId=e.TargetId,value=V(e.Value)})});
        var runtimeLimits=new RuntimeLimits(maxWidth:L("maxWidth"),maxModelElements:L("maxModelElements"),maxDepth:64,maxCanonicalChars:L("maxModelBytes"),maxEvents:L("maxInputEvents"),maxTimestamps:L("maxInputBatches"),maxObservations:checked(L("maxObservationRecords")*(authoredRequest is null?1:2)),maxWork:L("maxLoweringWork"),deltaBudget:L("maxDeltaRounds"));
        RuntimeSessionResult? native=null;string outcome="Incomplete";
        try
        {
            sources.Revalidate(input,token);string canonical=CanonicalIr.Serialize(input.Model,token);var model=RuntimeLoader.LoadCanonical(canonical,IrIdentity.Hash(canonical),input.Model.Sources.ToDictionary(s=>s.Path,StringComparer.Ordinal),runtimeLimits,token);
            using var session=model.CreateSession(events,seeds,token);
            try{session.Start(token);while(session.PendingEventCount!=0)session.Advance(token);session.Complete();}
            finally{native=session.ReadResult();}
            outcome=native.IsSuccessful?"Completed":"Incomplete";
        }
        catch(RuntimeException e){outcome=e.Failure switch{RuntimeFailure.Canceled=>cancellationToken.IsCancellationRequested?"Canceled":"TimedOut",RuntimeFailure.ResourceLimit=>"ResourceLimit",_=>"Invalid"};}
        catch(OperationCanceledException){outcome=cancellationToken.IsCancellationRequested?"Canceled":"TimedOut";}
        var checks=new List<NativeCheck>();var ids=definition.GetProperty("requiredCheckIds").EnumerateArray().Select(x=>x.GetString()!).ToArray();bool goal=outcome=="Completed"&&native is not null&&native.Observations.All(f=>f.IsComplete)&&native.Identity.SourceMode==RuntimeSourceMode.CurrentCatalogVerified;
        var framesByPosition=native?.Observations.ToLookup(frame=>(frame.Time.ToString(),frame.Phase.ToString()));
        foreach(var sample in definition.GetProperty("expected").EnumerateArray())foreach(var value in sample.GetProperty("values").EnumerateObject())
        {
            if(checks.Count>=L("maxChecks")||checks.Count>=L("maxObservationRecords"))throw VhdlNativeOrigin.Error("Checks","Fixed nonempty mandatory observations exceed the selected cap.",VhdlStatus.ResourceLimit);if(!cells.TryGetValue(value.Name,out var c))throw VhdlNativeOrigin.Error("CheckSignal","Observation does not address admitted storage.",VhdlStatus.ForeignContext);var expected=VhdlValue.FromJson(value.Value);string time=sample.GetProperty("time").GetString()!,phase=sample.GetProperty("phase").GetString()!;var frames=framesByPosition?[(time,phase)].ToArray();VhdlValue? observed=null;
            if(frames is {Length:1}){var values=frames[0].Samples.Where(s=>s.Storage.Id==c.Id).ToArray();if(values.Length==1)observed=new(values[0].Value.Type.Width,values[0].Value.Type.Signed,values[0].Value.Type.Domain.ToString(),values[0].Value.Bits);}
            goal&=observed==expected;checks.Add(new(ids[checks.Count],c.Id,time,phase,expected,observed));
        }
        if(checks.Count==0||checks.Count!=ids.Length||checks.Count!=definition.GetProperty("requiredSampleRecords").GetInt32())throw VhdlNativeOrigin.Error("Checks","Frozen mandatory check cardinality differs.",VhdlStatus.Incomplete);
        if(outcome=="Completed"&&!goal)outcome="AssertionFailed";
        return new(input,request,definition,captured,native,outcome,checks.AsReadOnly(),goal);
    }
}
