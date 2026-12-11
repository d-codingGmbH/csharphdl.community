using System.Globalization;
using System.Text;
using CSharpHDL.Model;

namespace CSharpHDL.Verilog.Physical;

internal sealed class PhysicalVerilogEmitter
{
    internal sealed record Output(string Text,Dictionary<string,string> StorageIdentifiers,List<PhysicalVerilogRegion> Regions);
    private sealed record Value(string Name,IrType Type,bool ReadsLocal=false);
    private sealed class State
    {
        internal Dictionary<string,Value> Locals=new(StringComparer.Ordinal);
        internal Dictionary<string,Value?> Proposals=new(StringComparer.Ordinal);
        internal State Copy()=>new(){Locals=new(Locals,StringComparer.Ordinal),Proposals=new(Proposals,StringComparer.Ordinal)};
    }
    private readonly HardwareModel model;
    private readonly string profileId;
    private readonly PhysicalVerilogProfile.Limits limits;
    private readonly CancellationToken token;
    private readonly Dictionary<string,string> rawHashes;
    private readonly Dictionary<string,IrExpression> expressions;
    private readonly Dictionary<string,IrStorage> storage;
    private readonly Dictionary<string,IrLocal> locals;
    private readonly Dictionary<string,Value> sharedExpressions=new(StringComparer.Ordinal);
    private readonly Dictionary<string,string> names=new(StringComparer.Ordinal);
    private readonly Dictionary<string,(Value Value,IrProcess Owner)> registerProposals=new(StringComparer.Ordinal);
    private readonly StringBuilder text=new();
    private readonly List<PhysicalVerilogRegion> regions=[];
    private readonly HashSet<string> identifiers=new(StringComparer.Ordinal);
    private int bytes,line=1,work;
    internal PhysicalVerilogEmitter(HardwareModel model,IEnumerable<PhysicalVerilogSourceIdentity> sources,string profileId,
        PhysicalVerilogProfile.Limits limits,CancellationToken token)
    {
        this.model=model;this.profileId=profileId;this.limits=limits;this.token=token;
        rawHashes=sources.ToDictionary(s=>s.Path,s=>s.RawSha256,StringComparer.Ordinal);
        expressions=model.Expressions.ToDictionary(e=>e.Id,StringComparer.Ordinal);
        storage=model.Storage.ToDictionary(s=>s.Id,StringComparer.Ordinal);
        locals=model.Processes.SelectMany(p=>p.Locals).ToDictionary(l=>l.Id,StringComparer.Ordinal);
    }
    private void Charge(IrElement at)
    {token.ThrowIfCancellationRequested();if(++work>limits.EmissionWork)throw new PhysicalExportException("EmissionWorkLimit","Physical lowering exceeds its finite work budget.",at,"ResourceLimit");}
    private void Append(string data,IrElement at,string kind,IrProcess? process=null,string? identifier=null)
    {
        Charge(at);int size=Encoding.UTF8.GetByteCount(data);
        if(size>limits.VerilogBytes-bytes)throw new PhysicalExportException("VerilogByteLimit",
            FormattableString.Invariant($"Complete RTL exceeds {limits.VerilogBytes/(1024*1024)} MiB. No partial output is returned."),at,"ResourceLimit");
        int start=line;line+=data.Count(c=>c=='\n');text.Append(data);bytes+=size;
        var final=data.AsSpan().TrimEnd('\n');
        regions.Add(new(model.Id,at.Id,at.Instance,process?.Id,kind,at.Source,rawHashes[at.Source.Path],identifier,start,1,line-1,
            Encoding.UTF8.GetByteCount(final[(final.LastIndexOf('\n')+1)..])+1));
    }
    private static string N(int number)=>number.ToString(CultureInfo.InvariantCulture);
    private static string Type(IrType type)=>(type.Signed?"signed ":"")+"["+N(type.Width-1)+":0] ";
    private static string Literal(IrType type,string bits)=>N(type.Width)+(type.Signed?"'sb":"'b")+bits;
    private void Unique(string identifier,IrElement at)
    {if(!identifiers.Add(identifier))throw new PhysicalExportException("IdentifierCollision","Distinct actual IR objects require distinct RTL identifiers.",at);}
    private static string PortName(IrStorage at)
    {
        string name=at.Key[(at.Key.LastIndexOf('.')+1)..];
        const string reserved=" always and assign automatic begin buf case casex casez cell cmos config deassign default defparam design disable edge else end endcase endconfig endfunction endgenerate endmodule endprimitive endspecify endtable endtask event for force forever fork function generate genvar highz0 highz1 if ifnone incdir include initial inout input instance integer join large liblist library localparam macromodule medium module nand negedge nmos nor noshowcancelled not notif0 notif1 or output parameter pmos posedge primitive pull0 pull1 pulldown pullup pulsestyle_ondetect pulsestyle_onevent rcmos real realtime reg release repeat rnmos rpmos rtran rtranif0 rtranif1 scalared showcancelled signed small specify specparam strong0 strong1 supply0 supply1 table task time tran tranif0 tranif1 tri tri0 tri1 triand trior trireg unsigned use vectored wait wand weak0 weak1 while wire wor xnor xor logic bit byte int shortint longint struct typedef enum package interface modport program endprogram endpackage endinterface always_comb always_ff always_latch unique priority return void const var import export ref clocking endclocking assert assume cover property sequence endproperty endsequence ";
        if(name.Length is <1 or >128||!(char.IsAsciiLetter(name[0])||name[0]=='_')||name.Any(c=>!(char.IsAsciiLetterOrDigit(c)||c=='_'))||reserved.Contains(" "+name+" ",StringComparison.Ordinal))
            throw new PhysicalExportException("PortIdentifier","A readable bounded non-keyword ASCII declaration name is required for each public port.",at);
        return name;
    }
    internal Output Emit()
    {
        var root=model.Instances.Single();
        var ports=model.Storage.Where(s=>s.Kind is IrStorageKind.Input or IrStorageKind.Output).OrderBy(s=>s.Kind).ThenBy(s=>s.Key,StringComparer.Ordinal).ToArray();
        foreach(var s in model.Storage.OrderBy(s=>s.Id,StringComparer.Ordinal))
        {string name=s.Kind is IrStorageKind.Input or IrStorageKind.Output?PortName(s):"s_"+s.Id;Unique(name,s);names.Add(s.Id,name);}
        Append("`timescale 1ps/1ps\n`default_nettype none\n// "+profileId+"; binary physical scope; mapping/power-up/timing qualification remains separate.\n",root,"Profile");
        Append("module "+PhysicalVerilogProfile.TopModuleName+" ("+string.Join(", ",ports.Select(s=>names[s.Id]))+");\n",root,"Module");
        foreach(var s in ports)Append((s.Kind==IrStorageKind.Input?"input wire ":"output wire ")+Type(s.Type)+names[s.Id]+";\n",s,"Port",identifier:names[s.Id]);
        foreach(var s in model.Storage.Where(s=>s.Kind is IrStorageKind.Signal or IrStorageKind.Register).OrderBy(s=>s.Id,StringComparer.Ordinal))
            Append((s.Kind==IrStorageKind.Register?"reg ":"wire ")+Type(s.Type)+names[s.Id]+";\n",s,"Storage",identifier:names[s.Id]);
        foreach(var process in model.Processes.OrderBy(p=>p.Id,StringComparer.Ordinal))
        {
            var state=Body(process,process.Body,new(),0);
            foreach(var pair in state.Proposals.OrderBy(p=>p.Key,StringComparer.Ordinal))
            {
                var target=storage[pair.Key];var value=pair.Value??throw new PhysicalExportException("IncompletePhysicalAssignment","Combinational proposal is not defined on every path.",target);
                if(process.Kind==IrProcessKind.Clocked)registerProposals.Add(pair.Key,(value,process));
                else Append("assign "+names[pair.Key]+" = "+value.Name+";\n",target,"CombinationalDriver",process,names[pair.Key]);
            }
            // The process identity has a real generated location even when its
            // proposals are committed in the shared root-clock block below.
            Append("// process "+process.Id+" "+process.Kind+"\n",process,"Process",process);
        }
        var registers=model.Storage.Where(s=>s.Kind==IrStorageKind.Register).OrderBy(s=>s.Id,StringComparer.Ordinal).ToArray();
        Append("initial begin\n",root,"Initialization");
        foreach(var s in registers)Append("  "+names[s.Id]+" = "+Literal(s.Type,s.Initial!)+";\n",s,"KnownSourceInitialization",identifier:names[s.Id]);
        Append("end\n",root,"InitializationEnd");
        var clock=model.Storage.Single(s=>s.Kind==IrStorageKind.Input);
        Append("always @(posedge "+names[clock.Id]+") begin\n",clock,"BinaryRootClock",identifier:names[clock.Id]);
        foreach(var pair in registerProposals.OrderBy(p=>p.Key,StringComparer.Ordinal))
            Append("  "+names[pair.Key]+" <= "+pair.Value.Value.Name+";\n",storage[pair.Key],"SimultaneousOldQNonblockingCommit",pair.Value.Owner,names[pair.Key]);
        Append("end\nendmodule\n`default_nettype wire\n",root,"ModuleEnd");
        return new(text.ToString(),names,regions);
    }
    private Value Wire(string seed,IrType type,string rhs,IrElement at,string kind,IrProcess process,bool readsLocal=false)
    {
        string identifier="t_"+IrIdentity.Hash(profileId+"\n"+seed);Unique(identifier,at);
        Append("wire "+Type(type)+identifier+";\nassign "+identifier+" = "+rhs+";\n",at,kind,process,identifier);
        return new(identifier,type,readsLocal);
    }
    private Value Expression(IrProcess process,string rootId,State state,string scope)
    {
        var cache=new Dictionary<string,Value>(StringComparer.Ordinal);
        Value Visit(string id,int depth)
        {
            var e=expressions[id];Charge(e);if(depth>PhysicalVerilogProfile.MaxDepth)throw new PhysicalExportException("ExpressionDepth","Physical expression depth exceeds 128.",e,"ResourceLimit");
            if(cache.TryGetValue(id,out var known)||sharedExpressions.TryGetValue(id,out known))return known;
            var a=e.Arguments.Select(arg=>Visit(arg,depth+1)).ToArray();
            string rhs=e.Op switch
            {
                IrOp.Literal=>Literal(e.Type,e.Bits!),
                IrOp.Read or IrOp.Q=>names[e.Target!],
                IrOp.Local=>state.Locals.TryGetValue(e.Target!,out var local)?local.Name:throw new PhysicalExportException("UnboundLocal","A local must be definitely bound at this exact evaluation.",e),
                IrOp.Not=>"(~"+a[0].Name+")",
                IrOp.And=>"("+a[0].Name+" & "+a[1].Name+")",
                IrOp.Or=>"("+a[0].Name+" | "+a[1].Name+")",
                IrOp.Xor=>"("+a[0].Name+" ^ "+a[1].Name+")",
                IrOp.Add=>"("+a[0].Name+" + "+a[1].Name+")",
                IrOp.Equal or IrOp.ExactEqual=>"("+a[0].Name+" == "+a[1].Name+")",
                IrOp.Mux=>"("+a[0].Name+" ? "+a[1].Name+" : "+a[2].Name+")",
                IrOp.Is0=>"("+a[0].Name+" == 1'b0)",
                IrOp.Is1=>"("+a[0].Name+" == 1'b1)",
                IrOp.Slice=>a[0].Name+"["+N(e.High)+":"+N(e.Low)+"]",
                IrOp.Concat=>"{"+a[0].Name+", "+a[1].Name+"}",
                IrOp.ZeroExtend=>"{{"+N(e.Type.Width-a[0].Type.Width)+"{1'b0}}, "+a[0].Name+"}",
                IrOp.SignExtend=>"{{"+N(e.Type.Width-a[0].Type.Width)+"{"+a[0].Name+"["+N(a[0].Type.Width-1)+"]}}, "+a[0].Name+"}",
                IrOp.Truncate=>a[0].Name+"["+N(e.Type.Width-1)+":0]",
                IrOp.AsSigned or IrOp.AsUnsigned=>a[0].Name,
                _=>throw new PhysicalExportException("UnsupportedPhysicalExpression","This operation is not supported in the binary physical profile.",e)
            };
            // Locals can change between ordered statements and branch visits.
            // Old-Q, primary reads and pure expressions have one stable wire.
            bool readsLocal=e.Op==IrOp.Local||a.Any(arg=>arg.ReadsLocal);
            bool share=limits.ShareExpressions&&!readsLocal;
            var result=Wire(share?e.Id:scope+"\n"+e.Id,e.Type,rhs,e,"TypedBinaryExpression",process,readsLocal);
            (share?sharedExpressions:cache).Add(id,result);
            return result;
        }
        return Visit(rootId,0);
    }
    private State Body(IrProcess process,IEnumerable<IrStatement> body,State state,int depth)
    {
        foreach(var statement in body)
        {
            Charge(statement);if(depth>PhysicalVerilogProfile.MaxDepth)throw new PhysicalExportException("StatementDepth","Physical statement depth exceeds 128.",statement,"ResourceLimit");
            Value value=Expression(process,statement.Value,state,statement.Id);
            if(statement.Kind==IrStatementKind.AssignLocal)
            {
                var local=locals[statement.Target!];
                Value assigned=Wire(statement.Id+"\nlocal\n"+local.Id,local.Type,value.Name,statement,"OrderedLocalAssignment",process);
                state.Locals[local.Id]=assigned;
                // Declaration provenance is separate from the assigning statement.
                var last=regions[^1];regions.Add(last with{ElementId=local.Id,Source=local.Source,RawSourceHash=rawHashes[local.Source.Path],Kind="LocalBinding"});
            }
            else if(statement.Kind is IrStatementKind.Next or IrStatementKind.Drive)
            {
                state.Proposals[statement.Target!]=value;
                if(limits.ShareExpressions)
                    Append("// proposal "+statement.Id+" "+value.Name+"\n",statement,"OrderedProposal",process,value.Name);
                else
                {
                    var last=regions[^1];regions.Add(last with{ElementId=statement.Id,Source=statement.Source,RawSourceHash=rawHashes[statement.Source.Path],Kind="OrderedProposal"});
                }
            }
            else
            {
                var yes=Body(process,statement.WhenTrue,state.Copy(),depth+1);var no=Body(process,statement.WhenFalse,state.Copy(),depth+1);
                var merged=new State();
                foreach(string id in yes.Locals.Keys.Intersect(no.Locals.Keys,StringComparer.Ordinal).Order(StringComparer.Ordinal))
                    merged.Locals[id]=Merge(id,yes.Locals[id],no.Locals[id],"local")!;
                foreach(string id in yes.Proposals.Keys.Union(no.Proposals.Keys,StringComparer.Ordinal).Order(StringComparer.Ordinal))
                {
                    Value? Default()=>process.Kind==IrProcessKind.Clocked?new(names[id],storage[id].Type):null;
                    merged.Proposals[id]=Merge(id,yes.Proposals.TryGetValue(id,out var y)?y:Default(),no.Proposals.TryGetValue(id,out var n)?n:Default(),"proposal");
                }
                state=merged;
                Value? Merge(string id,Value? y,Value? n,string kind)
                {
                    if(y is null||n is null)return null;
                    if(y.Name==n.Name)return y;
                    return Wire(statement.Id+"\n"+kind+"\n"+id,y.Type,"("+value.Name+" ? "+y.Name+" : "+n.Name+")",statement,"ExactBinaryBranchMerge",process);
                }
            }
        }
        return state;
    }
}
