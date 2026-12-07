using System.Text;
using System.Text.Json;
using CSharpHDL.Model;

namespace CSharpHDL.Clocks;

/// <summary>Separate bounded M32 composition gate. The M30 inspector and its
/// frontend/profile admission remain unchanged.</summary>
public static partial class CompositionInspector
{
    public static CompositionReport Analyze(ModelDescriptor descriptor, IReadOnlyDictionary<string, IrSourceFile> currentSources,
        CompositionReview review, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(descriptor); ArgumentNullException.ThrowIfNull(currentSources); ArgumentNullException.ThrowIfNull(review); token.ThrowIfCancellationRequested();
        if (descriptor.CanonicalIr.Length > 2097152 || new UTF8Encoding(false, true).GetByteCount(descriptor.CanonicalIr) > 2097152)
            throw new CdcInspectionException("ResourceLimit", "M32 complete canonical input exceeds2MiB.");
        if (descriptor.FrontendVersion != "m31-frontend-v1" || descriptor.Name is not { Length: > 0 and <= 4096 } || descriptor.ContentHash != IrIdentity.Hash(descriptor.CanonicalIr))
            throw new CdcInspectionException("InvalidDescriptor", "Exact current M31 frontend/name/content descriptor required.");
        HardwareModel model;
        try { model = CanonicalIr.Deserialize(descriptor.CanonicalIr, token); }
        catch (InvalidIrException) { throw new CdcInspectionException("InvalidModel", "Complete native IR verification refused the descriptor."); }
        if (!IrProfile.IsM31(model.Profile) || model.Metadata is null || model.ClockMetadata is null || model.ResolutionMetadata is null || model.MemoryMetadata is not null || model.RegisterMetadata is not null)
            throw new CdcInspectionException("UnsupportedProfile", "Exact schema6 M31 composition metadata required.");
        if (descriptor.Name != model.Metadata.Configuration.RootMetadataName || CanonicalIr.Serialize(model, token) != descriptor.CanonicalIr)
            throw new CdcInspectionException("InvalidDescriptor", "Descriptor root and complete canonical bytes must match the native model.");
        if (currentSources.Count != model.Sources.Count || currentSources.Count > 64 || currentSources.Any(p => p.Value is null || p.Key != p.Value.Path) || currentSources.Values.Sum(s => (long)s.Utf16Length) > 1048576 ||
            model.Sources.Any(s => !currentSources.TryGetValue(s.Path, out var actual) || s.Hash != actual.Hash || s.Utf16Length != actual.Utf16Length))
            throw new CdcInspectionException("StaleSources", "Complete bounded current-source catalog must equal every native source entry.");
        if (model.Storage.Count > 256 || model.Processes.Count > 128 || model.Expressions.Count > 8192 || model.Instances.Count > 64 || IrVerifier.Verify(model, currentSources, token, new IrVerificationLimits(4096, 8192, 64)).Count != 0)
            throw new CdcInspectionException("InvalidModel", "Complete current-source native model exceeds the selected finite profile.");
        return new Inspection(model, descriptor.ContentHash, review, token).Run();
    }

    private sealed partial class Inspection
    {
        private readonly HardwareModel model; private readonly string content; private readonly CompositionReview review; private readonly CancellationToken token;
        private readonly CompositionEquationGraph g;
        private readonly Dictionary<string, IrExpression> expressions;
        private readonly Dictionary<string, CdcDomain> domains;
        private readonly Dictionary<string, string> processDomains, registerDomains = new(StringComparer.Ordinal);
        private readonly List<CdcFinding> findings = []; private readonly List<CdcCrossing> crossings = []; private readonly List<CompositionEquationFact> equations = [];
        private readonly HashSet<string> matchedNext = new(StringComparer.Ordinal), matchedDrives = new(StringComparer.Ordinal), usedStatements = new(StringComparer.Ordinal), usedExpressions = new(StringComparer.Ordinal), usedLocals = new(StringComparer.Ordinal), usedProcesses = new(StringComparer.Ordinal);
        private readonly Dictionary<(string, string), string> approved = [];
        private static readonly string[] RootInputs = ["clockA", "clockB", "request", "writeEnable", "readEnable"];
        private static readonly string[] RootOutputs = ["rootProducerCount", "rootConsumerCount", "rootWriteReady", "rootReadReady", "rootFull", "rootEmpty", "rootWriteAccepted", "rootReadAccepted", "rootReadData", "rootProducerReset", "rootConsumerReset", "rootProducerEnable", "rootConsumerEnable", "rootFifoWriteData"];
        private static readonly string[] LeafPorts = ["Clock", "Request", "Reset", "ResetOutput", "Enable", "Count", "State"];
        private static readonly string[] JoinRoles = ["joinWriteEnable", "joinWriteReady", "joinConsumerReset", "joinReadAccepted", "joinProducerCount", "joinProducerEnable", "joinConsumerEnable", "joinFifoWriteData"];
        private static readonly string[] FifoExtras = ["fifoWriteClock", "fifoReadClock", "fifoRequest", "fifoWriteReset", "fifoReadReset"];
        private static readonly string[] FifoKeys = ["writeBinary", "readBinary", "writeGray", "readGray", "fullState", "emptyState", "writeAck", "readAck", "readWord", "slots", "readToWrite", "writeToRead", "writeEnable", "readEnable", "writeData", "writeReady", "readReady", "full", "empty", "writeAccepted", "readAccepted", "readData"];
        internal Inspection(HardwareModel model, string content, CompositionReview review, CancellationToken token)
        {
            this.model = model; this.content = content; this.review = review; this.token = token; g = new(model, token);
            expressions = model.Expressions.ToDictionary(e => e.Id, StringComparer.Ordinal);
            domains = model.ClockMetadata.Domains.ToDictionary(d => d.Id, d => new CdcDomain(d, g.Canonical), StringComparer.Ordinal);
            processDomains = model.ClockMetadata.ProcessDomains.ToDictionary(d => d.ProcessId, d => d.DomainId, StringComparer.Ordinal);
            foreach (var write in g.Next.Values) registerDomains.Add(write.Target, processDomains[write.Process.Id]);
        }
        private string Role(string key) => review.Roles[key];
        private string C(string id) => g.Canonical[id];
        private string S(string key) => review.Fifo.Roles[key][0];
        private IrStorage Raw(string id) => g.AllStorage[id];
        private string Instance(string role) => review.Instances[role];
        private void Fail(string code, string message, IrElement? at = null, string? source = null, string? destination = null, string? sourceDomain = null, string? targetDomain = null, string? reader = null)
        {
            g.Tick(); if (findings.Count >= 256) throw new CdcInspectionException("ResourceLimit", "M32 findings exceed256; no truncated pass is possible.");
            at ??= model.Instances.Single(i => i.Instance == model.Root);
            findings.Add(new(code, message, "Unsupported", sourceDomain, targetDomain, source, destination, at.Source,
                destination is not null && g.Storage.TryGetValue(C(destination), out var cell) ? cell.Source : at.Source, reader));
        }
        private bool Cell(string id, string instance, IrStorageKind kind, IrType type)
        {
            if (!g.AllStorage.TryGetValue(id, out var cell) || cell.Instance != instance || cell.Kind != kind || !cell.Type.Equals(type) || cell.Initial is not null || !model.Metadata.Types.Any(t => t.Id == cell.TypeId && t.Kind == StructuredTypeKind.Scalar))
            { Fail("RoleTypeMismatch", "Actual selected storage must have its complete scalar instance/kind/type/initial role.", g.AllStorage.GetValueOrDefault(id)); return false; }
            return true;
        }
        private bool Equation(string role, string id, int expected, string scope, bool next = true)
        {
            var table = next ? g.Next : g.Drives; id = C(id);
            if (!table.TryGetValue(id, out var write)) { Fail("MissingEquation", "Selected role has no actual process equation: " + role, Raw(id), destination: id); return false; }
            (next ? matchedNext : matchedDrives).Add(id); usedProcesses.Add(write.Process.Id);
            usedStatements.UnionWith(write.Value.Statements); usedExpressions.UnionWith(write.Value.Expressions); usedLocals.UnionWith(write.Value.Locals);
            int actual = g.ValueOf(write, scope);
            if (actual != expected)
            {
                int difference = Difference(actual, expected); IrElement at = write.Statement;
                var candidate = write.Value.Expressions.Where(g.OriginalNodes.ContainsKey).Select(e => expressions[e])
                    .OrderBy(e => e.Source.Start).FirstOrDefault(e => g.Expand(g.OriginalNodes[e.Id], scope) == difference);
                if (candidate is not null) at = candidate;
                Fail(role.StartsWith("fifo.", StringComparison.Ordinal) ? "FifoEquationMismatch" : role.StartsWith("join.", StringComparison.Ordinal) ? "JoinEquationMismatch" : "CompositionEquationMismatch",
                    "Actual normalized equation differs from the complete selected role: " + role, at, destination: id, targetDomain: registerDomains.GetValueOrDefault(id), reader: write.Process.Id); return false;
            }
            equations.Add(new(role, id, write.Process.Id, Array.AsReadOnly(write.Value.Statements.Order(StringComparer.Ordinal).ToArray()), Array.AsReadOnly(write.Value.Expressions.Order(StringComparer.Ordinal).ToArray()), write.Statement.Source)); return true;
        }
        private int Difference(int actual, int expected)
        {
            g.Tick(); var a = g[actual]; var b = g[expected];
            if (a.Op != b.Op || !a.Type.Equals(b.Type) || a.Target != b.Target || a.Bits != b.Bits || a.High != b.High || a.Low != b.Low || a.Args.Length != b.Args.Length) return actual;
            for (int i = 0; i < a.Args.Length; i++) if (a.Args[i] != b.Args[i]) return Difference(a.Args[i], b.Args[i]);
            return actual;
        }
        internal CompositionReport Run()
        {
            bool valid = Selectors();
            if (valid)
            {
                CheckCellsAndConnections(); CheckDomains(); CheckCountersAndJoins(); bool fifo = CheckFifo();
                if (fifo) ApproveFifo(); InventoryCrossings(); Coverage();
            }
            string Hash(object value) => IrIdentity.Hash(JsonSerializer.Serialize(value));
            string sources = Hash(model.Sources.OrderBy(s => s.Path, StringComparer.Ordinal).Select(s => new { s.Path, s.Hash, s.Utf16Length }));
            string defines = Hash(review.ParseDefines); string selectors = Hash(new { review.Id, review.Rationale, review.Variant, instances = review.Instances.OrderBy(p => p.Key, StringComparer.Ordinal), roles = review.Roles.OrderBy(p => p.Key, StringComparer.Ordinal),
                review.ProducerDomainId, review.ConsumerDomainId, fifo = new { review.Fifo.Id, review.Fifo.Rationale, review.Fifo.SourceDomainId, review.Fifo.DestinationDomainId, review.Fifo.Width, review.Fifo.Depth, review.Fifo.Stages, roles = review.Fifo.Roles.OrderBy(p => p.Key, StringComparer.Ordinal) }, assumptions = review.InputDomains });
            string identity = Hash(new { schema = "chdl.clocks.m32.composition-analysis.v1", content, configuration = model.ConfigurationHash, sources, defines, selectors });
            int baselineConsumer = review.Fifo.Width == 5 ? 1 : 2;
            return new(content, model.ConfigurationHash, sources, defines, selectors, identity, g.Canonical, domains,
                findings.OrderBy(f => f.Code, StringComparer.Ordinal).ThenBy(f => f.Source?.Path, StringComparer.Ordinal).ThenBy(f => f.Source?.Start), crossings, equations,
                usedStatements.Count, usedExpressions.Count, usedLocals.Count, usedProcesses.Count,
                review.Variant == CompositionCounterVariant.ProducerIncrement2 ? 2 : 1, review.Variant == CompositionCounterVariant.ConsumerIncrementPlus1 ? baselineConsumer + 1 : baselineConsumer);
        }
        private bool Selectors()
        {
            var keys = RootInputs.Concat(RootOutputs).Concat(LeafPorts.Select(p => "producer" + p)).Concat(LeafPorts.Select(p => "consumer" + p)).Concat(JoinRoles).Concat(FifoExtras).ToHashSet(StringComparer.Ordinal);
            bool valid = review.Instances.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(["root", "producer", "fifo", "consumer", "joins"]) && review.Instances.Values.Distinct(StringComparer.Ordinal).Count() == 5 && Instance("root") == model.Root &&
                model.Instances.Select(i => i.Instance).ToHashSet(StringComparer.Ordinal).SetEquals(review.Instances.Values) && review.Roles.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(keys) && review.Roles.Values.All(g.AllStorage.ContainsKey) &&
                review.Fifo.Roles.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(FifoKeys) && review.Fifo.Roles.All(p => p.Value.Count == (p.Key == "slots" ? review.Fifo.Depth : p.Key is "readToWrite" or "writeToRead" ? review.Fifo.Stages : 1) && p.Value.All(g.AllStorage.ContainsKey));
            valid &= (review.Fifo.Width, review.Fifo.Depth, review.Fifo.Stages) is (5, 4, 2) or (8, 8, 3);
            var ids = new[] { review.ProducerDomainId, review.Fifo.SourceDomainId, review.Fifo.DestinationDomainId, review.ConsumerDomainId };
            valid &= ids.Distinct(StringComparer.Ordinal).Count() == 4 && domains.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(ids);
            valid &= review.InputDomains.All(a => g.AllStorage.ContainsKey(a.StorageId) && domains.ContainsKey(a.DomainId));
            if (!valid) Fail("InvalidSelectors", "The complete finite five-instance/four-domain/two-configuration role selection must exist exactly in the actual model.");
            return valid;
        }
        private void CheckCellsAndConnections()
        {
            var word = new IrType(review.Fifo.Width);
            foreach (string key in RootInputs) Cell(Role(key), Instance("root"), IrStorageKind.Input, IrType.Logic);
            foreach (string key in RootOutputs) Cell(Role(key), Instance("root"), IrStorageKind.Output, key is "rootProducerCount" or "rootConsumerCount" or "rootReadData" or "rootFifoWriteData" ? word : IrType.Logic);
            foreach (string leaf in new[] { "producer", "consumer" })
            {
                foreach (string suffix in new[] { "Clock", "Request", "Enable" }) Cell(Role(leaf + suffix), Instance(leaf), IrStorageKind.Input, IrType.Logic);
                Cell(Role(leaf + "Reset"), Instance(leaf), IrStorageKind.Signal, IrType.Logic); Cell(Role(leaf + "ResetOutput"), Instance(leaf), IrStorageKind.Output, IrType.Logic);
                Cell(Role(leaf + "Count"), Instance(leaf), IrStorageKind.Output, word); Cell(Role(leaf + "State"), Instance(leaf), IrStorageKind.Register, word);
            }
            foreach (string key in JoinRoles) Cell(Role(key), Instance("joins"), key is "joinProducerEnable" or "joinConsumerEnable" or "joinFifoWriteData" ? IrStorageKind.Output : IrStorageKind.Input, key is "joinProducerCount" or "joinFifoWriteData" ? word : IrType.Logic);
            foreach (string key in FifoExtras) Cell(Role(key), Instance("fifo"), key.EndsWith("Reset", StringComparison.Ordinal) ? IrStorageKind.Signal : IrStorageKind.Input, IrType.Logic);
            var selected = review.Roles.Values.Concat(review.Fifo.Roles.Values.SelectMany(v => v)).Concat(domains.Values.SelectMany(d => d.ReleaseRegisters)).ToHashSet(StringComparer.Ordinal);
            foreach (var cell in model.Storage.Where(s => !selected.Contains(s.Id))) Fail("UnrecognizedStorage", "Every actual storage carrier must have one complete reviewed composition role.", cell, destination: cell.Id);
            if (selected.Count != model.Storage.Count) Fail("StorageRoster", "The reviewed raw storage roster must cover exactly the complete actual graph.");
            var edges = new HashSet<(string, string)>();
            void Edge(string from, string to) => edges.Add((from, to));
            foreach (var (leaf, clock) in new[] { ("producer", "clockA"), ("consumer", "clockB") })
            {
                Edge(Role(clock), Role(leaf + "Clock")); Edge(Role("request"), Role(leaf + "Request")); Edge(Role(leaf == "producer" ? "joinProducerEnable" : "joinConsumerEnable"), Role(leaf + "Enable"));
                Edge(Role(leaf + "Count"), Role(leaf == "producer" ? "rootProducerCount" : "rootConsumerCount")); Edge(Role(leaf + "ResetOutput"), Role(leaf == "producer" ? "rootProducerReset" : "rootConsumerReset"));
            }
            Edge(Role("clockA"), Role("fifoWriteClock")); Edge(Role("clockB"), Role("fifoReadClock")); Edge(Role("request"), Role("fifoRequest")); Edge(Role("writeEnable"), S("writeEnable")); Edge(Role("readEnable"), S("readEnable")); Edge(Role("joinFifoWriteData"), S("writeData"));
            foreach (var (fifo, root) in new[] { ("writeReady", "rootWriteReady"), ("readReady", "rootReadReady"), ("full", "rootFull"), ("empty", "rootEmpty"), ("writeAccepted", "rootWriteAccepted"), ("readAccepted", "rootReadAccepted"), ("readData", "rootReadData") }) Edge(S(fifo), Role(root));
            foreach (var (from, to) in new[] { (Role("writeEnable"), Role("joinWriteEnable")), (S("writeReady"), Role("joinWriteReady")), (Role("consumerResetOutput"), Role("joinConsumerReset")), (S("readAccepted"), Role("joinReadAccepted")), (Role("producerCount"), Role("joinProducerCount")), (Role("joinProducerEnable"), Role("rootProducerEnable")), (Role("joinConsumerEnable"), Role("rootConsumerEnable")), (Role("joinFifoWriteData"), Role("rootFifoWriteData")) }) Edge(from, to);
            var actual = model.Connections.Select(c => (c.From, c.To)).ToHashSet();
            if (!actual.SetEquals(edges) || actual.Count != model.Connections.Count)
            { foreach (var connection in model.Connections.Where(c => !edges.Contains((c.From, c.To)))) Fail("UnexpectedEndpointConnection", "Actual typed endpoint connection bypasses or extends the complete reviewed composition.", connection); if (edges.Except(actual).Any()) Fail("MissingEndpointConnection", "A required direct typed endpoint binding is absent."); }
            if (model.ResolutionMetadata.Nets.Count != 0 || model.ResolutionMetadata.Drivers.Count != 0 || model.ResolutionMetadata.Boundaries.Count != 0) Fail("UnsupportedValueBoundary", "This M32 composition contains ordinary four-state carriers and no resolved/conversion subgraph.");
            foreach (var e in model.Expressions.Where(e => e.Op is IrOp.Read or IrOp.Q && e.Target is not null && (C(e.Target) == C(Role("clockA")) || C(e.Target) == C(Role("clockB"))))) Fail("ClockAsData", "Canonical clocks may only control their actual clocked processes.", e);
        }
    }
}
