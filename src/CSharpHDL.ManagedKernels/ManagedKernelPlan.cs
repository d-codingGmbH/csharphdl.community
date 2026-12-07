using System.Globalization;
using System.Text;
using CSharpHDL.Model;
using CSharpHDL.Runtime;

namespace CSharpHDL.ManagedKernels;

/// <summary>Immutable inspectable recipe. Its identity describes logical generation, not JIT bytes.</summary>
public sealed class ManagedKernelPlan
{
    internal ManagedKernelPlan(LoadedModel model, ManagedKernelLimits limits, string generatorIdentity,
        string sourceFingerprint, string sdkVersion, string recipe, BoundProcess[] processes,
        int expressionOccurrences, int statements, int treeNodes)
    {
        Model = model; Limits = limits; GeneratorIdentity = generatorIdentity;
        SourceFingerprint = sourceFingerprint; SdkVersion = sdkVersion; Recipe = recipe;
        Identity = IrIdentity.Hash(recipe); Processes = processes;
        ExpandedExpressionOccurrences = expressionOccurrences; StatementCount = statements;
        GeneratedExpressionTreeNodes = treeNodes;
    }
    public const string ProfileId = "m21-managed-v1";
    public LoadedModel Model { get; }
    public ManagedKernelLimits Limits { get; }
    public string Identity { get; }
    public string Recipe { get; }
    public string GeneratorIdentity { get; }
    public string SourceFingerprint { get; }
    public string SdkVersion { get; }
    public int ExpandedExpressionOccurrences { get; }
    public int StatementCount { get; }
    public int GeneratedExpressionTreeNodes { get; }
    public int ProcessCount => Processes.Length;
    internal BoundProcess[] Processes { get; }
}

internal sealed class BoundProcess
{
    internal BoundProcess(IrProcess metadata, BoundStatement[] body) { Metadata = metadata; Body = body; }
    internal IrProcess Metadata { get; }
    internal BoundStatement[] Body { get; }
}

internal sealed class BoundStatement
{
    internal BoundStatement(IrStatement metadata, int depth, BoundExpression value, RuntimeBinding? target,
        IrLocal? local, BoundStatement[] whenTrue, BoundStatement[] whenFalse)
    { Metadata = metadata; Depth = depth; Value = value; Target = target; Local = local; WhenTrue = whenTrue; WhenFalse = whenFalse; }
    internal IrStatement Metadata { get; }
    internal int Depth { get; }
    internal BoundExpression Value { get; }
    internal RuntimeBinding? Target { get; }
    internal IrLocal? Local { get; }
    internal BoundStatement[] WhenTrue { get; }
    internal BoundStatement[] WhenFalse { get; }
}

internal sealed class BoundExpression
{
    internal BoundExpression(IrExpression metadata, int depth, BoundExpression[] arguments,
        RuntimeBinding? target, IrLocal? local)
    { Metadata = metadata; Depth = depth; Arguments = arguments; Target = target; Local = local; }
    internal IrExpression Metadata { get; }
    internal int Depth { get; }
    internal BoundExpression[] Arguments { get; }
    internal RuntimeBinding? Target { get; }
    internal IrLocal? Local { get; }
}

internal sealed class KernelRecipe
{
    private readonly StringBuilder text = new();
    private readonly ManagedKernelLimits limits;
    private readonly LoadedModel model;
    private readonly CancellationToken token;
    private int bytes;
    private static readonly UTF8Encoding Encoding = new(false, true);
    internal KernelRecipe(LoadedModel model, ManagedKernelLimits limits, CancellationToken token)
    { this.model = model; this.limits = limits; this.token = token; }

    internal void Row(params string[] fields)
    {
        KernelDiagnostics.Check(token, model);
        // Every field is charged before it is appended; no unbounded joined string is built.
        foreach (var field in fields)
        {
            var length = field.Length.ToString(CultureInfo.InvariantCulture);
            int cost;
            try { cost = checked(Encoding.GetByteCount(field) + length.Length + 1); }
            catch (Exception error) when (error is EncoderFallbackException or OverflowException)
            { throw KernelDiagnostics.GenerationLimit(model); }
            if (cost > limits.MaxRecipeUtf8Bytes - bytes) throw KernelDiagnostics.GenerationLimit(model);
            bytes += cost; text.Append(length).Append(':').Append(field);
        }
        if (bytes == limits.MaxRecipeUtf8Bytes) throw KernelDiagnostics.GenerationLimit(model);
        bytes++; text.Append('\n');
    }
    internal void Source(IrElement element)
    {
        var s = element.Source;
        Row("source", element.Id, element.Instance, s?.Path ?? "", s?.Hash ?? "",
            s?.Start.ToString(CultureInfo.InvariantCulture) ?? "",
            s?.Length.ToString(CultureInfo.InvariantCulture) ?? "", s?.Declaration ?? "");
    }
    public override string ToString() => text.ToString();
}
