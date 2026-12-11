using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CSharpHDL.Model;
using CSharpHDL.Protocol;

namespace CSharpHDL.Vhdl;

/// <summary>Complete pure VHDL-2008 files/map/manifest. No filesystem or tool service.</summary>
public sealed partial class VhdlEmitter : IVhdlEmitter
{
    public static JsonElement Environment { get; } = CanonicalJson.Parse(JsonSerializer.Serialize(new
    {
        profile = VhdlWire.Profile, language = "VHDL-2008", domain = "m09-native-01xz-v1", observationProfile = "m09-vhdl-observation-v1",
        layout = "fully-expanded-specialized-flattened", sourceGenerateOrigin = "Unavailable", parameterPreserving = false,
        edge = "exact-event-current-one-last-value-zero", initialClockOneCreatesEdge = false, combinational = "acyclic-process-all-ordered-variables-snapshot-drives",
        rootClockInCombinationalRhs = false, initialization = "SourceOrExplicitX", intake = "nonclock-settle-clock-precommit-settle",
        compareNativeAbsoluteDelta = false, foreignTimeUnit = "fs", foreignMaximumTime = "9223372036854775807", synthesisOrPhysicalPowerUpQualified = false
    }));
    public VhdlEmission Emit(VerifiedVhdlModel model, VhdlDocument request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model); ArgumentNullException.ThrowIfNull(request);
        if (request.Schema != "chdl.vhdl.request.v1" || request.Data.GetProperty("operation").GetString() != "export") throw new VhdlContractException("ExportRequest", "Explicit validated VHDL export request required.");
        var identity = CanonicalJson.Parse(JsonSerializer.Serialize(new { model = request.Data.GetProperty("model"), exporterImplementationHash = VhdlWire.ImplementationHash, configurationHash = CanonicalJson.Hash(request.Data.GetProperty("configuration")), parametersHash = CanonicalJson.Hash(request.Data.GetProperty("parameters")) }));
        if (CanonicalJson.Canonical(identity) != CanonicalJson.Canonical(model.Identity)) throw new VhdlContractException("ForeignContext", "Export request differs from actual admitted source/options.", VhdlStatus.ForeignContext);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken); deadline.CancelAfter(model.Configuration.GetProperty("limits").GetProperty("maxLoweringMilliseconds").GetInt32());
        try { return new Assembly(model, request, deadline.Token).Run(); }
        catch (VhdlAdmissionException e) when (e.Status == VhdlStatus.Canceled && !cancellationToken.IsCancellationRequested)
        { throw new VhdlAdmissionException("EmissionDeadline", "Complete VHDL assembly exceeded its deadline.", VhdlStatus.ResourceLimit, e.ElementId, e.Instance, e.OriginalSource); }
        catch (ProtocolContractException e) when (e.Code == "PayloadLimit")
        { throw new VhdlAdmissionException("EmissionRecordBudget", "Complete map/manifest exceeds its encoding cap.", VhdlStatus.ResourceLimit, model.Model.Id, model.Model.Root, model.Model.Instances.Single(i => i.Instance == model.Model.Root).Source); }
    }
    public VhdlEmission EmitM15(VerifiedVhdlModel model, VhdlDocument request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model); ArgumentNullException.ThrowIfNull(request);
        if (request.Schema != "chdl.vhdl.request.v2" || request.Data.GetProperty("operation").GetString() != "export" || !IrProfile.IsM15(model.Model.Profile))
            throw new VhdlContractException("ExportRequest", "Explicit admitted M15 VHDL export required.");
        if (CanonicalJson.Canonical(VhdlStructuredWire.Identity(request.Data)) != CanonicalJson.Canonical(model.Identity))
            throw new VhdlContractException("ForeignContext", "M15 request differs from its admitted native/options context.", VhdlStatus.ForeignContext);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken); deadline.CancelAfter(model.Configuration.GetProperty("limits").GetProperty("maxLoweringMilliseconds").GetInt32());
        try { return new Assembly(model, request, deadline.Token, true).Run(); }
        catch (VhdlAdmissionException e) when (e.Status == VhdlStatus.Canceled && !cancellationToken.IsCancellationRequested)
        { throw new VhdlAdmissionException("EmissionDeadline", "Complete M15 VHDL assembly exceeded its deadline.", VhdlStatus.ResourceLimit, e.ElementId, e.Instance, e.OriginalSource); }
        catch (ProtocolContractException e) when (e.Code == "PayloadLimit")
        { throw new VhdlAdmissionException("EmissionRecordBudget", "Complete M15 map/manifest exceeds its encoding cap.", VhdlStatus.ResourceLimit, model.Model.Id, model.Model.Root, model.Model.Instances.Single(i => i.Instance == model.Model.Root).Source); }
    }
    private sealed record Row(IrElement Element, string Key, string File, int Start, int End, int Column, IrSource Source);
    public VhdlEmission EmitM16(VerifiedVhdlModel model, VhdlDocument request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model); ArgumentNullException.ThrowIfNull(request);
        if (request.Schema != "chdl.vhdl.request.v3" || request.Data.GetProperty("operation").GetString() != "export" || !IrProfile.IsM16(model.Model.Profile))
            throw new VhdlContractException("ExportRequest", "Explicit admitted M16 VHDL export required.");
        if (CanonicalJson.Canonical(VhdlMemoryWire.Identity(request.Data)) != CanonicalJson.Canonical(model.Identity))
            throw new VhdlContractException("ForeignContext", "M16 request differs from its admitted native/options context.", VhdlStatus.ForeignContext);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken); deadline.CancelAfter(model.Configuration.GetProperty("limits").GetProperty("maxLoweringMilliseconds").GetInt32());
        try { return new Assembly(model, request, deadline.Token, m16: true).Run(); }
        catch (VhdlAdmissionException e) when (e.Status == VhdlStatus.Canceled && !cancellationToken.IsCancellationRequested)
        { throw new VhdlAdmissionException("EmissionDeadline", "Complete M16 VHDL assembly exceeded its deadline.", VhdlStatus.ResourceLimit, e.ElementId, e.Instance, e.OriginalSource); }
        catch (ProtocolContractException e) when (e.Code == "PayloadLimit")
        { throw new VhdlAdmissionException("EmissionRecordBudget", "Complete M16 map/manifest exceeds its encoding cap.", VhdlStatus.ResourceLimit, model.Model.Id, model.Model.Root, model.Model.Instances.Single(i => i.Instance == model.Model.Root).Source); }
    }
    public VhdlEmission EmitM17(VerifiedVhdlModel model, VhdlDocument request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model); ArgumentNullException.ThrowIfNull(request);
        if (!VhdlNativeWire.IsRequest(request.Schema) || request.Data.GetProperty("operation").GetString() != "export" || !IrProfile.IsM17(model.Model.Profile))
            throw new VhdlContractException("ExportRequest", "Explicit admitted M17 VHDL export required.");
        if (CanonicalJson.Canonical(VhdlNativeWire.Identity(request.Data)) != CanonicalJson.Canonical(model.Identity))
            throw new VhdlContractException("ForeignContext", "M17 request differs from its admitted native/options context.", VhdlStatus.ForeignContext);
        int milliseconds = model.Configuration.GetProperty("limits").GetProperty("maxLoweringMilliseconds").GetInt32();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var elapsed = Stopwatch.StartNew();
        if (milliseconds > 0) deadline.CancelAfter(milliseconds);
        string module = model.Model.Metadata.Configuration.RootMetadataName;
        var root = model.Model.Instances.Single(i => i.Instance == model.Model.Root);
        VhdlAdmissionException Stopped(string? elementId, string? instance, IrSource? source)
            => cancellationToken.IsCancellationRequested
                ? new("Canceled", $"VHDL emission for {module} was canceled by the caller after {elapsed.ElapsedMilliseconds} ms.", VhdlStatus.Canceled, elementId, instance, source)
                : new("EmissionDeadline", $"VHDL emission for {module} exceeded its explicit limit of {milliseconds} ms after {elapsed.ElapsedMilliseconds} ms.", VhdlStatus.ResourceLimit, elementId, instance, source);
        try { return new Assembly(model, request, deadline.Token, m17: true).Run(); }
        catch (VhdlAdmissionException e) when (e.Status == VhdlStatus.Canceled && deadline.IsCancellationRequested)
        { throw Stopped(e.ElementId, e.Instance, e.OriginalSource); }
        catch (VhdlContractException e) when (e.Status == VhdlStatus.Canceled && deadline.IsCancellationRequested)
        { throw Stopped(root.Id, root.Instance, root.Source); }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        { throw Stopped(root.Id, root.Instance, root.Source); }
        catch (ProtocolContractException e) when (e.Code == "PayloadLimit")
        { throw new VhdlAdmissionException("EmissionRecordBudget", "Complete M17 map/manifest exceeds its encoding cap.", VhdlStatus.ResourceLimit, model.Model.Id, model.Model.Root, model.Model.Instances.Single(i => i.Instance == model.Model.Root).Source); }
    }
    public VhdlEmission EmitAsyncRegisterReset(VerifiedVhdlModel model, VhdlDocument request,
        CancellationToken cancellationToken = default) => EmitSpecialized(model, request, false, cancellationToken);

    public VhdlEmission EmitFixedPoint(VerifiedVhdlModel model, VhdlDocument request,
        CancellationToken cancellationToken = default) => EmitSpecialized(model, request, true, cancellationToken);

    private VhdlEmission EmitSpecialized(VerifiedVhdlModel model, VhdlDocument request,
        bool fixedPoint, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(model); ArgumentNullException.ThrowIfNull(request);
        if (request.Schema != VhdlWire.SpecializedSchema("request", fixedPoint) ||
            (fixedPoint ? !IrProfile.IsFixedPoint(model.Model.Profile) : !IrProfile.IsAsyncRegisterReset(model.Model.Profile)))
            throw new VhdlContractException("ExportRequest", "An explicitly admitted model for the selected export profile is required.");
        var identity = JsonSerializer.SerializeToElement(new
        {
            model = request.Data.GetProperty("model"), exporterImplementationHash = VhdlWire.ImplementationHash,
            configurationHash = CanonicalJson.Hash(request.Data.GetProperty("configuration")), parametersHash = CanonicalJson.Hash(request.Data.GetProperty("parameters"))
        });
        if (CanonicalJson.Canonical(identity) != CanonicalJson.Canonical(model.Identity))
            throw new VhdlContractException("ForeignContext", "Export request differs from the admitted model/options.", VhdlStatus.ForeignContext);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(model.Configuration.GetProperty("limits").GetProperty("maxLoweringMilliseconds").GetInt32());
        return new Assembly(model, request, deadline.Token).Run();
    }

    public VhdlEmission EmitM30(VerifiedVhdlModel model, VhdlDocument request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model); ArgumentNullException.ThrowIfNull(request);
        VhdlClockedWire.ValidateRequest(request);
        if (!IrProfile.IsM30(model.Model.Profile) || CanonicalJson.Canonical(VhdlClockedWire.Identity(request.Data)) != CanonicalJson.Canonical(model.Identity))
            throw new VhdlContractException("ForeignContext", "M30 export differs from its admitted native/domain/options context.", VhdlStatus.ForeignContext);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(model.Configuration.GetProperty("limits").GetProperty("maxLoweringMilliseconds").GetInt32());
        return new Assembly(model, request, deadline.Token, m30: true).Run();
    }

    private const string VectorSubtract = """
        function chdl_vector_subtract(a, b : std_ulogic_vector) return std_ulogic_vector is
            variable result : std_ulogic_vector(a'range);
        begin
            if is_x(a) or is_x(b) then
                result := (others => 'X');
                return result;
            end if;
            return std_ulogic_vector(unsigned(a) - unsigned(b));
        end function;
        """;

    private const string VectorOrdering = """
        function chdl_vector_less(a, b : std_ulogic_vector; signed_values : boolean) return std_ulogic is
        begin
            if is_x(a) or is_x(b) then
                return 'X';
            end if;
            if signed_values then
                return chdl_bool(signed(a) < signed(b));
            end if;
            return chdl_bool(unsigned(a) < unsigned(b));
        end function;
        """;

    private sealed class Assembly(VerifiedVhdlModel input, VhdlDocument request, CancellationToken token, bool m15 = false, bool m16 = false, bool m17 = false, bool m30 = false)
    {
        private readonly bool extended = m15 || m16 || m17 || m30;
        private readonly bool memoryMode = m16 || m17;
        private readonly bool large = request.Schema == VhdlNativeWire.LargeRequestSchema;
        private readonly Stopwatch timer = Stopwatch.StartNew();
        private readonly StringBuilder output = new();
        private readonly List<Row> rows = [];
        private readonly Dictionary<string,IrElement> elements = new(StringComparer.Ordinal);
        private int line = 1, bytes = VhdlHelpers.File.ByteLength + (m15 || m16 || m17 || m30 ? VhdlStructuredHelpers.File.ByteLength : 0);
        private long work;
        private int Limit(string key) => input.Configuration.GetProperty("limits").GetProperty(key).GetInt32();
        private VhdlAdmissionException Error(string code, string message, VhdlStatus status = VhdlStatus.ResourceLimit) { var root = input.Model.Instances.Single(i => i.Instance == input.Model.Root); return new(code, message, status, root.Id, root.Instance, root.Source); }
        private void Check(long amount = 1)
        {
            if (token.IsCancellationRequested) throw Error("Canceled", "Complete VHDL assembly canceled.", VhdlStatus.Canceled);
            int maximum = Limit("maxLoweringWork");
            if (!m17 && (amount > maximum - work || timer.ElapsedMilliseconds > Limit("maxLoweringMilliseconds")))
                throw Error("EmissionWork", "Complete VHDL assembly exceeds its work/time cap.");
            if (amount < 0 || amount > maximum - work)
                throw Error("EmissionWork", $"VHDL emission for {input.Model.Metadata.Configuration.RootMetadataName} exceeded its work limit of {maximum} units (used {work}, requested {amount}, elapsed {timer.ElapsedMilliseconds} ms).");
            int milliseconds = Limit("maxLoweringMilliseconds");
            if (milliseconds > 0 && timer.ElapsedMilliseconds > milliseconds)
                throw Error("EmissionDeadline", $"VHDL emission for {input.Model.Metadata.Configuration.RootMetadataName} exceeded its explicit limit of {milliseconds} ms after {timer.ElapsedMilliseconds} ms.");
            work += amount;
        }
        private void Add(IrElement e, string key, string file, int start, int end, int column, IrSource? source = null)
        { Check(); if (e is IrInstance) return; if (rows.Count >= (large ? VhdlNativeWire.LargeMapEntries : m17 ? 65536 : 8192)) throw Error("MapEntries", "Complete source-map association cap exceeded."); rows.Add(new(e, key, file, start, end, column, source ?? e.Source)); }
        private void Append(string value, IrElement? e = null, string? key = null)
        {
            int size = Encoding.UTF8.GetByteCount(value); Check(size + 1L);
            int cap = Limit("maxGeneratedBytes");
            if (size > cap - bytes)
                throw Error("EmissionBytes", m17
                    ? $"VHDL emission for {input.Model.Metadata.Configuration.RootMetadataName} would require {(long)bytes + size} bytes against a limit of {cap} bytes."
                    : "Complete helper/root bytes exceed their aggregate cap.");
            int start = line; output.Append(value); line += value.Count(c => c == '\n'); bytes += size;
            if (e is not null) Add(e, key ?? input.Plan.Symbols[e.Id], input.Plan.File, start, line - 1, Encoding.UTF8.GetByteCount(value.TrimEnd('\n').Split('\n')[^1]) + 1);
        }
        private void Inventory()
        {
            foreach (var e in input.Model.Instances.Cast<IrElement>().Concat(input.Model.Storage).Concat(input.Model.Expressions).Concat(input.Model.Processes).Concat(input.Model.Connections)) elements.Add(e.Id, e);
            void Body(IEnumerable<IrStatement> body) { foreach (var s in body) { elements.Add(s.Id, s); Body(s.WhenTrue); Body(s.WhenFalse); } }
            foreach (var p in input.Model.Processes) { foreach (var l in p.Locals) elements.Add(l.Id, l); Body(p.Body); }
            if (m17) foreach (var row in input.Model.RegisterMetadata.Elements) { Check(); elements.Add(row.Id, row); }
            if (memoryMode) foreach (var row in input.Model.MemoryMetadata.Elements) { Check(); elements.Add(row.Id, row); }
        }
        private void Fragment(string text, IReadOnlyList<VhdlRtlRegion> regions)
        {
            if (text.Length == 0) return; int offset = line - 1; Append(text); var lines = text.Split('\n');
            foreach (var r in regions)
            {
                var symbol = Regex.Match(lines[r.StartLine - 1], @"^\s*(?:variable )?([a-z][a-z0-9_]+)\s*(?::|<=)", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
                string key = symbol.Success ? symbol.Groups[1].Value : input.Plan.Symbols[r.ElementId];
                Add(elements[r.ElementId], key, input.Plan.File, offset + r.StartLine, offset + r.EndLine, r.EndColumn,
                    input.Model.AsyncResets is null ? null : r.OriginalSource);
            }
        }
        internal VhdlEmission Run()
        {
            Check(); Inventory();
            if (Limit("maxGeneratedFiles") < (extended ? 3 : 2) || bytes > Limit("maxGeneratedBytes") || extended && (Limit("maxDesignUnits") < 6 || Limit("maxLibraries") < 3)) throw Error("EmissionFiles", "Complete helper/root closure exceeds selected caps.");
            foreach (var instance in input.Model.Instances) if (instance.Key.Length > 512) throw Error("DeclarationBudget", "Original declaration exceeds its closed map cap.");
            var environment = Environment;
            bool asyncReset = IrProfile.IsAsyncRegisterReset(input.Model.Profile);
            bool fixedPoint = IrProfile.IsFixedPoint(input.Model.Profile);
            bool specialized = asyncReset || fixedPoint;
            if (fixedPoint)
                environment = JsonSerializer.SerializeToElement(new
                {
                    schema = VhdlWire.SpecializedSchema("environment", true), profile = VhdlWire.FixedPointProfile,
                    nativeProfile = input.Model.Profile.Id, rounding = "explicit-before-overflow", unknowns = "all-X",
                    clocks = "zero-or-one-native-root", latency = "explicit-registers-only"
                });
            if (asyncReset)
                environment = JsonSerializer.SerializeToElement(new
                {
                    schema = VhdlWire.AsyncResetSchema("environment"), profile = VhdlWire.AsyncResetProfile,
                    nativeProfile = input.Model.Profile.Id, clocks = "one-or-two-binary-roots", control = "binary-async-assertion",
                    startup = "explicit-seed-transaction", observations = "StartupSettled,PreCommit,Commit,Settled"
                });
            if (extended)
            {
                var fields = Environment.EnumerateObject().ToDictionary(p => p.Name, p => (object)p.Value.Clone(), StringComparer.Ordinal);
                if(m30){fields["schema"]="chdl.vhdl.m30.environment.v1";fields["clocks"]="one-or-two-verified-domain-roots";fields["physicalQualification"]="NotEvaluated";}
                fields["profile"] = m30 ? VhdlClockedWire.Profile : m17 ? VhdlNativeWire.Profile : VhdlStructuredWire.Profile; fields["nativeProfile"] = m30 ? "m30-v1" : m17 ? "m17-v1" : "extended-v1"; fields["sourceGenerateOrigin"] = "Available";
                environment = JsonSerializer.SerializeToElement(fields);
            }
            Append("-- chdl.profile " + CanonicalJson.Canonical(environment) + "\n-- exporter " + (m17 ? VhdlNativeWire.ImplementationHash : VhdlWire.ImplementationHash) + "\n");
            int observationWidth = input.Plan.Storage.Values.Sum(s => s.Original.Type.Width);
            Append(VhdlLayout.Marker + CanonicalJson.Canonical(VhdlLayout.Describe(input.Plan, input.Model.Sources.Count, observationWidth)) + "\n");
            string context = string.Join('\n', input.Plan.ContextClauses) + "\n";
            Append(context + "entity " + input.Plan.EntityName + " is\n" + (m17 ? "generic(chdl_m17_synthesis: boolean := false);\n" : "") + "port(\n");
            foreach (var p in input.Plan.Storage.Values.Where(s => s.Port != VhdlPortDirection.Internal).OrderBy(s => s.Original.Id, StringComparer.Ordinal))
                Append("  " + p.Name + ": " + (p.Port == VhdlPortDirection.Input ? "in " : "out ") + VhdlExpressions.TypeText(p.Original.Type) + " := " + VhdlExpressions.Literal(p.Original.Type, p.Original.Initial ?? new string('X', p.Original.Type.Width)) + ";\n", p.Original);
            Append("  " + VhdlLayout.ObservationPort + ": out std_ulogic_vector(" + (observationWidth - 1).ToString(CultureInfo.InvariantCulture) + " downto 0) := (others=>'X')\n);\nend entity;\n");
            Append(context + "architecture rtl of " + input.Plan.EntityName + " is\n");
            if (m17 && input.Model.Expressions.Any(e => e.Op == IrOp.Subtract))
                Append(VectorSubtract + "\n");
            if (m17 && input.Model.Expressions.Any(e => e.Op is IrOp.LessThan or IrOp.GreaterThanOrEqual))
                Append(VectorOrdering + "\n");
            if (fixedPoint)
            {
                var expressions = input.Model.Expressions.ToDictionary(e => e.Id, StringComparer.Ordinal);
                foreach (var e in input.Model.Expressions.Where(e => e.FixedPoint is not null).OrderBy(e => e.Id, StringComparer.Ordinal))
                    Append(VhdlFixedPoint.Function(e, expressions[e.Arguments[0]].Type), e, VhdlFixedPoint.Name(e));
            }
            int reserve = Limit("maxGeneratedBytes") - bytes;
            if (reserve < 1 || Limit("maxLoweringWork") - work < 1) throw Error("EmissionBytes", "No complete process reserve remains.");
            var seq = VhdlSequential.LowerWithBudget(input, reserve, Limit("maxLoweringWork") - work, token); Check(seq.Work); Fragment(seq.Declarations, seq.DeclarationRegions);
            // An open VHDL-2008 out formal may read U before its first
            // driver update. The native value is an initialized cell, never a
            // coercion of that nine-state formal. Pins remain transparent.
            if (m17) foreach (var s in input.Plan.Storage.Values.Where(s => !s.IsAlias && s.ValueName != s.CanonicalName).OrderBy(s => s.Original.Id, StringComparer.Ordinal))
                Append("signal " + s.ValueName + ": " + VhdlExpressions.TypeText(s.Original.Type) + " := " + VhdlExpressions.Literal(s.Original.Type, s.Original.Initial ?? new string('X', s.Original.Type.Width)) + ";\n", s.Original, "output-value:" + s.ValueName);
            foreach (var s in input.Plan.Storage.Values.Where(s => s.Port == VhdlPortDirection.Internal && (s.IsAlias || s.Original.Kind != IrStorageKind.Register)).OrderBy(s => s.Original.Id, StringComparer.Ordinal))
                Append("signal " + s.Name + ": " + VhdlExpressions.TypeText(s.Original.Type) + " := " + VhdlExpressions.Literal(s.Original.Type, s.Original.Initial ?? new string('X', s.Original.Type.Width)) + ";\n", s.Original);
            bool detailed = input.Configuration.GetProperty("sourceComments").GetBoolean();
            foreach (var r in input.Plan.Regions)
            {
                string comment = "-- " + r.Kind + " " + r.Symbol;
                if (detailed) comment += " | " + r.Source.Path + " utf16(" + r.Source.Start.ToString(CultureInfo.InvariantCulture) + "," + r.Source.Length.ToString(CultureInfo.InvariantCulture) + ")";
                Append(comment + "\n", elements[r.ElementId], "annotation:" + r.Symbol);
            }
            Append("begin\n");
            if (input.Model.AsyncResets is { } asyncResets)
            {
                var ids = asyncResets.Processes.SelectMany(row => row.ResetId is null ? new[] { row.ClockId } : new[] { row.ClockId, row.ResetId })
                    .Select(id => input.Plan.Storage[id].CanonicalId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
                Append("-- synthesis translate_off\n");
                foreach (var id in ids)
                {
                    var control = input.Plan.Storage[id];
                    string pin = control.ValueName;
                    Append("binary_" + id + ": process(" + pin + ") is\n  variable seen: boolean := false;\nbegin\n" +
                        "  if " + pin + "='0' or " + pin + "='1' then\n    seen := true;\n  elsif seen then\n" +
                        "    assert false report \"CHDL_ASYNC_RESET_REFUSAL|AsyncResetUnknownControl|" + id + "|\" & std_ulogic'image(" + pin + ") severity failure;\n" +
                        "  end if;\nend process;\n", control.Original, "binary-control:" + id);
                }
                Append("-- synthesis translate_on\n");
            }
            if (m30) foreach (var resetId in input.Model.ClockMetadata!.Domains.Select(d => input.Plan.Storage[d.ResetRequestId].CanonicalId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            {
                var reset = input.Plan.Storage[resetId];
                Append("m30_reset_" + resetId + ": process(" + reset.ValueName + ")\nbegin\n  assert (" + reset.ValueName + "='0' or " + reset.ValueName + "='1') report \"M30_UNKNOWN_RESET\" severity failure;\nend process;\n", reset.Original, "reset-request-guard:" + resetId);
            }
            if (m17) foreach (var s in input.Plan.Storage.Values.Where(s => !s.IsAlias && s.ValueName != s.CanonicalName).OrderBy(s => s.Original.Id, StringComparer.Ordinal))
                Append(s.Name + " <= " + s.ValueName + ";\n", s.Original, "output-pin:" + s.Name);
            reserve = Limit("maxGeneratedBytes") - bytes - Encoding.UTF8.GetByteCount(seq.Text);
            if (reserve < 1 || Limit("maxLoweringWork") - work < 1) throw Error("EmissionBytes", "No complete combinational reserve remains.");
            var comb = VhdlCombinational.LowerWithBudget(input, reserve, Limit("maxLoweringWork") - work, token); Check(comb.Work); Fragment(comb.Text, comb.Regions); Fragment(seq.Text, seq.Regions);
            Append(VhdlLayout.ObservationPort + " <= ");
            var storage = input.Plan.Storage.Values.OrderBy(s => s.Original.Id, StringComparer.Ordinal).ToArray();
            // One complete concurrent observation tap; no feedback and no inferred source-generate provenance.
            string tap = string.Join(" & ", storage.Select(s => s.Original.Type.Domain == IrDomain.Logic4 ? "std_ulogic_vector'(0=>" + (m17 ? s.ValueName : s.Name) + ")" : m17 ? s.ValueName : s.Name)) + ";\n";
            int tapStart = line; Append(tap);
            foreach (var s in storage) Add(s.Original, s.Name, input.Plan.File, tapStart, line - 1, Encoding.UTF8.GetByteCount(tap.TrimEnd('\n')) + VhdlLayout.ObservationPort.Length + 5);
            Append("end architecture rtl;\n");
            var rootFile = large ? GeneratedVhdlFile.ForLargeM17(input.Plan.File, output, bytes - VhdlHelpers.File.ByteLength - VhdlStructuredHelpers.File.ByteLength, token)
                : m17 ? GeneratedVhdlFile.ForM17(input.Plan.File, Encoding.UTF8.GetBytes(output.ToString()))
                : new GeneratedVhdlFile(input.Plan.File, Encoding.UTF8.GetBytes(output.ToString()));
            var files = (extended ? new[] { VhdlHelpers.File, VhdlStructuredHelpers.File, rootFile } : new[] { VhdlHelpers.File, rootFile }).OrderBy(f => f.Path, StringComparer.Ordinal).ToArray();
            foreach (var expression in (extended ? Enumerable.Empty<IrExpression>() : input.Model.Expressions.OrderBy(e => e.Id, StringComparer.Ordinal)))
            {
                string function = expression.Op switch { IrOp.Not => "chdl_not", IrOp.And => "chdl_and", IrOp.Or => "chdl_or", IrOp.Xor => "chdl_xor", IrOp.Add => "chdl_add", IrOp.Equal => "chdl_equal", IrOp.ExactEqual => "chdl_exact", IrOp.Mux => "chdl_mux", IrOp.Slice => "chdl_slice", IrOp.Concat => "chdl_concat", IrOp.ZeroExtend => "chdl_zero", IrOp.SignExtend => "chdl_sign", IrOp.Truncate => "chdl_truncate", IrOp.Is0 or IrOp.Is1 or IrOp.IsX or IrOp.IsZ => "chdl_is", _ => "chdl_guard" };
                var helpers = extended ? VhdlStructuredWire.HelperRegions(expression.Op) : VhdlHelpers.Regions.Where(h => h.Function == function || h.Function is "chdl_guard" or "chdl_native");
                foreach (var h in helpers)
                {
                    byte[] raw = (h.File == VhdlHelpers.File.Path ? VhdlHelpers.File : VhdlStructuredHelpers.File).GetBytes(); string region = Encoding.UTF8.GetString(raw.AsSpan(h.StartByte, h.LengthBytes)); int end = h.Line + region.Count(c => c == '\n'); string last = region.Split('\n')[^1];
                    Add(expression, "helper:" + h.Function, h.File, h.Line, end, Encoding.UTF8.GetByteCount(last) + 1);
                }
            }
            var sourceByPath = input.Model.Sources.ToDictionary(s => s.Path, StringComparer.Ordinal);
            object Span(IrSource s) => new { path = s.Path, hash = s.Hash, sourceUtf16Length = sourceByPath[s.Path].Utf16Length, start = s.Start, length = s.Length };
            object? Type(IrElement e) { IrType? type = e switch { IrStorage s => s.Type, IrExpression x => x.Type, IrLocal l => l.Type, _ => memoryMode ? VhdlMemory.PhysicalType(input.Model, e) : null }; return type is null ? null : new { width = type.Width, signed = type.Signed, domain = type.Domain.ToString() }; }
            var fileData = files.Select(f => new { path = f.Path, sha256 = f.Hash, byteLength = f.ByteLength }).ToArray();
            var starts = files.ToDictionary(f => f.Path, f => { var data = f.Content; var offsets = new List<int> { 0 }; for (int i = 0; i < data.Length; i++) if (data[i] == (byte)'\n') offsets.Add(i + 1); return offsets.ToArray(); }, StringComparer.Ordinal);
            var byPath = files.ToDictionary(f => f.Path, StringComparer.Ordinal);
            var instancesByPath = input.Model.Instances.ToDictionary(i => i.Instance, StringComparer.Ordinal);
            var mappings = rows.DistinctBy(r => (r.Element.Id, r.File, r.Start, r.End, r.Column)).OrderBy(r => r.File, StringComparer.Ordinal).ThenBy(r => r.Start).ThenBy(r => r.Element.Id, StringComparer.Ordinal).ThenBy(r => r.End).ThenBy(r => r.Column).Select(r => new
            {
                elementId = r.Element.Id, instanceId = instancesByPath[r.Element.Instance].Id, kind = VhdlNativeRegisters.Kind(r.Element), key = r.Key, type = Type(r.Element), canonicalCellId = r.Element is IrStorage s ? input.Plan.Storage[s.Id].CanonicalId : null, source = Span(r.Source),
                generated = new { file = r.File, hash = byPath[r.File].Hash, fileByteLength = byPath[r.File].ByteLength, startByte = starts[r.File][r.Start - 1], lengthBytes = checked(starts[r.File][r.End - 1] + r.Column - 1 - starts[r.File][r.Start - 1]), line = r.Start, column = 1 }
            }).ToArray();
            var sources = input.Model.Sources.OrderBy(s => s.Path, StringComparer.Ordinal).Select(s => new { path = s.Path, hash = s.Hash, utf16Length = s.Utf16Length }).ToArray();
            var mapData = new { schema = specialized ? VhdlWire.SpecializedSchema("map", fixedPoint) : "chdl.vhdl.map.v1", identity = input.Identity, sources, files = fileData, instances = input.Model.Instances.OrderBy(i => i.Instance, StringComparer.Ordinal).Select(i => new { instanceId = i.Id, path = i.Instance, declaration = i.Key, source = Span(i.Source) }), mappings };
            var map = m30 ? VhdlClockedWire.CreateMap(input, files, mappings, token) : m17 ? VhdlNativeWire.CreateMap(input, files, mappings, token) : m16 ? VhdlMemoryWire.CreateMap(input, files, mappings, token) : extended ? VhdlStructuredWire.CreateMap(input, files, mappings, token) : specialized ? VhdlWire.CreateSpecialized(mapData, seal: true, fixedPoint, token) : VhdlWire.Create(mapData);
            long mapBytes = CanonicalJson.CountCanonicalUtf8(map.Data, token);
            if (mapBytes > Limit("maxMapBytes")) throw Error("MapBytes", "Complete source-map bytes exceed the selected cap.");
            object reference = new { kind = "map", id = map.Identity, sha256 = map.Identity, byteLength = mapBytes };
            var closure = CanonicalJson.Parse(JsonSerializer.Serialize(new { identity = input.Identity, sources, files = fileData, map = reference }));
            var manifestData = new { schema = specialized ? VhdlWire.SpecializedSchema("manifest", fixedPoint) : "chdl.vhdl.manifest.v1", identity = input.Identity, configuration = input.Configuration, parameters = request.Data.GetProperty("parameters"), sources, files = fileData, map = reference, artifactSetHash = CanonicalJson.Hash(closure) };
            var manifest = m30 ? VhdlClockedWire.CreateManifest(input, request, map, files) : m17 ? VhdlNativeWire.CreateManifest(input, request, map, files, token) : m16 ? VhdlMemoryWire.CreateManifest(input, request, map, files) : extended ? VhdlStructuredWire.CreateManifest(input, request, map, files) : specialized ? VhdlWire.CreateSpecialized(manifestData, seal: true, fixedPoint, token) : VhdlWire.Create(manifestData);
            if (Encoding.UTF8.GetByteCount(manifest.Json) > Limit("maxManifestBytes")) throw Error("ManifestBytes", "Complete manifest exceeds its selected cap.");
            Check(); var emission = new VhdlEmission(files, map, manifest); _ = VhdlLayout.Inspect(emission); return emission;
        }
    }
}
