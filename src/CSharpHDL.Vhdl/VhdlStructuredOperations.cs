using CSharpHDL.Model;

namespace CSharpHDL.Vhdl;

internal static class VhdlStructuredOperations
{
    internal static bool IsNew(IrOp operation) => operation is IrOp.MultiplyFull or IrOp.MultiplyNarrow or IrOp.ShiftLeft or IrOp.LogicalShiftRight or IrOp.ArithmeticShiftRight;
    internal static int IntermediateWidth(IrExpression expression, IReadOnlyDictionary<string, IrExpression> graph)
        => expression.Op is IrOp.MultiplyFull or IrOp.MultiplyNarrow
            ? checked(graph[expression.Arguments[0]].Type.Width + graph[expression.Arguments[1]].Type.Width) : expression.Type.Width;
    internal static long Work(IrExpression expression, IReadOnlyDictionary<string, IrExpression> graph)
    {
        if (expression.Op is IrOp.MultiplyFull or IrOp.MultiplyNarrow)
        {
            long a = graph[expression.Arguments[0]].Type.Width, b = graph[expression.Arguments[1]].Type.Width;
            return a * b + 6 * (a + b) + 2L * expression.Type.Width;
        }
        return expression.Op is IrOp.ShiftLeft or IrOp.LogicalShiftRight or IrOp.ArithmeticShiftRight
            ? 3L * expression.Type.Width + graph[expression.Arguments[1]].Type.Width : 0;
    }
}
