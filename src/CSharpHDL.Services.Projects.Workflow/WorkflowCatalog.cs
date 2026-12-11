using System.Runtime.InteropServices;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using CSharpHDL.Eda;
using CSharpHDL.Protocol;
using CSharpHDL.ReferenceWorkflows;
using CSharpHDL.Traces;

namespace CSharpHDL.Services.Projects.Workflow;

public sealed record WorkflowOptions(string CurrentRoot, string WorkRoot, string BoardProfilePath, string? ToolRegistrationPath = null);

/// <summary>Shared bounded application. Clients send source and logical intent;
/// only trusted registration supplies filesystem/tool/process capabilities.</summary>
public sealed partial class WorkflowCatalog : IAsyncDisposable
{
    public const string ResourceId = "m29-r1-workflow-v1";
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly WorkflowOptions options;
    private readonly string ownerId = Guid.NewGuid().ToString("N"), ownerRoot;
    private readonly string[] sourceNames;
    private readonly (string Positive, string Negative) expectations;
    private readonly object gate = new();
    private WorkflowProject? current;
    private string? contextId;
    private int generation;
    private bool retired, disposed;
    private BuildPlan? buildPlan;
    private sealed record BuildPlan(BoardBundle Bundle, string CommonIdentity, string PlanIdentity, string ToolIdentity, string ToolRoots,
        int RouteProcessMilliseconds, string OptionIdentity, string ConstraintIdentity);

    public WorkflowCatalog(WorkflowOptions trusted)
    {
        expectations = WorkflowNativeTest.BindIndependentExpectation();
        options = trusted with { CurrentRoot = WorkflowProject.Full(trusted.CurrentRoot), WorkRoot = WorkflowProject.Full(trusted.WorkRoot),
            BoardProfilePath = WorkflowProject.Full(trusted.BoardProfilePath),
            ToolRegistrationPath = trusted.ToolRegistrationPath == null ? null : WorkflowProject.Full(trusted.ToolRegistrationPath) };
        WorkflowProject.Require(Directory.Exists(options.WorkRoot), "WorkRoot");
        sourceNames = WorkflowProject.Lines(Path.Combine(options.CurrentRoot, "sources.txt"), 10);
        WorkflowProject.Require(sourceNames.Length == 10 && sourceNames.All(p => p.Length == 6 && p.StartsWith("h/", StringComparison.Ordinal) && p.EndsWith(".cs", StringComparison.Ordinal)) &&
            sourceNames.Distinct(StringComparer.Ordinal).Count() == 10, "SourceInventory");
        ownerRoot = Path.Combine(options.WorkRoot, "owner-" + ownerId);
        // Owner work is explicit host registration, not a hardware build attempt.
        Directory.CreateDirectory(ownerRoot);
    }

    public string Dispatch(string json, CancellationToken cancellation = default)
    {
        string? requestId = null;
        try
        {
            var request = CanonicalJson.Parse(json, 65536);
            Closed(request, "schema", "requestId", "operation", "resourceId", "expectedContextId", "parameters");
            requestId = Id(request.GetProperty("requestId"));
            Need(request.GetProperty("schema").GetString() == "chdl.services.m29.request.v1", "SchemaVersion");
            Need(request.GetProperty("resourceId").GetString() == ResourceId, "ForeignResource");
            string operation = request.GetProperty("operation").GetString()!;
            var parameters = request.GetProperty("parameters"); cancellation.ThrowIfCancellationRequested();
            Need(!disposed, "DisposedHandle");
            object? data; string? replyContext = null;
            lock (gate)
            {
                if (operation == "m29.capabilities")
                {
                    Closed(parameters); Need(request.GetProperty("expectedContextId").ValueKind == JsonValueKind.Null, "DiscoveryContext");
                    data = new { schema = "chdl.services.m29.capabilities.v1", ownerId, resourceId = ResourceId,
                        worker = new { processId = Environment.ProcessId,
                            startedUtc = System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime().ToString("O"),
                            framework = RuntimeInformation.FrameworkDescription, architecture = RuntimeInformation.ProcessArchitecture.ToString(),
                            applicationAssemblySha256 = WorkflowProject.HashFile(typeof(WorkflowCatalog).Assembly.Location) },
                        operations = new[] { "m29.evaluate", "m29.retire", "m29.test.start", "m29.inspect", "m29.export.start", "m29.build.plan", "m29.build.start", "m29.job.status", "m29.job.cancel", "m29.job.release", "m29.artifacts", "m29.artifact.read" },
                        sourceAuthority = "Explicit saved evaluation required", nativeProfile = "m17-v1", nativeSchema = 4,
                        hardwareBuild = new { available = QualifiedHost && options.ToolRegistrationPath != null,
                            readiness = !QualifiedHost ? "R1HostUnqualified" : options.ToolRegistrationPath == null ? "ToolRegistrationRequired" : "RegistrationAndFullExecutionRequired",
                            synthesisOnlyIsSuccess = false, programming = "NotEvaluated", deviceActions = 0 },
                        limits = new { requestBytes = 65536, replyBytes = 262144, sourceFiles = 10, sourceBytes = 65536,
                            evaluations = 16, activeJobs = 1, retainedJobs = RetainedJobLimit, requestReceipts = RequestReceiptLimit,
                            ownerStoreBytes = StoreLimit, automaticRetries = 0, artifactChunkBytes = 65536, wholeBuildSeconds = 1200,
                            ownedBuildBytes = 536870912 },
                        usage = new { retainedJobs = jobs.Values.Count(job => job.State != "Released"), requestReceipts = keys.Count,
                            ownedBytes = jobs.Values.Any(job => !job.Task.IsCompleted) ? (long?)null : MeasureOwner() } };
                }
                else if (operation == "m29.evaluate")
                {
                    Need(request.GetProperty("expectedContextId").ValueKind == JsonValueKind.Null, "EvaluationContext");
                    Closed(parameters, "sources", "projectHash"); NoActiveJob();
                    Need(generation < 16, "EvaluationLimit");
                    string projectName = WorkflowProject.Text(Path.Combine(options.CurrentRoot, "project-name.txt"), 256).Trim();
                    Need(projectName == Path.GetFileName(projectName), "ProjectName");
                    Need(parameters.GetProperty("projectHash").GetString() == WorkflowProject.HashFile(Path.Combine(options.CurrentRoot, "Project.csproj")), "StaleConfiguration");
                    var sources = ReadSourceIntent(parameters.GetProperty("sources"));
                    string root = Path.Combine(ownerRoot, "source-" + ++generation);
                    Directory.CreateDirectory(Path.Combine(root, "h"));
                    File.Copy(Path.Combine(options.CurrentRoot, "Project.csproj"), Path.Combine(root, projectName));
                    foreach (var source in sources) File.WriteAllText(Path.Combine(root, source.Key), source.Value, new UTF8Encoding(false, true));
                    // Retire before attempting admission. A failed new compilation
                    // never leaves the preceding source context current.
                    retired = true; buildPlan = null;
                    var project = new WorkflowProject(new(root, options.CurrentRoot, ownerRoot, options.BoardProfilePath), cancellation);
                    current = project;
                    contextId = Identity(new { schema = "chdl.services.m29.context-binding.v1", ownerId, generation, source = project.CommonSourceIdentity });
                    retired = false;
                    data = new { schema = "chdl.services.m29.current-project.v1", contextId, ownerId, generation,
                        commonSourceIdentity = project.CommonSourceIdentity, commonSource = project.CommonSource, current = true };
                }
                else if (operation is "m29.job.status" or "m29.job.cancel" or "m29.job.release" or "m29.artifacts" or "m29.artifact.read")
                {
                    data = JobControl(operation, request.GetProperty("expectedContextId"), parameters, cancellation);
                    replyContext = request.GetProperty("expectedContextId").GetString();
                }
                else
                {
                    var project = RequireCurrent(request.GetProperty("expectedContextId"), cancellation);
                    switch (operation)
                    {
                        case "m29.retire":
                            Closed(parameters, "reason"); Need(parameters.GetProperty("reason").GetString() is "dirty" or "saved" or "closed", "RetirementReason");
                            retired = true; buildPlan = null;
                            foreach (var job in jobs.Values.Where(j => !j.Task.IsCompleted)) job.Cancellation.Cancel();
                            data = new { retired = true, current = false, reason = parameters.GetProperty("reason").GetString() }; break;
                        case "m29.test.start":
                            Closed(parameters, "caseId", "idempotencyKey");
                            string caseId = parameters.GetProperty("caseId").GetString()!;
                            Need(caseId is "uart-start-low" or "intentional-uart-start-high", "TestCase");
                            data = Start("test", Id(parameters.GetProperty("idempotencyKey")), caseId, project, async (job, token) =>
                            {
                                await Task.Yield();
                                var native = new WorkflowNativeTest(project, caseId == "uart-start-low" ? expectations.Positive : expectations.Negative, caseId, token);
                                job.Native = native; WriteFiles(job.Root, native.Artifacts);
                                return native.Verdict;
                            }); break;
                        case "m29.inspect":
                            Closed(parameters, "jobId"); var inspected = OwnedJob(Id(parameters.GetProperty("jobId")), request.GetProperty("expectedContextId"));
                            Need(inspected.Task.IsCompleted && inspected.Native != null && inspected.State == "Completed", "TraceUnavailable");
                            data = inspected.Native!.Inspect(cancellation); break;
                        case "m29.export.start":
                            Closed(parameters, "idempotencyKey");
                            data = Start("export", Id(parameters.GetProperty("idempotencyKey")), "both", project, async (job, token) =>
                            {
                                await Task.Yield(); var files = project.Export(token); WriteFiles(job.Root, files);
                                var manifest = JsonSerializer.SerializeToElement(new { schema = "chdl.services.m29.export-manifest.v1",
                                    source = project.CommonSourceIdentity, files = files.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p =>
                                        new { path = p.Key, bytes = p.Value.Length, sha256 = WorkflowProject.Hash(p.Value) }), comparison = "NotEvaluated" });
                                return new { manifestIdentity = CanonicalJson.Hash(manifest), manifest };
                            }); break;
                        case "m29.build.plan":
                            Need(parameters.ValueKind == JsonValueKind.Object, "RequestShape");
                            int routeProcessMilliseconds = BoardEdaPlan.DefaultRouteProcessMilliseconds;
                            if (parameters.TryGetProperty("routeProcessMilliseconds", out var routeBudget))
                            {
                                Closed(parameters, "routeProcessMilliseconds");
                                Need(routeBudget.ValueKind == JsonValueKind.Number && routeBudget.TryGetInt32(out routeProcessMilliseconds) &&
                                    routeProcessMilliseconds is >= BoardEdaPlan.MinimumRouteProcessMilliseconds and <= BoardEdaPlan.DefaultRouteProcessMilliseconds,
                                    "RouteProcessBudget");
                            }
                            else Closed(parameters);
                            NoActiveJob(); var tools = RegisterTools(cancellation); var bundle = project.PlanBoard(cancellation);
                            var passive = CanonicalJson.Parse(bundle.PlanJson, 65536);
                            var constraints = new { target = passive.GetProperty("target"), constraints = passive.GetProperty("constraints"),
                                files = passive.GetProperty("files").EnumerateArray().Where(file =>
                                    file.GetProperty("path").GetString() is "board/pins.lpf" or "board/clock.sdc").ToArray() };
                            string constraintIdentity = Identity(constraints);
                            var buildOptions = new { candidate = 1, seed = 1, routeProcessMilliseconds, maximumAttempts = 1, automaticRetries = 0 };
                            string optionIdentity = Identity(buildOptions);
                            var common = JsonSerializer.SerializeToElement(new { schema = "chdl.services.m29.build-manifest.v1",
                                scenario = "m29-r1-edit-to-timing-gated-bitstream-v2", sourceIdentity = project.CommonSourceIdentity,
                                source = project.CommonSource, boardPlanSha256 = bundle.PlanSha256,
                                toolProfile = tools.Profile, toolProfileIdentity = tools.Identity,
                                stages = new[] { "functional-native-and-two-hdl", "binary-functional", "synthesis-mapping", "route", "complete-timing", "gated-bitstream" },
                                candidate = 1, seed = 1, maximumAttempts = 1, automaticRetries = 0, buildOptions, optionIdentity, constraints, constraintIdentity,
                                buildSeconds = 1200, ownedBuildBytes = 536870912, programming = "NotEvaluated", deviceActions = 0 });
                            string commonId = CanonicalJson.Hash(common);
                            var binding = new { schema = "chdl.services.m29.build-binding.v1", ownerId, contextId, generation, commonManifestIdentity = commonId };
                            string planId = Identity(binding); buildPlan = new(bundle, commonId, planId, tools.Identity, tools.Roots,
                                routeProcessMilliseconds, optionIdentity, constraintIdentity);
                            data = new { commonManifestIdentity = commonId, commonManifest = common, planIdentity = planId, binding }; break;
                        case "m29.build.start":
                            Closed(parameters, "planIdentity", "commonManifestIdentity", "idempotencyKey");
                            string key = Id(parameters.GetProperty("idempotencyKey"));
                            string requestedPlan = Id(parameters.GetProperty("planIdentity")), requestedManifest = Id(parameters.GetProperty("commonManifestIdentity"));
                            string intent = Identity(new { planIdentity = requestedPlan, commonManifestIdentity = requestedManifest });
                            if (Replay("build", key, intent, project) is { } replay) { data = replay; break; }
                            Need(buildPlan != null && requestedPlan == buildPlan.PlanIdentity && requestedManifest == buildPlan.CommonIdentity, "BuildManifestMismatch");
                            var selected = buildPlan!; var freshTools = RegisterTools(cancellation);
                            Need(freshTools.Identity == selected.ToolIdentity, "BuildToolChanged");
                            data = Start("build", key, intent, project, async (job, token) =>
                            {
                                var result = await project.BuildAsync(selected.Bundle.PlanJson, selected.Bundle.PlanSha256, selected.ToolRoots,
                                    Path.Combine(job.Root, "build"), selected.RouteProcessMilliseconds, token).ConfigureAwait(false);
                                using var report = JsonDocument.Parse(result.ReportJson);
                                bool confirmed = report.RootElement.GetProperty("eda").GetProperty("terminationConfirmed").GetBoolean();
                                bool success = confirmed && result.Success;
                                string resultCode = success ? "R1BuildVerified" : result.Eda.Code == "R1BuildVerified" ? "R1OwnedResultNotCurrent" : result.Eda.Code;
                                var receipt = new { status = resultCode, commonManifestIdentity = selected.CommonIdentity,
                                    planIdentity = selected.PlanIdentity, report = "build/build-report.json",
                                    timing = success ? "build/eda/work/reports/timing.json" : null,
                                    bitstream = success ? "build/eda/work/build/design.bit" : null,
                                    stages = result.Eda.Stages.Select(stage => new { stage.Stage, stage.Code, stage.ExitCode,
                                        stage.TerminationConfirmed, stage.StdoutSha256, stage.StderrSha256,
                                        stdout = $"build/eda/logs/{stage.Stage}.stdout.bin", stderr = $"build/eda/logs/{stage.Stage}.stderr.bin" }).ToArray(),
                                    programming = "NotEvaluated", deviceActions = 0 };
                                lock (gate) job.Result = receipt;
                                Need(confirmed, "StopUnconfirmed");
                                token.ThrowIfCancellationRequested();
                                Need(success, resultCode);
                                return receipt;
                            }, new { planIdentity = selected.PlanIdentity, commonManifestIdentity = selected.CommonIdentity,
                                optionIdentity = selected.OptionIdentity, constraintIdentity = selected.ConstraintIdentity,
                                routeProcessMilliseconds = selected.RouteProcessMilliseconds, toolProfileIdentity = selected.ToolIdentity,
                                boardPlanSha256 = selected.Bundle.PlanSha256, automaticRetries = 0 }); break;
                        default: throw Error("UnsupportedOperation", TraceOperationResult.Unsupported);
                    }
                }
            }
            return Reply(requestId, "Succeeded", data, null, replyContext);
        }
        catch (Exception error) when (error is not OutOfMemoryException and not StackOverflowException)
        {
            var mapped = Map(error); return Reply(requestId, mapped.Outcome, null,
                new { code = mapped.Code, message = "The shared R1 operation could not complete. Check current source, capability and registered tool evidence." });
        }
    }

    private WorkflowProject RequireCurrent(JsonElement expected, CancellationToken token)
    {
        Need(current != null && !retired && expected.ValueKind == JsonValueKind.String && expected.GetString() == contextId, "StaleContext");
        _ = current!.ReadCurrent(token); return current;
    }

    private Dictionary<string, string> ReadSourceIntent(JsonElement value)
    {
        Need(value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 10, "SourceInventory");
        var result = new Dictionary<string, string>(StringComparer.Ordinal); int bytes = 0;
        foreach (var source in value.EnumerateArray())
        {
            Closed(source, "path", "sha256", "text"); string path = source.GetProperty("path").GetString()!;
            string text = source.GetProperty("text").GetString()!;
            Need(sourceNames.Contains(path, StringComparer.Ordinal) && result.TryAdd(path, text), "SourceInventory");
            var raw = new UTF8Encoding(false, true).GetBytes(text); bytes += raw.Length;
            Need(bytes <= 65536 && WorkflowProject.Hash(raw) == source.GetProperty("sha256").GetString(), "SourceIdentity");
        }
        return result;
    }

    private static bool QualifiedHost => OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
    private (string Roots, string Identity, JsonElement Profile) RegisterTools(CancellationToken token)
    {
        Need(QualifiedHost, "R1HostUnqualified"); Need(options.ToolRegistrationPath != null, "ToolRegistrationRequired");
        string roots = WorkflowProject.Text(options.ToolRegistrationPath!, 65536); var document = CanonicalJson.Parse(roots, 65536);
        bool modern = document.TryGetProperty("schema", out var schema) && schema.ValueKind == JsonValueKind.String && schema.GetString() == "chdl.r1.tool-roots.v2";
        Closed(document, modern ? ["schema", "vhdlHostProfile", "hdlRoot", "ossRoot", "ossArchive", "openStaRoot"] : ["schema", "hdlRoot", "ossRoot", "ossArchive", "openStaRoot"]);
        Need(modern ? document.GetProperty("vhdlHostProfile").GetString() == BoardWorkflow.M29HostProfileId :
            document.GetProperty("schema").GetString() == "chdl.r1.tool-roots.v1", "ToolRegistrationShape");
        string Read(string name) => WorkflowProject.Full(document.GetProperty(name).GetString()!);
        var eda = BoardEdaRegistration.Create(new(Read("ossRoot"), Read("ossArchive"), Read("openStaRoot")), token);
        var hdl = FunctionalToolRegistration.Create(Read("hdlRoot"), eda,
            modern ? FunctionalHostProfile.Clang2100411Sdk272 : FunctionalHostProfile.LegacyNative, token);
        var profile = JsonSerializer.SerializeToElement(new { schema = "chdl.services.m29.tool-profile.v1",
            eda = eda.Descriptor, hdlIdentity = hdl.Identity, verilogProfile = hdl.VerilogProfileIdentity,
            vhdlProfile = hdl.VhdlProfileIdentity, vhdlHostProfile = hdl.VhdlHostProfileIdentity });
        return (roots, CanonicalJson.Hash(profile), profile);
    }

    private static void Closed(JsonElement value, params string[] fields)
    {
        Need(value.ValueKind == JsonValueKind.Object, "RequestShape"); var names = value.EnumerateObject().Select(p => p.Name).ToArray();
        Need(names.Length == fields.Length && names.ToHashSet(StringComparer.Ordinal).SetEquals(fields), "RequestShape");
    }
    private static string Id(JsonElement value)
    {
        Need(value.ValueKind == JsonValueKind.String, "LogicalIdentity"); string id = value.GetString()!;
        Need(id.Length is > 0 and <= 192 && !id.Any(char.IsControl) && !id.Any(char.IsWhiteSpace) && !id.Contains('\\') && !id.Contains(':') &&
            !id.StartsWith('/') && !id.Split('/').Any(p => p is "" or "." or ".."), "LogicalIdentity"); return id;
    }
    private static string Identity(object value) => CanonicalJson.Hash(JsonSerializer.SerializeToElement(value, Json));
    private string Reply(string? id, string outcome, object? data, object? error, string? boundContext = null)
    {
        string reply = JsonSerializer.Serialize(new { schema = "chdl.services.m29.reply.v1", requestId = id, outcome, resourceId = ResourceId, contextId = boundContext ?? contextId, data, error }, Json);
        if (Encoding.UTF8.GetByteCount(reply) > 262144)
            return JsonSerializer.Serialize(new { schema = "chdl.services.m29.reply.v1", requestId = id, outcome = "ResourceLimit", resourceId = ResourceId,
                contextId, data = (object?)null, error = new { code = "ReplyLimit", message = "Use bounded artifact reads." } }, Json);
        return reply;
    }
    private static ServiceContractException Error(string code, TraceOperationResult outcome = TraceOperationResult.InvalidRequest)
        => new(code, "Shared R1 workflow request rejected.", outcome);
    private static void Need([DoesNotReturnIf(false)] bool value, string code)
    { if (!value) throw Error(code, code.StartsWith("Stale", StringComparison.Ordinal) ? TraceOperationResult.Stale : code is "R1HostUnqualified" or "ToolRegistrationRequired" ? TraceOperationResult.Unavailable : TraceOperationResult.InvalidRequest); }
    private static (string Code, string Outcome) Map(Exception error) => error switch {
        ServiceContractException e => (e.Code, e.Outcome.ToString()),
        ProtocolContractException e => (e.Code, "InvalidRequest"),
        CSharpHDL.Runner.Native.NativeContractException e => (e.Code, e.Outcome.ToString()),
        BoardException e => (e.Code, "Unavailable"), FunctionalException e => (e.Code, "Unavailable"),
        BoardEdaException e => (e.Code, "Unavailable"), EdaJobException e => (e.Code, "Unavailable"),
        CSharpHDL.Verilog.VerilogAdmissionException e => (e.Code, e.Status.ToString()),
        CSharpHDL.Verilog.VerilogContractException e => (e.Code, e.Status.ToString()),
        CSharpHDL.Vhdl.VhdlAdmissionException e => (e.Code, e.Status.ToString()),
        CSharpHDL.Vhdl.VhdlContractException e => (e.Code, e.Status.ToString()),
        OperationCanceledException => ("Canceled", "Canceled"),
        JsonException or ArgumentException or KeyNotFoundException or FormatException => ("RequestShape", "InvalidRequest"),
        _ => ("ProviderUnavailable", "Unavailable") };
}
