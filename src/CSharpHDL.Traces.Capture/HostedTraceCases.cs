using System.Text.Json;
using CSharpHDL.Runner;
using CSharpHDL.Runner.Cases;

namespace CSharpHDL.Traces.Capture;

/// <summary>Three explicit accepted-model recipes. Registration performs no native execution/source reads.</summary>
public static class TraceCases
{
    public static RunnerRegistry Metadata { get; } = RunnerRegistry.BuiltIn.WithTrustedDefinitions(Resource("Catalog"), Resource("Cases"));
    public static RunnerRegistry Register(IRunnerSourceCatalog sources) => BuiltInRunnerCases.Register(Metadata, sources);
    private static JsonElement Resource(string name)
    {
        using var stream = typeof(TraceCases).Assembly.GetManifestResourceStream("CSharpHDL.Traces.Capture." + name + ".v1.json") ?? throw new InvalidOperationException("Compiled M07 recipe resource unavailable.");
        using var reader = new StreamReader(stream);
        return RunnerJson.Parse(reader.ReadToEnd());
    }
}
