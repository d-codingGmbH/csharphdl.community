using System.Diagnostics;
using System.Text;

namespace CSharpHDL.Verilog.Tools;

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
        foreach(string argument in arguments)info.ArgumentList.Add(argument);info.Environment.Clear();info.Environment["PATH"]="/usr/bin:/bin";info.Environment["LANG"]="C";info.Environment["LC_ALL"]="C";string temporary=Path.Combine(work,"tool-tmp");Directory.CreateDirectory(temporary);info.Environment["TMPDIR"]=temporary;
        using var process=new Process{StartInfo=info};
        try{if(!process.Start())throw new ToolFailure("ProcessStart","Qualified tool did not start.",VerilogStatus.MissingTool);}
        catch(System.ComponentModel.Win32Exception){throw new ToolFailure("ProcessStart","Qualified executable is unavailable on this host.",VerilogStatus.MissingTool);}
        process.StandardInput.Close();int id=process.Id;long started=process.StartTime.ToUniversalTime().Ticks;
        async Task<byte[]> Read(Stream stream,int limit,bool isError)
        {
            using var data=new MemoryStream();var buffer=new byte[8192];
            try{while(true){int n=await stream.ReadAsync(buffer,stop.Token);if(n==0)break;if(n>limit-data.Length){failure=new("ToolOutput","Owned tool output exceeded its finite byte cap.",VerilogStatus.ResourceLimit);stop.Cancel();break;}onOutput?.Invoke(isError,new ReadOnlyMemory<byte>(buffer,0,n));data.Write(buffer,0,n);}}
            catch(OperationCanceledException)when(stop.IsCancellationRequested){}return data.ToArray();
        }
        var output=Read(process.StandardOutput.BaseStream,stdoutLimit,false);var error=Read(process.StandardError.BaseStream,stderrLimit,true);
        bool killed=false;
        void CheckWork()
        {
            long bytes=0;int entries=0;
            foreach(string path in Directory.EnumerateFiles(work,"*",SearchOption.AllDirectories))
            {
                stop.Token.ThrowIfCancellationRequested();long size;
                try{size=new FileInfo(path).Length;}catch(FileNotFoundException){continue;}catch(DirectoryNotFoundException){continue;}
                if(++entries>256||(bytes+=size)>workLimit){failure=new("ToolWorkdir","Owned tool work files exceeded their finite count/byte cap.",VerilogStatus.ResourceLimit);stop.Cancel();stop.Token.ThrowIfCancellationRequested();}
            }
        }
        try
        {
            onLaunched?.Invoke(process);onStarted?.Invoke(); // Trusted local qualification only; never a serialized callback.
            while(!process.HasExited)
            {
                stop.Token.ThrowIfCancellationRequested();CheckWork();
                await Task.Delay(10,stop.Token);
            }
            // Streams may remain active in a child even after the direct executable exits.
            await Task.WhenAll(output,error).WaitAsync(stop.Token);
            CheckWork();
        }
        catch(OperationCanceledException)when(stop.IsCancellationRequested)
        {
            if(!process.HasExited)
            {
                if(process.Id!=id||process.StartTime.ToUniversalTime().Ticks!=started)throw new ToolFailure("ProcessOwnership","Live owned process no longer matches its launch handle.",VerilogStatus.OwnershipMismatch);
                process.Kill(entireProcessTree:true);killed=true;
                using var confirm=new CancellationTokenSource(terminate);
                try{await process.WaitForExitAsync(confirm.Token);}catch(OperationCanceledException){throw new ToolFailure("TerminationUnconfirmed","Owned tool termination could not be confirmed.",VerilogStatus.Incomplete);}
            }
            await Task.WhenAll(output,error);
            if(failure is not null)throw failure;
            if(token.IsCancellationRequested)throw new OperationCanceledException(token);
            throw new ToolFailure("ToolDeadline","Owned external tool exceeded its finite deadline.",VerilogStatus.TimedOut);
        }
        finally
        {
            // An unexpected I/O/monitor exception must also stop the exact owned live process.
            if(!killed&&!process.HasExited){process.Kill(entireProcessTree:true);if(!process.WaitForExit(terminate))throw new ToolFailure("TerminationUnconfirmed","Owned tool termination could not be confirmed after monitor failure.",VerilogStatus.Incomplete);}
        }
        if(failure is not null)throw failure;
        try{return new(process.ExitCode,new UTF8Encoding(false,true).GetString(await output),new UTF8Encoding(false,true).GetString(await error));}
        catch(DecoderFallbackException){throw new ToolFailure("ToolEncoding","Owned tool emitted malformed UTF-8.",VerilogStatus.Incomplete);}
    }
}
