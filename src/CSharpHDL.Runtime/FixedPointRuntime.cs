using System.Numerics;
using CSharpHDL.Model;

namespace CSharpHDL.Runtime;

internal static class FixedPointRuntime
{
    internal static RuntimeValue Evaluate(IrExpression expression, IReadOnlyList<RuntimeValue> operands,
        RuntimeLimits limits, CancellationToken token)
    {
        var result = expression.Type;
        if (operands.Any(operand => operand.Bits.Any(bit => bit is not ('0' or '1'))))
            return RuntimeValue.ForProfile(IrProfile.FixedPoint, result, new string('X', result.Width), limits, token);

        var options = expression.FixedPoint!;
        BigInteger a = RuntimeValues.ToInteger(operands[0], limits, token);
        BigInteger exact = a;
        if (expression.Op != IrOp.FixedConvert)
        {
            BigInteger b = RuntimeValues.ToInteger(operands[1], limits, token);
            exact = expression.Op switch
            {
                IrOp.FixedAdd => a + b,
                IrOp.FixedSubtract => a - b,
                IrOp.FixedMultiply => a * b,
                _ => throw new InvalidOperationException("The verified fixed-point operation is unavailable.")
            };
        }

        int distance = options.FractionShift(expression.Op);
        if (distance > 0)
            exact = RoundRight(exact, distance, options.Rounding);
        else if (distance < 0)
            exact <<= -distance;

        BigInteger span = BigInteger.One << result.Width;
        BigInteger half = BigInteger.One << (result.Width - 1);
        if (options.Overflow == IrFixedOverflow.Saturate)
        {
            BigInteger low = result.Signed ? -half : BigInteger.Zero;
            BigInteger high = (result.Signed ? half : span) - 1;
            exact = BigInteger.Min(BigInteger.Max(exact, low), high);
        }
        else
        {
            exact &= span - 1;
            if (result.Signed && exact >= half) exact -= span;
        }
        return RuntimeValues.FromInteger(result, exact, limits, token);
    }

    private static BigInteger RoundRight(BigInteger exact, int distance, IrFixedRounding mode)
    {
        BigInteger magnitude = BigInteger.Abs(exact);
        BigInteger whole = magnitude >> distance;
        if (mode == IrFixedRounding.NearestEven)
        {
            BigInteger remainder = magnitude - (whole << distance);
            BigInteger half = BigInteger.One << (distance - 1);
            if (remainder > half || (remainder == half && !whole.IsEven)) whole++;
        }
        return exact.Sign < 0 ? -whole : whole;
    }
}
