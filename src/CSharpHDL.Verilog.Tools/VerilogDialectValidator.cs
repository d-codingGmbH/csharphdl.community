using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CSharpHDL.Protocol;
using CSharpHDL.Verilog.Artifacts;

namespace CSharpHDL.Verilog.Tools;

public sealed class VerilogCompileEvidence
{
    internal VerilogCompileEvidence(VerilogStatus status,bool compiler,bool profile,JsonElement? lexer,JsonElement? diagnostic,IEnumerable<string> flags,IEnumerable<GeneratedVerilogFile> files,int? exit)
    {Status=status;CompilerExecuted=compiler;StrictDialectChecked=profile;Lexer=lexer?.Clone();Diagnostic=diagnostic?.Clone();Flags=Array.AsReadOnly(flags.ToArray());Files=Array.AsReadOnly(files.Select(f=>(f.Path,f.Hash,f.ByteLength)).ToArray());ExitCode=exit;}
    public VerilogStatus Status{get;}
    public bool CompilerExecuted{get;}
    public bool StrictDialectChecked{get;}
    public JsonElement? Lexer{get;}
    public JsonElement? Diagnostic{get;}
    public IReadOnlyList<string> Flags{get;}
    public IReadOnlyList<(string Path,string Hash,int ByteLength)> Files{get;}
    public int? ExitCode{get;}
}

/// <summary>Explicit owned artifact validation. Metadata/constructors never inspect tools or launch processes.</summary>
public sealed class VerilogDialectValidator
{
    private readonly VerilogArtifactStore store;private readonly VerilogToolOptions options;private readonly PinnedTools tools;
    public VerilogDialectValidator(VerilogArtifactStore store,VerilogToolOptions options)
    {this.store=store??throw new ArgumentNullException(nameof(store));this.options=options??throw new ArgumentNullException(nameof(options));tools=new(options);}
    public VerilogDocument Validate(VerilogDocument request,CancellationToken cancellationToken=default)
    {
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            if(request.Schema!="chdl.verilog.request.v1"||request.Data.GetProperty("operation").GetString()!="validate")throw new VerilogContractException("ValidationRequest","Explicit validated dialect-validation request required.");
            if(request.Data.GetProperty("toolProfileHash").GetString()!=VerilogToolProfile.Identity)throw new ToolFailure("ToolProfile","Request selects a different compiled qualified tool profile.",VerilogStatus.ToolMismatch);
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);deadline.CancelAfter(Limit(request,"maxOperationMilliseconds"));
            string receipt=request.Data.GetProperty("artifactId").GetString()!;var owned=store.Open(receipt,request,deadline.Token);
            var evidence=Compile(owned.Emission,Path.GetFileNameWithoutExtension(owned.Emission.Files[0].Path),request.Data.GetProperty("configuration").GetProperty("limits"),deadline.Token,false);
            _=store.Open(receipt,request,deadline.Token); // Current-source and independent commitment checked again after tool effects.
            var reply=VerilogWire.Create(new{schema="chdl.verilog.validation.v1",requestIdentity=request.Identity,receiptId=receipt,identity=owned.Emission.Manifest.Data.GetProperty("identity"),toolProfileHash=VerilogToolProfile.Identity,status=evidence.Status.ToString(),strictDialectChecked=evidence.StrictDialectChecked,compilerExecuted=evidence.CompilerExecuted,diagnostic=evidence.Diagnostic});
            if(Encoding.UTF8.GetByteCount(reply.Json)>Limit(request,"maxReportBytes"))throw new ToolFailure("ValidationReport","Complete validation evidence exceeds the selected report cap.",VerilogStatus.ResourceLimit);return reply;
        }
        catch(ToolFailure e){return Failure(request,e.Status,e.Code,e.Message);}
        catch(VerilogAdmissionException e){return Failure(request,e.Status,e.Code,e.Message);}
        catch(VerilogContractException e){return Failure(request,e.Status,e.Code,e.Message);}
        catch(OperationCanceledException){return Failure(request,cancellationToken.IsCancellationRequested?VerilogStatus.Canceled:VerilogStatus.TimedOut,"OperationStopped","Explicit validation canceled or exceeded its deadline.");}
        catch(Exception e)when(e is IOException or UnauthorizedAccessException or ProtocolContractException or JsonException or InvalidOperationException)
        {return Failure(request,VerilogStatus.Incomplete,"ToolProtocol","Qualified validation I/O or complete bounded evidence was unavailable.");}
    }
    // Qualification runs cannot produce an owned validation receipt or bypass store.Open in Validate.
    internal VerilogCompileEvidence CompileForQualification(VerilogEmission emission,string top,JsonElement limits,CancellationToken token,bool compatibility=false,Action<System.Diagnostics.Process>? onCompileStarted=null)
        => Compile(emission,top,limits,token,compatibility,onCompileStarted);
    private VerilogCompileEvidence Compile(VerilogEmission emission,string top,JsonElement limits,CancellationToken token,bool compatibility,Action<System.Diagnostics.Process>? onCompileStarted=null)
    {
        if(top.Length is <1 or >128||top.Any(c=>!(c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_'))||char.IsDigit(top[0]))throw new ToolFailure("TopConfiguration","Explicit bounded top identifier required.",VerilogStatus.CompileFailed);
        token.ThrowIfCancellationRequested();tools.Verify(token);int L(string key)=>limits.GetProperty(key).GetInt32();
        using var work=new OwnedToolWorkspace(options.WorkRoot);
        work.ReserveToolTemporaryDirectory();
        if(emission.Files.Sum(f=>(long)f.ByteLength)>L("maxToolInputBytes"))throw new ToolFailure("ToolInput","Complete actual source closure exceeds the selected input cap.",VerilogStatus.ResourceLimit);
        foreach(var file in emission.Files)work.Write(file.Path,file.GetBytes());
        work.Write("dialect-helper.py",VerilogToolProfile.Helper);work.Write("dialect-profile.json",Encoding.UTF8.GetBytes(VerilogToolProfile.Text(VerilogToolProfile.Dialect)));
        work.Write("dialect-input.json",Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new{schema="chdl.verilog.dialect-input.v1",files=emission.Files.Select(f=>new{path=f.Path,sha256=f.Hash,byteLength=f.ByteLength})})));work.Expect("image.vvp");
        if(Directory.EnumerateFiles(work.Path,"*",SearchOption.AllDirectories).Sum(p=>new FileInfo(p).Length)>L("maxWorkdirBytes"))throw new ToolFailure("ToolWorkdir","Staged tool inputs exceed the selected work cap before launch.",VerilogStatus.ResourceLimit);
        ToolProcessResult Run(string binary,IEnumerable<string> arguments,Action<System.Diagnostics.Process>? onLaunched=null)
        {
            try{return OwnedToolProcess.Run(binary,arguments,work.Path,L("maxCompileMilliseconds"),L("maxToolStdoutBytes"),L("maxToolStderrBytes"),L("maxWorkdirBytes"),L("maxTerminateMilliseconds"),token,onLaunched:onLaunched);}
            catch(ToolFailure e)when(e.Code is "TerminationUnconfirmed" or "ProcessOwnership"){work.PreserveForRecovery();throw;}
        }
        var version=Run(tools.Compiler,new[]{"-B",Path.Combine(tools.Prefix,"lib/ivl"),"-V"});if(version.ExitCode!=0||!(version.Output+version.Error).Split('\n')[0].Contains("13.0 (stable) (v13_0)",StringComparison.Ordinal))throw new ToolFailure("CompilerVersion","Qualified actual compiler version differs.",VerilogStatus.ToolMismatch);
        JsonElement? lexer=null;JsonElement? diagnostic=null;VerilogStatus preliminary=VerilogStatus.Validated;
        if(!compatibility)
        {
            var result=Run(tools.Python,new[]{"-I","-B","dialect-helper.py","dialect-input.json","dialect-profile.json"});
            if(result.ExitCode!=0||result.Error.Length!=0)throw new ToolFailure("FrontendFailure","Qualified lexer/syntax helper failed without complete evidence.",VerilogStatus.Incomplete);
            lexer=CanonicalJson.Parse(result.Output,65536);
            var data=lexer.Value;if(data.GetProperty("schema").GetString()!="chdl.verilog.dialect-evidence.v1"||data.GetProperty("frontend").GetString()!="pyslang-12.1.0"||data.GetProperty("strict2001Claim").GetBoolean())throw new ToolFailure("FrontendProtocol","Actual lexer/syntax evidence has unsupported identity/claim.",VerilogStatus.Incomplete);
            string status=data.GetProperty("status").GetString()!;if(status!="Checked")
            {
                if(status is not("DialectRejected" or "CompileFailed"))throw new ToolFailure("FrontendProtocol","Unknown lexer/syntax outcome.",VerilogStatus.Incomplete);
                preliminary=status=="DialectRejected"?VerilogStatus.DialectRejected:VerilogStatus.CompileFailed;var item=data.GetProperty("diagnostic");
                string message=item.GetProperty("message").GetString()!;int excerpt=L("maxExcerptUtf16");diagnostic=Diagnostic(emission,item.GetProperty("code").GetString()!,message[..Math.Min(message.Length,excerpt)],item.GetProperty("generated"),message.Length<=excerpt);
                if(item.GetProperty("code").GetString()=="ClosedPreprocessing")
                {tools.Verify(token);return new(preliminary,false,true,lexer,diagnostic,Array.Empty<string>(),emission.Files,null);}
            }
            else
            {
                var actual=data.GetProperty("files");if(actual.GetArrayLength()!=emission.Files.Count||actual.EnumerateArray().Where((f,i)=>f.GetProperty("path").GetString()!=emission.Files[i].Path||f.GetProperty("sha256").GetString()!=emission.Files[i].Hash||f.GetProperty("byteLength").GetInt32()!=emission.Files[i].ByteLength).Any())throw new ToolFailure("FrontendFiles","Frontend checked a different source closure.",VerilogStatus.IntegrityMismatch);
            }
        }
        var flags=compatibility?new[]{"-g2012","-gno-std-include","-gno-relative-include"}:VerilogToolProfile.Simulator.GetProperty("compilerFlags").EnumerateArray().Select(f=>f.GetString()!).ToArray();
        var args=new[]{"-B",Path.Combine(tools.Prefix,"lib/ivl")}.Concat(flags).Concat(new[]{"-t","vvp","-s",top,"-o","image.vvp"}).Concat(emission.Files.Select(f=>f.Path));
        var compile=Run(tools.Compiler,args,onCompileStarted);tools.Verify(token);
        if(compile.ExitCode<0||compile.ExitCode>=128){string detail=compile.Error.Replace(work.Path,"<owned>",StringComparison.Ordinal);throw new ToolFailure("CompilerTerminated","Actual compiler terminated abnormally (exit "+compile.ExitCode.ToString(CultureInfo.InvariantCulture)+"): "+detail[..Math.Min(detail.Length,L("maxExcerptUtf16"))],VerilogStatus.ToolFailed);}
        if(compile.ExitCode!=0||(!compatibility&&compile.Error.Length!=0))
        {
            if(diagnostic is null)diagnostic=CompilerDiagnostic(emission,compile.Error,work.Path,L("maxExcerptUtf16"));
            if(preliminary==VerilogStatus.Validated)preliminary=VerilogStatus.CompileFailed;
        }
        if(preliminary==VerilogStatus.Validated&&(!File.Exists(Path.Combine(work.Path,"image.vvp"))||new FileInfo(Path.Combine(work.Path,"image.vvp")).Length<1))throw new ToolFailure("CompilerOutput","Compiler exited without its complete selected image.",VerilogStatus.Incomplete);
        return new(preliminary,true,!compatibility,lexer,diagnostic,flags,emission.Files,compile.ExitCode);
    }
    private static JsonElement CompilerDiagnostic(VerilogEmission emission,string stderr,string work,int excerpt)
    {
        string message=stderr.Replace(work,"<owned>",StringComparison.Ordinal);bool complete=message.Length<=excerpt;message=message[..Math.Min(message.Length,excerpt)];
        var match=Regex.Match(stderr,@"(?m)^(rtl/[A-Za-z0-9_.\-/]+\.v):([0-9]+)(?::([0-9]+))?:");
        if(!match.Success)return Diagnostic(emission,"CompilerConfiguration",message,null,complete);
        string file=match.Groups[1].Value;int line=int.Parse(match.Groups[2].Value,CultureInfo.InvariantCulture),column=match.Groups[3].Success?int.Parse(match.Groups[3].Value,CultureInfo.InvariantCulture):1;
        return Diagnostic(emission,"Compiler",message,CanonicalJson.Parse(JsonSerializer.Serialize(new{file,line,column})),complete);
    }
    private static JsonElement Diagnostic(VerilogEmission emission,string code,string message,JsonElement? location,bool complete=true)
    {
        object? generated=null;JsonElement? source=null;string? element=null,instance=null;
        if(location is { } p)
        {
            string name=p.GetProperty("file").GetString()!;int line=p.GetProperty("line").GetInt32(),column=p.GetProperty("column").GetInt32();var file=emission.Files.SingleOrDefault(f=>f.Path==name);
            if(file is not null)
            {
                byte[] bytes=file.GetBytes();int current=1,start=0;for(int i=0;i<bytes.Length&&current<line;i++)if(bytes[i]==10){current++;start=i+1;}
                int offset=start+column-1;if(current==line&&offset>=0&&offset<bytes.Length)
                {
                    generated=new{file=name,hash=file.Hash,fileByteLength=file.ByteLength,startByte=offset,lengthBytes=1,line,column};
                    var mapped=VerilogLocations.Resolve(emission,name,line,column);if(mapped.Count==1){source=mapped[0].Source;element=mapped[0].ElementId;instance=mapped[0].InstanceId;}else complete=false;
                }
            }
        }
        return CanonicalJson.Parse(JsonSerializer.Serialize(new{code,message=message[..Math.Min(message.Length,1024)],elementId=element,instanceId=instance,source,generated,contextComplete=complete}));
    }
    private static int Limit(VerilogDocument request,string key)=>request.Data.GetProperty("configuration").GetProperty("limits").GetProperty(key).GetInt32();
    private static VerilogDocument Failure(VerilogDocument request,VerilogStatus status,string code,string message)
        =>VerilogWire.Create(new{schema="chdl.verilog.diagnostic.v1",requestIdentity=request.Identity,operation="validate",status=status.ToString(),diagnostics=new[]{new{code,message,elementId=(string?)null,instanceId=(string?)null,source=(object?)null,generated=(object?)null,contextComplete=true}}});
}
