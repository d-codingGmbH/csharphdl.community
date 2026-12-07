using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using CSharpHDL.Model;

namespace CSharpHDL.Clocks;

public sealed class StaticPipelineReview
{
    public const string Version = "chdl.pipeline.static.m30.v1";

    public StaticPipelineReview(string version, string modelId, string contentHash, string configurationHash,
        string sourceOptionsHash, string instanceId, string domainId, IReadOnlyDictionary<string, string> roles)
    {
        ArgumentNullException.ThrowIfNull(roles);
        if (roles.Count > 32)
            throw new ArgumentException("The selected pipeline has a bounded role inventory.", nameof(roles));
        var entries = roles.Take(33).ToArray();
        if (entries.Length > 32 || entries.Any(role => role.Key is null || role.Key.Length is < 1 or > 32 || !Identifier(role.Value)))
            throw new ArgumentException("Pipeline roles require bounded names and actual canonical IDs.", nameof(roles));
        if (new[] { modelId, contentHash, configurationHash, sourceOptionsHash, instanceId, domainId }.Any(id => !Identifier(id)))
            throw new ArgumentException("Expected exact lowercase SHA-256 identities, including the selected source options.");
        VersionId = version;
        ModelId = modelId;
        ContentHash = contentHash;
        ConfigurationHash = configurationHash;
        SourceOptionsHash = sourceOptionsHash;
        InstanceId = instanceId;
        DomainId = domainId;
        Roles = new ReadOnlyDictionary<string, string>(
            entries.OrderBy(p => p.Key, StringComparer.Ordinal).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal));
    }

    private static bool Identifier(string? id) =>
        id is { Length: 64 } && id.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    public string VersionId { get; }
    public string ModelId { get; }
    public string ContentHash { get; }
    public string ConfigurationHash { get; }
    public string SourceOptionsHash { get; }
    public string InstanceId { get; }
    public string DomainId { get; }
    public IReadOnlyDictionary<string, string> Roles { get; }
}

public sealed class StaticPipelineException(string code, string message, string? instanceId = null, string? elementId = null,
    IrSource? source = null, string? producerId = null, IrSource? producerSource = null) : Exception(message)
{
    public string Code { get; } = code;
    public string? InstanceId { get; } = instanceId;
    public string? ElementId { get; } = elementId;
    public IrSource? SourceSpan { get; } = source;
    public string? ProducerId { get; } = producerId;
    public IrSource? ProducerSource { get; } = producerSource;
}

public sealed record StaticPipelineFact(string Role, string StorageId, string WriterId, string ProcessId, int CommittedAge, IrSource Source);

/// <summary>Source-bound static proof for the explicitly selected two-path pipeline.</summary>
public sealed class StaticPipelineProof
{
    internal StaticPipelineProof(HardwareModel model, StaticPipelineReview review,
        IEnumerable<StaticPipelineFact> facts, string sourceCatalogHash, IrSource declaration)
    {
        ModelId = model.Id;
        ContentHash = review.ContentHash;
        ConfigurationHash = model.ConfigurationHash;
        SourceOptionsHash = review.SourceOptionsHash;
        InstanceId = review.InstanceId;
        DomainId = review.DomainId;
        SourceCatalogHash = sourceCatalogHash;
        Declaration = declaration;
        Facts = Array.AsReadOnly(facts.OrderBy(f => f.Role, StringComparer.Ordinal).ToArray());
        Identity = IrIdentity.Hash(JsonSerializer.Serialize(new
        {
            Version, ModelId, ContentHash, ConfigurationHash, SourceOptionsHash, InstanceId, DomainId, SourceCatalogHash,
            Latency, InitiationInterval, Declaration, roles = review.Roles, Facts,
        }));
    }

    public string Version => StaticPipelineReview.Version;
    public string ModelId { get; }
    public string ContentHash { get; }
    public string ConfigurationHash { get; }
    public string SourceOptionsHash { get; }
    public string InstanceId { get; }
    public string DomainId { get; }
    public string SourceCatalogHash { get; }
    public string Identity { get; }
    public IrSource Declaration { get; }
    public int Latency => 2;
    public int InitiationInterval => 2;
    public IReadOnlyList<StaticPipelineFact> Facts { get; }
}

public static class StaticPipelineInspector
{
    private static readonly string[] Inputs = ["Clock", "ResetRequest", "InputValid", "ChooseSlow", "X", "Y"];
    private static readonly string[] Outputs = ["InputReady", "OutputValid", "Result"];
    private static readonly string[] Signals = ["Reset", "Issue"];
    private static readonly string[] ControlRegisters = ["Reset0", "Reset1", "Phase"];
    private static readonly string[] TokenRegisters = ["Valid0", "Valid1", "Valid2", "Select0", "Select1",
        "Fast0", "Fast1", "Xor0", "Slow1", "Result2"];
    private static readonly string[] Words = ["X", "Y", "Result", "Fast0", "Fast1", "Xor0", "Slow1", "Result2"];

    /// <summary>Consumes the actual current catalog and canonical descriptor, without admitting any old profile implicitly.</summary>
    public static StaticPipelineProof Admit(ModelDescriptor descriptor, IReadOnlyDictionary<string, IrSourceFile> currentSources,
        StaticPipelineReview review, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(currentSources);
        ArgumentNullException.ThrowIfNull(review);
        token.ThrowIfCancellationRequested();
        if (descriptor.CanonicalIr.Length > 1_048_576 || Encoding.UTF8.GetByteCount(descriptor.CanonicalIr) > 1_048_576)
            throw new StaticPipelineException("ResourceLimit", "The static pipeline descriptor exceeds 1 MiB.");
        if (descriptor.FrontendVersion != "m30-frontend-v1" || review.VersionId != StaticPipelineReview.Version)
            throw new StaticPipelineException("PipelineUnsupportedSchedule", "Select the exact M30 static pipeline version explicitly.");
        HardwareModel model;
        try
        {
            model = CanonicalIr.Deserialize(descriptor.CanonicalIr, token);
        }
        catch (InvalidIrException)
        {
            throw new StaticPipelineException("PipelineInvalidModel", "Canonical selected-profile IR was not admitted.");
        }
        var owner = model.Instances.FirstOrDefault(i => i.Instance == model.Root);
        var declaration = owner?.Source;
        if (!IrProfile.IsM30(model.Profile) || model.Metadata is null || model.ClockMetadata is null ||
            descriptor.Name != model.Metadata.Configuration.RootMetadataName)
            throw new StaticPipelineException("PipelineUnsupportedSchedule", "The fixed schedule requires the current scalar M30 IR.",
                owner?.Id, owner?.Id, declaration);
        if (CanonicalIr.Serialize(model, token) != descriptor.CanonicalIr || IrIdentity.Hash(descriptor.CanonicalIr) != descriptor.ContentHash ||
            review.ContentHash != descriptor.ContentHash || review.ConfigurationHash != model.ConfigurationHash || review.ModelId != model.Id ||
            review.InstanceId != owner?.Id)
            throw new StaticPipelineException("PipelineStaleContract", "The selected source, model, configuration or realized instance differs.",
                owner?.Id, owner?.Id, declaration);
        if (currentSources.Count != model.Sources.Count || currentSources.Count > 8 ||
            model.Sources.Any(s => !currentSources.TryGetValue(s.Path, out var actual) ||
                actual is null || actual.Path != s.Path || actual.Hash != s.Hash || actual.Utf16Length != s.Utf16Length))
            throw new StaticPipelineException("PipelineStaleContract", "The complete actual original-source catalog is required.",
                owner?.Id, owner?.Id, declaration);
        if (model.Instances.Count != 1 || model.Connections.Count != 0 || model.Processes.Count != 2 ||
            model.Storage.Count > 32 || model.Expressions.Count > 512 || model.Metadata.Configuration.Streams.Count != 0 ||
            model.MemoryMetadata is not null || model.RegisterMetadata is not null || model.AsyncResets is not null)
            throw new StaticPipelineException("PipelineUnsupportedSchedule", "The fixed profile admits one scalar pipeline with no feedback channel.",
                owner?.Id, owner?.Id, declaration);
        var findings = IrVerifier.Verify(model, currentSources, token);
        if (findings.Count != 0)
            throw new StaticPipelineException("PipelineInvalidModel", "Current-source IR verification did not pass.",
                owner?.Id, findings[0].Element, findings[0].Source ?? declaration);
        string sourceCatalogHash = IrIdentity.Hash(JsonSerializer.Serialize(model.Sources.OrderBy(s => s.Path, StringComparer.Ordinal)));
        try
        {
            return new Inspection(model, owner!, review, token).Run(sourceCatalogHash);
        }
        catch (CdcInspectionException error)
        {
            throw new StaticPipelineException(error.Code == "ResourceLimit" ? "ResourceLimit" : "PipelineUnsupportedSchedule",
                error.Message, owner?.Id, owner?.Id, declaration);
        }
    }

    private sealed class Inspection
    {
        private readonly HardwareModel model;
        private readonly IrInstance owner;
        private readonly StaticPipelineReview review;
        private readonly CdcGraph graph;
        private readonly Dictionary<string, int> ages = new(StringComparer.Ordinal);
        private readonly HashSet<string> visiting = new(StringComparer.Ordinal);
        private readonly HashSet<string> transactionRegisters;
        private readonly HashSet<string> transactionInputs;
        private readonly IrType word = new(5);
        private int zero;
        private int reset;
        private int issue;

        internal Inspection(HardwareModel model, IrInstance owner, StaticPipelineReview review, CancellationToken token)
        {
            this.model = model;
            this.owner = owner;
            this.review = review;
            graph = new CdcGraph(model, token);
            VerifyRoles();
            transactionRegisters = TokenRegisters.Select(Role).ToHashSet(StringComparer.Ordinal);
            transactionInputs = new[] { Role("X"), Role("Y"), Role("ChooseSlow") }.ToHashSet(StringComparer.Ordinal);
        }

        internal StaticPipelineProof Run(string sourceCatalogHash)
        {
            var domains = model.ClockMetadata.Domains;
            var bindings = model.ClockMetadata.ProcessDomains;
            var clocked = model.Processes.SingleOrDefault(p => p.Kind == IrProcessKind.Clocked);
            if (domains.Count != 1 || clocked is null || clocked.Trigger != IrTrigger.ExactZeroToOne ||
                clocked.Clock != Role("Clock") || bindings.Count != 1 || bindings[0].ProcessId != clocked.Id)
                throw Failure("PipelineUnsupportedSchedule", "All writes must share the selected rising edge.", clocked);
            var domain = domains[0];
            if (domain.Id != review.DomainId || bindings[0].DomainId != domain.Id || domain.Instance != owner.Instance ||
                domain.ClockId != Role("Clock") || domain.ResetRequestId != Role("ResetRequest") || domain.EffectiveResetId != Role("Reset") ||
                !domain.ReleaseRegisters.SequenceEqual(new[] { Role("Reset0"), Role("Reset1") }))
                throw Failure("PipelineStaleContract", "Clock, local reset, release registers and reviewed domain identity differ.", domain);

            var declarations = model.Metadata.Configuration.Latencies;
            if (declarations.Count != 1)
                throw Failure("PipelineUnsupportedSchedule", "One source-bound HardwareLatency declaration is required.", owner);
            var latency = declarations[0];
            if (latency.InstanceId != owner.Id || latency.ClockId != Role("Clock") || latency.ResetId != Role("ResetRequest") ||
                latency.EnableId != Role("InputValid") || latency.StallId is not null || latency.AbortId is not null ||
                latency.Cycles != 2 || latency.InitiationInterval != 2 || latency.Capacity != 0)
                throw new StaticPipelineException("PipelineUnsupportedSchedule",
                    "Expected the selected fixed two-cycle/two-edge contract without stall, abort or capacity override.",
                    owner.Id, owner.Id, latency.Source);

            if (graph.Unsupported.Count != 0)
                throw Failure("PipelineUnsupportedSchedule", "Conditional register updates are outside the fixed schedule.",
                    graph.Unsupported[0].Statement);
            if (!graph.Next.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(TokenRegisters.Concat(ControlRegisters).Select(Role)) ||
                !graph.Drives.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(Signals.Concat(Outputs).Select(Role)))
                throw Failure("PipelineUnsupportedSchedule", "All storage requires exact owned next-state and output writers.", owner);
            foreach (var write in graph.Next.Values)
                if (write.Process.Id != clocked.Id)
                    throw Failure("PipelineUnsupportedSchedule", "A register writer belongs to a different realized process.", write.Statement);
            foreach (var register in TokenRegisters)
            {
                var cell = Role(register);
                var write = graph.Next[cell];
                if (graph.Leaves(write.Value).Contains(cell))
                    throw Failure("PipelineUnsupportedSchedule", "Data-dependent hold, feedback or stall is outside the static pipeline.",
                        write.Statement, graph.Storage[cell]);
            }

            zero = graph.Zero(IrType.Logic);
            reset = graph.Read(Role("Reset"));
            issue = graph.Read(Role("Issue"));
            var phase = Q("Phase");
            var expectedReset = Or(R("ResetRequest"), Q("Reset1"));
            Same("Reset", reset, expectedReset, false);
            CheckIssueDistance(phase);

            foreach (var role in TokenRegisters)
                _ = StageAge(Role(role));
            if (ages[Role("Result2")] != latency.Cycles || ages[Role("Valid2")] != latency.Cycles)
                throw Failure("PipelineEarlyConsumption", "The data and valid boundaries do not reach the declared committed age.",
                    graph.Next[Role("Result2")].Statement, graph.Next[Role("Valid2")].Statement);
            VerifyEquations(phase);

            var facts = TokenRegisters.Select(role =>
            {
                var write = graph.Next[Role(role)];
                return new StaticPipelineFact(role, write.Target, write.Statement.Id, write.Process.Id,
                    ages[write.Target], write.Statement.Source);
            });
            return new StaticPipelineProof(model, review, facts, sourceCatalogHash, latency.Source);
        }

        private void VerifyRoles()
        {
            var inventory = Inputs.Select(r => (r, IrStorageKind.Input)).Concat(Outputs.Select(r => (r, IrStorageKind.Output)))
                .Concat(Signals.Select(r => (r, IrStorageKind.Signal)))
                .Concat(ControlRegisters.Concat(TokenRegisters).Select(r => (r, IrStorageKind.Register))).ToArray();
            if (review.Roles.Count != inventory.Length || graph.Storage.Count != inventory.Length ||
                review.Roles.Values.Distinct(StringComparer.Ordinal).Count() != inventory.Length)
                throw Failure("PipelineStaleContract", "The selected role catalog is incomplete, aliased or has extra storage.", owner);
            foreach (var (role, kind) in inventory)
            {
                if (!review.Roles.TryGetValue(role, out var id) || !graph.Storage.TryGetValue(id, out var cell) ||
                    cell.Instance != owner.Instance || cell.Key != owner.Key + "." + role ||
                    cell.Kind != kind || !cell.Type.Equals(Words.Contains(role, StringComparer.Ordinal) ? word : IrType.Logic))
                    throw Failure("PipelineStaleContract", "The actual source/instance storage differs for " + role + ".", owner);
            }
        }

        private void CheckIssueDistance(int phase)
        {
            var issueWrite = graph.Drives[Role("Issue")];
            var phaseWrite = graph.Next[Role("Phase")];
            int delay = graph.Value(phaseWrite);

            bool Evaluate(int id, bool state, bool activeReset, bool valid, CdcGraph.Write at)
            {
                graph.Tick();
                if (id == phase) return state;
                if (id == reset) return activeReset;
                if (id == R("InputValid")) return valid;
                var node = graph[id];
                bool A(int index) => Evaluate(node.Args[index], state, activeReset, valid, at);
                return node.Op switch
                {
                    IrOp.Literal when node.Bits == "0" => false,
                    IrOp.Literal when node.Bits == "1" => true,
                    IrOp.Not => !A(0),
                    IrOp.And => A(0) && A(1),
                    IrOp.Or => A(0) || A(1),
                    IrOp.Mux => A(0) ? A(1) : A(2),
                    _ => throw Failure("PipelineUnsupportedSchedule", "Issue and phase require a closed binary recurrence.",
                        at.Statement, phaseWrite.Statement)
                };
            }

            // In the finite selected II=2 profile, remembering a start on the preceding edge
            // suffices. Walk every reachable state and both values of the validity input.
            var queue = new Queue<(bool Phase, bool PreviousStart)>();
            var seen = new HashSet<(bool Phase, bool PreviousStart)>();
            queue.Enqueue((false, false));
            bool reachableStart = false;
            while (queue.TryDequeue(out var state))
            {
                if (!seen.Add(state)) continue;
                foreach (bool valid in new[] { false, true })
                {
                    if (Evaluate(issue, state.Phase, true, valid, issueWrite) ||
                        Evaluate(delay, state.Phase, true, valid, phaseWrite))
                        throw Failure("PipelineUnsupportedSchedule", "Reset must suppress issue and clear phase.",
                            issueWrite.Statement, phaseWrite.Statement);
                    bool starts = Evaluate(issue, state.Phase, false, valid, issueWrite);
                    if (state.PreviousStart && starts)
                        throw Failure("PipelineOverlappingIssue", "The actual same-instance recurrence permits starts on adjacent rising edges.",
                            issueWrite.Statement, phaseWrite.Statement);
                    reachableStart |= starts;
                    queue.Enqueue((Evaluate(delay, state.Phase, false, valid, phaseWrite), starts));
                }
            }
            if (!reachableStart)
                throw Failure("PipelineUnsupportedSchedule", "The static issue recurrence never admits a transaction.", issueWrite.Statement);
        }

        private int StageAge(string id)
        {
            if (ages.TryGetValue(id, out int age)) return age;
            var writer = graph.Next[id];
            if (!visiting.Add(id))
                throw Failure("PipelineUnsupportedSchedule", "A cyclic token dependency has no bounded transaction age.", writer.Statement);
            age = checked(Arrival(graph.Value(writer), writer) + 1);
            if (age > 2)
                throw Failure("PipelineUnsupportedSchedule", "The token escapes the three committed stage boundaries.", writer.Statement);
            visiting.Remove(id);
            ages.Add(id, age);
            return age;
        }

        private int Arrival(int id, CdcGraph.Write writer)
        {
            graph.Tick();
            var node = graph[id];
            if (id == issue)
                return -1;
            if (node.Op == IrOp.Read && node.Target is not null && transactionInputs.Contains(node.Target))
                return -1;
            if (node.Op == IrOp.Q && node.Target is not null && transactionRegisters.Contains(node.Target))
                return StageAge(node.Target);
            if (node.Op == IrOp.ShiftLeft && graph[node.Args[1]].Op == IrOp.Literal)
                return Arrival(node.Args[0], writer);
            if (node.Op == IrOp.Mux)
            {
                var (condition, whenTrue, whenFalse) = (node.Args[0], node.Args[1], node.Args[2]);
                if (condition == reset && whenTrue == zero)
                    return Arrival(whenFalse, writer);
                if (whenFalse == graph.Zero(node.Type))
                {
                    int gate = condition;
                    var control = graph[condition];
                    if (control.Op == IrOp.And && control.Args[0] == Not(reset))
                        gate = control.Args[1];
                    int gateAge = Arrival(gate, writer);
                    int dataAge = Arrival(whenTrue, writer);
                    if (gateAge != dataAge)
                        throw Failure(gateAge < dataAge ? "PipelineEarlyConsumption" : "PipelineUnalignedArrival",
                            $"The gate consumes committed age {gateAge} while data is at age {dataAge}.",
                            writer.Statement, LatestProducer(whenTrue));
                    return dataAge;
                }
                return Aligned(node.Args, writer);
            }
            if (node.Op is IrOp.Add or IrOp.Xor)
                return Aligned(node.Args, writer);
            throw Failure("PipelineUnsupportedSchedule", "The token has an unreviewed operand, gate or stage operation.", writer.Statement);
        }

        private int Aligned(IEnumerable<int> arguments, CdcGraph.Write writer)
        {
            var values = arguments.Select(id => (Id: id, Age: Arrival(id, writer))).ToArray();
            int age = values[0].Age;
            if (values.Any(value => value.Age != age))
            {
                var early = values.OrderBy(value => value.Age).First();
                var late = values.OrderByDescending(value => value.Age).First();
                throw Failure("PipelineUnalignedArrival",
                    $"The reconvergent operands carry committed ages {early.Age} and {late.Age}.", writer.Statement, LatestProducer(late.Id));
            }
            return age;
        }

        private IrElement? LatestProducer(int node)
        {
            return graph.Leaves(node).Where(transactionRegisters.Contains)
                .OrderByDescending(id => ages.GetValueOrDefault(id)).ThenBy(id => id, StringComparer.Ordinal)
                .Select(id => graph.Next[id].Statement).FirstOrDefault();
        }

        private void VerifyEquations(int phase)
        {
            int one = graph.Literal(IrType.Logic, 1);
            int wordZero = graph.Zero(word);
            int ready = And(Not(reset), Not(phase));
            Same("InputReady", graph.Read(Role("InputReady")), ready, false);
            Same("Issue", issue, And(ready, R("InputValid")), false);
            Same("OutputValid", graph.Read(Role("OutputValid")), Q("Valid2"), false);
            Same("Result", graph.Read(Role("Result")), Q("Result2"), false);
            Next("Reset0", graph.Mux(R("ResetRequest"), one, zero));
            Next("Reset1", graph.Mux(R("ResetRequest"), one, Q("Reset0")));
            Next("Phase", graph.Mux(reset, zero, Not(phase)));
            Next("Valid0", issue);
            Next("Valid1", graph.Mux(reset, zero, Q("Valid0")));
            Next("Valid2", graph.Mux(reset, zero, Q("Valid1")));
            Next("Select0", graph.Mux(issue, R("ChooseSlow"), zero));
            Next("Select1", graph.Mux(Q("Valid0"), Q("Select0"), zero));
            Next("Fast0", graph.Mux(issue, graph.Binary(IrOp.Add, R("X"), R("Y")), wordZero));
            Next("Xor0", graph.Mux(issue, graph.Binary(IrOp.Xor, R("X"), R("Y")), wordZero));
            Next("Fast1", graph.Mux(Q("Valid0"), Q("Fast0"), wordZero));
            Next("Slow1", graph.Mux(Q("Valid0"),
                graph.Binary(IrOp.ShiftLeft, Q("Xor0"), graph.Literal(new IrType(32), 1)), wordZero));
            Next("Result2", graph.Mux(And(Not(reset), Q("Valid1")),
                graph.Mux(Q("Select1"), Q("Slow1"), Q("Fast1")), wordZero));
        }

        private string Role(string name) => review.Roles[name];
        private int R(string name) => graph.Read(Role(name));
        private int Q(string name) => graph.Q(Role(name));
        private int Not(int arg) => graph.Unary(IrOp.Not, arg);
        private int And(int a, int b) => graph.Binary(IrOp.And, a, b);
        private int Or(int a, int b) => graph.Binary(IrOp.Or, a, b);
        private void Next(string role, int expected) => Same(role, graph.Value(graph.Next[Role(role)]), expected, true);
        private void Same(string role, int actual, int expected, bool clocked)
        {
            if (actual != expected)
                throw Failure("PipelineUnsupportedSchedule", "The current equation does not match the reviewed role " + role + ".",
                    (clocked ? graph.Next : graph.Drives)[Role(role)].Statement);
        }
        private StaticPipelineException Failure(string code, string message, IrElement? element, IrElement? producer = null) =>
            new(code, message, owner.Id, (element ?? owner).Id, (element ?? owner).Source, producer?.Id, producer?.Source);
    }
}
