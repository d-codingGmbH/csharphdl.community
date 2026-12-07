using System;

namespace CSharpHDL
{
    public readonly struct Logic2 : IHardwareValue
    {
        public static Logic2 operator &(Logic2 left, Logic2 right) => throw new DescriptionOnlyException();
        public static Logic2 operator |(Logic2 left, Logic2 right) => throw new DescriptionOnlyException();
        public static Logic2 operator ^(Logic2 left, Logic2 right) => throw new DescriptionOnlyException();
        public static Logic2 operator ~(Logic2 value) => throw new DescriptionOnlyException();

        public static Logic2 Zero => throw new DescriptionOnlyException();
        public static Logic2 One => throw new DescriptionOnlyException();
    }
    public readonly struct BinaryBits<W> : IHardwareValue where W : struct, IWidth
    {
        public static BinaryBits<W> operator &(BinaryBits<W> left, BinaryBits<W> right) => throw new DescriptionOnlyException();
        public static BinaryBits<W> operator |(BinaryBits<W> left, BinaryBits<W> right) => throw new DescriptionOnlyException();
        public static BinaryBits<W> operator ^(BinaryBits<W> left, BinaryBits<W> right) => throw new DescriptionOnlyException();
        public static BinaryBits<W> operator ~(BinaryBits<W> value) => throw new DescriptionOnlyException();
    }
    public readonly struct StdLogic9 : IHardwareValue
    {
        public static StdLogic9 operator &(StdLogic9 left, StdLogic9 right) => throw new DescriptionOnlyException();
        public static StdLogic9 operator |(StdLogic9 left, StdLogic9 right) => throw new DescriptionOnlyException();
        public static StdLogic9 operator ^(StdLogic9 left, StdLogic9 right) => throw new DescriptionOnlyException();
        public static StdLogic9 operator ~(StdLogic9 value) => throw new DescriptionOnlyException();

        public static StdLogic9 U => throw new DescriptionOnlyException();
        public static StdLogic9 X => throw new DescriptionOnlyException();
        public static StdLogic9 Zero => throw new DescriptionOnlyException();
        public static StdLogic9 One => throw new DescriptionOnlyException();
        public static StdLogic9 Z => throw new DescriptionOnlyException();
        public static StdLogic9 W => throw new DescriptionOnlyException();
        public static StdLogic9 L => throw new DescriptionOnlyException();
        public static StdLogic9 H => throw new DescriptionOnlyException();
        public static StdLogic9 Dash => throw new DescriptionOnlyException();
    }
    public readonly struct StdLogicVector<W> : IHardwareValue where W : struct, IWidth
    {
        public static StdLogicVector<W> operator &(StdLogicVector<W> left, StdLogicVector<W> right) => throw new DescriptionOnlyException();
        public static StdLogicVector<W> operator |(StdLogicVector<W> left, StdLogicVector<W> right) => throw new DescriptionOnlyException();
        public static StdLogicVector<W> operator ^(StdLogicVector<W> left, StdLogicVector<W> right) => throw new DescriptionOnlyException();
        public static StdLogicVector<W> operator ~(StdLogicVector<W> value) => throw new DescriptionOnlyException();
    }
    public readonly struct Resolved<T> where T : struct, IHardwareValue { }
    public readonly struct Driver<T> where T : struct, IHardwareValue { }
    [AttributeUsage(AttributeTargets.Field, Inherited = false)]
    public sealed class DriverForAttribute : Attribute
    {
        public DriverForAttribute(string net) { Net = net; }
        public string Net { get; }
    }
}
