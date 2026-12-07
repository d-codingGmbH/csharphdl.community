using CSharpHDL;
namespace R;

[Module]
public class BoardTop
{
    public Input<Logic4> clk;
    public Output<Logic4> uart_tx, pwm;

    [Instance, Connect("K","clk"), Connect("Rst","M.R"), Connect("V","M.V"), Connect("W","M.W"),
        Connect("Take","M.Take"), Connect("A","M.A"), Connect("D","M.D"), Connect("S","M.S"),
        Connect("Tx","uart_tx"), Connect("Pwm","pwm")]
    public Core C;

    [Instance, Connect("K","clk"), Connect("Ready","C.Ready"), Connect("Valid","C.Valid"), Connect("Error","C.Error")]
    public Master M;
}

[Module]
public class Master
{
    public Input<Logic4> K, Ready, Valid, Error;
    public Output<Logic4> R, V, W, Take;
    public Output<Bits<W8>> A;
    public Output<Bits<B>> D;
    public Output<Bits<W4>> S;

    [InitialZero] public Register<Bits<W4>> z, p;
    [InitialZero] public Register<Bits<W9>> d;
    [Initial("0")] public Register<Logic4> w;
    public Signal<Logic4> b, l;

    [Combinational]
    public void C()
    {
        Hw.Drive(b, Hw.Not(Hw.Equal(Hw.Q(z), Hw.U<W4>(4))));
        Hw.Drive(l, Hw.Or(Hw.Equal(Hw.Q(p), Hw.U<W4>(4)), Hw.Equal(Hw.Q(p), Hw.U<W4>(8))));
        Hw.Drive(R, Hw.Read(b));
        Hw.Drive(Take, Logic4.One);
        Hw.Drive(V, Hw.And(Hw.Not(Hw.Read(b)), Hw.And(Hw.Not(Hw.Q(w)), Hw.Not(Hw.Read(l)))));
        Hw.Drive(W, Logic4.One); Hw.Drive(A, Hw.U<W8>(32)); Hw.Drive(D, Hw.U<B>(0)); Hw.Drive(S, Hw.U<W4>(1));
        if (Hw.Is1(Hw.Equal(Hw.Q(p), Hw.U<W4>(1))))
        { Hw.Drive(A,Hw.U<W8>(48)); Hw.Drive(D,Hw.U<B>(128)); Hw.Drive(S,Hw.U<W4>(3)); }
        else if (Hw.Is1(Hw.Equal(Hw.Q(p), Hw.U<W4>(2))))
        { Hw.Drive(A,Hw.U<W8>(48)); Hw.Drive(W,Logic4.Zero); Hw.Drive(S,Hw.U<W4>(0)); }
        else if (Hw.Is1(Hw.Equal(Hw.Q(p), Hw.U<W4>(3))))
        { Hw.Drive(D,Hw.U<B>(3)); }
        else if (Hw.Is1(Hw.Equal(Hw.Q(p), Hw.U<W4>(5))))
        { Hw.Drive(A,Hw.U<W8>(48)); Hw.Drive(D,Hw.U<B>(64)); Hw.Drive(S,Hw.U<W4>(3)); }
        else if (Hw.Is1(Hw.Equal(Hw.Q(p), Hw.U<W4>(6))))
        { Hw.Drive(A,Hw.U<W8>(36)); Hw.Drive(W,Logic4.Zero); Hw.Drive(S,Hw.U<W4>(0)); }
        else if (Hw.Is1(Hw.Equal(Hw.Q(p), Hw.U<W4>(7))))
        { Hw.Drive(A,Hw.U<W8>(36)); Hw.Drive(D,Hw.U<B>(7)); }
        else if (Hw.Is1(Hw.Equal(Hw.Q(p), Hw.U<W4>(9))))
        { Hw.Drive(A,Hw.U<W8>(48)); Hw.Drive(D,Hw.U<B>(192)); Hw.Drive(S,Hw.U<W4>(3)); }
        else if (Hw.Is1(Hw.Equal(Hw.Q(p), Hw.U<W4>(10))))
        { Hw.Drive(A,Hw.U<W8>(44)); Hw.Drive(W,Logic4.Zero); Hw.Drive(S,Hw.U<W4>(0)); }
        else if (Hw.Is1(Hw.Equal(Hw.Q(p), Hw.U<W4>(11))))
        { Hw.Drive(A,Hw.U<W8>(36)); Hw.Drive(D,Hw.U<B>(7)); }
    }

    [Clocked(nameof(K))]
    public void N()
    {
        Hw.Next(z, Hw.Mux(Hw.Read(b), Hw.Add(Hw.Q(z),Hw.U<W4>(1)),Hw.Q(z)));
        if (Hw.Is1(Hw.Read(b)))
        { Hw.Next(p,Hw.U<W4>(0)); Hw.Next(d,Hw.U<W9>(0)); Hw.Next(w,Logic4.Zero); }
        else if (Hw.Is1(Hw.Read(l)))
        {
            Hw.Next(w,Logic4.Zero);
            if (Hw.Is1(Hw.Equal(Hw.Q(d),Hw.U<W9>(511))))
            { Hw.Next(d,Hw.U<W9>(0)); Hw.Next(p,Hw.Add(Hw.Q(p),Hw.U<W4>(1))); }
            else { Hw.Next(d,Hw.Add(Hw.Q(d),Hw.U<W9>(1))); }
        }
        else if (Hw.Is1(Hw.Q(w)))
        {
            if (Hw.Is1(Hw.Read(Valid)))
            { Hw.Next(w,Logic4.Zero); Hw.Next(p,Hw.Mux(Hw.Equal(Hw.Q(p),Hw.U<W4>(11)),Hw.U<W4>(4),Hw.Add(Hw.Q(p),Hw.U<W4>(1)))); }
        }
        else if (Hw.Is1(Hw.Read(Ready))) { Hw.Next(w,Logic4.One); }
    }
}
