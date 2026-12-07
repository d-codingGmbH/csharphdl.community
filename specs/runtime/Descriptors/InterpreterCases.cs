using CSharpHDL;

namespace CSharpHDL.Runtime.Specimens;

[BitWidth(16)] public readonly struct W16 : IWidth { }

// Supplementary description fixtures. Literal expectations are test-owned data.
[Module]
public class OperationCoverage
{
    public Input<Logic4> Select;
    public Input<Bits<W8>> A;
    public Input<Bits<W8>> B;
    public Input<SignedBits<W8>> Signed;
    public Output<Bits<W8>> NotY, AndY, OrY, XorY, AddY, MuxY, Truncated, Unsigned;
    public Output<Logic4> EqualY, ExactY;
    public Output<Bits<W4>> SliceY;
    public Output<Bits<W16>> Concatenated;
    public Output<Bits<W17>> Extended;
    public Output<SignedBits<W17>> SignExtended;
    public Output<SignedBits<W8>> Reinterpreted;
    public Output<Bits<W8>> BranchY;

    [Combinational]
    public void Evaluate()
    {
        var a = Hw.Read(A);
        var b = Hw.Read(B);
        Hw.Drive(NotY, Hw.Not(a));
        Hw.Drive(AndY, Hw.And(a, b));
        Hw.Drive(OrY, Hw.Or(a, b));
        Hw.Drive(XorY, Hw.Xor(a, b));
        Hw.Drive(AddY, Hw.Add(a, b));
        Hw.Drive(EqualY, Hw.Equal(a, b));
        Hw.Drive(ExactY, Hw.ExactEqual(a, b));
        Hw.Drive(MuxY, Hw.Mux(Hw.Read(Select), a, b));
        Hw.Drive(SliceY, Hw.To<W4>.Slice(a, 5, 2));
        Hw.Drive(Concatenated, Hw.To<W16>.Concat(a, b));
        Hw.Drive(Extended, Hw.To<W17>.ZeroExtend(a));
        Hw.Drive(SignExtended, Hw.To<W17>.SignExtend(Hw.Read(Signed)));
        Hw.Drive(Truncated, Hw.To<W8>.Truncate(Hw.To<W17>.ZeroExtend(a)));
        Hw.Drive(Reinterpreted, Hw.AsSigned(a));
        Hw.Drive(Unsigned, Hw.AsUnsigned(Hw.Read(Signed)));
        var selected = Hw.U<W8>(0);
        if (Hw.Is0(Hw.Read(Select))) selected = Hw.U<W8>(1);
        else if (Hw.Is1(Hw.Read(Select))) selected = Hw.U<W8>(2);
        else if (Hw.IsX(Hw.Read(Select))) selected = Hw.U<W8>(3);
        else if (Hw.IsZ(Hw.Read(Select))) selected = Hw.U<W8>(4);
        Hw.Drive(BranchY, selected);
    }
}

[Module]
public class BranchLocal
{
    public Input<Logic4> Clock;
    public Input<Logic4> Gate;
    [Initial("00000101")] public Register<Bits<W8>> Q;
    [Clocked(nameof(Clock))]
    public void Tick()
    {
        var value = Hw.Q(Q);
        if (Hw.Is1(Hw.Read(Gate)))
        {
            value = Hw.Add(value, Hw.U<W8>(1));
            if (Hw.Is1(Hw.Read(Gate))) value = Hw.Add(value, Hw.U<W8>(1));
        }
        else value = Hw.U<W8>(9);
        Hw.Next(Q, value);
    }
}
