using CSharpHDL.Model;

namespace CSharpHDL.Runtime;

/// <summary>Verified per-instance domain with canonical runtime storage bindings.</summary>
public sealed class RuntimeClockDomain
{
    internal RuntimeClockDomain(MultiClockDomain domain, IReadOnlyDictionary<string, RuntimeBinding> bindings)
    {
        Id = domain.Id; Instance = domain.Instance; Key = domain.Key; Source = domain.Source;
        ClockId = bindings[domain.ClockId].CanonicalId;
        ResetRequestId = bindings[domain.ResetRequestId].CanonicalId;
        EffectiveResetId = bindings[domain.EffectiveResetId].CanonicalId;
        ReleaseRegisters = Array.AsReadOnly(domain.ReleaseRegisters.Select(id => bindings[id].CanonicalId).ToArray());
    }
    internal RuntimeClockDomain(IrProcess process, AsyncResetProcess domain, string clock)
    {
        Instance = process.Instance; Key = domain.Domain; Source = domain.Source; ClockId = clock;
        Id = IrIdentity.Element("clock-domain", Instance, Key);
        ResetRequestId = ""; EffectiveResetId = ""; ReleaseRegisters = Array.Empty<string>();
    }
    public string Id { get; }
    public string Instance { get; }
    public string Key { get; }
    public IrSource Source { get; }
    public string ClockId { get; }
    /// <summary>Synchronous release contract request ID, when that contract is selected.</summary>
    public string ResetRequestId { get; }
    /// <summary>Synchronous release contract output ID, when that contract is selected.</summary>
    public string EffectiveResetId { get; }
    public IReadOnlyList<string> ReleaseRegisters { get; }
}

public enum RuntimeRegisterEvent { Clock, ResetAssertion, HeldResetAtClock, StartupReset }

public sealed record RuntimeRegisterActivation(string ProcessId, string DomainId, RuntimeRegisterEvent Reason, string? ResetInputId);

public sealed partial class LoadedModel
{
    public IReadOnlyList<string> ClockIds { get; }
    public IReadOnlyList<RuntimeClockDomain> ClockDomains { get; }
    public IReadOnlyDictionary<string, string> ProcessDomains { get; }
    private readonly HashSet<string> clockControls;
    internal IReadOnlyDictionary<string, AsyncResetProcess> AsyncResetProcesses { get; }
    internal bool UsesDomainEvents => Model.AsyncResets is not null || ResolvedLogicRuntime.ClockProfile(Model.Profile);

    internal void ValidateM30Control(string id, RuntimeValue value, RuntimeTime? time = null)
    {
        if (!clockControls.Contains(id) || value.Bits is "0" or "1") return;
        var storage = Bindings[id].Storage;
        bool asynchronous = Model.AsyncResets is not null;
        throw new RuntimeException(new RuntimeDiagnostic(RuntimeFailure.InvalidValue,
            asynchronous ? "Asynchronous profile clock and reset inputs require exact binary values." : "M30 root clocks and reset requests require exact binary values.", time,
            sources: [storage.Source], instance: storage.Instance, code: asynchronous ? "AsyncResetUnknownControl" : "M30UnknownClockReset",
            modelId: ModelId, elementId: storage.Id));
    }

    internal void ValidateM30Controls(IReadOnlyDictionary<string, RuntimeValue> values)
    {
        foreach (var id in clockControls.Order(StringComparer.Ordinal)) ValidateM30Control(id, values[id]);
    }

    internal IReadOnlyList<string> ActiveDomains(IReadOnlyDictionary<string, char> previous,
        IReadOnlyDictionary<string, char> current)
        => Array.AsReadOnly(ClockDomains.Where(domain => previous[domain.ClockId] == '0' && current[domain.ClockId] == '1')
            .Select(domain => domain.Id).ToArray());

    internal IReadOnlyList<IrProcess> ActiveProcesses(RuntimeEventBatch batch, IReadOnlyList<IrProcess> clocked,
        RuntimeWork work, CancellationToken token)
    {
        if (!UsesDomainEvents)
            return batch.PreviousClock == '0' && batch.CurrentClock == '1' ? clocked : Array.Empty<IrProcess>();
        var active = new HashSet<string>(Model.AsyncResets is null ? batch.ActiveDomainIds : batch.RegisterActivations.Select(e => e.ProcessId), StringComparer.Ordinal);
        var result = new List<IrProcess>();
        foreach (var process in clocked)
        {
            work.Charge(1, token);
            if (active.Contains(Model.AsyncResets is null ? ProcessDomains[process.Id] : process.Id)) result.Add(process);
        }
        return result.AsReadOnly();
    }

    internal IReadOnlyList<RuntimeRegisterActivation> RegisterActivations(RuntimeStorage bank,
        RuntimePreparedInputs? prepared, IReadOnlyList<string> activeDomains, RuntimeWork work, CancellationToken token)
    {
        if (Model.AsyncResets is null) return Array.Empty<RuntimeRegisterActivation>();
        var active = activeDomains.ToHashSet(StringComparer.Ordinal);
        var result = new List<RuntimeRegisterActivation>();
        foreach (var row in AsyncResetProcesses.Values.OrderBy(r => r.ProcessId, StringComparer.Ordinal))
        {
            work.Charge(1, token);
            string domain = ProcessDomains[row.ProcessId];
            bool edge = active.Contains(domain);
            if (row.ResetId is not null)
            {
                string reset = Bindings[row.ResetId].CanonicalId;
                string activeBit = row.ActiveLow ? "0" : "1";
                string previous = bank.Read(reset).Bits;
                if (prepared is null && previous == activeBit)
                {
                    result.Add(new(row.ProcessId, domain, RuntimeRegisterEvent.StartupReset, reset));
                    continue;
                }
                if (prepared is not null && prepared.Values[reset].Bits == activeBit)
                {
                    if (previous != activeBit)
                        result.Add(new(row.ProcessId, domain, RuntimeRegisterEvent.ResetAssertion, reset));
                    else if (edge)
                        result.Add(new(row.ProcessId, domain, RuntimeRegisterEvent.HeldResetAtClock, reset));
                    continue;
                }
            }
            if (edge) result.Add(new(row.ProcessId, domain, RuntimeRegisterEvent.Clock, null));
        }
        return result.AsReadOnly();
    }
}
