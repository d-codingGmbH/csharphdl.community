using CSharpHDL.Model;

namespace CSharpHDL.Runner.Native;

public static partial class NativeWire
{
    private static object RegistersData(HardwareModel model,IReadOnlyDictionary<string,IrSourceFile> files,CancellationToken token)
    {
        var data=model.RegisterMetadata!;var work=new WireWork(token);work.Add(data.ItemCount);work.Add(data.WorkCount);
        var owners=model.Instances.ToDictionary(i=>i.Instance,i=>i.Id,StringComparer.Ordinal);
        object Row(IrElement row,string origin,params(string Name,object? Value)[] fields)
        {
            work.Add(7+fields.Length);var value=new Dictionary<string,object?>(StringComparer.Ordinal)
            { ["id"]=row.Id,["instanceId"]=owners[row.Instance],["instancePath"]=row.Instance,["declarationKey"]=row.Key,["originId"]=origin,["source"]=SourceJson(row.Source,files)};
            foreach(var field in fields)value.Add(field.Name,field.Value);return value;
        }
        var derived=files.ToDictionary(p=>p.Key,p=>p.Value,StringComparer.Ordinal);
        foreach(var artifact in data.Artifacts){work.Add(1);derived[artifact.RelativePath]=IrSourceFile.FromText(artifact.RelativePath,artifact.Utf8Content);}
        return new
        {
            version=NativeModelMetadata.RegistersVersion,limits=data.Limits,
            banks=data.Banks.OrderBy(b=>b.Id,StringComparer.Ordinal).Select(b=>Row(b,b.OriginId,
                ("busProfile",b.BusProfile),("clockId",b.ClockId),("resetId",b.ResetId),("requestValidId",b.RequestValidId),("requestReadyId",b.RequestReadyId),
                ("requestWriteId",b.RequestWriteId),("addressId",b.AddressId),("writeDataId",b.WriteDataId),("writeStrobesId",b.WriteStrobesId),
                ("responseValidId",b.ResponseValidId),("responseReadyId",b.ResponseReadyId),("readDataId",b.ReadDataId),("errorId",b.ErrorId),
                ("wordIds",b.WordIds),("artifactIds",b.ArtifactIds),("contractId",b.ContractId))).ToArray(),
            words=data.Words.OrderBy(w=>w.Id,StringComparer.Ordinal).Select(w=>Row(w,w.OriginId,("bankId",w.BankId),("byteOffset",w.ByteOffset),("width",w.Width),
                ("access",w.Access.ToString()),("resetBits",w.ResetBits),("writeMask",w.WriteMask),("maximum",w.Maximum),("valueId",w.ValueId),
                ("backingStorageId",w.BackingStorageId),("hardwareSetId",w.HardwareSetId),("readDataId",w.ReadDataId),("readValidId",w.ReadValidId),
                ("readPopId",w.ReadPopId),("writeReadyId",w.WriteReadyId),("writePushId",w.WritePushId),("writeDataId",w.WriteDataId),("contractWordIndex",w.ContractWordIndex))).ToArray(),
            artifacts=data.Artifacts.OrderBy(a=>a.Id,StringComparer.Ordinal).Select(a=>Row(a,a.OriginId,("role",a.Role),("relativePath",a.RelativePath),
                ("utf8Content",a.Utf8Content),("sha256",a.Sha256),("utf8ByteLength",a.Utf8ByteLength),("declarationKeys",a.DeclarationKeys),
                ("spans",a.Spans.Select(s=>{work.Add(1);return new{elementId=s.ElementId,declarationKey=s.DeclarationKey,declarationSource=SourceJson(s.DeclarationSource,derived),generatedSource=SourceJson(s.GeneratedSource,derived),role=s.Role};}).ToArray()))).ToArray(),
            contracts=data.Contracts.OrderBy(c=>c.Id,StringComparer.Ordinal).Select(c=>Row(c,c.OriginId,("bankId",c.BankId),("canonicalProjectionJson",c.CanonicalProjectionJson),
                ("sha256",c.Sha256),("wordIds",c.WordIds),("firstOffset",c.FirstOffset),("wordBits",c.WordBits),("wordEncoding",NativeRegisterContract.WordEncoding))).ToArray()
        };
    }
}
