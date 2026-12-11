using System.Text.Json;
using CSharpHDL.Protocol;

namespace CSharpHDL.Verification.Formal;

public enum FifoProofEvidenceKind { Safety, Consistency, Cover }
public enum FifoProofEvidenceOutcome { Proved, BoundedPass, Failed, Sat, Unsat, Unknown, Timeout, Unavailable }
public enum FifoProofSafetyOutcome { Proved, BoundedPass, Failed, Unknown, Timeout, Unavailable }
public enum FifoProofConsistency { Sat, Unsat, Unknown, Timeout, Unavailable }
public enum FifoProofAvailability { Available, Unavailable }
public enum FifoProofApplicability { Applicable, Inactive }
public enum FifoProofHealthStatus { Healthy, Unhealthy, Unknown, Timeout }
public sealed class FifoProofHealthException(string code,string message):Exception(message) { public string Code { get; }=code; }

/// <summary>Expected current context, prepared before tool execution. Hashes bind bytes; they do not authenticate tool claims.</summary>
public sealed class FifoProofHealthContext
{
    internal FifoProofHealthContext(JsonElement definition) { Definition=definition.Clone();Identity=CanonicalJson.Hash(Definition); }
    public JsonElement Definition { get; }
    public string Identity { get; }
    public int WitnessBound=>Definition.GetProperty("witnessBound").GetInt32();
    public int InductionMaximum=>Definition.GetProperty("inductionMaximum").GetInt32();
    public bool UsesSelectedGeometry => Definition.GetProperty("schema").GetString() == FifoProofHealth.GeometryContextSchema;
}

public sealed record FifoProofHealthEvidence(string ContextId,FifoProofEvidenceKind Kind,string Id,FifoProofEvidenceOutcome Outcome,
    string? WitnessHash,int? WitnessSteps,string RunId,string ScriptHash,string RawEvidenceHash,
    FifoProofAvailability Availability=FifoProofAvailability.Available,FifoProofApplicability Applicability=FifoProofApplicability.Applicable,string? Rationale=null);
public sealed record FifoProofHealthBin(string Id,FifoProofEvidenceOutcome Outcome,FifoProofAvailability Availability,
    FifoProofApplicability Applicability,string? WitnessHash,int? WitnessSteps,string? RunId,string? Rationale);

public sealed class FifoProofHealthResult
{
    internal FifoProofHealthResult(FifoProofHealthContext context,FifoProofSafetyOutcome safety,FifoProofConsistency consistency,
        FifoProofHealthStatus health,FifoProofAvailability availability,FifoProofHealthBin[] bins,string[] diagnostics,FifoProofHealthEvidence[] evidence)
    {
        ContextId=context.Identity;SafetyOutcome=safety;Consistency=consistency;Health=health;Availability=availability;
        Applicability=FifoProofApplicability.Applicable;RequiredCoverBins=Array.AsReadOnly(bins);Diagnostics=Array.AsReadOnly(diagnostics);Evidence=Array.AsReadOnly(evidence);
        IsQualified=health==FifoProofHealthStatus.Healthy&&safety==FifoProofSafetyOutcome.Proved&&consistency==FifoProofConsistency.Sat&&availability==FifoProofAvailability.Available&&
            (context.UsesSelectedGeometry ? context.Definition.GetProperty("proofMode").GetString()=="base+induction-v1" :
                context.Definition.GetProperty("proofMode").GetString()=="base+inductionmax8"&&context.InductionMaximum==8);
        Schema = context.UsesSelectedGeometry ? "chdl.verification.fifo.proof-health-result.v2" : "chdl.verification.m22.proof-health-result.v1";
    }
    public string Schema { get; }
    public string ContextId { get; }
    public FifoProofSafetyOutcome SafetyOutcome { get; }
    public FifoProofConsistency Consistency { get; }
    public FifoProofHealthStatus Health { get; }
    public FifoProofAvailability Availability { get; }
    public FifoProofApplicability Applicability { get; }
    public IReadOnlyList<FifoProofHealthBin> RequiredCoverBins { get; }
    public IReadOnlyList<string> Diagnostics { get; }
    public IReadOnlyList<FifoProofHealthEvidence> Evidence { get; }
    public bool IsQualified { get; }
    public string Authority=>"Conditional pure evaluation; actual tool scripts, bytes, outcomes and witness events require independent retained-artifact verification.";
}

/// <summary>Finite pure evaluation. Covers cannot promote a bounded/absent/failed safety proof.</summary>
public static class FifoProofHealth
{
    public const string SafetyId="m22.safety.all",ConsistencyId="m22.consistency";
    private static readonly string[] Assumptions=["m22.assume.clock","m22.assume.binary","m22.assume.initial-reset","m22.assume.producer-hold"];
    private static readonly string[] Covers=FifoVerification.CoverIds.ToArray();
    public static IReadOnlyList<string> RequiredCoverIds=>Array.AsReadOnly(Covers);
    public static IReadOnlyList<string> RequiredAssumptionIds=>Array.AsReadOnly(Assumptions);
    public static string DenominatorHash { get; }=CanonicalJson.Hash(JsonSerializer.SerializeToElement(new{contractHash=FifoVerification.ContractHash,requiredCoverIds=Covers}));
    public const string GeometryContextSchema = "chdl.verification.fifo.proof-health-context.v2";
    public static string GeometryDenominatorHash(FifoVerificationGeometry geometry) =>
        CanonicalJson.Hash(JsonSerializer.SerializeToElement(new { contractHash = FifoFormalAdapter.GeometryContractHash(geometry), requiredCoverIds = Covers }));
    private const string Fields="schema profileId contractHash modelId contentHash sourceIdentity adapterIdentity originalRtlHash formalRtlHash propertyBodyHash assumptionBodyHash observerHash fairnessHash clockHash abstractionHash toolClosureHash toolVersion proofMode witnessMode witnessBound inductionMaximum denominatorHash propertyIds assumptionIds requiredCoverIds";
    private static void Require(bool condition,string code,string message) { if(!condition)throw new FifoProofHealthException(code,message); }
    private static bool Hash(string? text)=>text is{Length:64}&&text.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f');
    public static FifoProofHealthContext Context(JsonElement definition)
    {
        Require(definition.ValueKind==JsonValueKind.Object,"ContextShape","A frozen complete expected context is required.");
        bool scaled = definition.TryGetProperty("schema", out var schema) && schema.ValueKind == JsonValueKind.String && schema.GetString() == GeometryContextSchema;
        var names=definition.EnumerateObject().Select(p=>p.Name).ToArray();var fields=(scaled ? Fields + " width depth" : Fields).Split(' ');
        Require(names.Length==fields.Length&&names.Distinct(StringComparer.Ordinal).Count()==names.Length&&names.All(n=>fields.Contains(n,StringComparer.Ordinal)),"ContextShape","Context fields differ from the closed profile.");
        string Text(string key)=>definition.GetProperty(key).ValueKind==JsonValueKind.String?definition.GetProperty(key).GetString()!:"";
        if (scaled)
        {
            Require(definition.GetProperty("width").TryGetInt32(out int width) && width is >= 1 and <= 256 &&
                definition.GetProperty("depth").TryGetInt32(out int depth) && depth is >= 2 and <= 64,
                "ContextGeometry", "Select an explicit supported formal geometry.");
            var geometry = new FifoVerificationGeometry(definition.GetProperty("width").GetInt32(), definition.GetProperty("depth").GetInt32());
            Require(Text("profileId") == FifoFormalAdapter.GeometryProfileId && Text("contractHash") == FifoFormalAdapter.GeometryContractHash(geometry) &&
                Text("denominatorHash") == GeometryDenominatorHash(geometry),
                "ContextDefinition", "The current geometry and required checks must match their identity.");
            Require(Text("proofMode") is "bounded-base-v1" or "base+induction-v1" && Text("witnessMode") == "bounded-sat-witness-v1",
                "ContextDefinition", "Select an exact finite safety and witness mode.");
        }
        else Require(Text("schema")=="chdl.verification.m22.proof-health-context.v1"&&Text("profileId")==FifoVerification.ProfileId&&Text("contractHash")==FifoVerification.ContractHash&&Text("denominatorHash")==DenominatorHash,
            "ContextDefinition","Profile/contract/required-denominator definitions are stale or weakened.");
        foreach(string key in "contractHash modelId contentHash sourceIdentity adapterIdentity originalRtlHash formalRtlHash propertyBodyHash assumptionBodyHash observerHash fairnessHash clockHash abstractionHash toolClosureHash denominatorHash".Split(' '))
            Require(Hash(Text(key)),"ContextIdentity","Every source/model/body/tool/abstraction identity must be an exact SHA256.");
        foreach(string key in "toolVersion proofMode witnessMode".Split(' '))Require(Text(key).Length is >0 and <=256,"ContextShape","A bounded explicit tool/mode label is required.");
        foreach(var pair in new[]{("propertyIds",FifoVerification.PropertyIds.ToArray()),("assumptionIds",Assumptions),("requiredCoverIds",Covers)})
        {var array=definition.GetProperty(pair.Item1);Require(array.ValueKind==JsonValueKind.Array&&array.GetArrayLength()==pair.Item2.Length&&array.EnumerateArray().All(v=>v.ValueKind==JsonValueKind.String)&&array.EnumerateArray().Select(v=>v.GetString()).SequenceEqual(pair.Item2),"ContextDefinition","Required checks/assumptions/covers cannot be removed, reordered or weakened.");}
        Require(definition.GetProperty("witnessBound").TryGetInt32(out int bound) && bound > 0 && bound <= (scaled ? 128 : 8) &&
            definition.GetProperty("inductionMaximum").TryGetInt32(out int induction) &&
            (scaled ? Text("proofMode") == "bounded-base-v1" ? induction == 0 : induction is >0 and <=64 : induction is >0 and <=8),
            "ContextBound","Explicit finite safety, induction and witness bounds are required.");
        return new(definition);
    }
    public static FifoProofHealthResult Evaluate(FifoProofHealthContext context,IEnumerable<FifoProofHealthEvidence> evidence)
    {
        ArgumentNullException.ThrowIfNull(context);ArgumentNullException.ThrowIfNull(evidence);var rows=new List<FifoProofHealthEvidence>();
        foreach(var row in evidence){Require(row is not null&&rows.Count<10,"EvidenceShape","At most safety, consistency and the eight required bins are admitted.");rows.Add(row);}
        var seen=new HashSet<string>(StringComparer.Ordinal);
        foreach(var row in rows)
        {
            Require(row.ContextId==context.Identity,"ContextMismatch","Evidence belongs to a stale source/model/check/assumption/tool/mode context.");
            Require(Enum.IsDefined(row.Kind)&&Enum.IsDefined(row.Outcome)&&Enum.IsDefined(row.Availability)&&Enum.IsDefined(row.Applicability),"EvidenceShape","Typed outcomes/availability/applicability must be defined.");
            Require((row.Kind==FifoProofEvidenceKind.Safety?row.Id==SafetyId:row.Kind==FifoProofEvidenceKind.Consistency?row.Id==ConsistencyId:Covers.Contains(row.Id,StringComparer.Ordinal))&&seen.Add(row.Id),"EvidenceShape","Evidence IDs must be unique and belong to the unchanged required set.");
            Require(row.Applicability!=FifoProofApplicability.Inactive||!string.IsNullOrWhiteSpace(row.Rationale)&&row.Rationale.Length<=1024,"InactiveRationale","Inactive evidence needs an explicit rationale; this fixed profile still requires every bin.");
            Require(row.Kind==FifoProofEvidenceKind.Safety?row.Outcome is FifoProofEvidenceOutcome.Proved or FifoProofEvidenceOutcome.BoundedPass or FifoProofEvidenceOutcome.Failed or FifoProofEvidenceOutcome.Unknown or FifoProofEvidenceOutcome.Timeout or FifoProofEvidenceOutcome.Unavailable:
                row.Outcome is FifoProofEvidenceOutcome.Sat or FifoProofEvidenceOutcome.Unsat or FifoProofEvidenceOutcome.Unknown or FifoProofEvidenceOutcome.Timeout or FifoProofEvidenceOutcome.Unavailable,"EvidenceShape","Safety and satisfiability outcomes have distinct meanings.");
            if(row.Outcome==FifoProofEvidenceOutcome.Proved)Require(context.Definition.GetProperty("proofMode").GetString()==
                (context.UsesSelectedGeometry ? "base+induction-v1" : "base+inductionmax8"),"ProofModeMismatch","Only the actual unbounded base-plus-induction mode may report Proved.");
            if(row.Availability==FifoProofAvailability.Available)
                Require(row.RunId.Length is >0 and <=128&&Hash(row.ScriptHash)&&Hash(row.RawEvidenceHash)&&row.Outcome!=FifoProofEvidenceOutcome.Unavailable,"EvidenceIdentity","Available evidence needs its exact actual run/script/raw identity.");
            else Require(row.Outcome==FifoProofEvidenceOutcome.Unavailable,"EvidenceAvailability","Unavailable bytes cannot certify an available outcome.");
            if(row.Outcome is FifoProofEvidenceOutcome.Sat or FifoProofEvidenceOutcome.Failed)
                Require(row.Availability==FifoProofAvailability.Available&&Hash(row.WitnessHash)&&row.WitnessSteps is >0&&row.WitnessSteps<=context.WitnessBound,"WitnessIdentity","SAT/failure needs an identity-bound within-bound actual witness, never an empty label.");
        }
        FifoProofHealthEvidence? Find(string id)=>rows.FirstOrDefault(r=>r.Id==id);
        var safety=Find(SafetyId);var consistency=Find(ConsistencyId);
        FifoProofSafetyOutcome safetyOutcome=safety?.Outcome switch{FifoProofEvidenceOutcome.Proved=>FifoProofSafetyOutcome.Proved,FifoProofEvidenceOutcome.BoundedPass=>FifoProofSafetyOutcome.BoundedPass,FifoProofEvidenceOutcome.Failed=>FifoProofSafetyOutcome.Failed,FifoProofEvidenceOutcome.Timeout=>FifoProofSafetyOutcome.Timeout,FifoProofEvidenceOutcome.Unavailable=>FifoProofSafetyOutcome.Unavailable,_=>FifoProofSafetyOutcome.Unknown};
        FifoProofConsistency consistencyOutcome=consistency?.Outcome switch{FifoProofEvidenceOutcome.Sat=>FifoProofConsistency.Sat,FifoProofEvidenceOutcome.Unsat=>FifoProofConsistency.Unsat,FifoProofEvidenceOutcome.Timeout=>FifoProofConsistency.Timeout,FifoProofEvidenceOutcome.Unavailable=>FifoProofConsistency.Unavailable,_=>FifoProofConsistency.Unknown};
        var bins=Covers.Select(id=>{var row=Find(id);return new FifoProofHealthBin(id,row?.Outcome??FifoProofEvidenceOutcome.Unknown,row?.Availability??FifoProofAvailability.Unavailable,row?.Applicability??FifoProofApplicability.Applicable,row?.WitnessHash,row?.WitnessSteps,row?.RunId,row?.Rationale);}).ToArray();
        var reasons=new List<string>();bool missing=rows.Count!=10;if(missing)reasons.Add("MissingRequiredEvidence");
        bool inactive=rows.Any(r=>r.Applicability!=FifoProofApplicability.Applicable);if(inactive)reasons.Add("MandatoryApplicableEvidenceCannotBeInactive");
        bool bound=context.UsesSelectedGeometry||context.WitnessBound==8;if(!bound)reasons.Add("FrozenWitnessBoundNotMet");
        bool mode=context.Definition.GetProperty("witnessMode").GetString()=="bounded-sat-witness-v1";if(!mode)reasons.Add("FrozenWitnessModeNotMet");
        if(context.UsesSelectedGeometry ? context.Definition.GetProperty("proofMode").GetString()!="base+induction-v1" :
            context.Definition.GetProperty("proofMode").GetString()!="base+inductionmax8"||context.InductionMaximum!=8)reasons.Add("UnboundedProofModeOrInductionMaximumNotMet");
        bool unsat=consistencyOutcome==FifoProofConsistency.Unsat||bins.Any(b=>b.Outcome==FifoProofEvidenceOutcome.Unsat);if(unsat)reasons.Add("RequiredConsistencyOrAntecedentNotWitnessed");
        if(safetyOutcome==FifoProofSafetyOutcome.Failed)reasons.Add("ActualSafetyFailed");
        if(safetyOutcome==FifoProofSafetyOutcome.BoundedPass)reasons.Add("BoundedPassIsNotProved");
        bool unavailable=missing||rows.Any(r=>r.Availability!=FifoProofAvailability.Available);var availability=unavailable?FifoProofAvailability.Unavailable:FifoProofAvailability.Available;
        bool allSat=consistencyOutcome==FifoProofConsistency.Sat&&bins.All(b=>b.Outcome==FifoProofEvidenceOutcome.Sat);
        bool missingWitness=consistency is null||bins.Any(b=>b.RunId is null);
        bool unavailableWitness=consistency?.Availability==FifoProofAvailability.Unavailable||bins.Any(b=>b.Availability==FifoProofAvailability.Unavailable);
        FifoProofHealthStatus health;
        if(unsat||inactive||!bound||!mode)health=FifoProofHealthStatus.Unhealthy;
        else if(rows.Any(r=>r.Kind!=FifoProofEvidenceKind.Safety&&r.Outcome==FifoProofEvidenceOutcome.Timeout))health=FifoProofHealthStatus.Timeout;
        else if(missingWitness||unavailableWitness)health=FifoProofHealthStatus.Unhealthy;
        else if(allSat)health=FifoProofHealthStatus.Healthy;
        else {health=FifoProofHealthStatus.Unknown;reasons.Add("RequiredProofOrWitnessUnknown");}
        return new(context,safetyOutcome,consistencyOutcome,health,availability,bins,reasons.ToArray(),rows.ToArray());
    }
}
