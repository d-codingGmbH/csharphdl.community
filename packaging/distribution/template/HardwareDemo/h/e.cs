using CSharpHDL;
namespace R;
public partial class Bank
{
    public Output<Logic4> Fault;
    [Combinational] public void F()
        => Hw.Drive(Fault, Hw.Read(__chdl_m17_error_now));
}
