// Additive R1 kernel derived from Ecp5PhysicalRoutedTiming.cs SHA256 a2790e9834921c4547e056affd9c64fc1c1253185c6e1b544f876c80306ae505.
// Historical source/schema/caps remain unchanged. New policy selects this family.
using System.Text;
using System.Text.Json;
using CSharpHDL.Protocol;
using static CSharpHDL.Eda.BoardFullTimingWire;

namespace CSharpHDL.Eda;

/// <summary>Pure source-bound translation. No tool, filesystem, network, board or qualification authority.</summary>
public static class BoardFullRoutedTiming
{
    public static EdaDocument Build(Ecp5TimingInput input, Ecp5TimingExpected expected,CancellationToken cancellationToken=default)
    {
        ArgumentNullException.ThrowIfNull(input); ArgumentNullException.ThrowIfNull(expected);
        try { return new Builder(input, expected,cancellationToken).Build(); }
        catch (BoardFullTimingException) { throw; }
        catch (Ecp5TimingException e) { throw new BoardFullTimingException(e.Code,e.Location,e.Message); }
        catch (Exception e) when (e is ProtocolContractException or JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException or ArgumentException)
        { throw Error("NativeShape", "/input", "Malformed, excessive or unsupported native/context data."); }
    }

    public static void ValidateForInputs(EdaDocument model, Ecp5TimingInput input, Ecp5TimingExpected independentlyRetained,CancellationToken cancellationToken=default)
    {
        var envelope = ForInput(input.Version);
        var parsed = envelope.Large ? ParseCore(model.Data, envelope, cancellationToken) : Parse(model.Data.GetRawText());
        if (parsed.Identity != Build(input, independentlyRetained,cancellationToken).Identity)
            throw Error("StaleModel", "/recordIntegrity", "The complete deterministic model differs from independently retained inputs.");
    }

    internal static JsonElement ReadEndpointObligations(Ecp5TimingInput input, Ecp5TimingExpected expected, CancellationToken token)
    {
        try { return new Builder(input, expected, token).ReadEndpointObligations(); }
        catch (Ecp5TimingException error) { throw new BoardFullTimingException(error.Code, error.Location, error.Message); }
    }

    private sealed record Pin(string Id, string CellId, string Name, string Direction, string Bit);
    private sealed record Cell(string Id, string Source, string Kind, string Mode, JsonElement Parameters, Dictionary<string, Pin> Pins);
    private sealed record Arc(string From, string To, decimal Min, decimal Max, string Origin);
    private sealed record Check(string Signal, string Clock, decimal Setup, decimal Hold,string Role);
    private sealed record Control(string Id,string Role,string Disposition,string Rationale);
    private sealed record Register(string CellId, string Output, string Clock, decimal Min, decimal Max);
    private sealed record Endpoint(string Id, string Role, string Disposition, string RequirementId, string? RationaleHash);
    private sealed record Bound(string Endpoint, decimal Setup, decimal Hold);
    private sealed record StaticData(string Id,string DriverId,string DriverSourceName,string DriverKind,string Value,string Bit);

    private sealed class Builder
    {
        private readonly Ecp5TimingInput input;
        private readonly Envelope envelope;
        private readonly CancellationToken cancellationToken;
        private readonly JsonElement context, native, db;
        private readonly Ecp5SdfNode sdf;
        private readonly List<Cell> cells = [];
        private readonly Dictionary<string, Cell> bySource = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Pin> pins = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Pin> drivers = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> topNames = new(StringComparer.Ordinal);
        private readonly List<Arc> arcs = [];
        private readonly List<Check> checks = [];
        private readonly List<Control> controls=[];
        private readonly List<Register> registers = [];
        private readonly List<Endpoint> endpoints = [];
        private readonly List<Bound> bounds = [];
        private readonly Dictionary<string,StaticData> staticData = new(StringComparer.Ordinal);
        private readonly HashSet<string> arcKeys = new(StringComparer.Ordinal);
        private readonly List<(string Bit, string Direction, JsonElement Context)> top = [];
        private readonly string contextHash, netHash, sdfHash, dbHash;
        private decimal period, setupU, holdU;
        private string rootName = "";

        internal Builder(Ecp5TimingInput value, Ecp5TimingExpected expected,CancellationToken token)
        {
            cancellationToken=token;token.ThrowIfCancellationRequested();input = value;
            envelope = ForInput(value.Version);
            context = ContextSnapshot(value.Context, envelope); contextHash = CanonicalJson.Hash(context);
            foreach (string hash in new[] { expected.ContextHash, expected.NetlistHash, expected.SdfHash, expected.DatabaseHash }) CheckHash(hash, "/expected");
            void CheckBytes(string raw, int limit, string location)
            {
                if (raw is null || raw.Length > limit || Encoding.UTF8.GetByteCount(raw) > limit)
                    throw Error("NativeLimit", location, "Native byte limit exceeded.");
            }
            CheckBytes(value.NetlistJson, envelope.NativeBytes, "/input/netlist");
            CheckBytes(value.Sdf, envelope.NativeBytes, "/input/sdf");
            CheckBytes(value.CellDatabaseJson, MaxNativeBytes, "/input/database");
            netHash = Ecp5PhysicalTimingWire.HashText(value.NetlistJson, token);
            sdfHash = Ecp5PhysicalTimingWire.HashText(value.Sdf, token);
            dbHash = Ecp5PhysicalTimingWire.HashText(value.CellDatabaseJson, token);
            if (contextHash != expected.ContextHash || netHash != expected.NetlistHash || sdfHash != expected.SdfHash || dbHash != expected.DatabaseHash || value.Context.DatabaseHash != dbHash)
                throw Error("StaleInput", "/expected", "Raw bytes/context differ from independently retained identities.");
            CheckContextShape(context.GetProperty("context"));
            native = CanonicalJson.Parse(Encoding.UTF8.GetBytes(value.NetlistJson), envelope.NativeBytes, token);
            db = CanonicalJson.Parse(value.CellDatabaseJson, MaxNativeBytes);
            sdf = Ecp5Sdf.Parse(value.Sdf, envelope.SdfTokens, token);
        }

        private void BuildGraph()
        {
            cancellationToken.ThrowIfCancellationRequested();ReadContext(); ReadCells(); ReadSdf(); ReconcileRoutes(); CheckClock(); Calculate();
            cancellationToken.ThrowIfCancellationRequested();
        }

        private object EndpointInventory() => endpoints.Select(e => new { id = e.Id, role = e.Role, disposition = e.Disposition,
            requirementId = e.RequirementId, rationaleHash = e.RationaleHash }).ToArray();

        internal JsonElement ReadEndpointObligations()
        {
            BuildGraph();
            return JsonSerializer.SerializeToElement(EndpointInventory());
        }

        internal EdaDocument Build()
        {
            BuildGraph();
            cancellationToken.ThrowIfCancellationRequested();var files = Render();
            return Create(new
            {
                schema = envelope.Model, profile = envelope.Profile, context, contextHash,
                inputHashes = new { netlist = netHash, sdf = sdfHash, database = dbHash }, files,
                inventory = new
                {
                    cells = cells.Select(c => new { id = c.Id, sourceName = c.Source, kind = c.Kind, mode = c.Mode, parametersHash = CanonicalJson.Hash(c.Parameters) }).ToArray(),
                    ports = pins.Values.OrderBy(x => x.Id, StringComparer.Ordinal).Select(p => new { id = p.Id, cellId = p.CellId, name = p.Name, direction = p.Direction, bit = p.Bit }).ToArray(),
                    arcs = arcs.Select((a, i) => new { id = "a" + i, from = a.From, to = a.To, minimumPs = Format(a.Min), maximumPs = Format(a.Max), origin = a.Origin }).ToArray(),
                    checks = checks.Select((c, i) => new { id = "k" + i, signal = c.Signal, clock = c.Clock, setupPs = Format(c.Setup), holdPs = Format(c.Hold),role=c.Role }).ToArray(),
                    registers = registers.Select(r => new { cellId = r.CellId, output = r.Output, clock = r.Clock, minimumPs = Format(r.Min), maximumPs = Format(r.Max) }).ToArray(),
                    endpoints = EndpointInventory(),
                    controls=controls.Select(c=>new{id=c.Id,role=c.Role,disposition=c.Disposition,rationale=c.Rationale}).ToArray(),
                    staticData=staticData.Values.OrderBy(c=>c.Id,StringComparer.Ordinal).Select(c=>new{id=c.Id,driverId=c.DriverId,driverSourceName=c.DriverSourceName,driverKind=c.DriverKind,value=c.Value,bit=c.Bit}).ToArray()
                },
                bounds = bounds.Select(b => new { endpoint = b.Endpoint, setupSlackPs = Format(b.Setup), holdSlackPs = Format(b.Hold) }).ToArray(),
                qualified = false, startAllowed = false, toolLaunches = 0,
                unqualifiedReasons = new[] { "physical-clock-unverified", "characterization-unverified", "board-unverified", "physical-powerup-unverified" }
            }, envelope, cancellationToken);
        }

        private void ReadContext()
        {
            var c = context.GetProperty("context"); var target = c.GetProperty("target");
            if (Text(target, "device") != "LFE5U-45F" || Text(target, "package") != "CABGA381" || Text(target, "speedGrade") != "6")
                throw Error("Target", "/context/target", "This version supports the explicitly selected 45F/CABGA381/-6 tuple only.");
            var clock = c.GetProperty("clock"); rootName = Text(clock, "port");
            period = Number(Text(clock, "periodPs")); setupU = Number(Text(clock, "setupUncertaintyPs")); holdU = Number(Text(clock, "holdUncertaintyPs"));
            if (period <= 0 || Text(clock, "id").Length is < 1 or > 128) throw Error("Clock", "/context/clock", "Positive root period and explicit clock identity required.");
            var modules = native.GetProperty("modules"); var module = Text(c, "topModule");
            if (modules.EnumerateObject().Count() != 1 || !modules.TryGetProperty(module, out var m)) throw Error("Top", "/modules", "Exactly one declared flattened routed module required.");
            var settings = m.GetProperty("settings");
            if (Text(settings, "arch.type") != "lfe5u_45f" || Text(settings, "arch.name") != "ecp5" || Text(settings, "arch.package") != "CABGA381" || Text(settings, "arch.speed") != "6" ||
                Text(settings, "route") != "00000000000000000000000000000001") throw Error("Target", "/settings", "Routed native target differs.");
            var declared = Array(c, "ports", 32).ToDictionary(x => Text(x, "name"), StringComparer.Ordinal);
            var actual = m.GetProperty("ports").EnumerateObject().OrderBy(x => x.Name, StringComparer.Ordinal).ToArray();
            if (actual.Length == 0 || !declared.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(actual.Select(x => x.Name))) throw Error("PortCoverage", "/context/ports", "Exact top-port coverage required.");
            int n = 0;
            foreach (var p in actual)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (p.Name.Length is < 1 or > 256) throw Error("NativeLimit", "/ports", "Bounded port name required.");
                var d = declared[p.Name]; string direction = Text(p.Value, "direction"), role = Text(d, "role");
                if (Text(d, "direction") != direction || direction is not ("input" or "output")) throw Error("PortDirection", "/ports", "Scalar input/output context required.");
                var bits = Array(p.Value, "bits", 1); if (bits.Length != 1) throw Error("PortShape", "/ports", "Scalar top-port required.");
                string bit = Bit(bits[0]); topNames.Add(p.Name, "p" + n++); top.Add((bit, direction, d));
                if (Text(d, "requirementId").Length is < 1 or > 128) throw Error("Requirement", "/context/ports", "Explicit requirement required.");
                if (role == "RootClock")
                {
                    if (p.Name != rootName || direction != "input" || d.GetProperty("minimumPs").ValueKind != JsonValueKind.Null || d.GetProperty("maximumPs").ValueKind != JsonValueKind.Null || d.GetProperty("rationaleHash").ValueKind != JsonValueKind.Null)
                        throw Error("Clock", "/context/ports", "Exactly the declared root clock required.");
                }
                else if (role == "AsyncObservation" && direction == "output")
                {
                    CheckHash(Text(d, "rationaleHash"), "/context/ports/rationaleHash");
                    if (d.GetProperty("minimumPs").ValueKind != JsonValueKind.Null || d.GetProperty("maximumPs").ValueKind != JsonValueKind.Null) throw Error("PortBudget", "/context/ports", "Async observation cannot carry synchronous delays.");
                }
                else if ((role == "SyncDataInput" && direction == "input") || (role == "SyncDataOutput" && direction == "output"))
                {
                    decimal min = Number(Text(d, "minimumPs")), max = Number(Text(d, "maximumPs"));
                    if (min > max || d.GetProperty("rationaleHash").ValueKind != JsonValueKind.Null) throw Error("PortBudget", "/context/ports", "Complete ordered external min/max obligation required.");
                }
                else throw Error("PortCoverage", "/context/ports", "Unclassified or unsupported top-port role.");
            }
            if (top.Select(x => x.Bit).Distinct(StringComparer.Ordinal).Count() != top.Count) throw Error("PortShape", "/ports", "Aliased top ports unsupported.");
            if (top.Count(x => Text(x.Context, "role") == "RootClock") != 1) throw Error("Clock", "/context/ports", "Exactly one root required.");
        }

        private static string Bit(JsonElement e) => e.ValueKind switch
        {
            JsonValueKind.Number when e.TryGetInt32(out int n) && n >= 0 => "n" + n,
            JsonValueKind.String when e.GetString() is "0" or "1" => "b" + e.GetString(),
            _ => throw Error("NetBit", "/connections", "Concrete scalar integer net or explicit constant required.")
        };

        private void ReadCells()
        {
            var m = native.GetProperty("modules").GetProperty(Text(context.GetProperty("context"), "topModule"));
            var list = m.GetProperty("cells").EnumerateObject().OrderBy(x => x.Name, StringComparer.Ordinal).ToArray();
            if (list.Length < 1 || list.Length > envelope.Cells) throw Error("NativeLimit", "/cells", "Cell limit exceeded.");
            foreach (var entry in list)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entry.Name.Length is < 1 or > 256 || entry.Name.Contains('/')) throw Error("CellName", "/cells", "Unambiguous bounded flat cell name required.");
                var v = entry.Value; string kind = Text(v, "type"); var p = v.GetProperty("parameters");
                string mode = Mode(kind, p); string id = "c" + cells.Count;
                var cp = new Dictionary<string, Pin>(StringComparer.Ordinal);
                var directions = v.GetProperty("port_directions");
                foreach (var connection in v.GetProperty("connections").EnumerateObject().OrderBy(x => x.Name, StringComparer.Ordinal))
                {
                cancellationToken.ThrowIfCancellationRequested();
                    if (connection.Value.ValueKind != JsonValueKind.Array || connection.Value.GetArrayLength() > 1) throw Error("PortShape", "/cells", "Scalar primitive ports required.");
                    if (connection.Value.GetArrayLength() == 0) continue;
                    string name = connection.Name; string direction = Text(directions, name);
                    if (!AllowedPorts(kind, mode).TryGetValue(name, out string? expectedDirection)) throw Error("CellMode", "/cells/" + entry.Name, "Unsupported connected primitive port.");
                    if (kind == "TRELLIS_IO" && name == "B" && direction == "inout") direction = expectedDirection;
                    if (direction != expectedDirection) throw Error("PortDirection", "/cells", "Primitive pin direction differs.");
                    var pin = new Pin(id + "/" + name, id, name, direction, Bit(connection.Value[0]));
                    cp.Add(name, pin); pins.Add(pin.Id, pin);
                    if (direction == "output" && !drivers.TryAdd(pin.Bit, pin)) throw Error("NetDriver", "/cells", "Multiple net drivers.");
                    if (pins.Count > envelope.GraphItems) throw Error("NativeLimit", "/ports", "Pin limit exceeded.");
                }
                var cell = new Cell(id, entry.Name, kind, mode, p, cp); cells.Add(cell); bySource.Add(entry.Name, cell);
                if(kind=="TRELLIS_COMB")CheckCombConnectivity(cell);
                if (kind == "TRELLIS_FF" && !new[] { "CLK", mode, "Q" }.All(cp.ContainsKey)) throw Error("CellMode", "/cells", "Register requires CLK, selected data pin and Q.");
                if (kind == "DCCA" && !new[] { "CLKI", "CLKO" }.All(cp.ContainsKey)) throw Error("Clock", "/cells", "Clock buffer ports missing.");
                if (kind == "TRELLIS_IO")
                {
                    if (!cp.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(mode == "INPUT" ? new[] { "B", "O" } : new[] { "I", "B" }) || Text(v.GetProperty("attributes"), "IO_TYPE") != "LVCMOS33")
                        throw Error("IoMode", "/cells", "Exact unregistered LVCMOS33 input/output required.");
                }
            }
            foreach (var t in top)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string id = topNames[Text(t.Context, "name")];
                var pin = new Pin(id, "", Text(t.Context, "name"), t.Direction == "input" ? "output" : "input", t.Bit); pins.Add(id, pin);
                // Top inputs and IO.B share a net; its one external source is explicitly represented.
                if (t.Direction == "input" && !drivers.TryAdd(t.Bit, pin)) throw Error("NetDriver", "/ports", "Top input net has an internal driver.");
            }
            foreach (var c in cells.Where(x => x.Kind == "TRELLIS_IO"))
                if (top.Count(x => x.Bit == c.Pins["B"].Bit && x.Direction == (c.Mode == "INPUT" ? "input" : "output")) != 1)
                    throw Error("IoBoundary", "/ports", "Each IO cell must bind exactly one correctly directed top port.");
        }

        private static string Mode(string kind, JsonElement p)
        {
            string Get(string name, string fallback = "") => p.TryGetProperty(name, out var v) ? v.GetString()!.TrimEnd(' ') : fallback;
            string[] allowed = kind switch
            {
                "GND" or "VCC" or "DCCA" => [],
                "TRELLIS_FF" => ["SD", "REGSET", "LSRMUX", "GSR", "CLKMUX", "CEMUX", "SRMODE"],
                "TRELLIS_COMB" => ["MODE", "INITVAL", "CCU2_INJECT1", "WREMUX"],
                "TRELLIS_IO" => ["DIR", "DATAMUX_MDDR", "DATAMUX_ODDR"],
                _ => throw Error("CellMode", "/cells/type", "Unsupported primitive.")
            };
            if (p.EnumerateObject().Any(x => !allowed.Contains(x.Name, StringComparer.Ordinal))) throw Error("CellMode", "/parameters", "Unsupported parameter.");
            if (kind == "TRELLIS_FF" && (Get("SD") is not ("0" or "1") || Get("GSR") != "DISABLED" || Get("CLKMUX") != "CLK" || Get("CEMUX") is not ("1" or "0" or "CE" or "INV") || Get("LSRMUX") is not ("LSR" or "INV") || Get("SRMODE","LSR_OVER_CE")!="LSR_OVER_CE" || Get("REGSET") is not ("RESET" or "SET"))) throw Error("CellMode", "/parameters", "Only positive-root, synchronous DI/M registers with explicit enable/reset modes supported.");
            if (kind == "TRELLIS_FF") return Get("SD") == "1" ? "DI" : "M";
            if (kind == "TRELLIS_COMB")
            {
                string mode = Get("MODE", "LOGIC"), init = Get("INITVAL");
                if (mode is not ("LOGIC" or "CCU2") || init.Length != 16 || init.Any(x => x is not ('0' or '1')) || Get("WREMUX", "WRE") != "WRE" || Get("CCU2_INJECT1", "NO") is not ("NO" or "YES")) throw Error("CellMode", "/parameters", "Unsupported LUT/carry mode.");
                return mode;
            }
            if (kind == "TRELLIS_IO")
            {
                if (Get("DIR") is not ("INPUT" or "OUTPUT") || Get("DATAMUX_MDDR") != "PADDO" || Get("DATAMUX_ODDR") != "PADDO") throw Error("IoMode", "/parameters", "Unsupported IO mode.");
                return Get("DIR");
            }
            return kind;
        }
        private static Dictionary<string, string> AllowedPorts(string kind, string mode)
        {
            string[] inputs = kind switch { "DCCA" => ["CLKI"], "TRELLIS_FF" => ["CLK", mode,"CE","LSR"], "TRELLIS_IO" => mode == "INPUT" ? ["B"] : ["I"], "TRELLIS_COMB" => ["A", "B", "C", "D", "FCI", "M", "FXA", "FXB", "F1"], _ => [] };
            string[] outputs = kind switch { "GND" or "VCC" => ["F"], "DCCA" => ["CLKO"], "TRELLIS_FF" => ["Q"], "TRELLIS_IO" => mode == "INPUT" ? ["O"] : ["B"], "TRELLIS_COMB" => ["F", "FCO", "OFX"], _ => [] };
            return inputs.Select(x => (x, "input")).Concat(outputs.Select(x => (x, "output"))).ToDictionary(x => x.Item1, x => x.Item2, StringComparer.Ordinal);
        }

        // Pinned common_sim.vh TRELLIS_COMB: F is the LUT/CCU data
        // result; F1/FXA/FXB/M feed the separate OFX mux, never F/FCO.
        // The native SLOGICB exporter conservatively retains LUT-input OFX
        // arcs even for the wider mux branch. Keep those arcs required too.
        private static bool RequiredCombArc(Cell c,string from,string to)
        {
            bool lut=from is "A" or "B" or "C" or "D",carry=c.Mode=="CCU2"&&from=="FCI";
            return to switch{"F"=>lut||carry,"FCO"=>c.Mode=="CCU2"&&(lut||carry),"OFX"=>lut||carry||from is "M" or "F1" or "FXA" or "FXB",_=>false};
        }
        private void CheckCombConnectivity(Cell c)
        {
            if(c.Mode=="LOGIC"&&(c.Pins.ContainsKey("FCI")||c.Pins.ContainsKey("FCO")))throw Error("CombPinMode","/cells/"+c.Source,"Carry ports require the exact carry primitive mode.");
            if(c.Pins.ContainsKey("OFX"))
            {
                bool wide=c.Pins.ContainsKey("FXA")||c.Pins.ContainsKey("FXB");
                if(!c.Pins.ContainsKey("M")||(wide?(!c.Pins.ContainsKey("FXA")||!c.Pins.ContainsKey("FXB")||c.Pins.ContainsKey("F1")):!c.Pins.ContainsKey("F1")))throw Error("CombMuxPins","/cells/"+c.Source,"The selected native OFX mux requires its explicit selector and complete data inputs.");
            }
            if(c.Mode=="LOGIC")
            {
                ushort init=Convert.ToUInt16(Text(c.Parameters,"INITVAL"),2);
                foreach(var (name,bit) in new[]{("A",0),("B",1),("C",2),("D",3)})
                    if(!c.Pins.ContainsKey(name)&&Enumerable.Range(0,16).Any(i=>((init>>i)&1)!=((init>>(i^(1<<bit)))&1)))throw Error("DisconnectedLutInput","/cells/"+c.Source,"A disconnected LUT input must be proven irrelevant by the exact truth table; no absent pin is defaulted to zero.");
            }
        }

        private void Add(string from, string to, decimal min, decimal max, string origin)
        {
            if (!pins.ContainsKey(from) || !pins.ContainsKey(to) || min < 0 || max < min || !arcKeys.Add(from + "\0" + to)) throw Error("TimingArc", "/arcs", "Missing/duplicate/invalid arc endpoint.");
            if (arcs.Count >= envelope.GraphItems) throw Error("NativeLimit", "/arcs", "Arc budget exceeded.");
            arcs.Add(new(from, to, min, max, origin));
        }

        private JsonElement[] Database(string key)
        {
            if (!db.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.Array || value.GetArrayLength() is < 1 or > 4096)
                throw Error("Database", "/database/" + key, "Required selected-speed cell data missing.");
            return value.EnumerateArray().ToArray();
        }
        private static (decimal Min, decimal Max) DbTriple(JsonElement value)
        {
            if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 3) throw Error("Database", "/database", "Complete triple required.");
            decimal[] v = value.EnumerateArray().Select(x => Number(x.GetRawText())).ToArray();
            if (v[0] > v[1] || v[1] > v[2]) throw Error("Database", "/database", "Ordered triple required.");
            return (v[0], v[2]);
        }
        private static (decimal Min, decimal Max) DbDelay(JsonElement value)
        { var a = DbTriple(value.GetProperty("rising")); var b = DbTriple(value.GetProperty("falling")); return (Math.Min(a.Min, b.Min), Math.Max(a.Max, b.Max)); }
        private static bool DbType(JsonElement value, string type) => Text(value, "type") == type;
        private static bool DbClock(JsonElement value) => value.GetProperty("clock").EnumerateArray().Select(x => x.GetString()).SequenceEqual(new[] { "posedge", "CLK" });

        private void ReadSdf()
        {
            sdf.Only("SDFVERSION", "DESIGN", "VENDOR", "PROGRAM", "VERSION", "DIVIDER", "TIMESCALE", "CELL");
            foreach (var name in new[] { "SDFVERSION", "DESIGN", "DIVIDER", "TIMESCALE" }) sdf.One(name).Shape(2);
            if (sdf.One("SDFVERSION").Items[1].Word != "3.0" || sdf.One("DESIGN").Items[1].Word != Text(context.GetProperty("context"), "topModule") || sdf.One("DIVIDER").Items[1].Word != "/" || sdf.One("TIMESCALE").Items[1].Word != "1ps")
                throw Error("SdfContext", "/sdf", "Exact design, divider, version and picosecond units required.");
            var seen = new HashSet<string>(StringComparer.Ordinal); bool topSeen = false;
            foreach (var sc in sdf.Items.Skip(1).Where(x => x.Tag == "CELL"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                sc.Only("CELLTYPE", "INSTANCE", "DELAY", "TIMINGCHECK"); var inst = sc.One("INSTANCE"); var type = sc.One("CELLTYPE"); type.Shape(2);
                if (inst.Items.Count == 1)
                {
                    if (topSeen || type.Items[1].Word != Text(context.GetProperty("context"), "topModule")) throw Error("SdfContext", "/sdf/CELL", "One exact top cell required.");
                    topSeen = true; if (sc.Items.Any(x => x.Tag == "TIMINGCHECK")) throw Error("SdfUnsupported", "/sdf", "Top checks unsupported.");
                    foreach (var route in Delays(sc))
                    {
                cancellationToken.ThrowIfCancellationRequested();
                        route.Shape(5); if (route.Tag != "INTERCONNECT") throw Error("SdfUnsupported", "/sdf", "Only routed top INTERCONNECT accepted.");
                        string from = Resolve(route.Items[1].Word), to = Resolve(route.Items[2].Word);
                        if (pins[from].Direction != "output" || pins[to].Direction != "input" || pins[from].Bit != pins[to].Bit) throw Error("Route", "/sdf/INTERCONNECT", "Route does not match a native net and its directions.");
                        var range = Ecp5Sdf.Both(route.Items[3], route.Items[4]); Add(from, to, range.Min, range.Max, "routed-sdf");
                    }
                    continue;
                }
                inst.Shape(2); string source = inst.Items[1].Word;
                if (!seen.Add(source) || !bySource.TryGetValue(source, out var cell) || type.Items[1].Word != cell.Kind) throw Error("SdfCell", "/sdf/CELL", "Exact unique native cell inventory required.");
                var delays = Delays(sc).ToArray();
                var rawChecks = sc.Items.Skip(1).Where(x => x.Tag == "TIMINGCHECK").SelectMany(x => x.Items.Skip(1)).ToArray();
                if (cell.Kind == "TRELLIS_FF") { ReadRegister(cell, delays, rawChecks); continue; }
                if (rawChecks.Length != 0) throw Error("SdfUnsupported", "/sdf/TIMINGCHECK", "Unexpected non-register timing checks.");
                if (cell.Kind == "TRELLIS_IO")
                {
                    if (delays.Length != 0) throw Error("SdfUnsupported", "/sdf", "Ambiguous IO timing source.");
                    string a = cell.Mode == "INPUT" ? "PAD" : "PADDO", b = cell.Mode == "INPUT" ? "PADDI" : "PAD";
                    var rows = Database("PIO:IOTYPE=LVCMOS33").Where(x => DbType(x, "IOPath") && Text(x, "from_pin") == a && Text(x, "to_pin") == b).ToArray();
                    if (rows.Length != 1) throw Error("Database", "/database/PIO", "Unique exact IO arc required.");
                    var range = DbDelay(rows[0]); Add(cell.Id + (cell.Mode == "INPUT" ? "/B" : "/I"), cell.Id + (cell.Mode == "INPUT" ? "/O" : "/B"), range.Min, range.Max, "speed-database-io");
                }
                else foreach (var d in delays)
                {
                    d.Shape(5); if (d.Tag != "IOPATH") throw Error("SdfUnsupported", "/sdf", "Unconditional scalar IOPATH required.");
                    string from = cell.Id + "/" + d.Items[1].Word, to = cell.Id + "/" + d.Items[2].Word;
                    if (!pins.TryGetValue(from, out var ip) || !pins.TryGetValue(to, out var op) || ip.Direction != "input" || op.Direction != "output") throw Error("TimingArc", "/sdf/IOPATH", "Cell arc directions or connectivity differ.");
                    if(cell.Kind=="TRELLIS_COMB"&&!RequiredCombArc(cell,ip.Name,op.Name))throw Error("UnexpectedCombArc","/sdf/"+cell.Source,"Native arc crosses independent primitive outputs.");
                    var range = Ecp5Sdf.Both(d.Items[3], d.Items[4]); Add(from, to, range.Min, range.Max, "routed-sdf");
                }
                // Every structurally applicable connected pair is mandatory.
                // Do not invent paths from OFX mux controls into the independent F output.
                if (cell.Kind is "TRELLIS_COMB" or "DCCA")
                    foreach (var i in cell.Pins.Values.Where(x => x.Direction == "input"))
                        foreach (var o in cell.Pins.Values.Where(x => x.Direction == "output"))
                            if ((cell.Kind=="DCCA"||RequiredCombArc(cell,i.Name,o.Name))&&!arcKeys.Contains(i.Id + "\0" + o.Id)) throw Error("MissingArc", "/sdf/" + cell.Source+"/"+i.Name+"->"+o.Name, "Structurally applicable connected pair lacks a timing arc.");
                if (cell.Kind == "DCCA" && arcs.Any(a => a.From == cell.Id + "/CLKI" && (a.Min != 0 || a.Max != 0))) throw Error("Clock", "/sdf/DCCA", "This native export profile expects the explicit ideal DCCA model; physical skew remains unqualified.");
            }
            if (!topSeen || !seen.SetEquals(bySource.Keys)) throw Error("SdfCell", "/sdf", "Missing native/top SDF cell.");
        }

        private static IEnumerable<Ecp5SdfNode> Delays(Ecp5SdfNode cell)
        {
            var delay = cell.Items.Skip(1).SingleOrDefault(x => x.Tag == "DELAY");
            if (delay is null) return [];
            delay.Only("ABSOLUTE"); var absolute = delay.One("ABSOLUTE"); absolute.Only("IOPATH", "INTERCONNECT");
            return absolute.Items.Skip(1);
        }
        private string Resolve(string name)
        {
            int slash = name.LastIndexOf('/');
            if (slash < 1 || !bySource.TryGetValue(name[..slash], out var cell) || !cell.Pins.TryGetValue(name[(slash + 1)..], out var pin))
                throw Error("Route", "/sdf/INTERCONNECT", "Unresolved route endpoint.");
            return pin.Id;
        }
        private void ReadRegister(Cell c, Ecp5SdfNode[] delays, Ecp5SdfNode[] rawChecks)
        {
            var rows=Database("SLOGICB");string data=c.Mode;
            var cq=rows.Where(x=>DbType(x,"IOPath")&&Text(x,"from_pin")=="CLK"&&Text(x,"to_pin") is "Q0" or "Q1").ToArray();
            if(cq.Length!=2||!cq.Select(x=>Text(x,"to_pin")).ToHashSet().SetEquals(new[]{"Q0","Q1"}))throw Error("Database","/database/SLOGICB","Both exact FF lanes required.");
            if(delays.Length!=1)throw Error("RegisterArc","/sdf","One register CLK-to-Q arc required.");
            var d=delays[0];d.Shape(5);if(d.Tag!="IOPATH"||d.Items[1].Word!="CLK"||d.Items[2].Word!="Q")throw Error("RegisterArc","/sdf","Positive-root register arc required.");
            var nativeCq=Ecp5Sdf.Both(d.Items[3],d.Items[4]);if(!cq.Any(x=>DbDelay(x)==nativeCq))throw Error("DatabaseMismatch","/sdf/IOPATH","Native CLK-to-Q absent from exact database.");
            string Param(string name,string fallback)=>c.Parameters.TryGetProperty(name,out var p)?p.GetString()!.TrimEnd(' '):fallback;
            var relevant=new Dictionary<string,string>(StringComparer.Ordinal){{data,"RegisterData"}};
            void Control(string pin,string role,bool selected,bool inverted)
            {
                if(!selected){controls.Add(new(c.Id+"/"+pin,role,"NotApplicable",pin=="CE"?"Exact primitive mode ignores this control":"No native reset pin; source-parent applicability must be reconciled separately before qualification"));return;}
                if(!c.Pins.TryGetValue(pin,out var port))throw Error("ControlPin","/cells/"+c.Source,"Selected control has no native pin.");
                int? constant=port.Bit=="b0"?0:port.Bit=="b1"?1:null;
                if(!constant.HasValue&&drivers.TryGetValue(port.Bit,out var driver))
                {var source=cells.SingleOrDefault(x=>x.Id==driver.CellId);if(source?.Kind is "GND" or "VCC")constant=source.Kind=="VCC"?1:0;}
                if(constant.HasValue){controls.Add(new(port.Id,role,"NotApplicable","Source-bound constant control="+constant.Value+"; no dynamic path is fabricated"));return;}
                _=inverted;relevant.Add(pin,role);controls.Add(new(port.Id,role,"Constrained","Mode-selected dynamic synchronous root-clock control"));
            }
            string ce=Param("CEMUX","1"),lsr=Param("LSRMUX","LSR");
            Control("CE","RegisterEnable",ce is "CE" or "INV",ce=="INV");
            Control("LSR","SynchronousReset",c.Pins.ContainsKey("LSR"),lsr=="INV");
            if(rawChecks.Length!=2*relevant.Count)throw Error("RegisterCheck","/sdf","Both transitions for every actual data and applicable control are mandatory.");
            foreach(var pair in relevant)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string pin=pair.Key;var sh=rows.Where(x=>DbType(x,"SetupHold")&&(pin=="CE"||pin=="LSR"?Text(x,"pin")==pin:Text(x,"pin")==pin+"0"||Text(x,"pin")==pin+"1")).ToArray();
                if(sh.Length!=2||!sh.All(DbClock)||pin is not("CE" or "LSR")&&!sh.Select(x=>Text(x,"pin")).ToHashSet().SetEquals(new[]{pin+"0",pin+"1"}))throw Error("Database","/database/SLOGICB","Complete exact selected data/control lane envelope required.");
                var senses=new HashSet<string>(StringComparer.Ordinal);
                foreach(var check in rawChecks.Where(x=>x.Items.Count>2&&x.Items[1].Items.Count==2&&x.Items[1].Items[1].Word==pin))
                {
                cancellationToken.ThrowIfCancellationRequested();
                    check.Shape(5);check.Items[1].Shape(2);check.Items[2].Shape(2);string sense=check.Items[1].Tag;
                    if(check.Tag!="SETUPHOLD"||sense is not("posedge" or "negedge")||!senses.Add(sense)||check.Items[2].Tag!="posedge"||check.Items[2].Items[1].Word!="CLK")throw Error("RegisterCheck","/sdf","Exact control/data-to-root-clock checks required.");
                    var setup=Ecp5Sdf.Range(check.Items[3]);var hold=Ecp5Sdf.Range(check.Items[4]);if(!sh.Any(x=>DbTriple(x.GetProperty("setup"))==setup&&DbTriple(x.GetProperty("hold"))==hold))throw Error("DatabaseMismatch","/sdf/SETUPHOLD","Native check absent from exact database.");
                }
                if(!senses.SetEquals(new[]{"posedge","negedge"}))throw Error("RegisterCheck","/sdf","A data/control transition check is missing.");
                checks.Add(new(c.Id+"/"+pin,c.Id+"/CLK",sh.Max(x=>DbTriple(x.GetProperty("setup")).Max),sh.Max(x=>DbTriple(x.GetProperty("hold")).Max),pair.Value));
                // Keep both authenticated raw checks, including their rendered
                // annotations. A direct native constant has no transition or
                // launch; it must never acquire an invented timing bound.
                if(pair.Value=="RegisterData"&&drivers.TryGetValue(c.Pins[pin].Bit,out var dataDriver))
                {
                    var source=cells.SingleOrDefault(x=>x.Id==dataDriver.CellId);
                    if(source?.Kind is "GND" or "VCC")staticData.Add(c.Id+"/"+pin,new(c.Id+"/"+pin,dataDriver.Id,source.Source,source.Kind,source.Kind=="VCC"?"1":"0",c.Pins[pin].Bit));
                }
            }
            decimal min=cq.Min(x=>DbDelay(x).Min),max=cq.Max(x=>DbDelay(x).Max);Add(c.Id+"/CLK",c.Id+"/Q",min,max,"speed-database-register-envelope");registers.Add(new(c.Id,c.Id+"/Q",c.Id+"/CLK",min,max));
        }

        private void ReconcileRoutes()
        {
            foreach (var sink in pins.Values.Where(p => p.Direction == "input").OrderBy(x => x.Id, StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!drivers.TryGetValue(sink.Bit, out var driver)) throw Error("NetDriver", "/nets", "Connected input has no concrete source.");
                string key = driver.Id + "\0" + sink.Id;
                if (driver.CellId == "" || sink.CellId == "")
                {
                    if (driver.CellId == sink.CellId || (driver.CellId != "" && cells.First(c => c.Id == driver.CellId).Kind != "TRELLIS_IO") || (sink.CellId != "" && cells.First(c => c.Id == sink.CellId).Kind != "TRELLIS_IO")) throw Error("IoBoundary", "/ports", "Top port must bind directly to one IO cell.");
                    Add(driver.Id, sink.Id, 0, 0, "logical-top-boundary");
                }
                else if (!arcKeys.Contains(key)) throw Error("MissingRoute", "/nets/" + sink.Id, "Every native driver-to-sink edge requires routed SDF evidence.");
            }
        }

        private void CheckClock()
        {
            var buffers = cells.Where(c => c.Kind == "DCCA").ToArray();
            if (buffers.Length != 1 || registers.Count == 0) throw Error("Clock", "/cells", "One common ungated noninverted clock buffer and at least one register required.");
            var buffer = buffers[0]; string root = topNames[rootName];
            var rootIo = pins.Values.Where(p => p.CellId != "" && p.Name == "B" && p.Bit == pins[root].Bit).ToArray();
            if (rootIo.Length != 1) throw Error("Clock", "/ports", "Unique root IO required.");
            var io = cells.Single(c => c.Id == rootIo[0].CellId);
            if (io.Kind != "TRELLIS_IO" || io.Mode != "INPUT" || buffer.Pins["CLKI"].Bit != io.Pins["O"].Bit || registers.Any(r => pins[r.Clock].Bit != buffer.Pins["CLKO"].Bit))
                throw Error("Clock", "/nets", "Every positive-edge register must share the declared physical root topology.");
            var rootBits = new[] { pins[root].Bit, io.Pins["O"].Bit, buffer.Pins["CLKO"].Bit }.ToHashSet(StringComparer.Ordinal);
            var allowed = new[] { root, io.Pins["B"].Id, io.Pins["O"].Id, buffer.Pins["CLKI"].Id, buffer.Pins["CLKO"].Id }.Concat(registers.Select(r => r.Clock)).ToHashSet(StringComparer.Ordinal);
            if (pins.Values.Any(p => rootBits.Contains(p.Bit) && !allowed.Contains(p.Id))) throw Error("Clock", "/nets", "Clock-as-data or additional clock sinks unsupported.");
        }

        private void Calculate()
        {
            var graph = arcs.Where(a => a.Origin != "speed-database-register-envelope").ToArray();
            var incoming = pins.Keys.ToDictionary(x => x, _ => 0, StringComparer.Ordinal);
            var outgoing = pins.Keys.ToDictionary(x => x, _ => new List<Arc>(), StringComparer.Ordinal);
            foreach (var a in graph) { incoming[a.To]++; outgoing[a.From].Add(a); }
            var queue = new Queue<string>(incoming.Where(x => x.Value == 0).Select(x => x.Key).OrderBy(x => x, StringComparer.Ordinal));
            var arrival = new Dictionary<string, (decimal Min, decimal Max)>(StringComparer.Ordinal);
            foreach (var r in registers) arrival.Add(r.Output, (r.Min, r.Max));
            foreach (var t in top.Where(x => Text(x.Context, "role") == "SyncDataInput")) arrival.Add(topNames[Text(t.Context, "name")], (Number(Text(t.Context, "minimumPs")), Number(Text(t.Context, "maximumPs"))));
            int visited = 0;
            while (queue.TryDequeue(out string? p))
            {
                cancellationToken.ThrowIfCancellationRequested();
                visited++;
                foreach (var a in outgoing[p])
                {
                cancellationToken.ThrowIfCancellationRequested();
                    if (arrival.TryGetValue(p, out var time))
                    {
                        var v = (Min: time.Min + a.Min, Max: time.Max + a.Max);
                        if (arrival.TryGetValue(a.To, out var prior)) v = (Math.Min(prior.Min, v.Min), Math.Max(prior.Max, v.Max));
                        arrival[a.To] = v;
                    }
                    if (--incoming[a.To] == 0) queue.Enqueue(a.To);
                }
            }
            if (visited != pins.Count) throw Error("TimingCycle", "/graph", "Combinational timing cycle.");
            foreach (var c in checks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if(staticData.TryGetValue(c.Signal,out var proof))
                {
                    var evidence=new{id=proof.Id,driverId=proof.DriverId,driverSourceName=proof.DriverSourceName,driverKind=proof.DriverKind,value=proof.Value,bit=proof.Bit};
                    endpoints.Add(new(c.Signal,c.Role,"ProvenConstantNotApplicable","register:"+c.Signal,CanonicalJson.Hash(System.Text.Json.JsonSerializer.SerializeToElement(evidence))));
                    continue;
                }
                if (!arrival.TryGetValue(c.Signal, out var a)) throw Error("EndpointCoverage", "/graph/" + c.Signal, "No supported register/input launch reaches endpoint.");
                bounds.Add(new(c.Signal, period - setupU - c.Setup - a.Max, a.Min - holdU - c.Hold));
                endpoints.Add(new(c.Signal, c.Role, "Modeled", "register:" + c.Signal, null));
            }
            foreach (var t in top)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var c = t.Context; string id = topNames[Text(c, "name")], role = Text(c, "role");
                endpoints.Add(new(id, role, role == "AsyncObservation" ? "ExplicitProvisionalNotApplicable" : "Modeled", Text(c, "requirementId"), c.GetProperty("rationaleHash").GetString()));
                if (role == "SyncDataOutput")
                {
                    if (!arrival.TryGetValue(id, out var a)) throw Error("EndpointCoverage", "/ports", "Output has no supported launch.");
                    bounds.Add(new(id, period - setupU - Number(Text(c, "maximumPs")) - a.Max, a.Min + Number(Text(c, "minimumPs")) - holdU));
                }
            }
        }

        private object[] Render()
        {
            // Index each actual row once; output generation never scans the
            // entire arc/check inventory again for every cell or pin.
            long renderWork=checked((long)pins.Count+3L*arcs.Count+3L*checks.Count+cells.Count);
            if(renderWork>4_000_000)throw Error("GraphWorkLimit","/graph","Actual indexed rendering work exceeds its finite budget.");
            var localArcs=arcs.Where(a=>pins[a.From].CellId==pins[a.To].CellId).ToArray();
            var boundaryArcs=arcs.Where(a=>pins[a.From].CellId!=pins[a.To].CellId).ToArray();
            var arcsByOutput=localArcs.GroupBy(a=>a.To,StringComparer.Ordinal).ToDictionary(g=>g.Key,g=>g.ToArray(),StringComparer.Ordinal);
            var arcsByCell=localArcs.GroupBy(a=>pins[a.To].CellId,StringComparer.Ordinal).ToDictionary(g=>g.Key,g=>g.ToArray(),StringComparer.Ordinal);
            var checksBySignal=checks.GroupBy(c=>c.Signal,StringComparer.Ordinal).ToDictionary(g=>g.Key,g=>g.ToArray(),StringComparer.Ordinal);
            var checksByCell=checks.GroupBy(c=>pins[c.Signal].CellId,StringComparer.Ordinal).ToDictionary(g=>g.Key,g=>g.ToArray(),StringComparer.Ordinal);
            var renderedBudget = new BoardEdaTextBudget(envelope.ModelBytes);
            var v = new BoardEdaTextBuffer(renderedBudget,"// Passive timing abstraction, not a functional or physical FPGA model.\nmodule top(");
            v.AppendJoin(',', top.Select(t => topNames[Text(t.Context, "name")])); v.Append(");\n");
            foreach (var t in top) v.Append(t.Direction).Append(' ').Append(topNames[Text(t.Context, "name")]).Append(";\n");
            foreach (string bit in pins.Values.Select(p => p.Bit).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (bit.StartsWith('b')) throw Error("NetBit", "/connections", "Literal constants must be materialized as native GND/VCC cells in this profile.");
                v.Append("wire ").Append(bit).Append(";\n");
            }
            foreach (var t in top)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string port = topNames[Text(t.Context, "name")];
                v.Append("assign ").Append(t.Direction == "input" ? t.Bit : port).Append(" = ").Append(t.Direction == "input" ? port : t.Bit).Append(";\n");
            }
            foreach (var c in cells)
            {
                cancellationToken.ThrowIfCancellationRequested();
                v.Append("P_").Append(c.Id).Append(' ').Append(c.Id).Append('(');
                v.AppendJoin(',', c.Pins.Values.Select(p => "." + p.Name + "(" + p.Bit + ")")); v.Append(");\n");
            }
            v.Append("endmodule\n");
            var lib = new BoardEdaTextBuffer(renderedBudget,"/* Source-bound provisional abstraction; no named PVT corner or physical clock guarantee. */\nlibrary (chdl_ecp5_routed) { delay_model : table_lookup; time_unit : \"1ps\"; voltage_unit : \"1V\"; current_unit : \"1mA\"; pulling_resistance_unit : \"1kohm\"; capacitive_load_unit (1,pf);\n");
            foreach (var c in cells)
            {
                cancellationToken.ThrowIfCancellationRequested();
                lib.Append("cell (P_").Append(c.Id).Append(") { area : 1;\n");
                if(c.Kind=="TRELLIS_FF")
                {
                    string P(string key,string fallback)=>c.Parameters.TryGetProperty(key,out var value)?value.GetString()!.TrimEnd(' '):fallback;
                    string ce=P("CEMUX","1"),next=ce=="1"?c.Mode:ce=="0"?"IQ":ce=="INV"?"((!CE * "+c.Mode+") + (CE * IQ))":"((CE * "+c.Mode+") + (!CE * IQ))";
                    if(c.Pins.ContainsKey("LSR")){string reset=P("LSRMUX","LSR")=="INV"?"!LSR":"LSR";next=P("REGSET","RESET")=="SET"?"("+reset+" + (!("+reset+") * ("+next+")))":"(!("+reset+") * ("+next+"))";}
                    lib.Append("ff (IQ, IQN) { clocked_on : \"CLK\"; next_state : \"").Append(next).Append("\"; }\n");
                }
                foreach (var p in c.Pins.Values)
                {
                cancellationToken.ThrowIfCancellationRequested();
                    lib.Append("pin (").Append(p.Name).Append(") { direction : ").Append(p.Direction).Append(";\n");
                    if (p.Direction == "input") lib.Append("capacitance : 0;\n");
                    if (c.Kind == "TRELLIS_FF" && p.Name == "CLK") lib.Append("clock : true;\n");
                    if (p.Direction == "output")
                    {
                        string? function = c.Kind switch { "GND" => "0", "VCC" => "1", "DCCA" => "CLKI", "TRELLIS_IO" => c.Mode == "INPUT" ? "B" : "I", "TRELLIS_FF" => "IQ", "TRELLIS_COMB" when p.Name=="F"&&c.Mode=="LOGIC"&&Text(c.Parameters,"INITVAL").All(b=>b=='0')&&!c.Pins.Keys.Any(n=>n is "A" or "B" or "C" or "D") => "0", "TRELLIS_COMB" when p.Name=="F"&&c.Mode=="LOGIC"&&Text(c.Parameters,"INITVAL").All(b=>b=='1')&&!c.Pins.Keys.Any(n=>n is "A" or "B" or "C" or "D") => "1", _ => null };
                        if (function is not null) lib.Append("function : \"").Append(function).Append("\";\n");
                        foreach (var a in arcsByOutput.GetValueOrDefault(p.Id,System.Array.Empty<Arc>()))
                        {
                cancellationToken.ThrowIfCancellationRequested();
                            lib.Append("timing () { related_pin : \"").Append(pins[a.From].Name).Append("\"; timing_type : ").Append(c.Kind == "TRELLIS_FF" ? "rising_edge" : "combinational")
                                .Append("; timing_sense : ").Append(c.Kind is "DCCA" or "TRELLIS_IO" ? "positive_unate" : "non_unate").Append("; cell_rise (scalar) { values (\"0\"); } cell_fall (scalar) { values (\"0\"); } rise_transition (scalar) { values (\"0\"); } fall_transition (scalar) { values (\"0\"); } }\n");
                        }
                    }
                    foreach (var check in checksBySignal.GetValueOrDefault(p.Id,System.Array.Empty<Check>()))
                    {
                cancellationToken.ThrowIfCancellationRequested();
                        foreach (var t in new[] { ("setup_rising", check.Setup), ("hold_rising", check.Hold) })
                            lib.Append("timing () { related_pin : \"CLK\"; timing_type : ").Append(t.Item1).Append("; rise_constraint (scalar) { values (\"").Append(Format(t.Item2)).Append("\"); } fall_constraint (scalar) { values (\"").Append(Format(t.Item2)).Append("\"); } }\n");
                    }
                    lib.Append("}\n");
                }
                lib.Append("}\n");
            }
            lib.Append("}\n");
            string Triple(decimal min, decimal max) => "(" + Format(min) + ":" + Format((min + max) / 2) + ":" + Format(max) + ")";
            var sd = new BoardEdaTextBuffer(renderedBudget,"(DELAYFILE (SDFVERSION \"3.0\") (DESIGN \"top\") (DIVIDER /) (TIMESCALE 1ps)\n(CELL (CELLTYPE \"top\") (INSTANCE) (DELAY (ABSOLUTE\n");
            foreach (var a in boundaryArcs)
                sd.Append("(INTERCONNECT ").Append(a.From).Append(' ').Append(a.To).Append(' ').Append(Triple(a.Min, a.Max)).Append(' ').Append(Triple(a.Min, a.Max)).Append(")\n");
            sd.Append(")))\n");
            foreach (var c in cells)
            {
                cancellationToken.ThrowIfCancellationRequested();
                sd.Append("(CELL (CELLTYPE \"P_").Append(c.Id).Append("\") (INSTANCE ").Append(c.Id).Append(")\n");
                var ca = arcsByCell.GetValueOrDefault(c.Id,System.Array.Empty<Arc>());
                if (ca.Length > 0)
                {
                    sd.Append("(DELAY (ABSOLUTE\n");
                    foreach (var a in ca)
                        sd.Append("(IOPATH ").Append(c.Kind == "TRELLIS_FF" ? "(posedge CLK)" : pins[a.From].Name).Append(' ').Append(pins[a.To].Name).Append(' ').Append(Triple(a.Min, a.Max)).Append(' ').Append(Triple(a.Min, a.Max)).Append(")\n");
                    sd.Append("))\n");
                }
                var cs = checksByCell.GetValueOrDefault(c.Id,System.Array.Empty<Check>());
                if (cs.Length > 0)
                {
                    sd.Append("(TIMINGCHECK\n");
                    foreach (var check in cs)
                        foreach (string sense in new[] { "posedge", "negedge" })
                        {
                cancellationToken.ThrowIfCancellationRequested();
                            sd.Append("(SETUPHOLD (").Append(sense).Append(' ').Append(pins[check.Signal].Name).Append(") (posedge CLK) ").Append(Triple(check.Setup, check.Setup)).Append(' ').Append(Triple(check.Hold, check.Hold)).Append(")\n");
                        }
                    sd.Append(")\n");
                }
                sd.Append(")\n");
            }
            sd.Append(")\n");
            var sdc = new BoardEdaTextBuffer(renderedBudget,"# Conditional ideal common-root clock; physical characterization remains unqualified.\ncreate_clock -name root -period ");
            sdc.Append(Format(period)).Append(" [get_ports ").Append(topNames[rootName]).Append("]\nset_clock_uncertainty -setup ").Append(Format(setupU)).Append(" [get_clocks root]\nset_clock_uncertainty -hold ").Append(Format(holdU)).Append(" [get_clocks root]\n");
            foreach (var t in top)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string role = Text(t.Context, "role"), port = topNames[Text(t.Context, "name")];
                if (role == "AsyncObservation") sdc.Append("set_false_path -to [get_ports ").Append(port).Append("]\n");
                if (role is "SyncDataInput" or "SyncDataOutput")
                    foreach (var b in new[] { ("min", "minimumPs"), ("max", "maximumPs") })
                        sdc.Append(t.Direction == "input" ? "set_input_delay" : "set_output_delay").Append(" -clock root -").Append(b.Item1).Append(' ').Append(Text(t.Context, b.Item2)).Append(" [get_ports ").Append(port).Append("]\n");
            }
            return new[] { ("mapped.v", v.ToString()), ("mapped.lib", lib.ToString()), ("mapped.sdf", sd.ToString()), ("mapped.sdc", sdc.ToString()) }
                .Select(x => (object)new { name = x.Item1, content = x.Item2, sha256 = HashText(x.Item2), bytes = Encoding.UTF8.GetByteCount(x.Item2) }).ToArray();
        }
    }
}
