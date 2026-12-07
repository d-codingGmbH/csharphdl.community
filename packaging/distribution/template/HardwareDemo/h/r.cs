using CSharpHDL;
namespace R;

[Module]
public class Core
{
    public Input<Logic4> K, Rst, V, W, Take;
    public Input<Bits<W8>> A;
    public Input<Bits<global::R.B>> D;
    public Input<Bits<W4>> S;
    public Output<Logic4> Ready, Valid, Error, Tx, Pwm;
    public Output<Bits<global::R.B>> Q;

    [Instance, Connect("K","K"), Connect("Rst","Rst"), Connect("V","V"), Connect("W","W"),
        Connect("Take","Take"), Connect("A","A"), Connect("D","D"), Connect("S","S"),
        Connect("Ready","Ready"), Connect("Valid","Valid"), Connect("Error","Error"), Connect("Q","Q"),
        Connect("HardwareSet","G.HS"), Connect("Level","G.Lvl"), Connect("Active","G.Act"),
        Connect("Acq","G.Acq"), Connect("Tx","G.Txn"), Connect("Head","F.OutData"),
        Connect("HeadValid","F.OutValid"), Connect("CanPush","G.Can")]
    public Bank B;

    [Instance, Connect("K","K"), Connect("Rst","Rst"), Connect("V","V"), Connect("W","W"),
        Connect("A","A"), Connect("Ready","B.Ready"), Connect("Bp","B.Pop"), Connect("Bw","B.Push"),
        Connect("Bd","B.PushData"), Connect("Fault","B.Fault"), Connect("Ctrl","B.CV"), Connect("Sh","B.PV"),
        Connect("FReady","F.InReady"), Connect("FValid","F.OutValid"), Connect("Count","F.Count"),
        Connect("UReady","U.InReady"), Connect("Done","U.Done"), Connect("PA","P.Active")]
    public Glue G;

    [Instance, Connect("Clock","K"), Connect("Reset","Rst"), Connect("Flush","G.Z"), Connect("Abort","G.Z"),
        Connect("InValid","G.Fv"), Connect("InData","G.Fd"), Connect("OutReady","G.Fr")]
    public Chdl.Fifo<W8,D4> F;

    [Instance, Connect("Clock","K"), Connect("Reset","Rst"), Connect("InValid","G.Uv"),
        Connect("InData","F.OutData"), Connect("Tx","Tx")]
    public Chdl.UartTx<Cp> U;

    [Instance, Connect("Clock","K"), Connect("Reset","Rst"), Connect("Shadow","G.Ps"), Connect("PwmBit","Pwm")]
    public Chdl.Pwm256<W9> P;
}
