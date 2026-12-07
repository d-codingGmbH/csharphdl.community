using System.Text.Json;

namespace CSharpHDL.Runner.Worker;

/// <summary>Actual backend data bound to a separately verified committed owned origin.</summary>
public sealed class RunnerOwnedExecutionEvidence
{
    internal RunnerOwnedExecutionEvidence(RunnerOwnedTerminal origin, JsonElement data)
    { Origin = origin; Data = data.Clone(); Identity = RunnerJson.Hash(Data); }
    public RunnerOwnedTerminal Origin { get; }
    public JsonElement Data { get; }
    public string Identity { get; }
}
