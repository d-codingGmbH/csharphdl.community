using System.Numerics;

namespace CSharpHDL.Runtime;

public readonly partial record struct RuntimeTime
{
    public static RuntimeTime Parse(string text, RuntimeLimits? limits = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text); limits ??= new RuntimeLimits();
        RuntimeValues.CheckCancellation(cancellationToken);
        if (text.Length > limits.MaxCanonicalChars || text.Length > limits.MaxWork)
            throw new RuntimeException(RuntimeFailure.ResourceLimit, "Time text exceeds its character/work budget.");
        if (text.Length == 0) throw Invalid("Time requires unsigned decimal integer digits.");
        UInt128 number = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if ((i & 255) == 0) RuntimeValues.CheckCancellation(cancellationToken);
            char c = text[i];
            if (c < '0' || c > '9') throw Invalid("Time requires unsigned decimal integer digits.");
            uint digit = (uint)(c - '0');
            if (number > (UInt128.MaxValue - digit) / 10) throw Invalid("Time overflows UInt128 femtoseconds.");
            number = number * 10 + digit;
        }
        RuntimeValues.CheckCancellation(cancellationToken);
        return new(number);
    }

    public static RuntimeTime FromUnits(UInt128 amount, UInt128 numerator) => FromUnits(amount, numerator, (UInt128)1);

    public static RuntimeTime FromUnits(UInt128 amount, UInt128 numerator, UInt128 denominator)
    {
        if (numerator == 0 || denominator == 0) throw Invalid("Unit factors must be positive integers.");
        // Inputs have at most 128 bits; this intermediate has at most 256, even when cancellation reduces it.
        var product = (BigInteger)amount * (BigInteger)numerator;
        var quotient = BigInteger.DivRem(product, (BigInteger)denominator, out var remainder);
        if (remainder != 0 || quotient > (BigInteger)UInt128.MaxValue) throw Invalid("Unit conversion must be exact and within UInt128 femtoseconds.");
        return new((UInt128)quotient);
    }

    public RuntimeTime Add(RuntimeTime duration)
    {
        if (duration.Femtoseconds > UInt128.MaxValue - Femtoseconds) throw Invalid("Time addition overflows UInt128 femtoseconds.");
        return new(Femtoseconds + duration.Femtoseconds);
    }

    private static RuntimeException Invalid(string message) => new(RuntimeFailure.InvalidTime, message);
}
