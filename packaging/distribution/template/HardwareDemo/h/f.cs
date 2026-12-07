using CSharpHDL;

namespace Chdl
{
    // Include this editable source in the consuming hardware compilation.
    [Module]
    [Stream("In", nameof(InData), nameof(InValid), nameof(InReady), StreamDirection.Sink,
        Clock = nameof(Clock), Reset = nameof(Reset))]
    [Stream("Out", nameof(OutData), nameof(OutValid), nameof(OutReady), StreamDirection.Source,
        Clock = nameof(Clock), Reset = nameof(Reset))]
    [FifoContract(nameof(m), "In", "Out", Flush = nameof(Flush), Abort = nameof(Abort))]
    public class Fifo<W, D> where W : struct, IWidth where D : struct, IMemoryDepth
    {
        public Input<Logic4> Clock, Reset, Flush, Abort, InValid, OutReady;
        public Input<Bits<W>> InData;
        public Output<Logic4> InReady, OutValid;
        public Output<Bits<W>> OutData;
        public Output<Bits<DepthCount<D>>> Count;

        [InitialZero] public Register<Bits<DepthCount<D>>> n;
        [InitialZero] public Register<Bits<DepthAddress<D>>> h, t;
        public Register<Bits<W>> q;
        public Signal<Logic4> c, p, o, r;
        public Signal<Bits<DepthAddress<D>>> a, b;

        [MemoryPorts(nameof(Clock), nameof(Reset), nameof(r), nameof(a), nameof(q),
            WriteEnable = nameof(p), WriteAddress = nameof(b), WriteData = nameof(InData),
            Collision = MemoryCollisionMode.WriteFirst)]
        public Ram<W, D> m;

        [Combinational]
        public void C()
        {
            Hw.Drive(c, Hw.Or(Hw.Read(Reset), Hw.Or(Hw.Read(Flush), Hw.Read(Abort))));
            Hw.Drive(OutValid, Hw.And(Hw.Not(Hw.Read(c)),
                Hw.Not(Hw.Equal(Hw.Q(n), Hw.U<DepthCount<D>>(0)))));
            Hw.Drive(o, Hw.And(Hw.Read(OutValid), Hw.Read(OutReady)));
            Hw.Drive(InReady, Hw.Mux(Hw.Equal(Hw.Q(n), Hw.MemoryCapacity<D>()),
                Hw.Read(o), Hw.Not(Hw.Read(c))));
            Hw.Drive(p, Hw.And(Hw.Read(InValid), Hw.Read(InReady)));
            // Appending rereads the same head; a last pop may change q only
            // when OutValid becomes0 (invalid data). Idle/stalled q holds.
            Hw.Drive(r, Hw.Or(Hw.Read(p), Hw.Read(o)));
            Hw.Drive(a, Hw.Mux(Hw.Read(o),
                Hw.Mux(Hw.Equal(Hw.Q(h), Hw.MemoryLastAddress<D>()),
                    Hw.U<DepthAddress<D>>(0), Hw.Add(Hw.Q(h), Hw.U<DepthAddress<D>>(1))), Hw.Q(h)));
            Hw.Drive(b, Hw.Q(t));
            Hw.Drive(OutData, Hw.Q(q));
            Hw.Drive(Count, Hw.Q(n));
        }

        [Clocked(nameof(Clock))]
        public void S()
        {
            Hw.Next(n, Hw.Mux(Hw.Read(c), Hw.U<DepthCount<D>>(0),
                Hw.Add(Hw.Add(Hw.Q(n), Hw.Mux(Hw.Read(p), Hw.U<DepthCount<D>>(1), Hw.U<DepthCount<D>>(0))),
                    Hw.Mux(Hw.Read(o), Hw.Not(Hw.U<DepthCount<D>>(0)), Hw.U<DepthCount<D>>(0)))));
            Hw.Next(h, Hw.Mux(Hw.Read(c), Hw.U<DepthAddress<D>>(0), Hw.Read(a)));
            Hw.Next(t, Hw.Mux(Hw.Read(c), Hw.U<DepthAddress<D>>(0),
                Hw.Mux(Hw.Read(p), Hw.Mux(Hw.Equal(Hw.Q(t), Hw.MemoryLastAddress<D>()),
                    Hw.U<DepthAddress<D>>(0), Hw.Add(Hw.Q(t), Hw.U<DepthAddress<D>>(1))), Hw.Q(t))));
        }
    }
}
