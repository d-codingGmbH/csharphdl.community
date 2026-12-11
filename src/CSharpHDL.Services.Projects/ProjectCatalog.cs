using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Protocol;
using CSharpHDL.Runner.Native;
using CSharpHDL.Runtime;
using CSharpHDL.Traces;

namespace CSharpHDL.Services.Projects;

public sealed class ProjectOptions
{
    public required string WorkspaceRoot { get; init; }
    public required string ProjectPath { get; init; }
    public required string CurrentRoot { get; init; }
    public required string OraclePath { get; init; }
    public string? FreezePath { get; init; }
    public bool SdkProject { get; init; }
    public string? RootMetadataName { get; init; }
    public string? WorkspaceStatePath { get; init; }
    public WaveformOptions? Waveforms { get; init; }
    public LiveOptions? Live { get; init; }
}

/// <summary>Informational passive-discovery counters, not total native test activity. Execution evidence/audit remain independent.</summary>
public static class PassiveCounters
{
    private static long nativeSessionsStarted = 0, hdlBuildsStarted = 0;
    public static long NativeSessionsStarted => Interlocked.Read(ref nativeSessionsStarted);
    public static long HdlBuildsStarted => Interlocked.Read(ref hdlBuildsStarted);
}

/// <summary>Genuine compiled/current R1 discovery and explicitly selected owned native tests.</summary>
public sealed partial class ProjectCatalog : IDisposable
{
    public const string ResourceId = "m25-r1-investigation-v1";
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private sealed record State(string OwnerId, long Generation, bool Dirty);
    private readonly ProjectOptions options;
    private readonly NativeSourceWorkspace workspace;
    private readonly CurrentProject currentProject;
    private readonly NativeModelSnapshot snapshot;
    private readonly State state;
    private readonly string oracleFile, oracleHash, freezeHash;
    private readonly string? freezeFile;
    private readonly JsonElement discovery;
    private readonly JsonElement discoverySummary;
    private bool disposed;
    public ServiceContext Context { get; }
    public static ProjectCatalog Open(ProjectOptions options, CancellationToken cancellation = default)
        => Guard(() => new ProjectCatalog(options, cancellation));
    private ProjectCatalog(ProjectOptions options, CancellationToken cancellation)
    {
        this.options = options;
        Need(Path.IsPathFullyQualified(options.WorkspaceRoot) && Path.IsPathFullyQualified(options.CurrentRoot) &&
            (options.WorkspaceStatePath == null || Path.IsPathFullyQualified(options.WorkspaceStatePath)), "Configuration", "Trusted absolute workspace/current/state roots required.");
        TraceWire.CheckPath(options.ProjectPath); cancellation.ThrowIfCancellationRequested();
        state = ReadState(); Need(!state.Dirty, "DirtySource", "Save current sources before discovery.", TraceOperationResult.Stale);
        string root = Path.GetFullPath(options.WorkspaceRoot);
        Need(options.SdkProject ? options.FreezePath == null && (options.Live == null || options.Live.Sustained) :
            options.FreezePath != null && options.RootMetadataName == null && options.Live?.Sustained != true,
            "Configuration", "Select an SDK model or the legacy frozen project configuration.");
        oracleFile = ProjectFiles.WorkspacePath(root, options.OraclePath);
        freezeFile = options.FreezePath == null ? null : ProjectFiles.WorkspacePath(root, options.FreezePath);
        byte[] oracleBytes = ProjectFiles.Read(oracleFile, DefinitionBytes);
        byte[]? freezeBytes = freezeFile == null ? null : ProjectFiles.Read(freezeFile, 1048576);
        oracleHash = ProjectFiles.HashBytes(oracleBytes); freezeHash = freezeBytes == null ? "" : ProjectFiles.HashBytes(freezeBytes);
        string oracleText = ProjectFiles.Utf8.GetString(oracleBytes);
        var oracle = CanonicalJson.Parse(oracleBytes, DefinitionBytes, cancellation); var freeze = freezeBytes == null ? default : CanonicalJson.Parse(freezeBytes);
        string oraclePath = Path.GetRelativePath(root, oracleFile).Replace(Path.DirectorySeparatorChar, '/');
        if (options.SdkProject)
        {
            Closed(oracle, "schema", "rootMetadataName", "inputSchedule", "assertions");
            Need(oracle.GetProperty("schema").GetString() == "chdl.services.project-tests.v1", "DefinitionSchema", "An SDK project test definition is required.");
            currentProject = new CurrentProject(options, null, null, cancellation);
        }
        else
        {
            Need(oracle.GetProperty("schema").GetString() == "chdl.services.m25.r1-oracle.v1" && freeze.GetProperty("schema").GetString() == "chdl.services.m25.oracle-freeze.v1",
                "DefinitionSchema", "Exact authored oracle/freeze schemas required.");
            var commitment = freeze.GetProperty("oracle");
            Need(commitment.GetProperty("path").GetString() == oraclePath && commitment.GetProperty("sha256").GetString() == oracleHash &&
                commitment.GetProperty("bytes").GetInt64() == oracleBytes.Length && commitment.GetProperty("sourceUtf16Length").GetInt32() == oracleText.Length,
                "DefinitionIntegrity", "Authored assertion definition differs from its external freeze.", TraceOperationResult.IntegrityMismatch);
            var carrier = typeof(R.UartInvestigation).Assembly;
            var catalog = carrier.GetType("CSharpHDL.Generated.ModelCatalog", true)!.GetProperty("All", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException("Compiled model catalog unavailable.");
            currentProject = new CurrentProject(options, ((IEnumerable<ModelDescriptor>)catalog.GetValue(null)!).Single(), carrier, cancellation);
        }
        workspace = currentProject.Workspace;
        var plan = PrepareProject(cancellation); snapshot = plan.Snapshot;
        string? selectedRoot = plan.Context.GetProperty("rootMetadataName").GetString();
        Need(options.SdkProject ? selectedRoot == oracle.GetProperty("rootMetadataName").GetString() :
            selectedRoot == "R.UartInvestigation" && plan.Model.Model.Instances.Count == 8,
            "ProjectSelection", "The selected compiled root must match the test definition.");
        var sourceMap = plan.Map.GetProperty("instances").EnumerateArray().ToDictionary(i => i.GetProperty("instanceId").GetString()!, StringComparer.Ordinal);
        var signalMap = plan.Map.GetProperty("signals").EnumerateArray()
            .ToLookup(s => (s.GetProperty("instancePath").GetString(), s.GetProperty("source").GetProperty("declaration").GetString()));
        var hierarchy = plan.Model.Model.Instances.OrderBy(i => i.Instance, StringComparer.Ordinal).Select(i => new
        {
            instanceId = i.Id, path = i.Instance, parentPath = i.Instance.Contains('/') ? i.Instance[..i.Instance.LastIndexOf('/')] : null,
            type = i.Key, source = TraceSourceSpan.FromJson(sourceMap[i.Id].GetProperty("source"), NativeLimits.MaximumSourceFileBytes)
        }).ToArray();
        var assertions = oracle.GetProperty("assertions").EnumerateArray().ToArray();
        Need((options.SdkProject ? assertions.Length <= MaxSdkCases : assertions.Length == 2) &&
            assertions.Select(a => a.GetProperty("id").GetString()).Distinct(StringComparer.Ordinal).Count() == assertions.Length,
            "DefinitionSelection", "The project requires a bounded set of distinct authored cases.");
        var sdkSpans = options.SdkProject ? ReadExpectationSpans(oracleBytes) : null;
        var tests = assertions.Select((assertion, n) =>
        {
            string id = assertion.GetProperty("id").GetString()!; var selector = assertion.GetProperty("selector");
            if (options.SdkProject)
            {
                Closed(assertion, "id", "kind", "selector", "expected");
                Closed(selector, "instancePath", "member", "declaration", "time", "phase");
                Need(id is { Length: > 0 and <= 192 } && !id.Any(char.IsControl), "DefinitionSelection", "A bounded case identity is required.");
            }
            string path = selector.GetProperty("instancePath").GetString()!, member = selector.GetProperty("member").GetString()!;
            var signal = signalMap[(path, selector.GetProperty("declaration").GetString())]
                .Single(s => s.GetProperty("key").GetString()!.EndsWith("." + member, StringComparison.Ordinal));
            int start, length;
            if (sdkSpans != null) (start, length) = sdkSpans[n];
            else
            {
                var span = freeze.GetProperty("assertionSpans").EnumerateArray().Single(s => s.GetProperty("assertionId").GetString() == id);
                start = span.GetProperty("start").GetInt32(); length = span.GetProperty("length").GetInt32();
                Need(span.GetProperty("jsonPointer").GetString() == "/assertions/" + n.ToString(CultureInfo.InvariantCulture) + "/expected" &&
                    assertion.GetProperty("definitionSource").GetProperty("jsonPointer").GetString() == span.GetProperty("jsonPointer").GetString(),
                    "DefinitionSpan", "Exact frozen assertion span required.");
            }
            Need(start >= 0 && length > 0 && length <= 4096 && start <= oracleText.Length && length <= oracleText.Length - start,
                "DefinitionSpan", "Exact bounded assertion span required.");
            var selectedProperty = CanonicalJson.Parse("{" + oracleText.Substring(start, length) + "}", 4098);
            Closed(selectedProperty, "expected");
            Need(JsonElement.DeepEquals(selectedProperty.GetProperty("expected"), assertion.GetProperty("expected")), "DefinitionSpan", "Frozen span must select the authored expectation.");
            string time = selector.GetProperty("time").GetString()!, phase = selector.GetProperty("phase").GetString()!; _ = TraceTime.Parse(time);
            Need(ServiceWire.Phases.Contains(phase), "DefinitionPhase", "An exact supported observation phase is required.");
            return new { id, label = path + "." + member + " @ " + time + " " + phase, instanceId = signal.GetProperty("instanceId").GetString(), instancePath = path,
                signalId = signal.GetProperty("storageId").GetString(), time, phase,
                definitionSource = TraceSourceSpan.FromJson(JsonSerializer.SerializeToElement(new { path = oraclePath, hash = oracleHash, sourceUtf16Length = oracleText.Length, start, length }), DefinitionBytes) };
        }).ToArray();
        string projectHash = ProjectFiles.Hash(ProjectFiles.WorkspacePath(root, options.ProjectPath));
        string configuration = CanonicalJson.Hash(JsonSerializer.SerializeToElement(new { facade = "chdl.services.r1.request.v1", projectHash, snapshot.CurrentConfigurationHash,
            snapshot.SourceProducerFingerprint, nativeSourceGeneration = snapshot.Generation, oracleHash, freezeHash, state.OwnerId, state.Generation }));
        Context = ServiceWire.ParseContext(ServiceWire.ContextJson(new("m25-r1-discovery-v1", new(ResourceId, ResourceId, configuration,
            plan.Context.GetProperty("modelId").GetString()!, snapshot.CurrentContentHash, plan.Context.GetProperty("sourceCatalogHash").GetString()!,
            plan.Context.GetProperty("sourceCatalogHash").GetString()!, state.Generation.ToString(CultureInfo.InvariantCulture), null, null, null, plan.MapIdentity,
            CanonicalJson.Hash(JsonSerializer.SerializeToElement(new { hierarchy, tests }, Json))), "current", Array.Empty<string>(), new ServiceLimits())));
        var files = currentProject.SourcePaths.Append(options.ProjectPath).Append(oraclePath)
            .Concat(freezeFile == null ? [] : new[] { Path.GetRelativePath(root, freezeFile).Replace(Path.DirectorySeparatorChar, '/') })
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var project = new { projectId = ResourceId, resourceId = ResourceId,
            contextId = Context.ContextId, sourceGeneration = Context.Identity.SourceGeneration, contentHash = snapshot.CurrentContentHash,
            sourceCatalogHash = Context.Identity.SourceCatalogHash, projectFileHash = projectHash, sourceStatus = "Current" };
        var counters = new { nativeSessionsStarted = PassiveCounters.NativeSessionsStarted, hdlBuildsStarted = PassiveCounters.HdlBuildsStarted };
        discovery = JsonSerializer.SerializeToElement(new { schema = "chdl.services.r1.discovery.v1", project, hierarchy, tests, counters, sourceFiles = files }, Json);
        discoverySummary = JsonSerializer.SerializeToElement(new { schema = "chdl.services.r1.discovery.v2", project, counters,
            counts = new { hierarchy = hierarchy.Length, tests = tests.Length, sourceFiles = files.Length } }, Json);
        InitializeTests(plan, oracle, cancellation);
        InitializeLive(plan);
        cancellation.ThrowIfCancellationRequested();
    }

    private static List<(int Start, int Length)> ReadExpectationSpans(ReadOnlySpan<byte> bytes)
    {
        var reader = new Utf8JsonReader(bytes);
        var spans = new List<(int, int)>();
        int previous = 0, characters = 0;
        reader.Read();
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            bool assertions = reader.ValueTextEquals("assertions");
            reader.Read();
            if (!assertions) { reader.Skip(); continue; }
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                {
                    bool expected = reader.ValueTextEquals("expected");
                    int start = (int)reader.TokenStartIndex;
                    reader.Read(); reader.Skip();
                    if (expected)
                    {
                        characters += ProjectFiles.Utf8.GetCharCount(bytes[previous..start]);
                        previous = (int)reader.BytesConsumed;
                        int size = ProjectFiles.Utf8.GetCharCount(bytes[start..previous]);
                        spans.Add((characters, size));
                        characters += size;
                    }
                }
            }
        }
        return spans;
    }

    private bool CurrentDefinitions(CancellationToken token) => ProjectFiles.Hash(oracleFile, DefinitionBytes, token) == oracleHash &&
        (freezeFile == null || ProjectFiles.Hash(freezeFile, 1048576) == freezeHash);
    private State ReadState()
    {
        if (options.WorkspaceStatePath == null) return new("local-host", 1, false);
        var value = CanonicalJson.Parse(ProjectFiles.Read(options.WorkspaceStatePath, 4096), 4096);
        Closed(value, "schema", "ownerId", "generation", "dirty");
        Need(value.GetProperty("schema").GetString() == "chdl.services.r1.workspace-state.v1" && value.GetProperty("generation").TryGetInt64(out long generation) && generation > 0,
            "WorkspaceState", "Owned workspace state requires its exact schema and positive generation.", TraceOperationResult.Stale);
        string owner = value.GetProperty("ownerId").GetString()!;
        Need(owner.Length is > 0 and <= 192 && !owner.Any(char.IsControl), "WorkspaceState", "A bounded workspace owner is required.", TraceOperationResult.Stale);
        return new(owner, value.GetProperty("generation").GetInt64(), value.GetProperty("dirty").GetBoolean());
    }
    private void Refresh(CancellationToken token)
    {
        Need(!disposed, "DisposedHandle", "Discovery host is disposed.", TraceOperationResult.Unavailable); token.ThrowIfCancellationRequested(); var now = ReadState();
        Need(!now.Dirty && now.OwnerId == state.OwnerId && now.Generation == state.Generation, "StaleWorkspace", "Workspace is dirty or its owner/generation changed; explicitly refresh.", TraceOperationResult.Stale);
        Need(CurrentDefinitions(token), "StaleDefinition", "Authored case definitions changed; explicitly refresh.", TraceOperationResult.Stale);
        var fresh = workspace.Read(token);
        Need(fresh.CurrentContentHash == snapshot.CurrentContentHash && fresh.CurrentConfigurationHash == snapshot.CurrentConfigurationHash &&
            fresh.SourceProducerFingerprint == snapshot.SourceProducerFingerprint && fresh.Descriptor.CanonicalIr == snapshot.Descriptor.CanonicalIr,
            "StaleSource", "Current project identities changed; rebuild and restart.", TraceOperationResult.Stale);
        token.ThrowIfCancellationRequested();
    }
    public string Dispatch(string json, CancellationToken cancellation = default)
    {
        string? requestId = null;
        try
        {
            var value = CanonicalJson.Parse(json, 65536);
            if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("schema", out var transport) && transport.GetString() == ServiceWire.RequestSchema)
                return DispatchWaveShared(json, cancellation);
            if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("schema", out var liveTransport) && liveTransport.ValueKind == JsonValueKind.String && liveTransport.GetString()!.StartsWith("chdl.services.m26.", StringComparison.Ordinal))
                return DispatchLive(value, cancellation);
            if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("requestId", out var id) && id.ValueKind == JsonValueKind.String) requestId = id.GetString();
            Closed(value, "schema", "requestId", "operation", "resourceId", "expectedContextId", "parameters");
            Need(value.GetProperty("schema").ValueKind == JsonValueKind.String && value.GetProperty("requestId").ValueKind == JsonValueKind.String &&
                value.GetProperty("operation").ValueKind == JsonValueKind.String && value.GetProperty("resourceId").ValueKind == JsonValueKind.String &&
                value.GetProperty("expectedContextId").ValueKind is JsonValueKind.Null or JsonValueKind.String, "RequestShape", "Exact typed request fields required.");
            Need(value.GetProperty("schema").GetString() == "chdl.services.r1.request.v1", "SchemaVersion", "Exact R1 request schema required.", TraceOperationResult.Unsupported);
            Need(requestId is { Length: > 0 and <= 192 } && !requestId.Any(char.IsControl), "RequestId", "A bounded request identity is required.");
            string operation = value.GetProperty("operation").GetString()!;
            Need(operation is "r1.discover" or "r1.project.page" or "r1.test.start" or "r1.test.status" or "r1.test.cancel" or "r1.test.release" or "r1.test.artifact" or "r1.test.page" or
                "r1.wave.open" or "r1.wave.close" or "r1.wave.positions" or "r1.wave.catalog" or
                "r1.wave.mixed.list" or "r1.wave.mixed.open" or "r1.wave.mixed.query" or "r1.wave.mixed.close",
                "UnsupportedOperation", "Operation is unavailable in this R1 facade.", TraceOperationResult.Unsupported);
            Need(value.GetProperty("resourceId").GetString() == ResourceId, "ForeignContext", "Requested resource is not registered.", TraceOperationResult.ForeignContext);
            var expected = value.GetProperty("expectedContextId");
            Need(operation == "r1.discover" && expected.ValueKind == JsonValueKind.Null || expected.ValueKind == JsonValueKind.String && expected.GetString() == Context.ContextId,
                "ForeignContext", "Expected context differs from this registered current project.", TraceOperationResult.ForeignContext);
            object data;
            if (operation == "r1.discover")
            {
                var parameters = value.GetProperty("parameters");
                bool paged = parameters.TryGetProperty("paged", out var pagedValue);
                if (paged) { Closed(parameters, "paged"); Need(pagedValue.ValueKind == JsonValueKind.True, "DiscoveryMode", "Select paged discovery."); }
                else Closed(parameters);
                EnsureDiscoveryAvailable(); Refresh(cancellation);
                data = paged && options.SdkProject ? discoverySummary : discovery;
            }
            else if (operation == "r1.project.page") data = DiscoveryPage(value.GetProperty("parameters"), cancellation);
            else if (operation.StartsWith("r1.wave.mixed.", StringComparison.Ordinal)) data = MixedWaveOperation(operation, value.GetProperty("parameters"), cancellation);
            else if (operation.StartsWith("r1.wave.", StringComparison.Ordinal)) data = WaveOperation(operation, value.GetProperty("parameters"), cancellation);
            else if (operation == "r1.test.start")
            { lock (jobsGate) { EnsureNoLiveStart(); data = TestOperation(operation, value.GetProperty("parameters"), cancellation); } }
            else data = TestOperation(operation, value.GetProperty("parameters"), cancellation);
            return Encode(requestId, TraceOperationResult.Succeeded, data, null);
        }
        catch (Exception error) when (Known(error))
        {
            var mapped = Map(error); return Encode(requestId is { Length: <= 192 } ? requestId : null, mapped.Outcome, null, new { code = mapped.Code, message = mapped.Message });
        }
    }
    private string Encode(string? requestId, TraceOperationResult outcome, object? data, object? error)
    {
        string value = JsonSerializer.Serialize(new { schema = "chdl.services.r1.reply.v1", requestId, outcome = outcome.ToString(), contextId = Context.ContextId, data, error }, Json);
        const int maximum = 262144;
        Need(ProjectFiles.Utf8.GetByteCount(value) <= maximum, "ResponseLimit", "Reply exceeds 256 KiB.", TraceOperationResult.ResourceLimit);
        string canonical = CanonicalJson.Canonical(CanonicalJson.Parse(value, maximum));
        Need(ProjectFiles.Utf8.GetByteCount(canonical) <= maximum, "ResponseLimit", "Reply exceeds 256 KiB.", TraceOperationResult.ResourceLimit);
        return canonical;
    }
    public void Dispose() { if (disposed) return; disposed = true; DisposeLive(); DisposeWaveforms(); DisposeTests(); }
    private static void Closed(JsonElement value, params string[] fields)
        => Need(value.ValueKind == JsonValueKind.Object && value.EnumerateObject().Count() == fields.Length && fields.All(f => value.TryGetProperty(f, out _)), "RequestShape", "Closed complete data required.");
    private static void Need(bool condition, string code, string message, TraceOperationResult outcome = TraceOperationResult.InvalidRequest)
        => ServiceWire.Require(condition, code, message, outcome);
    private static bool Known(Exception error) => error is ServiceContractException or ProtocolContractException or TraceContractException or NativeContractException or RuntimeException or InvalidIrException or OperationCanceledException or IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException or BadImageFormatException or KeyNotFoundException;
    private static T Guard<T>(Func<T> work) { try { return work(); } catch (Exception error) when (Known(error)) { throw Map(error); } }
    private static ServiceContractException Map(Exception error) => error switch
    {
        ServiceContractException e => e,
        NativeContractException e => new(e.Code, "Current project admission rejected the operation.", e.Outcome),
        ProtocolContractException e => new(e.Code, "Malformed bounded request or trusted definition.", e.Code == "PayloadLimit" ? TraceOperationResult.ResourceLimit : TraceOperationResult.InvalidRequest),
        TraceContractException e => new(e.Code, "Trusted source boundary is unavailable.", e.Outcome),
        OperationCanceledException => new("Canceled", "Discovery canceled.", TraceOperationResult.Canceled),
        InvalidIrException e => new(e.Findings.Any(f => f.Code == "ResourceLimit") ? "ResourceLimit" : "StaleSource", "Fresh source verification rejected the current project.", e.Findings.Any(f => f.Code == "ResourceLimit") ? TraceOperationResult.ResourceLimit : TraceOperationResult.Stale),
        RuntimeException e => new(e.Diagnostic.Code, "Native admission rejected the current model.", e.Failure == RuntimeFailure.Canceled ? TraceOperationResult.Canceled : e.Failure == RuntimeFailure.ResourceLimit ? TraceOperationResult.ResourceLimit : TraceOperationResult.Stale),
        DecoderFallbackException => new("SourceEncoding", "Current text requires valid UTF8.", TraceOperationResult.Stale),
        _ => new("Unavailable", "Trusted current-project input is unavailable or malformed.", TraceOperationResult.Unavailable)
    };
}
