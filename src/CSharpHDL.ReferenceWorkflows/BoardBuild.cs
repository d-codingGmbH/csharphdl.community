using System.Diagnostics;
using System.Text.Json;
using CSharpHDL.Eda;
using CSharpHDL.Runner.Native;

namespace CSharpHDL.ReferenceWorkflows;

/// <summary>Actual build return value. Retained JSON is data; Success checks the
/// EDA runner's live, source/tool/artifact-bound execution ownership.</summary>
public sealed class BoardBuildResult
{
    internal BoardBuildResult(FunctionalResult functional,BoardEdaRunResult eda,string report)
    {Functional=functional;Eda=eda;ReportJson=report;}
    public FunctionalResult Functional{get;}
    public BoardEdaRunResult Eda{get;}
    public string ReportJson{get;}
    public bool Success=>Eda.Success;
}

public static partial class BoardWorkflow
{
    public const string M29HostProfileId="m29-r1-clang2100411-sdk272-v1";
    public static string RegisterTools(string hdlRoot,string ossRoot,string ossArchive,string openStaRoot,CancellationToken token=default)
    {
        var hdl=FunctionalToolRegistration.Create(hdlRoot,token);
        var eda=BoardEdaRegistration.Create(new(ossRoot,ossArchive,openStaRoot),token);
        // Paths select resources; they never serialize a live execution proof.
        _=hdl.Identity;_=eda.Identity;
        return JsonSerializer.Serialize(new{schema="chdl.r1.tool-roots.v1",hdlRoot=Path.GetFullPath(hdlRoot),
            ossRoot=Path.GetFullPath(ossRoot),ossArchive=Path.GetFullPath(ossArchive),openStaRoot=Path.GetFullPath(openStaRoot)});
    }
    public static string RegisterTools(string hdlRoot,string ossRoot,string ossArchive,string openStaRoot,
        FunctionalHostProfile hostProfile,CancellationToken token=default)
    {
        if(hostProfile==FunctionalHostProfile.LegacyNative)return RegisterTools(hdlRoot,ossRoot,ossArchive,openStaRoot,token);
        if(hostProfile!=FunctionalHostProfile.Clang2100411Sdk272)throw Error("ToolHostProfile","An explicitly supported R1 host profile is required.");
        var eda=BoardEdaRegistration.Create(new(ossRoot,ossArchive,openStaRoot),token);
        _=FunctionalToolRegistration.Create(hdlRoot,eda,hostProfile,token);
        return JsonSerializer.Serialize(new{schema="chdl.r1.tool-roots.v2",vhdlHostProfile=M29HostProfileId,
            hdlRoot=Path.GetFullPath(hdlRoot),ossRoot=Path.GetFullPath(ossRoot),ossArchive=Path.GetFullPath(ossArchive),openStaRoot=Path.GetFullPath(openStaRoot)});
    }

    public static async Task<FunctionalResult> QualifyAsync(FunctionalGoals goals,
        Func<string,CancellationToken,INativeCurrentModel> openBoard4,Func<CancellationToken,INativeCurrentModel> openBoard217,
        string toolRegistrationJson,string newOutputRoot,CancellationToken cancellationToken=default)
    {
        ArgumentNullException.ThrowIfNull(goals);ArgumentNullException.ThrowIfNull(openBoard4);ArgumentNullException.ThrowIfNull(openBoard217);
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);deadline.CancelAfter(TimeSpan.FromSeconds(1200));var token=deadline.Token;
        token.ThrowIfCancellationRequested();
        var roots=ReadToolRoots(toolRegistrationJson);string root=Path.GetFullPath(newOutputRoot);
        if(!Path.IsPathFullyQualified(newOutputRoot)||File.Exists(root)||Directory.Exists(root))throw Error("BuildOutput","Use a new absolute owned qualification root.");
        RejectLinkedAncestors(root);Directory.CreateDirectory(root);
        using var budget=new FunctionalBudget(deadline);
        try
        {
            budget.Start();
            var four=openBoard4(Path.Combine(root,"source-cpb4"),token);var normal=openBoard217(token);
            var edaTools=BoardEdaRegistration.Create(roots.Eda,token);
            var tools=FunctionalToolRegistration.Create(roots.Hdl,edaTools,roots.HostProfile,token);
            var result=await Functional.RunAsync(goals,four,normal,tools,Path.Combine(root,"functional"),token).ConfigureAwait(false);
            CheckOwned(root,token);budget.Finish();WriteBuildRecord(root,"qualification-resources.json",JsonSerializer.Serialize(budget.Measurement));return result;
        }
        catch(Exception error)
        {
            string report=JsonSerializer.Serialize(new{schema="chdl.r1.qualification.failure.v1",status="Failed",code=budget.Measurement.ErrorCode??(error switch{
                BoardException b=>b.Code,FunctionalException f=>f.Code,BoardEdaException e=>e.Code,_=>error.GetType().Name}),
                processResources=budget.Measurement,qualified=false,deviceActions=0});
            try{WriteBuildRecord(root,"qualification-failure.json",report);}catch(IOException){}
            budget.ThrowIfFailed();throw;
        }
    }

    /// <summary>One fixed source-aware build. Trusted callbacks open current
    /// compilations only after independent goals have been bound. The CPB4 host
    /// materializes and compiles its separate sources inside the owned root.</summary>
    public static Task<BoardBuildResult> BuildAsync(FunctionalGoals goals,
        Func<string,CancellationToken,INativeCurrentModel> openBoard4,
        Func<CancellationToken,INativeCurrentModel> openBoard217,
        string planJson,string expectedPlanSha256,string toolRegistrationJson,
        string newOutputRoot,CancellationToken cancellationToken=default)
        => BuildAsync(goals, openBoard4, openBoard217, planJson, expectedPlanSha256, toolRegistrationJson,
            newOutputRoot, BoardEdaPlan.DefaultRouteProcessMilliseconds, cancellationToken);

    public static async Task<BoardBuildResult> BuildAsync(FunctionalGoals goals,
        Func<string,CancellationToken,INativeCurrentModel> openBoard4,
        Func<CancellationToken,INativeCurrentModel> openBoard217,
        string planJson,string expectedPlanSha256,string toolRegistrationJson,
        string newOutputRoot,int routeProcessMilliseconds,CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(goals);ArgumentNullException.ThrowIfNull(openBoard4);ArgumentNullException.ThrowIfNull(openBoard217);
        if(routeProcessMilliseconds is < BoardEdaPlan.MinimumRouteProcessMilliseconds or > BoardEdaPlan.DefaultRouteProcessMilliseconds)
            throw Error("R1RouteProcessBudget","Select a bounded route process budget within the existing limit.");
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(1200));var token=deadline.Token;var watch=Stopwatch.StartNew();
        token.ThrowIfCancellationRequested();
        if(expectedPlanSha256.Length!=64||expectedPlanSha256.Any(c=>c is not(>='0' and <='9' or >='a' and <='f'))||
            Utf8.GetByteCount(planJson)>65536||Hash(Utf8.GetBytes(planJson))!=expectedPlanSha256)
            throw Error("BoardPlanIdentity","The exact complete passive plan bytes and their SHA-256 are required.");
        ValidatePassivePlan(planJson);
        var roots=ReadToolRoots(toolRegistrationJson);
        if(!Path.IsPathFullyQualified(newOutputRoot))throw Error("BuildOutput","Use a new absolute owned build root.");
        string root=Path.GetFullPath(newOutputRoot);
        if(File.Exists(root)||Directory.Exists(root))throw Error("BuildOutput","The owned build root must be new.");
        RejectLinkedAncestors(root);Directory.CreateDirectory(root);
        using var budget=new FunctionalBudget(deadline);
        try
        {
            budget.Start();
            // No descriptor read, native execution or export occurred in this
            // method before the caller supplied its pre-DUT bound goals.
            var board4=openBoard4(Path.Combine(root,"source-cpb4"),token);
            var board217=openBoard217(token);
            var input=CurrentInput(board217.Read(token),token);
            if(input.BoardPlanJson!=planJson)throw Error("BoardPlanCurrent","The requested plan differs from the exact current source-bound plan.");
            var edaTools=BoardEdaRegistration.Create(roots.Eda,token);
            var hdl=FunctionalToolRegistration.Create(roots.Hdl,edaTools,roots.HostProfile,token);
            CheckOwned(root,token);
            var functional=await Functional.RunAsync(goals,board4,board217,hdl,Path.Combine(root,"functional"),token).ConfigureAwait(false);
            CheckOwned(root,token);
            BoardEdaInput Refresh(CancellationToken t)=>CurrentInput(board217.Read(t),t);
            var plan=BoardEdaPlan.Prepare(input,Refresh,functional.Prerequisite,routeProcessMilliseconds,token);
            var eda=await BoardEdaJobs.RunAsync(plan,edaTools,Path.Combine(root,"eda"),token,root).ConfigureAwait(false);
            CheckOwned(root,token);token.ThrowIfCancellationRequested();
            bool verified=BoardEdaJobs.ValidateOwnedResult(eda,token);budget.Finish();
            string report=JsonSerializer.Serialize(new{schema="chdl.r1.board.build.v1",status=verified?"R1BuildVerified":eda.Code=="R1BuildVerified"?"R1OwnedResultNotCurrent":eda.Code,
                currentInput=BoardEdaInputBinding.Identity(input),planSha256=expectedPlanSha256,edaPlan=plan.Identity,
                functional=functional.Identity,tools=edaTools.Identity,elapsedMilliseconds=watch.ElapsedMilliseconds,
                buildLimitMilliseconds=1200000,ownedLimitBytes=536870912,routeProcessMilliseconds,eda=JsonSerializer.Deserialize<JsonElement>(eda.ReportJson),
                processResources=budget.Measurement,
                programming="NotEvaluated",physicalObservation="NotEvaluated",deviceActions=0});
            WriteBuildRecord(root,"build-report.json",report);CheckOwned(root,token);
            return new(functional,eda,report);
        }
        catch(Exception error)
        {
            string report=JsonSerializer.Serialize(new{schema="chdl.r1.board.build.failure.v1",status="Failed",code=budget.Measurement.ErrorCode??(error switch{
                BoardException b=>b.Code,FunctionalException f=>f.Code,BoardEdaException e=>e.Code,_=>error.GetType().Name}),
                elapsedMilliseconds=watch.ElapsedMilliseconds,routeProcessMilliseconds,processResources=budget.Measurement,qualified=false,deviceActions=0});
            try{WriteBuildRecord(root,"build-failure.json",report);}catch(IOException){}
            budget.ThrowIfFailed();
            throw;
        }
    }

    private static BoardEdaInput CurrentInput(NativeModelSnapshot snapshot,CancellationToken token)
    {
        var bundle=CreatePlan(snapshot,Utf8.GetString(Resource("Board.BoardProfile.v1.json",65536)),token);
        return new(bundle.Model,snapshot.Sources,snapshot.OriginalBuffers,snapshot.Buffers,bundle.Emission,
            snapshot.SourceProducerFingerprint,bundle.PlanJson,
            bundle.Files.ToDictionary(p=>p.Key,p=>(ReadOnlyMemory<byte>)p.Value,StringComparer.Ordinal));
    }
    private sealed record ToolRoots(string Hdl,BoardEdaInstalledRoots Eda,FunctionalHostProfile HostProfile);
    private static void ValidatePassivePlan(string json)
    {
        try
        {
            using var document=JsonDocument.Parse(json,new JsonDocumentOptions{MaxDepth=16});var p=document.RootElement;
            var names=p.EnumerateObject().Select(x=>x.Name).ToArray();
            string[] expected=["schema","family","profile","status","qualified","edaInvocations","deviceActions","boardProfileSha256",
                "source","export","target","constraints","resourceBudget","executionLimits","requiredBeforeBuildSuccess","files",
                "buildExecution","physicalClockCalibration","carrier"];
            if(names.Length!=expected.Length||!names.ToHashSet(StringComparer.Ordinal).SetEquals(expected)||
                p.GetProperty("schema").GetString()!="chdl.r1.board.plan.v1"||p.GetProperty("family").GetString()!=Family||
                p.GetProperty("profile").GetString()!=Profile||p.GetProperty("status").GetString()!="Planned"||p.GetProperty("qualified").GetBoolean()||
                p.GetProperty("edaInvocations").GetInt32()!=0||p.GetProperty("deviceActions").GetInt32()!=0||
                p.GetProperty("boardProfileSha256").GetString()!=BoardProfileSha256)
                throw Error("BoardPlanShape","The closed source-bound passive R1 plan is required.");
        }
        catch(Exception e)when(e is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {throw Error("BoardPlanShape","The closed source-bound passive R1 plan is required.");}
    }
    private static ToolRoots ReadToolRoots(string json)
    {
        if(json.Length>65536||Utf8.GetByteCount(json)>65536)throw Error("ToolRegistrationLimit","Tool root descriptor exceeds64KiB.");
        using var document=JsonDocument.Parse(json,new JsonDocumentOptions{MaxDepth=4});var data=document.RootElement;
        bool m29=data.TryGetProperty("schema",out var schema)&&schema.ValueKind==JsonValueKind.String&&schema.GetString()=="chdl.r1.tool-roots.v2";
        string[] fields=m29?["schema","vhdlHostProfile","hdlRoot","ossRoot","ossArchive","openStaRoot"]:["schema","hdlRoot","ossRoot","ossArchive","openStaRoot"];
        var actual=data.EnumerateObject().Select(p=>p.Name).ToArray();
        if(actual.Length!=fields.Length||!actual.ToHashSet(StringComparer.Ordinal).SetEquals(fields)||
            (!m29&&data.GetProperty("schema").GetString()!="chdl.r1.tool-roots.v1")||
            (m29&&data.GetProperty("vhdlHostProfile").GetString()!=M29HostProfileId))throw Error("ToolRegistrationShape","Only explicit qualified tool roots and the exact supported R1 host profile are accepted.");
        string Read(string name){string p=data.GetProperty(name).GetString()??"";
            if(p.Length is <1 or >4096||!Path.IsPathFullyQualified(p))throw Error("ToolRegistrationPath","Tool roots must be explicit absolute paths.");return Path.GetFullPath(p);}
        return new(Read("hdlRoot"),new(Read("ossRoot"),Read("ossArchive"),Read("openStaRoot")),
            m29?FunctionalHostProfile.Clang2100411Sdk272:FunctionalHostProfile.LegacyNative);
    }
    private static void RejectLinkedAncestors(string path)
    {
        for(string? p=path;p is not null;p=Path.GetDirectoryName(p))
            if(new DirectoryInfo(p).LinkTarget is not null||new FileInfo(p).LinkTarget is not null)
                throw Error("BuildOutputLink","Owned build output must not traverse links.");
    }
    internal static void CheckOwned(string root,CancellationToken token)
    {
        try{_=OwnedWork.Measure(root,536870912,65536,32,token,"BuildOwned");}
        catch(FunctionalException error){throw Error(error.Code,error.Message);}
    }
    private static void WriteBuildRecord(string root,string name,string text)
    {
        byte[] bytes=Utf8.GetBytes(text);if(bytes.Length>16777216)throw Error("BuildReportLimit","Build record exceeds16MiB.");
        using var stream=new FileStream(Path.Combine(root,name),FileMode.CreateNew,FileAccess.Write);stream.Write(bytes);
    }
}
