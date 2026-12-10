using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CSharpHDL.Ams;
using CSharpHDL.Eda;
using CSharpHDL.Protocol;

namespace CSharpHDL.Eda.ToolHost;

public sealed record SolverDriveStep(ulong TimeFs,bool High);
public sealed record SolverAcquisitionSchedule(ulong FirstFs,ulong PeriodFs,int Count,int ClampMinimumUv,int ClampMaximumUv);
public sealed record SolverCircuit(string ConnectionJson,ulong EpochFs,ulong StopFs,ulong MaximumStepFs,
    int CapacitancePf,ulong ControllerLatencyFs,bool FeedbackLatch,int MaximumIterations,IReadOnlyList<SolverDriveStep> Stimulus,
    string? OptionsProfile=null,SolverAcquisitionSchedule? Acquisition=null);
public sealed record SolverAnalogOriginal(int Ordinal,string RawTimeSeconds,string DriverVolts,string SenseVolts,string TimeFs);
public sealed record SolverDigitalOriginal(string Signal,string TimeFs,string Phase,uint Delta,int Ordinal,string Bits);
public sealed record SolverCrossing(bool High,string DeliveryTimeFs,string InterpolatedTimeFs,int LeftOrdinal,int RightOrdinal,string ThresholdUv);
public sealed record SolverAcquisition(string TimeFs,int LeftOrdinal,int RightOrdinal,string InterpolatedUv,
    string ClampedUv,string Clip,string Bits);
public sealed record SolverIteration(int Number,string ElectricalSha256,string DigitalSha256,
    IReadOnlyList<SolverAnalogOriginal> Electrical,IReadOnlyList<SolverDigitalOriginal> Digital,IReadOnlyList<SolverCrossing> Crossings,
    IReadOnlyList<SolverJobStatus> Workers,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<SolverAcquisition>? Acquisitions=null)
{
    internal SolverCaptureIndex? Indexed { get; init; }
    internal int ElectricalRowCount => Indexed?.Rows ?? Electrical.Count;
}
public sealed record SolverCouplingResult(string Schema,string RequestSha256,string ConnectionSha256,
    string EffectiveConnectionSha256,string Lifecycle,string Domain,string Convergence,string Verification,string Code,
    IReadOnlyList<SolverIteration> Iterations);

/// <summary>Finite RC coupling with causal replay through the pinned external solvers.</summary>
public sealed class SolverCoupling(SolverLocalJobs workers)
{
    private static readonly CultureInfo Culture=CultureInfo.InvariantCulture;
    private const decimal FsPerSecond=1_000_000_000_000_000m;
    private const int VoltageScale=1_000_000;
    private const string ResultSchema="chdl.ams.solver-coupling.result.v1";
    internal static JsonElement Profile { get; }=ReadProfile();
    internal static string ProfileSha256 { get; }=CanonicalJson.Hash(Profile);
    internal const string TightOptionsProfile="tight-reference-v1";
    internal const int IndexedNominalSteps = 131_072;
    private static readonly JsonElement TightOptions=JsonSerializer.SerializeToElement(new {reltol="1e-10",abstol="1e-14",vntol="1e-11"});
    private static readonly decimal NumericalTolerance=Profile.GetProperty("rounding").GetProperty("numericalStepAndStopToleranceMilliFs").GetInt32()/1000m;
    internal sealed class CouplingFailure(string code) : Exception(code);

    internal static string CircuitIdentity(SolverCircuit circuit,SolverConnections connection,bool indexed=false)
    {
        Require(circuit.Stimulus is {Count:>=1} && circuit.Stimulus.Count<=Limit("maximumStimuli"),"StimulusLimit");
        ValidateCircuit(circuit,connection,indexed);
        string baseline=CanonicalJson.Hash(JsonSerializer.SerializeToElement(new
        {
            schema="chdl.ams.solver-coupling.request.v1",toolProfile=SolverWorkerBindings.ProfileSha256,couplingProfile=ProfileSha256,
            declared=connection.DeclarationSha256,effective=connection.EffectiveSha256,circuit.EpochFs,circuit.StopFs,circuit.MaximumStepFs,
            circuit.CapacitancePf,circuit.ControllerLatencyFs,circuit.FeedbackLatch,circuit.MaximumIterations,circuit.Stimulus
        }));
        string identity=circuit.OptionsProfile is null or "default" ? baseline :
            CanonicalJson.Hash(JsonSerializer.SerializeToElement(new {baseline,optionsSha256=CanonicalJson.Hash(Options(circuit.OptionsProfile))}));
        if (circuit.Acquisition is not null)
            identity=CanonicalJson.Hash(JsonSerializer.SerializeToElement(new {identity,acquisition=circuit.Acquisition}));
        return indexed ? CanonicalJson.Hash(JsonSerializer.SerializeToElement(new {identity,capture=SolverIndexedTrace.Profile})) : identity;
    }

    internal static string DesignIdentity(SolverCircuit circuit,SolverConnections connection) => Sha(Bytes(Hdl(circuit,connection,[],false)));

    internal static JsonElement Options(string? profile) => profile switch
    {
        null or "default" => Profile.GetProperty("solverOptions"),
        TightOptionsProfile => TightOptions,
        _ => throw new CouplingFailure("SolverOptionsUnqualified")
    };

    public Task<SolverCouplingResult> RunAsync(SolverCircuit circuit,string runKey,CancellationToken cancel=default) =>
        RunCore(circuit,runKey,false,cancel,null);

    internal Task<SolverCouplingResult> RunIndexedAsync(SolverCircuit circuit,string runKey,string indexRoot,CancellationToken cancel) =>
        RunCore(circuit,runKey,false,cancel,indexRoot);

    internal Task<SolverCouplingResult> RunWithDelayedReplay(SolverCircuit circuit,string runKey) =>
        RunCore(circuit,runKey,true,CancellationToken.None,null);

    private async Task<SolverCouplingResult> RunCore(SolverCircuit input,string runKey,bool delayedReplay,CancellationToken cancel,
        string? indexRoot)
    {
        var iterations=new List<SolverIteration>();
        string requestHash="", declared="", effective="";
        bool valid=false;
        SolverCouplingResult Result(string life,string convergence,string code) => new(ResultSchema,requestHash,declared,effective,
            life,valid?"Valid":"Invalid",convergence,"NotVerified",code,iterations.AsReadOnly());
        using var stop=CancellationTokenSource.CreateLinkedTokenSource(cancel);
        stop.CancelAfter(Limit("wallTimeMs"));
        try
        {
            Require(runKey.Length is >0 and <=96 && runKey.All(c=>c is >= '!' and <= '~'),"CouplingRunKey");
            Require(input.Stimulus is {Count:>=1} && input.Stimulus.Count<=Limit("maximumStimuli"),"StimulusLimit");
            var circuit=input with {Stimulus=input.Stimulus.ToArray()};
            var connection=SolverConnections.Admit(circuit.ConnectionJson);
            declared=connection.DeclarationSha256;effective=connection.EffectiveSha256;
            requestHash=CircuitIdentity(circuit,connection,indexRoot is not null);
            valid=true;
            var committed=new List<(ulong Time,bool High)>();
            for(int number=1;number<=circuit.MaximumIterations;number++)
            {
                stop.Token.ThrowIfCancellationRequested();
                var views=new List<SolverJobStatus>(3);
                var limits=new SolverJobLimits(MaximumIterations:circuit.MaximumIterations);
                string key=runKey+"/"+number.ToString(Culture);
                async Task<string> Start(SolverWorkerKind stage,byte[] bytes,string suffix)
                {
                    var stageLimits=stage==SolverWorkerKind.RunTransient && indexRoot is not null ?
                        limits with { StorageBytes=SolverLocalJobs.IndexedStorageBytes, MaximumSteps=SolverLocalJobs.IndexedMaximumSteps } : limits;
                    var plan=workers.Plan(stage,bytes,requestHash,stageLimits);
                    string jobKey=key+suffix;
                    var status=await workers.StartAsync(plan,plan.Identity,jobKey,stop.Token);
                    views.Add(status);
                    if (status.Code=="Cancelled") stop.Token.ThrowIfCancellationRequested();
                    Require(status.Lifecycle=="Completed",status.Code);
                    return jobKey;
                }

                string compile=await Start(SolverWorkerKind.CompileHdl,Bytes(Hdl(circuit,connection,committed,delayedReplay)),"/compile");
                byte[] program=workers.ReadCapture(compile,"design.vvp");
                string hdlKey=await Start(SolverWorkerKind.RunHdl,program,"/hdl");
                byte[] hdl=workers.ReadCapture(hdlKey,"stdout.log");
                var digital=ReadDigital(hdl,circuit,connection,committed);
                string spice=await Start(SolverWorkerKind.RunTransient,Bytes(Netlist(circuit,connection,digital)),"/spice");
                string diagnostics=Encoding.UTF8.GetString(workers.ReadCapture(spice,"stderr.log"));
                string stdout=Encoding.UTF8.GetString(workers.ReadCapture(spice,"stdout.log"));
                string analogHash;
                SolverAnalogOriginal[] analog=[];
                SolverCrossing[] crossings;
                SolverCaptureIndex? index=null;
                SolverAcquisition[]? acquisitions=null;
                if (indexRoot is null)
                {
                    byte[] raw=workers.ReadCapture(spice,"electrical.tsv");
                    (analog,crossings)=ReadTransient(raw,stdout,diagnostics,circuit,connection);
                    analogHash=Sha(raw);
                    if (circuit.Acquisition is not null)
                        acquisitions=Acquire(circuit,circuit.Acquisition,connection,analog);
                }
                else
                {
                    using var raw=workers.OpenTransientCapture(spice,stop.Token);
                    analogHash=views[^1].Artifacts.Single(file=>file.LogicalPath=="electrical.tsv").Sha256;
                    (index,crossings)=BuildIndex(indexRoot,number,raw,stdout,diagnostics,circuit,connection,stop.Token);
                    if (circuit.Acquisition is not null)
                        acquisitions=Acquire(circuit,circuit.Acquisition,connection,SolverOriginalTable.Originals(raw,index,stop.Token));
                }
                var found=acquisitions is null ?
                    crossings.Select(item=>(Time:Time(item.DeliveryTimeFs)-circuit.EpochFs,item.High)).ToArray() :
                    acquisitions.Select(item=>(Time:Time(item.TimeFs)-circuit.EpochFs,High:item.Bits=="1")).ToArray();
                iterations.Add(new(number,analogHash,Sha(hdl),analog,digital,crossings,views.AsReadOnly(),acquisitions) { Indexed=index });
                Require(found.Length>=committed.Count && found.Take(committed.Count).SequenceEqual(committed),"CausalPrefixChanged");
                if (found.Length==committed.Count) return Result("Completed","Converged","CausalExchangeComplete");
                if (circuit.FeedbackLatch) committed.Add(found[committed.Count]);
                else committed.AddRange(found.Skip(committed.Count));
                Require(committed.All(item=>item.Time<=circuit.StopFs-circuit.ControllerLatencyFs),"IncompleteCoverage");
            }
            return Result("Incomplete","NotConverged","CouplingIterationLimit");
        }
        catch(OperationCanceledException)
        { return Result(cancel.IsCancellationRequested?"Cancelled":"Incomplete","NotConverged",cancel.IsCancellationRequested?"Cancelled":"CouplingWallLimit"); }
        catch(ConnectionContractException error) {return Result("Incomplete","NotConverged",error.Code);}
        catch(EdaJobException error) {return Result("Incomplete","NotConverged",error.Code);}
        catch(CouplingFailure error) {return Result("Incomplete","NotConverged",error.Message);}
        catch(IOException) when(indexRoot is not null) {return Result("Incomplete","NotConverged","SolverIndexIO");}
    }

    private static void ValidateCircuit(SolverCircuit request,SolverConnections connection,bool indexed)
    {
        Require(request.StopFs>=1 && request.StopFs<=(ulong)Limit("maximumDurationFs") &&
            request.MaximumStepFs>=1 && request.MaximumStepFs<=(ulong)Limit("maximumStepFs") &&
            request.MaximumStepFs<=request.StopFs && request.StopFs/request.MaximumStepFs<=(ulong)(indexed?IndexedNominalSteps:Limit("maximumNominalSteps")) &&
            request.CapacitancePf>=1 && request.CapacitancePf<=Limit("maximumCapacitancePf") &&
            request.MaximumIterations>=1 && request.MaximumIterations<=Limit("maximumIterations") &&
            request.ControllerLatencyFs is >0 && request.ControllerLatencyFs<request.StopFs &&
            request.EpochFs<=ulong.MaxValue-request.StopFs,"CircuitDomain");
        Require(!request.FeedbackLatch || connection.InitialLogic==ConnectionLogic.Zero &&
            request.ControllerLatencyFs>=request.MaximumStepFs*2,"FeedbackDomain");
        if(request.Acquisition is {} schedule)
            Require(!request.FeedbackLatch && schedule.FirstFs>0 && schedule.PeriodFs==request.ControllerLatencyFs &&
                schedule.Count is >=1 and <=32 &&
                (UInt128)schedule.FirstFs+(UInt128)schedule.PeriodFs*(uint)schedule.Count<=request.StopFs &&
                schedule.ClampMinimumUv>=-5_000_000 && schedule.ClampMaximumUv<=5_000_000 &&
                schedule.ClampMinimumUv<=connection.FallingThreshold.Microvolts &&
                schedule.ClampMaximumUv>=connection.RisingThreshold.Microvolts,"AcquisitionDomain");
        Require(connection.SenseAt(connection.DcLoaded(connection.InitialDrive),connection.InitialLogic)==connection.InitialLogic,"InitialCircuitState");
        ulong previous=0;
        foreach(var point in request.Stimulus)
        {
            Require(point.TimeFs>previous && point.TimeFs<request.StopFs,"StimulusOrder");
            previous=point.TimeFs;
        }
        _=connection.Drive(request.Stimulus.Select((point,index)=>new ConnectionDrive(
            new(point.TimeFs,ConnectionPhase.Settled,0,(ulong)index),Bit(point.High))).ToArray());
    }

    private static string Hdl(SolverCircuit circuit,SolverConnections model,IReadOnlyList<(ulong Time,bool High)> replay,bool delay)
    {
        var text=new StringBuilder("`timescale 1fs/1fs\nmodule solver_job;\nreg nominal, sense, response, latched;\n");
        int initial=(int)model.InitialLogic;
        text.AppendLine("wire drive = nominal && !latched;");
        text.AppendLine("always @(drive) $display(\"DRIVE %0d Settled 0 %b\",$time,drive);");
        bool sampled=circuit.Acquisition is not null;
        if(sampled)
        {
            text.AppendLine("reg sample_flag, settled_flag;");
            text.AppendLine("always @(sample_flag) if ($time > 0) begin");
            text.AppendLine(FormattableString.Invariant($"response <= #{circuit.ControllerLatencyFs} sense;"));
            text.AppendLine(FormattableString.Invariant($"settled_flag <= #{circuit.ControllerLatencyFs} sample_flag;"));
            text.AppendLine("end");
            text.AppendLine("always @(settled_flag) if ($time > 0) $display(\"CONTROL %0d Settled 0 %b\",$time,response);");
        }
        else
        {
            text.AppendLine("always @(response) $display(\"CONTROL %0d Settled 0 %b\",$time,response);");
            text.AppendLine(FormattableString.Invariant($"always @(sense) response <= #{circuit.ControllerLatencyFs} sense;"));
        }
        if (circuit.FeedbackLatch)
            text.AppendLine(FormattableString.Invariant($"always @(posedge sense) latched <= #{circuit.ControllerLatencyFs} 1;"));
        text.AppendLine(FormattableString.Invariant($"initial begin nominal={initial}; sense={initial}; response={initial}; latched=0;"));
        if(sampled) text.AppendLine("sample_flag=0; settled_flag=0; $display(\"CONTROL %0d Settled 0 %b\",$time,response);");
        ulong prior=0;
        foreach(var point in circuit.Stimulus)
        {
            text.AppendLine(FormattableString.Invariant($"#{point.TimeFs-prior} nominal={(point.High?1:0)};"));
            prior=point.TimeFs;
        }
        text.AppendLine("end\ninitial begin");
        prior=0;
        for(int i=0;i<replay.Count;i++)
        {
            var point=replay[i];
            ulong time=point.Time+(delay?1UL:0UL);
            text.AppendLine(FormattableString.Invariant($"#{time-prior} sense={(point.High?1:0)};"));
            text.AppendLine("$display(\"SENSE %0d Sample 0 %b\",$time,sense);");
            if(sampled) text.AppendLine("sample_flag=~sample_flag;");
            prior=time;
        }
        text.AppendLine(FormattableString.Invariant($"end\ninitial #{circuit.StopFs+1} $finish(0);\nendmodule"));
        return text.ToString();
    }

    private static SolverDigitalOriginal[] ReadDigital(byte[] raw,SolverCircuit circuit,SolverConnections model,
        IReadOnlyList<(ulong Time,bool High)> replay)
    {
        var points=new List<SolverDigitalOriginal>();
        var last=new Dictionary<string,ulong>(StringComparer.Ordinal);
        ulong latest=0;
        foreach(string row in Encoding.UTF8.GetString(raw).Split('\n',StringSplitOptions.RemoveEmptyEntries))
        {
            var parts=row.Split(' ');
            Require(parts.Length==5 && parts[0] is "DRIVE" or "CONTROL" or "SENSE" && parts[3]=="0" && parts[4] is "0" or "1", "HdlCaptureShape");
            ulong time=Time(parts[1]);
            Require(time>=latest && time<=circuit.StopFs &&
                (!last.TryGetValue(parts[0],out ulong previous) || time>previous),"HdlTimeRegression");
            Require(parts[2]==(parts[0]=="SENSE"?"Sample":"Settled"),"HdlPhaseMismatch");
            last[parts[0]]=time;
            latest=time;
            points.Add(new(parts[0],Stamp(circuit,time),parts[2],0,points.Count,parts[4]));
        }
        var delivered=points.Where(item=>item.Signal=="SENSE").Select(item=>(Time(item.TimeFs)-circuit.EpochFs,item.Bits=="1"));
        Require(delivered.SequenceEqual(replay),"HdlReplayMismatch");
        foreach(string name in new[]{"DRIVE","CONTROL"})
        {
            var initial=points.FirstOrDefault(item=>item.Signal==name);
            Require(initial is not null && initial.TimeFs==Stamp(circuit,0) && initial.Bits==((int)model.InitialLogic).ToString(Culture),"HdlInitialObservation");
        }
        var control=points.Where(item=>item.Signal=="CONTROL").Skip(1).Select(item=>(Time(item.TimeFs)-circuit.EpochFs,item.Bits=="1"));
        Require(control.SequenceEqual(replay.Select(item=>(item.Time+circuit.ControllerLatencyFs,item.High))),"HdlReactionMismatch");
        return points.OrderBy(point=>Time(point.TimeFs)).ThenBy(point=>point.Phase=="Sample"?0:1)
            .ThenBy(point=>point.Delta).ThenBy(point=>point.Ordinal).ToArray();
    }

    private static string Netlist(SolverCircuit circuit,SolverConnections model,IReadOnlyList<SolverDigitalOriginal> digital)
    {
        var commanded=digital.Where(item=>item.Signal=="DRIVE").Select(item=>new ConnectionDrive(
            new(Time(item.TimeFs),ConnectionPhase.Settled,0,(ulong)item.Ordinal),Bit(item.Bits=="1"))).ToArray();
        var ramps=model.Drive(commanded);
        var points=new List<string> {$"0 {Format(model.InitialDrive.Microvolts/VoltageScale)}"};
        foreach(var ramp in ramps)
        {
            Require(ramp.EndFs-circuit.EpochFs<=circuit.StopFs,"IncompleteDriveRamp");
            points.Add(FormattableString.Invariant($"{ramp.Source.TimeFs-circuit.EpochFs}f {Format(ramp.From.Microvolts/VoltageScale)}"));
            points.Add(FormattableString.Invariant($"{ramp.EndFs-circuit.EpochFs}f {Format(ramp.To.Microvolts/VoltageScale)}"));
        }
        if(points.Count==1) points.Add(FormattableString.Invariant($"{circuit.StopFs}f {Format(model.InitialDrive.Microvolts/VoltageScale)}"));
        var options=Options(circuit.OptionsProfile);
        return FormattableString.Invariant($"""
            CHDL deterministic RC coupling
            Vdrive driver 0 PWL({string.Join(' ',points)})
            Rsource driver out {model.SourceResistance.Milliohms/1000m}
            Rload out 0 {model.LoadResistance.Milliohms/1000m}
            Cfilter out 0 {circuit.CapacitancePf}p ic={Format(model.DcLoaded(model.InitialDrive).Microvolts/VoltageScale)}
            .temp {Profile.GetProperty("temperatureC").GetInt32()}
            .options reltol={options.GetProperty("reltol").GetString()} abstol={options.GetProperty("abstol").GetString()} vntol={options.GetProperty("vntol").GetString()}
            .tran {circuit.MaximumStepFs}f {circuit.StopFs}f 0 {circuit.MaximumStepFs}f uic
            .control
            set wr_singlescale
            set wr_vecnames
            set numdgt=17
            run
            wrdata electrical.tsv v(driver) v(out)
            quit
            .endc
            .end
            """);
    }

    internal static (SolverAnalogOriginal[],SolverCrossing[]) ReadTransient(byte[] raw,string stdout,string stderr,
        SolverCircuit circuit,SolverConnections model)
    {
        CheckSolverDiagnostics(stderr+"\n"+stdout);
        using var reader=new StringReader(Encoding.UTF8.GetString(raw));
        IEnumerable<string> Lines()
        {
            while(reader.ReadLine() is { } line) yield return line;
        }
        var originals=new List<SolverAnalogOriginal>();
        var crossings=ReadAnalog(Lines(),circuit,model,Limit("maximumOriginals"),originals.Add,CancellationToken.None);
        CheckRowCount(stdout,originals.Count);
        return (originals.ToArray(),crossings);
    }

    internal static (SolverCaptureIndex,SolverCrossing[]) BuildIndex(string root,int iteration,Stream input,string stdout,
        string stderr,SolverCircuit circuit,SolverConnections model,CancellationToken token)
    {
        CheckSolverDiagnostics(stderr+"\n"+stdout);
        return SolverOriginalTable.Build(root,iteration,input,token,(table,publish) =>
        {
            var crossings=ReadAnalog(table,circuit,model,SolverLocalJobs.IndexedMaximumSteps,publish,token);
            CheckRowCount(stdout,table.Rows);
            return crossings;
        });
    }

    private static void CheckRowCount(string stdout,int expected)
    {
        const string rowPrefix="No. of Data Rows : ";
        var rowCounts=stdout.Split('\n').Where(line=>line.StartsWith(rowPrefix,StringComparison.Ordinal)).ToArray();
        Require(rowCounts.Length==1 && int.TryParse(rowCounts[0][rowPrefix.Length..],NumberStyles.None,Culture,out int count) &&
            count==expected,"ElectricalCaptureCount");
    }

    private static SolverAcquisition[] Acquire(SolverCircuit circuit,SolverAcquisitionSchedule schedule,
        SolverConnections model,IEnumerable<SolverAnalogOriginal> analog)
    {
        var result=new SolverAcquisition[schedule.Count];
        var state=model.InitialLogic;
        using var rows=analog.GetEnumerator();
        Require(rows.MoveNext(),"AcquisitionCoverage");
        var left=rows.Current;
        Require(rows.MoveNext(),"AcquisitionCoverage");
        var right=rows.Current;
        decimal leftTime=Number(left.RawTimeSeconds)*FsPerSecond, rightTime=Number(right.RawTimeSeconds)*FsPerSecond;
        for(int index=0;index<result.Length;index++)
        {
            ulong time=schedule.FirstFs+(ulong)index*schedule.PeriodFs;
            while(rightTime<time)
            {
                (left,leftTime)=(right,rightTime);
                Require(rows.MoveNext(),"AcquisitionCoverage");
                right=rows.Current;
                rightTime=Number(right.RawTimeSeconds)*FsPerSecond;
            }
            Require(leftTime<=time,"AcquisitionCoverage");
            decimal leftUv=Number(left.SenseVolts)*VoltageScale;
            decimal rightUv=Number(right.SenseVolts)*VoltageScale;
            decimal interpolated=leftUv+(rightUv-leftUv)*(time-leftTime)/(rightTime-leftTime);
            decimal clamped=Math.Clamp(interpolated,schedule.ClampMinimumUv,schedule.ClampMaximumUv);
            state=model.SenseAt(new(clamped),state);
            result[index]=new(Stamp(circuit,time),left.Ordinal,right.Ordinal,Format(interpolated),Format(clamped),
                interpolated<clamped?"Low":interpolated>clamped?"High":"None",state==ConnectionLogic.One?"1":"0");
        }
        return result;
    }

    private static SolverCrossing[] ReadAnalog(IEnumerable<string> lines,SolverCircuit circuit,SolverConnections model,
        int maximumOriginals,Action<SolverAnalogOriginal> publish,CancellationToken token)
    {
        using var reader=lines.GetEnumerator();
        Require(reader.MoveNext() && Columns(reader.Current).SequenceEqual(new[]{"time","v(driver)","v(out)"}),"ElectricalCaptureShape");
        var crossings=new List<SolverCrossing>();
        decimal previousTime=-1,previousUv=0;
        var state=model.InitialLogic;
        int index=0;
        while(reader.MoveNext())
        {
            token.ThrowIfCancellationRequested();
            string[] parts=Columns(reader.Current);
            Require(parts.Length==3 && index<maximumOriginals,"ElectricalCaptureShape");
            decimal time=Number(parts[0])*FsPerSecond;
            _=Number(parts[1]);
            decimal value=Number(parts[2])*VoltageScale;
            Require(time>=0 && time>previousTime && time<=circuit.StopFs+NumericalTolerance,"ElectricalTimeRegression");
            Require(time-Math.Max(previousTime,0)<=circuit.MaximumStepFs+NumericalTolerance,"ElectricalStepBound");
            ulong projected=(ulong)decimal.Ceiling(Math.Min(time,circuit.StopFs));
            var next=model.SenseAt(new(value),state);
            if(next!=state)
            {
                Require(index>0 && value!=previousUv,"UnbracketedCrossing");
                decimal threshold=(next==ConnectionLogic.One?model.RisingThreshold:model.FallingThreshold).Microvolts;
                decimal t=previousTime+(time-previousTime)*(threshold-previousUv)/(value-previousUv);
                Require(t>=previousTime && t<=time,"UnbracketedCrossing");
                Require(crossings.Count==0 || projected>Time(crossings[^1].DeliveryTimeFs)-circuit.EpochFs,"CrossingOrder");
                crossings.Add(new(next==ConnectionLogic.One,Stamp(circuit,projected),Format(circuit.EpochFs+t),index-1,index,Format(threshold)));
            }
            publish(new(index++,parts[0],parts[1],parts[2],Stamp(circuit,projected)));
            previousTime=time;previousUv=value;state=next;
        }
        Require(index>=2 && Math.Abs(previousTime-circuit.StopFs)<=NumericalTolerance,"IncompleteCoverage");
        return crossings.ToArray();
    }

    private static string[] Columns(string? text) => text?.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries)??[];
    private static int Limit(string name) => Profile.GetProperty("limits").GetProperty(name).GetInt32();
    private static JsonElement ReadProfile()
    {
        using var stream=typeof(SolverCoupling).Assembly.GetManifestResourceStream("Solver.CouplingProfile.v1.json")!;
        using var data=new MemoryStream();
        stream.CopyTo(data);
        return CanonicalJson.Parse(data.ToArray(),8192);
    }
    private static void CheckSolverDiagnostics(string text)
    {
        bool failed=text.Split('\n').Any(line=>line.TrimStart().StartsWith("Error",StringComparison.OrdinalIgnoreCase) ||
            line.Contains("timestep too small",StringComparison.OrdinalIgnoreCase) ||
            line.Contains("simulation interrupted",StringComparison.OrdinalIgnoreCase));
        Require(!failed,"SolverNonconvergence");
    }
    private static ConnectionLogic Bit(bool high) => high?ConnectionLogic.One:ConnectionLogic.Zero;
    private static string Stamp(SolverCircuit circuit,ulong relative) => (circuit.EpochFs+relative).ToString(Culture);
    private static string Format(decimal value) => value.ToString("0.############################",Culture);
    private static ulong Time(string value) => ulong.TryParse(value,NumberStyles.None,Culture,out ulong time) ? time : throw new CouplingFailure("HdlTimeEncoding");
    private static decimal Number(string value) => decimal.TryParse(value,NumberStyles.Float,Culture,out decimal parsed) && Math.Abs(parsed)<=5
        ? parsed : throw new CouplingFailure("ElectricalNumberEncoding");
    private static byte[] Bytes(string value) => Encoding.UTF8.GetBytes(value+"\n");
    private static string Sha(byte[] value) => Convert.ToHexString(SHA256.HashData(value)).ToLowerInvariant();
    private static void Require(bool condition,string code) {if(!condition)throw new CouplingFailure(code);}
}
