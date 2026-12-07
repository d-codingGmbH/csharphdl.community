using System.Buffers;
using System.Text.Json;
using CSharpHDL.Runtime;

namespace CSharpHDL.Runner;

/// <summary>Reads committed records one at a time and leaves any unterminated tail unpublished.</summary>
public static class SustainedTraceReader
{
    public static SustainedTraceCoverage Read(Stream source, Action<SustainedTraceHeader> header,
        Action<SustainedTraceEpisode> episode, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(header);
        ArgumentNullException.ThrowIfNull(episode);
        var buffer = new byte[16_384];
        var line = new ArrayBufferWriter<byte>();
        SustainedTraceHeader? description = null;
        SustainedTraceCoverage? footer = null;
        SustainedTraceEpisode? first = null, last = null;
        ulong count = 0;
        int read;
        while ((read = source.Read(buffer)) != 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var unread = buffer.AsSpan(0, read);
            while (!unread.IsEmpty)
            {
                int delimiter = unread.IndexOf((byte)'\n');
                if (delimiter < 0)
                {
                    line.Write(unread);
                    break;
                }
                line.Write(unread[..delimiter]);
                ReadRecord(line.WrittenMemory);
                line.Clear();
                unread = unread[(delimiter + 1)..];
            }
        }
        if (description is null) throw new InvalidDataException("A complete sustained trace header is required.");
        if (footer is not null && line.WrittenCount == 0) return footer;
        return new(description.Mode, false, count, first?.TimeFs, last?.TimeFs, first?.Ordinal ?? 0, null, null);

        void ReadRecord(ReadOnlyMemory<byte> record)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (footer is not null) throw new InvalidDataException("Unexpected record after the sustained trace footer.");
            using var document = JsonDocument.Parse(record);
            var row = document.RootElement;
            switch (row.GetProperty("kind").GetString())
            {
                case "header":
                    if (description is not null) throw new InvalidDataException("Repeated sustained trace header.");
                    description = Parse<SustainedTraceHeader>(row);
                    if (description.Schema != SustainedTraceRecorder.Schema || description.Mode is not ("Full" or "SelectedWindow")
                        || !IsSha256(description.ModelSha256) || description.Signals.Count == 0
                        || description.Signals.Select(signal => signal.Id).Distinct(StringComparer.Ordinal).Count() != description.Signals.Count
                        || description.Signals.Any(signal => !IsSha256(signal.Id) || !IsSha256(signal.SourceSha256) || signal.Width <= 0
                            || signal.Domain is not ("Binary2" or "Logic4" or "Bits4" or "Predicate" or "StdLogic9")))
                        throw new InvalidDataException("Unknown sustained trace schema, mode or signal catalog.");
                    header(description);
                    break;
                case "episode":
                    if (description is null) throw new InvalidDataException("Episode precedes the sustained trace header.");
                    var item = Parse<SustainedTraceEpisode>(row);
                    ValidateEpisode(item, last, description);
                    first ??= item;
                    last = item;
                    count = checked(count + 1);
                    episode(item);
                    break;
                case "footer":
                    if (description is null) throw new InvalidDataException("Footer precedes the sustained trace header.");
                    var coverage = Parse<SustainedTraceFooter>(row).Coverage;
                    if (coverage.Mode != description.Mode || coverage.WrittenEpisodes != count
                        || coverage.OldestFs != first?.TimeFs || coverage.NewestFs != last?.TimeFs
                        || coverage.EvictedEpisodes != (first?.Ordinal ?? 0))
                        throw new InvalidDataException("Sustained trace footer disagrees with the committed records.");
                    footer = coverage;
                    break;
                default: throw new InvalidDataException("Unknown sustained trace record.");
            }
        }
    }

    private static T Parse<T>(JsonElement row) where T : class =>
        row.Deserialize<T>(SustainedTraceRecorder.Json) ?? throw new InvalidDataException("Missing sustained trace record.");

    private static bool IsSha256(string text) => text.Length == 64 && text.All(Uri.IsHexDigit);

    private static void ValidateEpisode(SustainedTraceEpisode item, SustainedTraceEpisode? previous, SustainedTraceHeader header)
    {
        var time = RuntimeTime.Parse(item.TimeFs);
        if (previous is null)
        {
            if (header.Mode == "Full" && (item.Ordinal != 0 || !item.Startup))
                throw new InvalidDataException("A full trace begins with startup.");
        }
        else
        {
            int order = time.CompareTo(RuntimeTime.Parse(previous.TimeFs));
            if (item.Ordinal != checked(previous.Ordinal + 1) || item.Startup
                || order < 0 || order == 0 && !previous.Startup)
                throw new InvalidDataException("Sustained trace episodes must follow committed time order.");
        }
        if (item.Phases.Count == 0 || item.Phases[^1].Phase != (item.Startup ? "StartupSettled" : "Settled"))
            throw new InvalidDataException("Sustained trace episode is incomplete.");
        int delta = 0;
        var priorRole = RuntimePhase.Before;
        foreach (var phase in item.Phases)
        {
            if (phase.Delta < delta || phase.Values.Count != header.Signals.Count
                || !Enum.TryParse<RuntimePhase>(phase.Phase, out var role) || role.ToString() != phase.Phase || role < priorRole)
                throw new InvalidDataException("Sustained trace phase order or sample count is invalid.");
            for (int i = 0; i < phase.Values.Count; i++)
            {
                var signal = header.Signals[i];
                var alphabet = signal.Domain switch { "Logic4" or "Bits4" => "01XZ", "StdLogic9" => "UX01ZWLH-", _ => "01" };
                if (phase.Values[i].Length != signal.Width || phase.Values[i].AsSpan().IndexOfAnyExcept(alphabet.AsSpan()) >= 0)
                    throw new InvalidDataException("Sustained trace sample differs from its declared width or domain.");
            }
            delta = phase.Delta;
            priorRole = role;
        }
    }
}
