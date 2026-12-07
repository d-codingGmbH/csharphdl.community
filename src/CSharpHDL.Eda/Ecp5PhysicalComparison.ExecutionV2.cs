using System.Text.Json;
using System.Text.Json.Nodes;
using CSharpHDL.Protocol;

namespace CSharpHDL.Eda;

/// <summary>A closed spending opt-in, not execution or acceptance authority.</summary>
public enum Ecp5PhysicalComparisonExecutionProfile { IndependentExperiment768MiBV2=2, IndependentCleanAcceptance768MiBV3=3, IndependentCleanAcceptance1GiBV4=4, IndependentCleanAcceptance1GiB128MiBV5=5, IndependentCleanAcceptance1280MiB160MiBV6=6, IndependentCleanAcceptance1280MiB192MiBV7=7, AgentPilot512MiBV48=48 }
public sealed record Ecp5PhysicalComparisonExecutionIdentity(Ecp5PhysicalComparisonExecutionProfile Profile,string ExperimentId,
    string ExecutionPolicyRawHash,string ExpectedExecutorBindingHash);
public sealed record Ecp5PhysicalComparisonExperimentBinding(Ecp5PhysicalComparisonExecutionIdentity Execution,string RegistrationIdentity,string LedgerRootHash);
public sealed record Ecp5PhysicalComparisonExecutionEvidence(string ReservationContextJson,string? CurrentFunctionSidecarJson,IReadOnlyList<string> OriginalRoleReceiptJson);
public sealed record Ecp5PhysicalComparisonCandidateV2(Ecp5PhysicalComparisonCandidate Candidate,Ecp5PhysicalComparisonExecutionEvidence ExecutionEvidence);
public sealed record Ecp5PhysicalComparisonInputV2(string OriginalPolicyJson,string ExecutionPolicyJson,
    Ecp5PhysicalComparisonExperimentBinding ExperimentBinding,string ExpectedStoreConfigurationHash,long PriorExperimentChargedMilliseconds,long ExplorationElapsedMilliseconds,long ExperimentElapsedMilliseconds,
    IReadOnlyList<Ecp5PhysicalComparisonCandidateV2> Candidates,Ecp5PhysicalComparisonCandidateV2? FinalRepeat=null);

public static partial class Ecp5PhysicalComparison
{
    public const string ExecutionInputVersion="chdl.eda.ecp5-comparison-input.v2";
    public const string ExecutionReportVersion="chdl.eda.ecp5-physical-comparison.v2";
    public const string ReservationContextVersion="chdl.eda.ecp5-comparison-reservation-context.v2";
    public const string FunctionExperimentVersion="chdl.eda.ecp5-current-function-experiment.v2";
    public const string FunctionExperimentRelocationVersion="chdl.eda.ecp5-current-function-experiment.v3";
    public const string ReservationContextPath="preflight/execution-context-v2.json";
    public const string FunctionExperimentPath="current-function-experiment-v2.json";
    public static EdaDocument ExecutionProfile(Ecp5PhysicalComparisonExecutionProfile profile)
    {
        if(profile==Ecp5PhysicalComparisonExecutionProfile.AgentPilot512MiBV48)
            return Seal(new{schema="chdl.eda.ecp5-comparison-execution-profile.v2",id="AgentPilot512MiBV48",
                experimentMillisecondsExclusive=1200000,projectExperimentMillisecondsMaximum=1200000,priorExperimentChargedMillisecondsMaximum=0,projectRetentionBytes=536870912,
                innerStoreBytes=536870912,callerWorkBytes=46137344,callerScratchBytes=4194304,callerActiveReserveBytes=83886080,
                wholeCandidateArchiveBytes=16777216,combinedMetadataBytes=67108864,auditReserveBytes=1048576,
                candidateMillisecondsExclusive=1200000,functionalMillisecondsExclusive=240000,edaMillisecondsExclusive=300000,
                stageMillisecondsExclusive=60000,pureHelperMillisecondsExclusive=30000,terminationMilliseconds=5000,
                groupRssBytes=2147483648L,globalRssBytes=4294967296L,groupProcesses=8,globalProcesses=16,stdoutBytes=4194304,stderrBytes=1048576,
                parallelCandidates=1,parallelStages=1,licenseSlots=0,cloudSlots=0,hardwareAuthority=false,
                originalPhysicalGoalHash=GoalHash,originalBasePolicyHash=PolicyHash,changedExecutionSpend=true,originalExperimentPromoted=false,
                maximumActualPipelines=1,candidate="A2",finalistSelectionSupported=false,automaticRetryAllowed=false});
        if(profile==Ecp5PhysicalComparisonExecutionProfile.IndependentCleanAcceptance1280MiB192MiBV7)
            return Seal(new{schema="chdl.eda.ecp5-comparison-execution-profile.v2",id="IndependentCleanAcceptance1280MiB192MiBV7",
                experimentMillisecondsExclusive=18000000,projectExperimentMillisecondsMaximum=25200000,priorExperimentChargedMillisecondsMaximum=7200000,projectRetentionBytes=1342177280,
                innerStoreBytes=536870912,callerWorkBytes=46137344,callerScratchBytes=4194304,callerActiveReserveBytes=83886080,
                wholeCandidateArchiveBytes=16777216,combinedMetadataBytes=201326592,auditReserveBytes=1048576,
                candidateMillisecondsExclusive=600000,functionalMillisecondsExclusive=240000,edaMillisecondsExclusive=300000,
                stageMillisecondsExclusive=60000,pureHelperMillisecondsExclusive=30000,terminationMilliseconds=5000,
                groupRssBytes=2147483648L,globalRssBytes=4294967296L,groupProcesses=8,globalProcesses=16,stdoutBytes=4194304,stderrBytes=1048576,
                parallelCandidates=1,parallelStages=1,licenseSlots=0,cloudSlots=0,hardwareAuthority=false,
                originalPhysicalGoalHash=GoalHash,originalBasePolicyHash=PolicyHash,changedExecutionSpend=true,originalExperimentPromoted=false});
        if(profile==Ecp5PhysicalComparisonExecutionProfile.IndependentCleanAcceptance1280MiB160MiBV6)
            return Seal(new{schema="chdl.eda.ecp5-comparison-execution-profile.v2",id="IndependentCleanAcceptance1280MiB160MiBV6",
                experimentMillisecondsExclusive=12600000,projectExperimentMillisecondsMaximum=19800000,priorExperimentChargedMillisecondsMaximum=7200000,projectRetentionBytes=1342177280,
                innerStoreBytes=536870912,callerWorkBytes=46137344,callerScratchBytes=4194304,callerActiveReserveBytes=83886080,
                wholeCandidateArchiveBytes=16777216,combinedMetadataBytes=167772160,auditReserveBytes=1048576,
                candidateMillisecondsExclusive=600000,functionalMillisecondsExclusive=240000,edaMillisecondsExclusive=300000,
                stageMillisecondsExclusive=60000,pureHelperMillisecondsExclusive=30000,terminationMilliseconds=5000,
                groupRssBytes=2147483648L,globalRssBytes=4294967296L,groupProcesses=8,globalProcesses=16,stdoutBytes=4194304,stderrBytes=1048576,
                parallelCandidates=1,parallelStages=1,licenseSlots=0,cloudSlots=0,hardwareAuthority=false,
                originalPhysicalGoalHash=GoalHash,originalBasePolicyHash=PolicyHash,changedExecutionSpend=true,originalExperimentPromoted=false});
        if(profile==Ecp5PhysicalComparisonExecutionProfile.IndependentCleanAcceptance1GiB128MiBV5)
            return Seal(new{schema="chdl.eda.ecp5-comparison-execution-profile.v2",id="IndependentCleanAcceptance1GiB128MiBV5",
                experimentMillisecondsExclusive=10800000,projectExperimentMillisecondsMaximum=18000000,priorExperimentChargedMillisecondsMaximum=7200000,projectRetentionBytes=1073741824,
                innerStoreBytes=536870912,callerWorkBytes=46137344,callerScratchBytes=4194304,callerActiveReserveBytes=83886080,
                wholeCandidateArchiveBytes=16777216,combinedMetadataBytes=134217728,auditReserveBytes=1048576,
                candidateMillisecondsExclusive=600000,functionalMillisecondsExclusive=240000,edaMillisecondsExclusive=300000,
                stageMillisecondsExclusive=60000,pureHelperMillisecondsExclusive=30000,terminationMilliseconds=5000,
                groupRssBytes=2147483648L,globalRssBytes=4294967296L,groupProcesses=8,globalProcesses=16,stdoutBytes=4194304,stderrBytes=1048576,
                parallelCandidates=1,parallelStages=1,licenseSlots=0,cloudSlots=0,hardwareAuthority=false,
                originalPhysicalGoalHash=GoalHash,originalBasePolicyHash=PolicyHash,changedExecutionSpend=true,originalExperimentPromoted=false});
        if(profile==Ecp5PhysicalComparisonExecutionProfile.IndependentCleanAcceptance1GiBV4)
            return Seal(new{schema="chdl.eda.ecp5-comparison-execution-profile.v2",id="IndependentCleanAcceptance1GiBV4",
                experimentMillisecondsExclusive=7200000,projectExperimentMillisecondsMaximum=14400000,priorExperimentChargedMillisecondsMaximum=7200000,projectRetentionBytes=1073741824,
                innerStoreBytes=536870912,callerWorkBytes=46137344,callerScratchBytes=4194304,callerActiveReserveBytes=67108864,
                wholeCandidateArchiveBytes=10485760,combinedMetadataBytes=100663296,auditReserveBytes=1048576,
                candidateMillisecondsExclusive=600000,functionalMillisecondsExclusive=240000,edaMillisecondsExclusive=300000,
                stageMillisecondsExclusive=60000,pureHelperMillisecondsExclusive=30000,terminationMilliseconds=5000,
                groupRssBytes=2147483648L,globalRssBytes=4294967296L,groupProcesses=8,globalProcesses=16,stdoutBytes=4194304,stderrBytes=1048576,
                parallelCandidates=1,parallelStages=1,licenseSlots=0,cloudSlots=0,hardwareAuthority=false,
                originalPhysicalGoalHash=GoalHash,originalBasePolicyHash=PolicyHash,changedExecutionSpend=true,originalExperimentPromoted=false});
        if(profile==Ecp5PhysicalComparisonExecutionProfile.IndependentCleanAcceptance768MiBV3)
            return Seal(new{schema="chdl.eda.ecp5-comparison-execution-profile.v2",id="IndependentCleanAcceptance768MiBV3",
                experimentMillisecondsExclusive=4500000,projectExperimentMillisecondsMaximum=10800000,priorExperimentChargedMillisecondsMaximum=7200000,projectRetentionBytes=805306368,
                innerStoreBytes=536870912,callerWorkBytes=46137344,callerScratchBytes=4194304,callerActiveReserveBytes=67108864,
                wholeCandidateArchiveBytes=10485760,combinedMetadataBytes=50331648,auditReserveBytes=1048576,
                candidateMillisecondsExclusive=600000,functionalMillisecondsExclusive=240000,edaMillisecondsExclusive=300000,
                stageMillisecondsExclusive=60000,pureHelperMillisecondsExclusive=30000,terminationMilliseconds=5000,
                groupRssBytes=2147483648L,globalRssBytes=4294967296L,groupProcesses=8,globalProcesses=16,stdoutBytes=4194304,stderrBytes=1048576,
                parallelCandidates=1,parallelStages=1,licenseSlots=0,cloudSlots=0,hardwareAuthority=false,
                originalPhysicalGoalHash=GoalHash,originalBasePolicyHash=PolicyHash,changedExecutionSpend=true,originalExperimentPromoted=false});
        Require(profile==Ecp5PhysicalComparisonExecutionProfile.IndependentExperiment768MiBV2,"ComparisonExecutionProfile","/profile");
        return Seal(new{schema="chdl.eda.ecp5-comparison-execution-profile.v2",id="IndependentExperiment768MiBV2",
            experimentMillisecondsExclusive=3600000,projectExperimentMillisecondsMaximum=7200000,projectRetentionBytes=805306368,
            innerStoreBytes=536870912,callerWorkBytes=46137344,callerScratchBytes=4194304,callerActiveReserveBytes=67108864,
            wholeCandidateArchiveBytes=10485760,combinedMetadataBytes=12582912,auditReserveBytes=1048576,
            candidateMillisecondsExclusive=600000,functionalMillisecondsExclusive=240000,edaMillisecondsExclusive=300000,
            stageMillisecondsExclusive=60000,pureHelperMillisecondsExclusive=30000,terminationMilliseconds=5000,
            groupRssBytes=2147483648L,globalRssBytes=4294967296L,groupProcesses=8,globalProcesses=16,stdoutBytes=4194304,stderrBytes=1048576,
            parallelCandidates=1,parallelStages=1,licenseSlots=0,cloudSlots=0,hardwareAuthority=false,
            originalPhysicalGoalHash=GoalHash,originalBasePolicyHash=PolicyHash,changedExecutionSpend=true,originalExperimentPromoted=false});
    }
    internal static bool UsesMappedRelocation(Ecp5PhysicalComparisonExecutionProfile profile)
        =>profile is Ecp5PhysicalComparisonExecutionProfile.IndependentCleanAcceptance1GiBV4 or Ecp5PhysicalComparisonExecutionProfile.IndependentCleanAcceptance1GiB128MiBV5 or Ecp5PhysicalComparisonExecutionProfile.IndependentCleanAcceptance1280MiB160MiBV6 or Ecp5PhysicalComparisonExecutionProfile.IndependentCleanAcceptance1280MiB192MiBV7 or Ecp5PhysicalComparisonExecutionProfile.AgentPilot512MiBV48;
    public static string ExecutionBindingIdentity(Ecp5PhysicalComparisonExperimentBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);ValidateExecutionIdentity(binding.Execution);Hash(binding.RegistrationIdentity);Hash(binding.LedgerRootHash);
        return CanonicalJson.Hash(CanonicalJson.Parse(JsonSerializer.Serialize(new{schema="chdl.eda.ecp5-comparison-experiment-binding.v2",
            profileHash=ExecutionProfile(binding.Execution.Profile).Identity,binding.Execution,binding.RegistrationIdentity,binding.LedgerRootHash},Json)));
    }
    internal static void ValidateExecutionIdentity(Ecp5PhysicalComparisonExecutionIdentity execution)
    {
        ArgumentNullException.ThrowIfNull(execution);_=ExecutionProfile(execution.Profile);
        Require(execution.ExperimentId is{Length:>0 and <=128}&&execution.ExperimentId.All(c=>char.IsAsciiLetterOrDigit(c)||c is '_' or '-' or '.'),"ComparisonExperimentId","/execution/experimentId");
        Hash(execution.ExecutionPolicyRawHash);Hash(execution.ExpectedExecutorBindingHash);
        Require(execution.ExecutionPolicyRawHash!=PolicyHash,"ComparisonExecutionPolicy","/execution/policy");
    }
    public static string InputIdentity(Ecp5PhysicalComparisonInputV2 input)
    {
        try{var execution=new ExecutionScope(input);return execution.InputHash(new(execution.Input.OriginalPolicyJson,execution.Input.Candidates.Select(c=>c.Candidate).ToArray(),execution.Input.FinalRepeat?.Candidate));}
        catch(Ecp5PhysicalComparisonException){throw;}
        catch(Exception e)when(Shape(e)){throw Error("ComparisonExecutionShape","/input","Complete V2 input required.");}
    }
    public static Ecp5PhysicalComparisonResult Compare(Ecp5PhysicalComparisonInputV2 input,string independentlyRetainedInputHash,CancellationToken token=default)
    {
        try
        {
            var execution=new ExecutionScope(input);return CompareCore(new(execution.Input.OriginalPolicyJson,execution.Input.Candidates.Select(c=>c.Candidate).ToArray(),execution.Input.FinalRepeat?.Candidate),independentlyRetainedInputHash,token,execution);
        }
        catch(Ecp5PhysicalComparisonException){throw;}catch(OperationCanceledException){throw;}
        catch(Ecp5PhysicalMetricException e){throw Error("ComparisonMetric."+e.Code,e.Location,e.Message);}
        catch(Exception e)when(Shape(e)){throw Error("ComparisonExecutionShape","/input","Complete authentic V2 evidence required.");}
    }
    internal static Ecp5PhysicalComparisonExecutionEvidence SnapshotEvidence(Ecp5PhysicalComparisonExecutionEvidence evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);Require(evidence.OriginalRoleReceiptJson is not null&&evidence.OriginalRoleReceiptJson.Count<=11,"ComparisonExecutionRoles","/execution/roles");
        return evidence with{OriginalRoleReceiptJson=Array.AsReadOnly(evidence.OriginalRoleReceiptJson.Take(12).ToArray())};
    }
    private static void CheckExecutionIntegrity(JsonElement value)
    {
        Require(value.TryGetProperty("recordIntegrity",out var integrity)&&integrity.ValueKind==JsonValueKind.Object&&
            integrity.EnumerateObject().Select(p=>p.Name).ToHashSet(StringComparer.Ordinal).SetEquals(new[]{"algorithm","payloadHash"}),"ComparisonExecutionIntegrity","/execution/recordIntegrity");
        CanonicalJson.VerifyIntegrity(value);
    }
    internal static void CheckReservationContext(string raw,Ecp5PhysicalComparisonExperimentBinding binding,string candidate,string variant,int seed,string job,string attempt,string plan)
    {
        var c=CanonicalJson.Parse(raw,65536);CheckExecutionIntegrity(c);
        Keys(c,"schema","profileHash","experimentBindingHash","executionPolicyRawHash","expectedExecutorBindingHash","experimentId","registrationIdentity","ledgerRootHash","storeConfigurationHash","candidateId","variant","seed","jobId","attemptId","jobPlanHash","sourceExecutionClaimed","routeExecutionClaimed","recordIntegrity");
        Require(Text(c,"schema")==ReservationContextVersion&&Text(c,"profileHash")==ExecutionProfile(binding.Execution.Profile).Identity&&Text(c,"experimentBindingHash")==ExecutionBindingIdentity(binding)&&
            Text(c,"executionPolicyRawHash")==binding.Execution.ExecutionPolicyRawHash&&Text(c,"expectedExecutorBindingHash")==binding.Execution.ExpectedExecutorBindingHash&&Text(c,"experimentId")==binding.Execution.ExperimentId&&
            Text(c,"registrationIdentity")==binding.RegistrationIdentity&&Text(c,"ledgerRootHash")==binding.LedgerRootHash,"ComparisonExecutionBinding","/execution/context");
        Hash(Text(c,"storeConfigurationHash"));GuidValue(job);GuidValue(attempt);Hash(plan);
        Require(Text(c,"candidateId")==candidate&&Text(c,"variant")==variant&&c.GetProperty("seed").GetInt32()==seed&&Text(c,"jobId")==job&&Text(c,"attemptId")==attempt&&Text(c,"jobPlanHash")==plan&&
            !c.GetProperty("sourceExecutionClaimed").GetBoolean()&&!c.GetProperty("routeExecutionClaimed").GetBoolean(),"ComparisonExecutionIdentity","/execution/context");
    }
    internal static void CheckExecutionEvidence(Ecp5PhysicalComparisonCandidate candidate,Ecp5PhysicalComparisonExecutionEvidence evidence,Ecp5PhysicalComparisonExperimentBinding binding)
    {
        var job=CanonicalJson.Parse(candidate.JobResultJson,4194304);var s=job.GetProperty("status");
        string id=Text(s,"jobId"),attempt=Text(s,"attemptId"),plan=Text(s,"jobPlanHash");
        CheckReservationContext(evidence.ReservationContextJson,binding,candidate.CandidateId,candidate.Variant,candidate.Seed,id,attempt,plan);
        if(candidate.SuccessProof is null)
        {
            Require(candidate.MetricInput is null&&!job.GetProperty("actualJobStarted").GetBoolean()&&evidence.CurrentFunctionSidecarJson is null&&evidence.OriginalRoleReceiptJson.Count==0,"ComparisonExecutionMissingFunction","/execution/function");return;
        }
        CheckFunctionExperiment(candidate.SuccessProof,evidence,binding,candidate.CandidateId,candidate.Variant,candidate.Seed,id,attempt,plan);
    }
    internal static void CheckFunctionExperiment(Ecp5PhysicalComparisonSuccessProof proof,Ecp5PhysicalComparisonExecutionEvidence evidence,Ecp5PhysicalComparisonExperimentBinding binding,
        string candidate,string variant,int seed,string job,string attempt,string plan)
    {
        CheckReservationContext(evidence.ReservationContextJson,binding,candidate,variant,seed,job,attempt,plan);
        Require(evidence.CurrentFunctionSidecarJson is not null&&evidence.OriginalRoleReceiptJson.Count==11,"ComparisonExecutionMissingFunction","/execution/function");
        var side=CanonicalJson.Parse(evidence.CurrentFunctionSidecarJson!,65536);CheckExecutionIntegrity(side);
        bool relocation=UsesMappedRelocation(binding.Execution.Profile);
        string[] fields=["schema","profileHash","experimentBindingHash","reservationContextRawHash","candidateId","variant","seed","jobId","attemptId","jobPlanHash","currentExecutionId","functionalPackageRawHash","controllerReceiptRawHash","roles","recordIntegrity"];
        Keys(side,relocation?fields.Append("mappedRelocationProofHash").ToArray():fields);
        Require(relocation?proof.MappedRelocation is not null:proof.MappedRelocation is null&&proof.MappedSynthesisProcessJson is null,"ComparisonRelocationProfile","/execution/relocation");
        if(relocation)Require(proof.MappedSynthesisProcessJson is not null,"ComparisonRelocationProducer","/execution/relocation/producer");
        var receipt=CanonicalJson.Parse(proof.ControllerReceiptJson,131072);var processes=receipt.GetProperty("processes").EnumerateArray().ToArray();
        Require(Text(side,"schema")== (relocation?FunctionExperimentRelocationVersion:FunctionExperimentVersion)&&Text(side,"profileHash")==ExecutionProfile(binding.Execution.Profile).Identity&&Text(side,"experimentBindingHash")==ExecutionBindingIdentity(binding)&&
            Text(side,"reservationContextRawHash")==Ecp5PhysicalTimingWire.HashText(evidence.ReservationContextJson)&&Text(side,"candidateId")==candidate&&Text(side,"variant")==variant&&side.GetProperty("seed").GetInt32()==seed&&
            Text(side,"jobId")==job&&Text(side,"attemptId")==attempt&&Text(side,"jobPlanHash")==plan&&Text(side,"currentExecutionId")==Text(receipt,"executionId")&&
            Text(side,"functionalPackageRawHash")==Ecp5PhysicalTimingWire.HashText(proof.FunctionalPackageJson)&&Text(side,"controllerReceiptRawHash")==Ecp5PhysicalTimingWire.HashText(proof.ControllerReceiptJson),"ComparisonExecutionFunctionBinding","/execution/function");
        if(relocation)
        {
            var bridge=RelocationProof(proof.MappedRelocation!);
            Require(Text(side,"mappedRelocationProofHash")==bridge.Identity&&Text(receipt,"mappedRelocationProofHash")==bridge.Identity,
                "ComparisonRelocationBinding","/execution/relocation");
        }
        var package=CanonicalJson.Parse(proof.FunctionalPackageJson,65536);CheckSourceIdentity(package);
        var roles=side.GetProperty("roles").EnumerateArray().ToArray();
        Require(roles.Length==11&&processes.Length==11&&roles.Select(r=>Text(r,"stageId")).SequenceEqual(CurrentProcessRoles)&&processes.Select(r=>Text(r,"stageId")).SequenceEqual(CurrentProcessRoles),"ComparisonExecutionRoles","/execution/roles");
        var hashes=new HashSet<string>(StringComparer.Ordinal);
        for(int i=0;i<11;i++)
        {
            Keys(roles[i],"stageId","rawSha256");string raw=evidence.OriginalRoleReceiptJson[i],hash=Ecp5PhysicalTimingWire.HashText(raw);var r=CanonicalJson.Parse(raw,131072);
            Require(hashes.Add(hash)&&hash==Text(roles[i],"rawSha256")&&hash==Text(processes[i],"processReceiptHash"),"ComparisonExecutionRoleHash","/execution/roles/"+i);
            Require(Text(r,"schema")=="chdl-m13-current-function-role-receipt-v1"&&Text(r,"role")==CurrentProcessRoles[i]&&Text(r,"candidateId")==candidate&&Text(r,"variant")==variant&&r.GetProperty("seed").GetInt32()==seed&&
                Text(r,"executionId")==Text(side,"currentExecutionId")&&Text(r,"routeJobId")==job&&Text(r,"routeAttemptId")==attempt&&Text(r,"routeJobPlanHash")==plan&&
                Text(r,"sourceExecutorBindingHash")==binding.Execution.ExpectedExecutorBindingHash&&r.GetProperty("actuallyStarted").GetBoolean()&&r.GetProperty("trustedFixedExecutorClosure").GetBoolean(),"ComparisonExecutionCaller","/execution/roles/"+i);
            var m=r.GetProperty("measurement");Require(Text(m,"processCode")=="ProcessCompleted"&&m.GetProperty("exitCode").GetInt32()==0&&m.GetProperty("terminationConfirmed").GetBoolean(),"ComparisonExecutionProcess","/execution/roles/"+i);
            foreach(string key in new[]{"nativeReceiptRawSha256","commandRawSha256","exitRawSha256","inheritedNativeGuardRawSha256"})Hash(Text(r,key));
            if(relocation&&CurrentProcessRoles[i]=="mapping-synthesis")Require(Text(r,"nativeReceiptRawSha256")==Ecp5PhysicalTimingWire.HashText(proof.MappedSynthesisProcessJson!),
                "ComparisonRelocationProducer","/execution/roles/mapping-synthesis");
        }
    }
    internal sealed class ExecutionScope
    {
        internal Ecp5PhysicalComparisonInputV2 Input{get;}
        internal long LastObservationMilliseconds=>Input.ExperimentBinding.Execution.Profile switch{
            Ecp5PhysicalComparisonExecutionProfile.IndependentCleanAcceptance1280MiB192MiBV7=>17999999,
            Ecp5PhysicalComparisonExecutionProfile.IndependentCleanAcceptance1280MiB160MiBV6=>12599999,
            Ecp5PhysicalComparisonExecutionProfile.IndependentCleanAcceptance1GiB128MiBV5=>10799999,
            Ecp5PhysicalComparisonExecutionProfile.IndependentCleanAcceptance1GiBV4=>7199999,
            Ecp5PhysicalComparisonExecutionProfile.IndependentCleanAcceptance768MiBV3=>4499999,_=>3599999};
        internal long ProjectRetentionBytes=>Input.ExperimentBinding.Execution.Profile==Ecp5PhysicalComparisonExecutionProfile.IndependentCleanAcceptance1280MiB192MiBV7?1342177280:Input.ExperimentBinding.Execution.Profile==Ecp5PhysicalComparisonExecutionProfile.IndependentCleanAcceptance1280MiB160MiBV6?1342177280:UsesMappedRelocation(Input.ExperimentBinding.Execution.Profile)?1073741824:805306368;
        internal bool RelocationAllowed=>UsesMappedRelocation(Input.ExperimentBinding.Execution.Profile);
        internal ExecutionScope(Ecp5PhysicalComparisonInputV2 input)
        {
            ArgumentNullException.ThrowIfNull(input);_=ExecutionBindingIdentity(input.ExperimentBinding);
            Require(input.ExperimentBinding.Execution.Profile!=Ecp5PhysicalComparisonExecutionProfile.AgentPilot512MiBV48,"AgentPilotComparisonUnsupported","/execution/profile");
            Hash(input.ExpectedStoreConfigurationHash);
            Require(input.Candidates is not null&&input.Candidates.Count==4,"ComparisonRoster","/candidates");
            Ecp5PhysicalComparisonCandidateV2 Copy(Ecp5PhysicalComparisonCandidateV2 c){ArgumentNullException.ThrowIfNull(c);return c with{ExecutionEvidence=SnapshotEvidence(c.ExecutionEvidence),Candidate=c.Candidate with{SuccessProof=c.Candidate.SuccessProof is null?null:SnapshotProof(c.Candidate.SuccessProof)}};}
            Input=input with{Candidates=Array.AsReadOnly(input.Candidates.Take(5).Select(Copy).ToArray()),FinalRepeat=input.FinalRepeat is null?null:Copy(input.FinalRepeat)};
            ValidateRoster(Input.Candidates.Select(c=>c.Candidate).ToArray());
            Require(Ecp5PhysicalTimingWire.HashText(input.OriginalPolicyJson)==PolicyHash&&Ecp5PhysicalTimingWire.HashText(input.ExecutionPolicyJson)==input.ExperimentBinding.Execution.ExecutionPolicyRawHash,"ComparisonExecutionPolicy","/execution/policy");
            _=CanonicalJson.Parse(input.ExecutionPolicyJson,1048576);
            if(input.ExperimentBinding.Execution.Profile==Ecp5PhysicalComparisonExecutionProfile.IndependentCleanAcceptance1280MiB192MiBV7)
                Require(input.PriorExperimentChargedMilliseconds is >=0 and <=7200000&&input.ExperimentElapsedMilliseconds is >=0 and <18000000&&
                    input.ExplorationElapsedMilliseconds>=0&&input.ExplorationElapsedMilliseconds<=input.ExperimentElapsedMilliseconds&&
                    (input.FinalRepeat is not null||input.ExplorationElapsedMilliseconds==input.ExperimentElapsedMilliseconds)&&
                    checked(input.PriorExperimentChargedMilliseconds+input.ExperimentElapsedMilliseconds)<=25200000,"ComparisonExecutionBudget","/execution/clock");
            else if(input.ExperimentBinding.Execution.Profile==Ecp5PhysicalComparisonExecutionProfile.IndependentCleanAcceptance1280MiB160MiBV6)
                Require(input.PriorExperimentChargedMilliseconds is >=0 and <=7200000&&input.ExperimentElapsedMilliseconds is >=0 and <12600000&&
                    input.ExplorationElapsedMilliseconds>=0&&input.ExplorationElapsedMilliseconds<=input.ExperimentElapsedMilliseconds&&
                    (input.FinalRepeat is not null||input.ExplorationElapsedMilliseconds==input.ExperimentElapsedMilliseconds)&&
                    checked(input.PriorExperimentChargedMilliseconds+input.ExperimentElapsedMilliseconds)<=19800000,"ComparisonExecutionBudget","/execution/clock");
            else if(input.ExperimentBinding.Execution.Profile==Ecp5PhysicalComparisonExecutionProfile.IndependentCleanAcceptance1GiB128MiBV5)
                Require(input.PriorExperimentChargedMilliseconds is >=0 and <=7200000&&input.ExperimentElapsedMilliseconds is >=0 and <10800000&&
                    input.ExplorationElapsedMilliseconds>=0&&input.ExplorationElapsedMilliseconds<=input.ExperimentElapsedMilliseconds&&
                    (input.FinalRepeat is not null||input.ExplorationElapsedMilliseconds==input.ExperimentElapsedMilliseconds)&&
                    checked(input.PriorExperimentChargedMilliseconds+input.ExperimentElapsedMilliseconds)<=18000000,"ComparisonExecutionBudget","/execution/clock");
            else if(input.ExperimentBinding.Execution.Profile==Ecp5PhysicalComparisonExecutionProfile.IndependentCleanAcceptance1GiBV4)
                Require(input.PriorExperimentChargedMilliseconds is >=0 and <=7200000&&input.ExperimentElapsedMilliseconds is >=0 and <7200000&&
                    input.ExplorationElapsedMilliseconds>=0&&input.ExplorationElapsedMilliseconds<=input.ExperimentElapsedMilliseconds&&
                    (input.FinalRepeat is not null||input.ExplorationElapsedMilliseconds==input.ExperimentElapsedMilliseconds)&&
                    checked(input.PriorExperimentChargedMilliseconds+input.ExperimentElapsedMilliseconds)<=14400000,"ComparisonExecutionBudget","/execution/clock");
            else if(input.ExperimentBinding.Execution.Profile==Ecp5PhysicalComparisonExecutionProfile.IndependentCleanAcceptance768MiBV3)
                Require(input.PriorExperimentChargedMilliseconds is >=0 and <=7200000&&input.ExperimentElapsedMilliseconds is >=0 and <4500000&&
                    input.ExplorationElapsedMilliseconds>=0&&input.ExplorationElapsedMilliseconds<=input.ExperimentElapsedMilliseconds&&
                    (input.FinalRepeat is not null||input.ExplorationElapsedMilliseconds==input.ExperimentElapsedMilliseconds)&&
                    checked(input.PriorExperimentChargedMilliseconds+input.ExperimentElapsedMilliseconds)<=10800000,"ComparisonExecutionBudget","/execution/clock");
            else
                Require(input.PriorExperimentChargedMilliseconds is >=0 and <=3600000&&input.ExperimentElapsedMilliseconds is >=0 and <3600000&&
                    input.ExplorationElapsedMilliseconds>=0&&input.ExplorationElapsedMilliseconds<=input.ExperimentElapsedMilliseconds&&
                    (input.FinalRepeat is not null||input.ExplorationElapsedMilliseconds==input.ExperimentElapsedMilliseconds)&&
                    checked(input.PriorExperimentChargedMilliseconds+input.ExperimentElapsedMilliseconds)<=7200000,"ComparisonExecutionBudget","/execution/clock");
        }
        internal string InputHash(Ecp5PhysicalComparisonInput original)
        {
            var value=Input with{FinalRepeat=original.FinalRepeat is null?null:Input.FinalRepeat,ExperimentElapsedMilliseconds=original.FinalRepeat is null?Input.ExplorationElapsedMilliseconds:Input.ExperimentElapsedMilliseconds};string raw=JsonSerializer.Serialize(new{schema=ExecutionInputVersion,input=value},Json);
            Require(Utf8.GetByteCount(raw)<=MaxInputBytes,"ComparisonLimit","/input");return CanonicalJson.Hash(CanonicalJson.Parse(raw,MaxInputBytes));
        }
        internal void ValidateEvidence(Ecp5PhysicalComparisonCandidate candidate)
        {
            var candidates=Input.FinalRepeat is{ } final?Input.Candidates.Append(final):Input.Candidates;
            var matches=candidates.Where(c=>c.Candidate.ExpectedJobResultHash==candidate.ExpectedJobResultHash&&c.Candidate.JobResultJson==candidate.JobResultJson).Take(2).ToArray();
            Require(matches.Length==1,"ComparisonReusedExecution","/execution/job");var wrapper=matches[0];
            Require(Text(CanonicalJson.Parse(wrapper.ExecutionEvidence.ReservationContextJson,65536),"storeConfigurationHash")==Input.ExpectedStoreConfigurationHash,"ComparisonExecutionStore","/execution/storeConfigurationHash");
            bool exploration=Input.Candidates.Contains(wrapper);long end=Long(CanonicalJson.Parse(candidate.ObservationJson,65536),"candidateEndMilliseconds");
            Require(end<=(exploration?Input.ExplorationElapsedMilliseconds:Input.ExperimentElapsedMilliseconds),"ComparisonExecutionBudget","/execution/clock/observedCandidateEnd");
            CheckExecutionEvidence(candidate,wrapper.ExecutionEvidence,Input.ExperimentBinding);
        }
        internal EdaDocument BindReport(EdaDocument original)
        {
            var node=JsonNode.Parse(original.Data.GetRawText())!.AsObject();node.Remove("recordIntegrity");node["schema"]=ExecutionReportVersion;
            node["executionProfile"]=JsonNode.Parse(ExecutionProfile(Input.ExperimentBinding.Execution.Profile).Data.GetRawText());
            node["experimentBinding"]=JsonSerializer.SerializeToNode(Input.ExperimentBinding,Json);node["experimentBindingHash"]=ExecutionBindingIdentity(Input.ExperimentBinding);
            node["executionPolicyRawHash"]=Input.ExperimentBinding.Execution.ExecutionPolicyRawHash;
            node["expectedStoreConfigurationHash"]=Input.ExpectedStoreConfigurationHash;
            node["storeConfigurationAuthentication"]="ActualOwnedConstructorAndCallerRetainedRawIdentity";
            long elapsed=original.Data.GetProperty("finalRepeat").ValueKind==JsonValueKind.Null?Input.ExplorationElapsedMilliseconds:Input.ExperimentElapsedMilliseconds;
            node["experimentClock"]=JsonSerializer.SerializeToNode(new{priorExperimentChargedMilliseconds=Input.PriorExperimentChargedMilliseconds,
                explorationSnapshotMilliseconds=Input.ExplorationElapsedMilliseconds,experimentElapsedMilliseconds=elapsed,cumulativeProjectExperimentMilliseconds=checked(Input.PriorExperimentChargedMilliseconds+elapsed),
                clockScope=original.Data.GetProperty("finalRepeat").ValueKind==JsonValueKind.Null?"FrozenExplorationSnapshot":"CurrentFinalComparisonSnapshot",originalExperimentPromoted=false,newExperimentClock=true},Json);
            return Seal(CanonicalJson.Parse(node.ToJsonString(),32*1024*1024-200));
        }
    }
}
