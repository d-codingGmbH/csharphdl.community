using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;

namespace CSharpHDL.Eda;

public static partial class MemorySynthesisVerification
{
    private sealed record Inspection(IReadOnlyDictionary<string, int> Counts, string PrimitiveId, int InitializationBits,
        int ControlIdentities, int CheckedFlipFlops);
    private sealed record Cell(string Name, string Type, JsonElement Data);
    private static readonly IReadOnlyDictionary<string, int> CellCaps = new ReadOnlyDictionary<string, int>(
        new SortedDictionary<string, int>(StringComparer.Ordinal)
        { ["DP16KD"] = 1, ["LUT4"] = 128, ["TRELLIS_FF"] = 64, ["CCU2C"] = 16,
            ["PFUMX"] = 128, ["L6MUX21"] = 64, ["VLO"] = 1, ["VHI"] = 1 });

    private static Inspection Inspect(JsonElement mapped, JsonElement statistics, string mode,
        IReadOnlyList<string> imageWords, VerificationBudget budget)
        => new NetGraph(mapped, statistics, mode, imageWords, budget).Verify();

    private sealed class NetGraph
    {
        private readonly JsonElement top, statistics;
        private readonly string mode;
        private readonly IReadOnlyList<string> words;
        private readonly VerificationBudget budget;
        private readonly BooleanGraph boolean;
        private readonly Dictionary<string, Cell> cells = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (Cell Cell, string Pin)> drivers = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> values = new(StringComparer.Ordinal);
        private readonly HashSet<string> visiting = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string[]> ports = new(StringComparer.Ordinal);
        private readonly SortedDictionary<string, int> counts = new(StringComparer.Ordinal);
        private Cell primitive = null!;
        private int identities;
        internal NetGraph(JsonElement mapped, JsonElement statistics, string mode, IReadOnlyList<string> words, VerificationBudget budget)
        {
            this.statistics = statistics; this.mode = mode; this.words = words; this.budget = budget; boolean = new(budget);
            Require(mapped.TryGetProperty("modules", out var modules) && modules.ValueKind == JsonValueKind.Object && modules.TryGetProperty("chdl_m16_memory", out top), "MappedTop");
            Require(!Flag(top, "blackbox") && !Flag(top, "whitebox"), "BlackboxTop");
            // A primitive definition is not a live cell. A source module cannot
            // shadow the selected installed black-box memory declaration.
            Require(modules.TryGetProperty("DP16KD", out var library) && Flag(library, "blackbox"), "PrimitiveShadow");
            foreach (string group in new[] { "memories", "processes" })
                Require(!library.TryGetProperty(group, out var rows) || rows.ValueKind == JsonValueKind.Object && !rows.EnumerateObject().Any(), "PrimitiveShadow");
            VerifyBlackboxNormalization(library);
        }
        private void VerifyBlackboxNormalization(JsonElement library)
        {
            var inputs = InputPins("DP16KD").ToHashSet(StringComparer.Ordinal);
            var outputs = OutputPins("DP16KD").ToHashSet(StringComparer.Ordinal);
            var ports = library.GetProperty("ports");
            Require(ports.ValueKind == JsonValueKind.Object && ports.EnumerateObject().Count() == inputs.Count + outputs.Count, "PrimitiveShadow");
            var outputBits = new HashSet<string>(StringComparer.Ordinal); var allBits = new HashSet<string>(StringComparer.Ordinal);
            foreach (var port in ports.EnumerateObject())
            {
                budget.Charge(); bool output = outputs.Contains(port.Name);
                Require((output || inputs.Contains(port.Name)) && Text(port.Value, "direction") == (output ? "output" : "input"), "PrimitiveShadow");
                string bit = Bits(port.Value.GetProperty("bits"), 1)[0]; Require(IsNet(bit) && allBits.Add(bit), "PrimitiveShadow");
                if (output) outputBits.Add(bit);
            }
            if (!library.TryGetProperty("cells", out var cells)) return;
            Require(cells.ValueKind == JsonValueKind.Object, "PrimitiveShadow"); int count = cells.EnumerateObject().Count();
            if (count == 0) return;
            // The pinned Yosys JSON writer normalizes each undriven black-box
            // output to a scalar $buf from Z. These library-only placeholders
            // are not reachable primitive instances or behavioral logic.
            Require(count == 36, "PrimitiveShadow"); var covered = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in cells.EnumerateObject())
            {
                budget.Charge(); var cell = new Cell(property.Name, "$buf", property.Value);
                Require(Text(cell.Data, "type") == "$buf", "PrimitiveShadow");
                var parameters = cell.Data.GetProperty("parameters");
                Require(parameters.ValueKind == JsonValueKind.Object && parameters.EnumerateObject().Count() == 1 && IntegerParameter(cell, "WIDTH", 0) == 1, "PrimitiveShadow");
                var directions = cell.Data.GetProperty("port_directions");
                Require(directions.ValueKind == JsonValueKind.Object && directions.EnumerateObject().Count() == 2 && Text(directions, "A") == "input" && Text(directions, "Y") == "output", "PrimitiveShadow");
                var connections = cell.Data.GetProperty("connections");
                Require(connections.ValueKind == JsonValueKind.Object && connections.EnumerateObject().Count() == 2 && Connection(cell, "A") == "z", "PrimitiveShadow");
                string output = Connection(cell, "Y"); Require(outputBits.Contains(output) && covered.Add(output), "PrimitiveShadow");
            }
            Require(covered.SetEquals(outputBits), "PrimitiveShadow");
        }
        private static bool Flag(JsonElement module, string name)
        {
            if (!module.TryGetProperty("attributes", out var attributes) || !attributes.TryGetProperty(name, out var flag)) return false;
            return flag.ValueKind == JsonValueKind.Number ? flag.GetInt32() != 0 : flag.ValueKind == JsonValueKind.String && flag.GetString()!.Any(c => c == '1');
        }
        internal Inspection Verify()
        {
            ReadPorts(); ReadCells(); ReconcileStatistics();
            VerifyPrimitive();
            foreach (var cell in cells.Values)
            {
                budget.Charge();
                if (cell.Type == "TRELLIS_FF") VerifyFlipFlop(cell);
                else if (cell.Type != "DP16KD") foreach (string pin in OutputPins(cell.Type)) _ = Value(Connection(cell, pin), 0);
            }
            return new(new ReadOnlyDictionary<string, int>(counts), primitive.Name, 18432, identities, counts.GetValueOrDefault("TRELLIS_FF"));
        }
        private void ReadPorts()
        {
            var rows = top.GetProperty("ports"); Require(rows.ValueKind == JsonValueKind.Object && rows.EnumerateObject().Count() == 7, "TopPorts");
            var expected = new Dictionary<string, int>(StringComparer.Ordinal)
                { ["clk"] = 1, ["reset"] = 1, ["enable"] = 1, ["write"] = 1, ["address"] = 10, ["write_data"] = 18, ["read_data"] = 18 };
            var inputBits = new HashSet<string>(StringComparer.Ordinal); int variable = 0;
            foreach (var expectedPort in expected)
            {
                budget.Charge(); Require(rows.TryGetProperty(expectedPort.Key, out var row), "TopPorts");
                Require(Text(row, "direction") == (expectedPort.Key == "read_data" ? "output" : "input"), "TopPortDirection");
                var bits = Bits(row.GetProperty("bits"), expectedPort.Value); Require(bits.All(IsNet) && bits.Distinct(StringComparer.Ordinal).Count() == bits.Length, "TopPortBits");
                ports.Add(expectedPort.Key, bits);
                if (expectedPort.Key == "read_data") continue;
                foreach (string bit in bits) { Require(inputBits.Add(bit), "AliasedRootInputs"); values.Add(bit, boolean.Variable(variable++)); }
            }
            foreach (string group in new[] { "memories", "processes" })
                Require(!top.TryGetProperty(group, out var rows2) || rows2.ValueKind == JsonValueKind.Object && !rows2.EnumerateObject().Any(), "ResidualMemoryOrProcess");
        }
        private void ReadCells()
        {
            var rows = top.GetProperty("cells"); Require(rows.ValueKind == JsonValueKind.Object, "CellShape");
            foreach (var property in rows.EnumerateObject())
            {
                budget.Charge(); Require(cells.Count < 512 && property.Name.Length is > 0 and <= 1024, "ReachableCellBudget");
                string type = Text(property.Value, "type"); Require(CellCaps.ContainsKey(type), "UnsupportedReachableCell");
                int count = counts.GetValueOrDefault(type) + 1; Require(count <= CellCaps[type], "ResourceBudget"); counts[type] = count;
                var cell = new Cell(property.Name, type, property.Value); cells.Add(property.Name, cell);
                ValidatePins(cell);
                foreach (string pin in OutputPins(type))
                {
                    if (type == "DP16KD" && pin.StartsWith("DOB", StringComparison.Ordinal))
                    {
                        if (!cell.Data.GetProperty("connections").TryGetProperty(pin, out var optional) || optional.GetArrayLength() == 0) continue;
                    }
                    string bit = Connection(cell, pin); Require(IsNet(bit) && !values.ContainsKey(bit) && drivers.TryAdd(bit, (cell, pin)), "MultipleOrInvalidDriver");
                }
                if (type == "DP16KD") primitive = cell;
            }
            Require(counts.GetValueOrDefault("DP16KD") == 1, "RequiredBlockRam");
            int variable = 64;
            foreach (string pin in Enumerable.Range(0, 18).Select(i => "DOA" + i.ToString(CultureInfo.InvariantCulture)))
                values.Add(Connection(primitive, pin), boolean.Variable(variable++));
            foreach (var cell in cells.Values.Where(c => c.Type == "TRELLIS_FF")) values.Add(Connection(cell, "Q"), boolean.Variable(variable++));
        }
        private void ValidatePins(Cell cell)
        {
            var connections = cell.Data.GetProperty("connections"); Require(connections.ValueKind == JsonValueKind.Object, "CellPorts");
            var inputs = InputPins(cell.Type); var outputs = OutputPins(cell.Type); var admitted = inputs.Concat(outputs).ToHashSet(StringComparer.Ordinal);
            foreach (var row in connections.EnumerateObject())
            {
                budget.Charge(); Require(admitted.Contains(row.Name) && row.Value.ValueKind == JsonValueKind.Array && row.Value.GetArrayLength() <= 1, "CellPorts");
                if (row.Value.GetArrayLength() == 0) Require(cell.Type == "DP16KD" && row.Name.StartsWith("DOB", StringComparison.Ordinal), "CellPorts");
                else _ = Bit(row.Value[0]);
            }
            foreach (string pin in inputs.Concat(outputs))
            {
                if (cell.Type == "TRELLIS_FF" && pin is "CE" or "M") continue;
                if (cell.Type == "DP16KD" && pin.StartsWith("DOB", StringComparison.Ordinal)) continue;
                _ = Connection(cell, pin);
            }
            if (cell.Data.TryGetProperty("port_directions", out var directions))
                foreach (var direction in directions.EnumerateObject())
                    Require(admitted.Contains(direction.Name) && direction.Value.GetString() == (outputs.Contains(direction.Name, StringComparer.Ordinal) ? "output" : "input"), "CellDirection");
            var parameters = cell.Data.GetProperty("parameters"); Require(parameters.ValueKind == JsonValueKind.Object, "CellParameters");
            foreach (var parameter in parameters.EnumerateObject())
            {
                budget.Charge(); Require(parameter.Value.ValueKind == JsonValueKind.String, "CellParameters");
                bool allowed = cell.Type switch
                {
                    "LUT4" => parameter.Name == "INIT",
                    "CCU2C" => parameter.Name is "INIT0" or "INIT1" or "INJECT1_0" or "INJECT1_1",
                    "TRELLIS_FF" => parameter.Name is "GSR" or "CEMUX" or "CLKMUX" or "LSRMUX" or "SRMODE" or "REGSET" or "LSRMODE",
                    "DP16KD" => MemoryParameter(parameter.Name), _ => false
                };
                Require(allowed, "UnknownCellParameter");
            }
        }
        private static bool MemoryParameter(string name)
        {
            if (name.StartsWith("INITVAL_", StringComparison.Ordinal)) return name.Length == 10 && int.TryParse(name.AsSpan(8), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int value) && value < 64;
            if (name.EndsWith("MUX", StringComparison.Ordinal)) return InputPins("DP16KD").Concat(OutputPins("DP16KD")).Contains(name[..^3], StringComparer.Ordinal);
            return name is "DATA_WIDTH_A" or "DATA_WIDTH_B" or "REGMODE_A" or "REGMODE_B" or "RESETMODE" or "ASYNC_RESET_RELEASE" or "CSDECODE_A" or "CSDECODE_B" or "WRITEMODE_A" or "WRITEMODE_B" or "GSR" or "WID";
        }
        private void VerifyPrimitive()
        {
            Require(IntegerParameter(primitive, "DATA_WIDTH_A", 18) == 18 && IntegerParameter(primitive, "DATA_WIDTH_B", 18) == 18, "MemoryGeometry");
            foreach (string field in new[] { "REGMODE_A", "REGMODE_B" }) Require(Parameter(primitive, field, "NOREG") == "NOREG", "MemoryPipeline");
            Require(Parameter(primitive, "RESETMODE", "SYNC") == "SYNC" && Parameter(primitive, "ASYNC_RESET_RELEASE", "SYNC") == "SYNC", "MemoryResetMode");
            Require(Parameter(primitive, "CSDECODE_A", "0b000") == "0b000" && Parameter(primitive, "CSDECODE_B", "0b000") == "0b000", "MemoryChipSelect");
            string expectedMode = mode switch { "ReadFirst" => "READBEFOREWRITE", "WriteFirst" => "WRITETHROUGH", "NoChange" => "NORMAL", _ => throw new VerificationError("MemoryPolicy") };
            Require(Parameter(primitive, "WRITEMODE_A", "NORMAL") == expectedMode, "MemoryWriteMode");
            Require(Parameter(primitive, "WRITEMODE_B", "NORMAL") is "NORMAL" or "WRITETHROUGH" or "READBEFOREWRITE", "MemoryWriteMode");
            Require(Parameter(primitive, "GSR", "ENABLED") is "AUTO" or "ENABLED" or "DISABLED", "MemoryGsrMode");
            Require(IntegerParameter(primitive, "WID", 0) == 0, "MemoryIdentifierMode");
            foreach (var parameter in primitive.Data.GetProperty("parameters").EnumerateObject().Where(p => p.Name.EndsWith("MUX", StringComparison.Ordinal)))
                Require(parameter.Value.GetString()!.TrimEnd(' ') == parameter.Name[..^3], "MemoryPinMux");
            Same(Pin("CLKA"), Root("clk"), "MemoryClock"); Same(Pin("RSTA"), Root("reset"), "MemoryReset");
            int active = boolean.And(boolean.Not(Root("reset")), Root("enable"));
            Same(boolean.And(boolean.Not(Root("reset")), Pin("CEA")), active, "MemoryEnable");
            Same(boolean.And(active, Pin("WEA")), boolean.And(active, Root("write")), "MemoryWriteEnable");
            Same(Pin("OCEA"), 1, "MemoryOutputEnable");
            for (int i = 0; i < 3; i++) Same(Pin("CSA" + i), 0, "MemoryChipSelect");
            for (int i = 0; i < 10; i++) Same(Pin("ADA" + (i + 4)), Root("address", i), "MemoryAddressOrder");
            Same(Pin("ADA2"), 0, "MemoryAddressAlignment"); Same(Pin("ADA3"), 0, "MemoryAddressAlignment");
            int writing = boolean.And(active, Root("write"));
            for (int i = 0; i < 2; i++) Same(boolean.And(writing, Pin("ADA" + i)), writing, "MemoryWriteLane");
            for (int i = 0; i < 18; i++)
            {
                Same(Pin("DIA" + i), Root("write_data", i), "MemoryDataOrder");
                Same(Value(ports["read_data"][i], 0), Pin("DOA" + i), "MemoryOutputOrderOrLatency");
            }
            Same(Pin("CEB"), 0, "UnusedMemoryPortActive");
            // B's ignored data/address/clock pins may be undef in the installed
            // mapper. CEB=0 proves no enabled B access. A live B output cone is
            // rejected by Value rather than silently treated as an alias.
            Require(words.Count == 1024, "SourceImageCount");
            for (int group = 0; group < 64; group++)
            {
                string field = "INITVAL_" + group.ToString("X2", CultureInfo.InvariantCulture);
                Require(primitive.Data.GetProperty("parameters").TryGetProperty(field, out var encoded), "MissingMemoryInitialization");
                string bits = encoded.GetString()!; Require(bits.Length == 320 && bits.All(c => c is '0' or '1'), "MemoryInitializationEncoding"); budget.Charge(320);
                for (int slot = 0; slot < 16; slot++)
                {
                    string word = words[group * 16 + slot]; Require(word.Length == 18 && word.All(c => c is '0' or '1'), "SourceImageEncoding");
                    int start = 320 - (slot + 1) * 20;
                    Require(bits[start] == '0' && bits[start + 1] == '0' && bits.AsSpan(start + 2, 18).SequenceEqual(word.AsSpan()), "MemoryInitializationMismatch");
                }
            }
        }
        private void VerifyFlipFlop(Cell cell)
        {
            Require(Parameter(cell, "CLKMUX", "CLK") == "CLK", "AdapterClockMode");
            Same(Value(Connection(cell, "CLK"), 0), Root("clk"), "AdapterClock");
            Require(Parameter(cell, "GSR", "ENABLED") is "ENABLED" or "DISABLED", "AdapterGsrMode");
            string resetMux = Parameter(cell, "LSRMUX", "LSR"), srMode = Parameter(cell, "SRMODE", "LSR_OVER_CE");
            Require(resetMux is "LSR" or "INV" && srMode is "LSR_OVER_CE" or "ASYNC", "AdapterResetMode");
            int reset = Value(Connection(cell, "LSR"), 0); if (resetMux == "INV") reset = boolean.Not(reset);
            if (srMode == "ASYNC") Same(reset, 0, "AsynchronousAdapterReset");
            string enable = Parameter(cell, "CEMUX", "1"); Require(enable is "0" or "1" or "CE" or "INV", "AdapterEnableMode");
            if (enable is "CE" or "INV") _ = Value(Connection(cell, "CE"), 0);
            string load = Parameter(cell, "LSRMODE", "LSR"), set = Parameter(cell, "REGSET", "RESET");
            Require(load is "LSR" or "PRLD" && set is "RESET" or "SET", "AdapterInitializationMode");
            if (load == "PRLD") { int initial = Value(Connection(cell, "M"), 0); Require(initial is 0 or 1, "AdapterInitialization"); }
            _ = Value(Connection(cell, "DI"), 0);
            // FF Q is an independent symbolic old-state variable. Every active
            // endpoint equality above holds for *all* adapter states, so an
            // extra register or state-dependent bypass cannot pass as identity.
        }
        private void ReconcileStatistics()
        {
            var modules = statistics.GetProperty("modules"); Require(modules.ValueKind == JsonValueKind.Object, "StatisticsShape");
            var tops = modules.EnumerateObject().Where(p => p.Name is "chdl_m16_memory" or "\\chdl_m16_memory").ToArray(); Require(tops.Length == 1, "StatisticsTop");
            void CheckRow(JsonElement row)
            {
                Require(row.GetProperty("num_cells").GetInt32() == cells.Count, "StatisticsMismatch");
                var observed = row.GetProperty("num_cells_by_type"); Require(observed.ValueKind == JsonValueKind.Object && observed.EnumerateObject().Count() == counts.Count, "StatisticsMismatch");
                foreach (var count in counts) Require(observed.TryGetProperty(count.Key, out var n) && n.GetInt32() == count.Value, "StatisticsMismatch");
                foreach (string name in new[] { "num_memories", "num_processes" }) Require(row.GetProperty(name).GetInt32() == 0, "ResidualMemoryOrProcess");
            }
            CheckRow(tops[0].Value); if (statistics.TryGetProperty("design", out var design)) CheckRow(design);
        }
        private int Root(string port, int bit = 0) => values[ports[port][bit]];
        private int Pin(string pin) => Value(Connection(primitive, pin), 0);
        private void Same(int actual, int expected, string code) { budget.Charge(); Require(actual == expected, code); identities++; }
        private int Value(string bit, int depth)
        {
            budget.Charge(); Require(depth <= 128, "ControlConeDepth");
            if (bit == "0") return 0; if (bit == "1") return 1;
            Require(IsNet(bit), "UnknownActiveBit"); if (values.TryGetValue(bit, out int cached)) return cached;
            Require(drivers.TryGetValue(bit, out var driver), "UndrivenActiveBit"); Require(visiting.Add(bit), "CombinationalCycle");
            var cell = driver.Cell; int Read(string pin) => Value(Connection(cell, pin), depth + 1);
            int result;
            switch (cell.Type)
            {
                case "LUT4": result = boolean.Lut(BinaryParameter(cell, "INIT", 16), new[] { Read("A"), Read("B"), Read("C"), Read("D") }); break;
                case "PFUMX": result = boolean.If(Read("C0"), Read("ALUT"), Read("BLUT")); break;
                case "L6MUX21": result = boolean.If(Read("SD"), Read("D1"), Read("D0")); break;
                case "VLO": result = 0; break; case "VHI": result = 1; break;
                case "CCU2C":
                    int[] a = [Read("A0"), Read("B0"), Read("C0"), Read("D0")], b = [Read("A1"), Read("B1"), Read("C1"), Read("D1")];
                    int init0 = BinaryParameter(cell, "INIT0", 16), init1 = BinaryParameter(cell, "INIT1", 16);
                    int lut0 = boolean.Lut(init0, a), lut1 = boolean.Lut(init1, b), cin = Read("CIN");
                    bool inject0 = Injection(cell, "INJECT1_0"), inject1 = Injection(cell, "INJECT1_1");
                    int low0 = boolean.Lut(init0 & 15, new[] { a[0], a[1], 0, 0 }), low1 = boolean.Lut(init1 & 15, new[] { b[0], b[1], 0, 0 });
                    int carry0 = boolean.Or(boolean.And(boolean.Not(lut0), inject0 ? 0 : low0), boolean.And(lut0, cin));
                    result = driver.Pin switch { "S0" => boolean.Xor(lut0, inject0 ? 0 : cin), "S1" => boolean.Xor(lut1, inject1 ? 0 : carry0), _ => boolean.Or(boolean.And(boolean.Not(lut1), inject1 ? 0 : low1), boolean.And(lut1, carry0)) }; break;
                case "DP16KD": throw new VerificationError("UnusedMemoryPortObserved");
                default: throw new VerificationError("UnsupportedControlCone");
            }
            visiting.Remove(bit); values.Add(bit, result); return result;
        }
        private static string Parameter(Cell cell, string name, string fallback)
            => cell.Data.GetProperty("parameters").TryGetProperty(name, out var p) ? p.GetString()!.TrimEnd(' ') : fallback;
        private static int IntegerParameter(Cell cell, string name, int fallback)
        {
            if (!cell.Data.GetProperty("parameters").TryGetProperty(name, out var p)) return fallback;
            string value = p.GetString()!; Require(value.Length is > 0 and <= 32 && value.All(c => c is '0' or '1'), "IntegerParameter");
            uint parsed = 0; foreach (char bit in value) parsed = parsed * 2 + (uint)(bit - '0'); Require(parsed <= int.MaxValue, "IntegerParameter"); return (int)parsed;
        }
        private static int BinaryParameter(Cell cell, string name, int width)
        { string value = Parameter(cell, name, new string('0', width)); Require(value.Length == width && value.All(c => c is '0' or '1'), "BinaryParameter"); return Convert.ToInt32(value, 2); }
        private static bool Injection(Cell cell, string name) { string value = Parameter(cell, name, "YES"); Require(value is "YES" or "NO", "CarryParameter"); return value == "YES"; }
        private static string Connection(Cell cell, string pin)
        { Require(cell.Data.GetProperty("connections").TryGetProperty(pin, out var row) && row.ValueKind == JsonValueKind.Array && row.GetArrayLength() == 1, "CellPorts"); return Bit(row[0]); }
        private static string[] Bits(JsonElement array, int count)
        { Require(array.ValueKind == JsonValueKind.Array && array.GetArrayLength() == count, "PortWidth"); return array.EnumerateArray().Select(Bit).ToArray(); }
        private static bool IsNet(string bit) => bit.StartsWith('n');
        private static string Bit(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.Number) { Require(value.TryGetInt32(out int id) && id >= 2, "NetBit"); return "n" + id.ToString(CultureInfo.InvariantCulture); }
            Require(value.ValueKind == JsonValueKind.String && value.GetString() is "0" or "1" or "x" or "z", "NetBit"); return value.GetString()!;
        }
        private static string Text(JsonElement value, string name) { var text = value.GetProperty(name); Require(text.ValueKind == JsonValueKind.String && text.GetString()!.Length is > 0 and <= 1024, "NetlistText"); return text.GetString()!; }
        private static string[] InputPins(string type) => type switch
        {
            "LUT4" => ["A", "B", "C", "D"], "CCU2C" => ["CIN", "A0", "B0", "C0", "D0", "A1", "B1", "C1", "D1"],
            "PFUMX" => ["ALUT", "BLUT", "C0"], "L6MUX21" => ["D0", "D1", "SD"], "TRELLIS_FF" => ["CLK", "LSR", "CE", "DI", "M"],
            "DP16KD" => new[] { "A", "B" }.SelectMany(p => Enumerable.Range(0, 18).Select(i => "DI" + p + i).Concat(Enumerable.Range(0, 14).Select(i => "AD" + p + i)).Concat(new[] { "CE" + p, "OCE" + p, "CLK" + p, "WE" + p, "RST" + p }).Concat(Enumerable.Range(0, 3).Select(i => "CS" + p + i))).ToArray(), _ => []
        };
        private static string[] OutputPins(string type) => type switch
        { "CCU2C" => ["S0", "S1", "COUT"], "TRELLIS_FF" => ["Q"], "DP16KD" => new[] { "A", "B" }.SelectMany(p => Enumerable.Range(0, 18).Select(i => "DO" + p + i)).ToArray(), _ => ["Z"] };
    }
}
