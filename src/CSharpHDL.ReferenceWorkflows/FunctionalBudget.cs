using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace CSharpHDL.ReferenceWorkflows;

internal sealed record FunctionalProcessSample(int Pid,long RssBytes);
internal sealed record FunctionalTaskClassification(long? RssBytes,bool SkipTerminalWithoutRss);
internal sealed record FunctionalBudgetMeasurement(int MaximumProcesses,long MaximumProcessRssBytes,int PollMilliseconds,
    int PeakObservedProcesses,long PeakObservedProcessRssBytes,long Observations,string? ErrorCode,string? Error,
    bool MonitorStopped,string Method,string TerminationAuthority,long SkippedZombies,long ConfirmedDisappearances,
    long DiagnosticRowsOmitted,IReadOnlyList<FunctionalLifecycleDiagnostic> LifecycleDiagnostics);
internal sealed record FunctionalLifecycleDiagnostic(int Pid,string Operation,int ReturnedBytes,int Errno,int? BeforeStatus,int? AfterStatus,uint? Flags,long? RssBytes,string Outcome);

/// <summary>R1-only observation of the host and its current transitive children.
/// Cancellation delegates termination to the owned command runner. No PID is killed here.</summary>
internal sealed class FunctionalBudget:IDisposable
{
    internal const int MaximumProcesses=16,PollMilliseconds=20;
    internal const long MaximumProcessRssBytes=2147483648;
    private readonly CancellationTokenSource operation;
    private readonly ManualResetEventSlim stop=new(false);
    private readonly object gate=new();
    private Thread? thread;private bool stopped,disposed;
    private int peakProcesses;private long peakRss,observations;
    private string? code,error;
    private long zombies,disappearances,diagnosticsOmitted;
    private readonly List<FunctionalLifecycleDiagnostic> diagnostics=new(32);
    private sealed record Bsd(int Status,uint Flags,ulong StartSeconds,ulong StartMicroseconds);

    [DllImport("/usr/lib/libproc.dylib",SetLastError=true)]
    private static extern int proc_listpids(uint type,uint typeinfo,[Out]int[] buffer,int buffersize);

    [DllImport("/usr/lib/libproc.dylib",SetLastError=true)]
    private static extern int proc_pidinfo(int pid,int flavor,ulong arg,[Out]byte[] buffer,int buffersize);

    internal FunctionalBudget(CancellationTokenSource operation)=>this.operation=operation;
    internal void Start()
    {
        if(!OperatingSystem.IsMacOS()||RuntimeInformation.ProcessArchitecture!=Architecture.Arm64||!BitConverter.IsLittleEndian)
            Fail("FunctionalProcessObservation","The fixed resource observer requires the selected macOS arm64 host.");
        if(code is null)Poll();ThrowIfFailed();
        thread=new Thread(()=>
        {
            while(!stop.Wait(PollMilliseconds))
            {Poll();lock(gate)if(code is not null)break;}
        }){IsBackground=true,Name="CSharpHDL.ReferenceWorkflows.FunctionalBudget"};
        thread.Start();
    }
    internal FunctionalBudgetMeasurement Measurement
    {
        get{lock(gate)return new(MaximumProcesses,MaximumProcessRssBytes,PollMilliseconds,peakProcesses,peakRss,observations,
            code,error,stopped,"DarwinProcPpidBfs_Bsd136Status4Start120And128_Task96Rss8_BeforeTaskAfter_Sampled",
            "None_OnlyLinkedCancellation_OwnedCommandGuardianConfirmsTermination",zombies,disappearances,diagnosticsOmitted,Array.AsReadOnly(diagnostics.ToArray()));}
    }
    internal void ThrowIfFailed()
    {lock(gate)if(code is not null)throw Functional.Error(code,error??"R1 resource observation failed.");}
    private void Fail(string failure,string message)
    {
        lock(gate){code??=failure;error??=message;}
        try{operation.Cancel();}
        catch(Exception callbackError){lock(gate)error=(error??"Resource observation failed.")+" Linked cancellation callback failed: "+callbackError.GetType().Name+".";}
    }
    private void Record(int pid,string operation,int returned,int nativeError,Bsd? before,Bsd? after,long? rss,string outcome)
    {
        lock(gate)
        {
            if(diagnostics.Count==32){diagnostics.RemoveAt(0);diagnosticsOmitted++;}
            diagnostics.Add(new(pid,operation,returned,nativeError,before?.Status,after?.Status,after?.Flags??before?.Flags,rss,outcome));
        }
    }
    private Bsd? ReadBsd(int pid,string operation)
    {
        // Pinned arm64 Darwin proc_bsdinfo:136 bytes, status@4, pid@12,
        // flags@0, start_tvsec@120/start_tvusec@128. A task ESRCH alone
        // is NOT proof that the process disappeared; only this BSD lookup is.
        var bytes=new byte[136];Marshal.SetLastPInvokeError(0);
        int got=proc_pidinfo(pid,3,0,bytes,136),nativeError=Marshal.GetLastPInvokeError();
        if(got==0&&nativeError==3){Record(pid,operation,got,nativeError,null,null,null,"ConfirmedBsdDisappearance");return null;}
        if(got!=136)
        {
            Record(pid,operation,got,nativeError,null,null,null,"IncompleteBsdObservation");
            throw Functional.Error("FunctionalProcessObservation",$"BSD observation unavailable pid={pid} bytes={got} errno={nativeError}.");
        }
        int status=checked((int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4,4)));
        uint actual=BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(12,4));
        var result=new Bsd(status,BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(0,4)),
            BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(120,8)),BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(128,8)));
        if(actual!=(uint)pid||status is<1 or>5||result.StartMicroseconds>=1000000)
        {
            Record(pid,operation,got,nativeError,result,result,null,"InvalidBsdIdentityOrState");
            throw Functional.Error("FunctionalProcessObservation",$"BSD identity/state mismatch pid={pid} actual={actual} status={status}.");
        }
        return result;
    }
    private bool Terminal(int pid,int host,Bsd? state,string operation)
    {
        if(state is not null&&state.Status!=5)return false; // sys/proc.h:SZOMB=5.
        if(pid==host)throw Functional.Error("FunctionalProcessObservation","The current host BSD observation must remain live.");
        lock(gate){if(state is null)disappearances++;else zombies++;}
        if(state is not null)Record(pid,operation,136,0,state,state,null,"ConfirmedZombie");
        return true;
    }
    private bool Observe(int pid,int host,out long rss)
    {
        rss=0;
        // At most two1ms confirmations allow a process transitioning through
        // exit to become authoritatively SZOMB/ESRCH. A still-live zero/denied
        // task remains a failure; INEXIT alone is never an excuse to skip it.
        for(int attempt=0;attempt<3;attempt++)
        {
            var before=ReadBsd(pid,"bsd-before");if(Terminal(pid,host,before,"before-task"))return false;
            var task=new byte[96];Marshal.SetLastPInvokeError(0);
            int got=proc_pidinfo(pid,4,0,task,96),nativeError=Marshal.GetLastPInvokeError();
            ulong value=got==96?BinaryPrimitives.ReadUInt64LittleEndian(task.AsSpan(8,8)):0;
            Bsd? after=null;FunctionalTaskClassification classification;
            try{after=ReadBsd(pid,"bsd-after");}
            finally
            {
                // Account an authoritative positive task sample even when the
                // subsequent BSD lookup exits, disappears or itself fails.
                classification=ClassifyTaskObservation(before!.Status,got,value,after?.Status,positive=>
                {
                    lock(gate)peakRss=Math.Max(peakRss,positive);
                    if(positive>MaximumProcessRssBytes||after is null||after.Status==5)
                        Record(pid,"task-resource",got,nativeError,before,after,positive,"PositiveRssChargedBeforeTerminalDecision");
                });
            }
            if(after is not null&&(before!.StartSeconds!=after.StartSeconds||before.StartMicroseconds!=after.StartMicroseconds))
            {
                Record(pid,"task",got,nativeError,before,after,null,"ProcessIdentityChanged");
                throw Functional.Error("FunctionalProcessObservation",$"The sampled PID identity changed pid={pid}.");
            }
            if(after is null||after.Status==5)
            {
                Record(pid,"task-lifecycle",got,nativeError,before,after,value<=long.MaxValue?(long)value:null,"TaskEndedDuringObservation");
                _=Terminal(pid,host,after,"after-task");
                if(classification.SkipTerminalWithoutRss)return false;
                // A positive task sample is still an observed resource charge,
                // even though no later task/children remain to observe.
                rss=classification.RssBytes!.Value;return true;
            }
            if(classification.RssBytes is{ } positiveRss)
            {
                rss=positiveRss;
                lock(gate)if(observations==0&&pid==host)Record(pid,"task",got,nativeError,before,after,rss,"ObservedLiveHost");
                return true;
            }
            Record(pid,"task",got,nativeError,before,after,value<=long.MaxValue?(long)value:null,"LiveTaskIncomplete_Confirmation"+attempt);
            if(attempt<2&&(got==96&&value==0||got==0&&nativeError==3)){Thread.Sleep(1);continue;}
            throw Functional.Error("FunctionalProcessObservation",$"Live task observation unavailable pid={pid} before={before.Status} after={after.Status} flags={after.Flags} bytes={got} errno={nativeError} rss={value}.");
        }
        throw Functional.Error("FunctionalProcessObservation","Bounded native lifecycle confirmation was exhausted.");
    }
    internal static FunctionalTaskClassification ClassifyTaskObservation(int beforeStatus,int taskBytes,ulong residentBytes,
        int? afterStatus,Action<long> recordPeak)
    {
        if(beforeStatus is<1 or>4)throw Functional.Error("FunctionalProcessObservation","The task sample requires an authoritative live before-state.");
        long? positive=null;
        if(taskBytes==96&&residentBytes>0)
        {
            if(residentBytes>long.MaxValue)throw Functional.Error("FunctionalProcessObservation","The native UInt64 resident-byte value is out of range.");
            positive=(long)residentBytes;recordPeak(positive.Value);
            if(positive.Value>MaximumProcessRssBytes)throw Functional.Error("FunctionalMemoryLimit","An observed host/descendant process exceeds2GiB RSS, including a task which subsequently ended.");
        }
        if(afterStatus is not null&&(afterStatus is<1 or>5))throw Functional.Error("FunctionalProcessObservation","The native after-state is invalid.");
        return new(positive,(afterStatus is null or 5)&&positive is null);
    }
    private void Poll()
    {
        try
        {
            var samples=new List<FunctionalProcessSample>(MaximumProcesses);
            var pending=new Queue<int>(MaximumProcesses);var seen=new HashSet<int>();
            int host=Environment.ProcessId;pending.Enqueue(host);seen.Add(host);
            while(pending.Count!=0)
            {
                int pid=pending.Dequeue();if(!Observe(pid,host,out long rss))continue;
                lock(gate){peakRss=Math.Max(peakRss,rss);peakProcesses=Math.Max(peakProcesses,seen.Count);}
                samples.Add(new(pid,rss));ValidateMeasurements(samples);
                // PROC_PPID_ONLY=6 returns BYTES. Seventeen slots detect an
                // over-cap or truncated native list without an unbounded copy.
                var children=new int[17];Marshal.SetLastPInvokeError(0);
                int bytes=proc_listpids(6,(uint)pid,children,68),nativeError=Marshal.GetLastPInvokeError();
                if(bytes<0||bytes>68||bytes%sizeof(int)!=0||bytes==0&&nativeError!=0)
                {
                    var after=ReadBsd(pid,"bsd-after-child-list");
                    if(Terminal(pid,host,after,"after-child-list"))continue;
                    Record(pid,"children",bytes,nativeError,after,after,rss,"IncompleteLiveChildInventory");
                    throw Functional.Error("FunctionalProcessObservation",$"Live child inventory unavailable pid={pid} bytes={bytes} errno={nativeError} status={after!.Status}.");
                }
                if(bytes==68)
                {lock(gate)peakProcesses=Math.Max(peakProcesses,17);throw Functional.Error("FunctionalProcessLimit","The native child list reached the overflow sentinel.");}
                for(int i=0;i<bytes/sizeof(int);i++)
                {
                    int child=children[i];
                    if(child<=0||!seen.Add(child))throw Functional.Error("FunctionalProcessObservation","The native child inventory had an invalid or repeated process identity.");
                    lock(gate)peakProcesses=Math.Max(peakProcesses,seen.Count);
                    if(seen.Count>MaximumProcesses)throw Functional.Error("FunctionalProcessLimit","The observed host/descendant process inventory exceeds16.");
                    pending.Enqueue(child);
                }
            }
            ValidateMeasurements(samples);lock(gate)observations++;
        }
        catch(FunctionalException failure){Fail(failure.Code,failure.Message);}
        catch(Exception failure){Fail("FunctionalProcessObservation","Resource observation failed: "+failure.GetType().Name+".");}
    }
    internal static void ValidateMeasurements(IEnumerable<FunctionalProcessSample> samples)
    {
        var seen=new HashSet<int>();int count=0;
        foreach(var sample in samples)
        {
            if(++count>MaximumProcesses)throw Functional.Error("FunctionalProcessLimit","The host/descendant process inventory exceeds16.");
            if(sample is null||sample.Pid<=0||sample.RssBytes<=0||!seen.Add(sample.Pid))
                throw Functional.Error("FunctionalProcessObservation","A process/RSS observation is missing, invalid or duplicated.");
            if(sample.RssBytes>MaximumProcessRssBytes)throw Functional.Error("FunctionalMemoryLimit","An observed host/descendant process exceeds2GiB RSS.");
        }
        if(count==0)throw Functional.Error("FunctionalProcessObservation","The current host observation is missing.");
    }
    internal void Finish()
    {
        if(stopped){ThrowIfFailed();return;}
        stop.Set();
        if(thread is not null&&!thread.Join(1000))Fail("FunctionalProcessObservation","The resource monitor did not stop within its finite join bound.");
        // A final synchronous observation covers the source/tool/raw checks at
        // the publication boundary. The monitor never asserts session cleanup.
        Poll();lock(gate)stopped=true;ThrowIfFailed();
    }
    public void Dispose()
    {
        if(disposed)return;disposed=true;stop.Set();
        if(thread is not null&&thread.IsAlive&&!thread.Join(1000))Fail("FunctionalProcessObservation","The resource monitor did not stop within its finite join bound.");
        lock(gate)stopped=true;
        // Do not dispose a wait handle while a failed-to-join observer may still
        // be using it. Such a failure cannot publish a successful result.
        if(thread is null||!thread.IsAlive)stop.Dispose();
    }
}
