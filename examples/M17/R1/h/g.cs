using CSharpHDL;
namespace R;

[Module]
public class Glue
{
    public Input<Logic4> K, Rst, V, W, Ready, Bp, Bw, Fault, FReady, FValid, UReady, Done;
    public Input<Bits<W8>> A, Bd;
    public Input<Bits<B>> Ctrl, Sh;
    public Input<Bits<DepthCount<D4>>> Count;
    public Input<Bits<W9>> PA;
    public Output<Logic4> Z, Can, Fr, Fv, Uv;
    public Output<Bits<W8>> Fd;
    public Output<Bits<B>> HS, Lvl, Act, Acq, Txn;
    public Output<Bits<W9>> Ps;

    [InitialZero] public Register<Bits<W8>> a;
    [InitialZero] public Register<Bits<B>> t;
    public Signal<Logic4> c, e, br, ug, aq;

    [Combinational]
    public void C()
    {
        Hw.Drive(Z, Logic4.Zero);
        Hw.Drive(c, Hw.Equal(Hw.And(Hw.Read(Ctrl), Hw.U<B>(1)), Hw.U<B>(1)));
        Hw.Drive(e, Hw.Equal(Hw.And(Hw.Read(Ctrl), Hw.U<B>(2)), Hw.U<B>(2)));
        // Accepted read intent only arbitrates. The generated Pop/Push outputs
        // remain the actual FIFO side effects; Can never feeds itself back.
        Hw.Drive(br, Hw.And(Hw.And(Hw.Read(Ready), Hw.Read(V)),
            Hw.And(Hw.Not(Hw.Read(W)), Hw.And(Hw.Equal(Hw.Read(A), Hw.U<W8>(40)), Hw.Read(FValid)))));
        Hw.Drive(Uv, Hw.And(Hw.And(Hw.Read(e), Hw.Read(FValid)), Hw.Not(Hw.Read(br))));
        Hw.Drive(ug, Hw.And(Hw.Read(Uv), Hw.Read(UReady)));
        Hw.Drive(Can, Hw.Or(Hw.Not(Hw.Equal(Hw.Read(Count), Hw.U<DepthCount<D4>>(4))), Hw.Read(ug)));
        Hw.Drive(Fr, Hw.Or(Hw.Read(Bp), Hw.Read(ug)));
        Hw.Drive(Fv, Hw.Or(Hw.Read(Bw), Hw.Read(c)));
        Hw.Drive(Fd, Hw.Mux(Hw.Read(Bw), Hw.Read(Bd), Hw.Q(a)));
        Hw.Drive(aq, Hw.And(Hw.Read(c), Hw.And(Hw.Not(Hw.Read(Bw)), Hw.Read(FReady))));
        Hw.Drive(HS, Hw.Or(Hw.Mux(Hw.And(Hw.Read(c), Hw.Not(Hw.Read(aq))), Hw.U<B>(1), Hw.U<B>(0)),
            Hw.Or(Hw.Mux(Hw.Read(Done), Hw.U<B>(2), Hw.U<B>(0)), Hw.Mux(Hw.Read(Fault), Hw.U<B>(4), Hw.U<B>(0)))));
        Hw.Drive(Lvl, Hw.To<B>.ZeroExtend(Hw.Read(Count)));
        Hw.Drive(Act, Hw.To<B>.ZeroExtend(Hw.Read(PA)));
        Hw.Drive(Acq, Hw.To<B>.ZeroExtend(Hw.Q(a)));
        Hw.Drive(Txn, Hw.Q(t));
        Hw.Drive(Ps, Hw.To<W9>.Slice(Hw.Read(Sh), 8, 0));
    }

    [Clocked(nameof(K))]
    public void S()
    {
        Hw.Next(a, Hw.Mux(Hw.Read(Rst), Hw.U<W8>(0),
            Hw.Add(Hw.Q(a), Hw.Mux(Hw.Read(aq), Hw.U<W8>(1), Hw.U<W8>(0)))));
        Hw.Next(t, Hw.Mux(Hw.Read(Rst), Hw.U<B>(0),
            Hw.Add(Hw.Q(t), Hw.Mux(Hw.Read(Done), Hw.U<B>(1), Hw.U<B>(0)))));
    }
}
