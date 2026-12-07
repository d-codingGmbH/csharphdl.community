using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using CSharpHDL.Protocol;

namespace CSharpHDL.Ams;

public sealed record SampledExperimentLimits(int MaximumCandidates, int MaximumSamples, int WallMilliseconds);
public sealed record SampledExperimentCandidate(string Id, string Seed);
public sealed record PlannedSampledCandidate(string Id, string Seed, string ModelRequestSha256, int EstimatedSamples);
public sealed record SampledPlanReceipt(string Schema, string Status, string PlanSha256, string RequestSha256, string ProfileSha256,
    string Mode, string Model, ConverterAxis Input, JsonElement Time, SampledExperimentLimits Limits, AdcComparisonGoal Goal,
    IReadOnlyList<PlannedSampledCandidate> Candidates, int EstimatedSamples, string HardwareComparison);
public sealed record ExecutedSampledCandidate(string Id, string Seed, int ExecutedSamples, int MaximumAbsNoiseUv,
    int MaximumQuantizationErrorUv, ConverterResult NumericalObservation);
public sealed record SampledExperimentExecution(string PlanSha256, int ExecutedSamples,
    IReadOnlyList<ExecutedSampledCandidate> Candidates, string HardwareComparison);

public sealed class SampledExperimentPlan
{
    internal SampledExperimentPlan(SampledPlanReceipt receipt, IReadOnlyList<SampledConverters.AdmittedRequest> requests)
    {
        Receipt = receipt;
        Requests = requests;
    }

    public SampledPlanReceipt Receipt { get; }
    internal IReadOnlyList<SampledConverters.AdmittedRequest> Requests { get; }
}

/// <summary>Finite local experiment planning and deterministic numerical execution.</summary>
public static class SampledExperiment
{
    public const string RequestSchema = "chdl.ams.sampled-experiment.request.v1";
    public const string ResultSchema = "chdl.ams.sampled-experiment.result.v1";
    public const int MaximumRequestBytes = 147_456;
    public const int MaximumResultBytes = 8_388_608;
    public static SampledExperimentLimits Limits { get; } = new(4, 4096, 30000);
    internal static JsonSerializerOptions Wire { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true
    };
    private const string Mode = "adc-noise-seed";
    private const string HardwareScope = "NotExecuted";

    private sealed record Request(string Schema, string ProfileSha256, string Mode, JsonElement ModelRequest,
        SampledExperimentLimits Limits, AdcComparisonGoal Goal, IReadOnlyList<SampledExperimentCandidate> Candidates);

    public static JsonElement Catalog() => Encode(new
    {
        schema = "chdl.ams.sampled-experiment.catalog.v1", kind = "LocalExperiment",
        profile = SampledConverters.ProfileId, profileSha256 = SampledConverters.ProfileSha256,
        mode = Mode, model = "uniform-adc-8", parameter = "noiseSeed", limits = Limits,
        seeds = new { minimum = "1", maximum = "4294967295", qualified = new[] { "17", "23" } },
        units = new[] { "V", "mV", "uV" }, input = new ConverterAxis("voltage", "uV", 1, -1048576, 2097152),
        time = new { epochFs = "9007199254740999", periodFs = "10000000", phaseFs = "2500000", observedPhase = "settled" },
        goal = AdcControlComparison.Goal, operations = new[] { "catalog", "plan", "run", "status", "replay" },
        hardwareComparison = HardwareScope, cancellation = "StopAndRestartWithoutPartialSuccess"
    });

    public static SampledExperimentPlan Plan(string json, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        JsonElement raw;
        Request? request;
        try
        {
            raw = CanonicalJson.Parse(json, MaximumRequestBytes);
            request = raw.Deserialize<Request>(Wire);
        }
        catch (Exception error) when (error is JsonException or ProtocolContractException)
        { throw Error("ExperimentRequest", "/", "Expected a bounded and closed experiment request."); }
        if (request?.Schema != RequestSchema || request.Mode != Mode || request.ProfileSha256 != SampledConverters.ProfileSha256)
            throw Error("StaleProfile", "/profileSha256", "The experiment mode or profile differs from its registration.");
        if (request.Goal != AdcControlComparison.Goal)
            throw Error("ComparisonGoal", "/goal", "The qualification goal is immutable.");
        var limits = request.Limits;
        if (limits is null || limits.MaximumCandidates is < 1 || limits.MaximumCandidates > Limits.MaximumCandidates ||
            limits.MaximumSamples is < 1 || limits.MaximumSamples > Limits.MaximumSamples ||
            limits.WallMilliseconds is < 1 || limits.WallMilliseconds > Limits.WallMilliseconds)
            throw Error("ExperimentBudget", "/limits", "The declared work, count and time budgets must fit their upper bounds.");
        if (request.Candidates is null || request.Candidates.Count < 1 || request.Candidates.Count > limits.MaximumCandidates)
            throw Error("CandidateBudget", "/candidates", "The candidate count exceeds its bound or is empty.");
        if (request.ModelRequest.ValueKind != JsonValueKind.Object || !request.ModelRequest.TryGetProperty("seed", out var baseSeed) ||
            baseSeed.ValueKind != JsonValueKind.Null)
            throw Error("ExperimentRequest", "/modelRequest", "Supply an unseeded ADC base request.");
        var model = JsonNode.Parse(request.ModelRequest.GetRawText())!.AsObject();
        var candidates = new List<PlannedSampledCandidate>();
        var models = new List<SampledConverters.AdmittedRequest>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var seeds = new HashSet<string>(StringComparer.Ordinal);
        int estimated = 0;
        foreach (var candidate in request.Candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (candidate?.Id is not { Length: >= 1 and <= 48 } id || !id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') ||
                !ids.Add(id) || candidate.Seed is not { Length: >= 1 and <= 10 } seed || !seeds.Add(seed))
                throw Error("CandidateIdentity", "/candidates", "Candidates require distinct bounded IDs and seed settings.");
            model["seed"] = seed;
            var admitted = SampledConverters.Admit(model.ToJsonString(), cancellationToken);
            if (!admitted.Adc) throw Error("ExperimentRequest", "/modelRequest/model", "The selected sweep is defined for the ADC.");
            int count = admitted.Values.Count;
            if (count > limits.MaximumSamples - estimated)
                throw Error("WorkBudget", "/limits/maximumSamples", "The full schedule exceeds the combined sample budget.");
            estimated += count;
            models.Add(admitted);
            candidates.Add(new(id, seed, admitted.RequestSha256, count));
        }
        string requestHash = CanonicalJson.Hash(raw);
        string planHash = CanonicalJson.Hash(Encode(new
        {
            schema = "chdl.ams.sampled-experiment.plan-identity.v1", requestSha256 = requestHash,
            profileSha256 = request.ProfileSha256, candidates
        }));
        var receipt = new SampledPlanReceipt("chdl.ams.sampled-experiment.plan.v1", "Planned", planHash,
            requestHash, request.ProfileSha256, Mode, models[0].Model, models[0].Input, request.ModelRequest.GetProperty("time").Clone(), limits, request.Goal,
            candidates.AsReadOnly(), estimated, HardwareScope);
        return new(receipt, models.AsReadOnly());
    }

    public static JsonElement Execute(SampledExperimentPlan plan, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        long started = Stopwatch.GetTimestamp();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(plan.Receipt.Limits.WallMilliseconds);
        try
        {
            var observations = new List<ExecutedSampledCandidate>();
            int samples = 0;
            for (int i = 0; i < plan.Requests.Count; i++)
            {
                deadline.Token.ThrowIfCancellationRequested();
                var model = SampledConverters.Evaluate(plan.Requests[i], deadline.Token);
                var candidate = plan.Receipt.Candidates[i];
                int noise = model.Samples.Max(row => Math.Abs(row.NoiseUv!.Value));
                int error = model.Samples.Max(row => row.QuantizationErrorUv!.Value);
                if (noise > plan.Receipt.Goal.NoiseMaximumUv || error > plan.Receipt.Goal.QuantizationMaximumUv ||
                    model.Time.LatencyCycles != plan.Receipt.Goal.LatencyCycles || model.RequestSha256 != candidate.ModelRequestSha256)
                    throw Error("NumericalGoal", "/candidates", "The executed model differs from its predeclared context or goal.");
                samples += model.Samples.Count;
                observations.Add(new(candidate.Id, candidate.Seed, model.Samples.Count, noise, error, model));
            }
            if (samples != plan.Receipt.EstimatedSamples)
                throw Error("Incomplete", "/candidates", "The completed sample count differs from the admitted plan.");
            var execution = Encode(new SampledExperimentExecution(plan.Receipt.PlanSha256, samples, observations.AsReadOnly(), HardwareScope));
            string executionSha256 = CanonicalJson.Hash(execution);
            var body = Encode(new { schema = ResultSchema, status = "Completed", plan = plan.Receipt, execution, executionSha256 });
            var receipt = Encode(new { schema = ResultSchema, status = "Completed", plan = plan.Receipt, execution,
                executionSha256, receiptSha256 = CanonicalJson.Hash(body) });
            deadline.Token.ThrowIfCancellationRequested();
            if (Stopwatch.GetElapsedTime(started).TotalMilliseconds >= plan.Receipt.Limits.WallMilliseconds)
                throw Error("ExperimentTimeout", "/limits/wallMilliseconds", "The allowed wall time elapsed before completion.");
            return receipt;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { throw Error("ExperimentTimeout", "/limits/wallMilliseconds", "The allowed wall time elapsed before completion."); }
    }

    public static JsonElement Encode<T>(T value) => JsonSerializer.SerializeToElement(value, Wire);
    private static SampledConverterException Error(string code, string location, string message) => new(code, location, message);
}
