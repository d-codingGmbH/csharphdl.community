using CSharpHDL.Model;
using CSharpHDL.Runtime;

namespace CSharpHDL.Runner;

public enum RunnerNativeCaptureState { Complete, Partial, Failed, Canceled, Unavailable }
public sealed record RunnerNativeCaptureNotice(RunnerNativeCaptureState State, string? Code = null);

/// <summary>Trusted fixed host sink only; no serialized callback/type name or running-session reference.</summary>
public interface IRunnerNativeCapture
{
    RunnerNativeCaptureNotice Capture(RunnerNativeSnapshot snapshot);
}

/// <summary>Actual immutable final safe read before disposal. No Start/Advance/Write/Session API is exposed.</summary>
public sealed class RunnerNativeSnapshot
{
    internal RunnerNativeSnapshot(RunnerRequest request, RunnerInvocationIds ids, LoadedModel model, RuntimeSessionResult native,
        string inputIdentity, string checkPlanIdentity, string descriptorFrontend)
    {
        Request = request; Ids = ids; Native = native; InputIdentity = inputIdentity; CheckPlanIdentity = checkPlanIdentity; DescriptorFrontend = descriptorFrontend;
        // The admitted model/bindings are already immutable. Retain without allocating an unbounded copy before recorder preflight.
        Storage = model.Model.Storage; Bindings = model.Bindings;
    }
    public RunnerRequest Request { get; }
    public RunnerInvocationIds Ids { get; }
    public RuntimeSessionResult Native { get; }
    public string InputIdentity { get; }
    public string CheckPlanIdentity { get; }
    public string DescriptorFrontend { get; }
    public IReadOnlyList<IrStorage> Storage { get; }
    public IReadOnlyDictionary<string, RuntimeBinding> Bindings { get; }
}
