using System.Diagnostics;
using System.Text.Json;
using CSharpHDL.Protocol;
using static CSharpHDL.Eda.EdaJobFiles;

namespace CSharpHDL.Eda;

public sealed record Ecp5PhysicalComparisonPreflightProcessResult(Ecp5PhysicalStageMeasurement Measurement,string ReceiptPath,
    string StdoutPath,string StderrPath,byte[] Output,byte[] Error);

/// <summary>
/// Explicit version170 source/RTL execution under an already live reservation.
/// The local caller must authenticate executable/closure/recipe pins against its
/// presealed executor definition before constructing the trusted EdaLocalWorker.
/// A serialized plan or a binding hash alone is never execution authority.
/// </summary>
public static class Ecp5PhysicalComparisonPreflightProcess
{
    public const string Version="chdl.eda.ecp5-comparison-preflight-process.v1";
    public const string ResourceKey="m13-comparison-preflight-170";
    public const string ManagedSdkVersion="chdl.eda.ecp5-comparison-managed-sdk-process.v1";
    public const string ManagedSdkResourceKey="m13-comparison-managed-sdk-170";
    public const string ManagedSdkDescriptorProfile="ExplicitManagedSdk512_OriginalNative64Unchanged";
    public const string MeasurementSource="PreflightStopwatchIncludingAdmissionDrainAndFinalValidation_AfterRawReceiptPublication";
    private static readonly string[] Roles=["source-prepare","prefix-128","native-full","rtl-compile","rtl-simulate","current-unmapped-bench","native-full-comparison","rtl-full-comparison"];
    private static readonly JsonSerializerOptions Json=new(){PropertyNamingPolicy=JsonNamingPolicy.CamelCase};

    public static Task<Ecp5PhysicalComparisonPreflightProcessResult> RunAsync(Ecp5PhysicalComparisonJobs jobs,
        Ecp5PhysicalComparisonReservation reservation,EdaLocalWorker command,string controlPath,string workPath,string scratchPath,
        IReadOnlySet<string> allowedRelativeFiles,IReadOnlyDictionary<string,string> environment,string guardianPython,string guardianSha256,
        string sourceExecutorBindingHash,CancellationToken token=default)
        =>RunCore(jobs,reservation,command,controlPath,workPath,scratchPath,allowedRelativeFiles,environment,guardianPython,guardianSha256,sourceExecutorBindingHash,false,token);

    /// <summary>
    /// Explicitly authorized managed-SDK profile for only source preparation,
    /// prefix parity and native streaming. The trusted live caller must first
    /// authenticate the fixed SDK closure and the separately approved policy.
    /// No serialized resource or arbitrary file-limit flag grants this entry.
    /// </summary>
    public static Task<Ecp5PhysicalComparisonPreflightProcessResult> RunManagedSdkAsync(Ecp5PhysicalComparisonJobs jobs,
        Ecp5PhysicalComparisonReservation reservation,EdaLocalWorker command,string controlPath,string workPath,string scratchPath,
        IReadOnlySet<string> allowedRelativeFiles,IReadOnlyDictionary<string,string> environment,string guardianPython,string guardianSha256,
        string sourceExecutorBindingHash,CancellationToken token=default)
        =>RunCore(jobs,reservation,command,controlPath,workPath,scratchPath,allowedRelativeFiles,environment,guardianPython,guardianSha256,sourceExecutorBindingHash,true,token);

    private static async Task<Ecp5PhysicalComparisonPreflightProcessResult> RunCore(Ecp5PhysicalComparisonJobs jobs,
        Ecp5PhysicalComparisonReservation reservation,EdaLocalWorker command,string controlPath,string workPath,string scratchPath,
        IReadOnlySet<string> allowedRelativeFiles,IReadOnlyDictionary<string,string> environment,string guardianPython,string guardianSha256,
        string sourceExecutorBindingHash,bool managedSdk512,CancellationToken token)
    {
        var watch=Stopwatch.StartNew();
        ArgumentNullException.ThrowIfNull(jobs);ArgumentNullException.ThrowIfNull(reservation);ArgumentNullException.ThrowIfNull(command);
        if(managedSdk512)ValidateManagedSdkRole(command.Id,command.ResourceKey);else ValidateRole(command.Id,command.ResourceKey);
        Digest(sourceExecutorBindingHash);Digest(guardianSha256);
        jobs.ValidateSourceExecutorBinding(reservation,sourceExecutorBindingHash);
        string receiptVersion=managedSdk512?ManagedSdkVersion:Version;
        int stageWall=command.Id is "source-prepare" or "current-unmapped-bench" or "native-full-comparison" or "rtl-full-comparison"?30000:60000;
        int stageWork=stageWall-10000;
        if(guardianSha256!="6e7ae61f68a3838094fc56590f84c52069a97d7816f6bb79e0e85995b340e464")throw Error("PreflightGuardianRuntime");
        var args=command.Arguments.Take(129).ToArray();if(args.Length>128||args.Any(a=>a is null||a.Length>8192||a.Contains('\0')))throw Error("PreflightArguments");
        var trusted=(command.TrustedFiles??new Dictionary<string,string>()).Take(17).ToDictionary(p=>p.Key,p=>p.Value,StringComparer.Ordinal);
        if(trusted.Count>16)throw Error("PreflightTrustedFiles");
        var worker=command with{Arguments=Array.AsReadOnly(args),TrustedFiles=trusted};
        var allowed=allowedRelativeFiles.Take(257).ToHashSet(StringComparer.Ordinal);if(allowed.Count>256)throw Error("PreflightFileLimit");foreach(string path in allowed)EdaOfflinePlanner.CheckPath(path);
        var env=environment.Take(25).ToDictionary(p=>p.Key,p=>p.Value,StringComparer.Ordinal);if(env.Count>24)throw Error("WorkerEnvironment");
        if(managedSdk512)ValidateManagedSdkExecutor(worker.Executable,env);
        string preflight=Path.GetFullPath(reservation.PreflightRoot),scratchRoot=Path.GetFullPath(reservation.ScratchRoot);
        string control=OwnedPath(preflight,controlPath,false),work=OwnedPath(preflight,workPath,false),scratch=OwnedPath(scratchRoot,scratchPath,true);
        if(IsWithin(work,control)||IsWithin(control,work))throw Error("PreflightSeparateControlAndWork");
        if(!env.TryGetValue("TMPDIR",out string? temp)||Path.GetFullPath(temp)!=scratch)throw Error("PreflightScratchEnvironment");
        foreach(string key in new[]{"DOTNET_CLI_HOME","XDG_CONFIG_HOME","XDG_CACHE_HOME","XDG_DATA_HOME"})
            if(env.TryGetValue(key,out string? value))_=OwnedPath(scratchRoot,value,true);
        if(command.Id is "source-prepare" or "prefix-128" or "native-full")
            if(!env.TryGetValue("DOTNET_EnableDiagnostics",out string? disabled)||disabled!="0")throw Error("PreflightDiagnosticsEnvironment");
        token.ThrowIfCancellationRequested();jobs.CheckReservation(reservation,true);
        if(!Directory.Exists(work)||!Directory.Exists(scratch)||Directory.Exists(control)||System.IO.File.Exists(control))throw Error("PreflightFreshControlAndOwnedWorkRequired");
        string leasePath=Path.Combine(preflight,".preflight-process.lease");RejectLinks(leasePath);if(System.IO.File.Exists(leasePath))Regular(leasePath);
        FileStream lease;try{lease=new(leasePath,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);}catch(IOException){throw Error("PreflightProcessBusy");}
        using var processLease=lease;
        string roleMarker=Path.Combine(preflight,"preflight-role-"+worker.Id+".json");
        byte[] marker=JsonSerializer.SerializeToUtf8Bytes(new{schema=receiptVersion,role=worker.Id,reservation.JobId,reservation.AttemptId,reservation.JobPlanHash,sourceExecutorBindingHash},Json);
        try{using var f=new FileStream(roleMarker,FileMode.CreateNew,FileAccess.Write,FileShare.Read);f.Write(marker);f.Flush(true);}catch(IOException){throw Error("PreflightRoleConsumed");}
        Directory.CreateDirectory(control);string session=Path.Combine(Path.GetDirectoryName(control)!,".session");RejectLinks(session);
        if(System.IO.File.Exists(session))Regular(session);else{using var f=new FileStream(session,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.ReadWrite);}
        _=Scan(work,allowed,67108864,false);Ecp5JobScratch.Check(scratchRoot,16777216);jobs.CheckReservation(reservation,true);
        using var total=CancellationTokenSource.CreateLinkedTokenSource(token);int totalLeft=stageWall-(int)watch.ElapsedMilliseconds;
        if(totalLeft<=0)throw Error("PreflightStageWallLimit");total.CancelAfter(totalLeft);
        using var active=CancellationTokenSource.CreateLinkedTokenSource(total.Token);
        int allowance=(int)Math.Min(stageWork-watch.ElapsedMilliseconds,reservation.CandidateWallMilliseconds-reservation.CandidateElapsedMilliseconds-10000);
        if(allowance<=0)throw Error("PreflightStageOrCandidateWallLimit");active.CancelAfter(allowance);
        var limits=CanonicalJson.Parse(JsonSerializer.Serialize(new{wallTimeMs=allowance,terminateMs=5000,stdoutBytes=4194304,stderrBytes=1048576,memoryBytes=2147483648L,storageBytes=67108864,processCount=8},Json));
        EdaJobProcessExit? actual=null;Exception? failure=null;Exception? executionFailure=null;
        var execution=managedSdk512
            ?EdaJobProcess.RunManagedSdkCommand(new(reservation.JobRoot,reservation.JobId,guardianPython,guardianSha256,[],new()),worker,control,work,limits,allowed,active.Token,env,scratch,16777216)
            :EdaJobProcess.RunCommand(new(reservation.JobRoot,reservation.JobId,guardianPython,guardianSha256,[],new()),worker,control,work,limits,allowed,active.Token,env,scratch,16777216);
        while(!execution.IsCompleted)
        {
            try{jobs.CheckReservation(reservation);}
            catch(Exception e)when(e is EdaJobException or IOException or UnauthorizedAccessException){failure=e;active.Cancel();break;}
            await Task.WhenAny(execution,Task.Delay(25,CancellationToken.None));
        }
        // The original kernel owns the live handle, private pipe and confirmed
        // drain. Never abandon it or derive kill authority from persisted PIDs.
        try{actual=await execution;}
        catch(Exception e)when(e is EdaJobException or OperationCanceledException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception){executionFailure=e;failure??=e;}
        if(actual is not null)
        {
            Atomic(Path.Combine(control,"stdout.bin"),actual.Output,4194304);Atomic(Path.Combine(control,"stderr.bin"),actual.Error,1048576);
            try{_=Scan(work,allowed,67108864,false);Ecp5JobScratch.Check(scratchRoot,16777216);jobs.CheckReservation(reservation,true);total.Token.ThrowIfCancellationRequested();if(watch.ElapsedMilliseconds>=stageWall)throw Error("PreflightStageWallLimit");}
            catch(Exception e)when(e is EdaJobException or OperationCanceledException or IOException or UnauthorizedAccessException){failure??=e;}
        }
        string rawCommand=Path.Combine(control,"command.json"),rawExit=Path.Combine(control,"exit.json"),rawGuardian=Path.Combine(control,"guardian.py");
        string? FileHash(string path,int max)=>System.IO.File.Exists(path)?Hash(Read(path,max)):null;
        string? guardianCode=null;int? guardianExit=null;
        if(System.IO.File.Exists(rawExit)){var exit=CanonicalJson.Parse(Read(rawExit,4096),4096);guardianCode=exit.GetProperty("code").GetString();if(exit.GetProperty("exitCode").ValueKind!=JsonValueKind.Null)guardianExit=exit.GetProperty("exitCode").GetInt32();}
        bool? started=guardianCode is "Exited" or "WallLimit" or "ProcessLimit" or "MemoryLimit"?true:guardianCode=="StartFailed"?false:actual is{Output.Length:>0}?true:null;
        string processCode=actual?.Code??(executionFailure is EdaJobException{Code:"TerminationUnconfirmed"}?"TerminationUnconfirmed":"ExecutionUnconfirmed");
        bool confirmed=actual is not null;string receiptPath=Path.Combine(control,"process-170.json");long observationMilliseconds=watch.ElapsedMilliseconds;
        var receipt=new{schema=receiptVersion,role=worker.Id,reservation.CandidateId,reservation.JobId,reservation.AttemptId,reservation.JobPlanHash,
            sourceExecutorBindingHash,executorTrustBoundary="ExplicitLive170CallerAuthenticatedPresealedExecutorClosure_NotSerializedPlanAuthority",
            executable=worker.Executable,executableHash=worker.ExecutableHash,arguments=worker.Arguments,environment=env,
            guardianPython,guardianPythonHash=guardianSha256,guardianSourceHash=FileHash(rawGuardian,8192),guardianSourceBytes=System.IO.File.Exists(rawGuardian)?new FileInfo(rawGuardian).Length:(long?)null,
            commandHash=FileHash(rawCommand,262144),exitRawHash=FileHash(rawExit,4096),guardianCode,guardianExit,
            processOutcome=processCode,nativeExitCode=actual?.ExitCode,terminationConfirmed=confirmed,actualWorkerStarted=started,
            stdoutHash=actual is null?null:Hash(actual.Output),stderrHash=actual is null?null:Hash(actual.Error),stdoutBytes=actual?.Output.LongLength,stderrBytes=actual?.Error.LongLength,
            receiptObservationMilliseconds=observationMilliseconds,receiptObservationBoundary="AfterFinalValidationBeforeReceiptPublication",failureCode=failure is EdaJobException j?j.Code:failure?.GetType().Name,
            executionFailureCode=executionFailure is EdaJobException nativeFailure?nativeFailure.Code:executionFailure?.GetType().Name,
            limits=new{stageWallMilliseconds=stageWall,stageWorkCutoffMilliseconds=stageWork,drainReserveMilliseconds=5000,finalizationReserveMilliseconds=5000,candidateWallMilliseconds=reservation.CandidateWallMilliseconds,
                processGroupRssBytes=2147483648L,processGroupCount=8,stdoutBytes=4194304,stderrBytes=1048576,workBytes=67108864,scratchBytes=16777216},
            allowedFileScanScope="DeclaredWorkDirectoryOnly_WholePreflightAndScratchTypesAndBudgetsCheckedByLiveReservation",allowedWorkRelativeFiles=allowed.Order(StringComparer.Ordinal),
            edaNativePayloads=worker.Id is "rtl-compile" or "rtl-simulate"?1:0,programmingAuthority=false,hardwareAccess=false};
        var receiptBody=CanonicalJson.Parse(JsonSerializer.Serialize(receipt,Json),131072);
        if(managedSdk512)
        {
            var fields=receiptBody.EnumerateObject().ToDictionary(p=>p.Name,p=>p.Value.Clone(),StringComparer.Ordinal);
            fields.Add("managedSdkDescriptorProfile",JsonSerializer.SerializeToElement(ManagedSdkDescriptorProfile));
            fields.Add("processScopedOpenFileLimit",JsonSerializer.SerializeToElement(512));
            receiptBody=CanonicalJson.Parse(JsonSerializer.Serialize(fields,Json),131072);
        }
        Atomic(receiptPath,System.Text.Encoding.UTF8.GetBytes(CanonicalJson.Canonical(CanonicalJson.Seal(receiptBody))),131072);
        if(failure is not null)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        total.Token.ThrowIfCancellationRequested();jobs.CheckReservation(reservation,true);if(watch.ElapsedMilliseconds>=stageWall)throw Error("PreflightStageWallLimit");
        if(actual is null)throw Error("PreflightExecutionUnconfirmed");
        var measurement=new Ecp5PhysicalStageMeasurement(reservation.JobId,reservation.AttemptId,reservation.JobPlanHash,worker.Id,watch.ElapsedMilliseconds,actual.Code,actual.ExitCode,actual.Output.LongLength,actual.Error.LongLength,true,MeasurementSource);
        return new(measurement,receiptPath,Path.Combine(control,"stdout.bin"),Path.Combine(control,"stderr.bin"),actual.Output,actual.Error);
    }
    internal static void ValidateRole(string role,string resourceKey)
    {if(!Roles.Contains(role,StringComparer.Ordinal)||resourceKey!=ResourceKey)throw Error("PreflightRole");}
    internal static void ValidateManagedSdkRole(string role,string resourceKey)
    {if(role is not("source-prepare" or "prefix-128" or "native-full")||resourceKey!=ManagedSdkResourceKey)throw Error("PreflightManagedSdkRole");}
    internal static void ValidateManagedSdkExecutor(string executable,IReadOnlyDictionary<string,string> environment)
    {
        if(!environment.TryGetValue("DOTNET_ROOT",out string? sdk)||!Path.IsPathFullyQualified(sdk)||!Path.IsPathFullyQualified(executable)||
            Path.GetFullPath(executable)!=Path.Combine(Path.TrimEndingDirectorySeparator(Path.GetFullPath(sdk)),"dotnet"))throw Error("PreflightManagedSdkExecutor");
    }
    internal static string OwnedPath(string root,string path,bool allowRoot)
    {
        root=Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));path=Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));RejectLinks(path);
        if(!(allowRoot&&path==root)&&!path.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.Ordinal))throw Error("PreflightOwnedPath");return path;
    }
    private static bool IsWithin(string root,string path)=>path==root||path.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.Ordinal);
    private static void Digest(string hash){if(hash is null||hash.Length!=64||hash.Any(c=>c is not(>='0' and <='9' or >='a' and <='f')))throw Error("PreflightBindingHash");}
}
