using CSharpHDL.Model;

namespace CSharpHDL.Runtime;

/// <summary>Immutable exact typed 01XZ payload; no host numeric promotion or mutable storage.</summary>
public sealed partial class RuntimeValue : IEquatable<RuntimeValue>
{
    public RuntimeValue(IrType type, string bits, RuntimeLimits? limits = null, CancellationToken cancellationToken = default)
        : this(type, bits, limits, cancellationToken, false) { }

    /// <summary>Explicit schema6 value construction. Legacy constructors remain closed.</summary>
    public static RuntimeValue CreateM31(IrType type, string bits, RuntimeLimits? limits = null, CancellationToken cancellationToken = default)
        => new(type, bits, limits, cancellationToken, true);

    internal static RuntimeValue ForProfile(IrProfile profile, IrType type, string bits, RuntimeLimits limits, CancellationToken token)
        => IrProfile.IsM31(profile) ? CreateM31(type, bits, limits, token) : new(type, bits, limits, token);

    private RuntimeValue(IrType type, string bits, RuntimeLimits? limits, CancellationToken cancellationToken, bool m31)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(bits);
        limits ??= new RuntimeLimits();
        RuntimeValues.CheckCancellation(cancellationToken);
        if (!(ResolvedLogicTypes.IsLegacyType(type) || m31 && ResolvedLogicTypes.IsNewValue(type)))
            throw RuntimeValues.Invalid("InvalidWidth", "Invalid exact width/domain/signedness.");
        if (type.Width > limits.MaxWidth || type.Width > limits.MaxStoredBits || type.Width > limits.MaxWork)
            throw new RuntimeException(RuntimeFailure.ResourceLimit, "Value exceeds the configured bit budget.");
        if (bits.Length != type.Width) throw RuntimeValues.Invalid("InvalidLiteral", "Value must preserve its exact width.");
        for (int i = 0; i < bits.Length; i++)
        {
            if ((i & 255) == 0) RuntimeValues.CheckCancellation(cancellationToken);
            string alphabet = type.Domain == IrDomain.StdLogic9 ? "UX01ZWLH-" : type.Domain is IrDomain.Binary2 or IrDomain.Predicate ? "01" : "01XZ";
            if (alphabet.IndexOf(bits[i]) < 0)
                throw RuntimeValues.Invalid("InvalidLiteral", "Value contains a state outside its declared domain.");
        }
        Type = type;
        Bits = bits;
    }

    public IrType Type { get; }
    public string Bits { get; }
    public bool Equals(RuntimeValue? other) => other is not null && Type.Equals(other.Type) && Bits == other.Bits;
    public override bool Equals(object? other) => other is RuntimeValue value && Equals(value);
    public override int GetHashCode() => HashCode.Combine(Type, Bits);
    public override string ToString() => Bits;
}
