using System.Text.Json;
using System.Text.Json.Nodes;
using CSharpHDL.Protocol;
using CSharpHDL.Verilog.Source;

namespace CSharpHDL.Verilog.Artifacts;

/// <summary>Standalone current-source verification. Matching portable data grants no owned publication receipt.</summary>
public static class VerilogBundleReader
{
    public static VerilogEmission Admit(string directory,VerilogDocument request,VerilogSourceFactory sources,CancellationToken cancellationToken=default)
    {
        ArgumentNullException.ThrowIfNull(request);ArgumentNullException.ThrowIfNull(sources);VerilogFileBoundary.RejectLinks(directory);
        var export=ExportRequest(request);var model=sources.Load(export,cancellationToken);var expected=new VerilogEmitter().Emit(model,export,cancellationToken);
        Verify(directory,expected,cancellationToken);sources.Revalidate(model,cancellationToken);return expected;
    }
    internal static VerilogDocument ExportRequest(VerilogDocument request)
    {
        if(request.Schema!="chdl.verilog.request.v1")throw new VerilogContractException("RequestSchema","Validated export-family request required.");
        var node=JsonNode.Parse(request.Json)!.AsObject();node["operation"]="export";node["artifactId"]=null;node["toolProfileHash"]=null;node["comparison"]=null;
        return VerilogWire.Parse(node.ToJsonString());
    }
    internal static void Verify(string directory,VerilogEmission expected,CancellationToken token)
    {
        var allowed=expected.Files.Select(f=>f.Path).Concat(new[]{"map.json","manifest.json","receipt.json"}).ToHashSet(StringComparer.Ordinal);
        int count=0;void Scan(string path,int depth)
        {
            token.ThrowIfCancellationRequested();VerilogFileBoundary.RejectLinks(path);if(depth>8)throw new VerilogContractException("PayloadTree","Owned payload tree exceeds its finite depth.",VerilogStatus.ResourceLimit);
            foreach(string child in Directory.EnumerateFileSystemEntries(path))
            {
                token.ThrowIfCancellationRequested();VerilogFileBoundary.RejectLinks(child);if(++count>256)throw new VerilogContractException("PayloadTree","Owned payload tree exceeds its finite count.",VerilogStatus.ResourceLimit);
                string relative=Path.GetRelativePath(directory,child).Replace(Path.DirectorySeparatorChar,'/');
                if(Directory.Exists(child)){if(!allowed.Any(p=>p.StartsWith(relative+"/",StringComparison.Ordinal)))throw new VerilogContractException("UnknownPayload","Unknown artifact state is preserved for explicit recovery.",VerilogStatus.Incomplete);Scan(child,depth+1);}
                else if(!allowed.Contains(relative))throw new VerilogContractException("UnknownPayload","Unknown artifact state is preserved for explicit recovery.",VerilogStatus.Incomplete);
            }
        }
        Scan(directory,0);
        foreach(var file in expected.Files)
            if(!VerilogFileBoundary.Read(Path.Combine(directory,file.Path),1048576,token).AsSpan().SequenceEqual(file.GetBytes()))throw new VerilogContractException("VerilogIntegrity","Generated RTL differs from exact current-source reconstruction.",VerilogStatus.IntegrityMismatch);
        foreach(var item in new[]{("map.json",expected.Map), ("manifest.json",expected.Manifest)})
        {
            byte[] bytes=VerilogFileBoundary.Read(Path.Combine(directory,item.Item1),item.Item2.Schema=="chdl.verilog.map.v1"?1048576:65536,token);var actual=VerilogWire.Parse(bytes,token);
            if(actual.Schema!=item.Item2.Schema||actual.Identity!=item.Item2.Identity||!bytes.AsSpan().SequenceEqual(VerilogFileBoundary.Utf8(item.Item2.Json)))
                throw new VerilogContractException("BundleIntegrity","Source map/manifest differs from exact current-source reconstruction.",VerilogStatus.IntegrityMismatch);
        }
    }
}
