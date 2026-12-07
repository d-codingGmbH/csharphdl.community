using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CSharpHDL.Protocol;

namespace CSharpHDL.Eda;

public sealed record Ecp5TimingTarget(string Device, string Package, string SpeedGrade);
public sealed record Ecp5TimingClock(string Id, string Port, string PeriodPs, string SetupUncertaintyPs,
    string HoldUncertaintyPs, string AssumptionsHash);
public sealed record Ecp5TimingPort(string Name, string Direction, string Role, string RequirementId,
    string? MinimumPs, string? MaximumPs, string? RationaleHash);
public sealed record Ecp5TimingContext(string SourceHash, string ModelHash, string GoalHash, string ConstraintsHash,
    string ToolProfileHash, string DatabaseHash, string StageHash, string AdapterHash, string BoardBindingHash,
    string TopModule, Ecp5TimingTarget Target, Ecp5TimingClock Clock, IReadOnlyList<Ecp5TimingPort> Ports);
public sealed record Ecp5TimingInput(string Version, Ecp5TimingContext Context, string NetlistJson, string Sdf, string CellDatabaseJson);
public sealed record Ecp5TimingExpected(string ContextHash, string NetlistHash, string SdfHash, string DatabaseHash);

public sealed class Ecp5TimingException(string code, string location, string message) : Exception(message)
{
    public string Code { get; } = code;
    public string Location { get; } = location;
}

/// <summary>Separate provisional family. Content integrity never attests a board, source clock or tool profile.</summary>
public static class Ecp5TimingWire
{
    public const string InputVersion = "chdl.eda.ecp5-timing-input.v1";
    public const string ModelVersion = "chdl.eda.ecp5-timing-model.v1";
    public const string Profile = "ecp5-45f-bg381-speed6-routed-v1";
    public const int MaxNativeBytes = 4 * 1024 * 1024;
    public const int MaxModelBytes = 1024 * 1024;
    public const int MaxCells = 4096;
    public const int MaxGraphItems = 65536;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static string ContextIdentity(Ecp5TimingContext context) => CanonicalJson.Hash(ContextSnapshot(context));
    public static string HashText(string value) => Convert.ToHexString(SHA256.HashData(Utf8.GetBytes(value))).ToLowerInvariant();
    internal static JsonElement ContextSnapshot(Ecp5TimingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Target is null || context.Clock is null || context.Ports is null || context.Ports.Count is < 1 or > 32)
            throw Error("ContextLimit", "/context", "Bounded complete context required.");
        var ports = context.Ports.Take(33).ToArray();
        if (ports.Length != context.Ports.Count || ports.Any(p => p is null)) throw Error("ContextLimit", "/context/ports", "Stable bounded inventory required.");
        string?[] texts = [context.SourceHash, context.ModelHash, context.GoalHash, context.ConstraintsHash, context.ToolProfileHash,
            context.DatabaseHash, context.StageHash, context.AdapterHash, context.BoardBindingHash, context.TopModule,
            context.Target.Device, context.Target.Package, context.Target.SpeedGrade, context.Clock.Id, context.Clock.Port,
            context.Clock.PeriodPs, context.Clock.SetupUncertaintyPs, context.Clock.HoldUncertaintyPs, context.Clock.AssumptionsHash];
        if (texts.Any(x => x is null || x.Length > 256) || ports.Any(p => new[] { p.Name, p.Direction, p.Role, p.RequirementId }.Any(x => x is null || x.Length > 256) || new[] { p.MinimumPs, p.MaximumPs, p.RationaleHash }.Any(x => x?.Length > 256)))
            throw Error("ContextLimit", "/context", "Bounded context strings required.");
        var snapshot = context with { Ports = ports };
        return CanonicalJson.Parse(JsonSerializer.Serialize(new { version = InputVersion, profile = Profile, context = snapshot }, JsonOptions), 131072);
    }

    internal static EdaDocument Create(object value)
    {
        var payload = CanonicalJson.Parse(JsonSerializer.Serialize(value), MaxModelBytes - 200);
        return Parse(CanonicalJson.Seal(payload).GetRawText());
    }

    public static EdaDocument Parse(string json)
    {
        try { return ParseCore(json); }
        catch (Ecp5TimingException) { throw; }
        catch (Exception e) when (e is ProtocolContractException or JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException or ArgumentException)
        { throw Error("ModelShape", "/", "Malformed, excessive or integrity-invalid provisional model."); }
    }

    private static EdaDocument ParseCore(string json)
    {
        var root = CanonicalJson.Parse(json, MaxModelBytes);
        Keys(root, "schema", "profile", "context", "contextHash", "inputHashes", "files", "inventory", "bounds",
            "qualified", "startAllowed", "toolLaunches", "unqualifiedReasons", "recordIntegrity");
        if (Text(root, "schema") != ModelVersion || Text(root, "profile") != Profile)
            throw Error("ModelVersion", "/schema", "Separate ECP5 routed model v1 required.");
        if (root.GetProperty("qualified").ValueKind != JsonValueKind.False || root.GetProperty("startAllowed").ValueKind != JsonValueKind.False ||
            root.GetProperty("toolLaunches").GetInt32() != 0)
            throw Error("ModelAuthority", "/qualified", "Provisional model parsing grants no qualification or execution authority.");
        Keys(root.GetProperty("recordIntegrity"), "algorithm", "payloadHash");
        CanonicalJson.VerifyIntegrity(root);
        Keys(root.GetProperty("context"), "version", "profile", "context");
        if (Text(root.GetProperty("context"), "version") != InputVersion || Text(root.GetProperty("context"), "profile") != Profile ||
            Text(root, "contextHash") != CanonicalJson.Hash(root.GetProperty("context")))
            throw Error("ModelContext", "/contextHash", "Complete context identity differs.");
        CheckContextShape(root.GetProperty("context").GetProperty("context"));
        var hashes = root.GetProperty("inputHashes"); Keys(hashes, "netlist", "sdf", "database");
        foreach (var field in hashes.EnumerateObject()) CheckHash(field.Value.GetString()!, "/inputHashes");
        var files = Array(root, "files", 4);
        string[] expectedNames = ["mapped.v", "mapped.lib", "mapped.sdf", "mapped.sdc"];
        if (files.Length != 4 || !files.Select(x => Text(x, "name")).SequenceEqual(expectedNames))
            throw Error("ModelFiles", "/files", "Exact ordered derivative file set required.");
        foreach (var file in files)
        {
            Keys(file, "name", "content", "sha256", "bytes");
            string content = file.GetProperty("content").GetString() ?? throw Error("ModelFiles", "/files", "Text content required.");
            if (HashText(content) != Text(file, "sha256") || Utf8.GetByteCount(content) != file.GetProperty("bytes").GetInt32())
                throw Error("ModelFiles", "/files", "Derivative content identity differs.");
        }
        var inventory = root.GetProperty("inventory"); Keys(inventory, "cells", "ports", "arcs", "checks", "registers", "endpoints");
        foreach (var cell in Array(inventory, "cells", MaxCells))
        { Keys(cell, "id", "sourceName", "kind", "mode", "parametersHash"); Strings(cell); CheckHash(Text(cell, "parametersHash"), "/inventory/cells"); }
        foreach (var port in Array(inventory, "ports", MaxGraphItems))
        { Keys(port, "id", "cellId", "name", "direction", "bit"); Strings(port); }
        foreach (var arc in Array(inventory, "arcs", MaxGraphItems))
        { Keys(arc, "id", "from", "to", "minimumPs", "maximumPs", "origin"); Strings(arc); if (Number(Text(arc, "minimumPs")) > Number(Text(arc, "maximumPs"))) throw Error("ModelRange", "/arcs", "Ordered range required."); }
        foreach (var check in Array(inventory, "checks", MaxGraphItems))
        { Keys(check, "id", "signal", "clock", "setupPs", "holdPs"); Strings(check); Number(Text(check, "setupPs")); Number(Text(check, "holdPs")); }
        foreach (var register in Array(inventory, "registers", MaxCells))
        { Keys(register, "cellId", "output", "clock", "minimumPs", "maximumPs"); Strings(register); if (Number(Text(register, "minimumPs")) > Number(Text(register, "maximumPs"))) throw Error("ModelRange", "/registers", "Ordered range required."); }
        foreach (var endpoint in Array(inventory, "endpoints", MaxGraphItems))
        { Keys(endpoint, "id", "role", "disposition", "requirementId", "rationaleHash"); foreach (var p in endpoint.EnumerateObject().Where(x => x.Name != "rationaleHash")) StringValue(p.Value); if (endpoint.GetProperty("rationaleHash").ValueKind != JsonValueKind.Null) CheckHash(Text(endpoint, "rationaleHash"), "/endpoints"); }
        foreach (var bound in Array(root, "bounds", MaxGraphItems))
        { Keys(bound, "endpoint", "setupSlackPs", "holdSlackPs"); Number(Text(bound, "setupSlackPs"), true); Number(Text(bound, "holdSlackPs"), true); }
        string[] reasons = ["physical-clock-unverified", "characterization-unverified", "board-unverified", "full-reference-unverified"];
        if (!Array(root, "unqualifiedReasons", 4).Select(x => x.GetString()).SequenceEqual(reasons))
            throw Error("ModelAuthority", "/unqualifiedReasons", "Every original physical qualification gate stays explicit.");
        return new EdaDocument(root);
    }

    internal static void CheckContextShape(JsonElement c)
    {
        Keys(c, "sourceHash", "modelHash", "goalHash", "constraintsHash", "toolProfileHash", "databaseHash", "stageHash",
            "adapterHash", "boardBindingHash", "topModule", "target", "clock", "ports");
        foreach (var name in new[] { "sourceHash", "modelHash", "goalHash", "constraintsHash", "toolProfileHash", "databaseHash", "stageHash", "adapterHash", "boardBindingHash" }) CheckHash(Text(c, name), "/context/" + name);
        Keys(c.GetProperty("target"), "device", "package", "speedGrade");
        Keys(c.GetProperty("clock"), "id", "port", "periodPs", "setupUncertaintyPs", "holdUncertaintyPs", "assumptionsHash");
        CheckHash(Text(c.GetProperty("clock"), "assumptionsHash"), "/context/clock/assumptionsHash");
        foreach (var p in Array(c, "ports", 32)) Keys(p, "name", "direction", "role", "requirementId", "minimumPs", "maximumPs", "rationaleHash");
    }

    internal static decimal Number(string value, bool signed = false)
    {
        if (value.Length is < 1 or > 24 || !decimal.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out decimal n) || (!signed && n < 0) || Math.Abs(n) > 1_000_000_000_000_000m || Format(n) != value)
            throw Error("TimingNumber", "/time", "Finite canonical picosecond decimal required, with at most six fractional digits.");
        return n;
    }
    internal static string Format(decimal value) => value.ToString("0.######", CultureInfo.InvariantCulture);
    private static void Strings(JsonElement e) { foreach (var p in e.EnumerateObject()) StringValue(p.Value); }
    private static string StringValue(JsonElement value) => value.ValueKind == JsonValueKind.String && value.GetString()!.Length <= 1024 ? value.GetString()! : throw Error("ModelShape", "/", "Bounded string required.");
    internal static string Text(JsonElement e, string key) => StringValue(e.GetProperty(key));
    internal static JsonElement[] Array(JsonElement e, string key, int cap)
    {
        var list = e.GetProperty(key);
        if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > cap) throw Error("ModelLimit", "/" + key, "Bounded array required.");
        return list.EnumerateArray().ToArray();
    }
    internal static void Keys(JsonElement e, params string[] keys)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.EnumerateObject().Select(x => x.Name).ToHashSet(StringComparer.Ordinal).SetEquals(keys))
            throw Error("ModelShape", "/", "Closed object fields required.");
    }
    internal static void CheckHash(string value, string location)
    {
        if (value is null || value.Length != 64 || value.Any(c => !char.IsAsciiHexDigit(c) || char.IsAsciiLetterUpper(c))) throw Error("ModelHash", location, "Lowercase SHA-256 identity required.");
    }
    internal static Ecp5TimingException Error(string code, string location, string message) => new(code, location, message);
}
