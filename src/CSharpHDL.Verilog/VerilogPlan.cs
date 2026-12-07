using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Protocol;

namespace CSharpHDL.Verilog;

public enum VerilogPortDirection { Internal, Input, Output }
public enum VerilogCellOwner { ExternalInput, Combinational, Clocked, Memory, Resolver }

public sealed class VerilogAdmissionException(string code, string message, VerilogStatus status, string? elementId, string? instance, IrSource? source) : Exception(message)
{
    public string Code { get; } = code;
    public VerilogStatus Status { get; } = status;
    public string? ElementId { get; } = elementId;
    public string? Instance { get; } = instance;
    public IrSource? OriginalSource { get; } = source;
}

public sealed class VerilogStoragePlan
{
    internal VerilogStoragePlan(IrStorage original, string name, string canonicalId, string canonicalName, VerilogPortDirection port, VerilogCellOwner owner, string? ownerId)
    { Original = original; Name = name; CanonicalId = canonicalId; CanonicalName = canonicalName; Port = port; Owner = owner; OwnerId = ownerId; }
    public IrStorage Original { get; }
    public string Name { get; }
    public string CanonicalId { get; }
    public string CanonicalName { get; }
    public VerilogPortDirection Port { get; }
    public VerilogCellOwner Owner { get; }
    public string? OwnerId { get; }
    public bool IsAlias => Original.Id != CanonicalId;
}

public sealed class VerilogMemoryPlan
{
    internal VerilogMemoryPlan(MemoryDefinition original, MemoryReadPort readPort, MemoryWritePort? writePort, MemoryImage image, IrType wordType, string name)
    { Original = original; ReadPort = readPort; WritePort = writePort; Image = image; WordType = wordType; Name = name; }
    public MemoryDefinition Original { get; }
    public MemoryReadPort ReadPort { get; }
    public MemoryWritePort? WritePort { get; }
    public MemoryImage Image { get; }
    public IrType WordType { get; }
    public string Name { get; }
}

public sealed record VerilogOriginRegion(string ElementId, string InstanceId, string Kind, string Symbol, string File, IrSource Source);

/// <summary>Complete immutable plan. No output bytes or published authority exist at this stage.</summary>
public sealed class VerilogExportPlan
{
    internal VerilogExportPlan(string moduleName, string file, Dictionary<string, VerilogStoragePlan> storage, Dictionary<string, string> symbols,
        IEnumerable<IrProcess> processes, IEnumerable<string> combinationalOrder, IEnumerable<VerilogOriginRegion> regions,
        string? clockId, JsonElement shape, JsonElement identity, long work, long estimatedBytes, Dictionary<string, VerilogMemoryPlan>? memories = null, VerilogDocument? wire = null, VerilogExportEnvelope? envelope = null)
    {
        ModuleName = moduleName; File = file;
        Storage = new ReadOnlyDictionary<string, VerilogStoragePlan>(storage);
        Symbols = new ReadOnlyDictionary<string, string>(symbols);
        Processes = Array.AsReadOnly(processes.ToArray()); CombinationalOrder = Array.AsReadOnly(combinationalOrder.ToArray()); Regions = Array.AsReadOnly(regions.ToArray());
        ClockId = clockId; Structure = shape.Clone(); StructureHash = CanonicalJson.Hash(Structure); Identity = CanonicalJson.Hash(CanonicalJson.Parse(JsonSerializer.Serialize(new { structureHash = StructureHash, identity })));
        Work = work; EstimatedOutputBytes = estimatedBytes;
        Wire = wire; Envelope = envelope;
        Memories = new ReadOnlyDictionary<string, VerilogMemoryPlan>(memories ?? new(StringComparer.Ordinal));
    }
    public IReadOnlyDictionary<string, VerilogMemoryPlan> Memories { get; }
    internal VerilogExportEnvelope? Envelope { get; }
    public string ModuleName { get; }
    public string File { get; }
    public IReadOnlyDictionary<string, VerilogStoragePlan> Storage { get; }
    public IReadOnlyDictionary<string, string> Symbols { get; }
    public IReadOnlyList<IrProcess> Processes { get; }
    public IReadOnlyList<string> CombinationalOrder { get; }
    public IReadOnlyList<VerilogOriginRegion> Regions { get; }
    public string? ClockId { get; }
    public JsonElement Structure { get; }
    public string StructureHash { get; }
    /// <summary>Optional explicit M31 plan data; never deserialization authority.</summary>
    public VerilogDocument? Wire { get; }
    public string Identity { get; }
    public long Work { get; }
    public long EstimatedOutputBytes { get; }
}

/// <summary>ASCII readable prefixes plus full native identity; never a display-name-only binding.</summary>
internal static class VerilogNames
{
    internal static string Stem(string text)
    {
        var output = new StringBuilder();
        foreach (char c in text)
        {
            string next = c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' ? c.ToString() : "_u" + ((int)c).ToString("x4", CultureInfo.InvariantCulture);
            if (output.Length + next.Length > 48) break;
            output.Append(next);
        }
        return output.Length == 0 ? "node" : output.ToString();
    }
    internal static string For(string prefix, IrElement element) => prefix + "_" + Stem(element.Instance + "_" + element.Key[(element.Key.LastIndexOf('.') + 1)..]) + "_" + element.Id;
}
