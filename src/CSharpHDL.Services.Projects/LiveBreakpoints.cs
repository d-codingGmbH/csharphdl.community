using System.Globalization;
using System.Diagnostics;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Protocol;
using CSharpHDL.Runtime;
using CSharpHDL.Traces;

namespace CSharpHDL.Services.Projects;

/// <summary>Trusted value-only enum metadata; never a model/session admission token.</summary>
public sealed record LiveEnumLiteral(string TypeId, string Member, string Bits, IrType Type);

/// <summary>Bounded literal predicates. No expression execution, numeric coercion or native authority.</summary>
public static class LiveConditionPredicate
{
    public static bool Evaluate(RuntimeValue current, RuntimeValue? previous, string predicate,
        string? literalBits = null, LiveEnumLiteral? enumLiteral = null)
    {
        void Require(bool value, string code, string message, TraceOperationResult outcome = TraceOperationResult.InvalidRequest)
            => ServiceWire.Require(value, code, message, outcome);
        ArgumentNullException.ThrowIfNull(current);
        Require(current.Type.Width is >= 1 and <= 1048576, "ConditionType", "Bounded current typed value required.");
        Require(previous == null || current.Type.Equals(previous.Type), "ConditionType", "Previous value must retain exact width, sign and domain.");
        Require(predicate is "eq" or "notEq" or "changed" or "isUnknown" or "enumEq", "UnsupportedPredicate", "Predicate is outside the finite language.", TraceOperationResult.Unsupported);
        if (predicate is "changed" or "isUnknown")
        {
            Require(literalBits == null && enumLiteral == null, "ConditionLiteral", "This predicate does not take a literal.");
            return predicate == "changed" ? previous != null && current.Bits != previous.Bits : current.Bits.Any(c => c is 'X' or 'Z');
        }
        if (predicate == "enumEq")
        {
            Require(literalBits == null && enumLiteral != null, "EnumMetadataUnavailable", "An actual trusted enum/member binding is required.", TraceOperationResult.Unsupported);
            var metadata = enumLiteral!;
            Require(metadata.TypeId is { Length: > 0 and <= 192 } && metadata.Member is { Length: > 0 and <= 192 } &&
                !metadata.TypeId.Any(char.IsControl) && !metadata.Member.Any(char.IsControl) && metadata.Type != null && current.Type.Equals(metadata.Type),
                "ConditionType", "Enum metadata must retain its exact type/member identity and physical type.");
            Require(current.Type.Domain == IrDomain.Bits4 && metadata.Bits != null && metadata.Bits.All(c => c is '0' or '1'),
                "ConditionType", "Enum encodings require a known binary underlying bit-vector type.");
            literalBits = metadata.Bits;
        }
        else Require(enumLiteral == null, "ConditionLiteral", "Raw equality does not accept nominal metadata.");
        Require(literalBits != null && literalBits.Length == current.Type.Width &&
            literalBits.All(c => c is '0' or '1' || current.Type.Domain != IrDomain.Predicate && c is 'X' or 'Z'),
            "ConditionLiteral", "Literal must retain exact width and declared raw01XZ domain.");
        bool equal = current.Bits == literalBits;
        return predicate == "notEq" ? !equal : equal;
    }
}

public sealed partial class ProjectCatalog
{
    private sealed record LiveTerm(string SignalId, string InstanceId, IrType Type, string Predicate, string? Literal, LiveBitSlice? Slice);
    private sealed record LiveBreakpoint(string Id, JsonElement Binding, JsonElement Condition, LiveTerm[] Terms);
    private static bool IsBreakpointOperation(string operation) => operation is "m26.breakpoint.add" or "m26.breakpoint.list" or
        "m26.breakpoint.remove" or "m26.condition.inspect" or "m26.live.continue";

    private TraceSourceSpan LiveSource(IrSource source)
    {
        var file = liveModel!.Model.Sources.Single(s => s.Path == source.Path && s.Hash == source.Hash);
        return new(source.Path, source.Hash, file.Utf16Length, source.Start, source.Length);
    }
    private object[] LiveProcesses() => liveModel!.Model.Processes.Where(p => liveSignals.Any(s => s.Map.GetProperty("instancePath").GetString() == p.Instance))
        .OrderBy(p => p.Id, StringComparer.Ordinal).Select(p => (object)new { processId = p.Id,
            instanceId = liveSignals.First(s => s.Map.GetProperty("instancePath").GetString() == p.Instance).Map.GetProperty("instanceId").GetString(),
            instancePath = p.Instance, source = LiveSource(p.Source), kind = p.Kind.ToString() }).ToArray();
    private LiveSignal FindLiveSignal(string signalId, string instanceId)
    {
        var selected=liveCatalog is not null ? liveCatalog.GetValueOrDefault(signalId) :
            liveSignals.SingleOrDefault(s => s.Map.GetProperty("storageId").GetString() == signalId);
        Need(selected != null && selected.Map.GetProperty("instanceId").GetString() == instanceId,
            "ForeignConditionSignal", "Exact selected signal and concrete instance required.", TraceOperationResult.ForeignContext);
        return selected!;
    }
    private LiveTerm[] ParseLiveCondition(JsonElement condition)
    {
        Closed(condition, "all"); var rows = condition.GetProperty("all");
        Need(rows.ValueKind == JsonValueKind.Array && rows.GetArrayLength() is >= 1 and <= 16, "ConditionLimit", "A condition requires1..16 conjunctive terms.");
        var terms=rows.EnumerateArray().Select(row =>
        {
            string[] fields=["signalId", "instanceId", "type", "predicate", "value", "enumTypeId", "enumMember"];
            bool sliced=sustainedLive is not null && row.TryGetProperty("slice",out _);
            Closed(row,sliced?[..fields,"slice"]:fields);
            string signalId = LiveText(row, "signalId"), instanceId = LiveText(row, "instanceId");
            Need(sustainedLive is null || sustainedLive.HistoryIds.Contains(signalId,StringComparer.Ordinal),
                "UnrecordedConditionSignal","Sustained conditions require a selected history signal.",TraceOperationResult.Unavailable);
            var signal = FindLiveSignal(signalId, instanceId); var nativeType = liveModel!.Bindings[signalId].Storage.Type;
            var type = row.GetProperty("type"); Closed(type, "width", "signed", "domain");
            Need(type.GetProperty("width").ValueKind == JsonValueKind.Number && type.GetProperty("width").TryGetInt32(out int width) && width == nativeType.Width &&
                type.GetProperty("signed").ValueKind is JsonValueKind.True or JsonValueKind.False && type.GetProperty("signed").GetBoolean() == nativeType.Signed &&
                type.GetProperty("domain").ValueKind == JsonValueKind.String && type.GetProperty("domain").GetString() == nativeType.Domain.ToString(),
                "ConditionType", "Condition must bind the actual exact width, sign and domain.");
            string predicate = LiveText(row, "predicate"); var value = row.GetProperty("value");
            bool Nil(string name) => row.GetProperty(name).ValueKind == JsonValueKind.Null;
            if (predicate == "enumEq")
            {
                Need(Nil("value"), "ConditionLiteral", "Enum equality does not accept raw literal text.");
                _ = LiveText(row, "enumTypeId"); _ = LiveText(row, "enumMember");
                throw ServiceWire.Error("EnumMetadataUnavailable", "The selected R1 signals have no admitted nominal enum/member metadata.", TraceOperationResult.Unsupported);
            }
            Need(Nil("enumTypeId") && Nil("enumMember"), "ConditionLiteral", "Raw predicates do not take enum metadata.");
            string? literal = null;
            if (predicate is "eq" or "notEq") { Need(value.ValueKind == JsonValueKind.String, "ConditionLiteral", "Exact raw literal text required."); literal = value.GetString(); }
            else Need(Nil("value"), "ConditionLiteral", "This predicate has no literal.");
            // Validation uses only the selected type; no session, capture or hardware work occurs.
            LiveBitSlice? slice=null;
            if (sliced)
            {
                var span=row.GetProperty("slice");
                Closed(span,"bitOffset","width");
                slice=ReadLiveSlice(span,nativeType.Width);
            }
            var valueType=ConditionType(nativeType,slice);
            Need(sustainedLive is null || valueType.Width<=LiveReplyBits,"LiveSignalBits",
                "A wide condition requires an explicit bit slice.",TraceOperationResult.ResourceLimit);
            _ = LiveConditionPredicate.Evaluate(RuntimeValue.CreateM31(valueType,new string('0',valueType.Width)), null, predicate, literal);
            return new LiveTerm(signalId, instanceId, nativeType, predicate, literal,slice);
        }).ToArray();
        Need(sustainedLive is null || ConditionBits(terms)<=LiveReplyBits,"LiveSignalBits",
            "The condition exceeds its projected bit allowance.",TraceOperationResult.ResourceLimit);
        return terms;
    }
    private static int ConditionBits(LiveTerm[] terms)=>terms.Sum(term=>term.Slice?.Width??term.Type.Width);
    private static IrType ConditionType(IrType type,LiveBitSlice? slice)=>slice is null?type:new(slice.Width,false,type.Domain);
    private void ValidateLiveBinding(JsonElement binding)
    {
        Closed(binding, "kind", "source", "instanceId", "signalId", "canonicalCellId", "processId", "clockId", "domainId", "phase", "delta", "time");
        string kind = LiveText(binding, "kind"), instance = LiveText(binding, "instanceId"), signalId = LiveText(binding, "signalId");
        var selected = FindLiveSignal(signalId, instance); var signal = selected.Map;
        Need(LiveText(binding, "canonicalCellId") == signal.GetProperty("canonicalCellId").GetString(), "ForeignCanonicalCell", "Signal aliases cannot be rebound to another canonical cell.", TraceOperationResult.ForeignContext);
        Need(LiveText(binding, "clockId") == actualRootClockId && LiveText(binding, "domainId") == liveDomain,
            "ForeignLiveDomain", "Exact canonical clock and declared derived domain required.", TraceOperationResult.ForeignContext);
        Need(ServiceWire.Phases.Contains(LiveText(binding, "phase")), "BreakpointPhase", "Named native phase required.");
        var delta = binding.GetProperty("delta"); Need(delta.ValueKind == JsonValueKind.Null || delta.ValueKind == JsonValueKind.Number && delta.TryGetInt32(out int d) && d is >= 0 and <= 64, "BreakpointDelta", "Absolute delta must be null or0..64.");
        var time = binding.GetProperty("time");
        Need(time.ValueKind is JsonValueKind.Null or JsonValueKind.String, "BreakpointTime", "Time must be null or a canonical UInt128 string.");
        if (time.ValueKind == JsonValueKind.String) _ = TraceTime.Parse(time.GetString()!);
        TraceSourceSpan expected;
        if (kind == "signal")
        {
            Need(binding.GetProperty("processId").ValueKind == JsonValueKind.Null, "BreakpointSource", "Signal binding does not take a process ID.");
            expected = TraceSourceSpan.FromJson(signal.GetProperty("source"), NativeLimits.MaximumSourceFileBytes);
        }
        else
        {
            Need(kind == "process", "UnsupportedBreakpointKind", "Only actual signal/process observation bindings are supported.", TraceOperationResult.Unsupported);
            string processId = LiveText(binding, "processId"); var process = liveModel!.Model.Processes.SingleOrDefault(p => p.Id == processId);
            Need(process != null && process.Instance == signal.GetProperty("instancePath").GetString(), "ForeignBreakpointProcess", "Exact process within the concrete selected instance required.", TraceOperationResult.ForeignContext);
            expected = LiveSource(process!.Source);
        }
        var source = binding.GetProperty("source"); Closed(source, "path", "hash", "sourceUtf16Length", "start", "length");
        Need(JsonElement.DeepEquals(source, JsonSerializer.SerializeToElement(expected, Json)), "BreakpointSource", "Exact current source hash and UTF16 span required.", TraceOperationResult.Stale);
    }
    private object BreakpointData(LiveBreakpoint breakpoint) => new { schema = "chdl.services.m26.breakpoint.v1", breakpointId = breakpoint.Id, binding = breakpoint.Binding, condition = breakpoint.Condition };
    private object[] EvaluateLiveTerms(LiveTerm[] terms, RuntimeObservation current, RuntimeObservation? previous, out bool matched)
    {
        bool all = true;
        var evidence = terms.Select(term =>
        {
            RuntimeValue Project(RuntimeValue native) => term.Slice is null ? native :
                RuntimeValue.CreateM31(ConditionType(term.Type,term.Slice),term.Slice.Read(native));
            var value = Project(current.Samples.Single(s => s.Storage.Id == term.SignalId).Value);
            var previousValue=previous?.Samples.Single(s=>s.Storage.Id==term.SignalId).Value;
            var prior = previousValue is null?null:Project(previousValue);
            bool result = LiveConditionPredicate.Evaluate(value, prior, term.Predicate, term.Literal); all &= result;
            var evidence=new { signalId = term.SignalId, instanceId = term.InstanceId, predicate = term.Predicate,
                type = new { width = term.Type.Width, signed = term.Type.Signed, domain = term.Type.Domain.ToString() },
                value = value.Bits, previousValue = prior?.Bits, matched = result, baselineAvailable = prior != null };
            return term.Slice is null?(object)evidence:AppendLive(evidence,"slice",term.Slice);
        }).ToArray(); matched = all; return evidence;
    }
    private static object LivePosition(RuntimeObservation observation) => new { time = observation.Time.ToString(), phase = observation.Phase.ToString(), absoluteDelta = observation.Delta, episodeComplete = observation.IsComplete };
    private void RememberLive(LiveOwned current, RuntimeObservation point)
    {
        current.PreviousObservation = current.CurrentObservation; current.CurrentObservation = point;
        char clock = point.Samples.Single(s => s.Storage.Id == liveClockStorage).Value.Bits[0];
        if (point.Phase == RuntimePhase.Before) { current.BeforeClock = clock; current.Edge = null; }
        if (point.Phase == RuntimePhase.Stimulus) current.Edge = current.BeforeClock == '0' && clock == '1' ? "rising" : current.BeforeClock == '1' && clock == '0' ? "falling" : null;
    }

    private object BreakpointOperation(string operation, LiveOwned current, JsonElement parameters, CancellationToken cancellation)
    {
        if (operation == "m26.breakpoint.add") Closed(parameters, "sessionId", "expectedVersion", "breakpoint");
        else if (operation == "m26.breakpoint.remove") Closed(parameters, "sessionId", "expectedVersion", "breakpointId");
        else if (operation == "m26.condition.inspect") Closed(parameters, "sessionId", "expectedVersion", "condition");
        else if (operation == "m26.live.continue") Closed(parameters, "sessionId", "expectedVersion", "breakpointIds");
        else Closed(parameters, "sessionId", "expectedVersion");
        Need(LiveVersion(parameters) == current.Version, "StaleLiveVersion", "Live position version changed.", TraceOperationResult.Stale);
        Need(current.Terminal == null, "TerminalLiveSession", "This live session is terminal.", TraceOperationResult.Unavailable);
        LiveTerm[]? terms = null; JsonElement definition = default;
        string? removeId = null; LiveBreakpoint[]? requested = null;
        if (operation == "m26.breakpoint.add")
        {
            Need(current.Breakpoints.Count < 16, "BreakpointLimit", "At most16 owned breakpoints are retained.", TraceOperationResult.ResourceLimit);
            definition = parameters.GetProperty("breakpoint"); Closed(definition, "binding", "condition");
            ValidateLiveBinding(definition.GetProperty("binding")); terms = ParseLiveCondition(definition.GetProperty("condition"));
            Need(sustainedLive is null || current.Breakpoints.Values.Sum(item=>ConditionBits(item.Terms))+ConditionBits(terms)<=2*LiveReplyBits,
                "LiveSignalBits","Owned breakpoints exceed their combined bit allowance.",TraceOperationResult.ResourceLimit);
        }
        if (operation == "m26.condition.inspect") terms = ParseLiveCondition(parameters.GetProperty("condition"));
        if (operation == "m26.breakpoint.remove") { removeId = LiveText(parameters, "breakpointId"); Need(current.Breakpoints.ContainsKey(removeId), "ForeignBreakpoint", "Breakpoint is not retained by this session.", TraceOperationResult.ForeignContext); }
        if (operation == "m26.live.continue")
        {
            var ids = parameters.GetProperty("breakpointIds"); Need(ids.ValueKind == JsonValueKind.Array &&
                ids.GetArrayLength() <=16 && (current.History is not null || ids.GetArrayLength()>=1) &&
                ids.EnumerateArray().All(v => v.ValueKind == JsonValueKind.String), "BreakpointLimit", "Continue requires a bounded set of owned breakpoint IDs.");
            string[] selected = ids.EnumerateArray().Select(v => v.GetString()!).ToArray();
            Need(selected.Distinct(StringComparer.Ordinal).Count() == selected.Length && selected.All(current.Breakpoints.ContainsKey), "ForeignBreakpoint", "Continue IDs must be unique retained registrations.", TraceOperationResult.ForeignContext);
            requested = selected.Select(id => current.Breakpoints[id]).ToArray();
        }
        using var deadline = new CancellationTokenSource(operation == "m26.live.continue" ? 10000 : 2000);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, current.Stop.Token, deadline.Token);
        try
        {
            CheckLiveCurrent(linked.Token);
            RenewSustained(current);
            if (operation == "m26.breakpoint.add")
            {
                var registered = new LiveBreakpoint(Guid.NewGuid().ToString("N"), definition.GetProperty("binding").Clone(), definition.GetProperty("condition").Clone(), terms!);
                current.Breakpoints.Add(registered.Id, registered); return BreakpointData(registered);
            }
            if (operation == "m26.breakpoint.list") return new { schema = "chdl.services.m26.breakpoints.v1", breakpoints = current.Breakpoints.Values.Select(BreakpointData).ToArray() };
            if (operation == "m26.breakpoint.remove") { current.Breakpoints.Remove(removeId!); return new { breakpointId = removeId, removed = true }; }
            if (operation == "m26.condition.inspect")
            {
                var point = current.History is null ? current.Native.ReadLiveSnapshot(linked.Token) :
                    ReadOwnedLive(current,linked.Token,terms!.Select(term=>term.SignalId).Distinct(StringComparer.Ordinal).ToArray());
                var evidence = EvaluateLiveTerms(terms!, point, current.PreviousObservation, out bool matched);
                CheckLiveCurrent(linked.Token); return new { schema = "chdl.services.m26.condition-result.v1", sessionId = current.Id,
                    version = current.Version.ToString(CultureInfo.InvariantCulture), position = LivePosition(point), matched, terms = evidence, executionOccurred = false };
            }
            int steps = 0;
            var slice=Stopwatch.StartNew();
            while (SliceAvailable(current,steps,slice))
            {
                linked.Token.ThrowIfCancellationRequested();
                if (!PrepareLiveEvent(current,linked.Token))
                {
                    var point = ReadOwnedLive(current,linked.Token); CheckLiveCurrent(linked.Token);
                    return ContinueData(current, point, steps, [], [], "NoLaterEvent");
                }
                var observation=AdvanceOwnedLive(current,linked.Token); steps++;
                if (requested!.Length==0) continue;
                var hits = new List<string>(); var evaluations = new List<object>();
                foreach (var breakpoint in requested!)
                {
                    var binding = breakpoint.Binding;
                    bool position = binding.GetProperty("phase").GetString() == observation.Phase.ToString() &&
                        (binding.GetProperty("delta").ValueKind == JsonValueKind.Null || binding.GetProperty("delta").GetInt32() == observation.Delta) &&
                        (binding.GetProperty("time").ValueKind == JsonValueKind.Null || binding.GetProperty("time").GetString() == observation.Time.ToString());
                    object[] evidence = []; bool matched = false;
                    if (position) evidence = EvaluateLiveTerms(breakpoint.Terms, observation, current.PreviousObservation, out matched);
                    if (matched) hits.Add(breakpoint.Id);
                    evaluations.Add(new { breakpointId = breakpoint.Id, matched, terms = evidence });
                }
                if (hits.Count != 0)
                {
                    var point = ReadOwnedLive(current,linked.Token); CheckLiveCurrent(linked.Token);
                    return ContinueData(current, point, steps, hits.ToArray(), evaluations.ToArray(), "BreakpointHit");
                }
            }
            if (current.History is not null)
            {
                var point=ReadOwnedLive(current,linked.Token); CheckLiveCurrent(linked.Token);
                return ContinueData(current,point,steps,[],[],"Yielded");
            }
            EndLive(current, "ResourceLimit", "LiveContinueLimit", true);
            throw ServiceWire.Error("LiveContinueLimit", "Finite continue exhausted1024 observations.", TraceOperationResult.ResourceLimit);
        }
        catch (Exception error) when (Known(error))
        {
            if (deadline.IsCancellationRequested && !cancellation.IsCancellationRequested && !current.Stop.IsCancellationRequested)
            {
                EndLive(current, "ResourceLimit", "LiveContinueDeadline", true);
                throw ServiceWire.Error("LiveContinueDeadline", "The complete condition operation exceeded its finite deadline.", TraceOperationResult.ResourceLimit);
            }
            var mapped = MapLive(error, current.Native);
            if (current.Terminal == null) EndLive(current,
                mapped.Outcome == TraceOperationResult.ResourceLimit ? "ResourceLimit" : current.Native.State == RuntimeSessionState.Failed ? "Failed" :
                current.Native.State == RuntimeSessionState.Canceled || mapped.Outcome == TraceOperationResult.Canceled ? "Canceled" : mapped.Outcome == TraceOperationResult.Stale ? "Stale" : "Failed", mapped.Code);
            throw mapped;
        }
    }
    private object ContinueData(LiveOwned current, RuntimeObservation point, int steps, string[] hits, object[] evaluations, string reason)
        => new { schema = "chdl.services.m26.continue-result.v1", session = LiveView(current, point, execution: steps > 0, steps: steps, matched: hits.Length > 0, disposition: reason),
            hitBreakpointIds = hits, evaluations, stopReason = reason };
}
