using System.Text;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Protocol;
using CSharpHDL.Runner.Native;

namespace CSharpHDL.Services.Projects.Workflow;

/// <summary>A real owned native assertion and its live query/navigation receipt.
/// A retained artifact is historical data and cannot construct this object.</summary>
internal sealed class WorkflowNativeTest
{
    private readonly WorkflowProject project;
    private readonly NativeRunPlan plan;
    private readonly NativeReply run;
    private readonly string signalId, instanceId;
    private bool released;
    internal object Verdict { get; }
    internal IReadOnlyDictionary<string, byte[]> Artifacts { get; }

    internal static (string Positive, string Negative) BindIndependentExpectation()
    {
        using var resource = typeof(WorkflowNativeTest).Assembly.GetManifestResourceStream("Board.WorkflowGoals.v1.json")
            ?? throw new InvalidOperationException("Independent R1 oracle is missing.");
        WorkflowProject.Require(resource.Length == 35508, "OracleIdentity");
        var bytes = new byte[35508]; resource.ReadExactly(bytes);
        WorkflowProject.Require(WorkflowProject.Hash(bytes) == "5c881288ff6f513a961c7e144bf598cad32930566a9fba48d8fb094eae0728b0", "OracleIdentity");
        using var document = JsonDocument.Parse(bytes);
        var selected = document.RootElement.GetProperty("cases").EnumerateArray().Single(c => c.GetProperty("cyclesPerBit").GetInt32() == 217);
        string values = selected.GetProperty("uartTx").GetString()!;
        WorkflowProject.Require(values.Length == 8192 && values[11] == '1' && values[12] == '0', "OracleSelection");
        return ("0", "1");
    }

    internal WorkflowNativeTest(WorkflowProject current, string expected, string caseId, CancellationToken token)
    {
        project = current; _ = project.ReadCurrent(token); plan = project.Runner.Prepare(token);
        var model = plan.Model.Model;
        var tx = model.Storage.Single(s => s.Instance == model.Root && s.Key.EndsWith(".uart_tx", StringComparison.Ordinal));
        signalId = tx.Id; instanceId = model.Instances.Single(i => i.Instance == tx.Instance).Id;
        run = project.Runner.Execute(NativeWire.FixedClockRequest(plan.ContextIdentity, 14, [signalId],
            maxFrames: 2048, maxSamples: 4096, maxArchiveBytes: 1048576).Json, token);
        try
        {
        Succeeded(run);
        WorkflowProject.Require(run.Primary.Data.GetProperty("nativeCompletion").GetString() == "Completed" && run.Archive != null && run.Receipt != null, "NativeIncomplete");
        // First rising edge is20,000,000fs; the oracle's zero-based edge12
        // therefore settles at500,000,000fs in the unchanged fixed-clock stream.
        var observation = run.Archive!.Data.GetProperty("frames").EnumerateArray()
            .Where(f => f.GetProperty("time").GetString() == "500000000" && f.GetProperty("phase").GetString() == "Settled")
            .Last();
        WorkflowProject.Require(observation.GetProperty("isComplete").GetBoolean(), "NativeObservationIncomplete");
        string actual = observation.GetProperty("samples").EnumerateArray().Single(s => s.GetProperty("storageId").GetString() == signalId)
            .GetProperty("value").GetProperty("bits").GetString()!;
        Verdict = new { schema = "chdl.services.m29.native-assertion.v1", caseId,
            outcome = actual == expected ? "Passed" : "Failed", expected, actual,
            time = "500000000", phase = "Settled", frameOrdinal = observation.GetProperty("frameOrdinal"),
            instanceId, signalId, sourceIdentity = project.CommonSourceIdentity,
            runIdentity = run.Primary.Identity, nativeCompletion = "Completed", assertionEvaluatedByApplication = true,
            retainedArtifactsGrantAuthority = false };
        var artifacts = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        void Put(string name, string value) => artifacts.Add(name, Encoding.UTF8.GetBytes(value));
        Put("native/result.json", run.Primary.Json); Put("native/map.json", run.Map!.Json);
        Put("native/archive.json", run.Archive.Json); Put("native/receipt.json", run.Receipt!.Json);
        Put("native/assertion.json", JsonSerializer.Serialize(Verdict));
        Artifacts = artifacts; _ = project.ReadCurrent(token);
        }
        catch
        {
            if (run.Receipt != null)
            {
                try { Release(CancellationToken.None); }
                catch { throw new ServiceContractException("StopUnconfirmed", "The failed native admission retained cleanup recovery state.", CSharpHDL.Traces.TraceOperationResult.Unavailable); }
            }
            throw;
        }
    }

    internal object Inspect(CancellationToken token)
    {
        WorkflowProject.Require(!released, "ReleasedTrace"); var snapshot = project.ReadCurrent(token);
        var query = project.Runner.Execute(NativeWire.QueryRequest(plan.ContextIdentity, run.Receipt!, [signalId],
            new(500000000), new(500000000), 128, 65536).Json, token); Succeeded(query);
        var navigation = project.Runner.Execute(NativeWire.NavigateRequest(plan.ContextIdentity, run.Receipt!, instanceId, "element", signalId).Json, token); Succeeded(navigation);
        var selection = project.Workspace.Selection!;
        WorkflowProject.Require(snapshot.OriginalBuffers.TryGetValue(selection.Path, out var source) &&
            source.Substring(selection.Start, selection.Length) == selection.SelectedText, "SourceReadback");
        return new { schema = "chdl.services.m29.live-inspection.v1", assertion = Verdict,
            query = query.Primary.Data, navigation = navigation.Primary.Data, selection,
            current = true, historical = false, sourceIdentity = project.CommonSourceIdentity };
    }

    internal void Release(CancellationToken token)
    {
        if (released) return;
        var result = project.Runner.Execute(NativeWire.CleanupRequest(plan.ContextIdentity, run.Receipt!).Json, token);
        Succeeded(result); released = true;
    }

    private static void Succeeded(NativeReply reply) => WorkflowProject.Require(
        reply.Primary.Data.GetProperty("operationResult").GetString() == "Succeeded", "NativeOperation");
}
