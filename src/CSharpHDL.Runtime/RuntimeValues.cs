using System.Numerics;
using CSharpHDL.Model;

namespace CSharpHDL.Runtime;

/// <summary>Native pure value operations, independently implemented without reference/observer code.</summary>
public static partial class RuntimeValues
{
    internal static RuntimeException Invalid(string code, string message) => new(new RuntimeDiagnostic(RuntimeFailure.InvalidValue, message, code: code));
    internal static void CheckCancellation(CancellationToken token)
    {
        if (token.IsCancellationRequested) throw new RuntimeException(RuntimeFailure.Canceled, "Value operation canceled.");
    }
    private static void Same(bool valid)
    {
        if (!valid) throw new RuntimeException(RuntimeFailure.TypeMismatch, "Operation requires its exact declared domain/width/signedness.");
    }
    private static void Capacity(IrType type, IReadOnlyList<RuntimeValue> args, RuntimeLimits limits, CancellationToken token, int constructionCopies = 2)
    {
        CheckCancellation(token);
        if (!ResolvedLogicTypes.IsLegacyType(type) || args.Any(value => value is not null && !ResolvedLogicTypes.IsLegacyType(value.Type)))
            throw Invalid("InvalidWidth", "Invalid result type.");
        long inputBits = 0;
        foreach (var value in args) { ArgumentNullException.ThrowIfNull(value); inputBits += value.Type.Width; }
        // Conservative live input + construction buffer + immutable result accounting.
        if (type.Width > limits.MaxWidth || inputBits + (long)constructionCopies * type.Width > limits.MaxStoredBits ||
            2L * (inputBits + type.Width) > limits.MaxWork)
            throw new RuntimeException(RuntimeFailure.ResourceLimit, "Value operation exceeds its declared allocation/work budget.");
    }

    /// <summary>Closed value-only dispatch. Read/Q/Local require the interpreter's snapshot/local context.</summary>
    public static RuntimeValue Apply(IrOp operation, IReadOnlyList<RuntimeValue> arguments, IrType resultType,
        RuntimeLimits? limits = null, int high = 0, int low = 0, CancellationToken cancellationToken = default)
        => Apply(operation.ToString(), arguments, resultType, limits, high, low, cancellationToken);

    /// <summary>Named operation boundary rejects excluded arithmetic/shifts rather than adding semantics.</summary>
    public static RuntimeValue Apply(string operation, IReadOnlyList<RuntimeValue> arguments, IrType resultType,
        RuntimeLimits? limits = null, int high = 0, int low = 0, CancellationToken cancellationToken = default)
        => Apply(IrProfile.Current, operation, arguments, resultType, limits, high, low, cancellationToken);

    /// <summary>Explicit profile dispatch; adding shared enum members never expands legacy admission.</summary>
    public static RuntimeValue Apply(IrProfile profile, IrOp operation, IReadOnlyList<RuntimeValue> arguments, IrType resultType,
        RuntimeLimits? limits = null, int high = 0, int low = 0, CancellationToken cancellationToken = default)
        => Apply(profile, operation.ToString(), arguments, resultType, limits, high, low, cancellationToken);

    public static RuntimeValue Apply(IrProfile profile, string operation, IReadOnlyList<RuntimeValue> arguments, IrType resultType,
        RuntimeLimits? limits = null, int high = 0, int low = 0, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation); ArgumentNullException.ThrowIfNull(arguments); ArgumentNullException.ThrowIfNull(resultType);
        limits ??= IrProfile.IsM31(profile) ? RuntimeLimits.ForM31() : IrProfile.IsM30(profile) ? RuntimeLimits.ForM30() : IrProfile.IsM17(profile) ? RuntimeLimits.ForM17() : new RuntimeLimits();
        CheckCancellation(cancellationToken);
        if (!IrProfile.IsSupported(profile)) throw Invalid("UnsupportedProfile", "Value dispatch requires an exact supported profile tuple.");
        if (ResolvedLogicTypes.IsNewDomain(resultType.Domain) || arguments.Any(value => value is not null && ResolvedLogicTypes.IsNewDomain(value.Type.Domain)))
        {
            if (!IrProfile.IsM31(profile)) throw Invalid("UnsupportedValueDomain", "Legacy operation entry points do not admit new data domains.");
            if (!Enum.TryParse<IrOp>(operation, false, out var selected) || !Enum.IsDefined(selected) || operation != selected.ToString())
                throw Invalid("UnsupportedM31Operation", "Select an exact admitted new-domain operation.");
            return ApplyM31(selected, arguments, resultType, limits, cancellationToken);
        }
        if (IrProfile.IsM15(profile) || IrProfile.IsM16(profile)) limits = RuntimeLoader.EffectiveM15Limits(limits, new StructuredLimits());
        if (ResolvedLogicRuntime.ClockProfile(profile)) limits = RuntimeLoader.EffectiveM30Limits(limits);
        else if (IrProfile.IsM17(profile)) limits = RuntimeLoader.EffectiveM17Limits(limits);
        if ((IrProfile.IsM15(profile) || IrProfile.IsM16(profile) || IrProfile.IsM17(profile) || ResolvedLogicRuntime.ClockProfile(profile)) && (operation is "MultiplyFull" or "MultiplyNarrow" or "ShiftLeft" or "LogicalShiftRight" or "ArithmeticShiftRight"))
            return ApplyM15(operation, arguments, resultType, limits, cancellationToken);
        if (operation is "ShiftLeft" or "ShiftRight" or "LogicalShiftRight" or "ArithmeticShiftRight" or "RotateLeft" or "RotateRight")
            throw Invalid("UnsupportedShift", "Shifts/rotations are outside the native profile.");
        if (operation is "Negate" or "Multiply" or "Divide" or "Remainder" or "SaturatingAdd" or "GreaterThan" ||
            !IrProfile.IsM17(profile) && (operation is "Subtract" or "LessThan"))
            throw Invalid("UnsupportedArithmetic", "Arithmetic/ordering operation is outside the native profile.");
        if (!Enum.TryParse<IrOp>(operation, false, out var op) || !Enum.IsDefined(op) || operation != op.ToString() ||
            !profile.Operations.Contains(operation, StringComparer.Ordinal) || op is IrOp.Literal or IrOp.Read or IrOp.Q or IrOp.Local)
            throw Invalid("UnsupportedOperation", "Not an admitted context-free value operation.");
        var arity = op == IrOp.Mux ? 3 : op is IrOp.And or IrOp.Or or IrOp.Xor or IrOp.Add or IrOp.Subtract or
            IrOp.LessThan or IrOp.GreaterThanOrEqual or IrOp.Equal or IrOp.ExactEqual or IrOp.Concat ? 2 : 1;
        Same(arguments.Count == arity);
        if (resultType.Width < 1 && op is IrOp.ZeroExtend or IrOp.SignExtend or IrOp.Truncate)
            throw Invalid("InvalidResize", "Resize target must be positive.");
        Capacity(resultType, arguments, limits, cancellationToken);
        var a = arguments[0];
        var b = arity > 1 ? arguments[1] : null;
        switch (op)
        {
            case IrOp.Not:
                Same(resultType.Equals(a.Type));
                break;
            case IrOp.And: case IrOp.Or: case IrOp.Xor:
                Same(a.Type.Equals(b!.Type) && resultType.Equals(a.Type));
                break;
            case IrOp.Add: case IrOp.Subtract:
                Same(a.Type.Domain == IrDomain.Bits4 && a.Type.Equals(b!.Type) && resultType.Equals(a.Type));
                break;
            case IrOp.LessThan: case IrOp.GreaterThanOrEqual:
                Same(a.Type.Domain == IrDomain.Bits4 && a.Type.Equals(b!.Type) && resultType.Equals(IrType.Logic));
                break;
            case IrOp.Equal: case IrOp.ExactEqual:
                Same(a.Type.Domain != IrDomain.Predicate && a.Type.Equals(b!.Type) && resultType.Equals(IrType.Logic));
                break;
            case IrOp.Mux:
                if (!a.Type.Equals(IrType.Logic)) throw Invalid("InvalidSelect", "Mux select must be scalar Logic4.");
                Same(b!.Type.Domain != IrDomain.Predicate && b.Type.Equals(arguments[2].Type) && resultType.Equals(b.Type));
                break;
            case IrOp.Is0: case IrOp.Is1: case IrOp.IsX: case IrOp.IsZ:
                Same(a.Type.Equals(IrType.Logic) && resultType.Equals(IrType.Boolean));
                break;
            case IrOp.Slice:
                if (low < 0 || high < low || high >= a.Type.Width) throw Invalid("InvalidSlice", "Slice range is outside the value.");
                Same(a.Type.Domain == IrDomain.Bits4 && resultType.Domain == IrDomain.Bits4 && !resultType.Signed && resultType.Width == (long)high - low + 1);
                break;
            case IrOp.Concat:
                Same(a.Type.Domain == IrDomain.Bits4 && b!.Type.Domain == IrDomain.Bits4 && resultType.Domain == IrDomain.Bits4 &&
                    !resultType.Signed && resultType.Width == (long)a.Type.Width + b.Type.Width);
                break;
            case IrOp.ZeroExtend: case IrOp.SignExtend: case IrOp.Truncate:
                if (op == IrOp.SignExtend && !a.Type.Signed ||
                    (op == IrOp.Truncate ? resultType.Width >= a.Type.Width : resultType.Width <= a.Type.Width))
                    throw Invalid("InvalidResize", "Resize requires the admitted strict width/sign relation.");
                Same(a.Type.Domain == IrDomain.Bits4 && resultType.Domain == IrDomain.Bits4 && a.Type.Signed == resultType.Signed);
                break;
            case IrOp.AsSigned: case IrOp.AsUnsigned:
                Same(a.Type.Domain == IrDomain.Bits4 && resultType.Domain == IrDomain.Bits4 && resultType.Width == a.Type.Width && resultType.Signed == (op == IrOp.AsSigned));
                break;
        }
        RuntimeValue Result(string text) => new(resultType, text, limits, cancellationToken);
        if (op is IrOp.Is0 or IrOp.Is1 or IrOp.IsX or IrOp.IsZ)
        {
            var state = op == IrOp.Is0 ? '0' : op == IrOp.Is1 ? '1' : op == IrOp.IsX ? 'X' : 'Z';
            return Result(a.Bits[0] == state ? "1" : "0");
        }
        if (op == IrOp.ExactEqual) return Result(a.Bits == b!.Bits ? "1" : "0");
        if (op == IrOp.Equal)
        {
            bool unknown = false;
            for (int i = 0; i < a.Type.Width; i++)
            {
                if ((i & 255) == 0) CheckCancellation(cancellationToken);
                char x = a.Bits[i], y = b!.Bits[i];
                if (x is '0' or '1' && y is '0' or '1' && x != y) return Result("0");
                if (x is 'X' or 'Z' || y is 'X' or 'Z') unknown = true;
            }
            return Result(unknown ? "X" : "1");
        }
        if (op is IrOp.LessThan or IrOp.GreaterThanOrEqual)
        {
            int order = 0;
            for (int i = 0; i < a.Type.Width; i++)
            {
                if ((i & 255) == 0) CheckCancellation(cancellationToken);
                char left = a.Bits[i], right = b!.Bits[i];
                if (left is 'X' or 'Z' || right is 'X' or 'Z') return Result("X");
                if (order == 0 && left != right)
                    order = i == 0 && a.Type.Signed ? right - left : left - right;
            }
            return Result((op == IrOp.LessThan ? order < 0 : order >= 0) ? "1" : "0");
        }
        if (op is IrOp.AsSigned or IrOp.AsUnsigned) return Result(a.Bits);
        var output = new char[resultType.Width];
        bool carry = false;
        bool arithmeticUnknown = false;
        bool fromLeastSignificant = op is IrOp.Add or IrOp.Subtract;
        for (int position = 0; position < output.Length; position++)
        {
            if ((position & 255) == 0) CheckCancellation(cancellationToken);
            int i = fromLeastSignificant ? output.Length - 1 - position : position;
            switch (op)
            {
                case IrOp.Not: output[i] = a.Bits[i] == '0' ? '1' : a.Bits[i] == '1' ? '0' : 'X'; break;
                case IrOp.And: output[i] = a.Bits[i] == '0' || b!.Bits[i] == '0' ? '0' : a.Bits[i] == '1' && b.Bits[i] == '1' ? '1' : 'X'; break;
                case IrOp.Or: output[i] = a.Bits[i] == '1' || b!.Bits[i] == '1' ? '1' : a.Bits[i] == '0' && b.Bits[i] == '0' ? '0' : 'X'; break;
                case IrOp.Xor: output[i] = a.Bits[i] is '0' or '1' && b!.Bits[i] is '0' or '1' ? (a.Bits[i] == b.Bits[i] ? '0' : '1') : 'X'; break;
                case IrOp.Add:
                    if (a.Bits[i] is 'X' or 'Z' || b!.Bits[i] is 'X' or 'Z') arithmeticUnknown = true;
                    int sum = (a.Bits[i] == '1' ? 1 : 0) + (b!.Bits[i] == '1' ? 1 : 0) + (carry ? 1 : 0);
                    output[i] = (sum & 1) == 1 ? '1' : '0'; carry = sum >= 2;
                    break;
                case IrOp.Subtract:
                    if (a.Bits[i] is 'X' or 'Z' || b!.Bits[i] is 'X' or 'Z') arithmeticUnknown = true;
                    int difference = (a.Bits[i] == '1' ? 1 : 0) - (b!.Bits[i] == '1' ? 1 : 0) - (carry ? 1 : 0);
                    output[i] = (difference & 1) == 1 ? '1' : '0'; carry = difference < 0;
                    break;
                case IrOp.Mux:
                    char x = b!.Bits[i], y = arguments[2].Bits[i];
                    output[i] = a.Bits[0] == '1' ? x : a.Bits[0] == '0' ? y : x == y ? x : 'X'; break;
                case IrOp.Slice: output[i] = a.Bits[a.Type.Width - 1 - high + i]; break;
                case IrOp.Concat: output[i] = i < a.Type.Width ? a.Bits[i] : b!.Bits[i - a.Type.Width]; break;
                case IrOp.ZeroExtend: case IrOp.SignExtend:
                    int prefix = resultType.Width - a.Type.Width;
                    output[i] = i < prefix ? (op == IrOp.SignExtend ? a.Bits[0] : '0') : a.Bits[i - prefix]; break;
                case IrOp.Truncate: output[i] = a.Bits[a.Type.Width - resultType.Width + i]; break;
                default: throw Invalid("UnsupportedOperation", "Missing value implementation.");
            }
        }
        if (arithmeticUnknown) Array.Fill(output, 'X');
        CheckCancellation(cancellationToken);
        return Result(new string(output));
    }

    public static char BitAt(RuntimeValue value, int lsbIndex)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (lsbIndex < 0 || lsbIndex >= value.Type.Width) throw Invalid("InvalidSlice", "Bit index is outside the value.");
        return value.Bits[value.Type.Width - 1 - lsbIndex];
    }

    public static RuntimeValue FromInteger(IrType type, BigInteger number, RuntimeLimits? limits = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(type); limits ??= new RuntimeLimits();
        // Reserve numeric bounds/residues/byte packing as well as output construction.
        Capacity(type, [], limits, cancellationToken, constructionCopies: 8);
        var bound = BigInteger.One << (type.Signed ? type.Width - 1 : type.Width);
        if (type.Signed ? number < -bound || number >= bound : number.Sign < 0 || number >= bound)
            throw Invalid("InvalidLiteral", "Integer is outside the explicitly signed/unsigned literal range.");
        var pattern = number.Sign < 0 ? number + (BigInteger.One << type.Width) : number;
        var bytes = pattern.ToByteArray(isUnsigned: true, isBigEndian: false);
        var text = new char[type.Width];
        for (int i = 0; i < type.Width; i++)
        {
            if ((i & 255) == 0) CheckCancellation(cancellationToken);
            text[type.Width - 1 - i] = i / 8 < bytes.Length && (bytes[i / 8] & (1 << (i % 8))) != 0 ? '1' : '0';
        }
        return new RuntimeValue(type, new string(text), limits, cancellationToken);
    }

    public static BigInteger ToInteger(RuntimeValue value, RuntimeLimits? limits = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(value); limits ??= new RuntimeLimits();
        Capacity(value.Type, [value], limits, cancellationToken, constructionCopies: 8);
        var bytes = new byte[(value.Type.Width + 7) / 8];
        for (int i = 0; i < value.Type.Width; i++)
        {
            if ((i & 255) == 0) CheckCancellation(cancellationToken);
            char bit = BitAt(value, i);
            if (bit is 'X' or 'Z') throw Invalid("UnknownNumericValue", "X/Z value has no known integer conversion.");
            if (bit == '1') bytes[i / 8] |= (byte)(1 << (i % 8));
        }
        var result = new BigInteger(bytes, isUnsigned: true, isBigEndian: false);
        return value.Type.Signed && value.Bits[0] == '1' ? result - (BigInteger.One << value.Type.Width) : result;
    }
}
