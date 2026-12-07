using CSharpHDL;
namespace R;

// Compile with the original M17 R1 h/*.cs except h/c.cs and h/t.cs, and the M24 CPB4
// CoreCycles.cs.txt source. This file adds wiring, not a replacement R1 model.
[Module]
public class UartInvestigation
{
    public Input<Logic4> K, Rst, V, W, Take;
    public Input<Bits<W8>> A;
    public Input<Bits<global::R.B>> D;
    public Input<Bits<W4>> S;
    public Output<Logic4> Ready, Valid, Error, Tx, Pwm;
    public Output<Bits<global::R.B>> Q;

    public Input<Logic4> WitnessValid;
    public Input<Bits<W8>> WitnessData;
    public Output<Logic4> WitnessReady, WitnessBusy, WitnessDone, WitnessTx;

    [Instance, Connect("K", "K"), Connect("Rst", "Rst"), Connect("V", "V"), Connect("W", "W"),
        Connect("Take", "Take"), Connect("A", "A"), Connect("D", "D"), Connect("S", "S"),
        Connect("Ready", "Ready"), Connect("Valid", "Valid"), Connect("Error", "Error"),
        Connect("Tx", "Tx"), Connect("Pwm", "Pwm"), Connect("Q", "Q")]
    public global::R.Core Core;

    [Instance, Connect("Clock", "K"), Connect("Reset", "Rst"),
        Connect("InValid", "WitnessValid"), Connect("InData", "WitnessData"),
        Connect("InReady", "WitnessReady"), Connect("Busy", "WitnessBusy"),
        Connect("Done", "WitnessDone"), Connect("Tx", "WitnessTx")]
    public global::Chdl.UartTx<global::R.Cp> Witness;

    // Frozen assertion m25.r1.core-u-start-is-low: at 3 fs, Settled, top/Core/U.Tx == 0.
    // Deliberate failure: Core has no request; only Witness accepts the 0x5A byte.
    // Frozen companion m25.r1.witness-start-is-low: at 3 fs, Settled, top/Witness.Tx == 0.
}
