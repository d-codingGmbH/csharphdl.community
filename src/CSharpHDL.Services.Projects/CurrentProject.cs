using System.Security.Cryptography;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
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
    internal static string Text(string path, int maximum, string? expectedHash = null)
    {
        byte[] bytes = Read(path, maximum);
        if (expectedHash != null)
            ServiceWire.Require(HashBytes(bytes) == expectedHash, "StaleSource", "Captured source differs from its build receipt.", TraceOperationResult.Stale);
        int bom = bytes.Length >= 3 && bytes[0] == 0xef && bytes[1] == 0xbb && bytes[2] == 0xbf ? 3 : 0;
        return Utf8.GetString(bytes, bom, bytes.Length - bom);
    }
    internal static string Hash(string path, int maximum = 67108864, CancellationToken token = default)
    {
        TraceFileBoundary.RejectLinks(path); using var file = File.OpenRead(path); long expected = file.Length;
        ServiceWire.Require(expected <= maximum, "InputLimit", "Trusted input exceeds its finite bound.", TraceOperationResult.ResourceLimit);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256); byte[] buffer = new byte[32768]; long length = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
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
    internal static string[] Lines(string path, int maximum, int maximumBytes = 65536)
    {
        using var reader = new StringReader(Text(path, maximumBytes)); var result = new List<string>();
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
    private const int SourceListBytes = NativeLimits.MaximumSourceFiles * 520;
    internal static readonly string[] Sources = ["examples/M17/R1/h/b.cs", "examples/M17/R1/h/e.cs", "examples/M17/R1/h/f.cs", "examples/M17/R1/h/g.cs", "examples/M17/R1/h/k.cs", "examples/M17/R1/h/p.cs", "examples/M17/R1/h/r.cs", "examples/M17/R1/h/u.cs", "examples/M24/R1/CoreCycles.cs.txt", "examples/Uart/Investigation.cs"];
    private sealed record Pin(string Name, string Path, string Hash);
    private readonly string root, current, projectPath, projectHash;
    private readonly Dictionary<string, string> originals;
    private readonly Pin[] references, producers;
    private readonly PortableExecutableReference[] metadata;
    private readonly string[] defines;
    private readonly string compilerHash;
    private readonly Dictionary<string, string>? buildHashes;
    private readonly string[] sources;
    internal IReadOnlyList<string> SourcePaths => sources;
    internal NativeSourceWorkspace Workspace { get; }
    internal CurrentProject(ProjectOptions options, ModelDescriptor? legacyDescriptor, Assembly? legacyCarrier, CancellationToken cancellation)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.WorkspaceRoot)); current = Path.GetFullPath(options.CurrentRoot); projectPath = options.ProjectPath;
        sources = options.SdkProject ? ProjectFiles.Lines(Path.Combine(current, "sources.txt"), NativeLimits.MaximumSourceFiles, SourceListBytes) : Sources;
        if (options.SdkProject)
        {
            ProjectFiles.WorkspacePath(root, current);
            ProjectFiles.WorkspacePath(root, projectPath);
            foreach (string source in sources) TraceWire.CheckPath(source);
            ServiceWire.Require(sources.Length > 0 && sources.Distinct(StringComparer.OrdinalIgnoreCase).Count() == sources.Length,
                "CompiledInputs", "Unique project-local compiled sources required.");
        }
        ServiceWire.Require(ProjectFiles.Lines(Path.Combine(current, "sources.txt"), sources.Length, SourceListBytes).Order(StringComparer.Ordinal).SequenceEqual(sources.Order(StringComparer.Ordinal)) &&
            ProjectFiles.Text(Path.Combine(current, "project-path.txt"), 4096).Trim() == projectPath, "CompiledInputs", "Compiled project/source selection differs.", TraceOperationResult.Stale);
        buildHashes = options.SdkProject ? ReadBuildHashes() : null;
        originals = new Dictionary<string, string>(StringComparer.Ordinal);
        long sourceBytes = 0, sourceCharacters = 0;
        foreach (var source in sources)
        {
            cancellation.ThrowIfCancellationRequested();
            string path = Path.Combine(current, "Originals", source);
            sourceBytes += new FileInfo(path).Length;
            ServiceWire.Require(sourceBytes <= NativeLimits.MaximumSourceCatalogBytes, "InputLimit", "Compiled source catalog exceeds its byte limit.", TraceOperationResult.ResourceLimit);
            string text = ProjectFiles.Text(path, options.SdkProject ? NativeLimits.MaximumSourceFileBytes : 1048576,
                buildHashes?.GetValueOrDefault("Originals/" + source));
            sourceCharacters += text.Length;
            ServiceWire.Require(sourceCharacters <= NativeLimits.MaximumSourceCatalogCharacters, "InputLimit", "Compiled source catalog exceeds its UTF-16 limit.", TraceOperationResult.ResourceLimit);
            originals.Add(source, text);
        }
        projectHash = ProjectFiles.Hash(Path.Combine(current, "Project.csproj"));
        references = Pins("References", 256); producers = Pins("Producer", 4);
        ServiceWire.Require(references.Length > 0 && producers.Length == 4, "CompilerInputs", "Evaluated compiler inputs are unavailable.");
        // A newly opened host must not establish a new baseline from changed
        // analyzer copies. Bind them to the binaries used to compile the Carrier.
        const string producerPrefix = "CSharpHDL.R1.Producer.";
        string? assembly = null;
        if (options.SdkProject)
        {
            assembly = buildHashes!.Keys.Single(p => p.StartsWith("../", StringComparison.Ordinal));
            var required = sources.Select(p => "Originals/" + p).Concat(references.Select(p => "References/" + p.Name))
                .Concat(producers.Select(p => "Producer/" + p.Name))
                .Concat([assembly, "Project.csproj", "project-path.txt", "sources.txt", "defines.txt", "References/manifest.txt", "Producer/manifest.txt"]);
            ServiceWire.Require(buildHashes.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(required), "BuildInputs", "The build receipt must cover the selected assembly and all compiler inputs.", TraceOperationResult.Stale);
        }
        else
        {
            var compiledProducers = legacyCarrier!.GetCustomAttributes<AssemblyMetadataAttribute>()
                .Where(a => a.Key.StartsWith(producerPrefix, StringComparison.Ordinal)).ToArray();
            ServiceWire.Require(compiledProducers.Length == producers.Length &&
                compiledProducers.Select(a => a.Key).Distinct(StringComparer.Ordinal).Count() == producers.Length &&
                producers.All(p => compiledProducers.Any(a => a.Key == producerPrefix + p.Name &&
                    string.Equals(a.Value, p.Hash, StringComparison.OrdinalIgnoreCase))),
                "StaleCompiler", "Compiler producers differ from the compiled Carrier; rebuild with freshly evaluated inputs.", TraceOperationResult.Stale);
        }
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
        ModelDescriptor descriptor;
        NativeCurrentSources proof;
        if (assembly != null)
        {
            var catalog = ReadCatalog(Path.Combine(current, assembly));
            string? name = options.RootMetadataName ?? (catalog.Count == 1 ? catalog.Keys.Single() : null);
            ServiceWire.Require(name != null, "AmbiguousRoot", "Select one compiled root by its full metadata name.");
            ServiceWire.Require(catalog.ContainsKey(name!), "UnknownRoot", "The requested root does not occur in the compiled model catalog.");
            var analysis = CompilationFrontend.Analyze(compilation, ElaborationOptions.ForProject(null, IrProfile.M17.Id), admission.Token);
            proof = NativeCurrentSources.FromCatalog(analysis, name!, catalog[name!], admission.Token);
            ServiceWire.Require(analysis.Models.Select(m => m.Name).ToHashSet(StringComparer.Ordinal).SetEquals(catalog.Keys),
                "StaleSource", "The generated root inventory differs from the current SDK compilation.", TraceOperationResult.Stale);
            descriptor = new ModelDescriptor(name!, CanonicalIr.Serialize(proof.Model, admission.Token), proof.ContentHash, "m17-frontend-v1");
        }
        else
        {
            descriptor = legacyDescriptor!;
            proof = NativeCurrentSources.Revalidate(compilation, descriptor, token: admission.Token);
        }
        string producer = IrIdentity.Hash(JsonSerializer.Serialize(new { profile = "m17-v1", language = "CSharp14", analysisOutput = "Library", defines,
            compiler = compilerHash, references = references.Select(p => new { p.Name, p.Hash }), analyzers = producers.Select(p => new { p.Name, p.Hash }) }));
        Recheck(admission.Token); ReadOriginals(admission.Token);
        if (buildHashes != null)
            producer = IrIdentity.Hash(producer + "\n" + string.Join("\n", buildHashes.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + " " + p.Value)));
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

    private Dictionary<string, string> ReadBuildHashes()
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string line in ProjectFiles.Lines(Path.Combine(current, "hashes.txt"), sources.Length + 384, SourceListBytes + (sources.Length + 384) * 80))
        {
            ServiceWire.Require(line.Length > 65 && line[64] == ' ', "BuildInputs", "Expected an exact compiler build receipt.");
            string hash = line[..64].ToLowerInvariant(), path = line[65..];
            ServiceWire.Require(TraceWire.IsHash(hash) && result.TryAdd(path, hash), "BuildInputs", "Invalid or duplicate compiler receipt entry.");
            if (path.StartsWith("../", StringComparison.Ordinal))
                ServiceWire.Require(path[3..] == Path.GetFileName(path) && path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase),
                    "BuildInputs", "Only the built project assembly may be beside the snapshot.");
            else TraceWire.CheckPath(path);
        }
        ServiceWire.Require(result.Keys.Count(p => p.StartsWith("../", StringComparison.Ordinal)) == 1, "BuildInputs", "One compiled project assembly is required.");
        return result;
    }

    private static Dictionary<string, string> ReadCatalog(string path)
    {
        using var stream = File.OpenRead(path);
        using var pe = new PEReader(stream);
        var reader = pe.GetMetadataReader();
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var handle in reader.GetAssemblyDefinition().GetCustomAttributes())
        {
            var attribute = reader.GetCustomAttribute(handle);
            if (attribute.Constructor.Kind != HandleKind.MemberReference) continue;
            var constructor = reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
            if (constructor.Parent.Kind != HandleKind.TypeReference) continue;
            var type = reader.GetTypeReference((TypeReferenceHandle)constructor.Parent);
            if (!reader.StringComparer.Equals(type.Name, "AssemblyMetadataAttribute") ||
                !reader.StringComparer.Equals(type.Namespace, "System.Reflection")) continue;
            var value = reader.GetBlobReader(attribute.Value);
            ServiceWire.Require(value.ReadUInt16() == 1, "BuildCatalog", "Invalid assembly metadata.");
            string? key = value.ReadSerializedString();
            const string prefix = "CSharpHDL.Project.Model.";
            if (key == null || !key.StartsWith(prefix, StringComparison.Ordinal)) continue;
            string? hash = value.ReadSerializedString();
            ServiceWire.Require(value.RemainingBytes == 2 && value.ReadUInt16() == 0 &&
                hash != null && TraceWire.IsHash(hash) && key.Length > prefix.Length && result.Count < 256 && result.TryAdd(key[prefix.Length..], hash),
                "BuildCatalog", "Invalid or duplicate compiler model receipt.");
        }
        ServiceWire.Require(result.Count > 0, "BuildCatalog", "Build the registered SDK project to generate its model catalog.");
        return result;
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
        foreach (string name in sources)
        {
            token.ThrowIfCancellationRequested();
            string path = ProjectFiles.WorkspacePath(root, name);
            ServiceWire.Require(File.Exists(path), "StaleSource", "A compiled source was removed; rebuild the project.", TraceOperationResult.Stale);
            if (buildHashes != null)
            {
                ServiceWire.Require(ProjectFiles.Hash(path, NativeLimits.MaximumSourceFileBytes, token) == buildHashes.GetValueOrDefault("Originals/" + name),
                    "StaleSource", "A compiled source changed; rebuild the project.", TraceOperationResult.Stale);
                result.Add(name, originals[name]);
                continue;
            }
            string text = ProjectFiles.Text(path, 1048576);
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
        if (buildHashes != null)
        {
            var physical = ReadBuildHashes();
            ServiceWire.Require(physical.Count == buildHashes.Count && physical.All(p => buildHashes.GetValueOrDefault(p.Key) == p.Value),
                "StaleCompiler", "The compiled project receipt changed.", TraceOperationResult.Stale);
            foreach (var pair in buildHashes)
            {
                token.ThrowIfCancellationRequested();
                ServiceWire.Require(ProjectFiles.Hash(ProjectFiles.WorkspacePath(root, Path.Combine(current, pair.Key)), token: token) == pair.Value,
                    "StaleCompiler", "A compiled project input or artifact differs from its build receipt.", TraceOperationResult.Stale);
            }
        }
        ServiceWire.Require(ProjectFiles.Lines(Path.Combine(current, "sources.txt"), sources.Length, SourceListBytes).Order(StringComparer.Ordinal).SequenceEqual(sources.Order(StringComparer.Ordinal)) &&
            ProjectFiles.Text(Path.Combine(current, "project-path.txt"), 4096).Trim() == projectPath && references.SequenceEqual(Pins("References", 256)) && producers.SequenceEqual(Pins("Producer", 4)) &&
            defines.SequenceEqual(ProjectFiles.Lines(Path.Combine(current, "defines.txt"), 256)) && compilerHash == ProjectFiles.Hash(typeof(CompilationFrontend).Assembly.Location),
            "StaleCompiler", "Compiled compiler inputs changed; restart with freshly evaluated inputs.", TraceOperationResult.Stale);
    }
}
