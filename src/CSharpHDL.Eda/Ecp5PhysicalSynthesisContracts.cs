using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Protocol;

namespace CSharpHDL.Eda;

/// <summary>Declared UTF-8 data, never a local path or execution authority.</summary>
public sealed record Ecp5PhysicalSidecar(string Role,string LogicalPath,string Content);
public sealed record Ecp5PhysicalMaterial(string Role,string LogicalPath,string Content,string Sha256,long Bytes);
public sealed record Ecp5PhysicalToolBinding(string Id,string LogicalRoot,string RelativePath,string Version,string Sha256);
public sealed record Ecp5PhysicalResourceBinding(string Id,string LogicalRoot,string RelativePath,string Sha256,long Bytes);
/// <summary>Public content descriptor only; the trusted registration separately owns and revalidates actual paths.</summary>
public sealed record Ecp5PhysicalRegistrationDescriptor(string Identity,string RuntimeClosureHash,string ManagedClosureHash,
    IReadOnlyList<Ecp5PhysicalToolBinding> Tools,IReadOnlyList<Ecp5PhysicalResourceBinding> Resources);

public sealed record Ecp5PhysicalSynthesisInput(string RequestJson,HardwareModel CurrentModel,
    IReadOnlyDictionary<string,IrSourceFile> CurrentSources,IReadOnlyDictionary<string,string> RawSourceHashes,
    IReadOnlyList<Ecp5PhysicalSidecar> Sidecars);

public sealed class Ecp5PhysicalSynthesisException(string code,string location,string message):Exception(message)
{public string Code{get;}=code;public string Location{get;}=location;}

/// <summary>Separate full-reference planning family. Material is not silently embedded into an old fixture plan.
/// The descriptor binds every material's exact role/path/raw hash/bytes; both wire and material copies are charged.</summary>
public sealed class Ecp5PhysicalSynthesisDocument
{
    internal Ecp5PhysicalSynthesisDocument(JsonElement data,IEnumerable<Ecp5PhysicalMaterial> files)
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
