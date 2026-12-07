using CSharpHDL.Runtime;

namespace CSharpHDL.ManagedKernels;

/// <summary>Trusted local execution selection. Construction and inspection never compile or simulate.</summary>
public sealed class KernelExecutionSelection
{
    public const string CurrentProfileId = "m21-execution-v1";
    public const string InterpreterBackend = "interpreter";
    public const string ManagedKernelBackend = "managed-kernel";

    public KernelExecutionSelection(string profileId = CurrentProfileId, string backend = InterpreterBackend)
    {
        if (profileId != CurrentProfileId || backend is not (InterpreterBackend or ManagedKernelBackend))
            throw KernelDiagnostics.Error(RuntimeFailure.InvalidOptions, "M21ExecutionSelection",
                "Execution selection requires exact m21-execution-v1 and interpreter or managed-kernel.");
        ProfileId = profileId; Backend = backend;
    }
    public string ProfileId { get; }
    public string Backend { get; }

    public KernelRuntimeSession OpenSession(LoadedModel model, IEnumerable<RuntimeInputEvent>? events = null,
        IReadOnlyDictionary<string, RuntimeValue>? inputSeeds = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (Backend == InterpreterBackend)
            return new KernelRuntimeSession(model.CreateSession(events, inputSeeds, cancellationToken), null,
                null, "NotRequested", 0);
        var plan = ManagedKernelCompiler.Plan(model, cancellationToken: cancellationToken);
        var kernel = ManagedKernelCompiler.Compile(plan, cancellationToken);
        return kernel.OpenSession(events, inputSeeds, cancellationToken, "Compiled", 1);
    }

    public KernelFixedClockStream OpenFixedClockStream(LoadedModel model, FixedClockStreamOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model); ArgumentNullException.ThrowIfNull(options);
        if (Backend == InterpreterBackend)
            return new KernelFixedClockStream(model.CreateFixedClockStream(options, cancellationToken), null,
                null, "NotRequested", 0);
        var plan = ManagedKernelCompiler.Plan(model, cancellationToken: cancellationToken);
        var kernel = ManagedKernelCompiler.Compile(plan, cancellationToken);
        return kernel.OpenFixedClockStream(options, cancellationToken, "Compiled", 1);
    }
}

public sealed partial class ManagedKernel
{
    /// <summary>Open a fresh bank using this explicit existing compiled object; no compilation or cache lookup.</summary>
    public KernelRuntimeSession CreateSession(IEnumerable<RuntimeInputEvent>? events = null,
        IReadOnlyDictionary<string, RuntimeValue>? inputSeeds = null, CancellationToken cancellationToken = default)
        => OpenSession(events, inputSeeds, cancellationToken, "ReusedCompiledObject", 0);

    public KernelFixedClockStream CreateFixedClockStream(FixedClockStreamOptions options,
        CancellationToken cancellationToken = default)
        => OpenFixedClockStream(options, cancellationToken, "ReusedCompiledObject", 0);

    internal KernelRuntimeSession OpenSession(IEnumerable<RuntimeInputEvent>? events,
        IReadOnlyDictionary<string, RuntimeValue>? inputSeeds, CancellationToken token,
        string compilationOutcome, int compilationCount)
    {
        var meter = new KernelExecutionMeter();
        var session = new ReferenceSession(Model, events ?? [], inputSeeds, token, new MeasuredKernelEvaluator(this, meter));
        return new KernelRuntimeSession(session, Plan, meter, compilationOutcome, compilationCount);
    }

    internal KernelFixedClockStream OpenFixedClockStream(FixedClockStreamOptions options,
        CancellationToken token, string compilationOutcome, int compilationCount)
    {
        ArgumentNullException.ThrowIfNull(options);
        var meter = new KernelExecutionMeter();
        var stream = new FixedClockStream(Model, options, token, new MeasuredKernelEvaluator(this, meter));
        return new KernelFixedClockStream(stream, Plan, meter, compilationOutcome, compilationCount);
    }
}
