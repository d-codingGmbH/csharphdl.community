using System.Diagnostics;
using System.Text;
using System.Text.Json;
using CSharpHDL.Protocol;
using static CSharpHDL.Eda.EdaJobFiles;

namespace CSharpHDL.Eda;

internal sealed record Ecp5PipelineResult(string Lifecycle,string ProcessOutcome,string Verification,string Code,
    int? ExitCode,IReadOnlyList<Ecp5StageStatus> Stages,IReadOnlySet<string> Allowed,IReadOnlyList<Ecp5ProducedArtifact> Produced);

/// <summary>Controller-side coordination. Exactly one directly guarded stage session is active per job.</summary>
public static class Ecp5PipelineWorker
{
    private static readonly UTF8Encoding Utf8=new(false,true);
    internal static async Task<Ecp5PipelineResult> ExecuteAsync(Ecp5JobOptions options,Ecp5SelectedTask task,
        Guid jobId,Guid attemptId,string job,CancellationToken token,Action<Ecp5StageStatus>? observed=null)
    {
        string work=Path.Combine(job,"work"),scratch=Path.Combine(job,"scratch");
        var allowed=new HashSet<string>(StringComparer.Ordinal);var stages=new List<Ecp5StageStatus>();var produced=new Dictionary<string,Ecp5ProducedArtifact>(StringComparer.Ordinal);string process="NotStarted";int? exit=null;
        Ecp5PipelineResult Result(string lifecycle,string verification,string code)=>new(lifecycle,process,verification,code,exit,stages,allowed,produced.Values.ToArray());
        try
        {
            token.ThrowIfCancellationRequested();
            foreach(string dir in new[]{"config","cache","data","dotnet"})Directory.CreateDirectory(Path.Combine(scratch,dir));
            var processOptions=new EdaJobOptions(job,jobId,options.PythonExecutable,options.PythonHash,[],new());
            if(task.ControlledWorker is{ } controlled)
            {
                foreach(string path in new[]{"reports/controlled.json","build/state.json","logs/controlled.stdout.txt","logs/controlled.stderr.txt"})allowed.Add(path);
                Directories(work,allowed);string control=Path.Combine(job,"control-controlled");Directory.CreateDirectory(control);
                var payload=new{schema="chdl.eda.controlled-job-task.v1",jobId,attemptId,jobPlanHash=task.Executable.Identity,requestedScope="ControlledLifecycle",qualified=false};
                Atomic(Path.Combine(control,"task.json"),JsonSerializer.SerializeToUtf8Bytes(payload,Json));
                var worker=controlled with{Arguments=controlled.Arguments.Append(Path.Combine(control,"task.json")).ToArray()};
                var limits=ControlledProcessLimits(task);var result=await EdaJobProcess.RunCommand(processOptions,worker,control,work,limits,allowed,token,Environment(null,scratch,"controlled"),scratch,task.Limits.ScratchBytes);
                process=result.Code;exit=result.ExitCode;SaveStreams(work,"controlled",result,limits);
                string verification="NotVerified",code=result.Code;
                if(process=="ProcessCompleted")
                {
                    try{VerifyControlled(work,task.Executable.Identity,jobId,attemptId);verification="ControlledVerified";}
                    catch(Exception e)when(e is EdaJobException or ProtocolContractException or JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException or ArgumentException)
                    {verification="InvalidEvidence";code=e is EdaJobException j?j.Code:"MalformedEvidence";}
                }
                var snapshots=Snapshot(work,"controlled",allowed,limits.GetProperty("storageBytes").GetInt64(),CancellationToken.None,false);
                foreach(var a in snapshots)produced.Add(a.LogicalPath,a);
                var stage=new Ecp5StageStatus("controlled",process,exit,verification,Hash(result.Output),Hash(result.Error),new[]{"reports/controlled.json","build/state.json"},snapshots);stages.Add(stage);observed?.Invoke(stage);
                VerifyProduced(work,produced.Values,CancellationToken.None);
                token.ThrowIfCancellationRequested();
                return Result(process=="Cancelled"?"Cancelled":process=="ProcessCompleted"?"Completed":"Failed",verification,code);
            }
            if(task.Passive is null||options.Registration is null)throw Error("SelectedRegistrationMissing");
            var passive=task.Passive;var registration=options.Registration;
            foreach(var file in passive.Data.GetProperty("files").EnumerateArray())
            {
                string path=file.GetProperty("logicalPath").GetString()!,content=file.GetProperty("content").GetString()!;
                byte[] bytes=Utf8.GetBytes(content);if(Hash(bytes)!=file.GetProperty("sha256").GetString()||bytes.Length!=file.GetProperty("bytes").GetInt32())throw Error("PlanInputChanged");
                allowed.Add(path);Write(work,path,bytes,16777216);
            }
            var allStages=task.Executable.Data.GetProperty("stages").EnumerateArray().ToArray();
            EdaJobProcessExit? staResult=null;
            foreach(var stage in allStages)
            {
                token.ThrowIfCancellationRequested();string id=stage.GetProperty("id").GetString()!,tool=stage.GetProperty("toolId").GetString()!;
                registration.Validate(passive,token);VerifyPlanFiles(work,passive,token);VerifyProduced(work,produced.Values,token);VerifyParents(stage,produced,passive);
                if(id=="deriveTiming")
                {allowed.Add(Ecp5ExecutablePlan.ContextPath);WriteContext(work,task,registration,jobId,attemptId);foreach(var a in Snapshot(work,"bindRoutedContext",[Ecp5ExecutablePlan.ContextPath],32768,token,true))produced.Add(a.LogicalPath,a);}
                if(id=="verifyTiming")
                {if(staResult is null)throw Error("MissingStaticTimingProcess");allowed.Add(Ecp5ExecutablePlan.ProcessPath);WriteProcessEvidence(work,task,registration,jobId,attemptId,staResult);foreach(var a in Snapshot(work,"bindStaticTimingProcess",[Ecp5ExecutablePlan.ProcessPath],32768,token,true))produced.Add(a.LogicalPath,a);}
                if(id=="bitstream")VerifyTimingReport(work,task,jobId,attemptId,true,token);
                var outputPaths=stage.GetProperty("expectedOutputs").EnumerateArray().Select(p=>p.GetString()!).ToArray();
                foreach(string path in outputPaths.Append("logs/"+id+".stdout.txt").Append("logs/"+id+".stderr.txt"))allowed.Add(path);
                Directories(work,allowed);string control=Path.Combine(job,"control-"+id);Directory.CreateDirectory(control);
                var binding=registration.Tool(tool);var arguments=stage.GetProperty("arguments").EnumerateArray().Select(a=>Resolve(a.GetString()!,registration)).ToArray();
                var worker=new EdaLocalWorker(id,binding.Path,binding.Hash,arguments,"selected-ecp5");
                var limits=NativeProcessLimits(stage.GetProperty("limits"),task.Limits.StageProcesses);
                var result=await EdaJobProcess.RunCommand(processOptions,worker,control,work,limits,allowed,token,Environment(registration,scratch,id),scratch,task.Limits.ScratchBytes);
                process=result.Code;exit=result.ExitCode;SaveStreams(work,id,result,limits);
                if(id=="staticTiming")staResult=result;
                string verification="NotVerified",code=result.Code;
                if(id=="verifyTiming"&&process is "ProcessCompleted" or "NonzeroExit")
                {
                    var verified=VerifyTimingReport(work,task,jobId,attemptId,false,token);
                    if(verified.ExitCode!=exit)throw Error("VerifierExitMismatch");verification=verified.Report.Data.GetProperty("verification").GetProperty("outcome").GetString()!;
                    code=verification=="FailedTiming"?"TimingFailed":verification=="Passed"?"ProcessCompleted":"InvalidEvidence";
                }
                if(process=="ProcessCompleted")foreach(string path in outputPaths)Regular(File(work,path));
                var snapshots=Snapshot(work,id,outputPaths.Append("logs/"+id+".stdout.txt").Append("logs/"+id+".stderr.txt"),stage.GetProperty("limits").GetProperty("storageBytes").GetInt64(),CancellationToken.None,process=="ProcessCompleted");
                foreach(var a in snapshots)if(!produced.TryAdd(a.LogicalPath,a))throw Error("DuplicateArtifactProducer");
                var status=new Ecp5StageStatus(id,process,exit,verification,Hash(result.Output),Hash(result.Error),outputPaths,snapshots);stages.Add(status);observed?.Invoke(status);
                VerifyProduced(work,produced.Values,CancellationToken.None);
                token.ThrowIfCancellationRequested();
                if(id=="verifyTiming"&&verification!="Passed")return Result("Failed",verification,code);
                if(process!="ProcessCompleted"&&id!="staticTiming")return Result(process=="Cancelled"?"Cancelled":"Failed","NotVerified",code);
                if(id=="staticTiming"&&process is not("ProcessCompleted" or "NonzeroExit"))return Result(process=="Cancelled"?"Cancelled":"Failed","NotVerified",code);
            }
            VerifyProduced(work,produced.Values,CancellationToken.None);
            token.ThrowIfCancellationRequested();
            return Result("Completed",task.Scope=="SynthesisOnly"?"ScopedSynthesisPassed":"NativeTimingPassed","ProcessCompleted");
        }
        catch(OperationCanceledException){return Result("Cancelled","NotVerified","Cancelled");}
        catch(EdaJobException e)
        {if(e.Code=="TerminationUnconfirmed"){process="TerminationUnconfirmed";exit=null;}return Result("Failed","InvalidEvidence",e.Code);}
        catch(Ecp5ManagedException e){return Result("Failed","InvalidEvidence",e.Code);}
        catch(Ecp5TimingException e){return Result("Failed","InvalidEvidence",e.Code);}
        catch(Ecp5CoverageException e){return Result("Failed","InvalidEvidence",e.Code);}
        catch(Exception e)when(e is IOException or JsonException or ProtocolContractException or InvalidOperationException or KeyNotFoundException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or ArgumentException or FormatException or OverflowException)
        {return Result("Failed","InvalidEvidence","WorkerEvidenceIO");}
    }
    internal static HashSet<string> AllowedUniverse(EdaDocument executable,JsonElement? passive)
    {
        var result=new HashSet<string>(StringComparer.Ordinal);
        if(passive is JsonElement p)foreach(var f in p.GetProperty("files").EnumerateArray())result.Add(f.GetProperty("logicalPath").GetString()!);
        foreach(var s in executable.Data.GetProperty("stages").EnumerateArray())
        {foreach(var f in s.GetProperty("expectedOutputs").EnumerateArray())result.Add(f.GetString()!);result.Add(s.GetProperty("stdoutPath").GetString()!);result.Add(s.GetProperty("stderrPath").GetString()!);}
        if(executable.Data.GetProperty("requestedScope").GetString()=="FullPipeline"){result.Add(Ecp5ExecutablePlan.ContextPath);result.Add(Ecp5ExecutablePlan.ProcessPath);}return result;
    }
    private static void VerifyControlled(string work,string plan,Guid job,Guid attempt)
    {
        if(!System.IO.File.Exists(File(work,"reports/controlled.json"))||!System.IO.File.Exists(File(work,"build/state.json")))throw Error("MissingArtifact");
        var d=CanonicalJson.Parse(Read(File(work,"reports/controlled.json"),65536),65536);
        string[] fields=["schema","jobId","attemptId","jobPlanHash","passed"];
        if(d.ValueKind!=JsonValueKind.Object||d.EnumerateObject().Count()!=fields.Length||fields.Any(f=>!d.TryGetProperty(f,out _))||d.GetProperty("schema").GetString()!="chdl.eda.controlled-job-evidence.v1"||d.GetProperty("jobId").GetGuid()!=job||d.GetProperty("attemptId").GetGuid()!=attempt||d.GetProperty("jobPlanHash").GetString()!=plan||!d.GetProperty("passed").GetBoolean())throw Error("MalformedEvidence");
        Regular(File(work,"build/state.json"));
    }
    private static void WriteContext(string work,Ecp5SelectedTask task,Ecp5JobRegistration registration,Guid job,Guid attempt)
    {
        var c=task.Passive!.Data.GetProperty("context");string source=Text(work,"physical/qualification.v",16384),requirements=Text(work,"planning/requirements.json",65536),binding=Text(work,"planning/fixture-binding.json",32768);
        string netlist=Text(work,"build/routed.json",Ecp5TimingWire.MaxNativeBytes),sdf=Text(work,"build/routed.sdf",Ecp5TimingWire.MaxNativeBytes);
        var receipt=new{schema=Ecp5ManagedStages.ContextVersion,jobPlanHash=task.Executable.Identity,passivePlanHash=task.Passive.Identity,jobId=job.ToString("D"),attemptId=attempt.ToString("D"),stageId="deriveTiming",
            sourceHash=Ecp5TimingWire.HashText(source),requirementsFileHash=Ecp5TimingWire.HashText(requirements),originalGoalHash=c.GetProperty("originalRequirementsHash").GetString(),originalRequirementsHash=c.GetProperty("originalRequirementsHash").GetString(),
            bindingFileHash=Ecp5TimingWire.HashText(binding),fixtureBindingHash=c.GetProperty("qualificationFixture").GetProperty("bindingHash").GetString(),selectedReferenceBoardHash=c.GetProperty("selectedReferenceBoardHash").GetString(),nativeToolProfileHash=c.GetProperty("nativeToolProfileHash").GetString(),
            pinDatabaseHash=c.GetProperty("pinDatabaseHash").GetString(),timingDatabaseHash=c.GetProperty("timingDatabaseHash").GetString(),toolBindingsHash=c.GetProperty("toolBindingsHash").GetString(),managedAdapterHash=registration.ManagedClosureHash,openStaExecutableHash=registration.Tool("opensta").Hash,
            netlistHash=Ecp5TimingWire.HashText(netlist),sdfHash=Ecp5TimingWire.HashText(sdf)};
        Write(work,Ecp5ExecutablePlan.ContextPath,Seal(receipt),32768);
    }
    private static void WriteProcessEvidence(string work,Ecp5SelectedTask task,Ecp5JobRegistration registration,Guid job,Guid attempt,EdaJobProcessExit process)
    {
        var context=CanonicalJson.Parse(Text(work,Ecp5ExecutablePlan.ContextPath,32768),32768);CanonicalJson.VerifyIntegrity(context);
        var model=Ecp5TimingWire.Parse(Text(work,"timing/model.json",Ecp5TimingWire.MaxModelBytes));
        var receipt=new{schema=Ecp5ManagedStages.ProcessVersion,jobPlanHash=task.Executable.Identity,passivePlanHash=task.Passive!.Identity,jobId=job.ToString("D"),attemptId=attempt.ToString("D"),stageId="staticTiming",processCode=process.Code,exitCode=process.ExitCode,
            stdoutHash=Hash(process.Output),stderrHash=Hash(process.Error),contextHash=CanonicalJson.Hash(context,"recordIntegrity"),modelHash=model.Identity,originalGoalHash=context.GetProperty("originalGoalHash").GetString(),requirementsFileHash=context.GetProperty("requirementsFileHash").GetString(),toolBindingsHash=context.GetProperty("toolBindingsHash").GetString(),toolHash=registration.Tool("opensta").Hash};
        Write(work,Ecp5ExecutablePlan.ProcessPath,Seal(receipt),32768);
    }
    private static Ecp5ManagedVerification VerifyTimingReport(string work,Ecp5SelectedTask task,Guid job,Guid attempt,bool mustPass,CancellationToken token)
    {
        var repeated=Ecp5ManagedStages.Verify(Text(work,"timing/model.json",Ecp5TimingWire.MaxModelBytes),Text(work,"timing/coverage-input.json",Ecp5ManagedStages.MaxBundleBytes),Text(work,"logs/staticTiming.stdout.txt",Ecp5ManagedStages.MaxLogBytes),Text(work,"logs/staticTiming.stderr.txt",Ecp5ManagedStages.MaxLogBytes),Text(work,"planning/requirements.json",65536),Text(work,Ecp5ExecutablePlan.ProcessPath,32768),token);
        var actual=CanonicalJson.Parse(Text(work,"reports/timing-certificate.json",Ecp5ManagedStages.MaxBundleBytes),Ecp5ManagedStages.MaxBundleBytes);CanonicalJson.VerifyIntegrity(actual);
        if(CanonicalJson.Hash(actual,"recordIntegrity")!=repeated.Report.Identity||actual.GetProperty("jobId").GetGuid()!=job||actual.GetProperty("attemptId").GetGuid()!=attempt||actual.GetProperty("jobPlanHash").GetString()!=task.Executable.Identity||actual.GetProperty("passivePlanHash").GetString()!=task.Passive!.Identity)throw Error("TimingReportChanged");
        if(mustPass&&repeated.ExitCode!=0)throw Error("TimingGate");return repeated;
    }
    private static void VerifyPlanFiles(string work,EdaDocument passive,CancellationToken token)
    {
        foreach(var f in passive.Data.GetProperty("files").EnumerateArray())
        {token.ThrowIfCancellationRequested();string path=File(work,f.GetProperty("logicalPath").GetString()!);byte[] bytes=Read(path,16777216);if(bytes.Length!=f.GetProperty("bytes").GetInt32()||Hash(bytes)!=f.GetProperty("sha256").GetString())throw Error("PlanInputChanged");}
    }
    private static IReadOnlyList<Ecp5ProducedArtifact> Snapshot(string work,string producer,IEnumerable<string> paths,long max,CancellationToken token,bool requireAll)
    {
        var result=new List<Ecp5ProducedArtifact>();foreach(string logical in paths)
        {token.ThrowIfCancellationRequested();string path=File(work,logical);if(!System.IO.File.Exists(path)){if(requireAll)throw Error("MissingArtifact");continue;}Regular(path);long bytes=new FileInfo(path).Length;result.Add(new(producer,logical,Ecp5JobRegistration.FileHash(path,max,token),bytes));}return result;
    }
    private static void VerifyProduced(string work,IEnumerable<Ecp5ProducedArtifact> artifacts,CancellationToken token)
    {
        foreach(var a in artifacts)
        {token.ThrowIfCancellationRequested();string path=File(work,a.LogicalPath);if(!System.IO.File.Exists(path)||new FileInfo(path).Length!=a.Bytes||Ecp5JobRegistration.FileHash(path,Math.Max(1,a.Bytes),token)!=a.Sha256)throw Error("ArtifactChanged");}
    }
    private static void VerifyParents(JsonElement stage,IReadOnlyDictionary<string,Ecp5ProducedArtifact> produced,EdaDocument passive)
    {
        var rootFiles=passive.Data.GetProperty("files").EnumerateArray().Select(f=>f.GetProperty("logicalPath").GetString()!).ToHashSet(StringComparer.Ordinal);
        foreach(var input in stage.GetProperty("artifactInputs").EnumerateArray())
        {
            string path=input.GetProperty("logicalPath").GetString()!;var producer=input.GetProperty("producerStage");
            if(producer.ValueKind==JsonValueKind.Null){if(!rootFiles.Contains(path))throw Error("ArtifactParentage");}
            else if(!produced.TryGetValue(path,out var actual)||actual.ProducerStage!=producer.GetString())throw Error("ArtifactParentage");
        }
    }
    private static string Resolve(string argument,Ecp5JobRegistration registration)=>argument switch
    {"resource:managed-adapter"=>registration.ManagedHost,"resource:timingDatabase"=>registration.TimingDatabase,_ when argument.StartsWith("resource:",StringComparison.Ordinal)=>throw Error("UnregisteredResource"),_=>argument};
    private static Dictionary<string,string> Environment(Ecp5JobRegistration? r,string scratch,string stage)
    {
        var env=new Dictionary<string,string>(StringComparer.Ordinal)
        { ["TMPDIR"]=scratch,["DOTNET_EnableDiagnostics"]="0",["DOTNET_CLI_HOME"]=Path.Combine(scratch,"dotnet"),["DOTNET_CLI_TELEMETRY_OPTOUT"]="1",["DOTNET_NOLOGO"]="true",
          ["XDG_CONFIG_HOME"]=Path.Combine(scratch,"config"),["XDG_CACHE_HOME"]=Path.Combine(scratch,"cache"),["XDG_DATA_HOME"]=Path.Combine(scratch,"data") };
        if(r is not null)
        {
            env["PATH"]=r.OssBin+":/usr/bin:/bin";env["DOTNET_ROOT"]=r.DotnetDirectory;
            if(stage=="staticTiming")env["TCL_LIBRARY"]=r.TclLibrary;
            if(stage=="synthesis")env["TERMINFO"]=Path.Combine(r.OssDirectory,"share/terminfo");
            if(stage=="placeRoute")
            {env["PYTHONHOME"]=r.OssDirectory;env["QT_PLUGIN_PATH"]=Path.Combine(r.OssDirectory,"lib/qt6/plugins");env["SSL_CERT_FILE"]=Path.Combine(r.OssDirectory,"etc/cacert.pem");env["XDG_DATA_DIRS"]=Path.Combine(r.OssDirectory,"share");env["XDG_CONFIG_DIRS"]=r.OssDirectory;}
        }
        return env;
    }
    private static JsonElement NativeProcessLimits(JsonElement l,int processes)=>CanonicalJson.Parse(JsonSerializer.Serialize(new{wallTimeMs=l.GetProperty("maxToolMilliseconds").GetInt32(),terminateMs=l.GetProperty("maxTerminateMilliseconds").GetInt32(),stdoutBytes=l.GetProperty("maxToolStdoutBytes").GetInt32(),stderrBytes=l.GetProperty("maxToolStderrBytes").GetInt32(),memoryBytes=l.GetProperty("maxProcessRssBytes").GetInt64(),storageBytes=l.GetProperty("storageBytes").GetInt64(),processCount=processes}));
    private static JsonElement ControlledProcessLimits(Ecp5SelectedTask task)
    {var l=task.Executable.Data.GetProperty("controlledLimits");return CanonicalJson.Parse(JsonSerializer.Serialize(new{wallTimeMs=l.GetProperty("wallMilliseconds").GetInt32(),terminateMs=l.GetProperty("terminateMilliseconds").GetInt32(),stdoutBytes=l.GetProperty("stdoutBytes").GetInt32(),stderrBytes=l.GetProperty("stderrBytes").GetInt32(),memoryBytes=l.GetProperty("memoryBytes").GetInt64(),storageBytes=l.GetProperty("storageBytes").GetInt64(),processCount=l.GetProperty("processes").GetInt32()}));}
    private static void SaveStreams(string work,string stage,EdaJobProcessExit result,JsonElement limits)
    {Write(work,"logs/"+stage+".stdout.txt",result.Output,limits.GetProperty("stdoutBytes").GetInt32());Write(work,"logs/"+stage+".stderr.txt",result.Error,limits.GetProperty("stderrBytes").GetInt32());}
    private static void Directories(string work,IEnumerable<string> paths){foreach(string path in paths)Directory.CreateDirectory(Path.GetDirectoryName(File(work,path))!);}
    private static string File(string work,string logical)
    {EdaOfflinePlanner.CheckPath(logical);string p=Path.GetFullPath(Path.Combine(work,logical));if(!p.StartsWith(work+Path.DirectorySeparatorChar,StringComparison.Ordinal))throw Error("ArtifactPath");return p;}
    private static void Write(string work,string logical,byte[] bytes,int max){string p=File(work,logical);Directory.CreateDirectory(Path.GetDirectoryName(p)!);Atomic(p,bytes,max);}
    private static string Text(string work,string logical,int max)=>Utf8.GetString(Read(File(work,logical),max));
    private static byte[] Seal(object payload)=>Encoding.UTF8.GetBytes(CanonicalJson.Canonical(CanonicalJson.Seal(CanonicalJson.Parse(JsonSerializer.Serialize(payload,Json)))));
}
