using CSharpHDL.Model;

namespace CSharpHDL.Runtime;

public static partial class RuntimeValues
{
    internal static bool IsM15Product(IrOp operation) => operation is IrOp.MultiplyFull or IrOp.MultiplyNarrow;

    // These are conservative, finite costs for the actual implementation below.
    // They also drive the interpreter's cumulative work and live-value admission.
    internal static long OperationWork(IrOp operation, IReadOnlyList<RuntimeValue> arguments, IrType resultType)
    {
        try
        {
            long inputs = 0;
            foreach (var argument in arguments) inputs = checked(inputs + argument.Type.Width);
            return IsM15Product(operation) && arguments.Count == 2
                ? checked((long)arguments[0].Type.Width * arguments[1].Type.Width + 6 * inputs + 2L * resultType.Width)
                : checked(2 * (inputs + resultType.Width));
        }
        catch (OverflowException) { throw new RuntimeException(RuntimeFailure.ResourceLimit, "Operator work accounting exceeds its finite range."); }
    }

    internal static long OperationScratch(IrOp operation, IReadOnlyList<RuntimeValue> arguments, IrType resultType)
        => IsM15Product(operation) && arguments.Count == 2
            ? (long)arguments[0].Type.Width + arguments[1].Type.Width + 2L * resultType.Width
            : 2L * resultType.Width;

    private static RuntimeValue ApplyM15(string operation, IReadOnlyList<RuntimeValue> arguments, IrType resultType,
        RuntimeLimits limits, CancellationToken token)
    {
        Same(arguments.Count == 2);
        var a = arguments[0]; var b = arguments[1];
        ArgumentNullException.ThrowIfNull(a); ArgumentNullException.ThrowIfNull(b);
        Same(a.Type.Domain == IrDomain.Bits4 && b.Type.Domain == IrDomain.Bits4 && resultType.Domain == IrDomain.Bits4);
        bool multiply = operation is "MultiplyFull" or "MultiplyNarrow";
        long fullWidth = (long)a.Type.Width + b.Type.Width;
        if (multiply)
        {
            Same(a.Type.Signed == b.Type.Signed && resultType.Signed == a.Type.Signed);
            if (resultType.Width < 1 || (operation == "MultiplyFull" ? resultType.Width != fullWidth : resultType.Width >= fullWidth))
                throw Invalid("InvalidProductWidth", "Full product requires wa+wb bits; explicit narrow product requires a smaller positive width.");
        }
        else
        {
            Same(resultType.Equals(a.Type) && !b.Type.Signed && (operation != "ArithmeticShiftRight" || a.Type.Signed));
        }
        Capacity(resultType, arguments, limits, token);
        var op = Enum.Parse<IrOp>(operation, false);
        long inputBits = (long)a.Type.Width + b.Type.Width;
        long scratch = OperationScratch(op, arguments, resultType);
        if (a.Type.Width > limits.MaxWidth || b.Type.Width > limits.MaxWidth ||
            scratch > limits.MaxStoredBits || inputBits > limits.MaxStoredBits - scratch ||
            OperationWork(op, arguments, resultType) > limits.MaxWork || multiply && fullWidth > int.MaxValue)
            throw new RuntimeException(RuntimeFailure.ResourceLimit, "M15 operation exceeds its full intermediate allocation/work budget.");

        RuntimeValue Result(string bits) => new(resultType, bits, limits, token);
        if (multiply)
        {
            // Reserve full precision even for unknown inputs or a one-bit result.
            bool unknown = false;
            for (int i = 0; i < a.Bits.Length; i++)
            {
                if ((i & 255) == 0) CheckCancellation(token);
                unknown |= a.Bits[i] is 'X' or 'Z';
            }
            for (int i = 0; i < b.Bits.Length; i++)
            {
                if ((i & 255) == 0) CheckCancellation(token);
                unknown |= b.Bits[i] is 'X' or 'Z';
            }
            if (unknown) return Result(new string('X', resultType.Width));

            // Full unsigned schoolbook product, represented least significant bit
            // first. Signed corrections below are modulo the full wa+wb width.
            var product = new byte[(int)fullWidth];
            for (int j = 0; j < b.Type.Width; j++)
            {
                CheckCancellation(token);
                if (b.Bits[b.Type.Width - 1 - j] == '0') continue;
                int carry = 0;
                for (int i = 0; i < a.Type.Width; i++)
                {
                    if ((i & 255) == 0) CheckCancellation(token);
                    int sum = product[i + j] + (a.Bits[a.Type.Width - 1 - i] == '1' ? 1 : 0) + carry;
                    product[i + j] = (byte)(sum & 1); carry = sum >> 1;
                }
                product[a.Type.Width + j] = (byte)carry;
            }
            void SubtractShifted(string bits, int shift)
            {
                int borrow = 0;
                for (int i = 0; i < product.Length; i++)
                {
                    if ((i & 255) == 0) CheckCancellation(token);
                    int source = i - shift;
                    int digit = source >= 0 && source < bits.Length && bits[bits.Length - 1 - source] == '1' ? 1 : 0;
                    int difference = product[i] - digit - borrow;
                    product[i] = (byte)(difference & 1); borrow = difference < 0 ? 1 : 0;
                }
            }
            if (a.Type.Signed && a.Bits[0] == '1') SubtractShifted(b.Bits, a.Type.Width);
            if (b.Type.Signed && b.Bits[0] == '1') SubtractShifted(a.Bits, b.Type.Width);
            var output = new char[resultType.Width];
            for (int i = 0; i < output.Length; i++)
            {
                if ((i & 255) == 0) CheckCancellation(token);
                output[output.Length - 1 - i] = product[i] == 0 ? '0' : '1';
            }
            CheckCancellation(token);
            return Result(new string(output));
        }

        // Saturate at the data width while scanning the complete count. A late
        // X/Z still makes the whole result unknown, even after a known high bit.
        int count = 0; bool unknownCount = false;
        for (int i = 0; i < b.Bits.Length; i++)
        {
            if ((i & 255) == 0) CheckCancellation(token);
            char digit = b.Bits[i];
            unknownCount |= digit is 'X' or 'Z';
            if (count < a.Type.Width)
                count = (int)Math.Min(a.Type.Width, 2L * count + (digit == '1' ? 1 : 0));
        }
        if (unknownCount) return Result(new string('X', resultType.Width));
        if (count == 0) return Result(a.Bits);
        char fill = operation == "ArithmeticShiftRight" ? a.Bits[0] : '0';
        if (count >= a.Type.Width) return Result(new string(fill, resultType.Width));
        var shifted = new char[resultType.Width];
        for (int i = 0; i < shifted.Length; i++)
        {
            if ((i & 255) == 0) CheckCancellation(token);
            int source = operation == "ShiftLeft" ? i + count : i - count;
            shifted[i] = source >= 0 && source < a.Type.Width ? a.Bits[source] : fill;
        }
        CheckCancellation(token);
        return Result(new string(shifted));
    }
}
