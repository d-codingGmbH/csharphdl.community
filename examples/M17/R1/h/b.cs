using CSharpHDL;
namespace R;

[BitWidth(32)] public readonly struct B : IWidth { }
[Module, RegisterBank("R1Reg32",nameof(K),nameof(Rst),RequestValid=nameof(V),RequestReady=nameof(Ready),
    RequestWrite=nameof(W),Address=nameof(A),WriteData=nameof(D),WriteStrobes=nameof(S),
    ResponseValid=nameof(Valid),ResponseReady=nameof(Take),ReadData=nameof(Q),Error=nameof(Error))]
public partial class Bank
{
    public Input<Logic4> K,Rst,V,W,Take;
    public Input<Bits<W8>> A;
    public Input<Bits<B>> D;
    public Input<Bits<W4>> S;
    public Output<Logic4> Ready,Valid,Error;
    public Output<Bits<B>> Q,CV,SV,PV;
    public Input<Bits<B>> HardwareSet,Level,Active,Acq,Tx;
    public Input<Bits<W8>> Head;
    public Input<Logic4> HeadValid,CanPush;
    public Output<Logic4> Pop,Push;
    public Output<Bits<W8>> PushData;

    [RegisterWord(0x20,RegisterAccess.ReadWrite,WriteMask=3u,Value=nameof(CV))] public RegisterWord<B> CONTROL;
    [RegisterWord(0x24,RegisterAccess.WriteOneToClear,WriteMask=7u,Value=nameof(SV),HardwareSet=nameof(HardwareSet))] public RegisterWord<B> STATUS;
    [RegisterWord(0x28,RegisterAccess.FifoData,WriteMask=255u,ReadData=nameof(Head),ReadValid=nameof(HeadValid),ReadPop=nameof(Pop),
        WriteReady=nameof(CanPush),WritePush=nameof(Push),WriteData=nameof(PushData))] public RegisterWord<B> DATA;
    [RegisterWord(0x2c,RegisterAccess.ReadOnly,WriteMask=0u,Value=nameof(Level))] public RegisterWord<B> LEVEL;
    [RegisterWord(0x30,RegisterAccess.ReadWrite,WriteMask=511u,Maximum=256u,Value=nameof(PV))] public RegisterWord<B> PWM_SHADOW;
    [RegisterWord(0x34,RegisterAccess.ReadOnly,WriteMask=0u,Value=nameof(Active))] public RegisterWord<B> PWM_ACTIVE;
    [RegisterWord(0x38,RegisterAccess.ReadOnly,WriteMask=0u,Value=nameof(Acq))] public RegisterWord<B> ACQ_COUNT;
    [RegisterWord(0x3c,RegisterAccess.ReadOnly,WriteMask=0u,Value=nameof(Tx))] public RegisterWord<B> TX_COUNT;
}
