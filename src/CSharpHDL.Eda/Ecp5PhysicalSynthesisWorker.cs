using System.Globalization;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CSharpHDL.Protocol;
using static CSharpHDL.Eda.EdaJobFiles;

namespace CSharpHDL.Eda;

internal sealed record Ecp5PhysicalPipelineResult(string Lifecycle,string ProcessOutcome,string Verification,string Code,int? ExitCode,
    IReadOnlyList<Ecp5StageStatus> Stages,IReadOnlySet<string> Allowed,IReadOnlyList<Ecp5ProducedArtifact> Produced);

/// <summary>One directly guarded process at a time. Inspection and verification remain pure controller operations.</summary>
internal static class Ecp5PhysicalSynthesisWorker
{
    internal const int StageMilliseconds=60000,StageWorkMilliseconds=50000,StageDrainMilliseconds=5000,StageFinalizationMilliseconds=5000;
    private static readonly UTF8Encoding Utf8=new(false,true);
    internal static async Task<Ecp5PhysicalPipelineResult> ExecuteAsync(Ecp5PhysicalJobOptions options,Ecp5PhysicalSynthesisTask task,
        Guid jobId,Guid attemptId,string job,CancellationToken token,Action<Ecp5StageStatus>? observed=null,Action<Ecp5PhysicalStageMeasurement>? measured=null)
    {
        string work=Path.Combine(job,"work"),scratch=Path.Combine(job,"scratch");var allowed=AllowedUniverse(task.Plan.Data);
        var stages=new List<Ecp5StageStatus>();var produced=new Dictionary<string,Ecp5ProducedArtifact>(StringComparer.Ordinal);
        string process="NotStarted";int? exit=null;string? activeNative=null;Stopwatch? lastStageClock=null;
        int? activeNativeAllocation=null;long? activeNativeAllocationElapsed=null;
        Ecp5PhysicalPipelineResult Result(string state,string verification,string code)=>new(state,process,verification,code,exit,stages.ToArray(),allowed,produced.Values.ToArray());
        try
        {
            var registration=options.Registration??throw Error("PhysicalRegistrationMissing");
            foreach(string dir in new[]{"config","cache","data"})Directory.CreateDirectory(Path.Combine(scratch,dir));
            Directories(work,allowed);
            foreach(var material in task.Plan.Files)
            {token.ThrowIfCancellationRequested();byte[] bytes=Utf8.GetBytes(material.Content);if(Hash(bytes)!=material.Sha256||bytes.LongLength!=material.Bytes)throw Error("PhysicalMaterialChanged");Write(work,material.LogicalPath,bytes,Math.Max(1,material.Bytes));}
            foreach(var a in Snapshot(work,"material",task.Plan.Files.Select(f=>f.LogicalPath),67108864,token,true))produced.Add(a.LogicalPath,a);
            var processOptions=new EdaJobOptions(job,jobId,options.PythonExecutable,options.PythonHash,[],new());
            foreach(var stage in task.Plan.Data.GetProperty("stages").EnumerateArray())
            {
                // Start before source/plan/parent admission. Cleanup and final
                // evidence checks consume this same sampled enclosing clock.
                var clock=Stopwatch.StartNew();lastStageClock=clock;
                using var stageTotal=CancellationTokenSource.CreateLinkedTokenSource(token);stageTotal.CancelAfter(StageMilliseconds);
                using var stageWork=CancellationTokenSource.CreateLinkedTokenSource(stageTotal.Token);stageWork.CancelAfter(StageWorkMilliseconds);
                void WorkCheck(){token.ThrowIfCancellationRequested();if(StageWorkRemaining(clock.ElapsedMilliseconds)==0)throw Error("StageWallLimit");stageWork.Token.ThrowIfCancellationRequested();}
                void FinalCheck(){token.ThrowIfCancellationRequested();RequireStageTime(clock.ElapsedMilliseconds);stageTotal.Token.ThrowIfCancellationRequested();}
                WorkCheck();registration.Validate(task.Input,stageWork.Token);RevalidatePlan(task,registration,stageWork.Token);VerifyProduced(work,produced.Values,stageWork.Token);VerifyParents(stage,produced);WorkCheck();
                string id=stage.GetProperty("id").GetString()!;string execution=stage.GetProperty("executionKind").GetString()!;
                string[] outputs=stage.GetProperty("expectedOutputs").EnumerateArray().Select(v=>v.GetString()!).ToArray();
                var l=stage.GetProperty("limits");string verification="NotVerified",code="ProcessCompleted",stageProcess="NotApplicablePureCore";int? stageExit=null;
                long measuredStdout=0,measuredStderr=0;
                if(l.GetProperty("stageWallMilliseconds").GetInt32()!=StageMilliseconds||l.GetProperty("stageWorkCutoffMilliseconds").GetInt32()!=StageWorkMilliseconds||
                    l.GetProperty("stageDrainReserveMilliseconds").GetInt32()!=StageDrainMilliseconds||l.GetProperty("stageFinalizationReserveMilliseconds").GetInt32()!=StageFinalizationMilliseconds)throw Error("PhysicalStageBudget");
                if(execution=="GuardedProcess")
                {
                    string tool=stage.GetProperty("toolId").GetString()!;
                    if(id is not("synthesisMap" or "compileMapped" or "simulateMapped")||tool!=(id=="synthesisMap"?"yosys":id=="compileMapped"?"iverilog":"vvp"))throw Error("PhysicalStageTool");
                    string control=Path.Combine(job,"control-"+id);Directory.CreateDirectory(control);activeNative=id;
                    var binding=registration.Tool(tool);var arguments=stage.GetProperty("arguments").EnumerateArray().Select(v=>registration.Resolve(v.GetString()!)).ToArray();
                    var worker=new EdaLocalWorker(id,binding.Path,binding.Hash,arguments,"m13-physical-synthesis");
                    activeNativeAllocationElapsed=clock.ElapsedMilliseconds;activeNativeAllocation=StageNativeAllowance(l.GetProperty("maxToolMilliseconds").GetInt32(),activeNativeAllocationElapsed.Value);
                    WorkCheck();
                    var actual=await EdaJobProcess.RunCommand(processOptions,worker,control,work,ProcessLimits(l,activeNativeAllocation.Value),allowed,stageWork.Token,registration.Environment(scratch,tool),scratch,16777216);
                    process=stageProcess=actual.Code;exit=stageExit=actual.ExitCode;
                    measuredStdout=actual.Output.LongLength;measuredStderr=actual.Error.LongLength;
                    Write(work,"logs/"+id+".stdout.txt",actual.Output,4194304);Write(work,"logs/"+id+".stderr.txt",actual.Error,1048576);
                    WriteProcessReceipt(work,job,task,jobId,attemptId,id,actual.Code,actual.ExitCode,actual.Output,actual.Error,true,null,activeNativeAllocation,activeNativeAllocationElapsed);activeNative=null;
                    code=actual.Code;
                    if(!token.IsCancellationRequested&&StageWorkRemaining(clock.ElapsedMilliseconds)==0)
                    {code="StageWallLimit";verification="NotVerified";}
                    else if(actual.Code=="ProcessCompleted"&&id=="compileMapped")
                    {
                        // Evaluate even empty stderr: an absent expected warning
                        // is also a mismatch. Raw streams and native exit remain
                        // unchanged; only exact proved-unused ports are accepted.
                        using var diagnosticWork=CancellationTokenSource.CreateLinkedTokenSource(stageWork.Token);
                        diagnosticWork.CancelAfter(StageNativeAllowance(30000,clock.ElapsedMilliseconds));
                        var diagnostics=Ecp5PhysicalSynthesisDiagnostics.Evaluate(VerificationInput(work,registration,diagnosticWork.Token),Text(work,"scripts/mapped-bench.v",8388608),Utf8.GetString(actual.Error),diagnosticWork.Token);
                        diagnosticWork.Token.ThrowIfCancellationRequested();WorkCheck();
                        verification=diagnostics.Success?"AcceptedUnusedPrimitivePortDiagnosticsOnly":"InvalidEvidence";
                        if(!diagnostics.Success)code=diagnostics.Code;
                        WriteProcessReceipt(work,job,task,jobId,attemptId,id,actual.Code,actual.ExitCode,actual.Output,actual.Error,true,diagnostics,activeNativeAllocation,activeNativeAllocationElapsed);
                    }
                    else if(actual.Code=="ProcessCompleted"&&actual.Error.Length!=0){verification="InvalidEvidence";code="PhysicalToolStderr";}
                }
                else if(execution=="PureCore")
                {
                    using var bounded=CancellationTokenSource.CreateLinkedTokenSource(stageWork.Token);bounded.CancelAfter(StageNativeAllowance(l.GetProperty("maxToolMilliseconds").GetInt32(),clock.ElapsedMilliseconds));
                    if(id=="inspect")
                    {
                        BindContext(work,task,jobId,attemptId,bounded.Token);
                        var input=VerificationInput(work,registration,bounded.Token);
                        var inspected=Ecp5PhysicalSynthesisVerification.Verify(input,bounded.Token);
                        Write(work,"reports/mapping.json",Utf8.GetBytes(inspected.ReportJson),16777216);
                        if(inspected.Success)
                        {
                            var bench=Ecp5PhysicalMappedBench.Generate(input,bounded.Token);verification=bench.Success?"MappingObjectsVerified":"InvalidEvidence";code=bench.Success?"ProcessCompleted":bench.Code;
                            foreach(var file in bench.Files)
                            {if(!outputs.Contains(file.Name,StringComparer.Ordinal)||Hash(Utf8.GetBytes(file.Content))!=file.Sha256||Utf8.GetByteCount(file.Content)!=file.Bytes)throw Error("PhysicalBenchArtifact");Write(work,file.Name,Utf8.GetBytes(file.Content),8388608);}
                        }
                        else{verification="InvalidEvidence";code=inspected.Code;}
                    }
                    else if(id=="verify")
                    {
                        var input=VerificationInput(work,registration,bounded.Token);
                        var mapping=Ecp5PhysicalSynthesisVerification.Verify(input,bounded.Token);
                        if(mapping.ReportJson!=Text(work,"reports/mapping.json",16777216))throw Error("PhysicalMappingReportChanged");
                        var verified=Ecp5PhysicalMappedBench.VerifyExternalTrace(input,Read(File(work,"build/mapped-trace.bin"),16777216),bounded.Token);
                        Write(work,"reports/mapped-functional.json",Utf8.GetBytes(verified.ReportJson),16777216);
                        verification=verified.Success?"ScopedSynthesisAndMappedFunctionPassed":"InvalidEvidence";code=verified.Success?"ProcessCompleted":verified.Code;
                    }
                    else throw Error("PhysicalPureStage");
                    bounded.Token.ThrowIfCancellationRequested();
                    WorkCheck();
                    Write(work,"logs/"+id+".stdout.txt",[],4194304);Write(work,"logs/"+id+".stderr.txt",[],1048576);
                }
                else throw Error("PhysicalStageKind");
                FinalCheck();bool completed=(stageProcess is "ProcessCompleted" or "NotApplicablePureCore")&&code=="ProcessCompleted";
                var snapshots=Snapshot(work,id,outputs.Append("logs/"+id+".stdout.txt").Append("logs/"+id+".stderr.txt"),67108864,stageTotal.Token,completed);
                foreach(var a in snapshots)if(!produced.TryAdd(a.LogicalPath,a))throw Error("DuplicateArtifactProducer");
                var status=new Ecp5StageStatus(id,stageProcess,stageExit,verification,Hash(Read(File(work,"logs/"+id+".stdout.txt"),4194304)),Hash(Read(File(work,"logs/"+id+".stderr.txt"),1048576)),outputs,snapshots);
                FinalCheck();
                stages.Add(status);observed?.Invoke(status with{Outputs=status.Outputs.ToArray(),Artifacts=Array.AsReadOnly(snapshots.ToArray())});
                FinalCheck();VerifyProduced(work,produced.Values,stageTotal.Token);FinalCheck();
                if(measured is not null&&execution=="GuardedProcess")
                {
                    measured(new(jobId,attemptId,task.Plan.Identity,id,clock.ElapsedMilliseconds,stageProcess,stageExit,measuredStdout,measuredStderr,true,Ecp5PhysicalStageMeasurement.Source));
                    FinalCheck();
                }
                if(!completed)return Result(stageProcess=="Cancelled"&&token.IsCancellationRequested?"Cancelled":"Failed",verification,code);
                if(id=="verify")
                {registration.Validate(task.Input,stageTotal.Token);RevalidatePlan(task,registration,stageTotal.Token);VerifyProduced(work,produced.Values,stageTotal.Token);FinalCheck();}
            }
            token.ThrowIfCancellationRequested();if(lastStageClock is null)throw Error("PhysicalStageBudget");RequireStageTime(lastStageClock.ElapsedMilliseconds);
            return Result("Completed","ScopedSynthesisAndMappedFunctionPassed","ProcessCompleted");
        }
        catch(OperationCanceledException)
        {string operation=token.IsCancellationRequested?"Cancelled":"StageWallLimit";if(activeNative is not null)TryUnconfirmedReceipt(operation);return Result(token.IsCancellationRequested?"Cancelled":"Failed","NotVerified",operation);}
        catch(EdaJobException e)
        {if(e.Code=="TerminationUnconfirmed"){process="TerminationUnconfirmed";exit=null;}if(activeNative is not null)TryUnconfirmedReceipt(e.Code);return Result("Failed","InvalidEvidence",e.Code);}
        catch(Ecp5PhysicalSynthesisException e){return Result("Failed","InvalidEvidence",e.Code);}
        catch(Ecp5PhysicalVerificationException e){return Result("Failed","InvalidEvidence",e.Code);}
        catch(Exception e)when(e is IOException or UnauthorizedAccessException or JsonException or ProtocolContractException or InvalidOperationException or KeyNotFoundException or ArgumentException or FormatException or OverflowException or System.ComponentModel.Win32Exception)
        {if(activeNative is not null)TryUnconfirmedReceipt("PhysicalEvidenceIO");return Result("Failed","InvalidEvidence","PhysicalEvidenceIO");}

        void TryUnconfirmedReceipt(string code)
        {try{WriteProcessReceipt(work,job,task,jobId,attemptId,activeNative!,code,null,null,null,false,null,activeNativeAllocation,activeNativeAllocationElapsed);}catch(Exception e)when(e is IOException or UnauthorizedAccessException or EdaJobException or JsonException){} }
    }
    internal static HashSet<string> AllowedUniverse(JsonElement plan)
    {
        var paths=plan.GetProperty("files").EnumerateArray().Select(f=>f.GetProperty("logicalPath").GetString()!).ToHashSet(StringComparer.Ordinal);
        foreach(var stage in plan.GetProperty("stages").EnumerateArray())
        {foreach(var output in stage.GetProperty("expectedOutputs").EnumerateArray())paths.Add(output.GetString()!);paths.Add(stage.GetProperty("stdoutPath").GetString()!);paths.Add(stage.GetProperty("stderrPath").GetString()!);}
        return paths;
    }
    internal static void RevalidatePlan(Ecp5PhysicalSynthesisTask task,Ecp5PhysicalRegistration registration,CancellationToken token)
    {
        if(CanonicalJson.Canonical(CanonicalJson.Parse(JsonSerializer.Serialize(registration.Descriptor,Json)))!=CanonicalJson.Canonical(task.Plan.Data.GetProperty("registration")))throw Error("PhysicalRegistrationChanged");
        if(Ecp5PhysicalSynthesisPlan.Generate(task.Input,task.RequestHash,token).Identity!=task.Plan.Identity)throw Error("PhysicalPlanChanged");
    }
    private static Ecp5PhysicalVerificationInput VerificationInput(string work,Ecp5PhysicalRegistration registration,CancellationToken token)=>new(
        Text(work,"build/mapped.json",16777216),Text(work,"build/statistics.json",1048576),Text(work,"build/mapped.v",8388608),
        Text(work,"inputs/reference.v",8388608),Text(work,"planning/goal.json",65536),Text(work,"planning/mapped-context.json",65536),registration.PrimitiveSources(token));
    private static void BindContext(string work,Ecp5PhysicalSynthesisTask task,Guid job,Guid attempt,CancellationToken token)
    {
        var context=JsonNode.Parse(task.Plan.Data.GetProperty("context").GetRawText())!.AsObject();
        byte[] receipt=Read(File(work,"reports/synthesisMap-process.json"),32768);var actual=CanonicalJson.Parse(receipt,32768);CanonicalJson.VerifyIntegrity(actual);
        if(actual.GetProperty("jobPlanHash").GetString()!=task.Plan.Identity||actual.GetProperty("jobId").GetGuid()!=job||actual.GetProperty("attemptId").GetGuid()!=attempt||actual.GetProperty("stageId").GetString()!="synthesisMap"||
            actual.GetProperty("processOutcome").GetString()!="ProcessCompleted"||actual.GetProperty("nativeExitCode").GetInt32()!=0||!actual.GetProperty("terminationConfirmed").GetBoolean())throw Error("PhysicalSynthesisReceipt");
        context["schema"]="chdl.eda.ecp5-physical-synthesis-context.v1";context["seed"]=int.Parse(task.Plan.Data.GetProperty("seed").GetString()!,CultureInfo.InvariantCulture);
        context["jobPlanHash"]=task.Plan.Identity;context["jobId"]=job.ToString("D");context["attemptId"]=attempt.ToString("D");context["synthesisReceiptHash"]=Hash(receipt);
        context["processOutcome"]="ProcessCompleted";context["nativeExitCode"]=0;context["terminationConfirmed"]=true;
        context["mappedJsonHash"]=Ecp5JobRegistration.FileHash(File(work,"build/mapped.json"),16777216,token);
        context["mappedVerilogHash"]=Ecp5JobRegistration.FileHash(File(work,"build/mapped.v"),8388608,token);
        context["statisticsHash"]=Ecp5JobRegistration.FileHash(File(work,"build/statistics.json"),1048576,token);
        Write(work,"planning/mapped-context.json",Utf8.GetBytes(context.ToJsonString(Json)),65536);
    }
    private static void WriteProcessReceipt(string work,string job,Ecp5PhysicalSynthesisTask task,Guid jobId,Guid attemptId,string stage,string code,int? exit,byte[]? stdout,byte[]? stderr,bool confirmed,Ecp5PhysicalDiagnosticResult? diagnostics=null,int? nativeAllocation=null,long? allocationElapsed=null)
    {
        string guardianCode="Absent";int? guardianExit=null;string control=Path.Combine(job,"control-"+stage,"exit.json");
        if(System.IO.File.Exists(control)){var d=CanonicalJson.Parse(Read(control,4096),4096);guardianCode=d.GetProperty("code").GetString()!;if(d.GetProperty("exitCode").ValueKind!=JsonValueKind.Null)guardianExit=d.GetProperty("exitCode").GetInt32();}
        string start=guardianCode is "Exited" or "WallLimit" or "ProcessLimit" or "MemoryLimit"?"ConfirmedByGuardianWorkerBranch":stdout is{Length:>0}?"ConfirmedByNativeStdout":"Unknown";
        JsonElement? diagnosticReceipt=null;
        if(diagnostics is not null)
        {
            var report=CanonicalJson.Parse(diagnostics.ReportJson,1048576);
            diagnosticReceipt=CanonicalJson.Parse(JsonSerializer.Serialize(new{policy=Ecp5PhysicalSynthesisDiagnostics.Policy,diagnostics.Success,outcome=diagnostics.Code,
                expectedWarningCount=diagnostics.ExpectedWarnings.Count,actualWarningCount=diagnostics.ActualWarningCount,contextualReportHash=Hash(Utf8.GetBytes(diagnostics.ReportJson)),
                expectedWarningMultisetHash=report.GetProperty("expectedWarningMultisetHash").GetString(),mappedJsonHash=report.GetProperty("mappedJsonHash").GetString(),
                mappedBenchHash=report.GetProperty("mappedBenchHash").GetString(),rawStderrHash=report.GetProperty("rawStderrHash").GetString(),
                flagsChanged=false,rtlChanged=false,primitiveModelsChanged=false,finalMappedFunctionalStillRequired=true},Json));
        }
        var payload=new{schema="chdl.eda.ecp5-physical-process.v1",jobPlanHash=task.Plan.Identity,jobId,attemptId,stageId=stage,processOutcome=code,nativeExitCode=exit,terminationConfirmed=confirmed,
            stageBudget=new{wallMilliseconds=StageMilliseconds,workCutoffMilliseconds=StageWorkMilliseconds,drainReserveMilliseconds=StageDrainMilliseconds,finalizationReserveMilliseconds=StageFinalizationMilliseconds,
                nativeAllocationMilliseconds=nativeAllocation,allocationElapsedMilliseconds=allocationElapsed,deadlineMode="CooperativeSampledIncludingSourceAdmissionAndFinalization"},
            startEvidence=start,guardianCode,guardianExit,streamsCaptured=stdout is not null&&stderr is not null,stdoutHash=stdout is null?null:Hash(stdout),stderrHash=stderr is null?null:Hash(stderr),
            originalGoalHash=task.Plan.Data.GetProperty("context").GetProperty("goalRawHash").GetString(),compilerDiagnostics=diagnosticReceipt,timingEvaluated=false,bitstreamProduced=false,fullPhysicalGoalQualified=false,programmingAuthority=false};
        Write(work,"reports/"+stage+"-process.json",Utf8.GetBytes(CanonicalJson.Canonical(CanonicalJson.Seal(CanonicalJson.Parse(JsonSerializer.Serialize(payload,Json))))),32768);
    }
    private static JsonElement ProcessLimits(JsonElement l,int actualWall)=>CanonicalJson.Parse(JsonSerializer.Serialize(new{wallTimeMs=actualWall,terminateMs=l.GetProperty("maxTerminateMilliseconds").GetInt32(),stdoutBytes=l.GetProperty("maxToolStdoutBytes").GetInt32(),stderrBytes=l.GetProperty("maxToolStderrBytes").GetInt32(),memoryBytes=l.GetProperty("maxProcessRssBytes").GetInt64(),storageBytes=l.GetProperty("storageBytes").GetInt64(),processCount=l.GetProperty("processes").GetInt32()}));
    // Sampled/cooperative limits include synchronous IO and caller callbacks;
    // they are not hard OS time guarantees. No observed overrun is a success.
    internal static int StageWorkRemaining(long elapsed)=>Remaining(StageWorkMilliseconds,elapsed);
    internal static int StageRemaining(long elapsed)=>Remaining(StageMilliseconds,elapsed);
    internal static int StageNativeAllowance(int toolCap,long elapsed)
    {if(toolCap is <1 or >StageMilliseconds)throw Error("PhysicalStageBudget");return Math.Min(toolCap,StageWorkRemaining(elapsed));}
    internal static void RequireStageTime(long elapsed){if(StageRemaining(elapsed)==0)throw Error("StageWallLimit");}
    private static int Remaining(int deadline,long elapsed)=>elapsed<0?throw Error("StageClock"):elapsed>=deadline?0:deadline-(int)elapsed;
    private static void VerifyParents(JsonElement stage,IReadOnlyDictionary<string,Ecp5ProducedArtifact> produced)
    {foreach(var parent in stage.GetProperty("artifactInputs").EnumerateArray()){string path=parent.GetProperty("logicalPath").GetString()!,origin=parent.GetProperty("producerStage").ValueKind==JsonValueKind.Null?"material":parent.GetProperty("producerStage").GetString()!;if(!produced.TryGetValue(path,out var actual)||actual.ProducerStage!=origin)throw Error("ArtifactParentage");}}
    private static IReadOnlyList<Ecp5ProducedArtifact> Snapshot(string work,string producer,IEnumerable<string> paths,long max,CancellationToken token,bool all)
    {var result=new List<Ecp5ProducedArtifact>();foreach(string logical in paths){token.ThrowIfCancellationRequested();string path=File(work,logical);if(!System.IO.File.Exists(path)){if(all)throw Error("MissingArtifact");continue;}Regular(path);result.Add(new(producer,logical,Ecp5JobRegistration.FileHash(path,max,token),new FileInfo(path).Length));}return result;}
    internal static void VerifyProduced(string work,IEnumerable<Ecp5ProducedArtifact> artifacts,CancellationToken token)
    {foreach(var a in artifacts){token.ThrowIfCancellationRequested();string path=File(work,a.LogicalPath);if(!System.IO.File.Exists(path)||new FileInfo(path).Length!=a.Bytes||Ecp5JobRegistration.FileHash(path,Math.Max(1,a.Bytes),token)!=a.Sha256)throw Error("ArtifactChanged");}}
    private static void Directories(string work,IEnumerable<string> paths){foreach(string path in paths)Directory.CreateDirectory(Path.GetDirectoryName(File(work,path))!);}
    internal static string File(string root,string logical){EdaOfflinePlanner.CheckPath(logical);string path=Path.GetFullPath(Path.Combine(root,logical));if(!path.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.Ordinal))throw Error("ArtifactPath");return path;}
    private static void Write(string work,string logical,byte[] data,long max){string path=File(work,logical);Directory.CreateDirectory(Path.GetDirectoryName(path)!);Atomic(path,data,(int)Math.Min(int.MaxValue,max));}
    private static string Text(string work,string logical,int max)=>Utf8.GetString(Read(File(work,logical),max));
}
