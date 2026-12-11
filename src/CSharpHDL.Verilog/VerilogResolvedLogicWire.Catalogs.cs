using System.Text.Json;
using CSharpHDL.Model;

namespace CSharpHDL.Verilog;

public static partial class VerilogResolvedLogicWire
{
    internal static VerilogDocument CreatePlan(JsonElement identity, JsonElement structure, int storageCount, int processCount, VerilogExportEnvelope envelope)
        => ReadSealed(SealM31(Data(new { schema = envelope.PlanSchema, identity,
            structureHash = CSharpHDL.Protocol.CanonicalJson.Hash(structure), structure, storageCount, processCount }), envelope), envelope);
    private const string LargeLogic4Capability = "PlainEqualDefaultStrengthTri_ZeroThroughThirtyTwoFixedSlots";
    internal static JsonElement CapabilitiesFor(VerilogExportEnvelope envelope, bool largeResolution = false)
    {
        var fields = Capabilities.EnumerateObject().ToDictionary(p => p.Name, p => (object)p.Value.Clone(), StringComparer.Ordinal);
        fields["profile"] = envelope.Profile;
        if (largeResolution) fields["logic4Resolution"] = LargeLogic4Capability;
        return Data(fields);
    }
    public static JsonElement Capabilities => Data(new {
        profile = Profile, rawStdLogic9 = "UnsupportedWholeModel", widths = "Unsigned1Through8",
        logic4Resolution = "PlainEqualDefaultStrengthTri_ZeroThroughFourFixedSlots",
        binary2Resolution = "CheckedKnown01_ExactlyOneFixedSlot", binary2Release = "Unsupported",
        boundaries = new[] { "BinaryToLogic4", "Logic4ToBinary" },
        operations = new[] {
            new { domain = "Binary2", operation = "Not", status = "Supported", semantics = "ExactKnown01" },
            new { domain = "Binary2", operation = "And", status = "Supported", semantics = "ExactKnown01" },
            new { domain = "Binary2", operation = "Or", status = "Supported", semantics = "ExactKnown01" },
            new { domain = "Binary2", operation = "Xor", status = "Supported", semantics = "ExactKnown01" },
            new { domain = "Binary2", operation = "ExactEqual", status = "Supported", semantics = "ExactSymbols_Logic4KnownResult" },
            new { domain = "Binary2", operation = "KnownSelectMux", status = "Supported", semantics = "KnownLogic4Select_UnknownMuxControlRefusal" },
            new { domain = "StdLogic9", operation = "Not", status = "UnsupportedWholeModel", semantics = "NoEncodedNineStateCarrier" },
            new { domain = "StdLogic9", operation = "And", status = "UnsupportedWholeModel", semantics = "NoEncodedNineStateCarrier" },
            new { domain = "StdLogic9", operation = "Or", status = "UnsupportedWholeModel", semantics = "NoEncodedNineStateCarrier" },
            new { domain = "StdLogic9", operation = "Xor", status = "UnsupportedWholeModel", semantics = "NoEncodedNineStateCarrier" },
            new { domain = "StdLogic9", operation = "ExactEqual", status = "UnsupportedWholeModel", semantics = "NoEncodedNineStateCarrier" },
            new { domain = "StdLogic9", operation = "KnownSelectMux", status = "UnsupportedWholeModel", semantics = "NoEncodedNineStateCarrier" }
        },
        legacy4StateSemantics = new[] {
            new { operations = "Not,And,Or,Xor", semantics = "UnchangedSelectedM30_Exact01XZTables" },
            new { operations = "ExactEqual", semantics = "UnchangedCaseEquality_KnownLogic4Result" },
            new { operations = "Mux", semantics = "UnchangedFourStateSelectMerge_NoBinaryKnownSelectReinterpretation" },
            new { operations = "Is0,Is1,IsX,IsZ,OwnClockRead", semantics = "UnchangedExactPredicates_OwnQualifyingEdgeKnownOne_M30Metadata" }
        },
        guards = "SimulationOnly_InitialAndSameTimeDeferredNbaSnapshots_NoPhysicalDelay",
        observations = "DeclaredStartupPreCommitSettledPhases_NotNativeDeltaEquivalence",
        clocks = "ZeroOrOneOrTwoExactM30CatalogRoots", physicalStatus = "NotEvaluated"
    });
    private static object TypeData(IrType type) => new { width = type.Width, signed = type.Signed, domain = type.Domain.ToString() };
    private static object SourceData(IrSource source) => new { path = source.Path, hash = source.Hash, start = source.Start, length = source.Length, declaration = source.Declaration };
    internal static JsonElement Instances(HardwareModel model) => Data(model.Instances.OrderBy(i => i.Instance, StringComparer.Ordinal).Select(i => new { instanceId = i.Id, path = i.Instance, declaration = i.Key }));
    internal static JsonElement ResolutionCatalog(HardwareModel model) => Data(new {
        version = model.ResolutionMetadata!.CatalogVersion,
        nets = model.ResolutionMetadata!.Nets.OrderBy(n => n.StorageId, StringComparer.Ordinal).Select(n => new { storageId = n.StorageId, driverIds = n.DriverIds.Order(StringComparer.Ordinal) }),
        drivers = model.ResolutionMetadata.Drivers.OrderBy(d => d.StorageId, StringComparer.Ordinal).Select(d => new { storageId = d.StorageId, netStorageId = d.NetStorageId, ownerProcessId = d.OwnerProcessId }),
        storage = model.Storage.Where(s => s.Kind is IrStorageKind.Resolved or IrStorageKind.Driver).OrderBy(s => s.Id, StringComparer.Ordinal).Select(s => new { id = s.Id, instance = s.Instance, key = s.Key, kind = s.Kind.ToString(), type = TypeData(s.Type), initial = s.Initial, source = SourceData(s.Source) })
    });
    internal static JsonElement Boundaries(HardwareModel model)
    {
        var expressions = model.Expressions.ToDictionary(e => e.Id, StringComparer.Ordinal);
        return Data(new { version = model.ResolutionMetadata!.BoundaryCatalogVersion,
            records = model.ResolutionMetadata!.Boundaries.OrderBy(b => b.ExpressionId, StringComparer.Ordinal).Select(b => {
                var e = expressions[b.ExpressionId]; return new { name = b.Name, expressionId = b.ExpressionId, mode = b.Mode.ToString(), xmap = b.Xmap,
                    processId = e.Process, instance = e.Instance, source = SourceData(e.Source), sourceType = TypeData(expressions[e.Arguments[0]].Type), targetType = TypeData(e.Type) };
            }) });
    }
    private static IrType SelectedType(JsonElement value)
    {
        Fields(value,"width signed domain"); int width=value.GetProperty("width").GetInt32(); string domain=value.GetProperty("domain").GetString()!;
        if(width is <1 or >8 || value.GetProperty("signed").GetBoolean() || domain is not ("Logic4" or "Bits4" or "Binary2") || domain=="Logic4"&&width!=1)throw Error("CatalogType","Exact selected unsigned1..8 carrier required.");
        return new(width,false,Enum.Parse<IrDomain>(domain));
    }
    private static void CatalogSource(JsonElement source)
    {
        Fields(source,"path hash start length declaration");VerilogStructuredWire.Hash(source,"hash");string path=VerilogStructuredWire.Text(source,"path",512);if(IrIdentity.RelativePath(path)!=path||source.GetProperty("start").GetInt32()<0||source.GetProperty("length").GetInt32()<1)throw Error("CatalogSource","Actual bounded source span required.");VerilogStructuredWire.Text(source,"declaration",4096);
    }
    private static void Ordered(ref string? previous,string id)
    {if(previous is not null&&StringComparer.Ordinal.Compare(previous,id)>=0)throw Error("CatalogOrder","Distinct canonical catalog order required.");previous=id;}
    private static bool ResolutionFields(JsonElement value, bool admitLarge)
    {
        Fields(value,"version nets drivers storage");
        string version = value.GetProperty("version").GetString()!;
        bool large = admitLarge && version == ResolvedLogicModelMetadata.LargeVersion;
        int maxNets = large ? ResolvedLogicModelMetadata.LargeNets : ResolvedLogicModelMetadata.ReferenceNets;
        int maxDrivers = large ? ResolvedLogicModelMetadata.LargeDrivers : ResolvedLogicModelMetadata.ReferenceDrivers;
        int maxSlots = large ? ResolvedLogicModelMetadata.LargeSlotsPerNet : ResolvedLogicModelMetadata.ReferenceSlotsPerNet;
        if ((!large && version != ResolvedLogicModelMetadata.Version) || value.GetProperty("nets").GetArrayLength() > maxNets ||
            value.GetProperty("drivers").GetArrayLength() > maxDrivers || value.GetProperty("storage").GetArrayLength() > maxNets + maxDrivers)
            throw Error("ResolutionCatalog","Bounded exact fixed resolution catalog required.");
        var storage=new Dictionary<string,(JsonElement Data,IrType Type)>(StringComparer.Ordinal);string? previous=null;
        foreach(var row in value.GetProperty("storage").EnumerateArray())
        {
            Fields(row,"id instance key kind type initial source");VerilogStructuredWire.Hash(row,"id");string id=row.GetProperty("id").GetString()!;Ordered(ref previous,id);var type=SelectedType(row.GetProperty("type"));CatalogSource(row.GetProperty("source"));VerilogStructuredWire.Text(row,"instance",512);VerilogStructuredWire.Text(row,"key",4096);
            string kind=row.GetProperty("kind").GetString()!;var initial=row.GetProperty("initial");if(kind is not ("Driver" or "Resolved")||kind=="Resolved"&&initial.ValueKind!=JsonValueKind.Null||kind=="Driver"&&(initial.ValueKind!=JsonValueKind.String||!ResolvedLogicTypes.IsLiteral(type,initial.GetString())))throw Error("CatalogInitial","Fixed slot/type/initial semantics required.");
            if(!storage.TryAdd(id,(row,type)))throw Error("CatalogIdentity","Unique actual storage required.");
        }
        var nets=new Dictionary<string,HashSet<string>>(StringComparer.Ordinal);var memberships=new HashSet<string>(StringComparer.Ordinal);previous=null;
        foreach(var row in value.GetProperty("nets").EnumerateArray())
        {
            Fields(row,"storageId driverIds");VerilogStructuredWire.Hash(row,"storageId");string id=row.GetProperty("storageId").GetString()!;Ordered(ref previous,id);var ids=row.GetProperty("driverIds");if(ids.GetArrayLength()>maxSlots||!storage.TryGetValue(id,out var cell)||cell.Data.GetProperty("kind").GetString()!="Resolved"||cell.Type.Domain==IrDomain.Binary2&&ids.GetArrayLength()!=1)throw Error("DriverCount","Exact selected fixed-net membership required.");
            var local=new HashSet<string>(StringComparer.Ordinal);string? prior=null;foreach(var reference in ids.EnumerateArray()){string driver=reference.GetString()!;if(!VerilogWire.IsHash(driver)||!local.Add(driver)||!memberships.Add(driver))throw Error("DriverIdentity","Each permanent slot belongs exactly once to one net.");Ordered(ref prior,driver);}nets.Add(id,local);
        }
        var drivers=new HashSet<string>(StringComparer.Ordinal);previous=null;
        foreach(var row in value.GetProperty("drivers").EnumerateArray())
        {
            Fields(row,"storageId netStorageId ownerProcessId");foreach(string f in new[]{"storageId","netStorageId","ownerProcessId"})VerilogStructuredWire.Hash(row,f);string id=row.GetProperty("storageId").GetString()!,net=row.GetProperty("netStorageId").GetString()!;Ordered(ref previous,id);
            if(!drivers.Add(id)||!storage.TryGetValue(id,out var cell)||cell.Data.GetProperty("kind").GetString()!="Driver"||!nets.TryGetValue(net,out var members)||!members.Contains(id)||!cell.Type.Equals(storage[net].Type)||cell.Data.GetProperty("instance").GetString()!=storage[net].Data.GetProperty("instance").GetString())throw Error("DriverBinding","Fixed slot target/type/instance must agree.");
        }
        if(!drivers.SetEquals(memberships)||storage.Any(s=>s.Value.Data.GetProperty("kind").GetString()=="Resolved"?!nets.ContainsKey(s.Key):!drivers.Contains(s.Key)))throw Error("ResolutionCatalog","Every actual net/driver has one complete row.");
        return large;
    }
    private static void BoundaryFields(JsonElement value, bool large)
    {
        Fields(value,"version records");
        string version = large ? ResolvedLogicModelMetadata.LargeBoundariesVersion : ResolvedLogicModelMetadata.BoundariesVersion;
        int maxCount = large ? ResolvedLogicModelMetadata.LargeBoundaries : ResolvedLogicModelMetadata.ReferenceBoundaries;
        if (value.GetProperty("version").GetString() != version || value.GetProperty("records").GetArrayLength() > maxCount)
            throw Error("BoundaryCatalog","Complete bounded versioned policy catalog required.");
        var names=new HashSet<string>(StringComparer.Ordinal);string? previous=null;
        foreach(var row in value.GetProperty("records").EnumerateArray())
        {
            Fields(row,"name expressionId mode xmap processId instance source sourceType targetType");VerilogStructuredWire.Hash(row,"expressionId");VerilogStructuredWire.Hash(row,"processId");string id=row.GetProperty("expressionId").GetString()!;Ordered(ref previous,id);string name=row.GetProperty("name").GetString()!,instance=VerilogStructuredWire.Text(row,"instance",512);if(!ResolvedLogicBoundary.IsValidName(name)||!names.Add(instance+"/"+name))throw Error("BoundaryName","Unique actual-instance boundary name required.");CatalogSource(row.GetProperty("source"));
            var source=SelectedType(row.GetProperty("sourceType"));var target=SelectedType(row.GetProperty("targetType"));string mode=row.GetProperty("mode").GetString()!;string? xmap=row.GetProperty("xmap").ValueKind==JsonValueKind.Null?null:row.GetProperty("xmap").GetString();
            IrOp op=source.Domain==IrDomain.Binary2?IrOp.BinaryToLogic4:IrOp.Logic4ToBinary;
            if(mode is not ("Strict" or "Lossy")||!ResolvedLogicBoundaries.IsTypedConversion(op,source,target)||!ResolvedLogicBoundaries.IsValidPolicy(op,mode=="Strict"?ResolvedLogicConversionMode.Strict:ResolvedLogicConversionMode.Lossy,xmap))throw Error("BoundaryPolicy","Exact selected direction/mode/xmap required.");
        }
    }
}
