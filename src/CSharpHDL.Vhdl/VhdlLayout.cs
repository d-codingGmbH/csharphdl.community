using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CSharpHDL.Protocol;

namespace CSharpHDL.Vhdl;

/// <summary>Passive profile-defined unit metadata, bound by the existing manifest's exact file hashes.</summary>
public static class VhdlLayout
{
    public const string ObservationPort = "chdl_observe";
    internal const string Marker = "-- chdl.layout ";
    internal static JsonElement Describe(VhdlExportPlan plan, int sources, int width) => plan.ExportEnvelope is not null ? VhdlResolvedLogicBackend.Describe(plan, sources, width) : plan.Wire.Schema == VhdlClockedWire.PlanSchema
        ? StructuredData(plan.EntityName, plan.AnalysisFiles, plan.Symbols.Count, sources, width, m30: true) : plan.Wire.Schema is "chdl.vhdl.plan.v4" or VhdlNativeWire.LargePlanSchema
        ? StructuredData(plan.EntityName, plan.AnalysisFiles, plan.Symbols.Count, sources, width, m17: true) : plan.Wire.Schema == "chdl.vhdl.plan.v3"
        ? StructuredData(plan.EntityName, plan.AnalysisFiles, plan.Symbols.Count, sources, width, true) : plan.AnalysisFiles.Count == 3
        ? StructuredData(plan.EntityName, plan.AnalysisFiles, plan.Symbols.Count, sources, width) : Data(plan.EntityName, plan.AnalysisFiles, plan.Symbols.Count, sources, width);
    private static JsonElement Data(string entity, IEnumerable<string> files, int symbols, int sources, int width) => CanonicalJson.Parse(JsonSerializer.Serialize(new
    {
        profile = VhdlWire.Profile, layout = "fully-expanded-specialized-flattened", sourceGenerateOrigin = "Unavailable", parameterPreserving = false,
        entity, architecture = "rtl", library = "chdl_work", analysisOrder = files,
        units = new[] { new { file = "rtl/chdl_rules.vhd", name = "chdl_rules", kind = "Package" }, new { file = "rtl/chdl_rules.vhd", name = "chdl_rules", kind = "PackageBody" }, new { file = "rtl/" + entity + ".vhd", name = entity, kind = "Entity" }, new { file = "rtl/" + entity + ".vhd", name = "rtl", kind = "Architecture" } },
        libraries = new[] { "std", "ieee", "chdl_work" }, standardPackages = new[] { "std.standard:2008", "ieee.std_logic_1164:2008", "ieee.numeric_std:2008" },
        helperVersion = VhdlHelpers.Version, helperHash = VhdlHelpers.File.Hash, observationPort = ObservationPort, observationWidth = width, completeSymbols = symbols, completeSources = sources
    }));
    public static JsonElement Inspect(VhdlEmission emission)
    {
        ArgumentNullException.ThrowIfNull(emission);
        if (emission.Map.Schema is VhdlResolvedLogicWire.MapSchema or VhdlCompositionWire.MapSchema or VhdlCompositionWire.LargeMapSchema) return VhdlResolvedLogicBackend.Inspect(emission);
        if (emission.Map.Schema == VhdlClockedWire.MapSchema) return InspectM15(emission, m30: true);
        if (VhdlNativeWire.IsMap(emission.Map.Schema)) return InspectM15(emission, m17: true);
        if (emission.Map.Schema == "chdl.vhdl.map.v3") return InspectM15(emission, true);
        if (emission.Map.Schema == "chdl.vhdl.map.v2") return InspectM15(emission);
        var helper = emission.Files.SingleOrDefault(f => f.Path == VhdlHelpers.File.Path);
        var roots = emission.Files.Where(f => f.Path != VhdlHelpers.File.Path).ToArray();
        if (helper is null || helper.Hash != VhdlHelpers.File.Hash || roots.Length != 1 || !roots[0].Path.StartsWith("rtl/m_", StringComparison.Ordinal)) throw new VhdlContractException("UnitClosure", "The fixed VHDL profile requires the exact helper and one specialized root.", VhdlStatus.IntegrityMismatch);
        string text = Encoding.UTF8.GetString(roots[0].GetBytes());
        var lines = text.Split('\n').Where(l => l.StartsWith(Marker, StringComparison.Ordinal)).ToArray();
        if (lines.Length != 1) throw new VhdlContractException("UnitClosure", "Exact passive unit-layout commitment required.", VhdlStatus.IntegrityMismatch);
        var value = CanonicalJson.Parse(lines[0][Marker.Length..], 65536);
        string entity = roots[0].Path[4..^4];
        int symbols = (VhdlNativeWire.IsMap(emission.Map.Schema)?emission.Map.Data.GetProperty("elements"):emission.Map.Data.GetProperty("mappings")).EnumerateArray().Select(m => m.GetProperty("elementId").GetString()).Distinct(StringComparer.Ordinal).Count() + emission.Map.Data.GetProperty("instances").GetArrayLength();
        int width = (VhdlNativeWire.IsMap(emission.Map.Schema)?emission.Map.Data.GetProperty("elements"):emission.Map.Data.GetProperty("mappings")).EnumerateArray().Where(m => m.GetProperty("kind").GetString() == "Storage").DistinctBy(m => m.GetProperty("elementId").GetString()).Sum(m => m.GetProperty("type").GetProperty("width").GetInt32());
        var expected = Data(entity, new[] { VhdlHelpers.File.Path, roots[0].Path }, symbols, emission.Map.Data.GetProperty("sources").GetArrayLength(), width);
        if (CanonicalJson.Canonical(value) != CanonicalJson.Canonical(expected)) throw new VhdlContractException("UnitClosure", "Unit order/context/counts differ from the exact profile and map.", VhdlStatus.IntegrityMismatch);
        return value;
    }
    private static JsonElement StructuredData(string entity, IEnumerable<string> files, int symbols, int sources, int width, bool m16 = false, bool m17 = false, bool m30 = false) => JsonSerializer.SerializeToElement(new
    {
        profile = m30 ? VhdlClockedWire.Profile : m17 ? VhdlNativeWire.Profile : m16 ? VhdlMemoryWire.Profile : VhdlStructuredWire.Profile, layout = "fully-expanded-specialized-flattened", sourceGenerateOrigin = "Available", parameterPreserving = false,
        entity, architecture = "rtl", library = "chdl_work", analysisOrder = files,
        units = new[] { new { file = VhdlHelpers.File.Path, name = "chdl_rules", kind = "Package" }, new { file = VhdlHelpers.File.Path, name = "chdl_rules", kind = "PackageBody" },
            new { file = VhdlStructuredHelpers.File.Path, name = "chdl_m15_rules", kind = "Package" }, new { file = VhdlStructuredHelpers.File.Path, name = "chdl_m15_rules", kind = "PackageBody" },
            new { file = "rtl/" + entity + ".vhd", name = entity, kind = "Entity" }, new { file = "rtl/" + entity + ".vhd", name = "rtl", kind = "Architecture" } },
        libraries = new[] { "std", "ieee", "chdl_work" }, standardPackages = new[] { "std.standard:2008", "ieee.std_logic_1164:2008", "ieee.numeric_std:2008" },
        contextClauses = new[] { "library ieee;", "use ieee.std_logic_1164.all;", "use ieee.numeric_std.all;", "use work.chdl_rules.all;", "use work.chdl_m15_rules.all;" },
        helperVersion = VhdlHelpers.Version, helperHash = VhdlHelpers.File.Hash, m15HelperVersion = VhdlStructuredHelpers.Version, m15HelperHash = VhdlStructuredHelpers.File.Hash,
        observationPort = ObservationPort, observationWidth = width, completeSymbols = symbols, completeSources = sources
    });
    private static JsonElement InspectM15(VhdlEmission emission, bool m16 = false, bool m17 = false, bool m30 = false)
    {
        if (emission.Manifest.Schema != (m30 ? VhdlClockedWire.ManifestSchema : m17 ? (emission.Map.Schema == VhdlNativeWire.LargeMapSchema ? VhdlNativeWire.LargeManifestSchema : "chdl.vhdl.manifest.v4") : m16 ? "chdl.vhdl.manifest.v3" : "chdl.vhdl.manifest.v2")) throw new VhdlContractException("UnitClosure", "Mixed VHDL unit contracts are not admitted.", VhdlStatus.IntegrityMismatch);
        var helper = emission.Files.SingleOrDefault(f => f.Path == VhdlHelpers.File.Path);
        var m15Helper = emission.Files.SingleOrDefault(f => f.Path == VhdlStructuredHelpers.File.Path);
        var roots = emission.Files.Where(f => f.Path != VhdlHelpers.File.Path && f.Path != VhdlStructuredHelpers.File.Path).ToArray();
        if (emission.Files.Count != 3 || helper is null || helper.Hash != VhdlHelpers.File.Hash || m15Helper is null || m15Helper.Hash != VhdlStructuredHelpers.File.Hash || roots.Length != 1 || !roots[0].Path.StartsWith("rtl/m_", StringComparison.Ordinal))
            throw new VhdlContractException("UnitClosure", "The exact old/new helper packages and one specialized root are required.", VhdlStatus.IntegrityMismatch);
        string text = Encoding.UTF8.GetString(roots[0].GetBytes()); var allLines = text.Split('\n');
        var lines = allLines.Where(l => l.StartsWith(Marker, StringComparison.Ordinal)).ToArray();
        if (lines.Length != 1) throw new VhdlContractException("UnitClosure", "One exact passive M15 layout commitment is required.", VhdlStatus.IntegrityMismatch);
        var value = CanonicalJson.Parse(lines[0][Marker.Length..], 65536); string entity = roots[0].Path[4..^4];
        int symbols = (VhdlNativeWire.IsMap(emission.Map.Schema)?emission.Map.Data.GetProperty("elements"):emission.Map.Data.GetProperty("mappings")).EnumerateArray().Select(m => m.GetProperty("elementId").GetString()).Distinct(StringComparer.Ordinal).Count() + emission.Map.Data.GetProperty("instances").GetArrayLength();
        int width = (VhdlNativeWire.IsMap(emission.Map.Schema)?emission.Map.Data.GetProperty("elements"):emission.Map.Data.GetProperty("mappings")).EnumerateArray().Where(m => m.GetProperty("kind").GetString() == "Storage").DistinctBy(m => m.GetProperty("elementId").GetString()).Sum(m => m.GetProperty("type").GetProperty("width").GetInt32());
        var expected = StructuredData(entity, new[] { helper.Path, m15Helper.Path, roots[0].Path }, symbols, emission.Map.Data.GetProperty("sources").GetArrayLength(), width, m16, m17, m30);
        if (CanonicalJson.Canonical(value) != CanonicalJson.Canonical(expected) ||
            allLines.Count(l => l == "use work.chdl_rules.all;") != 2 || allLines.Count(l => l == "use work.chdl_m15_rules.all;") != 2 ||
            allLines.Count(l => Regex.IsMatch(l, "^entity [a-z][a-z0-9_]* is$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)) != 1 ||
            allLines.Count(l => Regex.IsMatch(l, "^architecture [a-z][a-z0-9_]* of [a-z][a-z0-9_]* is$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)) != 1 ||
            !allLines.Contains("entity " + entity + " is", StringComparer.Ordinal) || !allLines.Contains("architecture rtl of " + entity + " is", StringComparer.Ordinal))
            throw new VhdlContractException("UnitClosure", "Actual imports, units or passive layout differ from the exact M15 profile.", VhdlStatus.IntegrityMismatch);
        return value;
    }
}
