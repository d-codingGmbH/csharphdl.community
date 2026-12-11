using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Protocol;

namespace CSharpHDL.Vhdl;

public enum VhdlPortDirection { Internal, Input, Output }
public enum VhdlCellOwner { ExternalInput, Combinational, Clocked, Unwritten, Memory, Resolver }

public sealed class VhdlAdmissionException(string code, string message, VhdlStatus status, string? elementId, string? instance, IrSource? source) : Exception(message)
{
    public string Code { get; } = code;
    public VhdlStatus Status { get; } = status;
    public string? ElementId { get; } = elementId;
    public string? Instance { get; } = instance;
    public IrSource? OriginalSource { get; } = source;
}

public sealed class VhdlStoragePlan
{
    internal VhdlStoragePlan(IrStorage original, string name, string canonicalId, string canonicalName, VhdlPortDirection port, VhdlCellOwner owner, string? ownerId)
        : this(original, name, canonicalId, canonicalName, port, owner, ownerId, canonicalName) { }
    internal VhdlStoragePlan(IrStorage original, string name, string canonicalId, string canonicalName, VhdlPortDirection port, VhdlCellOwner owner, string? ownerId, string valueName)
    { Original = original; Name = name; CanonicalId = canonicalId; CanonicalName = canonicalName; ValueName = valueName; Port = port; Owner = owner; OwnerId = ownerId; }
    public IrStorage Original { get; }
    public string Name { get; }
    public string CanonicalId { get; }
    public string CanonicalName { get; }
    /// <summary>Actual initialized value cell; M17 root output pins transparently forward this cell.</summary>
    public string ValueName { get; }
    public VhdlPortDirection Port { get; }
    public VhdlCellOwner Owner { get; }
    public string? OwnerId { get; }
    public bool IsAlias => Original.Id != CanonicalId;
}

public sealed class VhdlMemoryPlan
{
    internal VhdlMemoryPlan(MemoryDefinition original, MemoryReadPort readPort, MemoryWritePort? writePort, MemoryImage image, IrType wordType, string name)
    { Original = original; ReadPort = readPort; WritePort = writePort; Image = image; WordType = wordType; Name = name; }
    public MemoryDefinition Original { get; }
    public MemoryReadPort ReadPort { get; }
    public MemoryWritePort? WritePort { get; }
    public MemoryImage Image { get; }
    public IrType WordType { get; }
    public string Name { get; }
}

public sealed record VhdlOriginRegion(string ElementId, string InstanceId, string Kind, string Symbol, string File, IrSource Source);

/// <summary>Complete immutable plan. No output bytes or published authority exist at this stage.</summary>
public sealed class VhdlExportPlan
{
    public const string M17SynthesisGeneric = "chdl_m17_synthesis";
    internal VhdlExportPlan(string entityName, string file, Dictionary<string, VhdlStoragePlan> storage, Dictionary<string, string> symbols,
        IEnumerable<IrProcess> processes, IEnumerable<string> combinationalOrder, IEnumerable<VhdlOriginRegion> regions,
        string? clockId, JsonElement shape, JsonElement identity, long work, long estimatedBytes, bool m15 = false, bool m16 = false, Dictionary<string, VhdlMemoryPlan>? memories = null, bool m17 = false, bool m30 = false, bool m31 = false, VhdlExportEnvelope? envelope = null, bool asyncReset = false, bool fixedPoint = false, bool largeM17 = false, CancellationToken token = default)
    {
        bool extended = m15 || m16 || m17 || m30 || m31;
        ExportEnvelope = m31 ? envelope ?? VhdlExportEnvelope.M31 : null;
        EntityName = entityName; File = file;
        Storage = new ReadOnlyDictionary<string, VhdlStoragePlan>(storage);
        Symbols = new ReadOnlyDictionary<string, string>(symbols);
        Processes = Array.AsReadOnly(processes.ToArray()); CombinationalOrder = Array.AsReadOnly(combinationalOrder.ToArray()); Regions = Array.AsReadOnly(regions.ToArray());
        ClockId = clockId; Structure = shape.Clone(); StructureHash = CanonicalJson.Hash(Structure, null, token); Identity = CanonicalJson.Hash(CanonicalJson.Parse(JsonSerializer.Serialize(new { structureHash = StructureHash, identity })));
        DesignUnits = Array.AsReadOnly(extended ? new[] {
            new VhdlDesignUnit("rtl/chdl_rules.vhd", "chdl_rules", "Package"), new VhdlDesignUnit("rtl/chdl_rules.vhd", "chdl_rules", "PackageBody"),
            new VhdlDesignUnit(VhdlStructuredHelpers.File.Path, "chdl_m15_rules", "Package"), new VhdlDesignUnit(VhdlStructuredHelpers.File.Path, "chdl_m15_rules", "PackageBody"),
            new VhdlDesignUnit(file, entityName, "Entity"), new VhdlDesignUnit(file, "rtl", "Architecture") } :
            new[] { new VhdlDesignUnit("rtl/chdl_rules.vhd", "chdl_rules", "Package"), new VhdlDesignUnit("rtl/chdl_rules.vhd", "chdl_rules", "PackageBody"), new VhdlDesignUnit(file, entityName, "Entity"), new VhdlDesignUnit(file, "rtl", "Architecture") });
        AnalysisFiles = Array.AsReadOnly(extended ? new[] { "rtl/chdl_rules.vhd", VhdlStructuredHelpers.File.Path, file } : new[] { "rtl/chdl_rules.vhd", file });
        Libraries = Array.AsReadOnly(new[] { "std", "ieee", "chdl_work" });
        ContextClauses = Array.AsReadOnly(extended ? new[] { "library ieee;", "use ieee.std_logic_1164.all;", "use ieee.numeric_std.all;", "use work.chdl_rules.all;", "use work.chdl_m15_rules.all;" } :
            new[] { "library ieee;", "use ieee.std_logic_1164.all;", "use ieee.numeric_std.all;", "use work.chdl_rules.all;" });
        Types = new ReadOnlyDictionary<string, VhdlTypePlan>(storage.Values.ToDictionary(s => s.Original.Id, s => new VhdlTypePlan(s.Original.Type, m31), StringComparer.Ordinal));
        Wire = m31 ? VhdlResolvedLogicWire.CreatePlan(identity, Structure, storage.Count, Processes.Count, ExportEnvelope!) : m30 ? VhdlClockedWire.CreatePlan(identity, Structure, storage.Count, Processes.Count) : largeM17 ? VhdlNativeWire.CreateLarge(new { schema = VhdlNativeWire.LargePlanSchema, identity,
                structureHash = StructureHash, structure = Structure, storageCount = storage.Count, processCount = Processes.Count }, token)
            : m17 ? VhdlNativeWire.Create(new { schema = "chdl.vhdl.plan.v4", identity, structureHash = StructureHash, structure = Structure, storageCount = storage.Count, processCount = Processes.Count }) : m16 ? VhdlMemoryWire.Create(new { schema = "chdl.vhdl.plan.v3", identity, structureHash = StructureHash, structure = Structure, storageCount = storage.Count, processCount = Processes.Count }) : extended ? VhdlStructuredWire.Create(new { schema = "chdl.vhdl.plan.v2", identity, structureHash = StructureHash, structure = Structure, storageCount = storage.Count, processCount = Processes.Count }) :
            asyncReset || fixedPoint ? VhdlWire.CreateSpecialized(new { schema = VhdlWire.SpecializedSchema("plan", fixedPoint), identity, structureHash = StructureHash, structure = Structure, storageCount = storage.Count, processCount = Processes.Count }, seal: true, fixedPoint) :
            VhdlWire.Create(new { schema = "chdl.vhdl.plan.v1", identity, structureHash = StructureHash, structure = Structure, storageCount = storage.Count, processCount = Processes.Count });
        Work = work; EstimatedOutputBytes = estimatedBytes;
        Memories = new ReadOnlyDictionary<string, VhdlMemoryPlan>(memories ?? new(StringComparer.Ordinal));
        if (m31)
        {
            AnalysisFiles = Array.AsReadOnly(new[] { VhdlHelpers.File.Path, VhdlStructuredHelpers.File.Path, VhdlResolvedLogicHelpers.File.Path, file });
            DesignUnits = Array.AsReadOnly(DesignUnits.Take(4).Concat(new[] { new VhdlDesignUnit(VhdlResolvedLogicHelpers.File.Path, "chdl_m31_rules", "Package"), new VhdlDesignUnit(VhdlResolvedLogicHelpers.File.Path, "chdl_m31_rules", "PackageBody"), new VhdlDesignUnit(file, entityName, "Entity"), new VhdlDesignUnit(file, "rtl", "Architecture") }).ToArray());
            ContextClauses = Array.AsReadOnly(ContextClauses.Concat(new[] { "use work.chdl_m31_rules.all;" }).ToArray());
        }
    }
    public IReadOnlyDictionary<string, VhdlMemoryPlan> Memories { get; }
    public string EntityName { get; }
    public string ArchitectureName => "rtl";
    public string WorkLibrary => "chdl_work";
    public IReadOnlyList<VhdlDesignUnit> DesignUnits { get; }
    public IReadOnlyList<string> AnalysisFiles { get; }
    public IReadOnlyList<string> Libraries { get; }
    public IReadOnlyList<string> ContextClauses { get; }
    public IReadOnlyDictionary<string, VhdlTypePlan> Types { get; }
    internal VhdlExportEnvelope? ExportEnvelope { get; }
    public string? ExportBudgetProfile => ExportEnvelope?.Profile;
    public VhdlDocument Wire { get; }
    public string File { get; }
    public IReadOnlyDictionary<string, VhdlStoragePlan> Storage { get; }
    public IReadOnlyDictionary<string, string> Symbols { get; }
    public IReadOnlyList<IrProcess> Processes { get; }
    public IReadOnlyList<string> CombinationalOrder { get; }
    public IReadOnlyList<VhdlOriginRegion> Regions { get; }
    public string? ClockId { get; }
    public JsonElement Structure { get; }
    public string StructureHash { get; }
    public string Identity { get; }
    public long Work { get; }
    public long EstimatedOutputBytes { get; }
}
