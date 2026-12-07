namespace CSharpHDL
{
    /// <summary>Explicit source intent. No default or implicit conversion policy.</summary>
    public enum BoundaryMode { Strict, Lossy }
    public static partial class Hw
    {
        public static class Boundary
        {
            public static Logic4 BinaryToLogic4(Logic2 value, string name, BoundaryMode mode) => throw new DescriptionOnlyException();
            public static Bits<W> BinaryToLogic4<W>(BinaryBits<W> value, string name, BoundaryMode mode) where W : struct, IWidth => throw new DescriptionOnlyException();
            public static StdLogic9 BinaryToStdLogic9(Logic2 value, string name, BoundaryMode mode) => throw new DescriptionOnlyException();
            public static StdLogicVector<W> BinaryToStdLogic9<W>(BinaryBits<W> value, string name, BoundaryMode mode) where W : struct, IWidth => throw new DescriptionOnlyException();
            public static Logic2 Logic4ToBinary(Logic4 value, string name, BoundaryMode mode) => throw new DescriptionOnlyException();
            public static Logic2 Logic4ToBinary(Logic4 value, string name, BoundaryMode mode, string xmap) => throw new DescriptionOnlyException();
            public static BinaryBits<W> Logic4ToBinary<W>(Bits<W> value, string name, BoundaryMode mode) where W : struct, IWidth => throw new DescriptionOnlyException();
            public static BinaryBits<W> Logic4ToBinary<W>(Bits<W> value, string name, BoundaryMode mode, string xmap) where W : struct, IWidth => throw new DescriptionOnlyException();
            public static StdLogic9 Logic4ToStdLogic9(Logic4 value, string name, BoundaryMode mode) => throw new DescriptionOnlyException();
            public static StdLogicVector<W> Logic4ToStdLogic9<W>(Bits<W> value, string name, BoundaryMode mode) where W : struct, IWidth => throw new DescriptionOnlyException();
            public static Logic2 StdLogic9ToBinary(StdLogic9 value, string name, BoundaryMode mode) => throw new DescriptionOnlyException();
            public static Logic2 StdLogic9ToBinary(StdLogic9 value, string name, BoundaryMode mode, string xmap) => throw new DescriptionOnlyException();
            public static BinaryBits<W> StdLogic9ToBinary<W>(StdLogicVector<W> value, string name, BoundaryMode mode) where W : struct, IWidth => throw new DescriptionOnlyException();
            public static BinaryBits<W> StdLogic9ToBinary<W>(StdLogicVector<W> value, string name, BoundaryMode mode, string xmap) where W : struct, IWidth => throw new DescriptionOnlyException();
            public static Logic4 StdLogic9ToLogic4(StdLogic9 value, string name, BoundaryMode mode) => throw new DescriptionOnlyException();
            public static Bits<W> StdLogic9ToLogic4<W>(StdLogicVector<W> value, string name, BoundaryMode mode) where W : struct, IWidth => throw new DescriptionOnlyException();
        }
    }
}
