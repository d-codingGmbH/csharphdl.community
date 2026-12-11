using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Protocol;
using CSharpHDL.Runner.Native;
using CSharpHDL.Runtime;
using CSharpHDL.Traces;

namespace CSharpHDL.Services.Projects;

public sealed partial class ProjectCatalog
{
    private const int MaxSdkCases = 4096;
    private const int MaxSdkInstances = 8192;
    private const int PageBytes = 224 * 1024;
    private int DefinitionBytes => options.SdkProject ? NativeLimits.MaximumSourceFileBytes : 1024 * 1024;

    private sealed record ProjectPlan(NativeModelSnapshot Snapshot, LoadedModel Model, JsonElement Context,
        string ContextIdentity, JsonElement Map, string MapIdentity, bool UsesNativeWire);

    private ProjectPlan PrepareProject(CancellationToken token)
    {
        static ProjectPlan WirePlan(NativeRunPlan plan) =>
            new(plan.Snapshot, plan.Model, plan.Context, plan.ContextIdentity, plan.Map.Data, plan.Map.Identity, true);

        if (!options.SdkProject) return WirePlan(new NativeLocalRunner(workspace).Prepare(token));
        var source = workspace.Read(token);
        try
        {
            return WirePlan(NativeWire.Prepare(source, token));
        }
        catch (NativeContractException error) when (error.Outcome == TraceOperationResult.ResourceLimit)
        {
            // SDK inventory uses the verified runtime topology beyond the original trace adapter's wire limits.
            var model = RuntimeLoader.Load(source.Descriptor, source.Sources, RuntimeLimits.ForM17LargeMemory(), token);
            Need(model.Model.Instances.Count <= MaxSdkInstances, "ProjectTopology", "SDK instance budget exceeded.", TraceOperationResult.ResourceLimit);
            Need(model.ContentHash == source.CurrentContentHash && model.Model.ConfigurationHash == source.CurrentConfigurationHash,
                "StaleSource", "The loaded project differs from the compiler snapshot.", TraceOperationResult.Stale);
            var files = model.Model.Sources.ToDictionary(file => file.Path, StringComparer.Ordinal);
            object Span(IrSource span) => new { span.Path, span.Hash, sourceUtf16Length = files[span.Path].Utf16Length, span.Start, span.Length, span.Declaration };
            var instances = model.Model.Instances.ToDictionary(instance => instance.Instance, StringComparer.Ordinal);
            var sourceCatalog = files.Values.OrderBy(file => file.Path, StringComparer.Ordinal).Select(file => new { file.Path, file.Hash, file.Utf16Length });
            var context = JsonSerializer.SerializeToElement(new { profile = "sdk-project-v1", model.ModelId, model.ContentHash,
                rootMetadataName = model.Model.Metadata.Configuration.RootMetadataName,
                sourceCatalogHash = CanonicalJson.Hash(JsonSerializer.SerializeToElement(sourceCatalog, Json)),
                source.SourceProducerFingerprint, source.Generation }, Json);
            var map = JsonSerializer.SerializeToElement(new
            {
                instances = instances.Values.OrderBy(instance => instance.Id, StringComparer.Ordinal)
                    .Select(instance => new { instanceId = instance.Id, path = instance.Instance, source = Span(instance.Source) }),
                signals = model.Model.Storage.OrderBy(signal => signal.Id, StringComparer.Ordinal)
                    .Select(signal => new { storageId = signal.Id, signal.Key, instanceId = instances[signal.Instance].Id, instancePath = signal.Instance,
                        canonicalCellId = model.Bindings[signal.Id].CanonicalId, type = new { signal.Type.Width, signal.Type.Signed, domain = signal.Type.Domain.ToString() },
                        source = Span(signal.Source) })
            }, Json);
            token.ThrowIfCancellationRequested();
            return new(source, model, context, CanonicalJson.Hash(context), map, CanonicalJson.Hash(map), false);
        }
    }

    private object DiscoveryPage(JsonElement parameters, CancellationToken token)
    {
        Need(options.SdkProject, "ProjectPaging", "Inventory paging requires an SDK project.", TraceOperationResult.Unsupported);
        Closed(parameters, "collection", "offset");
        string collection = parameters.GetProperty("collection").GetString()!;
        Need(collection is "hierarchy" or "sourceFiles" or "tests", "ProjectCollection", "Select an SDK inventory collection.");
        EnsureDiscoveryAvailable();
        QuickCurrent(token);
        currentProject.CheckCompilerInputs(token);
        return Page(discovery.GetProperty(collection), parameters.GetProperty("offset"), collection, token);
    }

    private object Page(JsonElement rows, JsonElement offset, string collection, CancellationToken token)
    {
        int total = rows.GetArrayLength(), start = 0;
        Need(offset.ValueKind == JsonValueKind.Number && offset.TryGetInt32(out start) && start >= 0 &&
            (total == 0 ? start == 0 : start < total), "PageOffset", "Select an offset inside the committed collection.");
        var items = new List<JsonElement>();
        int remaining = PageBytes;
        for (int i = start; i < total && items.Count < 128; i++)
        {
            token.ThrowIfCancellationRequested();
            var row = rows[i];
            int bytes = ProjectFiles.Utf8.GetByteCount(CanonicalJson.Canonical(row)) + 1;
            if (bytes > remaining)
            {
                Need(items.Count != 0, "PageItemLimit", "An item exceeds the page byte budget.", TraceOperationResult.ResourceLimit);
                break;
            }
            items.Add(row);
            remaining -= bytes;
        }
        int end = start + items.Count;
        return new { collection, offset = start, total, nextOffset = end == total ? (int?)null : end,
            contextId = Context.ContextId, sourceGeneration = Context.Identity.SourceGeneration, items };
    }
}
