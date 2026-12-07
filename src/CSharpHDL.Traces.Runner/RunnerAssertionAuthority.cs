using System.Text;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Protocol;
using CSharpHDL.Runner;
using CSharpHDL.Runner.Cases;
using CSharpHDL.Runner.Models;
using CSharpHDL.Runner.Worker;
using CSharpHDL.Runtime;
using CSharpHDL.Traces.Capture;

namespace CSharpHDL.Traces.Runner;

/// <summary>Original owned M06 facts + compiled check metadata + admitted source data. Never opens a native session.</summary>
public sealed class RunnerAssertionAuthority : ITraceAssertionAuthority
{
    private readonly LocalRunnerOptions options;
    private readonly string sourceRoot;
    public RunnerAssertionAuthority(LocalRunnerOptions options,string? currentSourceRoot=null)
    {
        this.options=options??throw new ArgumentNullException(nameof(options));sourceRoot=Path.GetFullPath(currentSourceRoot??options.SourceRoot);
        if(!Path.IsPathFullyQualified(currentSourceRoot??options.SourceRoot))throw new ArgumentException("Trusted absolute current source resource required.");
    }
    public TraceAssertionOrigin Read(TraceRunKey key,string assertionId,TraceInspectionMode sourceMode,int maxExcerptUtf16,CancellationToken cancellationToken=default)
    {
        if(!Enum.IsDefined(sourceMode)||maxExcerptUtf16 is <0 or >512)throw new TraceContractException("ContextConfiguration","Finite explicit source mode/excerpt required.");
        cancellationToken.ThrowIfCancellationRequested();TraceFileBoundary.RejectLinks(options.StoreRoot);
        try
        {
            var controller=LocalRunnerController.OpenExisting(options);
            string query=JsonSerializer.Serialize(new {schema="chdl.runner.request.v1",operation="result",runId=key.RunId.ToString("D"),attemptId=key.AttemptId.ToString("D"),requestIdentity=key.RequestIdentity});
            var owned=controller.InspectTerminal(query);var result=owned.Reply.Document.Data;var inputs=owned.Reply.CapturedInputs!.Data;
            var registry=options.EnableM07Cases?TraceCases.Register(new RunnerTraceAuthority.GuardedSources(sourceRoot)):BuiltInRunnerCases.Register(RunnerRegistry.BuiltIn,new RunnerTraceAuthority.GuardedSources(sourceRoot));
            var resolved=registry.ResolveRequiredCheck(owned.Request,assertionId);var definition=resolved.GetProperty("definition");
            if(result.GetProperty("checkPlanIdentity").GetString()!=resolved.GetProperty("checkPlanIdentity").GetString() || inputs.GetProperty("checkPlanIdentity").GetString()!=resolved.GetProperty("checkPlanIdentity").GetString())
                throw new TraceContractException("AssertionPlan","Original immutable check-plan identity differs from registered original authority.",TraceOperationResult.ForeignContext);
            var facts=result.GetProperty("assertions").EnumerateArray().Where(a=>a.GetProperty("id").GetString()==assertionId).ToArray();
            JsonElement fact;string factOrigin;
            if(facts.Length==1){fact=facts[0];factOrigin="OriginalRecord";}
            else if(facts.Length==0&&result.GetProperty("unevaluatedAssertionIds").EnumerateArray().Any(id=>id.GetString()==assertionId))
            {
                fact=CanonicalJson.Parse(JsonSerializer.Serialize(new {id=assertionId,kind=definition.GetProperty("kind"),status="Unevaluated",expected=definition.GetProperty("expected"),actual=(object?)null,reason="OriginalUnevaluatedSet"}));factOrigin="OriginalUnevaluatedSet";
            }
            else throw new TraceContractException("AssertionNotFound","Original required assertion identity is not unique or present in the original unevaluated set.",TraceOperationResult.NotFound);
            if(fact.GetProperty("kind").GetString()!=definition.GetProperty("kind").GetString() || CanonicalJson.Canonical(fact.GetProperty("expected"))!=CanonicalJson.Canonical(definition.GetProperty("expected")))
                throw new TraceContractException("AssertionGoal","Original expected value/kind differs from its immutable registered goal.",TraceOperationResult.ForeignContext);
            LoadedModel model;
            if(sourceMode==TraceInspectionMode.CurrentCatalogVerified)
            {
                var prepared=registry.PrepareTrustedCase(owned.Request,cancellationToken);
                model=RuntimeLoader.Load(prepared.Descriptor,prepared.CurrentSources,owned.Request.Limits.ToNativeLimits(),cancellationToken);
            }
            else
            {
                string hash=owned.Request.Data.GetProperty("expectedContext").GetProperty("contentHash").GetString()!;
                var descriptor=RunnerModelData.All.SingleOrDefault(d=>d.ContentHash==hash)??throw new TraceContractException("DescriptorUnavailable","Original compiled descriptor is unavailable.",TraceOperationResult.Unavailable);
                model=RuntimeLoader.LoadFrozen(descriptor,owned.Request.Limits.ToNativeLimits(),cancellationToken);
            }
            var expectedContext=result.GetProperty("context");
            if(model.ModelId!=expectedContext.GetProperty("modelId").GetString() || model.ContentHash!=expectedContext.GetProperty("contentHash").GetString() || model.Model.Profile.ContractHash!=expectedContext.GetProperty("nativeDigest").GetString())
                throw new TraceContractException("AssertionDesign","Original registered design/native identity differs.",TraceOperationResult.ForeignContext);
            var select=definition.GetProperty("selector");
            var storages=model.Model.Storage.Where(s=>s.Instance==select.GetProperty("instance").GetString()&&s.Key.EndsWith("."+select.GetProperty("storage").GetString(),StringComparison.Ordinal)).ToArray();
            if(storages.Length!=1)throw new TraceContractException("AssertionSelector","Original selector cannot resolve uniquely in the bound design.",TraceOperationResult.Incomplete);
            var storage=storages[0];var instance=model.Identity.Instances.Single(i=>i.Instance==storage.Instance);var binding=model.Bindings[storage.Id];
            var source=model.Model.Sources.Single(s=>s.Path==storage.Source.Path);
            var span=new {path=storage.Source.Path,hash=storage.Source.Hash,sourceUtf16Length=source.Utf16Length,start=storage.Source.Start,length=storage.Source.Length};
            var signal=CanonicalJson.Parse(JsonSerializer.Serialize(new {storageId=storage.Id,instanceId=instance.Id,instancePath=storage.Instance,key=storage.Key,canonicalCellId=binding.CanonicalId,
                type=new {width=storage.Type.Width,signed=storage.Type.Signed,domain=storage.Type.Domain.ToString()},source=span,ownerKind=binding.OwnerKind.ToString(),ownerId=binding.OwnerId}));
            var selector=CanonicalJson.Parse(JsonSerializer.Serialize(new {time=select.GetProperty("time"),delta=select.GetProperty("delta"),phase=select.GetProperty("phase"),storageId=storage.Id,instanceId=instance.Id,instancePath=storage.Instance}));
            if(fact.GetProperty("actual").ValueKind==JsonValueKind.Object)
            {
                var actual=fact.GetProperty("actual");var actualSource=actual.GetProperty("source");
                if(actual.GetProperty("modelId").GetString()!=model.ModelId || actual.GetProperty("contentHash").GetString()!=model.ContentHash || actual.GetProperty("storageId").GetString()!=storage.Id || actual.GetProperty("instance").GetString()!=storage.Instance ||
                    actual.GetProperty("time").GetString()!=select.GetProperty("time").GetString() || actual.GetProperty("delta").GetInt32()!=select.GetProperty("delta").GetInt32() || actual.GetProperty("phase").GetString()!=select.GetProperty("phase").GetString() ||
                    actualSource.GetProperty("path").GetString()!=storage.Source.Path || actualSource.GetProperty("hash").GetString()!=source.Hash || actualSource.GetProperty("start").GetInt32()!=storage.Source.Start || actualSource.GetProperty("length").GetInt32()!=storage.Source.Length || actualSource.GetProperty("utf16Length").GetInt32()!=source.Utf16Length)
                    throw new TraceContractException("AssertionObservation","Original actual fact does not name the exact bound check/design/source/position.",TraceOperationResult.ForeignContext);
            }
            string? excerpt=null;int? excerptStart=null;
            if(sourceMode==TraceInspectionMode.CurrentCatalogVerified&&maxExcerptUtf16>0)
            {
                string text=ReadExactSource(sourceRoot,source,cancellationToken);int start=Math.Max(0,storage.Source.Start-Math.Max(0,(maxExcerptUtf16-storage.Source.Length)/2));
                if(start>0&&start<text.Length&&char.IsLowSurrogate(text[start])&&char.IsHighSurrogate(text[start-1]))start++;
                int end=Math.Min(text.Length,start+maxExcerptUtf16);if(end>start&&end<text.Length&&char.IsHighSurrogate(text[end-1])&&char.IsLowSurrogate(text[end]))end--;
                excerpt=text[start..end];excerptStart=start;
            }
            cancellationToken.ThrowIfCancellationRequested();
            return new(owned.OwnerId,key,owned.Identity,result,inputs,definition,resolved.GetProperty("assumptions"),resolved.GetProperty("completion").GetString()!,fact,factOrigin,signal,selector,sourceMode==TraceInspectionMode.CurrentCatalogVerified?"CurrentDesignVerified":"FrozenDesignBound",excerpt,excerptStart);
        }
        catch(RunnerContractException e){throw new TraceContractException(e.Code,"Original assertion authority rejected: "+e.Message,e.Code switch {"AssertionNotFound"=>TraceOperationResult.NotFound,"InvalidSource" or "StaleContext"=>TraceOperationResult.Stale,"ResourceLimit" or "PayloadLimit"=>TraceOperationResult.ResourceLimit,"OwnershipLost" or "Conflict"=>TraceOperationResult.ForeignContext,_=>TraceOperationResult.Unavailable});}
        catch(RuntimeException e){throw new TraceContractException(e.Diagnostic.Code??"SourceAdmission","Original design/source metadata admission failed.",e.Failure==RuntimeFailure.ResourceLimit?TraceOperationResult.ResourceLimit:TraceOperationResult.Stale);}
        catch(IOException){throw new TraceContractException("OriginalUnavailable","Original assertion/source bytes are unavailable.",TraceOperationResult.Unavailable);}
    }
    private static string ReadExactSource(string root,IrSourceFile source,CancellationToken token)
    {
        string path=Path.Combine(root,source.Path);TraceFileBoundary.RejectLinks(path);
        using var stream=File.OpenRead(path);using var bytes=new MemoryStream();byte[] buffer=new byte[8192];int n;
        while((n=stream.Read(buffer))>0){token.ThrowIfCancellationRequested();if(n>1048576-bytes.Length)throw new TraceContractException("SourceBudget","Source file exceeds its finite UTF-8 budget.",TraceOperationResult.ResourceLimit);bytes.Write(buffer,0,n);}
        byte[] data=bytes.ToArray();int bom=data.AsSpan().StartsWith(new byte[]{239,187,191})?3:0;string text=new UTF8Encoding(false,true).GetString(data,bom,data.Length-bom);
        TraceFileBoundary.RejectLinks(path);
        if(text.Length!=source.Utf16Length||IrIdentity.Hash(text)!=source.Hash)throw new TraceContractException("SourceStale","Current source changed before the bounded excerpt was read.",TraceOperationResult.Stale);
        return text;
    }
}
