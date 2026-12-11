using System.Collections.ObjectModel;
using CSharpHDL.Model;

namespace CSharpHDL.Runtime;

internal sealed class RuntimeWork
{
    internal RuntimeWork(RuntimeLimits limits, bool sustained = false)
    { Limits = limits; Sustained = sustained; }
    internal RuntimeLimits Limits { get; }
    internal bool Sustained { get; }
    private long used;
    internal long Used => Volatile.Read(ref used);
    internal void ResetEpisode() => Volatile.Write(ref used, 0);
    internal void Charge(long count, CancellationToken token)
    {
        RuntimeValues.CheckCancellation(token);
        if (count < 0 || !Sustained && count > Limits.MaxWork - Used)
            throw new RuntimeException(RuntimeFailure.ResourceLimit, "Runtime work budget exhausted.");
        Volatile.Write(ref used, count > long.MaxValue - Used ? long.MaxValue : Used + count);
    }
}

/// <summary>One successful wave's complete, immutable canonical-cell proposals; never an in-place commit.</summary>
internal sealed class RuntimeProposalWave
{
    internal RuntimeProposalWave(LoadedModel plan, Dictionary<string, RuntimeValue> values, IEnumerable<string> processIds, bool resolverPublication = false,
        IEnumerable<RuntimeBoundarySample>? boundarySamples = null)
    {
        ModelId = plan.ModelId; ContentHash = plan.ContentHash;
        Values = new ReadOnlyDictionary<string, RuntimeValue>(values.OrderBy(p => p.Key, StringComparer.Ordinal).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal));
        ProcessIds = Array.AsReadOnly(processIds.Order(StringComparer.Ordinal).ToArray());
        ResolverPublication = resolverPublication;
        var receipts = RuntimeData.Copy(boundarySamples ?? [], plan.Identity.MaxBoundarySamples);
        BoundarySamples = new ReadOnlyDictionary<string, RuntimeBoundarySample>(receipts.ToDictionary(sample => sample.ExpressionId, StringComparer.Ordinal));
    }
    internal IReadOnlyDictionary<string, RuntimeValue> Values { get; }
    internal IReadOnlyList<string> ProcessIds { get; }
    internal string ModelId { get; }
    internal string ContentHash { get; }
    internal bool ResolverPublication { get; }
    internal IReadOnlyDictionary<string, RuntimeBoundarySample> BoundarySamples { get; }
}

internal static class RuntimeInterpreter
{
    internal static RuntimeProposalWave EvaluateWave(LoadedModel plan, IReadOnlyDictionary<string, RuntimeValue> snapshot,
        IEnumerable<IrProcess> selectedProcesses, RuntimeWork work, CancellationToken token = default, long retainedProposalBits = 0,
        RuntimeEvaluationStamp? evaluation = null, IReadOnlySet<string>? resetOwners = null)
    {
        try
        {
            var machine = new Wave(plan, snapshot, work, token, retainedProposalBits, evaluation);
            return machine.Run(selectedProcesses, resetOwners);
        }
        catch (RuntimeException error) when (error.Diagnostic.ModelId is null)
        {
            var d = error.Diagnostic;
            throw new RuntimeException(new RuntimeDiagnostic(d.Failure, d.Message, d.Time, d.Delta, d.Budget,
                d.Processes, d.ChangedSignals, d.Sources, d.Instance, d.Code, d.Findings, plan.ModelId, d.ElementId, d.Phase, d.BoundaryFailure));
        }
    }

    private sealed class Wave
    {
        private readonly LoadedModel plan;
        private readonly RuntimeLimits limits;
        private readonly RuntimeWork work;
        private readonly CancellationToken token;
        private readonly Dictionary<string, RuntimeValue> snapshot = new(StringComparer.Ordinal);
        private readonly Dictionary<string, RuntimeValue> proposals = new(StringComparer.Ordinal);
        private readonly Dictionary<string, RuntimeValue> locals = new(StringComparer.Ordinal);
        private readonly HashSet<string> activeExpressions = new(StringComparer.Ordinal);
        private readonly HashSet<IrProcess> admittedProcesses;
        private Dictionary<string, IrLocal> declarations = new(StringComparer.Ordinal);
        private IrProcess process = null!;
        private long liveBits;
        private readonly RuntimeEvaluationStamp? evaluation;
        private RuntimeBoundaryContext? boundaryContext;
        private readonly Dictionary<string, RuntimeBoundarySample> boundarySamples = new(StringComparer.Ordinal);

        internal Wave(LoadedModel plan, IReadOnlyDictionary<string, RuntimeValue> source, RuntimeWork work, CancellationToken token, long retainedProposalBits, RuntimeEvaluationStamp? evaluation)
        {
            this.plan = plan; limits = plan.Limits; this.work = work; this.token = token;
            this.evaluation = evaluation;
            work.Charge(0, token);
            Reserve(plan.MemoryBits); Reserve(plan.MemoryImageBits); Reserve(retainedProposalBits);
            admittedProcesses = new();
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
                throw new RuntimeException(RuntimeFailure.ResourceLimit, "Aggregate snapshot/local/proposal/intermediate payload exceeds the bit budget.");
            liveBits += count;
        }
        private RuntimeException Error(string code, string message, IrElement? element, RuntimeFailure failure = RuntimeFailure.InvalidModel)
            => new(new RuntimeDiagnostic(failure, message, processes: process is null ? [] : [process.Id],
                sources: element?.Source is { } source ? [source] : [], instance: element?.Instance ?? process?.Instance,
                code: code, modelId: plan.ModelId, elementId: element?.Id));
        private RuntimeException Context(RuntimeException error, IrElement element)
        {
            if (error.Diagnostic.ElementId is not null) return error;
            var d = error.Diagnostic;
            return new RuntimeException(new RuntimeDiagnostic(d.Failure, d.Message, d.Time, d.Delta, d.Budget,
                process is null ? [] : [process.Id], d.ChangedSignals, [element.Source], element.Instance, d.Code, d.Findings, plan.ModelId, element.Id, d.Phase, d.BoundaryFailure));
        }

        internal RuntimeProposalWave Run(IEnumerable<IrProcess> selected, IReadOnlySet<string>? resetOwners)
        {
            var copy = new List<IrProcess>();
            foreach (var item in selected)
            {
                work.Charge(1, token);
                if (item is null || copy.Count >= limits.MaxModelElements) throw Error("InvalidProcess", "Invalid or over-budget process selection.", null);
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
                    if (!seen.Add(item.Id) || !admittedProcesses.Contains(item))
                        throw Error("InvalidProcess", "Wave process must be a unique member of the admitted plan.", item);
                    if (!Enum.IsDefined(item.Kind)) throw Error("UnsupportedProcess", "Unknown process kind.", item);
                    if (resetOwners?.Contains(item.Id) == true)
                    {
                        foreach (var reset in plan.AsyncResetProcesses[item.Id].Values)
                        {
                            var binding = plan.Bindings[reset.RegisterId];
                            work.Charge(binding.Storage.Type.Width, token);
                            Reserve(binding.Storage.Type.Width);
                            proposals.Add(binding.CanonicalId, RuntimeValue.ForProfile(plan.Model.Profile, binding.Storage.Type, reset.Bits, limits, token));
                        }
                        continue;
                    }
                    declarations = new(StringComparer.Ordinal);
                    foreach (var local in item.Locals)
                    {
                        work.Charge(1, token);
                        if (!declarations.TryAdd(local.Id, local)) throw Error("DuplicateId", "Duplicate process local.", local);
                    }
                    Execute(item.Body, 0);
                    if (item.Kind == IrProcessKind.Combinational)
                    foreach (var binding in plan.Bindings.Values)
                    {
                        work.Charge(1, token);
                        if (binding.OwnerKind == RuntimeOwnerKind.Process && binding.OwnerId == item.Id &&
                            (binding.Storage.Kind is IrStorageKind.Signal or IrStorageKind.Output || IrProfile.IsM31(plan.Model.Profile) && binding.Storage.Kind == IrStorageKind.Driver) && !proposals.ContainsKey(binding.CanonicalId))
                            throw Error("IncompleteAssignment", "Combinational process failed to propose every owned output.", item);
                    }
                    foreach (var local in locals.Values) { work.Charge(1, token); liveBits -= local.Type.Width; }
                    locals.Clear(); activeExpressions.Clear();
                }
                catch (RuntimeException error) { throw Context(error, item); }
            }
            work.Charge(proposals.Count + processes.Length, token);
            return new RuntimeProposalWave(plan, proposals, processes.Select(p => p.Id), boundarySamples: boundarySamples.Values);
        }

        private void Execute(IReadOnlyList<IrStatement> body, int depth)
        {
            foreach (var statement in body)
            {
                try
                {
                    work.Charge(1, token);
                    if (depth > limits.MaxDepth) throw Error("ResourceLimit", "Statement nesting exceeds the depth budget.", statement, RuntimeFailure.ResourceLimit);
                    if (statement.Instance != process.Instance) throw Error("CrossInstanceAccess", "Statement belongs to a different instance.", statement);
                    if (!Enum.IsDefined(statement.Kind)) throw Error("UnsupportedStatement", "Unknown statement kind.", statement);
                    if (statement.Kind == IrStatementKind.Release)
                    {
                        if (!IrProfile.IsM31(plan.Model.Profile) || statement.Target is null || !plan.Bindings.TryGetValue(statement.Target, out var released) ||
                            released.OwnerKind != RuntimeOwnerKind.Process || released.OwnerId != process.Id || released.CanonicalId != statement.Target ||
                            released.Storage.Kind != IrStorageKind.Driver || process.Kind != IrProcessKind.Combinational)
                            throw Error("IllegalOwner", "Release must target this M31 process's declared driver slot.", statement);
                        if (released.Storage.Type.Domain == IrDomain.Binary2)
                            throw Error("UnsupportedBinaryRelease", "Binary2 release has no representable contribution; the fixed slot and old bank were retained.", released.Storage, RuntimeFailure.InvalidValue);
                        work.Charge(released.Storage.Type.Width, token); Reserve(released.Storage.Type.Width);
                        var releasedValue = RuntimeValue.CreateM31(released.Storage.Type, new string('Z', released.Storage.Type.Width), limits, token);
                        if (proposals.TryGetValue(released.CanonicalId, out var oldReleased)) liveBits -= oldReleased.Type.Width;
                        proposals[released.CanonicalId] = releasedValue;
                        continue;
                    }
                    var value = Evaluate(statement.Value, 0);
                    if (statement.Kind == IrStatementKind.If)
                    {
                        if (!value.Type.Equals(IrType.Boolean)) throw Error("TypeMismatch", "If requires an exact binary Predicate.", statement, RuntimeFailure.TypeMismatch);
                        liveBits -= value.Type.Width;
                        Execute(value.Bits == "1" ? statement.WhenTrue : statement.WhenFalse, depth + 1);
                    }
                    else if (statement.Kind == IrStatementKind.AssignLocal)
                    {
                        if (statement.Target is null || !declarations.TryGetValue(statement.Target, out var local))
                            throw Error("DanglingReference", "Assignment does not target a declared process local.", statement);
                        if (!value.Type.Equals(local.Type)) throw Error("TypeMismatch", "Local assignment differs from its exact declared type.", statement, RuntimeFailure.TypeMismatch);
                        if (locals.TryGetValue(local.Id, out var previous)) liveBits -= previous.Type.Width;
                        locals[local.Id] = value;
                    }
                    else
                    {
                        if (statement.Target is null || !plan.Bindings.TryGetValue(statement.Target, out var binding) ||
                            binding.OwnerKind != RuntimeOwnerKind.Process || binding.OwnerId != process.Id || binding.CanonicalId != statement.Target ||
                            binding.Storage.Instance != process.Instance)
                            throw Error("IllegalOwner", "Write does not target this process's owned cell.", statement);
                        if (statement.Kind == IrStatementKind.Next ? process.Kind != IrProcessKind.Clocked || binding.Storage.Kind != IrStorageKind.Register :
                            process.Kind != IrProcessKind.Combinational || !(binding.Storage.Kind is IrStorageKind.Signal or IrStorageKind.Output || IrProfile.IsM31(plan.Model.Profile) && binding.Storage.Kind == IrStorageKind.Driver))
                            throw Error("InvalidWriteKind", "Write kind differs from process/storage kind.", statement);
                        if (!value.Type.Equals(binding.Storage.Type)) throw Error("TypeMismatch", "Write differs from exact storage type.", statement, RuntimeFailure.TypeMismatch);
                        if (proposals.TryGetValue(binding.CanonicalId, out var previous)) liveBits -= previous.Type.Width;
                        proposals[binding.CanonicalId] = value;
                    }
                }
                catch (RuntimeException error) { throw Context(error, statement); }
            }
        }

        private RuntimeValue Evaluate(string id, int depth)
        {
            if (!plan.Expressions.TryGetValue(id, out var expression)) throw Error("DanglingReference", "Expression identity is absent.", null);
            try
            {
                work.Charge(1, token);
                if (depth > limits.MaxDepth) throw Error("ResourceLimit", "Expression nesting exceeds the depth budget.", expression, RuntimeFailure.ResourceLimit);
                if (!activeExpressions.Add(id)) throw Error("ExpressionCycle", "Recursive expression graph.", expression);
                if (expression.Process != process.Id || expression.Instance != process.Instance)
                    throw Error("CrossProcessExpression", "Expression does not belong to the active process/instance.", expression);
                var arguments = new List<RuntimeValue>();
                foreach (var argument in expression.Arguments) arguments.Add(Evaluate(argument, depth + 1));
                RuntimeValue value;
                if (expression.Op is IrOp.Read or IrOp.Q or IrOp.Local)
                {
                    if (arguments.Count != 0 || expression.Target is null) throw Error("InvalidOperands", "Context expression has invalid operands/target.", expression);
                    if (expression.Op == IrOp.Local)
                    {
                        if (!declarations.TryGetValue(expression.Target, out var local) || !locals.TryGetValue(expression.Target, out value!))
                            throw Error("UnassignedLocal", "Local has not been assigned in this evaluation.", expression);
                        if (!local.Type.Equals(expression.Type)) throw Error("TypeMismatch", "Local expression differs from its declaration.", expression, RuntimeFailure.TypeMismatch);
                    }
                    else
                    {
                        if (!plan.Bindings.TryGetValue(expression.Target, out var binding) || binding.Storage.Instance != process.Instance ||
                            (expression.Op == IrOp.Q ? binding.Storage.Kind != IrStorageKind.Register : binding.Storage.Kind is IrStorageKind.Register or IrStorageKind.Driver) ||
                            !snapshot.TryGetValue(binding.CanonicalId, out value!))
                            throw Error("InvalidRead", "Read/Q does not target appropriate snapshot storage.", expression);
                    }
                    if (!value.Type.Equals(expression.Type)) throw Error("TypeMismatch", "Read/local differs from expression type.", expression, RuntimeFailure.TypeMismatch);
                    work.Charge(value.Type.Width, token); Reserve(value.Type.Width);
                }
                else if (expression.Op == IrOp.Literal)
                {
                    if (arguments.Count != 0 || expression.Bits is null) throw Error("InvalidLiteral", "Literal has no exact data or has operands.", expression);
                    work.Charge(expression.Type.Width, token); Reserve(expression.Type.Width);
                    value = RuntimeValue.ForProfile(plan.Model.Profile, expression.Type, expression.Bits, limits, token);
                }
                else if (ResolvedLogicBoundaries.IsConversion(expression.Op))
                {
                    if (!IrProfile.IsM31(plan.Model.Profile) || arguments.Count != 1 ||
                        !plan.BoundaryBindings.TryGetValue(expression.Id, out var boundary) || !ResolvedLogicBoundaries.IsTypedConversion(expression.Op, arguments[0].Type, expression.Type))
                        throw Error("UnboundBoundary", "Conversion must match one exact typed source-bound M31 catalog record.", expression);
                    if (evaluation is not { } stamp) throw Error("BoundaryEvaluationContext", "A real source boundary requires an explicitly owned native evaluation stamp.", expression, RuntimeFailure.InvalidPhase);
                    work.Charge(arguments[0].Type.Width * 4L + 1, token);
                    ResolvedLogicConversionResult converted;
                    if (plan.BoundaryDriverOwners.Contains(process.Id) && ResolvedLogicBoundaries.IsNarrowing(expression.Op))
                        converted = new(arguments[0].Type, arguments[0].Bits, expression.Type, boundary.Mode, boundary.Xmap, null,
                            failure: new("DriverBoundaryNarrowing", "Narrowing belongs to a sink boundary after resolution, not a driver-owning process.", null, arguments[0].Type.Width, null));
                    else converted = RuntimeValues.ConvertM31(arguments[0], expression.Type, boundary.Mode, boundary.Xmap, limits, token);
                    if (boundaryContext is null)
                    {
                        boundaryContext = RuntimeBoundaryContext.Capture(plan, snapshot, work, token);
                        if (plan.Identity.HasLargeResolution)
                        {
                            work.Charge(boundaryContext.Records, token);
                            Reserve(boundaryContext.StoredBits);
                        }
                    }
                    var sample = new RuntimeBoundarySample(plan, expression, boundary, stamp, process.Kind, converted, boundaryContext);
                    work.Charge(sample.SharesContext ? sample.ReceiptRecords : sample.Records, token);
                    Reserve(sample.SharesContext ? sample.ReceiptBits : sample.StoredBits);
                    if (!converted.IsSuccess)
                        throw new RuntimeException(new RuntimeDiagnostic(RuntimeFailure.InvalidValue, converted.Failure!.Message, stamp.Time, stamp.Delta,
                            processes: [process.Id], sources: [expression.Source], instance: expression.Instance, code: converted.Failure.Code,
                            modelId: plan.ModelId, elementId: expression.Id, phase: stamp.Phase, boundaryFailure: sample));
                    if (boundarySamples.TryGetValue(expression.Id, out var oldSample))
                        liveBits -= oldSample.SharesContext ? oldSample.ReceiptBits : oldSample.StoredBits;
                    boundarySamples[expression.Id] = sample;
                    value = converted.Value!; Reserve(value.Type.Width);
                }
                else if (IrFixedPoint.IsOperation(expression.Op))
                {
                    int width = expression.FixedPoint!.IntermediateWidth(expression.Op, arguments[0].Type.Width);
                    work.Charge(expression.Op == IrOp.FixedMultiply ? width * width : 4L * width, token);
                    long scratch = 4L * width + expression.Type.Width;
                    Reserve(scratch);
                    value = FixedPointRuntime.Evaluate(expression, arguments, limits, token);
                    liveBits -= scratch - expression.Type.Width;
                }
                else
                {
                    work.Charge(RuntimeValues.OperationWork(expression.Op, arguments, expression.Type), token);
                    long scratch = RuntimeValues.OperationScratch(expression.Op, arguments, expression.Type);
                    Reserve(scratch);
                    value = RuntimeValues.Apply(plan.Model.Profile, expression.Op, arguments, expression.Type, limits, expression.High, expression.Low, token);
                    liveBits -= scratch - expression.Type.Width;
                }
                foreach (var argument in arguments) liveBits -= argument.Type.Width;
                activeExpressions.Remove(id);
                return value;
            }
            catch (RuntimeException error) { throw Context(error, expression); }
        }
    }
}
