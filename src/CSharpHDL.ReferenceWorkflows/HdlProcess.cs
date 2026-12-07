using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CSharpHDL.Eda;

namespace CSharpHDL.ReferenceWorkflows;

/// <summary>R1-only trusted adapter bridge. Every tool command runs in the
/// existing qualified guardian's owned session. No wire data installs a runner.</summary>
internal sealed class HdlProcess:IDisposable
{
    private readonly string root,controlRoot,logPath;
    private readonly BoardEdaRegistration registration;
    private readonly Action<long> charge;
    private readonly FileStream log;
    private int sequence;
    private long originalStreamBytes,logBytes;
    private bool closed,uncertain;
    internal HdlProcess(FunctionalToolRegistration tools,string root,Action<long> charge,CancellationToken token)
    {
        registration=tools.GuardianRegistration??throw Functional.Error("FunctionalGuardianRequired","R1 functional execution requires its verified session guardian registration.");
        registration.Validate(token);this.root=root;this.charge=charge;
        controlRoot=Path.Combine(root,"guard-control");logPath=Path.Combine(root,"guard-commands.jsonl");
        if(Directory.Exists(controlRoot)||File.Exists(controlRoot))throw Functional.Error("FunctionalGuardOwnership","Guardian control root must be new.");
        Directory.CreateDirectory(controlRoot);using(new FileStream(Path.Combine(controlRoot,".session"),FileMode.CreateNew,FileAccess.Write)){}
        log=new FileStream(logPath,FileMode.CreateNew,FileAccess.Write,FileShare.Read);
    }
    internal CSharpHDL.Verilog.Tools.OwnedProcessRunner Verilog => (exe,args,work,wall,stdout,stderr,workBytes,terminate,token,observe)=>
    {
        try{var value=Run(exe,args,work,wall,stdout,stderr,workBytes,terminate,token,observe);return new(value.Exit,value.Output,value.Error);}
        catch(FunctionalException e){throw new CSharpHDL.Verilog.Tools.ToolFailure(e.Code,e.Message,CSharpHDL.Verilog.VerilogStatus.Incomplete);}
    };
    internal CSharpHDL.Vhdl.Tools.OwnedProcessRunner Vhdl => (exe,args,work,wall,stdout,stderr,workBytes,terminate,token,observe)=>
    {
        try{var value=Run(exe,args,work,wall,stdout,stderr,workBytes,terminate,token,observe);return new(value.Exit,value.Output,value.Error);}
        catch(FunctionalException e){throw new CSharpHDL.Vhdl.Tools.ToolFailure(e.Code,e.Message,CSharpHDL.Vhdl.VhdlStatus.Incomplete);}
    };
    private sealed record Completed(int Exit,string Output,string Error);
    private Completed Run(string executable,IEnumerable<string> arguments,string work,int wall,int stdout,int stderr,int workBytes,int terminate,
        CancellationToken token,Action<bool,ReadOnlyMemory<byte>>? observe)
    {
        token.ThrowIfCancellationRequested();
        Functional.Require(!closed&&!uncertain&&++sequence<=128,"FunctionalGuardCommands","The fixed functional command inventory exceeds its finite bound.");
        Functional.Require(Path.IsPathFullyQualified(executable)&&Path.GetFullPath(work).StartsWith(root+Path.DirectorySeparatorChar,StringComparison.Ordinal),
            "FunctionalGuardOwnership","The actual tool work must remain in this functional session.");
        string[] argv=arguments.Take(257).ToArray();
        Functional.Require(argv.Length<=256&&argv.All(a=>a.Length<=8192&&!a.Any(char.IsControl))&&wall is >0 and <=10000&&
            stdout is >0 and <=16777216&&stderr is >0 and <=16777216&&workBytes is >0 and <=67108864&&terminate is >0 and <=5000,
            "FunctionalGuardLimits","Selected HDL command limits must remain within their original finite profile.");
        string control=Path.Combine(controlRoot,"command-"+sequence.ToString("D3",System.Globalization.CultureInfo.InvariantCulture));Directory.CreateDirectory(control);
        var hostExecutable=ReadOnlyHostExecutable.Selected(executable)?ReadOnlyHostExecutable.Capture(executable,token):null;
        string exeHash=hostExecutable?.Sha256??Ecp5JobRegistration.FileHash(executable,134217728,token);
        var worker=new EdaLocalWorker("r1-hdl",executable,exeHash,argv,"r1-functional");
        var options=new EdaJobOptions(controlRoot,Guid.NewGuid(),registration.Python,registration.PythonHash,[worker],new());
        var limits=JsonSerializer.SerializeToElement(new{wallTimeMs=wall,terminateMs=terminate,stdoutBytes=stdout,stderrBytes=stderr,
            storageBytes=workBytes,memoryBytes=2147483648L,processCount=16});
        var environment=new Dictionary<string,string>{{"PATH","/usr/bin:/bin"},{"TMPDIR",Path.Combine(work,"tool-tmp")},
            {"CC","/usr/bin/cc"},{"CLANG_MODULE_CACHE_PATH",Path.Combine(work,"tool-tmp","module-cache")}};
        Directory.CreateDirectory(environment["TMPDIR"]);
        void Check()
        {
            _=OwnedWork.Measure(work,workBytes,256,16,token,"FunctionalWork");BoardWorkflow.CheckOwned(root,token);
        }
        Record(new{kind="command",sequence,executable,exeHash,hostExecutable,arguments=argv,work,environment,limits,
            pythonHash=registration.PythonHash,guardianHash=EdaJobProcess.R1HdlGuardianHash,registration=registration.Identity});
        EdaJobProcessExit? result=null;bool confirmed=false;
        try
        {
            Check();
            result=EdaJobProcess.RunBoardHdlCommand(options,worker,control,work,limits,token,environment,Check,(error,bytes)=>
            {
                long total=Interlocked.Add(ref originalStreamBytes,bytes.Length);
                Functional.Require(total<=16777216,"FunctionalStreamLimit","All actual functional HDL stdout and stderr exceed16MiB.");
                observe?.Invoke(error,bytes);
            }).GetAwaiter().GetResult();
            confirmed=result.Code is not("TerminationUnconfirmed" or "GuardianLost" or "GuardianFault");
            Record(new{kind="terminal",sequence,code=result.Code,exitCode=result.ExitCode,terminationConfirmed=confirmed,
                stdoutSha256=Functional.Hash(result.Output),stderrSha256=Functional.Hash(result.Error),
                stdoutBytes=result.Output.Length,stderrBytes=result.Error.Length,aggregateOriginalStreamBytes=originalStreamBytes});
            RetainControls(control,confirmed);
            if(!confirmed){uncertain=true;throw Functional.Error(result.Code,"The owned HDL session stop is unconfirmed; preserve recovery artifacts.");}
            if(result.Code is not("ProcessCompleted" or "NonzeroExit")||result.ExitCode is null)
                throw Functional.Error(result.Code,"The owned HDL command did not complete within its original resources.");
            return new(result.ExitCode.Value,Functional.Utf8.GetString(result.Output),Functional.Utf8.GetString(result.Error));
        }
        catch(Exception error)
        {
            if(result is null){uncertain=true;Record(new{kind="terminal-exception",sequence,code=error is EdaJobException e?e.Code:error is FunctionalException f?f.Code:error.GetType().Name,
                terminationConfirmed=false});}
            if(error is EdaJobException e2)throw Functional.Error(e2.Code,"The R1 HDL guardian failed; preserve recovery evidence.");
            throw;
        }
    }
    private void Record(object value)
    {
        byte[] bytes=Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value)+"\n");
        Functional.Require(bytes.Length<=1048576&&bytes.Length<=16777216-logBytes,"FunctionalGuardLogLimit","Guardian evidence exceeds its finite log cap.");
        charge(bytes.Length);log.Write(bytes);log.Flush();logBytes+=bytes.Length;
    }
    private void RetainControls(string control,bool confirmed)
    {
        var expected=new HashSet<string>(["command.json","guardian.py","exit.json"],StringComparer.Ordinal);var paths=Directory.EnumerateFileSystemEntries(control).ToArray();
        Functional.Require(paths.Length<=3&&paths.All(p=>expected.Contains(Path.GetFileName(p))),"FunctionalGuardControl","Unknown guardian files are preserved.");
        foreach(string path in paths.Order(StringComparer.Ordinal))
        {
            EdaJobFiles.Regular(path);byte[] bytes=EdaJobFiles.Read(path,1048576);
            Record(new{kind="control",sequence,path=Path.GetFileName(path),bytes=bytes.Length,sha256=Functional.Hash(bytes),base64=Convert.ToBase64String(bytes)});
        }
        if(confirmed){foreach(string path in paths)File.Delete(path);Directory.Delete(control);}
    }
    internal (string Path,string Hash,long Bytes) Complete(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();Functional.Require(!uncertain&&!closed,"FunctionalGuardIncomplete","All sessions must be confirmed before completing guardian evidence.");
        registration.Validate(token);Dispose();
        byte[] bytes=EdaJobFiles.Read(logPath,16777216);return("guard-commands.jsonl",Functional.Hash(bytes),bytes.Length);
    }
    public void Dispose()
    {
        if(closed)return;closed=true;log.Dispose();
        if(!uncertain&&Directory.Exists(controlRoot))
        {
            string[] files=Directory.EnumerateFileSystemEntries(controlRoot).ToArray();
            if(files.Length==1&&files[0]==Path.Combine(controlRoot,".session")){File.Delete(files[0]);Directory.Delete(controlRoot);}
        }
    }
}
