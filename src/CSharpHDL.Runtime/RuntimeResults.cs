using CSharpHDL.Model;

namespace CSharpHDL.Runtime;

/// <summary>Shared immutable native identity/catalog data; never a guessed checkout or trace format.</summary>
public sealed class RuntimeModelIdentity
{
    internal RuntimeModelIdentity(string modelId, string contentHash, IrProfile profile, RuntimeSourceMode sourceMode,
        IEnumerable<IrProcess>? processes = null, IEnumerable<IrSourceFile>? sources = null, IEnumerable<IrInstance>? instances = null,
        IEnumerable<RuntimeClockDomain>? clockDomains = null, bool hasLargeResolution = false)
    {
        ModelId = modelId; ContentHash = contentHash; Profile = profile; SourceMode = sourceMode; HasLargeResolution = hasLargeResolution;
        Processes = Array.AsReadOnly((processes ?? []).OrderBy(p => p.Id, StringComparer.Ordinal).ToArray());
        Sources = Array.AsReadOnly((sources ?? []).OrderBy(s => s.Path, StringComparer.Ordinal).ToArray());
        Instances = Array.AsReadOnly((instances ?? []).OrderBy(i => i.Id, StringComparer.Ordinal).ToArray());
        ClockDomains = Array.AsReadOnly((clockDomains ?? []).OrderBy(d => d.Id, StringComparer.Ordinal).ToArray());
        ClockIds = Array.AsReadOnly(ClockDomains.Select(d => d.ClockId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray());
    }
    public string ModelId { get; }
    public string ContentHash { get; }
    public IrProfile Profile { get; }
    public RuntimeSourceMode SourceMode { get; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasLargeResolution { get; }
    internal int MaxBoundarySamples => HasLargeResolution ? ResolvedLogicModelMetadata.LargeBoundaries : ResolvedLogicModelMetadata.ReferenceBoundaries;
    public IReadOnlyList<IrProcess> Processes { get; }
    public IReadOnlyList<IrSourceFile> Sources { get; }
    public IReadOnlyList<IrInstance> Instances { get; }
    public IReadOnlyList<RuntimeClockDomain> ClockDomains { get; }
    public IReadOnlyList<string> ClockIds { get; }
}

/// <summary>An atomic data-only session read; success requires explicit completed lifecycle.</summary>
public sealed class RuntimeSessionResult
{
    internal RuntimeSessionResult(RuntimeModelIdentity identity, RuntimeSessionState state, RuntimeTime time, RuntimePhase? phase,
        IReadOnlyList<RuntimeObservation> observations, RuntimeDiagnostic? failure)
    { Identity = identity; State = state; Time = time; Phase = phase; Observations = observations; Failure = failure; }
    public RuntimeModelIdentity Identity { get; }
    public RuntimeSessionState State { get; }
    public RuntimeTime Time { get; }
    public RuntimePhase? Phase { get; }
    public IReadOnlyList<RuntimeObservation> Observations { get; }
    public RuntimeDiagnostic? Failure { get; }
    public bool IsSuccessful => State == RuntimeSessionState.Completed && Failure is null;
    public bool IsTerminal => State is RuntimeSessionState.Completed or RuntimeSessionState.Failed or RuntimeSessionState.Canceled or RuntimeSessionState.Disposed;
}
