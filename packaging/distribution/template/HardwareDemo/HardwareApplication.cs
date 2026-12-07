using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CSharpHDL;
using CSharpHDL.Compiler;
using CSharpHDL.Model;
using CSharpHDL.Runner.Native;
using CSharpHDL.ReferenceWorkflows;
using CSharpHDL.Verilog;
using CSharpHDL.Vhdl;
using Microsoft.CodeAnalysis;

namespace HardwareDemo;

/// <summary>Editable application boundary: current source proof, actual native runs and passive exports.</summary>
public sealed class HardwareApplication
{
    private HardwareApplication(ModelDescriptor descriptor,string sourceRoot)
    {
        Descriptor=descriptor;SourceRoot=Path.GetFullPath(sourceRoot);
        Workspace=CurrentHost.Create(descriptor,SourceRoot);Runner=new(Workspace);
    }
    public ModelDescriptor Descriptor{get;}
    public string SourceRoot{get;}
    public NativeSourceWorkspace Workspace{get;}
    public NativeLocalRunner Runner{get;}
    public static HardwareApplication Open(string sourceRoot)
        =>new(CSharpHDL.Generated.ModelCatalog.All.Single(),sourceRoot);

    public static (FunctionalGoals Goals,Func<string,CancellationToken,INativeCurrentModel> Board4,
        Func<CancellationToken,INativeCurrentModel> Board217) BoardInputs(string sourceRoot,CancellationToken token=default)
    {
        // Bind independent source-projected goals before opening a descriptor,
        // compiling a native model, or generating either HDL backend.
        var normal=ReadHardware(sourceRoot,token);
        var four=normal.ToDictionary(p=>p.Key,p=>p.Value,StringComparer.Ordinal);
        const string marker="[MemoryDepth(217)]";
        if(!four.TryGetValue("h/c.cs",out var c)||c.IndexOf(marker,StringComparison.Ordinal)<0||
            c.IndexOf(marker,StringComparison.Ordinal)!=c.LastIndexOf(marker,StringComparison.Ordinal))
            throw new ArgumentException("The fixed CPB217 source selection is required.");
        four["h/c.cs"]=c.Replace(marker,"[MemoryDepth(4)]",StringComparison.Ordinal);
        var goals=Functional.BindGoals(four,normal,token);
        INativeCurrentModel Four(string output,CancellationToken t)
        {
            t.ThrowIfCancellationRequested();
            var files=four.ToDictionary(p=>p.Key,p=>Encoding.UTF8.GetBytes(p.Value),StringComparer.Ordinal);
            string project=ReadText(Path.Combine(CurrentHost.CaptureDirectory,"project-name.txt"),256).Trim();
            if(project!=Path.GetFileName(project)||!project.EndsWith(".csproj",StringComparison.Ordinal))throw new InvalidOperationException("Invalid current project filename.");
            files.Add(project,Encoding.UTF8.GetBytes(ReadText(Path.Combine(sourceRoot,project),1048576)));
            WriteNewDirectory(output,files);
            return CompileCurrent(output,t).Workspace;
        }
        INativeCurrentModel Normal(CancellationToken t){t.ThrowIfCancellationRequested();return Open(sourceRoot).Workspace;}
        return(goals,Four,Normal);
    }

    /// <summary>Compile the actual current originals, including a separately owned wrong-source fixture.
    /// No hardware CLR object is instantiated and no good descriptor is reused for changed source.</summary>
    public static HardwareApplication CompileCurrent(string sourceRoot,CancellationToken token=default)
    {
        var sources=ReadHardware(sourceRoot,token);
        var input=CurrentHost.Compile(sources,token);
        var result=CompilationFrontend.Analyze(input,new ElaborationOptions(profile:"m17-v1"),token);
        if(!result.Success)throw new InvalidOperationException("Current source compilation failed: "+
            string.Join("; ",result.Findings.Select(f=>f.Code+": "+f.Message)));
        var complete=input.AddSyntaxTrees(result.GeneratedSources.Where(s=>s.RelativePath.EndsWith(".cs",StringComparison.Ordinal))
            .Select(s=>Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(s.Text,(Microsoft.CodeAnalysis.CSharp.CSharpParseOptions)input.SyntaxTrees.First().Options,s.RelativePath,Encoding.UTF8,cancellationToken:token)));
        var errors=complete.GetDiagnostics(token).Where(d=>d.Severity==DiagnosticSeverity.Error).ToArray();
        if(errors.Length!=0)throw new InvalidOperationException(string.Join("\n",errors.Select(d=>d.ToString())));
        var named=result.Models.Single();string xml=CanonicalIr.Serialize(named.Model,token);
        return new(new ModelDescriptor(named.Name,xml,IrIdentity.Hash(xml),"m17-frontend-v1"),sourceRoot);
    }
    public static IReadOnlyDictionary<string,string> ReadHardware(string sourceRoot,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        string directory=Path.Combine(Path.GetFullPath(sourceRoot),"h");
        var paths=Directory.EnumerateFiles(directory,"*.cs",SearchOption.TopDirectoryOnly).Take(65).Order(StringComparer.Ordinal).ToArray();
        if(paths.Length is <1 or >64)throw new InvalidOperationException("Expected1..64 local h/*.cs files.");
        var result=new Dictionary<string,string>(StringComparer.Ordinal);long total=0;
        foreach(string path in paths)
        {
            token.ThrowIfCancellationRequested();
            var info=new FileInfo(path);
            if(info.LinkTarget is not null||info.Length>1048576||(total+=info.Length)>16777216)throw new InvalidOperationException("Current source exceeds the finite byte envelope.");
            result.Add("h/"+Path.GetFileName(path),ReadText(path,1048576));
        }
        return result;
    }
    public static string FindSourceRoot()
    {
        string? explicitRoot=Environment.GetEnvironmentVariable("CHDL_R1_SOURCE_ROOT");
        if(!string.IsNullOrWhiteSpace(explicitRoot))return Path.GetFullPath(explicitRoot);
        foreach(string start in new[]{Directory.GetCurrentDirectory(),AppContext.BaseDirectory})
        {
            DirectoryInfo? directory=new(start);
            for(int depth=0;directory is not null&&depth<8;depth++,directory=directory.Parent)
                foreach(string candidate in new[]{directory.FullName,Path.Combine(directory.FullName,"HardwareDemo")})
                    if(File.Exists(Path.Combine(candidate,"HardwareDemo.csproj"))&&Directory.Exists(Path.Combine(candidate,"h")))return candidate;
        }
        throw new InvalidOperationException("Set CHDL_R1_SOURCE_ROOT or pass --source-root with the current application project directory.");
    }
    public NativeReply Run(int edges=8192,IEnumerable<string>? signalIds=null,CancellationToken token=default)
    {
        var plan=Runner.Prepare(token);var model=plan.Model.Model;
        var ids=signalIds?.ToArray()??model.Storage.Where(s=>s.Instance==model.Root&&s.Kind==IrStorageKind.Output).Select(s=>s.Id).ToArray();
        return Runner.Execute(NativeWire.FixedClockRequest(plan.ContextIdentity,edges,ids).Json,token);
    }
    public string RegisterDocumentation(CancellationToken token=default)
    {
        var snapshot=Workspace.Read(token);var model=CanonicalIr.Deserialize(Descriptor.CanonicalIr,token);
        return snapshot.GeneratedBuffers[model.RegisterMetadata.Artifacts.Single(a=>a.Role=="Documentation").RelativePath];
    }
    public IReadOnlyDictionary<string,byte[]> Export(string backend,CancellationToken token=default)
    {
        if(backend is not("both" or "verilog" or "vhdl"))throw new ArgumentException("Backend must be both, verilog or vhdl.");
        var snapshot=Workspace.Read(token);var model=CanonicalIr.Deserialize(Descriptor.CanonicalIr,token);var files=new Dictionary<string,byte[]>(StringComparer.Ordinal);
        void Text(string path,string text)=>files.Add(path,Encoding.UTF8.GetBytes(text));
        if(backend is "both" or "verilog")
        {
            var request=VerilogNativeWire.Request(model);var verified=new VerilogAdmission().AdmitM17(model,snapshot.Sources,request,token);
            var emission=new VerilogEmitter().EmitM17(verified,request,token);
            foreach(var file in emission.Files)files.Add("verilog/"+file.Path,file.GetBytes());
            Text("verilog/map.json",emission.Map.Json);Text("verilog/manifest.json",emission.Manifest.Json);Text("verilog/report.json",VerilogNativeWire.ExportReport(emission).Json);
        }
        if(backend is "both" or "vhdl")
        {
            var request=VhdlNativeWire.Request(model);var verified=new VhdlAdmission().AdmitM17(model,snapshot.Sources,request,token);
            var emission=new VhdlEmitter().EmitM17(verified,request,token);
            foreach(var file in emission.Files)files.Add("vhdl/"+file.Path,file.GetBytes());
            Text("vhdl/map.json",emission.Map.Json);Text("vhdl/manifest.json",emission.Manifest.Json);Text("vhdl/plan.json",verified.Plan.Wire.Json);
            Text("vhdl/report.json",VhdlNativeWire.ExportReport(emission).Json);
        }
        EnsureCurrent(snapshot,Workspace.Read(token));return files;
    }
    public static object WriteNewDirectory(string output,IReadOnlyDictionary<string,byte[]> files)
    {
        string root=Path.GetFullPath(output);
        if(File.Exists(root)||Directory.Exists(root))throw new ArgumentException("Output must be a new owned directory.");
        if(files.Count is <1 or >64||files.Sum(f=>(long)f.Value.Length)>67108864)throw new InvalidOperationException("Output exceeds the finite file/byte envelope.");
        foreach(string name in files.Keys)
            if(name.Length>4096||name.Contains('\\')||Path.IsPathRooted(name)||name.Split('/').Any(p=>p is "" or "." or ".."))throw new ArgumentException("Output path must remain relative to its owned root.");
        Directory.CreateDirectory(root);var rows=new List<object>();
        foreach(var pair in files.OrderBy(p=>p.Key,StringComparer.Ordinal))
        {
            string path=Path.Combine(root,pair.Key);Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using(var stream=new FileStream(path,FileMode.CreateNew,FileAccess.Write))stream.Write(pair.Value);
            byte[] readback=File.ReadAllBytes(path);if(!readback.AsSpan().SequenceEqual(pair.Value))throw new IOException("Artifact readback differs.");
            rows.Add(new{path=pair.Key,bytes=readback.Length,sha256=Convert.ToHexString(SHA256.HashData(readback)).ToLowerInvariant()});
        }
        return new{files=rows};
    }
    public static string ReadText(string path,int maxBytes)
    {
        var info=new FileInfo(path);if(!info.Exists||info.LinkTarget is not null||info.Length>maxBytes)throw new IOException("Input is missing, redirected or oversized.");
        using var stream=File.OpenRead(path);byte[] bytes=new byte[maxBytes+1];int used=0;
        while(used<bytes.Length){int n=stream.Read(bytes,used,bytes.Length-used);if(n==0)break;used+=n;}
        if(used>maxBytes)throw new IOException("Input grew beyond its finite bound.");
        int bom=used>=3&&bytes[0]==239&&bytes[1]==187&&bytes[2]==191?3:0;
        return new UTF8Encoding(false,true).GetString(bytes,bom,used-bom);
    }
    public static void EnsureCurrent(NativeModelSnapshot before,NativeModelSnapshot after)
    {
        if(before.Generation!=after.Generation||before.CurrentContentHash!=after.CurrentContentHash||before.CurrentConfigurationHash!=after.CurrentConfigurationHash||before.SourceProducerFingerprint!=after.SourceProducerFingerprint)
            throw new InvalidOperationException("Current source context changed during artifact creation.");
    }
}
