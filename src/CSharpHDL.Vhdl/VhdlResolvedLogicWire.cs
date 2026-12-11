using System.Text;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Protocol;

namespace CSharpHDL.Vhdl;

/// <summary>Explicit bounded M31 fixed-resolution export data. No source proof, filesystem, simulator or physical authority.</summary>
public static partial class VhdlResolvedLogicWire
{
    public const string Profile = "m31-fixed-resolution-vhdl-v1";
    public const string RequestSchema = "chdl.vhdl.m31.request.v1";
    public const string MapSchema = "chdl.vhdl.m31.map.v1";
    public const string PlanSchema = "chdl.vhdl.m31.plan.v1";
    public const string ManifestSchema = "chdl.vhdl.m31.manifest.v1";
    public static string ImplementationHash => VhdlWire.ImplementationHash;
    private static JsonElement Data(object? value) => JsonSerializer.SerializeToElement(value);
    // The complete native IR plus exact mapping catalogue has its own finite cap;
    // request and generated HDL-file limits remain independently unchanged.
    public const int MaxDocumentBytes = 2097152;
    private static JsonElement SealM31(JsonElement payload, VhdlExportEnvelope envelope)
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
        if(bytes>envelope.MaxDocumentBytes)throw Error("PayloadLimit",$"M31 complete sealed document requires {bytes} bytes; selected cap is {envelope.MaxDocumentBytes}.",VhdlStatus.ResourceLimit);
        return CanonicalJson.Parse(sealedJson,envelope.MaxDocumentBytes);
    }

    private static bool Same(JsonElement a, JsonElement b) => CanonicalJson.Canonical(a) == CanonicalJson.Canonical(b);
    private static VhdlContractException Error(string code, string message, VhdlStatus status = VhdlStatus.InvalidRequest) => new(code, message, status);
    private static void Fields(JsonElement value, string names) => VhdlStructuredWire.Fields(value, names);
    private static JsonElement Limits(VhdlExportEnvelope envelope, bool legacyHierarchy = false) => Data(VhdlWire.Limits.EnumerateObject().ToDictionary(p=>p.Name,
        p=>(object)(envelope.Large && !legacyHierarchy && p.Name == "maxInstances"
            ? Data(MultiClockMetadata.MaximumResolvedInstances) : envelope.Large && p.Name is "maxModelElements" or "maxStorage" or "maxProcesses" or
            "maxGeneratedBytes" or "maxLoweringWork" or "maxLoweringMilliseconds" or "maxStoreBytes"
            ? Data(p.Name switch
            {
                "maxModelElements" => envelope.Elements, "maxStorage" => envelope.Storage, "maxProcesses" => envelope.Processes,
                "maxGeneratedBytes" => envelope.GeneratedBytes, "maxLoweringWork" => 100000000,
                "maxLoweringMilliseconds" => 120000, _ => 134217728
            }) : p.Name is "maxMapBytes" or "maxManifestBytes" ? Data(envelope.MaxDocumentBytes) : p.Name=="maxModelBytes"?Data(envelope.MaxModelBytes):p.Name=="maxWidth"?Data(8):p.Value.Clone()),StringComparer.Ordinal));
    public static JsonElement Capability() => Capability(VhdlExportEnvelope.M31);
    internal static JsonElement Capability(VhdlExportEnvelope envelope) => Data(new {
        schema=envelope != VhdlExportEnvelope.M31 ? "chdl.vhdl.m32.capability." + envelope.Version : "chdl.vhdl.m31.capability.v1",profile=envelope.Profile,nativeProfile=IrProfile.M31.Id,language="VHDL-2008",projectionOnly=true,
        valueProjection="Logic4Scalar_NewBinary2AndStdLogic9Vectors",widthMinimum=1,widthMaximum=8,unsignedOnly=true,rootClocksMaximum=2,
        domains=new[]{new {domain="StdLogic9",status="Supported",resolver="IEEE1164FixedPermanentSlots",minimumDrivers=0,maximumDrivers=envelope.Large?ResolvedLogicModelMetadata.LargeSlotsPerNet:ResolvedLogicModelMetadata.ReferenceSlotsPerNet},new {domain="Logic4",status="Supported",resolver="Checked01XZ_IEEE1164FixedPermanentSlots",minimumDrivers=0,maximumDrivers=envelope.Large?ResolvedLogicModelMetadata.LargeSlotsPerNet:ResolvedLogicModelMetadata.ReferenceSlotsPerNet},new {domain="Binary2",status="SupportedRestricted",resolver="Checked01SinglePermanentSlot",minimumDrivers=1,maximumDrivers=1}},
        namedConversions="AllSix_ExplicitStrictOrLossy_ExplicitBinaryXmap",newOperations="NotAndOrXorExactEqualKnownMux",inheritedFourState="SelectedM30Helpers",
        guards="SimulationOnly_ActivePathOrExactEdgeFlags_PostponedAssertOnly",unsupported=new[]{"BinaryRelease","BinaryEmptyOrMultipleDrivers","BinaryOrdinaryNoninputWithoutInitial","StrengthOrPhysicalTiming","ResolvedFeedback","MemoryOrRegisterBankCatalog","SignedOrWidthOutside1To8"},
        synthesisQualified=false,physicalQualified=false,ideQualified=false });
    private static JsonElement Configuration(bool comments, VhdlExportEnvelope envelope, bool legacyHierarchy = false) => Data(new {
        profile = envelope.Profile, dialect = "IEEE1076-2008", clockStrategy = "exact-event-last-value-v1", layout = "ReadableFlattened",
        sourceComments = comments, initialization = "SourceOrUnknown", documentByteLimit = envelope.MaxDocumentBytes, limits = Limits(envelope, legacyHierarchy) , domainProfile="m31-native-2-4-9-v1", observationProfile="m31-fixed-resolution-semantic-points-v1", libraryPolicy="selected-fresh-work-v1"
    });
    public static VhdlDocument Request(HardwareModel model, bool sourceComments = true)
        => Request(model, VhdlExportEnvelope.M31, sourceComments);
    internal static VhdlDocument Request(HardwareModel model, VhdlExportEnvelope envelope, bool sourceComments, CancellationToken cancellationToken = default)
        => Parse(CanonicalJson.Canonical(Data(new { schema = envelope.RequestSchema, operation = "export", resourceId = envelope.ResourceId,
            model = ModelIdentity(model, envelope, cancellationToken), exporterImplementationHash = ImplementationHash, configuration = Configuration(sourceComments, envelope),
            parameters = new { }, artifactId = (string?)null, toolProfileHash = (string?)null, comparison = (object?)null })), envelope);
    public static JsonElement ModelIdentity(HardwareModel model, CancellationToken cancellationToken = default)
        => ModelIdentity(model, VhdlExportEnvelope.M31, cancellationToken);
    internal static JsonElement ModelIdentity(HardwareModel model, VhdlExportEnvelope envelope, CancellationToken cancellationToken = default)
    {
        Native(model, envelope, cancellationToken); string canonical = CanonicalIr.Serialize(model, cancellationToken);
        if (Encoding.UTF8.GetByteCount(canonical) > envelope.MaxModelBytes) throw Error("ModelBytes", "Canonical model exceeds the explicitly selected export envelope.", VhdlStatus.ResourceLimit);
        return Data(new { modelId = model.Id, contentHash = IrIdentity.Hash(canonical), sourceCatalogHash = CanonicalJson.Hash(Sources(model)),
            nativeConfigurationHash = model.ConfigurationHash, schemaVersion = model.Profile.Schema, profile = model.Profile.Id,
            semantics = model.Profile.Semantics, nativeRules = model.Profile.NativeRules, contractHash = model.Profile.ContractHash,
            frontendVersion = "m31-frontend-v1", clockCatalogHash = CanonicalJson.Hash(ClockCatalog(model)),
            processDomainsHash = CanonicalJson.Hash(ProcessDomains(model)), resolutionCatalogHash = CanonicalJson.Hash(ResolutionCatalog(model)), boundaryCatalogHash = CanonicalJson.Hash(BoundaryCatalog(model)) });
    }
    public static JsonElement Identity(JsonElement request) => Data(new { model = request.GetProperty("model"), exporterImplementationHash = ImplementationHash,
        configurationHash = CanonicalJson.Hash(request.GetProperty("configuration")), parametersHash = CanonicalJson.Hash(request.GetProperty("parameters")) });
    private static JsonElement Sources(HardwareModel model) => Data(model.Sources.OrderBy(s => s.Path, StringComparer.Ordinal).Select(s => new { path=s.Path, hash=s.Hash, utf16Length=s.Utf16Length }).ToArray());
    internal static JsonElement ClockCatalog(HardwareModel model)
    {
        var incoming = model.Connections.ToDictionary(c => c.To, c => c.From, StringComparer.Ordinal);
        string Root(string id) { while (incoming.TryGetValue(id, out var parent)) id = parent; return id; }
        return Data((model.ClockMetadata?.Domains ?? Array.Empty<MultiClockDomain>()).OrderBy(d => d.Id, StringComparer.Ordinal).Select(d => new {
            id=d.Id, instance=d.Instance, key=d.Key, clockId=d.ClockId, rootClockId=Root(d.ClockId), resetRequestId=d.ResetRequestId,
            effectiveResetId=d.EffectiveResetId, releaseRegisters=d.ReleaseRegisters,
            source=new { path=d.Source.Path, hash=d.Source.Hash, start=d.Source.Start, length=d.Source.Length }
        }).ToArray());
    }
    internal static JsonElement ProcessDomains(HardwareModel model) => Data((model.ClockMetadata?.ProcessDomains ?? Array.Empty<ClockedProcessDomain>()).OrderBy(p=>p.ProcessId,StringComparer.Ordinal).Select(p=>new { processId=p.ProcessId, domainId=p.DomainId }).ToArray());
    internal static JsonElement ResolutionCatalog(HardwareModel model)
    {
        var storage = model.Storage.ToDictionary(s => s.Id, StringComparer.Ordinal);
        object Cell(string id) { var s = storage[id]; return new { storageId=s.Id, instance=s.Instance, key=s.Key, kind=s.Kind.ToString(), type=new { width=s.Type.Width, signed=s.Type.Signed, domain=s.Type.Domain.ToString() }, initial=s.Initial, source=new { path=s.Source.Path, hash=s.Source.Hash, start=s.Source.Start, length=s.Source.Length } }; }
        return Data(new { version=model.ResolutionMetadata!.CatalogVersion,
            nets=model.ResolutionMetadata!.Nets.OrderBy(n=>n.StorageId,StringComparer.Ordinal).Select(n=>new { storage=Cell(n.StorageId), driverIds=n.DriverIds.Order(StringComparer.Ordinal) }),
            drivers=model.ResolutionMetadata.Drivers.OrderBy(d=>d.StorageId,StringComparer.Ordinal).Select(d=>new { storage=Cell(d.StorageId), netStorageId=d.NetStorageId, ownerProcessId=d.OwnerProcessId }) });
    }
    internal static JsonElement BoundaryCatalog(HardwareModel model)
    {
        var graph=model.Expressions.ToDictionary(e=>e.Id,StringComparer.Ordinal);
        return Data(model.ResolutionMetadata!.Boundaries.OrderBy(b=>b.ExpressionId,StringComparer.Ordinal).Select(b=>{
            var e=graph[b.ExpressionId]; var a=graph[e.Arguments[0]];
            return new { name=b.Name, expressionId=e.Id, processId=e.Process, instance=e.Instance, operation=e.Op.ToString(), mode=b.Mode.ToString(), xmap=b.Xmap,
                sourceType=new { width=a.Type.Width,signed=a.Type.Signed,domain=a.Type.Domain.ToString() }, targetType=new { width=e.Type.Width,signed=e.Type.Signed,domain=e.Type.Domain.ToString() },
                source=new { path=e.Source.Path, hash=e.Source.Hash, start=e.Source.Start, length=e.Source.Length } };
        }));
    }
    private static void Native(HardwareModel model, VhdlExportEnvelope envelope, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(model); token.ThrowIfCancellationRequested();
        if (!IrProfile.IsM31(model.Profile) || model.ResolutionMetadata is null || model.Metadata is null || model.MemoryMetadata is not null || model.RegisterMetadata is not null)
            throw Error("NativeProfile", "Exact verified M31 resolution profile required; memory/register-bank catalogs are unsupported.", VhdlStatus.UnsupportedModel);
        if (model.ResolutionMetadata.Large && !envelope.Large)
            throw Error("ResolutionCatalog", "The v2 resolution catalog requires the large export envelope.", VhdlStatus.ResourceLimit);
        var findings = IrVerifier.Verify(model, cancellationToken:token, limits:new IrVerificationLimits(4096,envelope.Elements,64));
        if (findings.Count != 0)
        {
            var finding = findings[0];
            var status = envelope.Large && finding.Code == "ResourceLimit" ? VhdlStatus.ResourceLimit : VhdlStatus.RejectedModel;
            string code = "NativeIR." + finding.Code;
            throw Error(code, "M31 IR/domain verification rejected export. " + finding.FormatDiagnostic(code, status.ToString()), status);
        }
    }
    internal static void VerifyClockRoots(HardwareModel model, string[] clocks, IReadOnlyDictionary<string,string> canonical)
    {
        var declared = (model.ClockMetadata?.Domains ?? Array.Empty<MultiClockDomain>()).Select(d=>canonical[d.ClockId]).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (!declared.SequenceEqual(clocks.Order(StringComparer.Ordinal),StringComparer.Ordinal))
            throw Error("ClockDomain", "Declared domains differ from the actual clocked-process roots.", VhdlStatus.RejectedModel);
    }
    internal static void ValidateRequest(VhdlDocument request, VhdlExportEnvelope envelope)
    {
        if (request.Schema != envelope.RequestSchema) throw Error("RequestSchema", "Explicit M31 request required.");
        _ = Parse(request.Json, envelope);
    }
    public static VhdlDocument Parse(string json, CancellationToken cancellationToken = default)
        => Parse(json, VhdlExportEnvelope.M31, cancellationToken);
    internal static VhdlDocument Parse(string json, VhdlExportEnvelope envelope, CancellationToken cancellationToken = default)
    {
        try { return ParseCore(json,envelope,cancellationToken); }
        catch(ProtocolContractException e) { throw Error(e.Code,e.Message,e.Code=="PayloadLimit"?VhdlStatus.ResourceLimit:VhdlStatus.InvalidRequest); }
        catch(InvalidIrException) { throw Error("NativeIR","Invalid complete M31 native model.",VhdlStatus.RejectedModel); }
        catch(OperationCanceledException) { throw Error("Canceled","M31 export data canceled.",VhdlStatus.Canceled); }
        catch(Exception e) when(e is KeyNotFoundException or InvalidOperationException or ArgumentException or FormatException or OverflowException or JsonException) { throw Error("Schema","Malformed closed M31 export data."); }
    }
    internal static VhdlDocument ParseLarge(ReadOnlyMemory<byte> utf8, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var envelope = VhdlExportEnvelope.LargeComposition;
            var value = CanonicalJson.Parse(utf8, envelope.MaxDocumentBytes);
            return ValidateDocument(value, envelope, token, utf8.Length);
        }
        catch (ProtocolContractException error) { throw Error(error.Code, error.Message, error.Code == "PayloadLimit" ? VhdlStatus.ResourceLimit : VhdlStatus.InvalidRequest); }
        catch (InvalidIrException) { throw Error("NativeIR", "Invalid complete M31 native model.", VhdlStatus.RejectedModel); }
        catch (OperationCanceledException) { throw Error("Canceled", "Export document validation canceled.", VhdlStatus.Canceled); }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException or FormatException or OverflowException)
        { throw Error("Schema", "Malformed closed composition export data."); }
    }

    private static VhdlDocument ParseCore(string json, VhdlExportEnvelope envelope, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Encoding.UTF8.GetByteCount(json)>envelope.MaxDocumentBytes) throw Error("PayloadLimit", $"{envelope.Profile} export document exceeds the fixed {envelope.MaxDocumentBytes}-byte cap.", VhdlStatus.ResourceLimit);
        return ValidateDocument(CanonicalJson.Parse(json,envelope.MaxDocumentBytes), envelope, cancellationToken, Encoding.UTF8.GetByteCount(json));
    }

    private static VhdlDocument ReadSealed(JsonElement value, VhdlExportEnvelope envelope, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        long bytes = CanonicalJson.CountCanonicalUtf8(value);
        if (bytes > envelope.MaxDocumentBytes)
            throw Error("PayloadLimit", $"Complete export document requires {bytes} bytes; selected cap is {envelope.MaxDocumentBytes}.", VhdlStatus.ResourceLimit);
        return ValidateDocument(value, envelope, token, bytes);
    }

    private static VhdlDocument ValidateDocument(JsonElement value, VhdlExportEnvelope envelope, CancellationToken cancellationToken, long byteCount)
    {
        string schema=value.GetProperty("schema").GetString()!;
        if(schema==envelope.PlanSchema)
        {
            Fields(value,"schema identity structureHash structure storageCount processCount recordIntegrity"); CanonicalJson.VerifyIntegrity(value);
            var identity=value.GetProperty("identity");Fields(identity,"model exporterImplementationHash configurationHash parametersHash");CheckModel(identity.GetProperty("model"));
            if(identity.GetProperty("exporterImplementationHash").GetString()!=ImplementationHash || !VhdlWire.IsHash(identity.GetProperty("configurationHash").GetString()!) || identity.GetProperty("parametersHash").GetString()!=CanonicalJson.Hash(Data(new{})) || value.GetProperty("structureHash").GetString()!=CanonicalJson.Hash(value.GetProperty("structure")))throw Error("PlanIdentity","M31 plan identity/hash differs.",VhdlStatus.IntegrityMismatch);
            int storageCount = value.GetProperty("storageCount").GetInt32(), processCount = value.GetProperty("processCount").GetInt32();
            if(storageCount < 1 || storageCount > (envelope.Large ? envelope.Storage : 8192) ||
               processCount < 0 || processCount > (envelope.Large ? envelope.Processes : 8192))throw Error("PlanBudget","M31 plan counts exceed the finite cap.",VhdlStatus.ResourceLimit);
            if (!SelectedConfiguration(identity.GetProperty("configurationHash").GetString(), envelope)) throw Error("Configuration", "Plan configuration differs from its selected immutable envelope.", VhdlStatus.ForeignContext);
            ValidatePlan(value,envelope,cancellationToken);
            return new(schema,value);
        }
        if (schema==envelope.RequestSchema)
        {
            Fields(value,"schema operation resourceId model exporterImplementationHash configuration parameters artifactId toolProfileHash comparison");
            if (value.GetProperty("operation").GetString()!="export" || value.GetProperty("resourceId").GetString()!=envelope.ResourceId || value.GetProperty("exporterImplementationHash").GetString()!=ImplementationHash)
                throw Error("RequestContext","Exact M31 operation/resource/exporter context required.",VhdlStatus.ForeignContext);
            if (byteCount>65536) throw Error("PayloadLimit","M31 request exceeds 64 KiB.",VhdlStatus.ResourceLimit);
            foreach(string field in new[]{"artifactId","toolProfileHash","comparison"}) if(value.GetProperty(field).ValueKind!=JsonValueKind.Null) throw Error("Operation","M31 export does not claim tool execution or comparison.");
            if(value.GetProperty("parameters").ValueKind!=JsonValueKind.Object || value.GetProperty("parameters").EnumerateObject().Any()) throw Error("Parameters","Concrete verified specialization required.");
            CheckModel(value.GetProperty("model"));
        }
        else if (schema==envelope.MapSchema || schema==envelope.ManifestSchema)
        {
            Fields(value,schema==envelope.MapSchema?"schema identity configuration nativeCanonicalIr originAvailability sources files instances mappings clockDomains processDomains resolutionCatalog boundaries recordIntegrity":"schema identity configuration nativeCanonicalIr originAvailability sources files map clockDomains processDomains resolutionCatalog boundaries artifactSetHash recordIntegrity");
            Fields(value.GetProperty("recordIntegrity"),"algorithm payloadHash"); CanonicalJson.VerifyIntegrity(value); CatalogFields(value,envelope.Large); var identity=value.GetProperty("identity"); Fields(identity,"model exporterImplementationHash configurationHash parametersHash"); CheckModel(identity.GetProperty("model"));
            if (identity.GetProperty("exporterImplementationHash").GetString()!=ImplementationHash || identity.GetProperty("configurationHash").GetString()!=CanonicalJson.Hash(value.GetProperty("configuration")) || identity.GetProperty("parametersHash").GetString()!=CanonicalJson.Hash(Data(new{}))) throw Error("Identity","M31 exporter/options identity differs.",VhdlStatus.ForeignContext);
            if(value.GetProperty("originAvailability").GetString()!="Available" || identity.GetProperty("model").GetProperty("sourceCatalogHash").GetString()!=CanonicalJson.Hash(value.GetProperty("sources")) || identity.GetProperty("model").GetProperty("clockCatalogHash").GetString()!=CanonicalJson.Hash(value.GetProperty("clockDomains")) || identity.GetProperty("model").GetProperty("processDomainsHash").GetString()!=CanonicalJson.Hash(value.GetProperty("processDomains")) || identity.GetProperty("model").GetProperty("resolutionCatalogHash").GetString()!=CanonicalJson.Hash(value.GetProperty("resolutionCatalog")) || identity.GetProperty("model").GetProperty("boundaryCatalogHash").GetString()!=CanonicalJson.Hash(value.GetProperty("boundaries"))) throw Error("CatalogIdentity","M31 source/domain/resolution/boundary catalog differs.",VhdlStatus.IntegrityMismatch);
            if(schema==envelope.MapSchema)
            {
                string canonical=value.GetProperty("nativeCanonicalIr").GetString()!;
                var model=CanonicalIr.Deserialize(canonical,cancellationToken); Native(model,envelope,cancellationToken);
                if(!Same(ModelIdentity(model,envelope,cancellationToken),identity.GetProperty("model")) || !Same(ClockCatalog(model),value.GetProperty("clockDomains")) || !Same(ProcessDomains(model),value.GetProperty("processDomains")) || !Same(ResolutionCatalog(model),value.GetProperty("resolutionCatalog")) || !Same(BoundaryCatalog(model),value.GetProperty("boundaries"))) throw Error("ModelIdentity","M31 map differs from its verified complete native model.",VhdlStatus.IntegrityMismatch);
                if(value.GetProperty("mappings").GetArrayLength()>envelope.Elements) throw Error("MapEntries","The map exceeds the selected interval budget.",VhdlStatus.ResourceLimit);
                var instances=Data(model.Instances.OrderBy(i=>i.Instance,StringComparer.Ordinal).Select(i=>new {instanceId=i.Id,path=i.Instance,declaration=i.Key}));
                if(!Same(instances,value.GetProperty("instances")))throw Error("InstanceCatalog","Map instance facts differ from actual complete IR.",VhdlStatus.IntegrityMismatch);
                MappingRows(value, model, envelope.Large, cancellationToken);
            }
            else
            {
                string canonical=value.GetProperty("nativeCanonicalIr").GetString()!;
                if(Encoding.UTF8.GetByteCount(canonical)>envelope.MaxModelBytes)throw Error("ModelBytes",$"{envelope.Profile} manifest native IR exceeds the fixed {envelope.MaxModelBytes}-byte cap.",VhdlStatus.ResourceLimit);
                var actual=CanonicalIr.Deserialize(canonical,cancellationToken);Native(actual,envelope,cancellationToken);
                if(!Same(ModelIdentity(actual,envelope,cancellationToken),identity.GetProperty("model"))||!Same(ResolutionCatalog(actual),value.GetProperty("resolutionCatalog"))||!Same(BoundaryCatalog(actual),value.GetProperty("boundaries")))throw Error("ModelIdentity","Manifest catalogs differ from complete native IR.",VhdlStatus.IntegrityMismatch);
                var map=value.GetProperty("map");Fields(map,"kind id sha256 byteLength");
                if(map.GetProperty("kind").GetString()!="map" || map.GetProperty("id").GetString()!=map.GetProperty("sha256").GetString() || !VhdlWire.IsHash(map.GetProperty("id").GetString()!) || (map.GetProperty("byteLength").GetInt32()<1 || map.GetProperty("byteLength").GetInt32()>envelope.MaxDocumentBytes)) throw Error("MapIdentity","M31 map reference is invalid.");
                var closure=Data(new { identity, sources=value.GetProperty("sources"), files=value.GetProperty("files"), map });
                if(value.GetProperty("artifactSetHash").GetString()!=CanonicalJson.Hash(closure)) throw Error("ArtifactIdentity","M31 closure hash differs.",VhdlStatus.IntegrityMismatch);
            }
            var files=value.GetProperty("files"); if(files.ValueKind!=JsonValueKind.Array || files.GetArrayLength() is <1 or >64) throw Error("Files","Finite complete file list required.");
            var seen=new HashSet<string>(StringComparer.Ordinal);long total=0;
            foreach(var file in files.EnumerateArray()) { Fields(file,"path sha256 byteLength");string path=file.GetProperty("path").GetString()!;VhdlWire.CheckPath(path);if(!seen.Add(path)||!VhdlWire.IsHash(file.GetProperty("sha256").GetString()!)||(file.GetProperty("byteLength").GetInt32() <1 || file.GetProperty("byteLength").GetInt32() >envelope.GeneratedBytes))throw Error("Files","Invalid or duplicate M31 file.");total+=file.GetProperty("byteLength").GetInt32(); }
            if(total>envelope.GeneratedBytes)throw Error("PayloadLimit","The generated file closure exceeds the selected byte budget.",VhdlStatus.ResourceLimit);
        }
        else throw Error("SchemaVersion","Explicit M31 export schema required.");
        var configuration=value.GetProperty("configuration"); bool comments=configuration.GetProperty("sourceComments").GetBoolean();
        if(!Same(configuration,Configuration(comments,envelope)) &&
            !(envelope.Large && Same(configuration,Configuration(comments,envelope,legacyHierarchy:true))))throw Error("Configuration","Exact finite selected M31 options required.");
        return new(schema,value);
    }
    private static bool SelectedConfiguration(string? hash, VhdlExportEnvelope envelope)
        => hash == CanonicalJson.Hash(Configuration(false,envelope)) || hash == CanonicalJson.Hash(Configuration(true,envelope)) ||
            envelope.Large && (hash == CanonicalJson.Hash(Configuration(false,envelope,legacyHierarchy:true)) ||
                               hash == CanonicalJson.Hash(Configuration(true,envelope,legacyHierarchy:true)));
    private static void CatalogFields(JsonElement value, bool admitLarge)
    {
        var sources=value.GetProperty("sources");var domains=value.GetProperty("clockDomains");var mappings=value.GetProperty("processDomains");
        int sourceCap = admitLarge ? MultiClockMetadata.MaximumResolvedSourceFiles : 64;
        int domainCap = admitLarge ? MultiClockMetadata.MaximumResolvedDomains : 64;
        int bindingCap = admitLarge ? MultiClockMetadata.MaximumResolvedProcessBindings : 8192;
        if(sources.ValueKind!=JsonValueKind.Array || sources.GetArrayLength()>sourceCap ||
            domains.ValueKind!=JsonValueKind.Array || domains.GetArrayLength()>domainCap ||
            mappings.ValueKind!=JsonValueKind.Array || mappings.GetArrayLength()>bindingCap)
            throw Error("CatalogBudget","M31 finite source/domain/process catalogs required.",VhdlStatus.ResourceLimit);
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
        IrType ReadType(JsonElement type)
        {
            Fields(type,"width signed domain");string domain=VhdlStructuredWire.Text(type,"domain",32);int width=VhdlStructuredWire.Number(type,"width",1,8);
            if(type.GetProperty("signed").GetBoolean()||domain is not ("Bits4" or "Logic4" or "Binary2" or "StdLogic9")||domain=="Logic4"&&width!=1)throw Error("ResolutionType","Selected unsigned1..8 domain required.");
            return new IrType(width,false,domain=="Bits4"?IrDomain.Bits4:domain=="Logic4"?IrDomain.Logic4:domain=="Binary2"?IrDomain.Binary2:IrDomain.StdLogic9);
        }
        void SourceSpan(JsonElement source)
        {
            Fields(source,"path hash start length");string path=VhdlStructuredWire.Text(source,"path",512);VhdlStructuredWire.Hash(source,"hash");int start=VhdlStructuredWire.Number(source,"start"),length=VhdlStructuredWire.Number(source,"length");
            var file=sources.EnumerateArray().SingleOrDefault(f=>f.GetProperty("path").GetString()==path);
            if(!sourceLengths.TryGetValue(path,out int total)||length<1||start>total||length>total-start||file.GetProperty("hash").GetString()!=source.GetProperty("hash").GetString())throw Error("CatalogSource","Actual catalog source identity/span required.");
        }
        (string Id,IrType Type) Cell(JsonElement cell,string kind)
        {
            Fields(cell,"storageId instance key kind type initial source");VhdlStructuredWire.Hash(cell,"storageId");VhdlStructuredWire.Text(cell,"instance",512);VhdlStructuredWire.Text(cell,"key",4096);
            if(cell.GetProperty("kind").GetString()!=kind)throw Error("ResolutionKind","Actual fixed net/slot storage kind required.");var type=ReadType(cell.GetProperty("type"));var initial=cell.GetProperty("initial");
            if(kind=="Resolved"?initial.ValueKind!=JsonValueKind.Null:initial.ValueKind!=JsonValueKind.String||!ResolvedLogicTypes.IsLiteral(type,initial.GetString()))throw Error("ResolutionInitial","Resolved values have no Initial; fixed slots require a typed explicit Initial.");
            SourceSpan(cell.GetProperty("source"));return(cell.GetProperty("storageId").GetString()!,type);
        }
        var resolution=value.GetProperty("resolutionCatalog");Fields(resolution,"version nets drivers");
        string version = resolution.GetProperty("version").GetString()!;
        bool large = admitLarge && version == ResolvedLogicModelMetadata.LargeVersion;
        if (!large && version != ResolvedLogicModelMetadata.Version) throw Error("ResolutionVersion","Closed resolution version required.");
        int maxNets = large ? ResolvedLogicModelMetadata.LargeNets : ResolvedLogicModelMetadata.ReferenceNets;
        int maxDrivers = large ? ResolvedLogicModelMetadata.LargeDrivers : ResolvedLogicModelMetadata.ReferenceDrivers;
        int maxSlots = large ? ResolvedLogicModelMetadata.LargeSlotsPerNet : ResolvedLogicModelMetadata.ReferenceSlotsPerNet;
        var nets=resolution.GetProperty("nets");var drivers=resolution.GetProperty("drivers");if(nets.GetArrayLength()>maxNets||drivers.GetArrayLength()>maxDrivers)throw Error("ResolutionBudget","Fixed catalog exceeds finite caps.",VhdlStatus.ResourceLimit);
        var netTypes=new Dictionary<string,IrType>(StringComparer.Ordinal);var membership=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var net in nets.EnumerateArray())
        {
            Fields(net,"storage driverIds");var c=Cell(net.GetProperty("storage"),"Resolved");if(!netTypes.TryAdd(c.Id,c.Type))throw Error("ResolutionIdentity","Duplicate net.");
            var members=net.GetProperty("driverIds");if(members.GetArrayLength()>maxSlots)throw Error("DriverCount","Fixed membership exceeds the selected slot limit.");
            foreach(var slot in members.EnumerateArray()){string id=slot.GetString()!;if(!VhdlWire.IsHash(id)||!membership.TryAdd(id,c.Id))throw Error("FixedMembership","Distinct complete permanent slot membership required.");}
        }
        var driverIds=new HashSet<string>(StringComparer.Ordinal);
        foreach(var driver in drivers.EnumerateArray())
        {
            Fields(driver,"storage netStorageId ownerProcessId");var c=Cell(driver.GetProperty("storage"),"Driver");VhdlStructuredWire.Hash(driver,"netStorageId");VhdlStructuredWire.Hash(driver,"ownerProcessId");string net=driver.GetProperty("netStorageId").GetString()!;
            if(!driverIds.Add(c.Id)||!membership.TryGetValue(c.Id,out var expected)||net!=expected||!netTypes.TryGetValue(net,out var type)||!type.Equals(c.Type))throw Error("FixedMembership","Slot owner/net/type/membership disagree.");
        }
        if(driverIds.Count!=membership.Count)throw Error("FixedMembership","Every permanent slot must be present.");
        var boundaries=value.GetProperty("boundaries");if(boundaries.GetArrayLength()>(large?ResolvedLogicModelMetadata.LargeBoundaries:ResolvedLogicModelMetadata.ReferenceBoundaries))throw Error("BoundaryBudget","Checked boundaries exceed the selected catalog limit.",VhdlStatus.ResourceLimit);
        var names=new HashSet<string>(StringComparer.Ordinal);var expressions=new HashSet<string>(StringComparer.Ordinal);
        foreach(var boundary in boundaries.EnumerateArray())
        {
            Fields(boundary,"name expressionId processId instance operation mode xmap sourceType targetType source");string name=VhdlStructuredWire.Text(boundary,"name",64),instance=VhdlStructuredWire.Text(boundary,"instance",512);
            VhdlStructuredWire.Hash(boundary,"expressionId");VhdlStructuredWire.Hash(boundary,"processId");string op=VhdlStructuredWire.Text(boundary,"operation",64),mode=VhdlStructuredWire.Text(boundary,"mode",16);
            if(!ResolvedLogicBoundary.IsValidName(name)||!names.Add(instance+"\n"+name)||!expressions.Add(boundary.GetProperty("expressionId").GetString()!)||!Enum.TryParse<IrOp>(op,out var operation)||operation.ToString()!=op||!ResolvedLogicBoundaries.IsConversion(operation)||mode is not ("Strict" or "Lossy"))throw Error("BoundaryIdentity","Distinct source-bound named conversion required.");
            string? xmap=boundary.GetProperty("xmap").ValueKind==JsonValueKind.Null?null:boundary.GetProperty("xmap").GetString();
            if(!ResolvedLogicBoundaries.IsValidPolicy(operation,mode=="Strict"?ResolvedLogicConversionMode.Strict:ResolvedLogicConversionMode.Lossy,xmap)||!ResolvedLogicBoundaries.IsTypedConversion(operation,ReadType(boundary.GetProperty("sourceType")),ReadType(boundary.GetProperty("targetType"))))throw Error("BoundaryPolicy","Exact typed direction and explicit mode/xmap required.");
            SourceSpan(boundary.GetProperty("source"));
        }
    }
    private static void MappingRows(JsonElement value, HardwareModel model, bool complete, CancellationToken token)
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
        var covered = new HashSet<string>(StringComparer.Ordinal);
        foreach(var row in value.GetProperty("mappings").EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            Fields(row,"elementId instanceId kind key type canonicalCellId source generated");
            if(!elements.TryGetValue(row.GetProperty("elementId").GetString()!,out var element) || row.GetProperty("instanceId").GetString()!=instances[element.Instance] || row.GetProperty("kind").GetString()!=VhdlNativeRegisters.Kind(element))throw Error("NativeMapping","M31 interval names a foreign native element/instance/kind.",VhdlStatus.IntegrityMismatch);
            if (complete) covered.Add(element.Id);
            IrType? type=element switch{IrStorage s=>s.Type,IrExpression e=>e.Type,IrLocal l=>l.Type,_=>null};
            var expectedType=type is null?Data((object?)null):Data(new {width=type.Width,signed=type.Signed,domain=type.Domain.ToString()});
            var expectedSource=Data(new {path=element.Source.Path,hash=element.Source.Hash,sourceUtf16Length=sources[element.Source.Path].Utf16Length,start=element.Source.Start,length=element.Source.Length});
            if(!Same(expectedType,row.GetProperty("type")) || !Same(expectedSource,row.GetProperty("source")) || !Same(Data(element is IrStorage storage?Root(storage.Id):null),row.GetProperty("canonicalCellId")))throw Error("NativeMapping","M31 interval type/source/canonical cell differs from verified IR.",VhdlStatus.IntegrityMismatch);
            string key=row.GetProperty("key").GetString()!;if(key.Length is <1 or >512 || key.Any(char.IsControl))throw Error("MappingKey","Bounded mapping key required.");
            var g=row.GetProperty("generated");Fields(g,"file hash fileByteLength startByte lengthBytes line column");
            if(!files.TryGetValue(g.GetProperty("file").GetString()!,out var file)||file.GetProperty("sha256").GetString()!=g.GetProperty("hash").GetString()||file.GetProperty("byteLength").GetInt32()!=g.GetProperty("fileByteLength").GetInt32())throw Error("MappingFile","M31 interval file binding differs.",VhdlStatus.IntegrityMismatch);
            int start=g.GetProperty("startByte").GetInt32(), length=g.GetProperty("lengthBytes").GetInt32(), total=file.GetProperty("byteLength").GetInt32();
            if(start<0 || length<0 || start>total || length>total-start || g.GetProperty("line").GetInt32()<1 || g.GetProperty("column").GetInt32()<1)throw Error("MappingRange","M31 interval exceeds its exact file bound.");
        }
        if (complete && elements.Values.Any(element => element is not IrInstance && !covered.Contains(element.Id)))
            throw Error("MapCoverage", "The complete map must cover each native declaration, expression and operation.", VhdlStatus.IntegrityMismatch);
    }
    private static void CheckModel(JsonElement model)
    {
        Fields(model,"modelId contentHash sourceCatalogHash nativeConfigurationHash schemaVersion profile semantics nativeRules contractHash frontendVersion clockCatalogHash processDomainsHash resolutionCatalogHash boundaryCatalogHash");
        foreach(string field in new[]{"modelId","contentHash","sourceCatalogHash","nativeConfigurationHash","clockCatalogHash","processDomainsHash","resolutionCatalogHash","boundaryCatalogHash"})if(!VhdlWire.IsHash(model.GetProperty(field).GetString()!))throw Error("Identity","M31 SHA256 identity required.");
        if(model.GetProperty("schemaVersion").GetInt32()!=IrProfile.M31.Schema || model.GetProperty("profile").GetString()!=IrProfile.M31.Id || model.GetProperty("semantics").GetString()!=IrProfile.M31.Semantics || model.GetProperty("nativeRules").GetString()!=IrProfile.M31.NativeRules || model.GetProperty("contractHash").GetString()!=IrProfile.M31.ContractHash || model.GetProperty("frontendVersion").GetString()!="m31-frontend-v1") throw Error("NativeProfile","Exact M31 tuple required.",VhdlStatus.UnsupportedModel);
    }
    internal static VhdlDocument CreatePlan(JsonElement identity, JsonElement structure, int storageCount, int processCount, VhdlExportEnvelope envelope)
        => ReadSealed(SealM31(Data(new {schema=envelope.PlanSchema,identity,structureHash=CanonicalJson.Hash(structure),structure,storageCount,processCount}),envelope),envelope);
    internal static VhdlDocument CreateMap(VerifiedVhdlModel input, IReadOnlyList<GeneratedVhdlFile> generatedFiles, object mappings, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); var envelope=input.ExportEnvelope ?? throw Error("ExportContext","Explicit admitted envelope required.",VhdlStatus.ForeignContext);
        return ReadSealed(SealM31(Data(new { schema=envelope.MapSchema,identity=input.Identity,configuration=input.Configuration,
            nativeCanonicalIr=CanonicalIr.Serialize(input.Model,token),originAvailability="Available",sources=Sources(input.Model),files=generatedFiles.OrderBy(f=>f.Path,StringComparer.Ordinal).Select(f=>new{path=f.Path,sha256=f.Hash,byteLength=f.ByteLength}).ToArray(),
            instances=input.Model.Instances.OrderBy(i=>i.Instance,StringComparer.Ordinal).Select(i=>new {instanceId=i.Id,path=i.Instance,declaration=i.Key}),
            mappings,clockDomains=ClockCatalog(input.Model),processDomains=ProcessDomains(input.Model),resolutionCatalog=ResolutionCatalog(input.Model),boundaries=BoundaryCatalog(input.Model) }),envelope),envelope,token);
    }
    internal static VhdlDocument CreateManifest(VerifiedVhdlModel input, VhdlDocument request, VhdlDocument map, IReadOnlyList<GeneratedVhdlFile> generatedFiles)
    {
        var envelope=input.ExportEnvelope ?? throw Error("ExportContext","Explicit admitted envelope required.",VhdlStatus.ForeignContext);
        ValidateRequest(request,envelope);
        if(map.Schema!=envelope.MapSchema)throw Error("MapIdentity","Map differs from the admitted export envelope.",VhdlStatus.ForeignContext);
        var files=generatedFiles.OrderBy(f=>f.Path,StringComparer.Ordinal).Select(f=>new{path=f.Path,sha256=f.Hash,byteLength=f.ByteLength}).ToArray(); var sources=Sources(input.Model);var reference=new {kind="map",id=map.Identity,sha256=map.Identity,byteLength=checked((int)CanonicalJson.CountCanonicalUtf8(map.Data))};
        var closure=Data(new {identity=input.Identity,sources,files,map=reference});
        return ReadSealed(SealM31(Data(new {schema=envelope.ManifestSchema,identity=input.Identity,configuration=input.Configuration,
            nativeCanonicalIr=CanonicalIr.Serialize(input.Model),originAvailability="Available",sources,files,map=reference,clockDomains=ClockCatalog(input.Model),processDomains=ProcessDomains(input.Model),resolutionCatalog=ResolutionCatalog(input.Model),boundaries=BoundaryCatalog(input.Model),artifactSetHash=CanonicalJson.Hash(closure)}),envelope),envelope);
    }
}
