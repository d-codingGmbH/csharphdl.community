using System.Collections.ObjectModel;
using System.Globalization;
using CSharpHDL.ManagedKernels;
using CSharpHDL.Model;
using CSharpHDL.Runtime;

namespace CSharpHDL.Verification;

/// <summary>Finite sampled verification of the selected current-source W8/D2 FIFO. No formal proof claim.</summary>
public static partial class FifoVerification
{
    public const string ProfileId = "m22-fifo-w8-d2-v1";
    public const int MaximumOffers = 512;
    public static string ContractHash => FifoContract.ContractHash;
    public static IReadOnlyList<string> PropertyIds => Array.AsReadOnly(FifoContract.Properties);
    public static IReadOnlyList<string> CoverIds => Array.AsReadOnly(FifoContract.Covers);
    public static IReadOnlyList<uint> OrderedSeeds => Array.AsReadOnly(FifoContract.Seeds);

    public static FifoVerificationBinding Bind(LoadedModel model)
        => Bind(model, new FifoVerificationGeometry(8, 2));

    public static FifoVerificationBinding Bind(LoadedModel model, FifoVerificationGeometry geometry)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(geometry);
        var m = model.Model; var memory = m.MemoryMetadata;
        FifoContract.Require(model.SourceMode == RuntimeSourceMode.CurrentCatalogVerified && IrProfile.IsM16(m.Profile) && memory is not null &&
            m.Metadata is not null && memory.Memories.Count == 1 && memory.FifoContracts.Count == 1 && memory.ReadPorts.Count == 1 && memory.WritePorts.Count == 1, "Binding", "Current verified M16 source with exactly one FIFO/RAM is required.");
        var fifo = memory!.FifoContracts[0]; var ram = memory.Memories[0]; string child = m.Root + "/F";
        FifoContract.Require(fifo.Instance == child && fifo.MemoryId == ram.Id && fifo.Capacity == geometry.Depth && fifo.LatencyCycles == 1 && fifo.InitiationInterval == 1 &&
            fifo.DomainGuard == MemoryFifoContract.BinaryPriorityGuard && ram.Instance == child && ram.Kind == MemoryKind.Ram && ram.Depth == geometry.Depth,
            "Binding", "The actual FIFO depth, latency and guard must match the selected geometry.");
        IrStorage Cell(string instance, string key)
        { var rows = m.Storage.Where(s => s.Instance == instance && s.Key.EndsWith("." + key, StringComparison.Ordinal)).ToArray(); FifoContract.Require(rows.Length == 1, "Binding", "Unique actual FIFO role required: " + key); return rows[0]; }
        var names = new Dictionary<string, string> { ["clock"]="Clock",["reset"]="Reset",["flush"]="Flush",["abort"]="Abort",["inputValid"]="InValid",["inputData"]="InData",["outputReady"]="OutReady",["inputReady"]="InReady",["outputValid"]="OutValid",["outputData"]="OutData" };
        var roles = names.ToDictionary(p => p.Key, p => Cell(m.Root, p.Value), StringComparer.Ordinal); roles.Add("count", Cell(child, "n"));
        FifoContract.Require(m.Storage.Count(s => s.Instance == m.Root && s.Kind == IrStorageKind.Input) == 7 && m.Storage.Count(s => s.Instance == m.Root && s.Kind == IrStorageKind.Output) == 3,
            "Binding", "Exactly seven root inputs and three outputs are selected.");
        foreach (var p in roles)
        {
            bool input = p.Key is "clock" or "reset" or "flush" or "abort" or "inputValid" or "inputData" or "outputReady";
            var type = p.Key == "count" ? new IrType(geometry.CountBits) : p.Key is "inputData" or "outputData" ? new IrType(geometry.Width) : IrType.Logic;
            FifoContract.Require(p.Value.Type.Equals(type) && p.Value.Kind == (p.Key == "count" ? IrStorageKind.Register : input ? IrStorageKind.Input : IrStorageKind.Output) && p.Value.Source is not null &&
                m.Sources.Any(s => s.Path == p.Value.Source.Path && s.Hash == p.Value.Source.Hash), "Binding", "Actual role type/kind/current source differs: " + p.Key);
        }
        string Canon(string id)
        { FifoContract.Require(model.Bindings.ContainsKey(id), "Binding", "Metadata endpoint must name actual executable storage."); return model.Bindings[id].CanonicalId; }
        bool Same(string id, string role) => Canon(id) == Canon(roles[role].Id);
        bool SameData(StructuredStreamMetadata stream, string role)
        {
            if (model.Bindings.ContainsKey(stream.DataId)) return Same(stream.DataId, role);
            // Stream data may address the scalar aggregate or its derived value;
            // those declaration addresses are not executable storage IDs.
            var leaves = m.Metadata!.Aggregates.Where(a => a.InstanceId == stream.InstanceId)
                .SelectMany(a => a.Leaves.Where(l =>
                    (a.Id == stream.DataId && a.Kind == StructuredAggregateKind.Scalar && a.Leaves.Count == 1) ||
                    StructuredIdentity.AggregateValue(a.Id, l.Index, l.MemberPath) == stream.DataId)).ToArray();
            FifoContract.Require(leaves.Length == 1 && leaves[0].TypeId == ram.WordTypeId,
                "Binding", "Stream data must resolve exactly one actual FIFO word leaf.");
            return Same(leaves[0].StorageId, role);
        }
        var streams = m.Metadata!.Configuration.Streams; var incoming = streams.Single(s => s.Id == fifo.InputStreamId); var outgoing = streams.Single(s => s.Id == fifo.OutputStreamId);
        var read = memory.ReadPorts.Single(p => p.Id == ram.ReadPortId); var write = memory.WritePorts.Single(p => p.Id == ram.WritePortId);
        var word = m.Metadata.Types.Single(t => t.Id == ram.WordTypeId).Type;
        FifoContract.Require(word.Equals(new IrType(geometry.Width)) && incoming.Direction == StructuredStreamDirection.Sink && outgoing.Direction == StructuredStreamDirection.Source &&
            incoming.InstanceId == fifo.InstanceId && outgoing.InstanceId == fifo.InstanceId && Same(incoming.ClockId,"clock") && Same(outgoing.ClockId,"clock") &&
            Same(incoming.ResetId,"reset") && Same(outgoing.ResetId,"reset") && Same(write.DataId,"inputData") && Same(fifo.ResetId,"reset") && Same(fifo.FlushId,"flush") && Same(fifo.AbortId,"abort") &&
            SameData(incoming,"inputData") && Same(incoming.ValidId,"inputValid") && Same(incoming.ReadyId,"inputReady") &&
            SameData(outgoing,"outputData") && Same(outgoing.ValidId,"outputValid") && Same(outgoing.ReadyId,"outputReady") &&
            Same(read.ClockId,"clock") && Same(write.ClockId,"clock") && Same(read.ResetId,"reset") && Same(write.ResetId,"reset") &&
            read.LatencyCycles == 1 && read.CollisionMode == MemoryCollisionPolicy.WriteFirst && model.ClockId is not null && Same(model.ClockId,"clock"),
            "Binding", "Actual memory/stream metadata and canonical forwarded aliases differ.");
        // Baseline contract anchors identify the claim; current IR spans identify
        // this model. New admitted source bytes are allowed for real fault checks.
        return new(model, roles, geometry);
    }

    public static FifoVerificationStimulus Prepare(IEnumerable<FifoVerificationOffer> offers, IEnumerable<uint>? orderedSeeds = null, bool coverageEligible = true)
        => PrepareCore(offers, orderedSeeds, null, coverageEligible);
    private static FifoVerificationStimulus PrepareCore(IEnumerable<FifoVerificationOffer> offers, IEnumerable<uint>? orderedSeeds, uint? seed, bool eligible)
    {
        ArgumentNullException.ThrowIfNull(offers); var copy = new List<FifoVerificationOffer>();
        foreach (var row in offers) { FifoContract.Require(row is not null && copy.Count < MaximumOffers, "InvalidInput", "A finite nonnull binary offer list is required.", copy.Count); copy.Add(row with { }); }
        FifoContract.Require(copy.Count > 0, "InvalidInput", "At least one reset edge is required.");
        var seeds = new List<uint>(); foreach (uint value in orderedSeeds ?? []) { FifoContract.Require(seeds.Count < 16 && !seeds.Contains(value), "InvalidInput", "Ordered seed identities must be finite and unique."); seeds.Add(value); }
        var queue = new Queue<byte>(); byte? pending = null; var expected = new List<FifoVerificationExpectedRow>();
        for (int edge = 0; edge < copy.Count; edge++)
        {
            var row = copy[edge];
            FifoContract.Require(new[] { row.Reset,row.Flush,row.Abort,row.InputValid,row.OutputReady }.All(v => v is "0" or "1") &&
                row.InputData is { Length: 8 } && row.InputData.All(c => c is '0' or '1'), "InvalidInput", "Every formal-profile input bit, including inactive payload, must be binary.", edge);
            FifoContract.Require(edge != 0 || row.Reset == "1", "InitialReset", "Edge zero requires asserted reset.", edge);
            byte data = Convert.ToByte(row.InputData, 2);
            FifoContract.Require(pending is null || Clear(row) is not null || row.InputValid == "1" && data == pending, "ProducerHold", "Source changed an independently stalled offer before acceptance or current clear.", edge);
            var next = Reference(queue, row, edge); expected.Add(next); pending = row.InputValid == "1" && !next.AcceptedPush && next.Clear is null ? data : null;
        }
        return new(copy.ToArray(), expected.ToArray(), seeds.ToArray(), seed, eligible);
    }
    public static FifoVerificationStimulus Generate(uint seed)
    {
        FifoContract.Require(FifoContract.Seeds.Contains(seed), "InvalidInput", "Only the frozen four generator seeds are selected.");
        uint state = seed; byte? pending = null; var queue = new Queue<byte>(); var rows = new List<FifoVerificationOffer>();
        for (int edge = 0; edge < 128; edge++)
        {
            state ^= state << 13; state ^= state >> 17; state ^= state << 5;
            bool clear = edge is 0 or 43 or 87;
            bool valid = !clear && pending.HasValue || (state & 1) != 0; byte data = !clear && pending.HasValue ? pending.Value : (byte)(state >> 8);
            var row = new FifoVerificationOffer(edge == 0 ? "1":"0",edge == 43 ? "1":"0",edge == 87 ? "1":"0",valid ? "1":"0",Bits(data,8),(state & 2) != 0 ? "1":"0");
            rows.Add(row); var next = Reference(queue,row,edge); pending = valid && !next.AcceptedPush && next.Clear is null ? data : null;
        }
        return PrepareCore(rows, FifoContract.Seeds, seed, true);
    }
    private static string? Clear(FifoVerificationOffer row) => row.Reset == "1" ? "reset" : row.Flush == "1" ? "flush" : row.Abort == "1" ? "abort" : null;
    private static string Bits(int value, int width) => Convert.ToString(value,2).PadLeft(width,'0');
    private static FifoVerificationPorts Ports(Queue<byte> queue, bool ready, bool clear) => new(!clear && (queue.Count < 2 || queue.Count > 0 && ready) ? "1":"0", !clear && queue.Count > 0 ? "1":"0", !clear && queue.Count > 0 ? Bits(queue.Peek(),8) : null);
    private static FifoVerificationExpectedRow Reference(Queue<byte> queue, FifoVerificationOffer row, int edge)
    {
        var before = queue.ToArray(); string? clear = Clear(row); bool ready = row.OutputReady == "1"; var ports = Ports(queue,ready,clear is not null);
        bool pop = clear is null && queue.Count > 0 && ready, push = clear is null && row.InputValid == "1" && (queue.Count < 2 || pop);
        string? transfer = pop ? Bits(queue.Peek(),8) : null;
        if (clear is not null) queue.Clear(); else { if (pop) queue.Dequeue(); if (push) queue.Enqueue(Convert.ToByte(row.InputData,2)); }
        return new(edge,Array.AsReadOnly(before),Array.AsReadOnly(queue.ToArray()),ports,Ports(queue,ready,clear is not null),push,pop,transfer,clear);
    }

    public static FifoVerificationResult Run(FifoVerificationBinding binding, FifoVerificationStimulus stimulus, KernelExecutionSelection? selection = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(binding); ArgumentNullException.ThrowIfNull(stimulus); selection ??= new();
        FifoContract.Require(binding.Geometry.Width == 8 && binding.Geometry.Depth == 2, "Binding", "The archived sampled stimulus requires W8/D2. Select the streaming verifier for other geometries.");
        string run = Guid.NewGuid().ToString("N"); var contextData = new { BindingIdentity=binding.Identity, binding.SourceIdentity, binding.Model.ModelId, binding.Model.ContentHash, binding.Model.SourceMode, binding.CheckIdentity, FifoContract.DenominatorIdentity,
            selection.ProfileId, selection.Backend, bound=stimulus.Offers.Count, stimulus.OrderedSeeds, stimulus.CoverageEligible, runtimeImplementation=typeof(RuntimeSession).Assembly.ManifestModule.ModuleVersionId,
            kernelImplementation=typeof(ManagedKernelCompiler).Assembly.ManifestModule.ModuleVersionId, mode="sampled-rising-pre-post-v1", abstraction="binary-inputs-four-state-observations" };
        string context=FifoContract.Hash(contextData), contextDefinition=System.Text.Json.JsonSerializer.Serialize(contextData,FifoContract.Json);
        var rows = new List<FifoVerificationRow>(); var coverage = new List<FifoVerificationCoverageObservation>();
        KernelRuntimeSession? session = null; KernelExecutionEvidence? evidence = null; RuntimeDiagnostic? failure = null;
        FifoVerificationFinding? first = null, assumption = null; byte? pending = null;
        bool nativeSuccess = false, preCanceled = cancellationToken.IsCancellationRequested; string nativeState = "NotStarted";
        RuntimeObservation[] observations = [];
        try
        {
            if (!preCanceled)
            {
                var events = new List<RuntimeInputEvent>(); var seeds = binding.Roles.Where(p => p.Key is "clock" or "reset" or "flush" or "abort" or "inputValid" or "inputData" or "outputReady")
                    .ToDictionary(p => p.Value.Id,p => new RuntimeValue(p.Value.Type,p.Key == "reset" ? "1" : new string('0',p.Value.Type.Width)),StringComparer.Ordinal);
                for (int edge=0;edge<stimulus.Offers.Count;edge++)
                {
                    var offer=stimulus.Offers[edge]; var fields=new Dictionary<string,string>{{"clock","1"},{"reset",offer.Reset},{"flush",offer.Flush},{"abort",offer.Abort},{"inputValid",offer.InputValid},{"inputData",offer.InputData},{"outputReady",offer.OutputReady}};
                    foreach(var p in fields){var cell=binding.Roles[p.Key];events.Add(new("m22/"+edge+"/"+p.Key,new((UInt128)((2*edge+1)*10)),cell.Id,new(cell.Type,p.Value)));}
                    var clock=binding.Roles["clock"];events.Add(new("m22/"+edge+"/fall",new((UInt128)((2*edge+2)*10)),clock.Id,new(clock.Type,"0")));
                }
                session=selection.OpenSession(binding.Model,events,seeds,cancellationToken); session.Start(cancellationToken);
                for(int edge=0;edge<stimulus.Offers.Count;edge++)
                {
                    var offer=stimulus.Offers[edge];
                    if(pending is not null && Clear(offer) is null && (offer.InputValid!="1" || Convert.ToByte(offer.InputData,2)!=pending))
                    { var cell=binding.Roles["inputData"];assumption ??=new("m22.assume.producer-hold",edge,"BeforeOffer",cell.Id,Bits(pending.Value,8),offer.InputData,cell.Source);if(first is null)break; }
                    var episode=session.Advance(cancellationToken); var before=episode.Single(f=>f.Phase==RuntimePhase.PreCommit&&f.IsComplete);var after=episode.Single(f=>f.Phase==RuntimePhase.Settled&&f.IsComplete);
                    var checkedRow=Check(binding,stimulus.ExpectedRows[edge],offer,before,after); rows.Add(checkedRow); first ??=checkedRow.Findings.FirstOrDefault();
                    bool? ready=Bit(before,binding.Roles["inputReady"]);pending=Clear(offer)is null&&offer.InputValid=="1"&&ready==false?Convert.ToByte(offer.InputData,2):null;
                    var hits=first is null&&assumption is null?checkedRow.CoverIds:Array.Empty<string>(); string time=before.Time.ToString();string observationId=FifoContract.Hash(new{RunId=run,Edge=edge,Time=time});
                    coverage.Add(new(run,observationId,edge,time,Array.AsReadOnly(hits.ToArray()))); session.Advance(cancellationToken);
                }
                if(rows.Count==stimulus.Offers.Count&&session.PendingEventCount==0)session.Complete();
            }
        }
        catch(RuntimeException error){failure=error.Diagnostic;}
        finally
        {
            if(session is not null){var read=session.ReadResult();observations=read.Observations.ToArray();nativeState=read.State.ToString();nativeSuccess=read.IsSuccessful;failure??=read.Failure;evidence=session.ExecutionEvidence;session.Dispose();}
        }
        string status=first is not null?"Failed":assumption is not null?"AssumptionViolation":preCanceled||failure?.Failure==RuntimeFailure.Canceled?"Canceled":!nativeSuccess||rows.Count!=stimulus.Offers.Count||!stimulus.CoverageEligible?"Incomplete":"Passed";
        bool complete=status=="Passed"&&nativeSuccess;var lineage=new FifoVerificationLineage(run,stimulus.Identity,stimulus.GoalIdentity,status,complete,Array.AsReadOnly(coverage.Select(o=>o.ObservationId).ToArray()));
        var resultCoverage=new FifoVerificationCoverage(context,binding.CheckIdentity,FifoContract.DenominatorIdentity,selection.Backend,stimulus.Offers.Count,stimulus.OrderedSeeds,complete,status,coverage,[lineage],contextDefinition);
        return new(run,binding,stimulus,context,status,nativeState,session is not null,nativeSuccess,failure,evidence,first,assumption,rows,observations,resultCoverage);
    }

    private static RuntimeValue Value(RuntimeObservation frame,IrStorage cell)=>frame.Samples.Single(s=>s.Storage.Id==cell.Id).Value;
    private static bool? Bit(RuntimeObservation frame,IrStorage cell)=>Value(frame,cell).Bits switch{"0"=>false,"1"=>true,_=>null};
    private static int? Number(RuntimeObservation frame,IrStorage cell){string bits=Value(frame,cell).Bits;return bits.All(c=>c is '0'or'1')?Convert.ToInt32(bits,2):null;}
    private static FifoVerificationRow Check(FifoVerificationBinding binding,FifoVerificationExpectedRow goal,FifoVerificationOffer offer,RuntimeObservation before,RuntimeObservation after)
    {
        var findings=new List<FifoVerificationFinding>(); var roles=binding.Roles;int edge=goal.Edge;
        void Equal(string property,string role,RuntimeObservation frame,string expected)
        {var cell=roles[role];var actual=Value(frame,cell);if(actual.Bits!=expected||!actual.Type.Equals(cell.Type))findings.Add(new("m22.prop."+property,edge,frame.Phase.ToString(),cell.Id,expected,actual.Bits,cell.Source));}
        bool? ready=Bit(before,roles["inputReady"]),valid=Bit(before,roles["outputValid"]);
        bool? push=offer.InputValid=="0"?false:ready,pop=offer.OutputReady=="0"?false:valid;
        foreach(var item in new[]{(frame:before,ports:goal.PortsBefore,count:goal.QueueBefore.Count),(frame:after,ports:goal.PortsAfter,count:goal.QueueAfter.Count)})
        {
            Equal("capacity","count",item.frame,Bits(item.count,2));Equal("handshake","inputReady",item.frame,item.ports.InputReady);Equal("handshake","outputValid",item.frame,item.ports.OutputValid);
            if(item.ports.OutputData is not null)Equal("data-order","outputData",item.frame,item.ports.OutputData);
        }
        void Transfer(string property,string role,bool? actual,bool expected)
        {if(actual!=expected){var cell=roles[role];findings.Add(new("m22.prop."+property,edge,"PreCommit",cell.Id,expected?"1":"0",actual is null?"Unknown":actual.Value?"1":"0",cell.Source));}}
        Transfer("handshake","inputReady",push,goal.AcceptedPush);Transfer("handshake","outputValid",pop,goal.AcceptedPop);
        if(goal.QueueBefore.Count==0)Transfer("no-underflow","outputValid",pop,false);
        if(goal.QueueBefore.Count==2&&pop!=true)Transfer("no-overflow","inputReady",push,false);
        int? old=Number(before,roles["count"]),next=Number(after,roles["count"]);
        if(old is not null&&push is not null&&pop is not null)
        {int wanted=goal.Clear is not null?0:old.Value+(push.Value?1:0)-(pop.Value?1:0);if(next!=wanted){var cell=roles["count"];findings.Add(new("m22.prop.count-step",edge,"Settled",cell.Id,wanted is >=0 and <=3?Bits(wanted,2):wanted.ToString(CultureInfo.InvariantCulture),Value(after,cell).Bits,cell.Source));}}
        else {var cell=roles["count"];findings.Add(new("m22.prop.count-step",edge,"PreCommit",cell.Id,"Known count and binary handshakes",Value(before,cell).Bits,cell.Source));}
        if(goal.Clear is not null){Transfer("clear","inputReady",push,false);Transfer("clear","outputValid",pop,false);Equal("clear","count",after,"00");}
        if(valid==true&&offer.OutputReady=="0"&&goal.Clear is null){Equal("stalled-output","outputValid",after,"1");Equal("stalled-output","outputData",after,Value(before,roles["outputData"]).Bits);}
        var hits=new List<string>();void Hit(int index,bool hit){if(hit)hits.Add(FifoContract.Covers[index]);}
        Hit(0,edge>0&&goal.Clear is null);Hit(1,push==true);Hit(2,pop==true);Hit(3,next==2);Hit(4,pop==true&&old==1&&push==false&&goal.Clear is null&&next==0);
        Hit(5,old==2&&push==true&&pop==true);Hit(6,goal.Clear is null&&offer.InputValid=="1"&&ready==false);Hit(7,goal.Clear is null&&valid==true&&offer.OutputReady=="0");
        return new(edge,goal,before,after,push,pop,findings.AsReadOnly(),hits.AsReadOnly());
    }
}
