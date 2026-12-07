using CSharpHDL;

namespace CSharpHDL.Examples;

[BitWidth(9)] public readonly struct W9 : IWidth { }
[BitWidth(2)] public readonly struct W2 : IWidth { }

[Module]
public partial class ExplicitWidths
{
    public Input<Bits<W8>> A;
    public Input<Bits<W8>> B;
    public Input<SignedBits<W8>> Signed;
    public Output<Bits<W9>> Carry;
    public Output<Bits<W129>> Wide;
    public Output<Bits<W129>> WideStates;
    public Output<SignedBits<W17>> Extended;
    public Output<Bits<W4>> States;

    [Combinational]
    public void Evaluate()
    {
        Hw.Drive(Carry, Hw.Add(Hw.To<W9>.ZeroExtend(Hw.Read(A)), Hw.To<W9>.ZeroExtend(Hw.Read(B))));
        Hw.Drive(Wide, Hw.To<W129>.ZeroExtend(Hw.U<W8>(255)));
        Hw.Drive(WideStates, Hw.Bits<W129>("X" +
            "00000000000000000000000000000000" +
            "00000000000000000000000000000000" +
            "00000000000000000000000000000000" +
            "0000000000000000000000000000000Z"));
        Hw.Drive(Extended, Hw.To<W17>.SignExtend(Hw.Read(Signed)));
        // MSB-first 1,Z,X,0; both bit patterns and explicit signedness are retained.
        Hw.Drive(States, Hw.To<W4>.Concat(Hw.SignedBits<W2>("1Z"), Hw.Bits<W2>("X0")));
    }
}
