using System.Text.Json;
using System.Text.Json.Nodes;
using CSharpHDL.Protocol;
using static CSharpHDL.Eda.EdaJobFiles;

namespace CSharpHDL.Eda;

/// <summary>Separate executable-contract family. The accepted passive plan and its argv are never rewritten under their old hash.</summary>
public static class Ecp5ExecutablePlan
{
    public const string Version="chdl.eda.ecp5-job-plan.v1";
    internal const string ContextPath="planning/routed-context.json";
    internal const string ProcessPath="reports/staticTiming-process.json";
    public static EdaDocument Generate(EdaDocument passive,Ecp5JobRegistration registration,string requestedScope,Ecp5ExecutionLimits executionLimits,Ecp5JobPolicy globalPolicy)
    {
        if(passive.Schema!=Ecp5OfflinePlanner.PlanVersion||passive.Data.GetProperty("planningOutcome").GetString()!="PreparedPassiveQualification")throw Error("PassivePlanBlocked");
        if(requestedScope is not("FullPipeline" or "SynthesisOnly"))throw Error("RequestedScope");
        ValidateLimits(executionLimits);
        var stages=JsonNode.Parse(passive.Data.GetProperty("stages").GetRawText())!.AsArray();
        if(requestedScope=="SynthesisOnly")while(stages.Count>1)stages.RemoveAt(stages.Count-1);
        foreach(var node in stages)
        {
            var s=node!.AsObject();string id=s["id"]!.GetValue<string>();
            s["passiveStageHash"]=CanonicalJson.Hash(CanonicalJson.Parse(s.ToJsonString()));
            var args=s["arguments"]!.AsArray();
            if(id=="deriveTiming")
            {args.Add("--source");args.Add("physical/qualification.v");args.Add("--context");args.Add(ContextPath);s["runtimeContextInput"]=ContextPath;}
            if(id=="verifyTiming")
            {args.Add("--process-evidence");args.Add(ProcessPath);s["runtimeProcessInput"]=ProcessPath;}
            s["actualInvocationId"]=s["toolId"]!.DeepClone();
        }
        return Create(new
        {
            schema=Version,executionClass="NativeQualificationFixture",passivePlanHash=passive.Identity,requestedScope,
            originalContext=passive.Data.GetProperty("context"),registration=registration.PublicBindings,executionLimits,
            scheduling=new{passiveMaxOwnedJobs=1,meaning="OnePipelinePerPlanInstance;ExactlyOneActiveStageSessionPerJob",globalPolicy,globalPolicyHash=CanonicalJson.Hash(CanonicalJson.Parse(JsonSerializer.Serialize(globalPolicy,Json))),aggregateReservations="SumOfActiveStageSessionRssProcessSlotsAndWorkScratchStorage"},
            runtimePolicy=new{dotnetDiagnostics="Disabled",temporaryFiles="ExclusiveBudgetedScratchOutsideArtifacts",nativeInvocation="RegisteredArchiveBoundMachO;PassiveWrapperPointerRetained",environment="FixedRegisteredClosureResourcesAndOwnedScratch;NoHomeOverride"},
            stages=CanonicalJson.Parse(stages.ToJsonString()),
            runtimeTransactions=requestedScope=="SynthesisOnly"?Array.Empty<object>():new object[]
            {
                new{beforeStage="deriveTiming",operation="BindOwnedRoutedContext",outputPath=ContextPath,parentArtifacts=new[]{"build/routed.json","build/routed.sdf"},identity="JobPlan+Job+Attempt+OriginalGoal+ExactRawStageBytes"},
                new{beforeStage="verifyTiming",operation="BindOwnedStaticTimingProcess",outputPath=ProcessPath,parentArtifacts=new[]{"logs/staticTiming.stdout.txt","logs/staticTiming.stderr.txt","timing/model.json",ContextPath},identity="ActualGuardedStageExit+Streams+ExactModel+OriginalContext"}
            },
            programmingAuthority=false,fullReferenceQualified=false,actualTimingPassed=(bool?)null,
            guarantee="Exact immutable installed registration and original plan; no cache reuse across attempts or unsupported checkpoint resume"
        });
    }
    internal static EdaDocument Controlled(string owner,EdaLocalWorker worker,Ecp5ControlledLimits limits,Ecp5ExecutionLimits execution,Ecp5JobPolicy globalPolicy)
    {
        ValidateLimits(execution);
        if(limits.WallMilliseconds<1||limits.WallMilliseconds>180000||limits.TerminateMilliseconds<1||limits.TerminateMilliseconds>10000||limits.MemoryBytes<16777216||limits.MemoryBytes>2147483648||limits.StorageBytes<4096||limits.StorageBytes>16777216||limits.StdoutBytes<1||limits.StdoutBytes>16777216||limits.StderrBytes<1||limits.StderrBytes>16777216||limits.Processes<2||limits.Processes>16)throw Error("ControlledLimits");
        return Create(new{schema=Version,executionClass="ControlledLifecycle",ownerId=owner,candidateId="controlled-"+worker.Id,requestedScope="ControlledLifecycle",worker=new{worker.Id,worker.ExecutableHash,argumentsHash=Ecp5BoardBinding.HashText(JsonSerializer.Serialize(worker.Arguments)),argumentCount=worker.Arguments.Count,worker.ResourceKey,trustedFiles=worker.TrustedFiles?.OrderBy(p=>p.Key,StringComparer.Ordinal).Select(p=>new{pathHash=Ecp5BoardBinding.HashText(p.Key),sha256=p.Value})},controlledLimits=limits,executionLimits=execution,globalPolicy,globalPolicyHash=CanonicalJson.Hash(CanonicalJson.Parse(JsonSerializer.Serialize(globalPolicy,Json))),
            stages=new[]{new{id="controlled",expectedOutputs=new[]{"reports/controlled.json","build/state.json"},stdoutPath="logs/controlled.stdout.txt",stderrPath="logs/controlled.stderr.txt"}},programmingAuthority=false,fullReferenceQualified=false,actualTimingPassed=(bool?)null});
    }
    internal static EdaDocument ParseStored(string json,string identity)
    {
        var r=CanonicalJson.Parse(json,2097152);var integrity=r.GetProperty("recordIntegrity");if(integrity.ValueKind!=JsonValueKind.Object||integrity.EnumerateObject().Count()!=2||!integrity.TryGetProperty("algorithm",out _)||!integrity.TryGetProperty("payloadHash",out _))throw Error("StoredExecutablePlan");CanonicalJson.VerifyIntegrity(r);var d=new EdaDocument(r);
        if(d.Schema!=Version||d.Identity!=identity||r.GetProperty("programmingAuthority").GetBoolean()||r.GetProperty("fullReferenceQualified").GetBoolean())throw Error("StoredExecutablePlan");return d;
    }
    internal static void ValidateLimits(Ecp5ExecutionLimits l)
    {if(l is null||l.JobWallMilliseconds is <1 or >1800000||l.StageProcesses is <2 or >16||l.ScratchBytes is <4096 or >268435456||l.MaxArtifacts is <1 or >128||l.MaxQueryItems is <1 or >64)throw Error("ExecutionLimits");}
    private static EdaDocument Create(object payload)
    {var p=CanonicalJson.Parse(JsonSerializer.Serialize(payload,Json),2096952);return new(CanonicalJson.Seal(p));}
}
