using System.Reflection;
using System.Text;
using System.Text.Json;
using CSharpHDL.Clocks;
using CSharpHDL.Compiler;
using CSharpHDL.Generators;
using CSharpHDL.Model;
using CSharpHDL.Protocol;
using CSharpHDL.Runtime;
using CSharpHDL.Traces;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using static CSharpHDL.Services.Composition.CompositionData;

namespace CSharpHDL.Services.Composition;

internal sealed class CompositionSourceSnapshot
{
    internal required LoadedModel Loaded { get; init; }
    internal required ModelDescriptor Descriptor { get; init; }
    internal required CSharpCompilation Compilation { get; init; }
    internal required IReadOnlyDictionary<string, IrSourceFile> Sources { get; init; }
    internal required JsonElement Bundle { get; init; }
    internal required string BundleHash { get; init; }
    internal required string ProjectHash { get; init; }
    internal required string ProducerFingerprint { get; init; }
    internal required IReadOnlyDictionary<string, CompositionCurrentFile> Files { get; init; }
    internal required CompositionWorkspaceState Workspace { get; init; }
    internal required string ScenarioHash { get; init; }
    internal required IReadOnlyList<CompositionScenario> Scenarios { get; init; }
    internal string[]? CaptureSignals { get; init; }
    internal int CanonicalBytes { get; init; }
    internal CompositionReport? Structural { get; init; }
}

/// <summary>Ordinary saved files and real current generator output are the only current model authority.</summary>
internal sealed class CompositionCurrentSourceHost
{
    private readonly CompositionProjectOptions options;
    private readonly string root, project, bundlePath, scenarioPath, statePath, compilerPath;
    private readonly string compilerManifestHash, registeredBundleHash, registeredProjectHash, registeredScenarioHash;
    private readonly (string Path, string Hash)[] compilerFiles;
    private readonly PortableExecutableReference[] references;
    private readonly string compilerFingerprint;
    private readonly string workspaceOwner;
    private int ScenarioBytes => options.Sustained ? SustainedScenarioBytes : 1048576;

    internal CompositionCurrentSourceHost(CompositionProjectOptions options, CancellationToken token)
    {
        this.options = options;
        Need(Path.IsPathFullyQualified(options.WorkspaceRoot), "Configuration", "A trusted absolute workspace root is required.");
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.WorkspaceRoot));
        project = WorkspacePath(root, options.ProjectPath); bundlePath = WorkspacePath(root, options.SelectionBundlePath);
        scenarioPath = WorkspacePath(root, options.ScenarioCatalogPath);
        Need(options.SelectionKind is "composition" or "repeated-producer" || options.Sustained, "SelectionKind", "An explicit finite M32 selection is required.");
        string Trusted(string path) { Need(Path.IsPathFullyQualified(path), "Configuration", "Trusted compiler/state registrations require absolute paths."); TraceFileBoundary.RejectLinks(path); return Path.GetFullPath(path); }
        compilerPath = Trusted(options.CompilerInputsPath); statePath = Trusted(options.WorkspaceStatePath);
        registeredProjectHash = FileHash(project, 1048576); registeredBundleHash = FileHash(bundlePath, 16777216); registeredScenarioHash = FileHash(scenarioPath, ScenarioBytes);
        var state = State(statePath); Need(!state.Dirty, "DirtySource", "Save current source before admission.", TraceOperationResult.Stale); workspaceOwner = state.OwnerId;
        byte[] bytes = Read(compilerPath, 262144); compilerManifestHash = Hash(bytes);
        var manifest = CanonicalJson.Parse(bytes, 262144); Closed(manifest, "schema", "references", "producers");
        Need(Text(manifest, "schema") == "chdl.services.m32.compiler-inputs.v1", "CompilerInputs", "Exact trusted compiler-input manifest required.");
        var refRows = manifest.GetProperty("references").EnumerateArray().ToArray();
        Need(refRows.Length == 168, "CompilerInputs", "Exactly 167 .NET10 reference assemblies plus the actual HDL abstraction assembly are required.");
        var pins = new List<(string Path, string Hash)>(); var seen = new HashSet<string>(StringComparer.Ordinal);
        string Admit(JsonElement row)
        {
            Closed(row, "path", "sha256"); string path = Trusted(Text(row, "path", 4096)), hash = Text(row, "sha256");
            Need(path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && seen.Add(path) && FileHash(path) == hash, "StaleCompiler", "Actual compiler reference bytes differ from their trusted pin.", TraceOperationResult.Stale);
            pins.Add((path, hash)); return path;
        }
        var refPaths = refRows.Select(Admit).ToArray();
        Need(refPaths.Count(p => p == typeof(ModuleAttribute).Assembly.Location) == 1 &&
            refPaths.Select(Path.GetFileName).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 168 &&
            refPaths.Any(p => Path.GetFileName(p) == "System.Runtime.dll"), "CompilerInputs", "The actual abstraction and unique .NET reference roster are required.");
        var actualAssemblies = new[] { typeof(HardwareGenerator).Assembly, typeof(CompilationFrontend).Assembly, typeof(ModelDescriptor).Assembly,
            typeof(RuntimeSession).Assembly, typeof(CompositionInspector).Assembly, typeof(ModuleAttribute).Assembly,
            typeof(CSharpCompilation).Assembly, typeof(Compilation).Assembly, typeof(CompositionServiceApplication).Assembly,
            typeof(ServiceContractException).Assembly, typeof(CanonicalJson).Assembly, typeof(HardwareModel).Assembly,
            typeof(TraceFileBoundary).Assembly }.Distinct().OrderBy(a => a.GetName().Name, StringComparer.Ordinal).ToArray();
        var producers = manifest.GetProperty("producers").EnumerateArray().ToArray();
        Need(producers.Length == actualAssemblies.Length, "CompilerInputs", "The complete actual generator/verifier/service producer roster is required.");
        foreach (var row in producers)
        {
            token.ThrowIfCancellationRequested(); Closed(row, "name", "path", "sha256");
            string name = Text(row, "name"), path = Trusted(Text(row, "path", 4096)), hash = Text(row, "sha256");
            var assembly = actualAssemblies.SingleOrDefault(a => Path.GetFileName(a.Location) == name);
            Need(assembly is not null && assembly.Location == path && FileHash(path) == hash && !pins.Any(p => p.Path == path && p.Hash != hash),
                "StaleCompiler", "Manifest must identify the actual loaded producer assembly bytes.", TraceOperationResult.Stale);
            pins.Add((path, hash));
        }
        Need(producers.Select(p => Text(p, "name")).Distinct(StringComparer.Ordinal).Count() == producers.Length, "CompilerInputs", "Actual producer names must be unique.");
        compilerFiles = pins.Distinct().ToArray(); references = refPaths.Select(p => MetadataReference.CreateFromFile(p)).ToArray();
        compilerFingerprint = HashObject(new { schema = "chdl.services.m32.producer.v1", profile = "m31-v1", language = "CSharp14",
            compilerManifestHash, files = compilerFiles.Select(p => new { name = Path.GetFileName(p.Path), sha256 = p.Hash }).OrderBy(p => p.name, StringComparer.Ordinal) });
        CheckCompiler(token);
    }

    internal void CheckCompiler(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Need(FileHash(compilerPath, 262144) == compilerManifestHash, "StaleCompiler", "The trusted compiler selection changed; reopen the owning service.", TraceOperationResult.Stale);
        foreach (var pin in compilerFiles) { token.ThrowIfCancellationRequested(); Need(FileHash(pin.Path) == pin.Hash, "StaleCompiler", "Actual compiler/reference/producer bytes changed.", TraceOperationResult.Stale); }
    }

    internal CompositionSourceSnapshot Compile(string variant, CancellationToken token)
    {
        CheckCompiler(token); var state = State(statePath);
        Need(state.OwnerId == workspaceOwner && !state.Dirty, "StaleWorkspace", "Current saved source must belong to this clean workspace owner.", TraceOperationResult.Stale);
        byte[] bundleBytes = Read(bundlePath, 16777216); var bundle = CanonicalJson.Parse(bundleBytes, 16777216);
        Need(Text(bundle, "schema") == "chdl.mixed.m32.source-bundle.v1", "SelectionSchema", "A genuine M32 source-selection bundle is required.");
        Need(Hash(bundleBytes) == registeredBundleHash && FileHash(project, 1048576) == registeredProjectHash && FileHash(scenarioPath, ScenarioBytes) == registeredScenarioHash,
            "StaleConfiguration", "The registered project, source roster/defines or scenario selection changed; reopen with a new explicit operator registration.", TraceOperationResult.Stale);
        var projectBinding = bundle.GetProperty("serviceAdmission");
        Closed(projectBinding, "schema", "projectPath", "projectSha256", "configurationId", "parseDefines", "sourcePaths", "compilerInputsSha256");
        Need(Text(projectBinding, "schema") == "chdl.services.m32.project-selection.v1" && Text(projectBinding, "projectPath", 512) == options.ProjectPath &&
            Text(projectBinding, "projectSha256") == registeredProjectHash && Text(projectBinding, "compilerInputsSha256") == compilerManifestHash,
            "ProjectConfiguration", "The operator's exact evaluated project/reference/source selection must match the current registered physical inputs.", TraceOperationResult.Stale);
        string[] defines = bundle.GetProperty("parseDefines").EnumerateArray().Select(v => v.GetString()!).ToArray();
        Need(defines.Length <= 16 && defines.Distinct(StringComparer.Ordinal).Count() == defines.Length && defines.All(v => v.Length is > 0 and <= 64 && v.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')),
            "Configuration", "Finite explicit source defines are required.");
        Need(projectBinding.GetProperty("parseDefines").EnumerateArray().Select(v => v.GetString()).SequenceEqual(defines, StringComparer.Ordinal) &&
            projectBinding.GetProperty("sourcePaths").EnumerateArray().Select(v => v.GetString()).SequenceEqual(bundle.GetProperty("sources").EnumerateArray().Select(v => v.GetProperty("path").GetString()), StringComparer.Ordinal) &&
            Text(projectBinding, "configurationId") == (options.SelectionKind == "repeated-producer" ? "m32-repeat-producer-w5-s2-v1" : Text(bundle.GetProperty("configuration"), "id")),
            "ProjectConfiguration", "Actual finite source roster, parse defines and selected configuration must equal the operator's evaluated project binding.", TraceOperationResult.Stale);
        var parse = new CSharpParseOptions(LanguageVersion.CSharp14, preprocessorSymbols: defines);
        var files = new Dictionary<string, CompositionCurrentFile>(StringComparer.Ordinal); var trees = new List<SyntaxTree>(); long total = 0;
        int sourceCap = options.Sustained ? MultiClockMetadata.MaximumResolvedSourceFiles : 64;
        int closureCap = options.Sustained ? MultiClockMetadata.MaximumResolvedSourceCharacters : 1048576;
        foreach (var row in bundle.GetProperty("sources").EnumerateArray())
        {
            token.ThrowIfCancellationRequested(); string name = Relative(Text(row, "path", 512));
            Need(files.Count < sourceCap && !files.ContainsKey(name), "SourceLimit", $"Use a distinct current source roster of at most {sourceCap} files.", TraceOperationResult.ResourceLimit);
            string physical = WorkspacePath(root, name); byte[] bytes = Read(physical, 1048576); total += bytes.Length;
            Need(total <= closureCap, "SourceLimit", $"Current source closure requires {total} bytes and admits at most {closureCap}.", TraceOperationResult.ResourceLimit);
            string text = Utf8.GetString(bytes), hash = Hash(bytes); string? baseline = row.TryGetProperty("sha256", out var h) ? h.GetString() : null;
            string role = row.TryGetProperty("role", out var r) ? r.GetString() ?? "" : "";
            string language = name.Contains("/Imported/producer/", StringComparison.Ordinal) ? "Verilog" : name.Contains("/Imported/consumer/", StringComparison.Ordinal) ? "VHDL" : "CSharp";
            string? baselineMap = null;
            if (language != "CSharp" && bundle.TryGetProperty("originalEmissions", out var emissions))
            {
                string key = language == "Verilog" ? "producer" : "consumer";
                if (emissions.TryGetProperty(key, out var emission) && emission.TryGetProperty("map", out var map)) baselineMap = CanonicalJson.Hash(map);
            }
            files.Add(name, new(name, physical, text, hash, bytes.Length, baseline, language, baselineMap));
            trees.Add(CSharpSyntaxTree.ParseText(text, parse, name, Encoding.UTF8, cancellationToken: token));
        }
        Need(files.Count > 0, "SourceSelection", "No empty source selection.");
        string projectHash = FileHash(project, 1048576), scenarioHash = FileHash(scenarioPath, 1048576);
        var compilation = CSharpCompilation.Create("M32_Service_Current_" + Hash(bundleBytes)[..16], trees, references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, deterministic: true));
        GeneratorDriver driver = CSharpGeneratorDriver.Create([new HardwareGenerator().AsSourceGenerator()], parseOptions: parse, optionsProvider: new Options());
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var generated, out var diagnostics, token);
        var errors = diagnostics.Concat(generated.GetDiagnostics(token)).Where(d => d.Severity == DiagnosticSeverity.Error).Take(25).ToArray();
        Need(errors.Length == 0, "CurrentSourceRejected", "Actual source generator/compilation rejected the saved current source: " + string.Join("; ", errors.Take(24).Select(d => d.Id)), TraceOperationResult.Stale);
        var descriptors = new List<ModelDescriptor>();
        foreach (var item in driver.GetRunResult().Results.SelectMany(r => r.GeneratedSources))
        foreach (var expression in item.SyntaxTree.GetRoot(token).DescendantNodes().OfType<ObjectCreationExpressionSyntax>())
        {
            token.ThrowIfCancellationRequested(); if (!expression.Type.ToString().EndsWith("ModelDescriptor", StringComparison.Ordinal)) continue;
            var args = expression.ArgumentList!.Arguments;
            Need(args.Count == 4, "GeneratorDescriptor", "The genuine descriptor requires four generated arguments.");
            string Literal(int index)
            {
                Need(args[index].Expression is LiteralExpressionSyntax literal && literal.IsKind(SyntaxKind.StringLiteralExpression),
                    "GeneratorDescriptor", "The descriptor requires generated string literals.");
                return ((LiteralExpressionSyntax)args[index].Expression).Token.ValueText;
            }
            string canonical;
            if (args[1].Expression is InvocationExpressionSyntax invocation &&
                invocation.Expression.ToString() == "global::System.Text.Encoding.UTF8.GetString" &&
                invocation.ArgumentList.Arguments.Count == 1 &&
                invocation.ArgumentList.Arguments[0].Expression is LiteralExpressionSyntax payload &&
                payload.IsKind(SyntaxKind.Utf8StringLiteralExpression))
                canonical = payload.Token.ValueText;
            else canonical = Literal(1);
            descriptors.Add(new(Literal(0), canonical, Literal(2), Literal(3)));
        }
        var descriptor = descriptors.Single(d => d.Name == Text(bundle, "rootType", 1024));
        int canonicalBytes = Utf8.GetByteCount(descriptor.CanonicalIr);
        Need(canonicalBytes <= (options.Sustained ? SustainedModelBytes : 2097152), "ModelLimit", "Current native canonical IR exceeds the selected service envelope.", TraceOperationResult.ResourceLimit);
        var proof = ResolvedLogicCurrentSources.Revalidate(compilation, descriptor, token: token);
        var loaded = RuntimeLoader.Load(descriptor, proof.Sources, RuntimeLimits(options.Sustained), token);
        Need(loaded.SourceMode == RuntimeSourceMode.CurrentCatalogVerified && IrProfile.IsM31(loaded.Model.Profile) && loaded.Model.Profile.Schema == 6,
            "UnsupportedProfile", "Actual schema6 M31 current-source admission is required.", TraceOperationResult.Unsupported);
        Need(options.Sustained
                ? loaded.Model.Storage.Count <= SustainedStorage && loaded.Model.Instances.Count <= MultiClockMetadata.MaximumResolvedInstances &&
                    loaded.ClockIds.Count is >= 2 and <= MultiClockMetadata.MaximumResolvedRoots && loaded.ClockDomains.Count <= MultiClockMetadata.MaximumResolvedDomains
                : loaded.Model.Storage.Count <= 256 && loaded.ClockIds.Count == 2,
            "ModelLimit", "The finite catalog and actual canonical root clocks must fit the selected service envelope.", TraceOperationResult.ResourceLimit);
        CompositionReport? structural = null;
        if (options.SelectionKind == "composition")
        {
            structural = CompositionAdmission.Analyze(loaded, descriptor, proof.Sources, bundle, defines, variant, token);
            Need(structural.StructuralStatus == "Passed", "CompositionRefused", "Current source/model structure was refused by the M32 composition inspector.", TraceOperationResult.Unsupported);
        }
        else if (!options.Sustained) CompositionAdmission.Repeated(loaded, files, variant);
        string[]? captureSignals = options.Sustained ? ReadCaptureSignals(bundle, loaded) : null;
        var scenarios = ReadScenarios(loaded, token);
        var snapshot = new CompositionSourceSnapshot { Loaded = loaded, Descriptor = descriptor, Compilation = compilation, Sources = proof.Sources, Bundle = bundle,
            BundleHash = Hash(bundleBytes), ProjectHash = projectHash, ProducerFingerprint = compilerFingerprint, Files = files,
            Workspace = state, Scenarios = scenarios, ScenarioHash = scenarioHash, Structural = structural,
            CaptureSignals = captureSignals, CanonicalBytes = canonicalBytes };
        CheckCurrent(snapshot, token); return snapshot;
    }

    internal void CheckCurrent(CompositionSourceSnapshot snapshot, CancellationToken token)
    {
        CheckCompiler(token); var state = State(statePath);
        Need(state == snapshot.Workspace && !state.Dirty, "StaleWorkspace", "Dirty source or a changed owner/generation retired current authority.", TraceOperationResult.Stale);
        Need(FileHash(project, 1048576) == snapshot.ProjectHash && FileHash(bundlePath, 16777216) == snapshot.BundleHash && FileHash(scenarioPath, ScenarioBytes) == snapshot.ScenarioHash,
            "StaleConfiguration", "Project, selection or scenario configuration changed; explicitly evaluate again.", TraceOperationResult.Stale);
        foreach (var file in snapshot.Files.Values) { token.ThrowIfCancellationRequested(); Need(FileHash(file.PhysicalPath, 1048576) == file.Sha256, "StaleSource", "Actual saved C# source changed; explicitly evaluate again.", TraceOperationResult.Stale); }
    }

    private IReadOnlyList<CompositionScenario> ReadScenarios(LoadedModel loaded, CancellationToken token)
    {
        var data = CanonicalJson.Parse(Read(scenarioPath, ScenarioBytes), ScenarioBytes); Closed(data, "schema", "scenarios");
        Need(Text(data, "schema") == "chdl.services.m32.scenarios.v1", "ScenarioSchema", "A drive-only trusted scenario catalog is required.");
        var scenarios = new List<CompositionScenario>();
        var inputs = loaded.Model.Storage.Where(s => s.Instance == loaded.Model.Root && s.Kind == IrStorageKind.Input).ToDictionary(s => s.Key[(s.Key.LastIndexOf('.') + 1)..], StringComparer.Ordinal);
        RuntimeValue Value(string name, string raw)
        { Need(inputs.TryGetValue(name, out var cell) && loaded.Bindings[cell!.Id].OwnerKind == RuntimeOwnerKind.ExternalInput, "InputOwnership", "Scenario drives must identify actual typed root external inputs."); return RuntimeValue.CreateM31(cell!.Type, raw); }
        foreach (var row in data.GetProperty("scenarios").EnumerateArray())
        {
            token.ThrowIfCancellationRequested(); Closed(row, "id", "inputSeeds", "events");
            Need(scenarios.Count < 16, "ScenarioLimit", "At most sixteen explicitly registered scenarios.", TraceOperationResult.ResourceLimit);
            string id = Text(row, "id"); Need(scenarios.All(s => s.Id != id), "ScenarioSelection", "Scenario IDs must be distinct.");
            var seeds = new Dictionary<string, RuntimeValue>(StringComparer.Ordinal);
            foreach (var seed in row.GetProperty("inputSeeds").EnumerateObject()) { var value = Value(seed.Name, seed.Value.GetString()!); seeds.Add(inputs[seed.Name].Id, value); }
            Need(seeds.Count == inputs.Count, "InputSeeds", "Every actual root input must have an explicit seed.");
            var events = new List<RuntimeInputEvent>(); int timestamps = 0; RuntimeTime? previous = null;
            foreach (var item in row.GetProperty("events").EnumerateArray())
            {
                token.ThrowIfCancellationRequested(); Closed(item, "timeFs", "assignments"); string text = Decimal(item, "timeFs"); var time = RuntimeTime.Parse(text);
                Need(timestamps++ < (options.Sustained ? 32768 : 4096) && (previous is null || time.CompareTo(previous.Value) > 0) && time.CompareTo(RuntimeTime.Parse("0")) > 0,
                    "ScenarioOrder", "Explicit event timestamps must be positive and strictly increasing."); previous = time;
                foreach (var assignment in item.GetProperty("assignments").EnumerateObject())
                { Need(events.Count < (options.Sustained ? 131072 : 8192), "EventLimit", "Scenario event cap exhausted.", TraceOperationResult.ResourceLimit); var value = Value(assignment.Name, assignment.Value.GetString()!); events.Add(new("m32-event-" + events.Count, time, inputs[assignment.Name].Id, value)); }
            }
            Need(events.Count > 0, "ScenarioSelection", "A finite explicit event calendar is required."); scenarios.Add(new(id, seeds, events, CanonicalJson.Hash(row)));
        }
        Need(scenarios.Count > 0, "ScenarioSelection", "An explicit scenario catalog is required."); return scenarios;
    }

    private static string[] ReadCaptureSignals(JsonElement bundle, LoadedModel loaded)
    {
        var rows = bundle.GetProperty("historySignals");
        Need(rows.ValueKind == JsonValueKind.Array && rows.GetArrayLength() is > 0 and <= 64,
            "HistorySignals", "Select a finite set of actual native history signals.");
        var selected = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows.EnumerateArray())
        {
            Closed(row, "instancePath", "storageKey");
            string instance = Text(row, "instancePath"), key = Text(row, "storageKey");
            var matches = loaded.Model.Storage.Where(s => s.Instance == instance && s.Key == key).Take(2).ToArray();
            Need(matches.Length == 1 && selected.Add(matches[0].Id), "HistorySignals", "History selectors must identify distinct concrete native signals.");
        }
        selected.UnionWith(loaded.ClockIds);
        Need(selected.Count <= 64 && selected.Sum(id => (long)loaded.Bindings[id].Storage.Type.Width) <= 4096,
            "HistorySignals", "Selected history and actual clocks exceed the capture envelope.", TraceOperationResult.ResourceLimit);
        Need(loaded.ClockIds.All(id => loaded.Bindings[id].OwnerKind == RuntimeOwnerKind.ExternalInput &&
                loaded.Bindings[id].Storage.Instance == loaded.Model.Root),
            "ClockBinding", "A sustained composition requires actual canonical root input clocks.", TraceOperationResult.ForeignContext);
        return selected.Order(StringComparer.Ordinal).ToArray();
    }
    private sealed class Options : AnalyzerConfigOptionsProvider
    {
        private sealed class Values : AnalyzerConfigOptions
        { public override bool TryGetValue(string key, out string value) { value = key == "build_property.CSharpHdlProfile" ? "m31-v1" : ""; return key == "build_property.CSharpHdlProfile"; } }
        public override AnalyzerConfigOptions GlobalOptions { get; } = new Values();
        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => GlobalOptions;
        public override AnalyzerConfigOptions GetOptions(AdditionalText text) => GlobalOptions;
    }
}
