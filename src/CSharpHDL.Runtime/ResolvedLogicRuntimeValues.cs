using CSharpHDL.Model;

namespace CSharpHDL.Runtime;

public static partial class RuntimeValues
{
    // Native implementation constants, not loaded from the independent oracle.
    private const string ResolvedLogicAlphabet9 = "UX01ZWLH-";
    private const string ResolvedLogicResolution9 =
        "UUUUUUUUU" + "UXXXXXXXX" + "UX0X0000X" + "UXX11111X" + "UX01ZWLHX" + "UX01WWWWX" + "UX01LWLWX" + "UX01HWWHX" + "UXXXXXXXX";
    private const string ResolvedLogicAlphabet4 = "01XZ";
    private const string ResolvedLogicResolution4 = "0XX0" + "X1X1" + "XXXX" + "01XZ";

    /// <summary>Finite fixed-slot resolution, explicitly selected for M31. A
    /// released slot is a Z value and remains a member of the supplied catalog.</summary>
    public static RuntimeValue ResolveM31(IrType type, IReadOnlyList<RuntimeValue> drivers,
        RuntimeLimits? limits = null, CancellationToken cancellationToken = default)
        => ResolveFixed(type, drivers, ResolvedLogicModelMetadata.ReferenceSlotsPerNet, limits, cancellationToken);

    public static RuntimeValue ResolveM31Large(IrType type, IReadOnlyList<RuntimeValue> drivers,
        RuntimeLimits? limits = null, CancellationToken cancellationToken = default)
        => ResolveFixed(type, drivers, ResolvedLogicModelMetadata.LargeSlotsPerNet, limits, cancellationToken);

    internal static RuntimeValue ResolveM31Model(IrType type, IReadOnlyList<RuntimeValue> drivers,
        LoadedModel model, CancellationToken token)
        => model.Identity.HasLargeResolution ? ResolveM31Large(type, drivers, model.Limits, token)
            : ResolveM31(type, drivers, model.Limits, token);

    private static RuntimeValue ResolveFixed(IrType type, IReadOnlyList<RuntimeValue> drivers,
        int maxSlots, RuntimeLimits? limits, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(type); ArgumentNullException.ThrowIfNull(drivers);
        limits ??= RuntimeLimits.ForM31(); CheckCancellation(cancellationToken);
        if (type.Width is < 1 or > 8 || type.Signed || type.Domain is not (IrDomain.Logic4 or IrDomain.Bits4 or IrDomain.Binary2 or IrDomain.StdLogic9) || type.Domain == IrDomain.Logic4 && type.Width != 1)
            throw Invalid("InvalidResolutionType", "Resolved M31 values require exact unsigned widths1..8 and an admitted data domain.");
        if (drivers.Count > maxSlots) throw new RuntimeException(new RuntimeDiagnostic(RuntimeFailure.ResourceLimit, $"M31 resolved nets admit at most {maxSlots} fixed slots in the selected catalog.", code: "DriverLimit"));
        if (type.Width > limits.MaxWidth || (drivers.Count + 2L) * type.Width > limits.MaxStoredBits || (drivers.Count + 1L) * type.Width > limits.MaxWork)
            throw new RuntimeException(RuntimeFailure.ResourceLimit, "M31 resolution exceeds its exact finite value/work budget.");
        foreach (var driver in drivers)
        {
            CheckCancellation(cancellationToken);
            if (driver is null || !driver.Type.Equals(type)) throw new RuntimeException(RuntimeFailure.TypeMismatch, "Every fixed driver must match the exact net type.");
        }
        if (drivers.Count == 0)
        {
            if (type.Domain == IrDomain.Binary2) throw Invalid("EmptyBinaryDriverSet", "An empty Binary2 net has no representable result.");
            return RuntimeValue.CreateM31(type, new string('Z', type.Width), limits, cancellationToken);
        }
        if (drivers.Count == 1) return RuntimeValue.CreateM31(type, drivers[0].Bits, limits, cancellationToken);
        var result = new char[type.Width];
        for (int index = 0; index < type.Width; index++)
        {
            CheckCancellation(cancellationToken);
            if (type.Domain == IrDomain.Binary2)
            {
                char value = drivers[0].Bits[index];
                if (drivers.Any(driver => driver.Bits[index] != value))
                    throw Invalid("BinaryResolutionConflict", $"Binary2 fixed slots conflict at string index{index}, logical bit{type.Width - 1 - index}; the complete vector was rejected.");
                result[index] = value; continue;
            }
            string alphabet = type.Domain == IrDomain.StdLogic9 ? ResolvedLogicAlphabet9 : ResolvedLogicAlphabet4;
            var table = type.Domain == IrDomain.StdLogic9 ? ResolvedLogicResolution9 : ResolvedLogicResolution4;
            char folded = 'Z';
            foreach (var driver in drivers)
            {
                CheckCancellation(cancellationToken);
                folded = table[alphabet.Length * alphabet.IndexOf(folded) + alphabet.IndexOf(driver.Bits[index])];
            }
            result[index] = folded;
        }
        return RuntimeValue.CreateM31(type, new string(result), limits, cancellationToken);
    }
}

internal static class ResolvedLogicRuntime
{
    internal static bool ClockProfile(IrProfile profile) => IrProfile.IsM30(profile) || IrProfile.IsM31(profile);
    internal static RuntimeException Locate(RuntimeException error, LoadedModel model, IrStorage storage, IEnumerable<string>? owners = null, IEnumerable<IrSource>? sources = null)
    {
        var d = error.Diagnostic;
        return new(new RuntimeDiagnostic(d.Failure, d.Message, d.Time, d.Delta, d.Budget, owners ?? d.Processes,
            d.ChangedSignals, sources ?? new[] { storage.Source }, storage.Instance, d.Code, d.Findings,
            model.ModelId, storage.Id, d.Phase, d.BoundaryFailure));
    }
}
