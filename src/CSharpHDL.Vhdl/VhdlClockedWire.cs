using System.Text;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Protocol;

namespace CSharpHDL.Vhdl;

/// <summary>Explicit bounded scalar M30 export data. No filesystem, simulation or physical qualification.</summary>
public static class VhdlClockedWire
{
    public const string Profile = "m30-scalar-vhdl-v1";
    public const string RequestSchema = "chdl.vhdl.m30.request.v1";
    public const string MapSchema = "chdl.vhdl.m30.map.v1";
    public const string PlanSchema = "chdl.vhdl.m30.plan.v1";
    public const string ManifestSchema = "chdl.vhdl.m30.manifest.v1";
    public static string ImplementationHash => VhdlWire.ImplementationHash;
    private static JsonElement Data(object? value) => JsonSerializer.SerializeToElement(value);
    // The complete native IR plus exact mapping catalogue has its own finite cap;
    // request and generated HDL-file limits remain independently unchanged.
    public const int MaxDocumentBytes = 2097152;
    private static JsonElement SealM30(JsonElement payload)
    {
        string canonical=CanonicalJson.Canonical(payload);
        string sealedJson=canonical[..^1]+",\"recordIntegrity\":{\"algorithm\":\"sha256\",\"payloadHash\":\""+CanonicalJson.Hash(payload)+"\"}}";
        int bytes=Encoding.UTF8.GetByteCount(sealedJson);
        if(bytes>MaxDocumentBytes)throw Error("PayloadLimit",$"M30 complete sealed document requires {bytes} bytes; selected cap is {MaxDocumentBytes}.",VhdlStatus.ResourceLimit);
        return CanonicalJson.Parse(sealedJson,MaxDocumentBytes);
    }

    private static bool Same(JsonElement a, JsonElement b) => CanonicalJson.Canonical(a) == CanonicalJson.Canonical(b);
    private static VhdlContractException Error(string code, string message, VhdlStatus status = VhdlStatus.InvalidRequest) => new(code, message, status);
    private static void Fields(JsonElement value, string names) => VhdlStructuredWire.Fields(value, names);
    private static JsonElement Limits() => Data(VhdlWire.Limits.EnumerateObject().ToDictionary(p=>p.Name,
        p=>(object)(p.Name is "maxMapBytes" or "maxManifestBytes" ? Data(MaxDocumentBytes) : p.Value.Clone()),StringComparer.Ordinal));
    private static JsonElement Configuration(bool comments) => Data(new {
        profile = Profile, dialect = "IEEE1076-2008", clockStrategy = "exact-event-last-value-v1", layout = "ReadableFlattened",
        sourceComments = comments, initialization = "SourceOrUnknown", documentByteLimit = MaxDocumentBytes, limits = Limits() , domainProfile="m30-native-01xz-v1", observationProfile="m30-domain-phase-v1", libraryPolicy="selected-fresh-work-v1"
    });
    public static VhdlDocument Request(HardwareModel model, bool sourceComments = true)
        => Parse(CanonicalJson.Canonical(Data(new { schema = RequestSchema, operation = "export", resourceId = "m30-scalar",
            model = ModelIdentity(model), exporterImplementationHash = ImplementationHash, configuration = Configuration(sourceComments),
            parameters = new { }, artifactId = (string?)null, toolProfileHash = (string?)null, comparison = (object?)null })));
    public static JsonElement ModelIdentity(HardwareModel model, CancellationToken cancellationToken = default)
    {
        Native(model, cancellationToken); string canonical = CanonicalIr.Serialize(model, cancellationToken);
        if (Encoding.UTF8.GetByteCount(canonical) > 1048576) throw Error("ModelBytes", "M30 scalar export canonical model exceeds 1 MiB.", VhdlStatus.ResourceLimit);
        return Data(new { modelId = model.Id, contentHash = IrIdentity.Hash(canonical), sourceCatalogHash = CanonicalJson.Hash(Sources(model)),
            nativeConfigurationHash = model.ConfigurationHash, schemaVersion = model.Profile.Schema, profile = model.Profile.Id,
            semantics = model.Profile.Semantics, nativeRules = model.Profile.NativeRules, contractHash = model.Profile.ContractHash,
            frontendVersion = "m30-frontend-v1", clockCatalogHash = CanonicalJson.Hash(ClockCatalog(model)),
            processDomainsHash = CanonicalJson.Hash(ProcessDomains(model)) });
    }
    public static JsonElement Identity(JsonElement request) => Data(new { model = request.GetProperty("model"), exporterImplementationHash = ImplementationHash,
        configurationHash = CanonicalJson.Hash(request.GetProperty("configuration")), parametersHash = CanonicalJson.Hash(request.GetProperty("parameters")) });
    private static JsonElement Sources(HardwareModel model) => Data(model.Sources.OrderBy(s => s.Path, StringComparer.Ordinal).Select(s => new { path=s.Path, hash=s.Hash, utf16Length=s.Utf16Length }).ToArray());
    internal static JsonElement ClockCatalog(HardwareModel model)
    {
        var incoming = model.Connections.ToDictionary(c => c.To, c => c.From, StringComparer.Ordinal);
        string Root(string id) { while (incoming.TryGetValue(id, out var parent)) id = parent; return id; }
        return Data(model.ClockMetadata!.Domains.OrderBy(d => d.Id, StringComparer.Ordinal).Select(d => new {
            id=d.Id, instance=d.Instance, key=d.Key, clockId=d.ClockId, rootClockId=Root(d.ClockId), resetRequestId=d.ResetRequestId,
            effectiveResetId=d.EffectiveResetId, releaseRegisters=d.ReleaseRegisters,
            source=new { path=d.Source.Path, hash=d.Source.Hash, start=d.Source.Start, length=d.Source.Length }
        }).ToArray());
    }
    internal static JsonElement ProcessDomains(HardwareModel model) => Data(model.ClockMetadata!.ProcessDomains.OrderBy(p=>p.ProcessId,StringComparer.Ordinal).Select(p=>new { processId=p.ProcessId, domainId=p.DomainId }).ToArray());
    private static void Native(HardwareModel model, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(model); token.ThrowIfCancellationRequested();
        if (!IrProfile.IsM30(model.Profile) || model.ClockMetadata is null || model.Metadata is null || model.MemoryMetadata is not null || model.RegisterMetadata is not null)
            throw Error("NativeProfile", "Exact verified scalar M30 clock metadata required; memory/register-bank catalogs are unsupported.", VhdlStatus.UnsupportedModel);
        var findings = IrVerifier.Verify(model, cancellationToken:token, limits:new IrVerificationLimits(4096,8192,64));
        if (findings.Count != 0)
        {
            var finding = findings[0];
            const VhdlStatus status = VhdlStatus.RejectedModel;
            string code = "NativeIR." + finding.Code;
            throw Error(code, "M30 IR/domain verification rejected export. " + finding.FormatDiagnostic(code, status.ToString()), status);
        }
    }
    internal static void VerifyClockRoots(HardwareModel model, string[] clocks, IReadOnlyDictionary<string,string> canonical)
    {
        var declared = model.ClockMetadata!.Domains.Select(d=>canonical[d.ClockId]).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (!declared.SequenceEqual(clocks.Order(StringComparer.Ordinal),StringComparer.Ordinal))
            throw Error("ClockDomain", "Declared domains differ from the actual clocked-process roots.", VhdlStatus.RejectedModel);
    }
    internal static void ValidateRequest(VhdlDocument request)
    {
        if (request.Schema != RequestSchema) throw Error("RequestSchema", "Explicit M30 request required.");
        _ = Parse(request.Json);
    }
    public static VhdlDocument Parse(string json, CancellationToken cancellationToken = default)
    {
        try { return ParseCore(json,cancellationToken); }
        catch(ProtocolContractException e) { throw Error(e.Code,e.Message,e.Code=="PayloadLimit"?VhdlStatus.ResourceLimit:VhdlStatus.InvalidRequest); }
        catch(InvalidIrException) { throw Error("NativeIR","Invalid complete M30 native model.",VhdlStatus.RejectedModel); }
        catch(OperationCanceledException) { throw Error("Canceled","M30 export data canceled.",VhdlStatus.Canceled); }
        catch(Exception e) when(e is KeyNotFoundException or InvalidOperationException or ArgumentException or FormatException or OverflowException or JsonException) { throw Error("Schema","Malformed closed M30 export data."); }
    }
    private static VhdlDocument ParseCore(string json, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Encoding.UTF8.GetByteCount(json)>MaxDocumentBytes) throw Error("PayloadLimit", "M30 export document exceeds 2 MiB.", VhdlStatus.ResourceLimit);
        var value=CanonicalJson.Parse(json,MaxDocumentBytes); string schema=value.GetProperty("schema").GetString()!;
        if(schema==PlanSchema)
        {
            Fields(value,"schema identity structureHash structure storageCount processCount recordIntegrity"); CanonicalJson.VerifyIntegrity(value);
            var identity=value.GetProperty("identity");Fields(identity,"model exporterImplementationHash configurationHash parametersHash");CheckModel(identity.GetProperty("model"));
            if(identity.GetProperty("exporterImplementationHash").GetString()!=ImplementationHash || !VhdlWire.IsHash(identity.GetProperty("configurationHash").GetString()!) || identity.GetProperty("parametersHash").GetString()!=CanonicalJson.Hash(Data(new{})) || value.GetProperty("structureHash").GetString()!=CanonicalJson.Hash(value.GetProperty("structure")))throw Error("PlanIdentity","M30 plan identity/hash differs.",VhdlStatus.IntegrityMismatch);
            if(value.GetProperty("storageCount").GetInt32() is <1 or >8192 || value.GetProperty("processCount").GetInt32() is <1 or >8192)throw Error("PlanBudget","M30 plan counts exceed the finite cap.",VhdlStatus.ResourceLimit);
            return new(schema,value);
        }
        if (schema==RequestSchema)
        {
            Fields(value,"schema operation resourceId model exporterImplementationHash configuration parameters artifactId toolProfileHash comparison");
            if (value.GetProperty("operation").GetString()!="export" || value.GetProperty("resourceId").GetString()!="m30-scalar" || value.GetProperty("exporterImplementationHash").GetString()!=ImplementationHash)
                throw Error("RequestContext","Exact M30 operation/resource/exporter context required.",VhdlStatus.ForeignContext);
            if (Encoding.UTF8.GetByteCount(json)>65536) throw Error("PayloadLimit","M30 request exceeds 64 KiB.",VhdlStatus.ResourceLimit);
            foreach(string field in new[]{"artifactId","toolProfileHash","comparison"}) if(value.GetProperty(field).ValueKind!=JsonValueKind.Null) throw Error("Operation","M30 export does not claim tool execution or comparison.");
            if(value.GetProperty("parameters").ValueKind!=JsonValueKind.Object || value.GetProperty("parameters").EnumerateObject().Any()) throw Error("Parameters","Concrete verified specialization required.");
            CheckModel(value.GetProperty("model"));
        }
        else if (schema==MapSchema || schema==ManifestSchema)
        {
            Fields(value,schema==MapSchema?"schema identity configuration nativeCanonicalIr originAvailability sources files instances mappings clockDomains processDomains recordIntegrity":"schema identity configuration originAvailability sources files map clockDomains processDomains artifactSetHash recordIntegrity");
            Fields(value.GetProperty("recordIntegrity"),"algorithm payloadHash"); CanonicalJson.VerifyIntegrity(value); CatalogFields(value); var identity=value.GetProperty("identity"); Fields(identity,"model exporterImplementationHash configurationHash parametersHash"); CheckModel(identity.GetProperty("model"));
            if (identity.GetProperty("exporterImplementationHash").GetString()!=ImplementationHash || identity.GetProperty("configurationHash").GetString()!=CanonicalJson.Hash(value.GetProperty("configuration")) || identity.GetProperty("parametersHash").GetString()!=CanonicalJson.Hash(Data(new{}))) throw Error("Identity","M30 exporter/options identity differs.",VhdlStatus.ForeignContext);
            if(value.GetProperty("originAvailability").GetString()!="Available" || identity.GetProperty("model").GetProperty("sourceCatalogHash").GetString()!=CanonicalJson.Hash(value.GetProperty("sources")) || identity.GetProperty("model").GetProperty("clockCatalogHash").GetString()!=CanonicalJson.Hash(value.GetProperty("clockDomains")) || identity.GetProperty("model").GetProperty("processDomainsHash").GetString()!=CanonicalJson.Hash(value.GetProperty("processDomains"))) throw Error("CatalogIdentity","M30 source/domain catalog differs.",VhdlStatus.IntegrityMismatch);
            if(schema==MapSchema)
            {
                string canonical=value.GetProperty("nativeCanonicalIr").GetString()!;
                var model=CanonicalIr.Deserialize(canonical,cancellationToken); Native(model,cancellationToken);
                if(!Same(ModelIdentity(model,cancellationToken),identity.GetProperty("model")) || !Same(ClockCatalog(model),value.GetProperty("clockDomains")) || !Same(ProcessDomains(model),value.GetProperty("processDomains"))) throw Error("ModelIdentity","M30 map differs from its verified complete native model.",VhdlStatus.IntegrityMismatch);
                if(value.GetProperty("mappings").GetArrayLength()>8192) throw Error("MapEntries","M30 map exceeds 8192 intervals.",VhdlStatus.ResourceLimit);
                MappingRows(value,model);
            }
            else
            {
                var map=value.GetProperty("map");Fields(map,"kind id sha256 byteLength");
                if(map.GetProperty("kind").GetString()!="map" || map.GetProperty("id").GetString()!=map.GetProperty("sha256").GetString() || !VhdlWire.IsHash(map.GetProperty("id").GetString()!) || map.GetProperty("byteLength").GetInt32() is <1 or >MaxDocumentBytes) throw Error("MapIdentity","M30 map reference is invalid.");
                var closure=Data(new { identity, sources=value.GetProperty("sources"), files=value.GetProperty("files"), map });
                if(value.GetProperty("artifactSetHash").GetString()!=CanonicalJson.Hash(closure)) throw Error("ArtifactIdentity","M30 closure hash differs.",VhdlStatus.IntegrityMismatch);
            }
            var files=value.GetProperty("files"); if(files.ValueKind!=JsonValueKind.Array || files.GetArrayLength() is <1 or >64) throw Error("Files","Finite complete file list required.");
            var seen=new HashSet<string>(StringComparer.Ordinal);long total=0;
            foreach(var file in files.EnumerateArray()) { Fields(file,"path sha256 byteLength");string path=file.GetProperty("path").GetString()!;VhdlWire.CheckPath(path);if(!seen.Add(path)||!VhdlWire.IsHash(file.GetProperty("sha256").GetString()!)||file.GetProperty("byteLength").GetInt32() is <1 or >1048576)throw Error("Files","Invalid or duplicate M30 file.");total+=file.GetProperty("byteLength").GetInt32(); }
            if(total>1048576)throw Error("PayloadLimit","M30 file closure exceeds 1 MiB.",VhdlStatus.ResourceLimit);
        }
        else throw Error("SchemaVersion","Explicit M30 export schema required.");
        var configuration=value.GetProperty("configuration"); bool comments=configuration.GetProperty("sourceComments").GetBoolean();
        if(!Same(configuration,Configuration(comments)))throw Error("Configuration","Exact finite selected M30 options required.");
        return new(schema,value);
    }
    private static void CatalogFields(JsonElement value)
    {
        var sources=value.GetProperty("sources");var domains=value.GetProperty("clockDomains");var mappings=value.GetProperty("processDomains");
        if(sources.ValueKind!=JsonValueKind.Array || sources.GetArrayLength()>64 || domains.ValueKind!=JsonValueKind.Array || domains.GetArrayLength() is <1 or >64 || mappings.ValueKind!=JsonValueKind.Array || mappings.GetArrayLength() is <1 or >8192)throw Error("CatalogBudget","M30 finite source/domain/process catalogs required.",VhdlStatus.ResourceLimit);
        var sourceLengths=new Dictionary<string,int>(StringComparer.Ordinal);string? previous=null;
        foreach(var source in sources.EnumerateArray())
        {
            Fields(source,"path hash utf16Length");string path=VhdlStructuredWire.Text(source,"path",512);VhdlStructuredWire.Hash(source,"hash");
            if(IrIdentity.RelativePath(path)!=path || !sourceLengths.TryAdd(path,VhdlStructuredWire.Number(source,"utf16Length",0,1048576)) || previous is not null&&StringComparer.Ordinal.Compare(previous,path)>=0)throw Error("Sources","Distinct canonically ordered normalized source catalog required.");previous=path;
        }
        var ids=new HashSet<string>(StringComparer.Ordinal);previous=null;
        foreach(var domain in domains.EnumerateArray())
        {
            Fields(domain,"id instance key clockId rootClockId resetRequestId effectiveResetId releaseRegisters source");
            foreach(string f in new[]{"id","clockId","rootClockId","resetRequestId","effectiveResetId"})VhdlStructuredWire.Hash(domain,f);
            string id=domain.GetProperty("id").GetString()!,instance=VhdlStructuredWire.Text(domain,"instance",512),key=VhdlStructuredWire.Text(domain,"key",512);
            if(id!=IrIdentity.Element("clock-domain",instance,key) || !ids.Add(id) || previous is not null&&StringComparer.Ordinal.Compare(previous,id)>=0)throw Error("Domains","Distinct ordered instance-owned domain identities required.");previous=id;
            var registers=domain.GetProperty("releaseRegisters");if(registers.ValueKind!=JsonValueKind.Array || registers.GetArrayLength() is <2 or >3 || registers.EnumerateArray().Any(r=>r.ValueKind!=JsonValueKind.String||!VhdlWire.IsHash(r.GetString()!)) || registers.EnumerateArray().Select(r=>r.GetString()).Distinct(StringComparer.Ordinal).Count()!=registers.GetArrayLength())throw Error("ResetStages","Exact distinct two/three release stage identities required.");
            var source=domain.GetProperty("source");Fields(source,"path hash start length");VhdlStructuredWire.Hash(source,"hash");string path=VhdlStructuredWire.Text(source,"path",512);
            int start=VhdlStructuredWire.Number(source,"start"),length=VhdlStructuredWire.Number(source,"length");
            if(!sourceLengths.TryGetValue(path,out int total)||start>total||length>total-start)throw Error("DomainSource","Domain source span exceeds its declared source.");
        }
        previous=null;
        foreach(var mapping in mappings.EnumerateArray())
        {
            Fields(mapping,"processId domainId");VhdlStructuredWire.Hash(mapping,"processId");VhdlStructuredWire.Hash(mapping,"domainId");string process=mapping.GetProperty("processId").GetString()!;
            if(!ids.Contains(mapping.GetProperty("domainId").GetString()!)||previous is not null&&StringComparer.Ordinal.Compare(previous,process)>=0)throw Error("ProcessDomain","Exact unique ordered process/domain mapping required.");previous=process;
        }
    }
    private static void MappingRows(JsonElement value, HardwareModel model)
    {
        var elements=new Dictionary<string,IrElement>(StringComparer.Ordinal);
        void Add(IrElement e){if(!elements.TryAdd(e.Id,e))throw Error("NativeIdentity","Duplicate native mapping identity.",VhdlStatus.RejectedModel);}
        void Statements(IEnumerable<IrStatement> body){foreach(var s in body){Add(s);Statements(s.WhenTrue);Statements(s.WhenFalse);}}
        foreach(var e in model.Instances)Add(e);foreach(var e in model.Storage)Add(e);foreach(var e in model.Expressions)Add(e);foreach(var e in model.Connections)Add(e);
        foreach(var p in model.Processes){Add(p);foreach(var l in p.Locals)Add(l);Statements(p.Body);}
        var sources=model.Sources.ToDictionary(s=>s.Path,StringComparer.Ordinal);
        var instances=model.Instances.ToDictionary(i=>i.Instance,i=>i.Id,StringComparer.Ordinal);
        var incoming=model.Connections.ToDictionary(c=>c.To,c=>c.From,StringComparer.Ordinal);
        string Root(string id){while(incoming.TryGetValue(id,out var from))id=from;return id;}
        var files=value.GetProperty("files").EnumerateArray().ToDictionary(f=>f.GetProperty("path").GetString()!,StringComparer.Ordinal);
        foreach(var row in value.GetProperty("mappings").EnumerateArray())
        {
            Fields(row,"elementId instanceId kind key type canonicalCellId source generated");
            if(!elements.TryGetValue(row.GetProperty("elementId").GetString()!,out var element) || row.GetProperty("instanceId").GetString()!=instances[element.Instance] || row.GetProperty("kind").GetString()!=VhdlNativeRegisters.Kind(element))throw Error("NativeMapping","M30 interval names a foreign native element/instance/kind.",VhdlStatus.IntegrityMismatch);
            IrType? type=element switch{IrStorage s=>s.Type,IrExpression e=>e.Type,IrLocal l=>l.Type,_=>null};
            var expectedType=type is null?Data((object?)null):Data(new {width=type.Width,signed=type.Signed,domain=type.Domain.ToString()});
            var expectedSource=Data(new {path=element.Source.Path,hash=element.Source.Hash,sourceUtf16Length=sources[element.Source.Path].Utf16Length,start=element.Source.Start,length=element.Source.Length});
            if(!Same(expectedType,row.GetProperty("type")) || !Same(expectedSource,row.GetProperty("source")) || !Same(Data(element is IrStorage storage?Root(storage.Id):null),row.GetProperty("canonicalCellId")))throw Error("NativeMapping","M30 interval type/source/canonical cell differs from verified IR.",VhdlStatus.IntegrityMismatch);
            string key=row.GetProperty("key").GetString()!;if(key.Length is <1 or >512 || key.Any(char.IsControl))throw Error("MappingKey","Bounded mapping key required.");
            var g=row.GetProperty("generated");Fields(g,"file hash fileByteLength startByte lengthBytes line column");
            if(!files.TryGetValue(g.GetProperty("file").GetString()!,out var file)||file.GetProperty("sha256").GetString()!=g.GetProperty("hash").GetString()||file.GetProperty("byteLength").GetInt32()!=g.GetProperty("fileByteLength").GetInt32())throw Error("MappingFile","M30 interval file binding differs.",VhdlStatus.IntegrityMismatch);
            int start=g.GetProperty("startByte").GetInt32(), length=g.GetProperty("lengthBytes").GetInt32(), total=file.GetProperty("byteLength").GetInt32();
            if(start<0 || length<0 || start>total || length>total-start || g.GetProperty("line").GetInt32()<1 || g.GetProperty("column").GetInt32()<1)throw Error("MappingRange","M30 interval exceeds its exact file bound.");
        }
    }
    private static void CheckModel(JsonElement model)
    {
        Fields(model,"modelId contentHash sourceCatalogHash nativeConfigurationHash schemaVersion profile semantics nativeRules contractHash frontendVersion clockCatalogHash processDomainsHash");
        foreach(string field in new[]{"modelId","contentHash","sourceCatalogHash","nativeConfigurationHash","clockCatalogHash","processDomainsHash"})if(!VhdlWire.IsHash(model.GetProperty(field).GetString()!))throw Error("Identity","M30 SHA256 identity required.");
        if(model.GetProperty("schemaVersion").GetInt32()!=IrProfile.M30.Schema || model.GetProperty("profile").GetString()!=IrProfile.M30.Id || model.GetProperty("semantics").GetString()!=IrProfile.M30.Semantics || model.GetProperty("nativeRules").GetString()!=IrProfile.M30.NativeRules || model.GetProperty("contractHash").GetString()!=IrProfile.M30.ContractHash || model.GetProperty("frontendVersion").GetString()!="m30-frontend-v1") throw Error("NativeProfile","Exact M30 tuple required.",VhdlStatus.UnsupportedModel);
    }
    internal static VhdlDocument CreatePlan(JsonElement identity, JsonElement structure, int storageCount, int processCount)
        => Parse(CanonicalJson.Canonical(SealM30(Data(new {schema=PlanSchema,identity,structureHash=CanonicalJson.Hash(structure),structure,storageCount,processCount}))));
    internal static VhdlDocument CreateMap(VerifiedVhdlModel input, IReadOnlyList<GeneratedVhdlFile> generatedFiles, object mappings, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Parse(CanonicalJson.Canonical(SealM30(Data(new { schema=MapSchema,identity=input.Identity,configuration=input.Configuration,
            nativeCanonicalIr=CanonicalIr.Serialize(input.Model,token),originAvailability="Available",sources=Sources(input.Model),files=generatedFiles.OrderBy(f=>f.Path,StringComparer.Ordinal).Select(f=>new{path=f.Path,sha256=f.Hash,byteLength=f.ByteLength}).ToArray(),
            instances=input.Model.Instances.OrderBy(i=>i.Instance,StringComparer.Ordinal).Select(i=>new {instanceId=i.Id,path=i.Instance,declaration=i.Key}),
            mappings,clockDomains=ClockCatalog(input.Model),processDomains=ProcessDomains(input.Model) }))),token);
    }
    internal static VhdlDocument CreateManifest(VerifiedVhdlModel input, VhdlDocument request, VhdlDocument map, IReadOnlyList<GeneratedVhdlFile> generatedFiles)
    {
        var files=generatedFiles.OrderBy(f=>f.Path,StringComparer.Ordinal).Select(f=>new{path=f.Path,sha256=f.Hash,byteLength=f.ByteLength}).ToArray(); var sources=Sources(input.Model);var reference=new {kind="map",id=map.Identity,sha256=map.Identity,byteLength=Encoding.UTF8.GetByteCount(map.Json)};
        var closure=Data(new {identity=input.Identity,sources,files,map=reference});
        return Parse(CanonicalJson.Canonical(SealM30(Data(new {schema=ManifestSchema,identity=input.Identity,configuration=input.Configuration,
            originAvailability="Available",sources,files,map=reference,clockDomains=ClockCatalog(input.Model),processDomains=ProcessDomains(input.Model),artifactSetHash=CanonicalJson.Hash(closure)}))));
    }
}
