using CSharpHDL;

namespace CSharpHDL.Export.Specimens;

// Frozen description-only discriminator: shared clock, distinct per-instance enable.
// The accepted SharedClockPair remains a separate mandatory compatibility specimen.
[Module]
public class IndependentPair
{
    public Input<Logic4> Clock;
    public Input<Logic4> Reset;
    public Input<Logic4> EnableLeft;
    public Input<Logic4> EnableRight;
    [Instance("left"), Connect("Clock", nameof(Clock)), Connect("Reset", nameof(Reset)), Connect("Enable", nameof(EnableLeft))]
    public CSharpHDL.Examples.Counter Left;
    [Instance("right"), Connect("Clock", nameof(Clock)), Connect("Reset", nameof(Reset)), Connect("Enable", nameof(EnableRight))]
    public CSharpHDL.Examples.Counter Right;
}
