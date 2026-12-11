using System.Diagnostics;
using System.Text;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Protocol;

namespace CSharpHDL.Verilog;

/// <summary>Bounded neutral-data admission/planning. Reads no files and invokes no hardware or external process.</summary>
public sealed class VerilogAdmission : IVerilogModelAdmission
{
    public VerifiedVerilogModel Admit(HardwareModel model, IReadOnlyDictionary<string, IrSourceFile> currentSources, VerilogDocument request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model); ArgumentNullException.ThrowIfNull(currentSources); ArgumentNullException.ThrowIfNull(request);
        if (request.Schema != "chdl.verilog.request.v1") throw new VerilogContractException("RequestSchema", "Validated export request required.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(request.Data.GetProperty("configuration").GetProperty("limits").GetProperty("maxLoweringMilliseconds").GetInt32());
        var planner = new Planner(model, currentSources, request, deadline.Token, cancellationToken);
        try { return planner.Run(); }
        catch (OperationCanceledException) { throw planner.Stop(); }
        catch (ProtocolContractException e) when (e.Code == "PayloadLimit") { throw planner.PlanSize(); }
    }

    /// <summary>Explicit additive M15 admission. The schema-1 entry point retains its exact native contract.</summary>
    public VerifiedVerilogModel AdmitM15(HardwareModel model, IReadOnlyDictionary<string, IrSourceFile> currentSources, VerilogDocument request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model); ArgumentNullException.ThrowIfNull(currentSources); ArgumentNullException.ThrowIfNull(request);
        if (request.Schema != "chdl.verilog.request.v2") throw new VerilogContractException("RequestSchema", "An explicit validated M15 export request is required.");
        if (!IrProfile.IsM15(model.Profile)) throw new VerilogContractException("NativeProfile", "The exact M15 native tuple is required.", VerilogStatus.UnsupportedModel);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(request.Data.GetProperty("configuration").GetProperty("limits").GetProperty("maxLoweringMilliseconds").GetInt32());
        var planner = new Planner(model, currentSources, request, deadline.Token, cancellationToken, true);
        try { return planner.Run(); }
        catch (OperationCanceledException) { throw planner.Stop(); }
        catch (ProtocolContractException e) when (e.Code == "PayloadLimit") { throw planner.PlanSize(); }
    }

    public VerifiedVerilogModel AdmitM16(HardwareModel model, IReadOnlyDictionary<string, IrSourceFile> currentSources, VerilogDocument request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model); ArgumentNullException.ThrowIfNull(currentSources); ArgumentNullException.ThrowIfNull(request);
        if (request.Schema != "chdl.verilog.request.v3") throw new VerilogContractException("RequestSchema", "An explicit validated M16 export request is required.");
        if (!IrProfile.IsM16(model.Profile)) throw new VerilogContractException("NativeProfile", "The exact M16 native tuple is required.", VerilogStatus.UnsupportedModel);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(request.Data.GetProperty("configuration").GetProperty("limits").GetProperty("maxLoweringMilliseconds").GetInt32());
        var planner = new Planner(model, currentSources, request, deadline.Token, cancellationToken, m16: true);
        try { return planner.Run(); }
        catch (OperationCanceledException) { throw planner.Stop(); }
        catch (ProtocolContractException e) when (e.Code == "PayloadLimit") { throw planner.PlanSize(); }
    }

    public VerifiedVerilogModel AdmitM17(HardwareModel model, IReadOnlyDictionary<string, IrSourceFile> currentSources, VerilogDocument request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model); ArgumentNullException.ThrowIfNull(currentSources); ArgumentNullException.ThrowIfNull(request);
        if (!VerilogNativeWire.IsRequest(request.Schema)) throw new VerilogContractException("RequestSchema", "An explicit validated M17 export request is required.");
        if (!IrProfile.IsM17(model.Profile)) throw new VerilogContractException("NativeProfile", "The exact M17 native tuple is required.", VerilogStatus.UnsupportedModel);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        int milliseconds = request.Data.GetProperty("configuration").GetProperty("limits").GetProperty("maxLoweringMilliseconds").GetInt32();
        if (milliseconds > 0) deadline.CancelAfter(milliseconds);
        var planner = new Planner(model, currentSources, request, deadline.Token, cancellationToken, m17: true);
        try { return planner.Run(); }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested) { throw planner.Stop(); }
        catch (VerilogContractException e) when (e.Status == VerilogStatus.Canceled && deadline.IsCancellationRequested) { throw planner.Stop(); }
        catch (ProtocolContractException e) when (e.Code == "PayloadLimit") { throw planner.PlanSize(); }
    }

    public VerifiedVerilogModel AdmitAsyncRegisterReset(HardwareModel model, IReadOnlyDictionary<string, IrSourceFile> currentSources,
        VerilogDocument request, CancellationToken cancellationToken = default)
        => AdmitSpecialized(model, currentSources, request, false, cancellationToken);

    public VerifiedVerilogModel AdmitFixedPoint(HardwareModel model, IReadOnlyDictionary<string, IrSourceFile> currentSources,
        VerilogDocument request, CancellationToken cancellationToken = default)
        => AdmitSpecialized(model, currentSources, request, true, cancellationToken);

    private VerifiedVerilogModel AdmitSpecialized(HardwareModel model, IReadOnlyDictionary<string, IrSourceFile> currentSources,
        VerilogDocument request, bool fixedPoint, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(model); ArgumentNullException.ThrowIfNull(currentSources); ArgumentNullException.ThrowIfNull(request);
        if (request.Schema != VerilogWire.SpecializedSchema("request", fixedPoint))
            throw new VerilogContractException("RequestSchema", "An explicit request for the selected export profile is required.");
        if (fixedPoint ? !IrProfile.IsFixedPoint(model.Profile) : !IrProfile.IsAsyncRegisterReset(model.Profile))
            throw new VerilogContractException("NativeProfile", "The exact selected native profile is required.", VerilogStatus.UnsupportedModel);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(request.Data.GetProperty("configuration").GetProperty("limits").GetProperty("maxLoweringMilliseconds").GetInt32());
        var job = new Planner(model, currentSources, request, deadline.Token, cancellationToken, asyncReset: !fixedPoint, fixedPoint: fixedPoint);
        try { return job.Run(); }
        catch (OperationCanceledException) { throw job.Stop(); }
        catch (ProtocolContractException e) when (e.Code == "PayloadLimit") { throw job.PlanSize(); }
    }

    /// <summary>Explicit M30 scalar projection; legacy profile admission remains unchanged.</summary>
    public VerifiedVerilogModel AdmitM30(HardwareModel model, IReadOnlyDictionary<string, IrSourceFile> currentSources, VerilogDocument request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model); ArgumentNullException.ThrowIfNull(currentSources); ArgumentNullException.ThrowIfNull(request);
        VerilogClockedWire.ValidateRequest(request);
        if (!IrProfile.IsM30(model.Profile) || model.ClockMetadata is null || model.MemoryMetadata is not null || model.RegisterMetadata is not null)
            throw new VerilogContractException("NativeProfile", "The exact verified scalar M30 domain profile is required.", VerilogStatus.UnsupportedModel);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(request.Data.GetProperty("configuration").GetProperty("limits").GetProperty("maxLoweringMilliseconds").GetInt32());
        var planner = new Planner(model, currentSources, request, deadline.Token, cancellationToken, m30: true);
        try { return planner.Run(); }
        catch (OperationCanceledException) { throw planner.Stop(); }
        catch (ProtocolContractException e) when (e.Code == "PayloadLimit") { throw planner.PlanSize(); }
    }

    public VerifiedVerilogModel AdmitM31(HardwareModel model, IReadOnlyDictionary<string, IrSourceFile> currentSources, VerilogDocument request, CancellationToken cancellationToken = default)
        => AdmitResolution(model, currentSources, request, VerilogExportEnvelope.M31, cancellationToken);

    /// <summary>Explicit larger serialization envelope; native M31 semantics and data limits are unchanged.</summary>
    public VerifiedVerilogModel AdmitM32(HardwareModel model, IReadOnlyDictionary<string, IrSourceFile> currentSources, VerilogDocument request, CancellationToken cancellationToken = default)
        => AdmitResolution(model, currentSources, request, VerilogCompositionWire.Select(request), cancellationToken);

    private static VerifiedVerilogModel AdmitResolution(HardwareModel model, IReadOnlyDictionary<string, IrSourceFile> currentSources, VerilogDocument request, VerilogExportEnvelope envelope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(model); ArgumentNullException.ThrowIfNull(currentSources); ArgumentNullException.ThrowIfNull(request);
        VerilogResolvedLogicWire.ValidateRequest(request, envelope);
        if (!IrProfile.IsM31(model.Profile) || model.ClockMetadata is null || model.ResolutionMetadata is null || model.MemoryMetadata is not null || model.RegisterMetadata is not null)
            throw new VerilogContractException("NativeProfile", "The exact M31 clock/resolution profile is required.", VerilogStatus.UnsupportedModel);
        VerilogResolvedLogicWire.ValidateResolutionSelection(request, model);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(request.Data.GetProperty("configuration").GetProperty("limits").GetProperty("maxLoweringMilliseconds").GetInt32());
        var planner = new Planner(model, currentSources, request, deadline.Token, cancellationToken, m31: true, envelope: envelope);
        try { return planner.Run(); }
        catch (OperationCanceledException) { throw planner.Stop(); }
        catch (ProtocolContractException e) when (e.Code == "PayloadLimit") { throw planner.PlanSize(); }
    }

    private sealed class Planner
    {
        private readonly HardwareModel model;
        private readonly IReadOnlyDictionary<string, IrSourceFile> current;
        private readonly VerilogDocument request;
        private readonly CancellationToken token;
        private readonly CancellationToken userToken;
        private readonly JsonElement limits;
        private readonly bool m15, m16, m17, m30, m31, asyncReset, fixedPoint;
        private readonly VerilogExportEnvelope? envelope;
        private readonly Stopwatch elapsed = Stopwatch.StartNew();
        private readonly List<IrElement> elements = [];
        private readonly Dictionary<string, IrExpression> expressions = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> canonical = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<string>> dependencies = new(StringComparer.Ordinal);
        private HashSet<string> m31ShiftCounts = new(StringComparer.Ordinal);
        private long work, estimated;
        private IrElement? context;

        internal Planner(HardwareModel model, IReadOnlyDictionary<string, IrSourceFile> current, VerilogDocument request, CancellationToken token, CancellationToken userToken, bool m15 = false, bool m16 = false, bool m17 = false, bool m30 = false, bool m31 = false, VerilogExportEnvelope? envelope = null, bool asyncReset = false, bool fixedPoint = false)
        { this.asyncReset = asyncReset; this.fixedPoint = fixedPoint; this.model = model; this.current = current; this.request = request; this.token = token; this.userToken = userToken; this.m15 = m15 || m16 || m17 || m30 || m31; this.m16 = m16 || m17; this.m17 = m17; this.m30 = m30; this.m31 = m31; this.envelope = m31 ? envelope ?? VerilogExportEnvelope.M31 : null; limits = request.Data.GetProperty("configuration").GetProperty("limits"); }
        internal VerilogAdmissionException Stop()
        {
            if (!m17) return Error(userToken.IsCancellationRequested ? "Canceled" : "PlanningDeadline", "Model planning canceled or exceeded its deadline.", userToken.IsCancellationRequested ? VerilogStatus.Canceled : VerilogStatus.ResourceLimit);
            string module = model.Metadata.Configuration.RootMetadataName;
            if (userToken.IsCancellationRequested)
                return Error("Canceled", $"Verilog admission for {module} was canceled by the caller after {elapsed.ElapsedMilliseconds} ms.", VerilogStatus.Canceled);
            return Error("PlanningDeadline", $"Verilog admission for {module} exceeded its explicit limit of {Limit("maxLoweringMilliseconds")} ms after {elapsed.ElapsedMilliseconds} ms.", VerilogStatus.ResourceLimit);
        }
        internal VerilogAdmissionException PlanSize() => Error("PlanEncodingBudget", "Canonical plan encoding exceeds its finite byte budget.", VerilogStatus.ResourceLimit);
        private int Limit(string name) => limits.GetProperty(name).GetInt32();
        private VerilogAdmissionException Error(string code, string message, VerilogStatus status = VerilogStatus.UnsupportedModel, IrElement? at = null)
        {
            var element = at ?? context ?? model.Instances.FirstOrDefault(i => i.Instance == model.Root);
            return new(code, message, status, element?.Id, element?.Instance, element?.Source);
        }
        private void Charge(long count)
        {
            if (token.IsCancellationRequested) throw Stop();
            int maximum = Limit("maxLoweringWork");
            if (!m17 && (count < 0 || count > maximum - work || elapsed.ElapsedMilliseconds > Limit("maxLoweringMilliseconds")))
                throw Error("PlanningBudget", "Model planning exceeded its finite work/time budget.", VerilogStatus.ResourceLimit);
            if (count < 0 || count > maximum - work)
                throw Error("PlanningBudget", $"Verilog admission for {model.Metadata.Configuration.RootMetadataName} exceeded its work limit of {maximum} units (used {work}, requested {count}, elapsed {elapsed.ElapsedMilliseconds} ms).", VerilogStatus.ResourceLimit);
            int milliseconds = Limit("maxLoweringMilliseconds");
            if (milliseconds > 0 && elapsed.ElapsedMilliseconds > milliseconds)
                throw Stop();
            work += count;
        }
        private void Metadata(string? text, int max)
        {
            Charge(1);
            if (text is null || text.Length > max) throw Error("MetadataBudget", "Model metadata exceeds the selected bounded string profile.", VerilogStatus.ResourceLimit);
            Charge(text.Length);
            try { _ = new UTF8Encoding(false, true).GetByteCount(text); }
            catch (EncoderFallbackException) { throw Error("MetadataEncoding", "Model metadata contains invalid Unicode.", VerilogStatus.RejectedModel); }
        }
        private void Add(IrElement element)
        {
            context = element; Charge(1);
            if (elements.Count >= Limit("maxModelElements")) throw Error("ModelElements", "Complete node/local/statement inventory exceeds its element budget.", VerilogStatus.ResourceLimit);
            Metadata(element.Id, 64); Metadata(element.Instance, 512); Metadata(element.Key, 4096);
            if (element.Source is { } source) { Metadata(source.Path, 512); Metadata(source.Hash, 64); Metadata(source.Declaration ?? "", 4096); }
            elements.Add(element);
        }
        private void Type(IrType type)
        {
            Charge(1);
            if (m31 && context is IrExpression expression && m31ShiftCounts.Contains(expression.Id)) return;
            if (m31 && (type.Width is < 1 or > 8 || type.Signed)) throw Error("UnsupportedM31Type", "The first direct M31 profile requires unsigned widths1..8.");
            if (m31 && type.Domain == IrDomain.StdLogic9) throw Error("UnsupportedStdLogic9", "The whole Verilog2001 M31 route excludes raw nine-state data, including currently binary values and later projections.");
            if (type.Width > Limit("maxWidth")) throw Error("WidthBudget", "A native value exceeds the explicit export width budget.", VerilogStatus.ResourceLimit);
        }
        private void Body(IEnumerable<IrStatement> body, int depth)
        {
            if (depth > Limit("maxExpressionDepth")) throw Error("StatementDepth", "Statement nesting exceeds the selected budget.", VerilogStatus.ResourceLimit);
            foreach (var statement in body) { Add(statement); Body(statement.WhenTrue, depth + 1); Body(statement.WhenFalse, depth + 1); }
        }
        private bool ExpandedClockHierarchy => envelope?.Large == true && Limit("maxInstances") > 64;
        private int SourceCountLimit => m17 ? Math.Min(NativeLimits.MaximumSourceFiles, model.RegisterMetadata?.Limits.MaxSourceFiles ?? NativeLimits.MaximumSourceFiles) :
            ExpandedClockHierarchy ? MultiClockMetadata.MaximumResolvedSourceFiles : 64;
        private int SourceFileLimit => m17 ? Math.Min(NativeLimits.MaximumSourceFileBytes, model.RegisterMetadata?.Limits.MaxSourceFileBytes ?? NativeLimits.MaximumSourceFileBytes) : 1048576;
        internal VerifiedVerilogModel Run()
        {
            Charge(0);
            if (request.Data.GetProperty("parameters").EnumerateObject().Any())
                throw Error("StaticSpecialization", "This profile uses compiled concrete model specializations, not runtime parameter elaboration.");
            if (fixedPoint ? !IrProfile.IsFixedPoint(model.Profile) : asyncReset ? !IrProfile.IsAsyncRegisterReset(model.Profile) : m31 ? !IrProfile.IsM31(model.Profile) : m30 ? !IrProfile.IsM30(model.Profile) : m17 ? !IrProfile.IsM17(model.Profile) : m16 ? !IrProfile.IsM16(model.Profile) : m15 ? !IrProfile.IsM15(model.Profile) : model.Profile.Schema != 1 || model.Profile.Id != "m02-v1" || model.Profile.Semantics != "m01-v1" || model.Profile.ContractHash != IrProfile.ContractDigest || model.Profile.NativeRules != IrProfile.NativeContract)
                throw Error("NativeProfile", "Only the accepted exact native profile is supported.");
            if (model.Instances.Count > Limit("maxInstances") || model.Storage.Count > Limit("maxStorage") || model.Processes.Count > Limit("maxProcesses") || model.Sources.Count > SourceCountLimit || current.Count > SourceCountLimit)
                throw Error("ModelBudget", "Complete model/source shape exceeds its selected count budget.", VerilogStatus.ResourceLimit);
            if (m31) m31ShiftCounts = VerilogResolvedLogicRules.ShiftCountLiterals(model, Charge);
            foreach (var source in model.Sources) { Metadata(source.Path, 512); Metadata(source.Hash, 64); if (source.Utf16Length > SourceFileLimit) throw Error("SourceBudget", "Original source exceeds its selected text budget.", VerilogStatus.ResourceLimit); }
            int sourceTextCap = ExpandedClockHierarchy ? MultiClockMetadata.MaximumResolvedSourceCharacters : 1048576;
            if (envelope?.Family == "m32" && model.Sources.Sum(s => (long)s.Utf16Length) > sourceTextCap)
                throw Error("SourceBudget", $"Complete M32 current-source catalog exceeds {sourceTextCap} UTF-16 units.", VerilogStatus.ResourceLimit);
            foreach (var instance in model.Instances)
            {
                Add(instance);
                if (instance.Instance.Split('/').Length > Limit("maxInstanceDepth")) throw Error("InstanceDepth", "Hierarchy exceeds its selected depth budget.", VerilogStatus.ResourceLimit);
            }
            foreach (var storage in model.Storage) { Add(storage); Type(storage.Type); if (storage.Initial is { } initial) Metadata(initial, Limit("maxWidth")); }
            foreach (var expression in model.Expressions)
            {
                Add(expression); Type(expression.Type); Charge(expression.Arguments.Count); if (expression.Bits is { } bits) Metadata(bits, m31ShiftCounts.Contains(expression.Id) ? 32 : Limit("maxWidth"));
            }
            foreach (var process in model.Processes) { Add(process); foreach (var local in process.Locals) { Add(local); Type(local.Type); } Body(process.Body, 0); }
            foreach (var connection in model.Connections) Add(connection);
            if (m16 && model.MemoryMetadata is { } memoryRows) foreach (var row in memoryRows.Elements) Add(row);
            if (m17 && model.RegisterMetadata is { } registerRows) foreach (var row in registerRows.Elements) Add(row);
            var catalog = new Dictionary<string, IrSourceFile>(StringComparer.Ordinal);
            foreach (var pair in current) { Charge(1); if (m15 && catalog.Count >= SourceCountLimit) throw Error("SourceBudget", "Current source enumeration exceeds its finite cap.", VerilogStatus.ResourceLimit); Metadata(pair.Key, 512); if (pair.Value is null || pair.Key != pair.Value.Path || !catalog.TryAdd(pair.Key, pair.Value)) throw Error("CurrentSource", "Invalid current source catalog.", VerilogStatus.RejectedModel); }
            IReadOnlyList<IrFinding> findings;
            // All noncontrol types were bounded above. The verifier must also
            // inspect the exact UInt32 controls, without truncating their type.
            try { findings = IrVerifier.Verify(model, catalog, token, new IrVerificationLimits(m31ShiftCounts.Count != 0 ? 32 : Limit("maxWidth"), Limit("maxModelElements"), Limit("maxExpressionDepth"))); }
            catch (OperationCanceledException) { throw Stop(); }
            if (findings.Count != 0)
            {
                var finding = findings.OrderBy(f => f.Element, StringComparer.Ordinal).ThenBy(f => f.Code, StringComparer.Ordinal).First();
                var at = elements.FirstOrDefault(e => e.Id == finding.Element);
                bool stale = finding.Code.Contains("Stale", StringComparison.Ordinal) || finding.Code.Contains("Current", StringComparison.Ordinal);
                var status = finding.Code == "ResourceLimit" ? VerilogStatus.ResourceLimit : stale ? VerilogStatus.StaleSource : VerilogStatus.RejectedModel;
                string code = "NativeIR." + finding.Code;
                string message = "Native verification rejected this complete model. " + finding.FormatDiagnostic(code, status.ToString());
                if (m15 && at is null && finding.Source is not null)
                    throw new VerilogAdmissionException(code, message, status, finding.Element, model.Root, finding.Source);
                throw Error(code, message, status, at);
            }
            context = model.Instances.Single(i => i.Instance == model.Root);
            if (m31) VerilogResolvedLogicRules.Validate(model, m31ShiftCounts);
            if (m15)
            {
                var metadata = model.Metadata!;
                long registerItems = m17 ? model.RegisterMetadata.ItemCount - model.RegisterMetadata.RowCount : 0;
                long memoryItems = m16 && model.MemoryMetadata is { } memories ? memories.ItemCount - memories.RowCount : 0;
                if (metadata.ItemCount + memoryItems + registerItems + (m31 ? model.ResolutionMetadata!.ItemCount : 0) + elements.Count + model.Sources.Count > Limit("maxModelElements"))
                    throw Error("ModelElements", "Complete native elements and M15 catalogs exceed the selected element cap.", VerilogStatus.ResourceLimit);
                Charge(metadata.WorkCount + metadata.ItemCount);
                if (m16) { Charge(model.MemoryMetadata.WorkCount + model.MemoryMetadata.ItemCount); Charge(VerilogMemory.Work(model)); }
                if (m17) { Charge(model.RegisterMetadata.WorkCount + model.RegisterMetadata.ItemCount); Charge(VerilogNativeRegisters.Work(model)); }
            }
            // Bound canonical materialization before invoking the accepted codec: XML escaping is at most 6 chars per input char.
            long textBudget = model.Sources.Sum(s => (long)s.Path.Length + s.Hash.Length) + elements.Sum(e => (long)e.Id.Length + e.Instance.Length + e.Key.Length + (e.Source is { } s ? s.Path.Length + s.Hash.Length + (s.Declaration?.Length ?? 0) : 0));
            long estimateCanonical = textBudget * 6 + elements.Count * 1024L + model.Expressions.Sum(e => (long)(e.Bits?.Length ?? 0));
            if (m15) estimateCanonical += model.Metadata!.WorkCount * 6 + model.Metadata.ItemCount * 1024L;
            if (m16) estimateCanonical += model.MemoryMetadata.WorkCount * 6 + model.MemoryMetadata.ItemCount * 128L;
            if (m17) estimateCanonical += model.RegisterMetadata.WorkCount * 6 + model.RegisterMetadata.ItemCount * 128L;
            if (envelope?.Large != true && request.Schema != VerilogNativeWire.LargeRequestSchema &&
                !(m17 && model.RegisterMetadata?.Limits.MaxBanks > 4) && estimateCanonical > (m17 ? 67_108_864 : 16_777_216))
                throw Error("CanonicalBudget", "Conservative canonical expansion exceeds its allocation budget.", VerilogStatus.ResourceLimit);
            string encoded = CanonicalIr.Serialize(model, token);
            if (Encoding.UTF8.GetByteCount(encoded) > Limit("maxModelBytes")) throw Error("CanonicalBudget", "Canonical model exceeds the selected byte budget.", VerilogStatus.ResourceLimit);
            string contentHash = IrIdentity.Hash(encoded);
            var expected = request.Data.GetProperty("model");
            var sourceData = CanonicalJson.Parse(JsonSerializer.Serialize(model.Sources.OrderBy(s => s.Path, StringComparer.Ordinal).Select(s => new { path = s.Path, hash = s.Hash, utf16Length = s.Utf16Length }).ToArray()));
            if (expected.GetProperty("modelId").GetString() != model.Id || expected.GetProperty("contentHash").GetString() != contentHash || expected.GetProperty("sourceCatalogHash").GetString() != CanonicalJson.Hash(sourceData))
                throw Error("ModelIdentity", "Actual neutral model/content/source identity differs from the request.", VerilogStatus.ForeignContext);
            if (m15 && CanonicalJson.Canonical(expected) != CanonicalJson.Canonical(m31 ? VerilogResolvedLogicWire.ModelIdentity(model, envelope!, token) : m30 ? VerilogClockedWire.ModelIdentity(model, token) : m17 ? VerilogNativeWire.ModelIdentity(model, token, request.Schema == VerilogNativeWire.LargeRequestSchema) : m16 ? VerilogMemoryWire.ModelIdentity(model, token) : VerilogStructuredWire.ModelIdentity(model, token)))
                throw Error("ModelIdentity", "The exact native tuple, configuration and catalog identity differs from the request.", VerilogStatus.ForeignContext);
            foreach (var expression in model.Expressions) expressions.Add(expression.Id, expression);
            if (m15) foreach (var expression in model.Expressions)
            {
                context = expression;
                if (!m31ShiftCounts.Contains(expression.Id) && VerilogStructuredOperations.IntermediateWidth(expression, expressions) > Limit("maxWidth"))
                    throw Error("IntermediateWidth", "The full M15 intermediate exceeds the selected backend width cap, including for an explicitly narrow result.", VerilogStatus.ResourceLimit);
                Charge(VerilogStructuredOperations.Work(expression, expressions));
            }
            if (fixedPoint) foreach (var expression in model.Expressions.Where(e => e.FixedPoint is not null))
            {
                context = expression;
                int raw = expression.FixedPoint!.IntermediateWidth(expression.Op, expressions[expression.Arguments[0]].Type.Width);
                int required = Math.Max(raw + 1, expression.Type.Width + 1);
                if (required > Limit("maxWidth"))
                    throw Error("IntermediateWidth", "Fixed-point intermediate including its sign guard exceeds the selected width cap.", VerilogStatus.ResourceLimit);
                Charge(expression.Op == IrOp.FixedMultiply ? (long)required * required : required);
            }
            var storageById = model.Storage.ToDictionary(s => s.Id, StringComparer.Ordinal);
            var incoming = model.Connections.ToDictionary(c => c.To, c => c.From, StringComparer.Ordinal);
            foreach (var storage in model.Storage.OrderBy(s => s.Id, StringComparer.Ordinal))
            {
                context = storage; var path = new List<string>(); var seen = new HashSet<string>(StringComparer.Ordinal); string cursor = storage.Id;
                while (!canonical.ContainsKey(cursor))
                {
                    Charge(1); if (!seen.Add(cursor)) throw Error("AliasCycle", "Directed source aliases form a cycle.");
                    path.Add(cursor); if (!incoming.TryGetValue(cursor, out var from)) break; cursor = from;
                }
                string root = canonical.TryGetValue(cursor, out var cached) ? cached : cursor;
                foreach (string id in path) canonical[id] = root;
            }
            var owners = new Dictionary<string, IrProcess>(StringComparer.Ordinal);
            void Writers(IEnumerable<IrStatement> body, IrProcess process)
            {
                foreach (var statement in body)
                {
                    context = statement; Charge(1);
                    if (statement.Kind is IrStatementKind.Drive or IrStatementKind.Next || m31 && statement.Kind == IrStatementKind.Release) owners[canonical[statement.Target!]] = process;
                    Writers(statement.WhenTrue, process); Writers(statement.WhenFalse, process);
                }
            }
            foreach (var process in model.Processes.OrderBy(p => p.Id, StringComparer.Ordinal)) Writers(process.Body, process);
            var clocks = model.Processes.Where(p => p.Kind == IrProcessKind.Clocked).Select(p => canonical[p.Clock!])
                .Concat(m16 ? model.MemoryMetadata.ReadPorts.Select(r => canonical[r.ClockId]) : Array.Empty<string>()).Distinct(StringComparer.Ordinal).ToArray();
            int clockCap = ExpandedClockHierarchy ? MultiClockMetadata.MaximumResolvedRoots : m30 || m31 || asyncReset ? 2 : 1;
            if (clocks.Length > clockCap || m30 && clocks.Length == 0) throw Error("ClockDomain", $"The selected Verilog projection admits at most {clockCap} actual roots.");
            if (m30) VerilogClockedWire.VerifyClockRoots(model, clocks, canonical);
            if (m31) VerilogResolvedLogicWire.VerifyClockRoots(model, clocks, canonical);
            string? clock = clocks.Length == 1 ? clocks[0] : null;
            foreach (var process in model.Processes.OrderBy(p => p.Id, StringComparer.Ordinal))
            {
                context = process;
                var clockRead = model.Expressions.Where(e => e.Process == process.Id && e.Op is IrOp.Read or IrOp.Q).FirstOrDefault(e => m30 || m31 ? clocks.Contains(canonical[e.Target!], StringComparer.Ordinal) : canonical[e.Target!] == clock);
                if (process.Kind == IrProcessKind.Combinational && clockRead is not null) throw Error("ClockCombinationalDependency", "The proved observation environment excludes root-clock reads in combinational RHS.", VerilogStatus.UnsupportedComparison, clockRead);
                if ((m30 || m31) && process.Kind == IrProcessKind.Clocked)
                {
                    var crossClockRead = model.Expressions.FirstOrDefault(e => e.Process == process.Id && e.Op is IrOp.Read or IrOp.Q && clocks.Contains(canonical[e.Target!], StringComparer.Ordinal) && canonical[e.Target!] != canonical[process.Clock!]);
                    if (crossClockRead is not null) throw Error("ClockAsCrossDomainData", "The selected M30 HDL projection excludes another root clock used as data.", VerilogStatus.UnsupportedComparison, crossClockRead);
                }
                var state = new DependencyState(); Analyze(process.Body, state, []);
                if (process.Kind == IrProcessKind.Combinational) foreach (var pair in state.Proposals) dependencies[pair.Key] = pair.Value;
            }
            if (model.Storage.Count == 0) throw Error("NoObservableStorage", "The selected comparison profile rejects an empty observation goal.", VerilogStatus.UnsupportedComparison);
            if (m31) foreach (var net in model.ResolutionMetadata!.Nets) dependencies[canonical[net.StorageId]] = net.DriverIds.Select(id => canonical[id]).ToHashSet(StringComparer.Ordinal);
            var order = TopologicalStorage(storageById);
            var symbols = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var element in elements.OrderBy(e => e.Id, StringComparer.Ordinal))
            {
                string prefix = element switch { IrStorage => "v", IrExpression => "e", IrLocal => "l", IrProcess => "p", IrInstance => "i", IrConnection => "c", MemoryDefinition => "m", MemoryReadPort => "mr", MemoryWritePort => "mw", MemoryImage => "mi", MemoryDepthBinding => "md", MemoryFifoContract => "f", NativeRegisterBank => "rb", NativeRegisterWord => "rw", NativeGeneratedArtifact => "ra", NativeRegisterContract => "rc", _ => "s" };
                symbols.Add(element.Id, VerilogNames.For(prefix, element));
            }
            if (symbols.Values.Distinct(StringComparer.OrdinalIgnoreCase).Count() != symbols.Count) throw Error("SymbolCollision", "Generated symbol identities collide.");
            string module = "m_" + VerilogNames.Stem(contextRoot().Key.Split('.').Last()) + "_" + model.Id, file = "rtl/" + module + ".v";
            var memoryPlans = new Dictionary<string, VerilogMemoryPlan>(StringComparer.Ordinal);
            var memoryOwners = new Dictionary<string, string>(StringComparer.Ordinal);
            if (m16) foreach (var memory in model.MemoryMetadata.Memories.OrderBy(m => m.Id, StringComparer.Ordinal))
            {
                context = memory; Charge(2L + model.Metadata.Types.Count + model.MemoryMetadata.ReadPorts.Count + model.MemoryMetadata.WritePorts.Count + model.MemoryMetadata.Images.Count);
                var read = model.MemoryMetadata.ReadPorts.Single(r => r.Id == memory.ReadPortId);
                var write = memory.WritePortId is null ? null : model.MemoryMetadata.WritePorts.Single(w => w.Id == memory.WritePortId);
                var image = model.MemoryMetadata.Images.Single(i => i.Id == memory.ImageId);
                var type = model.Metadata.Types.Single(t => t.Id == memory.WordTypeId).Type;
                memoryPlans.Add(memory.Id, new(memory, read, write, image, type, symbols[memory.Id]));
                memoryOwners.Add(canonical[read.ResultRegisterId], read.Id);
                estimated += image.Policy == MemoryImagePolicy.ExplicitWords ? (long)memory.Depth * (symbols[memory.Id].Length + type.Width + 40) : symbols[memory.Id].Length * 8L + 512;
            }
            var bindings = new Dictionary<string, VerilogStoragePlan>(StringComparer.Ordinal);
            foreach (var storage in model.Storage.OrderBy(s => s.Id, StringComparer.Ordinal))
            {
                var cell = storageById[canonical[storage.Id]]; var owner = owners.GetValueOrDefault(cell.Id);
                var port = storage.Instance == model.Root ? storage.Kind == IrStorageKind.Input ? VerilogPortDirection.Input : storage.Kind == IrStorageKind.Output ? VerilogPortDirection.Output : VerilogPortDirection.Internal : VerilogPortDirection.Internal;
                bindings.Add(storage.Id, new(storage, symbols[storage.Id], cell.Id, symbols[cell.Id], port, cell.Kind == IrStorageKind.Input ? VerilogCellOwner.ExternalInput : m31 && cell.Kind == IrStorageKind.Resolved ? VerilogCellOwner.Resolver : memoryOwners.ContainsKey(cell.Id) ? VerilogCellOwner.Memory : owner?.Kind == IrProcessKind.Clocked ? VerilogCellOwner.Clocked : VerilogCellOwner.Combinational,
                    m31 && cell.Kind == IrStorageKind.Resolved ? cell.Id : memoryOwners.TryGetValue(cell.Id, out var readOwner) ? readOwner : owner?.Id));
            }
            var instances = model.Instances.ToDictionary(i => i.Instance, i => i.Id, StringComparer.Ordinal);
            var regions = elements.OrderBy(e => e.Id, StringComparer.Ordinal).Select(e => new VerilogOriginRegion(e.Id, instances[e.Instance], VerilogNativeRegisters.Kind(e), symbols[e.Id], file, e.Source)).ToArray();
            estimated += elements.Count * 192L + symbols.Values.Sum(s => (long)s.Length) * 4 + model.Expressions.Sum(e => (long)(e.Bits?.Length ?? 0));
            // M17 emission measures the actual UTF-8 bytes against the request cap.
            if (!m17 && envelope?.Large != true && estimated > Limit("maxGeneratedBytes")) throw Error("OutputExpansion", "Conservative planned lowering expansion exceeds the selected output budget.", VerilogStatus.ResourceLimit);
            object TypeData(IrType type) => new { width = type.Width, signed = type.Signed, domain = type.Domain.ToString() };
            IEnumerable<IrStatement> StatementNodes(IEnumerable<IrStatement> body)
            { foreach (var statement in body) { yield return statement; foreach (var nested in StatementNodes(statement.WhenTrue)) yield return nested; foreach (var nested in StatementNodes(statement.WhenFalse)) yield return nested; } }
            var shapeData = new
            {
                profile = fixedPoint ? VerilogWire.FixedPointProfile : asyncReset ? VerilogWire.AsyncResetProfile : m31 ? envelope!.Profile : m30 ? VerilogClockedWire.Profile : m17 ? VerilogNativeWire.Profile : m16 ? VerilogMemoryWire.Profile : m15 ? VerilogStructuredWire.Profile : VerilogWire.Profile, module, file, clock, symbols = symbols.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => new { id = x.Key, name = x.Value }),
                storage = bindings.Values.Select(b => new { b.Original.Id, kind = b.Original.Kind.ToString(), type = TypeData(b.Original.Type), initial = b.Original.Initial, b.Name, b.CanonicalId, b.CanonicalName, port = b.Port.ToString(), owner = b.Owner.ToString(), b.OwnerId }),
                expressions = model.Expressions.OrderBy(e => e.Id, StringComparer.Ordinal).Select(e => new { e.Id, e.Process, op = e.Op.ToString(), type = TypeData(e.Type), arguments = e.Arguments, e.Target, e.Bits, e.High, e.Low }),
                processes = model.Processes.OrderBy(p => p.Id, StringComparer.Ordinal).Select(p => new { p.Id, kind = p.Kind.ToString(), trigger = p.Trigger.ToString(), p.Clock, locals = p.Locals.OrderBy(l => l.Id, StringComparer.Ordinal).Select(l => new { l.Id, type = TypeData(l.Type) }), body = p.Body.Select(s => s.Id), statements = StatementNodes(p.Body).OrderBy(s => s.Id, StringComparer.Ordinal).Select(s => new { s.Id, kind = s.Kind.ToString(), s.Value, s.Target, whenTrue = s.WhenTrue.Select(c => c.Id), whenFalse = s.WhenFalse.Select(c => c.Id) }) }),
                connections = model.Connections.OrderBy(c => c.Id, StringComparer.Ordinal).Select(c => new { c.Id, c.From, c.To }), combinationalOrder = order
            };
            var shape = m17 || envelope?.Large == true ? JsonSerializer.SerializeToElement(shapeData) :
                CanonicalJson.Parse(JsonSerializer.Serialize(shapeData), envelope?.Family == "m32" ? envelope!.DocumentBytes : 1048576);
            if (m16)
            {
                Charge(memoryPlans.Count);
                var shapeFields = shape.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone(), StringComparer.Ordinal);
                shapeFields.Add("memories", JsonSerializer.SerializeToElement(memoryPlans.Values.OrderBy(m => m.Original.Id, StringComparer.Ordinal).Select(m => new
                { id = m.Original.Id, m.Name, kind = m.Original.Kind.ToString(), depth = m.Original.Depth, type = TypeData(m.WordType),
                    readPortId = m.ReadPort.Id, writePortId = m.WritePort?.Id, imageId = m.Image.Id, collisionMode = m.ReadPort.CollisionMode?.ToString() })));
                shape = JsonSerializer.SerializeToElement(shapeFields);
            }
            if (m17)
            {
                // The in-memory plan stays within the selected native-model
                // document budget, independent of the legacy JSON reader.
                long planBytes = VerilogNativeWire.PlanBytes(shape, token);
                int cap = request.Schema == VerilogNativeWire.LargeRequestSchema ? VerilogNativeWire.LargeModelBytes :
                    VerilogNativeWire.Limits.GetProperty("maxModelBytes").GetInt32();
                if (planBytes > cap)
                    throw Error("PlanEncodingBudget", $"Verilog admission for {model.Metadata.Configuration.RootMetadataName} measured {planBytes} canonical plan bytes against a limit of {cap} bytes.", VerilogStatus.ResourceLimit);
            }
            if(m30)
            {
                var fields=shape.EnumerateObject().ToDictionary(p=>p.Name,p=>(object)p.Value.Clone(),StringComparer.Ordinal);
                fields.Add("clockDomains",VerilogClockedWire.ClockCatalog(model));fields.Add("processDomains",VerilogClockedWire.ProcessDomains(model));
                shape=JsonSerializer.SerializeToElement(fields);
            }
            if (m31)
            {
                var fields = shape.EnumerateObject().ToDictionary(p => p.Name, p => (object)p.Value.Clone(), StringComparer.Ordinal);
                fields.Add("clockDomains", VerilogResolvedLogicWire.ClockCatalog(model)); fields.Add("processDomains", VerilogResolvedLogicWire.ProcessDomains(model));
                fields.Add("resolutionCatalog", VerilogResolvedLogicWire.ResolutionCatalog(model)); fields.Add("boundaries", VerilogResolvedLogicWire.Boundaries(model));
                shape = JsonSerializer.SerializeToElement(fields);
                if (CanonicalJson.CountCanonicalUtf8(shape) > envelope!.DocumentBytes) throw Error("PlanEncodingBudget", "Complete plan exceeds its selected document envelope.", VerilogStatus.ResourceLimit);
            }
            var identity = m31 ? VerilogResolvedLogicWire.Identity(request.Data) : m30 ? VerilogClockedWire.Identity(request.Data) : m17 ? VerilogNativeWire.Identity(request.Data) : m16 ? VerilogMemoryWire.Identity(request.Data) : m15 ? VerilogStructuredWire.Identity(request.Data) : CanonicalJson.Parse(JsonSerializer.Serialize(new { model = expected, exporterImplementationHash = VerilogWire.ImplementationHash, configurationHash = CanonicalJson.Hash(request.Data.GetProperty("configuration")), parametersHash = CanonicalJson.Hash(request.Data.GetProperty("parameters")) }));
            Charge(0);
            var plan = new VerilogExportPlan(module, file, bindings, symbols, model.Processes.OrderBy(p => p.Id, StringComparer.Ordinal), order, regions, clock, shape, identity, work, estimated, memoryPlans,
                m31 ? VerilogResolvedLogicWire.CreatePlan(identity, shape, model.Storage.Count, model.Processes.Count, envelope!) : null, envelope);
            Charge(0);
            return new(model, identity, plan, request.Data.GetProperty("configuration"), envelope);

            IrInstance contextRoot() => model.Instances.Single(i => i.Instance == model.Root);
        }

        private sealed class DependencyState
        {
            internal Dictionary<string, HashSet<string>> Locals = new(StringComparer.Ordinal);
            internal Dictionary<string, HashSet<string>> Proposals = new(StringComparer.Ordinal);
        }
        private HashSet<string> Union(IEnumerable<HashSet<string>> sets)
        {
            var output = new HashSet<string>(StringComparer.Ordinal);
            foreach (var set in sets) { Charge(set.Count); output.UnionWith(set); }
            return output;
        }
        private DependencyState Copy(DependencyState state)
        {
            Charge(state.Locals.Count + state.Proposals.Count + state.Locals.Values.Sum(s => (long)s.Count) + state.Proposals.Values.Sum(s => (long)s.Count));
            return new() { Locals = state.Locals.ToDictionary(p => p.Key, p => new HashSet<string>(p.Value, StringComparer.Ordinal), StringComparer.Ordinal), Proposals = state.Proposals.ToDictionary(p => p.Key, p => new HashSet<string>(p.Value, StringComparer.Ordinal), StringComparer.Ordinal) };
        }
        private void Analyze(IEnumerable<IrStatement> body, DependencyState state, HashSet<string> conditions)
        {
            foreach (var statement in body)
            {
                context = statement; Charge(1);
                var cache = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
                HashSet<string> Expression(string id)
                {
                    Charge(1);
                    if (cache.TryGetValue(id, out var existing)) return existing;
                    var expr = expressions[id];
                    if (m15) Charge(VerilogStructuredOperations.Work(expr, expressions));
                    estimated += 192 + VerilogNames.For("e", expr).Length + expr.Arguments.Count * 128L + (expr.Bits?.Length ?? 0);
                    if (estimated > Limit("maxGeneratedBytes")) throw Error("OutputExpansion", "Expression use expansion exceeds the selected output budget.", VerilogStatus.ResourceLimit, expr);
                    var result = expr.Op switch
                    {
                        IrOp.Read or IrOp.Q => new HashSet<string>([canonical[expr.Target!]], StringComparer.Ordinal),
                        IrOp.Local => Union([state.Locals[expr.Target!]]),
                        _ => Union(expr.Arguments.Select(Expression))
                    };
                    cache[id] = result; return result;
                }
                var value = m31 && statement.Kind == IrStatementKind.Release ? Union([conditions]) : Union([Expression(statement.Value), conditions]);
                if (statement.Kind == IrStatementKind.AssignLocal) state.Locals[statement.Target!] = value;
                else if (statement.Kind is IrStatementKind.Drive or IrStatementKind.Next || m31 && statement.Kind == IrStatementKind.Release) state.Proposals[canonical[statement.Target!]] = value;
                else
                {
                    var yes = Copy(state); var no = Copy(state); Analyze(statement.WhenTrue, yes, value); Analyze(statement.WhenFalse, no, value);
                    foreach (string id in yes.Locals.Keys.Intersect(no.Locals.Keys, StringComparer.Ordinal)) state.Locals[id] = Union([yes.Locals[id], no.Locals[id]]);
                    foreach (string id in yes.Proposals.Keys.Union(no.Proposals.Keys, StringComparer.Ordinal)) state.Proposals[id] = Union([yes.Proposals.GetValueOrDefault(id) ?? [], no.Proposals.GetValueOrDefault(id) ?? []]);
                }
            }
        }
        private string[] TopologicalStorage(Dictionary<string, IrStorage> storage)
        {
            var done = new HashSet<string>(StringComparer.Ordinal); var active = new HashSet<string>(StringComparer.Ordinal); var output = new List<string>();
            void Visit(string id, int depth)
            {
                Charge(1); context = storage[id];
                if (depth > Limit("maxExpressionDepth")) throw Error("CombinationalDepth", "Combinational propagation exceeds the selected depth budget.", VerilogStatus.ResourceLimit);
                if (done.Contains(id)) return;
                if (!active.Add(id)) throw Error("CombinationalCycle", "The selected export profile requires acyclic combinational dependencies.");
                if (dependencies.TryGetValue(id, out var reads)) foreach (string read in reads.Order(StringComparer.Ordinal)) Visit(read, depth + 1);
                active.Remove(id); done.Add(id); if (dependencies.ContainsKey(id)) output.Add(id);
            }
            foreach (string id in dependencies.Keys.Order(StringComparer.Ordinal)) Visit(id, 0);
            return output.ToArray();
        }
    }
}
