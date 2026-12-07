using System.Text;
using CSharpHDL.Protocol;
using CSharpHDL.Vhdl.Artifacts;
using CSharpHDL.Vhdl.Comparison;
using CSharpHDL.Vhdl.Host;
using CSharpHDL.Vhdl.Source;
using CSharpHDL.Vhdl.Tools;

namespace CSharpHDL.Vhdl.Application;

/// <summary>Trusted local composition. Registration/metadata never reads files or launches tools/native sessions.</summary>
public sealed class VhdlLocalApplication:IVhdlOperations
{
    private readonly VhdlArtifactStore store;private readonly VhdlValidator dialect;private readonly VhdlComparer comparer;private readonly VhdlNativeOrigin? original;
    private VhdlAvailability availability;
    public VhdlLocalApplication(VhdlArtifactStore store,VhdlSourceFactory sources,VhdlToolOptions tools,VhdlNativeOrigin? original=null)
    {
        this.store=store??throw new ArgumentNullException(nameof(store));this.original=original;dialect=new(store,tools);comparer=new(store,sources,tools);
        availability=new(Export:true,Validation:true,Comparison:original is not null,Inspection:true);
    }
    public VhdlHost Host=>new(this,Volatile.Read(ref availability));
    public VhdlDocument Execute(VhdlDocument request,CancellationToken cancellationToken=default)
    {
        ArgumentNullException.ThrowIfNull(request);if(request.Schema!="chdl.vhdl.request.v1")throw new VhdlContractException("RequestSchema","Known closed explicit request required.");string operation=request.Data.GetProperty("operation").GetString()!;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();VhdlDocument reply=operation switch
            {
                "export"=>store.Export(request,cancellationToken).Receipt,
                "inspect"=>store.Inspect(request.Data.GetProperty("artifactId").GetString()!,request,cancellationToken),
                "validate"=>dialect.Validate(request,cancellationToken),
                "compare" when original is not null=>comparer.Compare(request,original,cancellationToken),
                "compare"=>Failure(request,VhdlStatus.Unavailable,"OriginalNotRegistered","Comparison requires an actual registered opaque native original; serialized references grant no authority."),
                _=>throw new VhdlContractException("Operation","Unknown explicit export operation.")
            };
            if(Encoding.UTF8.GetByteCount(reply.Json)>request.Data.GetProperty("configuration").GetProperty("limits").GetProperty("maxReportBytes").GetInt32()&&reply.Schema!="chdl.vhdl.diagnostic.v1")return Failure(request,VhdlStatus.ResourceLimit,"ReportBudget","Complete result exceeds the selected report cap; no truncated result is returned.");
            Update(reply);return reply;
        }
        catch(VhdlAdmissionException e){return ObserveFailure(request,e.Status,e.Code,e.Message);}
        catch(VhdlContractException e){return ObserveFailure(request,e.Status,e.Code,e.Message);}
        catch(OperationCanceledException){return ObserveFailure(request,cancellationToken.IsCancellationRequested?VhdlStatus.Canceled:VhdlStatus.TimedOut,"Stopped","Explicit local operation canceled or exceeded its deadline.");}
        catch(Exception e)when(e is IOException or UnauthorizedAccessException or ProtocolContractException or System.Text.Json.JsonException)
        {return ObserveFailure(request,VhdlStatus.Incomplete,"LocalEvidence","Complete admitted local evidence was unavailable.");}
    }
    private VhdlDocument ObserveFailure(VhdlDocument request,VhdlStatus status,string code,string message){var reply=Failure(request,status,code,message);Update(reply);return reply;}
    private void Update(VhdlDocument reply)
    {
        string? state=reply.Data.TryGetProperty("status",out var value)?value.GetString():null;string? prerequisite=state switch{"Validated" or "Equivalent" or "NotEquivalent"=>"Qualified","MissingTool"=>"Missing","ToolMismatch"=>"Mismatch",_=>null};
        string? source=reply.Schema is "chdl.vhdl.receipt.v1" or "chdl.vhdl.manifest.v1" or "chdl.vhdl.map.v1"||state is "Validated" or "Equivalent" or "NotEquivalent"?"Admitted":state=="StaleSource"?"Stale":null;
        while(true){var before=Volatile.Read(ref availability);var after=before with{SimulatorPrerequisite=prerequisite??before.SimulatorPrerequisite,CurrentSourceAdmission=source??before.CurrentSourceAdmission};if(ReferenceEquals(Interlocked.CompareExchange(ref availability,after,before),before))break;}
    }
    public static VhdlDocument Failure(VhdlDocument request,VhdlStatus status,string code,string message)
        =>VhdlWire.Create(new{schema="chdl.vhdl.diagnostic.v1",requestIdentity=request.Identity,operation=request.Data.GetProperty("operation").GetString(),status=status.ToString(),diagnostics=new[]{new{code,message,elementId=(string?)null,instanceId=(string?)null,source=(object?)null,generated=(object?)null,contextComplete=false}}});
}
