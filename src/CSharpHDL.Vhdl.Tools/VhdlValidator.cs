using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CSharpHDL.Protocol;
using CSharpHDL.Vhdl.Artifacts;

namespace CSharpHDL.Vhdl.Tools;

public sealed record VhdlToolCommand(string Stage,string Executable,IReadOnlyList<string> Arguments,int ExitCode,string StdoutHash,string StderrHash,int StdoutBytes,int StderrBytes);
internal sealed record VhdlSimulationResult(string Output,VhdlAnalysisEvidence Validation,IReadOnlyList<VhdlToolCommand> Commands);
internal sealed class VhdlToolValidationException(VhdlAnalysisEvidence evidence):Exception("Actual VHDL analysis/elaboration failed.")
{internal VhdlAnalysisEvidence Evidence{get;}=evidence;}
public sealed class VhdlAnalysisEvidence
{
    internal VhdlAnalysisEvidence(VhdlStatus status,bool standard,bool analysis,bool elaboration,JsonElement? diagnostic,IEnumerable<VhdlToolCommand> commands,IEnumerable<string> warnings,string operationId,VhdlHostProfile hostProfile=VhdlHostProfile.Legacy)
    {OperationId=operationId;Status=status;StandardChecked=standard;AnalysisExecuted=analysis;ElaborationExecuted=elaboration;Diagnostic=diagnostic?.Clone();Commands=Array.AsReadOnly(commands.ToArray());Warnings=Array.AsReadOnly(warnings.ToArray());HostProfile=hostProfile;HostProfileIdentity=VhdlToolProfile.HostProfileIdentity(hostProfile);}
    public string OperationId{get;}
    public VhdlStatus Status{get;}
    public bool StandardChecked{get;}
    public bool AnalysisExecuted{get;}
    public bool ElaborationExecuted{get;}
    public JsonElement? Diagnostic{get;}
    public IReadOnlyList<VhdlToolCommand> Commands{get;}
    public IReadOnlyList<string> Warnings{get;}
    public VhdlHostProfile HostProfile{get;}
    public string HostProfileIdentity{get;}
}
/// <summary>Actual owned validation, not reconstructible from a serialized receipt or checksum.</summary>
public sealed class VhdlValidatedArtifact
{
    internal VhdlValidatedArtifact(VhdlOwnedArtifact artifact,VhdlDocument receipt,VhdlAnalysisEvidence evidence){Artifact=artifact;Receipt=receipt;Evidence=evidence;}
    public VhdlOwnedArtifact Artifact{get;}
    public VhdlDocument Receipt{get;}
    public VhdlAnalysisEvidence Evidence{get;}
}

/// <summary>Explicit actual analysis, native linking and full runtime elaboration; no design simulation.</summary>
public sealed partial class VhdlValidator
{
    private readonly VhdlArtifactStore store;private readonly VhdlToolOptions options;private readonly PinnedTools tools;
    public VhdlValidator(VhdlArtifactStore store,VhdlToolOptions options)
    {this.store=store??throw new ArgumentNullException(nameof(store));this.options=options??throw new ArgumentNullException(nameof(options));tools=new(options);}
    public VhdlDocument Validate(VhdlDocument request,CancellationToken cancellationToken=default)
    {
        ArgumentNullException.ThrowIfNull(request);
        try{return ValidateArtifact(request,cancellationToken).Receipt;}
        catch(ToolFailure e){return Failure(request,e.Status,e.Code,e.Message);}
        catch(VhdlAdmissionException e){return Failure(request,e.Status,e.Code,e.Message);}
        catch(VhdlContractException e){return Failure(request,e.Status,e.Code,e.Message);}
        catch(OperationCanceledException){return Failure(request,cancellationToken.IsCancellationRequested?VhdlStatus.Canceled:VhdlStatus.TimedOut,"OperationStopped","Explicit validation canceled or exceeded its deadline.");}
        catch(Exception e)when(e is IOException or UnauthorizedAccessException or ProtocolContractException or JsonException or InvalidOperationException)
        {return Failure(request,VhdlStatus.Incomplete,"ToolProtocol","Qualified validation I/O or complete bounded evidence was unavailable.");}
    }
    public VhdlValidatedArtifact ValidateArtifact(VhdlDocument request,CancellationToken cancellationToken=default)
        =>ValidateCore(request,cancellationToken);
    internal VhdlValidatedArtifact ValidateForQualification(VhdlDocument request,CancellationToken token,Action<System.Diagnostics.Process> onAnalysisStarted)
        =>ValidateCore(request,token,onAnalysisStarted);
    private VhdlValidatedArtifact ValidateCore(VhdlDocument request,CancellationToken cancellationToken,Action<System.Diagnostics.Process>? onAnalysisStarted=null)
    {
        ArgumentNullException.ThrowIfNull(request);
        if(tools.HostProfile!=VhdlHostProfile.Legacy)throw new ToolFailure("QualificationHostProfile","The additive host profile cannot validate a wire-owned artifact.",VhdlStatus.UnsupportedModel);
        if(request.Schema!="chdl.vhdl.request.v1"||request.Data.GetProperty("operation").GetString()!="validate")throw new VhdlContractException("ValidationRequest","Explicit VHDL validation request required.");
        if(request.Data.GetProperty("toolProfileHash").GetString()!=VhdlToolProfile.Identity)throw new ToolFailure("ToolProfile","Request selects another compiled selected-tool profile.",VhdlStatus.ToolMismatch);
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);deadline.CancelAfter(Limit(request,"maxOperationMilliseconds"));
        string receipt=request.Data.GetProperty("artifactId").GetString()!;var owned=store.Open(receipt,request,deadline.Token);
        var evidence=Analyze(owned.Emission,request.Data.GetProperty("configuration").GetProperty("limits"),deadline.Token,onAnalysisStarted:onAnalysisStarted);
        _=store.Open(receipt,request,deadline.Token); // Recheck current source and independent publication after all tool effects.
        var result=VhdlWire.Create(new{schema="chdl.vhdl.validation.v1",requestIdentity=request.Identity,receiptId=receipt,identity=owned.Emission.Manifest.Data.GetProperty("identity"),toolProfileHash=VhdlToolProfile.Identity,status=evidence.Status.ToString(),standardChecked=evidence.StandardChecked,analysisExecuted=evidence.AnalysisExecuted,elaborationExecuted=evidence.ElaborationExecuted,diagnostic=evidence.Diagnostic});
        if(Encoding.UTF8.GetByteCount(result.Json)>Limit(request,"maxReportBytes"))throw new ToolFailure("ValidationReport","Complete validation receipt exceeds its cap.",VhdlStatus.ResourceLimit);
        return new(owned,result,evidence);
    }
    // Trusted local qualification can alter files/binding and observe a live process, but cannot mint an owned receipt.
    internal VhdlAnalysisEvidence AnalyzeForQualification(VhdlEmission emission,JsonElement limits,CancellationToken token,string? entity=null,string? architecture=null,IReadOnlyList<string>? order=null,Action<System.Diagnostics.Process>? onAnalysisStarted=null,Action<string>? staged=null,Action<string,System.Diagnostics.Process>? onToolStarted=null,Action<string,string>? stageCompleted=null)
        => Analyze(emission,limits,token,entity,architecture,order,onAnalysisStarted,staged,onToolStarted:onToolStarted,stageCompleted:stageCompleted);
    // Only the trusted comparison assembly supplies a bench; no wire request accepts source or executable arguments.
    internal VhdlSimulationResult Simulate(VhdlEmission emission,string bench,JsonElement limits,CancellationToken token,Action<System.Diagnostics.Process>? onRuntimeLaunched=null,
        string? stimulus=null)
    {
        if(emission.Map.Schema is not ("chdl.vhdl.map.v1" or "chdl.vhdl.map.v2"))
            throw new ToolFailure("SimulationProfile","The legacy simulation entry accepts only v1/v2 emissions.",VhdlStatus.UnsupportedModel);
        return SimulateCore(emission,bench,limits,token,onRuntimeLaunched,stimulus:stimulus);
    }
    private VhdlSimulationResult SimulateCore(VhdlEmission emission,string bench,JsonElement limits,CancellationToken token,Action<System.Diagnostics.Process>? onRuntimeLaunched=null,bool m17Synthesis=false,Action<ToolProcessResult>? onRuntimeCompleted=null,Action<string,bool,ReadOnlyMemory<byte>>? onToolOutput=null,OwnedProcessRunner? r1Runner=null,
        string? stimulus=null)
    {
        VhdlSimulationResult? result=null;
        var evidence=Analyze(emission,limits,token,bench:bench,onSimulation:r=>result=r,onRuntimeLaunched:onRuntimeLaunched,m17Synthesis:m17Synthesis,onRuntimeCompleted:onRuntimeCompleted,onToolOutput:onToolOutput,r1Runner:r1Runner,stimulus:stimulus);
        if(evidence.Status!=VhdlStatus.Validated)throw new VhdlToolValidationException(evidence);
        return result??throw new ToolFailure("SimulationEvidence","Complete simulated evidence unavailable.",VhdlStatus.Incomplete);
    }
    private VhdlAnalysisEvidence Analyze(VhdlEmission emission,JsonElement limits,CancellationToken token,string? selectedEntity=null,string? selectedArchitecture=null,IReadOnlyList<string>? selectedOrder=null,Action<System.Diagnostics.Process>? onAnalysisStarted=null,Action<string>? staged=null,string? bench=null,Action<VhdlSimulationResult>? onSimulation=null,Action<System.Diagnostics.Process>? onRuntimeLaunched=null,Action<string,System.Diagnostics.Process>? onToolStarted=null,Action<string,string>? stageCompleted=null,bool m17Synthesis=false,Action<ToolProcessResult>? onRuntimeCompleted=null,Action<string,bool,ReadOnlyMemory<byte>>? onToolOutput=null,OwnedProcessRunner? r1Runner=null,
        string? stimulus=null)
    {
        if(tools.HostProfile==VhdlHostProfile.ComparisonMacos2721&&
            (bench is null||onSimulation is null||m17Synthesis||emission.Map.Schema is not ("chdl.vhdl.map.v1" or "chdl.vhdl.map.v2")))
            throw new ToolFailure("ComparisonHostProfile","The selected macOS host profile requires trusted direct VHDL simulation.",VhdlStatus.UnsupportedModel);
        if(tools.HostProfile==VhdlHostProfile.M23Clang2100411Sdk272&&(bench is null||onSimulation is null||m17Synthesis||emission.Map.Schema!="chdl.vhdl.map.v3"||emission.Manifest.Schema!="chdl.vhdl.manifest.v3"))
            throw new ToolFailure("QualificationHostProfile","The additive host profile is restricted to trusted M16 v3 simulation qualification.",VhdlStatus.UnsupportedModel);
        if(tools.HostProfile==VhdlHostProfile.Clang2100411Sdk272&&
            (bench is null||onSimulation is null||onRuntimeCompleted is null||r1Runner is null||
             emission.Map.Schema!="chdl.vhdl.map.v4"||emission.Manifest.Schema!="chdl.vhdl.manifest.v4"))
            throw new ToolFailure("R1HostProfile","The M29 host profile requires trusted source-bound M17 v4 comparison and its actual R1 process guardian.",VhdlStatus.UnsupportedModel);
        token.ThrowIfCancellationRequested();var layout=VhdlLayout.Inspect(emission);int L(string key)=>limits.GetProperty(key).GetInt32();
        if(VhdlToolProfile.Document.Data.GetProperty("files").EnumerateArray().Any(f=>f.GetProperty("byteLength").GetInt32()>L("maxToolComponentBytes")))throw new ToolFailure("ToolComponentSize","Selected component exceeds the requested finite cap.",VhdlStatus.ResourceLimit);
        tools.Verify(token);
        string entity=bench is null?selectedEntity??layout.GetProperty("entity").GetString()!:"chdl_m09_tb",architecture=bench is null?selectedArchitecture??"rtl":"proof";
        foreach(string name in new[]{entity,architecture})if(name.Length is <1 or >128||!Regex.IsMatch(name,@"^[a-z][a-z0-9_]*$",RegexOptions.CultureInvariant))throw new ToolFailure("UnitBinding","Exact bounded basic unit identifiers required.",VhdlStatus.LibraryRejected);
        var order=selectedOrder??layout.GetProperty("analysisOrder").EnumerateArray().Select(p=>p.GetString()!).ToArray();
        if(order.Count!=emission.Files.Count||order.Distinct(StringComparer.Ordinal).Count()!=order.Count||order.Any(p=>!emission.Files.Any(f=>f.Path==p)))throw new ToolFailure("UnitClosure","Selected analysis order is not the exact emitted closure.",VhdlStatus.LibraryRejected);
        int benchBytes=bench is null?0:Encoding.UTF8.GetByteCount(bench);
        int stimulusBytes=stimulus is null?0:Encoding.UTF8.GetByteCount(stimulus);
        if(bench is not null&&benchBytes<1||benchBytes+(long)stimulusBytes+emission.Files.Sum(f=>(long)f.ByteLength)>L("maxToolInputBytes")||layout.GetProperty("units").GetArrayLength()+(bench is null?0:2)>L("maxDesignUnits")||layout.GetProperty("libraries").GetArrayLength()>L("maxLibraries")||VhdlToolProfile.Document.Data.GetProperty("files").GetArrayLength()>L("maxSelectedToolFiles"))throw new ToolFailure("ToolInput","Complete selected source/unit/library/tool closure exceeds its cap.",VhdlStatus.ResourceLimit);
        using var workspace=new OwnedToolWorkspace(options.WorkRoot);workspace.ReserveDirectory("build");workspace.ReserveToolTemporaryDirectory();string work=Path.Combine(workspace.Path,"build");
        Directory.CreateDirectory(Path.Combine(work,"work"));foreach(var file in emission.Files)workspace.Write("build/"+file.Path,file.GetBytes());
        if(bench is not null)workspace.Write("build/harness.vhd",Encoding.UTF8.GetBytes(bench));
        string? stimulusHash=null;
        if(stimulus is not null)
        {
            byte[] data=Encoding.UTF8.GetBytes(stimulus);
            workspace.Write("build/comparison-plan.txt",data);
            stimulusHash=VhdlToolProfile.Hash(data);
        }
        string cache=Path.Combine(work,"work/chdl_work-obj08.cf");string? cacheHash=null;
        void CheckCache(){if(cacheHash is null)return;OwnedToolWorkspace.RejectLinks(cache);if(!File.Exists(cache)||new FileInfo(cache).Length>L("maxWorkdirBytes")||VhdlToolProfile.Hash(File.ReadAllBytes(cache))!=cacheHash)throw new ToolFailure("WorkCacheChanged","Fresh analyzed library changed between owned tool stages.",VhdlStatus.IntegrityMismatch);}
        var commands=new List<VhdlToolCommand>();var warnings=new List<string>();string Clean(string s)=>s.Replace(work,"<owned>",StringComparison.Ordinal).Replace(tools.Prefix,"<tool-prefix>",StringComparison.Ordinal);
        ToolProcessResult Run(string stage,string executable,IEnumerable<string> args,Action<System.Diagnostics.Process>? started=null,int? duration=null)
        {
            CheckCache();string[] argv=args.ToArray();ToolProcessResult result;
            try{result=OwnedToolProcess.Run(executable,argv,work,duration??L("maxCompileMilliseconds"),L("maxToolStdoutBytes"),L("maxToolStderrBytes"),L("maxWorkdirBytes"),L("maxTerminateMilliseconds"),token,onLaunched:p=>{started?.Invoke(p);onToolStarted?.Invoke(stage,p);},onOutput:(isError,bytes)=>onToolOutput?.Invoke(stage,isError,bytes),r1Runner:r1Runner);}
            catch(ToolFailure e)when(e.Code is "TerminationUnconfirmed" or "ProcessOwnership"){workspace.PreserveForRecovery();throw;}
            commands.Add(new(stage,Clean(executable),Array.AsReadOnly(argv.Select(Clean).ToArray()),result.ExitCode,VhdlToolProfile.Hash(Encoding.UTF8.GetBytes(result.Output)),VhdlToolProfile.Hash(Encoding.UTF8.GetBytes(result.Error)),Encoding.UTF8.GetByteCount(result.Output),Encoding.UTF8.GetByteCount(result.Error)));
            if(result.ExitCode<0||result.ExitCode>=128)throw new ToolFailure("ToolTerminated","Selected tool terminated abnormally.",VhdlStatus.ToolFailed);
            return result;
        }
        string[] flags=["--std=08","--ieee=standard","--work=chdl_work","--workdir=work","--PREFIX="+Path.Combine(tools.Prefix,"lib/ghdl")];
        var version=Run("version",tools.Compiler,["--version"]);
        if(version.ExitCode!=0||version.Error.Length!=0||!version.Output.Contains("GHDL 6.0.0 (6.0.0.r0.ge589c698c)",StringComparison.Ordinal)||!version.Output.Contains("llvm 22.1.0",StringComparison.Ordinal))throw new ToolFailure("ToolVersion","Actual selected GHDL/backend version differs.",VhdlStatus.ToolMismatch);
        var config=Run("configuration",tools.Compiler,new[]{"--disp-config"}.Concat(flags));
        if(config.ExitCode!=0||config.Error.Length!=0||!config.Output.Contains(Path.Combine(tools.Prefix,"lib/ghdl/ieee/v08"),StringComparison.Ordinal)||!config.Output.Contains(Path.Combine(tools.Prefix,"bin/ghdl1-llvm"),StringComparison.Ordinal))throw new ToolFailure("LibraryConfiguration","Actual standard/IEEE/backend prefix differs.",VhdlStatus.LibraryRejected);
        var cc=Run("host-compiler","/usr/bin/cc",["--version"]);var sdk=Run("host-sdk","/usr/bin/xcrun",["--show-sdk-version"]);
        tools.ValidateHostObservations(cc,sdk);
        staged?.Invoke(work);
        if(Directory.EnumerateFileSystemEntries(Path.Combine(work,"work")).Any())throw new ToolFailure("FreshWorkLibrary","A new operation cannot adopt preexisting work-library state.",VhdlStatus.LibraryRejected);
        var analysis=Run("analysis",tools.Compiler,new[]{"-a"}.Concat(flags).Concat(order).Concat(bench is null?Array.Empty<string>():new[]{"harness.vhd"}),onAnalysisStarted);
        VhdlAnalysisEvidence Outcome(VhdlStatus status,bool elaborated,ToolProcessResult? failure=null,string code="VHDL_ANALYSIS")
        {
            CheckCache();tools.Verify(token);return new(status,true,true,elaborated,failure is null?null:Diagnostic(emission,code,Clean(failure.Error+failure.Output),L("maxExcerptUtf16")),commands,warnings,Path.GetFileName(workspace.Path),tools.HostProfile);
        }
        if(analysis.ExitCode!=0||analysis.Error.Length!=0||analysis.Output.Length!=0)return Outcome(VhdlStatus.AnalysisFailed,false,analysis);
        if(!File.Exists(Path.Combine(work,"work/chdl_work-obj08.cf")))throw new ToolFailure("AnalysisOutput","Analysis did not produce the selected fresh work library.",VhdlStatus.Incomplete);
        cacheHash=VhdlToolProfile.Hash(File.ReadAllBytes(cache));stageCompleted?.Invoke("analysis",work);
        var link=Run("link",tools.Compiler,new[]{"-e"}.Concat(flags).Concat(new[]{"-o","image",entity,architecture}));
        CheckCache();stageCompleted?.Invoke("link",work);bool allowed=true;
        string linkedVersion=tools.HostProfile==VhdlHostProfile.ComparisonMacos2721?@"27\.2":@"27\.0";
        foreach(string line in link.Error.Split('\n',StringSplitOptions.RemoveEmptyEntries))
        {
            var match=Regex.Match(line,@"^ld: warning: object file \((.+\.o)\) was built for newer 'macOS' version \(28\.0\) than being linked \("+linkedVersion+@"\)$",RegexOptions.CultureInvariant);
            bool own=match.Success&&Path.GetFullPath(match.Groups[1].Value,work).StartsWith(work+Path.DirectorySeparatorChar,StringComparison.Ordinal);
            if(!own){allowed=false;break;}warnings.Add(Clean(line));
        }
        if(link.ExitCode!=0||link.Output.Length!=0||!allowed)return Outcome(VhdlStatus.ElaborationFailed,true,link,"VHDL_ELABORATION");
        string image=Path.Combine(work,"image");OwnedToolWorkspace.RejectLinks(image);
        if(!File.Exists(image)||new FileInfo(image).Length<1)throw new ToolFailure("ElaborationOutput","Linking did not produce the complete selected executable.",VhdlStatus.Incomplete);
        var elaborate=Run("full-elaboration",image,(m17Synthesis?new[]{"-gchdl_m17_synthesis=true"}:Array.Empty<string>()).Append("--no-run"));
        if(elaborate.ExitCode!=0||elaborate.Error.Length!=0||elaborate.Output.Length!=0)return Outcome(VhdlStatus.ElaborationFailed,true,elaborate,"VHDL_ELABORATION");
        var validation=Outcome(VhdlStatus.Validated,true);
        if(bench is not null)
        {
            var simulated=Run("simulation",image,(m17Synthesis?new[]{"-gchdl_m17_synthesis=true"}:Array.Empty<string>()).Concat(new[]{"--assert-level=error","--stop-delta="+L("maxForeignSettleDeltas").ToString(CultureInfo.InvariantCulture),"--unbuffered"}),onRuntimeLaunched,L("maxSimulationMilliseconds"));tools.Verify(token);onRuntimeCompleted?.Invoke(simulated);
            if(stimulusHash is not null)
            {
                string path=Path.Combine(work,"comparison-plan.txt");
                OwnedToolWorkspace.RejectLinks(path);
                if(!File.Exists(path)||new FileInfo(path).Length!=stimulusBytes||VhdlToolProfile.Hash(File.ReadAllBytes(path))!=stimulusHash)
                    throw new ToolFailure("StimulusChanged","The captured authored stimulus changed during simulation.",VhdlStatus.IntegrityMismatch);
            }
            if(simulated.ExitCode!=0||simulated.Error.Length!=0)
            {
                string message=Clean(simulated.Error+simulated.Output);var status=message.Contains("M09_DOMAIN|",StringComparison.Ordinal)?VhdlStatus.UnsupportedComparison:message.Contains("M09_SETTLE_BUDGET",StringComparison.Ordinal)?VhdlStatus.ResourceLimit:VhdlStatus.ToolFailed;
                throw new ToolFailure("VhdlSimulation","Actual selected VHDL execution failed: "+message[..Math.Min(message.Length,L("maxExcerptUtf16"))]+(message.Length>L("maxExcerptUtf16")?" [truncated]":""),status);
            }
            onSimulation?.Invoke(new(simulated.Output,validation,Array.AsReadOnly(commands.ToArray())));
        }
        return validation;
    }
    internal static JsonElement Diagnostic(VhdlEmission emission,string code,string text,int excerpt)
    {
        bool complete=text.Length<=excerpt;string message=text[..Math.Min(text.Length,excerpt)];object? generated=null;JsonElement? source=null;string? element=null,instance=null;
        var match=Regex.Match(text,@"(?m)^(rtl/[A-Za-z0-9_.\-/]+\.vhd):([0-9]{1,9}):([0-9]{1,9}):",RegexOptions.CultureInvariant);
        bool lineOnly=!match.Success;
        if(lineOnly)match=Regex.Match(text,@"(?m)\bat (rtl/[A-Za-z0-9_.\-/]+\.vhd):([0-9]{1,9})\r?$",RegexOptions.CultureInvariant);
        int column=1;
        if(match.Success&&int.TryParse(match.Groups[2].Value,NumberStyles.None,CultureInfo.InvariantCulture,out int line)&&(lineOnly||int.TryParse(match.Groups[3].Value,NumberStyles.None,CultureInfo.InvariantCulture,out column))&&line>0&&column>0)
        {
            string name=match.Groups[1].Value;var file=emission.Files.SingleOrDefault(f=>f.Path==name);
            if(file is not null)
            {
                var bytes=file.GetBytes();int current=1,start=0;for(int i=0;i<bytes.Length&&current<line;i++)if(bytes[i]==10){current++;start=i+1;}int end=start;while(end<bytes.Length&&bytes[end]!=10)end++;
                if(current==line&&column-1<end-start)
                {
                    generated=new{file=name,hash=file.Hash,fileByteLength=file.ByteLength,startByte=start+column-1,lengthBytes=lineOnly?end-start:1,line,column};
                    if(lineOnly)
                    {
                        complete=false; // The tool reported a whole line, never an invented exact column.
                        var candidates=emission.Map.Data.GetProperty("mappings").EnumerateArray().Where(row=>{var g=row.GetProperty("generated");int a=g.GetProperty("startByte").GetInt32();return g.GetProperty("file").GetString()==name&&a<end&&start<a+g.GetProperty("lengthBytes").GetInt32();}).DistinctBy(row=>(row.GetProperty("elementId").GetString(),row.GetProperty("instanceId").GetString())).ToArray();
                        if(candidates.Length==1){source=candidates[0].GetProperty("source").Clone();element=candidates[0].GetProperty("elementId").GetString();instance=candidates[0].GetProperty("instanceId").GetString();}
                    }
                    else{var mapped=VhdlLocations.Resolve(emission,name,line,column);if(mapped.Count==1){source=mapped[0].Source;element=mapped[0].ElementId;instance=mapped[0].InstanceId;}else complete=false;}
                }
            }
        }
        if(generated is null)complete=false;
        return CanonicalJson.Parse(JsonSerializer.Serialize(new{code,message,elementId=element,instanceId=instance,source,generated,contextComplete=complete}));
    }
    private static int Limit(VhdlDocument request,string key)=>request.Data.GetProperty("configuration").GetProperty("limits").GetProperty(key).GetInt32();
    private static VhdlDocument Failure(VhdlDocument request,VhdlStatus status,string code,string message)
        =>VhdlWire.Create(new{schema="chdl.vhdl.diagnostic.v1",requestIdentity=request.Identity,operation="validate",status=status.ToString(),diagnostics=new[]{new{code,message=message[..Math.Min(message.Length,1024)],elementId=(string?)null,instanceId=(string?)null,source=(object?)null,generated=(object?)null,contextComplete=false}}});
}
