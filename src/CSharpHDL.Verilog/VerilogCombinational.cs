using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using CSharpHDL.Model;

namespace CSharpHDL.Verilog;

public sealed record VerilogRtlRegion(string ElementId, string Instance, string Kind, IrSource OriginalSource,
    int StartLine, int EndLine, int EndColumn);

public sealed class VerilogCombinationalFragment
{
    internal VerilogCombinationalFragment(string text, IEnumerable<VerilogRtlRegion> regions, Dictionary<string,string> drivers,long work)
        : this(text,regions,drivers,work,null) { }
    internal VerilogCombinationalFragment(string text, IEnumerable<VerilogRtlRegion> regions, Dictionary<string,string> drivers,long work,IEnumerable<VerilogResolvedLogicGuard>? guards)
    { Text=text;Regions=Array.AsReadOnly(regions.ToArray());Drivers=new ReadOnlyDictionary<string,string>(drivers);Work=work;Guards=Array.AsReadOnly((guards??[]).ToArray()); }
    internal IReadOnlyList<VerilogResolvedLogicGuard> Guards { get; }
    public string Text { get; }
    public IReadOnlyList<VerilogRtlRegion> Regions { get; }
    public IReadOnlyDictionary<string,string> Drivers { get; }
    public int ByteLength => Encoding.UTF8.GetByteCount(Text);
    public long Work {get;}
}

/// <summary>Pure ordered local/proposal SSA and transparent aliases. Continuous assignments activate at startup.</summary>
public static class VerilogCombinational
{
    public static VerilogCombinationalFragment Lower(VerifiedVerilogModel model, int? maxBytes=null, CancellationToken cancellationToken=default)
        => new Builder(model,maxBytes,cancellationToken).Run();
    internal static VerilogCombinationalFragment LowerWithBudget(VerifiedVerilogModel model,int maxBytes,long maxWork,CancellationToken token)
        => new Builder(model,maxBytes,token,false,maxWork).Run();
    internal static VerilogCombinationalFragment ClockedProposals(VerifiedVerilogModel model,IrProcess process,int maxBytes,long maxWork,CancellationToken token)
        => new Builder(model,maxBytes,token,true,maxWork).RunClocked(process);

    private sealed class Value(string id, IrType type, IrElement origin, string? symbol=null, string? predicate=null, Value? yes=null, Value? no=null)
    {
        internal readonly string Id=id;
        internal readonly IrType Type=type;
        internal readonly IrElement Origin=origin;
        internal readonly string? Symbol=symbol,Predicate=predicate;
        internal readonly Value? Yes=yes,No=no;
    }
    private sealed class State
    {
        internal Dictionary<string,VerilogLocalBinding> Locals = new(StringComparer.Ordinal);
        internal Dictionary<string,Value> Proposals = new(StringComparer.Ordinal);
        internal State Copy()=>new(){Locals=new(Locals,StringComparer.Ordinal),Proposals=new(Proposals,StringComparer.Ordinal)};
    }
    private sealed class Builder
    {
        private readonly VerifiedVerilogModel input;
        private readonly CancellationToken token;
        private readonly int byteLimit;
        private readonly bool clocked;
        private readonly long workLimit;
        private readonly StringBuilder text=new();
        private readonly List<VerilogRtlRegion> regions=[];
        private readonly Dictionary<string,string> drivers=new(StringComparer.Ordinal),materialized=new(StringComparer.Ordinal);
        private readonly List<VerilogResolvedLogicGuard> guards = [];
        private readonly Dictionary<string,IrLocal> locals;
        private readonly Stopwatch elapsed=Stopwatch.StartNew();
        private long work,bytes;
        private int line=1;
        internal Builder(VerifiedVerilogModel input,int? maxBytes,CancellationToken token,bool clocked=false,long? maxWork=null)
        {
            ArgumentNullException.ThrowIfNull(input);this.input=input;this.token=token;this.clocked=clocked;byteLimit=maxBytes??Limit("maxGeneratedBytes");
            if(byteLimit<1||byteLimit>Limit("maxGeneratedBytes"))throw Error("CombinationalBytes","Remaining output budget exceeds the admitted limit.",input.Model.Instances[0],VerilogStatus.ResourceLimit);
            workLimit=maxWork??Limit("maxLoweringWork");
            if(workLimit<1||workLimit>Limit("maxLoweringWork"))throw Error("ProcessWork","Remaining work budget must fit the admitted limit.",input.Model.Instances[0],VerilogStatus.ResourceLimit);
            locals=input.Model.Processes.SelectMany(p=>p.Locals).ToDictionary(l=>l.Id,StringComparer.Ordinal);
        }
        private int Limit(string key)=>input.Configuration.GetProperty("limits").GetProperty(key).GetInt32();
        private static VerilogAdmissionException Error(string code,string message,IrElement at,VerilogStatus status=VerilogStatus.UnsupportedModel)
            =>new(code,message,status,at.Id,at.Instance,at.Source);
        private void Check(IrElement at,long count=1)
        {
            if(token.IsCancellationRequested)throw Error("Canceled","Combinational lowering canceled.",at,VerilogStatus.Canceled);
            if (!IrProfile.IsM17(input.Model.Profile) && (count>workLimit-work||elapsed.ElapsedMilliseconds>Limit("maxLoweringMilliseconds")))
                throw Error("CombinationalWork","Combinational lowering exceeded its finite work/time budget.",at,VerilogStatus.ResourceLimit);
            if (IrProfile.IsM17(input.Model.Profile))
            {
                if (count < 0 || count > workLimit - work)
                    throw Error("CombinationalWork", $"Verilog combinational lowering for {input.Model.Metadata.Configuration.RootMetadataName} exceeded its work limit of {workLimit} units (used {work}, requested {count}, elapsed {elapsed.ElapsedMilliseconds} ms).", at, VerilogStatus.ResourceLimit);
                int milliseconds = Limit("maxLoweringMilliseconds");
                if (milliseconds > 0 && elapsed.ElapsedMilliseconds > milliseconds)
                    throw Error("CombinationalDeadline", $"Verilog combinational lowering for {input.Model.Metadata.Configuration.RootMetadataName} exceeded its explicit limit of {milliseconds} ms after {elapsed.ElapsedMilliseconds} ms.", at, VerilogStatus.ResourceLimit);
            }
            work+=count;
        }
        private void Append(string data,IrElement at,string kind)
        {
            Check(at);int size=Encoding.UTF8.GetByteCount(data);if(size>byteLimit-bytes)throw Error("CombinationalBytes","Combinational expansion exceeds its finite byte budget.",at,VerilogStatus.ResourceLimit);
            int start=line;line+=data.Count(c=>c=='\n');text.Append(data);bytes+=size;
            string last=data.TrimEnd('\n').Split('\n')[^1];regions.Add(new(at.Id,at.Instance,kind,at.Source,start,line-1,Encoding.UTF8.GetByteCount(last)+1));
        }
        private string Expression(IrStatement statement,State state,string enable)
        {
            Check(statement,input.Model.Expressions.Count+input.Model.Processes.Count+state.Locals.Count+1L);int remaining=checked(byteLimit-(int)bytes);
            if(remaining<1)throw Error("CombinationalBytes","No output budget remains.",statement,VerilogStatus.ResourceLimit);
            var fragment=IrProfile.IsM31(input.Model.Profile)?VerilogExpressions.LowerM31(input,statement.Value,statement.Id,state.Locals,remaining,clocked,enable,token):clocked?VerilogExpressions.LowerAtExactEdge(input,statement.Value,statement.Id,state.Locals,remaining,token):VerilogExpressions.Lower(input,statement.Value,statement.Id,state.Locals,remaining,token);
            int offset=line-1;Append(fragment.Text,statement,"StatementExpression");
            foreach(var temporary in fragment.Temporaries)regions.Add(new(temporary.ExpressionId,statement.Instance,"Expression",temporary.OriginalSource,offset+temporary.GeneratedStartLine,offset+temporary.GeneratedEndLine,temporary.GeneratedEndColumn));
            guards.AddRange(fragment.Guards);
            if (!clocked) { int guardLine = offset + fragment.Temporaries.Count * 2 + 1; foreach (var guard in fragment.Guards) { string code = guard.Deferred; int length = code.Count(c => c == '\n'); regions.Add(new(guard.Expression.Id,statement.Instance,"CheckedBoundaryGuard",guard.Expression.Source,guardLine,guardLine+length-1,Encoding.UTF8.GetByteCount(code.TrimEnd('\n').Split('\n')[^1])+1)); guardLine += length; } }
            Check(statement,fragment.Temporaries.Count);return fragment.Root;
        }
        private string Materialize(Value value,int depth=0)
        {
            Check(value.Origin);
            if(value.Symbol is not null)return value.Symbol;
            if(materialized.TryGetValue(value.Id,out var existing))return existing;
            if(depth>Limit("maxExpressionDepth"))throw Error("CombinationalDepth","Ordered branch merge expansion exceeds its finite depth.",value.Origin,VerilogStatus.ResourceLimit);
            if(value.Yes is null||value.No is null)throw Error("IncompleteProposal","A final combinational path lacks its native Drive proposal.",value.Origin);
            string yes=Materialize(value.Yes,depth+1),no=Materialize(value.No,depth+1);
            string name="l_"+IrIdentity.Hash("verilog-merge-v1\n"+input.Model.Id+"\n"+value.Id);
            Append("wire "+VerilogExpressions.TypeText(value.Type)+name+";\nassign "+name+" = ("+value.Predicate+" ? "+yes+" : "+no+");\n",value.Origin,"BranchMerge");
            materialized.Add(value.Id,name);return name;
        }
        private void Body(IReadOnlyList<IrStatement> body,State state,int depth,string enable="1'b1")
        {
            foreach(var statement in body)
            {
                Check(statement);if(depth>Limit("maxExpressionDepth"))throw Error("CombinationalDepth","Statement expansion exceeds its finite depth.",statement,VerilogStatus.ResourceLimit);
                string expression = IrProfile.IsM31(input.Model.Profile) && statement.Kind == IrStatementKind.Release
                    ? input.Plan.Storage[statement.Target!].Original.Type.Width.ToString(CultureInfo.InvariantCulture) + "'bz" : Expression(statement,state,enable);
                if(statement.Kind==IrStatementKind.AssignLocal)
                {
                    var local=locals[statement.Target!];string name="l_"+IrIdentity.Hash("verilog-local-v1\n"+input.Model.Id+"\n"+statement.Id+"\n"+local.Id);
                    Append("wire "+VerilogExpressions.TypeText(local.Type)+name+";\nassign "+name+" = "+expression+";\n",local,"LocalVersion");state.Locals[local.Id]=new(local.Type,name);
                }
                else if(statement.Kind==(clocked?IrStatementKind.Next:IrStatementKind.Drive) || !clocked && IrProfile.IsM31(input.Model.Profile) && statement.Kind == IrStatementKind.Release)
                {
                    var binding=input.Plan.Storage[statement.Target!];
                    state.Proposals[binding.CanonicalId]=new(statement.Id,binding.Original.Type,statement,expression);
                }
                else if(statement.Kind==IrStatementKind.If)
                {
                    Check(statement,state.Locals.Count+state.Proposals.Count);var yes=state.Copy();var no=state.Copy();Body(statement.WhenTrue,yes,depth+1,"("+enable+" && "+expression+")");Body(statement.WhenFalse,no,depth+1,"("+enable+" && !("+expression+"))");
                    var merged=new Dictionary<string,VerilogLocalBinding>(StringComparer.Ordinal);
                    foreach(string id in yes.Locals.Keys.Intersect(no.Locals.Keys,StringComparer.Ordinal).Order(StringComparer.Ordinal))
                    {
                        Check(statement);var a=yes.Locals[id];var b=no.Locals[id];
                        string symbol=a.Symbol==b.Symbol?a.Symbol:Materialize(new(statement.Id+"/local/"+id,a.Type,statement,predicate:expression,yes:new(a.Symbol,a.Type,locals[id],a.Symbol),no:new(b.Symbol,b.Type,locals[id],b.Symbol)));
                        merged[id]=new(a.Type,symbol);
                    }
                    state.Locals=merged;
                    foreach(string id in yes.Proposals.Keys.Union(no.Proposals.Keys,StringComparer.Ordinal).Order(StringComparer.Ordinal))
                    {
                        Check(statement);var a=yes.Proposals.GetValueOrDefault(id);var b=no.Proposals.GetValueOrDefault(id);
                        if(ReferenceEquals(a,b)){if(a is not null)state.Proposals[id]=a;continue;}
                        state.Proposals[id]=new(statement.Id+"/drive/"+id,input.Plan.Storage[id].Original.Type,statement,predicate:expression,yes:a,no:b);
                    }
                }
                else throw Error("ProcessStatement","Owner contains a statement outside its native Drive/Next/local/predicate kind.",statement);
            }
        }
        internal VerilogCombinationalFragment Run()
        {
            foreach(var process in input.Plan.Processes.Where(p=>p.Kind==IrProcessKind.Combinational))
            {
                Check(process);var state=new State();Body(process.Body,state,0);
                var owned=input.Plan.Storage.Values.Where(s=>!s.IsAlias&&s.OwnerId==process.Id).OrderBy(s=>s.Original.Id,StringComparer.Ordinal).ToArray();
                foreach(var binding in owned)
                {
                    if(binding.Owner!=VerilogCellOwner.Combinational||!state.Proposals.TryGetValue(binding.CanonicalId,out var proposal))throw Error("CombinationalOwner","A complete native combinational owner/proposal is missing.",binding.Original);
                    string value=Materialize(proposal);if(!drivers.TryAdd(binding.CanonicalId,value))throw Error("DuplicateDriver","A canonical destination has duplicate combinational drivers.",binding.Original);
                    Append("assign "+binding.CanonicalName+" = "+value+";\n",binding.Original,"CombinationalDriver");
                }
            }
            if (IrProfile.IsM31(input.Model.Profile)) foreach (var net in input.Model.ResolutionMetadata!.Nets.OrderBy(n => n.StorageId, StringComparer.Ordinal))
            {
                var target = input.Plan.Storage[net.StorageId];
                if (net.DriverIds.Count == 0) Append("assign " + target.CanonicalName + " = " + target.Original.Type.Width.ToString(CultureInfo.InvariantCulture) + "'bz;\n", target.Original, "ExplicitEmptyResolution");
                foreach (string id in net.DriverIds.Order(StringComparer.Ordinal)) Append("assign " + target.CanonicalName + " = " + input.Plan.Storage[id].CanonicalName + ";\n", target.Original, "FixedResolutionContribution");
            }
            foreach(var binding in input.Plan.Storage.Values.Where(s=>s.IsAlias).OrderBy(s=>s.Original.Id,StringComparer.Ordinal))
            {
                Append("assign "+binding.Name+" = "+binding.CanonicalName+";\n",binding.Original,"TransparentAlias");
                foreach(var connection in input.Model.Connections.Where(c=>c.To==binding.Original.Id))
                    regions.Add(new(connection.Id,connection.Instance,"Connection",connection.Source,line-1,line-1,Encoding.UTF8.GetByteCount("assign "+binding.Name+" = "+binding.CanonicalName+";")+1));
            }
            Check(input.Model.Instances[0]);return new(text.ToString(),regions,drivers,work,guards);
        }
        internal VerilogCombinationalFragment RunClocked(IrProcess process)
        {
            Check(process);if(process.Kind!=IrProcessKind.Clocked||!input.Plan.Processes.Any(p=>ReferenceEquals(p,process)))throw Error("ClockedOwner","An admitted clocked owner is required.",process);
            var owned=input.Plan.Storage.Values.Where(s=>!s.IsAlias&&s.OwnerId==process.Id).OrderBy(s=>s.Original.Id,StringComparer.Ordinal).ToArray();var state=new State();
            foreach(var binding in owned)
            {
                if(binding.Owner!=VerilogCellOwner.Clocked||binding.Original.Kind!=IrStorageKind.Register)throw Error("ClockedOwner","A native register owner is required.",binding.Original);
                state.Proposals[binding.CanonicalId]=new("hold/"+binding.CanonicalId,binding.Original.Type,binding.Original,binding.CanonicalName);
            }
            Body(process.Body,state,0);
            foreach(var binding in owned)drivers.Add(binding.CanonicalId,Materialize(state.Proposals[binding.CanonicalId]));
            Check(process);return new(text.ToString(),regions,drivers,work,guards);
        }
    }
}
