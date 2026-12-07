using CSharpHDL;

namespace CSharpHDL.Runtime.Specimens;

// Explicit source-initialized variant for the frozen Q=5/t=10 phase witnesses.
// The ordinary Counter separately reaches Q=5 by reset plus five legal edges.
[Module]
public class PhaseCounter
{
    public Input<Logic4> Clock;
    public Input<Logic4> Reset;
    public Input<Logic4> Enable;
    [Initial("00000101")] public Register<Bits<W8>> Count;
    [Clocked(nameof(Clock))]
    public void Tick()
    {
        var oldQ = Hw.Q(Count);
        var incremented = Hw.Add(oldQ, Hw.U<W8>(1));
        var enabled = Hw.Mux(Hw.Read(Enable), incremented, oldQ);
        Hw.Next(Count, Hw.Mux(Hw.Read(Reset), Hw.U<W8>(0), enabled));
    }
}
