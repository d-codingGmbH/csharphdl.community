using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace CSharpHDL.Vhdl.Tools;

internal sealed record ToolProcessResult(int ExitCode,string Output,string Error);
internal delegate ToolProcessResult OwnedProcessRunner(string executable,IEnumerable<string> arguments,string work,int timeout,int stdoutLimit,int stderrLimit,int workLimit,int terminate,CancellationToken token,Action<bool,ReadOnlyMemory<byte>>? onOutput);

/// <summary>Only a live process handle created here may be terminated. No persisted PID lookup or shell.</summary>
internal static class OwnedToolProcess
{
    internal static ToolProcessResult Run(string executable,IEnumerable<string> arguments,string work,int timeout,int stdoutLimit,int stderrLimit,int workLimit,int terminate,CancellationToken token,Action? onStarted=null,Action<Process>? onLaunched=null,Action<bool,ReadOnlyMemory<byte>>? onOutput=null,OwnedProcessRunner? r1Runner=null)
        => r1Runner is not null?r1Runner(executable,arguments,work,timeout,stdoutLimit,stderrLimit,workLimit,terminate,token,onOutput):RunAsync(executable,arguments,work,timeout,stdoutLimit,stderrLimit,workLimit,terminate,token,onStarted,onLaunched,onOutput).GetAwaiter().GetResult();
    private static async Task<ToolProcessResult> RunAsync(string executable,IEnumerable<string> arguments,string work,int timeout,int stdoutLimit,int stderrLimit,int workLimit,int terminate,CancellationToken token,Action? onStarted,Action<Process>? onLaunched,Action<bool,ReadOnlyMemory<byte>>? onOutput)
    {
        token.ThrowIfCancellationRequested();using var stop=CancellationTokenSource.CreateLinkedTokenSource(token);stop.CancelAfter(timeout);ToolFailure? failure=null;
        var info=new ProcessStartInfo(executable){UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=work,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true};
        foreach(string argument in arguments)info.ArgumentList.Add(argument);info.Environment.Clear();info.Environment["PATH"]="/usr/bin:/bin";info.Environment["LANG"]="C";info.Environment["LC_ALL"]="C";string temporary=Path.Combine(work,"tool-tmp");Directory.CreateDirectory(temporary);info.Environment["TMPDIR"]=temporary;info.Environment["CC"]="/usr/bin/cc";info.Environment["CLANG_MODULE_CACHE_PATH"]=Path.Combine(temporary,"module-cache");
        using var process=new Process{StartInfo=info};
        try{if(!process.Start())throw new ToolFailure("ProcessStart","Qualified tool did not start.",VhdlStatus.MissingTool);}
        catch(Win32Exception){throw new ToolFailure("ProcessStart","Qualified executable is unavailable on this host.",VhdlStatus.MissingTool);}
        int id = process.Id;
        long? started = null;
        async Task<byte[]> Read(Stream stream,int limit,bool isError)
        {
            using var data=new MemoryStream();var buffer=new byte[8192];
            try{while(true){int n=await stream.ReadAsync(buffer,stop.Token);if(n==0)break;if(n>limit-data.Length){failure=new("ToolOutput","Owned tool output exceeded its finite byte cap.",VhdlStatus.ResourceLimit);stop.Cancel();break;}onOutput?.Invoke(isError,new ReadOnlyMemory<byte>(buffer,0,n));data.Write(buffer,0,n);}}
            catch(OperationCanceledException)when(stop.IsCancellationRequested){}return data.ToArray();
        }
        var output=Read(process.StandardOutput.BaseStream,stdoutLimit,false);var error=Read(process.StandardError.BaseStream,stderrLimit,true);
        bool cleanupAttempted = false;
        async Task StopOwnedProcess(CancellationToken confirm)
        {
            if (process.HasExited)
                return;
            if (started is not null)
            {
                long? current = ReadStartTicks(process);
                if (current is null)
                    return;
                if (process.Id != id || current != started)
                    throw new ToolFailure("ProcessOwnership","Live owned process no longer matches its launch handle.",VhdlStatus.OwnershipMismatch);
                try
                {
                    process.Kill(entireProcessTree:true);
                }
                catch (InvalidOperationException) when (process.HasExited)
                {
                    return;
                }
            }
            // Without a launch identity, only wait on the original child handle.
            await process.WaitForExitAsync(confirm);
        }
        IEnumerable<string> Files(string directory,int depth)
        {
            OwnedToolWorkspace.RejectLinks(directory);if(depth>16)throw new ToolFailure("ToolDepth","Owned tool directory depth exceeded.",VhdlStatus.ResourceLimit);
            foreach(var path in Directory.EnumerateFileSystemEntries(directory)){OwnedToolWorkspace.RejectLinks(path);if(Directory.Exists(path)){foreach(var nested in Files(path,depth+1))yield return nested;}else yield return path;}
        }
        void CheckWork()
        {
            long bytes=0;int entries=0;
            foreach(string path in Files(work,0))
            {
                stop.Token.ThrowIfCancellationRequested();long size;
                try{size=new FileInfo(path).Length;}catch(FileNotFoundException){continue;}catch(DirectoryNotFoundException){continue;}
                if(++entries>1024||(bytes+=size)>workLimit){failure=new("ToolWorkdir","Owned tool work files exceeded their finite count/byte cap.",VhdlStatus.ResourceLimit);stop.Cancel();stop.Token.ThrowIfCancellationRequested();}
            }
        }
        async Task ObserveUntilExit()
        {
            while (!process.HasExited)
            {
                stop.Token.ThrowIfCancellationRequested();
                CheckWork();
                await Task.Delay(10, stop.Token);
            }
        }
        try
        {
            process.StandardInput.Close();
            try
            {
                started = ReadStartTicks(process);
            }
            catch (Win32Exception) when (OperatingSystem.IsMacOS())
            {
                // macOS may stop exposing start metadata before the child wait state sees exit.
                await ObserveUntilExit();
            }
            onLaunched?.Invoke(process);onStarted?.Invoke(); // Trusted local qualification only; never a serialized callback.
            await ObserveUntilExit();
            // Streams may remain active in a child even after the direct executable exits.
            await Task.WhenAll(output,error).WaitAsync(stop.Token);
            CheckWork();
            stop.Token.ThrowIfCancellationRequested();
        }
        catch(OperationCanceledException)when(stop.IsCancellationRequested)
        {
            cleanupAttempted = true;
            using var confirm = new CancellationTokenSource(terminate);
            try
            {
                await StopOwnedProcess(confirm.Token);
                await Task.WhenAll(output,error).WaitAsync(confirm.Token);
            }
            catch (OperationCanceledException) when (confirm.IsCancellationRequested)
            {
                throw new ToolFailure("TerminationUnconfirmed","Owned tool exit or redirected stream closure could not be confirmed.",VhdlStatus.Incomplete);
            }
            if(failure is not null)throw failure;
            if(token.IsCancellationRequested)throw new OperationCanceledException(token);
            throw new ToolFailure("ToolDeadline","Owned external tool exceeded its finite deadline.",VhdlStatus.TimedOut);
        }
        finally
        {
            // An unexpected I/O/monitor exception must also stop the exact owned live process.
            if (!cleanupAttempted && !process.HasExited)
            {
                using var confirm = new CancellationTokenSource(terminate);
                try
                {
                    await StopOwnedProcess(confirm.Token);
                }
                catch (OperationCanceledException) when (confirm.IsCancellationRequested)
                {
                    throw new ToolFailure("TerminationUnconfirmed","Owned tool termination could not be confirmed after monitor failure.",VhdlStatus.Incomplete);
                }
            }
        }
        if(failure is not null)throw failure;
        try{return new(process.ExitCode,new UTF8Encoding(false,true).GetString(await output),new UTF8Encoding(false,true).GetString(await error));}
        catch(DecoderFallbackException){throw new ToolFailure("ToolEncoding","Owned tool emitted malformed UTF-8.",VhdlStatus.Incomplete);}
    }

    private static long? ReadStartTicks(Process process)
    {
        try
        {
            return process.StartTime.ToUniversalTime().Ticks;
        }
        catch (InvalidOperationException) when (process.HasExited)
        {
            // A confirmed exit leaves the original redirected streams and exit code available.
            return null;
        }
        catch (Win32Exception) when (OperatingSystem.IsMacOS() && process.HasExited)
        {
            return null;
        }
    }
}
