using System.Globalization;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Runtime;
using CSharpHDL.Traces;
using static CSharpHDL.Services.Composition.CompositionData;

namespace CSharpHDL.Services.Composition;

public sealed partial class CompositionServiceApplication
{
    private object FileData(CompositionCurrentFile file) => new { path = file.Path, hash = file.Sha256, sourceUtf16Length = file.Text.Length,
        language = "CSharp14", originalLanguage = file.OriginalLanguage, baselineSha256 = file.BaselineSha256,
        baselineMigrationMapSha256 = file.BaselineMigrationMapSha256, file.EditedSinceBaseline,
        baselineMapAuthority = "ImmutableOriginalEmissionProvenanceOnly_NotCurrentCSharpPosition" };
    private object SourceData(IrSource source)
    {
        var file = snapshot.Files[source.Path];
        Need(file.Sha256 == source.Hash && source.Start >= 0 && source.Length > 0 && source.Start <= file.Text.Length && source.Length <= file.Text.Length - source.Start,
            "SourceSpan", "Current actual UTF16 source span must belong to the admitted saved file.");
        return new { path = source.Path, hash = source.Hash, sourceUtf16Length = file.Text.Length, start = source.Start, length = source.Length, declaration = source.Declaration };
    }
    private object SignalData(IrStorage storage, int? sampleOrdinal = null)
    {
        var model = snapshot.Loaded; var instance = model.Model.Instances.Single(i => i.Instance == storage.Instance);
        return new { sampleOrdinal, key = storage.Key, label = storage.Key[(storage.Key.LastIndexOf('.') + 1)..], instanceId = instance.Id, instancePath = instance.Instance, storageId = storage.Id,
            canonicalStorageId = model.Bindings[storage.Id].CanonicalId, typeId = storage.TypeId,
            type = new { storage.Type.Width, storage.Type.Signed, domain = storage.Type.Domain.ToString() },
            domainBindings = domainBindings[storage.Id], source = SourceData(storage.Source) };
    }
    private object InstanceData(IrInstance i) => new { instanceId = i.Id, path = i.Instance,
        parentPath = i.Instance.Contains('/') ? i.Instance[..i.Instance.LastIndexOf('/')] : null, type = i.Key, source = SourceData(i.Source) };
    private object DomainData(RuntimeClockDomain d, IrInstance instance) => new { domainId = d.Id, instanceId = instance.Id, instancePath = d.Instance, key = d.Key,
        clockId = d.ClockId, resetRequestId = d.ResetRequestId, effectiveResetId = d.EffectiveResetId, releaseRegisters = d.ReleaseRegisters, source = SourceData(d.Source) };
    private object Description()
    {
        var model = snapshot.Loaded; var instances = model.Model.Instances.ToDictionary(i => i.Instance, StringComparer.Ordinal);
        var storage = snapshot.CaptureSignals?.Select(id => model.Bindings[id].Storage) ?? model.Model.Storage;
        bool paged = options.Sustained && (instances.Count > 128 || model.ClockDomains.Count > 64 || snapshot.Files.Count > 64);
        int preview = paged ? 32 : int.MaxValue;
        var actualIndices = session is { Terminal: null } live && live.Native.Observations.LastOrDefault() is { } last
            ? last.Samples.Select((s, i) => (s.Storage.Id, Index: i)).ToDictionary(p => p.Id, p => p.Index, StringComparer.Ordinal) : null;
        return new { schema = "chdl.services.m32.description.v1", ownerId, generation = generation.ToString(CultureInfo.InvariantCulture), contextId,
            selectionKind = options.SelectionKind, variant, sourceMode = "current", nativeProfile = "m31-v1", nativeSchema = 6,
            currentSourceIdentity = new { modelId = model.ModelId, contentHash = model.ContentHash, configurationHash = model.Model.ConfigurationHash,
                sourceCatalogHash = HashObject(snapshot.Sources.Values.OrderBy(s => s.Path, StringComparer.Ordinal).Select(s => new { path = s.Path, hash = s.Hash, sourceUtf16Length = s.Utf16Length })),
                producerFingerprint = snapshot.ProducerFingerprint, selectionBundleHash = snapshot.BundleHash, projectPath = options.ProjectPath,
                projectHash = snapshot.ProjectHash, workspaceGeneration = snapshot.Workspace.Generation },
            sourceFiles = snapshot.Files.Values.OrderBy(f => f.Path, StringComparer.Ordinal).Take(preview).Select(FileData).ToArray(),
            hierarchy = model.Model.Instances.OrderBy(i => i.Instance, StringComparer.Ordinal).Take(preview).Select(InstanceData).ToArray(),
            domains = model.ClockDomains.Take(preview).Select(d => DomainData(d, instances[d.Instance])).ToArray(),
            clocks = model.ClockIds.Select(id => { var s = model.Bindings[id].Storage; return new { clockId = id, storageId = s.Id,
                instanceId = instances[s.Instance].Id, instancePath = s.Instance, source = SourceData(s.Source) }; }).ToArray(),
            signals = storage.OrderBy(s => s.Id, StringComparer.Ordinal).Take(paged ? 8 : int.MaxValue).Select(s => SignalData(s, actualIndices is not null && actualIndices.TryGetValue(s.Id, out int index) ? index : null)).ToArray(),
            catalogCounts = paged ? new { sources = snapshot.Files.Count, instances = instances.Count, domains = model.ClockDomains.Count, signals = storage.Count() } : null,
            modelSize = options.Sustained ? new { canonicalBytes = snapshot.CanonicalBytes, storageElements = model.Model.Storage.Count } : null,
            scenarios = snapshot.Scenarios.Select(s => new { scenarioId = s.Id, identity = s.Identity, eventCount = s.Events.Count, endTimeFs = s.Events[^1].Time.ToString() }).ToArray(),
            variants = options.SelectionKind == "composition" ? new[] { "baseline", "producer-increment2", "consumer-increment-plus1" } : new[] { "baseline" },
            structuralAdmission = options.Sustained ? new { profile = "m32-sustained-composition-v1", status = "CurrentNativeComposition", analysisIdentity = (string?)null }
                : snapshot.Structural is null ? new { profile = "m32-repeat-producer-w5-s2-v1", status = "SeparateCurrentNativeFixture", analysisIdentity = (string?)null }
                : new { profile = "m32-r2-composition-v1", status = snapshot.Structural.StructuralStatus, analysisIdentity = (string?)snapshot.Structural.AnalysisIdentity },
            capabilities = options.Sustained ? Operations : Operations.Where(op => op is not ("m32.signal.page" or "m32.session.pause" or "m32.session.renew" or "m32.catalog.page")),
            executionOccurred = false, hardwareMethodsInvoked = false,
            actualSourceGeneratorExecuted = true, currentSourceRevalidated = true, handDescriptor = false, frontend = "m31-frontend-v1",
            limits = new { requestBytes = 65536, replyBytes = 262144, catalogSignals = options.Sustained ? SustainedStorage : 256,
                selectedSignals = 64, frames = options.Sustained ? SustainedHistoryFrames : 16384,
                nativeObservationBits = model.Limits.MaxObservationBits, cachedJsonFrames = 0, evaluations = options.Sustained ? (int?)null : 16,
                starts = options.Sustained ? (int?)null : 64, activeSessions = 1,
                sourceClosureBytes = options.Sustained ? MultiClockMetadata.MaximumResolvedSourceCharacters : 1048576,
                modelBytes = options.Sustained ? SustainedModelBytes : 2097152, admissionMilliseconds = 60000,
                sessionMilliseconds = options.Sustained ? (int?)null : SessionLeaseMilliseconds,
                idleLeaseMilliseconds = options.Sustained ? SessionLeaseMilliseconds : (int?)null,
                stepMilliseconds = 2000, searchFrames = 1024 },
            physicalQualification = false, generalMixedKernelExecution = false, legacyTraceFormatClaimed = false };
    }

    private object CatalogPage(JsonElement parameters)
    {
        Need(options.Sustained, "UnsupportedOperation", "The original selection exposes its complete composition catalog.", TraceOperationResult.Unsupported);
        Closed(parameters, "kind", "offset", "limit");
        string kind = Text(parameters, "kind");
        var model = snapshot.Loaded;
        (int total, IEnumerable<object> rows) = kind switch
        {
            "sources" => (snapshot.Files.Count, snapshot.Files.Values.OrderBy(f => f.Path, StringComparer.Ordinal).Select(FileData)),
            "instances" => (model.Model.Instances.Count, model.Model.Instances.OrderBy(i => i.Instance, StringComparer.Ordinal).Select(InstanceData)),
            "domains" => (model.ClockDomains.Count, model.ClockDomains.Select(d => DomainData(d, model.Model.Instances.Single(i => i.Instance == d.Instance)))),
            _ => throw ServiceWire.Error("CatalogKind", "Select sources, instances or domains.")
        };
        int offset = Number(parameters, "offset", 0, total), limit = Number(parameters, "limit", 1, 32);
        var page = rows.Skip(offset).Take(limit).ToArray();
        int end = offset + page.Length;
        return new { schema = "chdl.services.m32.catalog-page.v1", ownerId, contextId, kind, total, offset,
            nextOffset = end < total ? (int?)end : null, rows = page };
    }

    private object SignalPage(JsonElement parameters)
    {
        Need(options.Sustained, "UnsupportedOperation", "The original selection exposes its complete signal table.", TraceOperationResult.Unsupported);
        Closed(parameters, "offset", "limit");
        var model = snapshot.Loaded.Model;
        int offset = Number(parameters, "offset", 0, model.Storage.Count), limit = Number(parameters, "limit", 1, 32);
        var rows = model.Storage.OrderBy(s => s.Id, StringComparer.Ordinal).Skip(offset).Take(limit).Select(s => SignalData(s)).ToArray();
        int end = offset + rows.Length;
        return new { schema = "chdl.services.m32.signal-page.v1", ownerId, contextId, total = model.Storage.Count,
            offset, nextOffset = end < model.Storage.Count ? (int?)end : null, signals = rows };
    }
}
