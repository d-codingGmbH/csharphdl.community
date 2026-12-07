using System.Text.Json;

namespace CSharpHDL.Runner.Worker;

/// <summary>Owned native candidate remains separate from replay inputs and original terminal truth.</summary>
public sealed class RunnerOwnedNativeCapture
{
    internal RunnerOwnedNativeCapture(RunnerOwnedTerminal origin, RunnerNativeCaptureState state, string? code, JsonElement? request, JsonElement? candidate)
    { Origin = origin; State = state; Code = code; CaptureRequest = request?.Clone(); Candidate = candidate?.Clone(); }
    public RunnerOwnedTerminal Origin { get; }
    public RunnerNativeCaptureState State { get; }
    public string? Code { get; }
    public JsonElement? CaptureRequest { get; }
    public JsonElement? Candidate { get; }
}
