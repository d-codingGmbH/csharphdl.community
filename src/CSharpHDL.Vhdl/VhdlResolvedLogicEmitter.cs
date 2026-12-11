using System.Text;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Protocol;

namespace CSharpHDL.Vhdl;

internal static partial class VhdlResolvedLogicBackend
{
    internal static VhdlEmission Emit(VerifiedVhdlModel input,VhdlDocument request,CancellationToken token,VhdlExportEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(input);ArgumentNullException.ThrowIfNull(request);VhdlResolvedLogicWire.ValidateRequest(request,envelope);
        if(!IrProfile.IsM31(input.Model.Profile)||!ReferenceEquals(input.ExportEnvelope,envelope)||!ReferenceEquals(input.Plan.ExportEnvelope,envelope)||input.Plan.Wire.Schema!=envelope.PlanSchema||CanonicalJson.Canonical(input.Identity)!=CanonicalJson.Canonical(VhdlResolvedLogicWire.Identity(request.Data)))
            throw new VhdlContractException("ForeignContext","Explicit admitted M31 context required.",VhdlStatus.ForeignContext);
        return new ResolvedLogicAssembly(input,request,token).Run();
    }
    internal static JsonElement Describe(VhdlExportPlan plan,int sources,int width)=>Data(new {
        profile=plan.ExportEnvelope!.Profile,layout="fully-expanded-specialized-flattened",sourceGenerateOrigin="Available",parameterPreserving=false,
        entity=plan.EntityName,architecture="rtl",library="chdl_work",analysisOrder=plan.AnalysisFiles,
        units=plan.DesignUnits.Select(u=>new {file=u.File,name=u.Name,kind=u.Kind}),libraries=plan.Libraries,contextClauses=plan.ContextClauses,
        helperHash=VhdlHelpers.File.Hash,m15HelperHash=VhdlStructuredHelpers.File.Hash,m31HelperHash=VhdlResolvedLogicHelpers.File.Hash,
        observationPort=VhdlLayout.ObservationPort,observationWidth=width,completeSymbols=plan.Symbols.Count,completeSources=sources,
        valueProjection="Logic4Scalar_NewBinary2AndStdLogic9Vectors",guardPhase="SimulationOnly_PostponedAssertOnly_AfterSameTimeDeltaQuiescence",
        scheduler="DriverCommonOldBank_IEEEFixedSlotSnapshot_SinkCommonPostDriverBank_DeferredPublication",visibleNetPhase="ConcurrentPermanentSlotDrivers_SeparateHDLDeltaObservations",physicalQualified=false });
    internal static JsonElement Inspect(VhdlEmission emission)
    {
        var envelope = emission.Map.Schema == VhdlResolvedLogicWire.MapSchema ? VhdlExportEnvelope.M31 : emission.Map.Schema == VhdlCompositionWire.MapSchema ? VhdlExportEnvelope.M32 : emission.Map.Schema == VhdlCompositionWire.LargeMapSchema ? VhdlExportEnvelope.LargeComposition : throw new VhdlContractException("UnitClosure","Explicit selected map family required.",VhdlStatus.IntegrityMismatch);
        if(emission.Manifest.Schema!=envelope.ManifestSchema)throw new VhdlContractException("UnitClosure","Exact M31 map/manifest pair required.",VhdlStatus.IntegrityMismatch);
        _=VhdlResolvedLogicWire.Parse(emission.Map.Json,envelope);_=VhdlResolvedLogicWire.Parse(emission.Manifest.Json,envelope);
        foreach(var helper in new[]{VhdlHelpers.File,VhdlStructuredHelpers.File,VhdlResolvedLogicHelpers.File})
            if(emission.Files.SingleOrDefault(f=>f.Path==helper.Path)?.Hash!=helper.Hash)throw new VhdlContractException("UnitClosure","Exact immutable M31 helper closure required.",VhdlStatus.IntegrityMismatch);
        var roots=emission.Files.Where(f=>f.Path!=VhdlHelpers.File.Path&&f.Path!=VhdlStructuredHelpers.File.Path&&f.Path!=VhdlResolvedLogicHelpers.File.Path).ToArray();
        if(emission.Files.Count!=4||roots.Length!=1)throw new VhdlContractException("UnitClosure","One actual M31 root and three helpers required.",VhdlStatus.IntegrityMismatch);
        string text=Encoding.UTF8.GetString(roots[0].GetBytes());var lines=text.Split('\n').Where(l=>l.StartsWith(VhdlLayout.Marker,StringComparison.Ordinal)).ToArray();
        if(lines.Length!=1)throw new VhdlContractException("UnitClosure","One M31 layout declaration required.",VhdlStatus.IntegrityMismatch);
        var value=CanonicalJson.Parse(lines[0][VhdlLayout.Marker.Length..],65536);
        if(value.GetProperty("profile").GetString()!=envelope.Profile||value.GetProperty("m31HelperHash").GetString()!=VhdlResolvedLogicHelpers.File.Hash||
            !value.GetProperty("analysisOrder").EnumerateArray().Select(v=>v.GetString()).SequenceEqual(new[]{VhdlHelpers.File.Path,VhdlStructuredHelpers.File.Path,VhdlResolvedLogicHelpers.File.Path,roots[0].Path}))
            throw new VhdlContractException("UnitClosure","M31 selected units/helpers differ.",VhdlStatus.IntegrityMismatch);
        return value;
    }
    private sealed class ResolvedLogicAssembly
    {
        private readonly VerifiedVhdlModel input;private readonly VhdlDocument request;private readonly CancellationToken token;private readonly Budget budget;
        private readonly StringBuilder output=new();private readonly List<(IrElement Element,string Key,int Start,int Length,int Line)> rows=[];
        private readonly Dictionary<string,IrExpression> graph;private readonly Dictionary<string,ResolvedLogicBoundary> boundaries;
        private readonly Dictionary<string,(IrElement At,string Code,IrType RawType)> guards=new(StringComparer.Ordinal);
        private int line=1,bytes;private readonly IrInstance root;
        internal ResolvedLogicAssembly(VerifiedVhdlModel input,VhdlDocument request,CancellationToken token)
        {this.input=input;this.request=request;this.token=token;budget=new(input,token);root=input.Model.Instances.Single(i=>i.Instance==input.Model.Root);graph=input.Model.Expressions.ToDictionary(e=>e.Id,StringComparer.Ordinal);boundaries=input.Model.ResolutionMetadata!.Boundaries.ToDictionary(b=>b.ExpressionId,StringComparer.Ordinal);}
        private string Name(string id)=>input.Plan.Storage[id].ValueName;
        private string Canonical(string id)=>input.Plan.Storage[id].CanonicalId;

        private static string Resolve(IrType type, IReadOnlyList<string> values)
        {
            if (type.Domain == IrDomain.Binary2) return values.Single();
            var packed = values.Select(value => Pack(type, value));
            if (values.Count > ResolvedLogicModelMetadata.ReferenceSlotsPerNet)
                return Unpack(type, "m31_resolve_many(m31_slots'(" +
                    string.Join(", ", packed.Select((value, index) => index + " => " + value)) + "))");
            string unused = "std_ulogic_vector'(\"" + new string('Z', type.Width) + "\")";
            var arguments = packed.Concat(Enumerable.Repeat(unused, ResolvedLogicModelMetadata.ReferenceSlotsPerNet))
                .Take(ResolvedLogicModelMetadata.ReferenceSlotsPerNet);
            return Unpack(type, "m31_resolve(" + string.Join(", ", arguments) + ", " + values.Count + ")");
        }

        private const string LargeResolver = """
type m31_slots is array (natural range <>) of std_ulogic_vector;
function m31_resolve_many(values: m31_slots) return std_ulogic_vector is
  variable result: std_ulogic_vector(values(values'left)'range);
  variable contributions: std_ulogic_vector(values'range);
begin
  for bit_index in result'range loop
    for slot in values'range loop
      contributions(slot) := values(slot)(bit_index);
    end loop;
    result(bit_index) := resolved(contributions);
  end loop;
  return result;
end function;
""" + "\n";

        private void Add(string value,IrElement? at=null,string key="Generated")
        {
            budget.Check(at??root,value.Length+1L);int size=Encoding.UTF8.GetByteCount(value);
            if(size>input.ExportEnvelope!.GeneratedBytes-bytes)throw Fail("GeneratedBytes","Complete generated RTL exceeds the selected byte budget.",at??root,VhdlStatus.ResourceLimit);
            if(at is not null){if(rows.Count>=input.ExportEnvelope!.Elements)throw Fail("MapEntries","Complete source intervals exceed the selected budget.",at,VhdlStatus.ResourceLimit);rows.Add((at,key,bytes,size,line));}
            output.Append(value);bytes+=size;line+=value.Count(c=>c=='\n');
        }
        private string Guard(IrElement at,string category,IrType rawType)
        {string id="g_"+IrIdentity.Hash(at.Id+"\n"+category);guards.TryAdd(id,(at,category,rawType));return id;}
        private sealed class ProcessText
        {
            internal readonly StringBuilder Body=new();
            internal readonly StringBuilder Procedures=new();
            internal readonly Dictionary<string,string> Declarations=new(StringComparer.Ordinal);
            internal readonly HashSet<string> Flags=new(StringComparer.Ordinal);
            internal void Declare(string name,string type)=>Declarations.TryAdd(name,"variable "+name+": "+type+";\n");
            internal void Emit(string text)=>Body.Append(text).Append('\n');
        }
        private string Expression(ProcessText text,IrProcess process,string expressionId,string scope,bool clocked,Dictionary<string,string> cache,int depth=0)
        {
            var e=graph[expressionId];budget.Check(e);if(depth>64)throw Fail("ExpressionDepth","M31 expression nesting exceeds64.",e,VhdlStatus.ResourceLimit);if(cache.TryGetValue(e.Id,out var ready))return ready;
            var a=e.Arguments.Select(id=>Expression(text,process,id,scope,clocked,cache,depth+1)).ToArray();
            void Bad(string condition,string category,string raw,IrType rawType)
            {string g=Guard(e,category,rawType),v="f_"+g,r="rf_"+g;text.Flags.Add(g);text.Declare(v,"boolean");text.Declare(r,"std_ulogic_vector("+(rawType.Width-1)+" downto 0)");text.Emit("if ("+condition+") and not "+v+" then "+r+" := "+Pack(rawType,raw)+"; end if;");text.Emit(v+" := "+v+" or ("+condition+");");}
            string Call(string f)=>f+"("+string.Join(", ",a)+")";
            string rhs;
            if(e.Op is IrOp.Read or IrOp.Q or IrOp.Local)
            {
                rhs=e.Op==IrOp.Local?input.Plan.Symbols[e.Target!]:clocked?Name(e.Target!):"b_"+Canonical(e.Target!);
                if(clocked&&(e.Op is IrOp.Read or IrOp.Q)&&Canonical(e.Target!)==Canonical(process.Clock!))rhs="'1'";
                if(e.Type.Domain==IrDomain.Binary2)Bad("not m31_known("+rhs+")","InvalidBinaryCarrier",rhs,e.Type);
                else if(e.Type.Domain is IrDomain.Logic4 or IrDomain.Bits4){Bad("not m31_four("+rhs+")","UnsupportedFourStateCarrier",rhs,e.Type);rhs="m31_clean4("+rhs+")";}
            }
            else if(ResolvedLogicBoundaries.IsConversion(e.Op))
            {
                var binding=boundaries[e.Id];var source=graph[e.Arguments[0]].Type;int target=e.Type.Domain==IrDomain.Binary2?2:e.Type.Domain==IrDomain.StdLogic9?9:4;
                string raw=Pack(source,a[0]),strict=Boolean(binding.Mode==ResolvedLogicConversionMode.Strict);
                Bad("not m31_conversion_ok("+raw+", "+target+", "+strict+")","UnrepresentableSymbol",a[0],source);
                rhs=Unpack(e.Type,"m31_convert("+raw+", "+target+", "+strict+", '"+(binding.Xmap??"X")+"')");
            }
            else if(ResolvedLogicTypes.IsNewDomain(e.Type.Domain)||e.Op==IrOp.ExactEqual&&ResolvedLogicTypes.IsNewDomain(graph[e.Arguments[0]].Type.Domain))
            {
                rhs=e.Op switch{
                    IrOp.Literal=>Literal(e.Type,e.Bits!),IrOp.Not=>"(not "+a[0]+")",IrOp.And=>"("+a[0]+" and "+a[1]+")",IrOp.Or=>"("+a[0]+" or "+a[1]+")",IrOp.Xor=>"("+a[0]+" xor "+a[1]+")",IrOp.ExactEqual=>Call("m31_exact"),IrOp.Mux=>Call("m31_mux"),
                    _=>throw Fail("UnsupportedOperation","No exact selected new-domain VHDL rule.",e)};
                if(e.Op==IrOp.Mux&&graph[e.Arguments[0]].Type.Domain!=IrDomain.Predicate)Bad("not m31_known("+a[0]+")","UnknownMuxControl",a[0],graph[e.Arguments[0]].Type);
            }
            else rhs=e.Op switch{
                IrOp.Literal=>Literal(e.Type,e.Bits!),IrOp.Not=>Call("chdl_not"),IrOp.And=>Call("chdl_and"),IrOp.Or=>Call("chdl_or"),IrOp.Xor=>Call("chdl_xor"),IrOp.Add=>Call("chdl_add"),IrOp.Equal=>Call("chdl_equal"),IrOp.ExactEqual=>Call("chdl_exact"),IrOp.Mux=>Call("chdl_mux"),
                IrOp.Is0 or IrOp.Is1 or IrOp.IsX or IrOp.IsZ=>"chdl_is("+a[0]+", '"+(e.Op==IrOp.Is0?"0":e.Op==IrOp.Is1?"1":e.Op==IrOp.IsX?"X":"Z")+"')",
                IrOp.Slice=>"chdl_slice("+a[0]+", "+e.High+", "+e.Low+")",IrOp.Concat=>Call("chdl_concat"),IrOp.ZeroExtend=>"chdl_zero("+a[0]+", "+e.Type.Width+")",IrOp.SignExtend=>"chdl_sign("+a[0]+", "+e.Type.Width+")",IrOp.Truncate=>"chdl_truncate("+a[0]+", "+e.Type.Width+")",
                IrOp.AsSigned=>"std_ulogic_vector(signed("+a[0]+"))",IrOp.AsUnsigned=>"std_ulogic_vector(unsigned("+a[0]+"))",
                IrOp.MultiplyFull=>"chdl_m15_multiply_full("+a[0]+", "+a[1]+", false)",IrOp.MultiplyNarrow=>"chdl_m15_multiply_narrow("+a[0]+", "+a[1]+", "+e.Type.Width+", false)",IrOp.ShiftLeft=>Call("chdl_m15_shift_left"),IrOp.LogicalShiftRight=>Call("chdl_m15_logical_shift_right"),IrOp.ArithmeticShiftRight=>Call("chdl_m15_arithmetic_shift_right"),
                _=>throw Fail("UnsupportedOperation","No exact selected inherited VHDL rule.",e)};
            string name="t_"+IrIdentity.Hash(scope+"\n"+e.Id);text.Declare(name,TypeText(e.Type));text.Emit(name+" := "+rhs+";");cache.Add(e.Id,name);return name;
        }
        private void Body(ProcessText text,IrProcess process,IEnumerable<IrStatement> body,bool clocked,int depth=0)
        {
            if(depth>64)throw Fail("StatementDepth","M31 statement nesting exceeds64.",process,VhdlStatus.ResourceLimit);
            foreach(var s in body)
            {
                budget.Check(s);string value=s.Kind==IrStatementKind.Release?Literal(input.Plan.Storage[s.Target!].Original.Type,new string('Z',input.Plan.Storage[s.Target!].Original.Type.Width)):
                    Expression(text,process,s.Value,s.Id,clocked,new(StringComparer.Ordinal));
                if(s.Kind==IrStatementKind.AssignLocal)text.Emit(input.Plan.Symbols[s.Target!]+" := "+value+";");
                else if(s.Kind is IrStatementKind.Drive or IrStatementKind.Next or IrStatementKind.Release)
                {text.Emit("d_"+Canonical(s.Target!)+" := "+value+";");if(!clocked)text.Emit("w_"+Canonical(s.Target!)+" := true;");}
                else if(s.Kind==IrStatementKind.If)
                {text.Emit("if "+value+" then");Body(text,process,s.WhenTrue,clocked,depth+1);if(s.WhenTrue.Count==0)text.Emit("null;");text.Emit("else");Body(text,process,s.WhenFalse,clocked,depth+1);if(s.WhenFalse.Count==0)text.Emit("null;");text.Emit("end if;");}
                else throw Fail("StatementKind","Unqualified selected statement.",s);
            }
        }
        private void DeclareProcess(ProcessText text,IEnumerable<IrProcess> processes,bool clocked)
        {
            foreach(var p in processes)
            {
                foreach(var l in p.Locals)text.Declare(input.Plan.Symbols[l.Id],TypeText(l.Type));
                foreach(var s in input.Plan.Storage.Values.Where(s=>!s.IsAlias&&s.OwnerId==p.Id))
                {text.Declare("d_"+s.CanonicalId,TypeText(s.Original.Type));if(!clocked)text.Declare("w_"+s.CanonicalId,"boolean");}
            }
        }
        private string FinishProcess(ProcessText text,string label,string sensitivity,string prefix,string suffix)
        {
            string reset=string.Concat(text.Flags.Order(StringComparer.Ordinal).Select(g=>"f_"+g+" := false;\nrf_"+g+" := (others=>'X');\n"));
            string publish=string.Concat(text.Flags.Order(StringComparer.Ordinal).Select(g=>g+" <= f_"+g+";\nr_"+g+" <= rf_"+g+";\n"));
            return label+": process("+sensitivity+")\n"+string.Concat(text.Declarations.OrderBy(p=>p.Key,StringComparer.Ordinal).Select(p=>p.Value))+text.Procedures+"begin\n"+prefix+reset+text.Body+publish+suffix+"end process;\n";
        }
        private void CombinationalBody(ProcessText text, IrProcess process)
        {
            if (!input.Model.ResolutionMetadata!.Large)
            {
                Body(text, process, process.Body, false);
                return;
            }
            // These are sequential calls over the same process-local snapshot.
            // Keeping each owner in its own procedure avoids one giant generated function.
            int start = text.Body.Length;
            Body(text, process, process.Body, false);
            string name = "m31_owner_" + process.Id;
            text.Procedures.Append("procedure ").Append(name).Append(" is\nbegin\n");
            if (text.Body.Length == start) text.Procedures.Append("null;\n");
            else text.Procedures.Append(text.Body, start, text.Body.Length - start);
            text.Procedures.Append("end procedure;\n");
            text.Body.Length = start;
            text.Emit(name + ";");
        }
        private string Combinational()
        {
            var processes=input.Plan.Processes.Where(p=>p.Kind==IrProcessKind.Combinational).ToArray();if(processes.Length==0)return "";
            var text=new ProcessText();DeclareProcess(text,processes,false);
            foreach(var s in input.Plan.Storage.Values.Where(s=>!s.IsAlias)) {text.Declare("b_"+s.CanonicalId,TypeText(s.Original.Type));text.Emit("b_"+s.CanonicalId+" := "+s.ValueName+";");}
            var owned=input.Plan.Storage.Values.Where(s=>!s.IsAlias&&s.Owner==VhdlCellOwner.Combinational).ToArray();
            foreach(var s in owned){text.Emit("d_"+s.CanonicalId+" := "+s.ValueName+";");text.Emit("w_"+s.CanonicalId+" := false;");}
            var driverOwners=input.Model.ResolutionMetadata!.Drivers.Select(d=>d.OwnerProcessId).ToHashSet(StringComparer.Ordinal);
            foreach(var p in processes.Where(p=>driverOwners.Contains(p.Id)))CombinationalBody(text,p);
            foreach(var s in owned.Where(s=>driverOwners.Contains(s.OwnerId!)))text.Emit("b_"+s.CanonicalId+" := d_"+s.CanonicalId+";");
            foreach(var n in input.Model.ResolutionMetadata.Nets)
            {
                var type=input.Plan.Storage[n.StorageId].Original.Type;
                string resolved=Resolve(type,n.DriverIds.Select(id=>"d_"+id).ToArray());
                text.Emit("b_"+n.StorageId+" := "+resolved+";");
            }
            foreach(var p in processes.Where(p=>!driverOwners.Contains(p.Id)))CombinationalBody(text,p);
            foreach(var s in owned)
            {
                string g=Guard(s.Original,"MissingDrive",s.Original.Type),f="f_"+g;text.Flags.Add(g);text.Declare(f,"boolean");text.Declare("rf_"+g,"std_ulogic_vector("+(s.Original.Type.Width-1)+" downto 0)");text.Emit(f+" := not w_"+s.CanonicalId+";");text.Emit("rf_"+g+" := "+Pack(s.Original.Type,"d_"+s.CanonicalId)+";");
                text.Emit(s.ValueName+" <= d_"+s.CanonicalId+";");
            }
            return FinishProcess(text,"m31_snapshot_round","all","","");
        }
        private string Clocked(IrProcess p)
        {
            var text=new ProcessText();DeclareProcess(text,[p],true);
            foreach(var s in input.Plan.Storage.Values.Where(s=>!s.IsAlias&&s.OwnerId==p.Id))text.Emit("d_"+s.CanonicalId+" := "+s.ValueName+";");
            Body(text,p,p.Body,true);
            foreach(var s in input.Plan.Storage.Values.Where(s=>!s.IsAlias&&s.OwnerId==p.Id))text.Emit(s.ValueName+" <= d_"+s.CanonicalId+";");
            string clock=Name(p.Clock!);return FinishProcess(text,input.Plan.Symbols[p.Id],clock,"if "+clock+"'event and "+clock+"='1' and "+clock+"'last_value='0' then\n","end if;\n");
        }
        internal VhdlEmission Run()
        {
            budget.Check(root);string comb=Combinational();var clocked=input.Plan.Processes.Where(p=>p.Kind==IrProcessKind.Clocked).Select(p=>(Process:p,Text:Clocked(p))).ToArray();
            int observeWidth=input.Model.Storage.Sum(s=>s.Type.Width);var layout=Describe(input.Plan,input.Model.Sources.Count,observeWidth);
            string context=string.Join('\n',input.Plan.ContextClauses)+"\n";
            Add("-- chdl.profile "+input.ExportEnvelope!.Profile+"\n"+VhdlLayout.Marker+CanonicalJson.Canonical(layout)+"\n");
            foreach(var e in Elements(input.Model))Add("-- m31.native "+e.Id+" "+VhdlNativeRegisters.Kind(e)+"\n",e,"NativeCatalogAssociation");
            Add(context+"entity "+input.Plan.EntityName+" is\nport(\n");
            foreach(var s in input.Plan.Storage.Values.Where(s=>s.Port!=VhdlPortDirection.Internal).OrderBy(s=>s.Original.Id,StringComparer.Ordinal))
                Add(s.Name+": "+(s.Port==VhdlPortDirection.Input?"in ":"out ")+TypeText(s.Original.Type)+" := "+Literal(s.Original.Type,Initial(s.Original))+";\n",s.Original,"PortDeclaration");
            Add(VhdlLayout.ObservationPort+": out std_ulogic_vector("+(observeWidth-1)+" downto 0)\n);\nend entity;\n"+context+"architecture rtl of "+input.Plan.EntityName+" is\n");
            if (input.Model.ResolutionMetadata!.Nets.Any(n => n.DriverIds.Count > ResolvedLogicModelMetadata.ReferenceSlotsPerNet))
                Add(LargeResolver);
            var resolutionNets = input.Model.ResolutionMetadata.Nets.ToDictionary(n => n.StorageId, StringComparer.Ordinal);
            foreach(var s in input.Plan.Storage.Values.Where(s=>!s.IsAlias&&s.Port!=VhdlPortDirection.Input).OrderBy(s=>s.Original.Id,StringComparer.Ordinal))
            {
                bool net=s.Original.Kind==IrStorageKind.Resolved;string initial=Initial(s.Original);
                if(net){var n=resolutionNets[s.Original.Id];
                    initial=Resolve(s.Original.Type,n.DriverIds.Select(id=>Literal(s.Original.Type,input.Plan.Storage[id].Original.Initial!)).ToArray());
                }else initial=Literal(s.Original.Type,initial);
                Add("signal "+s.ValueName+": "+TypeText(s.Original.Type,net)+" := "+initial+";\n",s.Original,net?"ResolvedInitialFromFixedSlots":"ValueDeclaration");
            }
            foreach(var s in input.Plan.Storage.Values.Where(s=>s.IsAlias&&s.Port==VhdlPortDirection.Internal).OrderBy(s=>s.Original.Id,StringComparer.Ordinal))
                Add("signal "+s.Name+": "+TypeText(s.Original.Type)+" := "+Literal(s.Original.Type,Initial(s.Original))+";\n",s.Original,"TransparentAliasDeclaration");
            foreach(var pair in guards.OrderBy(g=>g.Key,StringComparer.Ordinal))Add("signal "+pair.Key+": boolean := false;\nsignal r_"+pair.Key+": std_ulogic_vector("+(pair.Value.RawType.Width-1)+" downto 0) := (others=>'X');\n",pair.Value.At,"EvaluationGuardFlag");
            Add("begin\n");
            foreach(var s in input.Plan.Storage.Values.Where(s=>s.Port==VhdlPortDirection.Output).OrderBy(s=>s.Original.Id,StringComparer.Ordinal))Add(s.Name+" <= "+s.ValueName+";\n",s.Original,"OutputPin");
            foreach(var s in input.Plan.Storage.Values.Where(s=>s.IsAlias&&s.Port==VhdlPortDirection.Internal).OrderBy(s=>s.Original.Id,StringComparer.Ordinal))Add(s.Name+" <= "+s.ValueName+";\n",s.Original,"TransparentCanonicalAlias");
            foreach(var n in input.Model.ResolutionMetadata!.Nets)
            {
                var s=input.Plan.Storage[n.StorageId];
                if(n.DriverIds.Count==0)Add(s.ValueName+" <= "+Literal(s.Original.Type,new string('Z',s.Original.Type.Width))+";\n",s.Original,"ExplicitEmptyZProjection");
                foreach(string slot in n.DriverIds)Add(s.ValueName+" <= "+Name(slot)+";\n",input.Plan.Storage[slot].Original,"PermanentResolvedContribution");
            }
            if(comb.Length!=0)Add(comb,root,"OrderedSnapshotRound");foreach(var p in clocked)Add(p.Text,p.Process,"ExactClockedProcess");
            Add("m31_observation_guards: postponed process(all)\nbegin\n");
            void StorageGuard(VhdlStoragePlan s)
            {
                string? predicate=s.Original.Type.Domain==IrDomain.Binary2?"m31_known":s.Original.Type.Domain is IrDomain.Logic4 or IrDomain.Bits4?"m31_four":null;
                if(predicate is not null)Add("assert "+predicate+"("+s.ValueName+") report \"CHDL_M31_REFUSAL|"+(s.Original.Type.Domain==IrDomain.Binary2?"InvalidBinaryCarrier":"UnsupportedFourStateCarrier")+"|"+s.Original.Id+"|\" & to_string("+Pack(s.Original.Type,s.ValueName)+") severity failure;\n",s.Original,"PostponedStorageDomain");
            }
            // Invalid external source carriers precede their computed effects;
            // an active strict/mux refusal precedes downstream placeholder X.
            foreach(var s in input.Plan.Storage.Values.Where(s=>!s.IsAlias&&s.Original.Kind==IrStorageKind.Input).OrderBy(s=>s.Original.Id,StringComparer.Ordinal))StorageGuard(s);
            foreach(var d in input.Model.ClockMetadata?.Domains??Array.Empty<MultiClockDomain>())foreach(string id in new[]{d.ClockId,d.ResetRequestId})Add("assert m31_known("+Name(id)+") report \"CHDL_M31_REFUSAL|InvalidBinaryCarrier|"+id+"|\" & to_string(m31_pack("+Name(id)+")) severity failure;\n",input.Plan.Storage[id].Original,"KnownClockResetGuard");
            foreach(var pair in guards.OrderBy(g=>g.Value.Code=="UnrepresentableSymbol"?0:g.Value.Code=="UnknownMuxControl"?1:2).ThenBy(g=>g.Key,StringComparer.Ordinal))Add("assert not "+pair.Key+" report \"CHDL_M31_REFUSAL|"+pair.Value.Code+"|"+pair.Value.At.Id+"|\" & to_string(r_"+pair.Key+") severity failure;\n",pair.Value.At,"SourceBoundPostponedGuard");
            foreach(var s in input.Plan.Storage.Values.Where(s=>!s.IsAlias&&s.Original.Kind!=IrStorageKind.Input).OrderBy(s=>s.Original.Id,StringComparer.Ordinal))StorageGuard(s);
            Add("end process;\n");
            var observed = input.Plan.Storage.Values.OrderBy(s => s.Original.Id, StringComparer.Ordinal);
            if (input.Model.ResolutionMetadata.Large)
            {
                int remaining = observeWidth;
                foreach (var storage in observed)
                {
                    int high = remaining - 1;
                    remaining -= storage.Original.Type.Width;
                    Add(VhdlLayout.ObservationPort + "(" + high + " downto " + remaining + ") <= " +
                        Pack(storage.Original.Type, storage.ValueName) + ";\n");
                }
            }
            else Add(VhdlLayout.ObservationPort+" <= "+string.Join(" & ",observed.Select(s=>Pack(s.Original.Type,s.ValueName)))+";\n");
            Add("end architecture;\n");
            byte[] data=Encoding.UTF8.GetBytes(output.ToString());
            var file=input.ExportEnvelope!.Large ? GeneratedVhdlFile.ForLargeComposition(input.Plan.File,data) : new GeneratedVhdlFile(input.Plan.File,data);var files=new[]{VhdlHelpers.File,VhdlStructuredHelpers.File,VhdlResolvedLogicHelpers.File,file}.OrderBy(f=>f.Path,StringComparer.Ordinal).ToArray();
            if(files.Sum(f=>(long)f.ByteLength)>input.ExportEnvelope.GeneratedBytes)throw Fail("GeneratedBytes","Complete generated helpers and root exceed the selected byte budget.",root,VhdlStatus.ResourceLimit);
            var sourceLengths=input.Model.Sources.ToDictionary(s=>s.Path,s=>s.Utf16Length,StringComparer.Ordinal);var instances=input.Model.Instances.ToDictionary(i=>i.Instance,i=>i.Id,StringComparer.Ordinal);
            object Span(IrSource s)=>new{path=s.Path,hash=s.Hash,sourceUtf16Length=sourceLengths[s.Path],start=s.Start,length=s.Length};
            var mappings=rows.Select(r=>new {elementId=r.Element.Id,instanceId=instances[r.Element.Instance],kind=VhdlNativeRegisters.Kind(r.Element),key=r.Key,
                type=r.Element is IrStorage s?Type(s.Type):r.Element is IrExpression x?Type(x.Type):r.Element is IrLocal l?Type(l.Type):null,
                canonicalCellId=r.Element is IrStorage cell?Canonical(cell.Id):null,source=Span(r.Element.Source),
                generated=new{file=file.Path,hash=file.Hash,fileByteLength=file.ByteLength,startByte=r.Start,lengthBytes=r.Length,line=r.Line,column=1}}).ToArray();
            var map=VhdlResolvedLogicWire.CreateMap(input,files,mappings,token);
            var manifest=VhdlResolvedLogicWire.CreateManifest(input,request,map,files);
            var emission=new VhdlEmission(files,map,manifest);
            _=Inspect(emission);
            budget.Check(root, 0);
            return emission;
        }
    }
}
