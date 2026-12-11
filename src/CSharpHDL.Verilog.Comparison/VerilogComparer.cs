using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CSharpHDL.Protocol;
using CSharpHDL.Comparison;
using CSharpHDL.Verilog.Artifacts;
using CSharpHDL.Verilog.Source;
using CSharpHDL.Verilog.Tools;

namespace CSharpHDL.Verilog.Comparison;

internal sealed record VerilogComparisonEvidence(VerilogStatus Status,int Compared,int Mismatches,IReadOnlyList<JsonElement> Records,string OutputHash,int HarnessBytes,int OutputBytes,VerilogCompileEvidence Compile);
internal sealed class VerilogComparisonStageException(VerilogStatus status,JsonElement diagnostic):Exception("Actual dialect/compile stage failed.")
{internal VerilogStatus Status{get;}=status;internal JsonElement Diagnostic{get;}=diagnostic.Clone();}

/// <summary>Explicit original-to-owned-export comparison. Metadata cannot execute or mint native originals.</summary>
public sealed class VerilogComparer
{
    private readonly VerilogArtifactStore store;private readonly VerilogSourceFactory sources;private readonly VerilogDialectValidator dialect;private readonly VerilogSimulator simulator;
    public VerilogComparer(VerilogArtifactStore store,VerilogSourceFactory sources,VerilogToolOptions options)
    {this.store=store??throw new ArgumentNullException(nameof(store));this.sources=sources??throw new ArgumentNullException(nameof(sources));dialect=new(store,options);simulator=new(options);}
    public static VerilogDocument CreateRequest(VerilogNativeOrigin origin,string receiptId)
    {ArgumentNullException.ThrowIfNull(origin);var n=JsonNode.Parse(origin.ExportRequest.Json)!.AsObject();n["operation"]="compare";n["artifactId"]=receiptId;n["toolProfileHash"]=VerilogToolProfile.Identity;n["comparison"]=JsonNode.Parse(origin.Context.GetRawText());return VerilogWire.Parse(n.ToJsonString());}
    public VerilogDocument Compare(VerilogDocument request,VerilogNativeOrigin origin,CancellationToken cancellationToken=default)
        =>VerilogWire.Parse(CompareCore(request,origin,cancellationToken).GetRawText());

    /// <summary>Compare the owned export and publish complete ordered evidence to a fresh directory.</summary>
    public JsonElement CompareToEvidence(VerilogDocument request,VerilogNativeOrigin origin,string evidenceDirectory,
        CancellationToken cancellationToken=default)
    {
        ArgumentException.ThrowIfNullOrEmpty(evidenceDirectory);
        return CompareCore(request,origin,cancellationToken,evidenceDirectory:evidenceDirectory);
    }
    private JsonElement CompareCore(VerilogDocument request,VerilogNativeOrigin origin,CancellationToken cancellationToken,
        string? evidenceDirectory=null)
    {
        ArgumentNullException.ThrowIfNull(request);ArgumentNullException.ThrowIfNull(origin);
        try
        {
            if(request.Schema!="chdl.verilog.request.v1"||request.Data.GetProperty("operation").GetString()!="compare")throw Error("ComparisonRequest","Explicit fixed-context comparison request required.",VerilogStatus.InvalidRequest);
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);deadline.CancelAfter(request.Data.GetProperty("configuration").GetProperty("limits").GetProperty("maxOperationMilliseconds").GetInt32());var token=deadline.Token;token.ThrowIfCancellationRequested();
            ValidateOrigin(request,origin);string receipt=request.Data.GetProperty("artifactId").GetString()!;var owned=store.Open(receipt,request,token);sources.Revalidate(origin.Model,token);
            if(origin.Outcome!="Completed"||!origin.GoalSatisfied||origin.Native?.IsSuccessful!=true)
                return Report(request,origin,owned.Emission,VerilogStatus.NativeNonSuccess,0,0,Array.Empty<JsonElement>(),
                    Diagnostic("OriginalNonSuccess","The original native run did not satisfy every mandatory check.")).Data;
            var limits=request.Data.GetProperty("configuration").GetProperty("limits");
            using var streamed=evidenceDirectory is null?null:new SimulatorComparisonEvidence(evidenceDirectory,
                limits.GetProperty("maxStoreBytes").GetInt32(),token);
            var evidence=CompareSnapshot(owned.Emission,origin,limits,token,streamed);
            _=store.Open(receipt,request,token);sources.Revalidate(origin.Model,token);ValidateOrigin(request,origin);
            if(streamed is not null)
                return streamed.Publish("verilog",request.Identity,receipt,owned.Emission.Manifest.Data,owned.Emission.Manifest.Identity,
                    origin.Context,evidence.Status.ToString(),origin.Checks.Count,evidence.Mismatches,evidence.OutputHash,
                    evidence.HarnessBytes,evidence.OutputBytes,VerilogToolProfile.Identity);
            var report=Report(request,origin,owned.Emission,evidence.Status,evidence.Compared,evidence.Mismatches,evidence.Records,null);
            return report.Data;
        }
        catch(VerilogComparisonStageException e){return VerilogWire.Create(new{schema="chdl.verilog.diagnostic.v1",requestIdentity=request.Identity,operation="compare",status=e.Status.ToString(),diagnostics=new[]{e.Diagnostic}}).Data;}
        catch(ToolFailure e){return Failure(request,e.Status,e.Code,e.Message).Data;}
        catch(VerilogContractException e){return Failure(request,e.Status,e.Code,e.Message).Data;}
        catch(VerilogAdmissionException e){return Failure(request,e.Status,e.Code,e.Message).Data;}
        catch(OperationCanceledException){return Failure(request,cancellationToken.IsCancellationRequested?VerilogStatus.Canceled:VerilogStatus.TimedOut,"ComparisonStopped","Explicit comparison canceled or exceeded its complete deadline.").Data;}
        catch(ProtocolContractException e)when(e.Code=="ComparisonBytes")
        {return Failure(request,VerilogStatus.ResourceLimit,e.Code,e.Message).Data;}
        catch(Exception e)when(e is IOException or UnauthorizedAccessException or JsonException or ProtocolContractException or InvalidOperationException)
        {return Failure(request,VerilogStatus.Incomplete,"ComparisonEvidence","Complete current bounded comparison evidence was unavailable.").Data;}
    }
    private static void ValidateOrigin(VerilogDocument request,VerilogNativeOrigin origin)
    {
        if(DateTimeOffset.UtcNow>=origin.ExpiresUtc)throw Error("OriginalExpired","Original native receipt expired; it cannot grant later comparison success.",VerilogStatus.Unavailable);
        if(CanonicalJson.Canonical(request.Data.GetProperty("comparison"))!=CanonicalJson.Canonical(origin.Context)||request.Data.GetProperty("toolProfileHash").GetString()!=VerilogToolProfile.Identity)throw Error("OriginalContext","Request changed the original concrete input/check/goal/assumption/tool context.",VerilogStatus.ForeignContext);
        foreach(string name in new[]{"model","configuration","parameters","exporterImplementationHash","resourceId"})if(CanonicalJson.Canonical(request.Data.GetProperty(name))!=CanonicalJson.Canonical(origin.ExportRequest.Data.GetProperty(name)))throw Error("OriginalContext","Request changed the actual original model/build/configuration/parameters or finite budget.",VerilogStatus.ForeignContext);
        if(origin.Native is { } n&&(n.Identity.ModelId!=origin.Model.Model.Id||n.Identity.ContentHash!=origin.ExportRequest.Data.GetProperty("model").GetProperty("contentHash").GetString()))throw Error("NativeIdentity","Original native observation/model identity differs.",VerilogStatus.ForeignContext);
    }
    // Internal qualification can exercise a deliberately wrong complete byte snapshot, but cannot mint ownership.
    internal VerilogComparisonEvidence CompareSnapshot(VerilogEmission emission,VerilogNativeOrigin origin,JsonElement limits,CancellationToken token,
        SimulatorComparisonEvidence? streamed=null)
    {
        if(!origin.GoalSatisfied||origin.Native?.IsSuccessful!=true)throw Error("OriginalNonSuccess","An original failed native goal cannot become equivalent.",VerilogStatus.NativeNonSuccess);
        if(CanonicalJson.Canonical(emission.Manifest.Data.GetProperty("identity"))!=CanonicalJson.Canonical(origin.Model.Identity))throw Error("ArtifactContext","Emission belongs to another exact model/configuration/implementation.",VerilogStatus.ForeignContext);
        string bench=VerilogHarness.Create(origin,limits,token,streamed?.RunId);var compile=dialect.CompileForQualification(emission,origin.Model.Plan.ModuleName,limits,token);
        if(compile.Status!=VerilogStatus.Validated)throw new VerilogComparisonStageException(compile.ExitCode>=128?VerilogStatus.ToolFailed:compile.Status,compile.Diagnostic??Diagnostic("DialectOrCompile","Actual emitted closure did not pass the selected lexer and strict compile gate."));
        var output=simulator.Execute(emission,bench,limits,token);var rows=new List<JsonElement>();
        var mappings=emission.Map.Data.GetProperty("mappings").EnumerateArray()
            .Where(row=>row.GetProperty("kind").GetString()=="Storage")
            .ToLookup(row=>row.GetProperty("elementId").GetString()!,StringComparer.Ordinal);
        var selected=new Dictionary<string,JsonElement>(StringComparer.Ordinal);
        int mismatches=0;
        void Record(int index,VerilogValue value)
        {
            token.ThrowIfCancellationRequested();
            var check=origin.Checks[index];
            if(!selected.TryGetValue(check.StorageId,out var map))
            {
                var mapped=mappings[check.StorageId].OrderBy(row=>row.GetProperty("generated").GetProperty("startByte").GetInt32()).ToArray();
                if(mapped.Length==0||mapped.Any(row=>!JsonElement.DeepEquals(row.GetProperty("source"),mapped[0].GetProperty("source"))||
                    row.GetProperty("instanceId").GetString()!=mapped[0].GetProperty("instanceId").GetString()))
                    throw Error("SampleMap","Actual observation lacks a consistent exact original/generated storage map.",VerilogStatus.IntegrityMismatch);
                map=mapped[0];
                selected.Add(check.StorageId,map);
            }
            bool same=check.Observed==value;
            if(!same)mismatches++;
            var record=VerilogNativeOrigin.Data(new {checkId=check.Id,instanceId=map.GetProperty("instanceId").GetString(),
                storageId=check.StorageId,time=check.Time,phase=check.Phase,expected=VerilogNativeOrigin.Value(check.Observed!),
                actual=VerilogNativeOrigin.Value(value),state=same?"Match":"Mismatch",source=map.GetProperty("source"),generated=map.GetProperty("generated")});
            if(streamed is null)rows.Add(record);else streamed.Write(record);
        }
        if(streamed is null)
        {
            var actual=VerilogHarness.Parse(output.Output,origin,limits,token);
            for(int i=0;i<actual.Count;i++)Record(i,actual[i]);
        }
        else VerilogHarness.ReadEvidence(output.Output,origin,streamed.RunId,token,Record);
        return new(mismatches==0?VerilogStatus.Equivalent:VerilogStatus.NotEquivalent,origin.Checks.Count,mismatches,rows.AsReadOnly(),
            CanonicalJson.Hash(JsonSerializer.SerializeToElement(new{stdout=output.Output})),Encoding.UTF8.GetByteCount(bench),
            Encoding.UTF8.GetByteCount(output.Output),compile);
    }
    private static VerilogDocument Report(VerilogDocument request,VerilogNativeOrigin origin,VerilogEmission emission,VerilogStatus status,int compared,int mismatches,IReadOnlyList<JsonElement> records,JsonElement? diagnostic)
    {
        if(records.Count>256)throw Error("ComparisonRecords","Complete mandatory records exceed the closed report bound.",VerilogStatus.ResourceLimit);
        var reply=VerilogWire.Create(new{schema="chdl.verilog.comparison.v1",requestIdentity=request.Identity,receiptId=request.Data.GetProperty("artifactId").GetString(),identity=emission.Manifest.Data.GetProperty("identity"),context=origin.Context,status=status.ToString(),nativeOutcome=origin.Outcome,nativeGoalSatisfied=origin.GoalSatisfied,requiredSamples=origin.Checks.Count,comparedSamples=compared,mismatchCount=mismatches,records,contextClipped=false,diagnostic});
        if(Encoding.UTF8.GetByteCount(reply.Json)>request.Data.GetProperty("configuration").GetProperty("limits").GetProperty("maxReportBytes").GetInt32())throw Error("ComparisonReport","Complete actual comparison evidence exceeds the selected report cap.",VerilogStatus.ResourceLimit);return reply;
    }
    private static JsonElement Diagnostic(string code,string message)=>VerilogNativeOrigin.Data(new{code,message,elementId=(string?)null,instanceId=(string?)null,source=(object?)null,generated=(object?)null,contextComplete=true});
    private static VerilogDocument Failure(VerilogDocument request,VerilogStatus status,string code,string message)=>VerilogWire.Create(new{schema="chdl.verilog.diagnostic.v1",requestIdentity=request.Identity,operation="compare",status=status.ToString(),diagnostics=new[]{Diagnostic(code,message)}});
    private static VerilogContractException Error(string code,string message,VerilogStatus status)=>VerilogNativeOrigin.Error(code,message,status);
}
