using System.Text.Json;
using System.Text.Json.Nodes;
using CSharpHDL.Protocol;
using CSharpHDL.Vhdl.Source;

namespace CSharpHDL.Vhdl.Artifacts;

/// <summary>Standalone current-source verification. Matching portable data grants no owned publication receipt.</summary>
public static class VhdlBundleReader
{
    public static VhdlEmission Admit(string directory,VhdlDocument request,VhdlSourceFactory sources,CancellationToken cancellationToken=default)
    {
        ArgumentNullException.ThrowIfNull(request);ArgumentNullException.ThrowIfNull(sources);VhdlFileBoundary.RejectLinks(directory);
        var export=ExportRequest(request);var model=sources.Load(export,cancellationToken);var expected=new VhdlEmitter().Emit(model,export,cancellationToken);
        Verify(directory,expected,cancellationToken);sources.Revalidate(model,cancellationToken);return expected;
    }
    internal static VhdlDocument ExportRequest(VhdlDocument request)
    {
        if(request.Schema!="chdl.vhdl.request.v1")throw new VhdlContractException("RequestSchema","Validated export-family request required.");
        var node=JsonNode.Parse(request.Json)!.AsObject();node["operation"]="export";node["artifactId"]=null;node["toolProfileHash"]=null;node["comparison"]=null;
        return VhdlWire.Parse(node.ToJsonString());
    }
    internal static void Verify(string directory,VhdlEmission expected,CancellationToken token)
    {
        var allowed=expected.Files.Select(f=>f.Path).Concat(new[]{"map.json","manifest.json","receipt.json"}).ToHashSet(StringComparer.Ordinal);
        int count=0;void Scan(string path,int depth)
        {
            token.ThrowIfCancellationRequested();VhdlFileBoundary.RejectLinks(path);if(depth>8)throw new VhdlContractException("PayloadTree","Owned payload tree exceeds its finite depth.",VhdlStatus.ResourceLimit);
            foreach(string child in Directory.EnumerateFileSystemEntries(path))
            {
                token.ThrowIfCancellationRequested();VhdlFileBoundary.RejectLinks(child);if(++count>256)throw new VhdlContractException("PayloadTree","Owned payload tree exceeds its finite count.",VhdlStatus.ResourceLimit);
                string relative=Path.GetRelativePath(directory,child).Replace(Path.DirectorySeparatorChar,'/');
                if(Directory.Exists(child)){if(!allowed.Any(p=>p.StartsWith(relative+"/",StringComparison.Ordinal)))throw new VhdlContractException("UnknownPayload","Unknown artifact state is preserved for explicit recovery.",VhdlStatus.Incomplete);Scan(child,depth+1);}
                else if(!allowed.Contains(relative))throw new VhdlContractException("UnknownPayload","Unknown artifact state is preserved for explicit recovery.",VhdlStatus.Incomplete);
            }
        }
        Scan(directory,0);
        foreach(var file in expected.Files)
            if(!VhdlFileBoundary.Read(Path.Combine(directory,file.Path),1048576,token).AsSpan().SequenceEqual(file.GetBytes()))throw new VhdlContractException("VhdlIntegrity","Generated RTL differs from exact current-source reconstruction.",VhdlStatus.IntegrityMismatch);
        foreach(var item in new[]{("map.json",expected.Map), ("manifest.json",expected.Manifest)})
        {
            byte[] bytes=VhdlFileBoundary.Read(Path.Combine(directory,item.Item1),item.Item2.Schema=="chdl.vhdl.map.v1"?1048576:65536,token);var actual=VhdlWire.Parse(bytes,token);
            if(actual.Schema!=item.Item2.Schema||actual.Identity!=item.Item2.Identity||!bytes.AsSpan().SequenceEqual(VhdlFileBoundary.Utf8(item.Item2.Json)))
                throw new VhdlContractException("BundleIntegrity","Source map/manifest differs from exact current-source reconstruction.",VhdlStatus.IntegrityMismatch);
        }
    }
}
