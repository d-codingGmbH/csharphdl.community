using System.Diagnostics;
using System.Text;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Protocol;

namespace CSharpHDL.Vhdl;

internal static partial class VhdlResolvedLogicBackend
{
    internal static VhdlAdmissionException Fail(string code, string message, IrElement at, VhdlStatus status = VhdlStatus.UnsupportedModel)
        => new(code, message, status, at.Id, at.Instance, at.Source);
    internal static IEnumerable<IrStatement> Statements(IEnumerable<IrStatement> body)
    { foreach (var s in body) { yield return s; foreach (var c in Statements(s.WhenTrue)) yield return c; foreach (var c in Statements(s.WhenFalse)) yield return c; } }
    internal static IReadOnlyList<IrElement> Elements(HardwareModel model)
        => model.Instances.Cast<IrElement>().Concat(model.Storage).Concat(model.Expressions).Concat(model.Processes).Concat(model.Connections)
            .Concat(model.Processes.SelectMany(p=>p.Locals)).Concat(model.Processes.SelectMany(p=>Statements(p.Body))).ToArray();
    // C# int shift counts are UInt32 control literals, not wider data words.
    private static HashSet<string> ShiftCountLiterals(HardwareModel model)
    {
        var candidates = model.Expressions.Where(e => e.Op == IrOp.Literal &&
            e.Type.Domain == IrDomain.Bits4 && e.Type.Width == 32 && !e.Type.Signed &&
            e.Arguments.Count == 0 && e.Target is null && e.High == 0 && e.Low == 0 &&
            e.Bits is { Length: 32 } bits && bits.All(c => c is '0' or '1') &&
            bits.Take(27).All(c => c == '0')).Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.Ordinal);
        var rejected = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in model.Expressions)
            for (int i = 0; i < e.Arguments.Count; i++)
                if (candidates.Contains(e.Arguments[i]))
                {
                    used.Add(e.Arguments[i]);
                    if (i != 1 || e.Arguments.Count != 2 || e.Op is not (IrOp.ShiftLeft or IrOp.LogicalShiftRight))
                        rejected.Add(e.Arguments[i]);
                }
        foreach (var p in model.Processes)
            foreach (var s in Statements(p.Body))
                if (candidates.Contains(s.Value)) rejected.Add(s.Value);
        candidates.IntersectWith(used);
        candidates.ExceptWith(rejected);
        return candidates;
    }
    internal static object Type(IrType type) => new { width=type.Width, signed=type.Signed, domain=type.Domain.ToString() };
    internal static string TypeText(IrType type, bool resolved = false) => resolved
        ? type.Domain == IrDomain.Logic4 ? "std_logic" : "std_logic_vector("+(type.Width-1)+" downto 0)"
        : new VhdlTypePlan(type, true).Declaration;
    internal static string Literal(IrType type, string bits) => type.Domain == IrDomain.Predicate ? bits=="1"?"true":"false"
        : type.Domain==IrDomain.Logic4 ? "'"+bits+"'" : "std_ulogic_vector'(\""+bits+"\")";
    internal static string Initial(IrStorage s) => s.Initial ?? new string(s.Type.Domain==IrDomain.StdLogic9?'U':'X',s.Type.Width);
    internal static string Pack(IrType type, string value) => type.Domain==IrDomain.Logic4?"m31_pack("+value+")":value;
    internal static string Unpack(IrType type, string value) => type.Domain==IrDomain.Logic4?"m31_scalar("+value+")":value;
    internal static string Boolean(bool value) => value ? "true" : "false";
    internal static JsonElement Data(object value)=>JsonSerializer.SerializeToElement(value);
    internal sealed class Budget(VerifiedVhdlModel input, CancellationToken token)
    {
        private readonly Stopwatch timer=Stopwatch.StartNew(); private long work;
        internal void Check(IrElement at,long amount=1)
        {
            if(token.IsCancellationRequested)throw Fail("Canceled","M31 VHDL lowering canceled.",at,VhdlStatus.Canceled);
            var limits=input.Configuration.GetProperty("limits");
            if(amount<0 || amount>limits.GetProperty("maxLoweringWork").GetInt64()-work || timer.ElapsedMilliseconds>limits.GetProperty("maxLoweringMilliseconds").GetInt32())
                throw Fail("LoweringBudget","Complete M31 VHDL lowering exceeds its finite work/time budget.",at,VhdlStatus.ResourceLimit);
            work+=amount;
        }
    }
    internal static string[] CombinationalOrder(HardwareModel model,IReadOnlyDictionary<string,string> canonical,Action<long> charge)
    {
        void Check()=>charge(1);
        var graph=model.Expressions.ToDictionary(e=>e.Id,StringComparer.Ordinal);
        var cells=model.Storage.ToDictionary(e=>e.Id,StringComparer.Ordinal);
        var dependencies=new Dictionary<string,HashSet<string>>(StringComparer.Ordinal);
        foreach(var p in model.Processes.Where(p=>p.Kind==IrProcessKind.Combinational))
        {
            var locals=new Dictionary<string,HashSet<string>>(StringComparer.Ordinal);var writes=new Dictionary<string,HashSet<string>>(StringComparer.Ordinal);
            void Analyze(IEnumerable<IrStatement> body,HashSet<string> controls)
            {
                foreach(var s in body)
                {
                    Check(); var cache=new Dictionary<string,HashSet<string>>(StringComparer.Ordinal);
                    HashSet<string> Reads(string id)
                    {Check();if(cache.TryGetValue(id,out var found))return found;var e=graph[id];var result=e.Op is IrOp.Read or IrOp.Q?new HashSet<string>([canonical[e.Target!]],StringComparer.Ordinal):e.Op==IrOp.Local?new HashSet<string>(locals[e.Target!],StringComparer.Ordinal):e.Arguments.SelectMany(Reads).ToHashSet(StringComparer.Ordinal);cache.Add(id,result);return result;}
                    var value=s.Kind==IrStatementKind.Release?new HashSet<string>(StringComparer.Ordinal):Reads(s.Value);value.UnionWith(controls);
                    if(s.Kind==IrStatementKind.AssignLocal)locals[s.Target!]=value;
                    else if(s.Kind is IrStatementKind.Drive or IrStatementKind.Release){if(writes.TryGetValue(canonical[s.Target!],out var previous))value.UnionWith(previous);writes[canonical[s.Target!]]=value;}
                    else if(s.Kind==IrStatementKind.If){var before=locals.ToDictionary(k=>k.Key,k=>new HashSet<string>(k.Value,StringComparer.Ordinal),StringComparer.Ordinal);Analyze(s.WhenTrue,value);var yes=locals.ToDictionary(k=>k.Key,k=>new HashSet<string>(k.Value,StringComparer.Ordinal),StringComparer.Ordinal);locals=before;Analyze(s.WhenFalse,value);foreach(var l in yes)if(locals.TryGetValue(l.Key,out var no))no.UnionWith(l.Value);else locals[l.Key]=l.Value;}
                    else throw Fail("StatementKind","Unqualified combinational statement.",s);
                }
            }
            Analyze(p.Body,[]);foreach(var w in writes)dependencies.Add(w.Key,w.Value);
        }
        foreach(var n in model.ResolutionMetadata.Nets)dependencies.Add(n.StorageId,n.DriverIds.ToHashSet(StringComparer.Ordinal));
        var done=new HashSet<string>(StringComparer.Ordinal);var active=new HashSet<string>(StringComparer.Ordinal);var order=new List<string>();
        void Visit(string id,int depth){Check();if(depth>64)throw Fail("CombinationalDepth","Whole canonical DAG exceeds depth64.",cells[id],VhdlStatus.ResourceLimit);if(done.Contains(id))return;if(!active.Add(id))throw Fail("CombinationalCycle","The selected snapshot projection requires an acyclic canonical graph.",cells[id]);if(dependencies.TryGetValue(id,out var reads))foreach(var r in reads.Order(StringComparer.Ordinal))Visit(r,depth+1);active.Remove(id);done.Add(id);if(dependencies.ContainsKey(id))order.Add(id);}
        foreach(string id in dependencies.Keys.Order(StringComparer.Ordinal))Visit(id,0);
        return order.ToArray();
    }
    internal static VerifiedVhdlModel Admit(HardwareModel model,IReadOnlyDictionary<string,IrSourceFile> current,VhdlDocument request,CancellationToken token,VhdlExportEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(model);ArgumentNullException.ThrowIfNull(current);ArgumentNullException.ThrowIfNull(request);
        VhdlResolvedLogicWire.ValidateRequest(request,envelope); token.ThrowIfCancellationRequested();
        var root=model.Instances.FirstOrDefault(i=>i.Instance==model.Root)??throw new VhdlContractException("NativeRoot","Actual root required.",VhdlStatus.RejectedModel);
        var timer=Stopwatch.StartNew(); long work=0;
        void Check(long amount=1)
        { if(token.IsCancellationRequested)throw Fail("Canceled","M31 admission canceled.",root,VhdlStatus.Canceled); if(amount > (envelope.Large ? 100000000L : 2000000L)-work || timer.ElapsedMilliseconds > (envelope.Large ? 120000 : 5000))throw Fail("AdmissionBudget","Complete admission exceeds its finite work/time cap.",root,VhdlStatus.ResourceLimit);work+=amount; }
        if(!IrProfile.IsM31(model.Profile)||model.Metadata is null||model.ResolutionMetadata is null||model.MemoryMetadata is not null||model.RegisterMetadata is not null)
            throw Fail("NativeProfile","Exact M31 native resolution metadata required.",root);
        int instanceCap=request.Data.GetProperty("configuration").GetProperty("limits").GetProperty("maxInstances").GetInt32();
        bool expanded=envelope.Large && instanceCap>64;
        int sourceCap=expanded ? MultiClockMetadata.MaximumResolvedSourceFiles : 64;
        int sourceTextCap=expanded ? MultiClockMetadata.MaximumResolvedSourceCharacters : 1048576;
        if(current.Count>sourceCap||model.Sources.Count>sourceCap)
            throw Fail("SourceCount",$"Current source closure has {current.Count} files and admits at most {sourceCap}.",root,VhdlStatus.ResourceLimit);
        if(model.Instances.Count>instanceCap||model.Storage.Count < 1 || model.Storage.Count > envelope.Storage || model.Processes.Count > envelope.Processes || model.Expressions.Count > envelope.Elements)
            throw Fail("ModelBudget","Complete selected M31 model exceeds finite counts.",root,VhdlStatus.ResourceLimit);
        var sourceEntries=new Dictionary<string,IrSourceFile>(StringComparer.Ordinal); long sourceChars=0;
        foreach(var p in current)
        {
            Check();
            if(p.Value is null||p.Key!=p.Value.Path||!sourceEntries.TryAdd(p.Key,p.Value))throw Fail("CurrentSource","Distinct actual current-source catalog required.",root,VhdlStatus.RejectedModel);
            sourceChars+=p.Value.Utf16Length;
            if(p.Value.Utf16Length>1048576||sourceChars>sourceTextCap)
                throw Fail("SourceBudget",$"Current source closure uses {sourceChars} UTF-16 units with a {sourceTextCap}-unit total limit and a 1048576-unit per-file limit.",root,VhdlStatus.ResourceLimit);
        }
        var findings=IrVerifier.Verify(model,sourceEntries,token,new IrVerificationLimits(4096,envelope.Elements,64));
        if(findings.Count!=0)
        {
            var finding = findings[0];
            bool stale = finding.Code.Contains("Stale", StringComparison.Ordinal) || finding.Code.Contains("Current", StringComparison.Ordinal);
            var status = stale ? VhdlStatus.StaleSource : VhdlStatus.RejectedModel;
            string code = "NativeIR." + finding.Code;
            throw new VhdlAdmissionException(code, "Native current-source verification rejected M31 export. " +
                finding.FormatDiagnostic(code, status.ToString()), status, finding.Element, root.Instance, finding.Source);
        }
        var elements=Elements(model); Check(elements.Count+model.Metadata.ItemCount+model.ResolutionMetadata.ItemCount);
        if(elements.Count+model.Metadata.ItemCount+model.ResolutionMetadata.ItemCount>envelope.Elements)throw Fail("ModelElements","Whole native catalog exceeds the selected cap.",root,VhdlStatus.ResourceLimit);
        var shiftCounts=ShiftCountLiterals(model);
        foreach(var e in elements)
        {
            Check(e.Key.Length+e.Instance.Length+e.Source.Path.Length+1L);
            if(e.Instance.Split('/').Length>16||e.Key.Length>4096||e.Source.Path.Length>512)throw Fail("DeclarationBudget","Bounded native declarations required.",e,VhdlStatus.ResourceLimit);
            IrType? t=e switch { IrStorage s=>s.Type,IrExpression x=>x.Type,IrLocal l=>l.Type,_=>null };
            if(t is not null&&(t.Width is <1 or >8||t.Signed)&&!(e is IrExpression&&shiftCounts.Contains(e.Id)))throw Fail("M31TypeProjection","This direct M31 VHDL route supports unsigned widths 1..8 only.",e);
            if(e is IrStorage predicateCell&&predicateCell.Type.Domain==IrDomain.Predicate)throw Fail("PredicateStorage","Predicate values are internal locals/expressions in this direct route.",predicateCell);
        }
        var cells=model.Storage.ToDictionary(s=>s.Id,StringComparer.Ordinal); var incoming=model.Connections.ToDictionary(c=>c.To,c=>c.From,StringComparer.Ordinal);
        var canonical=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var cell in model.Storage)
        {string id=cell.Id;int depth=0;while(incoming.TryGetValue(id,out var from)){Check();if(++depth>model.Storage.Count)throw Fail("AliasCycle","Alias cycle rejected.",cell,VhdlStatus.RejectedModel);id=from;}canonical.Add(cell.Id,id);}
        var graph=model.Expressions.ToDictionary(e=>e.Id,StringComparer.Ordinal);var owners=new Dictionary<string,IrProcess>(StringComparer.Ordinal);
        foreach(var p in model.Processes)foreach(var s in Statements(p.Body))
        {
            Check(); if(s.Kind is IrStatementKind.Drive or IrStatementKind.Next or IrStatementKind.Release)
            {string id=canonical[s.Target!];if(owners.TryGetValue(id,out var old)&&old.Id!=p.Id)throw Fail("CanonicalWriterConflict","Canonical owner conflict.",s,VhdlStatus.RejectedModel);owners[id]=p;
             if(s.Kind==IrStatementKind.Release&&cells[id].Type.Domain==IrDomain.Binary2)throw Fail("UnsupportedBinaryRelease","Binary2 has no released Z contribution.",s);}
        }
        foreach(var s in model.Storage.Where(s=>canonical[s.Id]==s.Id&&s.Type.Domain==IrDomain.Binary2&&s.Kind!=IrStorageKind.Input&&s.Kind!=IrStorageKind.Resolved&&s.Initial is null))
            throw Fail("MissingBinaryInitialization","Every ordinary noninput Binary2 cell requires explicit Initial in this HDL route.",s);
        foreach(var n in model.ResolutionMetadata.Nets)
            if(cells[n.StorageId].Type.Domain==IrDomain.Binary2&&n.DriverIds.Count!=1)throw Fail(n.DriverIds.Count==0?"EmptyBinaryDriverSet":"MultipleBinaryDrivers","Direct Binary2 HDL projection requires exactly one permanent driver.",cells[n.StorageId]);
        var clocks=model.Processes.Where(p=>p.Kind==IrProcessKind.Clocked).Select(p=>canonical[p.Clock!]).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        int clockCap=expanded ? MultiClockMetadata.MaximumResolvedRoots : 2;
        if(clocks.Length>clockCap)throw Fail("ClockDomain",$"The selected VHDL projection admits at most {clockCap} actual roots.",root);
        VhdlResolvedLogicWire.VerifyClockRoots(model,clocks,canonical);
        foreach(string clock in clocks)if(cells[clock].Kind!=IrStorageKind.Input||cells[clock].Instance!=model.Root||!cells[clock].Type.Equals(IrType.Logic))throw Fail("ClockRoot","Known Logic4 root input required.",cells[clock]);
        var processes=model.Processes.ToDictionary(p=>p.Id,StringComparer.Ordinal);
        foreach(var e in model.Expressions.Where(e=>e.Op is IrOp.Read or IrOp.Q))
        { Check();var p=processes[e.Process];string id=canonical[e.Target!];if(clocks.Contains(id,StringComparer.Ordinal)&&(p.Kind!=IrProcessKind.Clocked||canonical[p.Clock!]!=id))throw Fail("ClockAsData","This selected HDL observation profile excludes unrelated root-clock data dependencies.",e,VhdlStatus.UnsupportedComparison);}
        var order=CombinationalOrder(model,canonical,amount=>Check(amount));
        var expected=VhdlResolvedLogicWire.ModelIdentity(model,envelope,token);
        if(CanonicalJson.Canonical(expected)!=CanonicalJson.Canonical(request.Data.GetProperty("model")))throw Fail("ForeignContext","Request differs from actual complete native/source context.",root,VhdlStatus.ForeignContext);
        var symbols=elements.ToDictionary(e=>e.Id,e=>VhdlNames.For(e is IrStorage?"v":e is IrProcess?"p":e is IrLocal?"l":e is IrExpression?"e":e is IrInstance?"i":"s",e),StringComparer.Ordinal);
        var bindings=model.Storage.ToDictionary(s=>s.Id,s=>{var c=cells[canonical[s.Id]];var owner=owners.GetValueOrDefault(c.Id);var port=s.Instance==model.Root&&s.Kind==IrStorageKind.Input?VhdlPortDirection.Input:s.Instance==model.Root&&s.Kind==IrStorageKind.Output?VhdlPortDirection.Output:VhdlPortDirection.Internal;string valueName=c.Instance==model.Root&&c.Kind==IrStorageKind.Output?"o_"+c.Id:symbols[c.Id];return new VhdlStoragePlan(s,symbols[s.Id],c.Id,symbols[c.Id],port,c.Kind==IrStorageKind.Resolved?VhdlCellOwner.Resolver:c.Kind==IrStorageKind.Input?VhdlCellOwner.ExternalInput:owner is null?VhdlCellOwner.Unwritten:owner.Kind==IrProcessKind.Clocked?VhdlCellOwner.Clocked:VhdlCellOwner.Combinational,owner?.Id,valueName);},StringComparer.Ordinal);
        string entity="m_"+VhdlNames.Stem(root.Key.Split('.').Last())+"_"+model.Id,file="rtl/"+entity+".vhd";var identity=VhdlResolvedLogicWire.Identity(request.Data);
        var shape=Data(new {profile=envelope.Profile,nativeCanonicalIr=CanonicalIr.Serialize(model,token),entity,architecture="rtl",library="chdl_work",clockId=clocks.Length==1?clocks[0]:null,
            files=new[]{VhdlHelpers.File.Path,VhdlStructuredHelpers.File.Path,VhdlResolvedLogicHelpers.File.Path,file},
            valueProjection="Logic4Scalar_NewBinary2AndStdLogic9Vectors",scheduler="DriverCommonOldBank_IEEEFixedSlotSnapshot_SinkCommonPostDriverBank_DeferredPublication",
            storage=bindings.Values.OrderBy(b=>b.Original.Id,StringComparer.Ordinal).Select(b=>new {elementId=b.Original.Id,canonicalCellId=b.CanonicalId,name=b.Name,valueName=b.ValueName,type=Type(b.Original.Type),port=b.Port.ToString(),owner=b.Owner.ToString(),ownerId=b.OwnerId}),
            processes=model.Processes.Select(p=>p.Id).Order(StringComparer.Ordinal),combinationalOrder=order,clockDomains=VhdlResolvedLogicWire.ClockCatalog(model),processDomains=VhdlResolvedLogicWire.ProcessDomains(model),resolutionCatalog=VhdlResolvedLogicWire.ResolutionCatalog(model),boundaries=VhdlResolvedLogicWire.BoundaryCatalog(model)});
        var instances=model.Instances.ToDictionary(i=>i.Instance,i=>i.Id,StringComparer.Ordinal);var regions=elements.Select(e=>new VhdlOriginRegion(e.Id,instances[e.Instance],VhdlNativeRegisters.Kind(e),symbols[e.Id],file,e.Source));
        var plan=new VhdlExportPlan(entity,file,bindings,symbols,model.Processes.OrderBy(p=>p.Id,StringComparer.Ordinal),order,regions,clocks.Length==1?clocks[0]:null,shape,identity,work,0,m31:true,envelope:envelope);
        Check();return new(model,identity,plan,request.Data.GetProperty("configuration"),envelope);
    }
}
