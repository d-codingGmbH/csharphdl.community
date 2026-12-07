using CSharpHDL.Model;
using CSharpHDL.Runtime;

namespace CSharpHDL.ManagedKernels;

/// <summary>Separate finite generation limits. They never enlarge native execution limits.</summary>
public sealed class ManagedKernelLimits
{
    public ManagedKernelLimits(int maxProcesses = 512, int maxExpandedExpressionOccurrences = 65536,
        int maxStatements = 65536, int maxGeneratedExpressionTreeNodes = 1048576,
        int maxExpressionDepth = 128, int maxStatementDepth = 128, int maxRecipeUtf8Bytes = 4194304)
    {
        MaxProcesses = Bound(maxProcesses, 512);
        MaxExpandedExpressionOccurrences = Bound(maxExpandedExpressionOccurrences, 65536);
        MaxStatements = Bound(maxStatements, 65536);
        MaxGeneratedExpressionTreeNodes = Bound(maxGeneratedExpressionTreeNodes, 1048576);
        MaxExpressionDepth = Bound(maxExpressionDepth, 128);
        MaxStatementDepth = Bound(maxStatementDepth, 128);
        MaxRecipeUtf8Bytes = Bound(maxRecipeUtf8Bytes, 4194304);
    }
    public int MaxProcesses { get; }
    public int MaxExpandedExpressionOccurrences { get; }
    public int MaxStatements { get; }
    public int MaxGeneratedExpressionTreeNodes { get; }
    public int MaxExpressionDepth { get; }
    public int MaxStatementDepth { get; }
    public int MaxRecipeUtf8Bytes { get; }

    private static int Bound(int value, int maximum)
    {
        if (value < 1 || value > maximum)
            throw KernelDiagnostics.Error(RuntimeFailure.InvalidOptions, "KernelGenerationLimit",
                "Generation limits must be positive and within the frozen M21 ceilings.");
        return value;
    }
}

internal static class KernelDiagnostics
{
    internal static RuntimeException Error(RuntimeFailure failure, string code, string message,
        LoadedModel? model = null, IrElement? element = null)
        => new(new RuntimeDiagnostic(failure, message, code: code, modelId: model?.ModelId,
            elementId: element?.Id, instance: element?.Instance ?? model?.Model.Root,
            sources: element?.Source is { } source ? [source] : []));

    internal static void Check(CancellationToken token, LoadedModel? model = null)
    {
        if (token.IsCancellationRequested)
            throw Error(RuntimeFailure.Canceled, "KernelCanceled", "Explicit kernel generation was canceled.", model);
    }

    internal static RuntimeException GenerationLimit(LoadedModel model, IrElement? element = null)
        => Error(RuntimeFailure.ResourceLimit, "KernelGenerationLimit",
            "Kernel generation exceeds an explicit frozen count, depth or recipe-byte limit.", model, element);
}
