using CSharpHDL;

namespace CSharpHDL.Examples;

[Module]
public partial class Counter
{
    public Input<Logic4> Clock;
    public Input<Logic4> Reset;
    public Input<Logic4> Enable;
    // No Initial metadata: old Q starts at XXXXXXXX in m01-v1.
    public Register<Bits<W8>> Count;

    [Clocked(nameof(Clock))]
    public void Tick()
    {
        var oldQ = Hw.Q(Count);
        var incremented = Hw.Add(oldQ, Hw.U<W8>(1));
        var enabled = Hw.Mux(Hw.Read(Enable), incremented, oldQ);
        Hw.Next(Count, Hw.Mux(Hw.Read(Reset), Hw.U<W8>(0), enabled));
    }
}

[Module]
public partial class Swap
{
    public Input<Logic4> Clock;
    [Initial("0011")] public Register<Bits<W4>> A;
    [Initial("0111")] public Register<Bits<W4>> B;

    [Clocked(nameof(Clock))]
    public void Tick()
    {
        // Both Q reads refer to the same pre-commit snapshot, even after Next(A,...).
        Hw.Next(A, Hw.Q(B));
        Hw.Next(B, Hw.Q(A));
    }
}

[Module]
public partial class UnknownMux
{
    public Input<Logic4> Select;
    public Input<Bits<W4>> A;
    public Input<Bits<W4>> B;
    public Output<Bits<W4>> Y;

    [Combinational]
    public void Evaluate() => Hw.Drive(Y, Hw.Mux(Hw.Read(Select), Hw.Read(A), Hw.Read(B)));
}

[Module]
public partial class Chain
{
    public Signal<Bits<W1>> A;
    public Signal<Bits<W1>> B;
    public Output<Bits<W1>> C;

    [Combinational] public void First() => Hw.Drive(A, Hw.U<W1>(1));
    [Combinational] public void Second() => Hw.Drive(B, Hw.Read(A));
    [Combinational] public void Third() => Hw.Drive(C, Hw.Read(B));
}
