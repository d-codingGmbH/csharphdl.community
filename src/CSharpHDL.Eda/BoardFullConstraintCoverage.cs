// Additive R1 kernel derived from Ecp5PhysicalConstraintCoverage.cs SHA256 bffdb32b86c9ecc5e73592e17f5ed961125f0e22e815834a7951bd08c8585329.
// Historical source/schema/caps remain unchanged. New policy selects this family.
using System.Text;
using System.Text.Json;
using CSharpHDL.Protocol;
using static CSharpHDL.Eda.BoardFullTimingWire;

namespace CSharpHDL.Eda;

public sealed class BoardFullCoverageException(string code, string location, string message) : Exception(message)
{
    public string Code { get; } = code;
    public string Location { get; } = location;
}

/// <summary>Pure exact-stage completeness admission; no execution, physical or goal-changing authority.</summary>
public static class BoardFullConstraintCoverage
{
    public const string ManifestVersion = "chdl.eda.r1-full-constraint-manifest.v1";
    public const string CertificateVersion = "chdl.eda.r1-full-constraint-coverage.v1";
    public const string LargeManifestVersion = "chdl.eda.r1-full-constraint-manifest.v2";
    public const string LargeCertificateVersion = "chdl.eda.r1-full-constraint-coverage.v2";
    public const int MaxManifestBytes = 16 * 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8=new(false,true);
    private static readonly string[] KnownChecks = ["setup", "hold", "clockUncertainty", "ioMinMax", "observationApplicability", "controlSetupHold", "staticDataApplicability"];
    internal static string ManifestFor(Envelope envelope) => envelope.Large ? LargeManifestVersion : ManifestVersion;
    private static string CertificateFor(Envelope envelope) => envelope.Large ? LargeCertificateVersion : CertificateVersion;

    /// <summary>Inventory identity can be retained before a candidate supplies classification/selectors.</summary>
    public static string InventoryIdentity(EdaDocument model) => CanonicalJson.Hash(Inventory(model));

    public static EdaDocument Certify(Ecp5TimingInput input, Ecp5TimingExpected timingExpected,
        string manifestJson, Ecp5CoverageExpected independentlyRetained,CancellationToken cancellationToken=default)
    {
        try { return CertifyCore(input, timingExpected, manifestJson, independentlyRetained,cancellationToken); }
        catch (BoardFullCoverageException) { throw; }
        catch (BoardFullTimingException) { throw; }
        catch (Exception e) when (e is ProtocolContractException or JsonException or InvalidOperationException or
            KeyNotFoundException or FormatException or ArgumentException or OverflowException or NullReferenceException)
        { throw Error("CoverageShape", "/", "Malformed, excessive or unsupported constraint manifest."); }
    }

    internal static EdaDocument CertifyCore(Ecp5TimingInput input, Ecp5TimingExpected timingExpected,
        string manifestJson, Ecp5CoverageExpected expected, CancellationToken cancellationToken, EdaDocument? admitted = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var envelope = ForInput(input.Version);
        if (manifestJson is null || manifestJson.Length > envelope.CoverageBytes || StrictUtf8.GetByteCount(manifestJson) > envelope.CoverageBytes)
            throw Error("CoverageLimit", "/manifest", "Bounded UTF-8 constraint manifest required.");
        foreach (string h in new[] { expected.ManifestHash, expected.InventoryHash, expected.RequirementsHash }) CheckHash(h, "/expected");
        if (Ecp5PhysicalTimingWire.HashText(manifestJson, cancellationToken) != expected.ManifestHash)
            throw Error("CoverageStaleInput", "/manifest", "Candidate manifest differs from the independently retained original.");
        // Rebuild from exact native bytes/context; never accept a candidate's endpoint inventory or slack as the source of truth.
        var model = admitted ?? BoardFullRoutedTiming.Build(input, timingExpected, cancellationToken);
        var m = CanonicalJson.Parse(StrictUtf8.GetBytes(manifestJson), envelope.CoverageBytes, cancellationToken);
        Keys(m, "schema", "contextHash", "inventory", "clocks", "assumptions", "requirements", "selectors", "supportedChecks", "reportedSlack");
        if (Text(m, "schema") != ManifestFor(envelope)) throw Error("CoverageVersion", "/schema", "The manifest must match its registered R1 timing envelope.");
        if (Text(m, "contextHash") != timingExpected.ContextHash) throw Error("CoverageContext", "/contextHash", "Original source/model/goal/tool/database/stage/binding context differs.");
        var actualInventory = Inventory(model);
        string inventoryHash = CanonicalJson.Hash(actualInventory);
        if (inventoryHash != expected.InventoryHash || !JsonElement.DeepEquals(actualInventory, m.GetProperty("inventory")))
            throw Error("CoverageInventory", "/inventory", "Every actual endpoint, launch, check and clock sink must match the independent inventory exactly.");
        var requirementRows = Array(m, "requirements", envelope.Endpoints);
        if (CanonicalJson.Hash(m.GetProperty("requirements")) != expected.RequirementsHash || input.Context.ConstraintsHash != expected.RequirementsHash)
            throw Error("CoverageChangedGoal", "/requirements", "Removed, weakened or replaced requirements cannot satisfy the original constraint goal.");
        var requirements = Index(requirementRows, "objectId", "/requirements");
        Unique(requirementRows.Select(r => Text(r, "id")), "/requirements/id");
        var selectors = Index(Array(m, "selectors", envelope.Endpoints), "id", "/selectors");
        var inventory = model.Data.GetProperty("inventory");
        var endpoints = Index(Array(inventory, "endpoints", envelope.Endpoints), "id", "/actual/endpoints");
        var staticProofs = Index(Array(inventory, "staticData", envelope.Cells), "id", "/actual/staticData");
        if (!requirements.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(endpoints.Keys))
            throw Error("CoverageRequirementSet", "/requirements", "All and only actual relevant objects require independent classifications.");
        var caps = Array(m, "supportedChecks", 16).Select(x => x.GetString()!).ToArray(); Unique(caps, "/supportedChecks");
        if (caps.Any(c => !KnownChecks.Contains(c, StringComparer.Ordinal))) throw Error("CoverageUnsupported", "/supportedChecks", "Unknown adapter capability is not evidence of support.");
        void Require(string cap) { if (!caps.Contains(cap, StringComparer.Ordinal)) throw Error("CoverageUnsupported", "/supportedChecks", "Mandatory adapter check is unavailable: " + cap + "."); }
        Require("setup"); Require("hold"); Require("clockUncertainty");
        var clocks = Array(m, "clocks", 8);
        if (clocks.Length != 1) throw Error("CoverageClock", "/clocks", "Exact single physical root clock inventory required.");
        var clock = clocks[0]; Keys(clock, "id", "port", "sourceClockId", "periodPs", "setupUncertaintyPs", "holdUncertaintyPs", "assumptionsHash");
        var wantedClock = input.Context.Clock;
        if (Text(clock, "id") != wantedClock.Id || Text(clock, "port") != wantedClock.Port || Nullable(clock, "sourceClockId") is not null ||
            Text(clock, "periodPs") != wantedClock.PeriodPs || Text(clock, "setupUncertaintyPs") != wantedClock.SetupUncertaintyPs ||
            Text(clock, "holdUncertaintyPs") != wantedClock.HoldUncertaintyPs || Text(clock, "assumptionsHash") != wantedClock.AssumptionsHash)
            throw Error("CoverageClock", "/clocks", "Root/uncertainty/source relation differs; generated or additional clocks are unsupported by this routed profile.");
        var assumptions = Index(Array(m, "assumptions", 64), "id", "/assumptions");
        foreach (var a in assumptions.Values) { Keys(a, "id", "hash"); CheckHash(Text(a, "hash"), "/assumptions"); }
        if (!assumptions.TryGetValue("source-clock", out var clockAssumption) || Text(clockAssumption, "hash") != wantedClock.AssumptionsHash)
            throw Error("CoverageAssumption", "/assumptions", "Exact named source-clock assumption required.");
        var portsByObject = Array(model.Data.GetProperty("context").GetProperty("context"), "ports", 32)
            .OrderBy(p => Text(p,"name"), StringComparer.Ordinal).Select((p, i) => (Id: "p" + i, Port: p)).ToDictionary(p => p.Id, p => p.Port, StringComparer.Ordinal);
        var usedSelectors = new HashSet<string>(StringComparer.Ordinal); var usedAssumptions = new HashSet<string>(StringComparer.Ordinal) { "source-clock" };
        int constrained = 0, notApplicable = 0;
        foreach (var endpoint in endpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string id = endpoint.Key, role = Text(endpoint.Value, "role"), at = "/requirements/" + id;
            if(role is "RegisterEnable" or "SynchronousReset")Require("controlSetupHold");
            var r = requirements[id];
            Keys(r, "id", "objectId", "kind", "disposition", "clockId", "minPs", "maxPs", "rationaleHash", "selectorId");
            if (Text(r, "id") != Text(endpoint.Value, "requirementId") || Text(r, "kind") != role)
                throw Error("CoverageRequirement", at, "Original requirement identity/role must match the exact native object.");
            string selectorId = Text(r, "selectorId");
            if (!selectors.TryGetValue(selectorId, out var selector) || !usedSelectors.Add(selectorId))
                throw Error("CoverageSelector", at, "Each requirement needs its own exact reviewed object selector.");
            Keys(selector, "id", "expectedIds", "actualIds");
            var wanted = Array(selector, "expectedIds", 8192).Select(x => x.GetString()).ToArray();
            var selected = Array(selector, "actualIds", 8192).Select(x => x.GetString()).ToArray();
            if (wanted.Length != 1 || selected.Length != 1 || wanted[0] != id || selected[0] != id)
                throw Error("CoverageSelector", "/selectors/" + selectorId, "Empty, broad, broken or changed selectors cannot hide actual paths.");
            if (role == "AsyncObservation")
            {
                Require("observationApplicability");
                string? rationale = Nullable(r, "rationaleHash");
                if (Text(r, "disposition") != "NotApplicable" || Nullable(r, "clockId") is not null || Nullable(r, "minPs") is not null || Nullable(r, "maxPs") is not null ||
                    rationale is null || rationale != Nullable(endpoint.Value, "rationaleHash") || !portsByObject.TryGetValue(id, out var p) || Text(p,"role") != "AsyncObservation" || Text(p,"direction") != "output")
                    throw Error("CoverageApplicability", at, "Only exact declared observation-only output obligations may be N/A, with original rationale and no fabricated synchronous delays.");
                string assumptionId = "observation:" + Text(p,"name");
                if (!assumptions.TryGetValue(assumptionId, out var a) || Text(a, "hash") != rationale)
                    throw Error("CoverageAssumption", at, "Named exact observation rationale required.");
                usedAssumptions.Add(assumptionId); notApplicable++;
            }
            else if(role=="RegisterData"&&Text(endpoint.Value,"disposition")=="ProvenConstantNotApplicable")
            {
                Require("staticDataApplicability");
                var proof=staticProofs[id];
                string rationale=CanonicalJson.Hash(proof);
                if(Text(r,"disposition")!="NotApplicable"||Nullable(r,"clockId")!=wantedClock.Id||Nullable(r,"minPs") is not null||Nullable(r,"maxPs") is not null||Nullable(r,"rationaleHash")!=rationale||Nullable(endpoint.Value,"rationaleHash")!=rationale)
                    throw Error("CoverageStaticData",at,"Exact rebuilt direct-native-constant proof is required; dynamic paths cannot be excepted.");
                notApplicable++;
            }
            else
            {
                if (Text(r, "disposition") != "Constrained" || Nullable(r, "clockId") != wantedClock.Id || Nullable(r, "rationaleHash") is not null)
                    throw Error("CoveragePathHiding", at, "Root/register/synchronous paths cannot be hidden by exceptions or N/A.");
                if (role is "SyncDataInput" or "SyncDataOutput")
                {
                    Require("ioMinMax");
                    if (!portsByObject.TryGetValue(id, out var p) || Nullable(r, "minPs") is null || Nullable(r, "maxPs") is null ||
                        Nullable(r, "minPs") != Nullable(p,"minimumPs") || Nullable(r, "maxPs") != Nullable(p,"maximumPs") || Number(Text(r, "minPs")) > Number(Text(r, "maxPs")))
                        throw Error("CoverageIoMinMax", at, "Both original exact minimum and maximum I/O delays are mandatory.");
                }
                else if (role is not ("RootClock" or "RegisterData" or "RegisterEnable" or "SynchronousReset") || Nullable(r, "minPs") is not null || Nullable(r, "maxPs") is not null)
                    throw Error("CoverageApplicability", at, "Unknown roles or fabricated external delays do not classify internal/clock objects.");
                constrained++;
            }
        }
        if (!usedSelectors.SetEquals(selectors.Keys)) throw Error("CoverageSelector", "/selectors", "Unused selectors are unreviewed scope and reject.");
        if (!usedAssumptions.SetEquals(assumptions.Keys)) throw Error("CoverageAssumption", "/assumptions", "Named assumptions must exactly match applicable clock/observation obligations.");
        var supplied = m.GetProperty("reportedSlack"); Keys(supplied, "setupPs", "holdPs");
        foreach (string key in new[] { "setupPs", "holdPs" }) if (Nullable(supplied, key) is string value) Number(value, true);
        var bounds = Array(model.Data, "bounds", envelope.Endpoints);
        bool timingFailed = bounds.Any(b => Number(Text(b, "setupSlackPs"), true) < 0 || Number(Text(b, "holdSlackPs"), true) < 0);
        cancellationToken.ThrowIfCancellationRequested();return Create(new
        {
            schema = CertificateFor(envelope), coverageComplete = true, modeledTimingStatus = timingFailed ? "Failed" : "ConditionalPass",
            context = model.Data.GetProperty("context"), contextHash = timingExpected.ContextHash, routedModelHash = model.Identity,
            manifestHash = expected.ManifestHash, inventoryHash, originalRequirementsHash = expected.RequirementsHash,
            actualInventory, clocks, assumptions = m.GetProperty("assumptions"), requirements = m.GetProperty("requirements"), selectors = m.GetProperty("selectors"),
            counts = new { endpoints = endpoints.Count, requirements = requirements.Count, constrained, notApplicable, excepted = 0,
                startpoints = actualInventory.GetProperty("startpoints").GetArrayLength(), clockSinks = actualInventory.GetProperty("clockSinks").GetArrayLength(), checks = actualInventory.GetProperty("checks").GetArrayLength() },
            modeledBounds = model.Data.GetProperty("bounds"), suppliedSlackIgnored = true,
            qualified = false, startAllowed = false, programmingAuthority = false, toolLaunches = 0,
            limitations = new[] { "exact-current-routed-stage-only", "physical-clock-electrical-characterization-unverified", "mapped-parent-function-qualified-separately", "adapter-execution-admission-separate" }
        }, envelope, cancellationToken);
    }

    internal static JsonElement Inventory(EdaDocument model)
    {
        var envelope = ForModel(model.Schema);
        var i = model.Data.GetProperty("inventory"); var c = model.Data.GetProperty("context").GetProperty("context");
        var starts = Array(i, "registers", envelope.Cells).Select(r => Text(r, "output")).Concat(
            Array(c, "ports", 32).OrderBy(p => Text(p, "name"), StringComparer.Ordinal).Select((p,n) => (p,n)).Where(x => Text(x.p,"role")=="SyncDataInput").Select(x=>"p"+x.n)).Order(StringComparer.Ordinal).ToArray();
        return CanonicalJson.Parse(BoardEdaJson.Serialize(new
        {
            endpoints = Array(i, "endpoints", envelope.Endpoints).Select(e => new { id = Text(e, "id"), role = Text(e, "role") }).OrderBy(e => e.id, StringComparer.Ordinal),
            startpoints = starts, clockSinks = Array(i, "registers", envelope.Cells).Select(r => Text(r, "clock")).Order(StringComparer.Ordinal),
            checks = Array(i, "checks", envelope.GraphItems).Select(k => new { signal = Text(k,"signal"), clock = Text(k,"clock"),role=Text(k,"role") }).OrderBy(k => k.signal,StringComparer.Ordinal),
            controls=Array(i,"controls",envelope.GraphItems).OrderBy(k=>Text(k,"id"),StringComparer.Ordinal),
            staticData=Array(i,"staticData",envelope.Cells).OrderBy(k=>Text(k,"id"),StringComparer.Ordinal)
        },envelope.CoverageBytes), envelope.CoverageBytes);
    }

    public static void ValidateForInputs(EdaDocument certificate, Ecp5TimingInput input, Ecp5TimingExpected timingExpected,
        string manifestJson, Ecp5CoverageExpected expected,CancellationToken cancellationToken=default)
    {
        if (certificate.Schema != CertificateFor(ForInput(input.Version)) || certificate.Identity != Certify(input, timingExpected, manifestJson, expected,cancellationToken).Identity)
            throw Error("CoverageCertificateContext", "/", "Certificate differs from repeated complete validation of the original inputs and goal.");
    }

    public static EdaDocument ParseForInputs(string json, Ecp5TimingInput input, Ecp5TimingExpected timingExpected,
        string manifestJson, Ecp5CoverageExpected expected,CancellationToken cancellationToken=default)
    {
        try
        {
            var envelope = ForInput(input.Version);
            if(json is null||json.Length>envelope.CoverageBytes||StrictUtf8.GetByteCount(json)>envelope.CoverageBytes)
                throw Error("CoverageLimit","/","R1 raw certificate exceeds its bound.");
            var root=CanonicalJson.Parse(StrictUtf8.GetBytes(json),envelope.CoverageBytes,cancellationToken);
            if (CanonicalJson.CountCanonicalUtf8(root, cancellationToken) > envelope.CoverageBytes)
                throw Error("CoverageLimit", "/", "R1 canonical certificate exceeds its bound.");
            Keys(root.GetProperty("recordIntegrity"),"algorithm","payloadHash"); CanonicalJson.VerifyIntegrity(root,cancellationToken);
            var result=new EdaDocument(root); ValidateForInputs(result,input,timingExpected,manifestJson,expected,cancellationToken);return result;
        }
        catch (BoardFullCoverageException e) when(e.Code=="CoverageShape")
        {throw Error("CoverageCertificateShape","/recordIntegrity","Closed integrity fields required.");}
        catch (Exception e) when(e is ProtocolContractException or JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException or FormatException or OverflowException)
        {throw Error("CoverageCertificateShape","/","Bounded integrity-valid certificate required.");}
    }

    private static EdaDocument Create(object value, Envelope envelope, CancellationToken token)
    {
        if (envelope.Large) return new EdaDocument(Ecp5PhysicalTimingWire.SealLarge(value, envelope.CoverageBytes, token));
        var payload = CanonicalJson.Parse(BoardEdaJson.Serialize(value,MaxManifestBytes-200), MaxManifestBytes - 200);
        return new EdaDocument(BoardEdaJson.Seal(payload,MaxManifestBytes));
    }
    private static Dictionary<string,JsonElement> Index(JsonElement[] rows, string key, string at)
    {
        var result = new Dictionary<string,JsonElement>(StringComparer.Ordinal);
        foreach (var row in rows) if (!result.TryAdd(Text(row,key),row)) throw Error("CoverageDuplicate", at, "Repeated exact object/requirement/selector identity.");
        return result;
    }
    private static void Unique(IEnumerable<string> rows, string at) { var a=rows.ToArray(); if(a.Distinct(StringComparer.Ordinal).Count()!=a.Length) throw Error("CoverageDuplicate",at,"Repeated identity."); }
    private static string? Nullable(JsonElement e,string key) => e.GetProperty(key).ValueKind==JsonValueKind.Null?null:Text(e,key);
    private static void Keys(JsonElement e,params string[] keys)
    {if(e.ValueKind!=JsonValueKind.Object||!e.EnumerateObject().Select(p=>p.Name).ToHashSet(StringComparer.Ordinal).SetEquals(keys))throw Error("CoverageShape","/","Closed constraint object fields required.");}
    private static JsonElement[] Array(JsonElement e,string key,int cap)
    {var a=e.GetProperty(key);if(a.ValueKind!=JsonValueKind.Array||a.GetArrayLength()>cap)throw Error("CoverageLimit","/"+key,"Bounded constraint collection required.");return a.EnumerateArray().ToArray();}
    private static string Text(JsonElement e,string key)
    {string? s=e.GetProperty(key).GetString();return s is not null&&s.Length<=256?s:throw Error("CoverageShape","/"+key,"Bounded constraint string required.");}
    private static void CheckHash(string hash,string at)
    {if(hash is null||hash.Length!=64||hash.Any(c=>!char.IsAsciiHexDigit(c)||char.IsAsciiLetterUpper(c)))throw Error("CoverageHash",at,"Lowercase SHA-256 identity required.");}
    private static decimal Number(string value,bool signed=false)
    {try{return BoardFullTimingWire.Number(value,signed);}catch(BoardFullTimingException){throw Error("CoverageTime","/","Canonical bounded picosecond decimal required.");}}
    private static BoardFullCoverageException Error(string code,string location,string message)=>new(code,location,message);
}
