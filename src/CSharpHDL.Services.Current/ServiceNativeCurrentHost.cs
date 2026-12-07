using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CSharpHDL.Compiler;
using CSharpHDL.Model;
using CSharpHDL.Runner.Native;
using CSharpHDL.Traces;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace CSharpHDL.Services.Current;

/// <summary>Fresh ordinary C# source proof with bounded reuse of immutable, exact-file compiler references.</summary>
public static class CurrentProjectHost
{
    private sealed record FileRow(string Name, string Path, string Hash);
    private static readonly object ReferenceGate = new();
    private static readonly Dictionary<string, (string Hash, PortableExecutableReference Reference)> References = new(StringComparer.Ordinal);
    private static PortableExecutableReference Reference(FileRow row, CancellationToken token)
    {
        lock (ReferenceGate)
        {
            if (References.TryGetValue(row.Path, out var entry) && entry.Hash == row.Hash) return entry.Reference;
            var reference = MetadataReference.CreateFromFile(row.Path);
            if (FileHash(row.Path, token) != row.Hash)
                throw Stale("SourceChanged", "A compiler reference changed while its immutable metadata was loaded.");
            if (!References.ContainsKey(row.Path) && References.Count == 256) References.Remove(References.Keys.First());
            References[row.Path] = (row.Hash, reference); return reference;
        }
    }
    public static NativeSourceWorkspace Create(ModelDescriptor descriptor, string sourceRoot, string currentRoot)
    {
        string root = Path.GetFullPath(sourceRoot), current = Path.GetFullPath(currentRoot);
        var originals = ReadOriginals(default);
        return new NativeSourceWorkspace(descriptor, originals, (expected, requested, generation, token) =>
        {
            token.ThrowIfCancellationRequested(); var actual = ReadOriginals(token);
            if (!SameText(actual, requested)) throw Stale("StaleSource", "Current source files changed; rebuild and reopen the workspace.");
            var referenceRows = ReadFiles("References", 256, token); var producerRows = ReadFiles("Producer", 4, token);
            var references = referenceRows.Select(row => Reference(row, token)).ToArray();
            var defines = ReadLines(Path.Combine(current, "defines.txt"), 256);
            string compiler = FileHash(typeof(CompilationFrontend).Assembly.Location, token);
            var compilation = CSharpCompilation.Create("M17CurrentR1", actual.Select(p => CSharpSyntaxTree.ParseText(p.Value,
                new CSharpParseOptions(LanguageVersion.CSharp14, preprocessorSymbols: defines), p.Key, Encoding.UTF8, cancellationToken: token)),
                references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            var proof = NativeCurrentSources.Revalidate(compilation, expected, token: token);
            string producer = IrIdentity.Hash(JsonSerializer.Serialize(new { profile = "m17-v1", language = "CSharp14", analysisOutput = "Library", defines,
                compiler, references = referenceRows.Select(p => new { p.Name, p.Hash }), analyzers = producerRows.Select(p => new { p.Name, p.Hash }) }));
            if (!referenceRows.SequenceEqual(ReadFiles("References", 256, token)) || !producerRows.SequenceEqual(ReadFiles("Producer", 4, token)) ||
                compiler != FileHash(typeof(CompilationFrontend).Assembly.Location, token) || !defines.SequenceEqual(ReadLines(Path.Combine(current, "defines.txt"), 256)) ||
                !SameText(actual, ReadOriginals(token))) throw Stale("SourceChanged", "Current sources or compiler inputs changed during proof.");
            token.ThrowIfCancellationRequested();
            return new NativeModelSnapshot(expected, actual, proof.GeneratedSources.ToDictionary(s => s.RelativePath, s => s.Text, StringComparer.Ordinal),
                proof.Sources, proof.ContentHash, proof.ConfigurationHash, producer, generation);
        });

        Dictionary<string, string> ReadOriginals(CancellationToken token)
        {
            string project = ReadUtf8(Path.Combine(current, "project-name.txt"), 256).Trim();
            if (project != Path.GetFileName(project) || !project.EndsWith(".csproj", StringComparison.Ordinal) ||
                FileHash(Path.Combine(root, project), token) != FileHash(Path.Combine(current, "Project.csproj"), token))
                throw Stale("StaleConfiguration", "The current project differs from its compiled configuration; rebuild first.");
            var rows = ReadLines(Path.Combine(current, "sources.txt"), 64);
            if (rows.Length == 0) throw new InvalidOperationException("Empty current hardware source inventory.");
            TraceFileBoundary.RejectLinks(Path.Combine(root, "h"));
            var present = Directory.EnumerateFiles(Path.Combine(root, "h"), "*.cs", SearchOption.TopDirectoryOnly).Take(65)
                .Select(p => "h/" + Path.GetFileName(p)).Order(StringComparer.Ordinal).ToArray();
            if (!present.SequenceEqual(rows.Order(StringComparer.Ordinal))) throw Stale("StaleSourceInventory", "Current hardware source inventory changed; rebuild first.");
            var values = new Dictionary<string, string>(StringComparer.Ordinal); long total = 0;
            foreach (string name in rows)
            {
                token.ThrowIfCancellationRequested();
                if (!name.StartsWith("h/", StringComparison.Ordinal) || name.Contains('\\') || name.Contains("..", StringComparison.Ordinal) || !name.EndsWith(".cs", StringComparison.Ordinal))
                    throw new InvalidOperationException("Current hardware paths must be project-local h/*.cs files.");
                string path = Path.GetFullPath(Path.Combine(root, name));
                if (!path.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.Ordinal)) throw new InvalidOperationException("Source escapes its root.");
                string text = ReadUtf8(path, 1048576); total += text.Length;
                if (total > 16777216 || !values.TryAdd(name, text)) throw new InvalidOperationException("Current source inventory exceeds its bound or repeats a path.");
            }
            return values;
        }
        FileRow[] ReadFiles(string folder, int cap, CancellationToken token)
        {
            string directory = Path.Combine(current, folder); var names = ReadLines(Path.Combine(directory, "manifest.txt"), cap);
            if (names.Length == 0 || names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Length) throw new InvalidOperationException("Invalid current compiler file inventory.");
            return names.Order(StringComparer.Ordinal).Select(name =>
            {
                if (name != Path.GetFileName(name) || name.Contains('\\') || !name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Filename-only DLL entries required.");
                string path = Path.GetFullPath(Path.Combine(directory, name)); return new FileRow(name, path, FileHash(path, token));
            }).ToArray();
        }
    }
    private static bool SameText(IReadOnlyDictionary<string, string> a, IReadOnlyDictionary<string, string> b)
        => a.Count == b.Count && a.All(p => b.TryGetValue(p.Key, out string? text) && text == p.Value);
    private static string[] ReadLines(string path, int count)
    {
        using var reader = new StringReader(ReadUtf8(path, 65536)); var lines = new List<string>();
        while (reader.ReadLine() is { } line)
        {
            if (lines.Count >= count || string.IsNullOrWhiteSpace(line) || line != line.Trim()) throw new InvalidOperationException("Current manifest exceeds its finite shape.");
            lines.Add(line);
        }
        return lines.ToArray();
    }
    private static string ReadUtf8(string path, int maximumBytes)
    {
        TraceFileBoundary.RejectLinks(path); using var file = File.OpenRead(path); long expected = file.Length;
        if (expected > maximumBytes) throw new NativeContractException("SourceLimit", "Current input exceeds its byte envelope.", TraceOperationResult.ResourceLimit);
        byte[] bytes = new byte[checked((int)expected) + 1]; int length = 0, read;
        while (length < bytes.Length && (read = file.Read(bytes, length, bytes.Length - length)) != 0) length += read;
        if (length != expected || file.Length != expected || new FileInfo(path).Length != expected) throw Stale("SourceChanged", "Current input changed while reading.");
        int bom = length >= 3 && bytes[0] == 0xef && bytes[1] == 0xbb && bytes[2] == 0xbf ? 3 : 0;
        return new UTF8Encoding(false, true).GetString(bytes, bom, length - bom);
    }
    private static string FileHash(string path, CancellationToken token)
    {
        TraceFileBoundary.RejectLinks(path); using var file = File.OpenRead(path); long expected = file.Length;
        if (expected > 67108864) throw new InvalidOperationException("Current compiler/project file exceeds its finite size.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256); Span<byte> buffer = stackalloc byte[8192]; long length = 0; int read;
        while (length <= expected && (read = file.Read(buffer[..(int)Math.Min(buffer.Length, expected + 1 - length)])) != 0)
        { token.ThrowIfCancellationRequested(); hash.AppendData(buffer[..read]); length += read; }
        if (length != expected || file.Length != expected || new FileInfo(path).Length != expected) throw Stale("SourceChanged", "Current compiler/project file changed while hashing.");
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
    private static NativeContractException Stale(string code, string message) => new(code, message, TraceOperationResult.Stale);
}
