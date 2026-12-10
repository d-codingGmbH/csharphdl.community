using System.Text;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Protocol;

namespace CSharpHDL.Vhdl;

public static partial class VhdlResolvedLogicWire
{
    // Reconstruct facts from complete IR after self-integrity succeeds. A
    // re-sealed caller document still cannot choose owners/types/source policy.
    private static void ValidatePlan(JsonElement value,VhdlExportEnvelope envelope,CancellationToken token)
    {
        var shape=value.GetProperty("structure");
        Fields(shape,"profile nativeCanonicalIr entity architecture library clockId files valueProjection scheduler storage processes combinationalOrder clockDomains processDomains resolutionCatalog boundaries");
        string canonical=shape.GetProperty("nativeCanonicalIr").GetString()!;
        if(Encoding.UTF8.GetByteCount(canonical)>envelope.MaxModelBytes)throw Error("ModelBytes",$"{envelope.Profile} canonical plan IR exceeds the fixed {envelope.MaxModelBytes}-byte cap.",VhdlStatus.ResourceLimit);
        var model=CanonicalIr.Deserialize(canonical,token);Native(model,envelope,token);
        if(!Same(ModelIdentity(model,envelope,token),value.GetProperty("identity").GetProperty("model")))throw Error("ModelIdentity","Plan differs from its complete native IR.",VhdlStatus.IntegrityMismatch);
        var root=model.Instances.Single(i=>i.Instance==model.Root);
        string entity="m_"+VhdlNames.Stem(root.Key.Split('.').Last())+"_"+model.Id;
        if(shape.GetProperty("profile").GetString()!=envelope.Profile||shape.GetProperty("entity").GetString()!=entity||shape.GetProperty("architecture").GetString()!="rtl"||shape.GetProperty("library").GetString()!="chdl_work"||
           shape.GetProperty("valueProjection").GetString()!="Logic4Scalar_NewBinary2AndStdLogic9Vectors"||shape.GetProperty("scheduler").GetString()!="DriverCommonOldBank_IEEEFixedSlotSnapshot_SinkCommonPostDriverBank_DeferredPublication")throw Error("PlanProjection","Exact selected M31 projection required.");
        if(!Same(shape.GetProperty("files"),Data(new[]{VhdlHelpers.File.Path,VhdlStructuredHelpers.File.Path,VhdlResolvedLogicHelpers.File.Path,"rtl/"+entity+".vhd"})))throw Error("PlanFiles","Exact helper/root closure required.");
        if(value.GetProperty("storageCount").GetInt32()!=model.Storage.Count||value.GetProperty("processCount").GetInt32()!=model.Processes.Count)throw Error("PlanCount","Plan counts differ from complete IR.");
        var incoming=model.Connections.ToDictionary(c=>c.To,c=>c.From,StringComparer.Ordinal);var canonicalIds=new Dictionary<string,string>(StringComparer.Ordinal);var cells=model.Storage.ToDictionary(s=>s.Id,StringComparer.Ordinal);
        foreach(var s in model.Storage){string id=s.Id;int count=0;while(incoming.TryGetValue(id,out var from)){token.ThrowIfCancellationRequested();if(++count>model.Storage.Count)throw Error("AliasCycle","Native alias cycle.");id=from;}canonicalIds.Add(s.Id,id);}
        var owners=new Dictionary<string,IrProcess>(StringComparer.Ordinal);
        foreach(var p in model.Processes)foreach(var s in VhdlResolvedLogicBackend.Statements(p.Body).Where(s=>s.Kind is IrStatementKind.Drive or IrStatementKind.Next or IrStatementKind.Release))owners[canonicalIds[s.Target!]]=p;
        var storage=Data(model.Storage.OrderBy(s=>s.Id,StringComparer.Ordinal).Select(s=>{
            var cell=cells[canonicalIds[s.Id]];var owner=owners.GetValueOrDefault(cell.Id);string kind=cell.Kind==IrStorageKind.Resolved?VhdlCellOwner.Resolver.ToString():cell.Kind==IrStorageKind.Input?VhdlCellOwner.ExternalInput.ToString():owner is null?VhdlCellOwner.Unwritten.ToString():owner.Kind==IrProcessKind.Clocked?VhdlCellOwner.Clocked.ToString():VhdlCellOwner.Combinational.ToString();
            return new {elementId=s.Id,canonicalCellId=cell.Id,name=VhdlNames.For("v",s),valueName=cell.Instance==model.Root&&cell.Kind==IrStorageKind.Output?"o_"+cell.Id:VhdlNames.For("v",cell),type=VhdlResolvedLogicBackend.Type(s.Type),port=s.Instance==model.Root&&s.Kind==IrStorageKind.Input?"Input":s.Instance==model.Root&&s.Kind==IrStorageKind.Output?"Output":"Internal",owner=kind,ownerId=owner?.Id};
        }));
        if(!Same(storage,shape.GetProperty("storage")))throw Error("PlanStorage","Owners, canonical bindings and types must match actual native storage.",VhdlStatus.IntegrityMismatch);
        if(!Same(Data(model.Processes.Select(p=>p.Id).Order(StringComparer.Ordinal)),shape.GetProperty("processes"))||!Same(ClockCatalog(model),shape.GetProperty("clockDomains"))||!Same(ProcessDomains(model),shape.GetProperty("processDomains"))||!Same(ResolutionCatalog(model),shape.GetProperty("resolutionCatalog"))||!Same(BoundaryCatalog(model),shape.GetProperty("boundaries")))throw Error("PlanCatalog","Full source/owner/domain/boundary facts must match actual IR.",VhdlStatus.IntegrityMismatch);
        var clocks=model.Processes.Where(p=>p.Kind==IrProcessKind.Clocked).Select(p=>canonicalIds[p.Clock!]).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if(!Same(Data(clocks.Length==1?clocks[0]:null),shape.GetProperty("clockId")))throw Error("PlanClock","Actual canonical root clock identity required.");
        long work=0;var order=VhdlResolvedLogicBackend.CombinationalOrder(model,canonicalIds,amount=>{token.ThrowIfCancellationRequested();if(amount>2000000-work)throw Error("PlanWork","Finite complete plan derivation budget exceeded.",VhdlStatus.ResourceLimit);work+=amount;});
        if(!Same(Data(order),shape.GetProperty("combinationalOrder")))throw Error("PlanOrder","The declared order must equal the actual complete native DAG.",VhdlStatus.IntegrityMismatch);
    }
}
