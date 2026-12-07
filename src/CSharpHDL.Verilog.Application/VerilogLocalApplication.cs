using System.Text;
using CSharpHDL.Protocol;
using CSharpHDL.Verilog.Artifacts;
using CSharpHDL.Verilog.Comparison;
using CSharpHDL.Verilog.Host;
using CSharpHDL.Verilog.Source;
using CSharpHDL.Verilog.Tools;

namespace CSharpHDL.Verilog.Application;

/// <summary>Trusted local composition. Registration/metadata never reads files or launches tools/native sessions.</summary>
public sealed class VerilogLocalApplication:IVerilogOperations
{
    private readonly VerilogArtifactStore store;private readonly VerilogDialectValidator dialect;private readonly VerilogComparer comparer;private readonly VerilogNativeOrigin? original;
    private VerilogAvailability availability;
    public VerilogLocalApplication(VerilogArtifactStore store,VerilogSourceFactory sources,VerilogToolOptions tools,VerilogNativeOrigin? original=null)
    {
        this.store=store??throw new ArgumentNullException(nameof(store));this.original=original;dialect=new(store,tools);comparer=new(store,sources,tools);
        availability=new(Export:true,Validation:true,Comparison:original is not null,Inspection:true);
    }
    public VerilogHost Host=>new(this,Volatile.Read(ref availability));
    public VerilogDocument Execute(VerilogDocument request,CancellationToken cancellationToken=default)
    {
        ArgumentNullException.ThrowIfNull(request);if(request.Schema!="chdl.verilog.request.v1")throw new VerilogContractException("RequestSchema","Known closed explicit request required.");string operation=request.Data.GetProperty("operation").GetString()!;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();VerilogDocument reply=operation switch
            {
                "export"=>store.Export(request,cancellationToken).Receipt,
                "inspect"=>store.Inspect(request.Data.GetProperty("artifactId").GetString()!,request,cancellationToken),
                "validate"=>dialect.Validate(request,cancellationToken),
                "compare" when original is not null=>comparer.Compare(request,original,cancellationToken),
                "compare"=>Failure(request,VerilogStatus.Unavailable,"OriginalNotRegistered","Comparison requires an actual registered opaque native original; serialized references grant no authority."),
                _=>throw new VerilogContractException("Operation","Unknown explicit export operation.")
            };
            if(Encoding.UTF8.GetByteCount(reply.Json)>request.Data.GetProperty("configuration").GetProperty("limits").GetProperty("maxReportBytes").GetInt32()&&reply.Schema!="chdl.verilog.diagnostic.v1")return Failure(request,VerilogStatus.ResourceLimit,"ReportBudget","Complete result exceeds the selected report cap; no truncated result is returned.");
            Update(reply);return reply;
        }
        catch(VerilogAdmissionException e){return ObserveFailure(request,e.Status,e.Code,e.Message);}
        catch(VerilogContractException e){return ObserveFailure(request,e.Status,e.Code,e.Message);}
        catch(OperationCanceledException){return ObserveFailure(request,cancellationToken.IsCancellationRequested?VerilogStatus.Canceled:VerilogStatus.TimedOut,"Stopped","Explicit local operation canceled or exceeded its deadline.");}
        catch(Exception e)when(e is IOException or UnauthorizedAccessException or ProtocolContractException or System.Text.Json.JsonException)
        {return ObserveFailure(request,VerilogStatus.Incomplete,"LocalEvidence","Complete admitted local evidence was unavailable.");}
    }
    private VerilogDocument ObserveFailure(VerilogDocument request,VerilogStatus status,string code,string message){var reply=Failure(request,status,code,message);Update(reply);return reply;}
    private void Update(VerilogDocument reply)
    {
        string? state=reply.Data.TryGetProperty("status",out var value)?value.GetString():null;string? prerequisite=state switch{"Validated" or "Equivalent" or "NotEquivalent"=>"Qualified","MissingTool"=>"Missing","ToolMismatch"=>"Mismatch",_=>null};
        string? source=reply.Schema is "chdl.verilog.receipt.v1" or "chdl.verilog.manifest.v1" or "chdl.verilog.map.v1"||state is "Validated" or "Equivalent" or "NotEquivalent"?"Admitted":state=="StaleSource"?"Stale":null;
        while(true){var before=Volatile.Read(ref availability);var after=before with{SimulatorPrerequisite=prerequisite??before.SimulatorPrerequisite,CurrentSourceAdmission=source??before.CurrentSourceAdmission};if(ReferenceEquals(Interlocked.CompareExchange(ref availability,after,before),before))break;}
    }
    public static VerilogDocument Failure(VerilogDocument request,VerilogStatus status,string code,string message)
        =>VerilogWire.Create(new{schema="chdl.verilog.diagnostic.v1",requestIdentity=request.Identity,operation=request.Data.GetProperty("operation").GetString(),status=status.ToString(),diagnostics=new[]{new{code,message,elementId=(string?)null,instanceId=(string?)null,source=(object?)null,generated=(object?)null,contextComplete=true}}});
}
