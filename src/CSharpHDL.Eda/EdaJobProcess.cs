using System.Diagnostics;
using System.Text.Json;

namespace CSharpHDL.Eda;

internal sealed record EdaJobProcessExit(string Code,int? ExitCode,byte[] Output,byte[] Error);

internal static class EdaJobProcess
{
    internal const string R1HdlGuardianHash="563bd9f28caf8eb3d4f439c70c6e6bd9c5770cbcae96986991056ce98c14920d";
    internal const string SolverGuardianHash="7bb6b1b5c6d0e1487d45e2e175f81acd52920891b5aff05481955337fd0072e6";
    internal static async Task<EdaJobProcessExit> Run(EdaJobOptions options,EdaLocalWorker worker,string control,string work,
        JsonElement limits,IReadOnlySet<string> allowed,CancellationToken user)
        =>await RunCore(options,worker,control,work,limits,allowed,user,true,null,null,0,104857600);

    // Additive selected-adapter entry: exact argument vector, trusted environment,
    // separately owned scratch. The original synthetic entry above is unchanged.
    internal static async Task<EdaJobProcessExit> RunCommand(EdaJobOptions options,EdaLocalWorker worker,string control,string work,
        JsonElement limits,IReadOnlySet<string> allowed,CancellationToken user,IReadOnlyDictionary<string,string> environment,
        string scratch,long scratchBytes,int? aggregateOutputBytes=null,Action? checkOwnedWork=null,
        Action<bool,ReadOnlyMemory<byte>>? observeStream=null)
        =>await RunCore(options,worker,control,work,limits,allowed,user,false,environment,scratch,scratchBytes,134217728,
            false,aggregateOutputBytes,checkOwnedWork,observeStream);

    // R1's trusted HDL adapters own compiler-created temporary files. Their
    // separate bounded scan preserves that ownership model; old physical and
    // synthetic callers retain the exact artifact whitelist above.
    internal static async Task<EdaJobProcessExit> RunBoardHdlCommand(EdaJobOptions options,EdaLocalWorker worker,string control,string work,
        JsonElement limits,CancellationToken user,IReadOnlyDictionary<string,string> environment,
        Action checkOwnedWork,Action<bool,ReadOnlyMemory<byte>>? observeStream)
        =>await RunCore(options,worker,control,work,limits,new HashSet<string>(),user,false,environment,null,0,134217728,
            false,null,checkOwnedWork,observeStream,true);

    internal static Task<EdaJobProcessExit> RunSolverCommand(EdaJobOptions options,EdaLocalWorker worker,string control,string work,
        JsonElement limits,IReadOnlySet<string> allowed,CancellationToken cancel,string scratch,long scratchBytes,
        IReadOnlyDictionary<string,string> environment,int aggregateOutputBytes)
        =>RunCore(options,worker,control,work,limits,allowed,cancel,false,environment,scratch,scratchBytes,134217728,
            aggregateOutputBytes:aggregateOutputBytes,solverOwnedWork:true);

    // Explicit managed-SDK-only entry. Native/synthetic callers continue through
    // the original 64-FD guardian above; plans cannot choose a descriptor limit.
    internal static async Task<EdaJobProcessExit> RunManagedSdkCommand(EdaJobOptions options,EdaLocalWorker worker,string control,string work,
        JsonElement limits,IReadOnlySet<string> allowed,CancellationToken user,IReadOnlyDictionary<string,string> environment,
        string scratch,long scratchBytes)
    {
        Ecp5PhysicalComparisonPreflightProcess.ValidateManagedSdkRole(worker.Id,worker.ResourceKey);
        return await RunCore(options,worker,control,work,limits,allowed,user,false,environment,scratch,scratchBytes,134217728,true);
    }

    internal static byte[] ManagedSdkGuardian(byte[] original)
    {
        const string originalHash="3ff7a47d0d8288b4ae2794fdee35c3c9d1cf518cd6673e7a410dcf6620a135d6";
        const string managedHash="afbc716dc9bab7ff82027788a9834ff2057cff95fbafb51197838fbe1ba44cbc";
        const string from="resource.setrlimit(resource.RLIMIT_NOFILE, (64, 64))";
        const string to="resource.setrlimit(resource.RLIMIT_NOFILE, (512, 512))";
        if(original.Length!=5083||EdaJobFiles.Hash(original)!=originalHash)throw EdaJobFiles.Error("ManagedSdkGuardianContract");
        string text=System.Text.Encoding.UTF8.GetString(original);
        int first=text.IndexOf(from,StringComparison.Ordinal);
        if(first<0||text.IndexOf(from,first+from.Length,StringComparison.Ordinal)>=0)throw EdaJobFiles.Error("ManagedSdkGuardianContract");
        byte[] derived=System.Text.Encoding.UTF8.GetBytes(text.Replace(from,to,StringComparison.Ordinal));
        if(derived.Length!=5085||EdaJobFiles.Hash(derived)!=managedHash)throw EdaJobFiles.Error("ManagedSdkGuardianContract");
        return derived;
    }

    internal static byte[] R1HdlGuardian(byte[] original)
    {
        const string from="'XDG_CONFIG_DIRS','PYTHONHOME','QT_PLUGIN_PATH','SSL_CERT_FILE','TERMINFO'}";
        const string to="'XDG_CONFIG_DIRS','PYTHONHOME','QT_PLUGIN_PATH','SSL_CERT_FILE','TERMINFO','CC','CLANG_MODULE_CACHE_PATH'}";
        if(original.Length!=5083||EdaJobFiles.Hash(original)!="3ff7a47d0d8288b4ae2794fdee35c3c9d1cf518cd6673e7a410dcf6620a135d6")throw EdaJobFiles.Error("R1HdlGuardianContract");
        string text=System.Text.Encoding.UTF8.GetString(original);int first=text.IndexOf(from,StringComparison.Ordinal);
        if(first<0||text.IndexOf(from,first+from.Length,StringComparison.Ordinal)>=0)throw EdaJobFiles.Error("R1HdlGuardianContract");
        byte[] derived=System.Text.Encoding.UTF8.GetBytes(text.Replace(from,to,StringComparison.Ordinal));
        if(derived.Length!=5114||EdaJobFiles.Hash(derived)!=R1HdlGuardianHash)throw EdaJobFiles.Error("R1HdlGuardianContract");return derived;
    }

    private static byte[] SolverGuardian(byte[] original)
    {
        const string from="'XDG_CONFIG_DIRS','PYTHONHOME','QT_PLUGIN_PATH','SSL_CERT_FILE','TERMINFO'}";
        const string to="'XDG_CONFIG_DIRS','PYTHONHOME','QT_PLUGIN_PATH','SSL_CERT_FILE','TERMINFO','SPICE_LIB_DIR','SPICE_SCRIPTS'}";
        if(original.Length!=5083||EdaJobFiles.Hash(original)!="3ff7a47d0d8288b4ae2794fdee35c3c9d1cf518cd6673e7a410dcf6620a135d6")
            throw EdaJobFiles.Error("SolverGuardianContract");
        string text=System.Text.Encoding.UTF8.GetString(original);
        byte[] derived=System.Text.Encoding.UTF8.GetBytes(text.Replace(from,to,StringComparison.Ordinal));
        if(derived.Length!=5115||EdaJobFiles.Hash(derived)!=SolverGuardianHash)throw EdaJobFiles.Error("SolverGuardianContract");
        return derived;
    }

    private static async Task<EdaJobProcessExit> RunCore(EdaJobOptions options,EdaLocalWorker worker,string control,string work,
        JsonElement limits,IReadOnlySet<string> allowed,CancellationToken user,bool appendTask,IReadOnlyDictionary<string,string>? environment,
        string? scratch,long scratchBytes,long executableMaxBytes,bool managedSdk512=false,
        int? aggregateOutputBytes=null,Action? checkOwnedWork=null,Action<bool,ReadOnlyMemory<byte>>? observeStream=null,
        bool r1HdlOwnedWork=false,bool solverOwnedWork=false)
    {
        if(!OperatingSystem.IsMacOS())throw EdaJobFiles.Error("HostUnqualified");
        var hostExecutable=r1HdlOwnedWork&&ReadOnlyHostExecutable.Selected(worker.Executable)?ReadOnlyHostExecutable.Capture(worker.Executable,user):null;
        foreach(var pair in new[]{(options.PythonExecutable,options.PythonHash),(worker.Executable,worker.ExecutableHash)})
            if((hostExecutable is not null&&pair.Item1==worker.Executable?hostExecutable.Sha256:appendTask?EdaJobFiles.Hash(EdaJobFiles.Read(pair.Item1,executableMaxBytes)):Ecp5JobRegistration.FileHash(pair.Item1,executableMaxBytes,user))!=pair.Item2)throw EdaJobFiles.Error("ExecutableChanged");
        foreach(var file in worker.TrustedFiles??new Dictionary<string,string>())
            if(EdaJobFiles.Hash(EdaJobFiles.Read(file.Key,1048576))!=file.Value)throw EdaJobFiles.Error("WorkerInputChanged");
        string guardian=Path.Combine(control,"guardian.py");
        using(var stream=typeof(EdaJobProcess).Assembly.GetManifestResourceStream("EdaJob.guardian.py")!)
        {
            using var bytes=new MemoryStream();stream.CopyTo(bytes);byte[] source=bytes.ToArray();
            EdaJobFiles.Atomic(guardian,solverOwnedWork?SolverGuardian(source):r1HdlOwnedWork?R1HdlGuardian(source):managedSdk512?ManagedSdkGuardian(source):source);
        }
        var command=new[]{worker.Executable}.Concat(worker.Arguments).Concat(appendTask?[Path.Combine(control,"task.json")]:Array.Empty<string>()).ToArray();
        Dictionary<string,string>? workerEnvironment=null;
        if(environment is not null)
        {
            string[] keys=["PATH","TMPDIR","TCL_LIBRARY","DOTNET_ROOT","DOTNET_CLI_HOME","DOTNET_CLI_TELEMETRY_OPTOUT","DOTNET_NOLOGO","DOTNET_EnableDiagnostics","XDG_CONFIG_HOME","XDG_CACHE_HOME","XDG_DATA_HOME","XDG_DATA_DIRS","XDG_CONFIG_DIRS","PYTHONHOME","QT_PLUGIN_PATH","SSL_CERT_FILE","TERMINFO"];
            if(environment.Count>24)throw EdaJobFiles.Error("WorkerEnvironment");workerEnvironment=new(StringComparer.Ordinal);
            foreach(var pair in environment)
            {
                bool selected = keys.Contains(pair.Key,StringComparer.Ordinal) ||
                    r1HdlOwnedWork && pair.Key is "CC" or "CLANG_MODULE_CACHE_PATH" ||
                    solverOwnedWork && pair.Key is "SPICE_LIB_DIR" or "SPICE_SCRIPTS";
                if(!selected||pair.Value is null||pair.Value.Length>8192||pair.Value.Any(char.IsControl)||!workerEnvironment.TryAdd(pair.Key,pair.Value))
                    throw EdaJobFiles.Error("WorkerEnvironment");
            }
        }
        if(appendTask)EdaJobFiles.Atomic(Path.Combine(control,"command.json"),JsonSerializer.SerializeToUtf8Bytes(new{command,limits}));
        else EdaJobFiles.Atomic(Path.Combine(control,"command.json"),JsonSerializer.SerializeToUtf8Bytes(new{command,limits,environment=workerEnvironment}));
        var start=new ProcessStartInfo(options.PythonExecutable){UseShellExecute=false,WorkingDirectory=work,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,CreateNoWindow=true,StandardInputEncoding=new System.Text.UTF8Encoding(false)};
        start.ArgumentList.Add(guardian);start.ArgumentList.Add(control);start.Environment.Clear();
        start.Environment["PATH"]="/usr/bin:/bin";start.Environment["LANG"]="C";start.Environment["LC_ALL"]="C";
        start.Environment["TMPDIR"]=work;start.Environment["PYTHONDONTWRITEBYTECODE"]="1";start.Environment["PYTHONNOUSERSITE"]="1";
        user.ThrowIfCancellationRequested();using var process=Process.Start(start)??throw EdaJobFiles.Error("ProcessStart");
        using var stop=CancellationTokenSource.CreateLinkedTokenSource(user);stop.CancelAfter(limits.GetProperty("wallTimeMs").GetInt32());
        string? failure=null;string? streamFailure=null;int? exit=null;long streamBytes=0;
        async Task<byte[]> Read(Stream stream,int cap,bool error)
        {
            using var data=new MemoryStream();byte[] buffer=new byte[8192];
            try{while(true){int n=await stream.ReadAsync(buffer,stop.Token);if(n==0)break;
                if(data.Length+n>cap||aggregateOutputBytes is int aggregate&&Interlocked.Add(ref streamBytes,n)>aggregate)
                {Interlocked.CompareExchange(ref streamFailure,"OutputLimit",null);stop.Cancel();break;}
                observeStream?.Invoke(error,buffer.AsMemory(0,n));data.Write(buffer,0,n);}}
            catch(OperationCanceledException)when(stop.IsCancellationRequested){}return data.ToArray();
        }
        var stdout=Read(process.StandardOutput.BaseStream,limits.GetProperty("stdoutBytes").GetInt32(),false);
        var stderr=Read(process.StandardError.BaseStream,limits.GetProperty("stderrBytes").GetInt32(),true);
        try
        {
            while(true)
            {
                stop.Token.ThrowIfCancellationRequested();
                if(!r1HdlOwnedWork)EdaJobFiles.Scan(work,allowed,limits.GetProperty("storageBytes").GetInt64(),false);
                if(scratch is not null)Ecp5JobScratch.Check(scratch,scratchBytes);
                checkOwnedWork?.Invoke();
                string status=Path.Combine(control,"exit.json");
                if(File.Exists(status))
                {
                    var d=JsonDocument.Parse(EdaJobFiles.Read(status,4096)).RootElement;
                    failure=d.GetProperty("code").GetString();exit=d.GetProperty("exitCode").ValueKind==JsonValueKind.Null?null:d.GetProperty("exitCode").GetInt32();break;
                }
                if(process.HasExited){failure="GuardianLost";break;}
                await Task.Delay(10,stop.Token);
            }
        }
        catch(OperationCanceledException)when(stop.IsCancellationRequested){failure??=user.IsCancellationRequested?"Cancelled":"WallLimit";}
        catch(EdaJobException e){failure=e.Code;}
        finally
        {
            // Closing our private pipe asks the live guardian to kill its session.
            // Never reopen a persisted PID or kill a group inferred after a crash.
            process.StandardInput.Close();
            using var confirm=new CancellationTokenSource(limits.GetProperty("terminateMs").GetInt32());
            try{await process.WaitForExitAsync(confirm.Token);await Task.WhenAll(stdout,stderr).WaitAsync(confirm.Token);}
            catch(OperationCanceledException){stop.Cancel();throw EdaJobFiles.Error("TerminationUnconfirmed");}
        }
        failure=streamFailure??failure??"GuardianLost";
        if(hostExecutable is not null&&!user.IsCancellationRequested&&ReadOnlyHostExecutable.Capture(worker.Executable,user)!=hostExecutable)throw EdaJobFiles.Error("R1HostExecutableChanged");
        if(failure=="Exited")failure=exit==0?"ProcessCompleted":"NonzeroExit";
        return new(failure,exit,await stdout,await stderr);
    }
}
