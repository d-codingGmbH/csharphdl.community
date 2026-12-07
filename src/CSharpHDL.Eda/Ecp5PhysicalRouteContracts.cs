using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Protocol;

namespace CSharpHDL.Eda;

/// <summary>Public identities only. Actual paths and execution authority belong to a trusted registration.</summary>
public sealed record Ecp5PhysicalRouteRegistrationDescriptor(string Identity,string RuntimeClosureHash,string ManagedClosureHash,
    IReadOnlyList<Ecp5PhysicalToolBinding> Tools,IReadOnlyList<Ecp5PhysicalResourceBinding> Resources);

public sealed record Ecp5PhysicalRouteInput(string RequestJson,HardwareModel CurrentModel,
    IReadOnlyDictionary<string,IrSourceFile> CurrentSources,IReadOnlyDictionary<string,string> RawSourceHashes,
    IReadOnlyList<Ecp5PhysicalSidecar> Sidecars);

public sealed class Ecp5PhysicalRouteException(string code,string location,string message):Exception(message)
{public string Code{get;}=code;public string Location{get;}=location;}

/// <summary>A passive full-reference route plan. Raw material is separately owned and accounted, never inline authority.</summary>
public sealed class Ecp5PhysicalRouteDocument
{
    internal Ecp5PhysicalRouteDocument(JsonElement data,IEnumerable<Ecp5PhysicalMaterial> files)
    {
        Data=data.Clone();Identity=CanonicalJson.Hash(Data,"recordIntegrity");
        Files=new ReadOnlyCollection<Ecp5PhysicalMaterial>(files.ToArray());
        WireBytes=Encoding.UTF8.GetByteCount(Data.GetRawText());MaterializedBytes=Files.Sum(f=>f.Bytes);
    }
    public JsonElement Data{get;}
    public string Schema=>Data.GetProperty("schema").GetString()!;
    public string Identity{get;}
    public IReadOnlyList<Ecp5PhysicalMaterial> Files{get;}
    public long WireBytes{get;}
    public long MaterializedBytes{get;}
    public long PlanAndMaterialBytes=>checked(WireBytes+MaterializedBytes);
}
