using System.Globalization;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Runtime;
using CSharpHDL.Traces;

namespace CSharpHDL.Services.Projects;

public sealed record NativeWaveformReceipt(string TraceHash, ulong Samples, int Signals);
public sealed record NativeWaveformSignal(string SignalId, string RootClockId);

/// <summary>Persist completed native observations for the historical waveform reader.</summary>
public static class NativeWaveformRecording
{
    private static readonly JsonSerializerOptions Wire = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static NativeWaveformReceipt Write(string destination, string traceId, LoadedModel model,
        RuntimeSessionResult execution, IReadOnlyDictionary<string, string> sourceTexts,
        IReadOnlyList<string> signalIds, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        ServiceWire.Require(ReferenceEquals(execution.Identity, model.Identity) && execution.IsSuccessful,
            "IncompleteCapture", "Capture requires a completed execution from the selected loaded model.", TraceOperationResult.Incomplete);
        return WriteCompleted(destination, traceId, model, execution.Observations, sourceTexts, signalIds, cancellation);
    }

    internal static NativeWaveformReceipt WriteCompleted(string destination, string traceId, LoadedModel model,
        IReadOnlyList<RuntimeObservation> observations, IReadOnlyDictionary<string, string> sourceTexts,
        IReadOnlyList<string> signalIds, CancellationToken cancellation)
    {
        ServiceWire.Require(observations.Count > 0 && observations.All(frame => frame.IsComplete && ReferenceEquals(frame.Identity, model.Identity)),
            "IncompleteCapture", "Capture requires complete observations from the selected loaded model.", TraceOperationResult.Incomplete);
        ServiceWire.Require(model.SourceMode == RuntimeSourceMode.CurrentCatalogVerified && model.ClockIds.Count == 1,
            "CaptureProfile", "Select a source-bound, single-root-clock native run.", TraceOperationResult.Unsupported);
        var selection = signalIds.Select(id => new NativeWaveformSignal(id, model.ClockIds[0])).ToArray();
        var layout = Catalog(traceId, model, sourceTexts, selection, cancellation);
        ulong count = (ulong)signalIds.Count * (ulong)observations.Count;
        return Publish(destination, output =>
        {
            ServiceTraceFormat.WriteWide(output, layout(count), Rows(model, signalIds, observations, cancellation), cancellation);
            return count;
        }, signalIds.Count, cancellation);
    }

    /// <summary>Capture one native timeline incrementally and publish only a complete committed recording.</summary>
    public static NativeWaveformReceipt Record(string destination, string traceId, LoadedModel model,
        IReadOnlyDictionary<string, string> sourceTexts, IReadOnlyList<NativeWaveformSignal> selection,
        IReadOnlyDictionary<string, RuntimeValue> inputSeeds, IEnumerable<IReadOnlyList<RuntimeInputEvent>> timeline,
        long maximumBytes, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        var selected = selection.ToArray();
        var layout = Catalog(traceId, model, sourceTexts, selected, cancellation);
        string target = Path.GetFullPath(destination);
        TraceFileBoundary.RejectLinks(target);
        string spoolPath = Path.Combine(Path.GetDirectoryName(target)!, ".capture-frames-" + Guid.NewGuid().ToString("N"));
        string[] ids = selected.Select(signal => signal.SignalId).ToArray();
        return Publish(target, output =>
        {
            using var spool = new FileStream(spoolPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536,
                FileOptions.DeleteOnClose | FileOptions.SequentialScan);
            var observations = Execute(model, inputSeeds, timeline, ids, cancellation);
            return ServiceTraceFormat.WriteWideIncremental(output, spool, layout, Rows(model, ids, observations, cancellation), maximumBytes, cancellation);
        }, ids.Length, cancellation);
    }

    private static IEnumerable<RuntimeObservation> Execute(LoadedModel model, IReadOnlyDictionary<string, RuntimeValue> seeds,
        IEnumerable<IReadOnlyList<RuntimeInputEvent>> timeline, IReadOnlyList<string> signals, CancellationToken token)
    {
        using var timestamps = timeline.GetEnumerator();
        bool pending = timestamps.MoveNext();
        RuntimeTime first = pending ? Timestamp(timestamps.Current) : default;
        bool zero = pending && first.Femtoseconds == 0;
        using var session = model.CreateSustainedSession(zero ? timestamps.Current : [], seeds, signals, token);
        foreach (var observation in session.Start(token)) yield return observation;
        if (zero)
        {
            foreach (var observation in session.Advance(token)) yield return observation;
            pending = timestamps.MoveNext();
        }
        RuntimeTime previous = default;
        while (pending)
        {
            token.ThrowIfCancellationRequested();
            var events = timestamps.Current;
            var current = Timestamp(events);
            ServiceWire.Require(current.CompareTo(previous) > 0, "CaptureSchedule", "Capture timestamps must increase.");
            session.ScheduleNext(events, token);
            foreach (var observation in session.Advance(token)) yield return observation;
            previous = current;
            pending = timestamps.MoveNext();
        }
        session.Complete();
        ServiceWire.Require(session.State == RuntimeSessionState.Completed && session.Failure == null,
            "IncompleteCapture", "Native capture did not complete.", TraceOperationResult.Incomplete);
    }

    private static RuntimeTime Timestamp(IReadOnlyList<RuntimeInputEvent> events)
    {
        ServiceWire.Require(events.Count > 0 && events.All(item => item.Time.Equals(events[0].Time)),
            "CaptureSchedule", "A nonempty group must contain exactly one input timestamp.");
        return events[0].Time;
    }

    private static Func<ulong, JsonElement> Catalog(string traceId, LoadedModel model, IReadOnlyDictionary<string, string> sourceTexts,
        IReadOnlyList<NativeWaveformSignal> selection, CancellationToken cancellation)
    {
        var roots = model.ClockIds.ToHashSet(StringComparer.Ordinal);
        ServiceWire.Require(model.SourceMode == RuntimeSourceMode.CurrentCatalogVerified && roots.Count is >= 1 and <= 32,
            "CaptureProfile", "Select a source-bound native model with bounded canonical root clocks.", TraceOperationResult.Unsupported);
        ServiceWire.Require(selection.Count is > 0 and <= ServiceTraceFormat.MaxSignals &&
            selection.Select(signal => signal.SignalId).Distinct(StringComparer.Ordinal).Count() == selection.Count &&
            selection.All(signal => model.Bindings.ContainsKey(signal.SignalId) && roots.Contains(signal.RootClockId)),
            "CaptureSelection", "Capture requires distinct signals of the selected model.");
        var bySignal = selection.ToDictionary(signal => signal.SignalId, StringComparer.Ordinal);
        var signals = selection.Select(signal => model.Bindings[signal.SignalId]).ToArray();
        var instancePaths = signals.Select(signal => signal.Storage.Instance).ToHashSet(StringComparer.Ordinal);
        var instances = model.Model.Instances.Where(instance => instancePaths.Contains(instance.Instance))
            .ToDictionary(instance => instance.Instance, StringComparer.Ordinal);
        var sources = model.Model.Sources.ToDictionary(source => source.Path, StringComparer.Ordinal);
        IEnumerable<IrSource> spans = signals.Select(signal => signal.Storage.Source).Concat(instances.Values.Select(instance => instance.Source));
        string[] paths = spans.Select(source => source.Path).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        foreach (string path in paths)
        {
            cancellation.ThrowIfCancellationRequested();
            ServiceWire.Require(sourceTexts.TryGetValue(path, out string? text) && text.Length == sources[path].Utf16Length &&
                IrIdentity.Hash(text) == sources[path].Hash, "CaptureSource", "Source text differs from the native hardware declaration.", TraceOperationResult.Stale);
        }
        TraceSourceSpan Source(IrSource source) => TraceSourceSpan.FromJson(JsonSerializer.SerializeToElement(new { source.Path, source.Hash,
            sourceUtf16Length = sources[source.Path].Utf16Length, source.Start, source.Length }, Wire), NativeLimits.MaximumSourceFileBytes);
        var declarations = model.Model.Metadata?.Types.ToDictionary(type => type.Id, StringComparer.Ordinal);
        string TypeId(IrStorage cell) => cell.TypeId ?? IrIdentity.Hash(FormattableString.Invariant($"{cell.Type.Domain}/{cell.Type.Width}/{cell.Type.Signed}"));
        object Type(IrStorage cell)
        {
            string id = TypeId(cell), valueDomain = cell.Type.Domain.ToString();
            int width = cell.Type.Width;
            bool signed = cell.Type.Signed;
            if (declarations != null && declarations.TryGetValue(id, out var type) && type.Kind == StructuredTypeKind.Enum)
                return new { id, kind = "Enum", width, signed, valueDomain,
                    enumMembers = type.EnumMembers.Select(member => new { member.Name, member.Encoding }) };
            string kind = cell.Type.Domain switch
            {
                IrDomain.Bits4 => "Bits", IrDomain.Logic4 => "Logic", IrDomain.Predicate => "Predicate",
                _ => throw ServiceWire.Error("CaptureDomain", "This recording admits exact 01XZ and predicate values.", TraceOperationResult.Unsupported)
            };
            return new { id, kind, width, signed, valueDomain };
        }
        bool multi = roots.Count > 1;
        string Domain(string id) => "native-root/" + id;
        var instanceClocks = signals.GroupBy(signal => signal.Storage.Instance, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Select(signal => bySignal[signal.Storage.Id].RootClockId).Order(StringComparer.Ordinal).First(),
                StringComparer.Ordinal);
        object Signal(RuntimeBinding signal)
        {
            var storage = signal.Storage;
            string clockId = bySignal[storage.Id].RootClockId;
            var fields = new { signalId = storage.Id, instanceId = instances[storage.Instance].Id, instancePath = storage.Instance,
                canonicalCellId = signal.CanonicalId, typeId = TypeId(storage), storage.Type.Width,
                storage.Type.Signed, valueDomain = storage.Type.Domain.ToString(), source = Source(storage.Source) };
            if (!multi) return fields;
            var row = JsonSerializer.SerializeToElement(fields, Wire).EnumerateObject().ToDictionary(field => field.Name, field => (object)field.Value, StringComparer.Ordinal);
            row.Add("clockId", clockId);
            row.Add("clockDomainId", Domain(clockId));
            return row;
        }
        var catalogSignals = signals.Select(Signal).ToArray();
        return count => JsonSerializer.SerializeToElement(new
        {
            schema = multi ? ServiceTraceFormat.MultiRootCatalogSchema : ServiceTraceFormat.CatalogSchema, traceId,
            synthetic = false, timeUnit = "fs", sampleCount = count.ToString(CultureInfo.InvariantCulture),
            sourceWitnessOnly = true,
            sources = paths.Select(path => new { path, sources[path].Hash, sources[path].Utf16Length, text = sourceTexts[path] }),
            clockDomains = model.ClockIds.Select(id => new { clockDomainId = Domain(id), synthetic = false }),
            clocks = model.ClockIds.Select(clockId => new { clockId, clockDomainId = Domain(clockId), synthetic = false }),
            instances = instances.Values.Select(instance => new { instanceId = instance.Id, path = instance.Instance,
                declaration = IrIdentity.Hash(instance.Key), source = Source(instance.Source), clockDomainId = Domain(instanceClocks[instance.Instance]),
                clockId = instanceClocks[instance.Instance] }),
            types = signals.Select(signal => signal.Storage).DistinctBy(TypeId).Select(Type),
            signals = catalogSignals
        }, Wire);
    }

    private static IEnumerable<ServiceTraceRow> Rows(LoadedModel model, IReadOnlyList<string> signals,
        IEnumerable<RuntimeObservation> observations, CancellationToken cancellation)
    {
        var signalIndices = signals.Select((id, index) => (id, index)).ToDictionary(item => item.id, item => item.index, StringComparer.Ordinal);
        ulong ordinal = 0;
        foreach (var frame in observations)
        {
            cancellation.ThrowIfCancellationRequested();
            ServiceWire.Require(frame.IsComplete && ReferenceEquals(frame.Identity, model.Identity),
                "IncompleteCapture", "Each recorded observation must be complete and source-bound.", TraceOperationResult.Incomplete);
            int found = 0;
            foreach (var sample in frame.Samples)
            {
                if (!signalIndices.TryGetValue(sample.Storage.Id, out int index)) continue;
                found++;
                yield return new(ordinal++, frame.Time.Femtoseconds, frame.Delta, frame.Phase.ToString(), index, sample.Value.Bits);
            }
            ServiceWire.Require(found == signals.Count, "IncompleteCapture", "A native frame lacks selected signals.", TraceOperationResult.Incomplete);
        }
    }

    private static NativeWaveformReceipt Publish(string destination, Func<FileStream, ulong> write, int signalCount, CancellationToken cancellation)
    {
        string target = Path.GetFullPath(destination);
        TraceFileBoundary.RejectLinks(target);
        string temporary = Path.Combine(Path.GetDirectoryName(target)!, ".capture-" + Guid.NewGuid().ToString("N"));
        try
        {
            ulong count;
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.SequentialScan))
            {
                count = write(stream);
                stream.Flush(true);
            }
            string hash = ProjectFiles.Hash(temporary, int.MaxValue, cancellation);
            cancellation.ThrowIfCancellationRequested();
            File.Move(temporary, target);
            return new(hash, count, signalCount);
        }
        finally { File.Delete(temporary); }
    }
}
