using System.Diagnostics;
using System.Text;
using System.Text.Json;
using CSharpHDL.Protocol;
using static CSharpHDL.Eda.EdaJobFiles;

namespace CSharpHDL.Eda;

public enum SolverWorkerKind { CompileHdl, RunHdl, RunTransient }

public sealed record SolverJobLimits(int WallTimeMs=15_000, long MemoryBytes=268_435_456,
    int StorageBytes=1_048_576, int OutputBytes=65_536, int MaximumSteps=4096,
    int MaximumEvents=4096, int MaximumIterations=16);

public sealed record SolverJobStatus(Guid JobId, Guid AttemptId, string PlanSha256, SolverWorkerKind Worker,
    string Lifecycle, string Code, int? ExitCode, bool CancelRequested, string Verification,
    string? StdoutSha256, string? StderrSha256, IReadOnlyList<EdaJobArtifact> Artifacts);

/// <summary>Private executable plan created by the trusted local AMS-1 adapter.</summary>
internal sealed class SolverWorkerPlan
{
    internal SolverWorkerPlan(string scope, SolverWorkerKind worker, string configurationSha256,
        SolverJobLimits limits, byte[] input, string inputName, string? outputName, EdaLocalWorker invocation)
    {
        Scope=scope; Worker=worker; Limits=limits; Input=input; InputName=inputName; OutputName=outputName;
        InputSha256=Hash(input);
        Identity=CanonicalJson.Hash(JsonSerializer.SerializeToElement(new
        {
            schema="chdl.ams.solver-worker-plan.v1", scope, profileSha256=SolverWorkerBindings.ProfileSha256,
            guardianSha256=EdaJobProcess.SolverGuardianHash, worker, configurationSha256, limits, inputName,
            inputSha256=InputSha256, outputName, arguments=invocation.Arguments, executableSha256=invocation.ExecutableHash,
            processCount=8, parallelJobs=2, scratchBytes=SolverLocalJobs.ScratchBytes
        }, Json));
    }

    internal string Scope { get; }
    internal SolverWorkerKind Worker { get; }
    internal SolverJobLimits Limits { get; }
    internal byte[] Input { get; }
    internal string InputSha256 { get; }
    internal string InputName { get; }
    internal string? OutputName { get; }
    internal string Identity { get; }
}

/// <summary>Owned solver process attempts. The managed adapter alone supplies executable inputs.</summary>
public sealed class SolverLocalJobs
{
    private const int MaxJobs = 16;
    private const int ParallelJobs = 2;
    private const long StoreBytes = 33_554_432;
    internal const long IndexedStoreBytes = 100_663_296;
    internal const int IndexedStorageBytes = 16_777_216;
    internal const int IndexedMaximumSteps = 196_608;
    internal const int ScratchBytes = 262_144;
    private const int ControlBytes = 262_144;
    private static readonly UTF8Encoding Utf8 = new(false,true);
    private readonly string root;
    private readonly string scope;
    private readonly Guid owner;
    private readonly SolverWorkerBindings bindings;
    private readonly bool indexed;
    private long StoreBudget => indexed ? IndexedStoreBytes : StoreBytes;

    private sealed record StoreOwner(Guid OwnerId, string Scope);
    private sealed record Attempt(Guid OwnerId, string Scope, string KeyHash, long Reserve, SolverJobStatus Status,
        string InputName, string? OutputName, SolverJobLimits Limits);

    public SolverLocalJobs(string root, Guid owner, SolverWorkerRoots roots) : this(root, owner, roots, false) { }

    internal SolverLocalJobs(string root, Guid owner, SolverWorkerRoots roots, bool indexed)
    {
        if (owner == Guid.Empty || !Path.IsPathFullyQualified(root) || root.Any(char.IsControl)) throw Error("SolverJobOwner");
        this.root=Path.GetFullPath(root);
        this.owner=owner;
        this.indexed=indexed;
        bindings=new(roots);
        scope=CanonicalJson.Hash(JsonSerializer.SerializeToElement(new { owner, root=this.root, bindings.ScopeSha256,
            profile=SolverWorkerBindings.ProfileSha256, guardian=EdaJobProcess.SolverGuardianHash },Json));
    }

    internal SolverWorkerPlan Plan(SolverWorkerKind worker, ReadOnlySpan<byte> input, string configurationSha256,
        SolverJobLimits limits)
    {
        bool indexedTransient = indexed && worker == SolverWorkerKind.RunTransient;
        if (limits is not { WallTimeMs: >=25 and <=15_000, MemoryBytes: >=33_554_432 and <=536_870_912,
            StorageBytes: >=1024, OutputBytes: >=128 and <=65_536,
            MaximumSteps: >=1, MaximumEvents: >=1 and <=4096, MaximumIterations: >=1 and <=16 } ||
            limits.StorageBytes > (indexedTransient ? IndexedStorageBytes : 1_048_576) ||
            limits.MaximumSteps > (indexedTransient ? IndexedMaximumSteps : 4096))
            throw Error("SolverJobLimits");
        if (!SolverWorkerBindings.IsSha256(configurationSha256) || input.IsEmpty || input.Length > limits.StorageBytes / 2)
            throw Error("SolverInputBinding");
        string text;
        try {text=Utf8.GetString(input);}
        catch(DecoderFallbackException) {throw Error("SolverInputEncoding");}
        if (text.Contains('\0')) throw Error("SolverInputEncoding");
        if (worker == SolverWorkerKind.RunHdl) bindings.ValidateCompiledHdl(text);
        (string inputName, string? outputName) = worker switch
        {
            SolverWorkerKind.CompileHdl => ("input.v","design.vvp"),
            SolverWorkerKind.RunHdl => ("design.vvp",null),
            SolverWorkerKind.RunTransient => ("request.cir","electrical.tsv"),
            _ => throw Error("SolverWorkerKind")
        };
        return new(scope, worker, configurationSha256, limits, input.ToArray(), inputName, outputName, bindings.Worker(worker));
    }

    internal async Task<SolverJobStatus> StartAsync(SolverWorkerPlan plan,string expectedSha256,string key,
        CancellationToken token=default)
    {
        if (plan.Scope != scope || plan.Identity != expectedSha256 || Hash(plan.Input) != plan.InputSha256)
            throw Error("SolverPlanStale");
        string keyHash=KeyHash(key);
        token.ThrowIfCancellationRequested();
        bindings.Revalidate(token);
        string directory=AttemptPath(keyHash);
        Attempt record;
        FileStream lease;
        using (Gate(create:true))
        {
            var entries=Attempts().Select(RecoverIfUnowned).ToArray();
            var existing=entries.SingleOrDefault(item=>item.KeyHash==keyHash);
            if (existing is not null)
            {
                if (existing.Status.PlanSha256 != expectedSha256) throw Error("SolverDuplicateKey");
                return existing.Status;
            }
            long reserve=plan.Limits.StorageBytes + plan.Limits.OutputBytes + ScratchBytes + ControlBytes;
            if (entries.Length>=MaxJobs || entries.Sum(item=>item.Reserve)+reserve>StoreBudget) throw Error("SolverStoreReserve");
            if (entries.Count(item=>IsActive(item.Status))>=ParallelJobs) throw Error("SolverParallelLimit");
            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(directory);
            try
            {
                foreach(string folder in new[]{"work","control","scratch","control/spice"})
                    Directory.CreateDirectory(Path.Combine(directory,folder));
                Atomic(Path.Combine(directory,"work",plan.InputName),plan.Input,plan.Limits.StorageBytes);
                Atomic(Path.Combine(directory,"control/spice/spinit"),[]);
                using (File.Create(Path.Combine(directory,".session"))) { }
                lease=new FileStream(Path.Combine(directory,".lease"),FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None);
            }
            catch(IOException) {throw Error("SolverAttemptSetup");}
            record=new(owner,scope,keyHash,reserve,new(Guid.NewGuid(),Guid.NewGuid(),plan.Identity,plan.Worker,
                "Running","Accepted",null,false,"NotVerified",null,null,[]),plan.InputName,plan.OutputName,plan.Limits);
            try { Write(record); }
            catch {lease.Dispose();throw;}
        }
        using (lease)
        using (var stop=CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            EdaJobProcessExit? result=null;
            string code;
            try
            {
                var running=Execute(plan,directory,stop.Token);
                try
                {
                    while (!running.IsCompleted)
                    {
                        await Task.WhenAny(running,Task.Delay(20));
                        using (Gate(create:false))
                            if (ReadAttempt(keyHash).Status.CancelRequested) stop.Cancel();
                    }
                }
                finally
                {
                    if (!running.IsCompleted) stop.Cancel();
                    result=await running;
                }
                code=result.Code;
            }
            catch (OperationCanceledException) {code="Cancelled";}
            catch (EdaJobException e) {code=e.Code;}
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or JsonException)
            {code="SolverWorkerIO";}
            using (Gate(create:false)) return Finish(plan,ReadAttempt(keyHash),directory,code,result);
        }
    }

    public SolverJobStatus? Status(string key)
    {
        string hash=KeyHash(key);
        if (!Directory.Exists(root)) return null;
        using (Gate(create:false))
            return Directory.Exists(AttemptPath(hash)) ? RecoverIfUnowned(ReadAttempt(hash)).Status : null;
    }

    public SolverJobStatus? Cancel(string key)
    {
        string hash=KeyHash(key);
        if (!Directory.Exists(root)) return null;
        using (Gate(create:false))
        {
            if (!Directory.Exists(AttemptPath(hash))) return null;
            var row=RecoverIfUnowned(ReadAttempt(hash));
            if (row.Status.Lifecycle != "Running") return row.Status;
            row=row with {Status=row.Status with {CancelRequested=true}};
            Write(row);
            return row.Status;
        }
    }

    public SolverJobStatus? Cleanup(string key)
    {
        string hash=KeyHash(key);
        if (!Directory.Exists(root)) return null;
        using (Gate(create:false))
        {
            string directory=AttemptPath(hash);
            if (!Directory.Exists(directory)) return null;
            var row=RecoverIfUnowned(ReadAttempt(hash));
            if (IsActive(row.Status)) throw Error("SolverAttemptActive");
            using var lease=ExclusiveOrNull(Path.Combine(directory,".lease"));
            using var session=ExclusiveOrNull(Path.Combine(directory,".session"));
            if (lease is null || session is null) throw Error("SolverAttemptActive");
            string work=Path.Combine(directory,"work"), scratch=Path.Combine(directory,"scratch");
            if (Directory.Exists(work)) _=Scan(work,Roster(row.InputName,row.OutputName),Math.Max(2_097_152,row.Limits.StorageBytes),false);
            if (Directory.Exists(scratch)) Ecp5JobScratch.Check(scratch,ScratchBytes);
            // Withdraw capture authority before removing any bytes. A repeated cleanup is safe after interruption.
            row=row with {Status=row.Status with {Artifacts=[]}};
            Write(row);
            if (Directory.Exists(work)) Directory.Delete(work,true);
            if (Directory.Exists(scratch)) Directory.Delete(scratch,true);
            Write(row with {Reserve=ControlBytes + row.Limits.OutputBytes});
            return row.Status;
        }
    }

    internal byte[] ReadCapture(string key,string name)
    {
        string hash=KeyHash(key);
        using (Gate(create:false))
        {
            var row=ReadAttempt(hash);
            if (row.Status.Lifecycle != "Completed") throw Error("SolverCaptureUnavailable");
            string folder=name is "stdout.log" or "stderr.log" ? "control" : "work";
            string? expected=name switch
            {
                "stdout.log" => row.Status.StdoutSha256, "stderr.log" => row.Status.StderrSha256,
                _ => row.Status.Artifacts.SingleOrDefault(item=>item.LogicalPath==name)?.Sha256
            };
            if (expected is null) throw Error("SolverCaptureUnavailable");
            byte[] data=Read(Path.Combine(AttemptPath(hash),folder,name),row.Limits.StorageBytes);
            if (Hash(data)!=expected) throw Error("SolverCaptureChanged");
            return data;
        }
    }

    internal FileStream OpenTransientCapture(string key, CancellationToken token)
    {
        string hash=KeyHash(key);
        using var gate=Gate(create:false);
        var row=ReadAttempt(hash);
        var artifact=row.Status.Artifacts.SingleOrDefault(item=>item.LogicalPath=="electrical.tsv");
        if (row.Status is not {Lifecycle:"Completed",Worker:SolverWorkerKind.RunTransient} || artifact is null)
            throw Error("SolverCaptureUnavailable");
        var stream=OpenBounded(Path.Combine(AttemptPath(hash),"work",artifact.LogicalPath),row.Limits.StorageBytes);
        try
        {
            if (stream.Length!=artifact.Bytes || Hash(stream,row.Limits.StorageBytes,token)!=artifact.Sha256)
                throw Error("SolverCaptureChanged");
            stream.Position=0;
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    private Task<EdaJobProcessExit> Execute(SolverWorkerPlan plan,string directory,CancellationToken cancel)
    {
        string work=Path.Combine(directory,"work"), control=Path.Combine(directory,"control"), scratch=Path.Combine(directory,"scratch");
        string spice=Path.Combine(control,"spice");
        if (Hash(Read(Path.Combine(work,plan.InputName),plan.Limits.StorageBytes))!=plan.InputSha256 ||
            Read(Path.Combine(spice,"spinit"),1).Length!=0) throw Error("SolverInputChanged");
        var limits=JsonSerializer.SerializeToElement(new { plan.Limits.WallTimeMs, plan.Limits.StorageBytes,plan.Limits.MemoryBytes,
            stdoutBytes=plan.Limits.OutputBytes,stderrBytes=plan.Limits.OutputBytes,processCount=8,terminateMs=5000 },Json);
        var env=new Dictionary<string,string>(StringComparer.Ordinal) { ["TMPDIR"]=scratch,
            ["SPICE_LIB_DIR"]=spice,["SPICE_SCRIPTS"]=spice };
        return EdaJobProcess.RunSolverCommand(bindings.JobOptions(root,owner),bindings.Worker(plan.Worker),control,work,
            limits,Roster(plan.InputName,plan.OutputName),cancel,scratch,ScratchBytes,env,plan.Limits.OutputBytes);
    }

    private SolverJobStatus Finish(SolverWorkerPlan plan,Attempt row,string directory,string code,EdaJobProcessExit? result)
    {
        EdaJobArtifact[] artifacts=[];
        if (code=="ProcessCompleted" && row.Status.CancelRequested) code="Cancelled";
        if (code=="ProcessCompleted")
        {
            try
            {
                var output=Scan(Path.Combine(directory,"work"),Roster(plan.InputName,plan.OutputName),plan.Limits.StorageBytes,true);
                if (output.Single(item=>item.LogicalPath==plan.InputName).Sha256!=plan.InputSha256) throw Error("SolverInputChanged");
                if (plan.Worker==SolverWorkerKind.RunTransient)
                {
                    using var data=OpenBounded(Path.Combine(directory,"work",plan.OutputName!),plan.Limits.StorageBytes);
                    if (TooManyLines(data,plan.Limits.MaximumSteps+1)) throw Error("SolverStepLimit");
                }
                if (plan.Worker==SolverWorkerKind.RunHdl && LineCount(result!.Output)>plan.Limits.MaximumEvents)
                    throw Error("SolverEventLimit");
                artifacts=output.Where(item=>item.LogicalPath==plan.OutputName).ToArray();
            }
            catch (EdaJobException e) {code=e.Code;}
            catch (IOException) {code="SolverWorkerIO";}
        }
        string? stdout=null, stderr=null;
        if (result is not null)
        {
            Atomic(Path.Combine(directory,"control/stdout.log"),result.Output,plan.Limits.OutputBytes);
            Atomic(Path.Combine(directory,"control/stderr.log"),result.Error,plan.Limits.OutputBytes);
            stdout=Hash(result.Output); stderr=Hash(result.Error);
        }
        string lifecycle=code switch {"ProcessCompleted"=>"Completed","Cancelled"=>"Cancelled",
            "TerminationUnconfirmed"=>"CleanupPending",_=>"Failed"};
        var status=row.Status with {Lifecycle=lifecycle,Code=code,ExitCode=result?.ExitCode,
            StdoutSha256=stdout,StderrSha256=stderr,Artifacts=artifacts};
        Write(row with {Status=status});
        return status;
    }

    private Attempt RecoverIfUnowned(Attempt row)
    {
        if (!IsActive(row.Status)) return row;
        string directory=AttemptPath(row.KeyHash);
        using var lease=ExclusiveOrNull(Path.Combine(directory,".lease"));
        if (lease is null) return row;
        using var session=ExclusiveOrNull(Path.Combine(directory,".session"));
        if (session is null) return row;
        row=row with {Status=row.Status with {Lifecycle="Interrupted",Code="OwnerLostNoReplay",Artifacts=[]}};
        Write(row);
        return row;
    }

    private FileStream Gate(bool create)
    {
        if (!OperatingSystem.IsMacOS()) throw Error("SolverHostUnavailable");
        RejectLinks(root);
        string marker=Path.Combine(root,"owner.json"), gate=Path.Combine(root,".lock");
        const UnixFileMode ownerOnly=UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute;
        if (create)
        {
            Directory.CreateDirectory(root,ownerOnly);
            if (!File.Exists(marker) && !File.Exists(gate) && Directory.EnumerateFileSystemEntries(root).Any(path=>path!=gate))
                throw Error("SolverForeignStore");
        }
        else if (!File.Exists(marker)) throw Error("SolverForeignStore");
        if ((File.GetUnixFileMode(root)&~ownerOnly)!=0) throw Error("SolverStorePermissions");
        RejectLinks(gate);
        var timer=Stopwatch.StartNew();
        FileStream held;
        while(true)
        {
            try {held=new FileStream(gate,create?FileMode.OpenOrCreate:FileMode.Open,FileAccess.ReadWrite,FileShare.None);break;}
            catch(IOException) when(timer.ElapsedMilliseconds<2000) {Thread.Sleep(10);}
        }
        try
        {
            Regular(gate);
            if (!File.Exists(marker) && create)
            {
                if (Directory.EnumerateFileSystemEntries(root).Any(path=>path!=gate)) throw Error("SolverForeignStore");
                Atomic(marker,Wrap(new StoreOwner(owner,scope)));
            }
            if (ReadWrapped<StoreOwner>(marker)!=new StoreOwner(owner,scope)) throw Error("SolverForeignStore");
            return held;
        }
        catch {held.Dispose();throw;}
    }

    private IEnumerable<Attempt> Attempts()
    {
        int count=0;
        foreach (string path in Directory.EnumerateFileSystemEntries(root))
        {
            string name=Path.GetFileName(path);
            if (name is "owner.json" or ".lock") continue;
            if (++count>MaxJobs || !SolverWorkerBindings.IsSha256(name) || !Directory.Exists(path)) throw Error("SolverForeignStore");
            yield return ReadAttempt(name);
        }
    }

    private Attempt ReadAttempt(string hash)
    {
        var row=ReadWrapped<Attempt>(Path.Combine(AttemptPath(hash),"attempt.json"));
        if (row.KeyHash!=hash || row.OwnerId!=owner || row.Scope!=scope || row.Reserve<ControlBytes || row.Reserve>StoreBudget)
            throw Error("SolverForeignAttempt");
        return row;
    }

    private void Write(Attempt row) => Atomic(Path.Combine(AttemptPath(row.KeyHash),"attempt.json"),Wrap(row));
    private string AttemptPath(string hash) => Path.Combine(root,hash);
    private static bool IsActive(SolverJobStatus row) => row.Lifecycle is "Running" or "CleanupPending";
    private static HashSet<string> Roster(string input,string? output) => output is null ? [input] : [input,output];

    private static int LineCount(byte[] data)
    {
        int lines=data.Length>0 && data[^1]!='\n' ? 1 : 0;
        foreach (byte value in data) if (value=='\n') lines++;
        return lines;
    }

    private static bool TooManyLines(Stream data, int maximum)
    {
        var buffer=new byte[32768];
        int lines=0, read, last=-1;
        while ((read=data.Read(buffer))!=0)
        {
            last=buffer[read-1];
            for (int i=0;i<read;i++)
                if (buffer[i]=='\n' && ++lines>maximum) return true;
        }
        return lines+(last>=0 && last!='\n'?1:0)>maximum;
    }

    private static FileStream? ExclusiveOrNull(string path)
    {
        Regular(path);
        try {return new(path,FileMode.Open,FileAccess.ReadWrite,FileShare.None);}
        catch(IOException) {return null;}
    }

    private static string KeyHash(string key)
    {
        if (key.Length is <1 or >128 || key.Any(ch=>ch is <'!' or >'~')) throw Error("SolverJobKey");
        return Hash(Utf8.GetBytes(key));
    }
}
