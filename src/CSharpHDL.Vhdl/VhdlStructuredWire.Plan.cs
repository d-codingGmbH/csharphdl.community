using System.Text.Json;
using System.Text.RegularExpressions;
using CSharpHDL.Protocol;

namespace CSharpHDL.Vhdl;

public static partial class VhdlStructuredWire
{
    private static void Plan(JsonElement value)
    {
        Fields(value, "schema identity structureHash structure storageCount processCount recordIntegrity"); IdentityData(value.GetProperty("identity")); Hash(value, "structureHash");
        var shape = value.GetProperty("structure"); Fields(shape, "profile entity architecture library files clockId storage processes combinationalOrder");
        Equal(Text(shape, "profile"), Profile); Identifier(Text(shape, "entity", 256)); Equal(Text(shape, "architecture"), "rtl"); Equal(Text(shape, "library"), "chdl_work");
        if (Text(value, "structureHash") != CanonicalJson.Hash(shape)) throw Error("PlanIdentity", "Plan structure hash differs.", VhdlStatus.IntegrityMismatch);
        var files = Rows(shape, "files", 3); string[] expectedFiles = [VhdlHelpers.File.Path, VhdlStructuredHelpers.File.Path, "rtl/" + Text(shape, "entity") + ".vhd"];
        if (files.GetArrayLength() != 3 || !files.EnumerateArray().Select(f => f.GetString()).SequenceEqual(expectedFiles)) throw Error("PlanUnits", "The ordered old/new helper and root closure is required.");
        var cells = Rows(shape, "storage", 256); var processes = Rows(shape, "processes", 128); var order = Rows(shape, "combinationalOrder", 128);
        if (cells.GetArrayLength() == 0 || Number(value, "storageCount", 1, 256) != cells.GetArrayLength() || Number(value, "processCount", 0, 128) != processes.GetArrayLength()) throw Error("PlanCount", "Plan counts differ from its complete shape.");
        var ids = new HashSet<string>(StringComparer.Ordinal); foreach (var p in processes.EnumerateArray()) if (p.ValueKind != JsonValueKind.String || !VhdlWire.IsHash(p.GetString()!) || !ids.Add(p.GetString()!)) throw Error("PlanProcess", "Unique exact process identities required.");
        var byId = new Dictionary<string, JsonElement>(StringComparer.Ordinal); var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var cell in cells.EnumerateArray())
        {
            Fields(cell, "elementId instanceId canonicalCellId name canonicalName type port owner ownerId source");
            foreach (string f in new[] { "elementId", "instanceId", "canonicalCellId" }) Hash(cell, f);
            Identifier(Text(cell, "name", 256)); Identifier(Text(cell, "canonicalName", 256));
            if (!byId.TryAdd(Text(cell, "elementId"), cell) || !names.Add(Text(cell, "name"))) throw Error("PlanBinding", "Plan storage identities and names must be unique.");
            var type = cell.GetProperty("type"); Fields(type, "width signed domain"); int width = Number(type, "width", 1, 4096); bool signed = Bool(type, "signed"); string domain = Text(type, "domain");
            if (domain is not ("Bits4" or "Logic4") || domain == "Logic4" && (width != 1 || signed)) throw Error("PlanType", "Plan storage type is outside the exact native vector domains.");
            if (Text(cell, "port") is not ("Internal" or "Input" or "Output") || Text(cell, "owner") is not ("ExternalInput" or "Combinational" or "Clocked" or "Unwritten")) throw Error("PlanOwner", "Unknown closed ownership or port kind.");
            var source = cell.GetProperty("source"); Fields(source, "path hash sourceUtf16Length start length"); VhdlWire.CheckPath(Text(source, "path", 512)); Hash(source, "hash"); int n = Number(source, "sourceUtf16Length", 0, 1048576), start = Number(source, "start", 0, n); Number(source, "length", 0, n - start);
        }
        foreach (var cell in byId.Values)
        {
            bool owner = cell.GetProperty("ownerId").ValueKind != JsonValueKind.Null;
            if ((Text(cell, "owner") is "ExternalInput" or "Unwritten") == owner || owner && (cell.GetProperty("ownerId").ValueKind != JsonValueKind.String || !ids.Contains(Text(cell, "ownerId")))) throw Error("PlanOwner", "Plan ownership must bind actual processes.");
            if (!byId.TryGetValue(Text(cell, "canonicalCellId"), out var canonical) || Text(canonical, "canonicalCellId") != Text(canonical, "elementId") || Text(cell, "canonicalName") != Text(canonical, "name") || CanonicalJson.Canonical(cell.GetProperty("type")) != CanonicalJson.Canonical(canonical.GetProperty("type"))) throw Error("PlanAlias", "Plan canonical alias/type/name closure differs.");
        }
        var ordered = new HashSet<string>(StringComparer.Ordinal); foreach (var id in order.EnumerateArray()) if (id.ValueKind != JsonValueKind.String || !byId.ContainsKey(id.GetString()!) || !ordered.Add(id.GetString()!)) throw Error("PlanOrder", "Unique actual storage order required.");
        if (shape.GetProperty("clockId").ValueKind != JsonValueKind.Null && !byId.ContainsKey(Text(shape, "clockId"))) throw Error("PlanClock", "Plan clock must bind actual storage.");
    }
    private static void Identifier(string value)
    { if (!Regex.IsMatch(value, "^[a-z][a-z0-9]*(_[a-z0-9]+)*$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)) throw Error("Identifier", "Basic deterministic lowercase VHDL identifier required."); }
}
