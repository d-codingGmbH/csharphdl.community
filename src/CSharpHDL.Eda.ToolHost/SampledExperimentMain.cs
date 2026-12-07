using System.Text;
using System.Text.Json;
using CSharpHDL.Ams;
using CSharpHDL.Eda;
using CSharpHDL.Protocol;

namespace CSharpHDL.Eda.ToolHost;

internal static class SampledExperimentMain
{
    private const string Prefix = "sampled-experiment-";

    internal static int Run(string[] args)
    {
        using var cancel = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) => { e.Cancel = true; cancel.Cancel(); };
        Console.CancelKeyPress += onCancel;
        try
        {
            string operation = args[0][Prefix.Length..];
            switch (operation)
            {
                case "catalog" when args.Length == 1:
                    return Print(SampledExperiment.Catalog());
                case "plan" when Match(args, "--request"):
                    return Print(SampledExperiment.Encode(Plan(args[2], cancel.Token).Receipt));
                case "status" when Match(args, "--store", "--plan"):
                {
                    string result = ResultPath(args[2], args[4]);
                    var found = ReadResult(result, args[4]);
                    string state = found.HasValue ? "Completed" : File.Exists(result + ".pending") ? "Incomplete" : "Unknown";
                    if (!found.HasValue) return Refuse(state, "/store");
                    return Print(SampledExperiment.Encode(new { schema = "chdl.ams.sampled-experiment.status.v1", status = state,
                        planSha256 = args[4], executionSha256 = found.Value.GetProperty("executionSha256").GetString() }));
                }
                case "run" or "replay" when Match(args, "--request", "--expect-plan", "--store"):
                {
                    var plan = Plan(args[2], cancel.Token);
                    if (args[4] != plan.Receipt.PlanSha256) return Refuse("StalePlan", "/planSha256");
                    string output = ResultPath(args[6], args[4]);
                    return operation == "run" ? Execute(plan, output, cancel.Token) : Replay(plan, output, cancel.Token);
                }
                default:
                    return Refuse("Arguments", "/");
            }
        }
        catch (SampledConverterException error) { return Refuse(error.Code, error.Location); }
        catch (OperationCanceledException) { return Refuse("Canceled", "/", 130); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or EdaJobException or Ecp5ManagedException or ArgumentException)
        { return Refuse("ExperimentStore", "/store"); }
        finally { Console.CancelKeyPress -= onCancel; }
    }

    private static SampledExperimentPlan Plan(string file, CancellationToken token) => SampledExperiment.Plan(
        Ecp5ManagedStageFiles.ReadUtf8(file, SampledExperiment.MaximumRequestBytes), token);

    private static bool Match(string[] args, params string[] labels)
    {
        if (args.Length != 1 + labels.Length * 2) return false;
        for (int i = 0; i < labels.Length; i++)
            if (args[1 + i * 2] != labels[i] || string.IsNullOrWhiteSpace(args[2 + i * 2])) return false;
        return true;
    }

    private static string ResultPath(string root, string identity)
    {
        if (identity.Length != 64 || identity.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new SampledConverterException("PlanIdentity", "/planSha256", "Use the exact admitted digest.");
        root = Path.GetFullPath(root);
        Ecp5ManagedStageFiles.RejectRedirect(root);
        if (!Directory.Exists(root)) throw new SampledConverterException("ExperimentStore", "/store", "An existing private work directory is required.");
        return Path.Combine(root, identity + ".json");
    }

    private static int Execute(SampledExperimentPlan plan, string output, CancellationToken token)
    {
        var prior = ReadResult(output, plan.Receipt.PlanSha256);
        if (prior.HasValue) return PrintBound(prior.Value, plan);
        string lockFile = output + ".lock";
        Ecp5ManagedStageFiles.RejectRedirect(lockFile);
        using var lease = new FileStream(lockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        prior = ReadResult(output, plan.Receipt.PlanSha256);
        if (prior.HasValue) return PrintBound(prior.Value, plan);
        string pending = output + ".pending";
        Ecp5ManagedStageFiles.RejectRedirect(pending);
        var result = SampledExperiment.Execute(plan, token);
        byte[] bytes = Encoding.UTF8.GetBytes(CanonicalJson.Canonical(result));
        if (bytes.Length > SampledExperiment.MaximumResultBytes) return Refuse("ResultBudget", "/");
        token.ThrowIfCancellationRequested();
        try
        {
            using (var stream = new FileStream(pending, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            File.Move(pending, output);
        }
        finally { if (File.Exists(pending)) File.Delete(pending); }
        return Print(result);
    }

    private static int Replay(SampledExperimentPlan plan, string output, CancellationToken token)
    {
        var stored = ReadResult(output, plan.Receipt.PlanSha256);
        if (!stored.HasValue) return Refuse("Incomplete", "/store");
        var replay = SampledExperiment.Execute(plan, token);
        if (!string.Equals(CanonicalJson.Canonical(stored.Value), CanonicalJson.Canonical(replay), StringComparison.Ordinal))
            return Refuse("ReplayMismatch", "/store");
        return Print(replay);
    }

    private static JsonElement? ReadResult(string file, string planHash)
    {
        Ecp5ManagedStageFiles.RejectRedirect(file);
        if (!File.Exists(file)) return null;
        try
        {
            var data = CanonicalJson.Parse(Ecp5ManagedStageFiles.ReadUtf8(file, SampledExperiment.MaximumResultBytes),
                SampledExperiment.MaximumResultBytes);
            var execution = data.GetProperty("execution");
            if (data.GetProperty("receiptSha256").GetString() == CanonicalJson.Hash(data, "receiptSha256") &&
                data.GetProperty("schema").GetString() == SampledExperiment.ResultSchema &&
                data.GetProperty("status").GetString() == "Completed" &&
                data.GetProperty("plan").GetProperty("planSha256").GetString() == planHash &&
                execution.GetProperty("planSha256").GetString() == planHash &&
                data.GetProperty("executionSha256").GetString() == CanonicalJson.Hash(execution) &&
                execution.GetProperty("executedSamples").GetInt32() > 0)
                return data;
        }
        catch (Exception error) when (error is ProtocolContractException or InvalidOperationException or KeyNotFoundException or FormatException)
        { }
        throw new SampledConverterException("Incomplete", "/store", "The retained result does not have a complete verifiable receipt.");
    }

    private static int PrintBound(JsonElement stored, SampledExperimentPlan plan) =>
        CanonicalJson.Hash(stored.GetProperty("plan")) == CanonicalJson.Hash(SampledExperiment.Encode(plan.Receipt))
            ? Print(stored) : Refuse("StalePlan", "/store");

    private static int Print(JsonElement payload)
    {
        Console.WriteLine(CanonicalJson.Canonical(payload));
        return 0;
    }

    private static int Refuse(string code, string location, int exit = 42)
    {
        Console.WriteLine(JsonSerializer.Serialize(new { status = "Refused", code, location }));
        return exit;
    }
}
