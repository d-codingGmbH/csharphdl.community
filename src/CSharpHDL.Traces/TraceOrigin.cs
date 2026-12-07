using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using CSharpHDL.Protocol;

[assembly: InternalsVisibleTo("CSharpHDL.Traces.Runner")]

namespace CSharpHDL.Traces;

public sealed record TraceRunKey
{
    public TraceRunKey(Guid runId, Guid attemptId, string requestIdentity)
    {
        if (runId == Guid.Empty || attemptId == Guid.Empty || !TraceWire.IsHash(requestIdentity)) throw new TraceContractException("RunIdentity", "Exact nonempty owned run/attempt/request required.");
        RunId = runId; AttemptId = attemptId; RequestIdentity = requestIdentity;
    }
    public Guid RunId { get; }
    public Guid AttemptId { get; }
    public string RequestIdentity { get; }
}

/// <summary>Trusted host adapter boundary, never selected or constructed by serialized clients.</summary>
public interface ITraceOriginAuthority
{
    TraceOrigin Read(TraceRunKey key, JsonElement capturePolicy, CancellationToken cancellationToken = default);
    TraceDocument BuildCurrentMap(TraceOrigin origin, CancellationToken cancellationToken = default);
}

/// <summary>Immutable origin token minted by the actual owned terminal adapter; JSON parsing cannot mint it.</summary>
public sealed class TraceOrigin
{
    internal TraceOrigin(Guid ownerId, TraceRunKey key, JsonElement identity, JsonElement result, JsonElement inputs,
        string publicationIdentity, DateTimeOffset createdUtc, DateTimeOffset expiresUtc)
    {
        OwnerId = ownerId; Key = key; Identity = identity.Clone(); OriginalResult = result.Clone(); OriginalInputs = inputs.Clone();
        PublicationIdentity = publicationIdentity; CreatedUtc = createdUtc; ExpiresUtc = expiresUtc;
    }
    public Guid OwnerId { get; }
    public TraceRunKey Key { get; }
    public JsonElement Identity { get; }
    public JsonElement OriginalResult { get; }
    public JsonElement OriginalInputs { get; }
    public string PublicationIdentity { get; }
    public DateTimeOffset CreatedUtc { get; }
    public DateTimeOffset ExpiresUtc { get; }
}

/// <summary>Only an admitted producer can stage publication. An arbitrary parsed archive is insufficient.</summary>
public sealed class TracePublication
{
    internal TracePublication(TraceOrigin origin, TraceDocument archive, TraceDocument map, JsonElement capturePolicy)
    { Origin = origin; Archive = archive; Map = map; CapturePolicy = capturePolicy.Clone(); }
    public TraceOrigin Origin { get; }
    public TraceDocument Archive { get; }
    public TraceDocument Map { get; }
    public JsonElement CapturePolicy { get; }
}

public static class TraceMapIdentity
{
    /// <summary>Semantic map only; complete document/receipt hashes additionally bind run/tool/publication context.</summary>
    public static string SemanticHash(TraceDocument map)
    {
        if (map.Schema != "chdl.trace.map.v1") throw new TraceContractException("Schema", "A verified-shape map is required.");
        return CanonicalJson.Hash(CanonicalJson.Parse(JsonSerializer.Serialize(new { sources = map.Data.GetProperty("sources"), instances = map.Data.GetProperty("instances"), signals = map.Data.GetProperty("signals") })));
    }
}
