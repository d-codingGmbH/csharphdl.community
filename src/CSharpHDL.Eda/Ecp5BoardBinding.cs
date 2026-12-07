using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CSharpHDL.Protocol;

namespace CSharpHDL.Eda;

public sealed record Ecp5BoardInput(string DeclarationJson, string TopPortsJson, string PinDatabaseJson);
/// <summary>Retained by the caller independently of the candidate and its content-integrity seal.</summary>
public sealed record Ecp5BoardExpected(string DeclarationHash, string TopPortsHash, string DatabaseHash);
public sealed class Ecp5BoardException(string code, string location, string message) : Exception(message)
{
    public string Code { get; } = code;
    public string Location { get; } = location;
}

/// <summary>
/// Pure source-bound materialization of the selected i9 V7.1 reference interface.
/// Validates a declaration, not a measurement. No process, device, environment or filesystem access.
/// </summary>
public static class Ecp5BoardBinding
{
    public const string DeclarationVersion = "chdl.eda.ecp5-board-declaration.v1";
    public const string TopVersion = "chdl.eda.top-ports.v1";
    public const string ProfileVersion = "chdl.eda.ecp5-board-profile.v1";
    public const string Profile = "colorlight-i9-v71-45f-bg381-speed6-v1";
    public const int MaxDatabaseBytes = 512 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly (string Name, string Direction, string Role, string Site, int Bank, int Col, int Row, string Pio)[] Interface =
    [ ("clk", "Input", "Clock", "P3", 6, 0, 68, "C"), ("led", "Output", "AsyncObservation", "L2", 6, 0, 62, "D"),
      ("uart_tx", "Output", "AsyncObservation", "J17", 2, 90, 20, "C") ];

    public static string HashText(string value) => Convert.ToHexString(SHA256.HashData(Utf8.GetBytes(value))).ToLowerInvariant();

    public static EdaDocument Build(Ecp5BoardInput input, Ecp5BoardExpected expected)
    {
        try { return BuildCore(input, expected); }
        catch (Ecp5BoardException) { throw; }
        catch (Exception e) when (e is ProtocolContractException or JsonException or InvalidOperationException or
            KeyNotFoundException or FormatException or OverflowException or ArgumentException or NullReferenceException)
        { throw Error("BoardShape", "/", "Malformed or excessive board input."); }
    }

    private static EdaDocument BuildCore(Ecp5BoardInput input, Ecp5BoardExpected expected)
    {
        ArgumentNullException.ThrowIfNull(input); ArgumentNullException.ThrowIfNull(expected);
        // Bound before hashing or parsing, including the independently retained identities.
        Limit(input.DeclarationJson, 32768); Limit(input.TopPortsJson, 16384); Limit(input.PinDatabaseJson, MaxDatabaseBytes);
        foreach (string hash in new[] { expected.DeclarationHash, expected.TopPortsHash, expected.DatabaseHash }) Hash(hash);
        if (HashText(input.DeclarationJson) != expected.DeclarationHash || HashText(input.TopPortsJson) != expected.TopPortsHash ||
            HashText(input.PinDatabaseJson) != expected.DatabaseHash)
            throw Error("BoardStaleInput", "/inputs", "Exact inputs differ from independently retained identities.");
        var d = CanonicalJson.Parse(input.DeclarationJson, 32768);
        CheckDeclaration(d);
        if (Text(d.GetProperty("tool"), "databaseSha256") != expected.DatabaseHash)
            throw Error("BoardDatabaseIdentity", "/declaration/tool/databaseSha256", "Declared database differs from the exact input database.");
        var top = CanonicalJson.Parse(input.TopPortsJson, 16384);
        Keys(top, "schema", "origin", "sourceHash", "module", "ports");
        Is(top, "schema", TopVersion); Enum(top, "origin", "DeclaredReferenceInterface", "ExportedDesign");
        Hash(Text(top, "sourceHash")); Name(Text(top, "module"));
        var actual = Index(Rows(top, "ports", 32), "name", "/top/ports");
        foreach (var port in actual.Values)
        { Keys(port, "name", "direction", "width"); Name(Text(port, "name")); }
        var pins = Index(Rows(d, "pins", 32), "name", "/declaration/pins");
        if (pins.Count != Interface.Length || actual.Count != pins.Count)
            throw Error("BoardPortCoverage", "/top/ports", "Every scalar reference port must resolve exactly once.");
        var db = CanonicalJson.Parse(input.PinDatabaseJson, MaxDatabaseBytes);
        Keys(db, "packages", "pio_metadata");
        var packages = db.GetProperty("packages");
        if (packages.ValueKind != JsonValueKind.Object || packages.EnumerateObject().Count() is < 1 or > 32 ||
            !packages.TryGetProperty("CABGA381", out var package) || package.ValueKind != JsonValueKind.Object || package.EnumerateObject().Count() is < 3 or > 1024)
            throw Error("BoardPackage", "/database/packages", "Selected CABGA381 package inventory required.");
        var metadata = Rows(db, "pio_metadata", 1024);
        var resolved = new List<object>(); var usedSites = new HashSet<string>(StringComparer.Ordinal);
        var lpf = new StringBuilder();
        foreach (var wanted in Interface)
        {
            if (!pins.TryGetValue(wanted.Name, out var pin) || !actual.TryGetValue(wanted.Name, out var port))
                throw Error("BoardPortCoverage", "/top/ports", "Missing selected reference port or pin.");
            if (Text(port, "direction") != wanted.Direction || port.GetProperty("width").GetInt32() != 1 ||
                Text(pin, "direction") != wanted.Direction || pin.GetProperty("width").GetInt32() != 1 || Text(pin, "role") != wanted.Role)
                throw Error("BoardPort", "/top/ports/" + wanted.Name, "Independent top port direction/width/role differs.");
            string ball = Text(pin, "site");
            if (!usedSites.Add(ball)) throw Error("BoardDuplicateSite", "/declaration/pins", "A package site cannot bind two ports.");
            if (!package.TryGetProperty(ball, out var site)) throw Error("BoardSite", "/declaration/pins/" + wanted.Name, "Package site does not exist.");
            Keys(site, "col", "row", "pio");
            var matches = metadata.Where(m => SameSite(site, m)).Take(2).ToArray();
            if (matches.Length != 1) throw Error("BoardSiteMetadata", "/database/pio_metadata", "Exact unique package-site metadata required.");
            int bank = matches[0].GetProperty("bank").GetInt32();
            if (ball != wanted.Site) throw Error("BoardSourcePin", "/declaration/pins/" + wanted.Name, "Site differs from the pinned selected-board source.");
            if (site.GetProperty("col").GetInt32() != wanted.Col || site.GetProperty("row").GetInt32() != wanted.Row || Text(site, "pio") != wanted.Pio)
                throw Error("BoardSiteGeometry", "/database/packages/CABGA381/" + ball, "Package geometry differs from retained source/package evidence.");
            if (bank != wanted.Bank || pin.GetProperty("bank").GetInt32() != bank)
                throw Error("BoardBank", "/declaration/pins/" + wanted.Name, "Source, package database and declared bank differ.");
            if (Text(pin, "ioStandard") != "LVCMOS33" || pin.GetProperty("declaredVccioMv").GetInt32() != 3300)
                throw Error("BoardElectrical", "/declaration/pins/" + wanted.Name, "Selected source-declared LVCMOS33/3300mV interface required.");
            if (wanted.Role == "Clock" && (!matches[0].TryGetProperty("function", out var function) || function.GetString() != "LLC_GPLL0T_IN"))
                throw Error("BoardClockSite", "/database/pio_metadata", "Exact selected root clock function required.");
            resolved.Add(new { name = wanted.Name, direction = wanted.Direction, width = 1, role = wanted.Role,
                site = ball, bank, col = site.GetProperty("col").GetInt32(), row = site.GetProperty("row").GetInt32(),
                pio = Text(site, "pio"), ioStandard = "LVCMOS33", declaredVccioMv = 3300, voltageEvidence = "SourceDeclaredNominal" });
            lpf.Append("LOCATE COMP \"").Append(wanted.Name).Append("\" SITE \"").Append(ball).Append("\";\n")
                .Append("IOBUF PORT \"").Append(wanted.Name).Append("\" IO_TYPE=LVCMOS33;\n");
        }
        var clock = d.GetProperty("clock");
        string rootSdc = "create_clock -name root -period 40 [get_ports {clk}]\n";
        string staSdc = rootSdc + "set_clock_uncertainty -setup " + Ns(Text(clock, "setupUncertaintyPs")) + " [get_clocks {root}]\n" +
            "set_clock_uncertainty -hold " + Ns(Text(clock, "holdUncertaintyPs")) + " [get_clocks {root}]\n";
        object File(string name, string content) => new { name, content, sha256 = HashText(content), bytes = Utf8.GetByteCount(content) };
        var result = CanonicalJson.Seal(CanonicalJson.Parse(JsonSerializer.Serialize(new
        {
            schema = ProfileVersion, profile = Profile, declaration = d, top,
            inputHashes = new { declaration = expected.DeclarationHash, top = expected.TopPortsHash, database = expected.DatabaseHash },
            resolvedPins = resolved, files = new[] { File("pins.lpf", lpf.ToString()), File("root-clock.sdc", rootSdc), File("sta-clock.sdc", staSdc) },
            declarationValid = true, physicalQualification = "Unverified", qualified = false, startAllowed = false,
            programmingAuthority = false, toolLaunches = 0, programmerLaunches = 0,
            unverified = new[] { "installed-source-clock-duty-jitter-conditions", "actual-bank-rails", "exact-carrier-route-revision",
                "full-reference-implementation-timing", "physical-observation-receiver-tolerance" }
        }), 131072));
        return Parse(result.GetRawText());
    }

    /// <summary>Checks wire integrity only. Use ValidateForInputs before relying on derived bindings/files.</summary>
    public static EdaDocument Parse(string json)
    {
        try
        {
            var r = CanonicalJson.Parse(json, 131072);
            Keys(r, "schema", "profile", "declaration", "top", "inputHashes", "resolvedPins", "files", "declarationValid",
                "physicalQualification", "qualified", "startAllowed", "programmingAuthority", "toolLaunches", "programmerLaunches", "unverified", "recordIntegrity");
            Is(r, "schema", ProfileVersion); Is(r, "profile", Profile); CheckDeclaration(r.GetProperty("declaration"));
            if (!r.GetProperty("declarationValid").GetBoolean() || r.GetProperty("physicalQualification").GetString() != "Unverified" ||
                r.GetProperty("qualified").GetBoolean() || r.GetProperty("startAllowed").GetBoolean() || r.GetProperty("programmingAuthority").GetBoolean() ||
                r.GetProperty("toolLaunches").GetInt32() != 0 || r.GetProperty("programmerLaunches").GetInt32() != 0)
                throw Error("BoardAuthority", "/qualified", "Declaration integrity grants no execution or physical authority.");
            Keys(r.GetProperty("inputHashes"), "declaration", "top", "database");
            foreach (var h in r.GetProperty("inputHashes").EnumerateObject()) Hash(h.Value.GetString()!);
            foreach (var p in Rows(r, "resolvedPins", 3))
            { Keys(p, "name", "direction", "width", "role", "site", "bank", "col", "row", "pio", "ioStandard", "declaredVccioMv", "voltageEvidence"); }
            var files = Rows(r, "files", 3);
            if (!files.Select(f => Text(f, "name")).SequenceEqual(new[] { "pins.lpf", "root-clock.sdc", "sta-clock.sdc" }))
                throw Error("BoardFiles", "/files", "Exact derivative file set required.");
            foreach (var f in files)
            { Keys(f, "name", "content", "sha256", "bytes"); string text = f.GetProperty("content").GetString()!; if (HashText(text) != Text(f, "sha256") || Utf8.GetByteCount(text) != f.GetProperty("bytes").GetInt32()) throw Error("BoardFiles", "/files", "Derivative content integrity differs."); }
            string[] unverified = ["installed-source-clock-duty-jitter-conditions", "actual-bank-rails", "exact-carrier-route-revision", "full-reference-implementation-timing", "physical-observation-receiver-tolerance"];
            if (!Rows(r, "unverified", 5).Select(x => x.GetString()).SequenceEqual(unverified)) throw Error("BoardAuthority", "/unverified", "Unknown physical facts must remain explicit.");
            CanonicalJson.VerifyIntegrity(r); return new EdaDocument(r);
        }
        catch (Ecp5BoardException) { throw; }
        catch (Exception e) when (e is ProtocolContractException or JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException or OverflowException)
        { throw Error("BoardShape", "/", "Malformed or integrity-invalid board profile."); }
    }

    public static void ValidateForInputs(EdaDocument profile, Ecp5BoardInput input, Ecp5BoardExpected expected)
    {
        if (profile.Schema != ProfileVersion || profile.Identity != Build(input, expected).Identity)
            throw Error("BoardProfileContext", "/", "Profile differs from deterministic validation of exact retained inputs.");
    }

    private static void CheckDeclaration(JsonElement d)
    {
        Keys(d, "schema", "profile", "board", "tool", "sources", "pins", "clock", "generatedClocks", "resetPolicy", "asynchronousPolicy", "programmer");
        Is(d, "schema", DeclarationVersion); Is(d, "profile", Profile);
        var board = d.GetProperty("board"); Keys(board, "model", "revision", "device", "package", "speedGrade", "carrier");
        foreach (var pair in new[] { ("model", "Colorlight i9"), ("revision", "V7.1"), ("device", "LFE5U-45F"), ("package", "CABGA381"), ("speedGrade", "6"), ("carrier", "UnmarkedBreakoutUnverified") })
            if (Text(board, pair.Item1) != pair.Item2) throw Error("BoardTarget", "/declaration/board/" + pair.Item1, "Exact selected device/package/speed/revision required.");
        var tool = d.GetProperty("tool"); Keys(tool, "profileHash", "os", "osVersion", "architecture", "databaseSha256");
        Hash(Text(tool, "profileHash")); Hash(Text(tool, "databaseSha256")); Is(tool, "os", "macOS"); Is(tool, "architecture", "arm64");
        string osVersion = Text(tool, "osVersion"); if (osVersion.Length is < 1 or > 32 || osVersion.Any(c => c != '.' && !char.IsAsciiDigit(c))) throw Error("BoardHost", "/declaration/tool/osVersion", "Explicit portable OS version required.");
        var sources = d.GetProperty("sources"); Keys(sources, "boardEvidenceHash", "selectionDecisionHash", "referenceIntentHash", "clockAssumptionsHash");
        foreach (var p in sources.EnumerateObject()) Hash(p.Value.GetString()!);
        foreach (var pin in Rows(d, "pins", 32))
        { Keys(pin, "name", "direction", "width", "role", "site", "bank", "ioStandard", "declaredVccioMv"); Name(Text(pin, "name")); Name(Text(pin, "site")); }
        var clock = d.GetProperty("clock"); Keys(clock, "id", "port", "sourceClockId", "periodPs", "setupUncertaintyPs", "holdUncertaintyPs", "sourceEvidence", "componentConditions");
        Is(clock, "id", "root"); Is(clock, "port", "clk"); Is(clock, "periodPs", "40000"); Is(clock, "sourceEvidence", "SourceDeclaredNominal"); Is(clock, "componentConditions", "Unavailable");
        if (clock.GetProperty("sourceClockId").ValueKind != JsonValueKind.Null || Rows(d, "generatedClocks", 8).Length != 0)
            throw Error("BoardGeneratedClock", "/declaration/generatedClocks", "Selected reference has one root and no generated clocks; other interfaces require separate qualification.");
        foreach (string n in new[] { "setupUncertaintyPs", "holdUncertaintyPs" })
            if (Number(Text(clock, n)) >= 20000) throw Error("BoardClockBudget", "/declaration/clock/" + n, "Explicit uncertainty must be less than half a root period.");
        Is(d, "resetPolicy", "NoExternalResetPowerUpInitializationRequiresM13Qualification");
        Is(d, "asynchronousPolicy", "LedAndUartTxObservationNoSynchronousReceiverClock");
        var programmer = d.GetProperty("programmer"); Keys(programmer, "driver", "cable", "transport", "detectedIdcode", "candidateMode", "identityEvidenceHash");
        Is(programmer, "driver", "openFPGALoader"); Is(programmer, "cable", "cmsisdap"); Is(programmer, "transport", "CMSIS-DAP-v1-HID");
        Is(programmer, "detectedIdcode", "0x41112043"); Is(programmer, "candidateMode", "VolatileSramRequiresSeparateAuthorization"); Hash(Text(programmer, "identityEvidenceHash"));
    }

    private static bool SameSite(JsonElement a, JsonElement b) => a.GetProperty("col").GetInt32() == b.GetProperty("col").GetInt32() &&
        a.GetProperty("row").GetInt32() == b.GetProperty("row").GetInt32() && Text(a, "pio") == Text(b, "pio");
    private static Dictionary<string, JsonElement> Index(JsonElement[] rows, string key, string location)
    {
        var map = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var row in rows) if (!map.TryAdd(Text(row, key), row)) throw Error("BoardDuplicate", location, "Repeated declared identity.");
        return map;
    }
    private static string Ns(string ps) => (Number(ps) / 1000m).ToString("0.######", CultureInfo.InvariantCulture);
    private static decimal Number(string value)
    {
        if (value.Length is < 1 or > 18 || !decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal n) || n < 0 || n.ToString("0.###", CultureInfo.InvariantCulture) != value)
            throw Error("BoardClockBudget", "/declaration/clock", "Canonical nonnegative picoseconds with at most three decimal places required.");
        return n;
    }
    private static void Limit(string s, int cap) { if (s is null || s.Length > cap || Utf8.GetByteCount(s) > cap) throw Error("BoardLimit", "/inputs", "Bounded UTF-8 inputs required."); }
    private static void Hash(string s) { if (s is null || s.Length != 64 || s.Any(c => !char.IsAsciiHexDigit(c) || char.IsAsciiLetterUpper(c))) throw Error("BoardHash", "/inputs", "Lowercase SHA-256 required."); }
    private static string Text(JsonElement e, string key) { string? s = e.GetProperty(key).GetString(); return s is not null && s.Length <= 256 ? s : throw Error("BoardShape", "/" + key, "Bounded string required."); }
    private static void Name(string s) { if (s.Length is < 1 or > 64 || !char.IsAsciiLetter(s[0]) || s.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_')) throw Error("BoardName", "/", "Portable scalar identifier required."); }
    private static void Is(JsonElement e, string key, string value) { if (Text(e, key) != value) throw Error("BoardDeclaration", "/declaration/" + key, "Selected profile declaration differs."); }
    private static void Enum(JsonElement e, string key, params string[] values) { if (!values.Contains(Text(e, key), StringComparer.Ordinal)) throw Error("BoardDeclaration", "/" + key, "Unsupported declaration."); }
    private static JsonElement[] Rows(JsonElement e, string key, int cap) { var a = e.GetProperty(key); if (a.ValueKind != JsonValueKind.Array || a.GetArrayLength() > cap) throw Error("BoardLimit", "/" + key, "Bounded array required."); return a.EnumerateArray().ToArray(); }
    private static void Keys(JsonElement e, params string[] keys) { if (e.ValueKind != JsonValueKind.Object || !e.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal).SetEquals(keys)) throw Error("BoardShape", "/", "Closed object fields required."); }
    private static Ecp5BoardException Error(string code, string location, string message) => new(code, location, message);
}
