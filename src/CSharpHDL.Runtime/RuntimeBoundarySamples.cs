using System.Collections.ObjectModel;
using CSharpHDL.Model;

namespace CSharpHDL.Runtime;

internal readonly record struct RuntimeEvaluationStamp(RuntimeTime Time, int Delta, RuntimePhase Phase, int ObservationOrdinal);

public sealed class RuntimeBoundaryDriverSample
{
    internal RuntimeBoundaryDriverSample(string storageId, RuntimeValue value) { StorageId = storageId; Value = value; }
    public string StorageId { get; }
    public RuntimeValue Value { get; }
}

public sealed class RuntimeBoundaryNetSample
{
    internal RuntimeBoundaryNetSample(string storageId, RuntimeValue resolved, IEnumerable<RuntimeBoundaryDriverSample> drivers)
    { StorageId = storageId; ResolvedValue = resolved; Drivers = Array.AsReadOnly(drivers.ToArray()); }
    public string StorageId { get; }
    public RuntimeValue ResolvedValue { get; }
    public IrType Type => ResolvedValue.Type;
    public IReadOnlyList<RuntimeBoundaryDriverSample> Drivers { get; }
}

internal sealed class RuntimeBoundaryContext
{
    private RuntimeBoundaryContext(IEnumerable<RuntimeBoundaryNetSample> nets)
    {
        Nets = Array.AsReadOnly(nets.ToArray());
        StoredBits = Nets.Sum(net => (long)net.ResolvedValue.Type.Width + net.Drivers.Sum(driver => (long)driver.Value.Type.Width));
        Records = Nets.Count + Nets.Sum(net => net.Drivers.Count);
    }
    internal IReadOnlyList<RuntimeBoundaryNetSample> Nets { get; }
    internal long StoredBits { get; }
    internal int Records { get; }
    internal static RuntimeBoundaryContext Capture(LoadedModel model, IReadOnlyDictionary<string, RuntimeValue> values, RuntimeWork work, CancellationToken token)
    {
        var nets = new List<RuntimeBoundaryNetSample>();
        foreach (var net in model.Model.ResolutionMetadata.Nets.OrderBy(net => net.StorageId, StringComparer.Ordinal))
        {
            work.Charge(net.StorageId.Length + net.DriverIds.Count + 1L, token);
            var resolved = values[model.Bindings[net.StorageId].CanonicalId];
            var drivers = new List<RuntimeBoundaryDriverSample>();
            foreach (string id in net.DriverIds)
            {
                var value = values[model.Bindings[id].CanonicalId]; work.Charge(id.Length + value.Type.Width, token);
                drivers.Add(new(id, value));
            }
            work.Charge(resolved.Type.Width, token); nets.Add(new(net.StorageId, resolved, drivers));
        }
        return new(nets);
    }
}

/// <summary>The last committed source evaluation, not a conversion inferred
/// from the current frame's raw storage. Rejected attempts occur only in diagnostics.</summary>
public sealed class RuntimeBoundarySample
{
    internal RuntimeBoundarySample(LoadedModel model, IrExpression expression, ResolvedLogicBoundary binding, RuntimeEvaluationStamp stamp, IrProcessKind processKind,
        ResolvedLogicConversionResult result, RuntimeBoundaryContext context)
    {
        if (stamp.Delta < 0 || stamp.ObservationOrdinal < 0 || stamp.Phase is not (RuntimePhase.IntakeSettle or RuntimePhase.Propagate or RuntimePhase.Evaluate))
            throw new RuntimeException(RuntimeFailure.InvalidPhase, "Boundary evaluation requires an owned native evaluation stamp.");
        ModelId = model.ModelId; ContentHash = model.ContentHash; Name = binding.Name; ExpressionId = expression.Id;
        ProcessId = expression.Process; Instance = expression.Instance; Source = expression.Source;
        BoundaryId = IrIdentity.Element("boundary", Instance, Name);
        EvaluationTime = stamp.Time; EvaluationDelta = stamp.Delta; EvaluationPhase = stamp.Phase;
        EvaluationObservationOrdinal = stamp.ObservationOrdinal;
        EvaluationRole = processKind == IrProcessKind.Clocked ? "Clocked"
            : model.BoundaryDriverOwners.Contains(ProcessId) ? "Driver" : "Sink";
        Result = result; Context = context; SharesContext = model.Identity.HasLargeResolution;
    }
    public string BoundaryId { get; }
    public string Name { get; }
    public string ExpressionId { get; }
    public string ProcessId { get; }
    public string Instance { get; }
    public IrSource Source { get; }
    public string ModelId { get; }
    public string ContentHash { get; }
    public RuntimeTime EvaluationTime { get; }
    public int EvaluationDelta { get; }
    public RuntimePhase EvaluationPhase { get; }
    public int EvaluationObservationOrdinal { get; }
    public string EvaluationRole { get; }
    public string EvaluationState => Result.IsSuccess ? "LastCommittedEvaluation" : "RejectedAttempt_NotCommitted";
    public ResolvedLogicConversionResult Result { get; }
    public string ResolutionContextScope => "FullResolvedCatalogSnapshot_NotDependencyClaim";
    public IReadOnlyList<RuntimeBoundaryNetSample> ResolutionContext => Context.Nets;
    internal RuntimeBoundaryContext Context { get; }
    internal bool SharesContext { get; }
    internal long ReceiptBits => Result.StoredBits + 192;
    internal int ReceiptRecords => 1 + Result.Losses.Count;
    internal long StoredBits => ReceiptBits + Context.StoredBits;
    internal int Records => ReceiptRecords + Context.Records;
    internal static (long Bits, long Records) Measure(IEnumerable<RuntimeBoundarySample> samples)
    {
        HashSet<RuntimeBoundaryContext>? contexts = null;
        long bits = 0, records = 0;
        foreach (var sample in samples)
        {
            bits += sample.ReceiptBits;
            records += sample.ReceiptRecords;
            if (!sample.SharesContext || (contexts ??= []).Add(sample.Context))
            {
                bits += sample.Context.StoredBits;
                records += sample.Context.Records;
            }
        }
        return (bits, records);
    }
    internal long DiagnosticTextCharacters => Name.Length + Result.RawBits.Length + (Result.Value?.Bits.Length ?? 0) + (Result.Failure?.Message.Length ?? 0) + Result.Losses.Count * 2L;
}

public sealed partial class LoadedModel
{
    internal IReadOnlyDictionary<string, ResolvedLogicBoundary> BoundaryBindings { get; private set; } = new ReadOnlyDictionary<string, ResolvedLogicBoundary>(new Dictionary<string, ResolvedLogicBoundary>(StringComparer.Ordinal));
    internal HashSet<string> BoundaryDriverOwners { get; private set; } = new(StringComparer.Ordinal);
    internal void InitializeBoundaryBindings()
    {
        if (!IrProfile.IsM31(Model.Profile)) return;
        BoundaryBindings = new ReadOnlyDictionary<string, ResolvedLogicBoundary>(Model.ResolutionMetadata.Boundaries.ToDictionary(boundary => boundary.ExpressionId, StringComparer.Ordinal));
        BoundaryDriverOwners = Model.ResolutionMetadata.Drivers.Select(driver => driver.OwnerProcessId).ToHashSet(StringComparer.Ordinal);
    }
}
