using System.Text.Json;
using System.Text.Json.Nodes;
using CSharpHDL.Verilog.Artifacts;
using CSharpHDL.Verilog.Comparison;
using CSharpHDL.Verilog.Source;
using CSharpHDL.Verilog.Tools;

namespace CSharpHDL.Verilog.Application;

public static class VerilogWorkflow
{
    /// <summary>Explicit single fixed case. Original native completion precedes export and is never rerun by compare.</summary>
    public static JsonElement Run(string caseId,VerilogSourceFactory sources,VerilogArtifactStore store,VerilogToolOptions tools,JsonElement? limits=null,CancellationToken cancellationToken=default)
    {
        var exportRequest=sources.CreateRequest(VerilogComparisonCases.ModelName(caseId),selectedLimits:limits);int cap=exportRequest.Data.GetProperty("configuration").GetProperty("limits").GetProperty("maxReportBytes").GetInt32();
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);deadline.CancelAfter(exportRequest.Data.GetProperty("configuration").GetProperty("limits").GetProperty("maxOperationMilliseconds").GetInt32());var token=deadline.Token;
        try
        {
            var original=new VerilogNativeRunner(sources).Run(caseId,limits,token);var app=new VerilogLocalApplication(store,sources,tools,original);var export=app.Host.Execute(exportRequest,token);VerilogDocument? validation=null,comparison=null;string status=export.Schema=="chdl.verilog.receipt.v1"?"Exported":export.Data.GetProperty("status").GetString()!;
            if(export.Schema=="chdl.verilog.receipt.v1")
            {
                if(original.Outcome!="Completed"||!original.GoalSatisfied){comparison=app.Host.Execute(VerilogComparer.CreateRequest(original,export.Identity),token);status=comparison.Data.GetProperty("status").GetString()!;}
                else
                {
                    var node=JsonNode.Parse(exportRequest.Json)!.AsObject();node["operation"]="validate";node["artifactId"]=export.Identity;node["toolProfileHash"]=VerilogToolProfile.Identity;validation=app.Host.Execute(VerilogWire.Parse(node.ToJsonString(),token),token);status=validation.Data.GetProperty("status").GetString()!;
                    if(status=="Validated"){comparison=app.Host.Execute(VerilogComparer.CreateRequest(original,export.Identity),token);status=comparison.Data.GetProperty("status").GetString()!;}
                }
            }
            return VerilogApplicationWire.Create(new{schema="chdl.verilog.workflow.v1",profile=VerilogWire.Profile,caseId,original=original.Original,nativeOutcome=original.Outcome,nativeGoalSatisfied=original.GoalSatisfied,export=export.Data,validation=validation?.Data,comparison=comparison?.Data,status},cap);
        }
        catch(VerilogAdmissionException e)when(e.Status==VerilogStatus.Canceled&&!cancellationToken.IsCancellationRequested){return VerilogLocalApplication.Failure(exportRequest,VerilogStatus.TimedOut,"WorkflowDeadline","The complete explicit workflow exceeded its selected deadline.").Data;}
        catch(OperationCanceledException){return VerilogLocalApplication.Failure(exportRequest,cancellationToken.IsCancellationRequested?VerilogStatus.Canceled:VerilogStatus.TimedOut,"WorkflowStopped","The explicit workflow was canceled or exceeded its deadline.").Data;}
    }
    /// <summary>Execute an explicit authored plan and publish complete bounded comparison evidence.</summary>
    public static JsonElement RunAuthored(string modelName,JsonElement plan,string evidenceDirectory,
        VerilogSourceFactory sources,VerilogArtifactStore store,VerilogToolOptions tools,
        JsonElement? limits=null,CancellationToken cancellationToken=default)
    {
        var request=sources.CreateRequest(modelName,selectedLimits:limits);
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(request.Data.GetProperty("configuration").GetProperty("limits").GetProperty("maxOperationMilliseconds").GetInt32());
        var token=deadline.Token;
        try
        {
            var original=new VerilogNativeRunner(sources).RunAuthored(modelName,plan,limits,token);
            var owned=store.Export(original.ExportRequest,token);
            var compare=VerilogComparer.CreateRequest(original,owned.Receipt.Identity);
            var result=new VerilogComparer(store,sources,tools).CompareToEvidence(compare,original,evidenceDirectory,token);
            if(deadline.IsCancellationRequested&&!cancellationToken.IsCancellationRequested&&result.GetProperty("status").GetString()=="Canceled")
                return VerilogLocalApplication.Failure(compare,VerilogStatus.TimedOut,"WorkflowDeadline","The complete authored workflow exceeded its deadline.").Data;
            return result;
        }
        catch(OperationCanceledException)
        {
            return VerilogLocalApplication.Failure(request,cancellationToken.IsCancellationRequested?VerilogStatus.Canceled:VerilogStatus.TimedOut,
                "WorkflowStopped","The authored workflow stopped before completion.").Data;
        }
    }

}
