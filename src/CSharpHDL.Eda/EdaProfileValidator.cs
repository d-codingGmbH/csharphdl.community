using System.Globalization;
using System.Numerics;
using System.Text.Json;
using CSharpHDL.Protocol;

namespace CSharpHDL.Eda;

/// <summary>Retained independent task authority; no defaults inferred from the candidate's own payload.</summary>
public sealed record EdaExpectedProfileContext(string DesignHash, string GoalHash, string BindingHash,
    string InventoryHash, string RequirementsHash, string AdapterHash);

/// <summary>Pure finite consistency/completeness checks over declared data, with no environment or physical effects.</summary>
public static class EdaProfileValidator
{
    public static EdaDocument Validate(EdaDocument binding, EdaDocument timing, EdaExpectedProfileContext expected)
    {
        if (binding.Schema != "chdl.eda.binding.v1" || timing.Schema != "chdl.eda.requirements.v1") throw new EdaContractException("ProfileKind", "Binding and requirement documents required.");
        if (new[] { expected.DesignHash, expected.GoalHash, expected.BindingHash, expected.InventoryHash, expected.RequirementsHash, expected.AdapterHash }.Any(x => x is null || x.Length != 64 || x.Any(c => !char.IsAsciiHexDigit(c) || char.IsUpper(c))))
            throw new EdaContractException("ExpectedProfileContext", "An independent complete canonical expected context is required.");
        return new Validation(binding, timing, expected).Run();
    }

    public static void ValidateReportForInputs(EdaDocument report, EdaDocument binding, EdaDocument timing, EdaExpectedProfileContext expected)
    {
        if (report.Schema != "chdl.eda.profile-report.v1" || report.Identity != Validate(binding, timing, expected).Identity)
            throw new EdaContractException("ProfileReportContext", "Report differs from the exact retained inputs, context and independently repeated validation.");
    }

    private sealed class Validation(EdaDocument binding, EdaDocument timing, EdaExpectedProfileContext expected)
    {
        private readonly JsonElement b = binding.Data, t = timing.Data;
        private readonly List<object> diagnostics = [];
        private readonly HashSet<string> resolvedPorts = new(StringComparer.Ordinal), resolvedEndpoints = new(StringComparer.Ordinal);
        private int diagnosticCount;
        private bool stale, unsupported;
        private void Add(string code, string location, string message)
        {
            diagnosticCount++;
            if (diagnostics.Count < 256) diagnostics.Add(new { code, location, message });
        }
        private Dictionary<string, JsonElement> Index(JsonElement rows, string field, string location)
        {
            var map = new Dictionary<string, JsonElement>(StringComparer.Ordinal); int index = 0;
            foreach (var row in rows.EnumerateArray())
            { if (!map.TryAdd(S(row, field), row)) Add("DuplicateIdentity", location + "/" + index + "/" + field, "Repeated declared identity."); index++; }
            return map;
        }
        private void Match(string actual, string wanted, string location)
        {
            if (actual != wanted) { stale = true; Add("StaleInput", location, "Input differs from the independently retained context."); }
        }
        public EdaDocument Run()
        {
            Match(S(b, "designHash"), expected.DesignHash, "/binding/designHash"); Match(S(t, "designHash"), expected.DesignHash, "/timing/designHash");
            Match(S(b, "goalHash"), expected.GoalHash, "/binding/goalHash"); Match(S(t, "goalHash"), expected.GoalHash, "/timing/goalHash");
            Match(binding.Identity, expected.BindingHash, "/binding"); Match(S(t, "bindingHash"), binding.Identity, "/timing/bindingHash");
            Match(S(t, "inventoryHash"), EdaProfileWire.InventoryHash(t), "/timing/inventoryHash"); Match(S(t, "inventoryHash"), expected.InventoryHash, "/timing/inventoryHash");
            Match(S(t, "requirementsHash"), CanonicalJson.Hash(t.GetProperty("requirements")), "/timing/requirementsHash"); Match(S(t, "requirementsHash"), expected.RequirementsHash, "/timing/requirementsHash");
            Match(S(t, "adapterHash"), expected.AdapterHash, "/timing/adapterHash");
            var ports = Bindings(); var clocks = Clocks(ports); Timing(ports, clocks);
            return EdaProfileWire.Create(new
            {
                schema = "chdl.eda.profile-report.v1", outcome = stale ? "StaleInput" : unsupported ? "Unsupported" : diagnosticCount == 0 ? "ValidProvisional" : "Invalid",
                bindingHash = binding.Identity, timingHash = timing.Identity, designHash = S(t, "designHash"), goalHash = S(t, "goalHash"),
                inventoryHash = S(t, "inventoryHash"), requirementsHash = S(t, "requirementsHash"), adapterHash = S(t, "adapterHash"),
                qualified = false, toolLaunches = 0, declaredPortCount = b.GetProperty("ports").GetArrayLength(), declaredEndpointCount = t.GetProperty("endpoints").GetArrayLength(),
                bindingCount = resolvedPorts.Count, endpointCount = resolvedEndpoints.Count,
                resolvedPorts = resolvedPorts.Order(StringComparer.Ordinal), resolvedEndpoints = resolvedEndpoints.Order(StringComparer.Ordinal),
                diagnostics, diagnosticCount, diagnosticsTruncated = diagnosticCount > diagnostics.Count
            });
        }
        private Dictionary<string, JsonElement> Bindings()
        {
            var board = b.GetProperty("board"); var package = b.GetProperty("package");
            foreach (var (key, name) in new[] { ("device", "device"), ("package", "name"), ("speedGrade", "speedGrade") })
                if (S(board, key) != S(package, name)) Add("PackageMismatch", "/binding/package/" + name, "Declared board and package device/package/speed do not match.");
            var sites = Index(package.GetProperty("sites"), "id", "/binding/package/sites");
            var banks = Index(b.GetProperty("banks"), "id", "/binding/banks");
            var ports = Index(b.GetProperty("ports"), "id", "/binding/ports");
            var bindings = Index(b.GetProperty("bindings"), "portId", "/binding/bindings");
            var assignedSites = new HashSet<string>(StringComparer.Ordinal); int index = 0;
            foreach (var bank in b.GetProperty("banks").EnumerateArray())
            {
                var standards = bank.GetProperty("standards").EnumerateArray().Select(x => x.GetString()!).ToArray();
                if (standards.Distinct().Count() != standards.Length) Add("DuplicateStandard", "/binding/banks/" + index + "/standards", "Repeated electrical standard.");
                foreach (string standard in standards)
                    if (Voltage(standard) != bank.GetProperty("voltageMv").GetInt32()) Add("BankVoltage", "/binding/banks/" + index + "/voltageMv", "Declared electrical standard is incompatible with bank supply.");
                index++;
            }
            index = 0;
            foreach (var site in package.GetProperty("sites").EnumerateArray())
            {
                if (!banks.ContainsKey(S(site, "bank"))) Add("UnknownBank", "/binding/package/sites/" + index + "/bank", "Package site names an undeclared bank.");
                var directions = site.GetProperty("directions").EnumerateArray().Select(x => x.GetString()).ToArray();
                if (directions.Distinct().Count() != directions.Length) Add("DuplicateDirection", "/binding/package/sites/" + index + "/directions", "Repeated site direction.");
                index++;
            }
            index = 0;
            foreach (var row in b.GetProperty("bindings").EnumerateArray())
            {
                string at = "/binding/bindings/" + index; index++; int before = diagnosticCount;
                if (!ports.TryGetValue(S(row, "portId"), out var port)) { Add("UnknownPort", at + "/portId", "Binding does not resolve a declared scalar top port."); continue; }
                if (!sites.TryGetValue(S(row, "siteId"), out var site)) { Add("InvalidSite", at + "/siteId", "Binding does not resolve a declared package site."); continue; }
                if (!assignedSites.Add(S(row, "siteId"))) Add("DuplicateSite", at + "/siteId", "A package site cannot bind multiple ports.");
                if (!site.GetProperty("directions").EnumerateArray().Any(x => x.GetString() == S(port, "direction"))) Add("Direction", at, "Port direction is not supported by the declared package site.");
                if (!banks.TryGetValue(S(site, "bank"), out var bank)) { Add("UnknownBank", at + "/siteId", "Bound site has no declared bank."); continue; }
                string standard = S(row, "standard");
                if (Voltage(standard) != bank.GetProperty("voltageMv").GetInt32() || !bank.GetProperty("standards").EnumerateArray().Any(x => x.GetString() == standard)) Add("ElectricalMismatch", at + "/standard", "Binding standard and declared bank voltage/capability differ.");
                string role = S(port, "role"), direction = S(port, "direction");
                if (role is "Clock" or "AsyncInput" && direction != "Input" || role == "AsyncObservation" && direction != "Output") Add("PortRole", at + "/portId", "Port direction is incompatible with its declared role.");
                if (role == "Clock" && !site.GetProperty("clockCapable").GetBoolean()) Add("ClockSite", at + "/siteId", "Root clock requires a declared clock-capable input site.");
                if (before == diagnosticCount) resolvedPorts.Add(S(row, "portId"));
            }
            foreach (var port in ports)
                if (!bindings.ContainsKey(port.Key)) Add("MissingBinding", "/binding/ports/" + port.Key, "Top port has no explicit package binding.");
            return ports;
        }
        private Dictionary<string, JsonElement> Clocks(Dictionary<string, JsonElement> ports)
        {
            var clocks = Index(b.GetProperty("clocks"), "id", "/binding/clocks");
            var rootPorts = new HashSet<string>(StringComparer.Ordinal); int index = 0;
            foreach (var c in b.GetProperty("clocks").EnumerateArray())
            {
                string at = "/binding/clocks/" + index; index++;
                if (!Number(c, "periodPs", false, at, out var period) || !Number(c, "uncertaintyPs", false, at, out var uncertainty)) continue;
                if (period <= 0 || uncertainty * 2 >= period) Add("ClockBudget", at, "Clock period must be positive and uncertainty less than half a cycle.");
                int multiply = c.GetProperty("multiply").GetInt32(), divide = c.GetProperty("divide").GetInt32();
                if (S(c, "kind") == "Root")
                {
                    string? portId = N(c, "portId");
                    if (portId is null || !ports.TryGetValue(portId, out var port) || S(port, "role") != "Clock" || N(port, "clockId") != S(c, "id") || !rootPorts.Add(portId)) Add("RootClockPort", at + "/portId", "Root clock must resolve its own unique declared clock input.");
                    if (N(c, "sourceClockId") is not null || multiply != 1 || divide != 1) Add("RootClockRelation", at, "Root clocks have no generated relation.");
                }
                else
                {
                    string? source = N(c, "sourceClockId");
                    if (N(c, "portId") is not null || source is null || !clocks.TryGetValue(source, out var parent)) Add("GeneratedClockSource", at, "Generated clock requires a declared source and no top input port.");
                    else if (Number(parent, "periodPs", false, at, out var parentPeriod) && parentPeriod * divide != period * multiply) Add("GeneratedClockRatio", at, "Generated clock period and exact declared ratio differ.");
                }
                var seen = new HashSet<string>(StringComparer.Ordinal); string? cursor = S(c, "id");
                while (cursor is not null && clocks.TryGetValue(cursor, out var current))
                { if (!seen.Add(cursor)) { Add("ClockCycle", at, "Generated clock relations must be acyclic."); break; } cursor = N(current, "sourceClockId"); }
            }
            foreach (var port in ports)
            {
                string? clock = N(port.Value, "clockId"); string role = S(port.Value, "role");
                if (role == "AsyncObservation" ? clock is not null : clock is null || !clocks.ContainsKey(clock)) Add("PortClock", "/binding/ports/" + port.Key + "/clockId", "Port clock applicability does not match its declared role.");
                if (role == "Clock" && !rootPorts.Contains(port.Key)) Add("MissingClock", "/binding/ports/" + port.Key, "Clock input has no unique root constraint.");
            }
            return clocks;
        }
        private void Timing(Dictionary<string, JsonElement> ports, Dictionary<string, JsonElement> clocks)
        {
            var endpoints = Index(t.GetProperty("endpoints"), "id", "/timing/endpoints");
            var selectors = Index(t.GetProperty("selectors"), "id", "/timing/selectors");
            var requirements = Index(t.GetProperty("requirements"), "endpointId", "/timing/requirements");
            var rules = Index(t.GetProperty("rules"), "endpointId", "/timing/rules");
            Index(t.GetProperty("requirements"), "id", "/timing/requirements"); Index(t.GetProperty("rules"), "id", "/timing/rules");
            var clockIds = t.GetProperty("clockIds").EnumerateArray().Select(x => x.GetString()!).ToArray();
            if (clockIds.Distinct().Count() != clockIds.Length || !clockIds.ToHashSet(StringComparer.Ordinal).SetEquals(clocks.Keys)) Add("ClockCoverage", "/timing/clockIds", "Timing clock inventory must exactly cover all declared root/generated clocks.");
            var caps = t.GetProperty("supportedChecks").EnumerateArray().Select(x => x.GetString()!).ToArray();
            if (caps.Distinct().Count() != caps.Length) Add("DuplicateCapability", "/timing/supportedChecks", "Repeated capability claim.");
            void Require(string cap)
            { if (!caps.Contains(cap, StringComparer.Ordinal)) { unsupported = true; Add("UnsupportedMandatoryCheck", "/timing/supportedChecks", "Mandatory declared check is unsupported: " + cap + "."); } }
            Require("setup"); Require("hold");
            if (clocks.Values.Any(c => S(c, "kind") == "Generated")) Require("generatedClock");
            if (clocks.Values.Any(c => S(c, "uncertaintyPs") != "0")) Require("uncertainty");
            int i = 0;
            foreach (var s in t.GetProperty("selectors").EnumerateArray())
            {
                string at = "/timing/selectors/" + i; i++;
                var expectedIds = s.GetProperty("expectedIds").EnumerateArray().Select(x => x.GetString()!).ToArray(); var actual = s.GetProperty("actualIds").EnumerateArray().Select(x => x.GetString()!).ToArray();
                if (expectedIds.Distinct().Count() != expectedIds.Length || actual.Distinct().Count() != actual.Length) Add("DuplicateSelectorObject", at, "Selector objects must be unique.");
                if (!actual.ToHashSet(StringComparer.Ordinal).SetEquals(expectedIds) || actual.Length == 0) Add("SelectorMismatch", at + "/actualIds", "Actual resolution must match the independently declared nonempty selector set exactly.");
                if (actual.Concat(expectedIds).Any(id => !endpoints.ContainsKey(id))) Add("UnknownSelectorObject", at, "Selector names an endpoint outside the complete declared inventory.");
            }
            var observedPorts = new HashSet<string>(StringComparer.Ordinal);
            foreach (var endpoint in endpoints)
            {
                string id = endpoint.Key, at = "/timing/endpoints/" + id, kind = S(endpoint.Value, "kind"); int before = diagnosticCount;
                string? portId = N(endpoint.Value, "portId");
                if (kind == "RegisterInput") { if (portId is not null) Add("EndpointPort", at, "Internal register input has no scalar top port."); }
                else if (portId is null || !ports.TryGetValue(portId, out var port) || !observedPorts.Add(portId) || !EndpointMatches(kind, port)) Add("EndpointPort", at, "Endpoint must exactly match one declared non-clock top-port role/direction.");
                if (!requirements.TryGetValue(id, out var requirement)) { Add("MissingRequirement", at, "Endpoint has no independently declared requirement."); continue; }
                if (!rules.TryGetValue(id, out var rule)) { Add("UnclassifiedEndpoint", at, "Endpoint has no actual complete classification."); continue; }
                if (CanonicalJson.Canonical(requirement) != CanonicalJson.Canonical(rule)) Add("RequirementMismatch", "/timing/rules/" + id, "Actual classification/delay/exception differs from the retained original requirement.");
                if (!selectors.TryGetValue(S(rule, "selectorId"), out var selector) || !selector.GetProperty("actualIds").EnumerateArray().Any(x => x.GetString() == id)) Add("RuleSelector", "/timing/rules/" + id + "/selectorId", "Rule selector does not resolve its endpoint.");
                string disposition = S(rule, "disposition"); string? clock = N(rule, "clockId");
                if (kind == "AsyncObservation")
                {
                    if (disposition != "NotApplicable" || clock is not null || N(rule, "rationaleHash") is null || N(rule, "minPs") is not null || N(rule, "maxPs") is not null) Add("ObservationApplicability", at, "Observation-only asynchronous exclusion requires its exact independent rationale and no invented synchronous delay.");
                }
                else
                {
                    if (clock is null || !clocks.ContainsKey(clock)) Add("EndpointClock", at, "Endpoint has no declared clock domain.");
                    if (portId is not null && ports.TryGetValue(portId, out var p) && clock != N(p, "clockId")) Add("EndpointClock", at, "Endpoint clock differs from its top port's domain.");
                    if (kind == "AsyncInput")
                    {
                        Require("narrowException");
                        if (disposition != "Exception" || N(rule, "rationaleHash") is null || N(rule, "minPs") is not null || N(rule, "maxPs") is not null) Add("ExceptionRationale", at, "Only explicitly declared asynchronous-input exceptions with original rationale are admitted.");
                    }
                    else
                    {
                        if (disposition != "Constrained" || N(rule, "rationaleHash") is not null) Add("PathHidingException", at, "Synchronous/register endpoints cannot be hidden by exceptions or N/A.");
                        if (kind is "SyncInput" or "SyncOutput")
                        {
                            Require("ioMinMax");
                            if (N(rule, "minPs") is null || N(rule, "maxPs") is null) Add("PartialIoDelay", at, "Applicable synchronous input/output requires both minimum and maximum delay.");
                            else if (Number(rule, "minPs", true, at, out var min) && Number(rule, "maxPs", true, at, out var max) && min > max) Add("IoDelayRange", at, "Minimum I/O delay exceeds maximum.");
                        }
                        else if (N(rule, "minPs") is not null || N(rule, "maxPs") is not null) Add("InventedIoDelay", at, "Internal register checks must not invent synchronous I/O delays.");
                    }
                }
                if (disposition is "Exception" or "NotApplicable" && selectors.TryGetValue(S(rule, "selectorId"), out var exceptionSelector) && exceptionSelector.GetProperty("actualIds").GetArrayLength() != 1)
                    Add("OverbroadException", at, "Exception/exclusion selector must identify exactly this one independently allowed endpoint.");
                if (before == diagnosticCount) resolvedEndpoints.Add(id);
            }
            foreach (string id in requirements.Keys.Concat(rules.Keys).Distinct(StringComparer.Ordinal)) if (!endpoints.ContainsKey(id)) Add("UnknownEndpoint", "/timing/rules/" + id, "Requirement or rule is outside the complete declared endpoint inventory.");
            foreach (var p in ports.Where(x => S(x.Value, "role") != "Clock")) if (!observedPorts.Contains(p.Key)) Add("MissingEndpoint", "/timing/endpoints", "Non-clock top port is absent from the independent endpoint inventory: " + p.Key + ".");
            // Supplied positive slack is merely bounded input data. It never overrides missing capabilities or coverage.
            foreach (string field in new[] { "reportedSetupSlackPs", "reportedHoldSlackPs" }) if (N(t, field) is not null) Number(t, field, true, "/timing", out _);
        }
        private bool Number(JsonElement value, string field, bool signed, string at, out BigInteger number)
        {
            string text = S(value, field); var style = signed ? NumberStyles.AllowLeadingSign : NumberStyles.None;
            if (!BigInteger.TryParse(text, style, CultureInfo.InvariantCulture, out number) || number.ToString(CultureInfo.InvariantCulture) != text || BigInteger.Abs(number) > 1_000_000_000_000L || !signed && number < 0)
            { Add("TimeEncoding", at + "/" + field, "Exact bounded canonical picosecond integer required."); return false; }
            return true;
        }
        private static bool EndpointMatches(string kind, JsonElement port) => kind switch
        {
            "SyncInput" => S(port, "role") == "Synchronous" && S(port, "direction") == "Input",
            "SyncOutput" => S(port, "role") == "Synchronous" && S(port, "direction") == "Output",
            "AsyncInput" => S(port, "role") == "AsyncInput" && S(port, "direction") == "Input",
            "AsyncObservation" => S(port, "role") == "AsyncObservation" && S(port, "direction") == "Output",
            _ => false
        };
        private static int Voltage(string standard) => standard switch { "LVCMOS18" => 1800, "LVCMOS25" => 2500, "LVCMOS33" => 3300, _ => 0 };
        private static string S(JsonElement value, string field) => value.GetProperty(field).GetString()!;
        private static string? N(JsonElement value, string field) => value.GetProperty(field).ValueKind == JsonValueKind.Null ? null : S(value, field);
    }
}
