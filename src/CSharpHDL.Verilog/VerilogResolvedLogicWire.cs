using System.Text;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Protocol;

namespace CSharpHDL.Verilog;

/// <summary>Explicit bounded scalar M31 export data. No filesystem, simulation or physical qualification.</summary>
public static partial class VerilogResolvedLogicWire
{
    public const string Profile = "m31-scalar-verilog-v1";
    public const string RequestSchema = "chdl.verilog.m31.request.v1";
    public const string PlanSchema = "chdl.verilog.m31.plan.v1";
    public const string MapSchema = "chdl.verilog.m31.map.v1";
    public const string ManifestSchema = "chdl.verilog.m31.manifest.v1";
    public static string ImplementationHash => VerilogWire.ImplementationHash;
    private static JsonElement Data(object? value) => JsonSerializer.SerializeToElement(value);
    // The complete native IR plus exact mapping catalogue has its own finite cap;
    // request and generated HDL-file limits remain independently unchanged.
    public const int MaxDocumentBytes = 2097152;
    private static JsonElement SealM31(JsonElement payload, VerilogExportEnvelope envelope)
    {
        if (envelope.Large)
        {
            var fields = payload.EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);
            fields.Add("recordIntegrity", Data(new { algorithm = "sha256", payloadHash = CanonicalJson.Hash(payload) }));
            return Data(fields);
        }
        string canonical=CanonicalJson.Canonical(payload);
        string sealedJson=canonical[..^1]+",\"recordIntegrity\":{\"algorithm\":\"sha256\",\"payloadHash\":\""+CanonicalJson.Hash(payload)+"\"}}";
        int bytes=Encoding.UTF8.GetByteCount(sealedJson);
        if(bytes>envelope.DocumentBytes)throw Error("PayloadLimit",$"Complete {envelope.Family} document requires {bytes} bytes; selected cap is {envelope.DocumentBytes}.",VerilogStatus.ResourceLimit);
        return CanonicalJson.Parse(sealedJson,envelope.DocumentBytes);
    }

    private static bool Same(JsonElement a, JsonElement b) => CanonicalJson.Canonical(a) == CanonicalJson.Canonical(b);
    private static VerilogContractException Error(string code, string message, VerilogStatus status = VerilogStatus.InvalidRequest) => new(code, message, status);
    private static void Fields(JsonElement value, string names) => VerilogStructuredWire.Fields(value, names);
    private static JsonElement Limits(VerilogExportEnvelope envelope, bool legacyHierarchy = false) => Data(VerilogWire.Limits.EnumerateObject().ToDictionary(p=>p.Name,
        p=>(object)(envelope.Large && !legacyHierarchy && p.Name == "maxInstances"
            ? Data(MultiClockMetadata.MaximumResolvedInstances) : envelope.Large && p.Name is "maxModelElements" or "maxStorage" or "maxProcesses" or
            "maxGeneratedBytes" or "maxLoweringWork" or "maxLoweringMilliseconds" or "maxStoreBytes"
            ? Data(p.Name switch
            {
                "maxModelElements" => envelope.Elements, "maxStorage" => envelope.Storage, "maxProcesses" => envelope.Processes,
                "maxGeneratedBytes" => envelope.GeneratedBytes, "maxLoweringWork" => 100000000,
                "maxLoweringMilliseconds" => 120000, _ => 134217728
            }) : p.Name is "maxMapBytes" or "maxManifestBytes" ? Data(envelope.DocumentBytes) : p.Name == "maxModelBytes" ? Data(envelope.ModelBytes) : p.Name == "maxWidth" ? Data(8) : p.Value.Clone()),StringComparer.Ordinal));
    private static JsonElement Configuration(bool comments, VerilogExportEnvelope envelope, bool largeResolution = false, bool legacyHierarchy = false) => Data(new {
        profile = envelope.Profile, dialect = "IEEE1364-2001", clockStrategy = "exact-history-case-equality-v1", layout = "ReadableFlattened",
        sourceComments = comments, initialization = "SourceOrUnknown", documentByteLimit = envelope.DocumentBytes, capabilities = CapabilitiesFor(envelope, largeResolution), limits = Limits(envelope, legacyHierarchy)
    });
    public static VerilogDocument Request(HardwareModel model, bool sourceComments = true)
        => Request(model, sourceComments, VerilogExportEnvelope.M31);
    internal static VerilogDocument Request(HardwareModel model, bool sourceComments, VerilogExportEnvelope envelope, CancellationToken cancellationToken = default)
        => Parse(CanonicalJson.Canonical(Data(new { schema = envelope.RequestSchema, operation = "export", resourceId = envelope.ResourceId,
            model = ModelIdentity(model, envelope, cancellationToken), exporterImplementationHash = ImplementationHash, configuration = Configuration(sourceComments, envelope, model.ResolutionMetadata!.Large),
            parameters = new { }, artifactId = (string?)null, toolProfileHash = (string?)null, comparison = (object?)null })), envelope);
    public static JsonElement ModelIdentity(HardwareModel model, CancellationToken cancellationToken = default)
        => ModelIdentity(model, VerilogExportEnvelope.M31, cancellationToken);
    internal static JsonElement ModelIdentity(HardwareModel model, VerilogExportEnvelope envelope, CancellationToken cancellationToken = default)
    {
        Native(model, envelope, cancellationToken); string canonical = CanonicalIr.Serialize(model, cancellationToken);
        if (Encoding.UTF8.GetByteCount(canonical) > envelope.ModelBytes) throw Error("ModelBytes", $"Complete {envelope.Family} canonical model exceeds {envelope.ModelBytes} bytes.", VerilogStatus.ResourceLimit);
        return Data(new { modelId = model.Id, contentHash = IrIdentity.Hash(canonical), sourceCatalogHash = CanonicalJson.Hash(Sources(model)),
            nativeConfigurationHash = model.ConfigurationHash, schemaVersion = model.Profile.Schema, profile = model.Profile.Id,
            semantics = model.Profile.Semantics, nativeRules = model.Profile.NativeRules, contractHash = model.Profile.ContractHash,
            frontendVersion = "m31-frontend-v1", clockCatalogHash = CanonicalJson.Hash(ClockCatalog(model)),
            processDomainsHash = CanonicalJson.Hash(ProcessDomains(model)), resolutionCatalogHash = CanonicalJson.Hash(ResolutionCatalog(model)), boundariesHash = CanonicalJson.Hash(Boundaries(model)) });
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
    private static void Native(HardwareModel model, VerilogExportEnvelope envelope, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(model); token.ThrowIfCancellationRequested();
        if (!IrProfile.IsM31(model.Profile) || model.ClockMetadata is null || model.ResolutionMetadata is null || model.Metadata is null || model.MemoryMetadata is not null || model.RegisterMetadata is not null)
            throw Error("NativeProfile", "Exact verified M31 clock/resolution metadata required; memory/register-bank catalogs are unsupported.", VerilogStatus.UnsupportedModel);
        if (model.ResolutionMetadata.Large && !envelope.Large)
            throw Error("ResolutionCatalog", "The v2 resolution catalog requires the large export envelope.", VerilogStatus.ResourceLimit);
        var findings = IrVerifier.Verify(model, cancellationToken:token, limits:new IrVerificationLimits(4096,envelope.Elements,64));
        if (findings.Count != 0)
        {
            var finding = findings[0];
            var status = envelope.Large && finding.Code == "ResourceLimit" ? VerilogStatus.ResourceLimit : VerilogStatus.RejectedModel;
            string code = "NativeIR." + finding.Code;
            throw Error(code, "M31 IR/domain verification rejected export. " + finding.FormatDiagnostic(code, status.ToString()), status);
        }
    }
    internal static void VerifyClockRoots(HardwareModel model, string[] clocks, IReadOnlyDictionary<string,string> canonical)
    {
        var declared = model.ClockMetadata!.Domains.Select(d=>canonical[d.ClockId]).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (!declared.SequenceEqual(clocks.Order(StringComparer.Ordinal),StringComparer.Ordinal))
            throw Error("ClockDomain", "Declared domains differ from the actual clocked-process roots.", VerilogStatus.RejectedModel);
    }
    internal static void ValidateRequest(VerilogDocument request) => ValidateRequest(request, VerilogExportEnvelope.M31);
    internal static void ValidateRequest(VerilogDocument request, VerilogExportEnvelope envelope)
    {
        if (request.Schema != envelope.RequestSchema) throw Error("RequestSchema", "Explicit selected export-envelope request required.");
        _ = Parse(request.Json, envelope);
    }
    internal static void ValidateResolutionSelection(VerilogDocument request, HardwareModel model)
    {
        var configuration = request.Data.GetProperty("configuration");
        if (LargeResolutionSelected(configuration) != model.ResolutionMetadata!.Large)
            throw Error("Configuration", "The requested resolution inventory differs from the verified model.", VerilogStatus.ForeignContext);
    }

    private static bool LargeResolutionSelected(JsonElement configuration)
        => configuration.GetProperty("capabilities").GetProperty("logic4Resolution").GetString() == LargeLogic4Capability;
    public static VerilogDocument Parse(string json, CancellationToken cancellationToken = default)
        => Parse(json, VerilogExportEnvelope.M31, cancellationToken);
    internal static VerilogDocument Parse(string json, VerilogExportEnvelope envelope, CancellationToken cancellationToken = default)
    {
        try { return ParseCore(json, envelope, cancellationToken); }
        catch(ProtocolContractException e) { throw Error(e.Code,e.Message,e.Code=="PayloadLimit"?VerilogStatus.ResourceLimit:VerilogStatus.InvalidRequest); }
        catch(InvalidIrException) { throw Error("NativeIR","Invalid complete M31 native model.",VerilogStatus.RejectedModel); }
        catch(OperationCanceledException) { throw Error("Canceled","M31 export data canceled.",VerilogStatus.Canceled); }
        catch(Exception e) when(e is KeyNotFoundException or InvalidOperationException or ArgumentException or FormatException or OverflowException or JsonException) { throw Error("Schema","Malformed closed M31 export data."); }
    }
    internal static VerilogDocument ParseLarge(ReadOnlyMemory<byte> utf8, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var envelope = VerilogExportEnvelope.LargeComposition;
            var value = CanonicalJson.Parse(utf8, envelope.DocumentBytes);
            return ValidateDocument(value, envelope, token, utf8.Length);
        }
        catch (ProtocolContractException error) { throw Error(error.Code, error.Message, error.Code == "PayloadLimit" ? VerilogStatus.ResourceLimit : VerilogStatus.InvalidRequest); }
        catch (InvalidIrException) { throw Error("NativeIR", "Invalid complete M31 native model.", VerilogStatus.RejectedModel); }
        catch (OperationCanceledException) { throw Error("Canceled", "Export document validation canceled.", VerilogStatus.Canceled); }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException or FormatException or OverflowException)
        { throw Error("Schema", "Malformed closed composition export data."); }
    }

    private static VerilogDocument ParseCore(string json, VerilogExportEnvelope envelope, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Encoding.UTF8.GetByteCount(json)>envelope.DocumentBytes) throw Error("PayloadLimit", "Export document exceeds its selected envelope.", VerilogStatus.ResourceLimit);
        return ValidateDocument(CanonicalJson.Parse(json,envelope.DocumentBytes), envelope, cancellationToken, Encoding.UTF8.GetByteCount(json));
    }

    private static VerilogDocument ReadSealed(JsonElement value, VerilogExportEnvelope envelope, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        long bytes = CanonicalJson.CountCanonicalUtf8(value);
        if (bytes > envelope.DocumentBytes)
            throw Error("PayloadLimit", $"Complete export document requires {bytes} bytes; selected cap is {envelope.DocumentBytes}.", VerilogStatus.ResourceLimit);
        return ValidateDocument(value, envelope, token, bytes);
    }

    private static VerilogDocument ValidateDocument(JsonElement value, VerilogExportEnvelope envelope, CancellationToken cancellationToken, long byteCount)
    {
        string schema=value.GetProperty("schema").GetString()!;
        if (schema == envelope.PlanSchema)
        {
            Fields(value,"schema identity structureHash structure storageCount processCount recordIntegrity");
            Fields(value.GetProperty("recordIntegrity"),"algorithm payloadHash"); CanonicalJson.VerifyIntegrity(value);
            var identity=value.GetProperty("identity"); Fields(identity,"model exporterImplementationHash configurationHash parametersHash"); CheckModel(identity.GetProperty("model"));
            if(identity.GetProperty("exporterImplementationHash").GetString()!=ImplementationHash || identity.GetProperty("parametersHash").GetString()!=CanonicalJson.Hash(Data(new{}))) throw Error("Identity","Explicit M31 plan identity differs.",VerilogStatus.ForeignContext);
            var structure=value.GetProperty("structure"); Fields(structure,"profile module file clock symbols storage expressions processes connections combinationalOrder clockDomains processDomains resolutionCatalog boundaries");
            if(structure.GetProperty("profile").GetString()!=envelope.Profile || value.GetProperty("structureHash").GetString()!=CanonicalJson.Hash(structure) || value.GetProperty("storageCount").GetInt32()!=structure.GetProperty("storage").GetArrayLength() || value.GetProperty("processCount").GetInt32()!=structure.GetProperty("processes").GetArrayLength() || structure.GetProperty("storage").GetArrayLength()>envelope.Storage || structure.GetProperty("processes").GetArrayLength()>envelope.Processes || structure.GetProperty("symbols").GetArrayLength()>envelope.Elements) throw Error("PlanShape","Complete bounded M31 plan/hash/counts differ.");
            bool largeResolution = ResolutionFields(structure.GetProperty("resolutionCatalog"), envelope.Large);
            BoundaryFields(structure.GetProperty("boundaries"), largeResolution);
            if (!ValidConfigurationHash(identity.GetProperty("configurationHash").GetString(), envelope, largeResolution))
                throw Error("Identity", "Plan configuration differs from its fixed resolution catalog.", VerilogStatus.ForeignContext);
            return new(schema,value);
        }
        if (schema==envelope.RequestSchema)
        {
            Fields(value,"schema operation resourceId model exporterImplementationHash configuration parameters artifactId toolProfileHash comparison");
            if (value.GetProperty("operation").GetString()!="export" || value.GetProperty("resourceId").GetString()!=envelope.ResourceId || value.GetProperty("exporterImplementationHash").GetString()!=ImplementationHash)
                throw Error("RequestContext","Exact M31 operation/resource/exporter context required.",VerilogStatus.ForeignContext);
            if (byteCount>65536) throw Error("PayloadLimit","M31 request exceeds 64 KiB.",VerilogStatus.ResourceLimit);
            foreach(string field in new[]{"artifactId","toolProfileHash","comparison"}) if(value.GetProperty(field).ValueKind!=JsonValueKind.Null) throw Error("Operation","M31 export does not claim tool execution or comparison.");
            if(value.GetProperty("parameters").ValueKind!=JsonValueKind.Object || value.GetProperty("parameters").EnumerateObject().Any()) throw Error("Parameters","Concrete verified specialization required.");
            CheckModel(value.GetProperty("model"));
        }
        else if (schema==envelope.MapSchema || schema==envelope.ManifestSchema)
        {
            Fields(value,schema==envelope.MapSchema?"schema identity configuration nativeCanonicalIr originAvailability sources files instances mappings clockDomains processDomains resolutionCatalog boundaries recordIntegrity":"schema identity configuration originAvailability sources files map clockDomains processDomains resolutionCatalog boundaries artifactSetHash recordIntegrity");
            Fields(value.GetProperty("recordIntegrity"),"algorithm payloadHash"); CanonicalJson.VerifyIntegrity(value); CatalogFields(value, envelope.Large); var identity=value.GetProperty("identity"); Fields(identity,"model exporterImplementationHash configurationHash parametersHash"); CheckModel(identity.GetProperty("model"));
            if (identity.GetProperty("exporterImplementationHash").GetString()!=ImplementationHash || identity.GetProperty("configurationHash").GetString()!=CanonicalJson.Hash(value.GetProperty("configuration")) || identity.GetProperty("parametersHash").GetString()!=CanonicalJson.Hash(Data(new{}))) throw Error("Identity","M31 exporter/options identity differs.",VerilogStatus.ForeignContext);
            if(value.GetProperty("originAvailability").GetString()!="Available" || identity.GetProperty("model").GetProperty("sourceCatalogHash").GetString()!=CanonicalJson.Hash(value.GetProperty("sources")) || identity.GetProperty("model").GetProperty("clockCatalogHash").GetString()!=CanonicalJson.Hash(value.GetProperty("clockDomains")) || identity.GetProperty("model").GetProperty("processDomainsHash").GetString()!=CanonicalJson.Hash(value.GetProperty("processDomains")) || identity.GetProperty("model").GetProperty("resolutionCatalogHash").GetString()!=CanonicalJson.Hash(value.GetProperty("resolutionCatalog")) || identity.GetProperty("model").GetProperty("boundariesHash").GetString()!=CanonicalJson.Hash(value.GetProperty("boundaries"))) throw Error("CatalogIdentity","M31 source/domain catalog differs.",VerilogStatus.IntegrityMismatch);
            if(schema==envelope.MapSchema)
            {
                string canonical=value.GetProperty("nativeCanonicalIr").GetString()!;
                var model=CanonicalIr.Deserialize(canonical,cancellationToken); Native(model,envelope,cancellationToken); VerilogResolvedLogicRules.Validate(model);
                if(!Same(ModelIdentity(model,envelope,cancellationToken),identity.GetProperty("model")) || !Same(ClockCatalog(model),value.GetProperty("clockDomains")) || !Same(ProcessDomains(model),value.GetProperty("processDomains")) || !Same(ResolutionCatalog(model),value.GetProperty("resolutionCatalog")) || !Same(Boundaries(model),value.GetProperty("boundaries")) || !Same(Instances(model),value.GetProperty("instances"))) throw Error("ModelIdentity","M31 map differs from its verified complete native model.",VerilogStatus.IntegrityMismatch);
                if(value.GetProperty("mappings").GetArrayLength()>envelope.Elements) throw Error("MapEntries","The map exceeds the selected interval budget.",VerilogStatus.ResourceLimit);
                MappingRows(value, model, envelope.Large, cancellationToken);
            }
            else
            {
                var map=value.GetProperty("map");Fields(map,"kind id sha256 byteLength");
                if(map.GetProperty("kind").GetString()!="map" || map.GetProperty("id").GetString()!=map.GetProperty("sha256").GetString() || !VerilogWire.IsHash(map.GetProperty("id").GetString()!) || map.GetProperty("byteLength").GetInt32() < 1 || map.GetProperty("byteLength").GetInt32() > envelope.DocumentBytes) throw Error("MapIdentity","M31 map reference is invalid.");
                var closure=Data(new { identity, sources=value.GetProperty("sources"), files=value.GetProperty("files"), map });
                if(value.GetProperty("artifactSetHash").GetString()!=CanonicalJson.Hash(closure)) throw Error("ArtifactIdentity","M31 closure hash differs.",VerilogStatus.IntegrityMismatch);
            }
            var files=value.GetProperty("files"); if(files.ValueKind!=JsonValueKind.Array || files.GetArrayLength() is <1 or >64) throw Error("Files","Finite complete file list required.");
            var seen=new HashSet<string>(StringComparer.Ordinal);long total=0;
            foreach(var file in files.EnumerateArray()) { Fields(file,"path sha256 byteLength");string path=file.GetProperty("path").GetString()!;VerilogWire.CheckPath(path);if(!seen.Add(path)||!VerilogWire.IsHash(file.GetProperty("sha256").GetString()!)||(file.GetProperty("byteLength").GetInt32() <1 || file.GetProperty("byteLength").GetInt32() >envelope.GeneratedBytes))throw Error("Files","Invalid or duplicate M31 file.");total+=file.GetProperty("byteLength").GetInt32(); }
            if(total>envelope.GeneratedBytes)throw Error("PayloadLimit","The generated file closure exceeds the selected byte budget.",VerilogStatus.ResourceLimit);
        }
        else throw Error("SchemaVersion","Explicit M31 export schema required.");
        var configuration=value.GetProperty("configuration"); bool comments=configuration.GetProperty("sourceComments").GetBoolean();
        bool selectedLarge = LargeResolutionSelected(configuration);
        if (selectedLarge && !envelope.Large || schema != envelope.RequestSchema &&
            selectedLarge != (value.GetProperty("resolutionCatalog").GetProperty("version").GetString() == ResolvedLogicModelMetadata.LargeVersion) ||
            !Same(configuration,Configuration(comments,envelope,selectedLarge)) &&
            !(envelope.Large && Same(configuration,Configuration(comments,envelope,selectedLarge,legacyHierarchy:true))))throw Error("Configuration","Exact finite selected M31 options required.");
        return new(schema,value);
    }
    private static bool ValidConfigurationHash(string? hash, VerilogExportEnvelope envelope, bool largeResolution)
        => hash == CanonicalJson.Hash(Configuration(true, envelope, largeResolution)) || hash == CanonicalJson.Hash(Configuration(false, envelope, largeResolution)) ||
            envelope.Large && (hash == CanonicalJson.Hash(Configuration(true, envelope, largeResolution, legacyHierarchy:true)) ||
                               hash == CanonicalJson.Hash(Configuration(false, envelope, largeResolution, legacyHierarchy:true)));
    private static void CatalogFields(JsonElement value, bool admitLarge)
    {
        var sources=value.GetProperty("sources");var domains=value.GetProperty("clockDomains");var mappings=value.GetProperty("processDomains");
        int sourceCap = admitLarge ? MultiClockMetadata.MaximumResolvedSourceFiles : 64;
        int domainCap = admitLarge ? MultiClockMetadata.MaximumResolvedDomains : 64;
        int bindingCap = admitLarge ? MultiClockMetadata.MaximumResolvedProcessBindings : 8192;
        if(sources.ValueKind!=JsonValueKind.Array || sources.GetArrayLength()>sourceCap ||
            domains.ValueKind!=JsonValueKind.Array || domains.GetArrayLength()>domainCap ||
            mappings.ValueKind!=JsonValueKind.Array || mappings.GetArrayLength()>bindingCap)
            throw Error("CatalogBudget","M31 finite source/domain/process catalogs required.",VerilogStatus.ResourceLimit);
        bool large = ResolutionFields(value.GetProperty("resolutionCatalog"), admitLarge);
        BoundaryFields(value.GetProperty("boundaries"), large);
        var sourceLengths=new Dictionary<string,int>(StringComparer.Ordinal);string? previous=null;
        foreach(var source in sources.EnumerateArray())
        {
            Fields(source,"path hash utf16Length");string path=VerilogStructuredWire.Text(source,"path",512);VerilogStructuredWire.Hash(source,"hash");
            if(IrIdentity.RelativePath(path)!=path || !sourceLengths.TryAdd(path,VerilogStructuredWire.Number(source,"utf16Length",0,1048576)) || previous is not null&&StringComparer.Ordinal.Compare(previous,path)>=0)throw Error("Sources","Distinct canonically ordered normalized source catalog required.");previous=path;
        }
        var ids=new HashSet<string>(StringComparer.Ordinal);previous=null;
        foreach(var domain in domains.EnumerateArray())
        {
            Fields(domain,"id instance key clockId rootClockId resetRequestId effectiveResetId releaseRegisters source");
            foreach(string f in new[]{"id","clockId","rootClockId","resetRequestId","effectiveResetId"})VerilogStructuredWire.Hash(domain,f);
            string id=domain.GetProperty("id").GetString()!,instance=VerilogStructuredWire.Text(domain,"instance",512),key=VerilogStructuredWire.Text(domain,"key",512);
            if(id!=IrIdentity.Element("clock-domain",instance,key) || !ids.Add(id) || previous is not null&&StringComparer.Ordinal.Compare(previous,id)>=0)throw Error("Domains","Distinct ordered instance-owned domain identities required.");previous=id;
            var registers=domain.GetProperty("releaseRegisters");if(registers.ValueKind!=JsonValueKind.Array || registers.GetArrayLength() is <2 or >3 || registers.EnumerateArray().Any(r=>r.ValueKind!=JsonValueKind.String||!VerilogWire.IsHash(r.GetString()!)) || registers.EnumerateArray().Select(r=>r.GetString()).Distinct(StringComparer.Ordinal).Count()!=registers.GetArrayLength())throw Error("ResetStages","Exact distinct two/three release stage identities required.");
            var source=domain.GetProperty("source");Fields(source,"path hash start length");VerilogStructuredWire.Hash(source,"hash");string path=VerilogStructuredWire.Text(source,"path",512);
            int start=VerilogStructuredWire.Number(source,"start"),length=VerilogStructuredWire.Number(source,"length");
            if(!sourceLengths.TryGetValue(path,out int total)||start>total||length>total-start)throw Error("DomainSource","Domain source span exceeds its declared source.");
        }
        previous=null;
        foreach(var mapping in mappings.EnumerateArray())
        {
            Fields(mapping,"processId domainId");VerilogStructuredWire.Hash(mapping,"processId");VerilogStructuredWire.Hash(mapping,"domainId");string process=mapping.GetProperty("processId").GetString()!;
            if(!ids.Contains(mapping.GetProperty("domainId").GetString()!)||previous is not null&&StringComparer.Ordinal.Compare(previous,process)>=0)throw Error("ProcessDomain","Exact unique ordered process/domain mapping required.");previous=process;
        }
    }
    private static void MappingRows(JsonElement value, HardwareModel model, bool complete, CancellationToken token)
    {
        var elements=new Dictionary<string,IrElement>(StringComparer.Ordinal);
        void Add(IrElement e){if(!elements.TryAdd(e.Id,e))throw Error("NativeIdentity","Duplicate native mapping identity.",VerilogStatus.RejectedModel);}
        void Statements(IEnumerable<IrStatement> body){foreach(var s in body){Add(s);Statements(s.WhenTrue);Statements(s.WhenFalse);}}
        foreach(var e in model.Instances)Add(e);foreach(var e in model.Storage)Add(e);foreach(var e in model.Expressions)Add(e);foreach(var e in model.Connections)Add(e);
        foreach(var p in model.Processes){Add(p);foreach(var l in p.Locals)Add(l);Statements(p.Body);}
        var sources=model.Sources.ToDictionary(s=>s.Path,StringComparer.Ordinal);
        var instances=model.Instances.ToDictionary(i=>i.Instance,i=>i.Id,StringComparer.Ordinal);
        var incoming=model.Connections.ToDictionary(c=>c.To,c=>c.From,StringComparer.Ordinal);
        string Root(string id){while(incoming.TryGetValue(id,out var from))id=from;return id;}
        var files=value.GetProperty("files").EnumerateArray().ToDictionary(f=>f.GetProperty("path").GetString()!,StringComparer.Ordinal);
        var covered = new HashSet<string>(StringComparer.Ordinal);
        foreach(var row in value.GetProperty("mappings").EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            Fields(row,"elementId instanceId kind key type canonicalCellId source generated");
            if(!elements.TryGetValue(row.GetProperty("elementId").GetString()!,out var element) || row.GetProperty("instanceId").GetString()!=instances[element.Instance] || row.GetProperty("kind").GetString()!=VerilogNativeRegisters.Kind(element))throw Error("NativeMapping","M31 interval names a foreign native element/instance/kind.",VerilogStatus.IntegrityMismatch);
            if (complete) covered.Add(element.Id);
            IrType? type=element switch{IrStorage s=>s.Type,IrExpression e=>e.Type,IrLocal l=>l.Type,_=>null};
            var expectedType=type is null?Data((object?)null):Data(new {width=type.Width,signed=type.Signed,domain=type.Domain.ToString()});
            var expectedSource=Data(new {path=element.Source.Path,hash=element.Source.Hash,sourceUtf16Length=sources[element.Source.Path].Utf16Length,start=element.Source.Start,length=element.Source.Length});
            if(!Same(expectedType,row.GetProperty("type")) || !Same(expectedSource,row.GetProperty("source")) || !Same(Data(element is IrStorage storage?Root(storage.Id):null),row.GetProperty("canonicalCellId")))throw Error("NativeMapping","M31 interval type/source/canonical cell differs from verified IR.",VerilogStatus.IntegrityMismatch);
            string key=row.GetProperty("key").GetString()!;if(key.Length is <1 or >512 || key.Any(char.IsControl))throw Error("MappingKey","Bounded mapping key required.");
            var g=row.GetProperty("generated");Fields(g,"file hash fileByteLength startByte lengthBytes line column");
            if(!files.TryGetValue(g.GetProperty("file").GetString()!,out var file)||file.GetProperty("sha256").GetString()!=g.GetProperty("hash").GetString()||file.GetProperty("byteLength").GetInt32()!=g.GetProperty("fileByteLength").GetInt32())throw Error("MappingFile","M31 interval file binding differs.",VerilogStatus.IntegrityMismatch);
            int start=g.GetProperty("startByte").GetInt32(), length=g.GetProperty("lengthBytes").GetInt32(), total=file.GetProperty("byteLength").GetInt32();
            if(start<0 || length<0 || start>total || length>total-start || g.GetProperty("line").GetInt32()<1 || g.GetProperty("column").GetInt32()<1)throw Error("MappingRange","M31 interval exceeds its exact file bound.");
        }
        if (complete && elements.Values.Any(element => element is not IrInstance && !covered.Contains(element.Id)))
            throw Error("MapCoverage", "The complete map must cover each native declaration, expression and operation.", VerilogStatus.IntegrityMismatch);
    }
    private static void CheckModel(JsonElement model)
    {
        Fields(model,"modelId contentHash sourceCatalogHash nativeConfigurationHash schemaVersion profile semantics nativeRules contractHash frontendVersion clockCatalogHash processDomainsHash resolutionCatalogHash boundariesHash");
        foreach(string field in new[]{"modelId","contentHash","sourceCatalogHash","nativeConfigurationHash","clockCatalogHash","processDomainsHash","resolutionCatalogHash","boundariesHash"})if(!VerilogWire.IsHash(model.GetProperty(field).GetString()!))throw Error("Identity","M31 SHA256 identity required.");
        if(model.GetProperty("schemaVersion").GetInt32()!=IrProfile.M31.Schema || model.GetProperty("profile").GetString()!=IrProfile.M31.Id || model.GetProperty("semantics").GetString()!=IrProfile.M31.Semantics || model.GetProperty("nativeRules").GetString()!=IrProfile.M31.NativeRules || model.GetProperty("contractHash").GetString()!=IrProfile.M31.ContractHash || model.GetProperty("frontendVersion").GetString()!="m31-frontend-v1") throw Error("NativeProfile","Exact M31 tuple required.",VerilogStatus.UnsupportedModel);
    }
    internal static VerilogDocument CreateMap(VerifiedVerilogModel input, GeneratedVerilogFile file, object mappings, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var envelope=input.Envelope??throw Error("ForeignContext","Admitted export envelope required.",VerilogStatus.ForeignContext);
        return ReadSealed(SealM31(Data(new { schema=envelope.MapSchema,identity=input.Identity,configuration=input.Configuration,
            nativeCanonicalIr=CanonicalIr.Serialize(input.Model,token),originAvailability="Available",sources=Sources(input.Model),files=new[]{new {path=file.Path,sha256=file.Hash,byteLength=file.ByteLength}},
            instances=Instances(input.Model),
            mappings,clockDomains=ClockCatalog(input.Model),processDomains=ProcessDomains(input.Model),resolutionCatalog=ResolutionCatalog(input.Model),boundaries=Boundaries(input.Model) }),envelope),envelope,token);
    }
    internal static VerilogDocument CreateManifest(VerifiedVerilogModel input, VerilogDocument request, VerilogDocument map, GeneratedVerilogFile file)
    {
        var envelope=input.Envelope??throw Error("ForeignContext","Admitted export envelope required.",VerilogStatus.ForeignContext);
        var files=new[]{new {path=file.Path,sha256=file.Hash,byteLength=file.ByteLength}}; var sources=Sources(input.Model);var reference=new {kind="map",id=map.Identity,sha256=map.Identity,byteLength=checked((int)CanonicalJson.CountCanonicalUtf8(map.Data))};
        var closure=Data(new {identity=input.Identity,sources,files,map=reference});
        return ReadSealed(SealM31(Data(new {schema=envelope.ManifestSchema,identity=input.Identity,configuration=input.Configuration,
            originAvailability="Available",sources,files,map=reference,clockDomains=ClockCatalog(input.Model),processDomains=ProcessDomains(input.Model),resolutionCatalog=ResolutionCatalog(input.Model),boundaries=Boundaries(input.Model),artifactSetHash=CanonicalJson.Hash(closure)}),envelope),envelope);
    }
}
