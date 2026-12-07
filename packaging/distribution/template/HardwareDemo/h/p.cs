using CSharpHDL;

namespace Chdl
{
    [Module]
    public class Pwm256<W> where W : struct, IWidth
    {
        public Input<Logic4> Clock, Reset;
        public Input<Bits<W>> Shadow;
        public Output<Bits<W>> Active;
        public Output<Bits<W8>> Counter;
        public Output<Logic4> PwmBit;

        [Initial("11111111")] public Register<Bits<W8>> c;
        [InitialZero] public Register<Bits<W>> v;
        [Initial("0")] public Register<Logic4> x;
        public Signal<Bits<W8>> n;
        public Signal<Bits<W>> a, d;
        public Signal<Logic4> o;

        [Combinational]
        public void P()
        {
            Hw.Drive(Counter, Hw.Q(c));
            Hw.Drive(Active, Hw.Q(v));
            Hw.Drive(PwmBit, Hw.Q(x));
            Hw.Drive(n, Hw.Add(Hw.Q(c), Hw.U<W8>(1)));
            Hw.Drive(a, Hw.Mux(Hw.Equal(Hw.Read(n), Hw.U<W8>(0)), Hw.Read(Shadow), Hw.Q(v)));
            // Concat enforces W=9. For duty0..256 the difference is -256..255,
            // so its high bit is exactly nextCounter < nextActive.
            Hw.Drive(d, Hw.Add(Hw.To<W>.Concat(Hw.U<W1>(0), Hw.Read(n)),
                Hw.Add(Hw.Not(Hw.Read(a)), Hw.U<W>(1))));
            Hw.Drive(o, Hw.Equal(Hw.To<W1>.Slice(Hw.Read(d), 8, 8), Hw.U<W1>(1)));
        }

        [Clocked(nameof(Clock))]
        public void S()
        {
            Hw.Next(c, Hw.Mux(Hw.Read(Reset), Hw.U<W8>(255), Hw.Read(n)));
            Hw.Next(v, Hw.Mux(Hw.Read(Reset), Hw.U<W>(0), Hw.Read(a)));
            Hw.Next(x, Hw.Mux(Hw.Read(Reset), Logic4.Zero, Hw.Read(o)));
        }
    }
}
