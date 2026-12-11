using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using CSharpHDL.Model;
using static CSharpHDL.Eda.BoardEdaData;

namespace CSharpHDL.Eda;

/// <summary>One actual owned attempt. No retry/import/resume or programmer entry.</summary>
public static class BoardEdaJobs
{
    private sealed record Receipt(string Root,string AggregateRoot,BoardEdaPlan Plan,BoardEdaRegistration Registration,string Report,IReadOnlyDictionary<string,string> Files);
    private static readonly ConditionalWeakTable<BoardEdaRunResult,Receipt> Live=new();
    private static int busy;
    public static async Task<BoardEdaRunResult> RunAsync(BoardEdaPlan plan,BoardEdaRegistration registration,string freshOwnedRoot,
        CancellationToken cancellationToken=default,string? aggregateOwnedRoot=null)
    {
        ArgumentNullException.ThrowIfNull(plan);ArgumentNullException.ThrowIfNull(registration);
        Require(Interlocked.CompareExchange(ref busy,1,0)==0,"R1EdaBusy");
        try{return await RunCore(plan,registration,freshOwnedRoot,cancellationToken,aggregateOwnedRoot);}
        finally{Interlocked.Exchange(ref busy,0);}
    }
    private static async Task<BoardEdaRunResult> RunCore(BoardEdaPlan plan,BoardEdaRegistration registration,string freshOwnedRoot,CancellationToken user,string? aggregateRoot)
    {
        user.ThrowIfCancellationRequested();if(!OperatingSystem.IsMacOS())throw Error("R1HostUnqualified");Require(Path.IsPathFullyQualified(freshOwnedRoot),"R1WorkRoot");
        string root=Path.GetFullPath(freshOwnedRoot);EdaJobFiles.RejectLinks(root);Require(!Directory.Exists(root)&&!File.Exists(root),"R1WorkRootExists");
        string aggregate=aggregateRoot is null?root:Path.GetFullPath(aggregateRoot);EdaJobFiles.RejectLinks(aggregate);
        Require(aggregate==root||root.StartsWith(Path.TrimEndingDirectorySeparator(aggregate)+Path.DirectorySeparatorChar,StringComparison.Ordinal),"R1AggregateRoot");
        plan.Revalidate(user);registration.Validate(user);plan.ConsumeAttempt();
        Directory.CreateDirectory(root);File.SetUnixFileMode(root,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
        using(new FileStream(Path.Combine(root,".session"),FileMode.CreateNew,FileAccess.Write,FileShare.ReadWrite)){}
        string work=Path.Combine(root,"work"),scratch=Path.Combine(root,"scratch"),logs=Path.Combine(root,"logs");
        foreach(string directory in new[]{work,scratch,logs})Directory.CreateDirectory(directory);
        Directory.CreateDirectory(Path.Combine(work,"build"));
        foreach(string directory in new[]{"config","cache","data"})Directory.CreateDirectory(Path.Combine(scratch,directory));
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(user);deadline.CancelAfter(600_000);var token=deadline.Token;
        var stages=new List<BoardEdaStageResult>();var frozen=new Dictionary<string,string>(StringComparer.Ordinal);var allowed=new HashSet<string>(plan.Material.Keys,StringComparer.Ordinal);
        string[] generated=["planning/eda-plan.json","planning/registration.json","planning/functional.json","planning/padding-policy.json","planning/source-net-retention.json","board/route.sdc","scripts/synthesis.ys","scripts/check.ys","scripts/timing.tcl",
            "build/base.json","build/base.v","build/base-statistics.json","build/padded.json","build/padded.v","build/padded-statistics.json","reports/base-mapping.json","reports/final-mapping.json","reports/padding.json",
            "build/routed.json","build/routed.sdf","build/routed.config","build/nextpnr.json","build/design.bit","reports/timing.json",
            "timing/mapped.v","timing/mapped.lib","timing/mapped.sdf","timing/mapped.sdc","timing/model.json","timing/coverage.json","timing/constraints.json","timing/retention.json","timing/resources.json"];
        foreach(string path in generated)Require(allowed.Add(path),"R1MaterialCollision");
        Guid attempt=Guid.NewGuid();long retained=checked(plan.Material.Values.Sum(v=>(long)v.Length)*4);string code="NotStarted";
        string? sourceNetRetentionSha256=null,synthesisScriptSha256=null;
        BoardEdaMappingResult? mapping=null;BoardEdaPaddingResult? padded=null;BoardEdaTimingPreparation? timing=null;
        bool afterValidated=false,allConfirmed=true;var clock=Stopwatch.StartNew();
        long Available()=>OwnedBytes-Ecp5JobScratch.Measure(aggregate,OwnedBytes)-Interlocked.Read(ref retained)-16_777_216;
        void Check()
        {
            token.ThrowIfCancellationRequested();Require(Interlocked.Read(ref retained)>=0&&Available()>=0,"R1OwnedWorkLimit");
            _=EdaJobFiles.Scan(work,allowed,134_217_728,false);
        }
        void VerifyFrozen()
        {foreach(var f in frozen){token.ThrowIfCancellationRequested();Require(Ecp5JobRegistration.FileHash(Path.Combine(work,f.Key),134_217_728,token)==f.Value,"R1ProducedMaterialChanged");}}
        void Write(string relative,ReadOnlySpan<byte> bytes)
        {
            EdaOfflinePlanner.CheckPath(relative);Require(allowed.Contains(relative)&&bytes.Length<=134_217_728&&!frozen.ContainsKey(relative),"R1ArtifactShape");
            Require(bytes.Length<=Available(),"R1OwnedWorkLimit");string path=Path.Combine(work,relative);EdaJobFiles.RejectLinks(path);Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using(var f=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.Read)){f.Write(bytes);f.Flush(true);}frozen.Add(relative,Hash(bytes));Check();
        }
        void WriteText(string relative,string text){Limit(text,134_217_728);Require(Utf8.GetByteCount(text)*2L<=Available(),"R1OwnedWorkLimit");Write(relative,Utf8.GetBytes(text));}
        string ReadText(string relative,int max,bool precharged=false)
        {
            token.ThrowIfCancellationRequested();string path=Path.Combine(work,relative);EdaJobFiles.Regular(path);long size=new FileInfo(path).Length;
            Require(size<=max&&(precharged||checked(size*4)<=Available()),"R1ArtifactReadLimit");return Utf8.GetString(EdaJobFiles.Read(path,max));
        }
        async Task<EdaJobProcessExit> Run(string id,string tool,string[] args,int milliseconds,string[] outputs,int logLimit=16_777_216,int? processCap=null)
        {
            var watch=Stopwatch.StartNew();using var stageDeadline=CancellationTokenSource.CreateLinkedTokenSource(token);stageDeadline.CancelAfter(milliseconds);var activeToken=stageDeadline.Token;
            activeToken.ThrowIfCancellationRequested();plan.Revalidate(activeToken);VerifyFrozen();Check();
            var binding=registration.Tool(tool);Require(Ecp5JobRegistration.FileHash(binding.Path,134_217_728,token)==binding.Hash,"R1ToolChanged");
            string control=Path.Combine(root,"control-"+id);Directory.CreateDirectory(control);
            var worker=new EdaLocalWorker(id,binding.Path,binding.Hash,args,"r1-board");var options=new EdaJobOptions(root,Guid.NewGuid(),registration.Python,registration.PythonHash,[worker],new());
            int processMilliseconds=milliseconds-checked((int)watch.ElapsedMilliseconds);Require(processMilliseconds>0,"R1StageDeadline");
            if(processCap.HasValue)processMilliseconds=Math.Min(processMilliseconds,processCap.Value);
            var limits=Parse(Json(new{wallTimeMs=processMilliseconds,terminateMs=5000,stdoutBytes=logLimit,stderrBytes=logLimit,storageBytes=134_217_728,memoryBytes=2_147_483_648L,processCount=16}));
            long baseline=retained;
            using var stdout=new FileStream(Path.Combine(logs,id+".stdout.bin"),FileMode.CreateNew,FileAccess.Write,FileShare.Read);
            using var stderr=new FileStream(Path.Combine(logs,id+".stderr.bin"),FileMode.CreateNew,FileAccess.Write,FileShare.Read);
            var result=await EdaJobProcess.RunCommand(options,worker,control,work,limits,allowed,activeToken,registration.Environment(scratch),scratch,OwnedBytes,logLimit,Check,
                (error,chunk)=>{Interlocked.Add(ref retained,chunk.Length*2L);Check();var stream=error?stderr:stdout;stream.Write(chunk.Span);stream.Flush();Check();});
            retained=checked(baseline+result.Output.Length+result.Error.Length);
            bool confirmed=result.Code is not("TerminationUnconfirmed" or "GuardianLost");allConfirmed&=confirmed;
            var artifacts=new List<EdaJobArtifact>();
            foreach(string path in outputs)
            {
                string file=Path.Combine(work,path);
                if(!File.Exists(file)){Require(result.Code!="ProcessCompleted","R1MissingProducedArtifact");continue;}
                EdaJobFiles.Regular(file);long bytes=new FileInfo(file).Length;Require(bytes<=134_217_728,"R1MappedArtifactLimit");
                string hash=Ecp5JobRegistration.FileHash(file,134_217_728,token);Require(frozen.TryAdd(path,hash),"R1DuplicateArtifactProducer");artifacts.Add(new(path,hash,bytes));
            }
            Require(artifacts.Sum(a=>a.Bytes)<=134_217_728,"R1MappedArtifactLimit");
            stages.Add(new(id,result.Code,result.ExitCode,confirmed,watch.ElapsedMilliseconds,Hash(result.Output),Hash(result.Error),artifacts.ToArray()));
            Check();VerifyFrozen();plan.Revalidate(activeToken);activeToken.ThrowIfCancellationRequested();
            Require(result.Code=="ProcessCompleted"&&result.ExitCode==0&&confirmed,"R1Process:"+result.Code);
            return result;
        }
        try
        {
            foreach(var file in plan.Material){token.ThrowIfCancellationRequested();Write(file.Key,file.Value.Span);}
            WriteText("planning/eda-plan.json",Json(new{schema="chdl.r1.eda.execution.v1",planHash=plan.Identity,input=plan.InputIdentity,registration=registration.Identity,attemptId=attempt,seed=1,candidates=1,attempts=1,routeProcessMilliseconds=plan.RouteProcessMilliseconds,deviceActions=0}));
            WriteText("planning/registration.json",registration.Descriptor.GetRawText());WriteText("planning/functional.json",plan.Functional.ReportJson);
            WriteText("planning/padding-policy.json",BoardEdaPlan.Resource("Board.IdentityPadding.v1.json",65_536));
            WriteText("board/route.sdc","create_clock -name root -period 40.000 [get_ports clk]\n");
            string quote(string p)=>"\""+p.Replace("\\","\\\\",StringComparison.Ordinal).Replace("\"","\\\"",StringComparison.Ordinal)+"\"";
            string rtl=string.Join(' ',plan.Input.ExpandedExport.Files.Select(f=>quote("verilog/"+f.Path)));
            var retention=SourceNetRetention(plan,token);WriteText("planning/source-net-retention.json",retention.Json);sourceNetRetentionSha256=Hash(retention.Json);
            // Yosys debug scope cells have no ports or hardware behavior. Keep
            // their removal explicit; the raw graph verifier still rejects
            // every primitive outside the unchanged physical whitelist.
            string synthesisScript="read_verilog -D SYNTHESIS "+rtl+" board/top.v\n"+retention.Commands+"hierarchy -check -top "+BoardEdaPlan.Top+"\nsynth_ecp5 -top "+BoardEdaPlan.Top+" -nobram -nolutram\ndelete t:$scopeinfo\ncheck -assert\nwrite_json build/base.json\nwrite_verilog -norename -noattr build/base.v\ntee -o build/base-statistics.json stat -json\n";
            WriteText("scripts/synthesis.ys",synthesisScript);synthesisScriptSha256=Hash(synthesisScript);
            var synthClock=Stopwatch.StartNew();var synthesis=await Run("synthesis","yosys",["-Q","-T","-s","scripts/synthesis.ys"],120_000,["build/base.json","build/base.v","build/base-statistics.json"]);
            string baseJson=ReadText("build/base.json",134_217_728),baseStats=ReadText("build/base-statistics.json",16_777_216);
            var baseMapping=BoardEdaMapping.Verify(plan,baseJson,baseStats,token,Available());WriteText("reports/base-mapping.json",baseMapping.ReportJson);
            padded=BoardEdaMapping.Pad(plan,baseJson,baseMapping,token,Available());WriteText("build/padded.json",padded.MappedJson);WriteText("reports/padding.json",padded.ProofJson);
            WriteText("scripts/check.ys","read_json build/padded.json\nread_verilog -lib -nowb -overwrite +/lattice/cells_sim_ecp5.v\nhierarchy -check -top "+BoardEdaPlan.Top+"\ncheck -assert\ntee -o build/padded-statistics.json stat -json\nwrite_verilog -norename -noattr build/padded.v\n");
            int remaining=checked(120_000-(int)synthClock.ElapsedMilliseconds);Require(remaining>0,"R1SynthesisDeadline");
            _=await Run("padded-check","yosys",["-Q","-T","-s","scripts/check.ys"],remaining,["build/padded.v","build/padded-statistics.json"],16_777_216-synthesis.Output.Length-synthesis.Error.Length);
            Require(synthClock.ElapsedMilliseconds<=120_000,"R1SynthesisDeadline");
            mapping=BoardEdaMapping.Verify(plan,padded.MappedJson,ReadText("build/padded-statistics.json",16_777_216),token,Available());WriteText("reports/final-mapping.json",mapping.ReportJson);Require(synthClock.ElapsedMilliseconds<=120_000,"R1SynthesisDeadline");
            _=await Run("place-route","nextpnr",["--45k","--package","CABGA381","--speed","6","--placer","heap","--router","router1","--seed","1","--json","build/padded.json","--lpf","board/pins.lpf","--sdc","board/route.sdc","--textcfg","build/routed.config","--write","build/routed.json","--report","build/nextpnr.json","--detailed-timing-report","--sdf","build/routed.sdf"],180_000,["build/routed.config","build/routed.json","build/nextpnr.json","build/routed.sdf"],processCap:plan.RouteProcessMilliseconds);
            var timingClock=Stopwatch.StartNew();using var timingDeadline=CancellationTokenSource.CreateLinkedTokenSource(token);timingDeadline.CancelAfter(120_000);
            long preparationAvailable=Available();
            long nativeTimingBytes=new[]{"build/routed.json","build/routed.sdf","build/nextpnr.json"}
                .Sum(path=>new FileInfo(Path.Combine(work,path)).Length)+new FileInfo(registration.TimingDatabase).Length;
            long timingReserve=checked(268_435_456L+Math.Max(67_108_864L,2L*nativeTimingBytes)+4L*Utf8.GetByteCount(padded.MappedJson));
            Require(timingReserve<=preparationAvailable,"R1TimingPreparationWorkLimit");retained=checked(retained+timingReserve);
            try
            {
                timing=BoardEdaTiming.Prepare(plan,ReadText("build/routed.json",BoardFullTimingWire.LargeNativeBytes,true),
                    ReadText("build/routed.sdf",BoardFullTimingWire.LargeNativeBytes,true),
                    Utf8.GetString(EdaJobFiles.Read(registration.TimingDatabase,BoardFullTimingWire.MaxNativeBytes)),
                    ReadText("build/nextpnr.json",16_777_216,true),padded.MappedJson,padded,mapping,timingDeadline.Token,preparationAvailable);
            }
            finally{retained-=timingReserve;}
            retained=checked(retained+timing.RetainedBytes);Check();
            foreach(var file in timing.Files)WriteText(file.Key,file.Value);
            int timingRemaining=120_000-checked((int)timingClock.ElapsedMilliseconds);Require(timingRemaining>0,"R1TimingDeadline");
            int timingLogLimit=timing.Input.Version==BoardFullTimingWire.LargeInputVersion?67_108_864:16_777_216;
            var sta=await Run("timing","opensta",["-no_init","-no_splash","-exit","scripts/timing.tcl"],timingRemaining,[],timingLogLimit);
            Require(Available()>=268_435_456L,"R1TimingVerificationWorkLimit");retained=checked(retained+268_435_456L);
            string timingReport;
            try{timingReport=BoardEdaTiming.Verify(timing,Utf8.GetString(sta.Output),Utf8.GetString(sta.Error),sta.Code,sta.ExitCode,allConfirmed,timingDeadline.Token);}
            finally{retained-=268_435_456L;}
            timingDeadline.Token.ThrowIfCancellationRequested();Require(timingClock.ElapsedMilliseconds<=120_000,"R1TimingDeadline");WriteText("reports/timing.json",timingReport);
            Require(Parse(timingReport,BoardFullTimingWire.ForInput(timing.Input.Version).CoverageBytes).GetProperty("code").GetString()=="R1TimingPassed","R1TimingFailed");
            plan.Revalidate(token);VerifyFrozen();
            _=await Run("bitstream","ecppack",["build/routed.config","build/design.bit"],60_000,["build/design.bit"]);
            Require(new FileInfo(Path.Combine(work,"build/design.bit")).Length>0,"R1EmptyBitstream");
            plan.Revalidate(token);VerifyFrozen();registration.Validate(token);afterValidated=true;Check();code="R1BuildVerified";
        }
        catch(OperationCanceledException){code=user.IsCancellationRequested?"Cancelled":"R1EdaDeadline";}
        catch(BoardEdaException error){code=error.Code;}
        catch(Ecp5PhysicalTimingException error){code=error.Code;}
        catch(BoardFullTimingException error){code=error.Code;}
        catch(Ecp5PhysicalCoverageException error){code=error.Code;}
        catch(BoardFullCoverageException error){code=error.Code;}
        catch(EdaJobException error){code=error.Code;if(code=="TerminationUnconfirmed")allConfirmed=false;}
        catch(Exception error)when(error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException or FormatException or OverflowException or System.ComponentModel.Win32Exception or CSharpHDL.Protocol.ProtocolContractException)
        {code="R1EvidenceIO";}
        finally
        {
            if(!afterValidated)
            {
                using var post=new CancellationTokenSource(TimeSpan.FromSeconds(30));
                try{registration.Validate(post.Token);afterValidated=true;}
                catch(OperationCanceledException){code="R1PostValidationTimedOut";}
                catch(Exception error)when(error is BoardEdaException or EdaJobException or IOException or UnauthorizedAccessException or InvalidOperationException){code="R1InstalledClosureChanged";}
            }
        }
        if(!allConfirmed)code="TerminationUnconfirmed";
        string report=Json(new{schema="chdl.r1.eda.result.v1",code,planHash=plan.Identity,inputIdentity=plan.InputIdentity,registration=registration.Identity,functional=plan.Functional.Identity,
            attemptId=attempt,seed=1,candidates=1,attempts=1,routeProcessMilliseconds=plan.RouteProcessMilliseconds,elapsedMilliseconds=clock.ElapsedMilliseconds,terminationConfirmed=allConfirmed,toolsAfterValidated=afterValidated,
            stages,sourceNetRetentionSha256,synthesisScriptSha256,mappingIdentity=mapping?.Identity,paddingIdentity=padded?.Identity,timingModel=timing?.Model.Identity,
            physicalClockCalibration="NotEvaluated",physicalOperatingMargin="NotEvaluated",carrier="Unverified",deviceActions=0,programmingAuthority=false});
        string resultPath=Path.Combine(root,"result.json");EdaJobFiles.Atomic(resultPath,Utf8.GetBytes(report),16_777_216);
        var result=new BoardEdaRunResult(code,report,root,stages.AsReadOnly());
        if(code=="R1BuildVerified")
        {
            using var final=CancellationTokenSource.CreateLinkedTokenSource(token);final.CancelAfter(TimeSpan.FromSeconds(30));
            var files=Inventory(root,final.Token);final.Token.ThrowIfCancellationRequested();Live.Add(result,new(root,aggregate,plan,registration,Hash(report),files));
        }
        return result;
    }
    private static (string Json,string Commands) SourceNetRetention(BoardEdaPlan plan,CancellationToken token)
    {
        // Preserve only the exact native wire identities already required by
        // mapping reconciliation. This adds source-identity metadata, never
        // hardware logic, a new semantic goal, or an alternative causal proof.
        static bool Identifier(string name)=>name.Length is >0 and <=256&&name.All(c=>c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_');
        string module=plan.Verified.Plan.ModuleName;Require(Identifier(module),"R1RetentionIdentifier");
        var model=plan.Input.CurrentModel;var bank=model.RegisterMetadata.Banks.Single();
        var rows=new List<object>();var names=new SortedSet<string>(StringComparer.Ordinal);
        void Add(string role,string id)
        {
            token.ThrowIfCancellationRequested();Require(rows.Count<64,"R1RetentionLimit");
            Require(plan.Verified.Plan.Storage.TryGetValue(id,out var storage),"R1RetentionNativeStorage");
            string name=storage.CanonicalName;Require(Identifier(name),"R1RetentionIdentifier");
            Require(names.Contains(name)||names.Count<64,"R1RetentionLimit");names.Add(name);
            rows.Add(new{role,nativeId=id,canonicalId=storage.CanonicalId,name,width=storage.Original.Type.Width});
        }
        Add("CONTROL-to-UART",model.RegisterMetadata.Words.Single(w=>w.ByteOffset==0x20).BackingStorageId!);
        Add("PWM-shadow-to-PWM",model.RegisterMetadata.Words.Single(w=>w.ByteOffset==0x30).BackingStorageId!);
        foreach(string id in new[]{bank.RequestValidId,bank.RequestReadyId,bank.ResponseValidId})Add("bus-handshake-to-output",id);
        foreach(var storage in model.Storage.OrderBy(s=>s.Id,StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();if(storage.Kind!=IrStorageKind.Register)continue;
            if(storage.Source.Path.EndsWith("h/u.cs",StringComparison.Ordinal))Add("UART-state",storage.Id);
            if(storage.Source.Path.EndsWith("h/p.cs",StringComparison.Ordinal))Add("PWM-state",storage.Id);
        }
        var commands=new StringBuilder();
        foreach(string name in names)
        {
            token.ThrowIfCancellationRequested();string selection=module+"/w:"+name;
            commands.Append("select -assert-count 1 ").Append(selection).Append('\n');
            commands.Append("setattr -set keep 1 ").Append(selection).Append('\n');
        }
        commands.Append("select -clear\n");
        string json=Json(new{schema="chdl.r1.source-net-retention.v1",purpose="SourceIdentityMetadataOnly",planHash=plan.Identity,
            inputIdentity=plan.InputIdentity,sourceProducerFingerprint=plan.SourceProducerFingerprint,sources=SourceInventory(plan.Input.OriginalBuffers),
            modelContentHash=Hash(plan.Input.Files["native/model.xml"].Span),configurationHash=model.ConfigurationHash,
            exportMapIdentity=plan.Input.ExpandedExport.Map.Identity,exportManifestIdentity=plan.Input.ExpandedExport.Manifest.Identity,
            module,rows,canonicalNames=names,hardwareAlgorithmsChanged=false,retiming=false});
        token.ThrowIfCancellationRequested();return(json,commands.ToString());
    }
    private static Dictionary<string,string> Inventory(string root,CancellationToken token)
    {
        _=Ecp5JobScratch.Measure(root,OwnedBytes);var result=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(string path in Directory.EnumerateFiles(root,"*",SearchOption.AllDirectories))
        {token.ThrowIfCancellationRequested();Require(result.Count<256,"R1ArtifactCount");result.Add(Path.GetRelativePath(root,path),Ecp5JobRegistration.FileHash(path,OwnedBytes,token));}
        return result;
    }
    public static bool ValidateOwnedResult(BoardEdaRunResult result,CancellationToken cancellationToken=default)
    {
        if(result is null||result.Code!="R1BuildVerified"||!Live.TryGetValue(result,out var receipt))return false;
        try
        {
            using var validation=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);validation.CancelAfter(TimeSpan.FromSeconds(60));var token=validation.Token;
            receipt.Plan.Revalidate(token);receipt.Registration.Validate(token);
            _=Ecp5JobScratch.Measure(receipt.AggregateRoot,OwnedBytes);if(Hash(result.ReportJson)!=receipt.Report)return false;
            var actual=Inventory(receipt.Root,token);token.ThrowIfCancellationRequested();return actual.Count==receipt.Files.Count&&actual.All(p=>receipt.Files.GetValueOrDefault(p.Key)==p.Value);
        }
        catch(Exception){return false;}
    }
}
