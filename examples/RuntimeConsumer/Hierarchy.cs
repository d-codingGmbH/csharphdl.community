using CSharpHDL;

namespace CSharpHDL.Runtime.Demo;

[Module]
public class Echo<W> where W : struct, IWidth
{
    public Input<Bits<W>> Data;
    public Output<Bits<W>> Y;
    [Combinational] public void Evaluate() => Hw.Drive(Y, Hw.Read(Data));
}

[Module]
public class WidthHierarchy
{
    public Input<Bits<W4>> A;
    public Input<Bits<W4>> Alternative;
    public Input<Bits<W8>> B;
    public Output<Bits<W4>> Y4;
    public Output<Bits<W8>> Y8;
    [Instance("narrow"), Connect("Data", nameof(A)), Connect("Y", nameof(Y4))] public Echo<W4> Narrow;
    [Instance("wide"), Connect("Data", nameof(B)), Connect("Y", nameof(Y8))] public Echo<W8> Wide;
}
