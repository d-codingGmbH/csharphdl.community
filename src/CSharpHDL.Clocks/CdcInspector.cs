using System.Text;
using System.Text.Json;
using CSharpHDL.Model;

namespace CSharpHDL.Clocks;

/// <summary>A deliberately finite structural analysis. Its facts describe the
/// reviewed logical graph, never physical CDC safety, timing or MTBF.</summary>
public static class CdcInspector
{
    public const int LargeLogicalModelBytes = 16_777_216;

    public static CdcReport Analyze(ModelDescriptor descriptor, IReadOnlyDictionary<string, IrSourceFile> currentSources,
        CdcReviewedPatterns patterns, IEnumerable<CdcInputDomainAssumption>? inputDomainAssumptions = null,
        CancellationToken token = default)
        => AnalyzeCore(descriptor, currentSources, patterns, inputDomainAssumptions, false, token);

    /// <summary>Inspect the reviewed logical equations with the larger model and payload envelope.</summary>
    public static CdcReport AnalyzeLarge(ModelDescriptor descriptor, IReadOnlyDictionary<string, IrSourceFile> currentSources,
        CdcReviewedPatterns patterns, IEnumerable<CdcInputDomainAssumption>? inputDomainAssumptions = null,
        CancellationToken token = default)
        => AnalyzeCore(descriptor, currentSources, patterns, inputDomainAssumptions, true, token);

    private static CdcReport AnalyzeCore(ModelDescriptor descriptor, IReadOnlyDictionary<string, IrSourceFile> currentSources,
        CdcReviewedPatterns patterns, IEnumerable<CdcInputDomainAssumption>? inputDomainAssumptions, bool large, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(descriptor); ArgumentNullException.ThrowIfNull(currentSources); ArgumentNullException.ThrowIfNull(patterns);
        token.ThrowIfCancellationRequested();
        int maxBytes = large ? LargeLogicalModelBytes : 1_048_576;
        if (descriptor.CanonicalIr.Length > maxBytes || Encoding.UTF8.GetByteCount(descriptor.CanonicalIr) > maxBytes)
            throw new CdcInspectionException("ResourceLimit", $"CDC canonical input exceeds {maxBytes} bytes.");
        if (descriptor.FrontendVersion != "m30-frontend-v1" && !(large && descriptor.FrontendVersion == "m31-frontend-v1"))
            throw new CdcInspectionException("UnsupportedProfile", "CDC analysis requires the selected clocked frontend.");
        if (descriptor.Name.Length is < 1 or > 4096 ||
            descriptor.ContentHash != IrIdentity.Hash(descriptor.CanonicalIr))
            throw new CdcInspectionException("InvalidDescriptor", "The descriptor must bind the exact M30 frontend and canonical content hash.");
        HardwareModel model;
        try { model = CanonicalIr.Deserialize(descriptor.CanonicalIr, token); }
        catch (InvalidIrException e) { throw new CdcInspectionException(e.Findings.Any(f => f.Code == "UnsupportedProfile") ? "UnsupportedProfile" : "InvalidModel", "Descriptor IR failed selected-profile admission."); }
        bool clockOnlyM31 = large && IrProfile.IsM31(model.Profile) && model.ClockMetadata?.Domains.Count > 0 &&
            model.ResolutionMetadata is { Nets.Count: 0, Drivers.Count: 0, Boundaries.Count: 0 };
        if (!IrProfile.MatchesFrontend(model.Profile, descriptor.FrontendVersion) || !(IrProfile.IsM30(model.Profile) || clockOnlyM31))
            throw new CdcInspectionException("UnsupportedProfile", "Logical CDC analysis requires M30 or the selected clock-only M31 profile.");
        if (CanonicalIr.Serialize(model, token) != descriptor.CanonicalIr) throw new CdcInspectionException("InvalidDescriptor", "The descriptor encoding is not canonical.");
        if (currentSources.Count != model.Sources.Count || currentSources.Count > 64 || currentSources.Any(p => p.Value is null || p.Key != p.Value.Path) ||
            model.Sources.Any(s => !currentSources.TryGetValue(s.Path, out var current) || current.Hash != s.Hash || current.Utf16Length != s.Utf16Length))
            throw new CdcInspectionException("StaleSources", "Every original source catalog entry must match the current source proof.");
        if (IrVerifier.Verify(model, currentSources, token).Count != 0) throw new CdcInspectionException("InvalidModel", "Current-source IR verification failed.");
        var assumptions = (inputDomainAssumptions ?? []).Take(1025).ToArray();
        if (assumptions.Length > 1024 || assumptions.Any(a => a is null || !CdcReviewedPattern.CanonicalId(a.StorageId) || !CdcReviewedPattern.CanonicalId(a.DomainId) ||
                string.IsNullOrWhiteSpace(a.Rationale) || a.Rationale.Length > 2048 || a.Rationale.Any(char.IsControl)))
            throw new ArgumentException("Input-domain assumptions must be finite, nonnull and carry a review rationale.", nameof(inputDomainAssumptions));
        return new Inspection(model, descriptor.ContentHash, patterns, assumptions, large, token).Run();
    }

    private sealed class Inspection
    {
        private readonly HardwareModel model;
        private readonly string hash;
        private readonly bool large;
        private readonly CdcReviewedPatterns reviewed;
        private readonly CdcInputDomainAssumption[] assumptions;
        private readonly CdcGraph g;
        private readonly Dictionary<string, CdcDomain> domains;
        private readonly Dictionary<string, string> processDomains;
        private readonly Dictionary<string, string> registerDomains = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> inputDomains = new(StringComparer.Ordinal);
        private readonly HashSet<string> specialInputs = new(StringComparer.Ordinal);
        private readonly List<CdcFinding> findings = [];
        private readonly List<CdcCrossing> crossings = [];
        private readonly List<CdcPatternFact> facts = [];
        private readonly Dictionary<(string Source, string Target), (string Classification, CdcReviewedPattern Pattern)> approved = [];
        private readonly HashSet<string> matchedRegisters = new(StringComparer.Ordinal);
        private readonly HashSet<string> matchedDrives = new(StringComparer.Ordinal);
        private readonly HashSet<string> badResetDomains = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<string>> consumers = new(StringComparer.Ordinal);
        private readonly HashSet<string> diagnosed = new(StringComparer.Ordinal);

        internal Inspection(HardwareModel model, string hash, CdcReviewedPatterns reviewed, CdcInputDomainAssumption[] assumptions, bool large, CancellationToken token)
        {
            this.model = model; this.hash = hash; this.reviewed = reviewed; this.assumptions = assumptions; this.large = large;
            g = new CdcGraph(model, token);
            domains = model.ClockMetadata.Domains.ToDictionary(d => d.Id, d => new CdcDomain(d, g.Canonical), StringComparer.Ordinal);
            processDomains = model.ClockMetadata.ProcessDomains.ToDictionary(p => p.ProcessId, p => p.DomainId, StringComparer.Ordinal);
            foreach (var write in g.Next.Values)
            {
                if (!processDomains.TryGetValue(write.Process.Id, out var domain)) throw new CdcInspectionException("InvalidModel", "Every register writer needs a declared realized domain.");
                registerDomains.Add(write.Target, domain);
            }
            foreach (var assumption in assumptions)
            {
                if (!g.Storage.TryGetValue(assumption.StorageId, out var storage) || storage.Kind != IrStorageKind.Input || !domains.ContainsKey(assumption.DomainId) || !inputDomains.TryAdd(assumption.StorageId, assumption.DomainId))
                    throw new ArgumentException("Assumptions must select distinct canonical input storage and existing domains.", nameof(assumptions));
            }
            foreach (var domain in domains.Values) { specialInputs.Add(domain.ClockId); specialInputs.Add(domain.ResetRequestId); }
            foreach (var write in g.Next.Values.Concat(g.Drives.Values))
                foreach (string source in g.Leaves(write.Value))
                {
                    if (!consumers.TryGetValue(source, out var targets)) consumers.Add(source, targets = new HashSet<string>(StringComparer.Ordinal));
                    targets.Add(write.Target);
                }
        }

        internal CdcReport Run()
        {
            foreach (var branch in g.Unsupported)
                Add(new CdcFinding("UnsupportedControlFlow", "Conditional statements are outside the reviewed unconditional-equation shapes.", "Unsupported", destinationDomainId: processDomains.GetValueOrDefault(branch.Process.Id), targetSource: branch.Statement.Source, readerProcessId: branch.Process.Id));
            CheckResetDomains();
            var patternIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var pattern in reviewed.Level.Cast<CdcReviewedPattern>().Concat(reviewed.Fifo).OrderBy(p => p.Id, StringComparer.Ordinal))
            {
                if (!patternIds.Add(pattern.Id)) throw new ArgumentException("Reviewed pattern IDs must be unique.");
                if (!domains.ContainsKey(pattern.SourceDomainId) || !domains.ContainsKey(pattern.DestinationDomainId) || pattern.SourceDomainId == pattern.DestinationDomainId)
                    throw new ArgumentException("Pattern directions must bind two existing distinct realized domains.");
                bool valid = pattern is CdcLevelPattern level ? CheckLevel(level) : CheckFifo((CdcFifoPattern)pattern);
                if (!valid) Add(new CdcFinding("UnsupportedPattern", "The reviewed roles do not match the entire supported typed equation graph; no approval facts were issued.", "Unsupported",
                    pattern.SourceDomainId, pattern.DestinationDomainId, source: domains[pattern.SourceDomainId].Source, targetSource: domains[pattern.DestinationDomainId].Source));
            }
            CheckReconvergence();
            InventoryCrossings();
            // Unbound synchronous logic is outside this bounded library proof as
            // well. A role map cannot conceal an additional same-clock writer.
            foreach (var write in g.Next.Values.OrderBy(w => w.Target, StringComparer.Ordinal))
                if (!matchedRegisters.Contains(write.Target) && !domains.Values.Any(d => d.ReleaseRegisters.Contains(write.Target)))
                    Add(new CdcFinding("UnsupportedPattern", "Register equation is not covered by a complete reviewed library shape.", "Unsupported", destinationDomainId: registerDomains[write.Target], targetStorageId: write.Target, source: write.Statement.Source, targetSource: write.Statement.Source, readerProcessId: write.Process.Id));
            foreach (var drive in g.Drives.Values.OrderBy(w => w.Target, StringComparer.Ordinal))
                if (!matchedDrives.Contains(drive.Target))
                    Add(new CdcFinding("UnsupportedPattern", "Combinational driver is outside the complete reviewed library interface.", "Unsupported", targetStorageId: drive.Target, source: drive.Statement.Source, targetSource: drive.Statement.Source, readerProcessId: drive.Process.Id));
            var orderedAssumptions = assumptions.OrderBy(a => a.StorageId, StringComparer.Ordinal).ThenBy(a => a.DomainId, StringComparer.Ordinal).ToArray();
            string assumptionsHash = IrIdentity.Hash(JsonSerializer.Serialize(orderedAssumptions));
            string bindingsHash = IrIdentity.Hash(JsonSerializer.Serialize(reviewed.Level.Cast<CdcReviewedPattern>().Concat(reviewed.Fifo).OrderBy(p => p.Id, StringComparer.Ordinal).Select(p => new
            {
                p.Id, p.Rationale, p.SourceDomainId, p.DestinationDomainId, kind = p is CdcLevelPattern ? "Level" : "Fifo",
                depth = (p as CdcFifoPattern)?.Depth, width = (p as CdcFifoPattern)?.Width, stages = (p as CdcFifoPattern)?.Stages,
                roles = p.Roles.OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => new { r.Key, ids = r.Value })
            })));
            string sourceHash = IrIdentity.Hash(JsonSerializer.Serialize(model.Sources.OrderBy(s => s.Path, StringComparer.Ordinal).Select(s => new { s.Path, s.Hash, s.Utf16Length })));
            string identity = IrIdentity.Hash(JsonSerializer.Serialize(new { analysis = large ? "chdl.clocks.logical-cdc-analysis.v2" : "chdl.clocks.m30.cdc-analysis.v1", contentHash = hash, sourceCatalogHash = sourceHash, assumptionsHash, reviewedBindingsHash = bindingsHash }));
            return new CdcReport(model, hash, sourceHash, g.Canonical, registerDomains, domains,
                findings.OrderBy(f => f.Code, StringComparer.Ordinal).ThenBy(f => f.SourceStorageId, StringComparer.Ordinal).ThenBy(f => f.TargetStorageId, StringComparer.Ordinal),
                crossings.OrderBy(c => c.SourceStorageId, StringComparer.Ordinal).ThenBy(c => c.TargetStorageId, StringComparer.Ordinal), facts.OrderBy(f => f.PatternId, StringComparer.Ordinal).ThenBy(f => f.SourceStorageId, StringComparer.Ordinal),
                orderedAssumptions, assumptionsHash, bindingsHash, identity, large);
        }

        private void Add(CdcFinding finding)
        {
            g.Tick(); string key = string.Join('|', finding.Code, finding.SourceStorageId, finding.TargetStorageId, finding.DestinationDomainId, finding.TargetSource?.Start);
            if (!diagnosed.Add(key)) return;
            if (findings.Count >= 256) throw new CdcInspectionException("ResourceLimit", "Complete CDC findings exceed 256; analysis was not truncated.");
            findings.Add(finding);
        }
        private void Located(string code, string message, string sourceId, CdcGraph.Write target, string? sourceDomain = null, string disposition = "Unsafe")
            => Add(new CdcFinding(code, message, disposition, sourceDomain ?? registerDomains.GetValueOrDefault(sourceId) ?? inputDomains.GetValueOrDefault(sourceId), registerDomains.GetValueOrDefault(target.Target),
                sourceId, target.Target, g.Storage[sourceId].Source, target.Statement.Source, target.Process.Id));
        private int Reset(CdcDomain domain) => g.Binary(IrOp.Or, g.Read(domain.ResetRequestId), g.Q(domain.ReleaseRegisters[^1]));
        private bool Equation(string id, int expected, bool next = true)
            => (next ? g.Next : g.Drives).TryGetValue(id, out var write) && g.Value(write) == expected;
        private bool Register(string id, string domain, IrType? type = null)
            => g.Storage.TryGetValue(id, out var storage) && Scalar(storage) && storage.Kind == IrStorageKind.Register && storage.Initial is null && registerDomains.GetValueOrDefault(id) == domain && (type is null || storage.Type.Equals(type));
        private bool Scalar(IrStorage storage) => model.Metadata.Types.Any(t => t.Id == storage.TypeId && t.Kind == StructuredTypeKind.Scalar);
        private bool Output(string id) => g.Storage.TryGetValue(id, out var storage) && Scalar(storage) && storage.Kind == IrStorageKind.Output;
        private bool Input(string id, string domain, IrType? type = null)
            => g.Storage.TryGetValue(id, out var storage) && Scalar(storage) && storage.Kind == IrStorageKind.Input && inputDomains.GetValueOrDefault(id) == domain && (type is null || storage.Type.Equals(type));
        private void CheckResetDomains()
        {
            foreach (var domain in domains.Values.OrderBy(d => d.Id, StringComparer.Ordinal))
            {
                bool valid = domain.ReleaseRegisters.Count is 2 or 3;
                for (int index = 0; index < domain.ReleaseRegisters.Count; index++)
                {
                    string stage = domain.ReleaseRegisters[index];
                    int expected = g.Mux(g.Read(domain.ResetRequestId), g.Literal(IrType.Logic, 1), index == 0 ? g.Zero(IrType.Logic) : g.Q(domain.ReleaseRegisters[index - 1]));
                    if (!Register(stage, domain.Id, IrType.Logic) || !Equation(stage, expected))
                    {
                        valid = false;
                        if (g.Next.TryGetValue(stage, out var write)) Located("UnsafeResetRelease", "Reset release must shift asserted bits through every declared local stage.", domain.ResetRequestId, write, domain.Id);
                    }
                }
                if (!Equation(domain.EffectiveResetId, Reset(domain), false))
                {
                    valid = false;
                    if (g.Drives.TryGetValue(domain.EffectiveResetId, out var drive))
                        Add(new CdcFinding("UnsafeResetRelease", "Effective reset must be request OR the final declared local release register.", sourceDomainId: domain.Id, destinationDomainId: domain.Id, sourceStorageId: domain.ResetRequestId,
                            targetStorageId: domain.EffectiveResetId, source: g.Storage[domain.ResetRequestId].Source, targetSource: drive.Statement.Source, readerProcessId: drive.Process.Id));
                }
                if (!valid) badResetDomains.Add(domain.Id);
                matchedDrives.Add(domain.EffectiveResetId);
                foreach (var write in g.Next.Values.Where(w => registerDomains[w.Target] == domain.Id && !domain.ReleaseRegisters.Contains(w.Target)))
                    if (RawResetOutsideEffective(g.Value(write), Reset(domain), domain.ResetRequestId))
                    { badResetDomains.Add(domain.Id); Located("UnsafeResetRelease", "Raw reset request bypasses the local effective release expression.", domain.ResetRequestId, write, domain.Id); }
            }
        }
        private bool RawResetOutsideEffective(int nodeId, int effectiveReset, string request)
        {
            g.Tick(); if (nodeId == effectiveReset) return false;
            var node = g[nodeId];
            if (node.Op == IrOp.Read && node.Target == request) return true;
            return node.Args.Any(a => RawResetOutsideEffective(a, effectiveReset, request));
        }

        private bool Roles(CdcReviewedPattern pattern, string[] keys, out Dictionary<string, string[]> roles)
        {
            roles = pattern.Roles.ToDictionary(p => p.Key, p => p.Value.ToArray(), StringComparer.Ordinal);
            return keys.Length == roles.Count && keys.All(roles.ContainsKey) && roles.Values.SelectMany(x => x).All(id => g.Storage.ContainsKey(id) && g.Canonical[id] == id) &&
                roles.Where(p => p.Key is not ("chain" or "slots" or "readToWrite" or "writeToRead")).All(p => p.Value.Length == 1);
        }
        private bool CheckLevel(CdcLevelPattern pattern)
        {
            if (!Roles(pattern, ["sourceValue", "chain", "value", "sourceRegistered", "destinationValue", "sourceReady", "destinationReady"], out var r)) return false;
            string S(string key) => r[key][0];
            var source = domains[pattern.SourceDomainId]; var destination = domains[pattern.DestinationDomainId]; var chain = r["chain"];
            bool ok = chain.Length is 2 or 3 && chain.Distinct(StringComparer.Ordinal).Count() == chain.Length && source.ResetRequestId == destination.ResetRequestId &&
                source.ReleaseRegisters.Count == chain.Length && destination.ReleaseRegisters.Count == chain.Length && !badResetDomains.Contains(source.Id) && !badResetDomains.Contains(destination.Id);
            ok &= Register(S("sourceValue"), source.Id, IrType.Logic) && Input(S("value"), source.Id, IrType.Logic) &&
                Equation(S("sourceValue"), g.Mux(Reset(source), g.Zero(IrType.Logic), g.Read(S("value"))));
            ok &= Equation(S("sourceRegistered"), g.Q(S("sourceValue")), false) && Equation(S("destinationValue"), g.Q(chain[^1]), false) &&
                Equation(S("sourceReady"), g.Unary(IrOp.Not, Reset(source)), false) && Equation(S("destinationReady"), g.Unary(IrOp.Not, Reset(destination)), false) &&
                new[] { "sourceRegistered", "destinationValue", "sourceReady", "destinationReady" }.All(k => Output(S(k)));
            ok &= CheckChain(pattern, S("sourceValue"), chain, source, destination, IrType.Logic);
            if (!ok) return false;
            foreach (string id in chain.Append(S("sourceValue"))) matchedRegisters.Add(id);
            foreach (string key in new[] { "sourceRegistered", "destinationValue", "sourceReady", "destinationReady" }) matchedDrives.Add(S(key));
            ApproveChain(pattern, "Level", S("sourceValue"), chain, source, destination);
            return true;
        }

        private bool CheckChain(CdcReviewedPattern pattern, string sourceId, string[] chain, CdcDomain source, CdcDomain destination, IrType type)
        {
            if (chain.Length is not (2 or 3)) return false;
            bool ok = Register(sourceId, source.Id, type);
            for (int index = 0; index < chain.Length; index++)
            {
                ok &= Register(chain[index], destination.Id, type) && Equation(chain[index], g.Mux(Reset(destination), g.Zero(type), g.Q(index == 0 ? sourceId : chain[index - 1])));
                if (index == chain.Length - 1) continue;
                if (!consumers.TryGetValue(chain[index], out var uses)) continue;
                foreach (string target in uses.Where(t => t != chain[index + 1]))
                {
                    ok = false;
                    var writer = g.Next.GetValueOrDefault(target) ?? g.Drives.GetValueOrDefault(target);
                    if (writer is not null) Located(index == 0 ? "FirstStageFanout" : "EarlySyncTap", "A nonfinal synchronizer stage feeds a consumer other than the next destination register.", chain[index], writer, destination.Id);
                    if (writer is not null && index == 0) Located("EarlySyncTap", "A consumer observes the first stage before the declared synchronizer chain completes.", chain[index], writer, destination.Id);
                }
            }
            return ok;
        }
        private void ApproveChain(CdcReviewedPattern pattern, string kind, string sourceId, string[] chain, CdcDomain source, CdcDomain destination)
        {
            // Realized domains can share one canonical root clock. Their graph
            // still matches the library, but the path is synchronous and must
            // receive neither a CDC fact nor a first-stage timing exception.
            if (source.ClockId == destination.ClockId) return;
            facts.Add(new CdcPatternFact(pattern.Id, kind, source.Id, destination.Id, sourceId, chain, g.Storage[sourceId].Type.Width, pattern.Rationale));
            if (!approved.TryAdd((sourceId, chain[0]), (kind == "Level" ? "ApprovedLevelFirstStage" : "ApprovedGrayFirstStage", pattern)))
                throw new ArgumentException("Reviewed bindings overlap an already bound crossing.");
        }

        private bool CheckFifo(CdcFifoPattern pattern)
        {
            if (!Roles(pattern, ["writeBinary", "readBinary", "writeGray", "readGray", "fullState", "emptyState", "writeAck", "readAck", "readWord", "slots", "readToWrite", "writeToRead", "writeEnable", "readEnable", "writeData", "writeReady", "readReady", "full", "empty", "writeAccepted", "readAccepted", "readData"], out var r)) return false;
            bool admittedWidth = large ? pattern.Width is >= 1 and <= 4096 : pattern.Width is 5 or 8;
            if (pattern.Depth is not (4 or 8) || !admittedWidth || pattern.Stages is not (2 or 3)) return false;
            string S(string key) => r[key][0];
            var writeDomain = domains[pattern.SourceDomainId]; var readDomain = domains[pattern.DestinationDomainId];
            var pointerType = new IrType(pattern.Depth == 4 ? 3 : 4); var wordType = new IrType(pattern.Width);
            var slots = r["slots"]; var readToWrite = r["readToWrite"]; var writeToRead = r["writeToRead"];
            if (slots.Length != pattern.Depth || readToWrite.Length != pattern.Stages || writeToRead.Length != pattern.Stages) return false;
            var registerRoles = new[] { "writeBinary", "readBinary", "writeGray", "readGray", "fullState", "emptyState", "writeAck", "readAck", "readWord", "slots", "readToWrite", "writeToRead" }.SelectMany(k => r[k]).ToArray();
            bool ok = registerRoles.Distinct(StringComparer.Ordinal).Count() == registerRoles.Length && writeDomain.ResetRequestId == readDomain.ResetRequestId &&
                writeDomain.ReleaseRegisters.Count == pattern.Stages && readDomain.ReleaseRegisters.Count == pattern.Stages && !badResetDomains.Contains(writeDomain.Id) && !badResetDomains.Contains(readDomain.Id);
            foreach (string key in new[] { "writeBinary", "writeGray" }) ok &= Register(S(key), writeDomain.Id, pointerType);
            foreach (string key in new[] { "readBinary", "readGray" }) ok &= Register(S(key), readDomain.Id, pointerType);
            foreach (string key in new[] { "fullState", "writeAck" }) ok &= Register(S(key), writeDomain.Id, IrType.Logic);
            foreach (string key in new[] { "emptyState", "readAck" }) ok &= Register(S(key), readDomain.Id, IrType.Logic);
            ok &= Register(S("readWord"), readDomain.Id, wordType) && slots.All(id => Register(id, writeDomain.Id, wordType));
            ok &= Input(S("writeEnable"), writeDomain.Id, IrType.Logic) && Input(S("readEnable"), readDomain.Id, IrType.Logic) && Input(S("writeData"), writeDomain.Id, wordType);
            int wreset = Reset(writeDomain), rreset = Reset(readDomain);
            int wready = g.Binary(IrOp.And, g.Unary(IrOp.Not, wreset), g.Unary(IrOp.Not, g.Q(S("fullState"))));
            int rready = g.Binary(IrOp.And, g.Unary(IrOp.Not, rreset), g.Unary(IrOp.Not, g.Q(S("emptyState"))));
            ok &= Equation(S("writeReady"), wready, false) && Equation(S("readReady"), rready, false);
            int waccepted = g.Binary(IrOp.And, g.Read(S("writeEnable")), wready), raccepted = g.Binary(IrOp.And, g.Read(S("readEnable")), rready);
            int Increment(string id, int accepted) => g.Mux(accepted, g.Binary(IrOp.Add, g.Q(id), g.Literal(pointerType, 1)), g.Q(id));
            int wbinary = Increment(S("writeBinary"), waccepted), rbinary = Increment(S("readBinary"), raccepted);
            int Gray(int binary) => g.Binary(IrOp.Xor, binary, g.Make(IrOp.LogicalShiftRight, pointerType, [binary, g.Literal(new IrType(32), 1)]));
            int wgray = Gray(wbinary), rgray = Gray(rbinary);
            ok &= Equation(S("writeBinary"), g.Mux(wreset, g.Zero(pointerType), wbinary)) && Equation(S("readBinary"), g.Mux(rreset, g.Zero(pointerType), rbinary));
            ok &= Equation(S("writeGray"), g.Mux(wreset, g.Zero(pointerType), wgray)) && Equation(S("readGray"), g.Mux(rreset, g.Zero(pointerType), rgray));
            int full = g.Binary(IrOp.Equal, wgray, g.Binary(IrOp.Xor, g.Q(readToWrite[^1]), g.Literal(pointerType, (ulong)(pattern.Depth | pattern.Depth / 2))));
            int empty = g.Binary(IrOp.Equal, rgray, g.Q(writeToRead[^1]));
            ok &= Equation(S("fullState"), g.Mux(wreset, g.Zero(IrType.Logic), full)) && Equation(S("emptyState"), g.Mux(rreset, g.Literal(IrType.Logic, 1), empty));
            ok &= Equation(S("writeAck"), g.Mux(wreset, g.Zero(IrType.Logic), waccepted)) && Equation(S("readAck"), g.Mux(rreset, g.Zero(IrType.Logic), raccepted));
            ok &= CheckChain(pattern, S("readGray"), readToWrite, readDomain, writeDomain, pointerType);
            ok &= CheckChain(pattern, S("writeGray"), writeToRead, writeDomain, readDomain, pointerType);
            int waddress = g.Binary(IrOp.And, g.Q(S("writeBinary")), g.Literal(pointerType, (ulong)pattern.Depth - 1));
            int raddress = g.Binary(IrOp.And, g.Q(S("readBinary")), g.Literal(pointerType, (ulong)pattern.Depth - 1));
            int word = g.Zero(wordType);
            for (int index = 0; index < slots.Length; index++)
            {
                int wat = g.Binary(IrOp.Equal, waddress, g.Literal(pointerType, (ulong)index));
                ok &= Equation(slots[index], g.Mux(g.Binary(IrOp.And, waccepted, wat), g.Read(S("writeData")), g.Q(slots[index])));
                word = g.Mux(g.Binary(IrOp.Equal, raddress, g.Literal(pointerType, (ulong)index)), g.Q(slots[index]), word);
            }
            ok &= Equation(S("readWord"), g.Mux(raccepted, word, g.Q(S("readWord"))));
            foreach (var pair in new[] { ("full", "fullState"), ("empty", "emptyState"), ("writeAccepted", "writeAck"), ("readAccepted", "readAck"), ("readData", "readWord") })
                ok &= Output(S(pair.Item1)) && Equation(S(pair.Item1), g.Q(S(pair.Item2)), false);
            ok &= Output(S("writeReady")) && Output(S("readReady"));
            if (!ok) return false;
            foreach (string id in registerRoles) matchedRegisters.Add(id);
            foreach (string key in new[] { "writeReady", "readReady", "full", "empty", "writeAccepted", "readAccepted", "readData" }) matchedDrives.Add(S(key));
            ApproveChain(pattern, "Gray", S("readGray"), readToWrite, readDomain, writeDomain);
            ApproveChain(pattern, "Gray", S("writeGray"), writeToRead, writeDomain, readDomain);
            foreach (string slot in slots)
                if (!approved.TryAdd((slot, S("readWord")), ("ApprovedFifoPayload", pattern))) throw new ArgumentException("Reviewed FIFO payload bindings overlap.");
            return true;
        }

        private void InventoryCrossings()
        {
            foreach (var target in g.Next.Values.OrderBy(w => w.Target, StringComparer.Ordinal))
            {
                string targetDomain = registerDomains[target.Target];
                foreach (string source in g.Leaves(target.Value).OrderBy(id => id, StringComparer.Ordinal))
                {
                    if (specialInputs.Contains(source)) continue;
                    string? sourceDomain = registerDomains.GetValueOrDefault(source) ?? inputDomains.GetValueOrDefault(source);
                    if (sourceDomain is null)
                    {
                        Located("UnregisteredSource", "The input has no explicit source-domain assumption and cannot establish a registered crossing origin.", source, target, disposition: "Unsupported"); continue;
                    }
                    if (domains[sourceDomain].ClockId == domains[targetDomain].ClockId) continue;
                    string classification = g.Storage[source].Type.Width == 1 ? "RawSingleBitCrossing" : "RawMultiBitCrossing";
                    string? patternId = null, rationale = null;
                    if (approved.TryGetValue((source, target.Target), out var approval)) { classification = approval.Classification; patternId = approval.Pattern.Id; rationale = approval.Pattern.Rationale; }
                    else Located(g.Storage[source].Kind == IrStorageKind.Register ? classification : "UnregisteredSource", "A directional crossing is outside every complete reviewed synchronizer/protocol graph.", source, target, sourceDomain);
                    crossings.Add(new CdcCrossing(source, target.Target, sourceDomain, targetDomain, g.Storage[source].Source, target.Statement.Source, target.Process.Id, target.Statement.Id, classification, patternId, rationale));
                }
            }
        }

        private void CheckReconvergence()
        {
            // Discover actual one-bit chains independently of reviewed bindings.
            // A merge of parallel independently sampled copies remains suspect
            // even when each individual first-stage shape looks conventional.
            var origins = new Dictionary<string, (string Source, string Destination)>(StringComparer.Ordinal);
            foreach (var write in g.Next.Values)
            {
                if (g.Storage[write.Target].Type.Width != 1) continue;
                string destination = registerDomains[write.Target]; string current = write.Target;
                var seen = new HashSet<string>(StringComparer.Ordinal); int count = 0;
                while (g.Next.TryGetValue(current, out var stage) && seen.Add(current) && count < 4)
                {
                    var node = g[g.Value(stage)];
                    if (node.Op != IrOp.Mux || node.Args.Length != 3 || node.Args[0] != Reset(domains[destination]) || node.Args[1] != g.Zero(IrType.Logic)) break;
                    var incoming = g[node.Args[2]]; if (incoming.Op != IrOp.Q || incoming.Target is null) break;
                    count++;
                    if (registerDomains.TryGetValue(incoming.Target, out var sourceDomain) && domains[sourceDomain].ClockId != domains[destination].ClockId)
                    { if (count is 2 or 3) origins[write.Target] = (incoming.Target, destination); break; }
                    if (registerDomains.GetValueOrDefault(incoming.Target) != destination) break;
                    current = incoming.Target;
                }
            }
            foreach (var write in g.Next.Values.Concat(g.Drives.Values))
            {
                var merges = g.Leaves(write.Value).Where(origins.ContainsKey).GroupBy(id => origins[id]).Where(group => group.Count() >= 2);
                foreach (var merge in merges)
                    Located("SuspectReconvergence", "A consumer recombines independently sampled destination chains of the same remote source.", merge.Key.Source, write, registerDomains[merge.Key.Source]);
            }
        }
    }
}
