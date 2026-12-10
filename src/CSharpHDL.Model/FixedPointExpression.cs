using System;

namespace CSharpHDL.Model
{
    public enum IrFixedRounding { Exact = 0, TowardZero = 1, NearestEven = 2 }
    public enum IrFixedOverflow { Wrap = 0, Saturate = 1 }

    /// <summary>Closed scale and narrowing metadata for a fixed-point expression.</summary>
    public sealed class IrFixedPoint
    {
        public IrFixedPoint(int sourceFraction, int resultFraction, IrFixedRounding rounding, IrFixedOverflow overflow)
        {
            SourceFraction = sourceFraction;
            ResultFraction = resultFraction;
            Rounding = rounding;
            Overflow = overflow;
        }

        public int SourceFraction { get; }
        public int ResultFraction { get; }
        public IrFixedRounding Rounding { get; }
        public IrFixedOverflow Overflow { get; }

        public static bool IsOperation(IrOp operation) => operation == IrOp.FixedAdd || operation == IrOp.FixedSubtract ||
            operation == IrOp.FixedMultiply || operation == IrOp.FixedConvert;
        public const int MaximumWidth = 512;
        public static bool IsWidth(int width) => width >= 2 && width <= MaximumWidth;
        public static bool IsFraction(int fraction, int width) => fraction >= 0 && fraction < width;

        public bool IsValid(IrOp operation, IrType source, IrType result, IrType second)
        {
            if (!IsOperation(operation) || source.Domain != IrDomain.Bits4 || result.Domain != IrDomain.Bits4 ||
                !IsWidth(source.Width) || !IsWidth(result.Width) || !IsFraction(SourceFraction, source.Width) ||
                !IsFraction(ResultFraction, result.Width) || !Enum.IsDefined(typeof(IrFixedOverflow), Overflow))
                return false;
            if (operation == IrOp.FixedConvert)
                return second == null && (Rounding == IrFixedRounding.TowardZero || Rounding == IrFixedRounding.NearestEven);
            if (!source.Equals(result) || !source.Equals(second) || SourceFraction != ResultFraction)
                return false;
            return operation == IrOp.FixedMultiply ?
                Rounding == IrFixedRounding.TowardZero || Rounding == IrFixedRounding.NearestEven :
                Rounding == IrFixedRounding.Exact;
        }

        public int IntermediateWidth(IrOp operation, int sourceWidth)
        {
            if (operation == IrOp.FixedMultiply) return checked(2 * sourceWidth);
            if (operation == IrOp.FixedConvert) return checked(sourceWidth + Math.Max(0, ResultFraction - SourceFraction) + 1);
            return checked(sourceWidth + 1);
        }

        public int FractionShift(IrOp operation) =>
            checked((operation == IrOp.FixedMultiply ? 2 * SourceFraction : SourceFraction) - ResultFraction);
    }
}
