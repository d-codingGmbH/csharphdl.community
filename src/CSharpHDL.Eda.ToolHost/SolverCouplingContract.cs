using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CSharpHDL.Ams;
using CSharpHDL.Eda;
using CSharpHDL.Protocol;
using CSharpHDL.Traces.Mixed;

namespace CSharpHDL.Eda.ToolHost;

internal sealed record SolverRegistration(Guid Owner, SolverWorkerRoots Roots);
internal sealed record SolverCrossingRequirement(bool High, ulong EarliestFs, ulong LatestFs);
internal sealed record SolverSampleRequirement(ulong TimeFs, string Bits);
internal sealed record SolverRunCircuit(JsonElement Connection, string EpochFs, ulong StopFs, ulong MaximumStepFs,
    int CapacitancePf, ulong ControllerLatencyFs, bool FeedbackLatch, int MaximumIterations, IReadOnlyList<SolverDriveStep> Stimulus,
    string? OptionsProfile = null, SolverAcquisitionSchedule? Acquisition = null);
internal sealed record SolverRunRequest(string Schema, string Profile, SolverRunCircuit Circuit,
    IReadOnlyList<SolverCrossingRequirement> Goal, string? TraceVoltages = null, IReadOnlyList<SolverSampleRequirement>? SampleGoal = null);
internal sealed record SolverRunPlan(string PlanSha256, JsonElement Receipt, SolverCircuit Circuit,
    string CircuitSha256, MixedOrigin Origin, IReadOnlyList<SolverCrossingRequirement> Goal, bool IncludeDriverTrace,
    IReadOnlyList<SolverSampleRequirement>? SampleGoal, bool Indexed);

internal static class SolverCouplingContract
{
    internal const string RequestSchema = "chdl.ams.solver-run.request.v1";
    internal const string IndexedRequestSchema = "chdl.ams.solver-run.request.v2";
    internal const string Profile = "ams-1-local-rc-v1";
    internal const string RunKey = "solver";
    internal const int MaximumRequestBytes = 32_768;
    internal const int MaximumProvenanceBytes = 1_048_576;
    internal static readonly JsonSerializerOptions Wire = new(EdaJobFiles.Json) { RespectRequiredConstructorParameters = true };
    internal static JsonElement Encode<T>(T value) => JsonSerializer.SerializeToElement(value, Wire);
    internal static byte[] Bytes(JsonElement value) => Encoding.UTF8.GetBytes(CanonicalJson.Canonical(value));
    internal static string Stamp(ulong value) => value.ToString(CultureInfo.InvariantCulture);

    internal static SolverRegistration Registration(string file)
    {
        var registration = Decode<SolverRegistration>(Read(file, 8192), "SolverRegistration");
        if (registration.Owner == Guid.Empty || registration.Roots is null)
            throw EdaJobFiles.Error("SolverRegistration");
        return registration;
    }

    internal static JsonElement Catalog(SolverRegistration registration, CancellationToken token)
    {
        string availability = "Available";
        string? code = null;
        try { new SolverWorkerBindings(registration.Roots).Revalidate(token); }
        catch (EdaJobException e) { availability = "Unavailable"; code = e.Code; }
        return Encode(new
        {
            schema = "chdl.ams.solver-run.capabilities.v1", profile = Profile, availability, code,
            requestSchema = RequestSchema, operations = new[] { "catalog", "plan", "start", "status", "cancel", "query" },
            implicitExecution = false, coupling = SolverCoupling.Profile, couplingSha256 = SolverCoupling.ProfileSha256,
            solverOptionsProfiles = new Dictionary<string,JsonElement>(StringComparer.Ordinal)
            {
                ["default"] = SolverCoupling.Options(null),
                [SolverCoupling.TightOptionsProfile] = SolverCoupling.Options(SolverCoupling.TightOptionsProfile)
            },
            tools = SolverWorkerBindings.ProfileDeclaration, toolsSha256 = SolverWorkerBindings.ProfileSha256,
            guardianRuntimeSha256 = registration.Roots.PythonSha256,
            connection = new
            {
                schema = SolverConnections.Schema,
                voltage = new { units = new[] { "V", "mV", "uV" }, minimumUv = -5_000_000, maximumUv = 5_000_000 },
                resistance = new { units = new[] { "ohm", "milliohm" }, minimumMilliohm = 1, maximumMilliohm = 1_000_000_000_000L },
                edge = new { unit = "fs", minimum = 1, maximum = 1_000_000_000_000L },
                acceptedLogic = new[] { "0", "1" }, refused = new[] { "X", "Z", "Floating" }
            },
            workerLimits = new SolverJobLimits(), workerScratchBytes = SolverLocalJobs.ScratchBytes,
            workersPerRun = 15, parallelCouplingsPerStore = 1, workerStoreBytes = 33_554_432,
            goal = new { kind = "OrderedCompleteThresholdDeliveries", unit = "RelativeFs", maximumCrossings = 32 },
            acquisition = new { method = "LinearFromTwoOriginals", maximumSamples = 32, latency = "OneDeclaredPeriod",
                phases = new[] { "Sample", "Settled" }, code = "OneBitHysteresis", clipping = "SignedMicrovolts" },
            trace = MixedTraceWire.SolverProfileDeclaration, traceSha256 = MixedTraceWire.SolverProfileSha256,
            traceQuery = MixedTraceWire.SolverQueryCapabilities(), traceMaximumRecords = MixedTraceWire.MaximumRecords,
            traceVoltages = new[] { "DriverAndOutput", "Output" },
            missing = "UnknownRun", interrupted = "OwnerLostNoReplay", repeat = "ReadExistingBoundAttempt"
        });
    }

    internal static JsonElement IndexedCatalog(SolverRegistration registration, CancellationToken token)
    {
        var legacy = Catalog(registration, token);
        return Encode(new
        {
            schema = "chdl.ams.solver-run.capabilities.v2", profile = Profile,
            availability = legacy.GetProperty("availability"), code = legacy.GetProperty("code"),
            requestSchema = IndexedRequestSchema, operations = legacy.GetProperty("operations"),
            tools = SolverWorkerBindings.ProfileDeclaration, toolsSha256 = SolverWorkerBindings.ProfileSha256,
            physics = SolverCoupling.ProfileSha256, traceProfile = SolverIndexedTrace.Profile,
            traceProfileSha256 = SolverIndexedTrace.ProfileSha256, querySchema = SolverIndexedTrace.QuerySchema,
            maximumNominalSteps = SolverCoupling.IndexedNominalSteps, maximumOriginals = SolverLocalJobs.IndexedMaximumSteps,
            workerStorageBytes = SolverLocalJobs.IndexedStorageBytes, workerStoreBytes = SolverLocalJobs.IndexedStoreBytes,
            maximumPageRecords = SolverIndexedTrace.MaximumPageRecords, maximumPageBytes = SolverIndexedTrace.MaximumPageBytes
        });
    }

    internal static SolverRunPlan Plan(string file, SolverRegistration registration, CancellationToken token)
    {
        var raw = Read(file, MaximumRequestBytes);
        var request = Decode<SolverRunRequest>(raw, "SolverRequestShape");
        bool indexed = request.Schema == IndexedRequestSchema;
        if (request.Schema is not (RequestSchema or IndexedRequestSchema) || request.Profile != Profile)
            throw EdaJobFiles.Error("SolverProfileUnqualified");
        if (request.TraceVoltages is not (null or "DriverAndOutput" or "Output")) throw EdaJobFiles.Error("SolverTraceSelection");
        if (request.Circuit is not {} input || input.Stimulus is null || input.Stimulus.Any(point => point is null))
            throw EdaJobFiles.Error("SolverRequestShape");
        if (!ulong.TryParse(input.EpochFs, NumberStyles.None, CultureInfo.InvariantCulture, out ulong epoch)
            || Stamp(epoch) != input.EpochFs) throw EdaJobFiles.Error("SolverEpoch");
        var circuit = new SolverCircuit(CanonicalJson.Canonical(input.Connection), epoch, input.StopFs,
            input.MaximumStepFs, input.CapacitancePf, input.ControllerLatencyFs, input.FeedbackLatch, input.MaximumIterations, input.Stimulus,
            input.OptionsProfile,input.Acquisition);
        var connection = SolverConnections.Admit(circuit.ConnectionJson);
        string circuitHash = SolverCoupling.CircuitIdentity(circuit, connection, indexed);
        if (request.Goal is null || request.Goal.Count > 32 || request.Goal.Any(item => item is null ||
            item.EarliestFs > item.LatestFs || item.LatestFs > circuit.StopFs))
            throw EdaJobFiles.Error("SolverGoalDomain");
        if (input.Acquisition is null ? request.SampleGoal is not null :
            request.SampleGoal is null || request.SampleGoal.Count != input.Acquisition.Count ||
            request.SampleGoal.Any(item => item is null || item.TimeFs == 0 || item.TimeFs > circuit.StopFs ||
                item.Bits is not ("0" or "1")) ||
            !request.SampleGoal.Select(item => item.TimeFs).SequenceEqual(request.SampleGoal.Select(item => item.TimeFs).Distinct().Order()))
            throw EdaJobFiles.Error("SolverSampleGoalDomain");
        new SolverWorkerBindings(registration.Roots).Revalidate(token);
        string source = CanonicalJson.Hash(raw.GetProperty("circuit"));
        string model = CanonicalJson.Hash(Encode(new { connection.EffectiveSha256, circuit.CapacitancePf, SolverCoupling.ProfileSha256 }));
        var body = Encode(new
        {
            schema = indexed ? "chdl.ams.solver-run.plan.v2" : "chdl.ams.solver-run.plan.v1", profile = Profile, sourceSha256 = source,
            designSha256 = SolverCoupling.DesignIdentity(circuit, connection), modelSha256 = model,
            circuitSha256 = circuitHash, connectionSha256 = connection.DeclarationSha256,
            effectiveConnectionSha256 = connection.EffectiveSha256,
            toolsSha256 = SolverWorkerBindings.ProfileSha256, couplingSha256 = SolverCoupling.ProfileSha256,
            optionsSha256 = CanonicalJson.Hash(SolverCoupling.Options(circuit.OptionsProfile)),
            traceProfileSha256 = indexed ? SolverIndexedTrace.ProfileSha256 : MixedTraceWire.SolverProfileSha256, guardianSha256 = EdaJobProcess.SolverGuardianHash,
            registration.Roots.PythonSha256, goalSha256 = CanonicalJson.Hash(request.SampleGoal is null ? raw.GetProperty("goal") :
                Encode(new { crossings = raw.GetProperty("goal"), samples = raw.GetProperty("sampleGoal") })),
            request = raw, writeSet = WriteSet(circuit.MaximumIterations, indexed)
        });
        string digest = CanonicalJson.Hash(body);
        var fields = body.EnumerateObject().ToDictionary(property => property.Name, property => property.Value, StringComparer.Ordinal);
        fields.Add("planSha256", Encode(digest));
        var receipt = Encode(fields);
        return new(digest, receipt, circuit, circuitHash, new(source, model, digest), request.Goal,
            request.TraceVoltages != "Output", request.SampleGoal, indexed);
    }

    internal static string WorkerPath(int iteration, string role) =>
        "workers/" + EdaJobFiles.Hash(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{RunKey}/{iteration}/{role}")));

    internal static JsonElement Read(string file, int maximum) => CanonicalJson.Parse(EdaJobFiles.Read(file, maximum), maximum);
    private static T Decode<T>(JsonElement data, string code) where T : class
    {
        try { return data.Deserialize<T>(Wire) ?? throw EdaJobFiles.Error(code); }
        catch (JsonException) { throw EdaJobFiles.Error(code); }
    }

    private static object WriteSet(int maximumIterations, bool indexed)
    {
        var attempts = Enumerable.Range(1, maximumIterations).SelectMany(iteration => new[]
        {
            new { root = WorkerPath(iteration, "compile"), work = new[] { "input.v", "design.vvp" } },
            new { root = WorkerPath(iteration, "hdl"), work = new[] { "design.vvp" } },
            new { root = WorkerPath(iteration, "spice"), work = new[] { "request.cir", "electrical.tsv" } }
        });
        return new
        {
            root = new[] { ".gate", ".lease", "status.json", "cancel.json", "trace-provenance.json" },
            workerStore = new[] { "workers/.lock", "workers/owner.json" }, attempts,
            attemptFiles = new[] { "attempt.json", ".lease", ".session", "control/spice/spinit",
                "control/guardian.py", "control/command.json", "control/exit.json", "control/stdout.log", "control/stderr.log" },
            trace = indexed ? new[] { "originals/<iteration>.idx" } :
                new[] { "trace/publication.lock", "trace/owner.key", "trace/<artifactId>.trace.json", "trace/<artifactId>.receipt.json" },
            transient = indexed ? new[] { "AtomicSiblingTemporaryFiles", "PrivateWorkerScratch", "originals/<iteration>.idx.building" } :
                new[] { "AtomicSiblingTemporaryFiles", "PrivateWorkerScratch" }
        };
    }
}
