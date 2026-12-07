using System.Globalization;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using CSharpHDL.Protocol;

namespace CSharpHDL.Eda;

public sealed record Ecp5PhysicalComparisonCandidate(string CandidateId,string Variant,int Seed,string ConfigurationHash,
    string ParentMappingReportJson,string JobResultJson,string ExpectedJobResultHash,Ecp5PhysicalMetricInput? MetricInput,
    string? ExpectedMetricInputHash,string? NormalizedMetricsJson,string ObservationJson,Ecp5PhysicalComparisonSuccessProof? SuccessProof=null);
public sealed record Ecp5PhysicalComparisonInput(string PolicyJson,IReadOnlyList<Ecp5PhysicalComparisonCandidate> Candidates,
    Ecp5PhysicalComparisonCandidate? FinalRepeat=null);
public sealed record Ecp5PhysicalComparisonResult(EdaDocument Document,string Code,int ExitCode,bool Complete,bool FinalistQualified);
public sealed class Ecp5PhysicalComparisonException(string code,string location,string message):Exception(message)
{public string Code{get;}=code;public string Location{get;}=location;}
internal sealed record Ecp5PhysicalRankingValue(string CandidateId,int MappedLut4,decimal HoldPs,decimal SetupPs,bool Qualified=true);

/// <summary>
/// Pure selection of exact conditional software candidates. Callers retain and
/// authenticate original process/artifact observations; this API has no I/O,
/// process, cache, scheduling, hardware or programming authority.
/// </summary>
public static partial class Ecp5PhysicalComparison
{
    public const string Version="chdl.eda.ecp5-physical-comparison.v1";
    public const string ObservationVersion="chdl.eda.ecp5-comparison-observation.v1";
    public const string PolicyHash="682cda8fe16d1f6682447da5566ed56c69ff0e0ac9978aaa9e93302a81a840a8";
    private const string GoalHash="e25d1f8936e988333f725d910a0d91a94c288b2a6c3ed2795e6fa8b71c0086f1";
    private const int MaxInputBytes=128*1024*1024;
    private static readonly UTF8Encoding Utf8=new(false,true);
    private static readonly JsonSerializerOptions Json=new(){PropertyNamingPolicy=JsonNamingPolicy.CamelCase};
    private static readonly string[] Ids=["A1","B1","A2","B2"];
    private static readonly string[] ConfigurationFields=["variant","seed","sourceHash","modelHash","rtlHash","goalRawHash","policyRawHash","effectivePolicyRawHash","requirementsRawHash","observationRationaleHash","boardDeclarationHash","boardProfileRawHash","boardProfileHash","clockAssumptionsHash","pinDatabaseHash","timingDatabaseHash","nativeToolProfileHash","toolBindingsHash","resourceBindingsHash","managedAdapterHash","openStaExecutableHash","lpfHash","rootSdcHash","parentMappedJsonHash","preparedMappedJsonHash","physicalPreparationHash"];
    private static readonly string[] CommonFields=["sourceHash","modelHash","rtlHash","goalRawHash","policyRawHash","effectivePolicyRawHash","requirementsRawHash","observationRationaleHash","boardDeclarationHash","boardProfileRawHash","boardProfileHash","clockAssumptionsHash","pinDatabaseHash","timingDatabaseHash","nativeToolProfileHash","toolBindingsHash","resourceBindingsHash","managedAdapterHash","openStaExecutableHash","lpfHash","rootSdcHash"];
    private sealed record Row(string CandidateId,string Variant,int Seed,string ConfigurationHash,string JobId,string AttemptId,string JobPlanHash,
        string JobResultHash,string ParentMappingReportHash,string? MetricInputHash,string? MetricDocumentIdentity,string? MetricDocumentRawHash,
        string Code,bool TerminalVerified,bool MetricsComplete,bool GoalPassed,int MappedLut4,int MappedFlipFlops,int MappedCarryPairs,
        string MappingStructureHash,string? WorstRelevantHoldSlackPs,string? WorstRelevantSetupSlackPs,JsonElement? Metrics,
        JsonElement Observation,JsonElement MappedResources,string CommonIdentityHash,string? RouteCommonIdentityHash,JsonElement? FreshFunctionProof,string[] FreshProofIds);

    public static string InputIdentity(Ecp5PhysicalComparisonInput input)
    {
        try
        {
            input=Snapshot(input);ValidateRoster(input.Candidates);
            string raw=JsonSerializer.Serialize(input,Json);Require(Utf8.GetByteCount(raw)<=MaxInputBytes,"ComparisonLimit","/input");
            return CanonicalJson.Hash(CanonicalJson.Parse(raw,MaxInputBytes));
        }
        catch(Ecp5PhysicalComparisonException){throw;}
        catch(Exception e)when(Shape(e)){throw Error("ComparisonShape","/input","Complete bounded comparison input required.");}
    }
    public static string ConfigurationIdentity(Ecp5PhysicalMetricInput input)
    {
        try
        {
            Require(input.Preparation.HoldPreparation is not null,"ComparisonHoldPolicy","/configuration");
            var context=CanonicalJson.Parse(input.Preparation.ContextJson,65536);CanonicalJson.VerifyIntegrity(context);
            Require(Text(context,"schema")==Ecp5PhysicalManagedStages.HoldContextVersion&&Text(context,"goalRawHash")==GoalHash&&Text(context,"policyRawHash")==PolicyHash&&Text(context,"effectivePolicyRawHash")==Ecp5PhysicalManagedStages.HoldPolicyRawHash,"ComparisonOriginalIdentity","/configuration");
            Require(Text(context,"variant") is "A" or "B"&&Text(context,"seed") is "1" or "2","ComparisonCandidate","/configuration");
            return ProjectionHash(context,ConfigurationFields,"chdl.eda.ecp5-exact-comparison-configuration.v1");
        }
        catch(Ecp5PhysicalComparisonException){throw;}
        catch(Exception e)when(Shape(e)){throw Error("ComparisonShape","/configuration","Complete exact configuration required.");}
    }
    public static string ConfigurationIdentityFromPlan(Ecp5PhysicalRouteDocument plan)
    {
        try
        {
            ArgumentNullException.ThrowIfNull(plan);var data=plan.Data;CanonicalJson.VerifyIntegrity(data);
            Require(plan.Schema==Ecp5PhysicalRoutePlan.ComparisonVersion&&CanonicalJson.Hash(data,"recordIntegrity")==plan.Identity,"ComparisonConfigurationPlan","/plan");
            var context=data.GetProperty("context");string variant=Text(context,"variant"),seed=Text(context,"seed");
            Require(Text(context,"goalRawHash")==GoalHash&&Text(context,"policyRawHash")==PolicyHash&&Text(context,"effectivePolicyRawHash")==Ecp5PhysicalManagedStages.HoldPolicyRawHash,"ComparisonOriginalIdentity","/plan/context");
            Require(variant is "A" or "B"&&seed is "1" or "2"&&Text(data,"variant")==variant&&Text(data,"seed")==seed&&Text(data,"candidateId")==variant+seed,"ComparisonCandidate","/plan/context");
            return ProjectionHash(context,ConfigurationFields,"chdl.eda.ecp5-exact-comparison-configuration.v1");
        }
        catch(Ecp5PhysicalComparisonException){throw;}
        catch(Exception e)when(Shape(e)){throw Error("ComparisonShape","/plan","Complete original version170 passive comparison plan required.");}
    }
    public static Ecp5PhysicalComparisonResult Compare(Ecp5PhysicalComparisonInput input,string independentlyRetainedInputHash,CancellationToken token=default)
    {
        try{return CompareCore(input,independentlyRetainedInputHash,token);}
        catch(Ecp5PhysicalComparisonException){throw;}catch(OperationCanceledException){throw;}
        catch(Ecp5PhysicalMetricException e){throw Error("ComparisonMetric."+e.Code,e.Location,e.Message);}
        catch(Exception e)when(Shape(e)){throw Error("ComparisonShape","/input","Malformed or unsupported comparison evidence.");}
    }
    private static Ecp5PhysicalComparisonResult CompareCore(Ecp5PhysicalComparisonInput input,string expected,CancellationToken token,ExecutionScope? execution=null)
    {
        token.ThrowIfCancellationRequested();input=Snapshot(input);Hash(expected);string identity=execution?.InputHash(input)??InputIdentity(input);
        Require(identity==expected,"ComparisonStaleInput","/inputHash");
        Require(Ecp5PhysicalTimingWire.HashText(input.PolicyJson)==PolicyHash,"ComparisonPolicy","/policy");
        var rows=new List<Row>();var executionIds=new HashSet<string>(StringComparer.Ordinal);long previousEnd=0;
        foreach(var candidate in input.Candidates)
        {
            var row=Admit(candidate,token,execution);Serial(row.Observation,ref previousEnd);Fresh(row,executionIds);rows.Add(row);
        }
        Require(rows.Select(r=>r.CommonIdentityHash).Distinct(StringComparer.Ordinal).Count()==1,"ComparisonMixedEnvironment","/candidates");
        Require(rows.Where(r=>r.RouteCommonIdentityHash is not null).Select(r=>r.RouteCommonIdentityHash).Distinct(StringComparer.Ordinal).Count()<=1,"ComparisonMixedEnvironment","/candidates/routes");
        bool structure=rows.Where(r=>r.Variant=="A").All(r=>r.MappedCarryPairs>0)&&rows.Where(r=>r.Variant=="B").All(r=>r.MappedCarryPairs==0)
            &&rows.Where(r=>r.Variant=="A").Select(r=>r.MappingStructureHash).Distinct().Count()==1
            &&rows.Where(r=>r.Variant=="B").Select(r=>r.MappingStructureHash).Distinct().Count()==1
            &&rows[0].MappingStructureHash!=rows[1].MappingStructureHash;
        Require(structure,"ComparisonVariantStructure","/mappedStructure");
        bool freshStructure=rows.Any(r=>r.Variant=="A"&&r.FreshFunctionProof is not null)&&rows.Any(r=>r.Variant=="B"&&r.FreshFunctionProof is not null);
        bool complete=rows.All(r=>r.TerminalVerified)&&freshStructure;
        var ranked=Rank(rows.Where(r=>complete&&r.GoalPassed&&r.TerminalVerified&&r.MetricsComplete).Select(r=>new Ecp5PhysicalRankingValue(r.CandidateId,r.MappedLut4,Number(r.WorstRelevantHoldSlackPs!),Number(r.WorstRelevantSetupSlackPs!))));
        Row? winner=complete&&ranked.Count>0?rows.Single(r=>r.CandidateId==ranked[0].CandidateId):null;
        string selectionCode=!complete?"ExplorationIncomplete":winner is null?"NoQualifiedCandidate":"FinalRepeatRequired";
        var explorationInput=input with{FinalRepeat=null};string explorationIdentity=execution?.InputHash(explorationInput)??InputIdentity(explorationInput);
        EdaDocument selection=Report(explorationIdentity,rows,ranked,winner,null,selectionCode,complete,false,null);
        if(execution is not null)selection=execution.BindReport(selection);
        if(input.FinalRepeat is null)return new(selection,selectionCode,42,complete,false);
        Require(winner is not null,"ComparisonNoFinalist","/finalRepeat");
        var final=Admit(input.FinalRepeat,token,execution);Serial(final.Observation,ref previousEnd);Fresh(final,executionIds);
        Require(final.CandidateId==winner.CandidateId&&final.Variant==winner.Variant&&final.Seed==winner.Seed&&final.ConfigurationHash==winner.ConfigurationHash&&final.CommonIdentityHash==winner.CommonIdentityHash&&(final.RouteCommonIdentityHash is null||final.RouteCommonIdentityHash==winner.RouteCommonIdentityHash),"ComparisonFinalistConfiguration","/finalRepeat");
        Require(final.ParentMappingReportHash==winner.ParentMappingReportHash&&final.MappingStructureHash==winner.MappingStructureHash,"ComparisonFinalistConfiguration","/finalRepeat/parent");
        bool qualified=final.TerminalVerified&&final.MetricsComplete&&final.GoalPassed;
        string code=qualified?"FinalistQualified":"FinalRepeatFailed";
        var report=Report(identity,rows,ranked,winner,final,code,complete,qualified,selection.Identity);
        return new(execution?.BindReport(report)??report,code,qualified?0:42,complete,qualified);
    }
    private static EdaDocument Report(string inputHash,IReadOnlyList<Row> rows,IReadOnlyList<Ecp5PhysicalRankingValue> ranked,Row? winner,Row? final,string code,bool complete,bool qualified,string? selectionDecisionHash)
    {
        object? selected=winner is null?null:new{candidateId=winner.CandidateId,variant=winner.Variant,seed=winner.Seed,configurationHash=winner.ConfigurationHash,explorationJobId=winner.JobId,explorationAttemptId=winner.AttemptId,explorationJobPlanHash=winner.JobPlanHash};
        return Seal(new{schema=Version,inputHash,policyRawHash=PolicyHash,goalRawHash=GoalHash,effectivePolicyRawHash=Ecp5PhysicalManagedStages.HoldPolicyRawHash,
            code,exitCode=qualified?0:42,complete,finalistQualified=qualified,explorationAttempts=4,finalRepeatAttempts=final is null?0:1,maximumAttempts=5,
            candidates=rows,ranking=ranked.Select(r=>new{r.CandidateId,r.MappedLut4,holdPs=Format(r.HoldPs),setupPs=Format(r.SetupPs),r.Qualified}).ToArray(),selected,finalRepeat=final,selectionDecisionHash,
            rankingRule=new[]{"actualMappedLut4Count:Ascending","worstRelevantHoldSlackPs:Descending","worstRelevantSetupSlackPs:Descending","candidateId:OrdinalAscending"},
            allFourSeedOutcomesRetained=true,allFourTerminal=rows.All(r=>r.TerminalVerified),actualTwoVariantStructure=rows.Any(r=>r.Variant=="A"&&r.FreshFunctionProof is not null)&&rows.Any(r=>r.Variant=="B"&&r.FreshFunctionProof is not null),oneSeedDoesNotProveAllSeeds=true,stageResourcesAreNeverInterchanged=true,runtimeOrRssUsedAsTieBreaker=false,
            clock=new{id="root",periodPs="40000",setupUncertaintyPs="600",holdUncertaintyPs="600"},corner=Ecp5PhysicalMetrics.Corner,
            scope="ConditionalSoftwareComparisonAndExactFreshFinalRepeatOnly",sampledProcessEvidenceScope="CallerAuthenticatedTrustedWorkerSamples_NotContinuousHostileProcessIsolation",
            callerMustAuthenticateAllOriginalArtifacts=true,physicalClockQualified=false,physicalRailCarrierQualified=false,physicalPvtQualified=false,physicalPowerUpQualified=false,
            observedHardwareQualified=false,fullMilestoneGoalQualified=false,programmingAuthority=false,toolLaunches=0});
    }
    private static Row Admit(Ecp5PhysicalComparisonCandidate c,CancellationToken token,ExecutionScope? execution=null)
    {
        token.ThrowIfCancellationRequested();ValidateCandidate(c);Hash(c.ConfigurationHash);Hash(c.ExpectedJobResultHash);
        Require(Ecp5PhysicalTimingWire.HashText(c.JobResultJson)==c.ExpectedJobResultHash,"ComparisonStaleJob","/candidates/"+c.CandidateId);
        var job=CanonicalJson.Parse(c.JobResultJson,4*1024*1024);var status=job.GetProperty("status");
        Require(Text(job,"schema")=="chdl-m13-routing-actual-job-v1"&&Text(job,"goalHash")==GoalHash&&Text(job,"variant")==c.Variant&&job.GetProperty("seed").GetInt32()==c.Seed,"ComparisonJobIdentity","/job");
        if(!job.GetProperty("actualJobStarted").GetBoolean())ValidatePreflight(job,c.MetricInput is not null);
        string jobId=Text(status,"jobId"),attemptId=Text(status,"attemptId"),plan=Text(status,"jobPlanHash");GuidValue(jobId);GuidValue(attemptId);Hash(plan);
        execution?.ValidateEvidence(c);
        var observation=ValidateObservation(c.ObservationJson,job,execution is not null,execution?.LastObservationMilliseconds??3599999,execution?.ProjectRetentionBytes??536870912);var mapped=MappedResources(c.ParentMappingReportJson,c.Variant);
        string common=ParentCommonIdentity(c.ParentMappingReportJson);
        string code=Text(status,"code"),lifecycle=Text(status,"lifecycle");
        bool terminated=observation.GetProperty("terminationConfirmed").GetBoolean();bool terminal=lifecycle is "Completed" or "Failed" or "Cancelled" or "Interrupted";
        Require(terminal,"ComparisonNonterminal","/job/status/lifecycle");
        if(c.MetricInput is null)
        {
            Require(c.ExpectedMetricInputHash is null&&c.NormalizedMetricsJson is null,"ComparisonMetricShape","/metrics");
            Require(lifecycle!="Completed"&&!status.GetProperty("bitstreamProduced").GetBoolean(),"ComparisonMissingMetrics","/metrics");
            // No missing metric, failed native process, cancellation or positive
            // process code can become a rankable candidate through this branch.
            var partial=c.SuccessProof is null?((JsonElement Report,string[] Ids)?)null:CheckCurrentFunctionProof(c,jobId,attemptId,plan,execution?.RelocationAllowed??false);
            return new(c.CandidateId,c.Variant,c.Seed,c.ConfigurationHash,jobId,attemptId,plan,c.ExpectedJobResultHash,Ecp5PhysicalTimingWire.HashText(c.ParentMappingReportJson),null,null,null,
                code,terminal&&terminated,false,false,mapped.Lut,mapped.Ff,mapped.Carry,mapped.Structure,null,null,null,observation,mapped.Resources,common,null,partial?.Report,partial?.Ids??[]);
        }
        Require(c.ExpectedMetricInputHash is not null&&c.NormalizedMetricsJson is not null,"ComparisonMetricShape","/metrics");
        Require(c.MetricInput.JobResultJson==c.JobResultJson&&c.MetricInput.Preparation.ParentMappingReportJson==c.ParentMappingReportJson,"ComparisonMixedJob","/metrics");
        Require(ConfigurationIdentity(c.MetricInput)==c.ConfigurationHash,"ComparisonConfiguration","/configurationHash");
        var normalized=Ecp5PhysicalMetrics.Normalize(c.MetricInput,c.ExpectedMetricInputHash!,token);var supplied=CanonicalJson.Parse(c.NormalizedMetricsJson!,4*1024*1024);CanonicalJson.VerifyIntegrity(supplied);
        Require(CanonicalJson.Canonical(supplied)==CanonicalJson.Canonical(normalized.Document.Data),"ComparisonMetricReport","/normalizedMetrics");
        var m=normalized.Document.Data;var identities=m.GetProperty("identities");
        Require(Text(identities,"variant")==c.Variant&&Text(identities,"seed")==c.Seed.ToString(CultureInfo.InvariantCulture)&&Text(identities,"jobId")==jobId&&Text(identities,"attemptId")==attemptId&&Text(identities,"jobPlanHash")==plan,"ComparisonMixedJob","/metrics/identities");
        Require(Text(identities,"effectivePolicyRawHash")==Ecp5PhysicalManagedStages.HoldPolicyRawHash&&Text(identities,"policyRawHash")==PolicyHash&&Text(identities,"goalRawHash")==GoalHash,"ComparisonOriginalIdentity","/metrics/identities");
        Require(Text(m,"stage")=="PackedRoutedImplementation"&&Text(m,"timeUnit")=="ps"&&Text(m.GetProperty("declaration"),"kind")=="ActualFinal"&&m.GetProperty("corner").GetProperty("supported").GetBoolean()&&Text(m.GetProperty("corner"),"name")==Ecp5PhysicalMetrics.Corner,"ComparisonMetricScope","/metrics");
        string allCommon=ProjectionHash(identities,CommonFields,"chdl.eda.ecp5-comparison-common-environment.v1");
        var proof=CheckCurrentFunctionProof(c,jobId,attemptId,plan,execution?.RelocationAllowed??false);
        // Parent/common fields intentionally exclude runtime IDs and different
        // mapping/report identities, while Normalize verifies their raw lineage.
        string? hold=null,setup=null;
        if(normalized.Complete)
        {
            var timing=m.GetProperty("timing");hold=Format(Math.Min(Number(Text(timing,"minimumModeledHoldPs")),Number(Text(timing,"minimumNativeHoldPs"))));
            setup=Format(Math.Min(Number(Text(timing,"minimumModeledSetupPs")),Number(Text(timing,"minimumNativeSetupPs"))));
            Require((normalized.GoalPassed&&Number(hold)>=0&&Number(setup)>=0)||(!normalized.GoalPassed&&normalized.Code=="FailedTiming"&&(Number(hold)<0||Number(setup)<0)),"ComparisonSlackSign","/metrics/timing");
        }
        return new(c.CandidateId,c.Variant,c.Seed,c.ConfigurationHash,jobId,attemptId,plan,c.ExpectedJobResultHash,Ecp5PhysicalTimingWire.HashText(c.ParentMappingReportJson),c.ExpectedMetricInputHash,
            normalized.Document.Identity,Ecp5PhysicalTimingWire.HashText(c.NormalizedMetricsJson!),normalized.Code,terminal&&terminated,normalized.Complete,normalized.GoalPassed&&terminated,
            mapped.Lut,mapped.Ff,mapped.Carry,mapped.Structure,hold,setup,m,observation,mapped.Resources,common,allCommon,proof.Report,proof.Ids);
    }
    private static (int Lut,int Ff,int Carry,string Structure,JsonElement Resources) MappedResources(string raw,string variant)
    {
        var p=CanonicalJson.Parse(raw,1048576);Require(Text(p,"schema")=="chdl.ecp5-physical-mapping-verification.v1"&&p.GetProperty("success").GetBoolean()&&Text(p,"status")=="MappingObjectsVerified"&&Text(p,"stage")=="MappedSynthesis"&&Text(p,"units")=="PrimitiveCountsAndBitEndpoints","ComparisonMappedScope","/parentMapping");
        var context=p.GetProperty("context");Require(Text(context,"variant")==variant&&Text(context,"goalRawHash")==GoalHash&&Text(context,"policyRawHash")==PolicyHash,"ComparisonMappedIdentity","/parentMapping/context");
        var r=p.GetProperty("resourceMetrics");string[] names=["lut4","flipFlop","ccu2c","blockRam","dsp","pll"];
        foreach(string name in names)Require(r.GetProperty(name).TryGetInt32(out int n)&&n>=0,"ComparisonMappedResource","/parentMapping/resources/"+name);
        int lut=r.GetProperty("lut4").GetInt32(),ff=r.GetProperty("flipFlop").GetInt32(),carry=r.GetProperty("ccu2c").GetInt32();
        Require(lut<=512&&ff<=128&&carry<=64&&r.GetProperty("blockRam").GetInt32()==0&&r.GetProperty("dsp").GetInt32()==0&&r.GetProperty("pll").GetInt32()==0&&(variant=="A"?carry>0:carry==0),"ComparisonMappedResource","/parentMapping/resources");
        var cells=p.GetProperty("cellCounts");Require(Count(cells,"LUT4")==lut&&Count(cells,"TRELLIS_FF")==ff&&Count(cells,"CCU2C")==carry,"ComparisonMappedResource","/parentMapping/cellCounts");
        return(lut,ff,carry,CanonicalJson.Hash(cells),r);
    }
    private static string ParentCommonIdentity(string raw)
    {
        // Used only to retain failed slots with no complete route metrics. The
        // caller's common route observations remain independently hash-bound.
        var context=CanonicalJson.Parse(raw,1048576).GetProperty("context");
        return ProjectionHash(context,CommonFields.Where(f=>f is not("effectivePolicyRawHash" or "managedAdapterHash" or "openStaExecutableHash" or "lpfHash" or "rootSdcHash")),"chdl.eda.ecp5-comparison-mapped-environment.v1");
    }
    internal static IReadOnlyList<Ecp5PhysicalRankingValue> Rank(IEnumerable<Ecp5PhysicalRankingValue> values)
        =>values.Where(v=>v.Qualified&&v.MappedLut4>=0&&v.HoldPs>=0&&v.SetupPs>=0).OrderBy(v=>v.MappedLut4).ThenByDescending(v=>v.HoldPs).ThenByDescending(v=>v.SetupPs).ThenBy(v=>v.CandidateId,StringComparer.Ordinal).ToArray();
    internal static void ValidateRoster(IReadOnlyList<Ecp5PhysicalComparisonCandidate> candidates)
    {Require(candidates is not null&&candidates.Count==4&&candidates.Select(c=>c.CandidateId).SequenceEqual(Ids),"ComparisonRoster","/candidates");foreach(var c in candidates)ValidateCandidate(c);}
    private static void ValidateCandidate(Ecp5PhysicalComparisonCandidate c)
    {Require(c is not null&&Ids.Contains(c.CandidateId,StringComparer.Ordinal)&&c.Variant==c.CandidateId[..1]&&c.Seed==c.CandidateId[1]-'0',"ComparisonCandidate","/candidate");}
    internal static void ValidatePreflight(JsonElement job,bool hasMetric)
    {
        var status=job.GetProperty("status");string code=Text(status,"code");const string prefix="PreflightFailed.";
        Require(!job.GetProperty("actualJobStarted").GetBoolean()&&!hasMetric&&Text(status,"lifecycle")=="Failed"&&Text(status,"processOutcome")=="NotStarted"&&Text(status,"verificationOutcome")=="NotVerified"
            &&code.StartsWith(prefix,StringComparison.Ordinal)&&new[]{"SourceAdmission","SourceFunction","PreparedFunction","Mapping","Deadline","Cancelled","Controller","AdmissionBudget"}.Contains(code[prefix.Length..],StringComparer.Ordinal)
            &&status.GetProperty("exitCode").ValueKind==JsonValueKind.Null&&status.GetProperty("completedStages").GetInt32()==0&&!status.GetProperty("bitstreamProduced").GetBoolean()
            &&job.GetProperty("stages").GetArrayLength()==0&&job.GetProperty("artifacts").GetArrayLength()==0,"ComparisonPreflightScope","/job/preflight");
    }
    private static Ecp5PhysicalComparisonInput Snapshot(Ecp5PhysicalComparisonInput input)
    {ArgumentNullException.ThrowIfNull(input);Require(input.Candidates is not null&&input.Candidates.Count==4,"ComparisonRoster","/candidates");return input with{Candidates=input.Candidates.Take(5).ToArray()};}
    internal static JsonElement ValidateObservation(string raw,JsonElement job)
        =>ValidateObservation(raw,job,false);
    internal static JsonElement ValidateObservation(string raw,JsonElement job,bool independentExperiment)
        =>ValidateObservation(raw,job,independentExperiment,3599999);
    private static JsonElement ValidateObservation(string raw,JsonElement job,bool independentExperiment,long lastObservationMilliseconds)
        =>ValidateObservation(raw,job,independentExperiment,lastObservationMilliseconds,independentExperiment?805306368:536870912);
    private static JsonElement ValidateObservation(string raw,JsonElement job,bool independentExperiment,long lastObservationMilliseconds,long projectRetentionBytes)
    {
        var o=CanonicalJson.Parse(raw,65536);Keys(o,"schema","candidateStartMilliseconds","candidateEndMilliseconds","sampledGroupRssBytes","sampledGlobalRssBytes","sampledGroupProcesses","sampledGlobalProcesses","workBytes","scratchBytes","aggregateOwnedBytes","samplingComplete","terminationConfirmed","edaPipelineMilliseconds","preRouteStages","stages");
        Require(Text(o,"schema")==ObservationVersion,"ComparisonObservation","/observation/schema");
        long start=Bound(o,"candidateStartMilliseconds",lastObservationMilliseconds),end=Bound(o,"candidateEndMilliseconds",lastObservationMilliseconds);Require(end>=start&&end-start<600000,"ComparisonBudget","/observation/candidateTime");
        _=Bound(o,"sampledGroupRssBytes",2147483648);_=Bound(o,"sampledGlobalRssBytes",4294967296);_=Bound(o,"sampledGroupProcesses",8);_=Bound(o,"sampledGlobalProcesses",16);
        Require(Long(o,"sampledGlobalRssBytes")>=Long(o,"sampledGroupRssBytes")&&Long(o,"sampledGlobalProcesses")>=Long(o,"sampledGroupProcesses"),"ComparisonObservation","/observation/global");
        _=Bound(o,"workBytes",independentExperiment?46137344:67108864);_=Bound(o,"scratchBytes",independentExperiment?4194304:16777216);_=Bound(o,"aggregateOwnedBytes",projectRetentionBytes);
        Require(o.GetProperty("samplingComplete").GetBoolean(),"ComparisonObservationIncomplete","/observation/samplingComplete");_=o.GetProperty("terminationConfirmed").GetBoolean();
        var stages=o.GetProperty("stages");Require(stages.ValueKind==JsonValueKind.Array&&stages.GetArrayLength()<=5,"ComparisonObservation","/observation/stages");
        var expected=job.GetProperty("stages").EnumerateArray().Select(s=>Text(s,"stageId")).ToArray();var actual=stages.EnumerateArray().Select(s=>Text(s,"stageId")).ToArray();Require(expected.SequenceEqual(actual)&&actual.Distinct(StringComparer.Ordinal).Count()==actual.Length,"ComparisonObservationStage","/observation/stages");
        long total=0;foreach(var stage in stages.EnumerateArray()){Keys(stage,"stageId","milliseconds","stdoutBytes","stderrBytes");total+=Bound(stage,"milliseconds",60000);_=Bound(stage,"stdoutBytes",4194304);_=Bound(stage,"stderrBytes",1048576);}
        long eda=Bound(o,"edaPipelineMilliseconds",299999);Require(eda<=end-start,"ComparisonBudget","/observation/edaPipelineMilliseconds");
        var pre=o.GetProperty("preRouteStages");Require(pre.ValueKind==JsonValueKind.Array&&pre.GetArrayLength()<=CurrentProcessRoles.Length,"ComparisonObservationStage","/observation/preRouteStages");
        Require(pre.EnumerateArray().Select(s=>Text(s,"stageId")).SequenceEqual(CurrentProcessRoles.Take(pre.GetArrayLength())),"ComparisonObservationStage","/observation/preRouteStages");
        long mapping=0;foreach(var stage in pre.EnumerateArray())
        {Keys(stage,"stageId","milliseconds","stdoutBytes","stderrBytes");long ms=Bound(stage,"milliseconds",60000);total+=ms;if(Text(stage,"stageId").StartsWith("mapping-",StringComparison.Ordinal))mapping+=ms;_=Bound(stage,"stdoutBytes",4194304);_=Bound(stage,"stderrBytes",1048576);}
        Require(total<=end-start&&mapping+stages.EnumerateArray().Sum(s=>Long(s,"milliseconds"))<=eda,"ComparisonBudget","/observation/stageTime");
        if(job.GetProperty("stages").GetArrayLength()>0)Require(pre.GetArrayLength()==CurrentProcessRoles.Length,"ComparisonObservationStage","/observation/preRouteStages");
        return o;
    }
    private static void Serial(JsonElement observation,ref long previousEnd)
    {long start=Long(observation,"candidateStartMilliseconds");Require(start>=previousEnd,"ComparisonParallelOrReordered","/observation/start");previousEnd=Long(observation,"candidateEndMilliseconds");}
    private static void Fresh(Row row,HashSet<string> seen)
    {Require(seen.Add("job:"+row.JobId)&&seen.Add("attempt:"+row.AttemptId)&&seen.Add("plan:"+row.JobPlanHash),"ComparisonReusedExecution","/execution");foreach(string id in row.FreshProofIds)Require(seen.Add(id),"ComparisonStaleFunctionProof","/currentFunctionProof/execution");}
    private static string ProjectionHash(JsonElement context,IEnumerable<string> fields,string schema)
    {
        var values=new SortedDictionary<string,string>(StringComparer.Ordinal);foreach(string field in fields){string value=Text(context,field);if(field is not("variant" or "seed"))Hash(value);values.Add(field,value);}
        return CanonicalJson.Hash(CanonicalJson.Parse(JsonSerializer.Serialize(new{schema,values},Json)));
    }
    private static EdaDocument Seal(object value)
    {
        var p=CanonicalJson.Parse(JsonSerializer.Serialize(value,Json),32*1024*1024-200);string text=CanonicalJson.Canonical(p);text=text[..^1]+",\"recordIntegrity\":{\"algorithm\":\"sha256\",\"payloadHash\":\""+CanonicalJson.Hash(p)+"\"}}";return new(CanonicalJson.Parse(text,32*1024*1024));
    }
    private static int Count(JsonElement cells,string name)=>cells.TryGetProperty(name,out var value)?value.GetInt32():0;
    private static long Bound(JsonElement o,string name,long max){long value=Long(o,name);Require(value>=0&&value<=max,"ComparisonBudget","/observation/"+name);return value;}
    private static long Long(JsonElement o,string name){var v=o.GetProperty(name);Require(v.ValueKind==JsonValueKind.Number&&v.TryGetInt64(out _),"ComparisonObservation","/observation/"+name);return v.GetInt64();}
    private static string Text(JsonElement e,string name)=>e.GetProperty(name).GetString()??throw Error("ComparisonShape","/"+name,"Text required.");
    private static void GuidValue(string value)=>Require(Guid.TryParseExact(value,"D",out _),"ComparisonJobIdentity","/execution");
    private static void Hash(string value)=>Require(value is not null&&value.Length==64&&value.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f'),"ComparisonHash","/hash");
    private static void Keys(JsonElement e,params string[] fields)=>Require(e.ValueKind==JsonValueKind.Object&&e.EnumerateObject().Select(p=>p.Name).ToHashSet(StringComparer.Ordinal).SetEquals(fields),"ComparisonObservationShape","/observation");
    private static bool Shape(Exception e)=>e is ArgumentException or InvalidOperationException or JsonException or ProtocolContractException or OverflowException or FormatException or KeyNotFoundException or NullReferenceException;
    private static decimal Number(string value){Require(decimal.TryParse(value,NumberStyles.AllowLeadingSign|NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out decimal n)&&Math.Abs(n)<=1000000000000000m&&Format(n)==value,"ComparisonNumber","/timing");return n;}
    private static string Format(decimal value)=>value.ToString("0.############################",CultureInfo.InvariantCulture);
    private static void Require([DoesNotReturnIf(false)] bool ok,string code,string location){if(!ok)throw Error(code,location,"Original exact candidate, stage, measurement or finite experiment condition differs.");}
    private static Ecp5PhysicalComparisonException Error(string code,string location,string message)=>new(code,location,message);
}
