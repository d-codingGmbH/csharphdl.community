using System.Text.Json;
using CSharpHDL.Protocol;
using CSharpHDL.Traces;

namespace CSharpHDL.Services;

/// <summary>Read-only retained positions. Sessions confer no live execution or test-goal authority.</summary>
public sealed class ServiceRecordedDebug
{
    private sealed record Session(string ContextId, DateTimeOffset ExpiresAt, ServiceTraceRecord Position);
    private readonly ServiceTraceIndex index;
    private readonly TimeProvider clock;
    private readonly ServiceResource traceResource;
    private readonly Dictionary<string, Session> sessions = new(StringComparer.Ordinal);
    private readonly object gate = new();
    private const int MaxSessions = 16;
    private readonly int lifetimeSeconds;
    private readonly TimeSpan lifetime;

    public ServiceRecordedDebug(ServiceTraceIndex index, TimeProvider? clock = null, int sessionLifetimeSeconds = 1800)
    {
        ServiceWire.Require(sessionLifetimeSeconds is >= 1 and <= 1800, "DebugSessionLifetime", "Recorded session lifetime must be 1..1800 seconds.");
        lifetimeSeconds = sessionLifetimeSeconds; lifetime = TimeSpan.FromSeconds(sessionLifetimeSeconds);
        this.index = index; this.clock = clock ?? TimeProvider.System;
        traceResource = index.CreateResource();
        string baseProfile = index.Header.IsWide ? "wide-recorded-v1" : "m24-recorded-v1";
        string profile = lifetimeSeconds == 1800 ? baseProfile : baseProfile + "-ttl-" + lifetimeSeconds;
        string geometry = CanonicalJson.Hash(JsonSerializer.SerializeToElement(new
            { profile = baseProfile, indexIdentity = index.IndexIdentity, traceContextId = index.Context.ContextId, parentGeometry = index.Context.Identity.GeometryHash }));
        if (lifetimeSeconds != 1800) geometry = CanonicalJson.Hash(JsonSerializer.SerializeToElement(new
            { profile, defaultGeometry = geometry, sessionLifetimeSeconds = lifetimeSeconds }));
        var identity = index.Context.Identity with
        {
            ResourceId = index.Context.Identity.ResourceId + "-recorded",
            GeometryHash = geometry
        };
        Context = ServiceWire.ParseContext(ServiceWire.ContextJson(new(profile, identity, "historical",
            new[] { "debug.open", "debug.select", "debug.inspect", "debug.close" }, index.Context.Limits)));
    }
    public ServiceContext Context { get; }
    private static string Text(JsonElement value, string name) => value.GetProperty(name).GetString()!;
    private static void Need(bool condition, string code, string message, TraceOperationResult outcome = TraceOperationResult.InvalidRequest)
        => ServiceWire.Require(condition, code, message, outcome);
    private ServiceContext Current(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var current = traceResource.CurrentWithCancellation?.Invoke(cancellation) ?? traceResource.Current?.Invoke() ?? traceResource.Context;
        Need(current.ContextId == index.Context.ContextId, "StaleRecordedContext", "Underlying retained trace context changed.", TraceOperationResult.Stale);
        return Context;
    }
    public ServiceResource CreateResource()
    {
        ServiceResult Handle(string operation, ServiceRequest request, ServiceContext context, CancellationToken token)
        {
            lock (gate)
            {
                token.ThrowIfCancellationRequested();
                Need(context.ContextId == Context.ContextId, "ForeignRecordedContext", "Session operation belongs to another recorded resource.", TraceOperationResult.ForeignContext);
                return operation switch
                {
                    "debug.open" => Open(request.Parameters, token), "debug.select" => Select(request.Parameters, token),
                    "debug.inspect" => Inspect(request.Parameters, token), "debug.close" => Close(request.Parameters, token),
                    _ => throw new ServiceContractException("UnavailableCapability", "Unsupported recorded operation.", TraceOperationResult.Unsupported)
                };
            }
        }
        return new(Context, Context.Capabilities.ToDictionary(operation => operation,
            operation => (ServiceHandler)((request, context, token) => Handle(operation, request, context, token)), StringComparer.Ordinal),
            currentWithCancellation: Current);
    }
    private Session Get(string id, CancellationToken token)
    {
        Need(sessions.TryGetValue(id, out var session), "UnknownDebugSession", "Recorded session is unknown or closed.", TraceOperationResult.NotFound);
        Need(session!.ContextId == Context.ContextId, "StaleDebugSession", "Recorded session context is stale.", TraceOperationResult.Stale);
        if (clock.GetUtcNow() >= session.ExpiresAt)
        {
            token.ThrowIfCancellationRequested(); sessions.Remove(id);
            throw new ServiceContractException("ExpiredDebugSession", "Recorded session reached its declared lifetime.", TraceOperationResult.Stale);
        }
        return session;
    }
    private ServiceTraceRecord Position(JsonElement parameters, CancellationToken token)
    {
        var record = index.ReadOrdinal(Text(parameters, "ordinal"), token); var sample = record.Sample;
        Need(Text(sample, "instanceId") == Text(parameters, "instanceId") && Text(sample, "clockDomainId") == Text(parameters, "clockDomainId") &&
            Text(sample, "clockId") == Text(parameters, "clockId"), "RecordedCoordinate", "Exact ordinal, concrete instance and clock coordinates must agree.");
        return record;
    }
    private ServiceResult Positioned(string id, ServiceTraceRecord record) => new(new
    {
        sessionId = id, position = record.Sample, canonicalCellId = record.CanonicalCellId, enumLabel = record.EnumLabel,
        recorded = true, executionOccurred = false, sourceMode = "historical",
        limits = new { maxSessions = MaxSessions, sessionLifetimeSeconds = lifetimeSeconds, maxSignals = Context.Limits.MaxSignals, maxRecords = Context.Limits.MaxRecords }
    });
    private ServiceResult Open(JsonElement parameters, CancellationToken token)
    {
        var position = Position(parameters, token); DateTimeOffset now = clock.GetUtcNow();
        token.ThrowIfCancellationRequested();
        foreach (string expired in sessions.Where(p => p.Value.ExpiresAt <= now).Select(p => p.Key).ToArray()) sessions.Remove(expired);
        Need(sessions.Count < MaxSessions, "DebugSessionLimit", "At most 16 recorded sessions may remain open.", TraceOperationResult.ResourceLimit);
        string id = Guid.NewGuid().ToString("N"); token.ThrowIfCancellationRequested();
        sessions.Add(id, new(Context.ContextId, now + lifetime, position)); return Positioned(id, position);
    }
    private ServiceResult Select(JsonElement parameters, CancellationToken token)
    {
        string id = Text(parameters, "sessionId"); var session = Get(id, token); var position = Position(parameters, token);
        token.ThrowIfCancellationRequested(); sessions[id] = session with { Position = position }; return Positioned(id, position);
    }
    private ServiceResult Inspect(JsonElement parameters, CancellationToken token)
    {
        string id = Text(parameters, "sessionId"); var session = Get(id, token);
        var position = index.ReadOrdinal(Text(session.Position.Sample, "ordinal"), token); var sample = position.Sample;
        string instance = Text(sample, "instanceId"), domain = Text(sample, "clockDomainId"), clockId = Text(sample, "clockId");
        string[] ids = parameters.GetProperty("signalIds").EnumerateArray().Select(v => v.GetString()!).ToArray();
        Need(ids.Length is > 0 && ids.Length <= Context.Limits.MaxSignals && ids.Distinct(StringComparer.Ordinal).Count() == ids.Length,
            "InspectSignals", "Inspection requires bounded unique signal IDs.", TraceOperationResult.ResourceLimit);
        foreach (string signalId in ids)
        {
            Need(index.Header.SignalIndices.TryGetValue(signalId, out int n), "UnknownSignal", "Inspection signal is not captured.", TraceOperationResult.NotCaptured);
            var declaration = index.Header.Signals[n];
            Need(declaration.InstanceId == instance && declaration.ClockDomainId == domain && declaration.ClockId == clockId,
                "RecordedCoordinate", "Inspection signals must belong to the selected concrete instance and exact clock.");
        }
        string time = Text(sample, "time"), phase = Text(sample, "phase"); int delta = sample.GetProperty("delta").GetInt32();
        int? bitOffset = parameters.TryGetProperty("bitOffset", out var offset) ? offset.GetInt32() : null;
        int? bitCount = parameters.TryGetProperty("bitCount", out var count) ? count.GetInt32() : null;
        var window = index.Query(new(time, time, ids, Context.Limits.MaxRecords, InstanceId: instance, ClockDomainId: domain,
            Phase: phase, BitOffset: bitOffset, BitCount: bitCount), token);
        Need(window.SelectionComplete && !window.HasMore && window.Cursor == null, "IncompleteRecordedPhase", "Complete phase inspection exceeds its bounded profile.", TraceOperationResult.ResourceLimit);
        var groups = window.Records.Where(r => r.Sample.GetProperty("delta").GetInt32() == delta)
            .GroupBy(r => Text(r.Sample, "signalId"), StringComparer.Ordinal);
        var values = new Dictionary<string, ServiceTraceRecord>(StringComparer.Ordinal);
        foreach (var group in groups)
        {
            if (!index.Header.IsWide) values.Add(group.Key, group.Last());
            else if (group.Key == Text(sample, "signalId"))
            {
                var exact = group.SingleOrDefault(r => Text(r.Sample, "ordinal") == Text(sample, "ordinal"));
                if (exact != null) values.Add(group.Key, exact);
            }
            else
            {
                Need(group.Count() == 1, "AmbiguousRecordedPhase", "Peer signal has multiple values at this exact recorded coordinate.", TraceOperationResult.Incomplete);
                values.Add(group.Key, group.First());
            }
        }
        string[] missing = ids.Where(signalId => !values.ContainsKey(signalId)).ToArray(); token.ThrowIfCancellationRequested();
        return new(new { sessionId = id, position = sample, values = ids.Where(values.ContainsKey).Select(signalId => values[signalId]).ToArray(), missingSignalIds = missing,
            recorded = true, executionOccurred = false, sourceMode = "historical" }, missing.Length == 0 ? TraceOperationResult.Succeeded : TraceOperationResult.NotCaptured);
    }
    private ServiceResult Close(JsonElement parameters, CancellationToken token)
    {
        string id = Text(parameters, "sessionId"); _ = Get(id, token); token.ThrowIfCancellationRequested(); sessions.Remove(id);
        return new(new { sessionId = id, closed = true, recorded = true, executionOccurred = false, sourceMode = "historical" });
    }
}
