using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using CSharpHDL.Eda;
using CSharpHDL.Model;
using CSharpHDL.Runner.Native;
using CSharpHDL.Runtime;
using CSharpHDL.Verilog;
using CSharpHDL.Verilog.Tools;
using CSharpHDL.Vhdl;
using CSharpHDL.Vhdl.Artifacts;
using CSharpHDL.Vhdl.Source;
using CSharpHDL.Vhdl.Tools;

namespace CSharpHDL.ReferenceWorkflows;

public static partial class Functional
{
    /// <summary>Explicit fixed qualification. No request can supply benches,
    /// tools, commands, arbitrary models or expected observations.</summary>
    public static Task<FunctionalResult> RunAsync(FunctionalGoals goals,INativeCurrentModel board4,
        INativeCurrentModel board217,FunctionalToolRegistration tools,string newOutputRoot,CancellationToken cancellationToken=default)
    {
        ArgumentNullException.ThrowIfNull(goals);ArgumentNullException.ThrowIfNull(board4);ArgumentNullException.ThrowIfNull(board217);ArgumentNullException.ThrowIfNull(tools);
        return Task.Run(()=>RunCore(goals,board4,board217,tools,newOutputRoot,cancellationToken),cancellationToken);
    }
    private sealed record Artifact(string Path,string Hash,long Bytes);
    private sealed record Context(INativeCurrentModel Provider,NativeModelSnapshot Snapshot,FunctionalCase Goal,string Binding);
    private static FunctionalResult RunCore(FunctionalGoals goals,INativeCurrentModel board4,INativeCurrentModel board217,
        FunctionalToolRegistration tools,string output,CancellationToken user)
    {
        user.ThrowIfCancellationRequested();
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(user);deadline.CancelAfter(TimeSpan.FromSeconds(240));var token=deadline.Token;
        // Reauthenticate the immutable resource as well as the bound object.
        var fixedGoals=ReadGoals(token);
        Require(goals.Identity==Hash("chdl.r1.functional.bound-goals.v1\n"+AssetHash+"\n"+ProjectionHash)&&goals.Cases.Count==2,
            "FunctionalGoalIdentity","Only the fixed source-authenticated goals can execute.");
        Require(Path.IsPathFullyQualified(output),"FunctionalOutput","An absolute new owned output root is required.");
        string root=Path.GetFullPath(output);Require(!File.Exists(root)&&!Directory.Exists(root),"FunctionalOutput","The functional output root must be new.");
        CSharpHDL.Verilog.Tools.OwnedToolWorkspace.RejectLinks(root);
        Directory.CreateDirectory(root);var files=new List<Artifact>();long bytesHeld=0;var watch=Stopwatch.StartNew();
        using var budget=new FunctionalBudget(deadline);
        var rawGate=new object();
        object? issuedProof=null;FunctionalResult? issuedResult=null;
        void Write(string path,string text,int cap=16777216,bool honorCancellation=true)
        {
            if(honorCancellation)token.ThrowIfCancellationRequested();
            Require(path.Length<=256&&!Path.IsPathRooted(path)&&!path.Contains('\\')&&!path.Split('/').Any(p=>p is "" or "." or ".."),"FunctionalOutputPath","Only finite relative owned output paths are admitted.");
            Require(files.Count<128&&text.Length<=cap,"FunctionalOutputLimit","Functional retained text/file count exceeds its finite bound.");
            int length=Utf8.GetByteCount(text);Require(length<=cap&&length<=134217728-bytesHeld,"FunctionalOutputLimit","Functional retained UTF8 bytes exceed the composed128MiB stage bound.");
            string full=Path.Combine(root,path);Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            byte[] bytes=Utf8.GetBytes(text);using(var stream=new FileStream(full,FileMode.CreateNew,FileAccess.Write))stream.Write(bytes);
            var row=new Artifact(path,Hash(bytes),bytes.Length);VerifyFile(root,row,honorCancellation?token:CancellationToken.None);files.Add(row);bytesHeld+=bytes.Length;
        }
        ChunkLog Raw(string path)
        {
            token.ThrowIfCancellationRequested();Require(files.Count<128,"FunctionalOutputLimit","The fixed raw file inventory exceeds its finite count.");
            return new ChunkLog(Path.Combine(root,path),count=>
            {
                lock(rawGate){Require(count<=134217728-bytesHeld,"FunctionalOutputLimit","Captured raw bytes exceed the composed128MiB stage bound.");bytesHeld+=count;}
            },(hash,count)=>
            {
                var row=new Artifact(path,hash,count);VerifyFile(root,row,CancellationToken.None);
                lock(rawGate)files.Add(row);
            });
        }
        try
        {
            budget.Start();
            tools.Validate(token);
            using var guarded=new HdlProcess(tools,root,count=>
            {
                lock(rawGate){Require(count>=0&&count<=134217728-bytesHeld,"FunctionalOutputLimit","Guarded command evidence exceeds the composed128MiB stage bound.");bytesHeld+=count;}
            },token);
            var contexts=new List<Context>(2);var observations=new List<object>();var identities=new List<object>();
            int guardedTotal=0;
            foreach(var pair in new[]{(Goal:fixedGoals[0],Provider:board4),(Goal:fixedGoals[1],Provider:board217)})
            {
                token.ThrowIfCancellationRequested();var snapshot=pair.Provider.Read(token);Authenticate(pair.Goal,snapshot.OriginalBuffers,token);
                Require(snapshot.Descriptor.Name=="R.BoardTop"&&snapshot.Descriptor.FrontendVersion=="m17-frontend-v1","FunctionalDescriptor","The source-bound actual BoardTop schema4 descriptor is required.");
                var plan=NativeWire.Prepare(snapshot,token);var model=plan.Model.Model;
                Require(model.RegisterMetadata.Contracts.Single().Sha256==ProjectionHash,"FunctionalProjection","Actual source contract differs from the expectation bound before descriptor access.");
                string binding=Binding(snapshot);var context=new Context(pair.Provider,snapshot,pair.Goal,binding);contexts.Add(context);
                string prefix="cpb"+pair.Goal.Cpb.ToString(CultureInfo.InvariantCulture)+"/";
                Write(prefix+"native.xml",snapshot.Descriptor.CanonicalIr);Write(prefix+"native-map.json",plan.Map.Json);
                var bench=new FunctionalBench(pair.Goal,plan.Model);
                Refresh(context,token);string native=bench.Native(token,p=>Write(prefix+"native.partial.stdout.txt",p,1048576,false));Write(prefix+"native.stdout.txt",native,1048576);
                int nativeRecords=bench.Audit(native,token);
                observations.Add(new{cpb=pair.Goal.Cpb,engine="native",mode="logical",risingEdges=8192,records=nativeRecords,goalComparisons=32768,zeroMismatches=true});
                var vr=VerilogNativeWire.Request(model);var vm=new VerilogAdmission().AdmitM17(model,snapshot.Sources,vr,token);var ve=new VerilogEmitter().EmitM17(vm,vr,token);
                var hr=VhdlNativeWire.Request(model);var hm=new VhdlAdmission().AdmitM17(model,snapshot.Sources,hr,token);var he=new VhdlEmitter().EmitM17(hm,hr,token);
                string vb=bench.Verilog(vm),hb=bench.Vhdl(hm);Write(prefix+"bench.v",vb,1048576);Write(prefix+"bench.vhd",hb,1048576);
                Write(prefix+"verilog-map.json",ve.Map.Json);Write(prefix+"verilog-manifest.json",ve.Manifest.Json);
                Write(prefix+"vhdl-map.json",he.Map.Json);Write(prefix+"vhdl-manifest.json",he.Manifest.Json);
                foreach(var f in ve.Files)Write(prefix+"verilog/"+f.Path,Utf8.GetString(f.GetBytes()));
                foreach(var f in he.Files)Write(prefix+"vhdl/"+f.Path,Utf8.GetString(f.GetBytes()));
                var simulator=new VerilogSimulator(new(){ToolsRoot=tools.Root,WorkRoot=Path.Combine(root,"tool-work","icarus")});
                var factory=new VhdlSourceFactory(Path.Combine(root,"passive-source"));
                var validator=new VhdlValidator(new VhdlArtifactStore(new(){Root=Path.Combine(root,"passive-store"),Sources=factory}),
                    new(){ToolsRoot=tools.Root,WorkRoot=Path.Combine(root,"tool-work","ghdl"),HostProfile=tools.VhdlHostProfile});
                foreach(bool binary in new[]{false,true})
                {
                    string mode=binary?"binary":"logical";bool captured=false;int guardedCommands=0;
                    Refresh(context,token);tools.Validate(token);
                    CSharpHDL.Verilog.Tools.OwnedProcessRunner vRunner=(exe,args,work,timeout,stdout,stderr,workBytes,terminate,current,observe)=>
                    {
                        var actual=guarded.Verilog(exe,args,work,timeout,stdout,stderr,workBytes,terminate,current,observe);
                        guardedCommands++;return actual;
                    };
                    void VDone(CSharpHDL.Verilog.Tools.ToolProcessResult raw)
                    {Write(prefix+mode+"-icarus.stdout.txt",raw.Output,1048576,false);Write(prefix+mode+"-icarus.stderr.txt",raw.Error,1048576,false);captured=true;}
                    var vl=vr.Data.GetProperty("configuration").GetProperty("limits");
                    CSharpHDL.Verilog.Tools.ToolProcessResult v;
                    using(var raw=Raw(prefix+mode+"-icarus-chunks.jsonl"))
                        v=binary?simulator.ExecuteM17Synthesis(ve,vb,vl,token,onRuntimeCompleted:VDone,onToolOutput:raw.Capture,r1Runner:vRunner):
                            simulator.ExecuteM17(ve,vb,vl,token,onRuntimeCompleted:VDone,onToolOutput:raw.Capture,r1Runner:vRunner);
                    Require(guardedCommands==2&&captured&&v.ExitCode==0&&v.Error.Length==0,"FunctionalIcarusIncomplete","Only an actual guarded complete compile/runtime can satisfy the fixed Icarus gate.");
                    guardedTotal+=guardedCommands;
                    int records=bench.Audit(v.Output,token);observations.Add(new{cpb=pair.Goal.Cpb,engine="icarus",mode,risingEdges=8192,records,guardedCommands,goalComparisons=32768,zeroMismatches=true});
                    guardedCommands=0;captured=false;Refresh(context,token);tools.Validate(token);
                    CSharpHDL.Vhdl.Tools.OwnedProcessRunner hRunner=(exe,args,work,timeout,stdout,stderr,workBytes,terminate,current,observe)=>
                    {
                        var actual=guarded.Vhdl(exe,args,work,timeout,stdout,stderr,workBytes,terminate,current,observe);
                        guardedCommands++;return actual;
                    };
                    void HDone(CSharpHDL.Vhdl.Tools.ToolProcessResult raw)
                    {Write(prefix+mode+"-ghdl.stdout.txt",raw.Output,1048576,false);Write(prefix+mode+"-ghdl.stderr.txt",raw.Error,1048576,false);captured=true;}
                    var hl=hr.Data.GetProperty("configuration").GetProperty("limits");
                    CSharpHDL.Vhdl.Tools.VhdlSimulationResult h;
                    using(var raw=Raw(prefix+mode+"-ghdl-chunks.jsonl"))
                        h=binary?validator.SimulateM17Synthesis(he,hb,hl,token,onRuntimeCompleted:HDone,onToolOutput:raw.Capture,r1Runner:hRunner):
                            validator.SimulateM17(he,hb,hl,token,onRuntimeCompleted:HDone,onToolOutput:raw.Capture,r1Runner:hRunner);
                    Require(guardedCommands==8&&captured&&h.Validation.Status==VhdlStatus.Validated&&h.Validation.AnalysisExecuted&&h.Validation.ElaborationExecuted,
                        "FunctionalGhdlIncomplete","Only actual completed GHDL analysis/elaboration/runtime can satisfy this gate.");
                    guardedTotal+=guardedCommands;
                    Write(prefix+mode+"-ghdl-commands.json",JsonSerializer.Serialize(h.Commands));
                    records=bench.Audit(h.Output,token);observations.Add(new{cpb=pair.Goal.Cpb,engine="ghdl",mode,risingEdges=8192,records,guardedCommands,goalComparisons=32768,zeroMismatches=true});
                }
                identities.Add(new{cyclesPerBit=pair.Goal.Cpb,snapshot.CurrentContentHash,snapshot.CurrentConfigurationHash,snapshot.SourceProducerFingerprint,
                    snapshot.Generation,inputBinding=binding,verilogMap=ve.Map.Identity,verilogManifest=ve.Manifest.Identity,vhdlMap=he.Map.Identity,vhdlManifest=he.Manifest.Identity});
            }
            Require(guardedTotal==40,"FunctionalGuardInventory","Every actual command in all eight HDL executions must have a confirmed owned session.");
            var guardRecord=guarded.Complete(token);
            files.Add(new(guardRecord.Path,guardRecord.Hash,guardRecord.Bytes)); // Its bytes were precharged by the guardian callback.
            foreach(var tool in new[]{"icarus","ghdl"})
            {
                string path="tool-work/"+tool+"/tool-root.json",full=Path.Combine(root,path);
                var info=new FileInfo(full);Require(info.Exists&&info.LinkTarget is null&&info.Length<=1024,"FunctionalToolOwnership","The actual owned HDL work-root marker is missing or changed.");
                byte[] markerBytes=new byte[1025];int used=0;
                using(var stream=File.OpenRead(full))while(used<markerBytes.Length){int read=stream.Read(markerBytes,used,markerBytes.Length-used);if(read==0)break;used+=read;}
                Require(used<=1024,"FunctionalToolOwnership","The owned marker grew beyond its bounded shape.");
                string text=Utf8.GetString(markerBytes,0,used);using var marker=JsonDocument.Parse(text);
                Require(marker.RootElement.EnumerateObject().Count()==2&&marker.RootElement.GetProperty("schema").GetString()=="chdl."+(tool=="icarus"?"verilog":"vhdl")+".tool-root.v1"&&
                    marker.RootElement.GetProperty("binding").GetString()==Hash(Path.Combine(root,"tool-work",tool)),"FunctionalToolOwnership","Actual HDL work-root ownership differs.");
                files.Add(new(path,Hash(text),Utf8.GetByteCount(text)));bytesHeld+=Utf8.GetByteCount(text);
            }
            foreach(var context in contexts)Refresh(context,token);tools.Validate(token);VerifyFiles(root,files,token);
            Require(observations.Count==10,"FunctionalInventory","Two native plus eight genuine HDL histories must complete before issuing a prerequisite.");
            string report=JsonSerializer.Serialize(new{schema="chdl.r1.functional.result.v1",status="Passed",goalIdentity=goals.Identity,goalAssetHash=AssetHash,
                sourceCorpusHash=CorpusHash,contractProjectionHash=ProjectionHash,goalBinding="AuthenticatedOriginalSourcesBeforeDescriptorAccess",tools=tools.Identity,
                verilogToolProfile=tools.VerilogProfileIdentity,vhdlToolProfile=tools.VhdlProfileIdentity,identities,observations,
                nativeConfigurations=2,nativeRisingEdges=16384,actualToolRuns=8,actualGuardedCommands=guardedTotal,actualRtlRisingEdges=65536,rawHistoryCoordinates=245760,independentGoalComparisons=327680,
                beforeGoalsClaimed=false,fallGoals="Same unchanged post-edge goals",binaryProjection=new{changedInputs=0,goalsChanged=false,reason="Board has only the clock input"},
                elapsedMilliseconds=watch.ElapsedMilliseconds,limitMilliseconds=240000,
                processBudget=new{maximumProcesses=16,maximumProcessRssBytes=2147483648L,pollMilliseconds=20,measurementsFile="functional-budget.json",terminationAuthority="OwnedCommandGuardian_NotThisObserver"},
                artifacts=files.Select(f=>new{path=f.Path,sha256=f.Hash,bytes=f.Bytes}).ToArray(),
                ownedExecution=true,parsingGrantsOwnedPrerequisite=false,physicalMapping="NotEvaluated",timing="NotEvaluated",deviceActions=0});
            Write("functional-report.json",report);
            FunctionalResult? result=null;var sealedFiles=files.ToArray();
            object proof=new();OwnedProofs.Add(proof,new object());issuedProof=proof;
            bool ValidateOwned(CancellationToken outer)
            {
                try
                {
                    // The factory validates this callback before the public
                    // result exists. Its private proof is issued only after
                    // every actual engine and complete artifact audit passed.
                    if(!OwnedProofs.TryGetValue(proof,out _)||result is not null&&(!OwnedResults.TryGetValue(result,out _)||result.ReportJson!=report))return false;
                    using var bound=CancellationTokenSource.CreateLinkedTokenSource(outer);bound.CancelAfter(TimeSpan.FromSeconds(30));var check=bound.Token;
                    foreach(var context in contexts)Refresh(context,check);tools.Validate(check);tools.ValidateGuardian(check);VerifyFiles(root,sealedFiles,check);return true;
                }
                catch(OperationCanceledException)when(outer.IsCancellationRequested){throw;}
                catch(Exception){return false;}
            }
            var prerequisite=BoardEdaFunctionalPrerequisite.Create(report,contexts[1].Binding,ValidateOwned,token);
            token.ThrowIfCancellationRequested();result=new(report,root,prerequisite);OwnedResults.Add(result,new object());issuedResult=result;
            foreach(var context in contexts)Refresh(context,token);VerifyFiles(root,sealedFiles,token);token.ThrowIfCancellationRequested();
            budget.Finish();
            Write("functional-budget.json",JsonSerializer.Serialize(new{schema="chdl.r1.functional.resource-measurements.v1",functionalReportSha256=Hash(report),measurement=budget.Measurement}),65536);
            sealedFiles=files.ToArray();token.ThrowIfCancellationRequested();return result;
        }
        catch(Exception error)
        {
            budget.Dispose();var measurements=budget.Measurement;
            if(issuedProof is not null)OwnedProofs.Remove(issuedProof);
            if(issuedResult is not null)OwnedResults.Remove(issuedResult);
            // Preserve every completed/partial raw file. This record never
            // issues a prerequisite or relabels an incomplete attempt as pass.
            string failure=JsonSerializer.Serialize(new{schema="chdl.r1.functional.failure.v1",status="Failed",code=measurements.ErrorCode??FailureCode(error),
                message=error.Message,elapsedMilliseconds=watch.ElapsedMilliseconds,ownedPrerequisiteIssued=false,
                processBudget=measurements,
                artifacts=files.Select(f=>new{path=f.Path,sha256=f.Hash,bytes=f.Bytes}).ToArray()});
            try{using var file=new FileStream(Path.Combine(root,"failure.json"),FileMode.CreateNew,FileAccess.Write);file.Write(Utf8.GetBytes(failure));}catch(IOException){}
            if(measurements.ErrorCode is{ } resourceFailure)throw Error(resourceFailure,measurements.Error??"Functional resource observation failed.");
            throw;
        }
    }
    private static string Binding(NativeModelSnapshot snapshot)=>BoardEdaFunctionalPrerequisite.InputBinding(snapshot.CurrentContentHash,snapshot.CurrentConfigurationHash,
        snapshot.SourceProducerFingerprint,snapshot.OriginalBuffers,snapshot.GeneratedBuffers);
    private static string FailureCode(Exception error)=>error switch
    {
        FunctionalException f=>f.Code,
        BoardException b=>b.Code,
        BoardEdaException e=>e.Code,
        RuntimeException r=>r.Diagnostic.Code,
        CSharpHDL.Verilog.Tools.ToolFailure v=>v.Code,
        CSharpHDL.Vhdl.Tools.ToolFailure h=>h.Code,
        CSharpHDL.Vhdl.Tools.VhdlToolValidationException h=>h.Evidence.Diagnostic is{ValueKind:JsonValueKind.Object} d&&d.TryGetProperty("code",out var code)&&code.ValueKind==JsonValueKind.String?code.GetString()??"VhdlValidationFailed":"VhdlValidationFailed",
        OperationCanceledException=>"Canceled",
        _=>error.GetType().Name
    };
    private sealed class ChunkLog:IDisposable
    {
        private readonly object gate=new();private readonly FileStream stream;
        private readonly System.Security.Cryptography.IncrementalHash hash=System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        private readonly Action<int> reserve;private readonly Action<string,long> complete;private long bytes;private bool disposed;
        internal ChunkLog(string path,Action<int> reserve,Action<string,long> complete)
        {stream=new FileStream(path,FileMode.CreateNew,FileAccess.Write);this.reserve=reserve;this.complete=complete;}
        internal void Capture(string stage,bool stderr,ReadOnlyMemory<byte> data)
        {
            Require(stage.Length is>0 and<=32&&stage.All(c=>c is>='a'and<='z'or'-')&&data.Length<=65536,
                "FunctionalRawShape","Only actual bounded named tool-stream chunks are accepted.");
            // Each callback copies the original bytes before the tool's read
            // buffer is reused. Base64 preserves arbitrary split UTF8 sequences.
            byte[] row=JsonSerializer.SerializeToUtf8Bytes(new{stage,stderr,base64=Convert.ToBase64String(data.Span)});
            lock(gate)
            {
                Require(!disposed&&row.Length+1<=16777216-bytes,"FunctionalRawLimit","The complete raw chunk log exceeds16MiB.");
                reserve(row.Length+1);stream.Write(row);stream.WriteByte(10);hash.AppendData(row);hash.AppendData(new byte[]{10});bytes+=row.Length+1;
            }
        }
        public void Dispose()
        {
            lock(gate)
            {
                if(disposed)return;disposed=true;stream.Flush();stream.Dispose();
                string digest=Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();hash.Dispose();complete(digest,bytes);
            }
        }
    }
    private static void Refresh(Context expected,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();var current=expected.Provider.Read(token);Authenticate(expected.Goal,current.OriginalBuffers,token);
        Require(current.Generation==expected.Snapshot.Generation&&current.Descriptor.CanonicalIr==expected.Snapshot.Descriptor.CanonicalIr&&Binding(current)==expected.Binding,
            "FunctionalStaleSource","The actual current source/configuration/producer context changed during functional qualification.");
    }
    private static void VerifyFile(string root,Artifact row,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();string path=Path.Combine(root,row.Path);var info=new FileInfo(path);
        Require(info.Exists&&info.LinkTarget is null&&info.Length==row.Bytes,"FunctionalArtifactChanged","Owned functional artifact is missing, redirected or changed.");
        using var stream=File.OpenRead(path);using var hash=System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        var buffer=new byte[65536];long count=0;int read;
        while((read=stream.Read(buffer))!=0){token.ThrowIfCancellationRequested();count+=read;Require(count<=row.Bytes,"FunctionalArtifactChanged","Owned artifact grew beyond its captured bound.");hash.AppendData(buffer,0,read);}
        Require(count==row.Bytes&&Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant()==row.Hash,"FunctionalArtifactChanged","Owned artifact bytes differ from their actual retained execution hash.");
    }
    private static void VerifyFiles(string root,IReadOnlyList<Artifact> rows,CancellationToken token)
    {
        Require(rows.Count<=128,"FunctionalArtifactLimit","Owned artifact inventory exceeds its bound.");
        foreach(var row in rows)VerifyFile(root,row,token);
        var expected=rows.Select(r=>r.Path).ToHashSet(StringComparer.Ordinal);int count=0,entries=0;
        void Walk(string directory,int depth)
        {
            token.ThrowIfCancellationRequested();Require(depth<=8,"FunctionalArtifactLimit","Owned functional directories exceed their finite depth.");
            CSharpHDL.Verilog.Tools.OwnedToolWorkspace.RejectLinks(directory);
            foreach(string file in Directory.EnumerateFileSystemEntries(directory))
            {
                token.ThrowIfCancellationRequested();Require(++entries<=256,"FunctionalArtifactLimit","Owned functional files/directories exceed their finite count.");
                CSharpHDL.Verilog.Tools.OwnedToolWorkspace.RejectLinks(file);
                if(Directory.Exists(file)){Walk(file,depth+1);continue;}
                Require(++count<=128&&expected.Contains(Path.GetRelativePath(root,file).Replace('\\','/')),
                    "FunctionalForeignArtifact","Unexpected files cannot join the actual owned functional closure.");
            }
        }
        Walk(root,0);
        Require(count==rows.Count,"FunctionalArtifactChanged","The complete owned file inventory differs.");
    }
}
