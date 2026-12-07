using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using CSharpHDL.Model;
using CSharpHDL.Runtime;

namespace CSharpHDL.ManagedKernels;

/// <summary>Explicit bounded specialization. Normal model loading never enters this compiler.</summary>
public static class ManagedKernelCompiler
{
    public const string GeneratorVersion = "chdl-managed-kernel-generator-v1";

    public static ManagedKernelPlan Plan(LoadedModel model, ManagedKernelLimits? limits = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        KernelDiagnostics.Check(cancellationToken, model);
        limits ??= new ManagedKernelLimits();
        if (!IrProfile.IsSupported(model.Model.Profile) || model.Model.Profile.Schema > 4)
            throw KernelDiagnostics.Error(RuntimeFailure.InvalidModel, "KernelUnsupportedProfile",
                "Managed kernels require one exact admitted schema1 through schema4 profile.", model);
        if (!Enum.IsDefined(model.SourceMode))
            throw KernelDiagnostics.Error(RuntimeFailure.InvalidModel, "KernelPlanMismatch",
                "Kernel generation requires an exact declared source-admission mode.", model);
        var identity = GeneratorMetadata(model);
        return new Planner(model, limits, identity.Fingerprint, identity.SdkVersion, identity.Identity, cancellationToken).Run();
    }

    public static ManagedKernel Compile(ManagedKernelPlan plan, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        KernelDiagnostics.Check(cancellationToken, plan.Model);
        if (!RuntimeFeature.IsDynamicCodeSupported || !RuntimeFeature.IsDynamicCodeCompiled)
            throw KernelDiagnostics.Error(RuntimeFailure.InvalidOptions, "KernelDynamicCodeUnavailable",
                "This explicit backend requires compiled dynamic managed code; it has no interpreter fallback.", plan.Model);
        var identity = GeneratorMetadata(plan.Model);
        if (identity.Identity != plan.GeneratorIdentity)
            throw KernelDiagnostics.Error(RuntimeFailure.InvalidModel, "KernelPlanMismatch",
                "The generation plan belongs to a different generator identity.", plan.Model);

        var compiled = new CompiledProcess[plan.ProcessCount];
        int totalNodes = 0;
        for (int index = 0; index < compiled.Length; index++)
        {
            KernelDiagnostics.Check(cancellationToken, plan.Model);
            var process = plan.Processes[index];
            var frame = Expression.Parameter(typeof(KernelFrame), "frame");
            var tree = Expression.Lambda<Action<KernelFrame>>(EmitBody(process.Body, frame), frame);
            var counter = new TreeCounter(); counter.Visit(tree);
            if (counter.Count > plan.Limits.MaxGeneratedExpressionTreeNodes - totalNodes)
                throw KernelDiagnostics.GenerationLimit(plan.Model, process.Metadata);
            totalNodes += counter.Count;
            try
            {
                // Compile(false) is intentionally explicit. A bounded individual BCL call
                // is not claimed to support cooperative preemption inside that call.
                compiled[index] = new CompiledProcess(process, tree.Compile(preferInterpretation: false));
            }
            catch (RuntimeException) { throw; }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or NotSupportedException)
            {
                throw KernelDiagnostics.Error(RuntimeFailure.InternalFailure, "KernelCompileFailed",
                    "The bounded managed-code backend could not compile this process; no kernel was published.", plan.Model, process.Metadata);
            }
        }
        KernelDiagnostics.Check(cancellationToken, plan.Model);
        if (totalNodes != plan.GeneratedExpressionTreeNodes)
            throw KernelDiagnostics.Error(RuntimeFailure.InvalidModel, "KernelPlanMismatch",
                "The emitted helper-node count differs from the precharged generation recipe.", plan.Model);
        // A partially compiled array never becomes a public kernel.
        return new ManagedKernel(plan, compiled);
    }

    private static (string Fingerprint, string SdkVersion, string Identity) GeneratorMetadata(LoadedModel model)
    {
        var attributes = typeof(ManagedKernelCompiler).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().ToArray();
        string Read(string key)
        {
            var found = attributes.Where(a => a.Key == key).ToArray();
            if (found.Length != 1 || string.IsNullOrEmpty(found[0].Value))
                throw KernelDiagnostics.Error(RuntimeFailure.InvalidModel, "KernelPlanMismatch",
                    "The generator assembly lacks its unique declared-input identity metadata.", model);
            return found[0].Value!;
        }
        var fingerprint = Read("CSharpHDL.ManagedKernels.InputFingerprint.v1").ToLowerInvariant();
        var sdk = Read("CSharpHDL.Build.SdkVersion.v1");
        if (fingerprint.Length != 64 || fingerprint.Any(c => c is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')) ||
            sdk.Length > 64 || sdk.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '+')))
            throw KernelDiagnostics.Error(RuntimeFailure.InvalidModel, "KernelPlanMismatch",
                "The generator assembly identity metadata is malformed.", model);
        return (fingerprint, sdk, IrIdentity.Hash(GeneratorVersion + "\n" + fingerprint + "\n" + sdk));
    }

    private static MethodInfo Method(string name)
        => typeof(KernelFrame).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Missing closed generated helper.");

    private static Expression EmitBody(BoundStatement[] body, ParameterExpression frame)
        => Expression.Block(typeof(void), body.Select(statement => EmitStatement(statement, frame)));

    private static Expression EmitStatement(BoundStatement statement, ParameterExpression frame)
    {
        var item = Expression.Constant(statement);
        var begin = Expression.Call(frame, Method(nameof(KernelFrame.BeginStatement)), item);
        var value = EmitExpression(statement.Value, frame);
        if (statement.Metadata.Kind == IrStatementKind.If)
            return Expression.Block(begin, Expression.IfThenElse(
                Expression.Call(frame, Method(nameof(KernelFrame.TestCondition)), item, value),
                EmitBody(statement.WhenTrue, frame), EmitBody(statement.WhenFalse, frame)));
        return Expression.Block(begin,
            Expression.Call(frame, Method(nameof(KernelFrame.Assign)), item, value));
    }

    private static Expression EmitExpression(BoundExpression expression, ParameterExpression frame)
        => Expression.Block(
            Expression.Call(frame, Method(nameof(KernelFrame.BeginExpression)), Expression.Constant(expression)),
            Expression.Call(frame, Method(nameof(KernelFrame.FinishExpression)), Expression.Constant(expression),
                Expression.NewArrayInit(typeof(RuntimeValue), expression.Arguments.Select(argument => EmitExpression(argument, frame)))));

    private sealed class TreeCounter : ExpressionVisitor
    {
        internal int Count { get; private set; }
        public override Expression? Visit(Expression? node)
        { if (node is not null) Count++; return base.Visit(node); }
    }

    private sealed class Planner
    {
        private readonly LoadedModel model;
        private readonly ManagedKernelLimits limits;
        private readonly string fingerprint, sdk, generatorIdentity;
        private readonly CancellationToken token;
        private readonly KernelRecipe recipe;
        private readonly HashSet<string> active = new(StringComparer.Ordinal);
        private readonly HashSet<string> allowed;
        private Dictionary<string, IrLocal> locals = new(StringComparer.Ordinal);
        private IrProcess process = null!;
        private int expressionOccurrences, statements, treeNodes;

        internal Planner(LoadedModel model, ManagedKernelLimits limits, string fingerprint,
            string sdk, string generatorIdentity, CancellationToken token)
        {
            this.model = model; this.limits = limits; this.fingerprint = fingerprint;
            this.sdk = sdk; this.generatorIdentity = generatorIdentity; this.token = token;
            recipe = new KernelRecipe(model, limits, token);
            allowed = new HashSet<string>(model.Model.Profile.Operations, StringComparer.Ordinal);
        }
        private static string Number(long n) => n.ToString(CultureInfo.InvariantCulture);
        private RuntimeException Invalid(IrElement? element, string text)
            => KernelDiagnostics.Error(RuntimeFailure.InvalidModel, "KernelPlanMismatch", text, model, element);
        private void Nodes(int count, IrElement? element)
        {
            if (count > limits.MaxGeneratedExpressionTreeNodes - treeNodes)
                throw KernelDiagnostics.GenerationLimit(model, element);
            treeNodes += count;
        }
        private void Type(IrType type, IrElement row)
        {
            if (type.Width < 1 || type.Width > model.Limits.MaxWidth || !Enum.IsDefined(type.Domain) ||
                type.Domain != IrDomain.Bits4 && (type.Width != 1 || type.Signed))
                throw Invalid(row, "Kernel planning requires the exact verified native type domain, width and signedness.");
        }

        internal ManagedKernelPlan Run()
        {
            if (model.Model.Processes.Count > limits.MaxProcesses) throw KernelDiagnostics.GenerationLimit(model);
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var expression in model.Model.Expressions)
            {
                KernelDiagnostics.Check(token, model); Type(expression.Type, expression);
                if (!Enum.IsDefined(expression.Op) || !allowed.Contains(expression.Op.ToString()) || !ids.Add(expression.Id) ||
                    !model.Expressions.TryGetValue(expression.Id, out var original) || !ReferenceEquals(original, expression))
                    throw Invalid(expression, "The plan's expression inventory is not an exact admitted operation inventory.");
            }
            if (ids.Count != model.Expressions.Count) throw Invalid(null, "The expression lookup differs from the verified inventory.");
            foreach (var binding in model.Bindings.Values) { KernelDiagnostics.Check(token, model); Type(binding.Storage.Type, binding.Storage); }
            var profile = model.Model.Profile;
            recipe.Row("recipe", "chdl.kernel.recipe.v1", ManagedKernelPlan.ProfileId);
            recipe.Row("generator", GeneratorVersion, generatorIdentity, fingerprint, sdk);
            recipe.Row("model", model.ModelId, model.ContentHash, Number(profile.Schema), profile.Id,
                profile.Semantics, profile.ContractHash, profile.NativeRules, model.SourceMode.ToString());
            var runtime = model.Limits;
            recipe.Row("runtime-limits",
                "maxWidth", Number(runtime.MaxWidth), "maxModelElements", Number(runtime.MaxModelElements),
                "maxDepth", Number(runtime.MaxDepth), "maxCanonicalChars", Number(runtime.MaxCanonicalChars),
                "maxStoredBits", Number(runtime.MaxStoredBits), "maxEvents", Number(runtime.MaxEvents),
                "maxTimestamps", Number(runtime.MaxTimestamps), "maxObservations", Number(runtime.MaxObservations),
                "maxObservationBits", Number(runtime.MaxObservationBits), "maxWork", Number(runtime.MaxWork),
                "deltaBudget", Number(runtime.DeltaBudget), "maxDiagnostics", Number(runtime.MaxDiagnostics),
                "maxQueuedBits", Number(runtime.MaxQueuedBits), "maxEventIdChars", Number(runtime.MaxEventIdChars),
                "maxDiagnosticChars", Number(runtime.MaxDiagnosticChars));
            recipe.Row("limits", Number(limits.MaxProcesses), Number(limits.MaxExpandedExpressionOccurrences),
                Number(limits.MaxStatements), Number(limits.MaxGeneratedExpressionTreeNodes),
                Number(limits.MaxExpressionDepth), Number(limits.MaxStatementDepth), Number(limits.MaxRecipeUtf8Bytes));
            foreach (var source in model.Model.Sources.OrderBy(s => s.Path, StringComparer.Ordinal))
                recipe.Row("file", source.Path, source.Hash, Number(source.Utf16Length));
            var processes = new List<BoundProcess>(); var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in model.Model.Processes.OrderBy(p => p.Id, StringComparer.Ordinal))
            {
                KernelDiagnostics.Check(token, model); process = item;
                if (!seen.Add(item.Id) || !Enum.IsDefined(item.Kind) || !Enum.IsDefined(item.Trigger))
                    throw Invalid(item, "The process inventory is not an exact admitted process selection.");
                // Root Block, Lambda and declared frame Parameter. The templates below
                // precharge every emitted expression-tree occurrence before allocation.
                Nodes(3, item);
                recipe.Row("process", item.Id, item.Instance, item.Kind.ToString(), item.Trigger.ToString(), item.Clock ?? "");
                recipe.Source(item); locals = new(StringComparer.Ordinal);
                foreach (var local in item.Locals)
                {
                    KernelDiagnostics.Check(token, model); Type(local.Type, local);
                    if (!locals.TryAdd(local.Id, local)) throw Invalid(local, "Duplicate process local in generation input.");
                    recipe.Row("local", local.Id, Number(local.Type.Width), local.Type.Signed ? "1" : "0", local.Type.Domain.ToString());
                    recipe.Source(local);
                }
                processes.Add(new BoundProcess(item, Body(item.Body, 0)));
                recipe.Row("end-process", item.Id);
            }
            KernelDiagnostics.Check(token, model);
            return new ManagedKernelPlan(model, limits, generatorIdentity, fingerprint, sdk, recipe.ToString(),
                processes.ToArray(), expressionOccurrences, statements, treeNodes);
        }

        private BoundStatement[] Body(IReadOnlyList<IrStatement> body, int depth)
        {
            var result = new List<BoundStatement>();
            foreach (var statement in body)
            {
                KernelDiagnostics.Check(token, model);
                if (statements == limits.MaxStatements || depth > limits.MaxStatementDepth)
                    throw KernelDiagnostics.GenerationLimit(model, statement);
                statements++;
                if (!Enum.IsDefined(statement.Kind) || statement.Instance != process.Instance)
                    throw Invalid(statement, "Statement kind or instance differs from its verified process.");
                // Non-If template: Block+two Calls+two frame occurrences+two Constants.
                // If adds its branch node and two branch Blocks instead of Assign.
                Nodes(statement.Kind == IrStatementKind.If ? 10 : 7, statement);
                recipe.Row("statement", statement.Id, statement.Kind.ToString(), Number(depth), statement.Target ?? "", statement.Value);
                recipe.Source(statement);
                var expression = Expression(statement.Value, 0);
                RuntimeBinding? binding = null; IrLocal? local = null;
                if (statement.Target is { } target)
                { model.Bindings.TryGetValue(target, out binding); locals.TryGetValue(target, out local); }
                var whenTrue = statement.Kind == IrStatementKind.If ? Body(statement.WhenTrue, depth + 1) : [];
                recipe.Row("else", statement.Id);
                var whenFalse = statement.Kind == IrStatementKind.If ? Body(statement.WhenFalse, depth + 1) : [];
                recipe.Row("end-statement", statement.Id);
                result.Add(new BoundStatement(statement, depth, expression, binding, local, whenTrue, whenFalse));
            }
            return result.ToArray();
        }

        private BoundExpression Expression(string id, int depth)
        {
            KernelDiagnostics.Check(token, model);
            if (!model.Expressions.TryGetValue(id, out var expression)) throw Invalid(null, "A referenced expression is absent.");
            if (expressionOccurrences == limits.MaxExpandedExpressionOccurrences || depth > limits.MaxExpressionDepth)
                throw KernelDiagnostics.GenerationLimit(model, expression);
            expressionOccurrences++; Nodes(8, expression);
            if (!active.Add(id)) throw Invalid(expression, "The expression graph contains a recursive cycle.");
            if (expression.Process != process.Id || expression.Instance != process.Instance)
                throw Invalid(expression, "Expression owner differs from its verified process and instance.");
            try
            {
                recipe.Row("expression", expression.Id, expression.Op.ToString(), Number(depth),
                    Number(expression.Type.Width), expression.Type.Signed ? "1" : "0", expression.Type.Domain.ToString(),
                    expression.Target ?? "", expression.Bits ?? "", Number(expression.High), Number(expression.Low));
                recipe.Source(expression);
                var arguments = new List<BoundExpression>();
                foreach (var argument in expression.Arguments) arguments.Add(Expression(argument, depth + 1));
                RuntimeBinding? binding = null; IrLocal? local = null;
                if (expression.Target is { } target)
                { model.Bindings.TryGetValue(target, out binding); locals.TryGetValue(target, out local); }
                recipe.Row("end-expression", expression.Id);
                return new BoundExpression(expression, depth, arguments.ToArray(), binding, local);
            }
            finally { active.Remove(id); }
        }
    }
}
