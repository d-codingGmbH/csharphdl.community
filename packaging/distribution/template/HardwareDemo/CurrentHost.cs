using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CSharpHDL;
using CSharpHDL.Compiler;
using CSharpHDL.Model;
using CSharpHDL.Runner.Native;
using CSharpHDL.Traces;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace HardwareDemo;

public static class CurrentHost
{
    public static NativeSourceWorkspace Create(ModelDescriptor descriptor,string sourceRoot)
    {
        string root=Path.GetFullPath(sourceRoot),current=CaptureDirectory;
        var originals=ReadOriginals();
        return new NativeSourceWorkspace(descriptor,originals,(expected,requested,generation,token)=>
        {
            token.ThrowIfCancellationRequested();var actual=ReadOriginals();
            if(actual.Count!=requested.Count||actual.Any(p=>!requested.TryGetValue(p.Key,out var text)||text!=p.Value))
                throw new NativeContractException("StaleSource","The current source files changed; rebuild and reopen the R1 workspace.",TraceOperationResult.Stale);
            var referenceRows=ReadFiles("References",256);var producerRows=ReadFiles("Producer",4);
            var references=referenceRows.Select(p=>MetadataReference.CreateFromFile(p.Path)).ToArray();
            var defines=ReadLines(Path.Combine(current,"defines.txt"),256);
            var compilation=CSharpCompilation.Create("M17CurrentR1",actual.Select(p=>CSharpSyntaxTree.ParseText(p.Value,
                new CSharpParseOptions(LanguageVersion.CSharp14,preprocessorSymbols:defines),p.Key,Encoding.UTF8,cancellationToken:token)),
                references,new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            var proof=NativeCurrentSources.Revalidate(compilation,expected,token:token);
            // Actual current input bytes, including the loaded independent
            // revalidator, determine producer freshness outside the pure runner.
            string producer=IrIdentity.Hash(JsonSerializer.Serialize(new{profile="m17-v1",language="CSharp14",analysisOutput="Library",defines,
                compiler=FileHash(typeof(CompilationFrontend).Assembly.Location),references=referenceRows.Select(p=>new{p.Name,p.Hash}),
                analyzers=producerRows.Select(p=>new{p.Name,p.Hash})}));
            return new NativeModelSnapshot(expected,actual,proof.GeneratedSources.ToDictionary(s=>s.RelativePath,s=>s.Text,StringComparer.Ordinal),
                proof.Sources,proof.ContentHash,proof.ConfigurationHash,producer,generation);
        });

        Dictionary<string,string> ReadOriginals()
        {
            string project=ReadUtf8(Path.Combine(current,"project-name.txt"),256).Trim();
            if(project!=Path.GetFileName(project)||!project.EndsWith(".csproj",StringComparison.Ordinal)||
                FileHash(Path.Combine(root,project))!=FileHash(Path.Combine(current,"Project.csproj")))
                throw new NativeContractException("StaleConfiguration","The current project differs from its compiled configuration; rebuild it first.",TraceOperationResult.Stale);
            var rows=ReadLines(Path.Combine(current,"sources.txt"),64);if(rows.Length==0)throw new InvalidOperationException("Empty current hardware source inventory.");
            var present=Directory.EnumerateFiles(Path.Combine(root,"h"),"*.cs",SearchOption.TopDirectoryOnly)
                .Take(65).Select(p=>"h/"+Path.GetFileName(p)).Order(StringComparer.Ordinal).ToArray();
            if(!present.SequenceEqual(rows.Order(StringComparer.Ordinal)))
                throw new NativeContractException("StaleSourceInventory","The current hardware source inventory differs; rebuild it first.",TraceOperationResult.Stale);
            var values=new Dictionary<string,string>(StringComparer.Ordinal);long total=0;
            foreach(string name in rows)
            {
                if(!name.StartsWith("h/",StringComparison.Ordinal)||name.Contains('\\')||name.Contains("..",StringComparison.Ordinal)||!name.EndsWith(".cs",StringComparison.Ordinal))
                    throw new InvalidOperationException("Current hardware paths must be project-local h/*.cs files.");
                string path=Path.GetFullPath(Path.Combine(root,name));if(!path.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.Ordinal))throw new InvalidOperationException("Source path escapes its root.");
                var info=new FileInfo(path);if(!info.Exists||info.LinkTarget is not null||info.Length>1_048_576)throw new InvalidOperationException("Current source is missing, redirected or too large.");
                string text=ReadUtf8(path,1_048_576);total+=text.Length;
                if(total>16_777_216||!values.TryAdd(name,text))throw new InvalidOperationException("Current hardware source inventory exceeds its bound or repeats a path.");
            }
            return values;
        }
        (string Name,string Path,string Hash)[] ReadFiles(string folder,int cap)
        {
            string directory=Path.Combine(current,folder);var names=ReadLines(Path.Combine(directory,"manifest.txt"),cap);
            if(names.Length==0||names.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=names.Length)throw new InvalidOperationException("Invalid current compiler file inventory.");
            return names.Order(StringComparer.Ordinal).Select(name=>
            {
                if(name!=Path.GetFileName(name)||name.Contains('\\')||!name.EndsWith(".dll",StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Filename-only DLL entries required.");
                string path=Path.Combine(directory,name);return(name,path,FileHash(path));
            }).ToArray();
        }
    }
    public static string CaptureDirectory => Path.Combine(Path.GetDirectoryName(typeof(CurrentHost).Assembly.Location)!,"Current");

    public static CSharpCompilation Compile(IReadOnlyDictionary<string,string> sources,CancellationToken token=default)
    {
        if(sources.Count is <1 or >64)throw new ArgumentException("Expected1..64 original hardware sources.");
        string directory=Path.Combine(CaptureDirectory,"References");
        var names=ReadUtf8(Path.Combine(directory,"manifest.txt"),65536).Split(['\r','\n'],StringSplitOptions.RemoveEmptyEntries);
        if(names.Length is <1 or >256||names.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=names.Length)throw new InvalidOperationException("Invalid captured compiler references.");
        var references=names.Select(name=>
        {
            if(name!=Path.GetFileName(name)||!name.EndsWith(".dll",StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Reference names must be local DLL filenames.");
            string path=Path.Combine(directory,name);_ =FileHash(path);return MetadataReference.CreateFromFile(path);
        }).ToArray();
        var defines=ReadUtf8(Path.Combine(CaptureDirectory,"defines.txt"),65536).Split(['\r','\n'],StringSplitOptions.RemoveEmptyEntries);
        long total=0;var trees=new List<SyntaxTree>();
        foreach(var source in sources.OrderBy(p=>p.Key,StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            if(source.Value.Length>1048576||(total+=source.Value.Length)>16777216)throw new InvalidOperationException("Original source text exceeds its finite bound.");
            trees.Add(CSharpSyntaxTree.ParseText(source.Value,new CSharpParseOptions(LanguageVersion.CSharp14,preprocessorSymbols:defines),source.Key,Encoding.UTF8,cancellationToken:token));
        }
        return CSharpCompilation.Create("HardwareDemoCurrent",trees,references,new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    private static string[] ReadLines(string path,int count)
    {
        using var reader=new StringReader(ReadUtf8(path,65_536));var lines=new List<string>();
        while(reader.ReadLine() is { } line)
        {
            if(lines.Count>=count||string.IsNullOrWhiteSpace(line)||line!=line.Trim())throw new InvalidOperationException("Current input manifest exceeds its finite shape.");
            lines.Add(line);
        }
        return lines.ToArray();
    }
    private static string ReadUtf8(string path,int maximumBytes)
    {
        using var file=File.OpenRead(path);var buffer=new byte[maximumBytes+1];int read=0;
        while(read<buffer.Length)
        {
            int count=file.Read(buffer,read,buffer.Length-read);if(count==0)break;read+=count;
        }
        if(read>maximumBytes)throw new NativeContractException("SourceLimit","Current source exceeds1MiB.",TraceOperationResult.ResourceLimit);
        int bom=read>=3&&buffer[0]==0xef&&buffer[1]==0xbb&&buffer[2]==0xbf?3:0;
        return new UTF8Encoding(false,true).GetString(buffer,bom,read-bom);
    }
    private static string FileHash(string path)
    {
        var info=new FileInfo(path);if(!info.Exists||info.LinkTarget is not null||info.Length>67_108_864)throw new InvalidOperationException("Current compiler/project file is missing, redirected or oversized.");
        using var file=File.OpenRead(path);return Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant();
    }
}
