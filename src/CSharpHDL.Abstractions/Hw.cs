namespace CSharpHDL
{
    /// <summary>Recognized description intrinsics. No method evaluates hardware on the CLR.</summary>
    public static partial class Hw
    {
        public static T Read<T>(Input<T> port) where T : struct, IHardwareValue => throw new DescriptionOnlyException();
        public static T Read<T>(Output<T> port) where T : struct, IHardwareValue => throw new DescriptionOnlyException();
        public static T Read<T>(Signal<T> signal) where T : struct, IHardwareValue => throw new DescriptionOnlyException();
        public static T Read<T>(Resolved<T> net) where T : struct, IHardwareValue => throw new DescriptionOnlyException();
        public static T Q<T>(Register<T> register) where T : struct, IHardwareValue => throw new DescriptionOnlyException();
        public static void Next<T>(Register<T> register, T value) where T : struct, IHardwareValue => throw new DescriptionOnlyException();
        public static void Drive<T>(Signal<T> signal, T value) where T : struct, IHardwareValue => throw new DescriptionOnlyException();
        public static void Drive<T>(Output<T> port, T value) where T : struct, IHardwareValue => throw new DescriptionOnlyException();
        public static void Drive<T>(Driver<T> driver, T value) where T : struct, IHardwareValue => throw new DescriptionOnlyException();
        public static void Release<T>(Driver<T> driver) where T : struct, IHardwareValue => throw new DescriptionOnlyException();

        public static Bits<W> U<W>(ulong value) where W : struct, IWidth => throw new DescriptionOnlyException();
        public static SignedBits<W> S<W>(long value) where W : struct, IWidth => throw new DescriptionOnlyException();
        public static Bits<W> Bits<W>(string msbFirst) where W : struct, IWidth => throw new DescriptionOnlyException();
        public static SignedBits<W> SignedBits<W>(string msbFirst) where W : struct, IWidth => throw new DescriptionOnlyException();
        public static BinaryBits<W> BinaryBits<W>(string msbFirst) where W : struct, IWidth => throw new DescriptionOnlyException();
        public static StdLogicVector<W> StdLogicVector<W>(string msbFirst) where W : struct, IWidth => throw new DescriptionOnlyException();
        public static EnumBits<E> Enum<E>(E member) where E : struct, System.Enum => throw new DescriptionOnlyException();

        // M16-only source-bound literals; no CLR depth or memory evaluation.
        public static Bits<DepthCount<D>> MemoryCapacity<D>() where D : struct, IMemoryDepth => throw new DescriptionOnlyException();
        public static Bits<DepthAddress<D>> MemoryLastAddress<D>() where D : struct, IMemoryDepth => throw new DescriptionOnlyException();

        public static T Not<T>(T value) where T : struct, IHardwareValue => throw new DescriptionOnlyException();
        public static T And<T>(T a, T b) where T : struct, IHardwareValue => throw new DescriptionOnlyException();
        public static T Or<T>(T a, T b) where T : struct, IHardwareValue => throw new DescriptionOnlyException();
        public static T Xor<T>(T a, T b) where T : struct, IHardwareValue => throw new DescriptionOnlyException();
        public static Bits<W> Add<W>(Bits<W> a, Bits<W> b) where W : struct, IWidth => throw new DescriptionOnlyException();
        public static SignedBits<W> Add<W>(SignedBits<W> a, SignedBits<W> b) where W : struct, IWidth => throw new DescriptionOnlyException();
        public static Bits<W> Subtract<W>(Bits<W> a, Bits<W> b) where W : struct, IWidth => throw new DescriptionOnlyException();
        public static SignedBits<W> Subtract<W>(SignedBits<W> a, SignedBits<W> b) where W : struct, IWidth => throw new DescriptionOnlyException();
        public static Logic4 UnsignedLessThan<W>(Bits<W> a, Bits<W> b) where W : struct, IWidth => throw new DescriptionOnlyException();
        public static Logic4 UnsignedGreaterThanOrEqual<W>(Bits<W> a, Bits<W> b) where W : struct, IWidth => throw new DescriptionOnlyException();
        public static Logic4 SignedLessThan<W>(SignedBits<W> a, SignedBits<W> b) where W : struct, IWidth => throw new DescriptionOnlyException();
        public static Logic4 SignedGreaterThanOrEqual<W>(SignedBits<W> a, SignedBits<W> b) where W : struct, IWidth => throw new DescriptionOnlyException();
        public static Logic4 Equal<T>(T a, T b) where T : struct, IHardwareValue => throw new DescriptionOnlyException();
        public static Logic4 ExactEqual<T>(T a, T b) where T : struct, IHardwareValue => throw new DescriptionOnlyException();
        public static T Mux<T>(Logic4 select, T whenOne, T whenZero) where T : struct, IHardwareValue => throw new DescriptionOnlyException();

        // These are the only hardware-to-C# control predicates; all four states are explicit.
        public static bool Is0(Logic4 value) => throw new DescriptionOnlyException();
        public static bool Is1(Logic4 value) => throw new DescriptionOnlyException();
        public static bool IsX(Logic4 value) => throw new DescriptionOnlyException();
        public static bool IsZ(Logic4 value) => throw new DescriptionOnlyException();

        public static SignedBits<W> AsSigned<W>(Bits<W> value) where W : struct, IWidth => throw new DescriptionOnlyException();
        public static Bits<W> AsUnsigned<W>(SignedBits<W> value) where W : struct, IWidth => throw new DescriptionOnlyException();

        // M15-only description intrinsics. Constant counts are checked by the frontend, never executed here.
        public static Bits<W> ShiftLeft<W, C>(Bits<W> value, Bits<C> count) where W : struct, IWidth where C : struct, IWidth => throw new DescriptionOnlyException();
        public static SignedBits<W> ShiftLeft<W, C>(SignedBits<W> value, Bits<C> count) where W : struct, IWidth where C : struct, IWidth => throw new DescriptionOnlyException();
        public static Bits<W> ShiftLeft<W>(Bits<W> value, int count) where W : struct, IWidth => throw new DescriptionOnlyException();
        public static SignedBits<W> ShiftLeft<W>(SignedBits<W> value, int count) where W : struct, IWidth => throw new DescriptionOnlyException();
        public static Bits<W> LogicalShiftRight<W, C>(Bits<W> value, Bits<C> count) where W : struct, IWidth where C : struct, IWidth => throw new DescriptionOnlyException();
        public static SignedBits<W> LogicalShiftRight<W, C>(SignedBits<W> value, Bits<C> count) where W : struct, IWidth where C : struct, IWidth => throw new DescriptionOnlyException();
        public static Bits<W> LogicalShiftRight<W>(Bits<W> value, int count) where W : struct, IWidth => throw new DescriptionOnlyException();
        public static SignedBits<W> LogicalShiftRight<W>(SignedBits<W> value, int count) where W : struct, IWidth => throw new DescriptionOnlyException();
        public static SignedBits<W> ArithmeticShiftRight<W, C>(SignedBits<W> value, Bits<C> count) where W : struct, IWidth where C : struct, IWidth => throw new DescriptionOnlyException();
        public static SignedBits<W> ArithmeticShiftRight<W>(SignedBits<W> value, int count) where W : struct, IWidth => throw new DescriptionOnlyException();

        /// <summary>Explicit result width; the frontend also checks slice/concat/resize relations.</summary>
        public static class To<Target> where Target : struct, IWidth
        {
            public static Bits<Target> MultiplyFull<A, B>(Bits<A> a, Bits<B> b) where A : struct, IWidth where B : struct, IWidth => throw new DescriptionOnlyException();
            public static SignedBits<Target> MultiplyFull<A, B>(SignedBits<A> a, SignedBits<B> b) where A : struct, IWidth where B : struct, IWidth => throw new DescriptionOnlyException();
            public static Bits<Target> MultiplyNarrow<A, B>(Bits<A> a, Bits<B> b) where A : struct, IWidth where B : struct, IWidth => throw new DescriptionOnlyException();
            public static SignedBits<Target> MultiplyNarrow<A, B>(SignedBits<A> a, SignedBits<B> b) where A : struct, IWidth where B : struct, IWidth => throw new DescriptionOnlyException();
            public static Bits<Target> ZeroExtend<Source>(Bits<Source> value) where Source : struct, IWidth => throw new DescriptionOnlyException();
            public static SignedBits<Target> ZeroExtend<Source>(SignedBits<Source> value) where Source : struct, IWidth => throw new DescriptionOnlyException();
            public static SignedBits<Target> SignExtend<Source>(SignedBits<Source> value) where Source : struct, IWidth => throw new DescriptionOnlyException();
            public static Bits<Target> Truncate<Source>(Bits<Source> value) where Source : struct, IWidth => throw new DescriptionOnlyException();
            public static SignedBits<Target> Truncate<Source>(SignedBits<Source> value) where Source : struct, IWidth => throw new DescriptionOnlyException();
            public static Bits<Target> Slice<Source>(Bits<Source> value, int high, int low) where Source : struct, IWidth => throw new DescriptionOnlyException();
            public static Bits<Target> Slice<Source>(SignedBits<Source> value, int high, int low) where Source : struct, IWidth => throw new DescriptionOnlyException();
            public static Bits<Target> Concat<A, B>(Bits<A> high, Bits<B> low) where A : struct, IWidth where B : struct, IWidth => throw new DescriptionOnlyException();
            public static Bits<Target> Concat<A, B>(SignedBits<A> high, Bits<B> low) where A : struct, IWidth where B : struct, IWidth => throw new DescriptionOnlyException();
            public static Bits<Target> Concat<A, B>(Bits<A> high, SignedBits<B> low) where A : struct, IWidth where B : struct, IWidth => throw new DescriptionOnlyException();
            public static Bits<Target> Concat<A, B>(SignedBits<A> high, SignedBits<B> low) where A : struct, IWidth where B : struct, IWidth => throw new DescriptionOnlyException();
        }
    }
}
