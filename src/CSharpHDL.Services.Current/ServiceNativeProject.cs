using System.Globalization;
using System.Text;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Protocol;
using CSharpHDL.Runner.Native;
using CSharpHDL.Runtime;
using CSharpHDL.Traces;

namespace CSharpHDL.Services.Current;

public sealed class CurrentProjectOptions
{
    public required string ProjectId { get; init; }
    public required string ResourceId { get; init; }
    public required string WorkspaceRoot { get; init; }
    public required string ProjectPath { get; init; }
    public required INativeCurrentModel CurrentModel { get; init; }
    public required NativeRunPlan InitialPlan { get; init; }
    public Func<bool>? HasUnsavedChanges { get; init; }
    public Func<long>? CurrentGeneration { get; init; }
}

/// <summary>Current M17 project view. Registration takes an explicitly prepared plan and grants no owned-run authority.</summary>
public sealed class CurrentProject : IDisposable
{
    private readonly string workspaceRoot, projectPath;
    private readonly INativeCurrentModel currentModel;
    private readonly Func<bool>? hasUnsavedChanges;
    private readonly Func<long>? currentGeneration;
    private readonly NativeModelSnapshot admittedSnapshot;
    private readonly ServiceSourceBinding[] bindings;
    private readonly JsonElement projectView;
    private bool disposed;
    public CurrentProject(CurrentProjectOptions options)
    {
        workspaceRoot = options.WorkspaceRoot; projectPath = options.ProjectPath; currentModel = options.CurrentModel;
        hasUnsavedChanges = options.HasUnsavedChanges; currentGeneration = options.CurrentGeneration;
        var admitted = options.InitialPlan; admittedSnapshot = admitted.Snapshot;
        Metadata = ServiceProjectMetadata.Read(Path.TrimEndingDirectorySeparator(options.WorkspaceRoot), options.ProjectPath);
        CheckWorkspace(admitted.Snapshot);
        var native = admitted.Context;
        var identity = new ServiceIdentity(options.ProjectId, options.ResourceId,
            CanonicalJson.Hash(JsonSerializer.SerializeToElement(new { project = Metadata.ProjectFileHash, native = native.GetProperty("configurationHash") })),
            native.GetProperty("modelId").GetString()!, native.GetProperty("contentHash").GetString()!, native.GetProperty("sourceCatalogHash").GetString()!,
            CanonicalJson.Hash(JsonSerializer.SerializeToElement(admitted.Snapshot.BufferSources.OrderBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => new { path = p.Key, p.Value.Hash, p.Value.Utf16Length }))), admitted.Snapshot.Generation.ToString(CultureInfo.InvariantCulture),
            null, null, null, admitted.Map.Identity, CanonicalJson.Hash(JsonSerializer.SerializeToElement(new
            { instances = admitted.Map.Data.GetProperty("instances"), signals = admitted.Map.Data.GetProperty("signals"), types = admitted.Map.Data.GetProperty("types") })));
        Context = ServiceWire.ParseContext(ServiceWire.ContextJson(new("m24-r1-cpb4-v1", identity, "current",
            new[] { "project.resolve", "source.resolve" }, new ServiceLimits())));
        var signals = admitted.Map.Data.GetProperty("signals").EnumerateArray().ToArray();
        var storage = signals.ToDictionary(s => s.GetProperty("storageId").GetString()!, StringComparer.Ordinal);
        var list = new List<ServiceSourceBinding>();
        void Add(string sourceId, string signalId, string instanceId, JsonElement source) => list.Add(new(sourceId, instanceId, signalId, TraceSourceSpan.FromJson(source)));
        foreach (var signal in signals)
            Add(signal.GetProperty("source").GetProperty("path").GetString()!, signal.GetProperty("storageId").GetString()!,
                signal.GetProperty("instanceId").GetString()!, signal.GetProperty("source"));
        var derivedOrigins = admitted.Map.Data.GetProperty("origins").EnumerateArray()
            .Where(o => storage.ContainsKey(o.GetProperty("elementId").GetString()!) && o.GetProperty("generatedSource").ValueKind == JsonValueKind.Object)
            .Select(o =>
            {
                string signal = o.GetProperty("elementId").GetString()!, instance = o.GetProperty("instanceId").GetString()!;
                foreach (var form in new[] { ("declaration", "source"), ("original", "originalSource"), ("generated", "generatedSource") })
                {
                    var source = o.GetProperty(form.Item2);
                    Add("origin/" + form.Item1 + "/" + source.GetProperty("path").GetString(), signal, instance, source);
                }
                return (object)new { elementId = signal, instanceId = instance, source = o.GetProperty("source"), originalSource = o.GetProperty("originalSource"),
                    generatedSource = o.GetProperty("generatedSource"), artifactId = o.GetProperty("artifactId"), artifactRole = o.GetProperty("artifactRole") };
            }).ToArray();
        bindings = list.ToArray();
        var map = admitted.Map.Data;
        // Serialize the whole bounded view into its own DOM. Small Clone() calls could keep
        // the original multi-MiB map owner alive; only copied scalar/source facts survive here.
        projectView = JsonSerializer.SerializeToElement(new
        {
            metadata = Metadata, configuration = admitted.Context, nativeContextIdentity = admitted.ContextIdentity, mapIdentity = admitted.Map.Identity,
            sources = map.GetProperty("sources"), instances = map.GetProperty("instances"), signals = map.GetProperty("signals"), types = map.GetProperty("types"),
            derivedOrigins, sourceAliases = bindings.Where(b => b.SourceId.StartsWith("origin/", StringComparison.Ordinal)),
            counts = new { instances = map.GetProperty("instances").GetArrayLength(), signals = map.GetProperty("signals").GetArrayLength(), types = map.GetProperty("types").GetArrayLength(),
                allOrigins = map.GetProperty("origins").GetArrayLength(), derivedStorageOrigins = derivedOrigins.Length },
            goalEvaluated = false, goalSatisfied = (bool?)null, runAuthority = "Unavailable; this is an admitted current project, not an owned run."
        }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
    }
    public ServiceContext Context { get; }
    public ServiceProjectMetadata Metadata { get; }
    private void CheckWorkspace(NativeModelSnapshot snapshot)
    {
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot)) + Path.DirectorySeparatorChar;
        var encoding = new UTF8Encoding(false, true);
        foreach (var source in snapshot.OriginalBuffers)
        {
            TraceWire.CheckPath(source.Key); string path = Path.GetFullPath(Path.Combine(workspaceRoot, source.Key));
            ServiceWire.Require(path.StartsWith(root, StringComparison.Ordinal), "ForeignWorkspace", "Native source is outside the registered workspace.", TraceOperationResult.ForeignContext);
            TraceFileBoundary.RejectLinks(path);
            var info = new FileInfo(path);
            ServiceWire.Require(info.Exists && info.Length <= 1048576, "StaleSource", "Current original source is unavailable.", TraceOperationResult.Stale);
            using var stream = File.OpenRead(path);
            long openedLength = stream.Length;
            ServiceWire.Require(openedLength <= 1048576, "StaleSource", "Current original source exceeds its bound.", TraceOperationResult.Stale);
            byte[] bytes = new byte[checked((int)openedLength) + 1]; int length = 0, read;
            while (length < bytes.Length && (read = stream.Read(bytes, length, bytes.Length - length)) != 0) length += read;
            ServiceWire.Require(length == openedLength && stream.Length == openedLength,
                "StaleSource", "Current original source changed while reading.", TraceOperationResult.Stale);
            int bom = length >= 3 && bytes[0] == 0xef && bytes[1] == 0xbb && bytes[2] == 0xbf ? 3 : 0;
            string text;
            try { text = encoding.GetString(bytes, bom, length - bom); }
            catch (DecoderFallbackException)
            { throw new ServiceContractException("SourceEncoding", "Current original source requires valid UTF8.", TraceOperationResult.Stale); }
            ServiceWire.Require(length <= 1048576 && text == source.Value,
                "ForeignWorkspace", "Physical originals must match the trusted current-model workspace.", TraceOperationResult.ForeignContext);
        }
    }
    private NativeModelSnapshot Read(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        ServiceWire.Require(!disposed, "DisposedHandle", "Current project is disposed.", TraceOperationResult.Unavailable);
        ServiceWire.Require(hasUnsavedChanges?.Invoke() != true, "UnsavedSource", "Save current sources before using this project view.", TraceOperationResult.Stale);
        ServiceWire.Require(currentGeneration == null || currentGeneration() == admittedSnapshot.Generation,
            "StaleGeneration", "Source generation changed; explicitly reopen the current project.", TraceOperationResult.Stale);
        ServiceWire.Require(ServiceProjectMetadata.Read(Path.TrimEndingDirectorySeparator(workspaceRoot), projectPath).ProjectFileHash == Metadata.ProjectFileHash,
            "StaleConfiguration", "Current project metadata changed.", TraceOperationResult.Stale);
        NativeModelSnapshot current;
        try { current = currentModel.Read(cancellation); }
        catch (NativeContractException error) { throw new ServiceContractException(error.Code, error.Message, error.Outcome); }
        catch (DecoderFallbackException)
        { throw new ServiceContractException("SourceEncoding", "Trusted current-source inputs require valid UTF8.", TraceOperationResult.Stale); }
        catch (BadImageFormatException)
        { throw new ServiceContractException("CurrentProviderUnavailable", "A trusted compiler reference is not a valid managed image.", TraceOperationResult.Unavailable); }
        catch (RuntimeException error)
        {
            var outcome = error.Failure == RuntimeFailure.ResourceLimit ? TraceOperationResult.ResourceLimit :
                error.Failure == RuntimeFailure.Canceled ? TraceOperationResult.Canceled :
                error.Diagnostic.Code.Contains("Stale", StringComparison.Ordinal) ? TraceOperationResult.Stale : TraceOperationResult.Unavailable;
            throw new ServiceContractException(error.Diagnostic.Code, "Native current-model admission is unavailable.", outcome);
        }
        catch (InvalidIrException error)
        {
            bool limit = error.Findings.Any(f => f.Code == "ResourceLimit");
            throw new ServiceContractException(limit ? "ResourceLimit" : "CurrentModelStale", "The current native model failed verification.",
                limit ? TraceOperationResult.ResourceLimit : TraceOperationResult.Stale);
        }
        catch (InvalidOperationException)
        { throw new ServiceContractException("CurrentProviderUnavailable", "Trusted current-source inputs or manifests are unavailable.", TraceOperationResult.Unavailable); }
        var expected = admittedSnapshot;
        bool SameText(IReadOnlyDictionary<string, string> a, IReadOnlyDictionary<string, string> b)
        {
            if (a.Count != b.Count) return false;
            foreach (var source in a)
            {
                cancellation.ThrowIfCancellationRequested();
                if (!b.TryGetValue(source.Key, out string? text) || !string.Equals(source.Value, text, StringComparison.Ordinal)) return false;
            }
            return true;
        }
        bool SameSources(IReadOnlyDictionary<string, IrSourceFile> a, IReadOnlyDictionary<string, IrSourceFile> b)
        {
            if (a.Count != b.Count) return false;
            foreach (var source in a)
            {
                cancellation.ThrowIfCancellationRequested();
                if (!b.TryGetValue(source.Key, out var file) || source.Value.Path != file.Path || source.Value.Hash != file.Hash ||
                    source.Value.Utf16Length != file.Utf16Length) return false;
            }
            return true;
        }
        ServiceWire.Require(current.Generation == expected.Generation && current.Descriptor.Name == expected.Descriptor.Name &&
            current.Descriptor.FrontendVersion == expected.Descriptor.FrontendVersion && current.Descriptor.CanonicalIr == expected.Descriptor.CanonicalIr &&
            current.Descriptor.ContentHash == expected.Descriptor.ContentHash && current.CurrentContentHash == expected.CurrentContentHash &&
            current.CurrentConfigurationHash == expected.CurrentConfigurationHash && current.SourceProducerFingerprint == expected.SourceProducerFingerprint &&
            SameText(current.OriginalBuffers, expected.OriginalBuffers) && SameText(current.GeneratedBuffers, expected.GeneratedBuffers) &&
            SameText(current.Buffers, expected.Buffers) && SameSources(current.Sources, expected.Sources) && SameSources(current.BufferSources, expected.BufferSources),
            "StaleContext", "Current model, exact original/derived sources, configuration or generation changed.", TraceOperationResult.Stale);
        CheckWorkspace(current); cancellation.ThrowIfCancellationRequested(); return current;
    }
    public ServiceResource CreateResource() => new(Context, new Dictionary<string, ServiceHandler>(), sources: bindings,
        currentWithCancellation: cancellation => { Read(cancellation); return Context; },
        projectView: (context, cancellation) =>
        {
            // Dispatch has just proved the same exact current sources/configuration as this admitted immutable map.
            cancellation.ThrowIfCancellationRequested();
            return projectView;
        });
    public void Dispose() => disposed = true;
}
