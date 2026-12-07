using System.Globalization;
using System.Text;
using System.Text.Json;
using CSharpHDL.Protocol;

namespace CSharpHDL.Eda;

public sealed record Ecp5PhysicalMetricInput(Ecp5PhysicalManagedPrepareInput Preparation,string Stdout,string Stderr,
    string ProcessEvidenceJson,string ActualTimingReportJson,string JobResultJson,string DeclarationJson);
public sealed record Ecp5PhysicalMetricResult(EdaDocument Document,string Code,int ExitCode,bool Complete,bool GoalPassed);
public sealed class Ecp5PhysicalMetricException(string code,string location,string message):Exception(message)
{public string Code{get;}=code;public string Location{get;}=location;}
internal sealed record Ecp5PhysicalMetricTiming(string MinimumModeledSetupPs,string MinimumModeledHoldPs,
    string MinimumNativeSetupPs,string MinimumNativeHoldPs,string WorstModeledSetupEndpoint,string WorstModeledHoldEndpoint,string WorstNativeSetupEndpoint,string WorstNativeHoldEndpoint,int Endpoints,int Queries,int NegativeSetupEndpoints,int NegativeHoldEndpoints,JsonElement Bounds);

/// <summary>Pure final metric admission. Content hashes and conditional timing never authorize processes or hardware.</summary>
public static class Ecp5PhysicalMetrics
{
    public const string Version="chdl.eda.ecp5-physical-metrics.v1";
    public const string DeclarationVersion="chdl.eda.ecp5-physical-metric-declaration.v1";
    public const string Corner="SelectedEcp5Speed6DatabaseEnvelope";
    public const string PathGroup="AllOriginalRegisterDataAndApplicableSynchronousControls";
    public const string DefaultDeclarationJson="""{"schema":"chdl.eda.ecp5-physical-metric-declaration.v1","stage":"PackedRoutedImplementation","timeUnit":"ps","resourceUnit":"NativePrimitiveAndPackedBelCounts","corner":"SelectedEcp5Speed6DatabaseEnvelope","clock":{"id":"root","periodPs":"40000","setupUncertaintyPs":"600","holdUncertaintyPs":"600"},"pathGroup":"AllOriginalRegisterDataAndApplicableSynchronousControls","kind":"ActualFinal","requiredMetrics":["setup","hold","resources"]}""";
    private const int MaxBytes=32*1024*1024;
    private static readonly UTF8Encoding Utf8=new(false,true);
    private static readonly JsonSerializerOptions Json=new(){PropertyNamingPolicy=JsonNamingPolicy.CamelCase};
    public static string InputIdentity(Ecp5PhysicalMetricInput input)
    {
        try{return CanonicalJson.Hash(InputHashes(input));}
        catch(Ecp5PhysicalMetricException){throw;}
        catch(Exception e)when(e is ArgumentException or InvalidOperationException or JsonException or ProtocolContractException or OverflowException)
        {throw Error("MetricShape","/input","Bounded complete UTF-8 input required.");}
    }
    public static Ecp5PhysicalMetricResult Normalize(Ecp5PhysicalMetricInput input,string independentlyRetainedInputHash,CancellationToken token=default)
    {
        try{return NormalizeCore(input,independentlyRetainedInputHash,token);}
        catch(Ecp5PhysicalMetricException){throw;}catch(OperationCanceledException){throw;}
        catch(Ecp5PhysicalManagedException e){throw Error("MetricRebuild."+e.Code,e.Location,e.Message);}
        catch(Ecp5PhysicalTimingException e){throw Error("MetricRebuild."+e.Code,e.Location,e.Message);}
        catch(Ecp5PhysicalCoverageException e){throw Error("MetricRebuild."+e.Code,e.Location,e.Message);}
        catch(Exception e)when(e is ArgumentException or InvalidOperationException or JsonException or ProtocolContractException or OverflowException or FormatException or KeyNotFoundException or NullReferenceException)
        {throw Error("MetricShape","/input","Malformed, missing, excessive or noncanonical metric evidence.");}
    }
    private static Ecp5PhysicalMetricResult NormalizeCore(Ecp5PhysicalMetricInput input,string expected,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();Digest(expected);var hashes=InputHashes(input);string identity=CanonicalJson.Hash(hashes);
        if(identity!=expected)throw Error("MetricStaleInput","/inputHash","All exact raw inputs must match the independently retained artifact-index identity.");
        var declaration=ValidateDeclaration(input.DeclarationJson);
        var prepared=Ecp5PhysicalManagedStages.Prepare(input.Preparation,token);
        var repeated=Ecp5PhysicalManagedStages.Verify(prepared.Model.Data.GetRawText(),prepared.CoverageInput.Data.GetRawText(),input.Stdout,input.Stderr,input.Preparation.NativeRouteReportJson,input.ProcessEvidenceJson,token);
        var actual=CanonicalJson.Parse(input.ActualTimingReportJson,4*1024*1024);CanonicalJson.VerifyIntegrity(actual);
        if(CanonicalJson.Canonical(actual)!=CanonicalJson.Canonical(repeated.Report.Data))throw Error("MetricReportMismatch","/actualTimingReport","A sealed positive summary is not a substitute for complete raw-input regeneration.");
        var context=CanonicalJson.Parse(input.Preparation.ContextJson,65536);var verifier=actual.GetProperty("verification");string outcome=Text(verifier,"outcome");
        ValidateJob(input.JobResultJson,input,prepared,actual,context,outcome);
        bool rawComplete=Bool(verifier,"evidenceComplete")&&Bool(verifier,"coverageComplete")&&Bool(verifier,"dataAndApplicableControlsComplete")&&Bool(verifier,"resourcesComplete")&&Bool(verifier,"mappedParentFunctionComplete")&&outcome is "Passed" or "FailedTiming";
        JsonElement coverage=ValidateCoverage(actual,prepared.Model);
        string? blocker=Text(declaration,"corner")!=Corner?"UnsupportedCorner":Text(declaration,"kind")=="Estimate"?"EstimateNotFinal":!rawComplete?"InvalidEvidence":null;
        Ecp5PhysicalMetricTiming? timing=null;JsonElement? resources=null;
        if(blocker is null)
        {timing=SummarizeBounds(verifier.GetProperty("bounds"),prepared.Model.Data.GetProperty("bounds"));resources=ValidateResources(actual.GetProperty("resources"),Text(context,"variant"));}
        bool complete=blocker is null;bool negative=timing is not null&&(timing.NegativeSetupEndpoints!=0||timing.NegativeHoldEndpoints!=0);
        if(complete&&((outcome=="FailedTiming")!=negative))throw Error("MetricSignConflict","/timing","Modeled/native signs must agree with actual verifier outcome.");
        string code=blocker??(negative?"FailedTiming":"Passed");bool passed=complete&&!negative;int exit=passed?0:complete?43:42;
        var identities=CanonicalJson.Parse(JsonSerializer.Serialize(context.EnumerateObject().Where(p=>p.Name!="recordIntegrity").ToDictionary(p=>p.Name,p=>p.Value)));
        var document=Seal(new
        {
            schema=Version,inputHash=identity,inputHashes=hashes,code,exitCode=exit,complete,goalPassed=passed,rawEvidenceComplete=rawComplete,
            declaration,identities,stage="PackedRoutedImplementation",timeUnit="ps",resourceUnit="NativePrimitiveAndPackedBelCounts",
            corner=new{name=Text(declaration,"corner"),supported=Text(declaration,"corner")==Corner,databaseHash=Ecp5PhysicalManagedStages.TimingDatabaseHash,speedGrade="6",scope="SelectedSourceBoundDatabaseEnvelope",physicalPvtQualified=false},
            clock=declaration.GetProperty("clock"),pathGroup=PathGroup,coverage,timing,resources,
            budget=new{scope="EntireActualRouteJob",jobMilliseconds=ValidateBudget(CanonicalJson.Parse(input.JobResultJson,4*1024*1024)),exclusiveLimitMilliseconds=300000,withinBudget=true},
            process=actual.GetProperty("process"),actualJob=CanonicalJson.Parse(input.JobResultJson,4*1024*1024).GetProperty("status"),
            provenance=new{modelHash=prepared.Model.Identity,coverageInputHash=prepared.CoverageInput.Identity,timingReportHash=Ecp5PhysicalTimingWire.HashText(input.ActualTimingReportJson),processEvidenceHash=Ecp5PhysicalTimingWire.HashText(input.ProcessEvidenceJson),jobResultHash=Ecp5PhysicalTimingWire.HashText(input.JobResultJson),sourceProof="OriginalQualifiedMappedFunctionPlusExactCurrentRoutedArtifacts",preparedFunctionNotRelabeled=true},
            ancillaryFmax=ReadFmax(input.Preparation.NativeRouteReportJson),
            firstDiagnostic=blocker is not null?new{code=blocker,objectId=(string?)null}:negative?new{code="NegativeSlack",objectId=timing!.Bounds.EnumerateArray().First(b=>Number(Text(b,"modeledSetupPs"))<0||Number(Text(b,"modeledHoldPs"))<0||Number(Text(b,"nativeSetupPs"))<0||Number(Text(b,"nativeHoldPs"))<0).GetProperty("endpoint").GetString()}:null,
            conditionalSoftwareModelScopeOnly=true,physicalClockQualified=false,physicalRailCarrierQualified=false,physicalPvtQualified=false,physicalPowerUpQualified=false,observedHardwareQualified=false,fullMilestoneGoalQualified=false,programmingAuthority=false,toolLaunches=0
        });
        token.ThrowIfCancellationRequested();return new(document,code,exit,complete,passed);
    }
    internal static JsonElement ValidateDeclaration(string raw)
    {
        JsonElement d;try{d=CanonicalJson.Parse(raw,32768);Keys(d,"schema","stage","timeUnit","resourceUnit","corner","clock","pathGroup","kind","requiredMetrics");}
        catch(Exception e)when(e is ProtocolContractException or InvalidOperationException or KeyNotFoundException){throw Error("MetricDeclarationShape","/declaration","Closed canonical declaration required.");}
        Require(Text(d,"schema")==DeclarationVersion,"MetricDeclarationShape","/declaration/schema");
        Require(Text(d,"stage")=="PackedRoutedImplementation","MetricDeclarationStage","/declaration/stage");Require(Text(d,"timeUnit")=="ps","MetricDeclarationTimeUnit","/declaration/timeUnit");
        Require(Text(d,"resourceUnit")=="NativePrimitiveAndPackedBelCounts","MetricDeclarationResourceUnit","/declaration/resourceUnit");
        var clock=d.GetProperty("clock");Keys(clock,"id","periodPs","setupUncertaintyPs","holdUncertaintyPs");
        Require(Text(clock,"id")=="root"&&Text(clock,"periodPs")=="40000"&&Text(clock,"setupUncertaintyPs")=="600"&&Text(clock,"holdUncertaintyPs")=="600","MetricDeclarationClock","/declaration/clock");
        Require(Text(d,"pathGroup")==PathGroup,"MetricDeclarationPathGroup","/declaration/pathGroup");Require(Text(d,"kind") is "ActualFinal" or "Estimate","MetricDeclarationKind","/declaration/kind");
        string corner=Text(d,"corner");Require(corner.Length is >0 and <=128,"MetricDeclarationShape","/declaration/corner");
        var metrics=d.GetProperty("requiredMetrics");Require(metrics.ValueKind==JsonValueKind.Array&&metrics.GetArrayLength()==3&&metrics.EnumerateArray().Select(v=>v.GetString()).Order(StringComparer.Ordinal).SequenceEqual(new[]{"hold","resources","setup"}),"MetricRequiredSet","/declaration/requiredMetrics");return d;
    }
    internal static Ecp5PhysicalMetricTiming SummarizeBounds(JsonElement native,JsonElement modeled)
    {
        var expected=new Dictionary<string,(decimal Setup,decimal Hold)>(StringComparer.Ordinal);
        foreach(var b in modeled.EnumerateArray())if(!expected.TryAdd(Text(b,"endpoint"),(Number(Text(b,"setupSlackPs")),Number(Text(b,"holdSlackPs")))))throw Error("MetricEndpointSet","/bounds","Duplicate original endpoint.");
        Require(expected.Count>0,"MetricEndpointSet","/bounds");var rows=new SortedDictionary<string,(decimal Ms,decimal Mh,decimal Ns,decimal Nh)>(StringComparer.Ordinal);
        var seen=new HashSet<(string,string)>();
        foreach(var b in native.EnumerateArray())
        {
            string endpoint=Text(b,"endpoint"),kind=Text(b,"kind");Require(expected.TryGetValue(endpoint,out var value)&&kind is "setup" or "hold"&&seen.Add((endpoint,kind)),"MetricEndpointSet","/bounds/"+endpoint);
            Require(b.GetProperty("pathCount").GetInt32()==1,"MetricUnanalyzedPath","/bounds/"+endpoint);decimal ns=Number(Text(b,"nativeSlackPs")),ms=Number(Text(b,"modeledSlackPs"));
            Require(ms==(kind=="setup"?value.Setup:value.Hold)&&Math.Abs(ns-ms)<0.01m,"MetricSlackMismatch","/bounds/"+endpoint);
            var old=rows.GetValueOrDefault(endpoint);rows[endpoint]=kind=="setup"?(ms,old.Mh,ns,old.Nh):(old.Ms,ms,old.Ns,ns);
        }
        Require(seen.Count==expected.Count*2&&expected.Keys.All(e=>seen.Contains((e,"setup"))&&seen.Contains((e,"hold"))),"MetricEndpointSet","/bounds");
        var bounds=CanonicalJson.Parse(JsonSerializer.Serialize(rows.Select(p=>new{endpoint=p.Key,modeledSetupPs=Format(p.Value.Ms),modeledHoldPs=Format(p.Value.Mh),nativeSetupPs=Format(p.Value.Ns),nativeHoldPs=Format(p.Value.Nh),setupPathCount=1,holdPathCount=1})));
        return new(Format(rows.Values.Min(b=>b.Ms)),Format(rows.Values.Min(b=>b.Mh)),Format(rows.Values.Min(b=>b.Ns)),Format(rows.Values.Min(b=>b.Nh)),rows.OrderBy(p=>p.Value.Ms).ThenBy(p=>p.Key,StringComparer.Ordinal).First().Key,rows.OrderBy(p=>p.Value.Mh).ThenBy(p=>p.Key,StringComparer.Ordinal).First().Key,rows.OrderBy(p=>p.Value.Ns).ThenBy(p=>p.Key,StringComparer.Ordinal).First().Key,rows.OrderBy(p=>p.Value.Nh).ThenBy(p=>p.Key,StringComparer.Ordinal).First().Key,rows.Count,seen.Count,rows.Values.Count(b=>b.Ms<0||b.Ns<0),rows.Values.Count(b=>b.Mh<0||b.Nh<0),bounds);
    }
    internal static JsonElement ValidateResources(JsonElement resources,string variant)
    {
        Require(Text(resources,"stage")=="PackedRoutedImplementation"&&Text(resources,"units")=="NativePrimitiveAndPackedBelCounts"&&Bool(resources,"complete"),"MetricResourceScope","/resources");
        string[] names=["lut4Logic","flipFlops","ccu2c","blockRam","dsp","pll","carryHalfBels","totalCombBels","packedSlices"];
        var counts=new Dictionary<string,int>(StringComparer.Ordinal);foreach(string name in names){Require(resources.TryGetProperty(name,out var metric)&&metric.ValueKind==JsonValueKind.Number&&metric.TryGetInt32(out _),"MetricResourceMissing","/resources/"+name);int value=metric.GetInt32();Require(value>=0,"MetricResourceRange","/resources/"+name);counts.Add(name,value);}
        Require(counts["lut4Logic"]<=512&&counts["flipFlops"]<=128&&counts["ccu2c"]<=64&&counts["blockRam"]==0&&counts["dsp"]==0&&counts["pll"]==0&&(variant!="B"||counts["ccu2c"]==0),"MetricResourceCap","/resources");
        Require(counts["carryHalfBels"]==2*counts["ccu2c"]&&counts["totalCombBels"]==counts["lut4Logic"]+counts["carryHalfBels"],"MetricResourceNormalization","/resources");
        return CanonicalJson.Parse(JsonSerializer.Serialize(new{stage="PackedRoutedImplementation",units="NativePrimitiveAndPackedBelCounts",counts,caps=new{lut4Logic=512,flipFlops=128,ccu2c=64,blockRam=0,dsp=0,pll=0},allActualCarryPairsIncluded=true,original=resources}));
    }
    private static JsonElement ValidateCoverage(JsonElement report,EdaDocument model)
    {
        var c=report.GetProperty("coverageCertificate");var counts=c.GetProperty("counts");var inv=model.Data.GetProperty("inventory");
        Require(Bool(c,"coverageComplete")&&counts.GetProperty("excepted").GetInt32()==0,"MetricCoverage","/coverage");
        var modelEndpoints=inv.GetProperty("endpoints").EnumerateArray().ToDictionary(e=>Text(e,"id"),StringComparer.Ordinal);var requirements=c.GetProperty("requirements").EnumerateArray().ToArray();
        Require(requirements.Length==modelEndpoints.Count&&counts.GetProperty("endpoints").GetInt32()==modelEndpoints.Count&&counts.GetProperty("requirements").GetInt32()==modelEndpoints.Count,"MetricCoverage","/coverage/counts");
        var used=new HashSet<string>(StringComparer.Ordinal);var na=new List<object>();int constrained=0;
        foreach(var row in requirements)
        {
            string id=Text(row,"objectId");Require(used.Add(id)&&modelEndpoints.TryGetValue(id,out _),"MetricCoverage","/coverage/"+id);var expected=modelEndpoints[id];string role=Text(expected,"role");
            Require(Text(row,"kind")==role,"MetricCoverage","/coverage/"+id);
            if(role=="AsyncObservation")
            {Require(Text(row,"disposition")=="NotApplicable"&&Text(row,"rationaleHash")==Text(expected,"rationaleHash"),"MetricCoverage","/coverage/"+id);na.Add(new{objectId=id,role,rationaleHash=Text(row,"rationaleHash")});}
            else{Require(role is "RootClock" or "RegisterData" or "RegisterEnable" or "SynchronousReset"&&Text(row,"disposition")=="Constrained"&&Text(row,"clockId")=="root","MetricCoverage","/coverage/"+id);constrained++;}
        }
        int checks=inv.GetProperty("checks").GetArrayLength(),registers=inv.GetProperty("registers").GetArrayLength();
        Require(counts.GetProperty("checks").GetInt32()==checks&&counts.GetProperty("startpoints").GetInt32()==registers&&counts.GetProperty("clockSinks").GetInt32()==registers&&counts.GetProperty("constrained").GetInt32()==constrained&&counts.GetProperty("notApplicable").GetInt32()==na.Count,"MetricCoverage","/coverage/counts");
        return CanonicalJson.Parse(JsonSerializer.Serialize(new{complete=true,endpoints=modelEndpoints.Count,registerLaunches=registers,clockSinks=registers,checks,queries=2*checks,constrained,notApplicable=na,excepted=0,certificateHash=CanonicalJson.Hash(c,"recordIntegrity"),inventoryHash=Text(c,"inventoryHash"),requirementsHash=Text(c,"originalRequirementsHash")}));
    }
    internal static long ValidateBudget(JsonElement job)
    {
        Require(job.TryGetProperty("jobMilliseconds",out var observed)&&observed.ValueKind==JsonValueKind.Number&&observed.TryGetInt64(out _),"MetricBudget","/job/jobMilliseconds");
        long elapsed=observed.GetInt64();Require(elapsed>=0&&elapsed<300000,"MetricBudget","/job/jobMilliseconds");return elapsed;
    }
    private static void ValidateJob(string raw,Ecp5PhysicalMetricInput input,Ecp5PhysicalManagedPreparation prepared,JsonElement timing,JsonElement context,string outcome)
    {
        var job=CanonicalJson.Parse(raw,4*1024*1024);Keys(job,"schema","status","stages","artifacts","jobMilliseconds","actualJobStarted","variant","seed","scope","goalHash");
        Require(Text(job,"schema")=="chdl-m13-routing-actual-job-v1"&&Bool(job,"actualJobStarted"),"MetricJobState","/job");_ = ValidateBudget(job);var status=job.GetProperty("status");
        foreach(string key in new[]{"jobPlanHash","jobId","attemptId"})Require(Text(status,key)==Text(context,key),"MetricJobIdentity","/job/"+key);
        Require(Text(job,"goalHash")==Text(context,"goalRawHash")&&Text(job,"variant")==Text(context,"variant")&&job.GetProperty("seed").GetInt32().ToString(CultureInfo.InvariantCulture)==Text(context,"seed"),"MetricJobIdentity","/job/context");
        bool pass=outcome=="Passed",failed=outcome=="FailedTiming";
        Require(pass||failed,"MetricJobState","/job/verification");
        Require(Text(status,"processOutcome")=="ProcessCompleted"&&status.GetProperty("exitCode").GetInt32()==0&&Bool(status,"timingEvaluated"),"MetricJobState","/job/process");
        Require(Text(status,"lifecycle")== (pass?"Completed":"Failed")&&Text(status,"code")== (pass?"ProcessCompleted":"TimingFailed")&&Text(status,"verificationOutcome")== (pass?"ScopedOriginalTimingAndLocalBitstreamPassed":"FailedTiming")&&Bool(status,"bitstreamProduced")==pass,"MetricJobState","/job/verification");
        foreach(string flag in new[]{"fullPhysicalGoalQualified","programmingAuthority","physicalPowerUpQualified","observedHardwareQualified"})Require(!Bool(status,flag),"MetricJobAuthority","/job/"+flag);
        string[] ids=pass?["placeRoute","deriveTiming","staticTiming","verifyTiming","bitstream"]:["placeRoute","deriveTiming","staticTiming","verifyTiming"];
        var stages=job.GetProperty("stages").EnumerateArray().ToArray();Require(stages.Select(s=>Text(s,"stageId")).SequenceEqual(ids)&&status.GetProperty("completedStages").GetInt32()==ids.Length,"MetricJobState","/job/stages");
        var expected=new Dictionary<string,(string Hash,int? Bytes)>(StringComparer.Ordinal);
        void Raw(string path,string text)=>expected.Add(path,(Ecp5PhysicalTimingWire.HashText(text),Utf8.GetByteCount(text)));
        Raw("build/routed.json",input.Preparation.RoutedNetlistJson);Raw("build/routed.sdf",input.Preparation.Sdf);Raw("build/nextpnr-timing.json",input.Preparation.NativeRouteReportJson);
        expected.Add("build/routed.config",(Text(context,"routedConfigHash"),null));expected.Add("reports/placeRoute-process.json",(Text(context,"routeProcessReceiptHash"),null));
        foreach(var file in prepared.Files)expected.Add(file.Name,(file.Sha256,file.Bytes));Raw("planning/routed-context.json",input.Preparation.ContextJson);
        Raw("logs/staticTiming.stdout.txt",input.Stdout);Raw("logs/staticTiming.stderr.txt",input.Stderr);Raw("reports/staticTiming-process.json",input.ProcessEvidenceJson);Raw("reports/timing.json",input.ActualTimingReportJson);
        var found=new HashSet<string>(StringComparer.Ordinal);int artifactRows=0;
        void Artifact(JsonElement a,string? producer)
        {
            string path=Text(a,"logicalPath"),hash=Text(a,"sha256");Digest(hash);int bytes=a.GetProperty("bytes").GetInt32();Require(bytes>=0,"MetricProducer","/job/artifacts/"+path);
            if(producer is not null){Require(Text(a,"producerStage")==producer&&found.Add(path),"MetricProducer","/job/artifacts/"+path);artifactRows++;}
            if(expected.TryGetValue(path,out var e))Require(hash==e.Hash&&(e.Bytes is null||bytes==e.Bytes),"MetricProducer","/job/artifacts/"+path);
        }
        foreach(var stage in stages)
        {
            string id=Text(stage,"stageId");bool pure=id is "deriveTiming" or "verifyTiming";
            Require(Text(stage,"processCode")== (pure?"NotApplicablePureCore":"ProcessCompleted")&&(pure?stage.GetProperty("exitCode").ValueKind==JsonValueKind.Null:stage.GetProperty("exitCode").GetInt32()==0),"MetricJobState","/job/stages/"+id);
            if(id=="verifyTiming")Require(Text(stage,"verification")==outcome,"MetricJobState","/job/stages/verifyTiming");
            if(id=="staticTiming")Require(Text(stage,"stdoutHash")==Ecp5PhysicalTimingWire.HashText(input.Stdout)&&Text(stage,"stderrHash")==Ecp5PhysicalTimingWire.HashText(input.Stderr),"MetricProducer","/job/stages/staticTiming");
            foreach(var a in stage.GetProperty("artifacts").EnumerateArray())Artifact(a,id);
        }
        Require(expected.Keys.All(found.Contains),"MetricProducer","/job/artifacts");
        var top=job.GetProperty("artifacts").EnumerateArray().ToArray();var uniqueTop=new HashSet<string>(StringComparer.Ordinal);
        foreach(var a in top){Require(uniqueTop.Add(Text(a,"logicalPath")),"MetricProducer","/job/artifacts");Artifact(a,null);}
        Require(status.GetProperty("artifactCount").GetInt32()>=artifactRows&&(!pass||top.Length==status.GetProperty("artifactCount").GetInt32()),"MetricProducer","/job/artifactCount");
    }
    private static JsonElement ReadFmax(string raw)
    {
        using var document=JsonDocument.Parse(raw);var rows=new List<object>();
        if(document.RootElement.TryGetProperty("fmax",out var clocks)&&clocks.ValueKind==JsonValueKind.Object)
            foreach(var clock in clocks.EnumerateObject().Take(32))
            {
                if(clock.Value.TryGetProperty("achieved",out var a)&&a.ValueKind==JsonValueKind.Number&&a.TryGetDecimal(out decimal achieved)&&achieved>0&&achieved<=1000000000m&&clock.Value.TryGetProperty("constraint",out var c)&&c.ValueKind==JsonValueKind.Number&&c.TryGetDecimal(out decimal constraint)&&constraint>0)
                    rows.Add(new{nativeClock=clock.Name,achievedMHz=Format(achieved),constraintMHz=Format(constraint)});
            }
        return CanonicalJson.Parse(JsonSerializer.Serialize(new{kind="NativePlaceRouteSetupEstimate",unit="MHz",nativeReportHash=Ecp5PhysicalTimingWire.HashText(raw),available=rows.Count>0,clocks=rows,usedForGoal=false,notASubstituteForAllEndpointSetupHold=true}));
    }
    private static JsonElement InputHashes(Ecp5PhysicalMetricInput input)
    {
        if(input is null||input.Preparation is null)throw Error("MetricShape","/input","Complete input required.");
        var p=input.Preparation;var material=p.HoldPreparation;
        string[] fields=[p.RoutedNetlistJson,p.Sdf,p.CellDatabaseJson,p.NativeRouteReportJson,p.GoalJson,p.RequirementsJson,p.ObservationRationaleJson,p.ParentMappingReportJson,p.ParentFunctionalReportJson,p.ContextJson,input.Stdout,input.Stderr,input.ProcessEvidenceJson,input.ActualTimingReportJson,input.JobResultJson,input.DeclarationJson];
        if(material is not null)fields=[..fields,material.ParentMappedJson,material.HoldPolicyJson,material.PreparedMappedJson,material.PreparationProofJson];
        long total=0;foreach(string field in fields){if(field is null||Utf8.GetByteCount(field)>MaxBytes)throw Error("MetricLimit","/input","Bounded exact raw input required.");total+=Utf8.GetByteCount(field);}if(total>MaxBytes)throw Error("MetricLimit","/input","Combined raw-input budget exceeded.");
        var values=new SortedDictionary<string,string>(StringComparer.Ordinal){{"preparation",JsonSerializer.Serialize(p,Json)},{"stdout",input.Stdout},{"stderr",input.Stderr},{"processEvidence",input.ProcessEvidenceJson},{"actualTimingReport",input.ActualTimingReportJson},{"jobResult",input.JobResultJson},{"declaration",input.DeclarationJson}};
        return CanonicalJson.Parse(JsonSerializer.Serialize(new{schema="chdl.eda.ecp5-physical-metric-input-identity.v1",rawInputs=values.Select(v=>new{name=v.Key,sha256=Ecp5PhysicalTimingWire.HashText(v.Value),bytes=Utf8.GetByteCount(v.Value)})}));
    }
    private static EdaDocument Seal(object value)
    {
        var p=CanonicalJson.Parse(JsonSerializer.Serialize(value,Json),4*1024*1024-200);string text=CanonicalJson.Canonical(p);text=text[..^1]+",\"recordIntegrity\":{\"algorithm\":\"sha256\",\"payloadHash\":\""+CanonicalJson.Hash(p)+"\"}}";return new EdaDocument(CanonicalJson.Parse(text,4*1024*1024));
    }
    private static void Keys(JsonElement e,params string[] keys){if(e.ValueKind!=JsonValueKind.Object||!e.EnumerateObject().Select(p=>p.Name).ToHashSet(StringComparer.Ordinal).SetEquals(keys))throw Error("MetricDeclarationShape","/","Closed fields required.");}
    private static string Text(JsonElement e,string name)=>e.GetProperty(name).GetString()??throw Error("MetricShape","/"+name,"Text required.");
    private static bool Bool(JsonElement e,string name)=>e.GetProperty(name).GetBoolean();
    private static void Digest(string value){if(value is null||value.Length!=64||value.Any(c=>c is not(>='0' and <='9' or >='a' and <='f')))throw Error("MetricHash","/inputHash","Lowercase SHA256 required.");}
    private static void Require(bool ok,string code,string location){if(!ok)throw Error(code,location,"Exact original stage, unit, object scope, sign or producer evidence differs.");}
    private static decimal Number(string value)
    {if(value.Length is <1 or >48||!decimal.TryParse(value,NumberStyles.AllowLeadingSign|NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out decimal n)||Math.Abs(n)>1000000000000000m||Format(n)!=value)throw Error("MetricNumber","/timing","Finite canonical signed picosecond decimal required.");return n;}
    private static string Format(decimal value)=>value.ToString("0.############################",CultureInfo.InvariantCulture);
    private static Ecp5PhysicalMetricException Error(string code,string location,string message)=>new(code,location,message);
}
