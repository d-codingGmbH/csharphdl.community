using CSharpHDL;

namespace CSharpHDL.Runtime.Specimens;

// Description data only. None of these methods is a CLR execution entry point.
[Module]
public class Constant
{
    public Output<Logic4> Y;
    [Combinational] public void Evaluate() => Hw.Drive(Y, Logic4.One);
}

[Module]
public class Feedback
{
    public Input<Logic4> Run;
    public Signal<Logic4> S;
    // Run=0 settles S to known zero without any signal initializer syntax.
    // A later Run=1 batch exposes genuine zero-time feedback; startup Run=1 stays X.
    [Combinational]
    public void Invert() => Hw.Drive(S, Hw.Mux(Hw.Read(Run), Hw.Not(Hw.Read(S)), Logic4.Zero));
}

[Module]
public class IntakeChain
{
    public Input<Logic4> Clock;
    public Input<Bits<W1>> Data;
    public Signal<Bits<W1>> A;
    public Signal<Bits<W1>> B;
    [Initial("0")] public Register<Bits<W1>> Q;
    [Combinational] public void First() => Hw.Drive(A, Hw.Read(Data));
    [Combinational] public void Second() => Hw.Drive(B, Hw.Read(A));
    [Clocked(nameof(Clock))] public void Capture() => Hw.Next(Q, Hw.Read(B));
}

[Module]
public class LocalPriority
{
    public Input<Logic4> Clock;
    public Input<Logic4> Gate;
    [Initial("00000101")] public Register<Bits<W8>> Q;
    [Clocked(nameof(Clock))]
    public void Tick()
    {
        var value = Hw.Q(Q);
        value = Hw.Add(value, Hw.U<W8>(1));
        Hw.Next(Q, Hw.U<W8>(1));
        if (Hw.Is1(Hw.Read(Gate))) Hw.Next(Q, value);
    }
}

[Module]
public class Hold
{
    public Input<Logic4> Clock;
    public Input<Logic4> Gate;
    [Initial("00000101")] public Register<Bits<W8>> Q;
    [Clocked(nameof(Clock))]
    public void Tick()
    {
        if (Hw.Is1(Hw.Read(Gate))) Hw.Next(Q, Hw.U<W8>(2));
    }
}

[Module]
public class ReadAfterNext
{
    public Input<Logic4> Clock;
    [Initial("00000101")] public Register<Bits<W8>> Q;
    [Clocked(nameof(Clock))]
    public void Tick()
    {
        Hw.Next(Q, Hw.Add(Hw.Q(Q), Hw.U<W8>(1)));
        Hw.Next(Q, Hw.Add(Hw.Q(Q), Hw.U<W8>(1)));
    }
}

[Module]
public class SharedClockPair
{
    public Input<Logic4> Clock;
    public Input<Logic4> Reset;
    public Input<Logic4> Enable;
    [Instance("left"), Connect("Clock", nameof(Clock)), Connect("Reset", nameof(Reset)), Connect("Enable", nameof(Enable))]
    public CSharpHDL.Examples.Counter Left;
    [Instance("right"), Connect("Clock", nameof(Clock)), Connect("Reset", nameof(Reset)), Connect("Enable", nameof(Enable))]
    public CSharpHDL.Examples.Counter Right;
}
