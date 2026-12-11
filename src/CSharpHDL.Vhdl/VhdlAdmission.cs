using System.Diagnostics;
using System.Text;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Protocol;

namespace CSharpHDL.Vhdl;

/// <summary>Pure native IR verification and a VHDL-specific typed layout. No source activation or I/O.</summary>
public sealed partial class VhdlAdmission : IVhdlModelAdmission
{
    public VerifiedVhdlModel Admit(HardwareModel model, IReadOnlyDictionary<string, IrSourceFile> currentSources, VhdlDocument request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model); ArgumentNullException.ThrowIfNull(currentSources); ArgumentNullException.ThrowIfNull(request);
        if (request.Schema != "chdl.vhdl.request.v1") throw new VhdlContractException("RequestSchema", "Closed VHDL request required.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(request.Data.GetProperty("configuration").GetProperty("limits").GetProperty("maxLoweringMilliseconds").GetInt32());
        var job = new Job(model, currentSources, request, deadline.Token, cancellationToken);
        try { return job.Build(); }
        catch (OperationCanceledException) { throw job.Stopped(); }
        catch (ProtocolContractException e) when (e.Code == "PayloadLimit") { throw job.Failure("PlanEncodingBudget", "Complete plan exceeds its encoding budget.", VhdlStatus.ResourceLimit); }
    }

    /// <summary>Explicit additive admission of the complete M15 native and export tuple.</summary>
    public VerifiedVhdlModel AdmitM15(HardwareModel model, IReadOnlyDictionary<string, IrSourceFile> currentSources, VhdlDocument request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model); ArgumentNullException.ThrowIfNull(currentSources); ArgumentNullException.ThrowIfNull(request);
        if (request.Schema != "chdl.vhdl.request.v2") throw new VhdlContractException("RequestSchema", "An explicit closed M15 VHDL request is required.");
        if (!IrProfile.IsM15(model.Profile)) throw new VhdlContractException("NativeProfile", "The exact M15 native tuple is required.", VhdlStatus.UnsupportedModel);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(request.Data.GetProperty("configuration").GetProperty("limits").GetProperty("maxLoweringMilliseconds").GetInt32());
        var job = new Job(model, currentSources, request, deadline.Token, cancellationToken, true);
        try { return job.Build(); }
        catch (OperationCanceledException) { throw job.Stopped(); }
        catch (ProtocolContractException e) when (e.Code == "PayloadLimit") { throw job.Failure("PlanEncodingBudget", "Complete M15 plan exceeds its encoding budget.", VhdlStatus.ResourceLimit); }
    }

    public VerifiedVhdlModel AdmitM16(HardwareModel model, IReadOnlyDictionary<string, IrSourceFile> currentSources, VhdlDocument request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model); ArgumentNullException.ThrowIfNull(currentSources); ArgumentNullException.ThrowIfNull(request);
        if (request.Schema != "chdl.vhdl.request.v3") throw new VhdlContractException("RequestSchema", "An explicit closed M16 VHDL request is required.");
        if (!IrProfile.IsM16(model.Profile)) throw new VhdlContractException("NativeProfile", "The exact M16 native tuple is required.", VhdlStatus.UnsupportedModel);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(request.Data.GetProperty("configuration").GetProperty("limits").GetProperty("maxLoweringMilliseconds").GetInt32());
        var job = new Job(model, currentSources, request, deadline.Token, cancellationToken, m16: true);
        try { return job.Build(); }
        catch (OperationCanceledException) { throw job.Stopped(); }
        catch (ProtocolContractException e) when (e.Code == "PayloadLimit") { throw job.Failure("PlanEncodingBudget", "Complete M16 plan exceeds its encoding budget.", VhdlStatus.ResourceLimit); }
    }

    public VerifiedVhdlModel AdmitM17(HardwareModel model, IReadOnlyDictionary<string, IrSourceFile> currentSources, VhdlDocument request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model); ArgumentNullException.ThrowIfNull(currentSources); ArgumentNullException.ThrowIfNull(request);
        if (!VhdlNativeWire.IsRequest(request.Schema)) throw new VhdlContractException("RequestSchema", "An explicit closed M17 VHDL request is required.");
        if (!IrProfile.IsM17(model.Profile)) throw new VhdlContractException("NativeProfile", "The exact M17 native tuple is required.", VhdlStatus.UnsupportedModel);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        int milliseconds = request.Data.GetProperty("configuration").GetProperty("limits").GetProperty("maxLoweringMilliseconds").GetInt32();
        if (milliseconds > 0) deadline.CancelAfter(milliseconds);
        var job = new Job(model, currentSources, request, deadline.Token, cancellationToken, m17: true);
        try { return job.Build(); }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested) { throw job.Stopped(); }
        catch (VhdlContractException e) when (e.Status == VhdlStatus.Canceled && deadline.IsCancellationRequested) { throw job.Stopped(); }
        catch (ProtocolContractException e) when (e.Code == "PayloadLimit") { throw job.Failure("PlanEncodingBudget", "Complete M17 plan exceeds its encoding budget.", VhdlStatus.ResourceLimit); }
    }

    public VerifiedVhdlModel AdmitAsyncRegisterReset(HardwareModel model, IReadOnlyDictionary<string, IrSourceFile> currentSources,
        VhdlDocument request, CancellationToken cancellationToken = default)
        => AdmitSpecialized(model, currentSources, request, false, cancellationToken);

    public VerifiedVhdlModel AdmitFixedPoint(HardwareModel model, IReadOnlyDictionary<string, IrSourceFile> currentSources,
        VhdlDocument request, CancellationToken cancellationToken = default)
        => AdmitSpecialized(model, currentSources, request, true, cancellationToken);

    private VerifiedVhdlModel AdmitSpecialized(HardwareModel model, IReadOnlyDictionary<string, IrSourceFile> currentSources,
        VhdlDocument request, bool fixedPoint, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(model); ArgumentNullException.ThrowIfNull(currentSources); ArgumentNullException.ThrowIfNull(request);
        if (request.Schema != VhdlWire.SpecializedSchema("request", fixedPoint))
            throw new VhdlContractException("RequestSchema", "An explicit request for the selected export profile is required.");
        if (fixedPoint ? !IrProfile.IsFixedPoint(model.Profile) : !IrProfile.IsAsyncRegisterReset(model.Profile))
            throw new VhdlContractException("NativeProfile", "The exact selected native profile is required.", VhdlStatus.UnsupportedModel);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(request.Data.GetProperty("configuration").GetProperty("limits").GetProperty("maxLoweringMilliseconds").GetInt32());
        var job = new Job(model, currentSources, request, deadline.Token, cancellationToken, asyncReset: !fixedPoint, fixedPoint: fixedPoint);
        try { return job.Build(); }
        catch (OperationCanceledException) { throw job.Stopped(); }
        catch (ProtocolContractException e) when (e.Code == "PayloadLimit") { throw job.Failure("PlanEncodingBudget", "Complete asynchronous export plan exceeds its encoding budget.", VhdlStatus.ResourceLimit); }
    }

    /// <summary>Explicit M30 scalar projection; legacy profile admission remains unchanged.</summary>
    public VerifiedVhdlModel AdmitM30(HardwareModel model, IReadOnlyDictionary<string, IrSourceFile> currentSources, VhdlDocument request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model); ArgumentNullException.ThrowIfNull(currentSources); ArgumentNullException.ThrowIfNull(request);
        VhdlClockedWire.ValidateRequest(request);
        if (!IrProfile.IsM30(model.Profile) || model.ClockMetadata is null || model.MemoryMetadata is not null || model.RegisterMetadata is not null)
            throw new VhdlContractException("NativeProfile", "The exact verified scalar M30 domain profile is required.", VhdlStatus.UnsupportedModel);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(request.Data.GetProperty("configuration").GetProperty("limits").GetProperty("maxLoweringMilliseconds").GetInt32());
        var job = new Job(model, currentSources, request, deadline.Token, cancellationToken, m30: true);
        try { return job.Build(); }
        catch (OperationCanceledException) { throw job.Stopped(); }
        catch (ProtocolContractException e) when (e.Code == "PayloadLimit") { throw job.Failure("PlanEncodingBudget", "Complete M30 plan exceeds its encoding budget.", VhdlStatus.ResourceLimit); }
    }

    private sealed class Job(HardwareModel model, IReadOnlyDictionary<string, IrSourceFile> current, VhdlDocument request, CancellationToken token, CancellationToken userToken, bool m15 = false, bool m16 = false, bool m17 = false, bool m30 = false, bool asyncReset = false, bool fixedPoint = false)
    {
        private readonly bool memoryMode = m16 || m17;
        private readonly bool extended = m15 || m16 || m17 || m30;
        private readonly Stopwatch timer = Stopwatch.StartNew();
        private readonly JsonElement limits = request.Data.GetProperty("configuration").GetProperty("limits");
        private readonly List<IrElement> elements = [];
        private readonly Dictionary<string, string> canonical = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<string>> graph = new(StringComparer.Ordinal);
        private Dictionary<string, IrExpression> expressions = new(StringComparer.Ordinal);
        private long work, estimated;
        private IrElement? at;
        private int Cap(string key) => limits.GetProperty(key).GetInt32();
        internal VhdlAdmissionException Failure(string code, string message, VhdlStatus status = VhdlStatus.UnsupportedModel, IrElement? origin = null)
        {
            var e = origin ?? at ?? model.Instances.OrderBy(i => i.Id, StringComparer.Ordinal).FirstOrDefault(i => i.Instance == model.Root);
            return new(code, message, status, e?.Id, e?.Instance, e?.Source);
        }
        internal VhdlAdmissionException Stopped()
            {
                if (!m17) return Failure(userToken.IsCancellationRequested ? "Canceled" : "PlanningDeadline", "VHDL admission canceled or exceeded its deadline.", userToken.IsCancellationRequested ? VhdlStatus.Canceled : VhdlStatus.ResourceLimit);
                string module = model.Metadata.Configuration.RootMetadataName;
                if (userToken.IsCancellationRequested)
                    return Failure("Canceled", $"VHDL admission for {module} was canceled by the caller after {timer.ElapsedMilliseconds} ms.", VhdlStatus.Canceled);
                return Failure("PlanningDeadline", $"VHDL admission for {module} exceeded its explicit limit of {Cap("maxLoweringMilliseconds")} ms after {timer.ElapsedMilliseconds} ms.", VhdlStatus.ResourceLimit);
            }
        private void Charge(long amount = 1)
        {
            if (token.IsCancellationRequested) throw Stopped();
            int maximum = Cap("maxLoweringWork");
            if (!m17 && (amount < 0 || amount > maximum - work || timer.ElapsedMilliseconds > Cap("maxLoweringMilliseconds")))
                throw Failure("PlanningBudget", "Complete native planning exceeds its finite work/time cap.", VhdlStatus.ResourceLimit);
                if (amount < 0 || amount > maximum - work)
                    throw Failure("PlanningBudget", $"VHDL admission for {model.Metadata.Configuration.RootMetadataName} exceeded its work limit of {maximum} units (used {work}, requested {amount}, elapsed {timer.ElapsedMilliseconds} ms).", VhdlStatus.ResourceLimit);
                int milliseconds = Cap("maxLoweringMilliseconds");
                if (milliseconds > 0 && timer.ElapsedMilliseconds > milliseconds)
                    throw Stopped();
            work += amount;
        }
        private void Text(string? value, int maximum)
        {
            if (value is null || value.Length > maximum) throw Failure("MetadataBudget", "Native metadata exceeds its finite text cap.", VhdlStatus.ResourceLimit);
            Charge(value.Length + 1);
            try { _ = new UTF8Encoding(false, true).GetByteCount(value); }
            catch (EncoderFallbackException) { throw Failure("MetadataEncoding", "Native metadata has invalid Unicode.", VhdlStatus.RejectedModel); }
        }
        private void Node(IrElement e)
        {
            at = e; Charge();
            if (elements.Count >= Cap("maxModelElements")) throw Failure("ModelElements", "Complete element inventory exceeds its cap.", VhdlStatus.ResourceLimit);
            Text(e.Id, 64); Text(e.Instance, 512); Text(e.Key, 4096);
            if (e.Source is { } s) { Text(s.Path, 512); Text(s.Hash, 64); Text(s.Declaration ?? "", 4096); }
            elements.Add(e);
        }
        private void Type(IrType type)
        {
            Charge();
            if (type.Width > Cap("maxWidth")) throw Failure("WidthBudget", "Exact native width exceeds the selected VHDL cap.", VhdlStatus.ResourceLimit);
        }
        private IEnumerable<IrStatement> Statements(IEnumerable<IrStatement> body, int depth = 0)
        {
            if (depth > Cap("maxExpressionDepth")) throw Failure("StatementDepth", "Native statement nesting exceeds its cap.", VhdlStatus.ResourceLimit);
            foreach (var s in body)
            {
                Charge(); yield return s;
                foreach (var child in Statements(s.WhenTrue, depth + 1)) yield return child;
                foreach (var child in Statements(s.WhenFalse, depth + 1)) yield return child;
            }
        }
        private int SourceCountLimit => m17 ? Math.Min(NativeLimits.MaximumSourceFiles, model.RegisterMetadata?.Limits.MaxSourceFiles ?? NativeLimits.MaximumSourceFiles) : 64;
        private int SourceFileLimit => m17 ? Math.Min(NativeLimits.MaximumSourceFileBytes, model.RegisterMetadata?.Limits.MaxSourceFileBytes ?? NativeLimits.MaximumSourceFileBytes) : 1048576;
        private IEnumerable<KeyValuePair<string, IrSourceFile>> CurrentEntries()
        {
            if (!extended) return current.OrderBy(p => p.Key, StringComparer.Ordinal);
            var entries = new List<KeyValuePair<string, IrSourceFile>>();
            foreach (var pair in current)
            {
                Charge();
                if (entries.Count >= SourceCountLimit) throw Failure("SourceBudget", "Actual current-source enumeration exceeds its finite cap.", VhdlStatus.ResourceLimit);
                entries.Add(pair);
            }
            return entries.OrderBy(p => p.Key, StringComparer.Ordinal);
        }
        internal VerifiedVhdlModel Build()
        {
            Charge(0);
            if (request.Data.GetProperty("parameters").EnumerateObject().Any()) throw Failure("StaticSpecialization", "Use actual compiled width specializations; runtime parameter elaboration is outside this profile.");
            if (fixedPoint ? !IrProfile.IsFixedPoint(model.Profile) : asyncReset ? !IrProfile.IsAsyncRegisterReset(model.Profile) : m30 ? !IrProfile.IsM30(model.Profile) : m17 ? !IrProfile.IsM17(model.Profile) : memoryMode ? !IrProfile.IsM16(model.Profile) : extended ? !IrProfile.IsM15(model.Profile) : model.Profile.Schema != 1 || model.Profile.Id != "m02-v1" || model.Profile.Semantics != "m01-v1" || model.Profile.ContractHash != IrProfile.ContractDigest || model.Profile.NativeRules != IrProfile.NativeContract)
                throw Failure("NativeProfile", "Exact accepted native profile required.");
            if (model.Instances.Count > Cap("maxInstances") || model.Storage.Count > Cap("maxStorage") || model.Processes.Count > Cap("maxProcesses") || model.Sources.Count > SourceCountLimit || current.Count > SourceCountLimit)
                throw Failure("ModelBudget", "Complete model/source count exceeds its cap.", VhdlStatus.ResourceLimit);
            foreach (var s in model.Sources) { Text(s.Path, 512); Text(s.Hash, 64); if (s.Utf16Length > SourceFileLimit) throw Failure("SourceBudget", "Native source text exceeds its cap.", VhdlStatus.ResourceLimit); }
            foreach (var i in model.Instances.OrderBy(i => i.Id, StringComparer.Ordinal)) { Node(i); if (i.Instance.Split('/').Length > Cap("maxInstanceDepth")) throw Failure("InstanceDepth", "Native hierarchy exceeds its cap.", VhdlStatus.ResourceLimit); }
            foreach (var s in model.Storage.OrderBy(s => s.Id, StringComparer.Ordinal)) { Node(s); Type(s.Type); if (s.Initial is not null) Text(s.Initial, Cap("maxWidth")); }
            foreach (var e in model.Expressions.OrderBy(e => e.Id, StringComparer.Ordinal)) { Node(e); Type(e.Type); Charge(e.Arguments.Count); if (e.Bits is not null) Text(e.Bits, Cap("maxWidth")); }
            foreach (var p in model.Processes.OrderBy(p => p.Id, StringComparer.Ordinal))
            { Node(p); foreach (var l in p.Locals) { Node(l); Type(l.Type); } foreach (var s in Statements(p.Body)) Node(s); }
            foreach (var c in model.Connections.OrderBy(c => c.Id, StringComparer.Ordinal)) Node(c);
            if (memoryMode && model.MemoryMetadata is { } memoryRows) foreach (var row in memoryRows.Elements) Node(row);
            if (m17 && model.RegisterMetadata is { } registerRows) foreach (var row in registerRows.Elements) Node(row);
            var catalog = new Dictionary<string, IrSourceFile>(StringComparer.Ordinal);
            long sourceLength = 0;
            foreach (var pair in CurrentEntries())
            {
                Text(pair.Key, 512); Charge();
                if (pair.Value is null || pair.Key != pair.Value.Path || !catalog.TryAdd(pair.Key, pair.Value)) throw Failure("CurrentSource", "Invalid current-source catalog.", VhdlStatus.RejectedModel);
                sourceLength += pair.Value.Utf16Length;
                if (sourceLength > (m17 ? Math.Min(NativeLimits.MaximumSourceCatalogCharacters, model.RegisterMetadata?.Limits.MaxSourceCatalogCharacters ?? NativeLimits.MaximumSourceCatalogCharacters) : 1048576)) throw Failure("SourceBudget", "Current-source text exceeds its total cap.", VhdlStatus.ResourceLimit);
            }
            var findings = IrVerifier.Verify(model, catalog, token, new IrVerificationLimits(Cap("maxWidth"), Cap("maxModelElements"), Cap("maxExpressionDepth")));
            if (findings.Count != 0)
            {
                var f = findings.OrderBy(f => f.Element, StringComparer.Ordinal).ThenBy(f => f.Code, StringComparer.Ordinal).First();
                bool stale = f.Code.Contains("Stale", StringComparison.Ordinal) || f.Code.Contains("Current", StringComparison.Ordinal);
                var status = f.Code == "ResourceLimit" ? VhdlStatus.ResourceLimit : stale ? VhdlStatus.StaleSource : VhdlStatus.RejectedModel;
                string code = "NativeIR." + f.Code;
                string detail = f.FormatDiagnostic(code, status.ToString());
                var element = elements.FirstOrDefault(e => e.Id == f.Element);
                if (extended && f.Source is not null && element is null)
                    throw new VhdlAdmissionException(code, "Native verification rejected the complete M15 model. " + detail,
                        status, f.Element, model.Root, f.Source);
                throw Failure(code, "Accepted native verifier rejected the complete model. " + detail, status, element);
            }
            at = model.Instances.Single(i => i.Instance == model.Root);
            if (extended)
            {
                long registerItems = m17 ? model.RegisterMetadata.ItemCount - model.RegisterMetadata.RowCount : 0;
                long memoryItems = memoryMode && model.MemoryMetadata is { } memory ? memory.ItemCount - memory.RowCount : 0;
                if (model.Metadata!.ItemCount + memoryItems + registerItems + elements.Count + model.Sources.Count > Cap("maxModelElements"))
                    throw Failure("ModelElements", "Complete native elements and M15 catalogs exceed the selected backend cap.", VhdlStatus.ResourceLimit);
                Charge(model.Metadata.WorkCount + model.Metadata.ItemCount);
                if (memoryMode) { Charge(model.MemoryMetadata.WorkCount + model.MemoryMetadata.ItemCount); Charge(VhdlMemory.Work(model)); }
                if (m17) { Charge(model.RegisterMetadata.WorkCount + model.RegisterMetadata.ItemCount); Charge(VhdlNativeRegisters.Work(model)); }
            }
            foreach (var e in model.Expressions.OrderBy(e => e.Id, StringComparer.Ordinal))
                if (!(extended || fixedPoint ? model.Profile.Operations : VhdlWire.ProfileOperations).Contains(e.Op.ToString(), StringComparer.Ordinal)) throw Failure("UnsupportedOperation", "Native operation is outside the selected closed VHDL profile.", origin: e);
            long chars = elements.Sum(e => (long)e.Key.Length + e.Id.Length + e.Instance.Length + e.Source.Path.Length + e.Source.Hash.Length + (e.Source.Declaration?.Length ?? 0));
            long canonicalEstimate = chars * 6 + elements.Count * 1024L + model.Expressions.Sum(e => (long)(e.Bits?.Length ?? 0));
            if (extended) canonicalEstimate += model.Metadata!.WorkCount * 6 + model.Metadata.ItemCount * 1024L;
            if (memoryMode) canonicalEstimate += model.MemoryMetadata.WorkCount * 6 + model.MemoryMetadata.ItemCount * 128L;
            if (m17) canonicalEstimate += model.RegisterMetadata.WorkCount * 6 + model.RegisterMetadata.ItemCount * 128L;
            if (request.Schema != VhdlNativeWire.LargeRequestSchema && !(m17 && model.RegisterMetadata?.Limits.MaxBanks > 4) && canonicalEstimate > (m17 ? 67108864 : 16777216)) throw Failure("CanonicalBudget", "Conservative native codec allocation exceeds its cap.", VhdlStatus.ResourceLimit);
            string encoded = CanonicalIr.Serialize(model, token);
            if (Encoding.UTF8.GetByteCount(encoded) > Cap("maxModelBytes")) throw Failure("CanonicalBudget", "Actual canonical model exceeds its byte cap.", VhdlStatus.ResourceLimit);
            var expected = request.Data.GetProperty("model");
            var sources = CanonicalJson.Parse(JsonSerializer.Serialize(model.Sources.OrderBy(s => s.Path, StringComparer.Ordinal).Select(s => new { path = s.Path, hash = s.Hash, utf16Length = s.Utf16Length })));
            if (expected.GetProperty("modelId").GetString() != model.Id || expected.GetProperty("contentHash").GetString() != IrIdentity.Hash(encoded) || expected.GetProperty("sourceCatalogHash").GetString() != CanonicalJson.Hash(sources))
                throw Failure("ModelIdentity", "Actual verified model/catalog differs from the fixed request.", VhdlStatus.ForeignContext);
            if (extended && CanonicalJson.Canonical(expected) != CanonicalJson.Canonical(m30 ? VhdlClockedWire.ModelIdentity(model, token) : m17 ? VhdlNativeWire.ModelIdentity(model, token, request.Schema == VhdlNativeWire.LargeRequestSchema) : memoryMode ? VhdlMemoryWire.ModelIdentity(model, token) : VhdlStructuredWire.ModelIdentity(model, token)))
                throw Failure("ModelIdentity", "The actual complete native tuple, configuration and catalog identities differ from the request.", VhdlStatus.ForeignContext);
            expressions = model.Expressions.ToDictionary(e => e.Id, StringComparer.Ordinal);
            if (extended) foreach (var expression in model.Expressions)
            {
                at = expression;
                if (VhdlStructuredOperations.IntermediateWidth(expression, expressions) > Cap("maxWidth"))
                    throw Failure("IntermediateWidth", "The full M15 intermediate exceeds the backend width cap even for a narrow result.", VhdlStatus.ResourceLimit);
                Charge(VhdlStructuredOperations.Work(expression, expressions));
            }
            if (fixedPoint) foreach (var expression in model.Expressions.Where(e => e.FixedPoint is not null))
            {
                at = expression;
                int raw = expression.FixedPoint!.IntermediateWidth(expression.Op, expressions[expression.Arguments[0]].Type.Width);
                int required = Math.Max(raw + 1, expression.Type.Width + 1);
                if (required > Cap("maxWidth"))
                    throw Failure("IntermediateWidth", "Fixed-point intermediate including its sign guard exceeds the selected width cap.", VhdlStatus.ResourceLimit);
                Charge(expression.Op == IrOp.FixedMultiply ? (long)required * required : required);
            }
            var storage = model.Storage.ToDictionary(s => s.Id, StringComparer.Ordinal);
            var incoming = model.Connections.ToDictionary(c => c.To, c => c.From, StringComparer.Ordinal);
            foreach (var s in model.Storage.OrderBy(s => s.Id, StringComparer.Ordinal))
            {
                at = s; var path = new List<string>(); var seen = new HashSet<string>(StringComparer.Ordinal); string cursor = s.Id;
                while (!canonical.ContainsKey(cursor))
                { Charge(); if (!seen.Add(cursor)) throw Failure("AliasCycle", "Native canonical alias cycle."); path.Add(cursor); if (!incoming.TryGetValue(cursor, out var from)) break; cursor = from; }
                string root = canonical.GetValueOrDefault(cursor) ?? cursor;
                foreach (string id in path) canonical[id] = root;
            }
            var owners = new Dictionary<string, IrProcess>(StringComparer.Ordinal);
            foreach (var p in model.Processes.OrderBy(p => p.Id, StringComparer.Ordinal))
                foreach (var s in Statements(p.Body).Where(s => s.Kind is IrStatementKind.Drive or IrStatementKind.Next))
                { at = s; string cell = canonical[s.Target!]; if (owners.TryGetValue(cell, out var old) && old.Id != p.Id) throw Failure("CanonicalWriterConflict", "Aliased storage has more than one process owner."); owners[cell] = p; }
            var clocks = model.Processes.Where(p => p.Kind == IrProcessKind.Clocked).Select(p => canonical[p.Clock!])
                .Concat(memoryMode ? model.MemoryMetadata.ReadPorts.Select(r => canonical[r.ClockId]) : Array.Empty<string>()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            if (clocks.Length > (m30 || asyncReset ? 2 : 1) || m30 && clocks.Length == 0) throw Failure("ClockDomain", "Clock aliases exceed the exact selected native root profile.");
            if (m30) VhdlClockedWire.VerifyClockRoots(model, clocks, canonical);
            string? clock = clocks.Length == 1 ? clocks[0] : null;
            foreach (var p in model.Processes.OrderBy(p => p.Id, StringComparer.Ordinal))
            {
                at = p;
                var clockRead = expressions.Values.Where(e => e.Process == p.Id && e.Op is IrOp.Read or IrOp.Q).OrderBy(e => e.Id, StringComparer.Ordinal).FirstOrDefault(e => m30 ? clocks.Contains(canonical[e.Target!], StringComparer.Ordinal) : canonical[e.Target!] == clock);
                if (p.Kind == IrProcessKind.Combinational && clockRead is not null) throw Failure("ClockCombinationalDependency", "The qualified observation environment excludes combinational root-clock reads.", VhdlStatus.UnsupportedComparison, clockRead);
                if (m30 && p.Kind == IrProcessKind.Clocked)
                {
                    var crossClockRead = model.Expressions.FirstOrDefault(e => e.Process == p.Id && e.Op is IrOp.Read or IrOp.Q && clocks.Contains(canonical[e.Target!], StringComparer.Ordinal) && canonical[e.Target!] != canonical[p.Clock!]);
                    if (crossClockRead is not null) throw Failure("ClockAsCrossDomainData", "The selected M30 HDL projection excludes another root clock used as data.", VhdlStatus.UnsupportedComparison, crossClockRead);
                }
                var state = new Flow(); Analyze(p.Body, state, []);
                if (p.Kind == IrProcessKind.Combinational) foreach (var proposal in state.Writes) graph.Add(proposal.Key, proposal.Value);
            }
            if (storage.Count == 0) throw Failure("NoObservableStorage", "The fixed comparison goal cannot be empty.", VhdlStatus.UnsupportedComparison);
            var order = Order(storage);
            var symbols = elements.OrderBy(e => e.Id, StringComparer.Ordinal).ToDictionary(e => e.Id, e => VhdlNames.For(e switch { IrStorage => "v", IrExpression => "e", IrLocal => "l", IrProcess => "p", IrInstance => "i", IrConnection => "c", MemoryDefinition => "m", MemoryReadPort => "mr", MemoryWritePort => "mw", MemoryImage => "mi", MemoryDepthBinding => "md", MemoryFifoContract => "f", NativeRegisterBank => "rb", NativeRegisterWord => "rw", NativeGeneratedArtifact => "ra", NativeRegisterContract => "rc", _ => "s" }, e), StringComparer.Ordinal);
            if (symbols.Values.Distinct(StringComparer.OrdinalIgnoreCase).Count() != symbols.Count) throw Failure("SymbolCollision", "VHDL case-folded identities collide.");
            string entity = "m_" + VhdlNames.Stem(model.Instances.Single(i => i.Instance == model.Root).Key.Split('.').Last()) + "_" + model.Id;
            string file = "rtl/" + entity + ".vhd";
            if (Cap("maxDesignUnits") < (extended ? 6 : 4) || Cap("maxLibraries") < 3 || Cap("maxGeneratedFiles") < (extended ? 3 : 2)) throw Failure("UnitLibraryBudget", "The required complete helper/entity/architecture/library closure exceeds its selected cap.", VhdlStatus.ResourceLimit);
            var memoryPlans = new Dictionary<string, VhdlMemoryPlan>(StringComparer.Ordinal);
            var memoryOwners = new Dictionary<string, string>(StringComparer.Ordinal);
            if (memoryMode) foreach (var memory in model.MemoryMetadata.Memories.OrderBy(m => m.Id, StringComparer.Ordinal))
            {
                at = memory; Charge(2L + model.Metadata.Types.Count + model.MemoryMetadata.ReadPorts.Count + model.MemoryMetadata.WritePorts.Count + model.MemoryMetadata.Images.Count);
                var read = model.MemoryMetadata.ReadPorts.Single(r => r.Id == memory.ReadPortId);
                var write = memory.WritePortId is null ? null : model.MemoryMetadata.WritePorts.Single(w => w.Id == memory.WritePortId);
                var image = model.MemoryMetadata.Images.Single(i => i.Id == memory.ImageId);
                var type = model.Metadata.Types.Single(t => t.Id == memory.WordTypeId).Type;
                memoryPlans.Add(memory.Id, new(memory, read, write, image, type, symbols[memory.Id])); memoryOwners.Add(canonical[read.ResultRegisterId], read.Id);
                estimated += image.Policy == MemoryImagePolicy.ExplicitWords ? (long)memory.Depth * (type.Width + 40) + symbols[memory.Id].Length * 2L : symbols[memory.Id].Length * 2L + 256;
            }
            var bindings = new Dictionary<string, VhdlStoragePlan>(StringComparer.Ordinal);
            foreach (var s in model.Storage.OrderBy(s => s.Id, StringComparer.Ordinal))
            {
                var cell = storage[canonical[s.Id]]; var owner = owners.GetValueOrDefault(cell.Id);
                var port = s.Instance != model.Root ? VhdlPortDirection.Internal : s.Kind == IrStorageKind.Input ? VhdlPortDirection.Input : s.Kind == IrStorageKind.Output ? VhdlPortDirection.Output : VhdlPortDirection.Internal;
                string valueName = m17 && cell.Instance == model.Root && cell.Kind == IrStorageKind.Output ? "o_" + cell.Id : symbols[cell.Id];
                bindings.Add(s.Id, new(s, symbols[s.Id], cell.Id, symbols[cell.Id], port, cell.Kind == IrStorageKind.Input ? VhdlCellOwner.ExternalInput : memoryOwners.ContainsKey(cell.Id) ? VhdlCellOwner.Memory : owner is null ? VhdlCellOwner.Unwritten : owner.Kind == IrProcessKind.Clocked ? VhdlCellOwner.Clocked : VhdlCellOwner.Combinational,
                    memoryOwners.TryGetValue(cell.Id, out var readOwner) ? readOwner : owner?.Id, valueName));
            }
            var instances = model.Instances.ToDictionary(i => i.Instance, i => i.Id, StringComparer.Ordinal);
            var regions = elements.OrderBy(e => e.Id, StringComparer.Ordinal).Select(e => new VhdlOriginRegion(e.Id, instances[e.Instance], VhdlNativeRegisters.Kind(e), symbols[e.Id], file, e.Source));
            estimated += VhdlHelpers.File.ByteLength + 1024L + elements.Count * 384L + symbols.Values.Sum(s => (long)s.Length) * 8 + model.Storage.Sum(s => (long)s.Type.Width * 4) + model.Expressions.Sum(e => (long)(e.Bits?.Length ?? 0));
            if (extended) { Charge(VhdlStructuredHelpers.File.ByteLength); estimated += VhdlStructuredHelpers.File.ByteLength; }
            if (!m17 && estimated > Cap("maxGeneratedBytes")) throw Failure("OutputExpansion", "Planned complete VHDL expansion exceeds its byte cap.", VhdlStatus.ResourceLimit);
            if (m17)
            {
                int helperBytes = VhdlHelpers.File.ByteLength + VhdlStructuredHelpers.File.ByteLength;
                int cap = Cap("maxGeneratedBytes");
                if (helperBytes >= cap)
                    throw Failure("OutputExpansion", $"VHDL admission for {model.Metadata.Configuration.RootMetadataName} requires {helperBytes} helper bytes before the module, against a limit of {cap} bytes.", VhdlStatus.ResourceLimit);
            }
            var shapeData = new { entity, architecture = "rtl", library = "chdl_work", files = extended ? new[] { "rtl/chdl_rules.vhd", VhdlStructuredHelpers.File.Path, file } : new[] { "rtl/chdl_rules.vhd", file }, clockId = clock,
                storage = bindings.Values.Select(b => new { elementId = b.Original.Id, instanceId = instances[b.Original.Instance], canonicalCellId = b.CanonicalId, name = b.Name, canonicalName = b.CanonicalName, type = new { width = b.Original.Type.Width, signed = b.Original.Type.Signed, domain = b.Original.Type.Domain.ToString() }, port = b.Port.ToString(), owner = b.Owner.ToString(), ownerId = b.OwnerId,
                    source = new { path = b.Original.Source.Path, hash = b.Original.Source.Hash, sourceUtf16Length = model.Sources.Single(s => s.Path == b.Original.Source.Path).Utf16Length, start = b.Original.Source.Start, length = b.Original.Source.Length } }),
                processes = model.Processes.Select(p => p.Id).Order(StringComparer.Ordinal), combinationalOrder = order };
            var shape = m17 ? JsonSerializer.SerializeToElement(shapeData) : CanonicalJson.Parse(JsonSerializer.Serialize(shapeData));
            if (extended)
            {
                var fields = shape.EnumerateObject().ToDictionary(p => p.Name, p => (object)p.Value.Clone(), StringComparer.Ordinal);
                if(m30){fields.Add("clockDomains",VhdlClockedWire.ClockCatalog(model));fields.Add("processDomains",VhdlClockedWire.ProcessDomains(model));}
                fields.Add("profile", m30 ? VhdlClockedWire.Profile : m17 ? VhdlNativeWire.Profile : memoryMode ? VhdlMemoryWire.Profile : VhdlStructuredWire.Profile);
                if (m17)
                {
                    Charge(bindings.Count);
                    var byId = bindings.Values.ToDictionary(b => b.Original.Id, StringComparer.Ordinal);
                    fields["storage"] = shape.GetProperty("storage").EnumerateArray().Select(row =>
                    {
                        var data = row.EnumerateObject().ToDictionary(v => v.Name, v => (object)v.Value.Clone(), StringComparer.Ordinal);
                        data.Add("valueName", byId[row.GetProperty("elementId").GetString()!].ValueName); return data;
                    }).ToArray();
                    estimated += bindings.Values.Where(b => !b.IsAlias && b.ValueName != b.CanonicalName).Sum(b => (long)b.ValueName.Length * 3 + b.Original.Type.Width + 128);
                }
                if (memoryMode)
                {
                    Charge(memoryPlans.Count);
                    fields.Add("memories", memoryPlans.Values.OrderBy(m => m.Original.Id, StringComparer.Ordinal).Select(m => new
                    {
                        memoryId = m.Original.Id, instanceId = instances[m.Original.Instance], name = m.Name,
                        wordType = new { width = m.WordType.Width, signed = m.WordType.Signed, domain = m.WordType.Domain.ToString() }, wordTypeId = m.Original.WordTypeId,
                        depth = m.Original.Depth, depthBindingId = m.Original.DepthBindingId, imageId = m.Image.Id, readPortId = m.ReadPort.Id, writePortId = m.WritePort?.Id,
                        collisionMode = m.ReadPort.CollisionMode?.ToString(), imagePolicy = m.Image.Policy.ToString(), clockId = m.ReadPort.ClockId, resetId = m.ReadPort.ResetId,
                        readEnableId = m.ReadPort.EnableId, readAddressId = m.ReadPort.AddressId, readQId = m.ReadPort.ResultRegisterId,
                        writeEnableId = m.WritePort?.EnableId, writeAddressId = m.WritePort?.AddressId, writeDataId = m.WritePort?.DataId
                    }).ToArray());
                }
                shape = JsonSerializer.SerializeToElement(fields);
            }
            var identity = m30 ? VhdlClockedWire.Identity(request.Data) : m17 ? VhdlNativeWire.Identity(request.Data) : memoryMode ? VhdlMemoryWire.Identity(request.Data) : extended ? VhdlStructuredWire.Identity(request.Data) : CanonicalJson.Parse(JsonSerializer.Serialize(new { model = expected, exporterImplementationHash = VhdlWire.ImplementationHash, configurationHash = CanonicalJson.Hash(request.Data.GetProperty("configuration")), parametersHash = CanonicalJson.Hash(request.Data.GetProperty("parameters")) }));
            Charge(0);
            var plan = new VhdlExportPlan(entity, file, bindings, symbols, model.Processes.OrderBy(p => p.Id, StringComparer.Ordinal), order, regions, clock, shape, identity, work, estimated, extended, memoryMode, memoryPlans, m17, m30, asyncReset: asyncReset, fixedPoint: fixedPoint, largeM17: request.Schema == VhdlNativeWire.LargeRequestSchema, token: token);
            Charge(0); return new(model, identity, plan, request.Data.GetProperty("configuration"));
        }

        private sealed class Flow
        {
            internal Dictionary<string, HashSet<string>> Locals = new(StringComparer.Ordinal);
            internal Dictionary<string, HashSet<string>> Writes = new(StringComparer.Ordinal);
        }
        private HashSet<string> Join(params IEnumerable<string>[] parts)
        { var output = new HashSet<string>(StringComparer.Ordinal); foreach (var part in parts) foreach (string id in part) { Charge(); output.Add(id); } return output; }
        private Flow Fork(Flow flow)
        {
            Charge(flow.Locals.Count + flow.Writes.Count);
            return new() { Locals = flow.Locals.ToDictionary(p => p.Key, p => Join(p.Value), StringComparer.Ordinal), Writes = flow.Writes.ToDictionary(p => p.Key, p => Join(p.Value), StringComparer.Ordinal) };
        }
        private void Analyze(IEnumerable<IrStatement> body, Flow flow, HashSet<string> control)
        {
            foreach (var s in body)
            {
                at = s; Charge(); var cache = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
                HashSet<string> Reads(string id)
                {
                    Charge(); if (cache.TryGetValue(id, out var known)) return known;
                    var e = expressions[id]; estimated += 192 + symbolsLength(e) + e.Arguments.Count * 128L + (e.Bits?.Length ?? 0);
                    if (extended) Charge(VhdlStructuredOperations.Work(e, expressions));
                    if (!m17 && estimated > Cap("maxGeneratedBytes")) throw Failure("OutputExpansion", "Expression-use expansion exceeds its byte cap.", VhdlStatus.ResourceLimit, e);
                    HashSet<string> result = e.Op is IrOp.Read or IrOp.Q ? Join([canonical[e.Target!]]) : e.Op == IrOp.Local ? Join(flow.Locals[e.Target!]) : Join(e.Arguments.SelectMany(Reads));
                    cache.Add(id, result); return result;
                }
                var value = Join(Reads(s.Value), control);
                if (s.Kind == IrStatementKind.AssignLocal) flow.Locals[s.Target!] = value;
                else if (s.Kind is IrStatementKind.Next or IrStatementKind.Drive) flow.Writes[canonical[s.Target!]] = value;
                else
                {
                    var yes = Fork(flow); var no = Fork(flow); Analyze(s.WhenTrue, yes, value); Analyze(s.WhenFalse, no, value);
                    foreach (string id in yes.Locals.Keys.Intersect(no.Locals.Keys, StringComparer.Ordinal)) flow.Locals[id] = Join(yes.Locals[id], no.Locals[id]);
                    foreach (string id in yes.Writes.Keys.Union(no.Writes.Keys, StringComparer.Ordinal)) flow.Writes[id] = Join(yes.Writes.GetValueOrDefault(id) ?? [], no.Writes.GetValueOrDefault(id) ?? []);
                }
            }
            static int symbolsLength(IrExpression e) => VhdlNames.For("e", e).Length;
        }
        private string[] Order(Dictionary<string, IrStorage> storage)
        {
            var complete = new HashSet<string>(StringComparer.Ordinal); var active = new HashSet<string>(StringComparer.Ordinal); var output = new List<string>();
            void Visit(string id, int depth)
            {
                at = storage[id]; Charge();
                if (depth > Cap("maxExpressionDepth")) throw Failure("CombinationalDepth", "Complete dependency DAG exceeds its depth cap.", VhdlStatus.ResourceLimit);
                if (complete.Contains(id)) return;
                if (!active.Add(id)) throw Failure("CombinationalCycle", "The selected VHDL profile requires an acyclic canonical cell graph.");
                if (graph.TryGetValue(id, out var reads)) foreach (string source in reads.Order(StringComparer.Ordinal)) Visit(source, depth + 1);
                active.Remove(id); complete.Add(id); if (graph.ContainsKey(id)) output.Add(id);
            }
            foreach (string id in graph.Keys.Order(StringComparer.Ordinal)) Visit(id, 0);
            return output.ToArray();
        }
    }
}
