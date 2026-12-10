using System.Globalization;
using System.Text.Json;
using CSharpHDL.Protocol;

namespace CSharpHDL.Eda;

public sealed class EdaContractException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>Immutable content-bound data. Parsing grants no filesystem, tool or device authority.</summary>
public sealed class EdaDocument
{
    internal EdaDocument(JsonElement data, CancellationToken cancellationToken = default)
    { Data = data.Clone(); Identity = CanonicalJson.Hash(Data, "recordIntegrity", cancellationToken); }
    public JsonElement Data { get; }
    public string Identity { get; }
    public string Schema => Data.GetProperty("schema").GetString()!;
    public void WriteTo(Stream destination, CancellationToken cancellationToken = default)
        => CanonicalJson.WriteCanonicalUtf8(Data, destination, null, cancellationToken);
}

/// <summary>Separate EDA v1 wire family; accepted runner/trace/HDL protocols remain unchanged.</summary>
public static class EdaWire
{
    public const string Profile = "m12-eda-contract-v1";
    public const int MaxBytes = 131072;
    private static readonly JsonElement Schema = ReadSchema();
    public static JsonElement DescribeSchema() => Schema;
    public static EdaDocument Create(object payload) => Parse(CanonicalJson.Seal(CanonicalJson.Parse(JsonSerializer.Serialize(payload))).GetRawText());
    public static EdaDocument Parse(JsonElement value, int maxBytes = MaxBytes) => Parse(value.GetRawText(), maxBytes);
    public static EdaDocument Parse(string json, int maxBytes = MaxBytes)
    {
        if (maxBytes is < 1 or > MaxBytes) throw Error("PayloadLimit", "EDA payload cap is outside the finite wire profile.");
        var root = CanonicalJson.Parse(json, maxBytes);
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("schema", out var version) || version.ValueKind != JsonValueKind.String ||
            version.GetString() is not ("chdl.eda.plan.v1" or "chdl.eda.request.v1" or "chdl.eda.capability.v1" or "chdl.eda.status.v1" or "chdl.eda.result.v1" or "chdl.eda.artifacts.v1"))
            throw Error("Version", "This boundary accepts EDA v1 only; use the original protocol's consumer for other families.");
        if (!ClosedJsonSchema.Matches(root, Schema, Schema)) throw Error("Shape", "Closed bounded EDA v1 document required.");
        CanonicalJson.VerifyIntegrity(root);
        Scalars(root);
        switch (version.GetString())
        {
            case "chdl.eda.plan.v1": Plan(root); break;
            case "chdl.eda.request.v1": Request(root); break;
            case "chdl.eda.status.v1": Status(root); break;
            case "chdl.eda.result.v1": Result(root); break;
            case "chdl.eda.artifacts.v1": Page(root); break;
            case "chdl.eda.capability.v1":
                foreach (var key in new[] { "operations", "stages", "metrics", "profileStates" }) Unique(root.GetProperty(key).EnumerateArray().Select(x => x.GetString()!), key);
                break;
        }
        return new(root);
    }

    /// <summary>Check a reply/request against the caller's retained plan, not an embedded replacement.</summary>
    public static void ValidateForPlan(EdaDocument document, EdaDocument expectedPlan)
    {
        if (expectedPlan.Schema != "chdl.eda.plan.v1") throw Error("Plan", "An independently retained plan is required.");
        var d = document.Data; var plan = expectedPlan.Data;
        if (d.TryGetProperty("plan", out var embedded))
        {
            if (Parse(embedded).Identity != expectedPlan.Identity) throw Error("StalePlan", "Embedded source/options/goal/tool/constraint context differs from the retained plan.");
        }
        else if (!d.TryGetProperty("planHash", out var hash) || hash.GetString() != expectedPlan.Identity ||
            d.GetProperty("ownerId").GetString() != S(plan, "ownerId") || d.GetProperty("candidateId").GetString() != S(plan, "candidateId"))
            throw Error("ForeignContext", "Owner/candidate/full plan identity differs.");
        if (document.Schema == "chdl.eda.request.v1" && S(d, "operation") == "artifacts" && d.GetProperty("limit").GetInt32() > plan.GetProperty("limits").GetProperty("maxQueryItems").GetInt32() ||
            document.Schema == "chdl.eda.artifacts.v1" && d.GetProperty("limit").GetInt32() > plan.GetProperty("limits").GetProperty("maxQueryItems").GetInt32())
            throw Error("QueryLimit", "Artifact query exceeds the retained plan's declared item budget.");
        if (document.Schema == "chdl.eda.status.v1" && d.GetProperty("outcome").ValueKind == JsonValueKind.String && S(d, "outcome") == "Passed" && S(plan, "profileState") != "Qualified")
            throw Error("Qualification", "An unqualified profile cannot claim a successful goal.");
        if (document.Schema == "chdl.eda.artifacts.v1")
            foreach (var item in d.GetProperty("items").EnumerateArray())
                if (!plan.GetProperty("writeSet").EnumerateArray().Any(x => x.GetString() == S(item, "logicalPath"))) throw Error("WriteSet", "Artifact is outside the retained plan's declared outputs.");
    }

    public static void ValidateSameStart(EdaDocument acceptedRequest, EdaDocument repeatedRequest)
    {
        if (acceptedRequest.Schema != "chdl.eda.request.v1" || repeatedRequest.Schema != acceptedRequest.Schema ||
            S(acceptedRequest.Data, "operation") != "start" || S(repeatedRequest.Data, "operation") != "start") throw Error("Operation", "Two start requests are required.");
        if (S(acceptedRequest.Data, "idempotencyKey") != S(repeatedRequest.Data, "idempotencyKey")) throw Error("IdempotencyKey", "Different keys identify separate requests.");
        if (acceptedRequest.Identity != repeatedRequest.Identity) throw Error("DuplicateConflict", "An accepted start key cannot be reused for different content.");
    }

    public static void ValidateForAttempt(EdaDocument document, EdaDocument expectedPlan, string jobId, string attemptId)
    {
        ValidateForPlan(document, expectedPlan);
        var d = document.Data;
        if (!d.TryGetProperty("jobId", out var job) || !d.TryGetProperty("attemptId", out var attempt) ||
            job.GetString() != jobId || attempt.GetString() != attemptId) throw Error("ForeignAttempt", "Reply/control belongs to a different accepted job or attempt.");
    }

    private static void Request(JsonElement d)
    {
        string operation = S(d, "operation");
        if (operation is "plan" or "start")
        {
            var plan = Parse(d.GetProperty("plan"));
            if (S(d, "expectedPlanHash") != plan.Identity) throw Error("StalePlan", "The supplied plan does not match the expected full content identity.");
        }
    }

    private static void Plan(JsonElement p)
    {
        var context = p.GetProperty("context");
        foreach (var field in new[] { "options", "requirements", "limits" })
            if (S(context, field + "Hash") != CanonicalJson.Hash(p.GetProperty(field))) throw Error("ContextHash", "Concrete " + field + " differ from their context hash.");
        if ((S(p, "profileState") == "Qualified") != (p.GetProperty("qualificationEvidenceHash").ValueKind == JsonValueKind.String))
            throw Error("Qualification", "Only a claimed qualified profile carries its qualification evidence identity; parsing does not authenticate it.");
        if (p.GetProperty("parentCandidateId").ValueKind == JsonValueKind.String && S(p, "parentCandidateId") == S(p, "candidateId")) throw Error("Lineage", "A candidate cannot be its own parent.");
        var stages = p.GetProperty("stages").EnumerateArray().ToArray();
        string[] order = ["synthesis", "placeRoute", "bitstream"];
        if (!stages.Select(x => S(x, "id")).SequenceEqual(order.Take(stages.Length))) throw Error("StageOrder", "EDA stages must be the ordered implementation prefix.");
        var outputs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var stage in stages)
            foreach (var output in stage.GetProperty("expectedOutputs").EnumerateArray())
                if (!outputs.Add(Path(output.GetString()!))) throw Error("WriteSet", "Output paths must be unique across all stages.");
        var writes = p.GetProperty("writeSet").EnumerateArray().Select(x => Path(x.GetString()!)).ToArray();
        Unique(writes.Select(x => x.ToLowerInvariant()), "writeSet");
        if (!outputs.ToHashSet(StringComparer.Ordinal).SetEquals(writes) || writes.Any(a => writes.Any(b => b.StartsWith(a + "/", StringComparison.OrdinalIgnoreCase)))) throw Error("WriteSet", "Stage outputs must exactly cover a nonoverlapping declared write set.");
        var requirements = p.GetProperty("requirements").EnumerateArray().ToArray();
        Unique(requirements.Select(x => S(x, "id")), "requirements");
        foreach (var requirement in requirements)
        {
            string path = Path(S(requirement, "reportPath"));
            if (!stages.Any(s => S(s, "id") == S(requirement, "stage") && s.GetProperty("expectedOutputs").EnumerateArray().Any(o => o.GetString() == path)))
                throw Error("RequirementStage", "Every requirement resolves to a declared output of its exact stage.");
        }
        if (!requirements.Any(r => S(r, "kind") == "functional") || !requirements.Any(r => S(r, "kind") == "coverage")) throw Error("Requirements", "Every admitted plan retains functional and coverage obligations.");
        if (stages.Length >= 2 && new[] { "setup", "hold" }.Any(kind => !requirements.Any(r => S(r, "kind") == kind && S(r, "stage") == "placeRoute")))
            throw Error("Requirements", "A P&R plan cannot omit setup or hold obligations.");
    }

    private static void Result(JsonElement r)
    {
        var plan = Parse(r.GetProperty("plan")); var p = plan.Data;
        if (S(r, "planHash") != plan.Identity) throw Error("StalePlan", "Result plan content changed.");
        string life = S(r, "lifecycle"), outcome = S(r, "outcome");
        if (life is "Queued" or "Running") throw Error("Lifecycle", "Terminal result required; use status for live execution.");
        Outcome(life, outcome);
        bool passed = outcome == "Passed";
        if (r.GetProperty("goalSatisfied").GetBoolean() != passed || passed != (r.GetProperty("stopCause").ValueKind == JsonValueKind.Null)) throw Error("Outcome", "Success and retained non-success cause must agree with the goal outcome.");
        if (outcome == "Canceled" && S(r, "stopCause") != "CallerCancel" || outcome == "TimedOut" && S(r, "stopCause") != "Deadline") throw Error("StopCause", "Accepted stop cause differs from the lifecycle.");
        var stages = r.GetProperty("stages").EnumerateArray().ToArray();
        if (!stages.Select(s => S(s, "id")).SequenceEqual(p.GetProperty("stages").EnumerateArray().Select(s => S(s, "id")))) throw Error("StageInventory", "Result stages must exactly cover the ordered plan stages.");
        bool earlierIncomplete = false;
        foreach (var s in stages)
        {
            string state = S(s, "lifecycle"); var exit = s.GetProperty("exitCode");
            if (state == "Completed" && (exit.ValueKind != JsonValueKind.Number || exit.GetInt32() != 0) ||
                state is "Running" or "NotStarted" or "Unsupported" or "Unknown" && exit.ValueKind != JsonValueKind.Null ||
                state == "Failed" && exit.ValueKind == JsonValueKind.Number && exit.GetInt32() == 0) throw Error("StageExit", "Stage lifecycle and actual process exit are inconsistent.");
            if (earlierIncomplete && state != "NotStarted") throw Error("StageOrder", "A later stage cannot run after an incomplete predecessor.");
            earlierIncomplete |= state != "Completed";
            if (state == "Running") throw Error("Lifecycle", "A terminal result cannot contain a running stage.");
        }
        var artifacts = r.GetProperty("artifacts").EnumerateArray().ToArray();
        Unique(artifacts.Select(a => S(a, "logicalPath").ToLowerInvariant()), "artifacts");
        var limits = p.GetProperty("limits");
        if (artifacts.Length > limits.GetProperty("maxArtifacts").GetInt32() || artifacts.Sum(a => a.GetProperty("bytes").GetInt64()) > limits.GetProperty("storageBytes").GetInt64()) throw Error("ArtifactLimit", "Artifacts exceed selected count/storage limits.");
        foreach (var a in artifacts)
        {
            Artifact(a, p.GetProperty("ownerId").GetString()!, p.GetProperty("candidateId").GetString()!, S(r, "jobId"), S(r, "attemptId"), plan.Identity);
            if (!p.GetProperty("stages").EnumerateArray().Any(s => S(s, "id") == S(a, "stage") && s.GetProperty("expectedOutputs").EnumerateArray().Any(x => x.GetString() == S(a, "logicalPath")))) throw Error("WriteSet", "Artifact is outside its declared stage output set.");
            if (S(a, "kind") == "bitstream" && S(a, "stage") != "bitstream") throw Error("ArtifactStage", "Bitstream artifact cannot be attributed to an earlier stage.");
        }
        var checks = r.GetProperty("checks").EnumerateArray().ToArray();
        Unique(checks.Select(c => S(c, "requirementId")), "checks");
        var requirements = p.GetProperty("requirements").EnumerateArray().ToDictionary(x => S(x, "id"), StringComparer.Ordinal);
        foreach (var c in checks)
        {
            if (!requirements.TryGetValue(S(c, "requirementId"), out var expected)) throw Error("CheckInventory", "A check does not belong to the declared goal.");
            string state = S(c, "status"); var hash = c.GetProperty("reportHash");
            if (state is "Passed" or "Failed")
            {
                if (hash.ValueKind != JsonValueKind.String || !artifacts.Any(a => S(a, "kind") == "report" && S(a, "stage") == S(expected, "stage") && S(a, "logicalPath") == S(expected, "reportPath") && S(a, "sha256") == hash.GetString() && a.GetProperty("bytes").GetInt64() > 0))
                    throw Error("MissingReport", "Evaluated check requires a nonempty exact stage/path/hash-bound report artifact.");
                if (stages.Single(s => S(s, "id") == S(expected, "stage")).GetProperty("lifecycle").GetString() != "Completed") throw Error("CheckStage", "A check cannot claim evaluation from an uncompleted stage.");
            }
            else if (hash.ValueKind != JsonValueKind.Null) throw Error("CheckEvidence", "Unevaluated checks cannot carry evaluated report identities.");
        }
        var metrics = r.GetProperty("metrics").EnumerateArray().ToArray();
        Unique(metrics.Select(m => S(m, "stage") + ":" + S(m, "id")), "metrics");
        foreach (var metric in metrics)
        {
            string number = S(metric, "value");
            if (!decimal.TryParse(number, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var metricValue) ||
                S(metric, "unit") != "ns" && metricValue < 0 || S(metric, "unit") is "count" or "bytes" && number.Contains('.') ||
                !artifacts.Any(a => S(a, "kind") == "report" && S(a, "stage") == S(metric, "stage") && S(a, "sha256") == S(metric, "evidenceHash"))) throw Error("MetricEvidence", "Metric must retain a representable value/unit and its own stage report.");
        }
        if (passed && (life != "Completed" || S(p, "profileState") != "Qualified" || earlierIncomplete || checks.Length != requirements.Count || checks.Any(c => S(c, "status") != "Passed") ||
            !p.GetProperty("writeSet").EnumerateArray().Select(x => x.GetString()).ToHashSet(StringComparer.Ordinal).SetEquals(artifacts.Select(a => S(a, "logicalPath")))))
            throw Error("ContradictorySuccess", "Passed requires claimed qualification, all exact stages/requirements/reports and every declared output. Content still requires independent artifact verification.");
    }

    private static void Status(JsonElement d)
    {
        bool terminal = S(d, "lifecycle") is not ("Queued" or "Running");
        if (terminal != (d.GetProperty("outcome").ValueKind == JsonValueKind.String) || terminal != (d.GetProperty("terminalResult").ValueKind == JsonValueKind.Object)) throw Error("Lifecycle", "Live status has no result; terminal status requires its exact result reference.");
        if (terminal)
        {
            Outcome(S(d, "lifecycle"), S(d, "outcome")); var a = d.GetProperty("terminalResult");
            Artifact(a, S(d, "ownerId"), S(d, "candidateId"), S(d, "jobId"), S(d, "attemptId"), S(d, "planHash"));
            if (S(a, "kind") != "result" || S(a, "stage") != "job" || a.GetProperty("bytes").GetInt64() == 0) throw Error("TerminalReference", "Terminal status must refer to a nonempty job result.");
        }
    }

    private static void Page(JsonElement d)
    {
        int offset = d.GetProperty("offset").GetInt32(), limit = d.GetProperty("limit").GetInt32(), total = d.GetProperty("totalCount").GetInt32();
        var items = d.GetProperty("items").EnumerateArray().ToArray();
        if (offset > total || items.Length != Math.Min(limit, total - offset)) throw Error("Pagination", "Returned count does not reconcile with offset/limit/total.");
        bool more = offset + items.Length < total;
        if (d.GetProperty("hasMore").GetBoolean() != more || (d.GetProperty("nextOffset").ValueKind == JsonValueKind.Number) != more || more && d.GetProperty("nextOffset").GetInt32() != offset + items.Length) throw Error("Pagination", "Continuation must identify exactly the next bounded page.");
        Unique(items.Select(a => S(a, "logicalPath").ToLowerInvariant()), "artifacts");
        foreach (var item in items) Artifact(item, S(d, "ownerId"), S(d, "candidateId"), S(d, "jobId"), S(d, "attemptId"), S(d, "planHash"));
    }

    private static void Artifact(JsonElement a, string owner, string candidate, string job, string attempt, string plan)
    {
        Path(S(a, "logicalPath"));
        if (S(a, "ownerId") != owner || S(a, "candidateId") != candidate || S(a, "jobId") != job || S(a, "attemptId") != attempt || S(a, "planHash") != plan) throw Error("ForeignArtifact", "Artifact owner/job/attempt/candidate/full plan differs.");
    }
    private static void Outcome(string life, string outcome)
    {
        if (outcome == "Passed" && life != "Completed" || (life == "Canceled") != (outcome == "Canceled") || (life == "TimedOut") != (outcome == "TimedOut") || life == "Abandoned" && outcome != "Unknown") throw Error("Lifecycle", "Execution lifecycle and verification outcome are distinct but consistent.");
    }
    private static void Scalars(JsonElement d)
    {
        if (d.ValueKind == JsonValueKind.Array) { foreach (var x in d.EnumerateArray()) Scalars(x); return; }
        if (d.ValueKind != JsonValueKind.Object) return;
        foreach (var p in d.EnumerateObject())
        {
            if (p.Name is "ownerId" or "candidateId" or "parentCandidateId" or "jobId" or "attemptId" && p.Value.ValueKind == JsonValueKind.String)
                if (!Guid.TryParseExact(p.Value.GetString(), "D", out var id) || id == Guid.Empty) throw Error("Identifier", "Nonempty canonical opaque identity required.");
            if (p.Name == "seed")
            {
                string seed = p.Value.GetString()!;
                if (!ulong.TryParse(seed, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value.ToString(CultureInfo.InvariantCulture) != seed) throw Error("Seed", "Canonical unsigned UInt64 seed required.");
            }
            Scalars(p.Value);
        }
    }
    private static string Path(string path)
    {
        if (path.StartsWith('/') || path.Contains('\\') || path.Contains(':') || path.Split('/').Any(s => s is "" or "." or ".." || s.EndsWith('.'))) throw Error("LogicalPath", "Portable relative artifact identity required; local paths remain outside the wire.");
        foreach (string segment in path.Split('/'))
        {
            string stem = segment.Split('.')[0].ToUpperInvariant();
            if (new[] { "CON", "PRN", "AUX", "NUL" }.Contains(stem) || stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) && stem[3] is >= '1' and <= '9')
                throw Error("LogicalPath", "Reserved device filenames are not portable artifact identities.");
        }
        return path;
    }
    private static void Unique(IEnumerable<string> values, string kind)
    { var list = values.ToArray(); if (list.Distinct(StringComparer.Ordinal).Count() != list.Length) throw Error("Duplicate", "Duplicate " + kind + " identity."); }
    private static string S(JsonElement d, string name) => d.GetProperty(name).GetString()!;
    private static EdaContractException Error(string code, string message) => new(code, message);
    private static JsonElement ReadSchema()
    {
        using var stream = typeof(EdaWire).Assembly.GetManifestResourceStream("EdaContracts.v1.json") ?? throw new InvalidOperationException("EDA schema missing.");
        using var bytes = new MemoryStream(); stream.CopyTo(bytes); var schema = CanonicalJson.Parse(bytes.ToArray(), 262144); ClosedJsonSchema.EnsureSupported(schema); return schema;
    }
}
