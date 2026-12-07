using System.Security.Cryptography;
using System.Reflection;
using System.Text;
using System.Text.Json;
using CSharpHDL.Compiler;
using CSharpHDL.Model;
using CSharpHDL.Runner.Native;
using CSharpHDL.Traces;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace CSharpHDL.Services.Projects;

internal static class ProjectFiles
{
    internal static readonly UTF8Encoding Utf8 = new(false, true);
    internal static byte[] Read(string path, int maximum)
    {
        TraceFileBoundary.RejectLinks(path); using var file = File.OpenRead(path); long expected = file.Length;
        ServiceWire.Require(expected <= maximum, "InputLimit", "Trusted input exceeds its finite bound.", TraceOperationResult.ResourceLimit);
        byte[] bytes = new byte[checked((int)expected) + 1]; int length = 0, count;
        while (length < bytes.Length && (count = file.Read(bytes, length, bytes.Length - length)) != 0) length += count;
        ServiceWire.Require(length == expected && file.Length == expected && new FileInfo(path).Length == expected, "SourceChanged", "Trusted input changed during read.", TraceOperationResult.Stale);
        return bytes.AsSpan(0, length).ToArray();
    }
    internal static string Text(string path, int maximum)
    { byte[] bytes = Read(path, maximum); int bom = bytes.Length >= 3 && bytes[0] == 0xef && bytes[1] == 0xbb && bytes[2] == 0xbf ? 3 : 0; return Utf8.GetString(bytes, bom, bytes.Length - bom); }
    internal static string Hash(string path, int maximum = 67108864)
    {
        TraceFileBoundary.RejectLinks(path); using var file = File.OpenRead(path); long expected = file.Length;
        ServiceWire.Require(expected <= maximum, "InputLimit", "Trusted input exceeds its finite bound.", TraceOperationResult.ResourceLimit);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256); byte[] buffer = new byte[32768]; long length = 0;
        while (true)
        {
            int count = file.Read(buffer, 0, (int)Math.Min(buffer.Length, expected - length + 1));
            if (count == 0) break;
            length += count;
            ServiceWire.Require(length <= expected, "SourceChanged", "Trusted input changed during read.", TraceOperationResult.Stale);
            hash.AppendData(buffer, 0, count);
        }
        ServiceWire.Require(length == expected && file.Length == expected && new FileInfo(path).Length == expected,
            "SourceChanged", "Trusted input changed during read.", TraceOperationResult.Stale);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
    internal static string HashBytes(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    internal static string[] Lines(string path, int maximum)
    {
        using var reader = new StringReader(Text(path, 65536)); var result = new List<string>();
        while (reader.ReadLine() is { } line)
        { ServiceWire.Require(result.Count < maximum && !string.IsNullOrWhiteSpace(line) && line == line.Trim(), "Manifest", "A bounded complete input manifest is required."); result.Add(line); }
        return result.ToArray();
    }
    internal static string WorkspacePath(string root, string path)
    {
        string full = Path.GetFullPath(Path.IsPathFullyQualified(path) ? path : Path.Combine(root, path));
        ServiceWire.Require(full.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.Ordinal), "ForeignWorkspace", "Configured input must belong to the workspace.", TraceOperationResult.ForeignContext);
        TraceFileBoundary.RejectLinks(full); return full;
    }
}

internal sealed class CurrentProject
{
    internal static readonly string[] Sources = ["examples/M17/R1/h/b.cs", "examples/M17/R1/h/e.cs", "examples/M17/R1/h/f.cs", "examples/M17/R1/h/g.cs", "examples/M17/R1/h/k.cs", "examples/M17/R1/h/p.cs", "examples/M17/R1/h/r.cs", "examples/M17/R1/h/u.cs", "examples/M24/R1/CoreCycles.cs.txt", "examples/Uart/Investigation.cs"];
    private sealed record Pin(string Name, string Path, string Hash);
    private readonly string root, current, projectPath, projectHash;
    private readonly Dictionary<string, string> originals;
    private readonly Pin[] references, producers;
    private readonly PortableExecutableReference[] metadata;
    private readonly string[] defines;
    private readonly string compilerHash;
    internal NativeSourceWorkspace Workspace { get; }
    internal CurrentProject(ModelDescriptor descriptor, ProjectOptions options, Assembly carrier, CancellationToken cancellation = default)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.WorkspaceRoot)); current = Path.GetFullPath(options.CurrentRoot); projectPath = options.ProjectPath;
        ServiceWire.Require(ProjectFiles.Lines(Path.Combine(current, "sources.txt"), 10).Order(StringComparer.Ordinal).SequenceEqual(Sources.Order(StringComparer.Ordinal)) &&
            ProjectFiles.Text(Path.Combine(current, "project-path.txt"), 4096).Trim() == projectPath, "CompiledInputs", "Compiled project/source selection differs.", TraceOperationResult.Stale);
        originals = Sources.ToDictionary(p => p, p => ProjectFiles.Text(Path.Combine(current, "Originals", p), 1048576), StringComparer.Ordinal);
        projectHash = ProjectFiles.Hash(Path.Combine(current, "Project.csproj"));
        references = Pins("References", 256); producers = Pins("Producer", 4);
        ServiceWire.Require(references.Length > 0 && producers.Length == 4, "CompilerInputs", "Evaluated compiler inputs are unavailable.");
        // A newly opened host must not establish a new baseline from changed
        // analyzer copies. Bind them to the binaries used to compile the Carrier.
        const string producerPrefix = "CSharpHDL.R1.Producer.";
        var compiledProducers = carrier.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Where(a => a.Key.StartsWith(producerPrefix, StringComparison.Ordinal)).ToArray();
        ServiceWire.Require(compiledProducers.Length == producers.Length &&
            compiledProducers.Select(a => a.Key).Distinct(StringComparer.Ordinal).Count() == producers.Length &&
            producers.All(p => compiledProducers.Any(a => a.Key == producerPrefix + p.Name &&
                string.Equals(a.Value, p.Hash, StringComparison.OrdinalIgnoreCase))),
            "StaleCompiler", "Compiler producers differ from the compiled Carrier; rebuild with freshly evaluated inputs.", TraceOperationResult.Stale);
        defines = ProjectFiles.Lines(Path.Combine(current, "defines.txt"), 256); compilerHash = ProjectFiles.Hash(typeof(CompilationFrontend).Assembly.Location);
        metadata = references.Select(p => MetadataReference.CreateFromFile(p.Path)).ToArray();
        // This host admits one immutable compiled Carrier snapshot. Establish
        // its compiler proof once during bounded host admission, before entering
        // the runner's separate 30-second operation budget. Reusing that proof
        // requires fresh physical source AND complete compiler-input checks on
        // every read; a changed input still requires a rebuilt/reopened host.
        using var admission = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        admission.CancelAfter(TimeSpan.FromSeconds(60)); var admitted = ReadOriginals(admission.Token); Recheck(admission.Token);
        var compilation = CSharpCompilation.Create("M25CurrentR1", admitted.Select(p => CSharpSyntaxTree.ParseText(p.Value,
            new CSharpParseOptions(LanguageVersion.CSharp14, preprocessorSymbols: defines), p.Key, Encoding.UTF8, cancellationToken: admission.Token)), metadata,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var proof = NativeCurrentSources.Revalidate(compilation, descriptor, token: admission.Token);
        string producer = IrIdentity.Hash(JsonSerializer.Serialize(new { profile = "m17-v1", language = "CSharp14", analysisOutput = "Library", defines,
            compiler = compilerHash, references = references.Select(p => new { p.Name, p.Hash }), analyzers = producers.Select(p => new { p.Name, p.Hash }) }));
        Recheck(admission.Token); ReadOriginals(admission.Token);
        Workspace = new(descriptor, admitted, (expected, requested, generation, token) =>
        {
            var actual = ReadOriginals(token); Recheck(token);
            ServiceWire.Require(actual.Count == requested.Count && actual.All(p => requested.TryGetValue(p.Key, out string? text) && text == p.Value), "StaleSource", "Current source buffers changed.", TraceOperationResult.Stale);
            ServiceWire.Require(expected.Name == descriptor.Name && expected.ContentHash == descriptor.ContentHash && expected.CanonicalIr == descriptor.CanonicalIr &&
                expected.FrontendVersion == descriptor.FrontendVersion, "StaleSource", "The requested descriptor differs from the admitted compiler proof.", TraceOperationResult.Stale);
            Recheck(token); ReadOriginals(token);
            return new(expected, actual, proof.GeneratedSources.ToDictionary(s => s.RelativePath, s => s.Text, StringComparer.Ordinal), proof.Sources,
                proof.ContentHash, proof.ConfigurationHash, producer, generation);
        });
    }
    private Pin[] Pins(string folder, int maximum)
    {
        var names = ProjectFiles.Lines(Path.Combine(current, folder, "manifest.txt"), maximum);
        ServiceWire.Require(names.Distinct(StringComparer.OrdinalIgnoreCase).Count() == names.Length, "CompilerInputs", "Compiler filenames must be unique.");
        return names.Order(StringComparer.Ordinal).Select(name =>
        {
            ServiceWire.Require(name == Path.GetFileName(name) && !name.Contains('\\') && name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase), "CompilerInputs", "Filename-only managed compiler inputs required.");
            string path = Path.Combine(current, folder, name); return new Pin(name, path, ProjectFiles.Hash(path));
        }).ToArray();
    }
    private Dictionary<string, string> ReadOriginals(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ServiceWire.Require(ProjectFiles.Hash(ProjectFiles.WorkspacePath(root, projectPath)) == projectHash && ProjectFiles.Hash(Path.Combine(current, "Project.csproj")) == projectHash,
            "StaleConfiguration", "Current project differs from its compiled snapshot; rebuild and restart.", TraceOperationResult.Stale);
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string name in Sources)
        {
            token.ThrowIfCancellationRequested(); string text = ProjectFiles.Text(ProjectFiles.WorkspacePath(root, name), 1048576);
            ServiceWire.Require(text == originals[name] && ProjectFiles.Text(Path.Combine(current, "Originals", name), 1048576) == originals[name],
                "StaleSource", "Current source differs from the compiled snapshot; rebuild and restart.", TraceOperationResult.Stale); result.Add(name, text);
        }
        return result;
    }
    internal void CheckPhysical(CancellationToken token) => ReadOriginals(token);
    internal void CheckCompilerInputs(CancellationToken token) => Recheck(token);
    private void Recheck(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ServiceWire.Require(ProjectFiles.Lines(Path.Combine(current, "sources.txt"), 10).Order(StringComparer.Ordinal).SequenceEqual(Sources.Order(StringComparer.Ordinal)) &&
            ProjectFiles.Text(Path.Combine(current, "project-path.txt"), 4096).Trim() == projectPath && references.SequenceEqual(Pins("References", 256)) && producers.SequenceEqual(Pins("Producer", 4)) &&
            defines.SequenceEqual(ProjectFiles.Lines(Path.Combine(current, "defines.txt"), 256)) && compilerHash == ProjectFiles.Hash(typeof(CompilationFrontend).Assembly.Location),
            "StaleCompiler", "Compiled compiler inputs changed; restart with freshly evaluated inputs.", TraceOperationResult.Stale);
    }
}
