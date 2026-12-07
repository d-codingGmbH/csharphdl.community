using CSharpHDL.Model;

namespace CSharpHDL.Runtime;

public static partial class RuntimeValues
{
    private const string ResolvedLogicNot9 = "UX10XX10X";
    private const string ResolvedLogicAnd9 = "UU0UUU0UU" + "UX0XXX0XX" + "000000000" + "UX01XX01X" + "UX0XXX0XX" + "UX0XXX0XX" + "000000000" + "UX01XX01X" + "UX0XXX0XX";
    private const string ResolvedLogicOr9 = "UUU1UUU1U" + "UXX1XXX1X" + "UX01XX01X" + "111111111" + "UXX1XXX1X" + "UXX1XXX1X" + "UX01XX01X" + "111111111" + "UXX1XXX1X";
    private const string ResolvedLogicXor9 = "UUUUUUUUU" + "UXXXXXXXX" + "UX01XX01X" + "UX10XX10X" + "UXXXXXXXX" + "UXXXXXXXX" + "UX01XX01X" + "UX10XX10X" + "UXXXXXXXX";

    /// <summary>Explicit new-domain operations. Named conversions require their
    /// separate source policy/result API rather than an operation-only fallback.</summary>
    public static RuntimeValue ApplyM31(IrOp operation, IReadOnlyList<RuntimeValue> arguments, IrType resultType,
        RuntimeLimits? limits = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(arguments); ArgumentNullException.ThrowIfNull(resultType);
        limits ??= RuntimeLimits.ForM31(); CheckCancellation(cancellationToken);
        if (ResolvedLogicBoundaries.IsConversion(operation)) throw Invalid("BoundaryPolicyRequired", "Conversion requires an explicit named source boundary or explicit pure conversion policy.");
        int count = operation switch { IrOp.Not => 1, IrOp.And or IrOp.Or or IrOp.Xor or IrOp.ExactEqual => 2, IrOp.Mux => 3, _ => throw Invalid("UnsupportedM31Operation", "This operation is outside the admitted new-domain value profile.") };
        if (arguments.Count != count || arguments.Any(value => value is null)) throw new RuntimeException(RuntimeFailure.TypeMismatch, "Exact operation arity and nonnull typed operands are required.");
        long bits = arguments.Sum(value => (long)value.Type.Width) + 2L * resultType.Width;
        if (resultType.Width > limits.MaxWidth || bits > limits.MaxStoredBits || 2 * bits > limits.MaxWork)
            throw new RuntimeException(RuntimeFailure.ResourceLimit, "New-domain operation exceeds its finite value/work budget.");
        if (operation == IrOp.Mux)
        {
            if (!arguments[0].Type.Equals(IrType.Logic) || !ResolvedLogicTypes.IsNewValue(resultType) || !arguments[1].Type.Equals(resultType) || !arguments[2].Type.Equals(resultType))
                throw new RuntimeException(RuntimeFailure.TypeMismatch, "M31 Mux requires Logic4 select and exact matching unsigned new-domain data.");
            if (arguments[0].Bits is not ("0" or "1")) throw Invalid("UnknownMuxControl", "M31 new-domain Mux requires known0/1; unknown control is not branch merging.");
            return RuntimeValue.CreateM31(resultType, arguments[arguments[0].Bits == "1" ? 1 : 2].Bits, limits, cancellationToken);
        }
        var first = arguments[0];
        if (!ResolvedLogicTypes.IsNewValue(first.Type) || arguments.Any(value => !value.Type.Equals(first.Type)) ||
            (operation == IrOp.ExactEqual ? !resultType.Equals(IrType.Logic) : !resultType.Equals(first.Type)))
            throw new RuntimeException(RuntimeFailure.TypeMismatch, "New-domain operations preserve exact domain, unsigned width and declared result type.");
        if (operation == IrOp.ExactEqual) return new RuntimeValue(IrType.Logic, first.Bits == arguments[1].Bits ? "1" : "0", limits, cancellationToken);
        var result = new char[resultType.Width];
        for (int index = 0; index < result.Length; index++)
        {
            CheckCancellation(cancellationToken); char left = first.Bits[index];
            if (first.Type.Domain == IrDomain.Binary2)
            {
                char right = count == 2 ? arguments[1].Bits[index] : '0';
                result[index] = operation switch
                { IrOp.Not => left == '0' ? '1' : '0', IrOp.And => left == '1' && right == '1' ? '1' : '0', IrOp.Or => left == '1' || right == '1' ? '1' : '0', IrOp.Xor => left != right ? '1' : '0', _ => throw Invalid("UnsupportedM31Operation", "Missing exact value implementation.") };
            }
            else if (operation == IrOp.Not) result[index] = ResolvedLogicNot9[ResolvedLogicAlphabet9.IndexOf(left)];
            else
            {
                string table = operation == IrOp.And ? ResolvedLogicAnd9 : operation == IrOp.Or ? ResolvedLogicOr9 : ResolvedLogicXor9;
                result[index] = table[9 * ResolvedLogicAlphabet9.IndexOf(left) + ResolvedLogicAlphabet9.IndexOf(arguments[1].Bits[index])];
            }
        }
        return RuntimeValue.CreateM31(resultType, new string(result), limits, cancellationToken);
    }
}
