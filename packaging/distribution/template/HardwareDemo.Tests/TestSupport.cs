using System.Text;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Runner.Native;
using HardwareDemo;
using Xunit;

namespace HardwareDemo.Tests;

internal static class TestSupport
{
    internal const string Three="00000000000000000000000000000011";
    internal static string Root=>HardwareApplication.FindSourceRoot();
    internal static HardwareApplication OpenProved(CancellationToken token=default)
    {
        // Author the original-source expectation before opening a descriptor or model.
        var originals=HardwareApplication.ReadHardware(Root,token);
        var expected=ReferenceProjection.Create(originals["h/b.cs"],"h/b.cs","top/C/B");
        var app=HardwareApplication.Open(Root);var snapshot=app.Workspace.Read(token);
        var model=CanonicalIr.Deserialize(app.Descriptor.CanonicalIr,token);
        var actual=model.RegisterMetadata.Contracts.Single();
        Assert.Equal(expected.Json,actual.CanonicalProjectionJson);Assert.Equal(expected.Sha256,actual.Sha256);
        Assert.Equal(snapshot.CurrentContentHash,app.Descriptor.ContentHash);
        return app;
    }
    internal static (NativeRunPlan Plan,NativeReply Run,string Control) RunTwelve(HardwareApplication app,int maxFrames=2048,CancellationToken token=default)
    {
        var plan=app.Runner.Prepare(token);var model=plan.Model.Model;
        string control=model.Storage.Single(s=>s.Instance=="top/C/B"&&s.Key.EndsWith(".CV",StringComparison.Ordinal)).Id;
        var signals=new[]{control}.Concat(model.Storage.Where(s=>s.Instance==model.Root&&s.Kind==IrStorageKind.Output).Select(s=>s.Id)).ToArray();
        var run=app.Runner.Execute(NativeWire.FixedClockRequest(plan.ContextIdentity,12,signals,maxFrames:maxFrames).Json,token);
        Succeeded(run);Assert.Equal("Completed",run.Primary.Data.GetProperty("nativeCompletion").GetString());
        Assert.NotNull(run.Receipt);Assert.NotNull(run.Archive);
        return(plan,run,control);
    }
    internal static string Last(NativeReply reply,string signal)
        =>reply.Archive!.Data.GetProperty("frames").EnumerateArray().Last().GetProperty("samples").EnumerateArray()
            .Single(s=>s.GetProperty("storageId").GetString()==signal).GetProperty("value").GetProperty("bits").GetString()!;
    internal static void Succeeded(NativeReply reply)=>Assert.Equal("Succeeded",reply.Primary.Data.GetProperty("operationResult").GetString());
    internal static string Inspect(HardwareApplication app,NativeRunPlan plan,NativeReply run,string control,string expected,string name,CancellationToken token=default)
    {
        // Twelve continuous edges finish at480,000,000fs. Query the final two
        // edges rather than paging an archive or pretending a retained prefix is complete.
        var query=app.Runner.Execute(NativeWire.QueryRequest(plan.ContextIdentity,run.Receipt!,[control],new(400000000),new(480000000),256,131072).Json,token);
        Succeeded(query);Assert.NotEmpty(query.Primary.Data.GetProperty("records").EnumerateArray());
        var model=plan.Model.Model;var bank=model.RegisterMetadata.Banks.Single();
        var instance=model.Instances.Single(i=>i.Instance==bank.Instance);
        var decoder=model.RegisterMetadata.Artifacts.Single(a=>a.Role=="Decoder");
        var span=decoder.Spans.First(s=>s.DeclarationKey.EndsWith(".CONTROL",StringComparison.Ordinal));
        var original=app.Runner.Execute(NativeWire.NavigateRequest(plan.ContextIdentity,run.Receipt!,instance.Id,"element",span.ElementId).Json,token);
        Succeeded(original);var originalSelection=app.Workspace.Selection!;
        var snapshot=app.Workspace.Read(token);
        Assert.Equal("h/b.cs",originalSelection.Path);
        Assert.Equal(snapshot.OriginalBuffers[originalSelection.Path].Substring(originalSelection.Start,originalSelection.Length),originalSelection.SelectedText);
        var generated=app.Runner.Execute(NativeWire.NavigateRequest(plan.ContextIdentity,run.Receipt!,instance.Id,"generated",span.ElementId).Json,token);
        Succeeded(generated);var generatedSelection=app.Workspace.Selection!;
        Assert.Equal(decoder.RelativePath,generatedSelection.Path);
        Assert.Equal(snapshot.GeneratedBuffers[decoder.RelativePath].Substring(generatedSelection.Start,generatedSelection.Length),generatedSelection.SelectedText);
        string directory=EvidenceDirectory(name);
        var documents=new Dictionary<string,string>
        {
            ["result.json"]=run.Primary.Json,["map.json"]=run.Map!.Json,["archive.json"]=run.Archive!.Json,["receipt.json"]=run.Receipt!.Json,
            ["query.json"]=query.Primary.Json,["select-original.json"]=original.Primary.Json,["select-generated.json"]=generated.Primary.Json,
            ["selection-readback.json"]=JsonSerializer.Serialize(new{original=originalSelection,generated=generatedSelection}),
            ["assertion.json"]=JsonSerializer.Serialize(new{schema="chdl.r1.template.assertion.v1",assertionId="CONTROL-write3",independentExpected=expected,
                actualObserved=Last(run,control),timeAndPhase=new{time="480000000",phase="Settled"},instanceId=instance.Id,elementId=control,
                sourceHashAndSpan=new{originalSelection.SourceHash,originalSelection.Path,originalSelection.Start,originalSelection.Length},
                configurationIdentity=snapshot.CurrentConfigurationHash,contentIdentity=snapshot.CurrentContentHash,runIdentity=run.Primary.Identity,
                coverageAndTruncation=run.Archive.Data.GetProperty("capture"),currentSelectionReadback=new{original=originalSelection,generated=generatedSelection},
                sourceProducer=snapshot.SourceProducerFingerprint,assertionEvaluatedByRunner=false,retainedArtifactsGrantLiveAuthority=false})
        };
        long total=0;
        foreach(var document in documents)
        {
            token.ThrowIfCancellationRequested();
            byte[] bytes=Encoding.UTF8.GetBytes(document.Value);
            if(bytes.Length>16777216||(total+=bytes.Length)>67108864)throw new InvalidOperationException("Trace evidence exceeds its finite artifact budget.");
            using var file=new FileStream(Path.Combine(directory,document.Key),FileMode.CreateNew,FileAccess.Write);file.Write(bytes);
        }
        Console.WriteLine("R1_TRACE_EVIDENCE "+directory);return directory;
    }
    internal static string EvidenceDirectory(string name)
    {
        string root=Environment.GetEnvironmentVariable("CHDL_R1_EVIDENCE_ROOT")??Path.Combine(Directory.GetCurrentDirectory(),"TestResults","R1Trace");
        string directory=Path.Combine(Path.GetFullPath(root),name+"-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);return directory;
    }
    internal static string WriteSourceVariant(IReadOnlyDictionary<string,string> sources,string name,CancellationToken token=default)
    {
        string directory=Path.Combine(EvidenceDirectory(name),"source");Directory.CreateDirectory(Path.Combine(directory,"h"));
        File.Copy(Path.Combine(Root,"HardwareDemo.csproj"),Path.Combine(directory,"HardwareDemo.csproj"));
        foreach(var pair in sources){token.ThrowIfCancellationRequested();File.WriteAllText(Path.Combine(directory,pair.Key),pair.Value,new UTF8Encoding(false));}
        return directory;
    }
}
