using System.Text.Json;
using CSharpHDL.Clocks;
using CSharpHDL.Model;
using CSharpHDL.Runtime;
using CSharpHDL.Traces;
using static CSharpHDL.Services.Composition.CompositionData;

namespace CSharpHDL.Services.Composition;

internal static class CompositionAdmission
{
    internal static CompositionReport Analyze(LoadedModel loaded, ModelDescriptor descriptor,
        IReadOnlyDictionary<string, IrSourceFile> sources, JsonElement bundle, string[] defines, string variant, CancellationToken token)
    {
        var model = loaded.Model; string root = model.Root;
        string Find(string instance, string field) => model.Storage.Single(s => s.Instance == instance && s.Key.EndsWith("." + field, StringComparison.Ordinal)).Id;
        var instances = new Dictionary<string, string> { ["root"] = root };
        foreach (string role in new[] { "producer", "consumer", "fifo", "joins" }) instances[role] = model.Instances.Single(i => i.Instance == root + "/" + role).Instance;
        var roles = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (role, field) in new[] { ("clockA", "ClockA"), ("clockB", "ClockB"), ("request", "ResetRequest"), ("writeEnable", "WriteEnable"), ("readEnable", "ReadEnable"),
            ("rootProducerCount", "ProducerCount"), ("rootConsumerCount", "ConsumerCount"), ("rootWriteReady", "WriteReady"), ("rootReadReady", "ReadReady"), ("rootFull", "Full"), ("rootEmpty", "Empty"),
            ("rootWriteAccepted", "WriteAccepted"), ("rootReadAccepted", "ReadAccepted"), ("rootReadData", "ReadData"), ("rootProducerReset", "ProducerReset"), ("rootConsumerReset", "ConsumerReset"),
            ("rootProducerEnable", "ProducerEnable"), ("rootConsumerEnable", "ConsumerEnable"), ("rootFifoWriteData", "FifoWriteData") }) roles[role] = Find(root, field);
        foreach (string leaf in new[] { "producer", "consumer" })
            foreach (var (role, field) in new[] { ("Clock", "clk"), ("Request", "__m32_ResetRequest"), ("Reset", "rst"), ("ResetOutput", "__m32_EffectiveReset"), ("Enable", "en"), ("Count", "count"), ("State", "q") }) roles[leaf + role] = Find(instances[leaf], field);
        foreach (var (role, field) in new[] { ("joinWriteEnable", "WriteEnable"), ("joinWriteReady", "WriteReady"), ("joinConsumerReset", "ConsumerReset"), ("joinReadAccepted", "ReadAccepted"),
            ("joinProducerCount", "ProducerCount"), ("joinProducerEnable", "ProducerEnable"), ("joinConsumerEnable", "ConsumerEnable"), ("joinFifoWriteData", "FifoWriteData") }) roles[role] = Find(instances["joins"], field);
        foreach (var (role, field) in new[] { ("fifoWriteClock", "WriteClock"), ("fifoReadClock", "ReadClock"), ("fifoRequest", "ResetRequest"), ("fifoWriteReset", "WriteReset"), ("fifoReadReset", "ReadReset") }) roles[role] = Find(instances["fifo"], field);
        string Domain(string instance, string key) => loaded.ClockDomains.Single(d => d.Instance == instances[instance] && d.Key == key).Id;
        var fifoRoles = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var (role, field) in new[] { ("writeBinary", "WriteBinary"), ("readBinary", "ReadBinary"), ("writeGray", "WriteGray"), ("readGray", "ReadGray"), ("fullState", "FullState"), ("emptyState", "EmptyState"),
            ("writeAck", "WriteAck"), ("readAck", "ReadAck"), ("readWord", "ReadWord"), ("writeEnable", "WriteEnable"), ("readEnable", "ReadEnable"), ("writeData", "WriteData"), ("writeReady", "WriteReady"), ("readReady", "ReadReady"),
            ("full", "Full"), ("empty", "Empty"), ("writeAccepted", "WriteAccepted"), ("readAccepted", "ReadAccepted"), ("readData", "ReadData") }) fifoRoles[role] = [Find(instances["fifo"], field)];
        string iid = model.Instances.Single(i => i.Instance == instances["fifo"]).Id;
        foreach (var (role, field) in new[] { ("slots", "Slots"), ("readToWrite", "ReadToWrite"), ("writeToRead", "WriteToRead") })
            fifoRoles[role] = model.Metadata.Aggregates.Single(a => a.InstanceId == iid && a.DeclarationKey.EndsWith("." + field, StringComparison.Ordinal)).Leaves.OrderBy(l => l.Index).Select(l => l.StorageId).ToArray();
        var config = bundle.GetProperty("configuration"); string write = Domain("fifo", "write"), read = Domain("fifo", "read");
        var fifo = new CdcFifoPattern("r2-fifo", "Review the complete actual FIFO equations; finite role selections do not establish correctness.", write, read,
            config.GetProperty("fifoDepth").GetInt32(), config.GetProperty("width").GetInt32(), config.GetProperty("releaseAndSyncStages").GetInt32(), fifoRoles);
        var policy = variant switch { "baseline" => CompositionCounterVariant.Baseline, "producer-increment2" => CompositionCounterVariant.ProducerIncrement2,
            "consumer-increment-plus1" => CompositionCounterVariant.ConsumerIncrementPlus1, _ => throw ServiceWire.Error("Variant", "An explicit supported source counter variant is required.") };
        var review = new CompositionReview("r2-service-composition", "Review complete source/model-derived R2 composition; physical behavior is not evaluated.",
            instances, roles, fifo, Domain("producer", "source"), Domain("consumer", "source"), policy, defines,
            [new(roles["writeEnable"], write, "External WriteEnable is reviewed synchronous to canonical ClockA."), new(roles["readEnable"], read, "External ReadEnable is reviewed synchronous to canonical ClockB.")]);
        return CompositionInspector.Analyze(descriptor, sources, review, token);
    }

    internal static void Repeated(LoadedModel loaded, IReadOnlyDictionary<string, CompositionCurrentFile> files, string variant)
    {
        var model = loaded.Model;
        Need(variant == "baseline" && model.Instances.Count == 3 && model.Processes.Count == 8 && model.Storage.Count == 27 && model.Connections.Count == 10 && loaded.ClockDomains.Count == 2 && model.ResolutionMetadata.Nets.Count == 0,
            "RepeatedFixture", "The separate unchanged two-producer native fixture is required.", TraceOperationResult.Unsupported);
        var left = model.Instances.Single(i => i.Instance == model.Root + "/left"); var right = model.Instances.Single(i => i.Instance == model.Root + "/right");
        IrStorage Find(string instance, string field) => model.Storage.Single(s => s.Instance == instance && s.Key.EndsWith("." + field, StringComparison.Ordinal));
        var leftSource = Find(left.Instance, "count").Source; var rightSource = Find(right.Instance, "count").Source;
        Need(left.Key == right.Key && leftSource.Path == rightSource.Path && leftSource.Hash == rightSource.Hash && leftSource.Start == rightSource.Start && leftSource.Length == rightSource.Length,
            "RepeatedFixture", "Both actual instances must bind the same original producer declaration and physical source span.");
        Need(model.Processes.All(p => p.Instance == left.Instance || p.Instance == right.Instance) &&
            model.Storage.Count(s => s.Instance == model.Root) == 9, "RepeatedFixture", "The supplement root contains only the explicit ten endpoint aliases.");
        foreach (var (instance, clock, enable, count, reset) in new[] { (left.Instance, "ClockA", "EnableLeft", "LeftCount", "LeftReset"), (right.Instance, "ClockB", "EnableRight", "RightCount", "RightReset") })
            foreach (var (child, parent) in new[] { ("clk", clock), ("__m32_ResetRequest", "ResetRequest"), ("en", enable), ("count", count), ("__m32_EffectiveReset", reset) })
                Need(loaded.Bindings[Find(instance, child).Id].CanonicalId == loaded.Bindings[Find(model.Root, parent).Id].CanonicalId,
                    "RepeatedFixture", "Every repeated original producer endpoint must retain its explicitly selected actual root alias.");
        foreach (string child in new[] { left.Instance, right.Instance })
        {
            var domain = loaded.ClockDomains.Single(d => d.Instance == child && d.Key == "source");
            Need(domain.ReleaseRegisters.Count == 2 && model.Processes.Count(p => p.Instance == child && p.Kind == IrProcessKind.Clocked) == 2,
                "RepeatedFixture", "Both repeated instances retain the original producer and unchanged two-stage domain adapter.");
        }
        foreach (var file in files.Values.Where(f => f.Path.Contains("/Imported/producer/", StringComparison.Ordinal) || f.Path.EndsWith("/Adapters/producer.Domain.cs", StringComparison.Ordinal)))
            Need(!file.EditedSinceBaseline, "RepeatedFixture", "The repeated supplement uses unchanged original producer and reset-adapter bytes.", TraceOperationResult.Stale);
        Need(files.Values.Count(f => f.Path.Contains("/Imported/producer/", StringComparison.Ordinal)) == 2 && files.Values.Count(f => f.Path.EndsWith("/Adapters/producer.Domain.cs", StringComparison.Ordinal)) == 1,
            "RepeatedFixture", "Explicit original producer, widths and adapter source provenance required.");
    }
}
