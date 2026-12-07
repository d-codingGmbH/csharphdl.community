using System.Text.Json;
using CSharpHDL.Traces;

namespace CSharpHDL.Services;

public sealed class ServiceContractException : Exception
{
    public ServiceContractException(string code, string message,
        TraceOperationResult outcome = TraceOperationResult.InvalidRequest) : base(message)
    { Code = code; Outcome = outcome; }
    public string Code { get; }
    public TraceOperationResult Outcome { get; }
}

public sealed record ServiceRequest(string RequestId, string Operation, string ResourceId,
    string? ExpectedContextId, JsonElement Parameters);

public sealed record ServiceLimits(int MaxRequestBytes = 65536, int MaxResponseBytes = 262144,
    int MaxRecords = 256, int MaxSignals = 32, int MaxCursorBytes = 4096,
    int MaxReadBytes = 16777216, int MaxCacheBytes = 33554432);

/// <summary>Declared identities only; parsing these values grants no registration or run authority.</summary>
public sealed record ServiceIdentity(string ProjectId, string ResourceId, string ConfigurationHash,
    string ModelId, string ContentHash, string SourceCatalogHash, string SourceHash,
    string SourceGeneration, string? RunId, string? AttemptId, string? TraceHash,
    string? MapHash, string GeometryHash);

public sealed record ServiceContext(string ProfileId, ServiceIdentity Identity, string SourceMode,
    IReadOnlyList<string> Capabilities, ServiceLimits Limits)
{
    public string ContextId => ServiceWire.ContextId(this);
}

public sealed record ServiceSample(string Ordinal, TraceTime Time, string ClockDomainId,
    string ClockId, int Delta, string Phase, string InstanceId, string SignalId,
    string TypeId, TraceValue Value, TraceSourceSpan Source);

public sealed record ServiceEnumMember(string Name, string Encoding, TraceSourceSpan Source);
public sealed record ServiceEnumType(string TypeId, int Width, bool Signed,
    TraceSourceSpan Declaration, IReadOnlyList<ServiceEnumMember> Members);
