using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using CSharpHDL.Model;

namespace CSharpHDL.Runner;

/// <summary>Trusted host preparation only. A serialized request cannot register a factory or CLR type.</summary>
public interface IRunnerCaseFactory
{
    RunnerCaseData Prepare(RunnerRequest request, CancellationToken cancellationToken);
}

/// <summary>Unexecuted data; the execution service must still perform actual native admission.</summary>
public sealed class RunnerCaseData
{
    public RunnerCaseData(ModelDescriptor descriptor, IReadOnlyDictionary<string, IrSourceFile> currentSources, JsonElement specification)
    {
        Descriptor = descriptor ?? throw new ArgumentNullException(nameof(descriptor));
        ArgumentNullException.ThrowIfNull(currentSources);
        if (currentSources.Count > 100_000) throw RunnerJson.Error("ResourceLimit", "Source catalog count exceeds the finite profile.");
        CurrentSources = new ReadOnlyDictionary<string, IrSourceFile>(currentSources.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal));
        Specification = specification.Clone();
    }
    public ModelDescriptor Descriptor { get; }
    public IReadOnlyDictionary<string, IrSourceFile> CurrentSources { get; }
    public JsonElement Specification { get; }
}

public sealed class RunnerCaseMetadata
{
    internal RunnerCaseMetadata(JsonElement data, string factoryIdentity, bool factoryAvailable)
    {
        Data = data.Clone(); FactoryAvailable = factoryAvailable;
        Id = data.GetProperty("id").GetString()!;
        RequiredAssertionIds = Array.AsReadOnly(data.GetProperty("requiredAssertionIds").EnumerateArray().Select(x => x.GetString()!).ToArray());
        var values = new Dictionary<string, object?>
        {
            ["caseId"] = Id, ["caseVersion"] = 1, ["modelId"] = Text("modelId"), ["contentHash"] = Text("contentHash"),
            ["sourceCatalogHash"] = Text("sourceCatalogHash"), ["caseTemplateHash"] = Text("caseTemplateHash"),
            ["checkSpecHash"] = Text("checkSpecHash"), ["goalHash"] = Text("goalHash"),
            ["implementationHash"] = RunnerJson.Hash(RunnerJson.Parse(JsonSerializer.Serialize(new[] { RunnerIdentity.InputFingerprint, Text("caseTemplateHash"), factoryIdentity }))),
            ["nativeDigest"] = RunnerIdentity.NativeDigest, ["nativeSchema"] = 1, ["irProfile"] = "m02-v1", ["semantics"] = "m01-v1",
            ["sourceMode"] = "CurrentCatalogVerified", ["runnerProfile"] = RunnerIdentity.RunnerProfile,
            ["testPlatformProfile"] = RunnerIdentity.TestPlatformProfile, ["sdk"] = RunnerIdentity.Sdk
        };
        Context = RunnerJson.Parse(JsonSerializer.Serialize(values));
    }
    internal JsonElement Data { get; }
    public string Id { get; }
    public IReadOnlyList<string> RequiredAssertionIds { get; }
    public bool FactoryAvailable { get; }
    public JsonElement Context { get; }
    public JsonElement Parameters => Data.GetProperty("parameters");
    public JsonElement Sources => Data.GetProperty("sources");
    public RunnerLimits DefaultLimits => RunnerLimits.Defaults.WithNativeOverrides(Data.GetProperty("nativeOverrides"));
    public string DefaultSeed => Data.GetProperty("generator").GetProperty("seed").GetString()!;
    public JsonElement Generator => RunnerJson.Parse(JsonSerializer.Serialize(new { id = Data.GetProperty("generator").GetProperty("id").GetString(), version = "1" }));
    private string Text(string name) => Data.GetProperty(name).GetString()!;

    internal void ValidateParameters(JsonElement parameters, string seed)
    {
        var provided = parameters.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.Ordinal);
        var defaults = Parameters.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.Ordinal);
        if (!provided.Keys.Order(StringComparer.Ordinal).SequenceEqual(defaults.Keys.Order(StringComparer.Ordinal)))
            throw RunnerJson.Error("Parameters", "Parameters must exactly match the registered case fields.");
        foreach (var pair in provided)
        {
            if (pair.Key == "cycles" && Data.GetProperty("variableCycles").GetBoolean())
            {
                if (!int.TryParse(pair.Value, NumberStyles.None, CultureInfo.InvariantCulture, out int cycles) || cycles is < 1 or > 256 || cycles.ToString(CultureInfo.InvariantCulture) != pair.Value)
                    throw RunnerJson.Error("Parameters", "Counter cycles exceed the qualified integer range.");
            }
            else if (pair.Value != defaults[pair.Key]) throw RunnerJson.Error("Parameters", "The registered case parameter is fixed.");
        }
        if (!Data.GetProperty("variableSeed").GetBoolean() && seed != DefaultSeed)
            throw RunnerJson.Error("Seed", "This literal case has a fixed declared seed.");
    }
}

/// <summary>Immutable compiled metadata and explicit trusted factories; listing never prepares a case.</summary>
public sealed class RunnerRegistry
{
    private readonly IReadOnlyDictionary<string, RunnerCaseMetadata> cases;
    private readonly IReadOnlyDictionary<string, IRunnerCaseFactory> factories;
    private readonly IReadOnlyDictionary<string, string> factoryIdentities;
    private readonly JsonElement catalog;
    private readonly IReadOnlyDictionary<string, JsonElement> specifications;
    public static RunnerRegistry BuiltIn { get; } = new(RunnerIdentity.Resource("CSharpHDL.Runner.Catalog.v1.json"),
        new Dictionary<string, IRunnerCaseFactory>(), new Dictionary<string, string>());

    private RunnerRegistry(JsonElement catalog, IReadOnlyDictionary<string, IRunnerCaseFactory> factories, IReadOnlyDictionary<string, string> identities, IReadOnlyDictionary<string, JsonElement>? specifications = null)
    {
        this.specifications = new ReadOnlyDictionary<string, JsonElement>((specifications ?? RunnerIdentity.Resource("CSharpHDL.Runner.Cases.v1.json").GetProperty("cases").EnumerateArray().ToDictionary(c => c.GetProperty("id").GetString()!, c => c.Clone(), StringComparer.Ordinal)).ToDictionary(p => p.Key, p => p.Value.Clone(), StringComparer.Ordinal));
        this.catalog = catalog.Clone();
        this.factories = new ReadOnlyDictionary<string, IRunnerCaseFactory>(factories.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal));
        factoryIdentities = new ReadOnlyDictionary<string, string>(identities.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal));
        var metadata = catalog.GetProperty("cases").EnumerateArray().Select(d => new RunnerCaseMetadata(d,
            identities.TryGetValue(d.GetProperty("id").GetString()!, out var hash) ? hash : new string('0', 64), factories.ContainsKey(d.GetProperty("id").GetString()!))).ToArray();
        if (metadata.Length is < 1 or > 64 || metadata.Select(c => c.Id).Distinct(StringComparer.Ordinal).Count() != metadata.Length)
            throw RunnerJson.Error("Metadata", "Invalid bounded registered-case metadata.");
        cases = new ReadOnlyDictionary<string, RunnerCaseMetadata>(metadata.ToDictionary(c => c.Id, StringComparer.Ordinal));
        Cases = Array.AsReadOnly(metadata.OrderBy(c => c.Id, StringComparer.Ordinal).ToArray());
    }

    public IReadOnlyList<RunnerCaseMetadata> Cases { get; }
    public RunnerCaseMetadata Get(string id) => cases.TryGetValue(id, out var metadata) ? metadata : throw RunnerJson.Error("UnsupportedCase", "Case identity is not explicitly registered.");
    public RunnerRegistry WithFactory(string id, IRunnerCaseFactory factory, string implementationIdentity)
    {
        _ = Get(id); ArgumentNullException.ThrowIfNull(factory);
        if (implementationIdentity.Length != 64 || implementationIdentity.Any(c => c is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))
            throw RunnerJson.Error("Identity", "Trusted factory implementation identity must be a lowercase SHA256.");
        var next = factories.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal); next[id] = factory;
        var ids = factoryIdentities.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal); ids[id] = implementationIdentity;
        return new(catalog, next, ids, specifications);
    }

    /// <summary>Trusted compiled host extension only; no request can install a case or replace frozen definitions.</summary>
    public RunnerRegistry WithTrustedDefinitions(JsonElement metadata, JsonElement definitions)
    {
        var extra = metadata.GetProperty("cases").EnumerateArray().ToArray();
        var specs = definitions.GetProperty("cases").EnumerateArray().ToArray();
        if (extra.Length == 0 || extra.Length + cases.Count > 64 || specs.Length != extra.Length)
            throw RunnerJson.Error("Metadata", "Trusted case extension exceeds the bounded registry.");
        var next = specifications.ToDictionary(p => p.Key, p => p.Value.Clone(), StringComparer.Ordinal);
        foreach (var row in extra)
        {
            string id = row.GetProperty("id").GetString()!;
            if (cases.ContainsKey(id) || next.ContainsKey(id)) throw RunnerJson.Error("Metadata", "Trusted definitions cannot replace a registered case.");
            var matches = specs.Where(s => s.GetProperty("id").GetString() == id).ToArray();
            if (matches.Length != 1 || RunnerJson.Hash(matches[0]) != row.GetProperty("caseTemplateHash").GetString())
                throw RunnerJson.Error("Metadata", "Trusted case metadata/specification binding differs.");
            next.Add(id, matches[0].Clone());
        }
        var combined = RunnerJson.Parse(JsonSerializer.Serialize(new { schema = "chdl.runner.catalog.v1", cases = catalog.GetProperty("cases").EnumerateArray().Concat(extra) }));
        return new(combined, factories, factoryIdentities, next);
    }

    public RunnerCaseData PrepareTrustedCase(RunnerRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Operation is not ("run" or "start") || request.CaseId is null)
            throw RunnerJson.Error("Operation", "Case preparation requires an explicit run/start request.");
        RunnerWire.ValidateRequestAuthority(request.Data, this);
        if (!factories.TryGetValue(request.CaseId, out var factory))
            throw RunnerJson.Error("MissingPrerequisite", "The registered case has no configured model/testbench factory.");
        cancellationToken.ThrowIfCancellationRequested();
        return factory.Prepare(request, cancellationToken);
    }

    public JsonElement GetCaseSpecification(RunnerRequest request)
    {
        ValidateExecutionRequest(request);
        var value = specifications[request.CaseId!];
        if (RunnerJson.Hash(value) != Get(request.CaseId!).Context.GetProperty("caseTemplateHash").GetString())
            throw RunnerJson.Error("StaleContext", "Compiled case specification differs from frozen authority.");
        return value.Clone();
    }

    /// <summary>Original immutable required-check metadata; resolving it prepares no session and performs no source read.</summary>
    public JsonElement ResolveRequiredCheck(RunnerRequest request, string assertionId)
    {
        ValidateExecutionRequest(request);
        var rows = RunnerCheckDefinitions.Resolve(Get(request.CaseId!), request.Parameters, request.Seed).EnumerateArray().Where(x => x.GetProperty("id").GetString() == assertionId).ToArray();
        if (rows.Length != 1) throw RunnerJson.Error("AssertionNotFound", "Required assertion identity is not uniquely registered.");
        return RunnerJson.Parse(JsonSerializer.Serialize(new { checkPlanIdentity = RunnerWire.RequiredCheckPlanIdentity(request.Data.GetProperty("expectedContext"), request.Parameters, request.Seed), definition = rows[0], assumptions = GetCaseSpecification(request).GetProperty("assumptions"), completion = GetCaseSpecification(request).GetProperty("completion") }));
    }

    private void ValidateExecutionRequest(RunnerRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Operation is not ("run" or "start") || request.CaseId is null) throw RunnerJson.Error("Operation", "Explicit registered execution request required.");
        RunnerWire.ValidateRequestAuthority(request.Data, this);
    }

    public JsonElement Capabilities(string operation = "capabilities")
    {
        if (operation is not ("capabilities" or "cases")) throw RunnerJson.Error("Operation", "Metadata operation is unsupported.");
        var defaults = RunnerLimits.Defaults;
        var value = RunnerJson.Parse(JsonSerializer.Serialize(new
        {
            schema = "chdl.runner.capability.v1", operation, runnerProfile = RunnerIdentity.RunnerProfile,
            testPlatformProfile = RunnerIdentity.TestPlatformProfile, nativeDigest = RunnerIdentity.NativeDigest,
            sdk = RunnerIdentity.Sdk, implementationHash = RunnerIdentity.InputFingerprint,
            operations = new[] { "capabilities", "cases", "run", "start", "status", "cancel", "result", "replay", "cleanup" }
                .Select(name => new { name, supported = name is "capabilities" or "cases" }).ToArray(),
            cases = Cases.Select(c => new { context = c.Context, parameters = c.Parameters, generator = c.Generator, defaultSeed = c.DefaultSeed,
                requiredAssertionIds = c.RequiredAssertionIds, defaultLimits = c.DefaultLimits.Data, resourceId = "repository", factoryAvailable = c.FactoryAvailable }).ToArray(),
            valueDomains = new[] { "Logic4", "Bits4", "Predicate" }, limits = defaults.Data,
            prerequisiteAvailability = new { compiledMetadata = true, modelFactories = Cases.All(c => c.FactoryAvailable),
                currentSourcesRevalidated = false, reason = "Metadata only; actual model factories/execution must be configured and inputs revalidated." },
            idempotencyScope = "Configured owned retained store only; identical key/context reuses accepted run, changed context conflicts; guarantee ends with explicit retention cleanup.",
            retention = new { maxRecords = 64, hours = 24, maxStoreBytes = 67_108_864 },
            restartReplaySupport = new { mode = "explicit-fresh-session-only", available = false, maxAttemptsPerRun = 1 }, checkpointResumeUnsupported = true
        }));
        var sealedValue = RunnerJson.Seal(value);
        _ = RunnerWire.Parse(sealedValue, this);
        return sealedValue;
    }
}
