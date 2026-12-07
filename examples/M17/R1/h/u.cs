using CSharpHDL;

namespace Chdl
{
    // C is a source-declared MemoryDepth marker: 4 or 217 for the R1 profiles.
    [Module]
    public class UartTx<C> where C : struct, IMemoryDepth
    {
        public Input<Logic4> Clock, Reset, InValid;
        public Input<Bits<W8>> InData;
        public Output<Logic4> InReady, Busy, Done, Tx;

        [Initial("0")] public Register<Logic4> b;
        [Initial("1")] public Register<Logic4> x;
        [InitialZero] public Register<Bits<W8>> d;
        [InitialZero] public Register<Bits<W4>> s;
        [InitialZero] public Register<Bits<DepthAddress<C>>> t;
        public Signal<Logic4> a, e, f, k, v;

        [Combinational]
        public void P()
        {
            Hw.Drive(Busy, Hw.Q(b));
            Hw.Drive(Tx, Hw.Q(x));
            Hw.Drive(InReady, Hw.And(Hw.Not(Hw.Read(Reset)), Hw.Not(Hw.Q(b))));
            Hw.Drive(a, Hw.And(Hw.Read(InValid), Hw.Read(InReady)));
            Hw.Drive(e, Hw.Equal(Hw.Q(t), Hw.MemoryLastAddress<C>()));
            Hw.Drive(f, Hw.Equal(Hw.Q(s), Hw.U<W4>(9)));
            Hw.Drive(k, Hw.And(Hw.Q(b), Hw.Read(e)));
            // A parent samples Done on the edge completing the entire stop bit.
            Hw.Drive(Done, Hw.And(Hw.Not(Hw.Read(Reset)), Hw.And(Hw.Read(k), Hw.Read(f))));
            Hw.Drive(v, Hw.Mux(Hw.Or(Hw.Equal(Hw.Q(s), Hw.U<W4>(8)), Hw.Read(f)),
                Logic4.One, Hw.Equal(Hw.To<W1>.Slice(Hw.Q(d), 0, 0), Hw.U<W1>(1))));
        }

        [Clocked(nameof(Clock))]
        public void S()
        {
            Hw.Next(b, Hw.Mux(Hw.Read(Reset), Logic4.Zero,
                Hw.Mux(Hw.Read(a), Logic4.One, Hw.Mux(Hw.Read(Done), Logic4.Zero, Hw.Q(b)))));
            Hw.Next(x, Hw.Mux(Hw.Read(Reset), Logic4.One,
                Hw.Mux(Hw.Read(a), Logic4.Zero, Hw.Mux(Hw.Read(k), Hw.Read(v), Hw.Q(x)))));
            Hw.Next(d, Hw.Mux(Hw.Read(Reset), Hw.U<W8>(0),
                Hw.Mux(Hw.Read(a), Hw.Read(InData),
                    Hw.Mux(Hw.Read(k), Hw.LogicalShiftRight(Hw.Q(d), 1), Hw.Q(d)))));
            Hw.Next(s, Hw.Mux(Hw.Read(Reset), Hw.U<W4>(0),
                Hw.Mux(Hw.Read(a), Hw.U<W4>(0), Hw.Mux(Hw.Read(k),
                    Hw.Mux(Hw.Read(f), Hw.U<W4>(0), Hw.Add(Hw.Q(s), Hw.U<W4>(1))), Hw.Q(s)))));
            Hw.Next(t, Hw.Mux(Hw.Read(Reset), Hw.U<DepthAddress<C>>(0),
                Hw.Mux(Hw.Read(a), Hw.U<DepthAddress<C>>(0), Hw.Mux(Hw.Q(b),
                    Hw.Mux(Hw.Read(e), Hw.U<DepthAddress<C>>(0),
                        Hw.Add(Hw.Q(t), Hw.U<DepthAddress<C>>(1))), Hw.Q(t)))));
        }
    }
}
