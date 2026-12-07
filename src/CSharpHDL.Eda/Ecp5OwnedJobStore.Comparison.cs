using System.Diagnostics;
using System.Text.Json;
using CSharpHDL.Protocol;
using static CSharpHDL.Eda.EdaJobFiles;

namespace CSharpHDL.Eda;

internal sealed partial class Ecp5OwnedJobStore<TTask> where TTask:class
{
    internal string ComparisonConfigurationIdentity=>StoreVersion==170?configurationHash:throw Error("ComparisonStoreRequired");
    internal string WriteExecutionContext(Reservation reservation,Ecp5PhysicalComparisonExperimentBinding binding)
    {
        if(StoreVersion!=170||!reservation.IsFor(this))throw Error("ComparisonReservationOwner");
        using var held=Lock(false);var state=ReadState();var r=state.Jobs.Single(j=>j.JobId==reservation.JobId);VerifyOwned(r);
        var plan=ReadPlan(r);string variant=plan.GetProperty("variant").GetString()!;int seed=int.Parse(plan.GetProperty("seed").GetString()!,System.Globalization.CultureInfo.InvariantCulture);
        var context=CanonicalJson.Seal(CanonicalJson.Parse(JsonSerializer.Serialize(new{schema=Ecp5PhysicalComparison.ReservationContextVersion,
            profileHash=Ecp5PhysicalComparison.ExecutionProfile(binding.Execution.Profile).Identity,experimentBindingHash=Ecp5PhysicalComparison.ExecutionBindingIdentity(binding),
            executionPolicyRawHash=binding.Execution.ExecutionPolicyRawHash,expectedExecutorBindingHash=binding.Execution.ExpectedExecutorBindingHash,
            experimentId=binding.Execution.ExperimentId,registrationIdentity=binding.RegistrationIdentity,ledgerRootHash=binding.LedgerRootHash,
            storeConfigurationHash=configurationHash,candidateId=r.CandidateId,variant,seed,jobId=r.JobId,attemptId=r.AttemptId,jobPlanHash=r.JobPlanHash,
            sourceExecutionClaimed=false,routeExecutionClaimed=false},Json)));
        string path=Path.Combine(reservation.JobRoot,Ecp5PhysicalComparison.ReservationContextPath);RejectLinks(path);
        if(File.Exists(path)||Directory.Exists(path))throw Error("ComparisonExecutionContextExists");Atomic(path,Utf8.GetBytes(CanonicalJson.Canonical(context)),65536);
        return CanonicalJson.Canonical(context);
    }
    internal string ReadExecutionContext(Reservation reservation,Ecp5PhysicalComparisonExperimentBinding binding)
    {
        if(StoreVersion!=170||!reservation.IsFor(this))throw Error("ComparisonReservationOwner");
        using var held=Lock(false);var state=ReadState();var r=state.Jobs.SingleOrDefault(j=>j.JobId==reservation.JobId)??throw Error("AbsentJob");VerifyOwned(r);
        string raw=Utf8.GetString(Read(Path.Combine(reservation.JobRoot,Ecp5PhysicalComparison.ReservationContextPath),65536));var c=CanonicalJson.Parse(raw,65536);
        if(c.GetProperty("storeConfigurationHash").GetString()!=configurationHash)throw Error("ComparisonExecutionStore");
        var plan=ReadPlan(r);Ecp5PhysicalComparison.CheckReservationContext(raw,binding,r.CandidateId,plan.GetProperty("variant").GetString()!,int.Parse(plan.GetProperty("seed").GetString()!,System.Globalization.CultureInfo.InvariantCulture),
            r.JobId.ToString("D"),r.AttemptId.ToString("D"),r.JobPlanHash);return raw;
    }
    private static readonly string[] ComparisonOrder=["A1","B1","A2","B2"];
    private static string ComparisonSnapshot(Ecp5OwnedJobStatus status,IReadOnlyList<Ecp5StageStatus> stages,IReadOnlyList<EdaJobArtifact> artifacts,IReadOnlyList<Ecp5PhysicalComparisonStageMeasurement> measurements,string? preflightHash)
        =>CanonicalJson.Hash(CanonicalJson.Parse(JsonSerializer.Serialize(new{status,stages,artifacts,measurements,preflightHash},Json)));
    private void UpdateComparisonTerminal(State state,Record record)
    {
        if(StoreVersion!=170||Active(record.Lifecycle))return;
        var status=StatusOf(record);var stages=Array.AsReadOnly(record.Stages.Select(Copy).ToArray());var artifacts=Array.AsReadOnly(record.Artifacts.ToArray());
        var measurements=Array.AsReadOnly((record.ComparisonMeasurements??[]).ToArray());
        string? preflight=record.PreflightFiles is null?null:CanonicalJson.Hash(CanonicalJson.Parse(JsonSerializer.Serialize(record.PreflightFiles,Json)));
        var terminal=new Ecp5OwnedComparisonTerminal(status,stages,artifacts,measurements,preflight,ComparisonSnapshot(status,stages,artifacts,measurements,preflight));
        var list=state.ComparisonTerminals??throw Error("ComparisonTerminalLedger");int at=list.FindIndex(t=>t.Status.JobId==record.JobId);
        if(at<0)list.Add(terminal);else list[at]=terminal;
    }
    private void ValidateComparisonAdmission(State state,Ecp5OwnedAttemptRequest? attempt,Ecp5OwnedTaskInfo info)
    {
        if(attempt is null)throw Error("ComparisonAttemptPolicy");var ledger=state.AttemptLedger??throw Error("ComparisonAttemptLedger");
        if(ledger.Any(a=>a.KeyHash==Hash(Utf8.GetBytes(info.Key))))throw Error("ComparisonAttemptConsumedNoReplay");
        if(profile.AgentPilotSingleCandidate)
        {
            if(ledger.Count!=0)throw Error("AgentPilotAttemptConsumed");
            if(attempt.Scope!=Ecp5PhysicalRoutePlan.AgentPilotScope||attempt.Candidate!="A2")throw Error("AgentPilotCandidate");
            return;
        }
        if(ledger.Count>0)
        {
            var previous=ledger[^1];
            if(state.ComparisonTerminals?.Any(t=>t.Status.JobId==previous.JobId)!=true)throw Error("ComparisonPreviousNotTerminal");
            if(state.ComparisonArchives?.ContainsKey(previous.JobId)!=true||state.Jobs.Any(j=>j.JobId==previous.JobId))throw Error("ComparisonPreviousNotArchivedAndCleaned");
            VerifyAllComparisonArchives(state);
        }
        if(ledger.Count<4)
        {if(attempt.Scope!=Ecp5PhysicalRoutePlan.ComparisonScope||attempt.Candidate!=ComparisonOrder[ledger.Count])throw Error("ComparisonAttemptOrder");return;}
        if(ledger.Count>=5)throw Error("ComparisonAttemptLimit");
        var selected=state.FinalistSelection??throw Error("ComparisonFinalistNotAuthorized");
        if(attempt.Scope!=Ecp5PhysicalRoutePlan.FinalistScope||attempt.Candidate!=selected.Candidate)throw Error("ComparisonFinalistMismatch");
        var plan=info.Plan.Data;var contract=plan.GetProperty("comparison");
        if(contract.GetProperty("decisionHash").GetString()!=selected.DecisionHash||plan.GetProperty("variant").GetString()!=selected.Variant||plan.GetProperty("seed").GetString()!=selected.Seed.ToString(System.Globalization.CultureInfo.InvariantCulture))throw Error("ComparisonFinalistMismatch");
    }
    private void ValidateComparisonLedger(State state)
    {
        var ledger=state.AttemptLedger;var terminals=state.ComparisonTerminals;var archives=state.ComparisonArchives;
        int maximum=profile.AgentPilotSingleCandidate?1:5;
        if(ledger is null||terminals is null||archives is null||ledger.Count>maximum||terminals.Count>maximum||archives.Count>maximum||ledger.Any(a=>a is null)||terminals.Any(t=>t is null)||ledger.Select(a=>a.JobId).Distinct().Count()!=ledger.Count||ledger.Select(a=>a.KeyHash).Distinct(StringComparer.Ordinal).Count()!=ledger.Count||terminals.Select(t=>t.Status.JobId).Distinct().Count()!=terminals.Count)throw Error("ComparisonAttemptLedger");
        for(int n=0;n<ledger.Count;n++)
        {
            var a=ledger[n];string scope=profile.AgentPilotSingleCandidate?Ecp5PhysicalRoutePlan.AgentPilotScope:n<4?Ecp5PhysicalRoutePlan.ComparisonScope:Ecp5PhysicalRoutePlan.FinalistScope;
            string wanted=profile.AgentPilotSingleCandidate?"A2":n<4?ComparisonOrder[n]:state.FinalistSelection?.Candidate??throw Error("ComparisonFinalistNotAuthorized");
            if(a.Scope!=scope||a.Candidate!=wanted||a.JobId==Guid.Empty||!ValidHash(a.KeyHash)||!ValidHash(a.JobPlanHash))throw Error("ComparisonAttemptLedger");
            if(n>0&&!terminals.Any(t=>t.Status.JobId==ledger[n-1].JobId))throw Error("ComparisonAttemptLedger");
            var job=state.Jobs.SingleOrDefault(j=>j.JobId==a.JobId);
            if(job is not null&&(job.KeyHash!=a.KeyHash||job.JobPlanHash!=a.JobPlanHash||job.CandidateId!=a.Candidate))throw Error("ComparisonAttemptLedger");
            if(job is null&&!archives.ContainsKey(a.JobId))throw Error("ComparisonArchiveRequired");
        }
        foreach(var t in terminals)
        {
            var s=t.Status;var admission=ledger.SingleOrDefault(a=>a.JobId==s.JobId);
            if(admission is null||s.OwnerId!=state.OwnerId||s.JobPlanHash!=admission.JobPlanHash||s.CandidateId!=admission.Candidate||s.AttemptId==Guid.Empty||Active(s.Lifecycle)||t.Stages.Count>5||t.Artifacts.Count>128||t.StageMeasurements.Count>5||t.SnapshotHash!=ComparisonSnapshot(s,t.Stages,t.Artifacts,t.StageMeasurements,t.PreflightSnapshotHash))throw Error("ComparisonTerminalLedger");
            var job=state.Jobs.SingleOrDefault(j=>j.JobId==s.JobId);
            string? preflight=job?.PreflightFiles is null?null:CanonicalJson.Hash(CanonicalJson.Parse(JsonSerializer.Serialize(job.PreflightFiles,Json)));
            if(job is not null&&(Active(job.Lifecycle)||ComparisonSnapshot(StatusOf(job),job.Stages,job.Artifacts,job.ComparisonMeasurements??[],preflight)!=t.SnapshotHash))throw Error("ComparisonTerminalLedger");
        }
        if(state.Jobs.Any(j=>!ledger.Any(a=>a.JobId==j.JobId)||!Active(j.Lifecycle)&&!terminals.Any(t=>t.Status.JobId==j.JobId)))throw Error("ComparisonTerminalLedger");
        if(archives.Any(a=>!ValidHash(a.Value)||!terminals.Any(t=>t.Status.JobId==a.Key)))throw Error("ComparisonArchiveLedger");
        if(state.FinalistSelection is{ } selection)
        {
            if(profile.AgentPilotSingleCandidate)throw Error("AgentPilotFinalistUnsupported");
            if(ledger.Count<4||!ComparisonOrder.Contains(selection.Candidate,StringComparer.Ordinal)||selection.Candidate!=selection.Variant+selection.Seed.ToString(System.Globalization.CultureInfo.InvariantCulture)||!ValidHash(selection.DecisionHash)||!ValidHash(selection.InputHash)||!ValidHash(selection.ConfigurationHash))throw Error("ComparisonSelection");
            var document=CanonicalJson.Parse(selection.DecisionJson,1048576);CanonicalJson.VerifyIntegrity(document);
            if(CanonicalJson.Hash(document,"recordIntegrity")!=selection.DecisionHash)throw Error("ComparisonSelection");
        }
    }
    internal IReadOnlyList<Ecp5OwnedComparisonTerminal> ComparisonTerminals()
    {
        if(StoreVersion!=170)throw Error("ComparisonStoreRequired");if(!Exists())return [];
        using var held=Lock(false);var state=ReadState();return state.ComparisonTerminals!.Select(t=>t with{Stages=Array.AsReadOnly(t.Stages.Select(Copy).ToArray()),Artifacts=Array.AsReadOnly(t.Artifacts.ToArray()),StageMeasurements=Array.AsReadOnly(t.StageMeasurements.ToArray())}).ToArray();
    }
    internal Ecp5OwnedComparisonSelection AuthorizeComparison(Func<IReadOnlyList<Ecp5OwnedComparisonTerminal>,Ecp5OwnedComparisonSelection> create)
    {
        if(profile.AgentPilotSingleCandidate)throw Error("AgentPilotFinalistUnsupported");
        if(StoreVersion!=170||!Exists())throw Error("ComparisonStoreRequired");using var held=Lock(false);var state=ReadState();
        if(state.AttemptLedger!.Count!=4||state.ComparisonTerminals!.Count!=4||state.Jobs.Count!=0||state.ComparisonArchives!.Count!=4)throw Error("ComparisonFourArchivedTerminalsRequired");
        VerifyAllComparisonArchives(state);
        var selection=create(state.ComparisonTerminals.Select(t=>t with{Stages=Array.AsReadOnly(t.Stages.Select(Copy).ToArray()),Artifacts=Array.AsReadOnly(t.Artifacts.ToArray())}).ToArray());
        if(!ComparisonOrder.Contains(selection.Candidate,StringComparer.Ordinal)||selection.Candidate!=selection.Variant+selection.Seed.ToString(System.Globalization.CultureInfo.InvariantCulture)||!ValidHash(selection.DecisionHash)||!ValidHash(selection.InputHash)||!ValidHash(selection.ConfigurationHash))throw Error("ComparisonSelection");
        if(state.FinalistSelection is{ } prior&&prior!=selection)throw Error("ComparisonSelectionImmutable");
        state.FinalistSelection=selection;Save(state);return selection;
    }
}
