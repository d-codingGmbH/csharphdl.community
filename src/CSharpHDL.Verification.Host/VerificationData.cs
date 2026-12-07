using System.Text.Json;
using CSharpHDL.Protocol;
using CSharpHDL.Verification.Formal;

namespace CSharpHDL.Verification.Host;

public enum VerificationRunOutcome { Passed, Failed, Canceled, TimedOut, Incomplete, Unavailable, Unknown, ResourceLimit }
public enum VerificationQueryKind { Property, Assumption, Coverage, Counterexample }
public sealed record VerificationSource(string Path,string Hash,int Start,int Length,string Declaration);
public sealed record VerificationType(int Width,bool Signed,string Domain);
public sealed record VerificationValue(string SignalId,string Bits,VerificationType Type,VerificationSource Source);
public sealed record VerificationQueryRow(string Id,VerificationQueryKind Kind,int Index,string Outcome,VerificationSource? Source,
    string? Phase,string? Time,int? Delta,IReadOnlyList<VerificationValue> Values,
    FifoProofAvailability Availability=FifoProofAvailability.Available,string? Rationale=null,string? WitnessHash=null);

/// <summary>Trusted local registration. No path, executable or handle is accepted from the JSON client.</summary>
public sealed class VerificationResource
{
    public VerificationResource(string id,JsonElement context,IEnumerable<VerificationQueryRow> definitions,object? handle=null,
        Func<string>? currentContextId=null,FifoProofAvailability availability=FifoProofAvailability.Available,Func<string,bool>? evidenceRetained=null)
    {
        if(!VerificationHostWire.IsId(id))throw new ArgumentException("A bounded logical resource ID is required.");
        var admitted=FifoProofHealth.Context(context);Id=id;Context=admitted.Definition;ContextId=admitted.Identity;
        Definitions=VerificationHostWire.CopyRows(definitions,20);Handle=handle;CurrentContextId=currentContextId??(()=>ContextId);Availability=availability;EvidenceRetained=evidenceRetained??(_=>true);
        var expected=FifoVerification.PropertyIds.Select(id=>(id,VerificationQueryKind.Property)).Concat(FifoProofHealth.RequiredAssumptionIds.Select(id=>(id,VerificationQueryKind.Assumption))).Concat(FifoProofHealth.RequiredCoverIds.Select(id=>(id,VerificationQueryKind.Coverage))).ToArray();
        if(Definitions.Count!=expected.Length||expected.Any(p=>Definitions.Count(r=>r.Id==p.id&&r.Kind==p.Item2)!=1))throw new ArgumentException("All fixed property, assumption and coverage definitions must be retained.");
    }
    public string Id { get; }
    public string ContextId { get; }
    public JsonElement Context { get; }
    public IReadOnlyList<VerificationQueryRow> Definitions { get; }
    public object? Handle { get; }
    public FifoProofAvailability Availability { get; }
    internal Func<string> CurrentContextId { get; }
    internal Func<string,bool> EvidenceRetained { get; }
}
public sealed record VerificationExecutionRequest(string RunId,string RequestIdentity,VerificationResource Resource);
public sealed class VerificationExecutionResult
{
    public VerificationExecutionResult(string contextId,string executionIdentity,VerificationRunOutcome runOutcome,
        FifoProofSafetyOutcome safetyOutcome,FifoProofHealthStatus health,FifoProofApplicability applicability,
        FifoProofAvailability availability,IEnumerable<VerificationQueryRow> rows,JsonElement evidence,bool ownedWorkStopped,bool retained=true)
    {
        ContextId=contextId;ExecutionIdentity=executionIdentity;RunOutcome=runOutcome;SafetyOutcome=safetyOutcome;Health=health;
        Applicability=applicability;Availability=availability;Rows=VerificationHostWire.CopyRows(rows,512);
        Evidence=CanonicalJson.Parse(CanonicalJson.Canonical(evidence),262144);OwnedWorkStopped=ownedWorkStopped;Retained=retained;
    }
    public string ContextId { get; }
    public string ExecutionIdentity { get; }
    public VerificationRunOutcome RunOutcome { get; }
    public FifoProofSafetyOutcome SafetyOutcome { get; }
    public FifoProofHealthStatus Health { get; }
    public FifoProofApplicability Applicability { get; }
    public FifoProofAvailability Availability { get; }
    public IReadOnlyList<VerificationQueryRow> Rows { get; }
    public JsonElement Evidence { get; }
    public bool OwnedWorkStopped { get; }
    public bool Retained { get; }
}
public interface IVerificationExecutor
{
    Task<VerificationExecutionResult> ExecuteAsync(VerificationExecutionRequest request,CancellationToken cancellationToken);
}
