using System.Security.Cryptography;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using CSharpHDL.Compiler;
using CSharpHDL.Model;
using CSharpHDL.Protocol;
using CSharpHDL.ReferenceWorkflows;
using CSharpHDL.Runner.Native;
using CSharpHDL.Services.Current;
using CSharpHDL.Traces;
using CSharpHDL.Verilog;
using CSharpHDL.Vhdl;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace CSharpHDL.Services.Projects.Workflow;

/// <summary>Trusted evaluated inputs. None of these paths is a wire parameter.</summary>
public sealed record WorkflowProjectOptions(string SourceRoot, string CurrentRoot, string WorkRoot, string BoardProfilePath);

/// <summary>One freshly compiled ordinary-source R1 project. Reuses the existing
/// M17 proof, native runner and exporters; retained JSON cannot create it.</summary>
public sealed class WorkflowProject
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly WorkflowProjectOptions options;
    private readonly string projectName;
    private readonly string[] sourceNames;
    public ModelDescriptor Descriptor { get; }
    public NativeSourceWorkspace Workspace { get; }
    public NativeLocalRunner Runner { get; }
    public JsonElement CommonSource { get; }
    public string CommonSourceIdentity { get; }

    public WorkflowProject(WorkflowProjectOptions trusted, CancellationToken token = default)
    {
        options = trusted with { SourceRoot = Full(trusted.SourceRoot), CurrentRoot = Full(trusted.CurrentRoot),
            WorkRoot = Full(trusted.WorkRoot), BoardProfilePath = Full(trusted.BoardProfilePath) };
        projectName = Text(Path.Combine(options.CurrentRoot, "project-name.txt"), 256).Trim();
        Require(projectName == Path.GetFileName(projectName) && projectName.EndsWith(".csproj", StringComparison.Ordinal), "ProjectName");
        Require(HashFile(Path.Combine(options.SourceRoot, projectName)) == HashFile(Path.Combine(options.CurrentRoot, "Project.csproj")), "StaleConfiguration");
        sourceNames = Lines(Path.Combine(options.CurrentRoot, "sources.txt"), 10);
        Require(sourceNames.Length == 10 && sourceNames.Distinct(StringComparer.Ordinal).Count() == 10 &&
            sourceNames.All(p => p.Length == 6 && p.StartsWith("h/", StringComparison.Ordinal) && p.EndsWith(".cs", StringComparison.Ordinal)), "SourceInventory");
        var originals = ReadSources(options.SourceRoot, token);
        var defines = Lines(Path.Combine(options.CurrentRoot, "defines.txt"), 256);
        string referenceRoot = Path.Combine(options.CurrentRoot, "References");
        var names = Lines(Path.Combine(referenceRoot, "manifest.txt"), 256);
        Require(names.Length > 0 && names.Distinct(StringComparer.OrdinalIgnoreCase).Count() == names.Length &&
            names.All(n => n == Path.GetFileName(n) && n.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)), "CompilerReferences");
        long referenceBytes = 0;
        var references = names.Select(name =>
        {
            token.ThrowIfCancellationRequested(); string path = Path.Combine(referenceRoot, name);
            TraceFileBoundary.RejectLinks(path); referenceBytes += new FileInfo(path).Length;
            Require(referenceBytes <= 268435456, "CompilerReferenceLimit");
            _ = HashFile(path); return MetadataReference.CreateFromFile(path);
        }).ToArray();
        var input = CSharpCompilation.Create("M29CurrentR1", originals.Select(p => CSharpSyntaxTree.ParseText(p.Value,
            new CSharpParseOptions(LanguageVersion.CSharp14, preprocessorSymbols: defines), p.Key, Utf8, cancellationToken: token)),
            references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var analysis = CompilationFrontend.Analyze(input, ElaborationOptions.ForProject(null, "m17-v1"), token);
        Require(analysis.Success, "SourceCompilation");
        var complete = input.AddSyntaxTrees(analysis.GeneratedSources.Where(s => s.RelativePath.EndsWith(".cs", StringComparison.Ordinal))
            .Select(s => CSharpSyntaxTree.ParseText(s.Text, (CSharpParseOptions)input.SyntaxTrees.First().Options, s.RelativePath, Utf8, cancellationToken: token)));
        Require(!complete.GetDiagnostics(token).Any(d => d.Severity == DiagnosticSeverity.Error), "SourceCompilation");
        var named = analysis.Models.Single(); string xml = CanonicalIr.Serialize(named.Model, token);
        Descriptor = new ModelDescriptor(named.Name, xml, IrIdentity.Hash(xml), "m17-frontend-v1");
        Workspace = CurrentProjectHost.Create(Descriptor, options.SourceRoot, options.CurrentRoot);
        var snapshot = Workspace.Read(token); Runner = new(Workspace);
        Require(originals.Count == snapshot.OriginalBuffers.Count && originals.All(p =>
            snapshot.OriginalBuffers.TryGetValue(p.Key, out var value) && value == p.Value), "StaleSource");
        CommonSource = JsonSerializer.SerializeToElement(new {
            schema = "chdl.services.m29.source-manifest.v1", profile = "m17-v1", nativeSchema = 4,
            contentHash = snapshot.CurrentContentHash, configurationHash = snapshot.CurrentConfigurationHash,
            sourceProducerFingerprint = snapshot.SourceProducerFingerprint,
            projectHash = HashFile(Path.Combine(options.SourceRoot, projectName)),
            sources = originals.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => new {
                path = p.Key, sha256 = Hash(Utf8.GetBytes(p.Value)), bytes = Utf8.GetByteCount(p.Value) }) });
        CommonSourceIdentity = CanonicalJson.Hash(CommonSource);
    }

    public NativeModelSnapshot ReadCurrent(CancellationToken token = default)
    {
        var value = Workspace.Read(token);
        Require(value.CurrentContentHash == CommonSource.GetProperty("contentHash").GetString() &&
            value.CurrentConfigurationHash == CommonSource.GetProperty("configurationHash").GetString() &&
            value.SourceProducerFingerprint == CommonSource.GetProperty("sourceProducerFingerprint").GetString(), "StaleSource");
        return value;
    }

    public IReadOnlyDictionary<string, byte[]> Export(CancellationToken token = default)
    {
        var snapshot = ReadCurrent(token); var model = CanonicalIr.Deserialize(Descriptor.CanonicalIr, token);
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        void Put(string path, string text) => files.Add(path, Utf8.GetBytes(text));
        var vr = VerilogNativeWire.Request(model);
        var ve = new VerilogEmitter().EmitM17(new VerilogAdmission().AdmitM17(model, snapshot.Sources, vr, token), vr, token);
        foreach (var file in ve.Files) files.Add("verilog/" + file.Path, file.GetBytes());
        Put("verilog/map.json", ve.Map.Json); Put("verilog/manifest.json", ve.Manifest.Json);
        Put("verilog/report.json", VerilogNativeWire.ExportReport(ve).Json);
        var hr = VhdlNativeWire.Request(model);
        var admitted = new VhdlAdmission().AdmitM17(model, snapshot.Sources, hr, token);
        var he = new VhdlEmitter().EmitM17(admitted, hr, token);
        foreach (var file in he.Files) files.Add("vhdl/" + file.Path, file.GetBytes());
        Put("vhdl/map.json", he.Map.Json); Put("vhdl/manifest.json", he.Manifest.Json);
        Put("vhdl/plan.json", admitted.Plan.Wire.Json); Put("vhdl/report.json", VhdlNativeWire.ExportReport(he).Json);
        Require(files.Count <= 64 && files.Values.Sum(b => (long)b.Length) <= 67108864, "ExportLimit");
        _ = ReadCurrent(token); return files;
    }

    public BoardBundle PlanBoard(CancellationToken token = default)
        => BoardWorkflow.CreatePlan(ReadCurrent(token), Text(options.BoardProfilePath, 65536), token);

    public Task<BoardBuildResult> BuildAsync(string plan, string expectedPlanHash, string trustedTools,
        string newOutputRoot, CancellationToken token = default)
        => BuildAsync(plan, expectedPlanHash, trustedTools, newOutputRoot, CSharpHDL.Eda.BoardEdaPlan.DefaultRouteProcessMilliseconds, token);

    public Task<BoardBuildResult> BuildAsync(string plan, string expectedPlanHash, string trustedTools,
        string newOutputRoot, int routeProcessMilliseconds, CancellationToken token)
    {
        // Independent goals are authenticated from originals before opening the
        // new build's native models. A changed program cannot borrow this goal.
        var normal = ReadSources(options.SourceRoot, token);
        var four = normal.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        const string marker = "[MemoryDepth(217)]";
        Require(four["h/c.cs"].Split(marker).Length == 2, "BoardSourceSelection");
        four["h/c.cs"] = four["h/c.cs"].Replace(marker, "[MemoryDepth(4)]", StringComparison.Ordinal);
        var goals = Functional.BindGoals(four, normal, token);
        INativeCurrentModel Board4(string output, CancellationToken cancellation)
        {
            string destination = Full(output);
            Require(destination.StartsWith(Path.TrimEndingDirectorySeparator(options.WorkRoot) + Path.DirectorySeparatorChar, StringComparison.Ordinal), "ForeignOutput");
            Require(!Directory.Exists(destination) && !File.Exists(destination), "OutputExists");
            Directory.CreateDirectory(Path.Combine(destination, "h"));
            File.Copy(Path.Combine(options.CurrentRoot, "Project.csproj"), Path.Combine(destination, projectName));
            foreach (var pair in four) File.WriteAllText(Path.Combine(destination, pair.Key), pair.Value, Utf8);
            return new WorkflowProject(options with { SourceRoot = destination }, cancellation).Workspace;
        }
        INativeCurrentModel Board217(CancellationToken cancellation)
        { _ = ReadCurrent(cancellation); return new WorkflowProject(options, cancellation).Workspace; }
        return BoardWorkflow.BuildAsync(goals, Board4, Board217, plan, expectedPlanHash, trustedTools, newOutputRoot, routeProcessMilliseconds, token);
    }

    private Dictionary<string, string> ReadSources(string root, CancellationToken token)
    {
        TraceFileBoundary.RejectLinks(Path.Combine(root, "h"));
        var actual = Directory.EnumerateFiles(Path.Combine(root, "h"), "*.cs").Take(11)
            .Select(p => "h/" + Path.GetFileName(p)).Order(StringComparer.Ordinal);
        Require(actual.SequenceEqual(sourceNames.Order(StringComparer.Ordinal)), "StaleSourceInventory");
        var result = new Dictionary<string, string>(StringComparer.Ordinal); long bytes = 0;
        foreach (string name in sourceNames)
        { token.ThrowIfCancellationRequested(); string text = Text(Path.Combine(root, name), 1048576); bytes += Utf8.GetByteCount(text); Require(bytes <= 65536, "SourceLimit"); result.Add(name, text); }
        return result;
    }

    internal static string Full(string path)
    { Require(Path.IsPathFullyQualified(path), "TrustedPath"); path = Path.GetFullPath(path); TraceFileBoundary.RejectLinks(path); return path; }
    internal static string Text(string path, int maximum)
    {
        TraceFileBoundary.RejectLinks(path); using var file = File.OpenRead(path); long size = file.Length;
        Require(size >= 0 && size <= maximum, "InputLimit"); var bytes = new byte[checked((int)size)]; file.ReadExactly(bytes);
        Require(file.ReadByte() == -1 && file.Length == size && new FileInfo(path).Length == size, "SourceChanged");
        int bom = bytes.Length >= 3 && bytes[0] == 239 && bytes[1] == 187 && bytes[2] == 191 ? 3 : 0;
        return Utf8.GetString(bytes, bom, bytes.Length - bom);
    }
    internal static string[] Lines(string path, int cap)
    { var rows = Text(path, 65536).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries); Require(rows.Length <= cap && rows.All(r => r == r.Trim()), "InputManifest"); return rows; }
    internal static string HashFile(string path)
    { TraceFileBoundary.RejectLinks(path); using var file = File.OpenRead(path); Require(file.Length <= 67108864, "InputLimit"); return Convert.ToHexStringLower(SHA256.HashData(file)); }
    internal static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    internal static void Require([DoesNotReturnIf(false)] bool ok, string code)
    { if (!ok) throw new ServiceContractException(code, "The shared R1 workflow input or current authority is unavailable.", code.StartsWith("Stale", StringComparison.Ordinal) ? TraceOperationResult.Stale : TraceOperationResult.InvalidRequest); }
}
