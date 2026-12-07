using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using CSharpHDL.Protocol;

namespace CSharpHDL.Eda;

public static partial class Ecp5PhysicalManagedStages
{

    public static Ecp5PhysicalManagedVerification Verify(string modelJson,string coverageInputJson,string stdout,string stderr,
        string resourceEvidenceJson,string processEvidenceJson,CancellationToken token=default)
    {
        try{return VerifyCore(modelJson,coverageInputJson,stdout,stderr,resourceEvidenceJson,processEvidenceJson,token);}
        catch(Ecp5PhysicalManagedException){throw;}catch(Ecp5PhysicalTimingException){throw;}catch(Ecp5PhysicalCoverageException){throw;}
        catch(Exception e)when(e is ProtocolContractException or JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException or FormatException or OverflowException or NullReferenceException)
        {throw Error("ManagedVerificationShape","/","Malformed, excessive or stale verification input.");}
    }
    private static Ecp5PhysicalManagedVerification VerifyCore(string modelJson,string bundleJson,string stdout,string stderr,string resourceEvidenceJson,string processJson,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();Limit(modelJson,Ecp5PhysicalTimingWire.MaxModelBytes);Limit(bundleJson,MaxBundleBytes);Limit(stdout,MaxLogBytes);Limit(stderr,MaxLogBytes);Limit(resourceEvidenceJson,Ecp5PhysicalTimingWire.MaxNativeBytes);Limit(processJson,32768);
        var bundle=CanonicalJson.Parse(bundleJson,MaxBundleBytes);
        bool holdBundle=Text(bundle,"schema")==HoldBundleVersion;
        string[] bundleFields=["schema","input","timingInput","timingExpected","manifestJson","coverageExpected","modelHash","inventoryHash","endpointQueriesHash","queryHash","queries","expectedAnnotations","coverageCertificate","resources","controlParentReconciliation","qualified","recordIntegrity"];
        Keys(bundle,holdBundle?[..bundleFields,"holdPreparation"]:bundleFields);
        Keys(bundle.GetProperty("recordIntegrity"),"algorithm","payloadHash");CanonicalJson.VerifyIntegrity(bundle);Is(bundle,"schema",holdBundle?HoldBundleVersion:BundleVersion);
        var strict=new JsonSerializerOptions(Json){UnmappedMemberHandling=System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,MaxDepth=32};
        var original=JsonSerializer.Deserialize<Ecp5PhysicalManagedPrepareInput>(bundle.GetProperty("input"),strict)??throw Error("ManagedBundle","/input","Complete preparation input required.");
        var prepared=Prepare(original,token);
        if(prepared.CoverageInput.Identity!=CanonicalJson.Hash(bundle,"recordIntegrity"))throw Error("ManagedBundle","/","Rebuilt preparation differs from the exact original coverage/input bundle.");
        var model=Ecp5PhysicalTimingWire.Parse(modelJson);
        if(model.Identity!=prepared.Model.Identity||resourceEvidenceJson!=original.NativeRouteReportJson)throw Error("ManagedStaleVerification","/model","Actual model or original native resource report bytes differ from the prepared inputs.");
        var context=RouteContext(original.ContextJson,original.HoldPreparation);string contextHash=CanonicalJson.Hash(context,"recordIntegrity");
        var process=Receipt(processJson,ProcessFields);Is(process,"schema",ProcessVersion);Is(process,"stageId","staticTiming");
        foreach(string key in new[]{"jobPlanHash","jobId","attemptId","goalRawHash"})if(Text(process,key)!=Text(context,key))throw Error("ManagedForeignProcess","/process/"+key,"Process belongs to another original plan, goal or attempt.");
        if(Text(process,"contextHash")!=contextHash||Text(process,"modelHash")!=model.Identity||Text(process,"toolHash")!=Text(context,"openStaExecutableHash")||Text(process,"stdoutHash")!=Ecp5PhysicalTimingWire.HashText(stdout)||Text(process,"stderrHash")!=Ecp5PhysicalTimingWire.HashText(stderr))throw Error("ManagedForeignProcess","/process","Exact process/tool/model/log identities differ.");
        string processCode=Text(process,"processCode");int? exit=process.GetProperty("exitCode").ValueKind==JsonValueKind.Null?null:process.GetProperty("exitCode").GetInt32();
        var expectedQueries=bundle.GetProperty("queries").EnumerateArray().ToDictionary(q=>(Endpoint:Text(q,"endpoint"),Kind:Text(q,"kind")),q=>Number(Text(q,"expectedSlackPs")));
        var expectedAnnotations=bundle.GetProperty("expectedAnnotations");
        var declaredNa=model.Data.GetProperty("inventory").GetProperty("endpoints").EnumerateArray().Where(e=>Text(e,"role")=="AsyncObservation").Select(e=>Text(e,"id")).Order(StringComparer.Ordinal).ToArray();
        var diagnostics=new List<object>();int diagnosticCount=0;
        void Diagnostic(string code,string? obj=null){diagnosticCount++;if(diagnostics.Count<64)diagnostics.Add(new{code,objectId=obj});}
        var metrics=new Dictionary<(string Endpoint,string Kind),decimal>();var pathCounts=new Dictionary<(string Endpoint,string Kind),int>();var annotations=new Dictionary<string,(int Total,int Annotated,int Missing)>(StringComparer.Ordinal);
        var markers=new Dictionary<string,string>(StringComparer.Ordinal);var naDiagnostics=new Dictionary<string,string[]>(StringComparer.Ordinal);
        bool? rawCoverage=null;int doneCount=0,lastStructured=-1,doneIndex=-1;
        string combined=stdout+(stdout.EndsWith('\n')?"":"\n")+stderr;string[] lines=combined.Split('\n');
        if(lines.Length>100000||lines.Any(l=>l.Length>2048))throw Error("ManagedNativeLogLimit","/logs","Native record/line budget exceeded.");
        for(int index=0;index<lines.Length;index++)
        {
            token.ThrowIfCancellationRequested();string line=lines[index].Trim();if(line.Length==0)continue;
            if(line=="DONE"){doneCount++;doneIndex=index;continue;}
            if(line.StartsWith("COVERAGE",StringComparison.Ordinal))
            {if(rawCoverage is not null||line is not("COVERAGE 0" or "COVERAGE 1"))Diagnostic("NativeCoverageRecord");else rawCoverage=line=="COVERAGE 1";lastStructured=index;continue;}
            if(line.StartsWith("CHDL_",StringComparison.Ordinal))
            {var parts=line.Split(' ',StringSplitOptions.RemoveEmptyEntries);if(parts.Length!=2||!markers.TryAdd(parts[0],parts[1]))Diagnostic("NativeMarker");lastStructured=index;continue;}
            if(line.StartsWith("BOUND ",StringComparison.Ordinal)||line.StartsWith("PATHCOUNT ",StringComparison.Ordinal))
            {
                var parts=line.Split(' ',StringSplitOptions.RemoveEmptyEntries);lastStructured=index;
                if(parts.Length!=4||!expectedQueries.ContainsKey((parts[1],parts[2]))){Diagnostic("NativeQuerySet");continue;}
                var key=(parts[1],parts[2]);
                if(parts[0]=="BOUND"){if(!TryNativeNumber(parts[3],out decimal value)||!metrics.TryAdd(key,value))Diagnostic("NativeBound",parts[1]);}
                else if(!int.TryParse(parts[3],NumberStyles.None,CultureInfo.InvariantCulture,out int count)||!pathCounts.TryAdd(key,count)||count!=1)Diagnostic("NativePathCount",parts[1]);
                continue;
            }
            string? annotation=AnnotationNames.FirstOrDefault(n=>line.StartsWith(n+" ",StringComparison.Ordinal));
            if(annotation is not null)
            {
                string[] fields=line[annotation.Length..].Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries);lastStructured=index;
                if(fields.Length!=3||!int.TryParse(fields[0],out int total)||!int.TryParse(fields[1],out int annotated)||!int.TryParse(fields[2],out int missing)||total<0||annotated<0||missing<0||!annotations.TryAdd(annotation,(total,annotated,missing)))Diagnostic("NativeAnnotationTable");
                continue;
            }
            if(line.StartsWith("Warning:",StringComparison.Ordinal))
            {
                var warning=Regex.Match(line,@"^Warning: There (?:is|are) ([0-9]+) (output ports? missing set_output_delay|unconstrained endpoints?)\.$",RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1));
                if(!warning.Success||!int.TryParse(warning.Groups[1].Value,out int count)||count is <1 or >32){Diagnostic("NativeUnreviewedWarning");continue;}
                string category=warning.Groups[2].Value.StartsWith("output",StringComparison.Ordinal)?"missing-output-delay":"unconstrained-endpoint";
                var objects=new List<string>();
                for(int n=0;n<count;n++)
                {while(index+1<lines.Length&&lines[index+1].Trim().Length==0)index++;if(index+1>=lines.Length){Diagnostic("NativeWarningObjects");break;}string obj=lines[++index].Trim();if(!Regex.IsMatch(obj,@"^p[0-9]+$",RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1)))Diagnostic("NativeWarningObjects");objects.Add(obj);}
                if(objects.Distinct(StringComparer.Ordinal).Count()!=count||!naDiagnostics.TryAdd(category,objects.Order(StringComparer.Ordinal).ToArray()))Diagnostic("NativeWarningObjects");
                continue;
            }
            if(line.StartsWith("Error",StringComparison.OrdinalIgnoreCase)||line.StartsWith("Critical",StringComparison.OrdinalIgnoreCase)||line.StartsWith("TclError",StringComparison.OrdinalIgnoreCase))Diagnostic("NativeToolDiagnostic");
        }
        if(doneCount!=1||doneIndex<=lastStructured||lines.Skip(doneIndex+1).Any(l=>l.Trim().Length!=0))Diagnostic("NativeIncompleteDone");
        var wantedMarkers=new Dictionary<string,string>{{"CHDL_CONTEXT",contextHash},{"CHDL_MODEL",model.Identity},{"CHDL_GOAL",Text(context,"goalRawHash")},{"CHDL_QUERYSET",Text(bundle,"queryHash")}};
        if(markers.Count!=wantedMarkers.Count||wantedMarkers.Any(p=>!markers.TryGetValue(p.Key,out string? value)||value!=p.Value))Diagnostic("NativeContextMarkers");
        foreach(string name in AnnotationNames)
            if(!annotations.TryGetValue(name,out var a)||a.Total!=expectedAnnotations.GetProperty(name).GetInt32()||a.Annotated!=a.Total||a.Missing!=0)Diagnostic("NativeIncompleteAnnotation");
        if(metrics.Count!=expectedQueries.Count||pathCounts.Count!=expectedQueries.Count)Diagnostic("NativeIncompleteQueries");
        foreach(var q in expectedQueries)
            if(!metrics.TryGetValue(q.Key,out decimal value)||Math.Abs(value-q.Value)>=0.01m||!pathCounts.TryGetValue(q.Key,out int count)||count!=1)Diagnostic("NativeBoundMismatch",q.Key.Endpoint);
        bool naReconciled=false;
        if(rawCoverage==false&&declaredNa.Length>0&&naDiagnostics.Count==2&&new[]{"missing-output-delay","unconstrained-endpoint"}.All(k=>naDiagnostics.TryGetValue(k,out var set)&&set.SequenceEqual(declaredNa)))naReconciled=true;
        else if(rawCoverage!=true||naDiagnostics.Count!=0)Diagnostic("NativeUnclassifiedCoverage");
        bool processCompleted=processCode=="ProcessCompleted"&&exit==0&&process.GetProperty("terminationConfirmed").GetBoolean();
        if(!processCompleted)Diagnostic("NativeProcessNonSuccess");
        bool modeledNegative=expectedQueries.Values.Any(v=>v<0),nativeNegative=metrics.Values.Any(v=>v<0);
        bool evidenceComplete=diagnosticCount==0;string outcome=!evidenceComplete?"InvalidEvidence":modeledNegative||nativeNegative?"FailedTiming":"Passed";
        var coverageCertificate=bundle.GetProperty("coverageCertificate");
        var report=SealWithHold(new
        {
            schema="chdl.eda.ecp5-full-reference-timing-report.v2",jobId=Text(context,"jobId"),attemptId=Text(context,"attemptId"),jobPlanHash=Text(context,"jobPlanHash"),contextHash,processEvidenceHash=CanonicalJson.Hash(process,"recordIntegrity"),
            sourceHash=Text(context,"sourceHash"),goalRawHash=Text(context,"goalRawHash"),requirementsRawHash=Text(context,"requirementsRawHash"),parentMappingReportHash=Text(context,"parentMappingReportHash"),parentFunctionalReportHash=Text(context,"parentFunctionalReportHash"),
            modelHash=model.Identity,coverageInputHash=CanonicalJson.Hash(bundle,"recordIntegrity"),routedNetlistHash=Text(context,"routedNetlistHash"),sdfHash=Text(context,"sdfHash"),routedConfigHash=Text(context,"routedConfigHash"),nativeReportHash=Text(context,"nativeReportHash"),
            process=new{processCode,exitCode=exit,stdoutHash=Text(process,"stdoutHash"),stderrHash=Text(process,"stderrHash"),toolHash=Text(process,"toolHash"),completed=processCompleted},
            verification=new{outcome,evidenceComplete,coverageComplete=coverageCertificate.GetProperty("coverageComplete").GetBoolean(),modeledTimingStatus=coverageCertificate.GetProperty("modeledTimingStatus").GetString(),modeledNegative,nativeNegative,
                rawCheckSetupComplete=rawCoverage,checkSetupDisposition=naReconciled?"CompleteWithDeclaredNA":rawCoverage==true?"Complete":"Incomplete",declaredNotApplicableObjects=declaredNa,reportedNaDiagnostics=naDiagnostics,
                annotationTables=AnnotationNames.Where(annotations.ContainsKey).Select(name=>new{name,total=annotations[name].Total,annotated=annotations[name].Annotated,missing=annotations[name].Missing}),
                bounds=metrics.OrderBy(m=>m.Key.Endpoint,StringComparer.Ordinal).ThenBy(m=>m.Key.Kind,StringComparer.Ordinal).Select(m=>new{endpoint=m.Key.Endpoint,kind=m.Key.Kind,nativeSlackPs=Format(m.Value),modeledSlackPs=Format(expectedQueries[m.Key]),pathCount=pathCounts.GetValueOrDefault(m.Key)}),
                originalSetupUncertaintyPs="600",originalHoldUncertaintyPs="600",dataAndApplicableControlsComplete=evidenceComplete,resourcesComplete=true,mappedParentFunctionComplete=true,packGatePassed=outcome=="Passed"},
            resources=bundle.GetProperty("resources"),controlParentReconciliation=bundle.GetProperty("controlParentReconciliation"),coverageCertificate,diagnostics,diagnosticCount,diagnosticsTruncated=diagnosticCount>diagnostics.Count,
            conditionalSoftwareModelScopeOnly=true,physicalClockRailCarrierQualified=false,physicalPowerUpQualified=false,programmingAuthority=false,toolLaunches=0
        },holdBundle?bundle.GetProperty("holdPreparation"):null,"chdl.eda.ecp5-full-reference-timing-report.v3");
        token.ThrowIfCancellationRequested();return new(report,processCode=="Cancelled"?130:outcome=="Passed"?0:outcome=="FailedTiming"?43:42);
    }
    private static decimal Number(string text)
    {if(!TryNativeNumber(text,out decimal value))throw Error("ManagedNumber","/","Finite bounded native timing number required.");return value;}
    private static bool TryNativeNumber(string text,out decimal value){value=0;return text.Length<=64&&decimal.TryParse(text,NumberStyles.AllowLeadingSign|NumberStyles.AllowDecimalPoint|NumberStyles.AllowExponent,CultureInfo.InvariantCulture,out value)&&Math.Abs(value)<=1000000000000000m;}
    private static string Format(decimal value)=>value.ToString("0.######",CultureInfo.InvariantCulture);
}
