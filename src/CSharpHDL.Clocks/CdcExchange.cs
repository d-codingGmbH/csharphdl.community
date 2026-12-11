using System.Text;
using System.Text.Json;
using CSharpHDL.Model;

namespace CSharpHDL.Clocks;

public sealed record CdcExchangePin(string ModelId, string InstanceId, string ContentHash, string ConfigurationHash,
    string SourceCatalogHash, string AnalysisIdentity, string SelectionIdentity);

internal sealed record ExchangeWriter(string StorageId, string StatementId, string ProcessId, string? DomainId, IrSource Source);
internal sealed record ExchangePort(string Name, string StorageId, string Direction, string Kind, string[] ClocksFrom,
    string[] ClocksTo, string[] AssociatedOutputs, string? Logic, IrSource Source);
internal sealed record ExchangeDomain(string Key, string ClockName, CdcDomain Domain, ExchangeWriter EffectiveReset,
    ExchangeWriter[] ReleaseWriters, string ReadyPort);
internal sealed record ExchangeCrossing(CdcPatternFact Fact, CdcCrossing Crossing, ExchangeWriter[] StageWriters,
    ExchangeWriter SourceWriter, string OutputPort);
public sealed class CdcExchangeResult
{
    internal CdcExchangeResult(string code, object? evidence, byte[]? tcl)
    {
        Code = code;
        Evidence = JsonSerializer.SerializeToElement(evidence, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        });
        Tcl = tcl;
    }

    public string Code { get; }
    public JsonElement Evidence { get; }
    public byte[]? Tcl { get; }
}

/// <summary>Exports the selected elaborated two-stage level synchronizer boundary.</summary>
public static class CdcExchange
{
    private const string Module = "LevelSynchronizer";
    private const string ModuleKey = "CSharpHDL.Examples.M30.Components.LevelSynchronizer";
    private static readonly string[] PortNames = ["DestinationClock", "DestinationReady", "DestinationValue", "ResetRequest",
        "SourceClock", "SourceReady", "SourceRegistered", "Value"];

    public static CdcExchangePin Pin(CdcReport report, string selectionIdentity)
    {
        ArgumentNullException.ThrowIfNull(report);
        var model = report.Model;
        return new(model.Id, model.Instances.Single(i => i.Instance == model.Root).Id, report.ContentHash,
            model.ConfigurationHash, report.SourceCatalogHash, report.AnalysisIdentity, selectionIdentity);
    }

    public static CdcExchangeResult Project(CdcReport report, string selectionIdentity, CdcExchangePin expected)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(expected);
        var model = report.Model;
        var root = model.Instances.Single(i => i.Instance == model.Root);
        if (report.StructuralStatus != "Passed")
        {
            string[] actionable = ["UnsafeResetRelease", "RawSingleBitCrossing", "RawMultiBitCrossing", "UnregisteredSource", "EarlySyncTap"];
            string code = actionable.FirstOrDefault(c => report.Findings.Any(f => f.Code == c)) ?? "UnsupportedStructure";
            return new(code, report.Findings, null);
        }
        if (selectionIdentity is not { Length: 64 } || selectionIdentity.Any(c => c is not (>= 'a' and <= 'f' or >= '0' and <= '9')))
            return new("StaleProjection", root.Source, null);
        var current = Pin(report, selectionIdentity);
        if (current != expected)
            return new("StaleProjection", new { expected, actual = current, source = root.Source }, null);

        // The graph analyzer verifies all release, level, feedthrough, and unique-writer equations.
        // The adapter selects only the concrete one-level, two-root interface from that proved graph.
        if (report.LargeLogicalAnalysis || root.Key.TrimStartGlobal() != ModuleKey || model.Instances.Count != 1 || model.Connections.Count != 0 ||
            report.Domains.Count != 2 || report.PatternFacts.Count != 1 || report.Crossings.Count != 1 ||
            report.InputDomainAssumptions.Count != 1)
            return new("UnsupportedBoundary", root.Source, null);
        var storage = model.Storage.ToDictionary(s => s.Id, StringComparer.Ordinal);
        var ports = storage.Values.Where(s => s.Kind is IrStorageKind.Input or IrStorageKind.Output)
            .OrderBy(ShortName, StringComparer.Ordinal).ToArray();
        if (!ports.Select(ShortName).SequenceEqual(PortNames) || ports.Any(p => !p.Type.Equals(IrType.Logic) || report.CanonicalStorageIds[p.Id] != p.Id))
            return new("UnsupportedPortShape", root.Source, null);

        var fact = report.PatternFacts.Single();
        var crossing = report.Crossings.Single();
        var source = report.Domains[fact.SourceDomainId];
        var destination = report.Domains[fact.DestinationDomainId];
        string Port(string id) => ShortName(storage[id]);
        if (fact.Kind != "Level" || fact.Width != 1 || fact.Stages != 2 || crossing.Classification != "ApprovedLevelFirstStage" ||
            crossing.SourceStorageId != fact.SourceStorageId || crossing.TargetStorageId != fact.StageRegisterIds[0] ||
            crossing.SourceDomainId != source.Id || crossing.DestinationDomainId != destination.Id || crossing.PatternId != fact.PatternId ||
            source.Key != "source" || destination.Key != "destination" || Port(source.ClockId) != "SourceClock" ||
            Port(destination.ClockId) != "DestinationClock" || source.ClockId == destination.ClockId ||
            source.ResetRequestId != destination.ResetRequestId || Port(source.ResetRequestId) != "ResetRequest" ||
            source.ReleaseRegisters.Count != 2 || destination.ReleaseRegisters.Count != 2 ||
            source.ReleaseRegisters.Intersect(destination.ReleaseRegisters, StringComparer.Ordinal).Any())
            return new("UnsupportedBoundary", root.Source, null);
        var input = report.InputDomainAssumptions.Single();
        if (input.DomainId != source.Id || Port(input.StorageId) != "Value")
            return new("UnsupportedAssociation", storage[input.StorageId].Source, null);

        var domainByProcess = model.ClockMetadata.ProcessDomains.ToDictionary(p => p.ProcessId, p => p.DomainId, StringComparer.Ordinal);
        var drivers = model.Processes.SelectMany(p => p.Body.Where(s => s.Kind is IrStatementKind.Next or IrStatementKind.Drive)
            .Select(s => (Process: p, Statement: s))).ToLookup(p => report.CanonicalStorageIds[p.Statement.Target], StringComparer.Ordinal);
        ExchangeWriter Writer(string id, CdcDomain? owner)
        {
            var (process, statement) = drivers[id].Single();
            string? domainId = domainByProcess.GetValueOrDefault(process.Id);
            if (owner?.Id != domainId || (owner is null && process.Kind != IrProcessKind.Combinational) ||
                (owner is not null && (report.RegisterDomains[id] != owner.Id ||
                process.Kind != IrProcessKind.Clocked || process.Trigger != IrTrigger.ExactZeroToOne ||
                report.CanonicalStorageIds[process.Clock] != owner.ClockId)))
                throw new InvalidOperationException("Actual writer domain differs from admitted CDC relation.");
            return new(id, statement.Id, process.Id, domainId, statement.Source);
        }
        ExchangeDomain Domain(CdcDomain d, string ready) => new(d.Key, Port(d.ClockId), d, Writer(d.EffectiveResetId, null),
            d.ReleaseRegisters.Select(r => Writer(r, d)).ToArray(), ready);

        ExchangeDomain[] domains = [Domain(destination, "DestinationReady"), Domain(source, "SourceReady")];
        var synchronizer = new ExchangeCrossing(fact, crossing, fact.StageRegisterIds.Select(s => Writer(s, destination)).ToArray(),
            Writer(fact.SourceStorageId, source), "DestinationValue");
        if (synchronizer.StageWriters[0].ProcessId != crossing.ReaderProcessId || synchronizer.StageWriters[0].StatementId != crossing.TargetNextId)
            throw new InvalidOperationException("Authoritative crossing and target writer differ.");
        var portFacts = ports.Select(port => Classify(port, domains, Port(input.StorageId), synchronizer.OutputPort)).ToArray();
        var bytes = Emit(portFacts, domains);
        return new("Exported", new { schema = "chdl.clocks.cdc-exchange.v1", standard = "Accellera CDC/RDC 1.0",
            projection = expected, source = model.Sources, rootSource = root.Source, report.AssumptionsHash, report.ReviewedBindingsHash,
            report.StructuralStatus, report.PhysicalStatus, resetSemantics = "SynchronousLocalRegisterReset",
            portFacts, domains, synchronizer, tclSha256 = IrIdentity.Hash(Encoding.ASCII.GetString(bytes)), tclBytes = bytes.Length }, bytes);
    }

    private static ExchangePort Classify(IrStorage port, IReadOnlyList<ExchangeDomain> domains, string value, string synchronizedOutput)
    {
        string name = ShortName(port);
        string direction = port.Kind == IrStorageKind.Input ? "input" : "output";
        string kind = domains.Any(d => name == d.ClockName) ? "clock" : "data";
        string[] from = [], to = [], outputs = [];
        string? logic = null;
        var origin = domains.SingleOrDefault(d => name == d.ReadyPort ||
            (d.Key == "destination" && name == synchronizedOutput) || (d.Key == "source" && name == "SourceRegistered"));
        if (origin != null)
        {
            from = [origin.ClockName];
            logic = name == origin.ReadyPort ? "combo" : name == synchronizedOutput ? "internal_sync" : null;
        }
        if (name == "ResetRequest")
        {
            to = domains.Select(d => d.ClockName).ToArray();
            outputs = domains.Select(d => d.ReadyPort).ToArray();
            logic = "combo";
        }
        if (name == value) to = [domains.Single(d => d.Key == "source").ClockName];
        return new(name, port.Id, direction, kind, from, to, outputs, logic, port.Source);
    }

    private static byte[] Emit(IEnumerable<ExchangePort> ports, IEnumerable<ExchangeDomain> domains)
    {
        static string References(string[] values) => values.Length == 1 ? values[0] : "{" + string.Join(" ", values) + "}";
        static string Clause(string option, string[] values) => values.Length == 0 ? "" : $" {option} {References(values)}";
        var rows = new List<string> { $"accellera_cdc::set_module -name {Module}" };
        rows.AddRange(ports.Select(p => $"accellera_cdc::set_port -name {p.Name} -direction {p.Direction} -type {p.Kind}" +
            Clause("-associated_from_clocks", p.ClocksFrom) + Clause("-associated_to_clocks", p.ClocksTo) +
            Clause("-associated_outputs", p.AssociatedOutputs) + (p.Logic is null ? "" : $" -logic {p.Logic}")));
        rows.AddRange(domains.Select(d => $"accellera_cdc::set_clock_group -name {d.Key} -clocks {{{d.ClockName}}}"));
        return Encoding.ASCII.GetBytes(string.Join("\n", rows) + "\n");
    }

    private static string ShortName(IrStorage storage) => storage.Key[(storage.Key.LastIndexOf('.') + 1)..];
    private static string TrimStartGlobal(this string text) => text.StartsWith("global::", StringComparison.Ordinal) ? text[8..] : text;
}
