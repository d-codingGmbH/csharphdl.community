using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using CSharpHDL.Model;

namespace CSharpHDL.Verilog;

public sealed class VerilogSequentialFragment
{
    internal VerilogSequentialFragment(string text,IEnumerable<VerilogRtlRegion> regions,Dictionary<string,string> proposals,string? history,long work)
    {Text=text;Regions=Array.AsReadOnly(regions.ToArray());Proposals=new ReadOnlyDictionary<string,string>(proposals);ClockHistory=history;Work=work;}
    public string Text {get;}
    public IReadOnlyList<VerilogRtlRegion> Regions {get;}
    public IReadOnlyDictionary<string,string> Proposals {get;}
    public string? ClockHistory {get;}
    public int ByteLength=>Encoding.UTF8.GetByteCount(Text);
    public long Work{get;}
}

/// <summary>Native initialization, old-Q proposal networks and one exact-history nonblocking commit.</summary>
public static class VerilogSequential
{
    public static VerilogSequentialFragment Lower(VerifiedVerilogModel input,int? maxBytes=null,CancellationToken cancellationToken=default)
        => LowerBounded(input,maxBytes,null,cancellationToken);
    internal static VerilogSequentialFragment LowerWithBudget(VerifiedVerilogModel input,int maxBytes,long maxWork,CancellationToken token)
        => LowerBounded(input,maxBytes,maxWork,token);
    private static VerilogSequentialFragment LowerBounded(VerifiedVerilogModel input,int? maxBytes,long? maxWork,CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        int milliseconds = input.Configuration.GetProperty("limits").GetProperty("maxLoweringMilliseconds").GetInt32();
        if (milliseconds > 0) deadline.CancelAfter(milliseconds);
        try{return LowerCore(input,maxBytes,maxWork,deadline.Token);}
        catch(VerilogAdmissionException e)when(e.Status==VerilogStatus.Canceled&&!cancellationToken.IsCancellationRequested)
        {throw new VerilogAdmissionException("SequentialDeadline","Complete sequential lowering exceeded its finite deadline.",VerilogStatus.ResourceLimit,e.ElementId,e.Instance,e.OriginalSource);}
    }
    private static VerilogSequentialFragment LowerCore(VerifiedVerilogModel input,int? maxBytes,long? maxWork,CancellationToken cancellationToken)
    {
        if (IrProfile.IsM30(input.Model.Profile) || IrProfile.IsM31(input.Model.Profile) || IrProfile.IsAsyncRegisterReset(input.Model.Profile))
            return VerilogClockedSequential.Lower(input, maxBytes, maxWork, cancellationToken);
        ArgumentNullException.ThrowIfNull(input);int Limit(string key)=>input.Configuration.GetProperty("limits").GetProperty(key).GetInt32();
        int maximum=maxBytes??Limit("maxGeneratedBytes"),line=1,bytes=0;long work=0;var elapsed=Stopwatch.StartNew();
        long workLimit=maxWork??Limit("maxLoweringWork");
        var text=new StringBuilder();var regions=new List<VerilogRtlRegion>();var proposals=new Dictionary<string,string>(StringComparer.Ordinal);
        var root=input.Model.Instances.Single(i=>i.Instance==input.Model.Root);
        VerilogAdmissionException Error(string code,string message,IrElement at,VerilogStatus status=VerilogStatus.UnsupportedModel)=>new(code,message,status,at.Id,at.Instance,at.Source);
        void Check(IrElement at,long charge=1)
        {
            if(cancellationToken.IsCancellationRequested)throw Error("Canceled","Sequential lowering canceled.",at,VerilogStatus.Canceled);
            if (!IrProfile.IsM17(input.Model.Profile) && (charge>workLimit-work||elapsed.ElapsedMilliseconds>Limit("maxLoweringMilliseconds")))
                throw Error("SequentialWork","Sequential lowering exceeded its finite work/time budget.",at,VerilogStatus.ResourceLimit);
            if (IrProfile.IsM17(input.Model.Profile))
            {
                if (charge < 0 || charge > workLimit - work)
                    throw Error("SequentialWork", $"Verilog sequential for {input.Model.Metadata.Configuration.RootMetadataName} exceeded its work limit of {workLimit} units (used {work}, requested {charge}, elapsed {elapsed.ElapsedMilliseconds} ms).", at, VerilogStatus.ResourceLimit);
                int milliseconds = Limit("maxLoweringMilliseconds");
                if (milliseconds > 0 && elapsed.ElapsedMilliseconds > milliseconds)
                    throw Error("SequentialDeadline", $"Verilog sequential lowering for {input.Model.Metadata.Configuration.RootMetadataName} exceeded its explicit limit of {milliseconds} ms after {elapsed.ElapsedMilliseconds} ms.", at, VerilogStatus.ResourceLimit);
            }
            work += charge;
        }
        void Append(string data,IrElement at,string kind)
        {
            Check(at);int size=Encoding.UTF8.GetByteCount(data);if(size>maximum-bytes)throw Error("SequentialBytes","Sequential expansion exceeds its cumulative output budget.",at,VerilogStatus.ResourceLimit);
            int start=line;line+=data.Count(c=>c=='\n');text.Append(data);bytes+=size;string last=data.TrimEnd('\n').Split('\n')[^1];regions.Add(new(at.Id,at.Instance,kind,at.Source,start,line-1,Encoding.UTF8.GetByteCount(last)+1));
        }
        bool m17=IrProfile.IsM17(input.Model.Profile);bool m16=IrProfile.IsM16(input.Model.Profile)||m17;
        bool synthesisClock = m16 || IrProfile.IsFixedPoint(input.Model.Profile);
        Check(root);if(maximum<1||maximum>Limit("maxGeneratedBytes"))throw Error("SequentialBytes","Remaining output budget must fit the admitted limit.",root,VerilogStatus.ResourceLimit);
        if(workLimit<1||workLimit>Limit("maxLoweringWork"))throw Error("SequentialWork","Remaining work budget must fit the admitted limit.",root,VerilogStatus.ResourceLimit);
        if(m17)Check(root,VerilogNativeRegisters.Work(input.Model));
        if(m16){Check(root,VerilogMemory.Work(input.Model));VerilogMemory.Declarations(input,Append);}
        foreach(var process in input.Plan.Processes.Where(p=>p.Kind==IrProcessKind.Clocked))
        {
            Check(process,input.Model.Expressions.Count+process.Locals.Count+1L);int remaining=maximum-bytes;
            if(remaining<1)throw Error("SequentialBytes","No sequential output budget remains.",process,VerilogStatus.ResourceLimit);
            long remainingWork=workLimit-work;
            if(remainingWork<1)throw Error("SequentialWork","No sequential work budget remains.",process,VerilogStatus.ResourceLimit);
            var fragment=VerilogCombinational.ClockedProposals(input,process,remaining,remainingWork,cancellationToken);Check(process,fragment.Work);int offset=line-1;
            if(fragment.Text.Length!=0)Append(fragment.Text,process,"ClockedProposalNetwork");
            foreach(var region in fragment.Regions)regions.Add(region with{StartLine=offset+region.StartLine,EndLine=offset+region.EndLine});
            foreach(var pair in fragment.Drivers)if(!proposals.TryAdd(pair.Key,pair.Value))throw Error("DuplicateProposalOwner","A register has duplicate clocked proposal owners.",process);
        }
        string? history=input.Plan.ClockId is null?null:"h_"+input.Model.Id;
        if(synthesisClock&&history is not null)Append("`ifndef SYNTHESIS\n",root,"SimulationClockHistoryStart");
        if(history is not null)Append("reg [0:0] "+history+";\n",root,"ClockHistoryDeclaration");
        if(synthesisClock&&history is not null)Append("`endif\n",root,"SimulationClockHistoryEnd");
        var registers=input.Plan.Storage.Values.Where(s=>!s.IsAlias&&s.Original.Kind==IrStorageKind.Register).OrderBy(s=>s.Original.Id,StringComparer.Ordinal).ToArray();
        if(registers.Length!=0||history is not null||m16&&input.Plan.Memories.Count!=0)
        {
            Append("initial begin\n",root,"InitializationStart");
            if(synthesisClock&&history is not null)Append("`ifndef SYNTHESIS\n",root,"SimulationClockInitializationStart");
            if(history is not null)Append("  "+history+" = 1'bx;\n",root,"ClockHistoryInitialization");
            if(synthesisClock&&history is not null)Append("`endif\n",root,"SimulationClockInitializationEnd");
            foreach(var register in registers)
            {
                var type=register.Original.Type;string bits=register.Original.Initial??new string('X',type.Width);
                Append("  "+register.CanonicalName+" = "+type.Width.ToString(CultureInfo.InvariantCulture)+(type.Signed?"'sb":"'b")+bits.ToLowerInvariant()+";\n",register.Original,register.Original.Initial is null?"UnknownInitialization":"SourceInitialization");
            }
            if(m16)VerilogMemory.Initialize(input,Append);
            Append("end\n",root,"InitializationEnd");
        }
        if(history is not null)
        {
            var clock=input.Plan.Storage[input.Plan.ClockId!];string current=clock.CanonicalName;
            if(synthesisClock)Append("`ifdef SYNTHESIS\nalways @(posedge "+current+") begin\n`else\n",clock.Original,"SynthesisClockSelection");
            Append("always @("+current+") begin\n  if (("+history+" === 1'b0) && ("+current+" === 1'b1)) begin\n",clock.Original,"ExactClockGuard");
            if(m16){if(m17)VerilogNativeRegisters.Guards(input,Append);VerilogMemory.Guards(input,Append);}
            if(synthesisClock)Append("`endif\n",clock.Original,"SimulationDomainGuardsEnd");
            foreach(var register in registers.Where(s=>proposals.ContainsKey(s.CanonicalId)))Append("    "+register.CanonicalName+" <= "+proposals[register.CanonicalId]+";\n",register.Original,"DeferredRegisterCommit");
            if(m16)VerilogMemory.Commit(input,Append);
            if(synthesisClock)Append("`ifndef SYNTHESIS\n",clock.Original,"SimulationHistoryUpdateStart");
            Append("  end\n  "+history+" = "+current+";\n"+(synthesisClock?"`endif\n":"")+"end\n",clock.Original,"ClockHistoryUpdate");
        }
        Check(root);return new(text.ToString(),regions,proposals,history,work);
    }
}
