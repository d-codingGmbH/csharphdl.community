using System.Text;
using HardwareDemo;
using Xunit;

namespace HardwareDemo.Tests;

// Excluded from the default selection, not skipped. The documented explicit
// filter executes this real failing assertion after live inspection completes.
public sealed class IntentionalFault
{
    [Fact]
    public void CompilingWrongControlMaskFailsTheUnchangedGoalAfterLiveTraceInspection()
    {
        var token=TestContext.Current.CancellationToken;
        const string expected=TestSupport.Three; // independent goal fixed before DUT generation
        string root=TestSupport.Root;var originals=HardwareApplication.ReadHardware(root,token);
        string wrong=originals["h/b.cs"].Replace("WriteMask=3u","WriteMask=1u",StringComparison.Ordinal);
        Assert.NotEqual(originals["h/b.cs"],wrong);
        string evidence=TestSupport.EvidenceDirectory("intentional-source");string sourceRoot=Path.Combine(evidence,"source");
        Directory.CreateDirectory(Path.Combine(sourceRoot,"h"));
        File.Copy(Path.Combine(root,"HardwareDemo.csproj"),Path.Combine(sourceRoot,"HardwareDemo.csproj"));
        foreach(var pair in originals)
        {
            token.ThrowIfCancellationRequested();
            File.WriteAllText(Path.Combine(sourceRoot,pair.Key),pair.Key=="h/b.cs"?wrong:pair.Value,new UTF8Encoding(false));
        }
        // Analyze the actual wrong source together with its genuinely generated
        // decoder, then refresh those current originals on every owned operation.
        var app=HardwareApplication.CompileCurrent(sourceRoot,token);var history=TestSupport.RunTwelve(app,token:token);
        string actual=TestSupport.Last(history.Run,history.Control);
        Assert.Equal("00000000000000000000000000000001",actual);
        TestSupport.Inspect(app,history.Plan,history.Run,history.Control,expected,"intentional-failure",token);
        // This must escape as an actual failed xUnit assertion. No generated
        // DUT/catalog value is used to author the expected value3.
        Assert.Equal(expected,actual);
    }
}
