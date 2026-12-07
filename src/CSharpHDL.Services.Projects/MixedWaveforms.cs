using System.Text.Json;
using CSharpHDL.Traces;
using CSharpHDL.Traces.Mixed;

namespace CSharpHDL.Services.Projects;

public sealed class MixedRecordingOptions
{
    public required string RecordingId { get; init; }
    public required string Label { get; init; }
    public required string StoreRoot { get; init; }
    public required string CurrentOriginPath { get; init; }
    public required string ArtifactId { get; init; }
}

public sealed partial class ProjectCatalog
{
    private const string CurrentMixedMode = "CurrentCatalogVerified";
    private sealed record MixedWaveView(string Id, MixedTraceCoverage Coverage, MixedTraceQuery Query);
    private readonly Dictionary<string, MixedWaveView> mixedWaveViews = new(StringComparer.Ordinal);

    private void CheckWaveCapacity() =>
        Need(waveViews.Count + mixedWaveViews.Count < 2, "ViewLimit", "At most two waveform views may be open.", TraceOperationResult.ResourceLimit);

    private object MixedWaveOperation(string operation, JsonElement parameters, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Need(!disposed, "DisposedHandle", "Waveform host is disposed.", TraceOperationResult.Unavailable);
        switch (operation)
        {
            case "r1.wave.mixed.list":
            {
                Closed(parameters);
                CheckWaveScope();
                QuickCurrent(token);
                return new { recordings = MixedRecordings().Select(item => new { item.RecordingId, item.Label }).ToArray() };
            }
            case "r1.wave.mixed.open":
                Closed(parameters, "recordingId");
                return OpenMixedWave(WaveText(parameters, "recordingId"), token);
            case "r1.wave.mixed.close":
            {
                Closed(parameters, "viewId");
                string id = WaveText(parameters, "viewId");
                lock (jobsGate) Need(mixedWaveViews.Remove(id), "UnknownView", "The mixed waveform is foreign or closed.", TraceOperationResult.ForeignContext);
                return new { viewId = id, closed = true };
            }
            default:
                Closed(parameters, "viewId", "query");
                return ReadMixedWave(WaveText(parameters, "viewId"), parameters.GetProperty("query"), token);
        }
    }

    private IReadOnlyList<MixedRecordingOptions> MixedRecordings()
    {
        var items = options.Waveforms?.MixedRecordings ?? [];
        Need(items.Count <= 32 && items.All(item => item is not null &&
            item.RecordingId is { Length: > 0 and <= 192 } && !item.RecordingId.Any(char.IsControl) &&
            item.Label is { Length: > 0 and <= 120 } && !item.Label.Any(char.IsControl) &&
            Path.IsPathFullyQualified(item.StoreRoot) && Path.IsPathFullyQualified(item.CurrentOriginPath) &&
            item.ArtifactId is { Length: 64 } && item.ArtifactId.All(c => char.IsAsciiHexDigitLower(c))) &&
            items.Select(item => item.RecordingId).Distinct(StringComparer.Ordinal).Count() == items.Count,
            "MixedRecordingRegistration", "Register a bounded list of distinct mixed recordings with exact local inputs.");
        return items;
    }

    private object OpenMixedWave(string recordingId, CancellationToken token)
    {
        CheckWaveScope();
        QuickCurrent(token);
        var selected = MixedRecordings().SingleOrDefault(item => item.RecordingId == recordingId);
        Need(selected is not null, "UnknownRecording", "This mixed recording is not registered for the current project.", TraceOperationResult.NotFound);
        lock (jobsGate) CheckWaveCapacity();

        var store = new MixedTraceStore(selected!.StoreRoot,
            () => MixedTraceWire.ParseOrigin(ProjectFiles.Read(selected.CurrentOriginPath, 4096)));
        var coverage = store.Describe(selected.ArtifactId, token);
        var view = new MixedWaveView(Guid.NewGuid().ToString("N"), coverage, new MixedTraceQuery(store));
        lock (jobsGate)
        {
            CheckWaveScope();
            QuickCurrent(token);
            CheckWaveCapacity();
            mixedWaveViews.Add(view.Id, view);
        }
        return new { viewId = view.Id, profile = coverage.Profile, artifactId = coverage.ArtifactId, origin = coverage.Origin,
            coverage.FromTimeFs, coverage.ToTimeFs, coverage.Complete, coverage.Signals, sourceMode = CurrentMixedMode,
            recordingId, label = selected.Label };
    }

    private object ReadMixedWave(string id, JsonElement query, CancellationToken token)
    {
        MixedWaveView? view;
        lock (jobsGate)
            Need(mixedWaveViews.TryGetValue(id, out view), "UnknownView", "The mixed waveform is foreign or closed.", TraceOperationResult.ForeignContext);
        Need(query.ValueKind == JsonValueKind.Object &&
            query.TryGetProperty("artifactId", out var artifact) && artifact.ValueKind == JsonValueKind.String &&
            artifact.GetString() == view!.Coverage.ArtifactId &&
            query.TryGetProperty("sourceMode", out var mode) && mode.ValueKind == JsonValueKind.String && mode.GetString() == CurrentMixedMode,
            "ForeignContext", "The mixed query must use the current artifact admitted to this view.", TraceOperationResult.ForeignContext);
        CheckWaveScope();
        QuickCurrent(token);
        var result = view!.Query.Invoke(ProjectFiles.Utf8.GetBytes(query.GetRawText()), token);
        lock (jobsGate)
        {
            CheckWaveScope();
            QuickCurrent(token);
            Need(mixedWaveViews.TryGetValue(id, out var current) && ReferenceEquals(current, view),
                "UnknownView", "The mixed waveform is foreign or closed.", TraceOperationResult.ForeignContext);
        }
        return new { viewId = id, result };
    }
}
