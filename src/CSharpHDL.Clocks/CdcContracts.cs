using System.Collections.ObjectModel;
using CSharpHDL.Model;

namespace CSharpHDL.Clocks;

public sealed class CdcInspectionException(string code, string message) : Exception(message)
{ public string Code { get; } = code; }

/// <summary>Reviewed role selectors are intent data, never proof of a recognized graph.</summary>
public abstract class CdcReviewedPattern
{
    protected CdcReviewedPattern(string id, string rationale, string sourceDomainId, string destinationDomainId,
        IReadOnlyDictionary<string, IReadOnlyList<string>> roles)
    {
        ArgumentNullException.ThrowIfNull(roles);
        if (id is not { Length: > 0 and <= 128 } || id.Any(char.IsControl) || string.IsNullOrWhiteSpace(rationale) || rationale.Length > 2048 || rationale.Any(char.IsControl) || roles.Count > 32 || !CanonicalId(sourceDomainId) || !CanonicalId(destinationDomainId))
            throw new ArgumentException("A bounded pattern identity, review rationale and finite role map are required.");
        Id = id; Rationale = rationale; SourceDomainId = sourceDomainId; DestinationDomainId = destinationDomainId;
        var copy = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var pair in roles)
        {
            if (pair.Key is null || pair.Key.Length > 64 || pair.Value is null || pair.Value.Count is < 1 or > 64 || pair.Value.Any(v => !CanonicalId(v))) throw new ArgumentException("Pattern roles require bounded nonempty canonical selections.");
            copy.Add(pair.Key, Array.AsReadOnly(pair.Value.ToArray()));
        }
        Roles = new ReadOnlyDictionary<string, IReadOnlyList<string>>(copy);
    }
    public string Id { get; }
    public string Rationale { get; }
    public string SourceDomainId { get; }
    public string DestinationDomainId { get; }
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Roles { get; }
    internal static bool CanonicalId(string? value) => value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}

/// <summary>Roles: sourceValue, chain, value, sourceRegistered, destinationValue, sourceReady, destinationReady.</summary>
public sealed class CdcLevelPattern(string id, string rationale, string sourceDomainId, string destinationDomainId,
    IReadOnlyDictionary<string, IReadOnlyList<string>> roles) : CdcReviewedPattern(id, rationale, sourceDomainId, destinationDomainId, roles);

/// <summary>Source domain is writer; destination domain is reader. All 22 role keys are required.</summary>
public sealed class CdcFifoPattern : CdcReviewedPattern
{
    public CdcFifoPattern(string id, string rationale, string writeDomainId, string readDomainId, int depth, int width, int stages,
        IReadOnlyDictionary<string, IReadOnlyList<string>> roles) : base(id, rationale, writeDomainId, readDomainId, roles)
    { Depth = depth; Width = width; Stages = stages; }
    public int Depth { get; }
    public int Width { get; }
    public int Stages { get; }
}

public sealed class CdcReviewedPatterns
{
    public CdcReviewedPatterns(IEnumerable<CdcLevelPattern>? level = null, IEnumerable<CdcFifoPattern>? fifo = null)
    {
        Level = Array.AsReadOnly((level ?? []).Take(33).ToArray()); Fifo = Array.AsReadOnly((fifo ?? []).Take(33).ToArray());
        if (Level.Count + Fifo.Count > 32 || Level.Any(p => p is null) || Fifo.Any(p => p is null)) throw new ArgumentException("The finite profile admits at most 32 nonnull reviewed patterns.");
    }
    public IReadOnlyList<CdcLevelPattern> Level { get; }
    public IReadOnlyList<CdcFifoPattern> Fifo { get; }
}

/// <summary>Explicit environment assumption; this does not claim measured synchronous I/O timing.</summary>
public sealed record CdcInputDomainAssumption(string StorageId, string DomainId, string Rationale);

public sealed class CdcDomain
{
    internal CdcDomain(MultiClockDomain domain, IReadOnlyDictionary<string, string> canonical)
    {
        Id = domain.Id; Instance = domain.Instance; Key = domain.Key; Source = domain.Source;
        ClockId = canonical[domain.ClockId]; ResetRequestId = canonical[domain.ResetRequestId]; EffectiveResetId = canonical[domain.EffectiveResetId];
        ReleaseRegisters = Array.AsReadOnly(domain.ReleaseRegisters.Select(id => canonical[id]).ToArray());
    }
    public string Id { get; }
    public string Instance { get; }
    public string Key { get; }
    public string ClockId { get; }
    public string ResetRequestId { get; }
    public string EffectiveResetId { get; }
    public IReadOnlyList<string> ReleaseRegisters { get; }
    public IrSource Source { get; }
}

public sealed class CdcFinding
{
    internal CdcFinding(string code, string message, string disposition = "Unsafe", string? sourceDomainId = null,
        string? destinationDomainId = null, string? sourceStorageId = null, string? targetStorageId = null,
        IrSource? source = null, IrSource? targetSource = null, string? readerProcessId = null)
    { Code = code; Message = message; Disposition = disposition; SourceDomainId = sourceDomainId; DestinationDomainId = destinationDomainId; SourceStorageId = sourceStorageId; TargetStorageId = targetStorageId; Source = source; TargetSource = targetSource; ReaderProcessId = readerProcessId; }
    public string Code { get; }
    public string Message { get; }
    public string Disposition { get; }
    public string? SourceDomainId { get; }
    public string? DestinationDomainId { get; }
    public string? SourceStorageId { get; }
    public string? TargetStorageId { get; }
    public IrSource? Source { get; }
    public IrSource? TargetSource { get; }
    public string? ReaderProcessId { get; }
}

public sealed class CdcCrossing
{
    internal CdcCrossing(string sourceStorageId, string targetStorageId, string sourceDomainId, string destinationDomainId,
        IrSource source, IrSource targetSource, string readerProcessId, string targetNextId,
        string classification, string? patternId, string? rationale)
    { SourceStorageId = sourceStorageId; TargetStorageId = targetStorageId; SourceDomainId = sourceDomainId; DestinationDomainId = destinationDomainId; Source = source; TargetSource = targetSource; ReaderProcessId = readerProcessId; TargetNextId = targetNextId; Classification = classification; PatternId = patternId; Rationale = rationale; }
    public string SourceStorageId { get; }
    public string TargetStorageId { get; }
    public string SourceDomainId { get; }
    public string DestinationDomainId { get; }
    public IrSource Source { get; }
    public IrSource TargetSource { get; }
    public string ReaderProcessId { get; }
    public string TargetNextId { get; }
    public string Classification { get; }
    public string? PatternId { get; }
    public string? Rationale { get; }
}

/// <summary>Only a complete independent graph match can construct these facts.</summary>
public sealed class CdcPatternFact
{
    internal CdcPatternFact(string patternId, string kind, string sourceDomainId, string destinationDomainId,
        string sourceStorageId, IEnumerable<string> stageRegisterIds, int width, string rationale)
    { PatternId = patternId; Kind = kind; SourceDomainId = sourceDomainId; DestinationDomainId = destinationDomainId; SourceStorageId = sourceStorageId; StageRegisterIds = Array.AsReadOnly(stageRegisterIds.ToArray()); Width = width; Rationale = rationale; }
    public string PatternId { get; }
    public string Kind { get; }
    public string SourceDomainId { get; }
    public string DestinationDomainId { get; }
    public string SourceStorageId { get; }
    public IReadOnlyList<string> StageRegisterIds { get; }
    public string TargetStorageId => StageRegisterIds[0];
    public int Width { get; }
    public int Stages => StageRegisterIds.Count;
    public string Rationale { get; }
}

public sealed class CdcReport
{
    internal CdcReport(HardwareModel model, string contentHash, string sourceCatalogHash,
        IReadOnlyDictionary<string, string> canonicalStorageIds, IReadOnlyDictionary<string, string> registerDomains,
        IReadOnlyDictionary<string, CdcDomain> domains, IEnumerable<CdcFinding> findings,
        IEnumerable<CdcCrossing> crossings, IEnumerable<CdcPatternFact> facts,
        IEnumerable<CdcInputDomainAssumption> assumptions, string assumptionsHash, string reviewedBindingsHash, string analysisIdentity, bool large)
    {
        Model = model; ContentHash = contentHash; SourceCatalogHash = sourceCatalogHash;
        CanonicalStorageIds = new ReadOnlyDictionary<string, string>(canonicalStorageIds.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal));
        RegisterDomains = new ReadOnlyDictionary<string, string>(registerDomains.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal));
        Domains = new ReadOnlyDictionary<string, CdcDomain>(domains.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal)); Findings = Array.AsReadOnly(findings.ToArray());
        Crossings = Array.AsReadOnly(crossings.ToArray()); PatternFacts = Array.AsReadOnly(facts.ToArray());
        StructuralStatus = Findings.Any(f => f.Disposition == "Unsupported") ? "Unsupported" : Findings.Count != 0 ? "Failed" : "Passed";
        InputDomainAssumptions = Array.AsReadOnly(assumptions.ToArray()); AssumptionsHash = assumptionsHash; ReviewedBindingsHash = reviewedBindingsHash; AnalysisIdentity = analysisIdentity;
        LargeLogicalAnalysis = large;
    }
    internal bool LargeLogicalAnalysis { get; }
    public string Schema => LargeLogicalAnalysis ? "chdl.clocks.logical-cdc-report.v2" : "chdl.clocks.m30.cdc-report.v1";
    public HardwareModel Model { get; }
    public string ContentHash { get; }
    public string SourceCatalogHash { get; }
    public string StructuralStatus { get; }
    public string PhysicalStatus => "NotEvaluated";
    public IReadOnlyDictionary<string, string> CanonicalStorageIds { get; }
    public IReadOnlyDictionary<string, string> RegisterDomains { get; }
    public IReadOnlyDictionary<string, CdcDomain> Domains { get; }
    public IReadOnlyList<CdcFinding> Findings { get; }
    public IReadOnlyList<CdcCrossing> Crossings { get; }
    public IReadOnlyList<CdcPatternFact> PatternFacts { get; }
    public IReadOnlyList<CdcInputDomainAssumption> InputDomainAssumptions { get; }
    public string AssumptionsHash { get; }
    public string ReviewedBindingsHash { get; }
    public string AnalysisIdentity { get; }
}
