using System.Globalization;
using System.Text;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Protocol;

namespace CSharpHDL.Clocks;

public sealed class ClockedConstraintException(string code,string location,string message) : Exception(message)
{
    public string Code { get; } = code;
    public string Location { get; } = location;
}

/// <summary>Opaque independently retained logical obligations, constructed only from an admitted CDC report.</summary>
public sealed class ClockedConstraintGoal
{
    internal ClockedConstraintGoal(JsonElement original)
    {
        Original=original.Clone(); Identity=Original.GetProperty("goalId").GetString()!;
        ContentHash=Original.GetProperty("modelContentHash").GetString()!;
        AnalysisIdentity=Original.GetProperty("analysisIdentity").GetString()!;
        AssumptionsHash=Original.GetProperty("assumptionsHash").GetString()!;
        ReviewedBindingsHash=Original.GetProperty("reviewedBindingsHash").GetString()!;
        SourceCatalogHash=Original.GetProperty("sourceCatalogHash").GetString()!;
        InventoryHash=Original.GetProperty("inventoryHash").GetString()!;
        RequirementsHash=Original.GetProperty("requirementsHash").GetString()!;
    }
    internal JsonElement Original { get; }
    public string Identity { get; }
    public string ContentHash { get; }
    public string AnalysisIdentity { get; }
    public string AssumptionsHash { get; }
    public string ReviewedBindingsHash { get; }
    public string SourceCatalogHash { get; }
    public string InventoryHash { get; }
    public string RequirementsHash { get; }
}

/// <summary>Logical completeness result. It is neither routed timing coverage nor a physical certificate.</summary>
public sealed class ClockedConstraintResult
{
    internal ClockedConstraintResult(JsonElement data) { Data=data.Clone(); Json=CanonicalJson.Canonical(Data); }
    public string Schema => "chdl.clocks.m30.logical-constraint-result.v1";
    public string StructuralStatus => "Passed";
    public string PhysicalStatus => "NotEvaluated";
    public JsonElement Data { get; }
    public string Json { get; }
}

/// <summary>Exact logical Q/D-bit and root-clock coverage; no Tcl, tools, physical pins or STA authority.</summary>
public static class ClockedConstraintAudit
{
    public const string ManifestSchema="chdl.clocks.m30.logical-constraint-manifest.v1";
    public const int MaxManifestBytes=2097152;
    public const int MaxLogicalObjects=8192;
    private static readonly UTF8Encoding Utf8=new(false,true);
    private static JsonElement Data(object? value)=>JsonSerializer.SerializeToElement(value);
    private static ClockedConstraintException Error(string code,string location,string message)=>new(code,location,message);
    private static bool Same(JsonElement a,JsonElement b)=>CanonicalJson.Canonical(a)==CanonicalJson.Canonical(b);
    private static string Hash(object value)=>CanonicalJson.Hash(Data(value));
    private static JsonElement Source(IrSource source)=>Data(new{path=source.Path,hash=source.Hash,start=source.Start,length=source.Length});

    public static ClockedConstraintGoal Prepare(CdcReport report,IReadOnlyDictionary<string,UInt128> rootPeriodsFs,CancellationToken cancellationToken=default)
    {
        ArgumentNullException.ThrowIfNull(report);ArgumentNullException.ThrowIfNull(rootPeriodsFs);cancellationToken.ThrowIfCancellationRequested();
        if(report.StructuralStatus!="Passed"||report.PhysicalStatus!="NotEvaluated"||report.Findings.Count!=0)
            throw Error("UnsafeReport","/report","Only a complete successful structural inspection can retain constraint obligations.");
        var model=report.Model;
        if(!IrProfile.IsM30(model.Profile)||model.ClockMetadata is null||IrIdentity.Hash(CanonicalIr.Serialize(model,cancellationToken))!=report.ContentHash)
            throw Error("ReportContext","/report","Exact verified M30 canonical content required.");
        string Canonical(string id)=>report.CanonicalStorageIds.TryGetValue(id,out string? canonical)?canonical:throw Error("ObjectBinding","/report","Unknown native storage object.");
        var storage=model.Storage.ToDictionary(s=>s.Id,StringComparer.Ordinal);
        var domains=report.Domains;
        var roots=domains.Values.Select(d=>Canonical(d.ClockId)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if(roots.Length is <1 or >2||!roots.ToHashSet(StringComparer.Ordinal).SetEquals(rootPeriodsFs.Keys))
            throw Error("ClockCoverage","/clocks","All and only actual canonical root clocks need independently selected periods.");
        foreach(string id in roots)
        {
            if(!storage.TryGetValue(id,out var clock)||clock.Kind!=IrStorageKind.Input||clock.Instance!=model.Root||clock.Type.Domain!=IrDomain.Logic4||clock.Type.Width!=1)
                throw Error("ClockBinding","/clocks/"+id,"Only exact scalar root-input clock objects are selected.");
            if(rootPeriodsFs[id]==0||rootPeriodsFs[id]>1_000_000_000_000_000)
                throw Error("ClockPeriod","/clocks/"+id,"A positive finite selected period of at most one second is required.");
        }
        var clockRows=roots.Select(id=>new{id=Hash(new{modelContentHash=report.ContentHash,storageId=id,role="LogicalRootClock"}),storageId=id,periodFs=rootPeriodsFs[id].ToString(CultureInfo.InvariantCulture),source=Source(storage[id].Source)}).ToArray();
        var clockIds=clockRows.ToDictionary(c=>c.storageId,c=>c.id,StringComparer.Ordinal);
        var writes=new Dictionary<string,List<(IrProcess Process,IrStatement Statement)>>(StringComparer.Ordinal);
        void Statements(IrProcess process,IEnumerable<IrStatement> statements)
        {
            foreach(var s in statements)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if(s.Kind==IrStatementKind.Next)
                {
                    string target=Canonical(s.Target);if(!writes.TryGetValue(target,out var list))writes[target]=list=[];list.Add((process,s));
                }
                Statements(process,s.WhenTrue);Statements(process,s.WhenFalse);
            }
        }
        foreach(var p in model.Processes)Statements(p,p.Body);
        var objects=new List<JsonElement>();var endpointIds=new Dictionary<(string Storage,string Port,int Bit),string>();
        var dEndpoints=new Dictionary<string,(string Domain,string Clock)>(StringComparer.Ordinal);
        foreach(var reg in model.Storage.Where(s=>s.Kind==IrStorageKind.Register).GroupBy(s=>Canonical(s.Id),StringComparer.Ordinal).Select(g=>storage[g.Key]).OrderBy(s=>s.Id,StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if(!report.RegisterDomains.TryGetValue(reg.Id,out var domainId)||!domains.TryGetValue(domainId,out var domain)||!writes.TryGetValue(reg.Id,out var registerWrites))
                throw Error("RegisterOwner","/inventory/"+reg.Id,"Every register-D bit needs an exact clocked process/domain and original Next binding.");
            var owners=registerWrites.Select(w=>w.Process).DistinctBy(p=>p.Id).ToArray();
            if(owners.Length!=1||owners[0].Kind!=IrProcessKind.Clocked||Canonical(owners[0].Clock)!=Canonical(domain.ClockId))
                throw Error("RegisterOwner","/inventory/"+reg.Id,"Every logical register has exactly one matching domain clocked owner.");
            string processId=owners[0].Id;string[] nextIds=registerWrites.Select(w=>w.Statement.Id).Order(StringComparer.Ordinal).ToArray();
            string rootClock=Canonical(domain.ClockId);
            for(int bit=0;bit<reg.Type.Width;bit++)foreach(string port in new[]{"Q","D"})
            {
                cancellationToken.ThrowIfCancellationRequested();if(objects.Count>=MaxLogicalObjects)throw Error("ConstraintLimit","/inventory","Logical Q/D-bit inventory exceeds8192 objects.");
                string[] nextStatements=port=="D"?nextIds:[];
                string id=Hash(new{modelContentHash=report.ContentHash,storageId=reg.Id,port,bit,processId,domainId,nextStatementIds=nextStatements});
                endpointIds.Add((reg.Id,port,bit),id);
                objects.Add(Data(new{id,kind="LogicalRegisterBit",storageId=reg.Id,port,bit,processId,domainId,clockId=clockIds[rootClock],nextStatementIds=nextStatements,source=Source(reg.Source)}));
                if(port=="D")dEndpoints.Add(id,(domainId,clockIds[rootClock]));
            }
        }
        var selectors=new List<JsonElement>();var exceptions=new List<JsonElement>();var obligations=new List<JsonElement>();var delayRequirements=new List<JsonElement>();
        var excepted=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var fact in report.PatternFacts.OrderBy(f=>f.PatternId,StringComparer.Ordinal).ThenBy(f=>f.SourceDomainId,StringComparer.Ordinal).ThenBy(f=>f.SourceStorageId,StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if(fact.Kind is not("Level" or "Gray")||fact.Stages is not(2 or 3)||fact.Width<1||fact.Rationale.Length is <1 or >2048||string.IsNullOrWhiteSpace(fact.Rationale))
                throw Error("PatternFact","/exceptions","Only complete internally checked Level/Gray chain facts are eligible.");
            string sourceId=Canonical(fact.SourceStorageId),targetId=Canonical(fact.TargetStorageId);
            if(!storage.TryGetValue(sourceId,out var source)||!storage.TryGetValue(targetId,out var target)||source.Kind!=IrStorageKind.Register||target.Kind!=IrStorageKind.Register||source.Type.Width!=fact.Width||target.Type.Width!=fact.Width||report.RegisterDomains[sourceId]!=fact.SourceDomainId||report.RegisterDomains[targetId]!=fact.DestinationDomainId||fact.SourceDomainId==fact.DestinationDomainId)
                throw Error("ExceptionEndpoints","/exceptions","Exact registered source-Q and destination stage0-D of the reviewed directional chain are required.");
            if(!report.Crossings.Any(c=>Canonical(c.SourceStorageId)==sourceId&&Canonical(c.TargetStorageId)==targetId&&c.PatternId==fact.PatternId&&c.SourceDomainId==fact.SourceDomainId&&c.DestinationDomainId==fact.DestinationDomainId&&c.Classification==(fact.Kind=="Level"?"ApprovedLevelFirstStage":"ApprovedGrayFirstStage")))
                throw Error("ExceptionCrossing","/exceptions","Chain facts must bind an actually classified approved first-stage crossing.");
            string fromRoot=Canonical(domains[fact.SourceDomainId].ClockId),toRoot=Canonical(domains[fact.DestinationDomainId].ClockId);
            if(fromRoot==toRoot)throw Error("ExceptionDirection","/exceptions","Same-root register paths remain normally timed.");
            string eid=Hash(new{modelContentHash=report.ContentHash,fact.PatternId,fact.Kind,sourceDomainId=fact.SourceDomainId,destinationDomainId=fact.DestinationDomainId,sourceId,targetId});
            string fromSelector=Hash(new{exceptionId=eid,side="from-Q"}),toSelector=Hash(new{exceptionId=eid,side="to-stage0-D"});
            string[] from=Enumerable.Range(0,fact.Width).Select(b=>endpointIds[(sourceId,"Q",b)]).Order(StringComparer.Ordinal).ToArray();
            string[] to=Enumerable.Range(0,fact.Width).Select(b=>endpointIds[(targetId,"D",b)]).Order(StringComparer.Ordinal).ToArray();
            selectors.Add(Data(new{id=fromSelector,expectedIds=from,resolvedIds=from}));selectors.Add(Data(new{id=toSelector,expectedIds=to,resolvedIds=to}));
            foreach(string endpoint in to)if(!excepted.TryAdd(endpoint,eid))throw Error("ExceptionOverlap","/exceptions","A stage0-D bit cannot acquire multiple exceptions.");
            string[] downstream=fact.StageRegisterIds.Skip(1).Select(Canonical).ToArray();
            exceptions.Add(Data(new{id=eid,kind=fact.Kind,patternId=fact.PatternId,sourceDomainId=fact.SourceDomainId,destinationDomainId=fact.DestinationDomainId,direction=fact.SourceDomainId+"->"+fact.DestinationDomainId,sourceClockId=clockIds[fromRoot],destinationClockId=clockIds[toRoot],fromSelectorId=fromSelector,toSelectorId=toSelector,rationale=fact.Rationale,downstreamNormallyTimedStorageIds=downstream}));
            if(fact.Kind=="Gray")foreach(string kind in new[]{"MaxDelay","BusSkew"})
            {
                UInt128 bound=rootPeriodsFs[fromRoot]<rootPeriodsFs[toRoot]?rootPeriodsFs[fromRoot]:rootPeriodsFs[toRoot];
                string id=Hash(new{exceptionId=eid,kind});string limit=bound.ToString(CultureInfo.InvariantCulture);
                delayRequirements.Add(Data(new{id,exceptionId=eid,kind,fromSelectorId=fromSelector,toSelectorId=toSelector,maximumFs=limit}));
                obligations.Add(Data(new{id,exceptionId=eid,kind,fromSelectorId=fromSelector,toSelectorId=toSelector,valueFs=limit}));
            }
        }
        // Protocol-guarded payload crossings never create a first-stage exception.
        foreach(var payload in report.Crossings.Where(c=>c.Classification=="ApprovedFifoPayload"))
        {
            string target=Canonical(payload.TargetStorageId);
            if(Enumerable.Range(0,storage[target].Type.Width).Any(bit=>excepted.ContainsKey(endpointIds[(target,"D",bit)])))
                throw Error("PayloadException","/exceptions","FIFO payload-D paths retain their normally-timed obligation.");
        }
        foreach(var fact in report.PatternFacts)foreach(string stage in fact.StageRegisterIds.Skip(1).Select(Canonical))
            if(Enumerable.Range(0,storage[stage].Type.Width).Any(bit=>excepted.ContainsKey(endpointIds[(stage,"D",bit)])))
                throw Error("DownstreamException","/exceptions","All downstream synchronization stages remain normally timed.");
        JsonElement inventory=Data(objects.OrderBy(o=>o.GetProperty("id").GetString(),StringComparer.Ordinal).ToArray());
        JsonElement requirements=Data(new{registerData=dEndpoints.OrderBy(p=>p.Key,StringComparer.Ordinal).Select(p=>new{objectId=p.Key,domainId=p.Value.Domain,clockId=p.Value.Clock,disposition=excepted.ContainsKey(p.Key)?"FirstStageException":"NormallyTimed",exceptionId=excepted.GetValueOrDefault(p.Key)}),delayBounds=delayRequirements.OrderBy(o=>o.GetProperty("id").GetString(),StringComparer.Ordinal)});
        string inventoryHash=CanonicalJson.Hash(inventory),requirementsHash=CanonicalJson.Hash(requirements);
        JsonElement clocks=Data(clockRows);
        string goalId=Hash(new{profile="m30-logical-constraints-v1",analysisIdentity=report.AnalysisIdentity,assumptionsHash=report.AssumptionsHash,reviewedBindingsHash=report.ReviewedBindingsHash,modelContentHash=report.ContentHash,sourceCatalogHash=report.SourceCatalogHash,inventoryHash,requirementsHash,clocks,exceptions=exceptions.OrderBy(e=>e.GetProperty("id").GetString(),StringComparer.Ordinal)});
        JsonElement original=Data(new{schema=ManifestSchema,goalId,analysisIdentity=report.AnalysisIdentity,assumptionsHash=report.AssumptionsHash,reviewedBindingsHash=report.ReviewedBindingsHash,modelContentHash=report.ContentHash,sourceCatalogHash=report.SourceCatalogHash,inventoryHash,requirementsHash,clocks,inventory,requirements,selectors=selectors.OrderBy(e=>e.GetProperty("id").GetString(),StringComparer.Ordinal),exceptions=exceptions.OrderBy(e=>e.GetProperty("id").GetString(),StringComparer.Ordinal),obligations=obligations.OrderBy(e=>e.GetProperty("id").GetString(),StringComparer.Ordinal)});
        string json=CanonicalJson.Canonical(original);if(Utf8.GetByteCount(json)>MaxManifestBytes)throw Error("ConstraintLimit","/","Complete logical manifest exceeds2MiB.");
        return new(original);
    }

    public static string CreateManifest(ClockedConstraintGoal originalGoal)
    { ArgumentNullException.ThrowIfNull(originalGoal);return CanonicalJson.Canonical(originalGoal.Original); }

    public static ClockedConstraintResult Audit(ClockedConstraintGoal originalGoal,string candidateJson,string? favorableTimingAnnotation=null,CancellationToken cancellationToken=default)
    {
        ArgumentNullException.ThrowIfNull(originalGoal);cancellationToken.ThrowIfCancellationRequested();
        try
        {
            if(candidateJson is null||candidateJson.Length>MaxManifestBytes||Utf8.GetByteCount(candidateJson)>MaxManifestBytes)throw Error("ConstraintLimit","/","Candidate manifest exceeds2MiB.");
            if(favorableTimingAnnotation?.Length>2048)throw Error("AnnotationLimit","/annotation","Ignored timing annotation still has a finite text budget.");
            var candidate=CanonicalJson.Parse(candidateJson,MaxManifestBytes);var wanted=originalGoal.Original;
            Fields(candidate,"schema goalId analysisIdentity assumptionsHash reviewedBindingsHash modelContentHash sourceCatalogHash inventoryHash requirementsHash clocks inventory requirements selectors exceptions obligations","/");
            foreach(string field in new[]{"schema","goalId","analysisIdentity","assumptionsHash","reviewedBindingsHash","modelContentHash","sourceCatalogHash","inventoryHash","requirementsHash"})
                if(!Same(candidate.GetProperty(field),wanted.GetProperty(field)))throw Error("ConstraintContext","/"+field,"Manifest differs from independently retained model/source/inventory/requirements context.");
            foreach(var section in new[]{("clocks","ClockCoverage"),("inventory","ConstraintInventory"),("requirements","ChangedRequirements")})
                if(!Same(candidate.GetProperty(section.Item1),wanted.GetProperty(section.Item1)))throw Error(section.Item2,"/"+section.Item1,"Missing, added or weakened original obligations cannot satisfy the retained goal.");
            var inventoryIds=wanted.GetProperty("inventory").EnumerateArray().Select(o=>o.GetProperty("id").GetString()!).ToHashSet(StringComparer.Ordinal);
            var originalSelectors=Index(wanted.GetProperty("selectors"),"/original/selectors");var selectors=Index(candidate.GetProperty("selectors"),"/selectors");
            if(!originalSelectors.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(selectors.Keys))throw Error("SelectorSet","/selectors","All and only original reviewed selectors are required.");
            foreach(var pair in selectors)
            {
                cancellationToken.ThrowIfCancellationRequested();Fields(pair.Value,"id expectedIds resolvedIds","/selectors/"+pair.Key);
                var expected=Ids(pair.Value.GetProperty("expectedIds"),"/selectors/"+pair.Key);var resolved=Ids(pair.Value.GetProperty("resolvedIds"),"/selectors/"+pair.Key);
                var actual=expected.Where(inventoryIds.Contains).Order(StringComparer.Ordinal).ToArray();
                if(!expected.SequenceEqual(actual)||!resolved.SequenceEqual(actual)||!Same(pair.Value,originalSelectors[pair.Key]))
                    throw Error("SelectorScope","/selectors/"+pair.Key,"Selectors must resolve all and only their original explicit native Q/stage0-D bit objects; wildcards, empty, broad or changed selections reject.");
            }
            var originalExceptions=Index(wanted.GetProperty("exceptions"),"/original/exceptions");var exceptions=Index(candidate.GetProperty("exceptions"),"/exceptions");
            if(!originalExceptions.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(exceptions.Keys))throw Error("ExceptionSet","/exceptions","Missing or additional exceptions cannot satisfy retained crossing obligations.");
            foreach(var pair in exceptions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if(!Same(pair.Value,originalExceptions[pair.Key]))throw Error("ExceptionScope","/exceptions/"+pair.Key,"Only the original directional registered-Q to first-stage-D reviewed pattern/rationale is an exception; downstream stages and payloads remain normally timed.");
            }
            var originalObligations=Index(wanted.GetProperty("obligations"),"/original/obligations");var obligations=Index(candidate.GetProperty("obligations"),"/obligations");
            if(!originalObligations.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(obligations.Keys))throw Error("DelayObligationSet","/obligations","Every original Gray max-delay and bus-skew obligation remains separately mandatory.");
            foreach(var pair in obligations)
            {
                cancellationToken.ThrowIfCancellationRequested();Fields(pair.Value,"id exceptionId kind fromSelectorId toSelectorId valueFs","/obligations/"+pair.Key);
                var original=originalObligations[pair.Key];foreach(string field in new[]{"id","exceptionId","kind","fromSelectorId","toSelectorId"})
                    if(!Same(pair.Value.GetProperty(field),original.GetProperty(field)))throw Error("DelayObligationScope","/obligations/"+pair.Key,"Gray delay/skew constraints bind exact unchanged directional endpoint groups.");
                UInt128 value=Time(pair.Value.GetProperty("valueFs")),maximum=Time(original.GetProperty("valueFs"));
                if(value==0||value>maximum)throw Error("DelayObligationBound","/obligations/"+pair.Key,"Gray max-delay and bus-skew are positive and cannot exceed the smaller selected root period.");
            }
            cancellationToken.ThrowIfCancellationRequested();
            return new(Data(new{schema="chdl.clocks.m30.logical-constraint-result.v1",structuralStatus="Passed",physicalStatus="NotEvaluated",logicalCoverageComplete=true,originalGoalId=originalGoal.Identity,analysisIdentity=originalGoal.AnalysisIdentity,assumptionsHash=originalGoal.AssumptionsHash,reviewedBindingsHash=originalGoal.ReviewedBindingsHash,modelContentHash=originalGoal.ContentHash,sourceCatalogHash=originalGoal.SourceCatalogHash,inventoryHash=originalGoal.InventoryHash,requirementsHash=originalGoal.RequirementsHash,manifestHash=IrIdentity.Hash(candidateJson),counts=new{logicalObjects=inventoryIds.Count,registerData=wanted.GetProperty("requirements").GetProperty("registerData").GetArrayLength(),clocks=candidate.GetProperty("clocks").GetArrayLength(),exceptions=exceptions.Count,selectors=selectors.Count,delayObligations=obligations.Count},favorableTimingAnnotationIgnored=true,ignoredAnnotationHash=favorableTimingAnnotation is null?null:IrIdentity.Hash(favorableTimingAnnotation),qualified=false,toolLaunches=0,physicalMapping="NotEvaluated",sta="NotEvaluated",logicalEndpointBinding="canonical-content/storage/bit/owner/Next; not a physical pin selector"}));
        }
        catch(ClockedConstraintException){throw;}
        catch(OperationCanceledException){throw;}
        catch(Exception e)when(e is ProtocolContractException or JsonException or InvalidOperationException or ArgumentException or FormatException or OverflowException or KeyNotFoundException)
        {throw Error("ConstraintShape","/","Malformed, duplicate, excessive or unsupported logical constraint manifest.");}
    }
    private static UInt128 Time(JsonElement value)
    {
        string text=value.GetString()??throw Error("DelayObligationBound","/obligations","Canonical integer femtoseconds required.");
        if(text.Length is <1 or >16||!UInt128.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var parsed)||parsed.ToString(CultureInfo.InvariantCulture)!=text)throw Error("DelayObligationBound","/obligations","Canonical finite integer femtoseconds required.");
        return parsed;
    }
    private static Dictionary<string,JsonElement> Index(JsonElement value,string at)
    {
        if(value.ValueKind!=JsonValueKind.Array||value.GetArrayLength()>MaxLogicalObjects)throw Error("ConstraintShape",at,"Bounded exact inventory array required.");
        var result=new Dictionary<string,JsonElement>(StringComparer.Ordinal);
        foreach(var row in value.EnumerateArray())if(!result.TryAdd(row.GetProperty("id").GetString()!,row))throw Error("ConstraintDuplicate",at,"Repeated exact identity.");
        return result;
    }
    private static string[] Ids(JsonElement value,string at)
    {
        if(value.ValueKind!=JsonValueKind.Array||value.GetArrayLength() is <1 or >MaxLogicalObjects)throw Error("SelectorScope",at,"Nonempty finite exact bit selections required.");
        string[] ids=value.EnumerateArray().Select(x=>x.GetString()??"").ToArray();
        if(ids.Distinct(StringComparer.Ordinal).Count()!=ids.Length||!ids.SequenceEqual(ids.Order(StringComparer.Ordinal)))throw Error("SelectorScope",at,"Distinct canonically ordered exact IDs required.");return ids;
    }
    private static void Fields(JsonElement value,string names,string at)
    {
        if(value.ValueKind!=JsonValueKind.Object||!value.EnumerateObject().Select(p=>p.Name).ToHashSet(StringComparer.Ordinal).SetEquals(names.Split(' ')))throw Error("ConstraintShape",at,"Closed logical constraint fields required.");
    }
}
