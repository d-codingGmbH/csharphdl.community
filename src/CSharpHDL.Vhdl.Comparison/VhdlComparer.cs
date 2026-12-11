using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CSharpHDL.Protocol;
using CSharpHDL.Comparison;
using CSharpHDL.Vhdl.Artifacts;
using CSharpHDL.Vhdl.Source;
using CSharpHDL.Vhdl.Tools;

namespace CSharpHDL.Vhdl.Comparison;

internal sealed record VhdlComparisonEvidence(VhdlStatus Status,int Compared,int Mismatches,IReadOnlyList<JsonElement> Records,string OutputHash,int HarnessBytes,int StimulusBytes,int OutputBytes,VhdlAnalysisEvidence Validation,IReadOnlyList<VhdlToolCommand> Commands,string HarnessHash,string RawOutput);
/// <summary>Explicit original-to-owned-export comparison. Metadata cannot execute or mint native originals.</summary>
public sealed class VhdlComparer
{
    private readonly VhdlArtifactStore store;private readonly VhdlSourceFactory sources;private readonly VhdlValidator validator;
    public VhdlComparer(VhdlArtifactStore store,VhdlSourceFactory sources,VhdlToolOptions options)
    {this.store=store??throw new ArgumentNullException(nameof(store));this.sources=sources??throw new ArgumentNullException(nameof(sources));validator=new(store,options);}
    public static VhdlDocument CreateRequest(VhdlNativeOrigin origin,string receiptId)
    {ArgumentNullException.ThrowIfNull(origin);var n=JsonNode.Parse(origin.ExportRequest.Json)!.AsObject();n["operation"]="compare";n["artifactId"]=receiptId;n["toolProfileHash"]=VhdlToolProfile.Identity;n["comparison"]=JsonNode.Parse(origin.Context.GetRawText());return VhdlWire.Parse(n.ToJsonString());}
    public VhdlDocument Compare(VhdlDocument request,VhdlNativeOrigin origin,CancellationToken cancellationToken=default)
        =>VhdlWire.Parse(CompareCore(request,origin,cancellationToken).GetRawText());

    /// <summary>Compare the owned export and publish complete ordered evidence to a fresh directory.</summary>
    public JsonElement CompareToEvidence(VhdlDocument request,VhdlNativeOrigin origin,string evidenceDirectory,
        CancellationToken cancellationToken=default)
    {
        ArgumentException.ThrowIfNullOrEmpty(evidenceDirectory);
        return CompareCore(request,origin,cancellationToken,evidenceDirectory:evidenceDirectory);
    }
    internal VhdlDocument CompareForQualification(VhdlDocument request,VhdlNativeOrigin origin,CancellationToken token,Action<VhdlComparisonEvidence> evidence)
        =>VhdlWire.Parse(CompareCore(request,origin,token,evidence).GetRawText());
    private JsonElement CompareCore(VhdlDocument request,VhdlNativeOrigin origin,CancellationToken cancellationToken,Action<VhdlComparisonEvidence>? captured=null,
        string? evidenceDirectory=null)
    {
        ArgumentNullException.ThrowIfNull(request);ArgumentNullException.ThrowIfNull(origin);
        try
        {
            if(request.Schema!="chdl.vhdl.request.v1"||request.Data.GetProperty("operation").GetString()!="compare")throw Error("ComparisonRequest","Explicit fixed-context comparison request required.",VhdlStatus.InvalidRequest);
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);deadline.CancelAfter(request.Data.GetProperty("configuration").GetProperty("limits").GetProperty("maxOperationMilliseconds").GetInt32());var token=deadline.Token;token.ThrowIfCancellationRequested();
            ValidateOrigin(request,origin);string receipt=request.Data.GetProperty("artifactId").GetString()!;var owned=store.Open(receipt,request,token);sources.Revalidate(origin.Model,token);
            if(origin.Outcome!="Completed"||!origin.GoalSatisfied||origin.Native?.IsSuccessful!=true)
                return Report(request,origin,owned.Emission,VhdlStatus.NativeNonSuccess,0,0,Array.Empty<JsonElement>(),
                    Diagnostic("OriginalNonSuccess","The original native run did not satisfy every mandatory check.")).Data;
            var limits=request.Data.GetProperty("configuration").GetProperty("limits");
            using var streamed=evidenceDirectory is null?null:new SimulatorComparisonEvidence(evidenceDirectory,
                limits.GetProperty("maxStoreBytes").GetInt32(),token);
            var evidence=CompareSnapshot(owned.Emission,origin,limits,token,streamed);
            _=store.Open(receipt,request,token);sources.Revalidate(origin.Model,token);ValidateOrigin(request,origin);
            if(streamed is not null)
                return streamed.Publish("vhdl",request.Identity,receipt,owned.Emission.Manifest.Data,owned.Emission.Manifest.Identity,
                    origin.Context,evidence.Status.ToString(),origin.Checks.Count,evidence.Mismatches,evidence.OutputHash,
                    evidence.HarnessBytes,evidence.OutputBytes,evidence.Validation.HostProfileIdentity,evidence.StimulusBytes);
            var report=Report(request,origin,owned.Emission,evidence.Status,evidence.Compared,evidence.Mismatches,evidence.Records,null);
            captured?.Invoke(evidence);
            return report.Data;
        }
        catch(VhdlToolValidationException e){return VhdlWire.Create(new{schema="chdl.vhdl.diagnostic.v1",requestIdentity=request.Identity,operation="compare",status=e.Evidence.Status.ToString(),diagnostics=new[]{e.Evidence.Diagnostic??Diagnostic("VhdlValidation","Actual selected VHDL analysis/full elaboration did not succeed.")}}).Data;}
        catch(ToolFailure e){return Failure(request,e.Status,e.Code,e.Message).Data;}
        catch(VhdlContractException e){return Failure(request,e.Status,e.Code,e.Message).Data;}
        catch(VhdlAdmissionException e){return Failure(request,e.Status,e.Code,e.Message).Data;}
        catch(OperationCanceledException){return Failure(request,cancellationToken.IsCancellationRequested?VhdlStatus.Canceled:VhdlStatus.TimedOut,"ComparisonStopped","Explicit comparison canceled or exceeded its complete deadline.").Data;}
        catch(ProtocolContractException e)when(e.Code=="ComparisonBytes")
        {return Failure(request,VhdlStatus.ResourceLimit,e.Code,e.Message).Data;}
        catch(Exception e)when(e is IOException or UnauthorizedAccessException or JsonException or ProtocolContractException or InvalidOperationException)
        {return Failure(request,VhdlStatus.Incomplete,"ComparisonEvidence","Complete current bounded comparison evidence was unavailable.").Data;}
    }
    private static void ValidateOrigin(VhdlDocument request,VhdlNativeOrigin origin)
    {
        if(DateTimeOffset.UtcNow>=origin.ExpiresUtc)throw Error("OriginalExpired","Original native receipt expired; it cannot grant later comparison success.",VhdlStatus.Unavailable);
        if(CanonicalJson.Canonical(request.Data.GetProperty("comparison"))!=CanonicalJson.Canonical(origin.Context)||request.Data.GetProperty("toolProfileHash").GetString()!=VhdlToolProfile.Identity)throw Error("OriginalContext","Request changed the original concrete input/check/goal/assumption/tool context.",VhdlStatus.ForeignContext);
        foreach(string name in new[]{"model","configuration","parameters","exporterImplementationHash","resourceId"})if(CanonicalJson.Canonical(request.Data.GetProperty(name))!=CanonicalJson.Canonical(origin.ExportRequest.Data.GetProperty(name)))throw Error("OriginalContext","Request changed the actual original model/build/configuration/parameters or finite budget.",VhdlStatus.ForeignContext);
        if(origin.Native is { } n&&(n.Identity.ModelId!=origin.Model.Model.Id||n.Identity.ContentHash!=origin.ExportRequest.Data.GetProperty("model").GetProperty("contentHash").GetString()))throw Error("NativeIdentity","Original native observation/model identity differs.",VhdlStatus.ForeignContext);
    }
    // Internal qualification can exercise a deliberately wrong complete byte snapshot, but cannot mint ownership.
    internal VhdlComparisonEvidence CompareSnapshot(VhdlEmission emission,VhdlNativeOrigin origin,JsonElement limits,CancellationToken token,
        SimulatorComparisonEvidence? streamed=null)
    {
        if(!origin.GoalSatisfied||origin.Native?.IsSuccessful!=true)throw Error("OriginalNonSuccess","An original failed native goal cannot become equivalent.",VhdlStatus.NativeNonSuccess);
        if(CanonicalJson.Canonical(emission.Manifest.Data.GetProperty("identity"))!=CanonicalJson.Canonical(origin.Model.Identity))throw Error("ArtifactContext","Emission belongs to another exact model/configuration/implementation.",VhdlStatus.ForeignContext);
        using var stimulus=streamed is null?null:new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
        string bench=VhdlHarness.Create(origin,limits,token,streamed?.RunId,stimulus);
        string? stimulusText=stimulus?.ToString();
        var output=validator.Simulate(emission,bench,limits,token,stimulus:stimulusText);
        var rows=new List<JsonElement>();
        var mappings=emission.Map.Data.GetProperty("mappings").EnumerateArray()
            .Where(row=>row.GetProperty("kind").GetString()=="Storage")
            .ToLookup(row=>row.GetProperty("elementId").GetString()!,StringComparer.Ordinal);
        var selected=new Dictionary<string,JsonElement>(StringComparer.Ordinal);
        int mismatches=0;
        void Record(int index,VhdlValue value)
        {
            token.ThrowIfCancellationRequested();
            var check=origin.Checks[index];
            if(!selected.TryGetValue(check.StorageId,out var map))
            {
                var mapped=mappings[check.StorageId].OrderBy(row=>row.GetProperty("generated").GetProperty("startByte").GetInt32()).ToArray();
                if(mapped.Length==0||mapped.Any(row=>!JsonElement.DeepEquals(row.GetProperty("source"),mapped[0].GetProperty("source"))||
                    row.GetProperty("instanceId").GetString()!=mapped[0].GetProperty("instanceId").GetString()))
                    throw Error("SampleMap","Actual observation lacks a consistent exact original/generated storage map.",VhdlStatus.IntegrityMismatch);
                map=mapped[0];
                selected.Add(check.StorageId,map);
            }
            bool same=check.Observed==value;
            if(!same)mismatches++;
            var record=VhdlNativeOrigin.Data(new {checkId=check.Id,instanceId=map.GetProperty("instanceId").GetString(),
                storageId=check.StorageId,time=check.Time,phase=check.Phase,expected=VhdlNativeOrigin.Value(check.Observed!),
                actual=VhdlNativeOrigin.Value(value),state=same?"Match":"Mismatch",source=map.GetProperty("source"),generated=map.GetProperty("generated")});
            if(streamed is null)rows.Add(record);else streamed.Write(record);
        }
        if(streamed is null)
        {
            var actual=VhdlHarness.Parse(output.Output,origin,limits,token);
            for(int i=0;i<actual.Count;i++)Record(i,actual[i]);
        }
        else VhdlHarness.ReadEvidence(output.Output,origin,streamed.RunId,token,Record);
        return new(mismatches==0?VhdlStatus.Equivalent:VhdlStatus.NotEquivalent,origin.Checks.Count,mismatches,rows.AsReadOnly(),
            CanonicalJson.Hash(JsonSerializer.SerializeToElement(new{stdout=output.Output})),Encoding.UTF8.GetByteCount(bench),
            stimulusText is null?0:Encoding.UTF8.GetByteCount(stimulusText),Encoding.UTF8.GetByteCount(output.Output),output.Validation,output.Commands,
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(bench))).ToLowerInvariant(),output.Output);
    }
    private static VhdlDocument Report(VhdlDocument request,VhdlNativeOrigin origin,VhdlEmission emission,VhdlStatus status,int compared,int mismatches,IReadOnlyList<JsonElement> records,JsonElement? diagnostic)
    {
        if(records.Count>256)throw Error("ComparisonRecords","Complete mandatory records exceed the closed report bound.",VhdlStatus.ResourceLimit);
        var reply=VhdlWire.Create(new{schema="chdl.vhdl.comparison.v1",requestIdentity=request.Identity,receiptId=request.Data.GetProperty("artifactId").GetString(),identity=emission.Manifest.Data.GetProperty("identity"),context=origin.Context,status=status.ToString(),nativeOutcome=origin.Outcome,nativeGoalSatisfied=origin.GoalSatisfied,requiredSamples=origin.Checks.Count,comparedSamples=compared,mismatchCount=mismatches,records,contextClipped=false,diagnostic});
        if(Encoding.UTF8.GetByteCount(reply.Json)>request.Data.GetProperty("configuration").GetProperty("limits").GetProperty("maxReportBytes").GetInt32())throw Error("ComparisonReport","Complete actual comparison evidence exceeds the selected report cap.",VhdlStatus.ResourceLimit);return reply;
    }
    private static JsonElement Diagnostic(string code,string message)=>VhdlNativeOrigin.Data(new{code,message,elementId=(string?)null,instanceId=(string?)null,source=(object?)null,generated=(object?)null,contextComplete=false});
    private static VhdlDocument Failure(VhdlDocument request,VhdlStatus status,string code,string message)=>VhdlWire.Create(new{schema="chdl.vhdl.diagnostic.v1",requestIdentity=request.Identity,operation="compare",status=status.ToString(),diagnostics=new[]{Diagnostic(code,message)}});
    private static VhdlContractException Error(string code,string message,VhdlStatus status)=>VhdlNativeOrigin.Error(code,message,status);
}
