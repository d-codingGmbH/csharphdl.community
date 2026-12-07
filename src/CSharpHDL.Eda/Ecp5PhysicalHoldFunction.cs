using System.Diagnostics;
using System.Text;
using System.Text.Json;
using CSharpHDL.Protocol;
using static CSharpHDL.Eda.EdaJobFiles;

namespace CSharpHDL.Eda;

/// <summary>Explicit bounded qualification of the prepared mapped input. No P&amp;R, packer or programmer.</summary>
public static class Ecp5PhysicalHoldFunction
{
    private static readonly UTF8Encoding Utf8=new(false,true);
    private static readonly JsonSerializerOptions Json=new(){PropertyNamingPolicy=JsonNamingPolicy.CamelCase,WriteIndented=true,PropertyNameCaseInsensitive=true};
    public static Task<JsonElement> RunAsync(string root,Ecp5PhysicalRegistration registration,Ecp5PhysicalSynthesisInput originalInput,
        string parentMappedJson,string parentMappingReport,string holdPolicy,string python,string pythonHash,CancellationToken token=default)
        =>RunCoreAsync(root,registration,originalInput,parentMappedJson,parentMappingReport,holdPolicy,python,pythonHash,null,token);
    public static Task<JsonElement> RunMeasuredAsync(string root,Ecp5PhysicalRegistration registration,Ecp5PhysicalSynthesisInput originalInput,
        string parentMappedJson,string parentMappingReport,string holdPolicy,string python,string pythonHash,Action<Ecp5PhysicalStageMeasurement> measured,CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(measured);
        return RunCoreAsync(root,registration,originalInput,parentMappedJson,parentMappingReport,holdPolicy,python,pythonHash,measured,token);
    }
    private static async Task<JsonElement> RunCoreAsync(string root,Ecp5PhysicalRegistration registration,Ecp5PhysicalSynthesisInput originalInput,
        string parentMappedJson,string parentMappingReport,string holdPolicy,string python,string pythonHash,Action<Ecp5PhysicalStageMeasurement>? measured,CancellationToken token)
    {
        var clock=Stopwatch.StartNew();using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);deadline.CancelAfter(290000);
        if(pythonHash!="6e7ae61f68a3838094fc56590f84c52069a97d7816f6bb79e0e85995b340e464")throw Error("HoldFunctionGuardianRuntime");
        root=Path.GetFullPath(root);RejectLinks(root);
        if(Directory.Exists(root)||File.Exists(root))throw Error("HoldFunctionFreshRootRequired");
        var prepared=Ecp5PhysicalHoldPreparation.Prepare(parentMappedJson,parentMappingReport,holdPolicy,deadline.Token);
        registration.Validate(originalInput,deadline.Token);
        Directory.CreateDirectory(root);using var lease=new FileStream(Path.Combine(root,"run.lock"),FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None);
        using(var session=new FileStream(Path.Combine(root,".session"),FileMode.CreateNew,FileAccess.ReadWrite,FileShare.ReadWrite)){}
        string work=Path.Combine(root,"work"),scratch=Path.Combine(root,"scratch");Directory.CreateDirectory(work);Directory.CreateDirectory(scratch);
        foreach(string folder in new[]{"inputs","scripts","build","logs","reports"})Directory.CreateDirectory(Path.Combine(work,folder));
        foreach(string folder in new[]{"config","cache","data"})Directory.CreateDirectory(Path.Combine(scratch,folder));
        Guid job=Guid.NewGuid(),attempt=Guid.NewGuid();
        var receipts=new List<JsonElement>();var bound=new Dictionary<string,string>(StringComparer.Ordinal);
        string[] paths=["inputs/prepared.json","inputs/parent.json","inputs/parent-report.json","inputs/policy.json","inputs/preparation.json","scripts/export.ys","scripts/primitive-models.v","scripts/mapped-bench.v","build/prepared.v","build/prepared.vvp","build/mapped-trace.bin","reports/trace.json","logs/export.stdout","logs/export.stderr","logs/compile.stdout","logs/compile.stderr","logs/simulate.stdout","logs/simulate.stderr"];
        var allowed=paths.ToHashSet(StringComparer.Ordinal);
        void Put(string path,string text){byte[] bytes=Utf8.GetBytes(text);Atomic(Path.Combine(work,path),bytes,8388608);bound[path]=Hash(bytes);}
        void Validate(CancellationToken current)
        {
            current.ThrowIfCancellationRequested();registration.Validate(originalInput,current);
            Ecp5PhysicalHoldPreparation.ValidateForInputs(prepared,parentMappedJson,parentMappingReport,holdPolicy,current);
            foreach(var p in bound)if(Ecp5JobRegistration.FileHash(Path.Combine(work,p.Key),8388608,current)!=p.Value)throw Error("HoldFunctionInputChanged");
            Scan(work,allowed,67108864,false);Ecp5JobScratch.Check(scratch,16777216);
            current.ThrowIfCancellationRequested();if(clock.ElapsedMilliseconds>=290000)throw Error("HoldFunctionJobWall");
        }
        Put("inputs/prepared.json",prepared.MappedJson);Put("inputs/parent.json",parentMappedJson);Put("inputs/parent-report.json",parentMappingReport);Put("inputs/policy.json",holdPolicy);Put("inputs/preparation.json",prepared.ProofJson);
        // The pinned JSON reader restores parameter defaults, not
        // avail_parameters. Re-running hierarchy would reject even original
        // LUT4 instances. Serialize the complete selected mapped top and use
        // the exact qualified primitive sources in the mandatory compilation.
        // Backend bmux/demux/zero-width normalization has no target in these
        // source-pinned, scalar primitive-only prepared tops.
        Put("scripts/export.ys","read_json inputs/prepared.json\nselect -clear\nselect chdl_reference\nwrite_verilog -selected -norename -noattr build/prepared.v\n");
        var ffs=JsonSerializer.Deserialize<Ecp5PhysicalFlipFlop[]>(CanonicalJson.Parse(parentMappingReport,131072).GetProperty("flipFlops").GetRawText(),Json)!;
        if(ffs.Length!=29)throw Error("HoldFunctionRegisterInventory");
        Put("scripts/primitive-models.v",Ecp5PhysicalMappedBench.CreatePrimitiveTranslationUnit(registration.PrimitiveSources(deadline.Token)).Content);
        string planHash=Hash(Utf8.GetBytes(JsonSerializer.Serialize(new{schema="chdl-m13-hold-function-plan-v1",registration=registration.Descriptor,inputs=bound,prepared.Identity,guardianPythonExecutableHash=pythonHash,guardianExecutablePathHash=Hash(Utf8.GetBytes(Path.GetFullPath(python))),
            stages=new[]{"export","compile","simulate"},originalGoalHash=Ecp5PhysicalRoutePlan.GoalHash,limits=new{stageWall=60000,stageWork=50000,drain=5000,finalize=5000,jobWall=300000,memory=2147483648L,processes=8,work=67108864,scratch=16777216}},Json)));
        Atomic(Path.Combine(root,"plan.json"),JsonSerializer.SerializeToUtf8Bytes(new{schema="chdl-m13-hold-function-plan-v1",job,attempt,planHash,registration=registration.Descriptor,initialInputHashes=bound.ToDictionary(p=>p.Key,p=>p.Value),prepared.Identity,actualNativePayloadsMaximum=3,qualified=false},Json),262144);
        async Task Stage(string id,string tool,string[] args,string output)
        {
            var watch=Stopwatch.StartNew();using var active=CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);active.CancelAfter(50000);
            Validate(active.Token);var binding=registration.Tool(tool);string control=Path.Combine(root,"control-"+id);Directory.CreateDirectory(control);
            int allocation=checked(50000-(int)watch.ElapsedMilliseconds);if(allocation<=0)throw Error("HoldFunctionStageWall");
            var limits=CanonicalJson.Parse(JsonSerializer.Serialize(new{wallTimeMs=allocation,terminateMs=5000,stdoutBytes=4194304,stderrBytes=1048576,memoryBytes=2147483648L,storageBytes=67108864,processCount=8}));
            var actual=await EdaJobProcess.RunCommand(new(root,job,python,pythonHash,[],new()),new(id,binding.Path,binding.Hash,args,"m13-hold-function-only"),control,work,limits,allowed,active.Token,registration.Environment(scratch,tool),scratch,16777216);
            foreach(var (path,bytes) in new[]{("logs/"+id+".stdout",actual.Output),("logs/"+id+".stderr",actual.Error)})
            {Atomic(Path.Combine(work,path),bytes,4194304);bound[path]=Hash(bytes);}
            string library=registration.Resolve("resource:icarus-library");
            var receipt=CanonicalJson.Parse(JsonSerializer.Serialize(new{schema="chdl-m13-hold-function-native-process-v1",jobId=job,attemptId=attempt,jobPlanHash=planHash,stageId=id,toolId=tool,toolHash=binding.Hash,arguments=args.Select(a=>a==library?"resource:icarus-library":a),rawActualArgumentsHash=Hash(Utf8.GetBytes(JsonSerializer.Serialize(args))),
                processOutcome=actual.Code,nativeExitCode=actual.ExitCode,terminationConfirmed=true,stdoutHash=Hash(actual.Output),stderrHash=Hash(actual.Error),nativeAllocationMilliseconds=allocation},Json));
            receipts.Add(receipt);Atomic(Path.Combine(root,id+"-process.json"),Utf8.GetBytes(CanonicalJson.Canonical(CanonicalJson.Seal(receipt))),32768);
            if(actual.Code!="ProcessCompleted"||actual.ExitCode!=0||watch.ElapsedMilliseconds>=50000)throw Error("HoldFunctionNativeNonSuccess");
            if(!File.Exists(Path.Combine(work,output)))throw Error("HoldFunctionMissingOutput");
            bound[output]=Ecp5JobRegistration.FileHash(Path.Combine(work,output),8388608,deadline.Token);
            if(id=="export")
            {
                string diagnostics=Utf8.GetString(actual.Output)+"\n"+Utf8.GetString(actual.Error);
                if(diagnostics.Split('\n').Any(l=>l.TrimStart().StartsWith("Warning:",StringComparison.OrdinalIgnoreCase)||l.TrimStart().StartsWith("ERROR:",StringComparison.OrdinalIgnoreCase)))throw Error("HoldFunctionExportDiagnostic");
            }
            else if(id=="compile")
            {
                var checkedWarnings=Ecp5PhysicalSynthesisDiagnostics.Inspect(prepared.MappedJson,Utf8.GetString(Read(Path.Combine(work,"build/prepared.v"),1048576)),Utf8.GetString(Read(Path.Combine(work,"scripts/mapped-bench.v"),2097152)),Utf8.GetString(actual.Error),ffs,deadline.Token);
                if(!checkedWarnings.Success)throw Error(checkedWarnings.Code);
            }
            else if(actual.Error.Length!=0)throw Error("HoldFunctionSimulationDiagnostic");
            Validate(active.Token);active.Token.ThrowIfCancellationRequested();if(watch.ElapsedMilliseconds>=50000)throw Error("HoldFunctionStageWall");
            if(measured is not null)
            {
                measured(new(job,attempt,planHash,id,watch.ElapsedMilliseconds,actual.Code,actual.ExitCode,actual.Output.LongLength,actual.Error.LongLength,true,Ecp5PhysicalStageMeasurement.Source));
                // Caller notification is not an extra time allocation.
                active.Token.ThrowIfCancellationRequested();if(watch.ElapsedMilliseconds>=50000)throw Error("HoldFunctionStageWall");
            }
        }
        try
        {
            await Stage("export","yosys",["-Q","-T","-s","scripts/export.ys"],"build/prepared.v");
            Put("scripts/mapped-bench.v",Ecp5PhysicalMappedBench.EmitTranslationUnit(Utf8.GetString(Read(Path.Combine(work,"build/prepared.v"),1048576)),ffs,prepared.Identity));
            string library=registration.Resolve("resource:icarus-library");
            await Stage("compile","iverilog",["-B",library,"-g2001","-gno-xtypes","-gstrict-expr-width","-gno-specify","-gno-std-include","-gno-relative-include","-Wall","-t","vvp","-s","chdl_m13_mapped_bench","-o","build/prepared.vvp","scripts/primitive-models.v","scripts/mapped-bench.v"],"build/prepared.vvp");
            await Stage("simulate","vvp",["-M-","-N","-M",library,"build/prepared.vvp"],"build/mapped-trace.bin");
            var trace=Ecp5PhysicalMappedBench.InspectTrace(Read(Path.Combine(work,"build/mapped-trace.bin"),Ecp5PhysicalMappedBench.TraceBytes),prepared.Identity,Hash(Utf8.GetBytes(parentMappingReport)),deadline.Token);
            Put("reports/trace.json",trace.ReportJson);if(!trace.Success)throw Error(trace.Code);Validate(deadline.Token);
            var t=CanonicalJson.Parse(trace.ReportJson,32768);var result=CanonicalJson.Parse(JsonSerializer.Serialize(new{schema="chdl-m13-hold-function-actual-variant-v1",success=true,variant=CanonicalJson.Parse(parentMappingReport,131072).GetProperty("context").GetProperty("variant").GetString(),
                jobId=job,attemptId=attempt,jobPlanHash=planHash,parentMappedJsonHash=Hash(Utf8.GetBytes(parentMappedJson)),preparedMappedJsonHash=Hash(Utf8.GetBytes(prepared.MappedJson)),preparationProofHash=Hash(Utf8.GetBytes(prepared.ProofJson)),effectivePolicyRawHash=Hash(Utf8.GetBytes(holdPolicy)),
                canonicalExternalSha256=t.GetProperty("canonicalHash").GetString(),traceRawSha256=t.GetProperty("traceHash").GetString(),risingRecords=277761,fallingHolds=277761,mismatchingRecords=t.GetProperty("mismatchingRecords").GetInt32(),
                processes=receipts,artifactBindings=bound,elapsedMilliseconds=clock.ElapsedMilliseconds,stage="PreparedPhysicalInputFunctionalBeforePlaceRoute",originalStatisticsRetainedAsParent=true,timingQualified=false,bitstreamProduced=false,programmingAuthority=false},Json));
            deadline.Token.ThrowIfCancellationRequested();if(clock.ElapsedMilliseconds>=290000)throw Error("HoldFunctionJobWall");
            string positive=Path.Combine(root,"result.json");Atomic(positive,Utf8.GetBytes(CanonicalJson.Canonical(CanonicalJson.Seal(result))),262144);
            if(deadline.IsCancellationRequested||clock.ElapsedMilliseconds>=290000){File.Delete(positive);throw Error("HoldFunctionJobWall");}
            return result;
        }
        catch(Exception e)
        {
            Atomic(Path.Combine(root,"failure.json"),JsonSerializer.SerializeToUtf8Bytes(new{schema="chdl-m13-hold-function-failure-v1",success=false,job,attempt,planHash,code=e is EdaJobException j?j.Code:e.GetType().Name,processes=receipts,elapsedMilliseconds=clock.ElapsedMilliseconds},Json),262144);throw;
        }
    }
}
