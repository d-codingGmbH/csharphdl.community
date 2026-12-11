using System.Collections.ObjectModel;
using CSharpHDL.ManagedKernels;
using CSharpHDL.Model;
using CSharpHDL.Runtime;

namespace CSharpHDL.Verification;

public sealed class FifoVerificationException : Exception
{
    public FifoVerificationException(string code, string message, int? edge = null) : base(message) { Code = code; Edge = edge; }
    public string Code { get; }
    public int? Edge { get; }
}
public sealed record FifoVerificationOffer(string Reset, string Flush, string Abort, string InputValid, string InputData, string OutputReady);
public sealed record FifoVerificationPorts(string InputReady, string OutputValid, string? OutputData);
public sealed record FifoVerificationExpectedRow(int Edge, IReadOnlyList<byte> QueueBefore, IReadOnlyList<byte> QueueAfter,
    FifoVerificationPorts PortsBefore, FifoVerificationPorts PortsAfter, bool AcceptedPush, bool AcceptedPop, string? OutputTransfer, string? Clear);
public sealed record FifoVerificationFinding(string PropertyId, int Edge, string Phase, string StorageId,
    string ExpectedBits, string ActualBits, IrSource Source);
public sealed record FifoVerificationRow(int Edge, FifoVerificationExpectedRow Expected, RuntimeObservation? Before,
    RuntimeObservation? After, bool? ActualPush, bool? ActualPop, IReadOnlyList<FifoVerificationFinding> Findings, IReadOnlyList<string> CoverIds);

public sealed class FifoVerificationStimulus
{
    internal FifoVerificationStimulus(FifoVerificationOffer[] offers, FifoVerificationExpectedRow[] rows, uint[] seeds, uint? seed, bool eligible)
    {
        Offers = Array.AsReadOnly(offers); ExpectedRows = Array.AsReadOnly(rows); OrderedSeeds = Array.AsReadOnly(seeds);
        Seed = seed; CoverageEligible = eligible;
        Identity = FifoContract.Hash(new { offers, seeds, seed, eligible }); GoalIdentity = FifoContract.Hash(rows);
    }
    public IReadOnlyList<FifoVerificationOffer> Offers { get; }
    public IReadOnlyList<FifoVerificationExpectedRow> ExpectedRows { get; }
    public IReadOnlyList<uint> OrderedSeeds { get; }
    public uint? Seed { get; }
    public bool CoverageEligible { get; }
    public string Identity { get; }
    public string GoalIdentity { get; }
}

public sealed class FifoVerificationBinding
{
    internal FifoVerificationBinding(LoadedModel model, Dictionary<string, IrStorage> roles, FifoVerificationGeometry geometry)
    {
        Model = model; Roles = new ReadOnlyDictionary<string, IrStorage>(roles); Geometry = geometry;
        SourceIdentity = FifoContract.Hash(new { model.Model.Sources, roles = roles.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => new
            { role = p.Key, p.Value.Id, canonicalId = model.Bindings[p.Value.Id].CanonicalId, p.Value.Type, p.Value.Source }) });
        Identity = FifoContract.Hash(new { model.ModelId, model.ContentHash, model.SourceMode, model.Limits, SourceIdentity, FifoContract.CheckIdentity });
    }
    public LoadedModel Model { get; }
    public FifoVerificationGeometry Geometry { get; }
    public IReadOnlyDictionary<string, IrStorage> Roles { get; }
    public string SourceIdentity { get; }
    public string Identity { get; }
    public string CheckIdentity => FifoContract.CheckIdentity;
    public string ContractHash => FifoContract.ContractHash;
}

public sealed class FifoVerificationResult
{
    internal FifoVerificationResult(string run, FifoVerificationBinding binding, FifoVerificationStimulus stimulus, string context,
        string status, string runtimeState, bool opened, bool runtimeSuccessful, RuntimeDiagnostic? failure,
        KernelExecutionEvidence? evidence, FifoVerificationFinding? first, FifoVerificationFinding? assumption,
        IEnumerable<FifoVerificationRow> rows, IEnumerable<RuntimeObservation> observations, FifoVerificationCoverage coverage)
    {
        RunId = run; BindingIdentity = binding.Identity; StimulusIdentity = stimulus.Identity; CheckIdentity = binding.CheckIdentity;
        ModelId = binding.Model.ModelId; ContentHash = binding.Model.ContentHash; SourceIdentity = binding.SourceIdentity; SourceMode = binding.Model.SourceMode.ToString();
        ContextIdentity = context; Status = status; RuntimeState = runtimeState; SessionOpened = opened; RuntimeSuccessful = runtimeSuccessful;
        RuntimeFailure = failure; ExecutionEvidence = evidence; FirstFailure = first; AssumptionFailure = assumption;
        Rows = Array.AsReadOnly(rows.ToArray()); Observations = Array.AsReadOnly(observations.ToArray()); Coverage = coverage;
        Identity = FifoContract.Hash(new { run, BindingIdentity, StimulusIdentity, CheckIdentity, context, status, runtimeState,
            runtimeSuccessful, failure, evidence, first, assumption, coverage.Identity });
    }
    public string Identity { get; }
    public string ModelId { get; }
    public string ContentHash { get; }
    public string SourceIdentity { get; }
    public string SourceMode { get; }
    public string RunId { get; }
    public string BindingIdentity { get; }
    public string StimulusIdentity { get; }
    public string CheckIdentity { get; }
    public string ContextIdentity { get; }
    public string Status { get; }
    public string RuntimeState { get; }
    public bool SessionOpened { get; }
    public bool RuntimeSuccessful { get; }
    public bool IsSuccessful => Status == "Passed" && RuntimeSuccessful && Coverage.IsComplete;
    public RuntimeDiagnostic? RuntimeFailure { get; }
    public KernelExecutionEvidence? ExecutionEvidence { get; }
    public FifoVerificationFinding? FirstFailure { get; }
    public FifoVerificationFinding? AssumptionFailure { get; }
    public IReadOnlyList<FifoVerificationRow> Rows { get; }
    public IReadOnlyList<RuntimeObservation> Observations { get; }
    public FifoVerificationCoverage Coverage { get; }
}
