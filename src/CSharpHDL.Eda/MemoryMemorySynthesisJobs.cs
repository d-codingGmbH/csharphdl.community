using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using CSharpHDL.Protocol;

namespace CSharpHDL.Eda;

/// <summary>Explicit single-attempt source-bound synthesis. Never replays a serialized process receipt.</summary>
public static class MemorySynthesisJobs
{
    private const long OwnedBytes = 134217728, MappedBytes = 67108864;
    private const int LogBytes = 16777216;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private sealed record Receipt(string Root, string PlanHash, string ReportHash,
        IReadOnlyDictionary<string,string> Buffers, IReadOnlyDictionary<string,string> Files);
    private static readonly ConditionalWeakTable<MemorySynthesisRunResult,Receipt> Live = new();

    public static async Task<MemorySynthesisRunResult> RunAsync(MemorySynthesisPlan plan,
        MemorySynthesisRegistration registration, string freshWorkRoot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan); ArgumentNullException.ThrowIfNull(registration);
        cancellationToken.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(freshWorkRoot)) throw EdaJobFiles.Error("M16WorkRoot");
        string root = Path.GetFullPath(freshWorkRoot); EdaJobFiles.RejectLinks(root);
        if (Directory.Exists(root) || File.Exists(root)) throw EdaJobFiles.Error("M16WorkRootExists");
        plan.Revalidate(cancellationToken); registration.Validate(cancellationToken);
        Directory.CreateDirectory(root);
        if (OperatingSystem.IsMacOS()) File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using (new FileStream(Path.Combine(root,".session"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite)) { }
        string work = Path.Combine(root,"work"), control = Path.Combine(root,"control"), scratch = Path.Combine(root,"scratch"), logs = Path.Combine(root,"logs");
        foreach (string directory in new[] { work, control, scratch, logs }) Directory.CreateDirectory(directory);
        Guid attempt = Guid.NewGuid();
        var allowed = new HashSet<string>(StringComparer.Ordinal) { "build/mapped.json", "build/mapped.v", "build/statistics.json" };
        string code = "NotStarted", processCode = "NotStarted"; int? exit = null;
        bool confirmed = false, invoked = false, afterValidated = false;
        byte[] stdout = [], stderr = [], context = [], mapped = [], statistics = [], verilog = [];
        string report = "{}";
        int? resourceCellPrefix=null;
        long retainedBytes=0;
        var materialHashes=new Dictionary<string,string>(StringComparer.Ordinal); bool materialFrozen=false;
        try
        {
            {
                var inputs=plan.MaterializeInputs(cancellationToken);
                long materialBytes=inputs.Values.Sum(v=>(long)v.Length); retainedBytes+=materialBytes; Check();
                foreach (var input in inputs) Write(input.Key,input.Value.Span);
                retainedBytes-=materialBytes;
            }
            Write("planning/plan.json",Utf8.GetBytes(plan.Json)); Write("planning/goal.json",Utf8.GetBytes(plan.GoalJson));
            Write("planning/registration.json",Utf8.GetBytes(CanonicalJson.Canonical(registration.Descriptor)));
            Write("inputs/memory.v",Utf8.GetBytes(plan.PhysicalVerilog)); Write("scripts/synthesis.ys",Utf8.GetBytes(plan.Script));
            var materials = EdaJobFiles.Scan(work,allowed,OwnedBytes,false).Select(f=>new { path=f.LogicalPath, bytes=f.Bytes,
                sha256=Ecp5JobRegistration.FileHash(Path.Combine(work,f.LogicalPath),OwnedBytes,cancellationToken) }).ToArray();
            Write("planning/materials.json",JsonSerializer.SerializeToUtf8Bytes(new { schema="chdl.m16.memory-synthesis.materials.v1", planHash=plan.Identity, materials }));
            materialFrozen=true; VerifyMaterials();
            Directory.CreateDirectory(Path.Combine(work,"build")); Check();
            var worker = new EdaLocalWorker("m16-memory-synthesis",registration.Yosys,registration.YosysHash,
                ["-Q","-T","-s","scripts/synthesis.ys"],"m16-memory-synthesis");
            var options = new EdaJobOptions(root,Guid.NewGuid(),registration.Python,MemorySynthesisRegistration.PythonHash,[worker],new());
            var limits = MemorySynthesisPlan.JsonData(new { wallTimeMs=120000, terminateMs=5000,
                stdoutBytes=LogBytes, stderrBytes=LogBytes, storageBytes=OwnedBytes, memoryBytes=2147483648L, processCount=16 });
            using (var output = new FileStream(Path.Combine(logs,"stdout.bin"),FileMode.CreateNew,FileAccess.Write,FileShare.Read))
            using (var error = new FileStream(Path.Combine(logs,"stderr.bin"),FileMode.CreateNew,FileAccess.Write,FileShare.Read))
            {
                invoked=true;
                var actual = await EdaJobProcess.RunCommand(options,worker,control,work,limits,allowed,cancellationToken,
                    registration.Environment(scratch),scratch,OwnedBytes,LogBytes,Check,(isError,chunk)=>
                    { Interlocked.Add(ref retainedBytes,chunk.Length*2L); CheckBudget(chunk.Length);
                        var stream=isError?error:output; stream.Write(chunk.Span); stream.Flush(); Check(); });
                processCode=actual.Code; code=actual.Code; exit=actual.ExitCode;
                stdout=actual.Output; stderr=actual.Error; confirmed=actual.Code!="GuardianLost";
            }
            retainedBytes=(long)stdout.Length+stderr.Length;
            Check(); registration.Validate(CancellationToken.None); afterValidated=true;
            plan.Revalidate(cancellationToken); VerifyMaterials();
            if(plan.IsLogicMemoryFault && processCode=="ProcessCompleted" && exit==0)
            {
                string path=Path.Combine(work,"build/mapped.json"); EdaJobFiles.Regular(path);
                using var raw=File.OpenRead(path);
                resourceCellPrefix=MemorySynthesisVerification.FirstResourceViolation(raw,cancellationToken);
            }
            if(resourceCellPrefix is null)
            { mapped=ReadOptional("build/mapped.json",MappedBytes); verilog=ReadOptional("build/mapped.v",MappedBytes); }
            statistics=ReadOptional("build/statistics.json",LogBytes);
            context=Context(); retainedBytes+=context.Length; Write("planning/context.json",context);
            if(resourceCellPrefix is not null) code="ResourceBudget";
            else if (processCode=="ProcessCompleted" && exit==0)
            {
                var verification=MemorySynthesisVerification.Verify(Input(),cancellationToken,
                    OwnedBytes-Ecp5JobScratch.Measure(root,OwnedBytes));
                code=verification.Code; report=verification.ReportJson;
            }
        }
        catch (OperationCanceledException) { code="Cancelled"; if(processCode=="NotStarted") processCode=code; }
        catch (EdaJobException error) { code=error.Code; if(error.Code=="TerminationUnconfirmed") { processCode=code; confirmed=false; } }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ProtocolContractException or
            InvalidOperationException or ArgumentException or FormatException or OverflowException or System.ComponentModel.Win32Exception)
        { code="M16SynthesisEvidenceIO"; }
        finally
        {
            if (invoked && !afterValidated)
            {
                try { registration.Validate(CancellationToken.None); afterValidated=true; }
                catch (Exception error) when (error is EdaJobException or IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
                { code="M16InstalledClosureChanged"; }
            }
        }
        // Failures retain the original partial files/streams, never a fabricated
        // completion receipt or a fresh positive interpretation of old bytes.
        try
        {
            if (stdout.Length==0 && File.Exists(Path.Combine(logs,"stdout.bin"))) stdout=ReadLog("stdout.bin");
            if (stderr.Length==0 && File.Exists(Path.Combine(logs,"stderr.bin"))) stderr=ReadLog("stderr.bin");
            retainedBytes-=context.Length; context=Context(); retainedBytes+=context.Length; Write("planning/context.json",context);
            if (report=="{}" || code!="MappedStructureVerified") report=JsonSerializer.Serialize(new { schema="chdl.m16.memory-synthesis-run.v1",
                code, success=false, processCode, exitCode=exit, terminationConfirmed=confirmed, registrationValidatedAfter=afterValidated,
                attemptId=attempt, planHash=plan.Identity, goalHash=plan.GoalHash, ownedProducer=false,
                reachableCellLowerBound=resourceCellPrefix, maximumReachableCells=512,
                largeMappedPayloadRetainedOnDisk=resourceCellPrefix is not null,
                mappedFunctional="NotEvaluated", timing="NotEvaluated", device="NotEvaluated" });
            Write("reports/verification.json",Utf8.GetBytes(report)); Check();
        }
        catch (Exception error) when (error is EdaJobException or IOException or UnauthorizedAccessException or JsonException)
        { code=error is EdaJobException job?job.Code:"M16SynthesisEvidenceIO"; }
        bool producer=invoked && confirmed && afterValidated && processCode=="ProcessCompleted" && exit==0;
        var result=new MemorySynthesisRunResult(code,producer,Input(),report,root,exit);
        if (result.Code=="MappedStructureVerified" && producer)
        {
            try
            {
                VerifyMaterials(); Check();
                var files=Directory.EnumerateFiles(root,"*",SearchOption.AllDirectories).ToDictionary(p=>Path.GetRelativePath(root,p),
                    p=>Ecp5JobRegistration.FileHash(p,OwnedBytes,CancellationToken.None),StringComparer.Ordinal);
                Live.Add(result,new(root,plan.Identity,Hash(Utf8.GetBytes(report)),Buffers(result.VerificationInput),files));
            }
            catch (Exception error) when (error is EdaJobException or IOException or UnauthorizedAccessException)
            { return new("M16SynthesisEvidenceIO",false,Input(),report,root,exit); }
        }
        return result;

        MemorySynthesisVerificationInput Input()=>new(plan,context,mapped,statistics,verilog,stdout,stderr);
        byte[] Context()
        {
            CheckBudget(131072);
            return JsonSerializer.SerializeToUtf8Bytes(new { schema="chdl.m16.memory-synthesis.context.v1",planHash=plan.Identity,
            goalHash=plan.GoalHash,profileHash=plan.ProfileHash,registrationHash=registration.Identity,guardianHash=MemorySynthesisPlan.GuardianHash,
            ownerId=plan.Request.OwnerId,candidateId=plan.Request.CandidateId,attemptId=attempt.ToString("D"),processCode,exitCode=exit,
            terminationConfirmed=confirmed,artifacts=new { mappedJson=Artifact("build/mapped.json",mapped),statisticsJson=Artifact("build/statistics.json",statistics),
                mappedVerilog=Artifact("build/mapped.v",verilog),stdout=Artifact(null,stdout),stderr=Artifact(null,stderr) } });
        }
        object Artifact(string? path,byte[] bytes)
        {
            if(resourceCellPrefix is not null && path is not null)
            { string full=Path.Combine(work,path); return new { sha256=Ecp5JobRegistration.FileHash(full,MappedBytes),bytes=new FileInfo(full).Length }; }
            return new { sha256=Hash(bytes),bytes=bytes.Length };
        }
        byte[] ReadLog(string name)
        {
            string path=Path.Combine(logs,name); CheckBudget(checked(new FileInfo(path).Length*2));
            byte[] value=EdaJobFiles.Read(path,LogBytes); retainedBytes+=value.Length; Check(); return value;
        }
        byte[] ReadOptional(string relative,long maximum)
        {
            string path=Path.Combine(work,relative); if(!File.Exists(path)) return [];
            long bytes=new FileInfo(path).Length; CheckBudget(checked(bytes*2));
            byte[] value=EdaJobFiles.Read(path,maximum); retainedBytes+=value.Length; Check(); return value;
        }
        void Write(string relative,ReadOnlySpan<byte> bytes)
        {
            EdaOfflinePlanner.CheckPath(relative); string path=Path.Combine(work,relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!); allowed.Add(relative);
            CheckBudget(bytes.Length*2L);
            EdaJobFiles.Atomic(path,bytes.ToArray(),(int)OwnedBytes);
            if(!materialFrozen) materialHashes[relative]=Hash(bytes);
            Check();
        }
        void VerifyMaterials()
        {
            foreach(var material in materialHashes)
                if(Ecp5JobRegistration.FileHash(Path.Combine(work,material.Key),OwnedBytes)!=material.Value)
                    throw EdaJobFiles.Error("M16MaterialChanged");
        }
        void Check()=>CheckBudget(0);
        void CheckBudget(long pending)
        {
            long disk=Ecp5JobScratch.Measure(root,OwnedBytes), retained=Volatile.Read(ref retainedBytes);
            if(pending<0 || retained<0 || disk>OwnedBytes-retained || pending>OwnedBytes-retained-disk) throw EdaJobFiles.Error("StorageLimit");
            long mappedBytes=0; foreach(string name in new[]{"mapped.json","mapped.v"})
                if(File.Exists(Path.Combine(work,"build",name))) mappedBytes+=new FileInfo(Path.Combine(work,"build",name)).Length;
            if(mappedBytes>MappedBytes) throw EdaJobFiles.Error("M16MappedArtifactLimit");
        }
    }

    /// <summary>Rechecks a result issued by this live controller, including all retained file and raw-buffer identities.</summary>
    public static bool ValidateOwnedResult(MemorySynthesisRunResult result)
    {
        if (result is null || !Live.TryGetValue(result,out var receipt) || result.Code!="MappedStructureVerified" || !result.OwnedProducer) return false;
        try
        {
            _=Ecp5JobScratch.Measure(receipt.Root,OwnedBytes);
            if(result.VerificationInput.Plan.Identity!=receipt.PlanHash || Hash(Utf8.GetBytes(result.ReportJson))!=receipt.ReportHash) return false;
            var current=Buffers(result.VerificationInput);
            if(current.Count!=receipt.Buffers.Count || current.Any(p=>!receipt.Buffers.TryGetValue(p.Key,out string? hash)||hash!=p.Value)) return false;
            var files=Directory.EnumerateFiles(receipt.Root,"*",SearchOption.AllDirectories).Select(p=>Path.GetRelativePath(receipt.Root,p)).ToHashSet(StringComparer.Ordinal);
            if(!files.SetEquals(receipt.Files.Keys)) return false;
            foreach(var file in receipt.Files) if(Ecp5JobRegistration.FileHash(Path.Combine(receipt.Root,file.Key),OwnedBytes)!=file.Value) return false;
            return true;
        }
        catch(Exception error) when(error is EdaJobException or IOException or UnauthorizedAccessException) { return false; }
    }
    private static IReadOnlyDictionary<string,string> Buffers(MemorySynthesisVerificationInput input)=>new Dictionary<string,string>(StringComparer.Ordinal)
    { ["context"]=Hash(input.ContextJson.Span),["mappedJson"]=Hash(input.MappedJson.Span),["statisticsJson"]=Hash(input.StatisticsJson.Span),
        ["mappedVerilog"]=Hash(input.MappedVerilog.Span),["stdout"]=Hash(input.Stdout.Span),["stderr"]=Hash(input.Stderr.Span) };
    private static string Hash(ReadOnlySpan<byte> bytes)=>MemorySynthesisPlan.Hash(bytes);
}
