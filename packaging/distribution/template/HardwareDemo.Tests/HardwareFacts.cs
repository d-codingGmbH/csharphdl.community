using System.Text.Json;
using System.Text;
using System.Security.Cryptography;
using CSharpHDL.Model;
using CSharpHDL.ReferenceWorkflows;
using CSharpHDL.Runner.Native;
using HardwareDemo;
using Xunit;

namespace HardwareDemo.Tests;

public sealed class HardwareFacts
{
    [Fact]
    public void CurrentDeclarationGeneratesTheIndependentlyExpectedContractAndDocumentation()
    {
        var token=TestContext.Current.CancellationToken;
        var app=TestSupport.OpenProved(token);string text=app.RegisterDocumentation(token);
        Assert.Contains("CONTROL",text);Assert.Contains("PWM_SHADOW",text);Assert.Contains("TX_COUNT",text);
        Assert.Equal(3,app.Workspace.Read(token).GeneratedBuffers.Count);
    }
    [Fact]
    public void ActualBoardProgramWritesThreeAndSupportsOwnedQueryAndCurrentSelection()
    {
        var token=TestContext.Current.CancellationToken;
        var app=TestSupport.OpenProved(token);var history=TestSupport.RunTwelve(app,token:token);
        Assert.Equal(TestSupport.Three,TestSupport.Last(history.Run,history.Control));
        Assert.Equal("Complete",history.Run.Archive!.Data.GetProperty("capture").GetProperty("state").GetString());
        TestSupport.Inspect(app,history.Plan,history.Run,history.Control,TestSupport.Three,"passing",token);
    }
    [Fact]
    public void ForeignReceiptsTruncatedCaptureAndChangedBuffersDoNotClaimCurrentCompleteInspection()
    {
        var token=TestContext.Current.CancellationToken;
        var app=TestSupport.OpenProved(token);var history=TestSupport.RunTwelve(app,token:token);
        var query=NativeWire.QueryRequest(history.Plan.ContextIdentity,history.Run.Receipt!,[history.Control],new(400000000),new(480000000));
        var foreign=new NativeLocalRunner(app.Workspace).Execute(query.Json,token);
        Assert.Equal("ForeignContext",foreign.Primary.Data.GetProperty("operationResult").GetString());
        var clipped=TestSupport.RunTwelve(app,1,token);
        Assert.Equal("Truncated",clipped.Run.Primary.Data.GetProperty("captureState").GetString());
        var incomplete=app.Runner.Execute(NativeWire.QueryRequest(clipped.Plan.ContextIdentity,clipped.Run.Receipt!,[clipped.Control],new(0),new(1)).Json,token);
        Assert.Equal("Incomplete",incomplete.Primary.Data.GetProperty("operationResult").GetString());
        app.Workspace.UpdateBuffer("h/b.cs",app.Workspace.Read(token).OriginalBuffers["h/b.cs"]+"\n// unsaved edit\n");
        var stale=app.Runner.Execute(query.Json,token);
        Assert.Equal("Stale",stale.Primary.Data.GetProperty("operationResult").GetString());
    }
    [Fact]
    public void BothLogicalExportsAndExplicitPassiveBoardPlanRemainHonestAboutExecution()
    {
        var token=TestContext.Current.CancellationToken;
        var app=TestSupport.OpenProved(token);var files=app.Export("both",token);
        Assert.Contains("verilog/map.json",files.Keys);Assert.Contains("vhdl/map.json",files.Keys);
        string profile=HardwareApplication.ReadText(Path.Combine(TestSupport.Root,"profiles","board-profile-v1.json"),65536);
        var bundle=BoardWorkflow.CreatePlan(app.Workspace.Read(token),profile,token);
        using var plan=JsonDocument.Parse(bundle.PlanJson);
        Assert.Equal("Planned",plan.RootElement.GetProperty("status").GetString());
        Assert.Equal(0,plan.RootElement.GetProperty("edaInvocations").GetInt32());
        Assert.Equal("RequiresLiveSourceAndFunctionalQualification",plan.RootElement.GetProperty("buildExecution").GetString());
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(bundle.PlanJson))).ToLowerInvariant(),bundle.PlanSha256);
        var material=bundle.Files;string wrapper=Encoding.UTF8.GetString(material["board/top.v"]);
        Assert.Contains("module chdl_r1_board(input wire clk, output wire uart_tx, output wire pwm)",wrapper);
        Assert.Contains(" dut (",wrapper);
        foreach(var row in plan.RootElement.GetProperty("files").EnumerateArray())
        {
            byte[] bytes=material[row.GetProperty("path").GetString()!];
            Assert.Equal(row.GetProperty("bytes").GetInt32(),bytes.Length);
            Assert.Equal(row.GetProperty("sha256").GetString(),Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
        }
        var error=Assert.Throws<BoardException>(()=>BoardWorkflow.Build(bundle.PlanJson,bundle.PlanSha256,"{}","unused-output"));
        Assert.Equal("BuildNotQualified",error.Code);
    }
    [Fact]
    public void ChangedGeneratedDocumentationCannotBecomeAnAdmittedBoardPlan()
    {
        var token=TestContext.Current.CancellationToken;
        var app=TestSupport.OpenProved(token);var snapshot=app.Workspace.Read(token);
        var model=CanonicalIr.Deserialize(snapshot.Descriptor.CanonicalIr,token);
        string path=model.RegisterMetadata.Artifacts.Single(a=>a.Role=="Documentation").RelativePath;
        var generated=snapshot.GeneratedBuffers.ToDictionary(p=>p.Key,p=>p.Value,StringComparer.Ordinal);
        generated[path]+="\nChanged documentation is not a fresh generated artifact.\n";
        var sources=snapshot.Sources.ToDictionary(p=>p.Key,p=>p.Value,StringComparer.Ordinal);
        if(sources.ContainsKey(path))sources[path]=IrSourceFile.FromText(path,generated[path]);
        var changed=new NativeModelSnapshot(snapshot.Descriptor,snapshot.OriginalBuffers,generated,sources,
            snapshot.CurrentContentHash,snapshot.CurrentConfigurationHash,snapshot.SourceProducerFingerprint,snapshot.Generation);
        string profile=HardwareApplication.ReadText(Path.Combine(TestSupport.Root,"profiles","board-profile-v1.json"),65536);
        Assert.Throws<NativeContractException>(()=>BoardWorkflow.CreatePlan(changed,profile,token));
    }
    [Fact]
    public void ACoherentCpb4ProgramDoesNotSubstituteForTheSelectedBoard217Source()
    {
        var token=TestContext.Current.CancellationToken;
        var sources=HardwareApplication.ReadHardware(TestSupport.Root,token).ToDictionary(p=>p.Key,p=>p.Value,StringComparer.Ordinal);
        string changed=sources["h/c.cs"].Replace("MemoryDepth(217)","MemoryDepth(4)",StringComparison.Ordinal);
        Assert.NotEqual(sources["h/c.cs"],changed);sources["h/c.cs"]=changed;
        string sourceRoot=TestSupport.WriteSourceVariant(sources,"cpb4-source",token);
        var app=HardwareApplication.CompileCurrent(sourceRoot,token);
        string profile=HardwareApplication.ReadText(Path.Combine(TestSupport.Root,"profiles","board-profile-v1.json"),65536);
        var error=Assert.Throws<BoardException>(()=>BoardWorkflow.CreatePlan(app.Workspace.Read(token),profile,token));
        Assert.Equal("BoardSourceSelection",error.Code);
    }
}
