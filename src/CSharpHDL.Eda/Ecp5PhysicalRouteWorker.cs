using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CSharpHDL.Protocol;
using static CSharpHDL.Eda.EdaJobFiles;

namespace CSharpHDL.Eda;

/// <summary>Explicit full-reference implementation. Packing consumes the verified current route; no programmer exists.</summary>
internal static class Ecp5PhysicalRouteWorker
{
    private const int StageWall=60000,StageWork=50000;
    private static readonly UTF8Encoding Utf8=new(false,true);
    internal static async Task<Ecp5OwnedPipelineResult> ExecuteAsync(Ecp5PhysicalRouteJobOptions options,Ecp5PhysicalRouteTask task,
        Guid jobId,Guid attemptId,string job,CancellationToken token,Action<Ecp5StageStatus>? observed=null)
    {
        string work=Path.Combine(job,"work"),scratch=Path.Combine(job,"scratch");var allowed=Allowed(task.Plan.Data);
        var stages=new List<Ecp5StageStatus>();var produced=new Dictionary<string,Ecp5ProducedArtifact>(StringComparer.Ordinal);
        string process="NotStarted";int? exit=null;Stopwatch? lastStage=null;
        Ecp5OwnedPipelineResult Result(string state,string verification,string code)=>new(state,process,verification,code,exit,stages.ToArray(),allowed,produced.Values.ToArray());
        try
        {
            var registration=options.Registration??throw Error("PhysicalRouteRegistrationMissing");
            foreach(string d in new[]{"config","cache","data"})Directory.CreateDirectory(Path.Combine(scratch,d));
            foreach(string logical in allowed)Directory.CreateDirectory(Path.GetDirectoryName(PathOf(work,logical))!);
            foreach(var material in task.Plan.Files)
            {
                token.ThrowIfCancellationRequested();byte[] bytes=Utf8.GetBytes(material.Content);
                if(bytes.LongLength!=material.Bytes||Hash(bytes)!=material.Sha256)throw Error("PhysicalRouteMaterialChanged");
                Write(work,material.LogicalPath,bytes,Math.Max(1,material.Bytes));
            }
            foreach(var a in Snapshot(work,"material",task.Plan.Files.Select(f=>f.LogicalPath),token,true))produced.Add(a.LogicalPath,a);
            var processOptions=new EdaJobOptions(job,jobId,options.PythonExecutable,options.PythonHash,[],new());
            foreach(var stage in task.Plan.Data.GetProperty("stages").EnumerateArray())
            {
                var watch=Stopwatch.StartNew();lastStage=watch;
                using var final=CancellationTokenSource.CreateLinkedTokenSource(token);final.CancelAfter(StageWall);
                using var active=CancellationTokenSource.CreateLinkedTokenSource(final.Token);active.CancelAfter(StageWork);
                void CheckWork(){token.ThrowIfCancellationRequested();if(watch.ElapsedMilliseconds>=StageWork)throw Error("RouteStageWallLimit");active.Token.ThrowIfCancellationRequested();}
                void CheckFinal(){token.ThrowIfCancellationRequested();if(watch.ElapsedMilliseconds>=StageWall)throw Error("RouteStageWallLimit");final.Token.ThrowIfCancellationRequested();}
                CheckWork();registration.Validate(task.Input,active.Token);Revalidate(task,registration,active.Token);Ecp5PhysicalComparisonJobs.VerifyPreflightSnapshot(task,active.Token);VerifyProduced(work,produced.Values,active.Token);Parents(stage,produced);CheckWork();
                string id=stage.GetProperty("id").GetString()!,kind=stage.GetProperty("executionKind").GetString()!;
                var limits=stage.GetProperty("limits");string[] outputs=stage.GetProperty("expectedOutputs").EnumerateArray().Select(v=>v.GetString()!).ToArray();
                string code="ProcessCompleted",verification="NotVerified",stageProcess="NotApplicablePureCore";int? stageExit=null;
                if(kind=="GuardedProcess")
                {
                    string expectedTool=id switch{"placeRoute"=>"nextpnr","staticTiming"=>"opensta","bitstream"=>"ecppack",_=>throw Error("PhysicalRouteStage")};
                    if(stage.GetProperty("toolId").GetString()!=expectedTool)throw Error("PhysicalRouteStageTool");
                    if(id=="bitstream")RequireTimingPass(work,task,jobId,attemptId,active.Token);
                    var binding=registration.Tool(expectedTool);var args=stage.GetProperty("arguments").EnumerateArray().Select(v=>registration.Resolve(v.GetString()!)).ToArray();
                    string control=Path.Combine(job,"control-"+id);Directory.CreateDirectory(control);
                    int allocated=(int)Math.Min(limits.GetProperty("maxToolMilliseconds").GetInt32(),StageWork-watch.ElapsedMilliseconds);CheckWork();
                    var worker=new EdaLocalWorker(id,binding.Path,binding.Hash,args,"m13-full-reference-route");
                    long workLimit=task.ComparisonPreflight is{ } preflight?67108864-1048576-preflight.Bytes:67108864;
                    if(workLimit<1)throw Error("CandidateWorkLimit");
                    var actual=await EdaJobProcess.RunCommand(processOptions,worker,control,work,NativeLimits(limits,allocated,workLimit),allowed,active.Token,registration.Environment(scratch,id),scratch,16777216);
                    process=stageProcess=actual.Code;exit=stageExit=actual.ExitCode;code=actual.Code;
                    Write(work,"logs/"+id+".stdout.txt",actual.Output,4194304);Write(work,"logs/"+id+".stderr.txt",actual.Error,1048576);
                    WriteNativeReceipt(work,task,jobId,attemptId,id,binding.Hash,actual,allocated);
                    if(!token.IsCancellationRequested&&watch.ElapsedMilliseconds>=StageWork){code="RouteStageWallLimit";verification="NotVerified";}
                    else if(actual.Code=="ProcessCompleted"&&id=="placeRoute")ValidateRouteProcessLogs(Utf8.GetString(actual.Output),Utf8.GetString(actual.Error));
                    else if(actual.Code=="ProcessCompleted"&&id=="bitstream")ValidateBitstream(work);
                    // OpenSTA diagnostics/exit and exact coverage are interpreted
                    // by the following pure verifier, never by an exit-zero shortcut.
                }
                else if(kind=="PureCore")
                {
                    using var bounded=CancellationTokenSource.CreateLinkedTokenSource(active.Token);
                    bounded.CancelAfter((int)Math.Min(30000,StageWork-watch.ElapsedMilliseconds));CheckWork();
                    if(id=="deriveTiming")
                    {
                        BindRouteContext(work,task,jobId,attemptId,bounded.Token);
                        var prepared=Ecp5PhysicalManagedStages.Prepare(PrepareInput(work,registration,Ecp5PhysicalRoutePlan.IsHoldPlan(task.Plan.Schema),bounded.Token),bounded.Token);
                        foreach(var file in prepared.Files)
                        {
                            if(!outputs.Contains(file.Name,StringComparer.Ordinal)||Hash(Utf8.GetBytes(file.Content))!=file.Sha256||Utf8.GetByteCount(file.Content)!=file.Bytes)throw Error("PhysicalRouteTimingOutput");
                            Write(work,file.Name,Utf8.GetBytes(file.Content),16777216);
                        }
                        verification="FullReferenceTimingPrepared";
                    }
                    else if(id=="verifyTiming")
                    {
                        var verified=Ecp5PhysicalManagedStages.Verify(Text(work,"timing/model.json",16777216),Text(work,"timing/coverage-input.json",33554432),
                            Text(work,"logs/staticTiming.stdout.txt",4194304),Text(work,"logs/staticTiming.stderr.txt",1048576),Text(work,"build/nextpnr-timing.json",4194304),Text(work,"reports/staticTiming-process.json",32768),bounded.Token);
                        Write(work,"reports/timing.json",Utf8.GetBytes(verified.Report.Data.GetRawText()),16777216);
                        verification=verified.Report.Data.GetProperty("verification").GetProperty("outcome").GetString()!;
                        code=verification=="Passed"?"ProcessCompleted":verification=="FailedTiming"?"TimingFailed":"InvalidEvidence";
                    }
                    else throw Error("PhysicalRoutePureStage");
                    bounded.Token.ThrowIfCancellationRequested();CheckWork();
                    Write(work,"logs/"+id+".stdout.txt",[],4194304);Write(work,"logs/"+id+".stderr.txt",[],1048576);
                }
                else throw Error("PhysicalRouteStageKind");
                CheckFinal();bool completed=(stageProcess is "ProcessCompleted" or "NotApplicablePureCore")&&code=="ProcessCompleted";
                // Nonzero STA is retained for pure explicit failure classification.
                bool staContinues=id=="staticTiming"&&stageProcess=="NonzeroExit";
                var snapshots=Snapshot(work,id,outputs.Append("logs/"+id+".stdout.txt").Append("logs/"+id+".stderr.txt"),final.Token,completed||staContinues);
                foreach(var artifact in snapshots)if(!produced.TryAdd(artifact.LogicalPath,artifact))throw Error("DuplicateArtifactProducer");
                var status=new Ecp5StageStatus(id,stageProcess,stageExit,verification,Hash(Read(PathOf(work,"logs/"+id+".stdout.txt"),4194304)),Hash(Read(PathOf(work,"logs/"+id+".stderr.txt"),1048576)),outputs,snapshots);
                CheckFinal();stages.Add(status);observed?.Invoke(status);CheckFinal();VerifyProduced(work,produced.Values,final.Token);CheckFinal();
                if(!completed&&!staContinues)
                {
                    if(task.Plan.Schema==Ecp5PhysicalRoutePlan.ComparisonVersion)
                    {Ecp5PhysicalComparisonJobs.VerifyPreflightSnapshot(task,final.Token);CheckFinal();task.ComparisonMeasurements.Add(new(id,watch.ElapsedMilliseconds,stageProcess,stageExit,status.StdoutHash,status.StderrHash));CheckFinal();}
                    return Result(stageProcess=="Cancelled"&&token.IsCancellationRequested?"Cancelled":"Failed",verification,code);
                }
                if(id=="bitstream"){registration.Validate(task.Input,final.Token);Revalidate(task,registration,final.Token);VerifyProduced(work,produced.Values,final.Token);RequireTimingPass(work,task,jobId,attemptId,final.Token);CheckFinal();}
                Ecp5PhysicalComparisonJobs.VerifyPreflightSnapshot(task,final.Token);CheckFinal();
                if(task.Plan.Schema==Ecp5PhysicalRoutePlan.ComparisonVersion)
                {task.ComparisonMeasurements.Add(new(id,watch.ElapsedMilliseconds,stageProcess,stageExit,status.StdoutHash,status.StderrHash));CheckFinal();}
            }
            token.ThrowIfCancellationRequested();if(lastStage is null||lastStage.ElapsedMilliseconds>=StageWall)throw Error("RouteStageWallLimit");
            return Result("Completed",Ecp5PhysicalRoutePlan.SuccessfulScope,"ProcessCompleted");
        }
        catch(OperationCanceledException){return Result(token.IsCancellationRequested?"Cancelled":"Failed","NotVerified",token.IsCancellationRequested?"Cancelled":"RouteStageWallLimit");}
        catch(EdaJobException e){if(e.Code=="TerminationUnconfirmed"){process=e.Code;exit=null;}return Result("Failed","InvalidEvidence",e.Code);}
        catch(Ecp5PhysicalRouteException e){return Result("Failed","InvalidEvidence",e.Code);}
        catch(Ecp5PhysicalTimingException e){return Result("Failed","InvalidEvidence",e.Code);}
        catch(Ecp5PhysicalCoverageException e){return Result("Failed","InvalidEvidence",e.Code);}
        catch(Ecp5PhysicalManagedException e){return Result("Failed","InvalidEvidence",e.Code);}
        catch(Exception e)when(e is IOException or UnauthorizedAccessException or JsonException or ProtocolContractException or InvalidOperationException or KeyNotFoundException or ArgumentException or FormatException or OverflowException or System.ComponentModel.Win32Exception)
        {return Result("Failed","InvalidEvidence","PhysicalRouteEvidenceIO");}
    }

    private static Ecp5PhysicalManagedPrepareInput PrepareInput(string work,Ecp5PhysicalRouteRegistration registration,bool hold,CancellationToken token)=>new(
        Text(work,"build/routed.json",16777216),Text(work,"build/routed.sdf",16777216),Utf8.GetString(Read(registration.Resolve("resource:timingDatabase"),16777216)),
        Text(work,"build/nextpnr-timing.json",4194304),Text(work,"planning/goal.json",65536),Text(work,"planning/requirements.json",65536),Text(work,"planning/observation-rationale.json",32768),
        Text(work,"planning/parent-mapping-report.json",1048576),Text(work,"planning/parent-functional-report.json",1048576),Text(work,"planning/routed-context.json",65536),
        hold?new Ecp5PhysicalHoldMaterial(Text(work,"inputs/mapped.json",4194304),Text(work,"planning/hold-repair-policy.json",4096),Text(work,"physical/mapped-hold.json",4194304),Text(work,"planning/physical-preparation.json",262144)):null);

    private static void BindRouteContext(string work,Ecp5PhysicalRouteTask task,Guid jobId,Guid attemptId,CancellationToken token)
    {
        byte[] producer=Read(PathOf(work,"reports/placeRoute-process.json"),32768);var receipt=CanonicalJson.Parse(producer,32768);CanonicalJson.VerifyIntegrity(receipt);
        if(receipt.GetProperty("jobPlanHash").GetString()!=task.Plan.Identity||receipt.GetProperty("jobId").GetGuid()!=jobId||receipt.GetProperty("attemptId").GetGuid()!=attemptId||receipt.GetProperty("processCode").GetString()!="ProcessCompleted"||receipt.GetProperty("exitCode").GetInt32()!=0||!receipt.GetProperty("terminationConfirmed").GetBoolean())throw Error("PhysicalRouteProducerReceipt");
        var context=JsonNode.Parse(task.Plan.Data.GetProperty("context").GetRawText())!.AsObject();
        context["schema"]=Ecp5PhysicalRoutePlan.IsHoldPlan(task.Plan.Schema)?"chdl.eda.ecp5-full-reference-route-context.v2":"chdl.eda.ecp5-full-reference-route-context.v1";context["stageId"]="deriveTiming";context["jobPlanHash"]=task.Plan.Identity;context["jobId"]=jobId.ToString("D");context["attemptId"]=attemptId.ToString("D");
        context["routeProcessReceiptHash"]=Hash(producer);
        foreach(var pair in new[]{("routedNetlistHash","build/routed.json"),("sdfHash","build/routed.sdf"),("routedConfigHash","build/routed.config"),("nativeReportHash","build/nextpnr-timing.json")})
            context[pair.Item1]=Ecp5JobRegistration.FileHash(PathOf(work,pair.Item2),16777216,token);
        Write(work,"planning/routed-context.json",Seal(context),65536);
    }

    // Exact process schema is completed with the pure timing adapter contract.
    private static void WriteNativeReceipt(string work,Ecp5PhysicalRouteTask task,Guid jobId,Guid attemptId,string stage,string toolHash,EdaJobProcessExit actual,int allocation)
    {
        JsonObject record=new(){["schema"]=stage=="staticTiming"?"chdl.eda.ecp5-full-reference-sta-process.v1":"chdl.eda.ecp5-full-reference-route-process.v1",
            ["jobPlanHash"]=task.Plan.Identity,["jobId"]=jobId.ToString("D"),["attemptId"]=attemptId.ToString("D"),["stageId"]=stage,["goalRawHash"]=Ecp5PhysicalSynthesisPlan.GoalHash,
            ["toolHash"]=toolHash,["processCode"]=actual.Code,["exitCode"]=actual.ExitCode,["stdoutHash"]=Hash(actual.Output),["stderrHash"]=Hash(actual.Error),["terminationConfirmed"]=true};
        if(stage=="staticTiming")
        {var context=CanonicalJson.Parse(Text(work,"planning/routed-context.json",65536),65536);var model=CanonicalJson.Parse(Text(work,"timing/model.json",16777216),16777216);record["contextHash"]=CanonicalJson.Hash(context,"recordIntegrity");record["modelHash"]=CanonicalJson.Hash(model,"recordIntegrity");}
        else record["nativeAllocationMilliseconds"]=allocation;
        Write(work,"reports/"+stage+"-process.json",Seal(record),32768);
    }

    private static void RequireTimingPass(string work,Ecp5PhysicalRouteTask task,Guid job,Guid attempt,CancellationToken token)
    {
        var receipt=CanonicalJson.Parse(Text(work,"reports/timing.json",16777216),16777216);CanonicalJson.VerifyIntegrity(receipt);
        if(receipt.GetProperty("jobPlanHash").GetString()!=task.Plan.Identity||receipt.GetProperty("jobId").GetGuid()!=job||receipt.GetProperty("attemptId").GetGuid()!=attempt||receipt.GetProperty("verification").GetProperty("outcome").GetString()!="Passed")throw Error("PhysicalRoutePackingGate");
        var context=CanonicalJson.Parse(Text(work,"planning/routed-context.json",65536),65536);
        foreach(var pair in new[]{("routedNetlistHash","build/routed.json"),("sdfHash","build/routed.sdf"),("routedConfigHash","build/routed.config"),("nativeReportHash","build/nextpnr-timing.json")})
            if(context.GetProperty(pair.Item1).GetString()!=Ecp5JobRegistration.FileHash(PathOf(work,pair.Item2),16777216,token))throw Error("PhysicalRouteStalePackingParent");
    }
    private static void ValidateRouteProcessLogs(string stdout,string stderr)
    {
        // Normal nextpnr information is emitted on stderr. Complete timing and
        // coverage come from the pure/native STA chain; unknown warnings fail.
        foreach(string line in (stdout+"\n"+stderr).Split('\n'))
            if(line.TrimStart().StartsWith("Warning:",StringComparison.OrdinalIgnoreCase)||line.TrimStart().StartsWith("ERROR:",StringComparison.OrdinalIgnoreCase)||line.Contains("fatal error",StringComparison.OrdinalIgnoreCase))throw Error("PhysicalRouteToolDiagnostic");
    }
    private static void ValidateBitstream(string work)
    {byte[] bytes=Read(PathOf(work,"build/design.bit"),8388608);if(bytes.Length<1024||!bytes.AsSpan().ContainsAnyExcept((byte)0,(byte)255))throw Error("PhysicalRouteBitstreamArtifact");}
    private static JsonElement NativeLimits(JsonElement l,int wall,long storage)=>CanonicalJson.Parse(JsonSerializer.Serialize(new{wallTimeMs=wall,terminateMs=5000,stdoutBytes=4194304,stderrBytes=1048576,memoryBytes=2147483648L,storageBytes=storage,processCount=8}));
    private static void Revalidate(Ecp5PhysicalRouteTask task,Ecp5PhysicalRouteRegistration registration,CancellationToken token)
    {if(Ecp5PhysicalRoutePlan.Generate(task.Input,task.RequestHash,token).Identity!=task.Plan.Identity)throw Error("PhysicalRoutePlanChanged");}
    private static void Parents(JsonElement stage,IReadOnlyDictionary<string,Ecp5ProducedArtifact> produced)
    {foreach(var p in stage.GetProperty("artifactInputs").EnumerateArray()){string path=p.GetProperty("logicalPath").GetString()!,producer=p.GetProperty("producerStage").ValueKind==JsonValueKind.Null?"material":p.GetProperty("producerStage").GetString()!;if(!produced.TryGetValue(path,out var actual)||actual.ProducerStage!=producer)throw Error("ArtifactParentage");}}
    internal static HashSet<string> Allowed(JsonElement plan)
    {var paths=plan.GetProperty("files").EnumerateArray().Select(f=>f.GetProperty("logicalPath").GetString()!).ToHashSet(StringComparer.Ordinal);foreach(var s in plan.GetProperty("stages").EnumerateArray()){foreach(var o in s.GetProperty("expectedOutputs").EnumerateArray())paths.Add(o.GetString()!);paths.Add("logs/"+s.GetProperty("id").GetString()+".stdout.txt");paths.Add("logs/"+s.GetProperty("id").GetString()+".stderr.txt");}return paths;}
    internal static void VerifyProduced(string work,IEnumerable<Ecp5ProducedArtifact> artifacts,CancellationToken token)
    {foreach(var a in artifacts){token.ThrowIfCancellationRequested();string p=PathOf(work,a.LogicalPath);if(!System.IO.File.Exists(p)||new FileInfo(p).Length!=a.Bytes||Ecp5JobRegistration.FileHash(p,Math.Max(1,a.Bytes),token)!=a.Sha256)throw Error("ArtifactChanged");}}
    private static IReadOnlyList<Ecp5ProducedArtifact> Snapshot(string work,string producer,IEnumerable<string> paths,CancellationToken token,bool require)
    {var rows=new List<Ecp5ProducedArtifact>();foreach(string logical in paths){token.ThrowIfCancellationRequested();string p=PathOf(work,logical);if(!System.IO.File.Exists(p)){if(require)throw Error("MissingArtifact");continue;}Regular(p);rows.Add(new(producer,logical,Ecp5JobRegistration.FileHash(p,67108864,token),new FileInfo(p).Length));}return rows.AsReadOnly();}
    private static string PathOf(string root,string logical){EdaOfflinePlanner.CheckPath(logical);string p=Path.GetFullPath(Path.Combine(root,logical));if(!p.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.Ordinal))throw Error("ArtifactPath");return p;}
    private static string Text(string work,string logical,int max)=>Utf8.GetString(Read(PathOf(work,logical),max));
    private static void Write(string work,string logical,byte[] data,long max){string p=PathOf(work,logical);Directory.CreateDirectory(Path.GetDirectoryName(p)!);Atomic(p,data,(int)Math.Min(int.MaxValue,max));}
    private static byte[] Seal(JsonObject value)=>Utf8.GetBytes(CanonicalJson.Canonical(CanonicalJson.Seal(CanonicalJson.Parse(value.ToJsonString(),65536))));
}
