using System.Text;
using System.Text.Json;
using CSharpHDL.Protocol;

namespace CSharpHDL.Eda;

public sealed class EdaPlanningException(string code, string message, EdaDocument? validation = null) : Exception(message)
{
    public string Code { get; } = code;
    public EdaDocument? Validation { get; } = validation;
}

/// <summary>Pure deterministic planning over explicit declarative adapter data. No host/tool/path discovery or execution.</summary>
public static class EdaOfflinePlanner
{
    public static EdaDocument Generate(EdaDocument request, string expectedInputHash, EdaDocument binding, EdaDocument timing, EdaExpectedProfileContext expected)
    {
        if (request.Schema != "chdl.eda.offline-request.v1") throw Error("PlannerRequest", "An explicit offline planner request is required.");
        if (request.Identity != expectedInputHash) throw Error("StalePlannerInput", "Candidate request differs from the independently retained complete input identity.");
        var r = request.Data;
        if (S(r, "bindingHash") != binding.Identity || S(r, "timingHash") != timing.Identity || S(r, "modelHash") != expected.DesignHash) throw Error("PlannerContext", "Actual declared binding/timing/model inputs differ.");
        var adapter = r.GetProperty("adapter");
        string adapterHash = CanonicalJson.Hash(adapter);
        if (S(r, "adapterHash") != adapterHash || expected.AdapterHash != adapterHash) throw Error("PlannerAdapter", "Adapter templates differ from the exact retained adapter identity.");
        var validation = EdaProfileValidator.Validate(binding, timing, expected);
        if (S(validation.Data, "outcome") != "ValidProvisional") throw Error("ProfileNotValid", "Declared binding/requirements are incomplete, unsupported or stale.", validation);

        var sourceFiles = r.GetProperty("sourceFiles"); var exportFiles = r.GetProperty("exportFiles");
        var sourcePaths = sourceFiles.EnumerateArray().Select(f => S(f, "logicalPath")).ToHashSet(StringComparer.Ordinal);
        var exportPaths = exportFiles.EnumerateArray().Select(f => S(f, "logicalPath")).ToHashSet(StringComparer.Ordinal);
        var allPaths = sourceFiles.EnumerateArray().Concat(exportFiles.EnumerateArray()).Select(f => S(f, "logicalPath")).ToList();
        string constraintsPath = CheckPath(S(r, "constraintsPath")), manifestPath = CheckPath(S(r, "manifestPath"));
        allPaths.Add(constraintsPath); allPaths.Add(manifestPath);
        var templates = adapter.GetProperty("stages").EnumerateArray().ToArray(); int count = r.GetProperty("stageCount").GetInt32();
        string[] order = ["synthesis", "placeRoute", "bitstream"];
        if (count > templates.Length || !templates.Select(x => S(x, "id")).SequenceEqual(order.Take(templates.Length))) throw Error("PlannerStageOrder", "Adapter must declare a complete ordered prefix and every requested stage.");
        var outputs = new Dictionary<string, (int Stage, JsonElement Output)>(StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            foreach (var output in templates[i].GetProperty("outputs").EnumerateArray())
            {
                if (!outputs.TryAdd(S(output, "id"), (i, output))) throw Error("PlannerOutputIdentity", "Output identifiers must be globally unique.");
                allPaths.Add(S(output, "logicalPath"));
                if (S(output, "kind") == "bitstream" && i != 2) throw Error("PlannerArtifactStage", "Bitstream output cannot originate from an earlier stage.");
            }
            string handoff = S(templates[i], "handoffId");
            if (!outputs.TryGetValue(handoff, out var h) || h.Stage != i) throw Error("PlannerLineage", "Every stage names its own declared handoff artifact.");
            string? input = N(templates[i], "inputArtifactId");
            if (i == 0 ? input is not null : input != S(templates[i-1], "handoffId")) throw Error("PlannerLineage", "Every later stage must consume its immediate predecessor's exact handoff.");
        }
        foreach (string path in allPaths) CheckPath(path);
        if (allPaths.Distinct(StringComparer.OrdinalIgnoreCase).Count() != allPaths.Count || allPaths.Any(a => allPaths.Any(b => b.StartsWith(a + "/", StringComparison.OrdinalIgnoreCase)))) throw Error("PlannerPathCollision", "Input/generated/execution output paths must be unique and nonoverlapping.");
        var parameters = r.GetProperty("parameters"); var options = r.GetProperty("options");
        foreach (var value in parameters.EnumerateObject().Concat(options.EnumerateObject()))
            if (value.Value.GetString() is not { Length: > 0 } text || !char.IsAsciiLetterOrDigit(text[0]) && text[0] != '_') throw Error("PlannerParameter", "Argument value cannot become an option prefix or implicit path.");

        var constraintPayload = CanonicalJson.Parse(JsonSerializer.Serialize(new { schema = "chdl.eda.declared-constraints.v1", binding = binding.Data, requirements = timing.Data, validation = validation.Data, actualQualification = "NotEstablished" }));
        string constraints = CanonicalJson.Canonical(constraintPayload), constraintsHash = EdaPlannerWire.HashText(constraints);
        var vectors = new List<object>(); var stages = new List<object>(); var checks = new List<object>(); var writeSet = new List<string>();
        var usedParameters = new HashSet<string>(StringComparer.Ordinal); var usedOptions = new HashSet<string>(StringComparer.Ordinal);
        var usedExports = new HashSet<string>(StringComparer.Ordinal); var checkIds = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            var stage = templates[i]; var args = new List<string>(); bool hasConstraints = false, hasSeed = false, hasParent = i == 0;
            foreach (var token in stage.GetProperty("arguments").EnumerateArray())
            {
                string kind = S(token, "kind"), key = S(token, "value"), value;
                switch (kind)
                {
                    case "Literal": value = key; break;
                    case "Source": if (!sourcePaths.Contains(key)) throw Error("PlannerResource", "Unknown explicit source resource."); value = key; break;
                    case "Export": if (!exportPaths.Contains(key)) throw Error("PlannerResource", "Unknown explicit exported RTL resource."); if (i == 0) usedExports.Add(key); value = key; break;
                    case "Constraints": if (key != "manifest") throw Error("PlannerResource", "Only the complete declared constraint manifest is admitted."); value = constraintsPath; hasConstraints = true; break;
                    case "Output":
                        if (!outputs.TryGetValue(key, out var output) || output.Stage > i) throw Error("PlannerResource", "Unknown or future output artifact reference.");
                        value = S(output.Output, "logicalPath"); if (key == N(stage, "inputArtifactId")) hasParent = true; break;
                    case "Parameter": if (!parameters.TryGetProperty(key, out var p)) throw Error("PlannerParameter", "Unspecified argument parameter; no default is inferred."); value = p.GetString()!; usedParameters.Add(key); break;
                    case "Option": if (!options.TryGetProperty(key, out var o)) throw Error("PlannerOption", "Unspecified adapter option; no default is inferred."); value = o.GetString()!; usedOptions.Add(key); break;
                    case "Seed": if (key != "seed") throw Error("PlannerSeed", "Explicit canonical seed token required."); value = S(r, "seed"); hasSeed = true; break;
                    default: throw Error("PlannerToken", "Unknown adapter argument token.");
                }
                args.Add(value);
            }
            if (!hasConstraints || !hasParent || i == 1 && !hasSeed) throw Error("PlannerStageInputs", "Every stage needs unchanged full constraints and parentage; P&R also requires its explicit seed.");
            var expectedOutputs = stage.GetProperty("outputs").EnumerateArray().Select(x => S(x, "logicalPath")).ToArray();
            writeSet.AddRange(expectedOutputs);
            foreach (var check in stage.GetProperty("checks").EnumerateArray())
            {
                if (!checkIds.Add(S(check, "id"))) throw Error("PlannerCheck", "Required check identities must be globally unique.");
                if (!outputs.TryGetValue(S(check, "reportOutputId"), out var output) || output.Stage != i || S(output.Output, "kind") != "report") throw Error("PlannerCheck", "Each check names its own exact stage report output.");
                string scopeHash = CanonicalJson.Hash(CanonicalJson.Parse(JsonSerializer.Serialize(new { goalHash = expected.GoalHash, modelHash = expected.DesignHash, inventoryHash = expected.InventoryHash, requirementsHash = expected.RequirementsHash, stage = S(stage,"id"), kind = S(check,"kind") })));
                checks.Add(new { id = S(check,"id"), stage = S(stage,"id"), kind = S(check,"kind"), scopeHash, reportPath = S(output.Output,"logicalPath") });
            }
            stages.Add(new { id = S(stage,"id"), toolId = S(stage,"toolId"), toolHash = S(stage,"toolHash"), expectedOutputs });
            vectors.Add(new { id = S(stage,"id"), toolId = S(stage,"toolId"), toolHash = S(stage,"toolHash"), constraintsHash, arguments = args, expectedOutputs });
        }
        if (!usedExports.SetEquals(exportPaths) || !usedParameters.SetEquals(parameters.EnumerateObject().Select(x => x.Name)) || !usedOptions.SetEquals(options.EnumerateObject().Select(x => x.Name))) throw Error("PlannerUnusedInput", "A supplied export, parameter or option would be silently unused.");
        var toolClosure = templates.Select(s => new { id = S(s,"id"), toolId = S(s,"toolId"), toolHash = S(s,"toolHash") });
        var requirements = CanonicalJson.Parse(JsonSerializer.Serialize(checks));
        var limits = r.GetProperty("limits");
        // The accepted v1 options map is finite. Bind the complete planner request,
        // including parameter values and generated names, without dropping options
        // or inventing an unbounded namespace in that unchanged wire contract.
        var planOptions = CanonicalJson.Parse(JsonSerializer.Serialize(new { adapterOptionsHash = CanonicalJson.Hash(options), plannerInputHash = request.Identity }));
        var context = new
        {
            sourceHash = CanonicalJson.Hash(sourceFiles), modelHash = S(r,"modelHash"), exportHash = CanonicalJson.Hash(exportFiles),
            targetHash = CanonicalJson.Hash(binding.Data.GetProperty("board")), boardProfileHash = binding.Identity,
            toolProfileHash = CanonicalJson.Hash(CanonicalJson.Parse(JsonSerializer.Serialize(toolClosure))), databaseHash = S(binding.Data.GetProperty("package"),"databaseHash"), libraryHash = S(r,"libraryHash"),
            optionsHash = CanonicalJson.Hash(planOptions), constraintsHash, goalHash = expected.GoalHash, requirementsHash = CanonicalJson.Hash(requirements), limitsHash = CanonicalJson.Hash(limits), adapterHash
        };
        var plan = EdaWire.Create(new { schema = "chdl.eda.plan.v1", profile = EdaWire.Profile, context, ownerId = S(r,"ownerId"), candidateId = S(r,"candidateId"), parentCandidateId = N(r,"parentCandidateId"),
            profileState = S(r,"environmentState"), qualificationEvidenceHash = (string?)null, seed = S(r,"seed"), options = planOptions, limits, stages, requirements, writeSet });
        var blocked = new List<string> { "board-unverified", "tool-profile-unverified", "timing-unqualified", "synthesis-profile-unqualified" };
        if (S(r,"environmentState") == "Unavailable") blocked.Add("tools-unavailable");
        if (S(r,"environmentState") == "Unsupported") blocked.Add("adapter-unsupported");
        var constraintFile = File(constraintsPath, constraints);
        var manifestData = CanonicalJson.Parse(JsonSerializer.Serialize(new { schema = "chdl.eda.offline-manifest.v1", inputHash = request.Identity, planHash = plan.Identity, validationHash = validation.Identity,
            plan = plan.Data, stages = vectors, planningRequest = r, inputs = new { sourceFiles, exportFiles, constraints = new { logicalPath = constraintsPath, sha256 = constraintsHash, bytes = Encoding.UTF8.GetByteCount(constraints) } }, startAllowed = false, blockedReasons = blocked }));
        string manifest = CanonicalJson.Canonical(manifestData);
        long inputBytes = sourceFiles.EnumerateArray().Concat(exportFiles.EnumerateArray()).Sum(f => f.GetProperty("bytes").GetInt64());
        if (inputBytes + Encoding.UTF8.GetByteCount(constraints) + Encoding.UTF8.GetByteCount(manifest) > limits.GetProperty("storageBytes").GetInt64()) throw Error("PlannerStorageLimit", "Declared inputs/generated files exceed selected storage before execution.");
        return EdaPlannerWire.Create(new { schema = "chdl.eda.offline-plan.v1", profile = "m12-offline-planner-v1", inputHash = request.Identity,
            bindingHash = binding.Identity, timingHash = timing.Identity, validationHash = validation.Identity, plan = plan.Data, planHash = plan.Identity, stages = vectors,
            files = new[] { constraintFile, File(manifestPath, manifest) }, startAllowed = false, blockedReasons = blocked });
    }

    public static void ValidateForInputs(EdaDocument result, EdaDocument request, string expectedInputHash, EdaDocument binding, EdaDocument timing, EdaExpectedProfileContext expected)
    {
        if (result.Schema != "chdl.eda.offline-plan.v1" || result.Identity != Generate(request, expectedInputHash, binding, timing, expected).Identity) throw Error("PlannerResultContext", "Offline result differs from the retained complete inputs and repeated deterministic generation.");
    }

    internal static string CheckPath(string path)
    {
        if (string.IsNullOrEmpty(path) || !char.IsAsciiLetterOrDigit(path[0]) && path[0] != '_' || path.Contains('\\') || path.Contains(':') || path.Split('/').Any(s => s is "" or "." or ".." || s.EndsWith('.'))) throw Error("PlannerPath", "Explicit portable relative resource/output name required, without option prefixes or traversal.");
        foreach (string segment in path.Split('/'))
        {
            string stem = segment.Split('.')[0].ToUpperInvariant();
            if (new[] { "CON", "PRN", "AUX", "NUL" }.Contains(stem) || stem.Length == 4 && (stem.StartsWith("COM",StringComparison.Ordinal) || stem.StartsWith("LPT",StringComparison.Ordinal)) && stem[3] is >= '1' and <= '9') throw Error("PlannerPath", "Reserved device name is not a resource path.");
        }
        return path;
    }
    private static object File(string path, string content) => new { logicalPath = path, sha256 = EdaPlannerWire.HashText(content), bytes = Encoding.UTF8.GetByteCount(content), content };
    private static string S(JsonElement value, string key) => value.GetProperty(key).GetString()!;
    private static string? N(JsonElement value, string key) => value.GetProperty(key).ValueKind == JsonValueKind.Null ? null : S(value,key);
    private static EdaPlanningException Error(string code, string message, EdaDocument? report = null) => new(code,message,report);
}
