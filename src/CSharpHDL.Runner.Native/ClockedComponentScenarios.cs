using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Protocol;
using CSharpHDL.Runtime;

namespace CSharpHDL.Runner.Clocked;

public enum ClockedComponentKind { AsyncFifo, LevelSynchronizer }

public sealed record ClockedComponentConfiguration
{
    public ClockedComponentConfiguration(int depth, int width, int stages)
    {
        if (depth is not (4 or 8) || width is not (5 or 8) || stages is not (2 or 3))
            throw new ClockedContractException("UnsupportedComponentConfiguration", "The selected component requires depth4/8, width5/8 and stages2/3.", "Unsupported");
        Depth = depth; Width = width; Stages = stages;
    }
    public int Depth { get; }
    public int Width { get; }
    public int Stages { get; }
}

/// <summary>Validated immutable stimulus. This is input admission, not execution or a CDC/goal certificate.</summary>
public sealed class ClockedValidatedScenario
{
    internal ClockedValidatedScenario(LoadedModel model, ClockedComponentKind kind, ClockedComponentConfiguration configuration,
        IReadOnlyDictionary<string, RuntimeValue> seeds, IReadOnlyList<RuntimeInputEvent> events)
    {
        Model = model; Kind = kind; Configuration = configuration; InputSeeds = seeds; Events = events;
        InputIdentity = CanonicalJson.Hash(JsonSerializer.SerializeToElement(new
        {
            schema = "chdl.clocks.m30.component-input.v1", kind = kind.ToString(), modelId = model.ModelId,
            contentHash = model.ContentHash, configurationHash = model.Model.ConfigurationHash,
            configuration = new { configuration.Depth, configuration.Width, configuration.Stages },
            inputSeeds = seeds.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => new { storageId = p.Key, bits = p.Value.Bits }),
            events = events.Select(e => new { e.Id, time = e.Time.ToString(), e.TargetId, bits = e.Value.Bits })
        }));
    }
    public LoadedModel Model { get; }
    public ClockedComponentKind Kind { get; }
    public ClockedComponentConfiguration Configuration { get; }
    public IReadOnlyDictionary<string, RuntimeValue> InputSeeds { get; }
    public IReadOnlyList<RuntimeInputEvent> Events { get; }
    public string InputIdentity { get; }
    public bool GoalEvaluated => false;
    public RuntimeSession CreateSession(CancellationToken token = default) => Model.CreateSession(Events, InputSeeds, token);
}

/// <summary>Pure finite component input checks. Never instantiates hardware or runs a native session.</summary>
public static class ClockedComponentScenarios
{
    public static ClockedValidatedScenario Validate(LoadedModel model, ClockedComponentKind kind, ClockedComponentConfiguration configuration,
        IReadOnlyDictionary<string, RuntimeValue> inputSeeds, IReadOnlyList<RuntimeInputEvent> events,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(model); ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(inputSeeds); ArgumentNullException.ThrowIfNull(events);
        token.ThrowIfCancellationRequested();
        void Need([DoesNotReturnIf(false)] bool value, string code, string message, string outcome = "InvalidRequest")
        { if (!value) throw new ClockedContractException(code, message, outcome); }
        Need(Enum.IsDefined(kind) && IrProfile.IsM30(model.Model.Profile) && model.ClockIds.Count == 2,
            "UnsupportedComponentModel", "The component requires two actual roots in the explicit M30 scalar profile.", "Unsupported");
        Need(model.SourceMode == RuntimeSourceMode.CurrentCatalogVerified, "CurrentComponentSourceRequired",
            "Component execution requires an admitted current source catalog.", "Stale");
        Need(events.Count <= 8192 && inputSeeds.Count <= 8, "ScenarioBudget", "The input scenario exceeds its finite count envelope.", "ResourceLimit");
        Need(events.All(e => e is not null), "ScenarioEvent", "A scenario event collection cannot contain null.");
        var rootInputs = model.Bindings.Values.Where(b => b.OwnerKind == RuntimeOwnerKind.ExternalInput)
            .ToDictionary(b => b.CanonicalId, StringComparer.Ordinal);
        string[] expectedNames = kind == ClockedComponentKind.AsyncFifo
            ? ["WriteClock", "ReadClock", "ResetRequest", "WriteEnable", "WriteData", "ReadEnable"]
            : ["SourceClock", "DestinationClock", "ResetRequest", "Value"];
        var ports = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string name in expectedNames)
        {
            var found = rootInputs.Values.Where(b => b.Storage.Instance == model.Model.Root && b.Storage.Key.EndsWith("." + name, StringComparison.Ordinal)).ToArray();
            Need(found.Length == 1, "ComponentPorts", "The model does not have the exact declared root input ports.");
            ports.Add(name, found[0].CanonicalId);
        }
        Need(rootInputs.Count == ports.Count && ports.Values.Distinct(StringComparer.Ordinal).Count() == ports.Count,
            "ComponentPorts", "Only the declared distinct component root inputs are supported.");
        string first = expectedNames[0], second = expectedNames[1], reset = ports["ResetRequest"];
        var rootDomains = model.ClockDomains.Where(d => d.Instance == model.Model.Root).ToArray();
        Need(rootDomains.Length == 2 && rootDomains.All(d => d.ReleaseRegisters.Count == configuration.Stages && d.ResetRequestId == reset) &&
            rootDomains.Select(d => d.ClockId).Order(StringComparer.Ordinal).SequenceEqual(new[] { ports[first], ports[second] }.Order(StringComparer.Ordinal)),
            "ComponentDomains", "Both component domains need matching stages, distinct roots and one shared reset request.");
        var controls = new HashSet<string>([ports[first], ports[second], reset], StringComparer.Ordinal);
        if (kind == ClockedComponentKind.AsyncFifo)
        {
            controls.Add(ports["WriteEnable"]); controls.Add(ports["ReadEnable"]);
            var word = rootInputs[ports["WriteData"]].Storage.Type;
            Need(word.Domain == IrDomain.Bits4 && !word.Signed && word.Width == configuration.Width,
                "ComponentWidth", "The actual FIFO data type differs from its selected word width.");
            var words = model.Model.Storage.Where(s => s.Kind == IrStorageKind.Register && s.Type.Equals(word)).ToArray();
            Need(words.Length == configuration.Depth + 1, "ComponentDepth", "The selected scalar FIFO requires its declared slot count plus one read-output register.");
            var byClock = words.GroupBy(s => model.ClockDomains.Single(d => d.Id == model.ProcessDomains[model.Bindings[s.Id].OwnerId]).ClockId)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            Need(byClock.GetValueOrDefault(ports[first]) == configuration.Depth && byClock.GetValueOrDefault(ports[second]) == 1,
                "ComponentStorageOwnership", "FIFO slots and read-result state require their distinct write/read owners.");
        }
        else Need(rootInputs[ports["Value"]].Storage.Type.Equals(IrType.Logic), "UnsupportedBusSynchronizer", "Only the explicit one-bit level synchronizer is supported.", "Unsupported");
        foreach (var id in controls) Need(rootInputs[id].Storage.Type.Equals(IrType.Logic), "ComponentControlType", "Component clock/reset/enable inputs are scalar Logic4.");
        var current = new Dictionary<string, RuntimeValue>(StringComparer.Ordinal);
        foreach (var pair in inputSeeds)
        {
            token.ThrowIfCancellationRequested();
            Need(rootInputs.TryGetValue(pair.Key, out var binding) && pair.Value is not null && pair.Value.Type.Equals(binding.Storage.Type),
                "ScenarioSeed", "Seeds must exactly name typed external inputs.");
            current.Add(pair.Key, pair.Value);
        }
        Need(current.Count == rootInputs.Count && rootInputs.Keys.All(current.ContainsKey), "ScenarioSeed", "Every component input has an explicit initial seed.");
        void Binary(string id, RuntimeValue value) => Need(!controls.Contains(id) || value.Bits is "0" or "1",
            "ComponentUnknownControl", "Clock/reset/enable controls require exact binary values.");
        foreach (var pair in current) Binary(pair.Key, pair.Value);
        Need(current[ports[first]].Bits == "0" && current[ports[second]].Bits == "0" && current[reset].Bits == "1",
            "ComponentResetPrefix", "A component scenario begins with both clocks low and the shared reset request asserted.");
        var ordered = events.OrderBy(e => e.Time).ThenBy(e => e.TargetId, StringComparer.Ordinal).ThenBy(e => e.Id, StringComparer.Ordinal).ToArray();
        var ids = new HashSet<string>(StringComparer.Ordinal); var writes = new HashSet<(RuntimeTime, string)>();
        foreach (var e in ordered)
        {
            token.ThrowIfCancellationRequested();
            Need(rootInputs.TryGetValue(e.TargetId, out var binding) && e.Value.Type.Equals(binding.Storage.Type), "ScenarioTarget", "Events require typed component external inputs.");
            Need(e.Id.Length <= 128 && ids.Add(e.Id) && writes.Add((e.Time, e.TargetId)), "ScenarioEventCollision", "Event IDs and target/time writes must be unique and bounded.");
            Binary(e.TargetId, e.Value);
        }
        bool firstSeen = false, secondSeen = false; int rising = 0, timestamps = 0;
        foreach (var batch in ordered.GroupBy(e => e.Time))
        {
            token.ThrowIfCancellationRequested();
            Need(++timestamps <= 4096, "ScenarioBudget", "Scenario timestamps exceed the finite profile.", "ResourceLimit");
            var next = new Dictionary<string, RuntimeValue>(current, StringComparer.Ordinal);
            foreach (var e in batch) next[e.TargetId] = e.Value;
            if (current[reset].Bits == "0" && next[reset].Bits == "1") { firstSeen = false; secondSeen = false; }
            if (current[reset].Bits == "1" && next[reset].Bits == "0")
                Need(firstSeen && secondSeen, "UncoordinatedResetRelease", "Both domains must observe asserted reset on a rising edge before it is released.", "Unsupported");
            bool firstRise = current[ports[first]].Bits == "0" && next[ports[first]].Bits == "1";
            bool secondRise = current[ports[second]].Bits == "0" && next[ports[second]].Bits == "1";
            if (next[reset].Bits == "1") { firstSeen |= firstRise; secondSeen |= secondRise; }
            rising += (firstRise ? 1 : 0) + (secondRise ? 1 : 0);
            Need(rising <= 256, "ScenarioBudget", "Scenario root rises exceed the finite profile.", "ResourceLimit"); current = next;
        }
        Need(current[reset].Bits == "0" && firstSeen && secondSeen, "IncompleteComponentReset", "The finite scenario must complete its coordinated reset prefix.", "Incomplete");
        return new(model, kind, configuration, new ReadOnlyDictionary<string, RuntimeValue>(new Dictionary<string, RuntimeValue>(inputSeeds, StringComparer.Ordinal)), Array.AsReadOnly(ordered));
    }
}
