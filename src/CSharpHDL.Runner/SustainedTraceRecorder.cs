using System.Buffers;
using System.Text.Json;
using CSharpHDL.Runtime;

namespace CSharpHDL.Runner;

public sealed record SustainedTraceSignal(string Id, string Name, string Instance, string Domain, int Width,
    bool Signed, string SourcePath, string SourceSha256, int SourceStart, int SourceLength, string? Declaration);
public sealed record SustainedTraceHeader(string Kind, string Schema, string ModelSha256, string Mode,
    IReadOnlyList<SustainedTraceSignal> Signals);
public sealed record SustainedTracePhase(string Phase, int Delta, IReadOnlyList<string> Values);
public sealed record SustainedTraceEpisode(string Kind, ulong Ordinal, string TimeFs, bool Startup,
    IReadOnlyList<SustainedTracePhase> Phases);
public sealed record SustainedTraceCoverage(string Mode, bool Complete, ulong WrittenEpisodes,
    string? OldestFs, string? NewestFs, ulong EvictedEpisodes, string? EvictedFirstFs, string? EvictedLastFs)
{
    public static SustainedTraceCoverage Disabled { get; } = new("Disabled", false, 0, null, null, 0, null, null);
    public bool HistoryComplete => Mode == "Full" && Complete;
}

internal sealed record SustainedTraceFooter(string Kind, SustainedTraceCoverage Coverage);

/// <summary>Writes committed native observations to a caller-owned stream. The stream is left open.</summary>
public sealed class SustainedTraceRecorder
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal const string Schema = "chdl.trace.sustained.v1";
    private readonly Stream sink;
    private readonly int windowSize;
    private readonly string[]? requestedSignals;
    private readonly Queue<SustainedTraceEpisode> window = new();
    private readonly ArrayBufferWriter<byte> bytes = new();
    private SustainedTraceHeader? header;
    private ulong ordinal, written, evicted;
    private string? oldest, newest, evictedFirst, evictedLast;
    private bool finished, complete;

    private SustainedTraceRecorder(Stream sink, int windowSize, string[]? signals)
    { this.sink = sink; this.windowSize = windowSize; requestedSignals = signals; }

    public static SustainedTraceRecorder Full(Stream sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        return new(sink, 0, null);
    }

    public static SustainedTraceRecorder SelectedWindow(Stream sink, int timestamps, IEnumerable<string> signals)
    {
        ArgumentNullException.ThrowIfNull(sink);
        ArgumentNullException.ThrowIfNull(signals);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(timestamps);
        var ids = signals.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (ids.Length == 0) throw new ArgumentException("Select at least one signal.", nameof(signals));
        return new(sink, timestamps, ids);
    }

    public SustainedTraceCoverage Coverage => new(windowSize == 0 ? "Full" : "SelectedWindow", complete,
        written, oldest, newest, evicted, evictedFirst, evictedLast);

    internal string[] Start(LoadedModel model, CancellationToken token)
    {
        if (header is not null) throw new InvalidOperationException("A trace recorder owns one run.");
        var ids = requestedSignals ?? model.Bindings.Keys.Order(StringComparer.Ordinal).ToArray();
        var signals = ids.Select(id =>
        {
            if (!model.Bindings.TryGetValue(id, out var binding))
                throw new RuntimeException(RuntimeFailure.InvalidValue, "Unknown trace signal.");
            var item = binding.Storage;
            return new SustainedTraceSignal(id, item.Key, item.Instance, item.Type.Domain.ToString(), item.Type.Width,
                item.Type.Signed, item.Source.Path, item.Source.Hash, item.Source.Start, item.Source.Length, item.Source.Declaration);
        }).ToArray();
        header = new("header", Schema, model.ContentHash, Coverage.Mode, signals);
        Write(header, token);
        return ids;
    }

    internal void Record(IReadOnlyList<RuntimeObservation> observations, bool startup, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (header is null || finished || observations.Count == 0 || observations.Any(row => !row.IsComplete))
            throw new InvalidOperationException("A recording accepts only complete committed episodes.");
        var phases = observations.Select(row => new SustainedTracePhase(row.Phase.ToString(), row.Delta,
            row.Samples.Select(sample => sample.Value.Bits).ToArray())).ToArray();
        var episode = new SustainedTraceEpisode("episode", ordinal, observations[^1].Time.ToString(), startup, phases);
        ordinal = checked(ordinal + 1);
        if (windowSize == 0)
        {
            Publish(episode, token);
            return;
        }
        if (window.Count == windowSize)
        {
            var expired = window.Dequeue();
            evictedFirst ??= expired.TimeFs;
            evictedLast = expired.TimeFs;
            evicted = checked(evicted + 1);
        }
        window.Enqueue(episode);
    }

    internal void Finish(bool succeeded, CancellationToken token)
    {
        if (header is null || finished) return;
        while (window.TryPeek(out var episode))
        {
            Publish(episode, token);
            window.Dequeue();
        }
        Write(new SustainedTraceFooter("footer", Coverage with { Complete = succeeded }), token);
        finished = true;
        complete = succeeded;
    }

    private void Publish(SustainedTraceEpisode episode, CancellationToken token)
    {
        Write(episode, token);
        written = checked(written + 1);
        oldest ??= episode.TimeFs;
        newest = episode.TimeFs;
    }

    private void Write<T>(T record, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        bytes.Clear();
        using (var json = new Utf8JsonWriter(bytes))
        {
            JsonSerializer.Serialize(json, record, Json);
            json.Flush();
        }
        bytes.GetSpan(1)[0] = (byte)'\n';
        bytes.Advance(1);
        try
        {
            sink.WriteAsync(bytes.WrittenMemory, token).AsTask().GetAwaiter().GetResult();
            sink.FlushAsync(token).GetAwaiter().GetResult();
        }
        catch (IOException error) { throw new SustainedTraceWriteException(error); }
        catch (UnauthorizedAccessException error) { throw new SustainedTraceWriteException(error); }
    }
}

internal sealed class SustainedTraceWriteException : IOException
{
    internal SustainedTraceWriteException(Exception inner) : base("Unable to write the requested sustained trace.", inner) { }
}
