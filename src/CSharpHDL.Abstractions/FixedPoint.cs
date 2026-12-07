namespace CSharpHDL
{
    public enum FixedPointOverflow { Wrap = 0, Saturate = 1 }
    public enum FixedPointRounding { TowardZero = 1, NearestEven = 2 }

    /// <summary>Bit-pattern operations for the explicit fixed-point hardware profile.</summary>
    public static class FixedPoint
    {
        public static Bits<W> Add<W>(Bits<W> left, Bits<W> right, int fraction, FixedPointOverflow overflow)
            where W : struct, IWidth => throw new DescriptionOnlyException();
        public static SignedBits<W> Add<W>(SignedBits<W> left, SignedBits<W> right, int fraction, FixedPointOverflow overflow)
            where W : struct, IWidth => throw new DescriptionOnlyException();
        public static Bits<W> Subtract<W>(Bits<W> left, Bits<W> right, int fraction, FixedPointOverflow overflow)
            where W : struct, IWidth => throw new DescriptionOnlyException();
        public static SignedBits<W> Subtract<W>(SignedBits<W> left, SignedBits<W> right, int fraction, FixedPointOverflow overflow)
            where W : struct, IWidth => throw new DescriptionOnlyException();
        public static Bits<W> Multiply<W>(Bits<W> left, Bits<W> right, int fraction, FixedPointRounding rounding, FixedPointOverflow overflow)
            where W : struct, IWidth => throw new DescriptionOnlyException();
        public static SignedBits<W> Multiply<W>(SignedBits<W> left, SignedBits<W> right, int fraction, FixedPointRounding rounding, FixedPointOverflow overflow)
            where W : struct, IWidth => throw new DescriptionOnlyException();

        public static Bits<Target> ConvertUnsigned<Target, Source>(Bits<Source> value, int sourceFraction, int targetFraction,
            FixedPointRounding rounding, FixedPointOverflow overflow)
            where Target : struct, IWidth where Source : struct, IWidth => throw new DescriptionOnlyException();
        public static Bits<Target> ConvertUnsigned<Target, Source>(SignedBits<Source> value, int sourceFraction, int targetFraction,
            FixedPointRounding rounding, FixedPointOverflow overflow)
            where Target : struct, IWidth where Source : struct, IWidth => throw new DescriptionOnlyException();
        public static SignedBits<Target> ConvertSigned<Target, Source>(Bits<Source> value, int sourceFraction, int targetFraction,
            FixedPointRounding rounding, FixedPointOverflow overflow)
            where Target : struct, IWidth where Source : struct, IWidth => throw new DescriptionOnlyException();
        public static SignedBits<Target> ConvertSigned<Target, Source>(SignedBits<Source> value, int sourceFraction, int targetFraction,
            FixedPointRounding rounding, FixedPointOverflow overflow)
            where Target : struct, IWidth where Source : struct, IWidth => throw new DescriptionOnlyException();
    }
}
