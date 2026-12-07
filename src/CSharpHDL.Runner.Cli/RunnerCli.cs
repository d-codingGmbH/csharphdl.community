using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CSharpHDL.Runner.Worker;

namespace CSharpHDL.Runner.Cli;

public static class RunnerCli
{
    private static readonly string[] Global = ["maxConcurrentRuns", "maxQueuedRuns", "maxRetainedRuns", "maxStoreBytes", "retentionHours"];
    private static readonly Dictionary<string, (string Group, string Field)> Budgets = new()
    {
        ["max-concurrent"] = ("runner", "maxConcurrentRuns"), ["max-queued"] = ("runner", "maxQueuedRuns"),
        ["max-retained"] = ("runner", "maxRetainedRuns"), ["store-bytes"] = ("runner", "maxStoreBytes"), ["retention-hours"] = ("runner", "retentionHours"),
        ["wall-ms"] = ("runner", "wallTimeMs"), ["cancel-grace-ms"] = ("runner", "cancelGraceMs"),
        ["max-work"] = ("native", "maxWork"), ["max-events"] = ("native", "maxEvents"), ["max-observations"] = ("native", "maxObservations"),
        ["result-bytes"] = ("runner", "maxResultBytes"), ["capture-bytes"] = ("runner", "maxCapturedInputBytes"), ["horizon-fs"] = ("runner", "maxVirtualTime")
    };
    private static RunnerContractException Error(string code, string message) => new(code, message);
    public static int Exit(string outcome) => outcome switch
    { "Passed" => 0, "AssertionFailed" => 10, "RuntimeFailed" => 11, "Canceled" => 12, "TimedOut" => 13,
      "Unsupported" => 20, "MissingPrerequisite" => 21, "Incomplete" => 22, "ResourceLimit" => 23, "InternalFailure" => 24, _ => 25 };

    public static int Run(string[] args)
    {
        string operation = "run";
        try
        {
            if (args.Length == 1 && args[0] is "--help" or "help")
            {
                Console.Error.WriteLine("CHDL runner: capabilities | cases | run | start | status | cancel | result | cleanup | replay | json\n" +
                    "Simulation: simulate --model FILE --model-sha256 SHA256 --inputs FILE|- [--trace none|window|full]\n" +
                    "Recording: trace-read --input FILE [--from-fs UINT128 --to-fs UINT128]\n" +
                    "Execution: --source-root ABS --store ABS --case ID --key ID [--seed UINT64] [--cycles 1..256]\n" +
                    "Control: --source-root ABS --store ABS --run GUID [--attempt GUID --request-id SHA256]\n" +
                    "Wire: OP --request FILE (or - for stdin); json --request - dispatches a full versioned request. See docs/runner/cli.md.");
                return 0;
            }
            if (args.Length != 0 && args[0] == "simulate")
                return SustainedCli.Run(args[1..]);
            if (args.Length != 0 && args[0] == "trace-read")
                return SustainedCli.ReadTrace(args[1..]);
            if (args.Length == 0 || args[0] is not ("capabilities" or "cases" or "run" or "start" or "status" or "cancel" or "result" or "cleanup" or "replay" or "json"))
                throw Error("Unsupported", "Choose a declared runner operation; see --help.");
            operation = args[0]; var flags = Flags(args.Skip(1).ToArray());
            bool metadata = operation is "capabilities" or "cases";
            string Get(string name) => flags.TryGetValue(name, out var value) ? value : throw Error("InvalidOptions", "Missing required --" + name + ".");
            if (flags.TryGetValue("profile", out var profile) && profile != RunnerIdentity.RunnerProfile) throw Error("MissingPrerequisite", "Selected tool profile is unavailable.");
            if (flags.TryGetValue("resource", out var resource) && resource != "repository") throw Error("InvalidResource", "Only the declared repository resource is supported.");
            if (!metadata && (!flags.ContainsKey("source-root") || !flags.ContainsKey("store"))) throw Error("MissingPrerequisite", "Explicit absolute --source-root and --store are required.");
            var policy = Options(RunnerLimits.Defaults, flags, true);
            var options = new LocalRunnerOptions { StoreRoot = metadata ? flags.GetValueOrDefault("store", AppContext.BaseDirectory) : Get("store"),
                SourceRoot = metadata ? flags.GetValueOrDefault("source-root", AppContext.BaseDirectory) : Get("source-root"),
                DotnetPath = flags.GetValueOrDefault("dotnet", Environment.ProcessPath ?? ""), Policy = policy.Data };
            var registry = options.RegistryForMetadata();
            LocalRunnerOptions? originOptions = null;
            if (flags.ContainsKey("origin-store") || flags.ContainsKey("origin-source-root"))
            {
                if (operation is not ("replay" or "json")) throw Error("InvalidOptions", "Origin-store configuration applies only to replay.");
                originOptions = new LocalRunnerOptions { StoreRoot = Get("origin-store"), SourceRoot = Get("origin-source-root"), DotnetPath = options.DotnetPath, Policy = options.Policy };
            }
            LocalRunnerController? controller = null;
            RunnerRequest request;
            if (flags.TryGetValue("request", out var file))
            {
                Reject(flags, ["case", "key", "seed", "cycles", "run", "attempt", "request-id", "origin-run", "origin-attempt", .. Budgets.Where(b => !Global.Contains(b.Value.Field)).Select(b => b.Key)]);
                request = RunnerWire.ParseRequest(Read(file), registry);
                if (operation != "json" && request.Operation != operation) throw Error("Conflict", "Command and wire operation differ.");
                operation = request.Operation; metadata = operation is "capabilities" or "cases";
            }
            else if (metadata)
            {
                Reject(flags, ["case", "key", "seed", "cycles", "run", "attempt", "request-id", "origin-run", "origin-attempt", .. Budgets.Where(b => !Global.Contains(b.Value.Field)).Select(b => b.Key)]);
                request = RunnerWire.ParseRequest(JsonSerializer.Serialize(new { schema = "chdl.runner.request.v1", operation }), registry);
            }
            else if (operation is "run" or "start")
            {
                Reject(flags, ["run", "attempt", "request-id"]);
                var entry = registry.Get(Get("case"));
                var parameters = JsonNode.Parse(entry.Parameters.GetRawText())!;
                if (flags.TryGetValue("cycles", out var cycles)) parameters["cycles"] = cycles;
                var limitsNode = JsonNode.Parse(Options(entry.DefaultLimits, flags, false).Data.GetRawText())!;
                foreach (string field in Global) limitsNode["runner"]![field] = JsonNode.Parse(policy.Data.GetProperty("runner").GetProperty(field).GetRawText());
                request = RunnerWire.CreateRequest(registry, Get("case"), Get("key"), flags.GetValueOrDefault("seed"), RunnerJson.Parse(parameters.ToJsonString()), new(RunnerJson.Parse(limitsNode.ToJsonString())), operation);
                if (flags.ContainsKey("origin-run") || flags.ContainsKey("origin-attempt"))
                {
                    var node = JsonNode.Parse(request.Document.Json)!;
                    node["originRunId"] = Get("origin-run"); node["originAttemptId"] = Get("origin-attempt");
                    request = RunnerWire.ParseRequest(node.ToJsonString(), registry);
                }
            }
            else
            {
                Reject(flags, ["case", "seed", "cycles", "origin-run", "origin-attempt", .. Budgets.Where(b => !Global.Contains(b.Value.Field)).Select(b => b.Key)]);
                if (operation != "replay") Reject(flags, ["key"]);
                else Reject(flags, ["attempt", "request-id"]);
                if (operation == "json") throw Error("Unsupported", "JSON dispatch requires a complete versioned request.");
                controller = new(options);
                if (operation == "replay") request = controller.ReplayRequest(Guid.ParseExact(Get("run"), "D"), Get("key"), originOptions);
                else if (flags.ContainsKey("attempt") || flags.ContainsKey("request-id")) request = RunnerWire.ParseRequest(JsonSerializer.Serialize(new
                { schema = "chdl.runner.request.v1", operation, runId = Get("run"), attemptId = Get("attempt"), requestIdentity = Get("request-id") }), registry);
                else request = controller.ControlRequest(operation, Guid.ParseExact(Get("run"), "D"));
            }
            if (flags.TryGetValue("inputs-output", out var exportPath) && (operation is not ("run" or "result") || !Path.IsPathFullyQualified(exportPath)))
                throw Error("InvalidOptions", "--inputs-output requires run/result and an absolute destination.");
            if (originOptions is not null && operation != "replay") throw Error("InvalidOptions", "Origin-store configuration applies only to replay.");
            RunnerDocument reply;
            if (metadata) reply = RunnerWire.Parse(LocalRunnerController.Capabilities(options, operation), registry);
            else
            {
                controller ??= new(options);
                reply = operation switch
                {
                    "start" => controller.Start(request.Document.Json), "run" => Wait(controller, request, options, flags.ContainsKey("verbose")),
                    "status" => controller.Status(request.Document.Json), "cancel" => controller.Cancel(request.Document.Json),
                    "result" => controller.Result(request.Document.Json), "cleanup" => controller.Cleanup(request.Document.Json),
                    "replay" => controller.Replay(request.Document.Json, originOptions),
                    _ => throw Error("Unsupported", "Undeclared runner operation.")
                };
            }
            reply = RunnerWire.Parse(reply.Json, registry);
            if (request.Data.TryGetProperty("runId", out var runId)) RunnerWire.ValidateReplyIdentity(reply, runId.GetString()!, request.Data.GetProperty("attemptId").GetString()!, request.Data.GetProperty("requestIdentity").GetString()!);
            if (flags.TryGetValue("inputs-output", out var destination))
            {
                if (reply.Schema != "chdl.runner.result.v1" || controller is null || !Path.IsPathFullyQualified(destination)) throw Error("InvalidOptions", "--inputs-output requires an absolute destination and a terminal run/result operation.");
                var pair = controller.ResultWithInputs(WorkerHost.Query("result", reply));
                if (Encoding.UTF8.GetByteCount(pair.CapturedInputs!.Json) > new RunnerLimits(reply.Data.GetProperty("limits")).RunnerBudget("maxCapturedInputBytes")) throw Error("ResourceLimit", "Complete input export exceeds its declared budget.");
                File.WriteAllText(destination, pair.CapturedInputs.Json, new UTF8Encoding(false));
            }
            Console.WriteLine(reply.Json);
            return reply.Schema == "chdl.runner.result.v1" ? Exit(reply.Data.GetProperty("outcome").GetString()!) : 0;
        }
        catch (Exception error)
        {
            string code = error is RunnerContractException c ? c.Code : error is FormatException or OverflowException or ArgumentException ? "InvalidOptions" : "InternalFailure";
            string outcome = code switch { "Unsupported" or "UnsupportedCase" => "Unsupported", "MissingPrerequisite" => "MissingPrerequisite", "ResourceLimit" or "PayloadLimit" => "ResourceLimit", "Incomplete" or "IncompleteCapture" or "OwnershipLost" => "Incomplete", "InternalFailure" => "InternalFailure", _ => "Rejected" };
            var reply = RunnerWire.Parse(JsonSerializer.Serialize(new { schema = "chdl.runner.error.v1", operation, code,
                message = error is RunnerContractException known ? known.Message : "Runner command failed without a validated result.", goalSatisfied = false, outcome, acceptedStopCause = (string?)null }));
            Console.WriteLine(reply.Json); return Exit(outcome);
        }
    }

    private static RunnerDocument Wait(LocalRunnerController controller, RunnerRequest request, LocalRunnerOptions options, bool verbose)
    {
        var status = controller.Start(request.Document.Json); var clock = Stopwatch.StartNew(); int stop = 0;
        ConsoleCancelEventHandler handler = (_, e) => { e.Cancel = true; Interlocked.Exchange(ref stop, 1); };
        Console.CancelKeyPress += handler;
        try
        {
            long bound = (options.Limits.RunnerBudget("maxQueuedRuns") + options.Limits.RunnerBudget("maxConcurrentRuns") + 1) *
                (options.Limits.RunnerBudget("maxWallTimeMs") + options.Limits.RunnerBudget("cancelGraceMs") + options.Limits.RunnerBudget("cleanupMs")) + options.Limits.RunnerBudget("workerStartupMs");
            while (status.Data.GetProperty("outcome").ValueKind == JsonValueKind.Null)
            {
                if (clock.ElapsedMilliseconds > bound) throw Error("Incomplete", "Bounded owned job has not published a terminal result.");
                if (Interlocked.Exchange(ref stop, 0) == 1) status = controller.Cancel(WorkerHost.Query("cancel", status));
                if (verbose) Console.Error.WriteLine("runner: " + status.Data.GetProperty("lifecycle").GetString() + " " + status.Data.GetProperty("runId").GetString());
                Thread.Sleep((int)options.Limits.RunnerBudget("pollIntervalMs")); status = controller.Status(WorkerHost.Query("status", status));
            }
            return controller.Result(WorkerHost.Query("result", status));
        }
        finally { Console.CancelKeyPress -= handler; }
    }
    private static Dictionary<string, string> Flags(string[] args)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        string[] allowed = ["source-root", "store", "dotnet", "profile", "resource", "request", "case", "key", "seed", "cycles", "run", "attempt", "request-id", "origin-run", "origin-attempt", "origin-store", "origin-source-root", "inputs-output", "verbose", .. Budgets.Keys];
        for (int i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal) || !allowed.Contains(args[i][2..])) throw Error("InvalidOptions", "Unknown runner option.");
            string key = args[i][2..];
            string value = key == "verbose" ? "true" : ++i < args.Length ? args[i] : throw Error("InvalidOptions", "Missing option value.");
            if (!result.TryAdd(key, value)) throw Error("InvalidOptions", "Duplicate option.");
        }
        return result;
    }
    private static void Reject(Dictionary<string, string> flags, string[] names)
    { if (names.Any(flags.ContainsKey)) throw Error("InvalidOptions", "Option does not apply to this operation/request mode."); }
    private static RunnerLimits Options(RunnerLimits original, Dictionary<string, string> flags, bool global)
    {
        var node = JsonNode.Parse(original.Data.GetRawText())!;
        foreach (var flag in Budgets.Where(b => Global.Contains(b.Value.Field) == global && flags.ContainsKey(b.Key)))
        {
            string value = flags[flag.Key];
            node[flag.Value.Group]![flag.Value.Field] = flag.Key == "horizon-fs" ? JsonValue.Create(value) : JsonValue.Create(long.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture));
        }
        return new(RunnerJson.Parse(node.ToJsonString()));
    }
    private static string Read(string file)
    {
        using var input = file == "-" ? Console.OpenStandardInput() : File.OpenRead(file); using var output = new MemoryStream(); var buffer = new byte[8192]; int read;
        while ((read = input.Read(buffer)) != 0) { if (output.Length + read > 262_144) throw Error("PayloadLimit", "Request exceeds the finite input byte budget."); output.Write(buffer, 0, read); }
        return new UTF8Encoding(false, true).GetString(output.ToArray());
    }
}
