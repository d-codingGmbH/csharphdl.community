using System.Text.Json;
using System.Text.Json.Nodes;
using CSharpHDL.Vhdl.Artifacts;
using CSharpHDL.Vhdl.Comparison;
using CSharpHDL.Vhdl.Source;
using CSharpHDL.Vhdl.Tools;

namespace CSharpHDL.Vhdl.Application;

public static class VhdlWorkflow
{
    /// <summary>Explicit single fixed case. Original native completion precedes export and is never rerun by compare.</summary>
    public static JsonElement Run(string caseId,VhdlSourceFactory sources,VhdlArtifactStore store,VhdlToolOptions tools,JsonElement? limits=null,CancellationToken cancellationToken=default)
    {
        var exportRequest=sources.CreateRequest(VhdlComparisonCases.ModelName(caseId),selectedLimits:limits);int cap=exportRequest.Data.GetProperty("configuration").GetProperty("limits").GetProperty("maxReportBytes").GetInt32();
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);deadline.CancelAfter(exportRequest.Data.GetProperty("configuration").GetProperty("limits").GetProperty("maxOperationMilliseconds").GetInt32());var token=deadline.Token;
        try
        {
            var original=new VhdlNativeRunner(sources).Run(caseId,limits,token);var app=new VhdlLocalApplication(store,sources,tools,original);var export=app.Host.Execute(exportRequest,token);VhdlDocument? validation=null,comparison=null;string status=export.Schema=="chdl.vhdl.receipt.v1"?"Exported":export.Data.GetProperty("status").GetString()!;
            if(export.Schema=="chdl.vhdl.receipt.v1")
            {
                if(original.Outcome!="Completed"||!original.GoalSatisfied){comparison=app.Host.Execute(VhdlComparer.CreateRequest(original,export.Identity),token);status=comparison.Data.GetProperty("status").GetString()!;}
                else
                {
                    var node=JsonNode.Parse(exportRequest.Json)!.AsObject();node["operation"]="validate";node["artifactId"]=export.Identity;node["toolProfileHash"]=VhdlToolProfile.Identity;validation=app.Host.Execute(VhdlWire.Parse(node.ToJsonString(),token),token);status=validation.Data.GetProperty("status").GetString()!;
                    if(status=="Validated"){comparison=app.Host.Execute(VhdlComparer.CreateRequest(original,export.Identity),token);status=comparison.Data.GetProperty("status").GetString()!;}
                }
            }
            return VhdlApplicationWire.Create(new{schema="chdl.vhdl.workflow.v1",profile=VhdlWire.Profile,caseId,original=original.Original,nativeOutcome=original.Outcome,nativeGoalSatisfied=original.GoalSatisfied,export=export.Data,validation=validation?.Data,comparison=comparison?.Data,status},cap);
        }
        catch(VhdlAdmissionException e)when(e.Status==VhdlStatus.Canceled&&!cancellationToken.IsCancellationRequested){return VhdlLocalApplication.Failure(exportRequest,VhdlStatus.TimedOut,"WorkflowDeadline","The complete explicit workflow exceeded its selected deadline.").Data;}
        catch(VhdlContractException e)when(e.Status==VhdlStatus.Canceled&&!cancellationToken.IsCancellationRequested){return VhdlLocalApplication.Failure(exportRequest,VhdlStatus.TimedOut,"WorkflowDeadline","The complete explicit workflow exceeded its selected deadline.").Data;}
        catch(OperationCanceledException){return VhdlLocalApplication.Failure(exportRequest,cancellationToken.IsCancellationRequested?VhdlStatus.Canceled:VhdlStatus.TimedOut,"WorkflowStopped","The explicit workflow was canceled or exceeded its deadline.").Data;}
    }
    /// <summary>Execute an explicit authored plan and publish complete bounded comparison evidence.</summary>
    public static JsonElement RunAuthored(string modelName,JsonElement plan,string evidenceDirectory,
        VhdlSourceFactory sources,VhdlArtifactStore store,VhdlToolOptions tools,
        JsonElement? limits=null,CancellationToken cancellationToken=default)
    {
        var request=sources.CreateRequest(modelName,selectedLimits:limits);
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(request.Data.GetProperty("configuration").GetProperty("limits").GetProperty("maxOperationMilliseconds").GetInt32());
        var token=deadline.Token;
        try
        {
            var original=new VhdlNativeRunner(sources).RunAuthored(modelName,plan,limits,token);
            var owned=store.Export(original.ExportRequest,token);
            var compare=VhdlComparer.CreateRequest(original,owned.Receipt.Identity);
            var result=new VhdlComparer(store,sources,tools).CompareToEvidence(compare,original,evidenceDirectory,token);
            if(deadline.IsCancellationRequested&&!cancellationToken.IsCancellationRequested&&result.GetProperty("status").GetString()=="Canceled")
                return VhdlLocalApplication.Failure(compare,VhdlStatus.TimedOut,"WorkflowDeadline","The complete authored workflow exceeded its deadline.").Data;
            return result;
        }
        catch(OperationCanceledException)
        {
            return VhdlLocalApplication.Failure(request,cancellationToken.IsCancellationRequested?VhdlStatus.Canceled:VhdlStatus.TimedOut,
                "WorkflowStopped","The authored workflow stopped before completion.").Data;
        }
    }

}
