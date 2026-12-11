using System.Text;
using System.Text.Json;
using CSharpHDL.Model;

namespace CSharpHDL.Verilog.Physical;

/// <summary>Pure physical RTL export from the full verified IR. No file, compiler, process or device access.</summary>
public static class PhysicalVerilogExporter
{
    private static readonly UTF8Encoding Utf8=new(false,true);
    public static PhysicalVerilogResult Export(HardwareModel model,IReadOnlyDictionary<string,IrSourceFile> currentSourceCatalog,
        IReadOnlyDictionary<string,string> currentRawSourceHashes,string profileId,CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(model);ArgumentNullException.ThrowIfNull(currentSourceCatalog);ArgumentNullException.ThrowIfNull(currentRawSourceHashes);
        var elements=new List<IrElement>();var root=model.Instances.FirstOrDefault(i=>i.Instance==model.Root);
        PhysicalVerilogResult Reject(string status,IEnumerable<PhysicalVerilogDiagnostic> diagnostics)=>
            new(profileId==PhysicalVerilogProfile.LargeId?profileId:PhysicalVerilogProfile.Id,status,null,null,null,null,diagnostics);
        PhysicalVerilogDiagnostic Diagnostic(string code,string message,IrElement? at)=>new(code,message,at?.Id??model.Id,at?.Instance??model.Root,at?.Source??root?.Source);
        try
        {
            token.ThrowIfCancellationRequested();
            var limits=profileId switch
            {
                PhysicalVerilogProfile.Id=>PhysicalVerilogProfile.Reference,
                PhysicalVerilogProfile.LargeId=>PhysicalVerilogProfile.Large,
                _=>throw new PhysicalExportException("PhysicalProfile","Explicit versioned binary physical profile is required.",root)
            };
            if(IrProfile.IsAsyncRegisterReset(model.Profile))throw new PhysicalExportException("PhysicalAsyncResetProfile","Asynchronous register resets require an explicitly qualified physical export profile.",root);
            long metadata=0;
            void Text(string? value,IrElement? at)
            {
                token.ThrowIfCancellationRequested();
                if(value is null)return;
                if(value.Length>limits.IrBytes)throw new PhysicalExportException("IrByteLimit","IR metadata exceeds the bounded physical profile.",at,"ResourceLimit");
                metadata+=Utf8.GetByteCount(value);if(metadata>limits.IrBytes)throw new PhysicalExportException("IrByteLimit","Aggregate IR metadata exceeds the bounded physical profile.",at,"ResourceLimit");
            }
            void Add(IrElement element)
            {
                if(elements.Count>=limits.Elements)throw new PhysicalExportException("ElementLimit",FormattableString.Invariant($"Complete IR/local/statement inventory exceeds {limits.Elements} elements."),element,"ResourceLimit");
                elements.Add(element);Text(element.Id,element);Text(element.Instance,element);Text(element.Key,element);
                if(element.Source is{} s){Text(s.Path,element);Text(s.Hash,element);Text(s.Declaration,element);}
            }
            void Body(IEnumerable<IrStatement> body,int depth)
            {
                foreach(var statement in body){if(depth>PhysicalVerilogProfile.MaxDepth)throw new PhysicalExportException("DepthLimit","Statement depth exceeds 128.",statement,"ResourceLimit");Add(statement);Text(statement.Value,statement);Text(statement.Target,statement);Body(statement.WhenTrue,depth+1);Body(statement.WhenFalse,depth+1);}
            }
            Text(model.Id,root);Text(model.Root,root);
            foreach(var s in model.Sources){Text(s.Path,root);Text(s.Hash,root);}
            foreach(var item in model.Instances)Add(item);
            foreach(var item in model.Storage){Add(item);Text(item.Initial,item);}
            foreach(var item in model.Expressions){Add(item);Text(item.Process,item);Text(item.Target,item);Text(item.Bits,item);foreach(string argument in item.Arguments)Text(argument,item);}
            foreach(var item in model.Processes){Add(item);Text(item.Clock,item);foreach(var local in item.Locals)Add(local);Body(item.Body,0);}
            foreach(var item in model.Connections){Add(item);Text(item.From,item);Text(item.To,item);}
            if(model.Sources.Count<1||model.Sources.Count>limits.Sources||currentSourceCatalog.Count!=model.Sources.Count||currentRawSourceHashes.Count!=model.Sources.Count)
                throw new PhysicalExportException("CurrentSources","Exact current catalog and separately retained raw hash set are required.",root);
            var sourceIdentities=new List<PhysicalVerilogSourceIdentity>();
            foreach(var file in model.Sources.OrderBy(s=>s.Path,StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                if(!currentSourceCatalog.TryGetValue(file.Path,out var current)||current is null||current.Path!=file.Path||current.Hash!=file.Hash||current.Utf16Length!=file.Utf16Length)
                    throw new PhysicalExportException("StaleSource","The model source differs from the current source catalog.",root);
                if(!currentRawSourceHashes.TryGetValue(file.Path,out string? raw)||raw is null||raw.Length!=64||raw.Any(c=>!(c is >= '0' and <= '9' or >= 'a' and <= 'f')))
                    throw new PhysicalExportException("RawSourceHash","Every exact current source path needs a separately retained lowercase SHA-256.",root);
                sourceIdentities.Add(new(file.Path,current.Hash,raw,current.Utf16Length));
            }
            var findings=IrVerifier.Verify(model,currentSourceCatalog,token,new(limits.Width,limits.Elements,PhysicalVerilogProfile.MaxDepth));
            if(findings.Count!=0)return Reject("Rejected",findings.Take(64).Select(f=>new PhysicalVerilogDiagnostic("Ir:"+f.Code,f.Message,f.Element,model.Root,f.Source)));
            string canonical=CanonicalIr.Serialize(model,token);
            if(Utf8.GetByteCount(canonical)>limits.IrBytes)throw new PhysicalExportException("IrByteLimit",
                FormattableString.Invariant($"Canonical UTF-8 IR exceeds {limits.IrBytes/(1024*1024)} MiB."),root,"ResourceLimit");
            string modelHash=IrIdentity.Hash(canonical);
            Admit(model,root!,token);
            var emitter=new PhysicalVerilogEmitter(model,sourceIdentities,profileId,limits,token);
            var output=emitter.Emit();
            string rtlHash=IrIdentity.Hash(output.Text);
            string identity=IrIdentity.Hash(JsonSerializer.Serialize(new{profile=profileId,model.Id,modelHash,rtlHash,sources=sourceIdentities}));
            var provenance=new PhysicalVerilogProvenance(profileId,model.Id,modelHash,identity,sourceIdentities,output.StorageIdentifiers,output.Regions,
                elements.Select(e=>e.Id).Except(output.Regions.Select(r=>r.ElementId),StringComparer.Ordinal).Order(StringComparer.Ordinal));
            return new(profileId,"ExportedBinaryPhysicalRtl",output.Text,modelHash,rtlHash,provenance,[]);
        }
        catch(OperationCanceledException){return Reject("Canceled",[Diagnostic("Canceled","Physical RTL export was canceled; no partial RTL is returned.",root)]);}
        catch(PhysicalExportException error){return Reject(error.Status,[Diagnostic(error.Code,error.Message,error.At??root)]);}
        catch(EncoderFallbackException){return Reject("Rejected",[Diagnostic("Encoding","Invalid Unicode cannot enter the physical export identity.",root)]);}
        catch(InvalidIrException error){return Reject("Rejected",error.Findings.Take(64).Select(f=>new PhysicalVerilogDiagnostic("Ir:"+f.Code,f.Message,f.Element,model.Root,f.Source)));}
    }

    private static void Admit(HardwareModel model,IrInstance root,CancellationToken token)
    {
        if(model.Instances.Count!=1||model.Connections.Count!=0)throw new PhysicalExportException("PhysicalHierarchy","This explicitly flat profile requires one actual root and no hierarchy aliases.",root);
        var inputs=model.Storage.Where(s=>s.Kind==IrStorageKind.Input).ToArray();
        if(inputs.Length!=1||inputs[0].Instance!=model.Root||!inputs[0].Type.Equals(IrType.Logic))throw new PhysicalExportException("BinaryRootClock","Exactly one Logic4 root clock must be the sole external input.",inputs.FirstOrDefault()??(IrElement)root);
        string clock=inputs[0].Id;
        if(!model.Processes.Any(p=>p.Kind==IrProcessKind.Clocked))throw new PhysicalExportException("MissingClockedProcess","The selected physical profile requires a source-bound clocked process.",root);
        foreach(var s in model.Storage)
        {
            token.ThrowIfCancellationRequested();
            if(s.Kind==IrStorageKind.Register&&(s.Initial is null||s.Initial.Any(c=>c is not('0' or '1'))))
                throw new PhysicalExportException("BinaryInitialization","Every source register requires an explicit known binary initial value.",s);
        }
        foreach(var e in model.Expressions)
        {
            token.ThrowIfCancellationRequested();
            if(e.Op==IrOp.Literal&&e.Bits!.Any(c=>c is not('0' or '1')))throw new PhysicalExportException("BinaryLiteral","X/Z literals are outside this explicitly binary physical profile.",e);
            if(e.Op is IrOp.IsX or IrOp.IsZ)throw new PhysicalExportException("UnknownStateOperation","Unknown-state tests are outside this explicitly binary physical profile.",e);
            if(e.Target==clock&&e.Op==IrOp.Read)throw new PhysicalExportException("ClockAsData","Clock data reads are not admitted by this physical timing profile.",e);
        }
        foreach(var p in model.Processes)
            if(p.Kind==IrProcessKind.Clocked&&(p.Clock!=clock||p.Trigger!=IrTrigger.ExactZeroToOne))throw new PhysicalExportException("PhysicalClockTrigger","Every clocked process must use the sole binary root posedge.",p);
        // Unique acyclic combinational drivers ensure one binary fixed point at
        // startup and after every nonblocking register commit; no latches/loops.
        var storage=model.Storage.ToDictionary(s=>s.Id,StringComparer.Ordinal);
        var expressions=model.Expressions.ToDictionary(e=>e.Id,StringComparer.Ordinal);
        var dependencies=new Dictionary<string,HashSet<string>>(StringComparer.Ordinal);
        static IEnumerable<IrStatement> Statements(IEnumerable<IrStatement> body)=>body.SelectMany(s=>new[]{s}.Concat(Statements(s.WhenTrue)).Concat(Statements(s.WhenFalse)));
        foreach(var p in model.Processes.Where(p=>p.Kind==IrProcessKind.Combinational))
        {
            var reads=new HashSet<string>(StringComparer.Ordinal);var seen=new HashSet<string>(StringComparer.Ordinal);
            void Read(string id)
            {if(!seen.Add(id))return;var e=expressions[id];if(e.Op==IrOp.Read)reads.Add(e.Target!);foreach(string a in e.Arguments)Read(a);}
            var targets=new HashSet<string>(StringComparer.Ordinal);
            foreach(var s in Statements(p.Body))
            {
                Read(s.Value);
                if(s.Kind==IrStatementKind.Drive)targets.Add(s.Target!);
            }
            foreach(string target in targets)dependencies.Add(target,reads);
        }
        var active=new HashSet<string>(StringComparer.Ordinal);var done=new HashSet<string>(StringComparer.Ordinal);
        void Visit(string id,int depth)
        {
            token.ThrowIfCancellationRequested();if(depth>PhysicalVerilogProfile.MaxDepth)throw new PhysicalExportException("CombinationalDepth","Combinational dependency depth exceeds 128.",storage[id],"ResourceLimit");
            if(done.Contains(id))return;if(!active.Add(id))throw new PhysicalExportException("CombinationalFeedback","Combinational feedback is outside this binary physical profile.",storage[id]);
            if(dependencies.TryGetValue(id,out var reads))foreach(string r in reads)if(dependencies.ContainsKey(r))Visit(r,depth+1);
            active.Remove(id);done.Add(id);
        }
        foreach(string id in dependencies.Keys)Visit(id,0);
    }
}
