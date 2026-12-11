using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CSharpHDL.Model;
using CSharpHDL.Protocol;

namespace CSharpHDL.Verilog;

/// <summary>Pure complete module/map/manifest assembly. No publication, file lookup, native run or tool activation.</summary>
public sealed class VerilogEmitter : IVerilogEmitter
{
    public static JsonElement Environment {get;}=CanonicalJson.Parse(JsonSerializer.Serialize(new
    {
        schema="chdl.verilog.environment.v1",profile=VerilogWire.Profile,observationProfile="m08-rtl-observation-v1",
        clocks="at-most-one-canonical-root",edge="exact-0-to-1",initialClockOneCreatesEdge=false,
        combinational="acyclic-continuous-SSA-startup",rootClockInCombinationalRhs=false,
        initialization="SourceOrUnknown",clockedClockRead="known-one-at-qualifying-edge",
        intake="atomic-nonclock-inputs-settle-before-clock",observations="StartupSettled,PreCommit,Settled",
        foreignTimeUnitFs="1",foreignMaximumTimeFs="9223372036854775807",nativeTime="UInt128-femtoseconds",
        compareNativeAbsoluteDelta=false,synthesisOrPhysicalPowerUpQualified=false
    }));

    public VerilogEmission Emit(VerifiedVerilogModel model,VerilogDocument request,CancellationToken cancellationToken=default)
    {
        ArgumentNullException.ThrowIfNull(model);ArgumentNullException.ThrowIfNull(request);
        if(request.Schema!="chdl.verilog.request.v1"||request.Data.GetProperty("operation").GetString()!="export")throw new VerilogContractException("ExportRequest","An explicit validated export request is required.");
        var identity=CanonicalJson.Parse(JsonSerializer.Serialize(new{model=request.Data.GetProperty("model"),exporterImplementationHash=VerilogWire.ImplementationHash,configurationHash=CanonicalJson.Hash(request.Data.GetProperty("configuration")),parametersHash=CanonicalJson.Hash(request.Data.GetProperty("parameters"))}));
        if(CanonicalJson.Canonical(identity)!=CanonicalJson.Canonical(model.Identity))throw new VerilogContractException("ForeignContext","Export request differs from the admitted model/options.",VerilogStatus.ForeignContext);
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);deadline.CancelAfter(model.Configuration.GetProperty("limits").GetProperty("maxLoweringMilliseconds").GetInt32());
        try{return new Assembly(model,request,deadline.Token).Run();}
        catch(VerilogAdmissionException e)when(e.Status==VerilogStatus.Canceled&&!cancellationToken.IsCancellationRequested)
        {throw new VerilogAdmissionException("EmissionDeadline","Complete module assembly exceeded its finite deadline.",VerilogStatus.ResourceLimit,e.ElementId,e.Instance,e.OriginalSource);}
        catch(ProtocolContractException e)when(e.Code=="PayloadLimit")
        {throw new VerilogAdmissionException("EmissionRecordBudget","Complete source map/manifest encoding exceeds its finite budget.",VerilogStatus.ResourceLimit,model.Model.Id,model.Model.Root,model.Model.Instances.Single(i=>i.Instance==model.Model.Root).Source);}
    }

    public VerilogEmission EmitM15(VerifiedVerilogModel model,VerilogDocument request,CancellationToken cancellationToken=default)
    {
        ArgumentNullException.ThrowIfNull(model);ArgumentNullException.ThrowIfNull(request);
        if(request.Schema!="chdl.verilog.request.v2"||request.Data.GetProperty("operation").GetString()!="export"||!IrProfile.IsM15(model.Model.Profile))
            throw new VerilogContractException("ExportRequest","An explicitly admitted M15 v2 export is required.");
        if(CanonicalJson.Canonical(VerilogStructuredWire.Identity(request.Data))!=CanonicalJson.Canonical(model.Identity))
            throw new VerilogContractException("ForeignContext","M15 export request differs from its admitted native/configuration context.",VerilogStatus.ForeignContext);
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);deadline.CancelAfter(model.Configuration.GetProperty("limits").GetProperty("maxLoweringMilliseconds").GetInt32());
        try{return new Assembly(model,request,deadline.Token,true).Run();}
        catch(VerilogAdmissionException e)when(e.Status==VerilogStatus.Canceled&&!cancellationToken.IsCancellationRequested)
        {throw new VerilogAdmissionException("EmissionDeadline","Complete M15 assembly exceeded its finite deadline.",VerilogStatus.ResourceLimit,e.ElementId,e.Instance,e.OriginalSource);}
        catch(ProtocolContractException e)when(e.Code=="PayloadLimit")
        {throw new VerilogAdmissionException("EmissionRecordBudget","Complete M15 map/manifest encoding exceeds its finite budget.",VerilogStatus.ResourceLimit,model.Model.Id,model.Model.Root,model.Model.Instances.Single(i=>i.Instance==model.Model.Root).Source);}
    }

    public VerilogEmission EmitM16(VerifiedVerilogModel model,VerilogDocument request,CancellationToken cancellationToken=default)
    {
        ArgumentNullException.ThrowIfNull(model);ArgumentNullException.ThrowIfNull(request);
        if(request.Schema!="chdl.verilog.request.v3"||request.Data.GetProperty("operation").GetString()!="export"||!IrProfile.IsM16(model.Model.Profile))
            throw new VerilogContractException("ExportRequest","An explicitly admitted M16 v3 export is required.");
        if(CanonicalJson.Canonical(VerilogMemoryWire.Identity(request.Data))!=CanonicalJson.Canonical(model.Identity))
            throw new VerilogContractException("ForeignContext","M16 export request differs from its admitted native/configuration context.",VerilogStatus.ForeignContext);
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);deadline.CancelAfter(model.Configuration.GetProperty("limits").GetProperty("maxLoweringMilliseconds").GetInt32());
        try{return new Assembly(model,request,deadline.Token,m16:true).Run();}
        catch(VerilogAdmissionException e)when(e.Status==VerilogStatus.Canceled&&!cancellationToken.IsCancellationRequested)
        {throw new VerilogAdmissionException("EmissionDeadline","Complete M16 assembly exceeded its finite deadline.",VerilogStatus.ResourceLimit,e.ElementId,e.Instance,e.OriginalSource);}
        catch(ProtocolContractException e)when(e.Code=="PayloadLimit")
        {throw new VerilogAdmissionException("EmissionRecordBudget","Complete M16 map/manifest encoding exceeds its finite budget.",VerilogStatus.ResourceLimit,model.Model.Id,model.Model.Root,model.Model.Instances.Single(i=>i.Instance==model.Model.Root).Source);}
    }

    public VerilogEmission EmitM17(VerifiedVerilogModel model,VerilogDocument request,CancellationToken cancellationToken=default)
    {
        ArgumentNullException.ThrowIfNull(model);ArgumentNullException.ThrowIfNull(request);
        if(!VerilogNativeWire.IsRequest(request.Schema)||request.Data.GetProperty("operation").GetString()!="export"||!IrProfile.IsM17(model.Model.Profile))
            throw new VerilogContractException("ExportRequest","An explicitly admitted M17 v4 export is required.");
        if(CanonicalJson.Canonical(VerilogNativeWire.Identity(request.Data))!=CanonicalJson.Canonical(model.Identity))
            throw new VerilogContractException("ForeignContext","M17 export request differs from its admitted native/configuration context.",VerilogStatus.ForeignContext);
        int milliseconds = model.Configuration.GetProperty("limits").GetProperty("maxLoweringMilliseconds").GetInt32();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var elapsed = Stopwatch.StartNew();
        if (milliseconds > 0) deadline.CancelAfter(milliseconds);
        string module = model.Model.Metadata.Configuration.RootMetadataName;
        var root = model.Model.Instances.Single(i => i.Instance == model.Model.Root);
        VerilogAdmissionException Stopped(string? elementId, string? instance, IrSource? source)
            => cancellationToken.IsCancellationRequested
                ? new("Canceled", $"Verilog emission for {module} was canceled by the caller after {elapsed.ElapsedMilliseconds} ms.", VerilogStatus.Canceled, elementId, instance, source)
                : new("EmissionDeadline", $"Verilog emission for {module} exceeded its explicit limit of {milliseconds} ms after {elapsed.ElapsedMilliseconds} ms.", VerilogStatus.ResourceLimit, elementId, instance, source);
        try { return new Assembly(model, request, deadline.Token, m17: true).Run(); }
        catch (VerilogAdmissionException e) when (e.Status == VerilogStatus.Canceled && deadline.IsCancellationRequested)
        { throw Stopped(e.ElementId, e.Instance, e.OriginalSource); }
        catch (VerilogContractException e) when (e.Status == VerilogStatus.Canceled && deadline.IsCancellationRequested)
        { throw Stopped(root.Id, root.Instance, root.Source); }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        { throw Stopped(root.Id, root.Instance, root.Source); }
        catch(ProtocolContractException e)when(e.Code=="PayloadLimit")
        {throw new VerilogAdmissionException("EmissionRecordBudget","Complete M17 map/manifest encoding exceeds its finite budget.",VerilogStatus.ResourceLimit,model.Model.Id,model.Model.Root,model.Model.Instances.Single(i=>i.Instance==model.Model.Root).Source);}
    }

    public VerilogEmission EmitAsyncRegisterReset(VerifiedVerilogModel model, VerilogDocument request,
        CancellationToken cancellationToken = default) => EmitSpecialized(model, request, false, cancellationToken);

    public VerilogEmission EmitFixedPoint(VerifiedVerilogModel model, VerilogDocument request,
        CancellationToken cancellationToken = default) => EmitSpecialized(model, request, true, cancellationToken);

    private VerilogEmission EmitSpecialized(VerifiedVerilogModel model, VerilogDocument request,
        bool fixedPoint, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(model); ArgumentNullException.ThrowIfNull(request);
        if (request.Schema != VerilogWire.SpecializedSchema("request", fixedPoint) ||
            (fixedPoint ? !IrProfile.IsFixedPoint(model.Model.Profile) : !IrProfile.IsAsyncRegisterReset(model.Model.Profile)))
            throw new VerilogContractException("ExportRequest", "An explicitly admitted model for the selected export profile is required.");
        var identity = JsonSerializer.SerializeToElement(new
        {
            model = request.Data.GetProperty("model"), exporterImplementationHash = VerilogWire.ImplementationHash,
            configurationHash = CanonicalJson.Hash(request.Data.GetProperty("configuration")), parametersHash = CanonicalJson.Hash(request.Data.GetProperty("parameters"))
        });
        if (CanonicalJson.Canonical(identity) != CanonicalJson.Canonical(model.Identity))
            throw new VerilogContractException("ForeignContext", "Export request differs from the admitted model/options.", VerilogStatus.ForeignContext);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(model.Configuration.GetProperty("limits").GetProperty("maxLoweringMilliseconds").GetInt32());
        return new Assembly(model, request, deadline.Token).Run();
    }

    public VerilogEmission EmitM30(VerifiedVerilogModel model, VerilogDocument request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model); ArgumentNullException.ThrowIfNull(request);
        VerilogClockedWire.ValidateRequest(request);
        if (!IrProfile.IsM30(model.Model.Profile) || CanonicalJson.Canonical(VerilogClockedWire.Identity(request.Data)) != CanonicalJson.Canonical(model.Identity))
            throw new VerilogContractException("ForeignContext", "M30 export differs from its admitted native/domain/options context.", VerilogStatus.ForeignContext);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(model.Configuration.GetProperty("limits").GetProperty("maxLoweringMilliseconds").GetInt32());
        return new Assembly(model, request, deadline.Token, m30: true).Run();
    }

    public VerilogEmission EmitM31(VerifiedVerilogModel model, VerilogDocument request, CancellationToken cancellationToken = default)
        => EmitResolution(model, request, VerilogExportEnvelope.M31, cancellationToken);

    /// <summary>Explicit M32 serialization envelope over the same verified M31 lowering.</summary>
    public VerilogEmission EmitM32(VerifiedVerilogModel model, VerilogDocument request, CancellationToken cancellationToken = default)
        => EmitResolution(model, request, VerilogCompositionWire.Select(request), cancellationToken);

    private static VerilogEmission EmitResolution(VerifiedVerilogModel model, VerilogDocument request, VerilogExportEnvelope envelope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(model); ArgumentNullException.ThrowIfNull(request); VerilogResolvedLogicWire.ValidateRequest(request, envelope);
        if (!ReferenceEquals(model.Envelope, envelope) || !ReferenceEquals(model.Plan.Envelope, envelope) || model.Plan.Wire?.Schema != envelope.PlanSchema ||
            !IrProfile.IsM31(model.Model.Profile) || CanonicalJson.Canonical(VerilogResolvedLogicWire.Identity(request.Data)) != CanonicalJson.Canonical(model.Identity))
            throw new VerilogContractException("ForeignContext", "M31 export differs from its admitted complete context.", VerilogStatus.ForeignContext);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(model.Configuration.GetProperty("limits").GetProperty("maxLoweringMilliseconds").GetInt32());
        return new Assembly(model, request, deadline.Token, m31: true, envelope: envelope).Run();
    }

    private sealed class Assembly
    {
        private readonly VerifiedVerilogModel input;private readonly VerilogDocument request;private readonly CancellationToken token;private readonly bool m15,m16,m17,m30,m31;
        private readonly VerilogExportEnvelope? envelope;
        private readonly StringBuilder output=new();private readonly List<(IrElement Element,string Key,int Start,int End,int Column,IrSource Source)> rows=[];
        private readonly Dictionary<string,IrElement> elements=new(StringComparer.Ordinal);private readonly Dictionary<string,IrSourceFile> sources;
        private readonly Stopwatch elapsed=Stopwatch.StartNew();private int line=1,bytes;private long work;
        internal Assembly(VerifiedVerilogModel input,VerilogDocument request,CancellationToken token,bool m15=false,bool m16=false,bool m17=false,bool m30=false,bool m31=false,VerilogExportEnvelope? envelope=null)
        {this.input=input;this.request=request;this.token=token;this.m15=m15||m16||m17||m30||m31;this.m16=m16||m17;this.m17=m17;this.m30=m30;this.m31=m31;this.envelope=envelope;sources=input.Model.Sources.ToDictionary(s=>s.Path,StringComparer.Ordinal);}
        private int Limit(string key)=>input.Configuration.GetProperty("limits").GetProperty(key).GetInt32();
        private VerilogAdmissionException Error(string code,string message,VerilogStatus status=VerilogStatus.ResourceLimit,IrElement? at=null)
        {at??=input.Model.Instances.Single(i=>i.Instance==input.Model.Root);return new(code,message,status,at.Id,at.Instance,at.Source);}
        private void Check(long charge=1)
        {
            if(token.IsCancellationRequested)throw Error("Canceled","Complete module assembly canceled.",VerilogStatus.Canceled);
            int maximum = Limit("maxLoweringWork");
            if (!m17 && (charge > maximum - work || elapsed.ElapsedMilliseconds > Limit("maxLoweringMilliseconds")))
                throw Error("EmissionWork", "Complete module assembly exceeds its finite work/time budget.");
            if (charge < 0 || charge > maximum - work)
                throw Error("EmissionWork", $"Verilog emission for {input.Model.Metadata.Configuration.RootMetadataName} exceeded its work limit of {maximum} units (used {work}, requested {charge}, elapsed {elapsed.ElapsedMilliseconds} ms).");
            int milliseconds = Limit("maxLoweringMilliseconds");
            if (milliseconds > 0 && elapsed.ElapsedMilliseconds > milliseconds)
                throw Error("EmissionDeadline", $"Verilog emission for {input.Model.Metadata.Configuration.RootMetadataName} exceeded its explicit limit of {milliseconds} ms after {elapsed.ElapsedMilliseconds} ms.");
            work += charge;
        }
        private void Append(string text,IrElement? at=null,string? symbol=null)
        {
            Check();int size=Encoding.UTF8.GetByteCount(text);if(size>Limit("maxGeneratedBytes")-bytes)throw Error("EmissionBytes","Complete module exceeds its cumulative UTF-8 byte budget.");
            int start=line;output.Append(text);line+=text.Count(c=>c=='\n');bytes+=size;
            if(at is not null&&at is not IrInstance)Add(at,symbol??input.Plan.Symbols[at.Id],start,line-1,Encoding.UTF8.GetByteCount(text.TrimEnd('\n').Split('\n')[^1])+1);
        }
        private void Add(IrElement at,string key,int start,int end,int column,IrSource? source=null)
        {Check();if(rows.Count >= (request.Schema == VerilogNativeWire.LargeRequestSchema ? VerilogNativeWire.LargeMapEntries : envelope?.Large == true ? envelope.Elements : m17 ? 65536 : 8192)) throw Error("MapEntries", "Complete generated/original association count exceeds its finite cap.");rows.Add((at,key,start,end,column,source??at.Source));}
        private void Inventory()
        {
            foreach(var e in input.Model.Instances.Cast<IrElement>().Concat(input.Model.Storage).Concat(input.Model.Expressions).Concat(input.Model.Processes).Concat(input.Model.Connections))elements.Add(e.Id,e);
            void Body(IEnumerable<IrStatement> body){foreach(var s in body){elements.Add(s.Id,s);Body(s.WhenTrue);Body(s.WhenFalse);}}
            foreach(var p in input.Model.Processes){foreach(var l in p.Locals)elements.Add(l.Id,l);Body(p.Body);}
            if(m17)foreach(var row in input.Model.RegisterMetadata.Elements){Check();elements.Add(row.Id,row);}
            if(m16)foreach(var row in input.Model.MemoryMetadata.Elements){Check();elements.Add(row.Id,row);}
        }
        private void Fragment(string text,IReadOnlyList<VerilogRtlRegion> regions)
        {
            if(text.Length==0)return;int offset=line-1;Append(text);var lines=text.Split('\n');
            foreach(var r in regions)
            {
                var at=elements[r.ElementId];if(at is IrInstance)continue;string key=input.Plan.Symbols[at.Id];string first=lines[r.StartLine-1].Trim();
                var declaration=Regex.Match(first,@"^(?:wire|reg) (?:signed )?\[[0-9]+:0\] ([A-Za-z_][A-Za-z0-9_]*);");
                if(declaration.Success)key=declaration.Groups[1].Value;
                else if(at is IrStorage storage)key=input.Plan.Storage[storage.Id].Name;
                Add(at,key,offset+r.StartLine,offset+r.EndLine,r.EndColumn,input.Model.AsyncResets is null ? null : r.OriginalSource);
            }
        }
        internal VerilogEmission Run()
        {
            Check();Inventory();
            foreach(var instance in input.Model.Instances)if(instance.Key.Length>512)throw Error("DeclarationBudget","Original instance declaration exceeds the closed map field budget.",at:instance);
            var environment=Environment;
            bool asyncReset = IrProfile.IsAsyncRegisterReset(input.Model.Profile);
            bool fixedPoint = IrProfile.IsFixedPoint(input.Model.Profile);
            bool specialized = asyncReset || fixedPoint;
            if (fixedPoint)
                environment = JsonSerializer.SerializeToElement(new
                {
                    schema = VerilogWire.SpecializedSchema("environment", true), profile = VerilogWire.FixedPointProfile,
                    nativeProfile = input.Model.Profile.Id, rounding = "explicit-before-overflow", unknowns = "all-X",
                    clocks = "zero-or-one-native-root", latency = "explicit-registers-only"
                });
            if (asyncReset)
                environment = JsonSerializer.SerializeToElement(new
                {
                    schema = VerilogWire.AsyncResetSchema("environment"), profile = VerilogWire.AsyncResetProfile,
                    nativeProfile = input.Model.Profile.Id, clocks = "one-or-two-binary-roots", control = "binary-async-assertion",
                    startup = "explicit-seed-transaction", observations = "StartupSettled,PreCommit,Commit,Settled"
                });
            if(m15)
            {
                var fields=Environment.EnumerateObject().ToDictionary(p=>p.Name,p=>(object)p.Value.Clone(),StringComparer.Ordinal);
                fields["schema"]=m31?"chdl.verilog."+envelope!.Family+".environment.v1":m30?"chdl.verilog.m30.environment.v1":m17?"chdl.verilog.environment.v4":m16?"chdl.verilog.environment.v3":"chdl.verilog.environment.v2";fields["profile"]=m31?envelope!.Profile:m30?VerilogClockedWire.Profile:m17?VerilogNativeWire.Profile:m16?VerilogMemoryWire.Profile:VerilogStructuredWire.Profile;fields["nativeProfile"]=m31?"m31-v1":m30?"m30-v1":m17?"m17-v1":m16?"m16-v1":"m15-v1";
                if(m30||m31){fields["clocks"]="one-or-two-verified-domain-roots";fields["intake"]="atomic-nonclock-inputs-settle-before-both-clocks";fields["observations"]="PreCommit,Commit,Settled-exact-domain-selection";fields["physicalQualification"]="NotEvaluated";}
                if(m31){fields["capabilities"]=VerilogResolvedLogicWire.CapabilitiesFor(envelope!);fields["clocks"]="zero-or-one-or-two-verified-domain-roots";fields["guards"]="SimulationOnly_InitialAndDeferredNbaSnapshots";}
                if(m16){fields["memory"]="OneClock1R1W_ReadLatency1_FullWord";fields["domainGuards"]="SimulationOnly_SynthesisExcluded";fields["synthesisClock"]="CanonicalPosedge_HistoryExcluded";}
                fields["hierarchy"]="ExpandedConcreteSpecialization";fields["parameterPreservation"]="NotEvaluated";
                environment=JsonSerializer.SerializeToElement(fields);
            }
            Append("`timescale 1fs/1fs\n`default_nettype none\n// chdl.profile "+CanonicalJson.Canonical(environment)+"\n// exporter "+(m17?VerilogNativeWire.ImplementationHash:VerilogWire.ImplementationHash)+"\n");
            var ports=input.Plan.Storage.Values.Where(s=>s.Port!=VerilogPortDirection.Internal).OrderBy(s=>s.Original.Id,StringComparer.Ordinal).ToArray();
            Append("module "+input.Plan.ModuleName+"(\n");
            for(int i=0;i<ports.Length;i++)
            {var p=ports[i];Append("  "+(p.Port==VerilogPortDirection.Input?"input":"output")+" wire "+VerilogExpressions.TypeText(p.Original.Type)+p.Name+(i==ports.Length-1?"":",")+"\n",p.Original,p.Name);}
            Append(");\n");
            foreach(var s in input.Plan.Storage.Values.Where(s=>s.Port==VerilogPortDirection.Internal).OrderBy(s=>s.Original.Id,StringComparer.Ordinal))
                Append((s.Original.Kind==IrStorageKind.Register&&!s.IsAlias?"reg ":m31&&s.Original.Kind==IrStorageKind.Resolved&&!s.IsAlias?"tri ":"wire ")+VerilogExpressions.TypeText(s.Original.Type)+s.Name+";\n",s.Original,s.Name);
            bool detailed=input.Configuration.GetProperty("sourceComments").GetBoolean();
            foreach(var origin in input.Plan.Regions)
            {
                string comment="// "+origin.Kind+" "+origin.Symbol;
                if(detailed)comment+=" | "+origin.Source.Path+" utf16("+origin.Source.Start.ToString(CultureInfo.InvariantCulture)+","+origin.Source.Length.ToString(CultureInfo.InvariantCulture)+")";
                Append(comment+"\n",elements[origin.ElementId],origin.Symbol);
            }
            if (fixedPoint)
            {
                var expressions = input.Model.Expressions.ToDictionary(e => e.Id, StringComparer.Ordinal);
                foreach (var e in input.Model.Expressions.Where(e => e.FixedPoint is not null).OrderBy(e => e.Id, StringComparer.Ordinal))
                    Append(VerilogFixedPoint.Function(e, expressions[e.Arguments[0]].Type), e, VerilogFixedPoint.Name(e));
            }
            int remaining=Limit("maxGeneratedBytes")-bytes;if(remaining<1)throw Error("EmissionBytes","No combinational output reserve remains.");
            var comb=VerilogCombinational.LowerWithBudget(input,remaining,Limit("maxLoweringWork")-work,token);Check(comb.Work);Fragment(comb.Text,comb.Regions);
            remaining=Limit("maxGeneratedBytes")-bytes;if(remaining<1)throw Error("EmissionBytes","No sequential output reserve remains.");
            var sequential=VerilogSequential.LowerWithBudget(input,remaining,Limit("maxLoweringWork")-work,token);Check(sequential.Work);Fragment(sequential.Text,sequential.Regions);
            if(m31) foreach(var cell in input.Plan.Storage.Values.Where(s=>!s.IsAlias&&s.Original.Type.Domain==IrDomain.Binary2&&s.Original.Kind==IrStorageKind.Input).OrderBy(s=>s.Original.Id,StringComparer.Ordinal))
                Append(VerilogResolvedLogicGuards.Code(cell.Original,cell.CanonicalName,cell.Original.Type.Width,"InvalidBinaryCarrier",input.Plan.Symbols[cell.Original.Id]),cell.Original,cell.CanonicalName);
            if(m31) foreach(string id in input.Model.ClockMetadata!.Domains.SelectMany(d=>new[]{input.Plan.Storage[d.ClockId].CanonicalId,input.Plan.Storage[d.ResetRequestId].CanonicalId}).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            {
                var cell=input.Plan.Storage[id];
                Append(VerilogResolvedLogicGuards.Code(cell.Original,cell.CanonicalName,1,"M30UnknownClockReset",input.Plan.Symbols[id]),cell.Original,cell.CanonicalName);
            }
            Append("endmodule\n");Check();
            var file = request.Schema == VerilogNativeWire.LargeRequestSchema
                ? GeneratedVerilogFile.ForLargeM17(input.Plan.File, output, bytes, token)
                : envelope?.Large == true ? GeneratedVerilogFile.ForLargeComposition(input.Plan.File, Encoding.UTF8.GetBytes(output.ToString()))
                : m17 ? GeneratedVerilogFile.ForM17(input.Plan.File, Encoding.UTF8.GetBytes(output.ToString()))
                : new GeneratedVerilogFile(input.Plan.File, Encoding.UTF8.GetBytes(output.ToString()));
            var data = file.Content;
            var starts = new List<int> { 0 };
            for (int i = 0; i < data.Length; i++) if (data[i] == (byte)'\n') starts.Add(i + 1);
            object Span(IrSource s)=>new{path=s.Path,hash=s.Hash,sourceUtf16Length=sources[s.Path].Utf16Length,start=s.Start,length=s.Length};
            object? Type(IrElement e){IrType? t=e switch{IrStorage s=>s.Type,IrExpression x=>x.Type,IrLocal l=>l.Type,_=>m16?VerilogMemory.PhysicalType(input.Model,e):null};return t is null?null:new{width=t.Width,signed=t.Signed,domain=t.Domain.ToString()};}
            var sourceData=input.Model.Sources.OrderBy(s=>s.Path,StringComparer.Ordinal).Select(s=>new{path=s.Path,hash=s.Hash,utf16Length=s.Utf16Length}).ToArray();var files=new[]{new{path=file.Path,sha256=file.Hash,byteLength=file.ByteLength}};
            var instancesByPath = input.Model.Instances.ToDictionary(i => i.Instance, StringComparer.Ordinal);
            var mappings=rows.DistinctBy(r=>(r.Element.Id,r.Start,r.End,r.Column)).OrderBy(r=>r.Start).ThenBy(r=>r.Element.Id,StringComparer.Ordinal).ThenBy(r=>r.End).ThenBy(r=>r.Column).Select(r=>new
            {
                elementId=r.Element.Id,instanceId=instancesByPath[r.Element.Instance].Id,kind=VerilogNativeRegisters.Kind(r.Element),key=r.Key,type=Type(r.Element),
                canonicalCellId=r.Element is IrStorage storage?input.Plan.Storage[storage.Id].CanonicalId:null,source=Span(r.Source),
                generated=new{file=file.Path,hash=file.Hash,fileByteLength=file.ByteLength,startByte=starts[r.Start-1],lengthBytes=checked(starts[r.End-1]+r.Column-1-starts[r.Start-1]),line=r.Start,column=1}
            }).ToArray();
            var mapData = new{schema=specialized ? VerilogWire.SpecializedSchema("map", fixedPoint) : "chdl.verilog.map.v1",identity=input.Identity,sources=sourceData,files,instances=input.Model.Instances.OrderBy(i=>i.Instance,StringComparer.Ordinal).Select(i=>new{instanceId=i.Id,path=i.Instance,declaration=i.Key,source=Span(i.Source)}),mappings};
            var map=m31?VerilogResolvedLogicWire.CreateMap(input,file,mappings,token):m30?VerilogClockedWire.CreateMap(input,file,mappings,token):m17?VerilogNativeWire.CreateMap(input,file,mappings,token):m16?VerilogMemoryWire.CreateMap(input,file,mappings,token):m15?VerilogStructuredWire.CreateMap(input,file,mappings,token):specialized ? VerilogWire.CreateSpecialized(mapData, seal: true, fixedPoint, token) : VerilogWire.Create(mapData);
            long mapBytes = CanonicalJson.CountCanonicalUtf8(map.Data);
            if(mapBytes>Limit("maxMapBytes"))throw Error("MapBytes","Complete source map exceeds the selected byte budget.");
            object reference=new{kind="map",id=map.Identity,sha256=map.Identity,byteLength=mapBytes};
            var closure=CanonicalJson.Parse(JsonSerializer.Serialize(new{identity=input.Identity,sources=sourceData,files,map=reference}));
            var manifestData = new{schema=specialized ? VerilogWire.SpecializedSchema("manifest", fixedPoint) : "chdl.verilog.manifest.v1",identity=input.Identity,configuration=input.Configuration,parameters=request.Data.GetProperty("parameters"),sources=sourceData,files,map=reference,artifactSetHash=CanonicalJson.Hash(closure)};
            var manifest=m31?VerilogResolvedLogicWire.CreateManifest(input,request,map,file):m30?VerilogClockedWire.CreateManifest(input,request,map,file):m17?VerilogNativeWire.CreateManifest(input,request,map,file,token):m16?VerilogMemoryWire.CreateManifest(input,request,map,file):m15?VerilogStructuredWire.CreateManifest(input,request,map,file):specialized ? VerilogWire.CreateSpecialized(manifestData, seal: true, fixedPoint, token) : VerilogWire.Create(manifestData);
            if(CanonicalJson.CountCanonicalUtf8(manifest.Data)>Limit("maxManifestBytes"))throw Error("ManifestBytes","Complete semantic manifest exceeds the selected byte budget.");Check();return new([file],map,manifest);
        }
    }
}
