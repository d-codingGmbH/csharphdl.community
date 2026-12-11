using System.Text.Json;
using System.Text.RegularExpressions;
using CSharpHDL.Model;
using CSharpHDL.Protocol;

namespace CSharpHDL.Vhdl;

public static partial class VhdlNativeWire
{
    private static void Plan(JsonElement value)
    {
        Fields(value, "schema identity structureHash structure storageCount processCount recordIntegrity"); IdentityData(value.GetProperty("identity")); Hash(value, "structureHash");
        var shape = value.GetProperty("structure"); Fields(shape, "profile entity architecture library files clockId storage processes combinationalOrder memories");
        Equal(Text(shape, "profile"), Profile); Identifier(Text(shape, "entity", 256)); Equal(Text(shape, "architecture"), "rtl"); Equal(Text(shape, "library"), "chdl_work");
        if (Text(value, "structureHash") != CanonicalJson.Hash(shape)) throw Error("PlanIdentity", "Plan structure hash differs.", VhdlStatus.IntegrityMismatch);
        var files = Rows(shape, "files", 3); string[] expectedFiles = [VhdlHelpers.File.Path, VhdlStructuredHelpers.File.Path, "rtl/" + Text(shape, "entity") + ".vhd"];
        if (files.GetArrayLength() != 3 || !files.EnumerateArray().Select(f => f.GetString()).SequenceEqual(expectedFiles)) throw Error("PlanUnits", "The ordered old/new helper and root closure is required.");
        int processLimit = Limits.GetProperty("maxModelElements").GetInt32();
        var cells = Rows(shape, "storage", 8192); var processes = Rows(shape, "processes", processLimit); var order = Rows(shape, "combinationalOrder", 8192);
        if (cells.GetArrayLength() == 0 || Number(value, "storageCount", 1, 8192) != cells.GetArrayLength() ||
            Number(value, "processCount", 0, processLimit) != processes.GetArrayLength())
            throw Error("PlanCount", "Plan counts differ from its complete shape.");
        var ids = new HashSet<string>(StringComparer.Ordinal); foreach (var p in processes.EnumerateArray()) if (p.ValueKind != JsonValueKind.String || !VhdlWire.IsHash(p.GetString()!) || !ids.Add(p.GetString()!)) throw Error("PlanProcess", "Unique exact process identities required.");
        var byId = new Dictionary<string, JsonElement>(StringComparer.Ordinal); var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var cell in cells.EnumerateArray())
        {
            Fields(cell, "elementId instanceId canonicalCellId name canonicalName valueName type port owner ownerId source");
            foreach (string f in new[] { "elementId", "instanceId", "canonicalCellId" }) Hash(cell, f);
            Identifier(Text(cell, "name", 256)); Identifier(Text(cell, "canonicalName", 256)); Identifier(Text(cell, "valueName", 256));
            if (!byId.TryAdd(Text(cell, "elementId"), cell) || !names.Add(Text(cell, "name"))) throw Error("PlanBinding", "Plan storage identities and names must be unique.");
            var type = cell.GetProperty("type"); Fields(type, "width signed domain"); int width = Number(type, "width", 1, 4096); bool signed = Bool(type, "signed"); string domain = Text(type, "domain");
            if (domain is not ("Bits4" or "Logic4") || domain == "Logic4" && (width != 1 || signed)) throw Error("PlanType", "Plan storage type is outside the exact native vector domains.");
            if (Text(cell, "port") is not ("Internal" or "Input" or "Output") || Text(cell, "owner") is not ("ExternalInput" or "Combinational" or "Clocked" or "Unwritten" or "Memory")) throw Error("PlanOwner", "Unknown closed ownership or port kind.");
            var source = cell.GetProperty("source"); Fields(source, "path hash sourceUtf16Length start length"); VhdlWire.CheckPath(Text(source, "path", 512)); Hash(source, "hash"); int n = Number(source, "sourceUtf16Length", 0, NativeLimits.MaximumSourceFileBytes), start = Number(source, "start", 0, n); Number(source, "length", 0, n - start);
        }
        foreach (var cell in byId.Values)
        {
            if (!byId.TryGetValue(Text(cell, "canonicalCellId"), out var canonical)) throw Error("PlanAlias", "Value cell must bind its actual canonical storage.");
            string expectedValue = Text(canonical, "port") == "Output" ? "o_" + Text(canonical, "elementId") : Text(canonical, "canonicalName");
            if (Text(cell, "valueName") != expectedValue) throw Error("PlanAlias", "Actual initialized value-cell name differs from the canonical owner.");
            if (Text(cell, "elementId") == Text(cell, "canonicalCellId") && expectedValue != Text(cell, "name") && !names.Add(expectedValue))
                throw Error("PlanBinding", "Initialized output-cell names must be distinct from all native symbols.");
        }
        var memoryOwners = Memories(shape, byId, names, Text(value, "schema") == LargePlanSchema);
        foreach (var cell in byId.Values)
        {
            bool owner = cell.GetProperty("ownerId").ValueKind != JsonValueKind.Null;
            string kind = Text(cell, "owner");
            if ((kind is "ExternalInput" or "Unwritten") == owner || owner &&
                (cell.GetProperty("ownerId").ValueKind != JsonValueKind.String || !(kind == "Memory" ? memoryOwners.Contains(Text(cell, "ownerId")) : ids.Contains(Text(cell, "ownerId")))))
                throw Error("PlanOwner", "Plan ownership must bind its declared process or exact memory read port.");
            if (!byId.TryGetValue(Text(cell, "canonicalCellId"), out var canonical) || Text(canonical, "canonicalCellId") != Text(canonical, "elementId") || Text(cell, "canonicalName") != Text(canonical, "name") || CanonicalJson.Canonical(cell.GetProperty("type")) != CanonicalJson.Canonical(canonical.GetProperty("type"))) throw Error("PlanAlias", "Plan canonical alias/type/name closure differs.");
        }
        var ordered = new HashSet<string>(StringComparer.Ordinal); foreach (var id in order.EnumerateArray()) if (id.ValueKind != JsonValueKind.String || !byId.ContainsKey(id.GetString()!) || !ordered.Add(id.GetString()!)) throw Error("PlanOrder", "Unique actual storage order required.");
        if (shape.GetProperty("clockId").ValueKind != JsonValueKind.Null && !byId.ContainsKey(Text(shape, "clockId"))) throw Error("PlanClock", "Plan clock must bind actual storage.");
    }

    // A plan is bounded shape data, never a native-model admission surface.
    // Map validation separately rederives every fact from the complete schema4 IR.
    private static HashSet<string> Memories(JsonElement shape, IReadOnlyDictionary<string, JsonElement> storage, HashSet<string> names, bool large)
    {
        var rows = Rows(shape, "memories", MemoryLimits.MaximumNativeMemories); var owners = new HashSet<string>(StringComparer.Ordinal);
        var ids = new HashSet<string>(StringComparer.Ordinal); var images = new HashSet<string>(StringComparer.Ordinal);
        var writes = new HashSet<string>(StringComparer.Ordinal); var results = new HashSet<string>(StringComparer.Ordinal);
        long slots = 0, bits = 0;
        JsonElement Cell(JsonElement memory, string field, bool logic = false, int width = 0)
        {
            Hash(memory, field);
            if (!storage.TryGetValue(Text(memory, field), out var cell) || Text(cell, "instanceId") != Text(memory, "instanceId"))
                throw Error("PlanMemoryEndpoint", "Memory endpoints bind actual same-instance scalar fields.");
            var type = cell.GetProperty("type");
            if (Bool(type, "signed") || logic && (Number(type, "width") != 1 || Text(type, "domain") != "Logic4") ||
                width != 0 && (Number(type, "width") != width || Text(type, "domain") != "Bits4"))
                throw Error("PlanMemoryType", "Memory endpoint has a different physical unsigned word/address/control type.");
            return cell;
        }
        void Driven(JsonElement cell)
        {
            if (Text(cell, "owner") is not ("ExternalInput" or "Combinational"))
                throw Error("PlanMemoryEndpoint", "Memory input endpoints are externally or combinationally driven scalar fields.");
        }
        foreach (var row in rows.EnumerateArray())
        {
            Fields(row, "memoryId instanceId name wordType wordTypeId depth depthBindingId imageId readPortId writePortId collisionMode imagePolicy clockId resetId readEnableId readAddressId readQId writeEnableId writeAddressId writeDataId");
            foreach (string field in new[] { "memoryId", "instanceId", "wordTypeId", "depthBindingId", "imageId", "readPortId" }) Hash(row, field);
            string name = Text(row, "name", 256); Identifier(name);
            if (!names.Add(name) || !ids.Add(Text(row, "memoryId")) || !images.Add(Text(row, "imageId")) || !owners.Add(Text(row, "readPortId")))
                throw Error("PlanMemoryIdentity", "Memory arrays/images/read ports require unique exact identities and symbols.");
            var type = row.GetProperty("wordType"); Fields(type, "width signed domain");
            int width = Number(type, "width", 1, MemoryLimits.MaximumWordWidth), depth = Number(row, "depth", 1, MemoryLimits.MaximumDepth);
            if (Bool(type, "signed") || Text(type, "domain") != "Bits4") throw Error("PlanMemoryType", "M16 memory words are unsigned Bits only.");
            slots += depth; bits += (long)depth * width;
            if (slots > (large ? MemoryLimits.MaximumNativeWordSlots : MemoryLimits.MaximumWordSlots) ||
                bits > (large ? MemoryLimits.MaximumNativeMemoryBits : MemoryLimits.MaximumBits))
                throw Error("PlanMemoryBudget", "Combined memory geometry exceeds finite word/bit caps.", VhdlStatus.ResourceLimit);
            int addressWidth = 1; while ((1 << addressWidth) < depth) addressWidth++;
            string policy = Text(row, "imagePolicy"); if (policy is not ("ExplicitWords" or "ProfileDefaultX")) throw Error("PlanMemoryImage", "Unknown memory image policy.");
            var clock = Cell(row, "clockId", logic: true); Driven(clock);
            var canonical = storage[Text(clock, "canonicalCellId")];
            if (Text(canonical, "owner") != "ExternalInput" || Text(canonical, "port") != "Input" || shape.GetProperty("clockId").ValueKind != JsonValueKind.String ||
                Text(clock, "canonicalCellId") != Text(shape, "clockId")) throw Error("PlanMemoryClock", "Memory and scalar plans share one canonical root input clock.");
            Driven(Cell(row, "resetId", logic: true)); Driven(Cell(row, "readEnableId", logic: true)); Driven(Cell(row, "readAddressId", width: addressWidth));
            var q = Cell(row, "readQId", width: width);
            if (!results.Add(Text(q, "elementId")) || Text(q, "owner") != "Memory" || Text(q, "ownerId") != Text(row, "readPortId") ||
                Text(q, "canonicalCellId") != Text(q, "elementId") || Text(q, "port") != "Internal") throw Error("PlanMemoryOwner", "ReadQ is a unique dedicated canonical memory-owned register.");
            bool ram = row.GetProperty("writePortId").ValueKind != JsonValueKind.Null;
            if (ram)
            {
                Hash(row, "writePortId"); if (!writes.Add(Text(row, "writePortId"))) throw Error("PlanMemoryOwner", "RAM write ports are unique.");
                if (Text(row, "collisionMode") is not ("ReadFirst" or "WriteFirst" or "NoChange")) throw Error("PlanMemoryMode", "RAM requires one exact collision mode.");
                Driven(Cell(row, "writeEnableId", logic: true)); Driven(Cell(row, "writeAddressId", width: addressWidth)); Driven(Cell(row, "writeDataId", width: width));
            }
            else if (row.GetProperty("collisionMode").ValueKind != JsonValueKind.Null || policy != "ExplicitWords" ||
                new[] { "writeEnableId", "writeAddressId", "writeDataId" }.Any(f => row.GetProperty(f).ValueKind != JsonValueKind.Null))
                throw Error("PlanMemoryMode", "ROM has no writer or collision mode and requires an explicit image.");
        }
        foreach (var cell in storage.Values)
            if (Text(cell, "owner") == "Memory" && !results.Contains(Text(cell, "elementId"))) throw Error("PlanMemoryOwner", "Every memory-owned scalar is exactly one declared readQ.");
        return owners;
    }
    private static void Identifier(string value)
    { if (!Regex.IsMatch(value, "^[a-z][a-z0-9]*(_[a-z0-9]+)*$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)) throw Error("Identifier", "Basic deterministic lowercase VHDL identifier required."); }
}
