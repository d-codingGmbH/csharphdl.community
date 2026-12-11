using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Protocol;
using CSharpHDL.Runtime;
using CSharpHDL.Traces;

namespace CSharpHDL.Runner.Native;

public static partial class NativeWire
{
    public static NativeRunPlan Prepare(NativeModelSnapshot snapshot, CancellationToken cancellationToken = default)
        => Boundary(() =>
        {
            ArgumentNullException.ThrowIfNull(snapshot); Check(cancellationToken); NativeSize(snapshot.Descriptor.CanonicalIr);
            var loaded = RuntimeLoader.Load(snapshot.Descriptor, snapshot.Sources, ConsumerRuntimeLimits(), cancellationToken);
            Admission(loaded.Model, cancellationToken);
            if(snapshot.CurrentContentHash!=loaded.ContentHash||snapshot.CurrentConfigurationHash!=loaded.Model.ConfigurationHash||snapshot.Sources.Count!=loaded.Model.Sources.Count)
                throw Error("StaleSource","Fresh source proof does not match the loaded complete model.",TraceOperationResult.Stale);
            var artifacts=loaded.Model.RegisterMetadata.Artifacts;
            if(snapshot.GeneratedBuffers.Count!=artifacts.Count||artifacts.Any(a=>!snapshot.GeneratedBuffers.TryGetValue(a.RelativePath,out var text)||text!=a.Utf8Content))
                throw Error("StaleSource","Current derived buffers differ from freshly verified artifacts.",TraceOperationResult.Stale);
            var context = Context(loaded.Model, loaded.ContentHash, snapshot.Descriptor.FrontendVersion, ImplementationHash,snapshot.SourceProducerFingerprint,snapshot.Generation);
            CheckSize(context, NativeConsumerLimits.ContextBytes);
            var data = MapData(loaded.Model, context, snapshot.Descriptor.CanonicalIr, cancellationToken);
            var map = Create(data);
            var plan = new NativeRunPlan(snapshot, loaded, context, map);
            Check(cancellationToken);
            return plan;
        });

    private static RuntimeLimits ConsumerRuntimeLimits()=>new(maxWidth:NativeConsumerLimits.Width,maxModelElements:NativeConsumerLimits.CombinedElements,
        maxDepth:NativeConsumerLimits.ExpressionDepth,maxCanonicalChars:NativeConsumerLimits.NativeArtifactBytes,maxEvents:262144,maxTimestamps:65536,
        maxObservations:262144,maxObservationBits:268435456,maxWork:1000000000,maxStoredBits:MemoryLimits.MaximumNativeStoredBits);

    private static void NativeSize(string canonical)
    {
        if (canonical.Length > NativeConsumerLimits.NativeArtifactBytes)
            throw Error("ResourceLimit", "Native artifact exceeds the M17 byte envelope.", TraceOperationResult.ResourceLimit);
        int bytes;
        try { bytes = new System.Text.UTF8Encoding(false, true).GetByteCount(canonical); }
        catch (System.Text.EncoderFallbackException) { throw Error("NativeEncoding", "Native artifact requires well-formed Unicode."); }
        if (bytes > NativeConsumerLimits.NativeArtifactBytes)
            throw Error("ResourceLimit", "Native artifact exceeds the M17 byte envelope.", TraceOperationResult.ResourceLimit);
    }

    private static void Admission(HardwareModel model, CancellationToken token)
    {
        Check(token);
        if (!IrProfile.IsM17(model.Profile) || model.Metadata is null || model.MemoryMetadata is null || model.RegisterMetadata is null)
            throw Error("UnsupportedProfile", "The additive adapter requires the exact M17 native tuple and catalogs.", TraceOperationResult.Unsupported);
        if (model.Storage.Count > NativeConsumerLimits.Storage || model.Storage.Any(s => s.Type.Width > NativeConsumerLimits.Width) ||
            model.Sources.Count > model.RegisterMetadata.Limits.MaxSourceFiles || model.Instances.Count > NativeConsumerLimits.Instances || model.Processes.Count > NativeConsumerLimits.Processes ||
            model.Instances.Any(i => i.Instance.Substring(model.Root.Length).Count(c => c == '/') + 1 > NativeConsumerLimits.HierarchyDepth))
            throw Error("ResourceLimit", "Native topology exceeds the finite M17 consumer boundary.", TraceOperationResult.ResourceLimit);
        var work = new WireWork(token); work.Add(model.Metadata.WorkCount); work.Add(model.MemoryMetadata.WorkCount); work.Add(model.RegisterMetadata.WorkCount);
        long count = model.Sources.Count + model.Metadata.ItemCount + model.MemoryMetadata.ItemCount - model.MemoryMetadata.RowCount + model.RegisterMetadata.ItemCount - model.RegisterMetadata.RowCount;
        if (count > NativeConsumerLimits.CombinedElements)
            throw Error("ResourceLimit", "Complete catalog items exceed the M17 boundary.", TraceOperationResult.ResourceLimit);
        foreach (var element in Elements(model, token))
        {
            work.Add(1);
            if (++count > NativeConsumerLimits.CombinedElements)
                throw Error("ResourceLimit", "Complete scalar/memory/catalog elements exceed the M17 boundary.", TraceOperationResult.ResourceLimit);
        }
        var findings = IrVerifier.Verify(model, cancellationToken: token,
            limits: new IrVerificationLimits(NativeConsumerLimits.Width, NativeConsumerLimits.CombinedElements, NativeConsumerLimits.ExpressionDepth));
        if (findings.Count != 0) throw new InvalidIrException(findings);
        work.Add(model.Expressions.Count);
        var expressions = model.Expressions.ToDictionary(e => e.Id, StringComparer.Ordinal);
        foreach (var expression in model.Expressions)
        {
            work.Add(1);
            if (expression.Op is IrOp.MultiplyFull or IrOp.MultiplyNarrow)
            {
                int full = checked(expressions[expression.Arguments[0]].Type.Width + expressions[expression.Arguments[1]].Type.Width);
                if (full > NativeConsumerLimits.Width)
                    throw Error("ResourceLimit", "Full multiplication intermediate exceeds the consumer width cap.", TraceOperationResult.ResourceLimit);
            }
        }
    }

    private static JsonElement Context(HardwareModel model, string contentHash, string frontendVersion, string implementationHash,string sourceProducerFingerprint,long sourceGeneration)
    {
        var profile = model.Profile;
        var sources = model.Sources.OrderBy(f => f.Path, StringComparer.Ordinal).Select(f => new { path = f.Path, hash = f.Hash, utf16Length = f.Utf16Length }).ToArray();
        return JsonSerializer.SerializeToElement(new
        {
            schemaVersion = profile.Schema, profile = profile.Id, semantics = profile.Semantics, nativeRules = profile.NativeRules,
            contractHash = profile.ContractHash, frontendVersion, rootMetadataName = model.Metadata.Configuration.RootMetadataName,
            modelId = model.Id, contentHash, configurationHash = model.ConfigurationHash, sourceProducerFingerprint, sourceGeneration,
            sourceCatalogHash = CanonicalJson.Hash(JsonSerializer.SerializeToElement(sources, Serialization)),
            catalogVersions = new { metadata = StructuredModelMetadata.MetadataVersion, types = StructuredModelMetadata.TypesVersion,
                aggregates = StructuredModelMetadata.AggregatesVersion, configuration = NativeModelMetadata.ConfigurationVersion, origins = NativeModelMetadata.OriginsVersion,
                memories = MemoryModelMetadata.MemoriesVersion, fifoContracts = MemoryModelMetadata.FifoContractsVersion, registers=NativeModelMetadata.RegistersVersion },
            adapterProfile = AdapterProfile, implementationHash
        }, Serialization);
    }

    private static void Context(JsonElement context)
    {
        Fields(context, "schemaVersion profile semantics nativeRules contractHash frontendVersion rootMetadataName modelId contentHash configurationHash sourceProducerFingerprint sourceGeneration sourceCatalogHash catalogVersions adapterProfile implementationHash");
        if (Number(context, "schemaVersion") != IrProfile.M17.Schema) throw Error("UnsupportedProfile", "Exact native schema required.", TraceOperationResult.Unsupported);
        Equal(Text(context, "profile"), IrProfile.M17.Id); Equal(Text(context, "semantics"), IrProfile.M17.Semantics);
        Equal(Text(context, "nativeRules"), IrProfile.M17.NativeRules); Equal(Text(context, "contractHash"), IrProfile.M17.ContractHash);
        Equal(Text(context, "frontendVersion"), "m17-frontend-v1"); Equal(Text(context, "adapterProfile"), AdapterProfile);
        Text(context, "rootMetadataName");
        foreach (string field in new[] { "modelId", "contentHash", "configurationHash", "sourceCatalogHash", "implementationHash", "sourceProducerFingerprint" }) Hash(context, field);
        if(!context.GetProperty("sourceGeneration").TryGetInt64(out long generation)||generation<0)throw Error("Identity","Nonnegative current source generation required.");
        var versions = context.GetProperty("catalogVersions"); Fields(versions, "metadata types aggregates configuration origins memories fifoContracts registers");
        Equal(Text(versions, "metadata"), StructuredModelMetadata.MetadataVersion); Equal(Text(versions, "types"), StructuredModelMetadata.TypesVersion);
        Equal(Text(versions, "aggregates"), StructuredModelMetadata.AggregatesVersion); Equal(Text(versions, "configuration"), NativeModelMetadata.ConfigurationVersion); Equal(Text(versions, "origins"), NativeModelMetadata.OriginsVersion);
        Equal(Text(versions, "memories"), MemoryModelMetadata.MemoriesVersion); Equal(Text(versions, "fifoContracts"), MemoryModelMetadata.FifoContractsVersion); Equal(Text(versions,"registers"),NativeModelMetadata.RegistersVersion);
    }

    private static object MapData(HardwareModel model, JsonElement context, string canonicalIr, CancellationToken token)
    {
        var metadata = model.Metadata;
        var work = new WireWork(token);
        work.Add(metadata.ItemCount + model.MemoryMetadata.ItemCount + model.Sources.Count + model.Instances.Count + model.Storage.Count + metadata.Aggregates.Count);
        var cells = CanonicalCells(model, token);
        var files = model.Sources.ToDictionary(f => f.Path, StringComparer.Ordinal);
        foreach(var artifact in model.RegisterMetadata.Artifacts)files.TryAdd(artifact.RelativePath,IrSourceFile.FromText(artifact.RelativePath,artifact.Utf8Content));
        var instances = model.Instances.ToDictionary(i => i.Instance, StringComparer.Ordinal);
        var origins = metadata.Origins.Elements.ToDictionary(o => o.ElementId, StringComparer.Ordinal);
        var leaves = metadata.Aggregates.SelectMany(a => a.Leaves).ToDictionary(l => l.StorageId, StringComparer.Ordinal);
        var aggregateInstances = metadata.Aggregates.ToDictionary(a => a.Id, a => a.InstanceId, StringComparer.Ordinal);
        var elements = Elements(model, token).Select(e => { work.Add(1); return e; }).ToDictionary(e => e.Id, StringComparer.Ordinal);
        var associated=model.RegisterMetadata.Artifacts.SelectMany(a=>a.Spans.Select(s=>(Artifact:a,Span:s)))
            .GroupBy(p=>p.Span.ElementId,StringComparer.Ordinal).ToDictionary(g=>g.Key,g=>g.OrderBy(p=>p.Artifact.Id,StringComparer.Ordinal).First(),StringComparer.Ordinal);
        object Origin(StructuredElementOrigin x)
        {
            work.Add(1);bool derived=associated.TryGetValue(x.ElementId,out var link);
            return new{id=x.Id,elementId=x.ElementId,instanceId=elements.TryGetValue(x.ElementId,out var element)?instances[element.Instance].Id:aggregateInstances[x.ElementId],
                declarationKey=x.DeclarationKey,aggregateId=x.AggregateId,memberPath=x.MemberPath,contextIds=x.ContextIds,bindingIds=x.BindingIds,
                source=SourceJson(derived?link.Span.DeclarationSource:x.Source,files),originalSource=SourceJson(x.Source,files),
                generatedSource=derived?SourceJson(link.Span.GeneratedSource,files):null,artifactId=derived?link.Artifact.Id:null,artifactRole=derived?link.Artifact.Role:null};
        }
        object? SourceOrNull(IrSource? s) => s is null ? null : SourceJson(s, files);
        object Row<T>(T value, Func<T, object> projection) { work.Add(1); return projection(value); }
        return new
        {
            schema = "chdl.trace.map.v4", context, contextIdentity = CanonicalJson.Hash(context), canonicalIr,
            sources = model.Sources.OrderBy(f => f.Path, StringComparer.Ordinal).Select(f => Row(f, x => new { path = x.Path, hash = x.Hash, utf16Length = x.Utf16Length })).ToArray(),
            instances = model.Instances.OrderBy(i => i.Id, StringComparer.Ordinal).Select(i => Row(i, x => new
            { instanceId = x.Id, path = x.Instance, declarationKey = x.Key, originId = origins[x.Id].Id,
                contextIds = origins[x.Id].ContextIds, bindingIds = origins[x.Id].BindingIds, source = SourceJson(x.Source, files) })).ToArray(),
            signals = model.Storage.OrderBy(s => s.Id, StringComparer.Ordinal).Select(s => Row(s, x => new
            { storageId = x.Id, key = x.Key, instanceId = instances[x.Instance].Id, instancePath = x.Instance, kind = x.Kind.ToString(),
                canonicalCellId = cells[x.Id], typeId = x.TypeId, type = TypeJson(x.Type), aggregateId = leaves[x.Id].AggregateId,
                memberPath = leaves[x.Id].MemberPath, index = leaves[x.Id].Index, originId = origins[x.Id].Id,
                contextIds = origins[x.Id].ContextIds, bindingIds = origins[x.Id].BindingIds, source = SourceJson(x.Source, files) })).ToArray(),
            types = metadata.Types.OrderBy(t => t.Id, StringComparer.Ordinal).Select(t => Row(t, x => new
            { id = x.Id, kind = x.Kind.ToString(), declarationKey = x.DeclarationKey, type = TypeJson(x.Type), source = SourceOrNull(x.Source),
                trustedApiIdentity = x.TrustedApiIdentity, closedTypeArguments = x.ClosedTypeArguments, enumUnderlyingType = x.EnumUnderlyingType,
                enumMembers = x.EnumMembers.Select(m => Row(m, q => new { key = q.Key, name = q.Name, encoding = q.Encoding, source = SourceJson(q.Source, files) })).ToArray(),
                bundleMembers = x.BundleMembers.Select(m => Row(m, q => new { key = q.Key, name = q.Name, typeId = q.TypeId, high = q.High, low = q.Low, source = SourceJson(q.Source, files) })).ToArray() })).ToArray(),
            aggregates = metadata.Aggregates.OrderBy(a => a.Id, StringComparer.Ordinal).Select(a => Row(a, x => new
            { id = x.Id, instanceId = x.InstanceId, declarationKey = x.DeclarationKey, typeId = x.TypeId, source = SourceJson(x.Source, files), originId = x.OriginId,
                kind = x.Kind.ToString(), arrayLength = x.ArrayLength, indices = x.Indices,
                leaves = x.Leaves.Select(l => Row(l, q => new { aggregateId = q.AggregateId, storageId = q.StorageId, typeId = q.TypeId,
                    memberPath = q.MemberPath, high = q.High, low = q.Low, index = q.Index })).ToArray() })).ToArray(),
            constructs = metadata.Origins.Constructs.OrderBy(c => c.Id, StringComparer.Ordinal).Select(c => Row(c, x => new
            { id = x.Id, ownerId = x.OwnerId, declarationKey = x.DeclarationKey, kind = x.Kind.ToString(), label = x.Label, source = SourceJson(x.Source, files) })).ToArray(),
            contexts = metadata.Origins.Contexts.OrderBy(c => c.Id, StringComparer.Ordinal).Select(c => Row(c, x => new
            { id = x.Id, constructId = x.ConstructId, parentContextId = x.ParentContextId, index = x.Index, selectedBranch = x.SelectedBranch, bindingIds = x.BindingIds })).ToArray(),
            bindings = metadata.Configuration.Bindings.OrderBy(b => b.Id, StringComparer.Ordinal).Select(b => Row(b, x => new
            { id = x.Id, ownerId = x.OwnerId, declarationKey = x.DeclarationKey, name = x.Name, kind = x.Kind.ToString(), value = x.Value,
                source = SourceJson(x.Source, files), typeId = x.TypeId, argumentDeclaration = x.ArgumentDeclaration, dependencies = x.Dependencies })).ToArray(),
            memories = MemoriesData(model, files, token), fifoContracts = FifoData(model, files, token), registers=RegistersData(model,files,token),
            origins = metadata.Origins.Elements.OrderBy(o => o.Id, StringComparer.Ordinal).Select(Origin).ToArray()
        };
    }

    private static IEnumerable<IrElement> Elements(HardwareModel model, CancellationToken token)
    {
        foreach (var e in model.Instances.Cast<IrElement>().Concat(model.Storage).Concat(model.Expressions).Concat(model.Processes).Concat(model.Connections)) { Check(token); yield return e; }
        foreach (var e in model.MemoryMetadata?.Elements ?? Array.Empty<IrElement>()) { Check(token); yield return e; }
        foreach (var e in model.RegisterMetadata?.Elements ?? Array.Empty<IrElement>()) { Check(token); yield return e; }
        foreach (var process in model.Processes)
        {
            foreach (var local in process.Locals) { Check(token); yield return local; }
            var stack = new Stack<IrStatement>(); var work = new WireWork(token);
            void Push(IReadOnlyList<IrStatement> rows)
            {
                if (rows.Count > NativeConsumerLimits.CombinedElements - stack.Count)
                    throw Error("ResourceLimit", "Statement traversal exceeds the finite element boundary.", TraceOperationResult.ResourceLimit);
                for (int i = rows.Count - 1; i >= 0; i--) { work.Add(1); stack.Push(rows[i]); }
            }
            Push(process.Body);
            while (stack.Count != 0)
            { Check(token); var statement = stack.Pop(); yield return statement; Push(statement.WhenFalse); Push(statement.WhenTrue); }
        }
    }

    private static void Map(JsonElement value, CancellationToken token)
    {
        Fields(value, "schema context contextIdentity canonicalIr sources instances signals types aggregates constructs contexts bindings origins memories fifoContracts registers recordIntegrity");
        Context(value.GetProperty("context")); Hash(value, "contextIdentity");
        if (Text(value, "contextIdentity") != CanonicalJson.Hash(value.GetProperty("context"))) throw Error("Identity", "Map context identity differs.");
        string canonical = Text(value, "canonicalIr", NativeConsumerLimits.MapBytes);
        NativeSize(canonical);
        if (IrIdentity.Hash(canonical) != Text(value.GetProperty("context"), "contentHash")) throw Error("ContentHashMismatch", "Map native bytes differ from their exact content identity.", TraceOperationResult.IntegrityMismatch);
        var model = CanonicalIr.Deserialize(canonical, token);
        Admission(model, token);
        var expectedContext = Context(model, IrIdentity.Hash(canonical), "m17-frontend-v1", Text(value.GetProperty("context"), "implementationHash"),Text(value.GetProperty("context"),"sourceProducerFingerprint"),value.GetProperty("context").GetProperty("sourceGeneration").GetInt64());
        if (CanonicalJson.Canonical(expectedContext) != CanonicalJson.Canonical(value.GetProperty("context"))) throw Error("Identity", "Map context differs from its verified native model.");
        var expected = JsonSerializer.SerializeToElement(MapData(model, expectedContext, canonical, token), Serialization);
        // This reconstructed tree is internal comparison data. The incoming raw envelope was
        // already bounded by Parse; retain the canonical bound without copying this whole tree.
        _ = CanonicalSize(expected, NativeConsumerLimits.MapBytes, token);
        // Both trees have strict unique fields and bounded canonical Int64 numbers. DeepEquals
        // preserves exact strings/values and array order without allocating two whole map strings.
        bool equal = value.EnumerateObject().Count() == expected.EnumerateObject().Count() + 1;
        foreach (var property in expected.EnumerateObject())
        {
            Check(token);
            if (!value.TryGetProperty(property.Name, out var actual) || !JsonElement.DeepEquals(property.Value, actual))
            { equal = false; break; }
        }
        if (!equal)
            throw Error("MapIdentity", "Exact map/catalog/source/origin facts differ from the verified canonical model.", TraceOperationResult.IntegrityMismatch);
    }
}
