using CSharpHDL.Model;
using CSharpHDL.Runtime;

namespace CSharpHDL.ManagedKernels;

// This private mutable frame is allocated for one complete proposal wave. The
// generated body contains calls bound to metadata objects, never an IR lookup.
internal sealed class KernelFrame
{
    private readonly ManagedKernel kernel;
    private readonly LoadedModel plan;
    private readonly RuntimeLimits limits;
    private readonly RuntimeWork work;
    private readonly CancellationToken token;
    private readonly KernelExecutionMeter? meter;
    private readonly Dictionary<string, RuntimeValue> snapshot = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RuntimeValue> proposals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RuntimeValue> locals = new(StringComparer.Ordinal);
    private readonly HashSet<string> activeExpressions = new(StringComparer.Ordinal);
    private readonly HashSet<IrProcess> admittedProcesses = [];
    private IrProcess process = null!;
    private long liveBits;

    internal KernelFrame(ManagedKernel kernel, LoadedModel plan, IReadOnlyDictionary<string, RuntimeValue> source,
        RuntimeWork work, CancellationToken token, long retainedProposalBits)
        : this(kernel, plan, source, work, token, retainedProposalBits, null) { }

    internal KernelFrame(ManagedKernel kernel, LoadedModel plan, IReadOnlyDictionary<string, RuntimeValue> source,
        RuntimeWork work, CancellationToken token, long retainedProposalBits, KernelExecutionMeter? meter)
    {
        this.kernel = kernel; this.plan = plan; limits = plan.Limits; this.work = work; this.token = token;
        this.meter = meter;
        work.Charge(0, token);
        Reserve(plan.MemoryBits); Reserve(plan.MemoryImageBits); Reserve(retainedProposalBits);
        foreach (var item in plan.Model.Processes) { work.Charge(1, token); admittedProcesses.Add(item); }
        foreach (var binding in plan.Bindings.Values)
        {
            work.Charge(1, token);
            if (binding.CanonicalId != binding.Storage.Id) continue;
            if (!source.TryGetValue(binding.CanonicalId, out var value) || value is null || !value.Type.Equals(binding.Storage.Type))
                throw Error("InvalidSnapshot", "Snapshot must contain every exact typed canonical cell.", binding.Storage, RuntimeFailure.TypeMismatch);
            try { Reserve(value.Type.Width); } catch (RuntimeException error) { throw Context(error, binding.Storage); }
            snapshot.Add(binding.CanonicalId, value);
        }
        if (source.Count != snapshot.Count) throw Error("InvalidSnapshot", "Snapshot contains unexpected cells.", null);
    }

    private void Reserve(long count)
    {
        if (count < 0 || count > limits.MaxStoredBits - liveBits)
            throw new RuntimeException(RuntimeFailure.ResourceLimit,
                "Aggregate snapshot/local/proposal/intermediate payload exceeds the bit budget.");
        liveBits += count;
    }
    private RuntimeException Error(string code, string message, IrElement? element,
        RuntimeFailure failure = RuntimeFailure.InvalidModel)
        => new(new RuntimeDiagnostic(failure, message, processes: process is null ? [] : [process.Id],
            sources: element?.Source is { } source ? [source] : [], instance: element?.Instance ?? process?.Instance,
            code: code, modelId: plan.ModelId, elementId: element?.Id));
    private RuntimeException Context(RuntimeException error, IrElement element)
    {
        if (error.Diagnostic.ElementId is not null) return error;
        var d = error.Diagnostic;
        return new RuntimeException(new RuntimeDiagnostic(d.Failure, d.Message, d.Time, d.Delta, d.Budget,
            process is null ? [] : [process.Id], d.ChangedSignals, element.Source is { } s ? [s] : [],
            element.Instance, d.Code, d.Findings, plan.ModelId, element.Id));
    }

    internal RuntimeProposalWave Run(IEnumerable<IrProcess> selected)
    {
        var copy = new List<IrProcess>();
        foreach (var item in selected)
        {
            work.Charge(1, token);
            if (item is null || copy.Count >= limits.MaxModelElements)
                throw Error("InvalidProcess", "Invalid or over-budget process selection.", null);
            copy.Add(item);
        }
        var processes = copy.OrderBy(p => p.Id, StringComparer.Ordinal).ToArray();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in processes)
        {
            process = item;
            try
            {
                work.Charge(1, token);
                if (!seen.Add(item.Id) || !admittedProcesses.Contains(item) || !kernel.TryProcess(item, out var compiled))
                    throw Error("InvalidProcess", "Wave process must be a unique member of the admitted plan.", item);
                if (!Enum.IsDefined(item.Kind)) throw Error("UnsupportedProcess", "Unknown process kind.", item);
                var declarations = new HashSet<string>(StringComparer.Ordinal);
                foreach (var local in item.Locals)
                {
                    work.Charge(1, token);
                    if (!declarations.Add(local.Id)) throw Error("DuplicateId", "Duplicate process local.", local);
                }
                meter?.ProcessStarted();
                compiled.Body(this);
                meter?.ProcessCompleted();
                if (item.Kind == IrProcessKind.Combinational)
                    foreach (var binding in plan.Bindings.Values)
                    {
                        work.Charge(1, token);
                        if (binding.OwnerKind == RuntimeOwnerKind.Process && binding.OwnerId == item.Id &&
                            binding.Storage.Kind is IrStorageKind.Signal or IrStorageKind.Output && !proposals.ContainsKey(binding.CanonicalId))
                            throw Error("IncompleteAssignment", "Combinational process failed to propose every owned output.", item);
                    }
                foreach (var local in locals.Values) { work.Charge(1, token); liveBits -= local.Type.Width; }
                locals.Clear(); activeExpressions.Clear();
            }
            catch (RuntimeException error) { throw Context(error, item); }
        }
        work.Charge(proposals.Count + processes.Length, token);
        return new RuntimeProposalWave(plan, proposals, processes.Select(p => p.Id));
    }

    internal void BeginStatement(BoundStatement bound)
    {
        var statement = bound.Metadata;
        try
        {
            work.Charge(1, token);
            if (bound.Depth > limits.MaxDepth)
                throw Error("ResourceLimit", "Statement nesting exceeds the depth budget.", statement, RuntimeFailure.ResourceLimit);
            if (statement.Instance != process.Instance)
                throw Error("CrossInstanceAccess", "Statement belongs to a different instance.", statement);
            if (!Enum.IsDefined(statement.Kind)) throw Error("UnsupportedStatement", "Unknown statement kind.", statement);
        }
        catch (RuntimeException error) { throw Context(error, statement); }
    }

    internal bool TestCondition(BoundStatement bound, RuntimeValue value)
    {
        try
        {
            if (!value.Type.Equals(IrType.Boolean))
                throw Error("TypeMismatch", "If requires an exact binary Predicate.", bound.Metadata, RuntimeFailure.TypeMismatch);
            liveBits -= value.Type.Width;
            return value.Bits == "1";
        }
        catch (RuntimeException error) { throw Context(error, bound.Metadata); }
    }

    internal void Assign(BoundStatement bound, RuntimeValue value)
    {
        var statement = bound.Metadata;
        try
        {
            if (statement.Kind == IrStatementKind.AssignLocal)
            {
                var local = bound.Local;
                if (statement.Target is null || local is null)
                    throw Error("DanglingReference", "Assignment does not target a declared process local.", statement);
                if (!value.Type.Equals(local.Type))
                    throw Error("TypeMismatch", "Local assignment differs from its exact declared type.", statement, RuntimeFailure.TypeMismatch);
                if (locals.TryGetValue(local.Id, out var previous)) liveBits -= previous.Type.Width;
                locals[local.Id] = value;
                return;
            }
            var binding = bound.Target;
            if (statement.Target is null || binding is null || binding.OwnerKind != RuntimeOwnerKind.Process ||
                binding.OwnerId != process.Id || binding.CanonicalId != statement.Target || binding.Storage.Instance != process.Instance)
                throw Error("IllegalOwner", "Write does not target this process's owned cell.", statement);
            if (statement.Kind == IrStatementKind.Next ? process.Kind != IrProcessKind.Clocked || binding.Storage.Kind != IrStorageKind.Register :
                process.Kind != IrProcessKind.Combinational || binding.Storage.Kind is not (IrStorageKind.Signal or IrStorageKind.Output))
                throw Error("InvalidWriteKind", "Write kind differs from process/storage kind.", statement);
            if (!value.Type.Equals(binding.Storage.Type))
                throw Error("TypeMismatch", "Write differs from exact storage type.", statement, RuntimeFailure.TypeMismatch);
            if (proposals.TryGetValue(binding.CanonicalId, out var prior)) liveBits -= prior.Type.Width;
            proposals[binding.CanonicalId] = value;
        }
        catch (RuntimeException error) { throw Context(error, statement); }
    }

    internal void BeginExpression(BoundExpression bound)
    {
        var expression = bound.Metadata;
        try
        {
            work.Charge(1, token);
            if (bound.Depth > limits.MaxDepth)
                throw Error("ResourceLimit", "Expression nesting exceeds the depth budget.", expression, RuntimeFailure.ResourceLimit);
            if (!activeExpressions.Add(expression.Id)) throw Error("ExpressionCycle", "Recursive expression graph.", expression);
            if (expression.Process != process.Id || expression.Instance != process.Instance)
                throw Error("CrossProcessExpression", "Expression does not belong to the active process/instance.", expression);
        }
        catch (RuntimeException error) { throw Context(error, expression); }
    }

    internal RuntimeValue FinishExpression(BoundExpression bound, RuntimeValue[] arguments)
    {
        var expression = bound.Metadata;
        try
        {
            RuntimeValue value;
            if (expression.Op is IrOp.Read or IrOp.Q or IrOp.Local)
            {
                if (arguments.Length != 0 || expression.Target is null)
                    throw Error("InvalidOperands", "Context expression has invalid operands/target.", expression);
                if (expression.Op == IrOp.Local)
                {
                    var local = bound.Local;
                    if (local is null || !locals.TryGetValue(local.Id, out value!))
                        throw Error("UnassignedLocal", "Local has not been assigned in this evaluation.", expression);
                    if (!local.Type.Equals(expression.Type))
                        throw Error("TypeMismatch", "Local expression differs from its declaration.", expression, RuntimeFailure.TypeMismatch);
                }
                else
                {
                    var binding = bound.Target;
                    if (binding is null || binding.Storage.Instance != process.Instance ||
                        (expression.Op == IrOp.Q ? binding.Storage.Kind != IrStorageKind.Register : binding.Storage.Kind == IrStorageKind.Register) ||
                        !snapshot.TryGetValue(binding.CanonicalId, out value!))
                        throw Error("InvalidRead", "Read/Q does not target appropriate snapshot storage.", expression);
                }
                if (!value.Type.Equals(expression.Type))
                    throw Error("TypeMismatch", "Read/local differs from expression type.", expression, RuntimeFailure.TypeMismatch);
                work.Charge(value.Type.Width, token); Reserve(value.Type.Width);
            }
            else if (expression.Op == IrOp.Literal)
            {
                if (arguments.Length != 0 || expression.Bits is null)
                    throw Error("InvalidLiteral", "Literal has no exact data or has operands.", expression);
                work.Charge(expression.Type.Width, token); Reserve(expression.Type.Width);
                value = new RuntimeValue(expression.Type, expression.Bits, limits, token);
            }
            else
            {
                work.Charge(RuntimeValues.OperationWork(expression.Op, arguments, expression.Type), token);
                long scratch = RuntimeValues.OperationScratch(expression.Op, arguments, expression.Type);
                Reserve(scratch);
                value = RuntimeValues.Apply(plan.Model.Profile, expression.Op, arguments, expression.Type,
                    limits, expression.High, expression.Low, token);
                liveBits -= scratch - expression.Type.Width;
            }
            foreach (var argument in arguments) liveBits -= argument.Type.Width;
            activeExpressions.Remove(expression.Id);
            return value;
        }
        catch (RuntimeException error) { throw Context(error, expression); }
    }
}
