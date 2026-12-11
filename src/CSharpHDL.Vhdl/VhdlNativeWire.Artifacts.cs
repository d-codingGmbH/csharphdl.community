using System.Text;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Protocol;

namespace CSharpHDL.Vhdl;

public static partial class VhdlNativeWire
{
    internal static VhdlDocument CreateMap(VerifiedVhdlModel input, IReadOnlyList<GeneratedVhdlFile> files, object ranges, CancellationToken token)
    {
        Check(token);
        // XML canonicalizes unordered catalog inventories by identity. Derive
        // the JSON catalog from those exact admitted wire facts, so producer
        // construction order cannot differ from a subsequent strict readback.
        var canonical = CanonicalIr.Serialize(input.Model, token);
        // Canonical IR is already bounded by model admission and the map's
        // encoded byte limit. Count interval validation separately.
        bool large = IsLargeConfiguration(input.Configuration);
        var work = new Work(token, large);
        var canonicalModel = CanonicalIr.Deserialize(canonical, token);
        var facts = new NativeFacts(canonicalModel, token, large); var rows = JsonSerializer.SerializeToElement(ranges, JsonOptions);
        var mappings = new List<object>();
        foreach (var row in rows.EnumerateArray())
        {
            work.Add(1); string id = Text(row, "elementId", 64);
            facts.RequireMapped(id);
            if (mappings.Count >= (large ? LargeMapEntries : 65536)) throw Error("MapEntries", "Complete generated interval count exceeds its finite cap.", VhdlStatus.ResourceLimit);
            mappings.Add(new { elementId = id, key = Text(row, "key", 512), generated = row.GetProperty("generated").Clone() });
        }
        var helpers = facts.HelperTables();
        int associationLimit = large ? LargeMapEntries : 65536;
        long associations = (long)mappings.Count + helpers.Mappings.GetArrayLength();
        if (associations > associationLimit)
            throw Error("MapEntries", $"Complete root/helper association count {associations} exceeds {associationLimit}.", VhdlStatus.ResourceLimit);
        var data = new { schema = large ? LargeMapSchema : Names[1], identity = input.Identity, configuration = input.Configuration,
            parameters = new { }, nativeCanonicalIr = canonical, originAvailability = "Available",
            nativeCatalog = facts.Catalog, sources = Sources(input.Model), files = files.Select(File).ToArray(), instances = facts.Instances, elements = facts.ElementTable(), mappings,
            helperRegions = helpers.Regions, helperMappings = helpers.Mappings };
        return large ? CreateLarge(data, token) : Create(data);
    }
    internal static VhdlDocument CreateManifest(VerifiedVhdlModel input, VhdlDocument request, VhdlDocument map, IReadOnlyList<GeneratedVhdlFile> generatedFiles, CancellationToken token = default)
    {
        bool large = map.Schema == LargeMapSchema;
        var files = generatedFiles.Select(File).ToArray(); object reference = new { kind = "map", id = map.Identity, sha256 = map.Identity, byteLength = large ? CanonicalJson.CountCanonicalUtf8(map.Data, token) : Encoding.UTF8.GetByteCount(map.Json) };
        var sources = Sources(input.Model);
        var closure = JsonSerializer.SerializeToElement(new { identity = input.Identity, sources, files, map = reference }, JsonOptions);
        var data = new { schema = large ? LargeManifestSchema : Names[2], identity = input.Identity, configuration = input.Configuration,
            parameters = request.Data.GetProperty("parameters"), originAvailability = "Available", sources, files, map = reference,
            artifactSetHash = CanonicalJson.Hash(closure, null, token) };
        return large ? CreateLarge(data, token) : Create(data);
    }
    public static VhdlDocument ExportReport(VhdlEmission emission)
    {
        ArgumentNullException.ThrowIfNull(emission);
        bool large = emission.Map.Schema == LargeMapSchema;
        if (!IsMap(emission.Map.Schema) || emission.Manifest.Schema != (large ? LargeManifestSchema : Names[2]))
            throw Error("ReportContext", "An actual complete M17 emission is required.");
        var data = new { schema = large ? LargeReportSchema : Names[3], identity = emission.Map.Data.GetProperty("identity"), status = "Exported", exportStage = "Exported",
            toolStage = "NotEvaluated", comparisonStage = "NotEvaluated", mapIdentity = emission.Map.Identity, manifestIdentity = emission.Manifest.Identity,
            files = emission.Map.Data.GetProperty("files"), diagnostic = (object?)null };
        var report = large ? CreateLarge(data, default) : Create(data);
        _ = Size(report.Data, Number(emission.Manifest.Data.GetProperty("configuration").GetProperty("limits"), "maxReportBytes"), default);
        return report;
    }
    private static object File(GeneratedVhdlFile file) => new { path = file.Path, sha256 = file.Hash, byteLength = file.ByteLength };
    private static void Map(JsonElement value, CancellationToken token, bool large)
    {
        Fields(value, "schema identity configuration parameters nativeCanonicalIr originAvailability nativeCatalog sources files instances elements mappings helperRegions helperMappings recordIntegrity");
        IdentityData(value.GetProperty("identity")); Configuration(value.GetProperty("configuration"), large); EmptyParameters(value.GetProperty("parameters")); Equal(Text(value, "originAvailability"), "Available");
        IdentityOptions(value); Catalog(value, large);
        string canonical = NativeText(value, "nativeCanonicalIr", large ? LargeModelBytes : 16777216);
        if (IrIdentity.Hash(canonical) != Text(value.GetProperty("identity").GetProperty("model"), "contentHash")) throw Error("ModelIdentity", "Native canonical IR content differs.", VhdlStatus.IntegrityMismatch);
        var model = CanonicalIr.Deserialize(canonical, token); Native(model, token, large); SelectedModel(model, canonical, value.GetProperty("configuration").GetProperty("limits"), token);
        if (CanonicalJson.Canonical(ModelIdentity(model, token, large)) != CanonicalJson.Canonical(value.GetProperty("identity").GetProperty("model"))) throw Error("ModelIdentity", "Map context differs from its verified complete native model.", VhdlStatus.IntegrityMismatch);
        var facts = new NativeFacts(model, token, large);
        if (CanonicalJson.Canonical(value.GetProperty("sources")) != CanonicalJson.Canonical(Sources(model)) ||
            CanonicalJson.Canonical(value.GetProperty("instances")) != CanonicalJson.Canonical(facts.Instances) ||
            CanonicalJson.Canonical(value.GetProperty("nativeCatalog")) != CanonicalJson.Canonical(facts.Catalog)) throw Error("NativeCatalog", "Map source/type/configuration/origin closure differs from verified native facts.", VhdlStatus.IntegrityMismatch);
        var table = Rows(value, "elements", 65536); var expectedTable = facts.ElementTable();
        if (CanonicalJson.Canonical(table) != CanonicalJson.Canonical(expectedTable))
            throw Error("NativeMapping", "The unique complete element table differs from verified native type/source/origin/artifact facts.", VhdlStatus.IntegrityMismatch);
        var files = value.GetProperty("files").EnumerateArray().ToDictionary(f => Text(f, "path"), StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal); var covered = new HashSet<string>(StringComparer.Ordinal); var work = new Work(token, large);
        foreach (var row in Rows(value, "mappings", large ? LargeMapEntries : 65536).EnumerateArray())
        {
            Check(token); work.Add(1);
            Fields(row, "elementId key generated");
            Text(row, "key", 512); facts.RequireMapped(Text(row, "elementId", 64));
            var generated = row.GetProperty("generated"); Generated(generated, files);
            if (Text(generated, "file", 512) == VhdlHelpers.File.Path || Text(generated, "file", 512) == VhdlStructuredHelpers.File.Path || Text(row, "key", 512).StartsWith("helper:", StringComparison.Ordinal))
                throw Error("HelperMapping", "Root mappings cannot duplicate compact helper-region links.", VhdlStatus.IntegrityMismatch);
            work.Add(1); covered.Add(Text(row, "elementId", 64));
            if (!seen.Add(Text(row, "elementId") + "/" + CanonicalJson.Canonical(generated))) throw Error("MapDuplicate", "Repeated identical native/generated interval.");
        }
        facts.CompleteCoverage(covered);
        var helperRegions = Rows(value, "helperRegions", 65536); var helperMappings = Rows(value, "helperMappings", large ? LargeMapEntries : 65536);
        if ((long)value.GetProperty("mappings").GetArrayLength() + helperMappings.GetArrayLength() > (large ? LargeMapEntries : 65536)) throw Error("MapEntries", "Complete root/helper association count exceeds its existing cap.", VhdlStatus.ResourceLimit);
        var helpers = facts.HelperTables();
        if (CanonicalJson.Canonical(helperRegions) != CanonicalJson.Canonical(helpers.Regions) || CanonicalJson.Canonical(helperMappings) != CanonicalJson.Canonical(helpers.Mappings))
            throw Error("HelperCoverage", "Compact helper regions and element links must equal the complete verified dependency closure.", VhdlStatus.IntegrityMismatch);
        _ = Size(value, Number(value.GetProperty("configuration").GetProperty("limits"), "maxMapBytes"), token);
    }
    private static void Manifest(JsonElement value, bool large)
    {
        Fields(value, "schema identity configuration parameters originAvailability sources files map artifactSetHash recordIntegrity");
        IdentityData(value.GetProperty("identity")); Configuration(value.GetProperty("configuration"), large); EmptyParameters(value.GetProperty("parameters")); Equal(Text(value, "originAvailability"), "Available");
        IdentityOptions(value); Catalog(value, large); Reference(value.GetProperty("map"), Number(value.GetProperty("configuration").GetProperty("limits"), "maxMapBytes")); Hash(value, "artifactSetHash");
        var closure = JsonSerializer.SerializeToElement(new { identity = value.GetProperty("identity"), sources = value.GetProperty("sources"), files = value.GetProperty("files"), map = value.GetProperty("map") }, JsonOptions);
        if (CanonicalJson.Hash(closure) != Text(value, "artifactSetHash")) throw Error("ArtifactIdentity", "Manifest artifact closure differs.", VhdlStatus.IntegrityMismatch);
        _ = Size(value, Number(value.GetProperty("configuration").GetProperty("limits"), "maxManifestBytes"), default);
    }
    private static void Report(JsonElement value, bool large)
    {
        Fields(value, "schema identity status exportStage toolStage comparisonStage mapIdentity manifestIdentity files diagnostic recordIntegrity");
        IdentityData(value.GetProperty("identity")); Equal(Text(value, "status"), "Exported"); Equal(Text(value, "exportStage"), "Exported");
        Equal(Text(value, "toolStage"), "NotEvaluated"); Equal(Text(value, "comparisonStage"), "NotEvaluated"); Hash(value, "mapIdentity"); Hash(value, "manifestIdentity");
        Files(value.GetProperty("files"), large ? LargeGeneratedBytes : 4194304); if (value.GetProperty("diagnostic").ValueKind != JsonValueKind.Null) throw Error("ReportState", "Export-stage success does not carry a tool or comparison claim.");
    }
    private static void IdentityOptions(JsonElement value)
    {
        var identity = value.GetProperty("identity");
        if (Text(identity, "configurationHash") != CanonicalJson.Hash(value.GetProperty("configuration")) || Text(identity, "parametersHash") != CanonicalJson.Hash(value.GetProperty("parameters")))
            throw Error("ConfigurationIdentity", "Exact export configuration or parameter identity differs.", VhdlStatus.IntegrityMismatch);
    }
    private static void Catalog(JsonElement value, bool large)
    {
        var sources = Rows(value, "sources", NativeLimits.MaximumSourceFiles); if (sources.GetArrayLength() == 0) throw Error("SourceCatalog", "A complete source catalog is required."); string? previous = null;
        foreach (var source in sources.EnumerateArray())
        { Fields(source, "path hash utf16Length"); string path = Text(source, "path", 512); VhdlWire.CheckPath(path); Hash(source, "hash"); Number(source, "utf16Length", 0, NativeLimits.MaximumSourceFileBytes); if (previous is not null && StringComparer.Ordinal.Compare(previous, path) >= 0) throw Error("CatalogOrder", "Source catalog must be unique ordinal paths."); previous = path; }
        if (CanonicalJson.Hash(sources) != Text(value.GetProperty("identity").GetProperty("model"), "sourceCatalogHash")) throw Error("SourceIdentity", "Exact source catalog identity differs.", VhdlStatus.IntegrityMismatch);
        Files(value.GetProperty("files"), large ? LargeGeneratedBytes : 4194304);
        var limits = value.GetProperty("configuration").GetProperty("limits");
        if (value.GetProperty("files").GetArrayLength() > Number(limits, "maxGeneratedFiles") || value.GetProperty("files").EnumerateArray().Sum(f => (long)Number(f, "byteLength")) > Number(limits, "maxGeneratedBytes"))
            throw Error("FileBudget", "Generated catalog exceeds its selected reduced limits.", VhdlStatus.ResourceLimit);
    }
    private static void SelectedModel(HardwareModel model, string canonical, JsonElement limits, CancellationToken token)
    {
        if (model.Instances.Count > Number(limits, "maxInstances") || model.Storage.Count > Number(limits, "maxStorage") || model.Processes.Count > Number(limits, "maxProcesses") ||
            Encoding.UTF8.GetByteCount(canonical) > Number(limits, "maxModelBytes") || model.Instances.Any(i => i.Instance.Split('/').Length > Number(limits, "maxInstanceDepth")))
            throw Error("ModelBudget", "Native shape exceeds the map's selected reduced limits.", VhdlStatus.ResourceLimit);
        var findings = IrVerifier.Verify(model, cancellationToken: token, limits: new IrVerificationLimits(Number(limits, "maxWidth"), Number(limits, "maxModelElements"), Number(limits, "maxExpressionDepth")));
        if (findings.Count != 0) throw new InvalidIrException(findings);
        long elementCount = Elements(model, token).LongCount();
        if (model.Metadata.ItemCount + model.MemoryMetadata.ItemCount - model.MemoryMetadata.RowCount + model.RegisterMetadata.ItemCount - model.RegisterMetadata.RowCount + elementCount + model.Sources.Count > Number(limits, "maxModelElements"))
            throw Error("ModelElements", "Complete native elements, metadata and sources exceed the map's selected element cap.", VhdlStatus.ResourceLimit);
        long work = model.Metadata.WorkCount + model.Metadata.ItemCount + model.MemoryMetadata.WorkCount + model.MemoryMetadata.ItemCount + model.RegisterMetadata.WorkCount + model.RegisterMetadata.ItemCount + model.Sources.Count + elementCount;
        int maximumWork = Number(limits, "maxLoweringWork");
        if (work > maximumWork) throw Error("ModelWork", "Complete native metadata exceeds the map's selected work cap.", VhdlStatus.ResourceLimit);
        long memoryWork = VhdlMemory.Work(model) + VhdlNativeRegisters.Work(model);
        if (memoryWork > maximumWork - work) throw Error("ModelWork", "Complete memory/guard/image lowering exceeds selected work.", VhdlStatus.ResourceLimit);
        work += memoryWork;
        var expressions = model.Expressions.ToDictionary(e => e.Id, StringComparer.Ordinal);
        foreach (var expression in model.Expressions)
        {
            Check(token);
            if (VhdlStructuredOperations.IntermediateWidth(expression, expressions) > Number(limits, "maxWidth"))
                throw Error("IntermediateWidth", "Full native arithmetic intermediates exceed the map's selected width cap.", VhdlStatus.ResourceLimit);
            long cost = VhdlStructuredOperations.Work(expression, expressions);
            if (cost > maximumWork - work) throw Error("ModelWork", "Complete native arithmetic exceeds the map's selected work cap.", VhdlStatus.ResourceLimit);
            work += cost;
        }
    }
    private static void Files(JsonElement files, int maximumBytes)
    {
        if (files.ValueKind != JsonValueKind.Array || files.GetArrayLength() is < 1 or > 64) throw Error("FileSet", "A complete bounded generated file catalog is required.");
        string? previous = null; long total = 0; var folded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files.EnumerateArray())
        { Fields(file, "path sha256 byteLength"); string path = Text(file, "path", 512); VhdlWire.CheckPath(path); Hash(file, "sha256"); total += Number(file, "byteLength", 1, maximumBytes);
            if (!path.EndsWith(".vhd", StringComparison.Ordinal) || !folded.Add(path) || previous is not null && StringComparer.Ordinal.Compare(previous, path) >= 0 || total > maximumBytes) throw Error("FileSet", "Generated catalogs must be distinct ordinal bounded .vhd files."); previous = path; }
        var byPath = files.EnumerateArray().ToDictionary(f => Text(f, "path"), StringComparer.Ordinal);
        foreach (var helper in new[] { VhdlHelpers.File, VhdlStructuredHelpers.File })
            if (!byPath.TryGetValue(helper.Path, out var row) || Text(row, "sha256") != helper.Hash || Number(row, "byteLength") != helper.ByteLength)
                throw Error("HelperClosure", "Both exact compiled helper packages are mandatory.", VhdlStatus.IntegrityMismatch);
        var roots = byPath.Keys.Where(p => p != VhdlHelpers.File.Path && p != VhdlStructuredHelpers.File.Path).ToArray();
        if (files.GetArrayLength() != 3 || roots.Length != 1 || !roots[0].StartsWith("rtl/m_", StringComparison.Ordinal))
            throw Error("UnitClosure", "M16 VHDL requires both helpers and one concrete expanded root.", VhdlStatus.IntegrityMismatch);
    }
    private static void Reference(JsonElement value, int mapBytes)
    { Fields(value, "kind id sha256 byteLength"); Equal(Text(value, "kind"), "map"); Hash(value, "id"); Hash(value, "sha256"); Equal(Text(value, "id"), Text(value, "sha256")); Number(value, "byteLength", 1, mapBytes); }
    private static void Generated(JsonElement value, IReadOnlyDictionary<string, JsonElement> files)
    {
        Fields(value, "file hash fileByteLength startByte lengthBytes line column"); string path = Text(value, "file", 512); VhdlWire.CheckPath(path); Hash(value, "hash");
        if (!files.TryGetValue(path, out var file) || Text(value, "hash") != Text(file, "sha256") || Number(value, "fileByteLength") != Number(file, "byteLength")) throw Error("GeneratedIdentity", "Generated interval differs from its exact file catalog.");
        int length = Number(file, "byteLength"), start = Number(value, "startByte", 0, length), count = Number(value, "lengthBytes", 1, length);
        if (count > length - start) throw Error("GeneratedSpan", "Generated UTF-8 interval exceeds actual file bounds."); Number(value, "line", 1, length + 1); Number(value, "column", 1, length + 1);
    }

    private sealed class NativeFacts
    {
        private readonly Dictionary<string, IrElement> elements;
        private readonly Dictionary<string, IrInstance> instances;
        private readonly Dictionary<string, IrSourceFile> sources;
        private readonly Dictionary<string, StructuredElementOrigin> origins;
        private readonly Dictionary<string, StructuredAggregateLeaf> leaves;
        private readonly Dictionary<string, string> aliases = new(StringComparer.Ordinal);
        private readonly Work work;
        private readonly int mapEntries;
        private readonly HardwareModel model;
        private readonly Dictionary<string, (NativeGeneratedArtifact Artifact, NativeGeneratedSpanAssociation Span)> associations = new(StringComparer.Ordinal);
        internal JsonElement Catalog { get; }
        internal JsonElement Instances { get; }
        internal NativeFacts(HardwareModel model, CancellationToken token, bool large)
        {
            this.model = model; mapEntries = large ? LargeMapEntries : 65536; work = new Work(token, large); work.Add(model.Metadata.ItemCount); work.Add(model.Metadata.WorkCount); work.Add(model.MemoryMetadata.ItemCount); work.Add(model.MemoryMetadata.WorkCount); work.Add(model.RegisterMetadata.WorkCount); work.Add(model.RegisterMetadata.ItemCount);
            work.Add((long)model.Sources.Count + model.Instances.Count + model.Storage.Count + model.Connections.Count);
            foreach (var artifact in model.RegisterMetadata.Artifacts.Where(a => a.Role == "Decoder"))
                foreach (var association in artifact.Spans)
                { work.Add(1); if (!associations.TryAdd(association.ElementId, (artifact, association))) throw Error("GeneratedAssociation", "An executable element has ambiguous decoder source associations."); }
            sources = model.Sources.ToDictionary(s => s.Path, StringComparer.Ordinal); instances = model.Instances.ToDictionary(i => i.Instance, StringComparer.Ordinal);
            elements = Elements(model, token).Select(e => { work.Add(1); return e; }).ToDictionary(e => e.Id, StringComparer.Ordinal); origins = model.Metadata.Origins.Elements.ToDictionary(o => o.ElementId, StringComparer.Ordinal);
            leaves = model.Metadata.Aggregates.SelectMany(a => a.Leaves).ToDictionary(l => l.StorageId, StringComparer.Ordinal);
            var incoming = model.Connections.ToDictionary(c => c.To, c => c.From, StringComparer.Ordinal);
            foreach (var storage in model.Storage)
            {
                string cursor = storage.Id; var path = new List<string>(); var seen = new HashSet<string>(StringComparer.Ordinal);
                while (!aliases.TryGetValue(cursor, out var cached))
                { work.Add(1); if (!seen.Add(cursor)) throw Error("AliasCycle", "Verified alias closure cannot cycle."); path.Add(cursor); if (!incoming.TryGetValue(cursor, out var from)) break; cursor = from; }
                string root = aliases.GetValueOrDefault(cursor) ?? cursor; foreach (string id in path) { work.Add(1); aliases[id] = root; }
            }
            Catalog = JsonSerializer.SerializeToElement(new { scalar = model.Metadata, memory = model.MemoryMetadata, registers = model.RegisterMetadata }, JsonOptions);
            Instances = JsonSerializer.SerializeToElement(model.Instances.OrderBy(i => i.Instance, StringComparer.Ordinal).Select(i => new
            { instanceId = i.Id, path = i.Instance, declaration = i.Key, originId = origins[i.Id].Id,
                contextIds = origins[i.Id].ContextIds, bindingIds = origins[i.Id].BindingIds, source = Source(i.Source) }).ToArray(), JsonOptions);
        }
        private object Source(IrSource source) => new { path = source.Path, hash = source.Hash, sourceUtf16Length = sources[source.Path].Utf16Length,
            start = source.Start, length = source.Length, declaration = source.Declaration };
        internal JsonElement Mapping(string id)
        {
            work.Add(1); if (!elements.TryGetValue(id, out var element)) throw Error("NativeElement", "Mapped native element is absent.", VhdlStatus.IntegrityMismatch);
            IrType? type = VhdlMemory.PhysicalType(model, element);
            string? typeId = VhdlMemory.TypeId(model, element);
            var origin = origins[id]; leaves.TryGetValue(id, out var leaf);
            associations.TryGetValue(id, out var link); var artifact = link.Artifact; var association = link.Span;
            work.Add((long)origin.ContextIds.Count + origin.BindingIds.Count);
            return JsonSerializer.SerializeToElement(new { elementId = id, instanceId = instances[element.Instance].Id,
                kind = VhdlNativeRegisters.Kind(element), nativeKey = element.Key, type = type is null ? null : new { width = type.Width, signed = type.Signed, domain = type.Domain.ToString() },
                nativeTypeId = typeId, canonicalCellId = element is IrStorage ? aliases[id] : null, source = Source(association?.DeclarationSource ?? element.Source), originalSource = Source(element.Source),
                generatedSource = association is null ? null : Source(association.GeneratedSource), artifactId = artifact?.Id, artifactRole = artifact?.Role,
                aggregateId = origin.AggregateId, memberPath = origin.MemberPath, index = leaf?.Index,
                originId = origin.Id, contextIds = origin.ContextIds, bindingIds = origin.BindingIds }, JsonOptions);
        }
        internal void RequireMapped(string id)
        {
            work.Add(1);
            if (!elements.TryGetValue(id, out var element) || element is IrInstance)
                throw Error("NativeElement", "Interval must reference an actual noninstance element table row.", VhdlStatus.IntegrityMismatch);
        }
        internal JsonElement ElementTable()
            => JsonSerializer.SerializeToElement(elements.Values.Where(e => e is not IrInstance).OrderBy(e => e.Id, StringComparer.Ordinal).Select(e => Mapping(e.Id)).ToArray(), JsonOptions);
        internal void CompleteCoverage(IReadOnlySet<string> covered)
        {
            int expected = 0;
            foreach (var element in elements.Values)
            {
                work.Add(1); if (element is IrInstance) continue; expected++;
                if (!covered.Contains(element.Id)) throw Error("MapCoverage", "A complete expanded map must retain every executable native element.", VhdlStatus.IntegrityMismatch);
            }
            if (expected == 0 || covered.Count != expected) throw Error("MapCoverage", "Executable mapping IDs and the complete verified native inventory differ.", VhdlStatus.IntegrityMismatch);
        }
        internal (JsonElement Regions, JsonElement Mappings) HelperTables()
        {
            var regions = new Dictionary<string, object>(StringComparer.Ordinal); var links = new List<(string Element, string Region)>();
            foreach (var expression in elements.Values.OfType<IrExpression>().OrderBy(e => e.Id, StringComparer.Ordinal)) foreach (var region in HelperRegions(expression.Op))
            {
                work.Add(1); string id = RegionId(region);
                if (links.Count >= mapEntries) throw Error("MapEntries", "Complete helper association count exceeds its existing cap.", VhdlStatus.ResourceLimit);
                links.Add((expression.Id, id));
                if (regions.ContainsKey(id)) continue;
                work.Add(1); var file = region.File == VhdlHelpers.File.Path ? VhdlHelpers.File : VhdlStructuredHelpers.File;
                regions.Add(id, new { regionId = id, function = region.Function, generated = new { file = region.File, hash = region.Hash,
                    fileByteLength = file.ByteLength, startByte = region.StartByte, lengthBytes = region.LengthBytes, line = region.Line, column = region.Column } });
            }
            work.Add(regions.Count + links.Count);
            return (JsonSerializer.SerializeToElement(regions.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Value).ToArray(), JsonOptions),
                JsonSerializer.SerializeToElement(links.OrderBy(p => p.Element, StringComparer.Ordinal).ThenBy(p => p.Region, StringComparer.Ordinal).Select(p => new { elementId = p.Element, regionId = p.Region }).ToArray(), JsonOptions));
        }
        private static string RegionId(VhdlHelperRegion region) => IrIdentity.Element("vhdl-helper-region", region.File, region.Function + "/" + region.StartByte.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/" + region.LengthBytes.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }
    private static IEnumerable<IrElement> Elements(HardwareModel model, CancellationToken token)
    {
        foreach (var e in model.Instances.Cast<IrElement>().Concat(model.Storage).Concat(model.Expressions).Concat(model.Processes).Concat(model.Connections)) { Check(token); yield return e; }
        foreach (var e in model.MemoryMetadata.Elements.Concat(model.RegisterMetadata.Elements)) { Check(token); yield return e; }
        foreach (var process in model.Processes)
        {
            foreach (var local in process.Locals) { Check(token); yield return local; }
            var stack = new Stack<IrStatement>();
            void Push(IReadOnlyList<IrStatement> rows)
            {
                if (rows.Count > 65536 - stack.Count) throw Error("ModelElements", "Statement traversal exceeds its finite element bound.", VhdlStatus.ResourceLimit);
                for (int i = rows.Count - 1; i >= 0; i--) { Check(token); stack.Push(rows[i]); }
            }
            Push(process.Body);
            while (stack.Count != 0) { Check(token); var s = stack.Pop(); yield return s; Push(s.WhenFalse); Push(s.WhenTrue); }
        }
    }
    internal static IReadOnlyList<VhdlHelperRegion> HelperRegions(IrOp op)
    {
        string function = op switch { IrOp.Not => "chdl_not", IrOp.And => "chdl_and", IrOp.Or => "chdl_or", IrOp.Xor => "chdl_xor", IrOp.Add => "chdl_add", IrOp.Equal => "chdl_equal", IrOp.ExactEqual => "chdl_exact", IrOp.Mux => "chdl_mux", IrOp.Slice => "chdl_slice", IrOp.Concat => "chdl_concat", IrOp.ZeroExtend => "chdl_zero", IrOp.SignExtend => "chdl_sign", IrOp.Truncate => "chdl_truncate", IrOp.Is0 or IrOp.Is1 or IrOp.IsX or IrOp.IsZ => "chdl_is", _ => "chdl_guard" };
        return VhdlHelpers.Regions.Where(h => h.Function == function || h.Function is "chdl_guard" or "chdl_native").Concat(VhdlStructuredHelpers.ForOperation(op)).ToArray();
    }
}
