using CSharpHDL.Model;

namespace CSharpHDL.Runtime;

/// <summary>Explicit finite binary-clock stream; smaller horizons are prefixes, not a complete reference proof.</summary>
public sealed class FixedClockStreamOptions
{
    public const string ProfileId = "m13-fixed-clock-stream-v1";
    public const int MaximumRisingEdges = 277761;
    public const int MaximumEpisodeObservations = 64;
    public const ulong HalfPeriodFemtoseconds = 20000000;

    public FixedClockStreamOptions(int risingEdges = MaximumRisingEdges)
    {
        if(risingEdges is <1 or >MaximumRisingEdges)
            throw new RuntimeException(RuntimeFailure.InvalidOptions,"Fixed-clock rising-edge horizon is outside its explicit finite profile.");
        RisingEdges=risingEdges;
    }
    public int RisingEdges { get; }
    public int RequiredHalfTransitions => 2*RisingEdges;
    public RuntimeTime LastFallingTime => new((UInt128)RequiredHalfTransitions*HalfPeriodFemtoseconds);
}

/// <summary>Atomic immutable result. LatestEpisode never represents the discarded earlier phase history.</summary>
public sealed class FixedClockStreamResult
{
    internal FixedClockStreamResult(RuntimeModelIdentity identity,FixedClockStreamOptions options,RuntimeSessionState state,
        RuntimeTime time,RuntimePhase? phase,int halfTransitions,int risingEdges,long work,
        IReadOnlyList<RuntimeObservation> episode,RuntimeDiagnostic? failure)
    {Identity=identity;Options=options;State=state;Time=time;Phase=phase;HalfTransitionsCompleted=halfTransitions;RisingEdgesCompleted=risingEdges;Work=work;LatestEpisode=episode;Failure=failure;}
    public string ProfileId => FixedClockStreamOptions.ProfileId;
    public RuntimeModelIdentity Identity { get; }
    public FixedClockStreamOptions Options { get; }
    public RuntimeSessionState State { get; }
    public RuntimeTime Time { get; }
    public RuntimePhase? Phase { get; }
    public int HalfTransitionsCompleted { get; }
    public int RisingEdgesCompleted { get; }
    public long Work { get; }
    public IReadOnlyList<RuntimeObservation> LatestEpisode { get; }
    public RuntimeObservation? Latest => LatestEpisode.Count==0?null:LatestEpisode[^1];
    public RuntimeDiagnostic? Failure { get; }
    public bool AllHistoryRetained => false;
    public bool IsTerminal => State is RuntimeSessionState.Completed or RuntimeSessionState.Failed or RuntimeSessionState.Canceled or RuntimeSessionState.Disposed;
    public bool IsSuccessful => State==RuntimeSessionState.Completed&&Failure is null&&
        HalfTransitionsCompleted==Options.RequiredHalfTransitions&&RisingEdgesCompleted==Options.RisingEdges;
}

public sealed partial class LoadedModel
{
    /// <summary>Explicit opt-in. Does not create a RuntimeSession, enqueue events or change the admitted plan's limits.</summary>
    public FixedClockStream CreateFixedClockStream(FixedClockStreamOptions options,CancellationToken cancellationToken=default)
        => new(this,options,cancellationToken);
}

/// <summary>One continuous value bank and cumulative work counter, with bounded latest-episode phase capture.
/// Callers may consume returned immutable episodes before Step replaces the retained episode. There is no replay/resume or state injection.</summary>
public sealed class FixedClockStream:IDisposable
{
    private readonly RuntimeStorage bank;
    private readonly RuntimeWork work;
    private readonly RuntimeCapture capture;
    private readonly IReadOnlyList<IrProcess> clocked;
    private readonly string clockId;
    private readonly RuntimeValue low,high;
    private IReadOnlyList<RuntimeObservation> episode=Array.AsReadOnly(Array.Empty<RuntimeObservation>());
    private int busy,state=(int)RuntimeSessionState.New,halfTransitions,risingEdges;
    private RuntimeDiagnostic? failure;
    private sealed record Position(RuntimeTime Time,RuntimePhase? Phase);
    private Position position=new(new RuntimeTime(0),null);

    internal FixedClockStream(LoadedModel original,FixedClockStreamOptions options,CancellationToken token)
        : this(original,options,token,null) { }

    internal FixedClockStream(LoadedModel original,FixedClockStreamOptions options,CancellationToken token,
        IRuntimeWaveEvaluator? waveEvaluator)
    {
        ArgumentNullException.ThrowIfNull(original);ArgumentNullException.ThrowIfNull(options);
        if (original.Model.AsyncResets is not null)
            throw new RuntimeException(new RuntimeDiagnostic(RuntimeFailure.InvalidModel,
                "The asynchronous reset profile requires an explicit input event session.", code: "UnsupportedAsyncResetFixedClock", modelId: original.ModelId));
        if (ResolvedLogicRuntime.ClockProfile(original.Model.Profile))
            throw new RuntimeException(RuntimeFailure.InvalidModel, "The M30 domain profile requires explicit input events; fixed-clock streaming is unsupported.");
        RuntimeValues.CheckCancellation(token);Options=options;
        var external=original.Bindings.Values.Where(b=>b.OwnerKind==RuntimeOwnerKind.ExternalInput).ToArray();
        IrStorage? clock=original.ClockId is { } id&&original.Bindings.TryGetValue(id,out var binding)?binding.Storage:null;
        var inputOrigin=clock?.Source??external.FirstOrDefault()?.Storage.Source??original.Model.Instances.FirstOrDefault(i=>i.Instance==original.Model.Root)?.Source;
        if(clock is null||external.Length!=1||external[0].CanonicalId!=original.ClockId||clock.Type.Width!=1||clock.Type.Domain!=IrDomain.Logic4||clock.Type.Signed)
            throw new RuntimeException(new RuntimeDiagnostic(RuntimeFailure.InvalidModel,
                "Fixed-clock streaming requires exactly one externally owned scalar Logic4 root clock.",
                sources:inputOrigin is null?[]:[inputOrigin],instance:original.Model.Root,modelId:original.ModelId,elementId:clock?.Id,code:"FixedClockInput"));
        if(original.Limits.DeltaBudget>32||original.Limits.MaxWork>2000000000)
            throw new RuntimeException(RuntimeFailure.InvalidOptions,"Fixed-clock streaming permits at most 32 settling rounds and two billion cumulative work units.");
        // Only capture retention is tightened. The caller's admitted model and every original limit remain unchanged.
        var l=original.Limits;
        var limits=new RuntimeLimits(maxWidth:l.MaxWidth,maxModelElements:l.MaxModelElements,maxDepth:l.MaxDepth,maxCanonicalChars:l.MaxCanonicalChars,
            maxStoredBits:l.MaxStoredBits,maxEvents:l.MaxEvents,maxTimestamps:l.MaxTimestamps,maxObservations:Math.Min(l.MaxObservations,FixedClockStreamOptions.MaximumEpisodeObservations),
            maxObservationBits:l.MaxObservationBits,maxWork:l.MaxWork,deltaBudget:l.DeltaBudget,maxDiagnostics:l.MaxDiagnostics,maxQueuedBits:l.MaxQueuedBits,
            maxEventIdChars:l.MaxEventIdChars,maxDiagnosticChars:l.MaxDiagnosticChars);
        Model=new LoadedModel(original.Model,original.ContentHash,limits,original.SourceMode,original.Bindings,original.Expressions,original.ClockId);
        clockId=clock.Id;low=new(clock.Type,"0",limits,token);high=new(clock.Type,"1",limits,token);
        work=new RuntimeWork(limits);bank=new RuntimeStorage(Model,new Dictionary<string,RuntimeValue>(StringComparer.Ordinal){{clockId,low}},token,waveEvaluator);
        foreach(var value in bank.Values.Values)work.Charge(value.Type.Width,token);
        bank.ChargeMemoryInitialization(work,token);
        capture=new RuntimeCapture(Model);
        var selected=new List<IrProcess>();
        foreach(var p in Model.Model.Processes){work.Charge(1,token);if(p.Kind==IrProcessKind.Clocked)selected.Add(p);}
        clocked=Array.AsReadOnly(selected.OrderBy(p=>p.Id,StringComparer.Ordinal).ToArray());
    }
    public string ProfileId => FixedClockStreamOptions.ProfileId;
    public LoadedModel Model { get; }
    public FixedClockStreamOptions Options { get; }
    public RuntimeSessionState State => (RuntimeSessionState)Volatile.Read(ref state);
    public RuntimeTime CurrentTime => Volatile.Read(ref position).Time;
    public RuntimePhase? Phase => Volatile.Read(ref position).Phase;
    public RuntimeDiagnostic? Failure => Volatile.Read(ref failure);
    public IReadOnlyList<RuntimeObservation> LatestEpisode { get {Enter();try{return episode;}finally{Exit();}} }
    public RuntimeObservation? Latest { get {Enter();try{return episode.Count==0?null:episode[^1];}finally{Exit();}} }

    public IReadOnlyList<RuntimeObservation> Start(CancellationToken cancellationToken=default)
    {
        Enter();try
        {
            Require(RuntimeSessionState.New);SetState(RuntimeSessionState.Running);At(new RuntimeTime(0),RuntimePhase.Propagate);
            try
            {
                RuntimeSettler.Start(bank,work,capture,cancellationToken);episode=capture.CompleteSince(0,work,cancellationToken);
                At(new RuntimeTime(0),RuntimePhase.StartupSettled);SetState(RuntimeSessionState.Ready);return episode;
            }
            catch(RuntimeException error){throw Terminal(error,new RuntimeTime(0));}
            catch(Exception){throw Terminal(Internal(),new RuntimeTime(0));}
        }
        finally{Exit();}
    }

    public IReadOnlyList<RuntimeObservation> Step(CancellationToken cancellationToken=default)
    {
        Enter();try
        {
            Require(RuntimeSessionState.Ready);
            if(halfTransitions>=Options.RequiredHalfTransitions)throw Error(RuntimeFailure.InvalidPhase,"The exact clock horizon is exhausted; Complete must be explicit.");
            var time=new RuntimeTime((UInt128)(halfTransitions+1)*FixedClockStreamOptions.HalfPeriodFemtoseconds);
            capture.Clear();SetState(RuntimeSessionState.Running);At(time,RuntimePhase.Before);
            RuntimeBank? edgeCheckpoint=null;int checkpointFrames=0;
            try
            {
                capture.Record(bank,time,0,RuntimePhase.Before,work,cancellationToken);
                bool rising=(halfTransitions&1)==0;char previous=bank.Read(clockId).Bits[0];
                if(previous!=(rising?'0':'1'))throw Error(RuntimeFailure.InvalidPhase,"Fixed-clock bank no longer has the required alternating clock history.");
                At(time,RuntimePhase.Stimulus);
                var prepared=bank.PrepareInputs([new RuntimeInputEvent("fixed-clock-transition",time,clockId,rising?high:low)],work,cancellationToken);
                bank.PublishInputs(prepared);capture.Record(bank,time,0,RuntimePhase.Stimulus,work,cancellationToken);
                At(time,RuntimePhase.IntakeSettle);var intake=RuntimeSettler.Run(bank,time,0,RuntimePhase.IntakeSettle,work,capture,cancellationToken);
                int delta=intake.AbsoluteDelta;
                At(time,RuntimePhase.PreCommit);capture.Record(bank,time,delta,RuntimePhase.PreCommit,work,cancellationToken);
                if((IrProfile.IsM16(Model.Model.Profile) || IrProfile.IsM17(Model.Model.Profile))){edgeCheckpoint=bank.SaveBank();checkpointFrames=capture.Count;}
                At(time,RuntimePhase.Evaluate);capture.Record(bank,time,delta,RuntimePhase.Evaluate,work,cancellationToken);
                if(previous=='0'&&prepared.Clock=='1')
                {
                    var wave=bank.PrepareClocked(clocked,work,cancellationToken);
                    At(time,RuntimePhase.Commit);bank.CommitClocked(wave,work,cancellationToken);
                }
                At(time,RuntimePhase.Commit);capture.Record(bank,time,delta,RuntimePhase.Commit,work,cancellationToken);
                At(time,RuntimePhase.Propagate);var propagated=RuntimeSettler.Run(bank,time,delta,RuntimePhase.Propagate,work,capture,cancellationToken);
                At(time,RuntimePhase.Settled);capture.Record(bank,time,propagated.AbsoluteDelta,RuntimePhase.Settled,work,cancellationToken);
                episode=capture.CompleteSince(0,work,cancellationToken);halfTransitions++;if(rising)risingEdges++;
                bank.ReleaseCheckpoint();SetState(RuntimeSessionState.Ready);return episode;
            }
            catch(RuntimeException error)
            {if(edgeCheckpoint is not null){bank.RestoreBank(edgeCheckpoint);capture.RemoveSince(checkpointFrames);}throw Terminal(error,time);}
            catch(Exception)
            {if(edgeCheckpoint is not null){bank.RestoreBank(edgeCheckpoint);capture.RemoveSince(checkpointFrames);}throw Terminal(Internal(),time);}
        }
        finally{Exit();}
    }
    public RuntimeValue ReadMemoryWord(string memoryId,int address,CancellationToken cancellationToken=default)
    {Enter();try{return bank.ReadMemoryWord(memoryId,address,cancellationToken);}finally{Exit();}}

    public void Complete()
    {
        Enter();try
        {
            Require(RuntimeSessionState.Ready);
            if(halfTransitions!=Options.RequiredHalfTransitions||risingEdges!=Options.RisingEdges)
                throw Error(RuntimeFailure.InvalidPhase,"Incomplete clock horizons cannot complete successfully.");
            SetState(RuntimeSessionState.Completed);
        }
        finally{Exit();}
    }
    public FixedClockStreamResult ReadResult()
    {Enter();try{return new(Model.Identity,Options,State,CurrentTime,Phase,halfTransitions,risingEdges,work.Used,episode,Failure);}finally{Exit();}}
    public void Dispose()
    {
        Enter();try
        {
            if(State!=RuntimeSessionState.Disposed)
            {bank.ClearBanks();capture.Clear();episode=Array.AsReadOnly(Array.Empty<RuntimeObservation>());At(CurrentTime,null);SetState(RuntimeSessionState.Disposed);}
        }
        finally{Exit();}
    }
    private void Enter(){if(Interlocked.CompareExchange(ref busy,1,0)!=0)throw Error(RuntimeFailure.InvalidPhase,"Concurrent or reentrant fixed-clock operations are not allowed.");}
    private void Exit()=>Volatile.Write(ref busy,0);
    private void SetState(RuntimeSessionState value)=>Volatile.Write(ref state,(int)value);
    private void At(RuntimeTime time,RuntimePhase? phase)=>Volatile.Write(ref position,new(time,phase));
    private RuntimeException Error(RuntimeFailure kind,string message)=>new(new RuntimeDiagnostic(kind,message,CurrentTime,instance:Model.Model.Root,modelId:Model.ModelId,phase:Phase));
    private RuntimeException Internal()=>Error(RuntimeFailure.InternalFailure,"Internal fixed-clock execution failed.");
    private void Require(RuntimeSessionState expected)
    {
        if(State is RuntimeSessionState.Completed or RuntimeSessionState.Failed or RuntimeSessionState.Canceled or RuntimeSessionState.Disposed)
            throw Error(RuntimeFailure.TerminalSession,"Fixed-clock execution is terminal; a new stream is a separate run.");
        if(State!=expected)throw Error(RuntimeFailure.InvalidPhase,"Fixed-clock operation is not legal at this lifecycle boundary.");
    }
    private RuntimeException Terminal(RuntimeException error,RuntimeTime time)
    {
        capture.RemoveUnpublishedSuccess(0);capture.MarkIncompleteSince(0);episode=capture.Observations;
        var d=error.Diagnostic;var l=Model.Limits;
        if(d.Message.Length>l.MaxDiagnosticChars||d.Findings.Any(f=>f.Message.Length>l.MaxDiagnosticChars)||
            d.Processes.Count>Math.Min(l.MaxDiagnostics,256)||d.ChangedSignals.Count>Math.Min(l.MaxDiagnostics,256)||d.Sources.Count>Math.Min(l.MaxDiagnostics,256))
            d=new RuntimeDiagnostic(RuntimeFailure.ResourceLimit,"",code:"DiagnosticBudget");
        var located=new RuntimeDiagnostic(d.Failure,d.Message,d.Time??time,d.Delta,d.Budget,d.Processes,d.ChangedSignals,d.Sources,
            d.Instance??Model.Model.Root,d.Code,d.Findings,Model.ModelId,d.ElementId,d.Phase??Phase,d.BoundaryFailure)
            { SettlingSummary = d.SettlingSummary };
        Volatile.Write(ref failure,located);At(time,null);SetState(d.Failure==RuntimeFailure.Canceled?RuntimeSessionState.Canceled:RuntimeSessionState.Failed);
        return new RuntimeException(located);
    }
}
