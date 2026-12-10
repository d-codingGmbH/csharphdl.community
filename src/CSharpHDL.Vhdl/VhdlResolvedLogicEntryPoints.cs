using CSharpHDL.Model;

namespace CSharpHDL.Vhdl;

public sealed partial class VhdlAdmission
{
    /// <summary>Explicit M31 native admission; data records alone grant no source authority.</summary>
    public VerifiedVhdlModel AdmitM31(HardwareModel model, IReadOnlyDictionary<string, IrSourceFile> currentSources,
        VhdlDocument request, CancellationToken cancellationToken = default)
        => VhdlResolvedLogicBackend.Admit(model, currentSources, request, cancellationToken, VhdlExportEnvelope.M31);
    /// <summary>Explicit M32 serialization envelope over unchanged M31 native semantics.</summary>
    public VerifiedVhdlModel AdmitM32(HardwareModel model, IReadOnlyDictionary<string, IrSourceFile> currentSources,
        VhdlDocument request, CancellationToken cancellationToken = default)
        => VhdlResolvedLogicBackend.Admit(model, currentSources, request, cancellationToken, VhdlCompositionWire.Select(request));
}

public sealed partial class VhdlEmitter
{
    /// <summary>Pure selected M31 projection. No simulator or physical qualification is implied.</summary>
    public VhdlEmission EmitM31(VerifiedVhdlModel model, VhdlDocument request, CancellationToken cancellationToken = default)
        => VhdlResolvedLogicBackend.Emit(model, request, cancellationToken, VhdlExportEnvelope.M31);
    /// <summary>Pure M32-envelope projection with the shared M31 lowering.</summary>
    public VhdlEmission EmitM32(VerifiedVhdlModel model, VhdlDocument request, CancellationToken cancellationToken = default)
        => VhdlResolvedLogicBackend.Emit(model, request, cancellationToken, VhdlCompositionWire.Select(request));
}
