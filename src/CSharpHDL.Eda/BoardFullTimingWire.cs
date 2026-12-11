// Additive R1 kernel derived from Ecp5PhysicalTimingWire.cs SHA256 de4d67651f0c0f9497b42905fecebc25c740412cc7c9e69b4bc712832179793e.
// Historical source/schema/caps remain unchanged. New policy selects this family.
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CSharpHDL.Protocol;

namespace CSharpHDL.Eda;

public sealed class BoardFullTimingException(string code,string location,string message):Exception(message)
{public string Code{get;}=code;public string Location{get;}=location;}

/// <summary>Separate provisional family. Content integrity never attests a board, source clock or tool profile.</summary>
public static class BoardFullTimingWire
{
    public const string InputVersion = "chdl.eda.r1-full-timing-input.v1";
    public const string ModelVersion = "chdl.eda.r1-full-timing-model.v1";
    public const string Profile = "m17-r1-full-routed-timing-v1";
    public const int MaxNativeBytes = 4 * 1024 * 1024;
    public const int MaxModelBytes = 16 * 1024 * 1024;
    public const int MaxCells = 4096;
    public const int MaxGraphItems = 65536;
    public const string LargeInputVersion = "chdl.eda.r1-full-timing-input.v2";
    public const string LargeModelVersion = "chdl.eda.r1-full-timing-model.v2";
    public const string LargeProfile = "m17-r1-full-routed-timing-large-v2";
    public const int LargeNativeBytes = 96 * 1024 * 1024;
    public const int LargeModelBytes = 192 * 1024 * 1024;
    public const int LargeCells = 65536;
    public const int LargeGraphItems = 524288;
    internal sealed record Envelope(string Input, string Model, string Profile, int NativeBytes, int ModelBytes,
        int Cells, int GraphItems, int SdfTokens, int Endpoints, int CoverageBytes, bool Large);
    internal static readonly Envelope Legacy = new(InputVersion, ModelVersion, Profile, MaxNativeBytes, MaxModelBytes,
        MaxCells, MaxGraphItems, 200000, 8192, 16 * 1024 * 1024, false);
    internal static readonly Envelope Large = new(LargeInputVersion, LargeModelVersion, LargeProfile, LargeNativeBytes, LargeModelBytes,
        LargeCells, LargeGraphItems, 8000000, 196608, 96 * 1024 * 1024, true);

    internal static Envelope ForInput(string version) => version switch
    {
        InputVersion => Legacy,
        LargeInputVersion => Large,
        _ => throw Error("InputVersion", "/version", "A registered R1 routed timing envelope is required.")
    };

    internal static Envelope ForModel(string schema) => schema switch
    {
        ModelVersion => Legacy,
        LargeModelVersion => Large,
        _ => throw Error("ModelVersion", "/schema", "A registered R1 routed timing model is required.")
    };
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static string ContextIdentity(Ecp5TimingContext context) => CanonicalJson.Hash(ContextSnapshot(context));
    public static string ContextIdentity(Ecp5TimingContext context, string inputVersion) => CanonicalJson.Hash(ContextSnapshot(context, ForInput(inputVersion)));
    public static string HashText(string value) => Convert.ToHexString(SHA256.HashData(Utf8.GetBytes(value))).ToLowerInvariant();
    internal static JsonElement ContextSnapshot(Ecp5TimingContext context) => ContextSnapshot(context, Legacy);
    internal static JsonElement ContextSnapshot(Ecp5TimingContext context, Envelope envelope)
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
        return CanonicalJson.Parse(JsonSerializer.Serialize(new { version = envelope.Input, profile = envelope.Profile, context = snapshot }, JsonOptions), 131072);
    }

    internal static EdaDocument Create(object value, Envelope envelope, CancellationToken token)
    {
        if (envelope.Large)
        {
            try { return ParseCore(Ecp5PhysicalTimingWire.SealLarge(value, envelope.ModelBytes, token), envelope, token); }
            catch (Ecp5PhysicalTimingException error) { throw Error(error.Code, error.Location, error.Message); }
        }
        var payload = CanonicalJson.Parse(BoardEdaJson.Serialize(value,MaxModelBytes - 200), MaxModelBytes - 200);
        return Parse(BoardEdaJson.Seal(payload,MaxModelBytes).GetRawText());
    }

    public static EdaDocument Parse(string json)
    {
        try { return ParseCore(Read(json, Legacy), Legacy, CancellationToken.None); }
        catch (BoardFullTimingException) { throw; }
        catch (Exception e) when (e is ProtocolContractException or JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException or ArgumentException)
        { throw Error("ModelShape", "/", "Malformed, excessive or integrity-invalid provisional model."); }
    }

    public static EdaDocument ParseLarge(ReadOnlyMemory<byte> utf8, CancellationToken token = default)
    {
        if (utf8.Length > LargeModelBytes) throw Error("ModelLimit", "/", "Expanded R1 raw model exceeds its envelope.");
        try { return ParseCore(CanonicalJson.Parse(utf8, LargeModelBytes, token), Large, token); }
        catch (BoardFullTimingException) { throw; }
        catch (Exception error) when (error is ProtocolContractException or JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException or ArgumentException)
        { throw Error("ModelShape", "/", "Malformed or integrity-invalid expanded R1 timing model."); }
    }

    private static JsonElement Read(string json, Envelope envelope)
    {
        if (json is null || json.Length > envelope.ModelBytes || Utf8.GetByteCount(json) > envelope.ModelBytes)
            throw Error("ModelLimit", "/", "R1 raw model exceeds its envelope.");
        return CanonicalJson.Parse(json, envelope.ModelBytes);
    }

    internal static EdaDocument ParseCore(JsonElement root, Envelope envelope, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (envelope.Large)
        {
            if (CanonicalJson.CountCanonicalUtf8(root, token) > envelope.ModelBytes)
                throw Error("ModelLimit", "/", "Expanded R1 model exceeds its canonical envelope.");
        }
        else _ = BoardEdaJson.Canonical(root, MaxModelBytes);
        Keys(root, "schema", "profile", "context", "contextHash", "inputHashes", "files", "inventory", "bounds",
            "qualified", "startAllowed", "toolLaunches", "unqualifiedReasons", "recordIntegrity");
        if (Text(root, "schema") != envelope.Model || Text(root, "profile") != envelope.Profile)
            throw Error("ModelVersion", "/schema", "The model must match its selected R1 routed timing envelope.");
        if (root.GetProperty("qualified").ValueKind != JsonValueKind.False || root.GetProperty("startAllowed").ValueKind != JsonValueKind.False ||
            root.GetProperty("toolLaunches").GetInt32() != 0)
            throw Error("ModelAuthority", "/qualified", "Provisional model parsing grants no qualification or execution authority.");
        Keys(root.GetProperty("recordIntegrity"), "algorithm", "payloadHash");
        CanonicalJson.VerifyIntegrity(root, token);
        Keys(root.GetProperty("context"), "version", "profile", "context");
        if (Text(root.GetProperty("context"), "version") != envelope.Input || Text(root.GetProperty("context"), "profile") != envelope.Profile ||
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
        var inventory = root.GetProperty("inventory"); Keys(inventory, "cells", "ports", "arcs", "checks", "registers", "endpoints", "controls", "staticData");
        foreach (var cell in Array(inventory, "cells", envelope.Cells))
        { Keys(cell, "id", "sourceName", "kind", "mode", "parametersHash"); Strings(cell); CheckHash(Text(cell, "parametersHash"), "/inventory/cells"); }
        foreach (var port in Array(inventory, "ports", envelope.GraphItems))
        { Keys(port, "id", "cellId", "name", "direction", "bit"); Strings(port); }
        foreach (var arc in Array(inventory, "arcs", envelope.GraphItems))
        { Keys(arc, "id", "from", "to", "minimumPs", "maximumPs", "origin"); Strings(arc); if (Number(Text(arc, "minimumPs")) > Number(Text(arc, "maximumPs"))) throw Error("ModelRange", "/arcs", "Ordered range required."); }
        foreach (var check in Array(inventory, "checks", envelope.GraphItems))
        { Keys(check, "id", "signal", "clock", "setupPs", "holdPs", "role"); Strings(check); Number(Text(check, "setupPs")); Number(Text(check, "holdPs")); }
        foreach (var register in Array(inventory, "registers", envelope.Cells))
        { Keys(register, "cellId", "output", "clock", "minimumPs", "maximumPs"); Strings(register); if (Number(Text(register, "minimumPs")) > Number(Text(register, "maximumPs"))) throw Error("ModelRange", "/registers", "Ordered range required."); }
        foreach (var endpoint in Array(inventory, "endpoints", envelope.GraphItems))
        { Keys(endpoint, "id", "role", "disposition", "requirementId", "rationaleHash"); foreach (var p in endpoint.EnumerateObject().Where(x => x.Name != "rationaleHash")) StringValue(p.Value); if (endpoint.GetProperty("rationaleHash").ValueKind != JsonValueKind.Null) CheckHash(Text(endpoint, "rationaleHash"), "/endpoints"); }
        foreach(var control in Array(inventory,"controls",envelope.GraphItems))
        {Keys(control,"id","role","disposition","rationale");Strings(control);if(Text(control,"role") is not("RegisterEnable" or "SynchronousReset")||Text(control,"disposition") is not("Constrained" or "NotApplicable"))throw Error("ControlShape","/controls","Explicit current-mode control applicability required.");}
        foreach(var proof in Array(inventory,"staticData",envelope.Cells))
        {Keys(proof,"id","driverId","driverSourceName","driverKind","value","bit");Strings(proof);if(Text(proof,"driverKind") is not("GND" or "VCC")||Text(proof,"value")!=(Text(proof,"driverKind")=="VCC"?"1":"0"))throw Error("StaticDataShape","/staticData","Only direct native constant data drivers are represented.");}
        foreach (var bound in Array(root, "bounds", envelope.GraphItems))
        { Keys(bound, "endpoint", "setupSlackPs", "holdSlackPs"); Number(Text(bound, "setupSlackPs"), true); Number(Text(bound, "holdSlackPs"), true); }
        string[] reasons = ["physical-clock-unverified", "characterization-unverified", "board-unverified", "physical-powerup-unverified"];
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
    internal static BoardFullTimingException Error(string code, string location, string message) => new(code, location, message);
}
