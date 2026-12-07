using CSharpHDL.Model;

namespace CSharpHDL.Verilog;

internal static class VerilogResolvedLogicRules
{
    internal static void Validate(HardwareModel model, IReadOnlySet<string>? shiftCounts = null)
    {
        // Map parsing has already completed bounded native verification;
        // admission supplies its budget-charged scan instead of repeating it.
        shiftCounts ??= ShiftCountLiterals(model, _ => { });
        void Reject(string code, string message, IrElement element) => throw new VerilogAdmissionException(code, message, VerilogStatus.UnsupportedModel, element.Id, element.Instance, element.Source);
        void Type(IrType type, IrElement element)
        {
            if (type.Domain == IrDomain.StdLogic9) Reject("UnsupportedStdLogic9", "The whole Verilog2001 M31 route excludes every raw nine-state declaration and expression, regardless of current bits or later projection.", element);
            if (element is IrExpression && shiftCounts.Contains(element.Id)) return;
            if (type.Width is < 1 or > 8 || type.Signed) Reject("UnsupportedM31Type", "The selected direct M31 route requires unsigned data widths1..8; predicates remain internal Boolean values.", element);
        }
        var incoming = model.Connections.ToDictionary(c => c.To, c => c.From, StringComparer.Ordinal);
        var storage = model.Storage.ToDictionary(s => s.Id, StringComparer.Ordinal);
        IrStorage Canonical(IrStorage cell) { while (incoming.TryGetValue(cell.Id, out string? from)) cell = storage[from]; return cell; }
        foreach (var cell in model.Storage)
        {
            Type(cell.Type, cell);
            var root = Canonical(cell);
            if (cell.Type.Domain == IrDomain.Binary2 && root.Kind != IrStorageKind.Input && root.Kind != IrStorageKind.Resolved && root.Initial is null)
                Reject("UninitializedBinaryValue", "Every ordinary noninput binary carrier requires its explicit native Initial before export.", cell);
        }
        foreach (var expression in model.Expressions) Type(expression.Type, expression);
        foreach (var process in model.Processes) foreach (var local in process.Locals) Type(local.Type, local);
        foreach (var net in model.ResolutionMetadata!.Nets)
        {
            var cell = model.Storage.Single(s => s.Id == net.StorageId);
            if (cell.Type.Domain == IrDomain.Binary2 && net.DriverIds.Count != 1) Reject("UnsupportedBinaryDriverCount", "The checked binary HDL carrier has exactly one permanent declared driver.", cell);
        }
        void Statements(IEnumerable<IrStatement> body)
        {
            foreach (var statement in body)
            {
                if (statement.Kind == IrStatementKind.Release && model.Storage.Single(s => s.Id == statement.Target).Type.Domain == IrDomain.Binary2)
                    Reject("UnsupportedBinaryRelease", "Binary release is native non-success and is outside the direct binary HDL subset.", statement);
                Statements(statement.WhenTrue); Statements(statement.WhenFalse);
            }
        }
        foreach (var process in model.Processes) Statements(process.Body);
    }

    // The C# int-count overload lowers its nonnegative constant to UInt32.
    // This is an auxiliary control operand, never a wider M31 data carrier.
    internal static HashSet<string> ShiftCountLiterals(HardwareModel model, Action<long> charge)
    {
        charge(model.Expressions.Count);
        var candidates = model.Expressions.Where(e => e.Op == IrOp.Literal &&
            e.Type.Domain == IrDomain.Bits4 && e.Type.Width == 32 && !e.Type.Signed &&
            e.Arguments.Count == 0 && e.Target is null && e.High == 0 && e.Low == 0 &&
            e.Bits is { Length: 32 } bits && bits.All(c => c is '0' or '1') &&
            bits.Take(27).All(c => c == '0')).Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.Ordinal);
        var rejected = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in model.Expressions)
        {
            charge(e.Arguments.Count + 1L);
            for (int i = 0; i < e.Arguments.Count; i++)
                if (candidates.Contains(e.Arguments[i]))
                {
                    used.Add(e.Arguments[i]);
                    if (i != 1 || e.Arguments.Count != 2 || e.Op is not (IrOp.ShiftLeft or IrOp.LogicalShiftRight))
                        rejected.Add(e.Arguments[i]);
                }
        }
        var pending = new Stack<IrStatement>();
        void Enqueue(IReadOnlyList<IrStatement> body)
        {
            charge(body.Count);
            foreach (var s in body) pending.Push(s);
        }
        foreach (var p in model.Processes) Enqueue(p.Body);
        while (pending.TryPop(out var s))
        {
            charge(1);
            if (candidates.Contains(s.Value)) rejected.Add(s.Value);
            Enqueue(s.WhenTrue); Enqueue(s.WhenFalse);
        }
        candidates.IntersectWith(used);
        candidates.ExceptWith(rejected);
        return candidates;
    }
}
