using System.Collections.ObjectModel;
using CSharpHDL.Model;

namespace CSharpHDL.Clocks;

public enum CompositionCounterVariant { Baseline, ProducerIncrement2, ConsumerIncrementPlus1 }

/// <summary>Finite actual-ID selectors and explicit environment/review intent.
/// Selections never establish that an equation, connection or crossing is safe.</summary>
public sealed class CompositionReview
{
    public CompositionReview(string id, string rationale, IReadOnlyDictionary<string, string> instances,
        IReadOnlyDictionary<string, string> roles, CdcFifoPattern fifo, string producerDomainId,
        string consumerDomainId, CompositionCounterVariant variant, IEnumerable<string> parseDefines,
        IEnumerable<CdcInputDomainAssumption> inputDomains)
    {
        ArgumentNullException.ThrowIfNull(instances); ArgumentNullException.ThrowIfNull(roles);
        ArgumentNullException.ThrowIfNull(fifo); ArgumentNullException.ThrowIfNull(parseDefines); ArgumentNullException.ThrowIfNull(inputDomains);
        if (id is not { Length: > 0 and <= 128 } || id.Any(char.IsControl) || string.IsNullOrWhiteSpace(rationale) || rationale.Length > 2048 || rationale.Any(char.IsControl) ||
            instances.Count != 5 || instances.Any(p => p.Key.Length > 32 || p.Value is not { Length: > 0 and <= 512 } || p.Value.Any(char.IsControl)) ||
            roles.Count > 64 || roles.Any(p => p.Key.Length > 64 || !CdcReviewedPattern.CanonicalId(p.Value)) ||
            !CdcReviewedPattern.CanonicalId(producerDomainId) || !CdcReviewedPattern.CanonicalId(consumerDomainId) || !Enum.IsDefined(variant))
            throw new ArgumentException("Finite actual instance/storage/domain selectors and review rationale required.");
        var defines = parseDefines.Take(17).ToArray(); var assumptions = inputDomains.Take(3).ToArray();
        if (defines.Length > 16 || defines.Any(v => string.IsNullOrEmpty(v) || v.Length > 128 || v.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_')) || defines.Distinct(StringComparer.Ordinal).Count() != defines.Length ||
            assumptions.Length != 2 || assumptions.Any(a => a is null || !CdcReviewedPattern.CanonicalId(a.StorageId) || !CdcReviewedPattern.CanonicalId(a.DomainId) || string.IsNullOrWhiteSpace(a.Rationale) || a.Rationale.Length > 2048 || a.Rationale.Any(char.IsControl)))
            throw new ArgumentException("Finite explicit defines and exactly two reviewed enable-input domain assumptions required.");
        Id = id; Rationale = rationale; Fifo = fifo; ProducerDomainId = producerDomainId; ConsumerDomainId = consumerDomainId; Variant = variant;
        Instances = new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(instances, StringComparer.Ordinal));
        Roles = new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(roles, StringComparer.Ordinal));
        ParseDefines = Array.AsReadOnly(defines.Order(StringComparer.Ordinal).ToArray()); InputDomains = Array.AsReadOnly(assumptions);
    }
    public string Id { get; }
    public string Rationale { get; }
    public IReadOnlyDictionary<string, string> Instances { get; }
    public IReadOnlyDictionary<string, string> Roles { get; }
    public CdcFifoPattern Fifo { get; }
    public string ProducerDomainId { get; }
    public string ConsumerDomainId { get; }
    public CompositionCounterVariant Variant { get; }
    public IReadOnlyList<string> ParseDefines { get; }
    public IReadOnlyList<CdcInputDomainAssumption> InputDomains { get; }
}

public sealed record CompositionEquationFact(string Role, string TargetStorageId, string ProcessId,
    IReadOnlyList<string> StatementIds, IReadOnlyList<string> ExpressionIds, IrSource Source);

/// <summary>Logical composition evidence only. Source binding is to the complete
/// caller's current catalog; the caller retains actual compiler-proof authority.</summary>
public sealed class CompositionReport
{
    internal CompositionReport(string content, string configuration, string source, string defines, string review,
        string identity, IReadOnlyDictionary<string, string> canonical, IReadOnlyDictionary<string, CdcDomain> domains,
        IEnumerable<CdcFinding> findings, IEnumerable<CdcCrossing> crossings, IEnumerable<CompositionEquationFact> equations,
        int statements, int expressions, int locals, int processes, int producerIncrement, int consumerIncrement)
    {
        ContentHash = content; ConfigurationHash = configuration; SourceCatalogHash = source; DefinesHash = defines; ReviewedBindingsHash = review; AnalysisIdentity = identity;
        CanonicalStorageIds = new ReadOnlyDictionary<string, string>(canonical.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal));
        Domains = new ReadOnlyDictionary<string, CdcDomain>(domains.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal));
        Findings = Array.AsReadOnly(findings.ToArray()); Crossings = Array.AsReadOnly(crossings.ToArray()); Equations = Array.AsReadOnly(equations.ToArray());
        AccountedStatements = statements; AccountedExpressions = expressions; AccountedLocals = locals; AccountedProcesses = processes; ProducerIncrement = producerIncrement; ConsumerIncrement = consumerIncrement;
    }
    public string Schema => "chdl.clocks.m32.composition-report.v1";
    public string StructuralStatus => Findings.Count == 0 ? "Passed" : "Failed";
    public string PhysicalStatus => "NotEvaluated";
    public string InputAuthority => "ExactCanonicalDescriptorAndCompleteCallerCurrentSourceCatalog";
    public string NativeProfile => "m31-v1";
    public string ContentHash { get; }
    public string ConfigurationHash { get; }
    public string SourceCatalogHash { get; }
    public string DefinesHash { get; }
    public string ReviewedBindingsHash { get; }
    public string AnalysisIdentity { get; }
    public IReadOnlyDictionary<string, string> CanonicalStorageIds { get; }
    public IReadOnlyDictionary<string, CdcDomain> Domains { get; }
    public IReadOnlyList<CdcFinding> Findings { get; }
    public IReadOnlyList<CdcCrossing> Crossings { get; }
    public IReadOnlyList<CompositionEquationFact> Equations { get; }
    public int AccountedStatements { get; }
    public int AccountedExpressions { get; }
    public int AccountedLocals { get; }
    public int AccountedProcesses { get; }
    public int ProducerIncrement { get; }
    public int ConsumerIncrement { get; }
}
